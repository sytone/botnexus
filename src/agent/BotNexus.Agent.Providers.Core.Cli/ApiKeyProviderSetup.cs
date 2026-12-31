using Spectre.Console;

namespace BotNexus.Agent.Providers.Core.Cli;

/// <summary>
/// The setup of a provider authenticated by a single API key: the operator is asked for the key
/// and the host then offers the provider's catalogue models. Provider packages whose setup needs
/// nothing more derive from this and supply only their identity.
/// </summary>
public abstract class ApiKeyProviderSetup : IProviderSetupContributor
{
    private readonly IProviderCliDisplay _display;

    /// <summary>Creates the setup with the host display it prompts through.</summary>
    /// <param name="display">The host console port.</param>
    protected ApiKeyProviderSetup(IProviderCliDisplay display)
    {
        ArgumentNullException.ThrowIfNull(display);
        _display = display;
    }

    /// <inheritdoc />
    public abstract string ProviderKey { get; }

    /// <inheritdoc />
    public abstract string DisplayName { get; }

    /// <inheritdoc />
    public abstract int Order { get; }

    /// <inheritdoc />
    public Task<IProviderSetupSession?> BeginAsync(ProviderSetupRequest request, CancellationToken cancellationToken)
        => Task.FromResult<IProviderSetupSession?>(new Session(_display));

    private sealed class Session(IProviderCliDisplay display) : IProviderSetupSession
    {
        public Task<ProviderSetupResult?> ConfigureAsync(CancellationToken cancellationToken)
        {
            var prompt = new TextPrompt<string>("Enter your API key:")
                .Secret()
                .Validate(key => string.IsNullOrWhiteSpace(key)
                    ? ValidationResult.Error("API key cannot be empty.")
                    : ValidationResult.Success());
            prompt.AllowEmpty = false;

            var apiKey = display.Console.Prompt(prompt);
            return Task.FromResult<ProviderSetupResult?>(new ProviderSetupResult(apiKey));
        }

        public Task CommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
