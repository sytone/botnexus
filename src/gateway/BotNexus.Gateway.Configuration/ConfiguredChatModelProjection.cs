using BotNexus.Agent.Providers.Core.Models;
using BotNexus.Agent.Providers.Core.Registry;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// The single projection of an operator-declared provider instance into chat models, shared by the
/// config-defined reconciler and <see cref="PlatformConfigProviderConfigurationRevisionSource"/> so both read the
/// same models, capabilities and capacities from the same declaration.
/// </summary>
internal static class ConfiguredChatModelProjection
{
    /// <summary>
    /// Projects the instance's configured chat models plus the models agents select from it, each
    /// once, in declaration order.
    /// </summary>
    /// <exception cref="ConfigDefinedProviderActivationException">A model's effective capacity is invalid.</exception>
    public static IReadOnlyList<LlmModel> Project(
        PlatformConfig config,
        string providerName,
        ProviderConfig providerConfig,
        string apiName)
    {
        var modelIds = providerConfig.ResolveChatModels()?.ToList() ?? [];
        if (config.Agents is not null)
        {
            modelIds.AddRange(config.Agents.Values
                .Where(agent => string.Equals(agent.Provider, providerName, StringComparison.OrdinalIgnoreCase))
                .Select(agent => agent.Model)
                .Where(model => !string.IsNullOrWhiteSpace(model))
                .Select(model => model!));
        }

        var models = new List<LlmModel>();
        foreach (var modelId in modelIds.Distinct(StringComparer.Ordinal))
        {
            var caps = DynamicModelCapabilities.Infer(
                modelId,
                providerConfig.ResolveChatReasoning(),
                providerConfig.ResolveChatSupportsExtraHighThinking(),
                providerConfig.ResolveChatSupportsExtendedContextWindow(),
                providerConfig.ResolveChatInput());
            var capacity = ConfiguredModelCapacityResolver.Resolve(providerName, providerConfig, modelId);
            models.Add(new LlmModel(
                modelId,
                modelId,
                apiName,
                providerName,
                providerConfig.BaseUrl ?? string.Empty,
                caps.Reasoning,
                caps.Input,
                new ModelCost(0, 0, 0, 0),
                capacity.ContextWindow,
                capacity.MaxTokens,
                caps.SupportsExtraHighThinking,
                caps.SupportsExtendedContextWindow,
                ContextWindowSource: capacity.ContextWindowSource,
                MaxTokensSource: capacity.MaxTokensSource));
        }

        return models;
    }
}
