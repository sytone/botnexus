using BotNexus.Agent.Providers.Core.Cli;
using Spectre.Console;

namespace BotNexus.Agent.Providers.Copilot.Cli;

/// <summary>
/// Configures a GitHub Copilot provider instance through the GitHub device-code sign-in. The
/// instance is bound to the GitHub host it signed in to (#4789): an explicit <c>--host</c> wins,
/// and a relogin without one reuses the saved host so it cannot silently move to github.com.
/// </summary>
public sealed class CopilotProviderSetup : IProviderSetupContributor
{
    private readonly IOAuthCredentialStore _store;
    private readonly IProviderConfigurationReader _configuration;
    private readonly IProviderCliDisplay _display;
    private readonly string? _requestedHost;
    private readonly Func<CopilotAuthority, CancellationToken, Task<OAuthCredentials?>>? _login;
    private readonly Func<OAuthCredentials, CancellationToken, Task<OAuthCredentials>> _refresh;

    /// <summary>
    /// Creates the setup the interactive wizard offers; it signs in to the instance's saved host,
    /// or github.com when none is saved.
    /// </summary>
    public CopilotProviderSetup(
        IOAuthCredentialStore store,
        IProviderConfigurationReader configuration,
        IProviderCliDisplay display)
        : this(store, configuration, display, requestedHost: null, login: null, refresh: CopilotOAuth.RefreshAsync)
    {
    }

    internal CopilotProviderSetup(
        IOAuthCredentialStore store,
        IProviderConfigurationReader configuration,
        IProviderCliDisplay display,
        string? requestedHost,
        Func<CopilotAuthority, CancellationToken, Task<OAuthCredentials?>>? login,
        Func<OAuthCredentials, CancellationToken, Task<OAuthCredentials>> refresh)
    {
        _store = store;
        _configuration = configuration;
        _display = display;
        _requestedHost = requestedHost;
        _login = login;
        _refresh = refresh;
    }

    /// <inheritdoc />
    public string ProviderKey => CopilotProviderInstance.DefaultKey;

    /// <inheritdoc />
    public string DisplayName => "GitHub Copilot (OAuth — free with GitHub account)";

    /// <inheritdoc />
    public int Order => 10;

    /// <summary>
    /// Returns a setup that signs in to <paramref name="requestedHost"/> instead of the saved host;
    /// <c>provider copilot login --host</c> uses it.
    /// </summary>
    internal CopilotProviderSetup ForHost(string? requestedHost)
        => new(_store, _configuration, _display, requestedHost, _login, _refresh);

    /// <inheritdoc />
    public async Task<IProviderSetupSession?> BeginAsync(ProviderSetupRequest request, CancellationToken cancellationToken)
    {
        var configuration = await _configuration.ReadAsync(request.Home, cancellationToken).ConfigureAwait(false);
        // A sign-in rewrites the entry's type and auth key, so another provider's entry under this
        // name is refused rather than taken over.
        if (configuration.FindProviderKey(request.Instance) is { } existingKey
            && !CopilotProviderInstance.IsCopilotTyped(configuration, existingKey))
        {
            _display.Console.MarkupLine(
                $"[red]Provider '{_display.Safe(existingKey)}' is configured for another provider type. Sign in to Copilot with a different --instance.[/]");
            return null;
        }

        var savedHost = CopilotProviderInstance.ReadHost(
            configuration, CopilotProviderInstance.FindProviderKey(configuration, request.Instance));
        var authority = ResolveLoginAuthority(savedHost, request.Instance, _requestedHost, out var error);
        if (authority is not { } resolved)
        {
            _display.Console.MarkupLine($"[red]{_display.Safe(error ?? "Invalid GitHub host.")}[/]");
            return null;
        }

        return new Session(this, request, resolved, savedHost);
    }

    /// <summary>
    /// #4789: picks the authority a Copilot sign-in targets. An explicit <c>--host</c> wins; without
    /// one, a relogin reuses the host already saved for the instance. Returns
    /// <see langword="null"/> with <paramref name="error"/> set when either value is not a valid
    /// github.com or GHE.com host.
    /// </summary>
    internal static CopilotAuthority? ResolveLoginAuthority(
        string? savedHost, string providerName, string? requestedHost, out string? error)
    {
        error = null;
        var host = !string.IsNullOrWhiteSpace(requestedHost)
            ? requestedHost
            : savedHost;
        if (string.IsNullOrWhiteSpace(host))
            return CopilotAuthority.GitHub;
        if (CopilotAuthority.TryFrom(host, out var authority))
            return authority;

        error = string.IsNullOrWhiteSpace(requestedHost)
            ? $"Provider '{providerName}' has an invalid saved host. Pass --host github.com or --host SUBDOMAIN.ghe.com."
            : "--host must be github.com or SUBDOMAIN.ghe.com (a bare host or an https origin without a path, port or credentials).";
        return null;
    }

    /// <summary>
    /// Signs in and exchanges the GitHub token for a Copilot session on the same authority without
    /// touching <c>auth.json</c>. The session writes the result only after the instance's host
    /// binding is saved, so a failed, abandoned or cancelled relogin (including one aimed at a
    /// different host) cannot replace a working sign-in (#4789).
    /// </summary>
    internal async Task<OAuthCredentials?> SignInAsync(CopilotAuthority authority, CancellationToken cancellationToken)
    {
        if (!authority.IsGitHubDotCom)
            _display.Console.MarkupLine($"[dim]Signing in to {_display.Safe(authority.Value)} (GitHub Enterprise Cloud with data residency).[/]");

        var credentials = _login is null
            ? await RunDeviceFlowWithStatusAsync(authority, cancellationToken).ConfigureAwait(false)
            : await _login(authority, cancellationToken).ConfigureAwait(false);
        if (credentials is null)
        {
            _display.Console.MarkupLine("[red]OAuth flow failed — no credentials received.[/]");
            return null;
        }

        // Exchange for Copilot token to validate and get endpoint
        _display.Console.MarkupLine("[dim]Exchanging token for Copilot access...[/]");
        return await _refresh(credentials, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OAuthCredentials?> RunDeviceFlowWithStatusAsync(CopilotAuthority authority, CancellationToken cancellationToken)
    {
        var console = _display.Console;
        OAuthCredentials? credentials = null;
        await console.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync("Starting GitHub device code flow...", async ctx =>
            {
                credentials = await CopilotOAuth.LoginAsync(
                    authority,
                    onAuth: (verificationUri, userCode) =>
                    {
                        ctx.Status("Waiting for authorization...");
                        ShowDeviceCode(_display, verificationUri, userCode);
                        return Task.CompletedTask;
                    },
                    onProgress: message => ctx.Status(message),
                    ct: cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);

        return credentials;
    }

    /// <summary>
    /// Shows the device-flow verification URL and user code. Both come from the GitHub server, so
    /// they pass through <see cref="IProviderCliDisplay.Safe"/> (no markup, escape sequences or
    /// control characters), and the URL is a terminal link only when it is an absolute https URL.
    /// </summary>
    internal static void ShowDeviceCode(IProviderCliDisplay display, string verificationUri, string? userCode)
    {
        var console = display.Console;
        console.WriteLine();
        console.Write(new Rule("[yellow]GitHub Authorization Required[/]"));
        console.WriteLine();
        var linkable = Uri.TryCreate(verificationUri, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps;
        console.Write(new Text("  1. Open: "));
        console.Write(new Markup(display.Safe(verificationUri), linkable ? new Style(link: parsed?.AbsoluteUri) : Style.Plain));
        console.WriteLine();
        console.MarkupLine($"  2. Enter code: [bold green]{display.Safe(userCode ?? string.Empty)}[/]");
        console.WriteLine();
        console.Write(new Rule());
        console.WriteLine();
    }

    private sealed class Session(
        CopilotProviderSetup setup,
        ProviderSetupRequest request,
        CopilotAuthority authority,
        string? savedHost) : IProviderSetupSession
    {
        private OAuthCredentials? _pending;

        public async Task<ProviderSetupResult?> ConfigureAsync(CancellationToken cancellationToken)
        {
            _pending = await setup.SignInAsync(authority, cancellationToken).ConfigureAwait(false);
            if (_pending is null)
                return null;

            // #4789: bind the instance to the authority it just signed in to. github.com stays
            // absent so legacy configurations keep their exact shape; a previously saved
            // GHE.com host is cleared when the operator explicitly signs in to github.com.
            var settings = new ProviderSettings();
            if (!authority.IsGitHubDotCom)
                settings.Set("host", authority.Value);
            else if (!string.IsNullOrWhiteSpace(savedHost))
                settings.Set("host", (string?)null);

            // #4789: the built-in catalogue describes github.com. A GHE.com tenant's entitlement is
            // only known from live discovery, so no public model is offered as its default.
            if (!authority.IsGitHubDotCom)
                setup._display.Console.MarkupLine("[dim]Skipping default model selection for a GHE.com instance. Run [green]botnexus provider copilot models[/] to list entitled models.[/]\n");

            return new ProviderSetupResult($"auth:{request.Instance}")
            {
                OfferCatalogueModels = authority.IsGitHubDotCom,
                AdditionalSettings = settings,
                CommitReceipt = "OAuth credentials saved to auth.json",
            };
        }

        // #4789: a Copilot sign-in is committed only after its host binding is, so cancelling
        // the wizard or a failed config write leaves the previous working credentials in place. The
        // save is the last step, so a failure here always means nothing was persisted; the host
        // reports the save through the result's commit receipt.
        public async Task CommitAsync(CancellationToken cancellationToken)
        {
            if (_pending is not { } credentials)
                return;

            var record = new OAuthCredentialRecord(
                Type: "oauth",
                Refresh: credentials.RefreshToken,
                Access: credentials.AccessToken,
                ExpiresUnixMs: credentials.ExpiresAt * 1000,
                Endpoint: credentials.ApiEndpoint,
                Host: credentials.Authority is { IsGitHubDotCom: false } signedIn ? signedIn.Value : null);
            await setup._store.SaveAsync(request.Home, request.Instance, record, cancellationToken).ConfigureAwait(false);
        }
    }
}
