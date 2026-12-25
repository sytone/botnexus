using System.Text.Json;
using BotNexus.Gateway.Abstractions.Workflows;

namespace BotNexus.Gateway.Workflows.Tests;

/// <summary>Allows an activity only for an authenticated principal.</summary>
internal sealed class Permit : IActivityAuthorizer
{
    public ValueTask<bool> AuthorizeAsync(ActivityDescriptor activity, ActivityInvocationContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(context.Principal.Identity?.IsAuthenticated == true);
}

/// <summary>Returns its integer input plus one and counts how often it ran.</summary>
internal sealed class IncrementActivity : IWorkflowActivity
{
    public ActivityDescriptor Descriptor { get; } = new("test.increment", 1);
    public int Calls { get; private set; }
    public ValueTask<JsonElement> InvokeAsync(ActivityInvocationContext context, JsonElement input, CancellationToken cancellationToken)
    {
        Calls++;
        return ValueTask.FromResult(JsonSerializer.SerializeToElement(input.GetInt32() + 1));
    }
}
