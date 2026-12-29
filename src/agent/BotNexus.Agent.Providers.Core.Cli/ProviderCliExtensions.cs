using System.CommandLine;
using System.CommandLine.Parsing;

namespace BotNexus.Agent.Providers.Core.Cli;

/// <summary>
/// Extends <c>botnexus provider add</c> for one provider type that needs more than the common
/// options, or validation of its own. The host adds the form's options to the command and, when
/// <c>--type</c> names <see cref="ProviderType"/>, lets the form build the provider entry instead
/// of the generic OpenAI-compatible patch.
/// </summary>
public interface IProviderAddContributor
{
    /// <summary>The <c>--type</c> value this contributor handles, matched case-insensitively.</summary>
    string ProviderType { get; }

    /// <summary>A sentence appended to the <c>--type</c> help text describing when to use this type.</summary>
    string TypeHelp { get; }

    /// <summary>
    /// Creates the options and binder for one command instance. Called once per command build, so
    /// the options are never shared between command trees.
    /// </summary>
    IProviderAddForm CreateForm();
}

/// <summary>The provider-specific options of one <c>provider add</c> command instance.</summary>
public interface IProviderAddForm
{
    /// <summary>Options added after <c>--api-key</c>, in this order.</summary>
    IReadOnlyList<Option> Options { get; }

    /// <summary>
    /// Validates the request and builds the provider entry to write. Validation of the common
    /// <c>--name</c> option has already happened.
    /// </summary>
    /// <param name="request">The common option values.</param>
    /// <param name="parseResult">The parse result, for reading this form's <see cref="Options"/>.</param>
    ProviderAddBinding Bind(ProviderAddRequest request, ParseResult parseResult);
}

/// <summary>The common <c>provider add</c> option values.</summary>
/// <param name="Name">The provider instance name.</param>
/// <param name="ApiKey">The <c>--api-key</c> value.</param>
/// <param name="BaseUrl">The <c>--base-url</c> value.</param>
/// <param name="DefaultModel">The <c>--default-model</c> value.</param>
/// <param name="Models">The <c>--model</c> values, in the order given.</param>
/// <param name="Enabled">Whether the provider is enabled (<c>--disabled</c> not given).</param>
public sealed record ProviderAddRequest(
    string Name,
    string? ApiKey,
    string? BaseUrl,
    string? DefaultModel,
    IReadOnlyList<string> Models,
    bool Enabled);

/// <summary>
/// The outcome of <see cref="IProviderAddForm.Bind"/>: either an operator-facing error, or the
/// settings to write and the label used in the confirmation line.
/// </summary>
public sealed class ProviderAddBinding
{
    private ProviderAddBinding(string? error, string label, ProviderSettings? settings)
    {
        Error = error;
        Label = label;
        Settings = settings;
    }

    /// <summary>The validation error; <see langword="null"/> when the request is valid.</summary>
    public string? Error { get; }

    /// <summary>How the provider is described in the confirmation line, for example "Example provider".</summary>
    public string Label { get; }

    /// <summary>The entry settings to write; <see langword="null"/> when <see cref="Error"/> is set.</summary>
    public ProviderSettings? Settings { get; }

    /// <summary>Rejects the request with an operator-facing message (plain text, not markup).</summary>
    public static ProviderAddBinding Invalid(string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        return new(error, string.Empty, null);
    }

    /// <summary>Accepts the request.</summary>
    /// <param name="label">How the provider is described in the confirmation line.</param>
    /// <param name="settings">The entry settings to write, in order.</param>
    public static ProviderAddBinding Valid(string label, ProviderSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(settings);
        return new(null, label, settings);
    }
}

/// <summary>
/// Describes how a provider type is authenticated in <c>botnexus provider list</c>, for types whose
/// credentials are not a plain API key.
/// </summary>
public interface IProviderAuthDisplayContributor
{
    /// <summary>The provider <c>type</c> this contributor describes, matched case-insensitively.</summary>
    string ProviderType { get; }

    /// <summary>Returns the Spectre markup for the Auth column. The value is never validated live.</summary>
    /// <param name="snapshot">The configured authentication values.</param>
    string Describe(ProviderAuthSnapshot snapshot);
}

/// <summary>The configured authentication values of one provider entry.</summary>
/// <param name="ApiKey">The configured <c>apiKey</c>.</param>
/// <param name="AuthenticationType">The configured <c>authentication.type</c>.</param>
public sealed record ProviderAuthSnapshot(string? ApiKey, string? AuthenticationType);

/// <summary>
/// Declares that configuring a provider type takes effect only after a gateway restart. Offline
/// configuration commands print the reason in their activation receipt.
/// </summary>
public interface IProviderActivationNotice
{
    /// <summary>The provider <c>type</c> the notice applies to, matched case-insensitively.</summary>
    string ProviderType { get; }

    /// <summary>What needs the restart, completing "Restart required: yes for ...".</summary>
    string RestartReason { get; }
}
