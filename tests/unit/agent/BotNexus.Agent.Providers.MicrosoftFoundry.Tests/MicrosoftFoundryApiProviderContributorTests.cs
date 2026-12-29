using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.MicrosoftFoundry.Tests;

public sealed class MicrosoftFoundryApiProviderContributorTests
{
    private const string Endpoint = "https://example.services.ai.azure.com/openai/v1";

    [Fact]
    public void CreateApiProviders_ConfiguredEntraInstance_ServesHealthCheckedResponsesApi()
    {
        var providers = Contributor(Instance("entra-default")).CreateApiProviders();

        var provider = providers.ShouldHaveSingleItem();
        provider.Api.ShouldBe(MicrosoftFoundryApiProviderContributor.ProviderApi);
        provider.ShouldBeAssignableTo<IProviderHealthCheck>();
    }

    [Fact]
    public void CreateApiProviders_NoEnabledFoundryInstance_ServesNothing()
    {
        var disabled = Instance("entra-default") with { Enabled = false };
        var other = Instance("entra-default") with { Name = "other", Type = "openai" };

        Contributor(disabled, other).CreateApiProviders().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("entra-default", null)]
    [InlineData("managed-identity", null)]
    [InlineData("user-assigned-managed-identity", "00000000-0000-0000-0000-000000000001")]
    public void CreateApiProviders_SupportedEntraModes_ShareProviderOwnedContract(string type, string? clientId)
        => Contributor(Instance(type, clientId: clientId)).CreateApiProviders().ShouldHaveSingleItem();

    [Fact]
    public void CreateApiProviders_ApiKeyMode_UsesConfiguredKey()
        => Contributor(Instance("api-key", apiKey: "example-secret")).CreateApiProviders().ShouldHaveSingleItem();

    [Fact]
    public void CreateApiProviders_ApiKeyModeWithoutKey_FailsClosed()
        => Should.Throw<InvalidOperationException>(() => Contributor(Instance("api-key")).CreateApiProviders())
            .Message.ShouldContain("requires apiKey");

    [Theory]
    [InlineData("http://example.services.ai.azure.com/openai/v1")]
    [InlineData("https://example.services.ai.azure.com/not-openai/v1")]
    [InlineData("https://user@example.services.ai.azure.com/openai/v1")]
    public void CreateApiProviders_UnsafeInferenceEndpoint_FailsClosed(string baseUrl)
        => Should.Throw<InvalidOperationException>(() => Contributor(Instance("entra-default") with { BaseUrl = baseUrl }).CreateApiProviders())
            .Message.ShouldContain("azure-foundry-test");

    [Fact]
    public void CreateApiProviders_OtherChatApi_FailsClosed()
        => Should.Throw<InvalidOperationException>(() => Contributor(Instance("entra-default") with { ChatApi = "openai-responses" }).CreateApiProviders())
            .Message.ShouldContain(MicrosoftFoundryApiProviderContributor.ProviderApi);

    [Fact]
    public void CreateApiProviders_UserAssignedIdentityWithoutClientId_FailsClosed()
        => Should.Throw<InvalidOperationException>(() => Contributor(Instance("user-assigned-managed-identity")).CreateApiProviders())
            .Message.ShouldContain("clientId");

    private static MicrosoftFoundryApiProviderContributor Contributor(params ConfiguredProviderInstance[] instances)
        => new(new FixedInstances(instances), NullLoggerFactory.Instance);

    private static ConfiguredProviderInstance Instance(string authenticationType, string? clientId = null, string? apiKey = null)
        => new("azure-foundry-test", MicrosoftFoundryApiProviderContributor.ProviderType, true, null, Endpoint)
        {
            ChatApi = MicrosoftFoundryApiProviderContributor.ProviderApi,
            Authentication = new ConfiguredProviderAuthentication(authenticationType, clientId, apiKey)
        };

    private sealed class FixedInstances(IReadOnlyList<ConfiguredProviderInstance> instances) : IProviderInstanceSource
    {
        public IReadOnlyList<ConfiguredProviderInstance> GetConfiguredProviderInstances() => instances;
    }
}
