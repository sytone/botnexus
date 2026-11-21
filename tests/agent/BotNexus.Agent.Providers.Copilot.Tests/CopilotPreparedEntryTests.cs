using BotNexus.Agent.Providers.Copilot.Completions;
using BotNexus.Agent.Providers.Copilot.Messages;
using BotNexus.Agent.Providers.Copilot.Responses;
using BotNexus.Agent.Providers.Core;
using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;
namespace BotNexus.Agent.Providers.Copilot.Tests;
public sealed class CopilotPreparedEntryTests
{
    [Theory]
    [InlineData("github-copilot-messages")]
    [InlineData("github-copilot-responses")]
    [InlineData("github-copilot-completions")]
    public void ResolverOnlyOrigin_DirectAndSimpleRejectBeforeHttp(string api)
    {
        var model = new LlmModel("synthetic-model", "Synthetic", api, "synthetic", "https://api.individual.githubcopilot.com", false, ["text"], new ModelCost(0,0,0,0), 4096, 1024);
        using var handler = new Handler();
        using var http = new HttpClient(handler);
        IApiProvider provider = api switch
        {
            "github-copilot-messages" => new CopilotMessagesProvider(http),
            "github-copilot-responses" => new CopilotResponsesProvider(http, NullLogger<CopilotResponsesProvider>.Instance),
            _ => new CopilotCompletionsProvider(http, NullLogger<CopilotCompletionsProvider>.Instance)
        };
        var resolution = new ProviderModelResolution(model, new Lease());
        var copied = resolution.Model with { Name = "forwarded descriptor" };
        var context = new Context("synthetic prompt", [], []);
        Should.Throw<ProviderPreparationException>(() => provider.Stream(copied, context, new StreamOptions
        {
            ApiKey = "synthetic", Headers = new() { ["Copilot-Session-Token"] = "forged" }, Metadata = new() { ["approved"] = true }
        }));
        Should.Throw<ProviderPreparationException>(() => provider.StreamSimple(copied, context, new SimpleStreamOptions { ApiKey = "synthetic" }));
        handler.Sends.ShouldBe(0);
    }
    private sealed class Lease : IProviderExecutionLease
    {
        public ValueTask ValidateAsync(ProviderExecutionOptions? execution, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public void Dispose() { }
    }
    private sealed class Handler : HttpMessageHandler
    {
        public int Sends { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Sends++; throw new InvalidOperationException("No network allowed"); }
    }
}
