using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>Shares bracket-aware quote protection between regex display and matching.</summary>
internal readonly struct RegexOperandQuoting
{
    private static readonly SearchValues<byte> Punctuation = SearchValues.Create(".[]\\()*+?{}|^$"u8);
    private const byte Quoted = 0;
    private const byte QuotedBracketMember = 2;
    private const int ScanSize = 4096;

    private readonly IReadOnlyList<ExpandedWord> _words;
    private readonly byte[]? _activity;
    private readonly int _firstOpen;

    private RegexOperandQuoting(ShellValue value, IReadOnlyList<ExpandedWord> words, byte[]? activity, int firstOpen)
    {
        Value = value;
        _words = words;
        _activity = activity;
        _firstOpen = firstOpen;
    }

    internal ShellValue Value { get; }

    [Flags]
    private enum BracketElement
    {
        None = 0,
        CharacterClass = 1,
        EquivalenceClass = 2,
        CollatingSymbol = 4
    }

    /// <summary>Joins and classifies a regex operand containing quoted punctuation.</summary>
    internal static RegexOperandQuoting? Prepare(IReadOnlyList<ExpandedWord> words, EvaluationMemory memory)
    {
        var token = memory.CancellationToken;
        if (!HasQuotedPunctuation(words, token))
            return null;

        var value = ExpandedWord.JoinValuesWithSpaces(words, memory);
        var bytes = value.Bytes.Span;
        var firstOpen = bytes.IndexOf((byte)'[');
        var lastClose = firstOpen < 0 ? -1 : bytes.LastIndexOf((byte)']');
        // Quote ranges suffice unless the bracket reader needs byte-level activity.
        if (firstOpen < 0 || firstOpen >= lastClose)
            return new RegexOperandQuoting(value, words, null, -1);

        var activity = ExpandedWord.CreateGlobActivity(words, bytes.Length, memory, out _);
        if (activity == null)
            return new RegexOperandQuoting(value, words, null, -1);

        var mask = new GlobMaskSpan(activity);
        var elements = BracketElement.None;
        using var failureStorage = new MemoryCapacity(memory.Budget, 0);
        Span<uint> bracketFailures = default;
        for (var index = firstOpen; index < lastClose; index++)
        {
            token.ThrowIfCancellationRequested();
            if (mask[index] != GlobMask.Active || bytes[index] != (byte)'['
                || !TryFindBracketEnd(bytes, mask, index + 1, ref elements, ref bracketFailures,
                    failureStorage, memory, out var end))
                continue;

            for (var member = index + 1; member < end; member++)
            {
                token.ThrowIfCancellationRequested();
                if (activity[member] == Quoted)
                    activity[member] = QuotedBracketMember;
            }
            index = end;
        }
        return new RegexOperandQuoting(value, words, activity, firstOpen);

        static bool HasQuotedPunctuation(IReadOnlyList<ExpandedWord> words, CancellationToken token)
        {
            foreach (var word in words)
            {
                foreach (var segment in word.Segments)
                {
                    token.ThrowIfCancellationRequested();
                    if (!segment.IsGlobQuoted)
                        continue;
                    var remaining = segment.Content.Bytes.Span;
                    while (!remaining.IsEmpty)
                    {
                        token.ThrowIfCancellationRequested();
                        var length = Math.Min(ScanSize, remaining.Length);
                        if (remaining[..length].ContainsAny(Punctuation))
                            return true;
                        remaining = remaining[length..];
                    }
                }
            }
            return false;
        }
    }

    /// <summary>Appends the operand, creating a matching buffer only when its bytes need editing.</summary>
    internal void Append(ref ByteMemoryBuilder? output, EvaluationMemory memory, bool forMatching,
        out List<int>? bracketBackslashes)
    {
        var bytes = Value.Bytes.Span;
        var token = memory.CancellationToken;
        bracketBackslashes = null;
        var mask = _activity;
        var firstOpen = _firstOpen;
        var copied = 0;
        var offset = 0;
        for (var field = 0; field < _words.Count; field++)
        {
            if (field > 0)
                offset++;
            var segments = _words[field].Segments;
            for (var part = 0; part < segments.Count; part++)
            {
                token.ThrowIfCancellationRequested();
                var segment = segments[part];
                var end = offset + segment.Content.Bytes.Length;
                if (segment.IsGlobQuoted)
                    AppendQuotedSegment(bytes, offset, end, ref output, ref bracketBackslashes);
                offset = end;
            }
        }
        output?.Append(bytes[copied..]);

        void AppendQuotedSegment(ReadOnlySpan<byte> source, int start, int end,
            ref ByteMemoryBuilder? buffer, ref List<int>? positions)
        {
            for (var chunk = start; chunk < end;)
            {
                token.ThrowIfCancellationRequested();
                var length = Math.Min(ScanSize, end - chunk);
                var first = source.Slice(chunk, length).IndexOfAny(Punctuation);
                var limit = chunk + length;
                if (first >= 0)
                    for (var index = chunk + first; index < limit; index++)
                    {
                        var value = source[index];
                        if (!Punctuation.Contains(value))
                            continue;
                        var activity = mask == null ? Quoted : mask[index];
                        if (forMatching && mask != null && firstOpen < index
                            && (activity == QuotedBracketMember || value == (byte)']'))
                        {
                            var literalBackslash = activity == QuotedBracketMember && value == (byte)'\\';
                            var precedingBackslash = HasUnpairedBackslash(source, mask, index, token);
                            if (literalBackslash || precedingBackslash)
                            {
                                // Keep atom text intact until the rendered pattern's bracket walk.
                                var offsetInPattern = (buffer?.Length ?? 0) + (long)(index - copied);
                                if (offsetInPattern >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
                                    throw new ByteMemoryBuilder.LimitExceededException();
                                positions ??= new List<int>();
                                memory.PrepareListCapacity(positions, literalBackslash && precedingBackslash ? 2 : 1);
                                if (precedingBackslash)
                                    positions.Add((int)offsetInPattern - 1);
                                if (literalBackslash)
                                    positions.Add((int)offsetInPattern);
                            }
                        }
                        if (activity != Quoted || value is (byte)']' or (byte)'}')
                            continue;
                        (buffer ??= new ByteMemoryBuilder(0, memory.Budget))
                            .Append(source[copied..index]).Append((byte)'\\');
                        copied = index;
                    }
                chunk = limit;
            }
        }

        static bool HasUnpairedBackslash(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> activity, int index,
            CancellationToken token)
        {
            var start = index;
            while (start > 0 && bytes[start - 1] == (byte)'\\' && activity[start - 1] == GlobMask.Active)
            {
                token.ThrowIfCancellationRequested();
                start--;
            }
            return ((index - start) & 1) != 0;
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
