using System.Collections.Concurrent;
using System.Net;
using BotNexus.Agent.Providers.Core.Composition;
using BotNexus.Agent.Providers.Core.ProviderExecution;
using BotNexus.Agent.Providers.Core.Resilience;
using BotNexus.Gateway.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace BotNexus.Gateway.Integration.Tests;

public sealed class ProviderConnectionQueueTests
{
    [Theory]
    [InlineData("binding")]
    [InlineData("lease")]
    [InlineData("deadline")]
    [InlineData("live")]
    public async Task SendAsync_WhileConnectionHeld_OnlyLiveRequestReachesServer(string lifetime)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.Run(async context =>
        {
            arrivals.Enqueue(context.Request.Path.ToString());
            if (context.Request.Path == "/hold")
            {
                held.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            context.Response.StatusCode = 204;
        });
        await app.StartAsync(token);

        using var probe = new QueueProbe();
        var services = new ServiceCollection().AddLogging();
        services.AddProviderHttpPipeline();
        services.AddProviderHttpClient("queue", new ProviderHttpClientOptions { PrimaryHandlerFactory = () => probe });
        await using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("queue");
        client.BaseAddress = new Uri(app.Urls.Single());
        using var binding = new CancellationTokenSource();
        using var lease = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/candidate");
        request.Options.Set(TransientHttpRetryHandler.AttemptLifetime,
            new ProviderAttemptLifetime(binding.Token, lease.Token, () => deadline));
        var validations = 0;
        request.Options.Set(TransientHttpRetryHandler.ValidateAttempt, () => Interlocked.Increment(ref validations));

        var first = client.GetAsync("/hold", token);
        Task<HttpResponseMessage> second;
        try
        {
            await held.Task.WaitAsync(token);
            second = client.SendAsync(request, token);
            await probe.Queued.Task.WaitAsync(token);
            validations.ShouldBe(2);
            second.IsCompleted.ShouldBeFalse();
            arrivals.ToArray().ShouldBe(new[] { "/hold" });
            switch (lifetime)
            {
                case "binding": binding.Cancel(); break;
                case "lease": lease.Cancel(); break;
                case "deadline": deadline.Cancel(); break;
            }
        }
        finally
        {
            release.TrySetResult();
        }

        using var heldResponse = await first;
        heldResponse.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        if (lifetime == "live")
        {
            using var response = await second;
            response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }
        else
        {
            await Should.ThrowAsync<ProviderPreparationException>(() => second);
        }

        // Drain the same single-slot pool rather than sleeping to infer absence.
        using var drain = await client.GetAsync("/drain", token);
        drain.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        arrivals.ToArray().ShouldBe(lifetime == "live"
            ? new[] { "/hold", "/candidate", "/drain" }
            : new[] { "/hold", "/drain" });
        await app.StopAsync(token);
    }

    private sealed class QueueProbe : DelegatingHandler
    {
        public QueueProbe() : base(new SocketsHttpHandler { MaxConnectionsPerServer = 1, UseProxy = false }) { }

        public TaskCompletionSource Queued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Signal only after the real transport returned a pending send behind /hold.
            var send = base.SendAsync(request, cancellationToken);
            if (request.RequestUri?.AbsolutePath == "/candidate" && !send.IsCompleted)
                Queued.TrySetResult();
            return send;
        }
    }
}
