using BotNexus.Gateway.Abstractions.Models;

namespace BotNexus.Gateway.Sessions;

/// <summary>
/// Reads a session's <c>modelOverride</c> metadata. Foreground execution and the auxiliary
/// authority boundary (titles, compaction summaries) must agree on which provider a session really
/// runs on: an agent whose default is public but whose session is overridden to
/// <c>copilot-acme/gpt-4.1</c> is a tenant conversation, and its history must stay on that
/// tenant (#4789).
/// </summary>
internal static class SessionModelOverride
{
    internal const string MetadataKey = "modelOverride";

    /// <summary>
    /// Splits a session's override into provider and model. An unqualified override keeps
    /// <paramref name="defaultProvider"/>. Returns <c>false</c> when the session has no override.
    /// </summary>
    internal static bool TryResolve(GatewaySession? session, string? defaultProvider, out string? provider, out string model)
    {
        provider = defaultProvider;
        model = string.Empty;
        if (session is null
            || !session.Metadata.TryGetValue(MetadataKey, out var raw)
            || raw?.ToString() is not { } text
            || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        model = text.Trim();
        var separator = model.IndexOf('/');
        if (separator > 0 && separator < model.Length - 1)
        {
            provider = model[..separator];
            model = model[(separator + 1)..];
        }

        return true;
    }

    /// <summary>The provider the session actually executes on.</summary>
    internal static string? EffectiveProvider(GatewaySession? session, string? defaultProvider)
    {
        TryResolve(session, defaultProvider, out var provider, out _);
        return provider;
    }
}
