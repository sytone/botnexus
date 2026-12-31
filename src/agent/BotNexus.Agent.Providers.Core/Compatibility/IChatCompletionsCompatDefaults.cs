using BotNexus.Agent.Providers.Core.Models;

namespace BotNexus.Agent.Providers.Core.Compatibility;

/// <summary>
/// Declares the Chat Completions quirks of the endpoints a provider package knows, so the shared
/// Chat Completions transports apply them without Providers.Core naming any vendor.
/// </summary>
/// <remarks>
/// <para>
/// At most one registered implementation may recognise a given model; <see cref="CompatResolver"/>
/// rejects a model two packages both claim rather than letting registration order pick a winner.
/// A package that knows several vendors whose rows can overlap on one model (a vendor provider id on
/// another vendor's base URL) owns that precedence inside its single implementation.
/// </para>
/// <para>
/// Called on every request, so implementations must not allocate when they do not recognise the
/// model. Explicit <see cref="LlmModel.Compat"/> settings are layered on afterwards by the resolver.
/// </para>
/// </remarks>
public interface IChatCompletionsCompatDefaults : IProviderContract
{
    /// <summary>
    /// Returns <paramref name="baseline"/> adjusted for the endpoint <paramref name="model"/> targets,
    /// or <c>null</c> when this package does not recognise that endpoint.
    /// </summary>
    /// <param name="model">The model about to be called, identified by provider id and base URL.</param>
    /// <param name="baseline">The wire-format defaults every Chat Completions endpoint starts from.</param>
    ChatCompletionsCompat? DefaultsFor(LlmModel model, ChatCompletionsCompat baseline);
}
