using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BotNexus.Domain.Primitives;
using BotNexus.Domain.World;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Abstractions.Events;
using BotNexus.Gateway.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BotNexus.Extensions.Channels.BlueBubbles;

/// <summary>
/// Routes authenticated BlueBubbles text notifications and delivers consolidated agent replies
/// to existing iMessage/SMS chats using the Mac's Messages account.
/// </summary>
public sealed class BlueBubblesChannelAdapter : ChannelAdapterBase, IConversationEventSink, IDisposable
{
    private const int RecentMessageLimit = 2048;
    private const string ConfigSection = "gateway:extensions:botnexus-bluebubbles";
    private const string NoReplySentinel = "NO_REPLY";
    private readonly LateBoundChannelOptions<BlueBubblesChannelOptions> _options;
    private readonly HttpClient _client;
    private readonly object _dedupLock = new();
    private readonly HashSet<string> _received = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private readonly Queue<string> _recent = new();

    /// <summary>
    /// Uses the host's central configuration for dynamically loaded extensions. The optional
    /// handler is a test seam; the production transport forbids redirects and URL logging because
    /// BlueBubbles authenticates using a password query parameter.
    /// </summary>
    public BlueBubblesChannelAdapter(
        ILogger<BlueBubblesChannelAdapter> logger,
        IOptions<BlueBubblesChannelOptions> options,
        IConfiguration? configuration = null,
        HttpMessageHandler? handler = null) : base(logger)
    {
        _options = new(() =>
        {
            if (!string.IsNullOrWhiteSpace(options.Value.ServerUrl) || configuration is null)
                return options.Value;
            var bound = new BlueBubblesChannelOptions();
            configuration.GetSection(ConfigSection).Bind(bound);
            if (configuration is IConfigurationRoot root)
            {
                bound.AllowedChatGuids = AuthoritativeList(root, ConfigSection + ":allowedChatGuids");
                bound.AllowedSenders = AuthoritativeList(root, ConfigSection + ":allowedSenders");
            }
            return bound;
        }, configuration);
        _client = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 65536
        };
    }

    /// <inheritdoc />
    public override ChannelKey ChannelType => ChannelKey.From("bluebubbles");

    /// <inheritdoc />
    public override string DisplayName => "BlueBubbles";

    /// <inheritdoc />
    protected override bool StripsRuntimeContext => true;

    /// <inheritdoc />
    protected override Task OnStartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _options.Current.Validate();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    protected override Task OnStopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal bool AuthenticateWebhook(string token)
    {
        var secret = _options.Current.WebhookSecret;
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 32 || token.Length > 1024)
            return false;
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(secret)),
            SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    internal async Task<BlueBubblesWebhookResult> HandleWebhookAsync(JsonElement payload, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsRunning)
            return BlueBubblesWebhookResult.Unavailable;
        var options = _options.Current;
        options.Validate();
        if (payload.ValueKind != JsonValueKind.Object || !TryText(payload, "type", out var type))
            return InvalidEvent();
        if (type != "new-message")
            return BlueBubblesWebhookResult.Ignored;
        if (!payload.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("isFromMe", out var self) || self.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return InvalidEvent();
        if (self.GetBoolean()
            || IsReaction(data)
            || (data.TryGetProperty("itemType", out var item) && item.ValueKind == JsonValueKind.Number
                && item.TryGetInt32(out var itemType) && itemType != 0))
            return BlueBubblesWebhookResult.Ignored;
        if (!TryText(data, "text", out var text) || string.IsNullOrWhiteSpace(text.Replace("\uFFFC", "", StringComparison.Ordinal)))
        {
            Logger.LogDebug("BlueBubbles ignored a non-text notification");
            return BlueBubblesWebhookResult.Ignored;
        }
        if (!TryText(data, "guid", out var guid) || string.IsNullOrWhiteSpace(guid)
            || !data.TryGetProperty("handle", out var handle) || handle.ValueKind != JsonValueKind.Object
            || !TryText(handle, "address", out var sender) || !UserId.TryFrom(sender).IsSuccess
            || !data.TryGetProperty("chats", out var chats) || chats.ValueKind != JsonValueKind.Array
            || !data.TryGetProperty("dateCreated", out var date) || date.ValueKind != JsonValueKind.Number
            || !date.TryGetInt64(out var milliseconds) || milliseconds < -62135596800000L || milliseconds > 253402300799999L)
            return InvalidEvent();

        var chatGuids = chats.EnumerateArray()
            .Where(c => c.ValueKind == JsonValueKind.Object)
            .Select(c => TryText(c, "guid", out var value) ? value : string.Empty)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (chatGuids.Length != 1)
            return InvalidEvent();
        var chat = chatGuids[0];
        if (!options.AllowedChatGuids.Contains(chat, StringComparer.Ordinal)
            || !options.AllowedSenders.Contains(sender, StringComparer.OrdinalIgnoreCase))
        {
            Logger.LogWarning("BlueBubbles blocked a notification outside its chat/sender allow-lists");
            return BlueBubblesWebhookResult.Forbidden;
        }

        lock (_dedupLock)
        {
            if (_received.Contains(guid))
                return BlueBubblesWebhookResult.Ignored;
            if (_inFlight.Count >= RecentMessageLimit || !_inFlight.Add(guid))
                return BlueBubblesWebhookResult.Unavailable;
        }
        try
        {
            // The turn must not inherit the webhook request's cancellation: BlueBubbles aborts the
            // request after 15 seconds and never redelivers, so a long turn must keep running and its
            // GUID must stay in flight until the turn settles.
            await DispatchInboundOrThrowAsync(new InboundMessage
            {
                ChannelType = ChannelType,
                ChannelAddress = ChannelAddress.From(chat),
                SenderId = sender,
                Sender = CitizenId.Of(UserId.From(sender)),
                Content = text.Replace("\uFFFC", "", StringComparison.Ordinal),
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds),
                StreamResponse = false,
                ChannelRequestId = guid,
                RoutingHints = InboundMessageRoutingHints.LiftFromStrings(options.AgentId, null, null),
                Metadata = new Dictionary<string, object?> { ["blueBubblesMessageGuid"] = guid }
            }, CancellationToken.None);
            lock (_dedupLock)
            {
                _received.Add(guid);
                _recent.Enqueue(guid);
                if (_recent.Count > RecentMessageLimit)
                    _received.Remove(_recent.Dequeue());
            }
            return BlueBubblesWebhookResult.Accepted;
        }
        finally
        {
            lock (_dedupLock)
                _inFlight.Remove(guid);
        }
    }

    /// <inheritdoc />
    public override async Task SendAsync(OutboundMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = _options.Current;
        options.Validate();
        if (message.ChannelType != ChannelType || message.ChannelAddress.IsEmpty
            || !options.AllowedChatGuids.Contains(message.ChannelAddress.Value, StringComparer.Ordinal))
            throw new InvalidOperationException("BlueBubbles outbound destination is not an allowed chat.");
        var text = ProjectOutboundText(message.Content);
        // The blocking gateway path relies on adapters to suppress a deliberately silent turn.
        if (string.Equals(text?.Trim(), NoReplySentinel, StringComparison.Ordinal))
            return;
        if (string.IsNullOrWhiteSpace(text))
        {
            Logger.LogWarning("BlueBubbles did not send an empty projected reply");
            return;
        }
        var uri = new Uri(options.ServerUrl.TrimEnd('/') + "/api/v1/message/text?password=" + Uri.EscapeDataString(options.Password));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = JsonContent.Create(new
                {
                    chatGuid = message.ChannelAddress.Value,
                    message = text,
                    tempGuid = Guid.NewGuid().ToString(),
                    method = "apple-script"
                })
            };
            // Buffer within HttpClient's size and timeout bounds, including the response body.
            using var response = await _client.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var code) || code is < 200 or >= 300)
                throw new HttpRequestException("BlueBubbles rejected the outbound message.");
        }
        catch (HttpRequestException ex)
        {
            // Do not retain a transport exception's URL/response details: they may contain the password.
            Logger.LogError("BlueBubbles outbound request failed (HTTP status: {StatusCode})", ex.StatusCode);
            throw new HttpRequestException("BlueBubbles outbound request failed; check server connectivity and credentials.", null, ex.StatusCode);
        }
    }

    private BlueBubblesWebhookResult InvalidEvent()
    {
        Logger.LogWarning("BlueBubbles received an invalid text notification");
        return BlueBubblesWebhookResult.Invalid;
    }

    /// <summary>
    /// Projects persisted assistant posts and execution errors to this channel's bindings. Live
    /// token events are ignored because consolidated turn replies arrive through
    /// <see cref="SendAsync"/>, and <c>ask_user</c> checkpoints are ignored because the gateway
    /// already sends its text fallback prompt to adapters without structured stream events.
    /// </summary>
    public async Task OnConversationEventAsync(ConversationEvent conversationEvent, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsRunning)
            return;
        var text = conversationEvent switch
        {
            ConversationSessionItemPersistedEvent persisted when persisted.Item.Role == MessageRole.Assistant => persisted.Item.Content,
            ConversationAgentEvent
            {
                StreamEvent.Type: AgentStreamEventType.Error,
                StreamEvent.ErrorMessage: { } error
            } => error,
            _ => null
        };
        if (string.IsNullOrWhiteSpace(text))
            return;

        foreach (var target in ConversationEventStreamRouting.GetTargets(conversationEvent, ChannelType, null))
        {
            if (conversationEvent is ConversationSessionItemPersistedEvent
                && target.BindingId == conversationEvent.Origin.BindingId)
                continue;
            if (!_options.Current.AllowedChatGuids.Contains(target.ChannelAddress.Value, StringComparer.Ordinal))
            {
                Logger.LogWarning("BlueBubbles skipped conversation projection to a chat outside its allow-list");
                continue;
            }
            await SendAsync(new OutboundMessage
            {
                ChannelType = ChannelType,
                ChannelAddress = target.ChannelAddress,
                Content = text,
                BindingId = target.BindingId,
                ConversationId = conversationEvent.ConversationId.Value,
                ChannelRequestId = target.ChannelRequestId
            }, cancellationToken);
        }
    }

    private static bool TryText(JsonElement value, string property, out string text)
    {
        text = string.Empty;
        if (!value.TryGetProperty(property, out var field) || field.ValueKind != JsonValueKind.String)
            return false;
        text = field.GetString() ?? string.Empty;
        return true;
    }

    // BlueBubbles reports tapbacks either as numeric codes (2000-3999) or as strings such as "love"
    // and "-love". Threaded replies carry no association or the code 0, in either form.
    private static bool IsReaction(JsonElement data)
    {
        if (!data.TryGetProperty("associatedMessageType", out var association))
            return false;
        return association.ValueKind switch
        {
            JsonValueKind.Number => association.TryGetInt32(out var code) && code is >= 2000 and < 4000,
            JsonValueKind.String => association.GetString()?.Trim() is { Length: > 0 } name && name != "0",
            _ => false
        };
    }

    // .NET configuration merges list children across providers by index, so a shorter or explicitly
    // empty list in the authoritative store would otherwise keep stale trailing entries from a
    // lower-precedence projection. Allow-lists take only the highest-precedence provider's entries.
    private static List<string> AuthoritativeList(IConfigurationRoot root, string path)
    {
        foreach (var provider in root.Providers.Reverse())
        {
            var children = provider.GetChildKeys([], path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(ConfigurationKeyComparer.Instance)
                .ToList();
            if (children.Count == 0 && !provider.TryGet(path, out _))
                continue;
            return children
                .Select(child => provider.TryGet(path + ConfigurationPath.KeyDelimiter + child, out var value) ? value : null)
                .OfType<string>()
                .ToList();
        }
        return [];
    }

    /// <summary>Releases the adapter-owned HTTP transport when the host disposes the extension.</summary>
    public void Dispose() => _client.Dispose();
}

internal enum BlueBubblesWebhookResult { Accepted, Ignored, Forbidden, Unavailable, Invalid }
