namespace BotNexus.Skills.Tests;

/// <summary>
/// A throwaway BotNexus home directory on disk, optionally pre-seeded with an operator-authored
/// example skill, for tests that exercise real seeding and data-directory resolution.
/// </summary>
internal sealed class IsolatedHome : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "botnexus-4861-startup-" + Guid.NewGuid().ToString("N"));
    public string ExampleSkillPath => System.IO.Path.Combine(Path, ".botnexus", "skills", "example-skill", "SKILL.md");

    public IsolatedHome(bool seedExample = true)
    {
        Directory.CreateDirectory(Path);
        if (seedExample)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ExampleSkillPath)
                ?? throw new InvalidOperationException("Example skill parent missing."));
            File.WriteAllText(ExampleSkillPath, "preseeded operator skill\n");
        }
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
