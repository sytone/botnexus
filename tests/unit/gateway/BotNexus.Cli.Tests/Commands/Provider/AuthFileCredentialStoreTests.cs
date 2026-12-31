using System.IO.Abstractions;
using BotNexus.Agent.Providers.Core.Cli;
using BotNexus.Cli.Commands.Provider;
using BotNexus.Gateway.Configuration;

namespace BotNexus.Cli.Tests.Commands.Provider;

/// <summary>
/// The CLI's <c>auth.json</c> store holds every instance's sign-in, so a save must never leave the
/// file truncated or a staged copy of the tokens behind.
/// </summary>
public sealed class AuthFileCredentialStoreTests
{
    [Fact]
    public async Task SaveAsync_ReplacesTheFileWholeAndLeavesNoStagedCopy()
    {
        var home = NewHome();
        try
        {
            var store = new AuthFileCredentialStore();
            await store.SaveAsync(home, "first", Record("first-access"), CancellationToken.None);
            await store.SaveAsync(home, "second", Record("second-access"), CancellationToken.None);

            (await store.ReadAsync(home, "first", CancellationToken.None)).ShouldNotBeNull().Access.ShouldBe("first-access");
            (await store.ReadAsync(home, "second", CancellationToken.None)).ShouldNotBeNull().Access.ShouldBe("second-access");
            Directory.GetFiles(home).Select(Path.GetFileName).ShouldBe(["auth.json"]);
            if (!OperatingSystem.IsWindows())
                File.GetUnixFileMode(Path.Combine(home, "auth.json")).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_WhenTheSwapFails_RemovesTheStagedTokens()
    {
        var home = NewHome();
        try
        {
            // A directory where auth.json belongs makes the final swap fail after the tokens are staged.
            Directory.CreateDirectory(Path.Combine(home, "auth.json"));

            await Should.ThrowAsync<IOException>(
                () => new AuthFileCredentialStore().SaveAsync(home, "first", Record("first-access"), CancellationToken.None));

            Directory.GetFiles(home).ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_WhileAnotherWriterHoldsTheAuthFile_SavesNothing()
    {
        var home = NewHome();
        try
        {
            var fileSystem = new FileSystem();
            var authPath = Path.Combine(home, "auth.json");
            using (new SidecarFileLock(fileSystem, TimeSpan.Zero).TryAcquire(authPath).ShouldNotBeNull())
            {
                await Should.ThrowAsync<IOException>(
                    () => new AuthFileCredentialStore(fileSystem, TimeSpan.Zero).SaveAsync(home, "first", Record("first-access"), CancellationToken.None));
            }

            File.Exists(authPath).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Fact]
    public async Task ReplaceAsync_StoresTheReplacementOnlyWhileTheExpectedSignInIsStored()
    {
        var home = NewHome();
        try
        {
            var store = new AuthFileCredentialStore();
            await store.SaveAsync(home, "first", Record("stale-access"), CancellationToken.None);

            (await store.ReplaceAsync(home, "first", Record("stale-access"), Record("refreshed-access"), CancellationToken.None))
                .ShouldBeTrue();
            (await store.ReplaceAsync(home, "first", Record("stale-access"), Record("overtaken-access"), CancellationToken.None))
                .ShouldBeFalse();
            (await store.ReplaceAsync(home, "absent", Record("stale-access"), Record("orphan-access"), CancellationToken.None))
                .ShouldBeFalse();

            (await store.ReadAsync(home, "first", CancellationToken.None)).ShouldNotBeNull().Access.ShouldBe("refreshed-access");
            (await store.ReadAsync(home, "absent", CancellationToken.None)).ShouldBeNull();
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    private static OAuthCredentialRecord Record(string access)
        => new("oauth", "refresh", access, ExpiresUnixMs: 0, Endpoint: null, Host: null);

    private static string NewHome()
    {
        var home = Path.Combine(Path.GetTempPath(), "botnexus-auth-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        return home;
    }
}
