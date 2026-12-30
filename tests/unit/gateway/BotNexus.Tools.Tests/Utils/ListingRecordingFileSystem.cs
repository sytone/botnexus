using System.Collections.Concurrent;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;

namespace BotNexus.Tools.Tests.Utils;

/// <summary>
/// In-memory file system that records every directory the walker opens through
/// <see cref="IFileSystem.DirectoryInfo"/>, so tests can prove a subtree was never descended into
/// rather than merely filtered out afterwards.
/// </summary>
internal sealed class ListingRecordingFileSystem : MockFileSystem
{
    private readonly RecordingDirectoryInfoFactory _directoryInfo;

    public ListingRecordingFileSystem(IDictionary<string, MockFileData> files, string currentDirectory)
        : base(files, currentDirectory)
    {
        _directoryInfo = new RecordingDirectoryInfoFactory(base.DirectoryInfo, this);
    }

    public override IDirectoryInfoFactory DirectoryInfo => _directoryInfo;

    /// <summary>Full paths passed to <c>DirectoryInfo.New</c>, in call order.</summary>
    public IReadOnlyCollection<string> OpenedDirectories => _directoryInfo.Opened;

    /// <summary>Runs when a directory is opened; lets a test cancel mid-walk at a known point.</summary>
    public Action<string>? OnDirectoryOpened
    {
        get => _directoryInfo.OnOpened;
        set => _directoryInfo.OnOpened = value;
    }

    /// <summary>Whether any opened directory equals or lies beneath <paramref name="path"/>.</summary>
    public bool OpenedAnyUnder(string path)
    {
        var prefix = path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return OpenedDirectories.Any(opened =>
            string.Equals(opened.TrimEnd(Path.DirectorySeparatorChar), prefix.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            || opened.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class RecordingDirectoryInfoFactory(IDirectoryInfoFactory inner, IFileSystem owner) : IDirectoryInfoFactory
    {
        private readonly ConcurrentQueue<string> _opened = new();

        public IReadOnlyCollection<string> Opened => _opened;

        public Action<string>? OnOpened { get; set; }

        public IFileSystem FileSystem => owner;

        public IDirectoryInfo New(string path)
        {
            _opened.Enqueue(owner.Path.GetFullPath(path));
            OnOpened?.Invoke(path);
            return inner.New(path);
        }

        public IDirectoryInfo? Wrap(DirectoryInfo? directoryInfo) => inner.Wrap(directoryInfo);
    }
}
