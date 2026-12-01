using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

/// <summary>Prepares the active ignore list once for the candidate paths in an expansion.</summary>
internal sealed class GlobIgnorePatterns(ShellValue value, bool ignoreAsciiCase, EvaluationMemory memory) : IDisposable
{
    private const int MinimumIndexedTerms = 32;
    private const int WideSearchesBeforeIndexing = 64;
    private const int IndexingDisabled = -1;

    private MemoryCapacity? _owner;
    private List<ReadOnlyMemory<byte>>? _literalPrefix;
    private uint[]? _literalIndex;
    private int _wideSearchesRemaining = IndexingDisabled;
    private bool _prepared;
    private List<TextGlobMatcher.Utf8PathMatcher>? _patterns;
    private ByteMemoryBuilder? _longPath;
    internal IReadOnlyList<Range>? PreparedRanges { get; init; }

    internal static List<Range>? PrepareQuotedCommandRanges(ShellValue value, EvaluationMemory memory)
    {
        var bytes = value.Bytes.Span;
        if (!bytes.Contains((byte)'"') || bytes.IndexOf("$("u8) < 0)
            return null;

        // Retain only the pattern boundaries. The command reader's scratch ends at each delimiter.
        memory.Charge(32);
        List<Range> ranges = [];
        using var groups = new PatternListGroups(stackalloc byte[32], value.Bytes, memory.Budget, memory.ActiveCommand?.Scope);
        var cursor = 0;
        while (groups.TryReadPattern(ref cursor, memory.CancellationToken, out var range))
        {
            memory.PrepareListCapacity(ranges, 1);
            ranges.Add(range);
        }
        return ranges;
    }

    internal bool Excludes(string path, CancellationToken cancellationToken)
    {
        if (path.AsSpan(path.LastIndexOf('/') + 1) is "." or "..")
            return true;

        if (!_prepared)
            PreparePatterns(cancellationToken);
        if (_patterns is null && _literalPrefix is null && _literalIndex is null)
            return false;

        // Valid UTF-16 takes at most three UTF-8 bytes per code unit. Short paths
        // can transcode once and use the returned byte count.
        const int MaximumBytesPerChar = 3;
        var length = path.Length <= ByteMemoryBuilder.DefaultCapacity / MaximumBytesPerChar
            ? path.Length * MaximumBytesPerChar : Utf8Text.StrictUtf8.GetByteCount(path);
        Span<byte> bytes = length <= ByteMemoryBuilder.DefaultCapacity
            ? stackalloc byte[length] : LongPathBuffer(length);
        bytes = bytes[..Utf8Text.StrictUtf8.GetBytes(path, bytes)];
        if (MatchesLiteralPrefix(bytes))
            return true;
        foreach (ref var pattern in CollectionsMarshal.AsSpan(_patterns))
            if (pattern.Matches(bytes, cancellationToken))
                return true;
        return false;

        bool MatchesLiteralPrefix(ReadOnlySpan<byte> subject)
        {
            if (_wideSearchesRemaining == 0 && _literalPrefix is { } pending)
            {
                _wideSearchesRemaining = IndexingDisabled;
                IndexLiteralPrefix(pending, cancellationToken);
            }
            if (_literalPrefix is not { } prefix)
                return false;

            var literals = CollectionsMarshal.AsSpan(prefix);
            if (_literalIndex is { } index)
            {
                var hash = LiteralHash(subject, cancellationToken);
                return index[FindLiteralSlot(index, literals, subject, hash, cancellationToken)] != 0;
            }
            var term = 0;
            while (term < literals.Length && !TextGlobMatcher.MatchesLiteralPath(
                       literals[term].Span, subject, ignoreAsciiCase, cancellationToken))
                term++;
            if (_wideSearchesRemaining > 0 && term >= literals.Length / 2)
                _wideSearchesRemaining--;
            return term < literals.Length;
        }

        Span<byte> LongPathBuffer(int length)
        {
            var buffer = _longPath ??= new ByteMemoryBuilder(0, memory.Budget);
            buffer.Truncate(0);
            return buffer.AppendSpan(length);
        }
    }

    private void PreparePatterns(CancellationToken cancellationToken)
    {
        var owner = _owner ??= new MemoryCapacity(memory.Budget, 0);
        memory.Charge(owner, 128);
        List<ReadOnlyMemory<byte>>? literals = null;
        List<TextGlobMatcher.Utf8PathMatcher>? patterns = null;
        if (PreparedRanges is { } ranges)
        {
            foreach (var range in ranges)
                AddPattern(range);
        }
        else
        {
            using var groups = new PatternListGroups(stackalloc byte[32], value.Bytes, memory.Budget, diagnosticScope: null);
            var cursor = 0;
            while (groups.TryReadPattern(ref cursor, cancellationToken, out var range))
                AddPattern(range);
        }
        owner.ReleaseUnusedCapacityOnPublication();
        _literalPrefix = literals;
        _patterns = patterns;
        if (literals is { Count: >= MinimumIndexedTerms })
            _wideSearchesRemaining = WideSearchesBeforeIndexing;
        _prepared = true;

        void AddPattern(Range range)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var beforeDecoding = owner.Bytes;
            var spelling = value.Bytes[range];
            if (!GlobMask.AllActive.TryUnescapeAndClassify(ShellValue.FromBytes(spelling), memory, owner,
                    cancellationToken, out var pattern, out var mask, out var firstWildcard))
            {
                if (owner.Bytes != beforeDecoding)
                {
                    owner.Resize(beforeDecoding);
                    owner.ReleaseUnusedCapacityOnPublication();
                }
                return;
            }

            var literal = firstWildcard < 0;
            if (literal && !ReferenceEquals(mask, GlobMask.AllActive))
            {
                mask = GlobMask.AllActive;
                owner.Resize(owner.Bytes - GlobMask.DecodedArrayBytes(spelling.Length));
            }
            // Only the leading literal run can be searched without changing which wildcard rules are reached.
            if (literal && patterns is null)
            {
                var leading = literals ??= [];
                memory.PrepareListCapacity(owner, leading, 1);
                leading.Add(pattern.Bytes);
                return;
            }
            patterns ??= [];
            memory.PrepareListCapacity(owner, patterns, 1);
            patterns.Add(new TextGlobMatcher.Utf8PathMatcher(pattern.Bytes, mask, owner, ignoreAsciiCase, firstWildcard));
        }
    }

    private void IndexLiteralPrefix(List<ReadOnlyMemory<byte>> prefix, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var owner = _owner ?? throw new InvalidOperationException("The prepared filter has no owner.");
        // Keep at least one third of the slots vacant, including just above a power of two.
        var terms = (uint)prefix.Count;
        var capacity = BitOperations.RoundUpToPowerOf2(terms + (terms + 1) / 2);
        if (capacity == 0 || capacity > Array.MaxLength
            || !owner.TryResize(checked(owner.Bytes + MemoryCapacity.ArrayBackingBytes<uint>((int)capacity))))
            return;

        var slots = new uint[(int)capacity];
        var mask = capacity - 1;
        var literals = CollectionsMarshal.AsSpan(prefix);
        for (var term = 0; term < literals.Length; term++)
        {
            var literal = literals[term];
            var hash = LiteralHash(literal.Span, cancellationToken);
            var slot = FindLiteralSlot(slots, literals, literal.Span, hash, cancellationToken);
            var entry = slots[slot];
            if (entry == 0)
            {
                slots[slot] = (hash & ~mask) | (uint)(term + 1);
                continue;
            }
            // Only decoded terms own bytes. A duplicate borrowed slice refers to the original value.
            if (!value.Bytes.Span.Overlaps(literal.Span)
                && MemoryMarshal.TryGetArray(literal, out var backing) && backing.Array is { } decoded)
            {
                // Retain an equivalent literal even if cancellation leaves the list as the fallback.
                literals[term] = literals[LiteralPosition(entry, mask)];
                owner.Resize(owner.Bytes - GlobMask.DecodedArrayBytes(decoded.Length));
            }
        }
        owner.ReleaseUnusedCapacityOnPublication();
        _literalIndex = slots;
    }

    // The slot count determines how many low bits a one-based list position needs.
    // High hash bits screen comparisons. The full comparison resolves collisions. Zero is vacant.
    private int FindLiteralSlot(ReadOnlySpan<uint> slots, ReadOnlySpan<ReadOnlyMemory<byte>> literals,
        ReadOnlySpan<byte> subject, uint hash, CancellationToken cancellationToken)
    {
        var mask = (uint)(slots.Length - 1);
        var fingerprint = hash & ~mask;
        var slot = (int)(hash & mask);
        while (slots[slot] is var entry && entry != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((entry & ~mask) == fingerprint && TextGlobMatcher.MatchesLiteralPath(
                    literals[LiteralPosition(entry, mask)].Span, subject, ignoreAsciiCase, cancellationToken))
                break;
            slot = (slot + 1) & (int)mask;
        }
        return slot;
    }

    private static int LiteralPosition(uint entry, uint mask) => (int)(entry & mask) - 1;

    private uint LiteralHash(ReadOnlySpan<byte> bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hash = new HashCode();
        if (!ignoreAsciiCase)
        {
            hash.AddBytes(bytes);
            return (uint)hash.ToHashCode();
        }
        Span<byte> folded = stackalloc byte[256];
        while (!bytes.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var block = bytes[..Math.Min(bytes.Length, folded.Length)];
            Ascii.ToLower(block, folded, out var written);
            // High bytes remain verbatim. ASCII letters after them still fold.
            for (var index = written; index < block.Length; index++)
                folded[index] = AsciiByte.ToLowerAscii(block[index]);
            hash.AddBytes(folded[..block.Length]);
            bytes = bytes[block.Length..];
        }
        return (uint)hash.ToHashCode();
    }

    /// <summary>Locates list separators in the stored pattern spelling without interpreting the groups.</summary>
    private ref struct PatternListGroups(Span<byte> inline, ReadOnlyMemory<byte> spelling, IMemoryBudget budget,
        ScopedEvaluation? diagnosticScope)
    {
        private readonly Span<byte> _inline = inline;
        private ByteMemoryBuilder? _overflow;
        private int _inlineCount;
        private Group _group;

        private enum Group : byte
        {
            None, SingleQuote = (byte)'\'', DoubleQuote = (byte)'"', Backquote = (byte)'`',
            Bracket = (byte)']', Parentheses = (byte)')', ParameterName = (byte)'}',
            ParameterWord = 1, NestedCommand = 2
        }

        public bool TryReadPattern(ref int cursor, CancellationToken cancellationToken, out Range range)
        {
            var start = cursor;
            var end = spelling.Length;
            for (var index = start; index < end; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Consumes(ref index, cancellationToken))
                    continue;
                cursor = index + 1;
                if (index > start)
                {
                    range = start..index;
                    return true;
                }
                start = cursor;
            }
            cursor = end;
            range = start..end;
            return start < end;
        }

        private bool Consumes(ref int index, CancellationToken cancellationToken)
        {
            var bytes = spelling.Span;
            var value = bytes[index];
            var group = _group;
            if (group == Group.SingleQuote)
            {
                if (value == (byte)'\'')
                    Pop();
                return true;
            }

            var following = index < bytes.Length - 1 ? bytes[index + 1] : (byte)0;
            if (value == (byte)'\\' && index < bytes.Length - 1)
            {
                index++;
                return true;
            }
            if (ClosesGroup(group, value))
            {
                Pop();
                return true;
            }
            if (group == Group.Backquote)
                return true;

            switch (value)
            {
                case (byte)':' when group == Group.None:
                    return false;
                case (byte)'"' or (byte)'`':
                case (byte)'\'' when group != Group.DoubleQuote:
                    Push((Group)value);
                    break;
                case (byte)'[' when group is Group.None or Group.Bracket or Group.ParameterName:
                    Push(Group.Bracket);
                    break;
                case (byte)'(' when group is Group.Parentheses or Group.NestedCommand:
                    Push(group);
                    break;
                case (byte)'$' when group == Group.DoubleQuote && following == (byte)'(':
                    // In this position Bash uses the command reader to locate the closing delimiter.
                    index = ReadQuotedCommand(index, cancellationToken) - 1;
                    break;
                case (byte)'$' when group != Group.Bracket && following == (byte)'(':
                    Push(group == Group.None ? Group.Parentheses : Group.NestedCommand);
                    index++;
                    break;
                case (byte)'$' when group is not (Group.Bracket or Group.Parentheses) && following == (byte)'{':
                    Push(Group.ParameterName);
                    index++;
                    break;
                case (byte)'<' or (byte)'>' when (group is Group.None or Group.ParameterName or Group.ParameterWord)
                    && following == (byte)'(':
                    Push(Group.Parentheses);
                    index++;
                    break;
                case (byte)'#' when (group is Group.Parentheses or Group.NestedCommand)
                    && bytes[index - 1] is (byte)' ' or (byte)'\t' or (byte)'\n':
                    // A comment inside a parenthesized shell spelling ends at physical LF.
                    while (index < bytes.Length - 1 && bytes[index + 1] != (byte)'\n')
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        index++;
                    }
                    break;
                case (byte)'#' or (byte)'%' or (byte)'^' or (byte)',' or (byte)'~' or (byte)':' or (byte)'-'
                    or (byte)'=' or (byte)'?' or (byte)'+' or (byte)'/' when group == Group.ParameterName:
                    // A bracket in the parameter name groups a subscript. An operator starts its word.
                    _group = Group.ParameterWord;
                    break;
            }
            return true;

            static bool ClosesGroup(Group group, byte value) => group switch
            {
                Group.None => false,
                Group.ParameterWord => value == (byte)'}',
                Group.NestedCommand => value == (byte)')',
                _ => value == (byte)group
            };
        }

        private int ReadQuotedCommand(int start, CancellationToken cancellationToken)
        {
            using var scratch = new MemoryCapacity(budget, 0);
            var source = ShellSource.FromBytes(spelling);
            var cursor = new ShellSourceCursor(source, start, new ShellScanContext
            {
                ScriptInput = source,
                SyntaxMemory = scratch,
                LegacyOrigin = LegacySubstitutionOrigin.Script
            });
            var scan = cursor.SkipNestedExpansion(BracedParameterRecognition.All);
            cancellationToken.ThrowIfCancellationRequested();
            if (diagnosticScope is { } scope)
            {
                var failure = scan switch
                {
                    ShellNestedExpansionScan.Invalid invalid => invalid.Failure,
                    ShellNestedExpansionScan.Incomplete incomplete => incomplete.Failure,
                    _ => null
                };
                if (failure != null)
                    scope.Effects.RecordGlobIgnoreDiagnostic(source, failure, scope);
            }
            return scan is ShellNestedExpansionScan.Complete ? cursor.Position : source.Length;
        }

        private void Push(Group delimiter)
        {
            if (_group != Group.None)
            {
                if (_inlineCount < _inline.Length)
                    _inline[_inlineCount++] = (byte)_group;
                else
                    (_overflow ??= new ByteMemoryBuilder(0, budget)).Append((byte)_group);
            }
            _group = delimiter;
        }

        private void Pop()
        {
            if (_overflow is { Length: > 0 } overflow)
            {
                _group = (Group)overflow.ToMemory().Span[^1];
                overflow.Truncate(overflow.Length - 1);
            }
            else
                _group = _inlineCount == 0 ? Group.None : (Group)_inline[--_inlineCount];
        }

        public void Dispose() => _overflow?.Dispose();
    }

    public void Dispose()
    {
        _patterns = null;
        _literalPrefix = null;
        _literalIndex = null;
        _prepared = false;
        _wideSearchesRemaining = IndexingDisabled;
        _longPath?.Dispose();
        _owner?.Dispose();
    }
}
