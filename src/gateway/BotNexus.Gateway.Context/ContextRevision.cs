using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BotNexus.Gateway.Context;

/// <summary>Reflection-free dependency fingerprints with unambiguous field and group boundaries.</summary>
public static class ContextRevision
{
    /// <summary>
    /// Hashes typed producer inputs without serializing object graphs or relying on provider-visible
    /// revision text. Null and empty values, and differently grouped dependencies, remain distinct.
    /// </summary>
    public static string Compute(params IReadOnlyList<string?>[] dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (var group in dependencies)
        {
            ArgumentNullException.ThrowIfNull(group);
            BinaryPrimitives.WriteInt32LittleEndian(length, group.Count);
            hash.AppendData(length);
            foreach (var value in group)
            {
                var bytes = value is null ? null : Encoding.UTF8.GetBytes(value);
                BinaryPrimitives.WriteInt32LittleEndian(length, bytes?.Length ?? -1);
                hash.AppendData(length);
                if (bytes is not null)
                    hash.AppendData(bytes);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
