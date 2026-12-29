using BotNexus.Agent.Providers.Core.Cli;

namespace BotNexus.Agent.Providers.OpenAI.Cli;

/// <summary>
/// Offers OpenAI in <c>botnexus provider setup</c>: the operator enters an API key and picks a default
/// model from the OpenAI catalogue.
/// </summary>
/// <param name="display">The host console port.</param>
public sealed class OpenAIProviderSetup(IProviderCliDisplay display) : ApiKeyProviderSetup(display)
{
    /// <inheritdoc />
    public override string ProviderKey => "openai";

    /// <inheritdoc />
    public override string DisplayName => "OpenAI (API key required)";

    /// <inheritdoc />
    public override int Order => 20;
}
