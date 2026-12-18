using System.Reflection;

namespace BotNexus.Cron.Tests;

public sealed class CronStorePathIsolationTests
{
    [Fact]
    public void CronStoreRootPathTests_JoinANonparallelCollection()
    {
        var testClass = typeof(CronStoreRootPathTests);
        var collection = testClass.GetCustomAttributesData()
            .Single(attribute => attribute.AttributeType == typeof(CollectionAttribute));
        collection.ConstructorArguments.ShouldHaveSingleItem().Value.ShouldBe(CronStorePathCollection.Name);
        typeof(CronStorePathCollection).GetCustomAttribute<CollectionDefinitionAttribute>()
            .ShouldNotBeNull().DisableParallelization.ShouldBeTrue();
    }
}
