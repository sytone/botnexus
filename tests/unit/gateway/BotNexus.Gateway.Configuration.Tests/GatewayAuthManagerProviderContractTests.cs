using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using BotNexus.Agent.Providers.Core.Authentication;
using BotNexus.Agent.Providers.Core;
using BotNexus.Gateway.Abstractions.Providers;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>
/// The gateway's credential manager names no provider: every alias, authority and refresh rule comes
/// from the <see cref="IProviderAuthContributor"/> that claims an instance. These tests drive it with
/// test-owned contributors only, and pin the fail-closed rules for instances that no provider, or
/// more than one provider, claims.
/// </summary>
public sealed class GatewayAuthManagerProviderContractTests
{
    private const long FarFutureUnixMs = 4_102_444_800_000;

    private readonly HookedFileSystem _fileSystem = new();
    private readonly string _authFilePath;

    public GatewayAuthManagerProviderContractTests()
    {
        var root = Path.Combine(Path.GetTempPath(), "botnexus", "gateway-auth-contract-tests");
        _fileSystem.Directory.CreateDirectory(root);
        _authFilePath = Path.Combine(root, "auth.json");
    }

    [Fact]
    public async Task InstanceClaimedByTwoProviders_RefusesEveryCredential()
    {
        WriteAuth(("shared", Token("stored-key")));
        var config = Config(("shared", "fake", null));
        var manager = CreateManager(config, new FakeAuthContributor("fake"), new FakeAuthContributor("fake"));

        var outcome = await manager.ResolveCredentialAsync("shared");

        outcome.Status.ShouldBe(ProviderCredentialStatus.RefreshFailed);
        outcome.FailureClass.ShouldBe("ProviderAuthPolicyConflict");
        (await manager.GetApiKeyAsync("shared")).ShouldBeNull();
        (await manager.CreateExecutionOptionsAsync("shared")).ApiKey.ShouldBe(string.Empty);
    }

    [Fact]
    public void InstanceClaimedByTwoProviders_FailsConfigurationValidation()
    {
        var validator = new ProviderAuthConfigurationValidator(new ProviderAuthPolicyResolver([new FakeAuthContributor("fake"), new FakeAuthContributor("fake")]));

        validator.Validate(null, Config(("shared", "fake", null))).Failures
            .ShouldNotBeNull()
            .ShouldContain("providers.shared is claimed by more than one provider package.");
    }

    [Fact]
    public async Task UnclaimedInstance_UsesItsStoredCredentialAsIs()
    {
        WriteAuth(("plain", Token("stored-key")));
        var manager = CreateManager(Config(("plain", "unclaimed", null)), new FakeAuthContributor("fake"));

        (await manager.GetApiKeyAsync("plain")).ShouldBe("stored-key");
    }

    [Fact]
    public async Task UnclaimedInstanceWithAHost_RefusesItsCredential()
    {
        WriteAuth(("plain", Token("stored-key")));
        var manager = CreateManager(Config(("plain", "unclaimed", "acme.example")), new FakeAuthContributor("fake"));

        var outcome = await manager.ResolveCredentialAsync("plain");

        outcome.Status.ShouldBe(ProviderCredentialStatus.RefreshFailed);
        outcome.FailureClass.ShouldBe("ProviderAuthorityUnsupported");
        outcome.ErrorMessage.ShouldNotBeNull().ShouldNotContain("acme.example");
    }

    [Fact]
    public void UnclaimedInstanceWithAHost_FailsConfigurationValidation()
    {
        var validator = new ProviderAuthConfigurationValidator(new ProviderAuthPolicyResolver([new FakeAuthContributor("fake")]));

        validator.Validate(null, Config(("plain", "unclaimed", "acme.example"))).Failures
            .ShouldNotBeNull()
            .ShouldContain("providers.plain.host is not supported by this provider type.");
    }

    [Fact]
    public async Task UnclaimedExpiredOAuthEntry_IsNeverRefreshedByAnotherProvider()
    {
        var refreshes = 0;
        WriteAuth(("plain", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var manager = CreateManager(Config(("plain", "unclaimed", null)), new FakeAuthContributor("fake", onRefresh: () => refreshes++));

        var outcome = await manager.ResolveCredentialAsync("plain");

        outcome.Status.ShouldBe(ProviderCredentialStatus.RefreshFailed);
        refreshes.ShouldBe(0);
    }

    [Fact]
    public async Task ClaimedExpiredOAuthEntry_RefreshesThroughItsOwnersPolicy()
    {
        var refreshes = 0;
        WriteAuth(("mine", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var manager = CreateManager(Config(("mine", "fake", null)), new FakeAuthContributor("fake", onRefresh: () => refreshes++));

        (await manager.GetApiKeyAsync("mine")).ShouldBe("refreshed-access");
        refreshes.ShouldBe(1);
    }

    [Theory]
    [InlineData("alpha", true)]
    [InlineData("ALPHA", true)]
    [InlineData("BETA", true)]
    [InlineData("gamma", false)]
    public async Task StoredCredential_FollowsOnlyTheAliasesAProviderDeclares(string provider, bool shared)
    {
        WriteAuth(("alpha", Token("alpha-key")));
        var manager = CreateManager(
            Config(("alpha", "fake", null), ("beta", "fake", null)), new FakeAuthContributor("fake", aliases: ["alpha", "beta"]));

        (await manager.GetApiKeyAsync(provider)).ShouldBe(shared ? "alpha-key" : null);
    }

    [Fact]
    public async Task AliasConfiguredForAnotherProvider_IsASeparateInstance()
    {
        WriteAuth(("beta", Token("beta-key")));
        var manager = CreateManager(
            Config(("alpha", "fake", null), ("beta", "other", null)),
            new FakeAuthContributor("fake", aliases: ["alpha", "beta"], tenantBound: true));

        (await manager.GetApiKeyAsync("alpha")).ShouldBeNull();
        (await manager.GetApiKeyAsync("beta")).ShouldBe("beta-key");
    }

    [Fact]
    public async Task AliasSelectingAnUntypedConfiguration_IsOwnedByThatConfigurationsProvider()
    {
        var refreshes = 0;
        WriteAuth(("owned", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var manager = CreateManager(
            Config(("owned", null, null)),
            new FakeAuthContributor("owned", aliases: ["alias", "owned"], onRefresh: () => refreshes++));

        (await manager.GetApiKeyAsync("alias")).ShouldBe("refreshed-access");
        refreshes.ShouldBe(1);
    }

    [Fact]
    public async Task RefusedCredential_WithholdsEvenACallerSuppliedKey()
    {
        WriteAuth(("plain", Token("stored-key")));
        var manager = CreateManager(Config(("plain", "unclaimed", "acme.example")), new FakeAuthContributor("fake"));

        var options = await manager.CreateExecutionOptionsAsync("plain", new ProviderExecutionOptions { ApiKey = "caller-key" });

        options.ApiKey.ShouldBe(string.Empty);
    }

    [Fact]
    public async Task PolicyDenyingAmbientCredentials_KeepsTheBlankSentinelWhenNothingIsStored()
    {
        WriteAuth();
        var manager = CreateManager(Config(("bound", "fake", null)), new FakeAuthContributor("fake", tenantBound: true));

        (await manager.CreateExecutionOptionsAsync("bound")).ApiKey.ShouldBe(string.Empty);
    }

    [Fact]
    public async Task PolicyDenyingAmbientCredentials_WithholdsACallerSuppliedKeyWhenNothingIsStored()
    {
        WriteAuth();
        var manager = CreateManager(Config(("bound", "fake", null)), new FakeAuthContributor("fake", tenantBound: true));

        var options = await manager.CreateExecutionOptionsAsync("bound", new ProviderExecutionOptions { ApiKey = "caller-key" });

        options.ApiKey.ShouldBe(string.Empty);
    }

    [Theory]
    [InlineData("mine")]
    [InlineData("theirs")]
    [InlineData("unowned")]
    public async Task CallerMetadata_IsKeptExceptTheKeysAnyProviderReserves(string instance)
    {
        WriteAuth(("mine", Token("stored-key")), ("theirs", Token("their-key")), ("unowned", Token("plain-key")));
        var binding = new ProviderExecutionBinding(new Dictionary<string, object> { ["fake.scope"] = "bound" }, WithholdCredential: false);
        var manager = CreateManager(
            Config(("mine", "fake", null), ("theirs", "other", null)),
            new FakeAuthContributor("fake", binding: binding, metadataKeys: ["fake.scope", "fake.authority"]),
            new FakeAuthContributor("other", metadataKeys: ["other.scope"]));

        var options = await manager.CreateExecutionOptionsAsync(instance, new ProviderExecutionOptions
        {
            Metadata = new Dictionary<string, object>
            {
                ["user_id"] = "user-1", ["fake.scope"] = "stale", ["fake.authority"] = "stale", ["other.scope"] = "stale",
            },
        });

        var metadata = options.Metadata.ShouldNotBeNull();
        metadata["user_id"].ShouldBe("user-1");
        metadata.ContainsKey("fake.authority").ShouldBeFalse();
        metadata.ContainsKey("other.scope").ShouldBeFalse();
        if (instance == "mine")
            metadata["fake.scope"].ShouldBe("bound");
        else
            metadata.ContainsKey("fake.scope").ShouldBeFalse();
    }

    [Fact]
    public async Task CallerMetadata_IsKeptWhenTheKeyIsWithheldAfterAReload()
    {
        WriteAuth(("mine", Token("stored-key")));
        var monitor = new MutableOptionsMonitor(Config(("mine", "fake", null)));
        var binding = new ProviderExecutionBinding(new Dictionary<string, object> { ["fake.scope"] = "bound" }, WithholdCredential: false);
        var manager = CreateManager(
            monitor,
            new FakeAuthContributor("fake", binding: binding, onBindExecution: () => monitor.CurrentValue = Config(("mine", "fake2", null))),
            new FakeAuthContributor("fake2"));

        var options = await manager.CreateExecutionOptionsAsync("mine", new ProviderExecutionOptions
        {
            Metadata = new Dictionary<string, object> { ["user_id"] = "user-1", ["fake.scope"] = "stale" },
        });

        options.ApiKey.ShouldBe(string.Empty);
        var metadata = options.Metadata.ShouldNotBeNull();
        metadata["user_id"].ShouldBe("user-1");
        metadata["fake.scope"].ShouldBe("bound");
    }

    [Theory]
    [InlineData(false, 0, "current-access")]
    [InlineData(true, 1, "refreshed-access")]
    public async Task OAuthEntryWithoutAnEndpoint_IsRefreshedOnlyWhenItsOwnerRequiresOne(
        bool requiresEndpoint, int expectedRefreshes, string expectedKey)
    {
        var refreshes = 0;
        WriteAuth(("mine", new { type = "oauth", refresh = "refresh-token", access = "current-access", expires = FarFutureUnixMs }));
        var manager = CreateManager(
            Config(("mine", "fake", null)),
            new FakeAuthContributor("fake", onRefresh: () => refreshes++, requiresEndpoint: requiresEndpoint));

        (await manager.GetApiKeyAsync("mine")).ShouldBe(expectedKey);
        refreshes.ShouldBe(expectedRefreshes);
    }

    [Fact]
    public async Task ConfigurationReloadedDuringAFailedRefresh_FallsBackOnlyToTheCurrentDeclaration()
    {
        WriteAuth(("mine", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var monitor = new MutableOptionsMonitor(new PlatformConfig
        {
            Providers = new() { ["mine"] = new ProviderConfig { Type = "fake", ApiKey = "retired-key" } },
        });
        var manager = CreateManager(
            monitor,
            new FakeAuthContributor(
                "fake",
                onRefresh: () => monitor.CurrentValue = new PlatformConfig
                {
                    Providers = new() { ["mine"] = new ProviderConfig { Type = "fake" } },
                },
                failRefresh: true));

        (await manager.GetApiKeyAsync("mine")).ShouldBeNull();
    }

    [Fact]
    public async Task AccountDiscovery_PresentsTheTokenTheOwningPolicyChooses()
    {
        WriteAuth(("mine", new { type = "oauth", refresh = "account-refresh", access = "current-access", expires = FarFutureUnixMs }));
        var manager = CreateManager(
            Config(("mine", "fake", null)),
            new FakeAuthContributor("fake", attributesAccount: true, accountToken: credential => credential.Access));
        var generation = manager.ResolveAccountCredential("mine").ShouldNotBeNull().Generation;

        (await manager.GetAccountOAuthTokenAsync("mine")).ShouldBe("current-access");

        WriteAuth(("mine", new { type = "oauth", refresh = "account-refresh", access = "rotated-access", expires = FarFutureUnixMs }));
        manager.ResolveAccountCredential("mine").ShouldNotBeNull().Generation.ShouldNotBe(generation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AccountDiscovery_NeverExposesACredentialTheOwnerRefuses(bool refused)
    {
        WriteAuth(("mine", new { type = "oauth", refresh = "account-refresh", access = "current-access", expires = FarFutureUnixMs }));
        var manager = CreateManager(
            Config(("mine", "fake", null)),
            new FakeAuthContributor("fake", rejects: () => refused, attributesAccount: true));

        var account = manager.ResolveAccountCredential("mine");
        var token = await manager.GetAccountOAuthTokenAsync("mine");

        if (refused)
        {
            account.ShouldBeNull();
            token.ShouldBeNull();
        }
        else
        {
            account.ShouldNotBeNull().Provider.ShouldBe("fake");
            token.ShouldBe("account-refresh");
        }
    }

    [Fact]
    public async Task RefreshThatSucceedsAfterThePolicyStartsRefusing_ReturnsNoKey()
    {
        var refusing = false;
        WriteAuth(("mine", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var manager = CreateManager(
            Config(("mine", "fake", null)),
            new FakeAuthContributor("fake", onRefresh: () => refusing = true, rejects: () => refusing));

        var outcome = await manager.ResolveCredentialAsync("mine");

        outcome.Status.ShouldBe(ProviderCredentialStatus.RefreshFailed);
        outcome.FailureClass.ShouldBe("FakeRefused");
        (await manager.GetApiKeyAsync("mine")).ShouldBeNull();
    }

    [Theory]
    [InlineData("declaration", false)]
    [InlineData("declaration-in-place", false)]
    [InlineData("owner", false)]
    [InlineData("alias", false)]
    [InlineData("declaration", true)]
    [InlineData("owner", true)]
    public async Task RefreshThatSucceedsAfterTheInstanceWasReconfigured_IsNeverReleased(string change, bool duringObserver)
    {
        WriteAuth(
            ("old", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }),
            ("new", Token("new-key")));
        // "alias" resolves `mine` through the configuration of its declared alias `shared`.
        var configKey = change == "alias" ? "shared" : "mine";
        var monitor = new MutableOptionsMonitor(new PlatformConfig
        {
            Providers = new() { [configKey] = new ProviderConfig { Type = "fake", ApiKey = "auth:old" } },
        });
        void Reconfigure()
        {
            switch (change)
            {
                case "declaration-in-place":
                    monitor.CurrentValue.Providers.ShouldNotBeNull()[configKey].ApiKey = "auth:new";
                    break;
                case "alias":
                    monitor.CurrentValue = new PlatformConfig
                    {
                        Providers = new() { [configKey] = new ProviderConfig { Type = "other", ApiKey = "auth:old" } },
                    };
                    break;
                default:
                    monitor.CurrentValue = new PlatformConfig
                    {
                        Providers = new()
                        {
                            [configKey] = change == "declaration"
                                ? new ProviderConfig { Type = "fake", ApiKey = "auth:new" }
                                : new ProviderConfig { Type = "fake2", ApiKey = "auth:old" },
                        },
                    };
                    break;
            }
        }

        var manager = CreateManager(
            monitor,
            duringObserver ? new SuspendingObserver(Reconfigure) : NullProviderHealthObserver.Instance,
            new FakeAuthContributor("fake", aliases: ["mine", "shared"], onRefresh: duringObserver ? null : Reconfigure),
            new FakeAuthContributor("fake2"));

        var outcome = await manager.ResolveCredentialAsync("mine");

        outcome.Status.ShouldBe(ProviderCredentialStatus.RefreshFailed);
        outcome.FailureClass.ShouldBe("ProviderConfigurationChanged");
        // A change during the exchange stops the save; one during the observer's report comes after
        // the save, which is still valid for the refreshed entry's own key, and stops only the release.
        if (duringObserver)
            _fileSystem.File.ReadAllText(_authFilePath).ShouldContain("refreshed-access");
        else
            _fileSystem.File.ReadAllText(_authFilePath).ShouldNotContain("refreshed-access");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshThroughAReferenceWhoseAliasWasReassigned_IsNeverReleased(bool duringObserver)
    {
        WriteAuth(("target", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var monitor = new MutableOptionsMonitor(new PlatformConfig
        {
            Providers = new()
            {
                ["work"] = new ProviderConfig { Type = "fake", ApiKey = "auth:alias" },
                ["alias"] = new ProviderConfig { Type = "fake" },
            },
        });
        void Reassign() => monitor.CurrentValue = new PlatformConfig
        {
            Providers = new()
            {
                ["work"] = new ProviderConfig { Type = "fake", ApiKey = "auth:alias" },
                ["alias"] = new ProviderConfig { Type = "fake2" },
            },
        };
        var manager = CreateManager(
            monitor,
            duringObserver ? new SuspendingObserver(Reassign) : NullProviderHealthObserver.Instance,
            new FakeAuthContributor("fake", aliases: ["alias", "target"], onRefresh: duringObserver ? null : Reassign),
            new FakeAuthContributor("fake2"));

        var outcome = await manager.ResolveCredentialAsync("work");

        outcome.FailureClass.ShouldBe("ProviderConfigurationChanged");
        // The reference now names an entry with no credential behind it: the blank declaration sentinel.
        (await manager.GetApiKeyAsync("work")).ShouldBe(string.Empty);
    }

    [Fact]
    public async Task RefreshWhoseSaveLosesToARotationAfterTheInstanceWasReconfigured_IsNeverReleased()
    {
        WriteAuth(("mine", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var monitor = new MutableOptionsMonitor(Config(("mine", "fake", null)));
        // The reconfiguration and a concurrent login land after the exchange and before the save, as
        // when the replacement waits on the auth file while the configuration reloads.
        void ReconfigureAndRotate()
        {
            monitor.CurrentValue = Config(("mine", "fake2", null));
            WriteAuth(("mine", Token("rotated-key")));
        }

        var manager = CreateManager(
            monitor,
            new FakeAuthContributor("fake", onRefresh: () => _fileSystem.OnNextStat = ReconfigureAndRotate),
            new FakeAuthContributor("fake2"));

        var outcome = await manager.ResolveCredentialAsync("mine");

        outcome.FailureClass.ShouldBe("ProviderConfigurationChanged");
        outcome.ApiKey.ShouldBeNull();
        _fileSystem.File.ReadAllText(_authFilePath).ShouldContain("rotated-key");
    }

    [Fact]
    public async Task RefreshWhoseSaveLosesToAConcurrentSignIn_ReleasesTheNewSignInNotTheSupersededRefresh()
    {
        WriteAuth(("mine", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        // The sign-in lands after the exchange and before the save, so the refreshed token belongs to the replaced account.
        var manager = CreateManager(
            Config(("mine", "fake", null)),
            new FakeAuthContributor("fake", onRefresh: () => _fileSystem.OnNextStat = () => WriteAuth(("mine", Token("signed-in-key")))));

        var outcome = await manager.ResolveCredentialAsync("mine");

        outcome.ApiKey.ShouldBe("signed-in-key");
        _fileSystem.File.ReadAllText(_authFilePath).ShouldNotContain("refreshed-access");
    }

    [Theory]
    [InlineData("account")]
    [InlineData("endpoint")]
    [InlineData("credential")]
    public async Task ReconfigurationWhileTheAuthFileIsRead_NeverPairsTheOldOwnerWithTheNewCredential(string read)
    {
        WriteAuth(("mine", Token("old-key")));
        var monitor = new HookedOptionsMonitor(Config(("mine", "fake", null)));
        var manager = CreateManager(
            monitor,
            new FakeAuthContributor("fake", attributesAccount: true),
            new FakeAuthContributor("fake2", attributesAccount: true));
        // The owner and the stored credential change together right after the context is read, as when
        // the configuration reloads while the auth-file read blocks.
        monitor.OnNextRead = () =>
        {
            monitor.Value = Config(("mine", "fake2", null));
            WriteAuth(("mine", new { type = "token", access = "rotated-key", expires = FarFutureUnixMs, endpoint = "https://rotated.example" }));
        };

        switch (read)
        {
            case "account":
                manager.ResolveAccountCredential("mine").ShouldBeNull();
                break;
            case "endpoint":
                manager.GetApiEndpoint("mine").ShouldBeNull();
                break;
            default:
                var outcome = await manager.ResolveCredentialAsync("mine");
                outcome.ApiKey.ShouldBeNull();
                outcome.FailureClass.ShouldBe("ProviderConfigurationChanged");
                break;
        }
    }

    [Theory]
    [InlineData("account")]
    [InlineData("endpoint")]
    [InlineData("credential")]
    public async Task HostOnlyReloadWhileTheAuthFileIsRead_NeverPairsTheNewTenantWithTheOldCredential(string read)
    {
        WriteAuth(("mine", new { type = "token", access = "acme-key", expires = FarFutureUnixMs, endpoint = "https://acme.example" }));
        var monitor = new HookedOptionsMonitor(Config(("mine", "fake", "acme.ghe.com")));
        var manager = CreateManager(monitor, new FakeAuthContributor("fake", attributesAccount: true));
        // Same owner, keys and declaration: only the provider-facing host moves to another tenant.
        monitor.OnNextRead = () => monitor.Value = Config(("mine", "fake", "contoso.ghe.com"));

        switch (read)
        {
            case "account":
                manager.ResolveAccountCredential("mine").ShouldBeNull();
                break;
            case "endpoint":
                manager.GetApiEndpoint("mine").ShouldBeNull();
                break;
            default:
                var outcome = await manager.ResolveCredentialAsync("mine");
                outcome.ApiKey.ShouldBeNull();
                outcome.FailureClass.ShouldBe("ProviderConfigurationChanged");
                break;
        }
    }

    [Fact]
    public async Task ReloadWhileTheRefreshedCredentialIsBeingPersisted_PersistsAndReleasesNothing()
    {
        WriteAuth(("mine", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var monitor = new MutableOptionsMonitor(Config(("mine", "fake", null)));
        // The reload lands while the replacement holds the store lock and re-reads the auth file, after
        // every check made before the replacement began.
        var manager = CreateManager(
            monitor,
            NullProviderHealthObserver.Instance,
            new FakeAuthContributor("fake", onRefresh: () => _fileSystem.OnNextStat = () => monitor.CurrentValue = Config(("mine", "fake2", null))),
            new FakeAuthContributor("fake2"));

        var outcome = await manager.ResolveCredentialAsync("mine");

        outcome.ApiKey.ShouldBeNull();
        outcome.FailureClass.ShouldBe("ProviderConfigurationChanged");
        _fileSystem.File.ReadAllText(_authFilePath).ShouldNotContain("refreshed-access");
    }

    [Fact]
    public async Task ReloadDuringTheWriteOfARefreshedCredential_ReleasesNothingAndKeepsTheSignInBoundToItsOwnKey()
    {
        WriteAuth(("mine", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var monitor = new MutableOptionsMonitor(Config(("mine", "fake", null)));
        // The new owner refuses the stored sign-in, standing in for an authority it does not accept.
        var manager = CreateManager(
            monitor,
            NullProviderHealthObserver.Instance,
            new FakeAuthContributor("fake", onRefresh: () => _fileSystem.AfterNextWrite = () => monitor.CurrentValue = Config(("mine", "fake2", null))),
            new FakeAuthContributor("fake2", rejects: () => true));

        var outcome = await manager.ResolveCredentialAsync("mine");

        outcome.ApiKey.ShouldBeNull();
        outcome.FailureClass.ShouldBe("ProviderConfigurationChanged");
        // The write already landed: it is the same sign-in (same refresh credential) the key held
        // before, and the new owner binds it under its own rules before anything is sent.
        var persisted = _fileSystem.File.ReadAllText(_authFilePath);
        persisted.ShouldContain("refreshed-access");
        persisted.ShouldContain("refresh-token");
        (await manager.GetApiKeyAsync("mine")).ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReloadWhileThePolicyBindsTheSelection_ReleasesNoKey(bool stored)
    {
        if (stored)
            WriteAuth(("mine", Token("stored-key")));
        var monitor = new MutableOptionsMonitor(new PlatformConfig
        {
            Providers = new() { ["mine"] = new ProviderConfig { Type = "fake", ApiKey = stored ? null : "declared-key" } },
        });
        var reloaded = false;
        var manager = CreateManager(
            monitor,
            new FakeAuthContributor("fake", rejects: () =>
            {
                if (!reloaded)
                {
                    reloaded = true;
                    monitor.CurrentValue = new PlatformConfig
                    {
                        Providers = new() { ["mine"] = new ProviderConfig { Type = "fake2", ApiKey = stored ? null : "declared-key" } },
                    };
                }

                return false;
            }),
            new FakeAuthContributor("fake2"));

        (await manager.GetApiKeyAsync("mine")).ShouldBeNull();
    }

    [Theory]
    [InlineData("type", true)]
    [InlineData("type", false)]
    [InlineData("declaration", false)]
    public async Task InPlaceChangeWhileThePolicyBindsTheSelection_ReleasesNoKey(string change, bool stored)
    {
        if (stored)
            WriteAuth(("mine", Token("stored-key")));
        var selected = new ProviderConfig { Type = "fake", ApiKey = stored ? null : "declared-key" };
        var monitor = new MutableOptionsMonitor(new PlatformConfig { Providers = new() { ["mine"] = selected } });
        var changed = false;
        var manager = CreateManager(
            monitor,
            new FakeAuthContributor("fake", rejects: () =>
            {
                if (!changed)
                {
                    changed = true;
                    if (change == "type")
                        selected.Type = "fake2";
                    else
                        selected.ApiKey = "replacement-key";
                }

                return false;
            }),
            new FakeAuthContributor("fake2"));

        (await manager.GetApiKeyAsync("mine")).ShouldBeNull();
    }

    [Fact]
    public async Task InPlaceRetypeOfAnAliasWhileThePolicyBindsTheSelection_ReleasesNoKey()
    {
        WriteAuth(("beta", Token("beta-key")));
        var alias = new ProviderConfig { Type = "fake" };
        var monitor = new MutableOptionsMonitor(new PlatformConfig
        {
            Providers = new() { ["alpha"] = new ProviderConfig { Type = "fake" }, ["beta"] = alias },
        });
        var changed = false;
        var manager = CreateManager(
            monitor,
            new FakeAuthContributor("fake", aliases: ["alpha", "beta"], rejects: () =>
            {
                if (!changed)
                {
                    changed = true;
                    alias.Type = "other";
                }

                return false;
            }),
            new FakeAuthContributor("other"));

        (await manager.GetApiKeyAsync("alpha")).ShouldBeNull();
    }

    [Fact]
    public async Task ReloadAfterTheExecutionKeyIsSelected_WithholdsTheKeyAndTheAttribution()
    {
        WriteAuth(("mine", Token("stored-key")));
        var monitor = new MutableOptionsMonitor(Config(("mine", "fake", null)));
        var manager = CreateManager(
            monitor,
            NullProviderHealthObserver.Instance,
            new FakeAuthContributor("fake", attributesAccount: true, onBindExecution: () => monitor.CurrentValue = Config(("mine", "fake2", null))),
            new FakeAuthContributor("fake2", attributesAccount: true));

        var options = await manager.CreateExecutionOptionsAsync("mine");

        options.ApiKey.ShouldBe(string.Empty);
        options.AccountIdentity.ShouldBeNull();
    }

    [Fact]
    public async Task ExecutionKeyWithNoReload_IsReleasedUnderTheSelectingContext()
    {
        WriteAuth(("mine", Token("stored-key")));
        var manager = CreateManager(new MutableOptionsMonitor(Config(("mine", "fake", null))), NullProviderHealthObserver.Instance,
            new FakeAuthContributor("fake", attributesAccount: true));

        (await manager.CreateExecutionOptionsAsync("mine")).ApiKey.ShouldBe("stored-key");
    }

    [Fact]
    public async Task AliasToAKeyItsProviderDoesNotClaim_NeverReadsTheProvidersCredential()
    {
        WriteAuth(("alpha", Token("alpha-key")));
        var manager = CreateManager(
            new PlatformConfig(),
            new FakeAuthContributor("alpha", aliases: ["alpha", "beta"], claimKeys: ["alpha"], attributesAccount: true));

        (await manager.GetApiKeyAsync("alpha")).ShouldBe("alpha-key");
        (await manager.GetApiKeyAsync("beta")).ShouldBeNull();
        manager.ResolveAccountCredential("beta").ShouldBeNull();
    }

    [Fact]
    public async Task AliasToAnUnconfiguredKeyAnotherProviderAlsoClaims_IsNotFollowed()
    {
        WriteAuth(("alpha", Token("alpha-key")));
        var manager = CreateManager(
            new PlatformConfig(),
            new FakeAuthContributor("alpha", aliases: ["alpha", "beta"]),
            new FakeAuthContributor("alpha", claimKeys: ["alpha"]));

        (await manager.ResolveCredentialAsync("alpha")).FailureClass.ShouldBe("ProviderAuthPolicyConflict");
        (await manager.GetApiKeyAsync("beta")).ShouldBeNull();
    }

    [Fact]
    public async Task SuccessfulRefresh_IsReportedOnceAfterItIsPersisted()
    {
        WriteAuth(("mine", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var observer = new RecordingObserver(() => _fileSystem.File.ReadAllText(_authFilePath).Contains("refreshed-access"));
        var manager = CreateManager(new MutableOptionsMonitor(Config(("mine", "fake", null))), observer, new FakeAuthContributor("fake"));

        (await manager.GetApiKeyAsync("mine")).ShouldBe("refreshed-access");

        observer.Reports.ShouldBe([(ProviderCredentialStatus.Resolved, true)]);
    }

    [Fact]
    public async Task RefreshThatIsRefusedOrNotSaved_IsNeverReportedAsARecovery()
    {
        var refusing = false;
        WriteAuth(("refused", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }),
            ("unsaved", new { type = "oauth", refresh = "refresh-token", access = "stale", expires = 1L }));
        var observer = new RecordingObserver(() => false);
        var manager = CreateManager(
            new MutableOptionsMonitor(Config(("refused", "fake", null), ("unsaved", "other", null))),
            observer,
            new FakeAuthContributor("fake", onRefresh: () => refusing = true, rejects: () => refusing),
            new FakeAuthContributor("other", onRefresh: () => _fileSystem.File.SetAttributes(_authFilePath, FileAttributes.ReadOnly)));

        (await manager.ResolveCredentialAsync("refused")).FailureClass.ShouldBe("FakeRefused");
        (await manager.ResolveCredentialAsync("unsaved")).Status.ShouldBe(ProviderCredentialStatus.RefreshFailed);

        observer.Reports.ShouldBe([(ProviderCredentialStatus.RefreshFailed, false)]);
    }

    [Fact]
    public void DisabledInstanceWithAHost_IsValidatedOnlyOnceEnabled()
    {
        var validator = new ProviderAuthConfigurationValidator(new ProviderAuthPolicyResolver([new FakeAuthContributor("fake")]));
        var config = new PlatformConfig
        {
            Providers = new() { ["plain"] = new ProviderConfig { Type = "unclaimed", Host = "acme.example", Enabled = false } },
        };

        validator.Validate(null, config).Succeeded.ShouldBeTrue();
    }

    [Fact]
    public async Task AliasWhoseTargetAnotherProviderAlsoClaims_IsNotFollowed()
    {
        WriteAuth(("alpha", Token("alpha-key")));
        var manager = CreateManager(
            Config(("alpha", "fake", null)),
            new FakeAuthContributor("fake", aliases: ["alpha", "beta"]),
            new FakeAuthContributor("fake", claimKeys: ["alpha"]));

        (await manager.GetApiKeyAsync("beta")).ShouldBeNull();
        (await manager.ResolveCredentialAsync("alpha")).FailureClass.ShouldBe("ProviderAuthPolicyConflict");
    }

    private GatewayAuthManager CreateManager(PlatformConfig config, params IProviderAuthContributor[] contributors)
        => CreateManager(new MutableOptionsMonitor(config), contributors);

    private GatewayAuthManager CreateManager(IOptionsMonitor<PlatformConfig> monitor, params IProviderAuthContributor[] contributors)
        => CreateManager(monitor, NullProviderHealthObserver.Instance, contributors);

    private GatewayAuthManager CreateManager(
        IOptionsMonitor<PlatformConfig> monitor, IProviderHealthObserver observer, params IProviderAuthContributor[] contributors)
        => new(
            monitor,
            NullLogger<GatewayAuthManager>.Instance,
            _fileSystem,
            contributors,
            observer,
            new AuthFilePaths(_authFilePath, _authFilePath + ".legacy-absent"));

    private static PlatformConfig Config(params (string Name, string? Type, string? Host)[] instances)
        => new()
        {
            Providers = instances.ToDictionary(
                i => i.Name,
                i => new ProviderConfig { Type = i.Type, Host = i.Host },
                StringComparer.OrdinalIgnoreCase)
        };

    private static object Token(string access) => new { type = "token", access, expires = FarFutureUnixMs };

    private void WriteAuth(params (string Key, object Entry)[] entries)
        => _fileSystem.File.WriteAllText(_authFilePath, JsonSerializer.Serialize(entries.ToDictionary(e => e.Key, e => e.Entry)));

    private sealed class FakeAuthContributor(
        string providerType,
        string[]? aliases = null,
        bool tenantBound = false,
        Action? onRefresh = null,
        bool requiresEndpoint = false,
        bool failRefresh = false,
        Func<bool>? rejects = null,
        bool attributesAccount = false,
        string[]? claimKeys = null,
        Action? onBindExecution = null,
        ProviderExecutionBinding? binding = null,
        Func<StoredProviderCredential, string>? accountToken = null,
        string[]? metadataKeys = null) : IProviderAuthContributor
    {
        public IReadOnlyCollection<string> ExecutionMetadataKeys => metadataKeys ?? [];

        public IReadOnlyList<string> GetEquivalentInstanceKeys(string instanceKey)
            => aliases is not null && aliases.Contains(instanceKey, StringComparer.OrdinalIgnoreCase) ? aliases : [];

        public IProviderAuthPolicy? GetPolicy(ProviderAuthInstance instance)
            => string.Equals(instance.ProviderType, providerType, StringComparison.OrdinalIgnoreCase)
                && (claimKeys is null || claimKeys.Contains(instance.Key, StringComparer.OrdinalIgnoreCase))
                ? new FakePolicy(tenantBound, onRefresh, requiresEndpoint, failRefresh, rejects, attributesAccount ? providerType : null, onBindExecution, binding, accountToken)
                : null;
    }

    private sealed class FakePolicy(
        bool tenantBound,
        Action? onRefresh,
        bool requiresEndpoint,
        bool failRefresh,
        Func<bool>? rejects,
        string? accountProvider,
        Action? onBindExecution,
        ProviderExecutionBinding? binding,
        Func<StoredProviderCredential, string>? accountToken) : IProviderAuthPolicy
    {
        public bool AllowsAmbientCredentials => !tenantBound;
        public bool NeedsRefresh(StoredProviderCredential credential, DateTimeOffset now)
            => credential.IsNearExpiry(now) || (requiresEndpoint && credential.IsOAuth && string.IsNullOrWhiteSpace(credential.Endpoint));
        public ProviderExecutionRoute? DescribeExecution(StoredProviderCredential credential) => null;
        public ProviderCredentialRejection? Bind(StoredProviderCredential? credential)
            => rejects?.Invoke() == true ? new ProviderCredentialRejection("FakeRefused", "Refused.", "Fix it.") : null;
        public string? ResolveApiEndpoint(StoredProviderCredential? credential) => credential?.Endpoint;

        public Task<StoredProviderCredential> RefreshAsync(StoredProviderCredential credential, CancellationToken cancellationToken)
        {
            onRefresh?.Invoke();
            if (failRefresh)
                return Task.FromException<StoredProviderCredential>(new InvalidOperationException("refresh failed"));
            return Task.FromResult(credential with { Access = "refreshed-access", ExpiresAtUnixMs = FarFutureUnixMs });
        }

        public ProviderAccountScope? BindAccount(ProviderAccountEvidence evidence)
            => accountProvider is null ? null : new ProviderAccountScope(
                accountProvider, "account", null, (accountToken ?? (credential => credential.Refresh))(evidence.Credential));
        public ProviderExecutionBinding BindExecution(ProviderExecutionEvidence evidence)
        {
            onBindExecution?.Invoke();
            return binding ?? ProviderExecutionBinding.Unchanged;
        }
        public IReadOnlyList<string> ValidateConfiguration(string configurationPath) => [];
    }

    // Reports success only after yielding, as an observer publishing an event would, and reconfigures then.
    private sealed class SuspendingObserver(Action onSuccess) : IProviderHealthObserver
    {
        public async Task RecordAsync(string providerId, ProviderCredentialOutcome outcome, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (outcome.Status == ProviderCredentialStatus.Resolved)
                onSuccess();
        }
    }

    // Records each reported outcome with whether the refreshed credential had been saved by then.
    private sealed class RecordingObserver(Func<bool> persisted) : IProviderHealthObserver
    {
        public List<(ProviderCredentialStatus Status, bool Persisted)> Reports { get; } = [];

        public Task RecordAsync(string providerId, ProviderCredentialOutcome outcome, CancellationToken cancellationToken = default)
        {
            Reports.Add((outcome.Status, persisted()));
            return Task.CompletedTask;
        }
    }

    private sealed class MutableOptionsMonitor(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        public PlatformConfig CurrentValue { get; set; } = value;
        public PlatformConfig Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PlatformConfig, string?> listener) => null;
    }

    // Runs a one-shot hook after handing out the configuration it was asked for, so a change lands
    // between a read of the configuration and whatever the caller does next.
    private sealed class HookedOptionsMonitor(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        public PlatformConfig Value { get; set; } = value;
        public Action? OnNextRead { get; set; }

        public PlatformConfig CurrentValue
        {
            get
            {
                var current = Value;
                var hook = OnNextRead;
                OnNextRead = null;
                hook?.Invoke();
                return current;
            }
        }

        public PlatformConfig Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PlatformConfig, string?> listener) => null;
    }

    // Runs a one-shot hook whenever the auth file is next stat-ed, which the store does at the start of
    // every load, so a configuration change lands while the store holds its lock and re-reads the file.
    private sealed class HookedFileSystem : MockFileSystem
    {
        private readonly HookedFileInfoFactory _fileInfo;
        private readonly HookedFile _file;

        public HookedFileSystem()
        {
            _fileInfo = new HookedFileInfoFactory(this, base.FileInfo);
            _file = new HookedFile(this);
        }

        public Action? OnNextStat { get; set; }

        // Runs once right after the next whole-file swap, while the writer still holds its lock.
        public Action? AfterNextWrite { get; set; }

        public override IFileInfoFactory FileInfo => _fileInfo;

        public override IFile File => _file;

        private sealed class HookedFile(HookedFileSystem owner) : MockFile(owner)
        {
            public override void Replace(string sourceFileName, string destinationFileName, string? destinationBackupFileName, bool ignoreMetadataErrors)
            {
                base.Replace(sourceFileName, destinationFileName, destinationBackupFileName, ignoreMetadataErrors);
                RunHook();
            }

            public override void Move(string sourceFileName, string destFileName)
            {
                base.Move(sourceFileName, destFileName);
                RunHook();
            }

            private void RunHook()
            {
                var hook = owner.AfterNextWrite;
                owner.AfterNextWrite = null;
                hook?.Invoke();
            }
        }

        private sealed class HookedFileInfoFactory(HookedFileSystem owner, IFileInfoFactory inner) : IFileInfoFactory
        {
            public IFileSystem FileSystem => owner;

            public IFileInfo New(string fileName)
            {
                var hook = owner.OnNextStat;
                owner.OnNextStat = null;
                hook?.Invoke();
                return inner.New(fileName);
            }

            public IFileInfo? Wrap(FileInfo? fileInfo) => inner.Wrap(fileInfo);
        }
    }
}
