using System.CommandLine;
using System.CommandLine.Parsing;
using System.Diagnostics.CodeAnalysis;
using BotNexus.Agent.Providers.Core.Cli;

namespace BotNexus.Agent.Providers.MicrosoftFoundry.Cli;

/// <summary>
/// Handles <c>botnexus provider add --type microsoft-foundry</c>: adds the Entra and API-key
/// authentication options and writes a complete Microsoft Foundry Responses entry, validating the
/// endpoint shape and the authentication combination before anything is saved.
/// </summary>
public sealed class MicrosoftFoundryProviderAddContributor : IProviderAddContributor
{
    internal const string ProviderTypeKey = "microsoft-foundry";

    /// <inheritdoc />
    public string ProviderType => ProviderTypeKey;

    /// <inheritdoc />
    public string TypeHelp => "Use 'microsoft-foundry' for Microsoft Foundry Responses instances.";

    /// <inheritdoc />
    public IProviderAddForm CreateForm() => new Form();

    private sealed class Form : IProviderAddForm
    {
        private readonly Option<string?> _authentication = new("--authentication", () => null,
            "Authentication mode for Microsoft Foundry: entra-default, managed-identity, user-assigned-managed-identity, or api-key.");

        private readonly Option<string?> _clientId = new("--client-id", () => null,
            "Client ID for user-assigned managed identity authentication.");

        public IReadOnlyList<Option> Options => [_authentication, _clientId];

        public ProviderAddBinding Bind(ProviderAddRequest request, ParseResult parseResult)
        {
            var clientId = parseResult.GetValueForOption(_clientId);
            var apiKey = request.ApiKey;
            if (!IsFoundryEndpoint(request.BaseUrl, out var baseUrl))
                return ProviderAddBinding.Invalid("--base-url must be an HTTPS Microsoft Foundry inference endpoint ending in /openai/v1.");

            var authenticationType = parseResult.GetValueForOption(_authentication)?.Trim().ToLowerInvariant();
            var authenticationError = authenticationType switch
            {
                "entra-default" when string.IsNullOrWhiteSpace(clientId) && string.IsNullOrWhiteSpace(apiKey) => null,
                "managed-identity" when string.IsNullOrWhiteSpace(clientId) && string.IsNullOrWhiteSpace(apiKey) => null,
                "user-assigned-managed-identity" when !string.IsNullOrWhiteSpace(clientId) && string.IsNullOrWhiteSpace(apiKey) => null,
                "api-key" when !string.IsNullOrWhiteSpace(apiKey) && string.IsNullOrWhiteSpace(clientId) => null,
                "user-assigned-managed-identity" => "--client-id is required for user-assigned managed identity, and --api-key is not allowed.",
                "api-key" => "--api-key is required for API-key authentication, and --client-id is not allowed.",
                "entra-default" or "managed-identity" => "--client-id and --api-key are not allowed for the selected Entra authentication mode.",
                _ => "--authentication must be entra-default, managed-identity, user-assigned-managed-identity, or api-key."
            };
            if (authenticationError is not null)
                return ProviderAddBinding.Invalid(authenticationError);

            IReadOnlyList<string> resolvedModels;
            if (request.Models.Count > 0)
                resolvedModels = request.Models;
            else if (!string.IsNullOrWhiteSpace(request.DefaultModel))
                resolvedModels = [request.DefaultModel];
            else
                return ProviderAddBinding.Invalid("--default-model or at least one --model is required.");

            var resolvedDefaultModel = string.IsNullOrWhiteSpace(request.DefaultModel) ? resolvedModels[0] : request.DefaultModel;
            var authentication = new ProviderSettings().Set("type", authenticationType);
            if (!string.IsNullOrWhiteSpace(clientId))
                authentication.Set("clientId", clientId);

            var settings = new ProviderSettings()
                .Set("type", ProviderTypeKey)
                .Set("enabled", request.Enabled)
                .Set("api", "microsoft-foundry-responses")
                .Set("baseUrl", baseUrl.TrimEnd('/'))
                .Set("authentication", authentication)
                .Set("apiKey", authenticationType == "api-key" ? apiKey : null)
                .Set("defaultModel", resolvedDefaultModel)
                .Set("models", resolvedModels);

            return ProviderAddBinding.Valid("Microsoft Foundry provider", settings);
        }

        private static bool IsFoundryEndpoint(string? candidate, [NotNullWhen(true)] out string? baseUrl)
        {
            baseUrl = Uri.TryCreate(candidate, UriKind.Absolute, out var endpoint)
                      && endpoint.Scheme == Uri.UriSchemeHttps
                      && endpoint.IsDefaultPort
                      && endpoint.UserInfo.Length == 0
                      && endpoint.Query.Length == 0
                      && endpoint.Fragment.Length == 0
                      && string.Equals(endpoint.AbsolutePath.TrimEnd('/'), "/openai/v1", StringComparison.Ordinal)
                ? candidate
                : null;
            return baseUrl is not null;
        }
    }
}

/// <summary>
/// Describes a Microsoft Foundry instance's authentication mode in <c>botnexus provider list</c>.
/// The mode is reported as configured, never validated, because listing makes no network calls.
/// </summary>
public sealed class MicrosoftFoundryAuthDisplay : IProviderAuthDisplayContributor
{
    /// <inheritdoc />
    public string ProviderType => MicrosoftFoundryProviderAddContributor.ProviderTypeKey;

    /// <inheritdoc />
    public string Describe(ProviderAuthSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var mode = snapshot.AuthenticationType?.Trim().ToLowerInvariant();
        return mode switch
        {
            "entra-default" or "managed-identity" or "user-assigned-managed-identity" =>
                $"[cyan]{mode} (configured; not validated)[/]",
            "api-key" when !string.IsNullOrWhiteSpace(snapshot.ApiKey) => "[green]api-key (configured; not validated)[/]",
            _ => "[yellow]authentication incomplete[/]"
        };
    }
}
