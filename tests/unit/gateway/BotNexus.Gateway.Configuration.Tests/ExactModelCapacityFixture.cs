namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>
/// The exact-id capacity map and its assertions, shared by the in-memory unit tests and the
/// home-rooted integration tests so both halves prove the same case- and separator-sensitive shape.
/// </summary>
internal static class ExactModelCapacityFixture
{
    public const string Map = """
        {"Model.1":{"contextWindow":100000,"maxTokens":1000},
         "model.1":{"contextWindow":200000,"maxTokens":2000},
         "vendor:model":{"contextWindow":300000,"maxTokens":3000}}
        """;

    public static string Document(string map) =>
        "{\"providers\":{\"custom\":{\"chat\":{\"modelCapacities\":" + map + "}}}}";

    public static Dictionary<string, ProviderModelCapacityConfig> Capacities(PlatformConfig config) =>
        config.Providers.ShouldNotBeNull()["custom"].Chat.ShouldNotBeNull().ModelCapacities;

    public static void AssertExact(PlatformConfig config)
    {
        var capacities = Capacities(config);
        capacities.Count.ShouldBe(3);
        capacities["Model.1"].ContextWindow.ShouldBe(100000);
        capacities["Model.1"].MaxTokens.ShouldBe(1000);
        capacities["model.1"].ContextWindow.ShouldBe(200000);
        capacities["model.1"].MaxTokens.ShouldBe(2000);
        capacities["vendor:model"].ContextWindow.ShouldBe(300000);
        capacities["vendor:model"].MaxTokens.ShouldBe(3000);
        capacities.ContainsKey("MODEL.1").ShouldBeFalse();
    }
}
