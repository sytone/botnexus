using System.IO.Abstractions;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>
/// The gateway's token refresh rewrites <c>auth.json</c>, which holds every instance's sign-in, so
/// it must neither truncate the file nor overwrite a CLI sign-in that holds the shared lock.
/// </summary>
public sealed class AuthFileCredentialStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "botnexus-gateway-auth-" + Guid.NewGuid().ToString("N"));
    private readonly string _authPath;
    private readonly FileSystem _fileSystem = new();

    public AuthFileCredentialStoreTests()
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
    public void Replace_WhileAnotherWriterHoldsTheAuthFile_StoresNothing()
    {
        var store = NewStore();
        var expected = LoadEntry(store, "copilot-acme");
        var before = File.ReadAllText(_authPath);

        using (new AuthFileLock(_fileSystem, TimeSpan.Zero).TryAcquire(_authPath).ShouldNotBeNull())
        {
            store.Replace("copilot-acme", expected, new AuthFileEntry { Access = "acme-new" }, () => true).ShouldBeFalse();
        }

        File.ReadAllText(_authPath).ShouldBe(before);
        expected.AttributionUnavailable.ShouldBeTrue();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private AuthFileCredentialStore NewStore()
        => new(_fileSystem, NullLogger.Instance, new AuthFilePaths(_authPath, _authPath + ".legacy-absent"), new AuthFileLock(_fileSystem, TimeSpan.Zero));

    private static AuthFileEntry LoadEntry(AuthFileCredentialStore store, string key)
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
