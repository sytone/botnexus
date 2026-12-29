using BotNexus.Agent.Providers.Core.Cli;

namespace BotNexus.Agent.Providers.Anthropic.Cli;

/// <summary>
/// Offers Anthropic in <c>botnexus provider setup</c>: the operator enters an API key and picks a default
/// model from the Anthropic catalogue.
/// </summary>
/// <param name="display">The host console port.</param>
public sealed class AnthropicProviderSetup(IProviderCliDisplay display) : ApiKeyProviderSetup(display)
{
    /// <inheritdoc />
    public override string ProviderKey => "anthropic";

    /// <inheritdoc />
    public override string DisplayName => "Anthropic (API key required)";

    /// <inheritdoc />
    public override int Order => 30;
}
