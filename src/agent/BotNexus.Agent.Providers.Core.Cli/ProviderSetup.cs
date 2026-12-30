using System.Text;

namespace BotNexus.Agent.Providers.Core.Cli;

/// <summary>
/// Prepares a provider-specific setup flow for one provider instance. The CLI host owns the shared
/// steps around it (choosing the provider, offering catalogue models, persisting the provider entry
/// and printing receipts); the setup owns only what is specific to its provider, such as an API-key
/// prompt or an OAuth sign-in.
/// </summary>
public interface IProviderSetup
{
    /// <summary>
    /// Validates what the setup needs before anything is shown (for example a saved identity host)
    /// and starts a session. Returns <see langword="null"/> after writing an operator-facing error,
    /// which ends the command with exit code 1.
    /// </summary>
    /// <param name="request">The instance being configured.</param>
    /// <param name="cancellationToken">Cancels the setup.</param>
    Task<IProviderSetupSession?> BeginAsync(ProviderSetupRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// A provider setup offered by <c>botnexus provider setup</c>: it appears in the interactive
/// provider picker and is selectable with <c>--provider</c>. Discovered in the deployed provider
/// CLI assemblies; adding one requires no change to the CLI host.
/// </summary>
public interface IProviderSetupContributor : IProviderSetup
{
    /// <summary>The provider key the operator selects, which is also the instance name it configures.</summary>
    string ProviderKey { get; }

    /// <summary>The label shown in the interactive provider picker.</summary>
    string DisplayName { get; }

    /// <summary>Ordering key in the picker and in help text; lower values are listed first.</summary>
    int Order { get; }
}

/// <summary>The provider instance a setup is configuring.</summary>
/// <param name="Instance">The provider instance name the configuration is written under.</param>
/// <param name="Home">The BotNexus home directory.</param>
public sealed record ProviderSetupRequest(string Instance, string Home);

/// <summary>
/// One run of a provider setup. The host calls <see cref="ConfigureAsync"/>, persists the returned
/// settings and only then calls <see cref="CommitAsync"/>, so a setup that stages secrets (for
/// example a new sign-in) never replaces working credentials when the configuration write fails.
/// </summary>
public interface IProviderSetupSession
{
    /// <summary>
    /// Runs the provider-specific prompts and sign-in. Returns <see langword="null"/> to abort the
    /// setup after writing an operator-facing message; nothing is persisted and the command exits 1.
    /// </summary>
    /// <param name="cancellationToken">Cancels the setup.</param>
    Task<ProviderSetupResult?> ConfigureAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Persists anything the session staged, after the provider entry has been written. Not called
    /// when the write fails. Persisting is the commit point and must be the last thing it does: it
    /// either persists everything and returns, or throws having persisted nothing, and it never
    /// reports to the operator (the host prints <see cref="ProviderSetupResult.CommitReceipt"/>
    /// afterwards). When it throws, the host restores the entry it wrote, as far as it can, before
    /// the failure propagates, so the configuration does not reference state that was not persisted.
    /// </summary>
    /// <param name="cancellationToken">Cancels the commit.</param>
    Task CommitAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The provider entry values a setup produced. The host writes them, in this order, after
/// <c>enabled</c>: <see cref="ApiKey"/>, the provider type when the launch named one,
/// <see cref="BaseUrl"/>, <see cref="Api"/>, <see cref="DefaultModel"/> and then
/// <see cref="AdditionalSettings"/>.
/// </summary>
/// <param name="ApiKey">The <c>apiKey</c> value, for example a key or an <c>auth:</c> reference.</param>
public sealed record ProviderSetupResult(string ApiKey)
{
    /// <summary>The <c>baseUrl</c> to write; <see langword="null"/> leaves it untouched.</summary>
    public string? BaseUrl { get; init; }

    /// <summary>The <c>api</c> contract to write; <see langword="null"/> leaves it untouched.</summary>
    public string? Api { get; init; }

    /// <summary>
    /// A default model chosen by the setup itself; the host's catalogue picker replaces it when the
    /// operator picks one there.
    /// </summary>
    public string? DefaultModel { get; init; }

    /// <summary>
    /// Whether the host offers the provider's built-in catalogue as default-model choices. A setup
    /// turns this off when the built-in catalogue does not describe what the instance can invoke.
    /// </summary>
    public bool OfferCatalogueModels { get; init; } = true;

    /// <summary>Further provider settings written after the common ones, in insertion order.</summary>
    public ProviderSettings AdditionalSettings { get; init; } = new();

    /// <summary>
    /// Plain text the host prints once <see cref="IProviderSetupSession.CommitAsync"/> has succeeded,
    /// describing what the commit saved; <see langword="null"/> prints nothing. Reporting it from the
    /// host keeps a console failure from being mistaken for a failed commit.
    /// </summary>
    public string? CommitReceipt { get; init; }

    // For an API-key setup ApiKey is the raw key the operator typed, so the generated member
    // printing would leak it into any log line or failure message that formats the result.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"ApiKey = redacted, BaseUrl = {BaseUrl}, Api = {Api}, DefaultModel = {DefaultModel}, ");
        builder.Append($"OfferCatalogueModels = {OfferCatalogueModels}, CommitReceipt = {CommitReceipt}");
        return true;
    }
}

/// <summary>
/// Runs a provider setup through the CLI's shared setup flow. Provider commands use it for aliases
/// such as a sign-in command, so the persistence and receipt path stays the one the wizard uses.
/// </summary>
public interface IProviderSetupLauncher
{
    /// <summary>
    /// Runs <paramref name="launch"/> and returns the process exit code: 0 on success, 1 when the
    /// setup aborted.
    /// </summary>
    /// <param name="launch">The setup to run and the instance it configures.</param>
    /// <param name="cancellationToken">Cancels the setup.</param>
    Task<int> RunAsync(ProviderSetupLaunch launch, CancellationToken cancellationToken);
}

/// <summary>A request to run one provider setup outside the interactive picker.</summary>
/// <param name="Setup">The provider setup to run.</param>
/// <param name="Instance">The provider instance name to configure.</param>
/// <param name="ProviderType">
/// The provider <c>type</c> to record on the instance, so an instance whose name is not the
/// provider key still resolves to its provider.
/// </param>
/// <param name="Home">The BotNexus home directory.</param>
/// <param name="Verbose">Whether to print the saved provider entry afterwards.</param>
public sealed record ProviderSetupLaunch(
    IProviderSetup Setup,
    string Instance,
    string ProviderType,
    string Home,
    bool Verbose);
