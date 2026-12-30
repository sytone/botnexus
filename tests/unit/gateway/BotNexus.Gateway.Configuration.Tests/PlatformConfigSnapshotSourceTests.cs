using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>
/// Pins the per-operation configuration snapshot: one read per snapshot, a generation that only moves
/// forward, and currency that can be scoped to the provider instance an operation depends on.
/// </summary>
public sealed class PlatformConfigSnapshotSourceTests
{
    [Fact]
    public void Current_ReadsTheMonitorOnceAndKeepsThatConfiguration()
    {
        var first = Providers(("copilot", "old"));
        var monitor = Substitute.For<IOptionsMonitor<PlatformConfig>>();
        monitor.CurrentValue.Returns(first, Providers(("copilot", "new")));
        using var source = new PlatformConfigSnapshotSource(monitor);

        var snapshot = source.Current;

        snapshot.Config.ShouldBeSameAs(first);
        _ = monitor.Received(1).CurrentValue;
    }

    [Fact]
    public void IsCurrent_WithoutAReload_IsTrueAndSnapshotsShareTheGeneration()
    {
        var monitor = new ReloadingMonitor(Providers(("copilot", "key")));
        using var source = new PlatformConfigSnapshotSource(monitor);

        var snapshot = source.Current;

        source.IsCurrent(snapshot).ShouldBeTrue();
        source.Current.Generation.ShouldBe(snapshot.Generation);
    }

    [Fact]
    public void IsCurrent_AReloadAdvancesTheGeneration_AndTheEarlierSnapshotIsStale()
    {
        var monitor = new ReloadingMonitor(Providers(("copilot", "key")));
        using var source = new PlatformConfigSnapshotSource(monitor);
        var snapshot = source.Current;

        monitor.Reload(Providers(("copilot", "key")));

        source.IsCurrent(snapshot).ShouldBeFalse();
        var next = source.Current;
        next.Generation.ShouldBeGreaterThan(snapshot.Generation);
        source.IsCurrent(next).ShouldBeTrue();
    }

    [Fact]
    public void IsCurrent_ScopedToAProviderInstance_IgnoresAnEditToAnotherInstance()
    {
        var monitor = new ReloadingMonitor(Providers(("copilot", "key"), ("openai", "key")));
        using var source = new PlatformConfigSnapshotSource(monitor);
        var snapshot = source.Current;

        monitor.Reload(Providers(("copilot", "key"), ("openai", "rotated")));

        source.IsCurrent(snapshot, PlatformConfigScope.ProviderInstance("copilot")).ShouldBeTrue();
        source.IsCurrent(snapshot, PlatformConfigScope.ProviderInstance("OPENAI")).ShouldBeFalse();
        source.IsCurrent(snapshot, PlatformConfigScope.Whole).ShouldBeFalse();
    }

    [Fact]
    public void IsCurrent_AReloadBetweenTheSnapshotAndTheCommit_IsDetectedAtTheCommitPoint()
    {
        var monitor = new ReloadingMonitor(Providers(("copilot", "key")));
        using var source = new PlatformConfigSnapshotSource(monitor);
        var scope = PlatformConfigScope.ProviderInstance("copilot");
        var snapshot = source.Current;
        var resolved = snapshot.Config.Providers!["copilot"].ApiKey;

        monitor.Reload(Providers(("copilot", "rotated")));
        var committed = source.IsCurrent(snapshot, scope) ? resolved : null;

        committed.ShouldBeNull();
        source.IsCurrent(source.Current, scope).ShouldBeTrue();
    }

    [Fact]
    public void IsCurrent_OnceStale_StaysStaleEvenWhenALaterReloadRestoresTheValues()
    {
        var monitor = new ReloadingMonitor(Providers(("copilot", "key")));
        using var source = new PlatformConfigSnapshotSource(monitor);
        var snapshot = source.Current;

        monitor.Reload(Providers(("copilot", "rotated")));
        monitor.Reload(Providers(("copilot", "key")));

        source.IsCurrent(snapshot, PlatformConfigScope.ProviderInstance("copilot")).ShouldBeFalse();
        source.IsCurrent(snapshot).ShouldBeFalse();
    }

    [Fact]
    public void IsCurrent_AMonitorWithoutChangeCallbacks_StillSeesTheReload()
    {
        var monitor = Substitute.For<IOptionsMonitor<PlatformConfig>>();
        var original = Providers(("copilot", "key"));
        monitor.CurrentValue.Returns(original, Providers(("copilot", "rotated")), original);
        using var source = new PlatformConfigSnapshotSource(monitor);
        var snapshot = source.Current;

        source.IsCurrent(snapshot).ShouldBeFalse();
        source.IsCurrent(snapshot).ShouldBeFalse("a reload that returns to the captured value stays stale");
    }

    [Fact]
    public void IsCurrent_AReloadNotificationForTheInstanceAlreadyObserved_StaysCurrent()
    {
        var monitor = new ReloadingMonitor(Providers(("copilot", "key")));
        using var source = new PlatformConfigSnapshotSource(monitor);
        var reloaded = Providers(("copilot", "rotated"));

        // The options monitor publishes the new instance before it notifies listeners.
        monitor.Publish(reloaded);
        var snapshot = source.Current;
        monitor.Notify(reloaded);

        snapshot.Config.ShouldBeSameAs(reloaded);
        source.IsCurrent(snapshot).ShouldBeTrue();
        source.IsCurrent(snapshot, PlatformConfigScope.ProviderInstance("copilot")).ShouldBeTrue();
    }

    [Fact]
    public void IsCurrent_ReorderingCaseVariantDeclarations_StalesThatInstance()
    {
        var monitor = new ReloadingMonitor(CaseVariants(("copilot", "lower"), ("Copilot", "upper")));
        using var source = new PlatformConfigSnapshotSource(monitor);
        var snapshot = source.Current;

        monitor.Reload(CaseVariants(("Copilot", "upper"), ("copilot", "lower")));

        source.IsCurrent(snapshot, PlatformConfigScope.ProviderInstance("COPILOT")).ShouldBeFalse();
    }

    [Fact]
    public void IsCurrent_ReorderingAMapWithTheSameEntries_StaysCurrent()
    {
        var monitor = new ReloadingMonitor(WithCapacities("gpt-a", "gpt-b"));
        using var source = new PlatformConfigSnapshotSource(monitor);
        var snapshot = source.Current;

        monitor.Reload(WithCapacities("gpt-b", "gpt-a"));

        source.IsCurrent(snapshot, PlatformConfigScope.ProviderInstance("copilot")).ShouldBeTrue();
        source.IsCurrent(snapshot).ShouldBeFalse();
    }

    [Fact]
    public void IsCurrent_ASnapshotFromAnotherSource_IsRejected()
    {
        using var source = new PlatformConfigSnapshotSource(new ReloadingMonitor(new PlatformConfig()));
        using var other = new PlatformConfigSnapshotSource(new ReloadingMonitor(new PlatformConfig()));

        Should.Throw<ArgumentException>(() => source.IsCurrent(other.Current));
        Should.Throw<ArgumentException>(() => source.IsCurrent(other.Current, PlatformConfigScope.ProviderInstance("copilot")));
    }

    private static PlatformConfig Providers(params (string Name, string ApiKey)[] providers) => new()
    {
        Providers = providers.ToDictionary(p => p.Name, p => new ProviderConfig { Type = p.Name, ApiKey = p.ApiKey }),
    };

    private static PlatformConfig CaseVariants(params (string Name, string ApiKey)[] providers)
    {
        var declarations = new Dictionary<string, ProviderConfig>(StringComparer.Ordinal);
        foreach (var (name, apiKey) in providers)
            declarations.Add(name, new ProviderConfig { Type = "copilot", ApiKey = apiKey });
        return new PlatformConfig { Providers = declarations };
    }

    private static PlatformConfig WithCapacities(params string[] models)
    {
        var capacities = new Dictionary<string, ProviderModelCapacityConfig>(StringComparer.Ordinal);
        foreach (var model in models)
            capacities.Add(model, new ProviderModelCapacityConfig { ContextWindow = model.Length * 1000 });
        return new PlatformConfig
        {
            Providers = new Dictionary<string, ProviderConfig>
            {
                ["copilot"] = new() { Type = "copilot", Chat = new ProviderChatConfig { ModelCapacities = capacities } },
            },
        };
    }

    private sealed class ReloadingMonitor(PlatformConfig value) : IOptionsMonitor<PlatformConfig>
    {
        private Action<PlatformConfig, string?>? _listener;

        public PlatformConfig CurrentValue { get; private set; } = value;

        public PlatformConfig Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<PlatformConfig, string?> listener)
        {
            _listener += listener;
            return null;
        }

        public void Reload(PlatformConfig config)
        {
            Publish(config);
            Notify(config);
        }

        public void Publish(PlatformConfig config) => CurrentValue = config;

        public void Notify(PlatformConfig config) => _listener?.Invoke(config, null);
    }
}
