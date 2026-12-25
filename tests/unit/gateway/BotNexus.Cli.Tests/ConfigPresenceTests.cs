using System.IO.Abstractions.TestingHelpers;
using BotNexus.Cli;
using Shouldly;

namespace BotNexus.Cli.Tests;

/// <summary>
/// #3823: in-process presence checks that need no physical home. The store-only case, which needs a
/// real SQLite file, lives in <c>BotNexus.Cli.Integration.Tests.ConfigPresenceTests</c>.
/// </summary>
public sealed class ConfigPresenceTests
{
    private readonly MockFileSystem _fileSystem = new();
    private readonly string _configPath = Path.Combine(Path.GetTempPath(), "botnexus-config-presence", "config.json");

    [Fact]
    public void Exists_WithFileButNoStore_IsTrue()
    {
        _fileSystem.AddFile(_configPath, new MockFileData("""{ "gateway": {} }"""));
        ConfigPresence.Exists(_configPath, _fileSystem).ShouldBeTrue();
    }

    /// <summary>
    /// The genuinely-unconfigured home must still be refused, so the fix does not turn a loud,
    /// correct failure into a silent one reporting defaults.
    /// </summary>
    [Fact]
    public void Exists_WithNeitherSource_IsFalse()
    {
        ConfigPresence.Exists(_configPath, _fileSystem).ShouldBeFalse();
    }

    [Fact]
    public void NotFoundMessage_NamesBothSources()
    {
        var message = ConfigPresence.NotFoundMessage(_configPath);
        message.ShouldContain("SQLite store",
            customMessage: "the operator must not be sent to 'botnexus init' when the real problem " +
                           "is a store they expected to be present");
    }
}
