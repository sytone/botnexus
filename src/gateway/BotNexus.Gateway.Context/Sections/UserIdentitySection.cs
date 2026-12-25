using BotNexus.Gateway.Abstractions.Agents;

namespace BotNexus.Gateway.Context;

/// <summary>Owns the UserIdentity section's content and source dependencies.</summary>
public sealed class UserIdentitySection() : ContextSection(
    "user-identity", "Authorized senders", 110, ContextPlacement.Runtime,
    owner: "runtime", scope: ContextScope.Conversation, kind: ContextKind.Context,
    visibility: ContextVisibility.OwnerPrivate)
{
    /// <inheritdoc/>
    protected override IReadOnlyList<string?> Source(ContextResolutionContext context) => [GetGatewayData(context).Parameters.OwnerIdentity];
    /// <inheritdoc/>
    public override IReadOnlyList<string> Build(ContextResolutionContext context)
    {
        var data = GetGatewayData(context);
        return Render(data.Parameters.OwnerIdentity, data.IsMinimal);
    }

    /// <summary>Renders the UserIdentity block from resolved caller inputs.</summary>
    public static IReadOnlyList<string> Render(string? ownerLine, bool isMinimal)
    {
        if (string.IsNullOrWhiteSpace(ownerLine) || isMinimal)
            return [];

        return ["## Authorized Senders", ownerLine.Trim(), ""];
    }
}
