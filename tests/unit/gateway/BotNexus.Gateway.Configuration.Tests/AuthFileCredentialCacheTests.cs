using System.IO.Abstractions;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>
/// The gateway's token refresh rewrites <c>auth.json</c>, which holds every instance's sign-in, so
/// it must neither truncate the file nor overwrite a CLI sign-in that holds the shared lock.
/// </summary>
public sealed class AuthFileCredentialCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "botnexus-gateway-auth-" + Guid.NewGuid().ToString("N"));
    private readonly string _authPath;
    private readonly FileSystem _fileSystem = new();

    public AuthFileCredentialCacheTests()
    {
        Directory.CreateDirectory(_root);
        _authPath = Path.Combine(_root, "auth.json");
        File.WriteAllText(_authPath, """
            {
              "copilot-acme": { "type": "oauth", "refresh": "acme-refresh", "access": "acme-old", "expires": 1 },
              "copilot-contoso": { "type": "oauth", "refresh": "contoso-refresh", "access": "contoso-access", "expires": 2 }
            }
            """);
    }

    [Fact]
    public void Replace_KeepsOtherEntriesAndLeavesNoStagedCopy()
    {
        var store = NewStore();
        var expected = LoadEntry(store, "copilot-acme");

        store.Replace("copilot-acme", expected, new AuthFileEntry { Refresh = "acme-refresh", Access = "acme-new", Expires = 3 }, () => true)
            .ShouldBeTrue();

        var saved = ReadAccessTokens();
        saved["copilot-acme"].ShouldBe("acme-new");
        saved["copilot-contoso"].ShouldBe("contoso-access");
        Directory.GetFiles(_root).Select(Path.GetFileName).ShouldBe(["auth.json"]);
    }

    [Fact]
    public void Replace_WhileAnotherWriterHoldsTheAuthFile_FailsAndStoresNothing()
    {
        var store = NewStore();
        var expected = LoadEntry(store, "copilot-acme");
        var before = File.ReadAllText(_authPath);

        // A timeout is not a lost race: the refreshed sign-in exists nowhere else, so the caller must see a failure.
        using (new SidecarFileLock(_fileSystem, TimeSpan.Zero).TryAcquire(_authPath).ShouldNotBeNull())
        {
            Should.Throw<IOException>(() => store.Replace("copilot-acme", expected, new AuthFileEntry { Access = "acme-new" }, () => true));
        }

        File.ReadAllText(_authPath).ShouldBe(before);
        expected.AttributionUnavailable.ShouldBeTrue();
    }

    [Fact]
    public void Replace_AfterASignInThatKeptTheFileStamp_StoresNothing()
    {
        var store = NewStore();
        var expected = LoadEntry(store, "copilot-acme");
        var stamp = File.GetLastWriteTimeUtc(_authPath);

        // A coarse-grained filesystem can report the same length and stamp after a concurrent sign-in.
        File.WriteAllText(_authPath, File.ReadAllText(_authPath).Replace("acme-old", "acme-cli", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(_authPath, stamp);

        store.Replace("copilot-acme", expected, new AuthFileEntry { Refresh = "acme-refresh", Access = "acme-new", Expires = 3 }, () => true)
            .ShouldBeFalse();

        ReadAccessTokens()["copilot-acme"].ShouldBe("acme-cli");
        LoadEntry(store, "copilot-acme").Access.ShouldBe("acme-cli");
    }

    [Fact]
    public void Replace_AfterAnotherEntryRotatedWithTheSameStamp_KeepsThatRotation()
    {
        var store = NewStore();
        var expected = LoadEntry(store, "copilot-acme");
        var stamp = File.GetLastWriteTimeUtc(_authPath);

        File.WriteAllText(_authPath, File.ReadAllText(_authPath).Replace("contoso-access", "contoso-ROTATE", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(_authPath, stamp);

        store.Replace("copilot-acme", expected, new AuthFileEntry { Refresh = "acme-refresh", Access = "acme-new", Expires = 3 }, () => true)
            .ShouldBeTrue();

        var saved = ReadAccessTokens();
        saved["copilot-acme"].ShouldBe("acme-new");
        saved["copilot-contoso"].ShouldBe("contoso-ROTATE");
        LoadEntry(store, "copilot-contoso").Access.ShouldBe("contoso-ROTATE");
    }

    [Fact]
    public void Replace_WhenTheWriteFails_PublishesNothing()
    {
        var primary = Path.Combine(_root, "home-auth.json");
        Directory.CreateDirectory(primary);
        var store = NewStore(new AuthFilePaths(primary, _authPath));
        var expected = LoadEntry(store, "copilot-acme");

        Should.Throw<IOException>(() => store.Replace(
            "copilot-acme", expected, new AuthFileEntry { Refresh = "acme-refresh", Access = "acme-new", Expires = 3 }, () => true));

        var cached = LoadEntry(store, "copilot-acme");
        cached.ShouldBeSameAs(expected);
        cached.AttributionUnavailable.ShouldBeTrue();
    }

    [Fact]
    public void Replace_WhileTheHomeFileIsUnreadable_FailsAndKeepsItsSignIns()
    {
        var primary = Path.Combine(_root, "home-auth.json");
        const string Unreadable = "{ \"other-signin\": { \"access\": \"keep-me\" ";
        File.WriteAllText(primary, Unreadable);
        var store = NewStore(new AuthFilePaths(primary, _authPath));
        var expected = LoadEntry(store, "copilot-acme");

        // Only the legacy file was readable; writing its entries over the home file would destroy the home sign-ins.
        Should.Throw<IOException>(() => store.Replace(
            "copilot-acme", expected, new AuthFileEntry { Refresh = "acme-refresh", Access = "acme-new", Expires = 3 }, () => true));

        File.ReadAllText(primary).ShouldBe(Unreadable);
        expected.AttributionUnavailable.ShouldBeTrue();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private AuthFileCredentialCache NewStore()
        => NewStore(new AuthFilePaths(_authPath, _authPath + ".legacy-absent"));

    private AuthFileCredentialCache NewStore(AuthFilePaths paths)
        => new(_fileSystem, NullLogger.Instance, paths, new SidecarFileLock(_fileSystem, TimeSpan.Zero));

    private static AuthFileEntry LoadEntry(AuthFileCredentialCache store, string key)
    {
        store.Synchronize();
        store.TryGet(key, [], out _, out var entry).ShouldBeTrue();
        return entry;
    }

    private Dictionary<string, string> ReadAccessTokens()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(_authPath));
        return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetProperty("access").GetString() ?? string.Empty);
    }
}
