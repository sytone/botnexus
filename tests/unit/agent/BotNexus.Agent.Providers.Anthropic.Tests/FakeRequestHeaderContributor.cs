using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.RequestHeaders;

namespace BotNexus.Agent.Providers.Anthropic.Tests;

/// <summary>Adds a fixed header to every request and records the messages each call received.</summary>
internal sealed class FakeRequestHeaderContributor(string header, string value) : IProviderRequestHeaderContributor
{
    public List<IReadOnlyList<Message>> SeenMessages { get; } = [];

    public void Contribute(HttpRequestMessage request, LlmModel model, IReadOnlyList<Message> messages)
    {
        SeenMessages.Add(messages);
        request.Headers.TryAddWithoutValidation(header, value);
    }
}