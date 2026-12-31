using BotNexus.Agent.Providers.Core.Embeddings;
using BotNexus.Gateway.Configuration;
using BotNexus.Gateway.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace BotNexus.Gateway.Tests.Providers;

/// <summary>
/// The gateway registers the embeddings capability by asking the discovered
/// <see cref="IEmbeddingProviderFactory"/> for the configured wire protocol, so the composition
/// root names no provider. These tests pin that registration against the container's own
/// configuration and factory set.
/// </summary>
public sealed class EmbeddingProviderRegistryRegistrationTests
{
    [Fact]
    public void CompleteConfiguration_BuildsTheEndpointThroughTheMatchingFactory()
    {
        var matching = new RecordingFactory(MemoryEmbeddingsConfig.ProviderApi);
        var other = new RecordingFactory("other-protocol");
        var config = new MemoryEmbeddingsConfig
        {
            Backend = "provider",
            Provider = "ollama",
            BaseUrl = "http://localhost:11434/v1",
            Model = "nomic-embed-text",
            Dimensions = 768,
            ApiKey = "test-key",
        };

        var registry = ResolveRegistry(config, other, matching);

        var endpoint = matching.Endpoints.ShouldHaveSingleItem();
        endpoint.ProviderKey.ShouldBe("ollama");
        endpoint.BaseUrl.ShouldBe("http://localhost:11434/v1");
        endpoint.Model.ShouldBe("nomic-embed-text");
        endpoint.Dimensions.ShouldBe(768);
        endpoint.ApiKey.ShouldBe("test-key");
        other.Endpoints.ShouldBeEmpty();
        registry.Keys.ShouldBe(["ollama"]);
    }

    [Theory]
    [InlineData(false, 768)]
    [InlineData(true, 0)]
    public void DisabledOrIncompleteConfiguration_RegistersNothing(bool enabled, int dimensions)
    {
        var factory = new RecordingFactory(MemoryEmbeddingsConfig.ProviderApi);
        var config = new MemoryEmbeddingsConfig
        {
            Enabled = enabled,
            Provider = "ollama",
            BaseUrl = "http://localhost:11434/v1",
            Model = "nomic-embed-text",
            Dimensions = dimensions,
        };

        var registry = ResolveRegistry(config, factory);

        factory.Endpoints.ShouldBeEmpty();
        registry.Keys.ShouldBeEmpty();
    }

    [Fact]
    public void CompleteConfiguration_WithNoFactoryForItsProtocol_RegistersNothing()
    {
        var other = new RecordingFactory("other-protocol");
        var config = new MemoryEmbeddingsConfig
        {
            Backend = "provider",
            Provider = "ollama",
            BaseUrl = "http://localhost:11434/v1",
            Model = "nomic-embed-text",
            Dimensions = 768,
        };

        var registry = ResolveRegistry(config, other);

        other.Endpoints.ShouldBeEmpty();
        registry.Keys.ShouldBeEmpty();
        registry.Get("ollama").ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TwoFactoriesForOneProtocol_FailComposition_RatherThanLettingRegistrationOrderPick(bool enabled)
    {
        var first = new RecordingFactory(MemoryEmbeddingsConfig.ProviderApi);
        var second = new RecordingFactory(MemoryEmbeddingsConfig.ProviderApi);
        var config = new MemoryEmbeddingsConfig
        {
            Enabled = enabled,
            Backend = "provider",
            Provider = "ollama",
            BaseUrl = "http://localhost:11434/v1",
            Model = "nomic-embed-text",
            Dimensions = 768,
        };

        var failure = Should.Throw<InvalidOperationException>(() => ResolveRegistry(config, first, second));

        failure.Message.ShouldContain(MemoryEmbeddingsConfig.ProviderApi, Case.Sensitive);
        first.Endpoints.ShouldBeEmpty();
        second.Endpoints.ShouldBeEmpty();
    }

    // Runs the gateway's own registration against a container holding only the inputs it reads,
    // so the test exercises the real wiring without composing the whole gateway.
    private static EmbeddingProviderRegistry ResolveRegistry(MemoryEmbeddingsConfig config, params IEmbeddingProviderFactory[] factories)
    {
        var descriptor = new ServiceCollection().AddBotNexusGateway()
            .Last(d => d.ServiceType == typeof(EmbeddingProviderRegistry));
        var factory = descriptor.ImplementationFactory.ShouldNotBeNull();

        var inputs = new ServiceCollection();
        inputs.AddSingleton(Options.Create(config));
        foreach (var embeddingFactory in factories)
            inputs.AddSingleton(embeddingFactory);
        using var provider = inputs.BuildServiceProvider();

        return factory(provider).ShouldBeOfType<EmbeddingProviderRegistry>();
    }

    private sealed class RecordingFactory(string api) : IEmbeddingProviderFactory
    {
        public List<EmbeddingEndpoint> Endpoints { get; } = [];

        public string Api => api;

        public IEmbeddingProvider Create(EmbeddingEndpoint endpoint)
        {
            Endpoints.Add(endpoint);
            var provider = Substitute.For<IEmbeddingProvider>();
            provider.ProviderKey.Returns(endpoint.ProviderKey);
            return provider;
        }
    }
}
