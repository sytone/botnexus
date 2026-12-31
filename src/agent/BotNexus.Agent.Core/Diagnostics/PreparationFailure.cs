using System.Diagnostics;
using BotNexus.Agent.Core.Types;
using BotNexus.Agent.Providers.Core.ProviderExecution;

namespace BotNexus.Agent.Core.Diagnostics;

// Per admission: only the terminal owner reports, and only if this exact failure escaped retries.
internal sealed class PreparationFailure
{
    private Exception? _failure;

    internal async Task<T> ObserveAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _failure = error;
            throw;
        }
    }

    internal string Describe(Exception error, Action<string>? observer, AgentRunId run, string? session)
    {
        if (!ReferenceEquals(_failure, error) && error is not (ProviderPreparationException or ProviderTransientPreparationException))
            return error.Message;

        if (observer is not null)
        {
            // Do not format the exception, source paths, parameters, data or inner exceptions.
            var method = new StackTrace(error, false).GetFrame(0)?.GetMethod();
            var origin = method?.Name == "MoveNext" ? method.DeclaringType?.Name : method?.Name;
            DiagnosticNotification.Report(observer,
                $"Provider preparation failed: {SafeName(error.GetType().Name)} at {SafeName(origin)}; session={SafeName(session)} run={SafeName(run.Value)}");
        }
        return error is ProviderPreparationException ? error.Message : "Provider execution preparation failed.";
    }

    private static string SafeName(string? value) => string.IsNullOrEmpty(value) ? "unknown"
        : new string(value.Take(160).Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':' ? c : '_').ToArray());
}
