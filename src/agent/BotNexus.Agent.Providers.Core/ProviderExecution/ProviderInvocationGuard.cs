using BotNexus.Agent.Providers.Core.Models;
namespace BotNexus.Agent.Providers.Core.ProviderExecution;
/// <summary>Entry-point denial for resolver-origin descriptors; does not replace provider final-send validation.</summary>
public static class ProviderInvocationGuard
{
    /// <summary>Validates opaque pairing for leased concrete origin. Ordinary static descriptors remain unchanged.</summary>
    public static void Validate(LlmModel model, Context context, StreamOptions? options)
    {
        if (model.PreparedOrigin is null) return;
        if (options?.PreparedInvocation is not { } invocation || options.PreparedRequest is not { } request)
            throw new ProviderPreparationException();
        invocation.ValidatePair(model, context, options, request);
    }
}
