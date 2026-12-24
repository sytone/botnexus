using BotNexus.Domain.Primitives;
using BotNexus.Gateway.Webhooks;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Persistence.Seam.Tests.Webhooks;

/// <summary>Real SQLite stores (in memory) for webhook seam tests.</summary>
internal sealed class WebhookSeamStoreFixture : IDisposable
{
    private readonly InMemorySqliteDatabase _registrationDb = new();
    private readonly InMemorySqliteDatabase _runDb = new();

    public SqliteWebhookRegistrationStore CreateRegistrationStore()
        => new(_registrationDb.DataSource, logger: NullLogger<SqliteWebhookRegistrationStore>.Instance);

    public SqliteWebhookRunStore CreateRunStore()
        => new(_runDb.DataSource, logger: NullLogger<SqliteWebhookRunStore>.Instance);

    public async Task<WebhookRegistration> SeedRegistrationAsync()
    {
        var registration = new WebhookRegistration
        {
            Id = WebhookId.Create(),
            Label = "original",
            AgentId = AgentId.From("webhook-seam-agent"),
            Secret = "webhook-seam-secret",
            DefaultResponseMode = WebhookResponseMode.Async,
            Enabled = true,
            CreatedAt = new DateTimeOffset(2026, 9, 30, 4, 0, 0, TimeSpan.Zero),
        };

        return await CreateRegistrationStore().CreateAsync(registration);
    }

    public void Dispose()
    {
        _registrationDb.Dispose();
        _runDb.Dispose();
    }
}
