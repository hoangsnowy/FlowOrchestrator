using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FlowOrchestrator.Core.Abstractions;

namespace FlowOrchestrator.SqlServer;

/// <summary>
/// A number that stands for the steps of a run and their statuses, computed alike here and in SQL, so that a statement can tell
/// whether they are still the ones the engine has read without sending every key.
/// </summary>
/// <remarks>
/// The sum of the first five bytes of <c>SHA2_256(key + '=' + status)</c> over all steps, so the order does not matter. <c>HASHBYTES</c>
/// hashes an <c>NVARCHAR</c> as UTF-16 little endian, which is what a .NET string is in memory. Five bytes leave room for eight million
/// steps in a <c>BIGINT</c>. Two different states collide with a chance of about 1 in 10¹², on top of an equal number of steps.
/// </remarks>
internal static class SqlRunDigest
{
    /// <summary>The same sum over the <c>FlowSteps</c> rows a query selects; <c>0</c> when there are none.</summary>
    public const string Expression =
        "ISNULL(SUM(CONVERT(BIGINT, SUBSTRING(HASHBYTES('SHA2_256', CONVERT(NVARCHAR(400), StepKey + N'=' + Status)), 1, 5))), 0)";

    /// <summary>Computes the digest of <paramref name="steps"/>. O(steps).</summary>
    /// <param name="steps">Every step of the run with its status.</param>
    /// <returns>The value <see cref="Expression"/> has for the same rows.</returns>
    public static long Of(IReadOnlyDictionary<string, StepStatus> steps)
    {
        var sum = 0L;
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        Span<char> text = stackalloc char[400];     // a key has at most 256 characters, a status at most 64
        foreach (var (key, status) in steps)
        {
            var row = text.TryWrite($"{key}={status}", out var length) ? text[..length] : $"{key}={status}".AsSpan();
            SHA256.HashData(MemoryMarshal.AsBytes(row), hash);
            sum += (long)(BinaryPrimitives.ReadUInt64BigEndian(hash) >> 24);
        }

        return sum;
    }
}
