using System.Collections;

namespace BotNexus.Agent.Providers.Core.Cli;

/// <summary>
/// An ordered set of provider-entry settings a provider contributes for the host to write. Values
/// are strings, booleans, string lists, nested <see cref="ProviderSettings"/> or
/// <see langword="null"/>, which clears a previously saved value: the host records the clear (it
/// may write an explicit null) and <see cref="IProviderConfigurationReader"/> reads the setting
/// back as unset. Insertion order is kept so the written entry reads the same way every time.
/// </summary>
public sealed class ProviderSettings : IEnumerable<KeyValuePair<string, object?>>
{
    private readonly List<KeyValuePair<string, object?>> _entries = [];

    /// <summary>Sets a string setting; <see langword="null"/> clears it so it reads back as unset.</summary>
    public ProviderSettings Set(string name, string? value) => SetValue(name, value);

    /// <summary>Sets a boolean setting.</summary>
    public ProviderSettings Set(string name, bool value) => SetValue(name, value);

    /// <summary>Sets a string-list setting.</summary>
    public ProviderSettings Set(string name, IReadOnlyList<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return SetValue(name, values.ToArray());
    }

    /// <summary>Sets a nested object setting.</summary>
    public ProviderSettings Set(string name, ProviderSettings nested)
    {
        ArgumentNullException.ThrowIfNull(nested);
        return SetValue(name, nested);
    }

    /// <inheritdoc />
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _entries.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // A repeated name replaces the earlier value in place, so callers can refine a setting without
    // changing where it appears in the written entry.
    private ProviderSettings SetValue(string name, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var index = _entries.FindIndex(entry => string.Equals(entry.Key, name, StringComparison.Ordinal));
        if (index >= 0)
            _entries[index] = new(name, value);
        else
            _entries.Add(new(name, value));
        return this;
    }
}
