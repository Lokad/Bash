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

    private readonly byte[]? _activity;
    private readonly int _firstOpen;

    private RegexOperandQuoting(ShellValue value, byte[]? activity, int firstOpen)
    {
        Value = value;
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
        var activity = ExpandedWord.CreateGlobActivity(words, bytes.Length, memory, out _);
        if (activity == null)
            return new RegexOperandQuoting(value, activity, -1);

        var firstOpen = bytes.IndexOf((byte)'[');
        var lastClose = bytes.LastIndexOf((byte)']');
        if (firstOpen < 0 || firstOpen >= lastClose)
            return new RegexOperandQuoting(value, activity, firstOpen);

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
        return new RegexOperandQuoting(value, activity, firstOpen);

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
        out List<int>? quotedClosers)
    {
        var bytes = Value.Bytes.Span;
        var token = memory.CancellationToken;
        quotedClosers = null;
        var copied = 0;
        for (var offset = 0; offset < bytes.Length;)
        {
            token.ThrowIfCancellationRequested();
            var length = Math.Min(ScanSize, bytes.Length - offset);
            var first = bytes.Slice(offset, length).IndexOfAny(Punctuation);
            var end = offset + length;
            if (first >= 0)
                for (var index = offset + first; index < end; index++)
                {
                    var value = bytes[index];
                    if (!Punctuation.Contains(value))
                        continue;
                    var activity = _activity == null ? Quoted : _activity[index];
                    var escape = activity == Quoted && value is not ((byte)']' or (byte)'}')
                        || forMatching && activity == QuotedBracketMember && value == (byte)'\\';
                    // .NET can consume an active backslash together with the next member.
                    // Preserve the member when quote projection removes the next escape.
                    var preserveBackslash = forMatching && _activity != null
                        && (activity == QuotedBracketMember || activity == Quoted && value == (byte)']')
                        && HasUnpairedBackslash(bytes, _activity, index, token);
                    if (preserveBackslash && value == (byte)']')
                    {
                        // The rendered regex decides whether the backslash is inside a bracket.
                        if (_firstOpen >= 0 && _firstOpen < index)
                        {
                            var offsetInPattern = (output?.Length ?? 0) + (long)(index - copied);
                            if (offsetInPattern >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
                                throw new ByteMemoryBuilder.LimitExceededException();
                            quotedClosers ??= new List<int>();
                            memory.PrepareListCapacity(quotedClosers, 1);
                            quotedClosers.Add((int)offsetInPattern);
                        }
                        continue;
                    }
                    if (!escape && !preserveBackslash)
                        continue;
                    var destination = output ??= new ByteMemoryBuilder(0, memory.Budget);
                    destination.Append(bytes[copied..index]).Append((byte)'\\');
                    if (escape && preserveBackslash)
                        destination.Append((byte)'\\');
                    copied = index;
                }
            offset = end;
        }
        output?.Append(bytes[copied..]);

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
