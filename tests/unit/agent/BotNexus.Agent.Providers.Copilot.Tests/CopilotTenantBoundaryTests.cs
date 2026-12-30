using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Agent.Providers.Copilot.Tests;

/// <summary>
/// The Copilot <see cref="IProviderTenantBoundary"/> (#4789, #5290): only Copilot instances whose
/// configured authority is not github.com are tenant-bound, invalid hosts fail closed, and the legacy
/// <c>copilot</c> key shares the canonical instance's identity.
/// </summary>
public sealed class CopilotTenantBoundaryTests
{
    private readonly CopilotTenantBoundary _boundary = new();

    [Theory]
    [InlineData("acme", "github-copilot", "acme.ghe.com", "acme")]
    [InlineData("acme", "GitHub-Copilot", "acme.ghe.com", "acme")]
    [InlineData("bad-host", "github-copilot", "not a host", "bad-host")]
    [InlineData("public", "github-copilot", null, null)]
    [InlineData("public", "github-copilot", "github.com", null)]
    [InlineData("openai", "openai", "acme.ghe.com", null)]
    public void ResolveTenantInstance_ReflectsTheConfiguredAuthority(string name, string type, string? host, string? expected)
    {
        ConfiguredProviderInstance[] configured = [new(name, type, true, host, null)];

        _boundary.ResolveTenantInstance(name, configured).ShouldBe(expected);
    }

    [Fact]
    public void ResolveTenantInstance_DisabledTenant_StaysBound()
    {
        ConfiguredProviderInstance[] configured = [new("acme", "github-copilot", false, "acme.ghe.com", null)];

        _boundary.ResolveTenantInstance("acme", configured).ShouldBe("acme");
    }

    [Theory]
    [InlineData("copilot")]
    [InlineData("COPILOT")]
    [InlineData("github-copilot")]
    public void ResolveTenantInstance_CanonicalKeys_ShareTheCanonicalIdentity(string key)
    {
        ConfiguredProviderInstance[] configured = [new("github-copilot", "github-copilot", true, "canon.ghe.com", null)];

        _boundary.ResolveTenantInstance(key, configured).ShouldBe(CopilotProviderInstances.Canonical);
    }

    [Theory]
    [InlineData("github-copilot")]
    [InlineData("unconfigured")]
    public void ResolveTenantInstance_UnconfiguredInstance_IsNotTenantBound(string key)
        => _boundary.ResolveTenantInstance(key, []).ShouldBeNull();
}
