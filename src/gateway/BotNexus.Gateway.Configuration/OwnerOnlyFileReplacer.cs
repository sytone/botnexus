using System.IO.Abstractions;
using System.Text;

namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Rewrites a secret-bearing file, such as <c>auth.json</c>, so that it is never truncated in place
/// and its content never sits in a file other accounts can read. Shared by every process that
/// writes the file, so the gateway's token refresh and the CLI's sign-in apply one discipline.
/// </summary>
/// <remarks>
/// The content is staged in a sibling that is created empty, narrowed to its owner and only then
/// written, so the secret never exists under the inherited ACL or umask. On Unix the sibling is
/// created owner-only, so no other account can open it before it is narrowed. The staged file is
/// swapped in whole; a failed or interrupted write leaves the previous file intact and removes the
/// staged copy (#2392).
/// </remarks>
public sealed class OwnerOnlyFileReplacer
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly IFileSystem _fileSystem;

    /// <summary>Creates a replacer over <paramref name="fileSystem"/>.</summary>
    public OwnerOnlyFileReplacer(IFileSystem fileSystem)
    {
        _fileSystem = fileSystem;
    }

    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="content"/>, creating its directory when
    /// needed.
    /// </summary>
    /// <exception cref="IOException">
    /// The staged file, or on Windows the file it replaces, could not be restricted to its owner, so
    /// nothing was published; or the write or swap failed, leaving the previous file in place.
    /// </exception>
    public void Replace(string path, string content)
    {
        var directory = _fileSystem.Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            _fileSystem.Directory.CreateDirectory(directory);

        var stagedPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (_fileSystem.FileStream.New(stagedPath, StagedFileOptions()))
            {
            }

            // Windows applies the owner-only ACL by path, which needs the staged file closed; the
            // file is still empty, so nothing secret existed under the inherited permissions.
            if (SecureFilePermissions.RestrictToOwner(_fileSystem, stagedPath) == FilePermissionOutcome.Failed)
                throw new IOException("The staged secret file could not be restricted to its owner; nothing was written.");

            using (var staged = _fileSystem.FileStream.New(stagedPath, FileMode.Truncate, FileAccess.Write, FileShare.None))
            {
                var bytes = Utf8NoBom.GetBytes(content);
                staged.Write(bytes, 0, bytes.Length);
                staged.Flush(flushToDisk: true);
            }

            // File.Replace keeps working while a reader holds the target open with delete sharing,
            // where an overwriting move fails on Windows; it needs an existing target.
            if (_fileSystem.File.Exists(path))
            {
                // On Windows File.Replace keeps the replaced file's ACL, so a broadly readable
                // previous file would publish the new secret under its grants.
                if (OperatingSystem.IsWindows() && SecureFilePermissions.RestrictToOwner(_fileSystem, path) == FilePermissionOutcome.Failed)
                    throw new IOException("The existing secret file could not be restricted to its owner; nothing was replaced.");

                _fileSystem.File.Replace(stagedPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
                _fileSystem.File.Move(stagedPath, path);
        }
        finally
        {
            if (_fileSystem.File.Exists(stagedPath))
                _fileSystem.File.Delete(stagedPath);
        }

        // A moved file keeps the staged file's permissions; narrowing again covers a filesystem
        // that applied its own defaults during the swap.
        SecureFilePermissions.RestrictToOwner(_fileSystem, path);
    }

    private static FileStreamOptions StagedFileOptions()
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = SecureFilePermissions.OwnerOnlyMode;

        return options;
    }
}
