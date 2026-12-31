using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotNexus.Agent.Providers.Core.Diagnostics;

/// <summary>
/// Shared ActivitySource for BotNexus provider instrumentation.
/// </summary>
public static class ProviderDiagnostics
{
    public const string SourceName = "BotNexus.Providers";

    public static readonly ActivitySource Source = new(SourceName);

    private static ILoggerFactory _loggerFactory = NullLoggerFactory.Instance;

    /// <summary>
    /// Ambient logger factory for provider code paths that are static conversion helpers and
    /// therefore have no logger injected (the message converters). Composition roots set this once
    /// so those seams can report anomalies — such as dropped image content parts (#2485) — instead of
    /// failing silently. Defaults to <see cref="NullLoggerFactory"/>.
    /// </summary>
    public static ILoggerFactory LoggerFactory
    {
        get => Volatile.Read(ref _loggerFactory);
        set => Volatile.Write(ref _loggerFactory, value ?? NullLoggerFactory.Instance);
    }

    /// <summary>
    /// Restores <see cref="NullLoggerFactory"/> only while <paramref name="owner"/> is still the
    /// ambient factory. The compare and reset are one atomic step, so a host releasing its factory can
    /// never overwrite a factory another host in the same process installed in the meantime.
    /// </summary>
    /// <param name="owner">The factory the caller installed.</param>
    /// <returns><see langword="true"/> when the caller's factory was released.</returns>
    public static bool ReleaseLoggerFactory(ILoggerFactory owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return ReferenceEquals(
            Interlocked.CompareExchange(ref _loggerFactory, NullLoggerFactory.Instance, owner),
            owner);
    }

    /// <summary>
    /// Creates a logger from the ambient <see cref="LoggerFactory"/> for a static provider helper.
    /// </summary>
    public static ILogger CreateLogger(string categorySuffix) =>
        Volatile.Read(ref _loggerFactory).CreateLogger($"{SourceName}.{categorySuffix}");
}
