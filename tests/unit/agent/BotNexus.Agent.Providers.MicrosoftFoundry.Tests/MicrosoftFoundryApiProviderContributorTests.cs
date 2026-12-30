using BotNexus.Agent.Providers.Core.Models;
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
        var disabled = With(Instance("entra-default"), i => i with { Enabled = false });
        var other = With(Instance("entra-default"), i => i with { Name = "other", Type = "openai" });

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
        => Should.Throw<InvalidOperationException>(() => Contributor(With(Instance("entra-default"), i => i with { BaseUrl = baseUrl })).CreateApiProviders())
            .Message.ShouldContain("azure-foundry-test");

    [Fact]
    public void CreateApiProviders_OtherChatApi_FailsClosed()
        => Should.Throw<InvalidOperationException>(() => Contributor(With(Instance("entra-default"), i => i with { ChatApi = "openai-responses" })).CreateApiProviders())
            .Message.ShouldContain(MicrosoftFoundryApiProviderContributor.ProviderApi);

    [Fact]
    public void CreateApiProviders_UserAssignedIdentityWithoutClientId_FailsClosed()
        => Should.Throw<InvalidOperationException>(() => Contributor(Instance("user-assigned-managed-identity")).CreateApiProviders())
            .Message.ShouldContain("clientId");

    [Fact]
    public void CreateApiProviders_InstanceWithoutAnAuthenticationBlock_FailsClosed()
        => Should.Throw<InvalidOperationException>(() => new MicrosoftFoundryApiProviderContributor(
                Revision([new AuthenticatedProviderInstance(Instance("entra-default").Instance, null)]), NullLoggerFactory.Instance).CreateApiProviders())
            .Message.ShouldContain("unsupported authentication type");

    private static MicrosoftFoundryApiProviderContributor Contributor(params (ConfiguredProviderInstance Instance, ConfiguredProviderAuthentication Authentication)[] instances)
        => new(
            Revision(instances.Select(i => new AuthenticatedProviderInstance(i.Instance, i.Authentication)).ToList()),
            NullLoggerFactory.Instance);

    private static (ConfiguredProviderInstance Instance, ConfiguredProviderAuthentication Authentication) Instance(
        string authenticationType, string? clientId = null, string? apiKey = null)
        => (new("azure-foundry-test", MicrosoftFoundryApiProviderContributor.ProviderType, true, null, Endpoint)
            {
                ChatApi = MicrosoftFoundryApiProviderContributor.ProviderApi,
            },
            new ConfiguredProviderAuthentication(authenticationType, clientId, apiKey));

    private static (ConfiguredProviderInstance Instance, ConfiguredProviderAuthentication Authentication) With(
        (ConfiguredProviderInstance Instance, ConfiguredProviderAuthentication Authentication) configured,
        Func<ConfiguredProviderInstance, ConfiguredProviderInstance> change)
        => (change(configured.Instance), configured.Authentication);

    private static ProviderConfigurationRevision Revision(IReadOnlyList<AuthenticatedProviderInstance> instances)
        => new(instances.Select(i => i.Instance).ToList(), new NoDeclaredModels(), new FixedInstances(instances), new Current());

    private sealed class NoDeclaredModels : IConfiguredModelSource
    {
        public IReadOnlyList<LlmModel> GetConfiguredModels(string instanceName) => [];
    }

    private sealed class Current : IProviderConfigurationRevisionLiveness
    {
        public bool IsCurrent(string providerInstance) => true;
    }

    private sealed class FixedInstances(IReadOnlyList<AuthenticatedProviderInstance> instances) : IProviderInstanceAuthenticationSource
    {
        public IReadOnlyList<AuthenticatedProviderInstance> GetAuthenticatedInstances(string providerType)
            => providerType == MicrosoftFoundryApiProviderContributor.ProviderType ? instances : [];
    }
}
