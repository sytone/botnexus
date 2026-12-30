using BotNexus.Agent.Providers.Core.Authentication;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Refuses provider configuration whose authentication settings the owning provider cannot honour,
/// such as a malformed or lookalike authority host (#4789). An authority is a trust boundary, so a
/// bad value must fail at load time rather than be discovered when a token is about to be sent. The
/// rules come from each provider's <see cref="IProviderAuthPolicy"/>, so the gateway names no provider.
/// </summary>
public sealed class ProviderAuthConfigurationValidator : IValidateOptions<PlatformConfig>
{
    /// <summary>Creates the validator over the process's provider policy resolver.</summary>
    /// <param name="policies">Finds the provider package that owns each instance.</param>
    public ProviderAuthConfigurationValidator(ProviderAuthPolicyResolver policies)
    {
        ArgumentNullException.ThrowIfNull(policies);
        Policies = policies;
    }

    /// <summary>
    /// The resolver the rules come from. A host registers this same instance for its credential
    /// manager, so the process judges configuration and credentials by one set of contributors.
    /// </summary>
    public ProviderAuthPolicyResolver Policies { get; }

    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, PlatformConfig options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = CollectErrors(options);
        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }

    /// <summary>
    /// Returns one message per provider setting the owning provider refuses. Configuration writes
    /// call this on the complete candidate document so an invalid binding is never persisted, not
    /// merely rejected the next time the gateway loads.
    /// </summary>
    /// <param name="config">The configuration to check.</param>
    public IReadOnlyList<string> CollectErrors(PlatformConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var errors = new List<string>();
        if (config.Providers is not { } providers)
            return errors;

        foreach (var (key, provider) in providers)
        {
            // A disabled provider sends no credential; it is validated again when it is enabled.
            if (provider is null || !provider.Enabled)
                continue;
            var policy = Policies.Resolve(key, new PlatformConfig { Providers = new() { [key] = provider } }).Policy;
            errors.AddRange(policy.ValidateConfiguration($"providers.{key}"));
        }

        return errors;
    }
}
