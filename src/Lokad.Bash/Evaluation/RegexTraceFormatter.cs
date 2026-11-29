using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>Renders the expanded right operand of a traced Bash regex predicate.</summary>
internal static class RegexTraceFormatter
{
    private static readonly SearchValues<byte> Specials = SearchValues.Create(".[\\()*+?{|^$"u8);

    [Flags]
    private enum BracketElement
    {
        None = 0,
        CharacterClass = 1,
        EquivalenceClass = 2,
        CollatingSymbol = 4
    }

    /// <summary>Appends the rendered operand and returns its original joined value for matching.</summary>
    /// <returns>Null when there is no quoted ERE punctuation and nothing was appended.</returns>
    public static ShellValue? AppendQuotedOperand(ByteMemoryBuilder record, IReadOnlyList<ExpandedWord> words,
        EvaluationMemory memory)
    {
        var token = memory.CancellationToken;
        if (!HasQuotedSpecial(words, token))
            return null;

        var (value, activity) = ExpandedWord.JoinPatternWithSpaces(words, memory);
        var bytes = value.Bytes.Span;
        var mask = activity == null ? default : activity.AsSpan();
        var lastClose = activity == null ? -1 : bytes.LastIndexOf((byte)']');
        var elements = BracketElement.None;
        using var failureStorage = new MemoryCapacity(memory.Budget, 0);
        Span<uint> bracketFailures = default;
        var start = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (activity == null || mask[index] != GlobMask.Active)
            {
                if (Specials.Contains(bytes[index]))
                {
                    record.Append(bytes[start..index]).Append((byte)'\\');
                    start = index;
                }
            }
            else if (index < lastClose && bytes[index] == (byte)'['
                && TryFindBracketEnd(bytes, mask, index + 1, ref elements, ref bracketFailures,
                    failureStorage, memory, out var end))
                index = end;
        }
        record.Append(bytes[start..]);
        return value;

        static bool HasQuotedSpecial(IReadOnlyList<ExpandedWord> words, CancellationToken token)
        {
            foreach (var word in words)
            {
                foreach (var segment in word.Segments)
                {
                    token.ThrowIfCancellationRequested();
                    if (segment.IsGlobQuoted && segment.Content.Bytes.Span.ContainsAny(Specials))
                        return true;
                }
            }
            return false;
        }
    }

    private static bool TryFindBracketEnd(ReadOnlySpan<byte> bytes, GlobMaskSpan mask, int start,
        ref BracketElement elements, scoped ref Span<uint> failures, MemoryCapacity failureStorage,
        EvaluationMemory memory, out int end)
    {
        if (IsActiveByte(bytes, mask, start, (byte)'^'))
            start++;
        if (IsActiveByte(bytes, mask, start, (byte)']'))
            start++;

        var token = memory.CancellationToken;
        var initialElements = elements;
        var index = start;
        // Bash tests for the final bracket after reading an element, including
        // after the optional negation and leading literal right bracket.
        while (index < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            if (!failures.IsEmpty)
            {
                var known = (failures[index] >> (4 * (int)elements)) & 15;
                if (known != 0)
                {
                    elements = (BracketElement)(known & 7);
                    break;
                }
            }
            index = AdvanceBracketElement(bytes, mask, index, ref elements);
            if (IsActiveByte(bytes, mask, index, (byte)']'))
            {
                end = index;
                return true;
            }
        }

        // An unterminated bracket is rendered outside bracket context. Remember each
        // failed suffix and its final state so nested openers do not rescan that suffix.
        // Each of the eight element states gets four bits (known bit and final state).
        if (failures.IsEmpty && bytes[start..].Contains((byte)'['))
        {
            memory.Charge(failureStorage, MemoryCapacity.ArrayBackingBytes<uint>(bytes.Length));
            failures = new uint[bytes.Length];
        }
        if (!failures.IsEmpty)
        {
            var state = initialElements;
            for (var cursor = start; cursor < index;)
            {
                token.ThrowIfCancellationRequested();
                failures[cursor] |= (uint)(8 | (int)elements) << (4 * (int)state);
                cursor = AdvanceBracketElement(bytes, mask, cursor, ref state);
            }
        }
        end = -1;
        return false;
    }

    private static int AdvanceBracketElement(ReadOnlySpan<byte> bytes, GlobMaskSpan mask, int index,
        ref BracketElement elements)
    {
        if (mask[index] != GlobMask.Active || index + 1 == bytes.Length || mask[index + 1] != GlobMask.Active)
            return index + 1;

        var current = bytes[index];
        var next = bytes[index + 1];
        var kind = (current == (byte)'[' ? next : current) switch
        {
            (byte)':' => BracketElement.CharacterClass,
            (byte)'=' => BracketElement.EquivalenceClass,
            (byte)'.' => BracketElement.CollatingSymbol,
            _ => BracketElement.None
        };
        if (kind == BracketElement.None)
            return index + 1;

        if (current == (byte)'[')
        {
            elements |= kind;
            index += 2;
            // A right bracket can be the first member of these two POSIX forms.
            if (kind != BracketElement.CharacterClass && IsActiveByte(bytes, mask, index, (byte)']'))
                index++;
            return index;
        }
        if (next != (byte)']' || (elements & kind) == 0)
            return index + 1;

        elements &= ~kind;
        return index + 2;
    }

    private static bool IsActiveByte(ReadOnlySpan<byte> bytes, GlobMaskSpan mask, int index, byte value) =>
        index < bytes.Length && bytes[index] == value && mask[index] == GlobMask.Active;
}
