using System.IO.Abstractions;
using BotNexus.Domain.Primitives;
using BotNexus.Domain.World;
using BotNexus.Gateway.Abstractions.Agents;
using BotNexus.Gateway.Abstractions.Models;
using BotNexus.Gateway.Agents;
using BotNexus.Gateway.Api.Controllers;
using BotNexus.Cron;
using BotNexus.Gateway.Webhooks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Text.Json;
using BotNexus.Gateway.Configuration;
using Microsoft.Extensions.Options;

namespace BotNexus.Gateway.Tests;

/// <summary>
/// #2065: agent create/update/delete must be failure-atomic across the runtime registry and the
/// persisted config. These tests inject failures at the persistence and provisioning boundaries
/// and assert that disk and runtime never diverge, and that incomplete descriptors are rejected
/// before they can clear persisted properties.
/// </summary>
public sealed class AgentLifecycleAtomicityTests
{
    [Fact]
    public async Task Register_WithSubmittedSkillDefaults_InheritsTheServerOptOutInstead()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var config = new Mock<IOptionsMonitor<PlatformConfig>>();
        config.SetupGet(value => value.CurrentValue).Returns(new PlatformConfig
        {
            AgentDefaults = new AgentDefaultsConfig { Skills = JsonSerializer.SerializeToElement(new { enabled = false }) }
        });
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object,
            platformConfig: config.Object);

        await controller.Register(Descriptor("agent-a") with
        {
            Skills = JsonSerializer.SerializeToElement(new { maxLoadedSkills = 4 }),
            DefaultSkills = JsonSerializer.SerializeToElement(new { enabled = true })
        }, CancellationToken.None);

        var registered = registry.Get(AgentId.From("agent-a")).ShouldNotBeNull();
        registered.DefaultSkills?.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        BotNexus.Skills.SkillsConfigResolver.Resolve(registered)?.Enabled.ShouldBeFalse();
        writer.Verify(w => w.SaveAsync(It.Is<AgentDescriptor>(value =>
            value.DefaultSkills.HasValue && !value.DefaultSkills.Value.GetProperty("enabled").GetBoolean()),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private static AgentDescriptor Descriptor(string id, string display = "Display")
        => new()
        {
            AgentId = AgentId.From(id),
            DisplayName = display,
            ModelId = "test-model",
            ApiProvider = "test-provider"
        };

    private static Mock<IAgentChangeNotifier> Notifier()
    {
        var notifier = new Mock<IAgentChangeNotifier>();
        notifier.Setup(n => n.NotifyAgentsChangedAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        return notifier;
    }

    // ── Register: persist-before-registry ─────────────────────────────────────

    [Fact]
    public async Task Register_WhenPersistFails_DoesNotCommitRegistry()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("disk full"));
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        var result = await controller.Register(Descriptor("agent-a"), CancellationToken.None);

        // Persistence failed first, so the runtime registry must remain untouched.
        registry.Get(AgentId.From("agent-a")).ShouldBeNull();
        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(500);
    }

    [Fact]
    public async Task Register_WhenProvisionerFails_RollsBackRegistryAndConfig()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        writer.Setup(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var heartbeat = new Mock<IHeartbeatProvisioner>();
        heartbeat.Setup(p => p.ProvisionAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cron store offline"));
        var controller = new AgentsController(
            registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object], heartbeat.Object);

        var result = await controller.Register(Descriptor("agent-a"), CancellationToken.None);

        // Provisioning failed after persist+register, so both must be rolled back.
        registry.Get(AgentId.From("agent-a")).ShouldBeNull();
        writer.Verify(w => w.DeleteAsync(AgentId.From("agent-a"), It.IsAny<CancellationToken>()), Times.Once);
        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(500);
    }

    [Fact]
    public async Task Register_WithIncompleteDescriptor_ReturnsBadRequestAndPersistsNothing()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        // Blank DisplayName would clear the persisted display name on reload.
        var incomplete = Descriptor("agent-a", display: "   ");
        var result = await controller.Register(incomplete, CancellationToken.None);

        result.ShouldBeOfType<BadRequestObjectResult>();
        registry.Get(AgentId.From("agent-a")).ShouldBeNull();
        writer.Verify(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Update: persist-before-registry + rollback ────────────────────────────

    [Fact]
    public async Task Update_WhenPersistFails_RegistryRetainsPreviousDescriptor()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(Descriptor("agent-a", "Original"));
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("disk full"));
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        var result = await controller.Update("agent-a", Descriptor("agent-a", "Updated"), CancellationToken.None);

        registry.Get(AgentId.From("agent-a"))!.DisplayName.ShouldBe("Original");
        result.Result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(500);
    }

    [Fact]
    public async Task Update_WhenProvisionerFails_RollsBackRegistryToPreviousDescriptor()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(Descriptor("agent-a", "Original"));
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var heartbeat = new Mock<IHeartbeatProvisioner>();
        heartbeat.Setup(p => p.ProvisionAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cron store offline"));
        var controller = new AgentsController(
            registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object], heartbeat.Object);

        var result = await controller.Update("agent-a", Descriptor("agent-a", "Updated"), CancellationToken.None);

        // Registry rolled back to the previous descriptor and config re-saved with it.
        registry.Get(AgentId.From("agent-a"))!.DisplayName.ShouldBe("Original");
        writer.Verify(w => w.SaveAsync(It.Is<AgentDescriptor>(d => d.DisplayName == "Original"), It.IsAny<CancellationToken>()), Times.Once);
        result.Result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(500);
    }

    [Fact]
    public async Task Update_WithIncompleteDescriptor_ReturnsBadRequestAndPersistsNothing()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(Descriptor("agent-a", "Original"));
        var writer = new Mock<IAgentConfigurationWriter>();
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        var result = await controller.Update("agent-a", Descriptor("agent-a", "   "), CancellationToken.None);

        result.Result.ShouldBeOfType<BadRequestObjectResult>();
        registry.Get(AgentId.From("agent-a"))!.DisplayName.ShouldBe("Original");
        writer.Verify(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Unregister: delete config before dropping the registry ────────────────

    [Fact]
    public async Task Unregister_WhenConfigDeleteFails_RegistryRetainsAgent()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(Descriptor("agent-a"));
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("disk full"));
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        var result = await controller.Unregister("agent-a", CancellationToken.None);

        // Config delete failed first, so the agent must still be registered (no divergence).
        registry.Get(AgentId.From("agent-a")).ShouldNotBeNull();
        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(500);
    }

    [Fact]
    public async Task Unregister_WhenSuccessful_RemovesConfigAndRegistry()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(Descriptor("agent-a"));
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        var result = await controller.Unregister("agent-a", CancellationToken.None);

        registry.Get(AgentId.From("agent-a")).ShouldBeNull();
        writer.Verify(w => w.DeleteAsync(AgentId.From("agent-a"), It.IsAny<CancellationToken>()), Times.Once);
        result.ShouldBeOfType<NoContentResult>();
    }

    // ── Unregister: deprovision the platform-owned cron jobs (#3524) ──────────

    [Fact]
    public async Task Unregister_WhenSuccessful_DeprovisionsHeartbeatAndSkillReviewJobs()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(Descriptor("agent-a"));
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var heartbeat = new Mock<IHeartbeatProvisioner>();
        heartbeat.Setup(p => p.DeprovisionAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var skillReview = new Mock<ISkillReviewProvisioner>();
        skillReview.Setup(p => p.DeprovisionAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var controller = new AgentsController(
            registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object],
            heartbeat.Object, skillReview.Object);

        var result = await controller.Unregister("agent-a", CancellationToken.None);

        result.ShouldBeOfType<NoContentResult>();
        heartbeat.Verify(
            p => p.DeprovisionAsync(AgentId.From("agent-a"), It.IsAny<CancellationToken>()), Times.Once,
            "Deleting an agent must reclaim its heartbeat job, otherwise it fires forever against an " +
            "unregistered agent (#3517).");
        skillReview.Verify(
            p => p.DeprovisionAsync(AgentId.From("agent-a"), It.IsAny<CancellationToken>()), Times.Once,
            "Deleting an agent must reclaim its skill-review job for the same reason.");
    }

    [Fact]
    public async Task Unregister_WhenDeprovisionThrows_StillReturnsNoContentAndRemovesAgent()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(Descriptor("agent-a"));
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var heartbeat = new Mock<IHeartbeatProvisioner>();
        heartbeat.Setup(p => p.DeprovisionAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cron store offline"));
        var skillReview = new Mock<ISkillReviewProvisioner>();
        skillReview.Setup(p => p.DeprovisionAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("cron store offline"));

        var controller = new AgentsController(
            registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object],
            heartbeat.Object, skillReview.Object);

        var result = await controller.Unregister("agent-a", CancellationToken.None);

        // Deprovisioning runs AFTER the registry commit and is deliberately best-effort: the agent
        // is already gone, so a cron-store outage must not report a failed delete to the caller.
        result.ShouldBeOfType<NoContentResult>();
        registry.Get(AgentId.From("agent-a")).ShouldBeNull();
        skillReview.Verify(
            p => p.DeprovisionAsync(AgentId.From("agent-a"), It.IsAny<CancellationToken>()), Times.Once,
            "A throwing heartbeat provisioner must not prevent the skill-review job being reclaimed.");
    }

    [Fact]
    public async Task Unregister_ForNeverRegisteredAgent_IsNoOpAndDoesNotThrow()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var heartbeat = new Mock<IHeartbeatProvisioner>();
        heartbeat.Setup(p => p.DeprovisionAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var controller = new AgentsController(
            registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object], heartbeat.Object);

        var result = await controller.Unregister("never-existed", CancellationToken.None);

        result.ShouldBeOfType<NoContentResult>();
    }

    [Fact]
    public async Task RegisterThenUnregister_WithRealProvisioners_LeavesNoCronJobBehind()
    {
        // End-to-end over the REAL SQLite cron store: the mock-based tests above prove the call
        // site exists; this proves the store is actually empty afterwards, which is the defect
        // the issue reports.
        var tempDirectory = Path.Combine(Path.GetTempPath(), "botnexus-3524", Guid.NewGuid().ToString("N"));
        var dbPath = Path.Combine(tempDirectory, "cron.db");
        var store = new SqliteCronStore(dbPath, new FileSystem());
        await store.InitializeAsync();

        try
        {
            var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
            var heartbeat = new HeartbeatCronProvisioner(registry, store, NullLogger<HeartbeatCronProvisioner>.Instance);
            var skillReview = new SkillReviewCronProvisioner(registry, store, NullLogger<SkillReviewCronProvisioner>.Instance);
            var writer = new Mock<IAgentConfigurationWriter>();
            writer.Setup(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            writer.Setup(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            var controller = new AgentsController(
                registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object], heartbeat, skillReview);

            var descriptor = Descriptor("agent-e2e") with
            {
                Heartbeat = new HeartbeatAgentConfig { Enabled = true, IntervalMinutes = 30 }
            };
            (await controller.Register(descriptor, CancellationToken.None)).ShouldBeOfType<CreatedAtActionResult>();
            (await store.GetAsync(JobId.From("heartbeat:agent-e2e"))).ShouldNotBeNull(
                "Registering must provision the heartbeat job, otherwise the delete assertion is vacuous.");
            (await store.GetAsync(JobId.From("skill-review:agent-e2e"))).ShouldNotBeNull(
                "Registering must provision the skill-review job, otherwise the delete assertion is vacuous.");

            (await controller.Unregister("agent-e2e", CancellationToken.None)).ShouldBeOfType<NoContentResult>();

            (await store.GetAsync(JobId.From("heartbeat:agent-e2e"))).ShouldBeNull(
                "Orphaned heartbeat job survived agent deletion - this is the #3524 defect.");
            (await store.GetAsync(JobId.From("skill-review:agent-e2e"))).ShouldBeNull(
                "Orphaned skill-review job survived agent deletion - this is the #3524 defect.");
        }
        finally
        {
            SqlitePoolCleanup.ClearPoolFor(dbPath);
            if (Directory.Exists(tempDirectory))
            {
                try { Directory.Delete(tempDirectory, recursive: true); }
                catch (IOException) { /* best-effort temp cleanup */ }
            }
        }
    }

    // ── Webhook provisioner call sites (#3523) ────────────────────────────────

    [Fact]
    public async Task Register_InvokesWebhookProvisioner()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var webhooks = new Mock<IAgentWebhookProvisioner>();
        webhooks.Setup(p => p.ProvisionAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var controller = new AgentsController(
            registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object],
            webhookProvisioner: webhooks.Object);

        (await controller.Register(Descriptor("agent-a"), CancellationToken.None))
            .ShouldBeOfType<CreatedAtActionResult>();

        webhooks.Verify(
            p => p.ProvisionAsync(It.Is<AgentDescriptor>(d => d.AgentId == AgentId.From("agent-a")), It.IsAny<CancellationToken>()),
            Times.Once,
            "An agent created through the API must get its outbound webhook binding automatically; " +
            "that absence is the #3523 defect.");
    }

    [Fact]
    public async Task Register_WhenWebhookProvisionFails_RollsBackRegistryAndConfig()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        writer.Setup(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var webhooks = new Mock<IAgentWebhookProvisioner>();
        webhooks.Setup(p => p.ProvisionAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("registration store offline"));

        var controller = new AgentsController(
            registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object],
            webhookProvisioner: webhooks.Object);

        var result = await controller.Register(Descriptor("agent-a"), CancellationToken.None);

        // The create path is deliberately failure-atomic: a half-provisioned agent is worse than
        // no agent, because the caller believes the webhook binding exists. Same contract the
        // heartbeat provisioner already gets.
        result.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(500);
        registry.Get(AgentId.From("agent-a")).ShouldBeNull();
        writer.Verify(w => w.DeleteAsync(AgentId.From("agent-a"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Update_InvokesWebhookProvisionerSoDisplayNameChangesReachTheTarget()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(Descriptor("agent-a", "Original"));
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var webhooks = new Mock<IAgentWebhookProvisioner>();
        webhooks.Setup(p => p.ProvisionAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var controller = new AgentsController(
            registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object],
            webhookProvisioner: webhooks.Object);

        await controller.Update("agent-a", Descriptor("agent-a", "Renamed"), CancellationToken.None);

        webhooks.Verify(
            p => p.ProvisionAsync(It.Is<AgentDescriptor>(d => d.DisplayName == "Renamed"), It.IsAny<CancellationToken>()),
            Times.Once,
            "Without this the downstream target shows the stale display name indefinitely.");
    }

    [Fact]
    public async Task Unregister_WhenWebhookDeprovisionThrows_StillReturnsNoContentAndRemovesAgent()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(Descriptor("agent-a"));
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var webhooks = new Mock<IAgentWebhookProvisioner>();
        webhooks.Setup(p => p.DeprovisionAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("downstream offline"));

        var controller = new AgentsController(
            registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object],
            webhookProvisioner: webhooks.Object);

        var result = await controller.Unregister("agent-a", CancellationToken.None);

        // Deliberately weaker than the create path: the agent is already gone, so a downstream
        // outage must never block the delete.
        result.ShouldBeOfType<NoContentResult>();
        registry.Get(AgentId.From("agent-a")).ShouldBeNull();
        webhooks.Verify(
            p => p.DeprovisionAsync(AgentId.From("agent-a"), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Route agent-id edge validation (#3523) ────────────────────────────────
    // AgentId.From trims and rejects whitespace, so a route segment of "%20" is non-empty on the
    // wire but blank after normalization. Unguarded that throws out of the action and surfaces as
    // an unhandled 500 - a validation failure reported as a server fault.

    [Theory]
    [InlineData(" ")]
    [InlineData("   ")]
    [InlineData("\t")]
    public async Task Unregister_WithBlankAfterNormalizationRouteId_ReturnsBadRequestNotServerError(string agentId)
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        var result = await controller.Unregister(agentId, CancellationToken.None);

        result.ShouldBeOfType<BadRequestObjectResult>();
        // Nothing may be attempted on disk for an id that never parsed.
        writer.Verify(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Unregister_WithPaddedRouteId_DeletesNormalizedAgentId()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        registry.Register(Descriptor("agent-a"));
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.DeleteAsync(AgentId.From("agent-a"), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        var result = await controller.Unregister("  agent-a  ", CancellationToken.None);

        result.ShouldBeOfType<NoContentResult>();
        writer.Verify(w => w.DeleteAsync(AgentId.From("agent-a"), It.IsAny<CancellationToken>()), Times.Once);
        registry.Get(AgentId.From("agent-a")).ShouldBeNull();
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("   ")]
    public void Get_WithBlankAfterNormalizationRouteId_ReturnsBadRequestNotServerError(string agentId)
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var controller = new AgentsController(
            registry, Mock.Of<IAgentSupervisor>(), Mock.Of<IAgentConfigurationWriter>(), [Notifier().Object]);

        controller.Get(agentId).Result.ShouldBeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Update_WithBlankAfterNormalizationRouteId_ReturnsBadRequestAndPersistsNothing()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        var result = await controller.Update("   ", Descriptor("agent-a"), CancellationToken.None);

        result.Result.ShouldBeOfType<BadRequestObjectResult>();
        writer.Verify(w => w.SaveAsync(It.IsAny<AgentDescriptor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Unregister_WithOverlongRouteId_ReturnsBadRequest()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        var overlong = new string('a', AgentDescriptorValidator.MaxAgentIdLength + 1);
        var result = await controller.Unregister(overlong, CancellationToken.None);

        result.ShouldBeOfType<BadRequestObjectResult>();
        writer.Verify(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Unregister_WithIdAtTheLengthBound_IsAccepted()
    {
        var registry = new DefaultAgentRegistry(NullLogger<DefaultAgentRegistry>.Instance);
        var writer = new Mock<IAgentConfigurationWriter>();
        writer.Setup(w => w.DeleteAsync(It.IsAny<AgentId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var controller = new AgentsController(registry, Mock.Of<IAgentSupervisor>(), writer.Object, [Notifier().Object]);

        // Boundary asserted explicitly so the guard cannot drift into rejecting valid ids.
        var atBound = new string('a', AgentDescriptorValidator.MaxAgentIdLength);
        (await controller.Unregister(atBound, CancellationToken.None)).ShouldBeOfType<NoContentResult>();
    }
}
