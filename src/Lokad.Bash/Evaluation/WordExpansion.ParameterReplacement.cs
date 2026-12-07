using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
        ReadOnlyMemory<byte> Bytes, ReplacementTemplate? Template);

    private static ReplacementTemplate? CreateReplacementTemplate(ShellValue replacement, GlobMask? activity,
        IMemoryBudget budget)
    {
        if (activity is not { } mask)
            return null;
        var bytes = replacement.Bytes;
        var syntaxStart = bytes.Span.IndexOfAny((byte)'&', (byte)'\\');
        return syntaxStart < 0 ? null : new ReplacementTemplate(bytes, mask.Memory, syntaxStart, budget);
    }

    // The usual template fits inline. An unusually wide template only admits its
    // remaining edits if a second match actually needs them.
    private sealed class ReplacementTemplate(ReadOnlyMemory<byte> bytes, ReadOnlyMemory<byte> activity,
        int syntaxStart, IMemoryBudget budget) : IDisposable
    {
        private const int InlineCapacity = 4;
        [InlineArray(InlineCapacity)]
        private struct InlineEdits
        {
            private ReplacementEdit _first;
        }

        private ReadOnlyMemory<byte> _spelling;
        private ByteMemoryBuilder? _encoded;
        private InlineEdits _edits;
        private int _count;
        private int? _tailStart;
        private List<ReplacementEdit>? _tail;
        private MemoryCapacity? _tailMemory;
        private bool _prepared;

        internal void AppendTo(ByteMemoryBuilder output, ReadOnlySpan<byte> match, CancellationToken token)
        {
            var literalStart = 0;
            if (!_prepared)
            {
                _spelling = Encode(token);
                var spelling = _spelling.Span;
                var search = syntaxStart;
                while (TryReadReplacementEdit(spelling, ref search, token, out var edit))
                {
                    if (_count < InlineCapacity)
                        _edits[_count++] = edit;
                    else
                        _tailStart ??= edit.Offset;
                    AppendEdit(output, spelling, match, edit, ref literalStart, token);
                }
                _prepared = true;
            }
            else
            {
                var spelling = _spelling.Span;
                for (var index = 0; index < _count; index++)
                    AppendEdit(output, spelling, match, _edits[index], ref literalStart, token);
                if (_tailStart is { } search)
                {
                    var memory = _tailMemory = new MemoryCapacity(budget, 32);
                    var tail = _tail = [];
                    while (TryReadReplacementEdit(spelling, ref search, token, out var edit))
                    {
                        memory.PrepareListCapacity(tail, 1);
                        tail.Add(edit);
                        AppendEdit(output, spelling, match, edit, ref literalStart, token);
                    }
                    _tailStart = null;
                }
                else if (_tail is { } tail)
                {
                    foreach (var edit in tail)
                        AppendEdit(output, spelling, match, edit, ref literalStart, token);
                }
            }
            token.ThrowIfCancellationRequested();
            output.Append(_spelling.Span[literalStart..]);
        }

        private ReadOnlyMemory<byte> Encode(CancellationToken token)
        {
            if (activity.IsEmpty)
                return bytes;
            var source = bytes.Span;
            var mask = new GlobMaskSpan(activity.Span);
            ByteMemoryBuilder? encoded = null;
            var copiedThrough = 0;
            for (var index = NextReplacementMarker(source, syntaxStart, token); index >= 0;
                index = NextReplacementMarker(source, index + 1, token))
            {
                // Preserve quoted escapes in one stream so a preceding active backslash can consume them.
                if (mask[index] == GlobMask.Active)
                    continue;
                encoded ??= _encoded = new ByteMemoryBuilder(0, budget);
                encoded.Append(source[copiedThrough..index]).Append((byte)'\\');
                copiedThrough = index;
            }
            return encoded == null ? bytes : encoded.Append(source[copiedThrough..]).ToMemory();
        }

        public void Dispose()
        {
            _tailMemory?.Dispose();
            _encoded?.Dispose();
        }
    }

    private readonly record struct ReplacementEdit(int Offset, bool InsertsMatch);

    private static bool TryReadReplacementEdit(ReadOnlySpan<byte> spelling, ref int start, CancellationToken token,
        out ReplacementEdit edit)
    {
        for (var index = NextReplacementMarker(spelling, start, token); index >= 0;
            index = NextReplacementMarker(spelling, index + 1, token))
        {
            var insertsMatch = spelling[index] == (byte)'&';
            if (!insertsMatch && (index + 1 >= spelling.Length || spelling[index + 1] is not ((byte)'&' or (byte)'\\')))
                continue;
            start = index + (insertsMatch ? 1 : 2);
            edit = new ReplacementEdit(index, insertsMatch);
            return true;
        }
        edit = default;
        return false;
    }

    private static void AppendEdit(ByteMemoryBuilder output, ReadOnlySpan<byte> spelling, ReadOnlySpan<byte> match,
        ReplacementEdit edit, ref int literalStart, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        output.Append(spelling[literalStart..edit.Offset]);
        if (edit.InsertsMatch)
        {
            token.ThrowIfCancellationRequested();
            output.Append(match);
        }
        literalStart = edit.Offset + 1;
    }

    private static ParameterReplacementMode ReadReplacementMode(ref ShellSource operand)
    {
        if (operand.IsEmpty || operand[0] != (byte)'/')
            return ParameterReplacementMode.First;
        operand = operand[1..];
        return ParameterReplacementMode.All;
    }

    private static bool TryReadVerbatimReplacementPattern(ShellSource operand, out ShellValue pattern, out int separator)
    {
        var bytes = operand.AsSpan();
        separator = bytes.IndexOfAnyExcept(VerbatimPatternOperandBytes);
        // A leading slash after the global flag belongs to the pattern.
        if (separator <= 0 || bytes[separator] != (byte)'/' || !Utf8.IsValid(bytes[..separator]))
        {
            pattern = default;
            return false;
        }

        pattern = operand[..separator].ToValue();
        return true;
    }

    private static bool TryReadReplacementScalarName(ShellSource operand, out ShellSource name)
    {
        name = operand.Length >= 2 && operand[0] == (byte)'$' ? operand[1..] : default;
        return VariableNames.IsValidVariableName(name.AsSpan());
    }

    private static bool TryReadPlainReplacementScalar(ShellSource name, in ScopedEvaluation scope, out ShellValue value)
    {
        value = default;
        if (!scope.CanExpand)
            return false;

        scope.Effects.CancellationToken.ThrowIfCancellationRequested();
        return BindingNameExpansion.TryReadPlainScalar(name, scope, out value);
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
        if (mode == ParameterReplacementMode.All && replacement.Template == null && replacement.Bytes.Span is [var newByte]
            && pattern.TryGetCaseSensitiveLiteralByte(out var oldByte))
            return ReplaceAllLiteralBytes(value, oldByte, newByte, scratch, cancellationToken);
        var preparedSubject = pattern.PrepareSubjectBytes(value, scratch, cancellationToken);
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
                found = pattern.TryMatchPreparedPrefix(preparedSubject[position..], shortest: false, byteCharacters, cancellationToken, out length);
            }
            else if (mode == ParameterReplacementMode.Suffix)
            {
                found = pattern.TryMatchPreparedSuffix(preparedSubject[position..], shortest: false, byteCharacters, cancellationToken, out offset);
                length = found ? bytes.Length - position - offset : 0;
            }
            else if (mode == ParameterReplacementMode.All)
                found = search.TryFindInPreparedSubject(preparedSubject[position..], byteCharacters, cancellationToken, out offset, out length);
            else
                found = pattern.TryFindInPreparedSubject(preparedSubject[position..], byteCharacters, cancellationToken, out offset, out length);
            if (!found)
                break;
            replaced = true;
            position += offset;
            Append(bytes[copiedThrough..position]);
            if (replacement.Template is { } template)
                template.AppendTo(builder, bytes.Slice(position, length), cancellationToken);
            else
                Append(replacement.Bytes.Span);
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
