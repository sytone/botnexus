using System.Text.Json.Nodes;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>Pure entry-building rules for deferred bundled agents (#4934); the store-backed reconciliation tests are in the integration project.</summary>
public sealed class DeferredBundledAgentTests
{
    [Fact]
    public void BuildEntry_UnresolvedPair_DoesNotMaterializeAnIncompletePlaceholder()
        => PlatformAgentReconciliationService.BuildEntry(BundledPlatformAgents.Trailguide, null).ShouldBeNull();

    [Theory]
    [InlineData("", "gpt-4.1")]
    [InlineData("github-copilot", " ")]
    public void BuildEntry_BlankPrerequisite_DoesNotMaterializeAnIncompletePlaceholder(string provider, string model)
        => PlatformAgentReconciliationService.BuildEntry(BundledPlatformAgents.Trailguide, (provider, model)).ShouldBeNull();

    [Theory]
    [InlineData(null, null)]
    [InlineData(" ", "")]
    [InlineData("openai", "gpt-4.1")]
    public void FreshInstall_BuildEntryCaller_ProducesOnlyCompleteEntries(string? provider, string? model)
    {
        var agents = FreshInstallAgentDefaults.CreateAgents(provider, model);
        agents.ContainsKey(BundledPlatformAgents.TrailguideAgentId).ShouldBeTrue();
        foreach (var (_, node) in agents)
        {
            var entry = node.ShouldBeOfType<JsonObject>();
            entry["provider"]?.GetValue<string>().ShouldBe(string.IsNullOrWhiteSpace(provider)
                ? FreshInstallAgentDefaults.DefaultProvider : provider);
            entry["model"]?.GetValue<string>().ShouldBe(string.IsNullOrWhiteSpace(model)
                ? FreshInstallAgentDefaults.DefaultModel : model);
            entry["enabled"]?.GetValue<bool>().ShouldBeTrue();
        }
    }
}
