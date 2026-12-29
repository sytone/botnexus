using System.IO.Abstractions;

namespace BotNexus.Gateway.Configuration.Tests;

/// <summary>
/// The CLI sign-in and the gateway refresh serialise their <c>auth.json</c> rewrites on this lock,
/// so contention must be reported as a timeout and other failures must surface.
/// </summary>
public sealed class SidecarFileLockTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "botnexus-auth-lock-" + Guid.NewGuid().ToString("N"));
    private readonly FileSystem _fileSystem = new();

    [Fact]
    public async Task TryAcquire_WhileAnotherHandleHoldsTheLock_TimesOutUntilItIsReleased()
    {
        var authPath = Path.Combine(_root, "auth.json");
        var authFileLock = new SidecarFileLock(_fileSystem, TimeSpan.Zero);

        using (authFileLock.TryAcquire(authPath).ShouldNotBeNull())
        {
            authFileLock.TryAcquire(authPath).ShouldBeNull();
            (await authFileLock.TryAcquireAsync(authPath, CancellationToken.None)).ShouldBeNull();
        }

        using var reacquired = authFileLock.TryAcquire(authPath);
        reacquired.ShouldNotBeNull();
        File.Exists(Path.Combine(_root, "locks", "auth.json.lock")).ShouldBeTrue();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
