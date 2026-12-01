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
    internal static readonly GlobMask AllActive = new(ReadOnlyMemory<byte>.Empty);
    private static readonly SearchValues<byte> EscapeBytes = SearchValues.Create("\\"u8);
    private static readonly SearchValues<byte> SyntaxBytes = SearchValues.Create("\\*?["u8);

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
        var bytes = value.Bytes.Span;
        var activity = AsSpan();
        var firstSyntax = activity.IndexOfActiveByte(bytes, SyntaxBytes, 0, cancellationToken);
        if (firstSyntax < 0)
        {
            unescaped = value;
            unescapedMask = this;
            literal = true;
            return true;
        }

        var wildcardBeforeEscape = bytes[firstSyntax] != (byte)'\\';
        var firstEscape = wildcardBeforeEscape
            ? activity.IndexOfActiveByte(bytes, EscapeBytes, firstSyntax + 1, cancellationToken) : firstSyntax;
        var complete = TryUnescapeAt(value, firstEscape, memory, memory.Workspace, cancellationToken,
            out unescaped, out unescapedMask);
        // Decoding preserves both bytes and activity before the first escape.
        literal = !wildcardBeforeEscape && unescapedMask.AsSpan().IsLiteral(unescaped.Bytes.Span, firstEscape, cancellationToken);
        return complete;
    }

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

        var activityMask = AsSpan();
        memory.Charge(owner, checked(4L * (2L * bytes.Length)));
        var content = new byte[bytes.Length];
        var activity = new byte[bytes.Length];
        bytes[..firstEscape].CopyTo(content);
        if (mask.IsEmpty)
            activity.AsSpan(0, firstEscape).Fill(Active);
        else
            mask.Span[..firstEscape].CopyTo(activity);
        var count = firstEscape;
        var escapedQuote = false;
        var terminalEscape = false;
        for (var index = firstEscape; index < bytes.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var active = escapedQuote ? Active : activityMask[index];
            escapedQuote = false;
            if (active == Active && bytes[index] == (byte)'\\')
            {
                if (index + 1 == bytes.Length)
                    terminalEscape = true;
                else if (activityMask[index + 1] != Active || bytes[index + 1] is 1 or 127)
                {
                    // Bash exposes its quoted-byte marker when an unquoted backslash consumes it.
                    content[count++] = 1;
                    escapedQuote = true;
                    continue;
                }
                else
                {
                    index++;
                    active = 0;
                }
            }
            content[count] = bytes[index];
            activity[count++] = active;
        }
        unescaped = ShellValue.FromBytes(content.AsMemory(0, count));
        unescapedMask = new GlobMask(activity.AsMemory(0, count));
        return !terminalEscape;
    }
}

/// <summary>
/// Stack-only view over glob activity metadata; the default view makes every position active.
/// </summary>
public readonly ref struct GlobMaskSpan(ReadOnlySpan<byte> mask)
{
    private static readonly SearchValues<byte> WildcardBytes = SearchValues.Create("*?["u8);
    private readonly ReadOnlySpan<byte> _mask = mask;

    public byte this[int index] => _mask.IsEmpty ? GlobMask.Active : _mask[index];

    internal bool IsLiteral(ReadOnlySpan<byte> pattern, CancellationToken cancellationToken) =>
        IsLiteral(pattern, 0, cancellationToken);

    internal bool IsLiteral(ReadOnlySpan<byte> pattern, int start, CancellationToken cancellationToken) =>
        IndexOfActiveByte(pattern, WildcardBytes, start, cancellationToken) < 0;

    internal int IndexOfActiveByte(ReadOnlySpan<byte> bytes, SearchValues<byte> candidates, int start,
        CancellationToken cancellationToken)
    {
        const int ScanBytes = 4096;
        for (var offset = start; offset < bytes.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = Math.Min(ScanBytes, bytes.Length - offset);
            var hit = bytes.Slice(offset, length).IndexOfAny(candidates);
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
