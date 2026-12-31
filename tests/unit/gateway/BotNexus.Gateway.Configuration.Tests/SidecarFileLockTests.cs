using System.IO.Abstractions;
using NSubstitute;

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

    [Theory]
    [InlineData(unchecked((int)0x80070070))] // ERROR_DISK_FULL
    [InlineData(unchecked((int)0x80070003))] // ERROR_PATH_NOT_FOUND
    public async Task TryAcquire_OpenFailsForAReasonOtherThanAnotherHolder_SurfacesTheFailureWithoutRetrying(int hResult)
    {
        var fileSystem = FailingOpen(new IOException("not contention", hResult));
        var authFileLock = new SidecarFileLock(fileSystem, TimeSpan.Zero);
        var authPath = Path.Combine(_root, "auth.json");

        Should.Throw<IOException>(() => authFileLock.TryAcquire(authPath)).HResult.ShouldBe(hResult);
        (await Should.ThrowAsync<IOException>(() => authFileLock.TryAcquireAsync(authPath, CancellationToken.None))).HResult.ShouldBe(hResult);
        fileSystem.FileStream.Received(2).New(Arg.Any<string>(), Arg.Any<FileMode>(), Arg.Any<FileAccess>(), Arg.Any<FileShare>());
    }

    [Theory]
    [InlineData(unchecked((int)0x80070020))] // ERROR_SHARING_VIOLATION
    [InlineData(unchecked((int)0x80070021))] // ERROR_LOCK_VIOLATION
    public void TryAcquire_SharingOrLockViolation_IsReportedAsAnotherHolder(int hResult)
    {
        var authFileLock = new SidecarFileLock(FailingOpen(new IOException("held", hResult)), TimeSpan.Zero);

        authFileLock.TryAcquire(Path.Combine(_root, "auth.json")).ShouldBeNull();
    }

    private IFileSystem FailingOpen(IOException failure)
    {
        var fileSystem = Substitute.For<IFileSystem>();
        fileSystem.Path.Returns(_fileSystem.Path);
        fileSystem.Directory.Returns(_fileSystem.Directory);
        fileSystem.FileStream.New(Arg.Any<string>(), Arg.Any<FileMode>(), Arg.Any<FileAccess>(), Arg.Any<FileShare>())
            .Returns(_ => throw failure);
        return fileSystem;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
