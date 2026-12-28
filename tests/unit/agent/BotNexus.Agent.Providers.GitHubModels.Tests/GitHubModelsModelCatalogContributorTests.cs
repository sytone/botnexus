using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.GitHubModels.Tests;

/// <summary>
/// The GitHub Models <see cref="IModelCatalogContributor"/> (#5286): it registers the static catalogue
/// under its own key, after every other built-in catalogue, and has no discovery overlay.
/// </summary>
public sealed class GitHubModelsModelCatalogContributorTests
{
    [Fact]
    public void RegisterCatalog_RegistersTheStaticCatalogueUnderItsOwnKey()
    {
        var contributor = new GitHubModelsModelCatalogContributor();
        var registry = new ModelRegistry();

        contributor.RegisterCatalog(new ModelCatalogContext(registry, [], _ => "https://ignored.example"));

        contributor.Precedence.ShouldBe(400);
        registry.GetProviders().ShouldBe([GitHubModelsProvider.ProviderName]);
        registry.GetModels(GitHubModelsProvider.ProviderName).ShouldNotBeEmpty();
        registry.GetModels(GitHubModelsProvider.ProviderName).ShouldAllBe(m => m.BaseUrl == GitHubModelsProvider.BaseUrl);
    }

    [Fact]
    public void CreateDiscoveryProviders_ReturnsNone()
    {
        new GitHubModelsModelCatalogContributor().CreateDiscoveryProviders(new ModelDiscoveryContext(
            [],
            _ => null,
            (_, _) => Task.FromResult<string?>(null),
            _ => throw new InvalidOperationException("GitHub Models has no discovery overlay."),
            NullLoggerFactory.Instance)).ShouldBeEmpty();
    }
}
