using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WorkflowCore.Interface;
using WorkflowCore.Models;

namespace BotNexus.Gateway.Workflows.Tests;

public sealed class WorkflowEngineTests
{
    [Fact]
    public async Task Bridge_NoRuntimeIdentity_FailsClosedWithoutCallingActivity()
    {
        var action = new IncrementActivity();
        var step = new CatalogActivityStep(new ActivityCatalog([action], new Permit()), new DenyWorkflowInvocationContextResolver())
        {
            ActivityName = "test.increment", ActivityVersion = 1, InputJson = "0"
        };
        await Should.ThrowAsync<UnauthorizedAccessException>(() => step.RunAsync(new StepExecutionContext
        {
            Workflow = new WorkflowInstance { Id = "unbound-instance" }
        }));
        action.Calls.ShouldBe(0);
    }

    [Fact]
    public void Registration_IsOptIn_RequiresVerifiedHome()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkflowActivities();
        using var provider = services.BuildServiceProvider();
        provider.GetService<IWorkflowHost>().ShouldBeNull();
        provider.GetServices<IHostedService>().ShouldBeEmpty();
    }
}
