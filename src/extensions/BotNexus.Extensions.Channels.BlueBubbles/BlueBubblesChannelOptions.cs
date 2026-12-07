using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Abstractions.Models;
using Microsoft.Extensions.Options;

namespace BotNexus.Extensions.Channels.BlueBubbles;

/// <summary>
/// Settings for one Mac-hosted BlueBubbles server, supplied through central gateway configuration.
/// </summary>
public sealed class BlueBubblesChannelOptions
{
    /// <summary>HTTP(S) server root; use HTTPS outside a trusted private network.</summary>
    [ConfigField(Widget = ConfigFieldWidget.Text, Group = "bluebubbles", Order = 0)]
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>BlueBubbles server password, used only for outbound API authentication.</summary>
    [ConfigField(Widget = ConfigFieldWidget.Secret, Group = "bluebubbles", Order = 1, Secret = true)]
    public string Password { get; set; } = string.Empty;

    /// <summary>Separate random secret of at least 32 characters in the registered webhook URL.</summary>
    [ConfigField(Widget = ConfigFieldWidget.Secret, Group = "bluebubbles", Order = 2, Secret = true)]
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>Optional target agent; when unset, normal gateway binding/default routing applies.</summary>
    [ConfigField(Widget = ConfigFieldWidget.Text, Group = "bluebubbles", Order = 3)]
    public string? AgentId { get; set; }

    /// <summary>Explicit existing chat GUIDs permitted for both incoming text and outbound delivery.</summary>
    public List<string> AllowedChatGuids { get; set; } = [];

    /// <summary>Explicit phone numbers or email handles permitted to trigger an agent, including in groups.</summary>
    public List<string> AllowedSenders { get; set; } = [];

    internal void Validate()
    {
        var errors = new List<string>();
        if (!Uri.TryCreate(ServerUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            errors.Add("BlueBubbles ServerUrl must be an HTTP(S) root without credentials, query or fragment.");
        if (string.IsNullOrWhiteSpace(Password))
            errors.Add("BlueBubbles Password is required.");
        if (string.IsNullOrWhiteSpace(WebhookSecret) || WebhookSecret.Length is < 32 or > 1024)
            errors.Add("BlueBubbles WebhookSecret must contain between 32 and 1024 characters.");
        if (AllowedChatGuids is not { Count: > 0 } || AllowedChatGuids.Any(string.IsNullOrWhiteSpace))
            errors.Add("BlueBubbles AllowedChatGuids must explicitly list at least one nonblank chat GUID.");
        if (AllowedSenders is not { Count: > 0 } || AllowedSenders.Any(string.IsNullOrWhiteSpace))
            errors.Add("BlueBubbles AllowedSenders must explicitly list at least one nonblank sender.");
        if (!string.IsNullOrWhiteSpace(AgentId) && !BotNexus.Domain.Primitives.AgentId.TryFrom(AgentId).IsSuccess)
            errors.Add("BlueBubbles AgentId is invalid.");
        if (errors.Count > 0)
            throw new OptionsValidationException(nameof(BlueBubblesChannelOptions), typeof(BlueBubblesChannelOptions), errors);
    }
}
