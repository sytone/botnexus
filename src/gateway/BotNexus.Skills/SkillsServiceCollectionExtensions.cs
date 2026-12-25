using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BotNexus.Skills;

/// <summary>Registers skills as a built-in platform capability, independent of extension loading.</summary>
public static class SkillsServiceCollectionExtensions
{
    /// <summary>Shares the core tools, commands, endpoints, prompt hook and usage telemetry.</summary>
    public static IServiceCollection AddBotNexusSkills(this IServiceCollection services)
    {
        new SkillsServiceContributor().ConfigureServices(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentToolContributor, SkillsToolContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAgentToolContributor, SkillManagerToolContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICommandContributor, SkillsCommandContributor>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IEndpointContributor, SkillsEndpointContributor>());
        services.TryAddSingleton<SkillContextHookHandler>();
        return services;
    }
}
