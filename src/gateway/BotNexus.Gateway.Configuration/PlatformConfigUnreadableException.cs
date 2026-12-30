namespace BotNexus.Gateway.Configuration;

/// <summary>
/// Thrown by a one-shot configuration read when the authoritative source - the SQLite store, or
/// the projection when no store exists - rejects its load.
/// </summary>
/// <remarks>
/// Derives from <see cref="IOException"/> because the failure is an unreadable persisted source;
/// callers that already degrade on I/O failure keep doing so, while callers that report
/// configuration state must surface it instead of presenting an empty configuration.
/// </remarks>
public sealed class PlatformConfigUnreadableException : IOException
{
    /// <summary>Creates the exception with the source's reason and the underlying failure.</summary>
    public PlatformConfigUnreadableException(string message, Exception? innerException)
        : base(innerException is null ? message : $"{message} {innerException.Message}", innerException)
    {
    }
}