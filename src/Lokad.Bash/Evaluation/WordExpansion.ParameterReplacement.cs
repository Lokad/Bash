using System;
using System.Buffers;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

internal static partial class WordExpansion
{
    private readonly record struct PatternReplacementText(
        ReadOnlyMemory<byte> Bytes, Func<ReadOnlyMemory<byte>>? ResolveTemplate, int SyntaxStart);

    private static ParameterReplacementMode ReadReplacementMode(ref ShellSource operand)
    {
        if (operand.IsEmpty || operand[0] != (byte)'/')
            return ParameterReplacementMode.First;
        operand = operand[1..];
        return ParameterReplacementMode.All;
    }

    private static bool TryReadVerbatimReplacement(ShellSource operand, out ShellValue pattern,
        out ShellValue replacement, out ParameterReplacementMode mode)
    {
        mode = ReadReplacementMode(ref operand);
        var separator = operand.AsSpan().IndexOf((byte)'/');
        pattern = default;
        replacement = default;
        // A leading slash after the global flag is part of the pattern.
        // Quoting, expansions and template syntax use the usual operand readers.
        return separator > 0 && TryReadVerbatimPatternOperand(operand[..separator], out pattern)
            && TryReadVerbatimPatternOperand(operand[(separator + 1)..], out replacement);
    }

    private static int NextReplacementMarker(ReadOnlySpan<byte> bytes, int start, CancellationToken cancellationToken)
    {
        while (start < bytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytes[start] is (byte)'&' or (byte)'\\')
                return start;

            var block = bytes.Slice(start, Math.Min(ParameterCharacterBlockBytes, bytes.Length - start));
            var index = block.IndexOfAny((byte)'&', (byte)'\\');
            if (index >= 0)
                return start + index;
            start += block.Length;
        }
        return -1;
    }

    private static ShellValue ProjectPatternReplacement(ShellValue value, ShellPattern pattern,
        ParameterReplacementMode mode, PatternReplacementText replacement, MemoryCapacity scratch,
        CancellationToken cancellationToken)
    {
        var bytes = value.Bytes.Span;
        if (pattern.IsEmpty && mode is ParameterReplacementMode.First or ParameterReplacementMode.All)
            return value;
        if (mode == ParameterReplacementMode.All && replacement.ResolveTemplate == null && replacement.Bytes.Span is [var newByte]
            && pattern.TryGetCaseSensitiveLiteralByte(out var oldByte))
            return ReplaceAllLiteralBytes(value, oldByte, newByte, scratch, cancellationToken);
        var matchBytes = pattern.GetMatchBytes(value, scratch, cancellationToken);
        var byteCharacters = pattern.UsesByteCharacters(bytes);
        var validSuffixStart = -1;
        var replaced = false;
        using var builder = new ByteMemoryBuilder(0, scratch);
        using var search = mode == ParameterReplacementMode.All ? pattern.CreateSearch(scratch) : default;
        var position = 0;
        var copiedThrough = 0;
        do
        {
            int offset;
            int length;
            bool found;
            if (mode == ParameterReplacementMode.Prefix)
            {
                offset = 0;
                found = pattern.TryMatchPrefix(matchBytes[position..], shortest: false, byteCharacters, cancellationToken, out length);
            }
            else if (mode == ParameterReplacementMode.Suffix)
            {
                found = pattern.TryMatchSuffix(matchBytes[position..], shortest: false, byteCharacters, cancellationToken, out offset);
                length = found ? bytes.Length - position - offset : 0;
            }
            else if (mode == ParameterReplacementMode.All)
                found = search.TryFind(matchBytes[position..], byteCharacters, cancellationToken, out offset, out length);
            else
                found = pattern.TryFind(matchBytes[position..], byteCharacters, cancellationToken, out offset, out length);
            if (!found)
                break;
            replaced = true;
            position += offset;
            Append(bytes[copiedThrough..position]);
            AppendReplacement(bytes.Slice(position, length));
            position += length;
            copiedThrough = position;
            if (mode != ParameterReplacementMode.All || position == bytes.Length)
                break;
            if (length == 0)
                position += byteCharacters ? 1 : Utf8Text.FirstCharacterLength(bytes[position..]);
            if (byteCharacters && !pattern.RequiresByteCharacters
                && position < bytes.Length && position >= validSuffixStart)
            {
                // Only another global search needs the boundary, which later matches reuse.
                if (validSuffixStart < 0)
                    validSuffixStart = position + FindValidSuffixStart(bytes[position..]);
                byteCharacters = position < validSuffixStart || (bytes[position] & 0xc0) == 0x80;
            }
        } while (position < bytes.Length);
        if (!replaced)
            return value;
        Append(bytes[copiedThrough..]);
        return ShellValue.FromBytes(builder.DetachSnapshot());

        int FindValidSuffixStart(ReadOnlySpan<byte> source)
        {
            const int BlockBytes = 4096;
            for (var end = source.Length; end > 0;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var start = Math.Max(0, end - BlockBytes);
                var boundary = Math.Max(0, start - 3);
                // Include any valid scalar that crosses the block boundary.
                while (start > boundary && (source[start] & 0xc0) == 0x80)
                    start--;

                if (!Utf8.IsValid(source[start..end]))
                {
                    // The last malformed byte lies inside this block. Decode its valid tail.
                    while (end > start)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (Rune.DecodeLastFromUtf8(source[start..end], out _, out var width) != OperationStatus.Done)
                            return end;
                        end -= width;
                    }
                }
                end = start;
            }
            return 0;
        }

        void AppendReplacement(ReadOnlySpan<byte> match)
        {
            // Operand expansion is eager; template spelling is needed only after a match.
            if (replacement.ResolveTemplate == null)
            {
                Append(replacement.Bytes.Span);
                return;
            }
            var insert = replacement.ResolveTemplate().Span;
            var literalStart = 0;
            for (var index = NextReplacementMarker(insert, replacement.SyntaxStart, cancellationToken); index >= 0;
                index = NextReplacementMarker(insert, index + 1, cancellationToken))
            {
                if (insert[index] == (byte)'&')
                {
                    Append(insert[literalStart..index]);
                    Append(match);
                    literalStart = index + 1;
                }
                else if (insert[index] == (byte)'\\' && index + 1 < insert.Length
                    && insert[index + 1] is (byte)'&' or (byte)'\\')
                {
                    Append(insert[literalStart..index]);
                    literalStart = ++index;
                }
            }
            Append(insert[literalStart..]);
        }

        void Append(ReadOnlySpan<byte> content)
        {
            cancellationToken.ThrowIfCancellationRequested();
            builder.Append(content);
        }
    }

    private static ShellValue ReplaceAllLiteralBytes(ShellValue value, byte oldByte, byte newByte,
        MemoryCapacity scratch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (oldByte == newByte)
            return value;

        var source = value.Bytes.Span;
        var firstMatch = source.IndexOf(oldByte);
        if (firstMatch < 0)
            return value;

        scratch.Grow(MemoryCapacity.ArrayBackingBytes<byte>(source.Length));
        var result = new byte[source.Length];
        source[..firstMatch].CopyTo(result);
        for (var start = firstMatch; start < source.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(ParameterCharacterBlockBytes, source.Length - start);
            source.Slice(start, count).Replace(result.AsSpan(start, count), oldByte, newByte);
            start += count;
        }
        return ShellValue.FromBytes(result);
    }
}
