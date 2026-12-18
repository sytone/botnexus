using System.Net;
using System.Text.Json;
using BotNexus.Agent.Providers.Copilot.Discovery;

namespace BotNexus.Agent.Providers.Copilot.Tests.Discovery;

public sealed class CopilotMetadataHttpTests
{
    private const string Meta = """
        {"models":{"object":"list","data":[]},"auto":{"default_tier":"balance","tiers":[{"id":"balance","type":"auto","tier_level":"standard","status":{"enabled":true,"tier_picker_enabled":true}}]}}
        """;

    [Fact]
    public async Task GetMetadata_UsesMetaVersionAndCopilotAppIdentityWithoutFallback()
    {
        using var handler = new Handler(request =>
        {
            request.RequestUri.ShouldNotBeNull().AbsolutePath.ShouldBe("/meta");
            request.Headers.GetValues("X-GitHub-Api-Version").ShouldHaveSingleItem().ShouldBe("2026-09-21");
            request.Headers.GetValues("Copilot-Integration-Id").ShouldHaveSingleItem().ShouldBe("copilot-developer-app");
            request.Headers.GetValues("Editor-Version").ShouldHaveSingleItem().ShouldBe("github/autopilot/1.8.0");
            request.Headers.GetValues("Copilot-Harness-Id").ShouldHaveSingleItem().ShouldBe("copilot-sdk");
            // The app's metadata probe omits the client/ suffix that inference calls carry.
            var userAgent = request.Headers.GetValues("User-Agent").ShouldHaveSingleItem();
            userAgent.ShouldStartWith("copilot/");
            userAgent.ShouldNotContain("client/");
            request.Headers.GetValues("X-Interaction-Id").ShouldHaveSingleItem().ShouldNotBeNullOrWhiteSpace();
            request.Headers.Authorization.ShouldNotBeNull().Parameter.ShouldBe("synthetic-token");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Meta) };
        });
        using var http = new HttpClient(handler);
        var result = await new CopilotDiscoveryClient(http).GetMetadataAsync("https://api.individual.githubcopilot.com", "synthetic-token");
        result.StandardTierEligible.ShouldBeTrue();
        result.StandardAvailable.ShouldBeFalse();
        handler.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task GetMetadata_HttpFailure_NoModelsFallbackOrSensitiveBody(HttpStatusCode status)
    {
        using var handler = new Handler(_ => new HttpResponseMessage(status) { Content = new StringContent("PRIVATE-MARKER") });
        using var http = new HttpClient(handler);
        var error = await Should.ThrowAsync<HttpRequestException>(() => new CopilotDiscoveryClient(http).GetMetadataAsync("https://api.individual.githubcopilot.com", "synthetic-token"));
        error.StatusCode.ShouldBe(status);
        error.ToString().ShouldNotContain("PRIVATE-MARKER");
        handler.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("{PRIVATE-MARKER")]
    [InlineData("{}")]
    public async Task GetMetadata_Malformed_NoFallback(string json)
    {
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        using var http = new HttpClient(handler);
        var error = await Should.ThrowAsync<InvalidOperationException>(() => new CopilotDiscoveryClient(http).GetMetadataAsync("https://api.individual.githubcopilot.com", "synthetic-token"));
        error.Message.ShouldBe("Copilot metadata response is incompatible.");
        error.InnerException.ShouldBeNull();
        handler.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("http://api.individual.githubcopilot.com")]
    [InlineData("https://example.com")]
    public async Task GetMetadata_UnknownEndpoint_ZeroHttp(string endpoint)
    {
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Meta) });
        using var http = new HttpClient(handler);
        await Should.ThrowAsync<ArgumentException>(() => new CopilotDiscoveryClient(http).GetMetadataAsync(endpoint, "synthetic-token"));
        handler.Count.ShouldBe(0);
    }

    [Fact]
    public async Task GetMetadata_OversizedBody_NoFallback()
    {
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string(' ', 16 * 1024 * 1024 + 1))
        });
        using var http = new HttpClient(handler);
        await Should.ThrowAsync<BotNexus.Agent.Providers.Core.Utilities.ResponseContentTooLargeException>(() =>
            new CopilotDiscoveryClient(http).GetMetadataAsync("https://api.individual.githubcopilot.com", "synthetic-token"));
        handler.Count.ShouldBe(1);
    }

    [Fact]
    public async Task GetMetadata_Cancelled_ZeroHttp()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var http = new HttpClient(handler);
        await Should.ThrowAsync<OperationCanceledException>(() =>
            new CopilotDiscoveryClient(http).GetMetadataAsync("https://api.individual.githubcopilot.com", "synthetic-token", cancellation.Token));
        handler.Count.ShouldBe(0);
    }

    [Fact]
    public void Supports_AbsentBoolean_RemainsNullable()
    {
        var supports = JsonSerializer.Deserialize<CopilotModelSupports>("{}").ShouldNotBeNull();
        typeof(CopilotModelSupports).GetProperty("Streaming").ShouldNotBeNull().GetValue(supports).ShouldBeNull();
        typeof(CopilotModelSupports).GetProperty("ToolCalls").ShouldNotBeNull().GetValue(supports).ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Supports_Adaptive_IsAdvertisedTriState(bool value)
    {
        var supports = JsonSerializer.Deserialize<CopilotModelSupports>("{\"adaptive_thinking\":" + value.ToString().ToLowerInvariant() + "}").ShouldNotBeNull();
        typeof(CopilotModelSupports).GetProperty("AdaptiveThinking").ShouldNotBeNull().GetValue(supports).ShouldBe(value);
    }

    [Theory]
    [InlineData("[\"low\",\"medium\"]", 2)]
    [InlineData("[]", 0)]
    [InlineData("false", 0)]
    public void Supports_Effort_ExplicitArrayOrFalseIsPreserved(string json, int count)
    {
        var supports = JsonSerializer.Deserialize<CopilotModelSupports>("{\"reasoning_effort\":" + json + "}").ShouldNotBeNull();
        var property = typeof(CopilotModelSupports).GetProperty("ReasoningEffort").ShouldNotBeNull();
        var values = property.GetValue(supports).ShouldBeAssignableTo<IReadOnlyList<string>>();
        values.ShouldNotBeNull().Count.ShouldBe(count);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Count++;
            return Task.FromResult(response(request));
        }
    }
}
