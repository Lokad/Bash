using System;
using System.Buffers;
using System.Threading;
using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Helpers;

/// <summary>
/// Retains per-character glob activity metadata; empty storage means every position is active.
/// </summary>
public sealed class GlobMask(ReadOnlyMemory<byte> mask)
{
    internal const int SyntaxScanBlockBytes = 4096;
    internal static readonly GlobMask AllActive = new(ReadOnlyMemory<byte>.Empty);
    private static readonly GlobSyntaxBytes EscapeBytes = new("\\"u8);
    private static readonly GlobSyntaxBytes SyntaxBytes = new("\\*?["u8);

    /// <summary> Byte value meaning glob metacharacters are active at this position. </summary>
    public const byte Active = 1;

    public ReadOnlyMemory<byte> Memory => mask;

    public GlobMaskSpan AsSpan() => new(mask.Span);

    /// <summary>Removes active backslash escapes while retaining which resulting bytes are literal.</summary>
    /// <returns>False for a terminal active backslash, which stays in the returned pattern.</returns>
    internal bool TryUnescape(ShellValue value, EvaluationMemory memory, CancellationToken cancellationToken,
        out ShellValue unescaped, out GlobMask unescapedMask) =>
        TryUnescape(value, memory, memory.Workspace, cancellationToken, out unescaped, out unescapedMask);

    /// <summary>Admits decoded bytes and activity against an explicit owner through their last use.</summary>
    internal bool TryUnescape(ShellValue value, EvaluationMemory memory, MemoryCapacity owner, CancellationToken cancellationToken,
        out ShellValue unescaped, out GlobMask unescapedMask)
    {
        var firstEscape = AsSpan().IndexOfActiveByte(value.Bytes.Span, EscapeBytes, 0, cancellationToken);
        return TryUnescapeAt(value, firstEscape, memory, owner, cancellationToken, out unescaped, out unescapedMask);
    }

    /// <summary>Reuses the syntax-free prefix for escape decoding and wildcard classification.</summary>
    internal bool TryUnescapeAndClassify(ShellValue value, EvaluationMemory memory, CancellationToken cancellationToken,
        out ShellValue unescaped, out GlobMask unescapedMask, out bool literal)
    {
        var complete = TryUnescapeAndClassify(value, memory, memory.Workspace, cancellationToken,
            out unescaped, out unescapedMask, out var firstWildcard);
        literal = firstWildcard < 0;
        return complete;
    }

    /// <summary>Locates the first active wildcard after escape decoding, with -1 for literal spelling.</summary>
    internal bool TryUnescapeAndClassify(ShellValue value, EvaluationMemory memory, MemoryCapacity owner,
        CancellationToken cancellationToken, out ShellValue unescaped, out GlobMask unescapedMask, out int firstWildcard)
    {
        var bytes = value.Bytes.Span;
        var activity = AsSpan();
        var firstSyntax = activity.IndexOfActiveByte(bytes, SyntaxBytes, 0, cancellationToken);
        if (firstSyntax < 0)
        {
            unescaped = value;
            unescapedMask = this;
            firstWildcard = -1;
            return true;
        }

        var wildcardBeforeEscape = bytes[firstSyntax] != (byte)'\\';
        var firstEscape = wildcardBeforeEscape
            ? activity.IndexOfActiveByte(bytes, EscapeBytes, firstSyntax + 1, cancellationToken) : firstSyntax;
        var complete = TryUnescapeAt(value, firstEscape, memory, owner, cancellationToken,
            out unescaped, out unescapedMask);
        // Decoding preserves both bytes and activity before the first escape.
        firstWildcard = wildcardBeforeEscape ? firstSyntax
            : unescapedMask.AsSpan().FindFirstWildcard(unescaped.Bytes.Span, firstEscape, cancellationToken);
        return complete;
    }

    internal static long DecodedArrayBytes(int spellingLength) => 4L * spellingLength;

    private bool TryUnescapeAt(ShellValue value, int firstEscape, EvaluationMemory memory, MemoryCapacity owner,
        CancellationToken cancellationToken, out ShellValue unescaped, out GlobMask unescapedMask)
    {
        unescaped = value;
        unescapedMask = this;
        if (firstEscape < 0)
            return true;
        var bytes = value.Bytes.Span;
        if (firstEscape == bytes.Length - 1)
            return false;

        var decodeEnd = FindDecodeEnd(bytes, firstEscape, cancellationToken);
        var decoding = bytes[..decodeEnd];
        var activityMask = AsSpan();
        memory.Charge(owner, 2 * DecodedArrayBytes(bytes.Length));
        var content = new byte[bytes.Length];
        var activity = new byte[bytes.Length];
        bytes[..firstEscape].CopyTo(content);
        CopyActivity(mask.Span, 0, activity.AsSpan(0, firstEscape));
        var count = firstEscape;
        var escapedQuote = false;
        var terminalEscape = false;
        for (var index = firstEscape; index < decoding.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = decoding[index];
            var active = escapedQuote ? Active : activityMask[index];
            escapedQuote = false;
            if (current == (byte)'\\' && active == Active)
            {
                var next = index + 1;
                if (next < decoding.Length)
                {
                    var following = decoding[next];
                    if (activityMask[next] != Active || following is 1 or 127)
                    {
                        // Bash exposes its quoted-byte marker when an unquoted backslash consumes it.
                        content[count++] = 1;
                        escapedQuote = true;
                        continue;
                    }
                    index = next;
                    current = following;
                    active = 0;
                }
                else
                    terminalEscape = true;
            }
            content[count] = current;
            activity[count++] = active;
        }
        if (decodeEnd < bytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tail = bytes[decodeEnd..];
            tail.CopyTo(content.AsSpan(count));
            CopyActivity(mask.Span, decodeEnd, activity.AsSpan(count, tail.Length));
            count += tail.Length;
        }
        unescaped = ShellValue.FromBytes(content.AsMemory(0, count));
        unescapedMask = new GlobMask(activity.AsMemory(0, count));
        return !terminalEscape;

        static int FindDecodeEnd(ReadOnlySpan<byte> bytes, int firstEscape, CancellationToken cancellationToken)
        {
            for (var end = bytes.Length; end > firstEscape;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var start = Math.Max(firstEscape, end - SyntaxScanBlockBytes);
                var slash = bytes[start..end].LastIndexOf((byte)'\\');
                if (slash >= 0)
                {
                    // Even a quoted byte after the last backslash can receive new activity.
                    var position = start + slash;
                    return position == bytes.Length - 1 ? bytes.Length : position + 2;
                }
                end = start;
            }
            return bytes.Length;
        }

        static void CopyActivity(ReadOnlySpan<byte> source, int start, Span<byte> destination)
        {
            if (source.IsEmpty)
                destination.Fill(Active);
            else
                source.Slice(start, destination.Length).CopyTo(destination);
        }
    }
}

/// <summary>
/// Stack-only view over glob activity metadata; the default view makes every position active.
/// </summary>
public readonly ref struct GlobMaskSpan(ReadOnlySpan<byte> mask)
{
    private static readonly GlobSyntaxBytes WildcardBytes = new("*?["u8);
    private readonly ReadOnlySpan<byte> _mask = mask;

    public byte this[int index] => _mask.IsEmpty ? GlobMask.Active : _mask[index];

    internal bool IsLiteral(ReadOnlySpan<byte> pattern, CancellationToken cancellationToken) =>
        FindFirstWildcard(pattern, 0, cancellationToken) < 0;

    internal int FindFirstWildcard(ReadOnlySpan<byte> pattern, int start, CancellationToken cancellationToken) =>
        IndexOfActiveByte(pattern, WildcardBytes, start, cancellationToken);

    internal int IndexOfActiveByte(ReadOnlySpan<byte> bytes, GlobSyntaxBytes candidates, int start,
        CancellationToken cancellationToken)
    {
        for (var offset = start; offset < bytes.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = Math.Min(GlobMask.SyntaxScanBlockBytes, bytes.Length - offset);
            var hit = candidates.IndexOfAny(bytes.Slice(offset, length));
            var end = offset + length;
            if (hit >= 0)
            {
                var index = offset + hit;
                if (this[index] == GlobMask.Active)
                    return index;

                // A dense quoted chunk uses one scan after its first hit.
                for (index++; index < end; index++)
                {
                    if (_mask[index] == GlobMask.Active && candidates.Contains(bytes[index]))
                        return index;
                }
            }
            offset = end;
        }
        return -1;
    }
}

/// <summary>Byte sets used by the block search and by its quoted-match fallback.</summary>
internal readonly struct GlobSyntaxBytes
{
    // Every glob syntax byte is in the ASCII range from space through underscore.
    private const byte FirstByte = (byte)' ';
    private readonly SearchValues<byte> _search;
    private readonly ulong _bits;

    internal GlobSyntaxBytes(ReadOnlySpan<byte> values)
    {
        _search = SearchValues.Create(values);
        foreach (var value in values)
        {
            var bit = (uint)(value - FirstByte);
            if (bit >= 64)
                throw new ArgumentOutOfRangeException(nameof(values));
            _bits |= 1UL << (int)bit;
        }
    }

    internal int IndexOfAny(ReadOnlySpan<byte> bytes) => bytes.IndexOfAny(_search);

    internal bool Contains(byte value)
    {
        var bit = (uint)(value - FirstByte);
        return bit < 64 && (_bits & (1UL << (int)bit)) != 0;
    }
}
