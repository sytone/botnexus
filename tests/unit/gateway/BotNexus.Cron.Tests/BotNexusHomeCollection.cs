using System.Reflection;

namespace BotNexus.Cron.Tests;

/// <summary>
/// Serialises ambient-home fixtures within this assembly and prevents overlap with readers
/// in other collections. BOTNEXUS_HOME is process-wide, not scoped to a fixture (#4817).
/// </summary>
[CollectionDefinition(BotNexusHomeCollection.Name, DisableParallelization = true)]
public sealed class BotNexusHomeCollection
{
    /// <summary>The shared collection for test classes that change the process home.</summary>
    public const string Name = "BOTNEXUS_HOME";

    /// <summary>
    /// Asserts that <paramref name="testClass"/> joins this collection and that its own assembly
    /// defines the collection as non-parallel. Shared by the unit and integration assemblies, which
    /// each link this file because collection definitions are assembly-local.
    /// </summary>
    public static void AssertJoinsSharedNonparallelCollection(Type testClass)
    {
        var collection = testClass.GetCustomAttributesData()
            .SingleOrDefault(attribute => attribute.AttributeType == typeof(CollectionAttribute));
        collection.ShouldNotBeNull($"{testClass.Name} mutates process-wide BOTNEXUS_HOME and must be isolated.");
        collection.ConstructorArguments.ShouldHaveSingleItem().Value.ShouldBe(Name);

        var definitions = testClass.Assembly.GetTypes()
            .Where(type => type.GetCustomAttributesData().Any(attribute =>
                attribute.AttributeType == typeof(CollectionDefinitionAttribute) &&
                attribute.ConstructorArguments.Count == 1 &&
                Equals(attribute.ConstructorArguments[0].Value, Name)))
            .ToArray();

        var definitionType = definitions.ShouldHaveSingleItem();
        var definition = definitionType.GetCustomAttribute<CollectionDefinitionAttribute>();
        definition.ShouldNotBeNull();
        definition.DisableParallelization.ShouldBeTrue(
            "home-mutating fixtures must not overlap each other or other test collections");
    }
}
