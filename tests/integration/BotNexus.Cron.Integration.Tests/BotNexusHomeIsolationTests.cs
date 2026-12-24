using BotNexus.Cron.Tests;

namespace BotNexus.Cron.Integration.Tests;

/// <summary>
/// Prevents the ambient-home fixture in this assembly from racing other collections (#4817).
/// Collection definitions are assembly-local, so this assembly links and checks its own.
/// </summary>
public sealed class BotNexusHomeIsolationTests
{
    [Theory]
    [InlineData(typeof(CronStoreRootPathTests))]
    public void HomeMutatingTestClass_JoinsTheSharedNonparallelCollection(Type testClass)
        => BotNexusHomeCollection.AssertJoinsSharedNonparallelCollection(testClass);
}
