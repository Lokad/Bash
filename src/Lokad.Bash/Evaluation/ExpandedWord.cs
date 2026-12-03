using System;
using System.Collections.Generic;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>
/// Represents expanded byte-valued segments with preserved glob-quoting context.
/// </summary>
/// <remarks>Callers must not mutate retained segments.</remarks>
internal sealed class ExpandedWord(IReadOnlyList<ExpandedSegment> segments, bool isEmptyAggregateField)
{
    private static readonly ShellValue Space = ShellValue.FromText(" ");

    public ExpandedWord(IReadOnlyList<ExpandedSegment> segments) : this(segments, false) { }

    /// <summary>
    /// Gets the expanded segments.
    /// </summary>
    public IReadOnlyList<ExpandedSegment> Segments { get; } = segments;

    /// <summary>An explicit empty field from a quoted aggregate or a selected aggregate operand.</summary>
    internal bool IsEmptyAggregateField { get; } = isEmptyAggregateField;

    /// <summary>Joins scalar or pattern operand fields without losing quote metadata.</summary>
    public static ExpandedWord JoinWithSpaces(IReadOnlyList<ExpandedWord> words, EvaluationMemory memory)
    {
        if (words.Count == 0)
            return new ExpandedWord([]);
        if (words.Count == 1)
            return words[0];

        var segmentCount = (long)words.Count - 1;
        for (var index = 0; index < words.Count; index++)
            segmentCount += words[index].Segments.Count;
        if (segmentCount >= Array.MaxLength)
            throw new ByteMemoryBuilder.LimitExceededException();
        var count = (int)segmentCount;
        memory.Charge(MemoryCapacity.ArrayBackingBytes<ExpandedSegment>(count));
        var segments = new ExpandedSegment[count];
        var separator = new ExpandedSegment(Space, isGlobQuoted: false);
        var destination = 0;
        for (var index = 0; index < words.Count; index++)
        {
            if (index > 0)
                segments[destination++] = separator;

            var field = words[index].Segments;
            for (var part = 0; part < field.Count; part++)
            {
                var segment = field[part];
                segments[destination++] = segment;
            }
        }

        return new ExpandedWord(segments);
    }

    /// <summary>
    /// Concatenates the expanded bytes without requiring individually valid UTF-8 segments.
    /// </summary>
    public ShellValue ToValue(EvaluationMemory memory) => ToValue(memory, out _);

    internal ShellValue ToValue(EvaluationMemory memory, out long valueBytes)
    {
        valueBytes = 0;
        if (Segments.Count == 0)
            return ShellValue.Empty;

        if (Segments.Count == 1)
            return Segments[0].Content;

        var bytes = AllocateValue(GetValueLength(), memory, out valueBytes);
        CopyValueTo(bytes);
        return ShellValue.FromBytes(bytes);
    }

    /// <summary>Joins expanded fields directly for consumers that use only their bytes.</summary>
    internal static ShellValue JoinValuesWithSpaces(IReadOnlyList<ExpandedWord> words, EvaluationMemory memory)
    {
        if (words.Count == 0)
            return ShellValue.Empty;
        if (words.Count == 1)
            return words[0].ToValue(memory);

        var bytes = AllocateValue(GetJoinedValueLength(words), memory);
        CopyJoinedValueTo(words, bytes);
        return ShellValue.FromBytes(bytes);
    }

    /// <summary>Checks whether joining the expanded fields with spaces would produce any bytes.</summary>
    internal static bool IsJoinedValueEmpty(IReadOnlyList<ExpandedWord> words)
    {
        var count = words.Count;
        // The space between two fields is present even when both fields are empty.
        if (count != 1)
            return count == 0;

        var segments = words[0].Segments;
        for (var index = 0; index < segments.Count; index++)
            if (!segments[index].Content.IsEmpty)
                return false;
        return true;
    }

    internal static long GetJoinedValueLength(IReadOnlyList<ExpandedWord> words)
    {
        long length = Math.Max(0, words.Count - 1);
        for (var index = 0; index < words.Count; index++)
            length += words[index].GetValueLength();
        return length;
    }

    internal static Span<byte> CopyJoinedValueTo(IReadOnlyList<ExpandedWord> words, Span<byte> destination)
    {
        for (var index = 0; index < words.Count; index++)
        {
            if (index > 0)
            {
                destination[0] = (byte)' ';
                destination = destination[1..];
            }
            destination = words[index].CopyValueTo(destination);
        }
        return destination;
    }

    private long GetValueLength()
    {
        var length = 0L;
        for (var index = 0; index < Segments.Count; index++)
            length += Segments[index].Content.Bytes.Length;
        return length;
    }

    private Span<byte> CopyValueTo(Span<byte> destination)
    {
        for (var index = 0; index < Segments.Count; index++)
        {
            var content = Segments[index].Content.Bytes.Span;
            content.CopyTo(destination);
            destination = destination[content.Length..];
        }
        return destination;
    }

    internal static byte[] AllocateValue(long length, EvaluationMemory memory) => AllocateValue(length, memory, out _);

    internal static byte[] AllocateValue(long length, EvaluationMemory memory, out long bytes)
    {
        if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();
        bytes = checked(4L * length);
        memory.Charge(bytes);
        return new byte[(int)length];
    }

    /// <summary>Projects joined bytes and quote runs. A null mask denotes a literal operand.</summary>
    internal static (ShellValue Value, GlobMask? Mask) JoinPatternWithSpaces(
        IReadOnlyList<ExpandedWord> words, EvaluationMemory memory)
    {
        if (words.Count == 0)
            return (ShellValue.Empty, null);
        if (words.Count == 1)
        {
            var segments = words[0].Segments;
            if (segments.Count == 0)
                return (ShellValue.Empty, null);
            if (segments.Count == 1)
            {
                var segment = segments[0];
                return (segment.Content, segment.IsGlobQuoted || segment.Content.IsEmpty ? null : GlobMask.AllActive);
            }
        }

        var length = MeasurePattern(words, out var hasActive, out var hasQuoted);
        var bytes = AllocateValue(length, memory);
        if (!hasActive || !hasQuoted)
        {
            CopyJoinedValueTo(words, bytes);
            return (ShellValue.FromBytes(bytes), hasActive ? GlobMask.AllActive : null);
        }

        var mask = AllocateActivity(bytes.Length, memory);
        CopyMixedPattern(words, bytes, mask);
        return (ShellValue.FromBytes(bytes), new GlobMask(mask));
    }

    /// <summary>Builds owned activity bytes for an already joined operand.</summary>
    internal static byte[]? CreateGlobActivity(IReadOnlyList<ExpandedWord> words, int length,
        EvaluationMemory memory)
    {
        MeasurePattern(words, out var hasActive, out var hasQuoted);
        if (!hasActive || !hasQuoted)
            return null;

        var mask = AllocateActivity(length, memory);
        CopyMixedPattern(words, default, mask);
        return mask;
    }

    private static long MeasurePattern(IReadOnlyList<ExpandedWord> words, out bool hasActive, out bool hasQuoted)
    {
        hasActive = hasQuoted = false;
        // A space contributes to the joined length but carries no pattern or replacement syntax.
        long length = Math.Max(0, words.Count - 1);
        for (var index = 0; index < words.Count; index++)
        {
            var segments = words[index].Segments;
            for (var part = 0; part < segments.Count; part++)
            {
                var segment = segments[part];
                var count = segment.Content.Bytes.Length;
                length += count;
                hasActive |= count != 0 && !segment.IsGlobQuoted;
                hasQuoted |= count != 0 && segment.IsGlobQuoted;
            }
        }
        return length;
    }

    private static byte[] AllocateActivity(int length, EvaluationMemory memory)
    {
        if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();
        memory.Charge(checked(2L * length));
        return new byte[length];
    }

    private static void CopyMixedPattern(IReadOnlyList<ExpandedWord> words, Span<byte> bytes, Span<byte> activity)
    {
        var copyBytes = !bytes.IsEmpty;
        var position = 0;
        for (var index = 0; index < words.Count; index++)
        {
            if (index > 0)
            {
                if (copyBytes)
                    bytes[position] = (byte)' ';
                activity[position++] = GlobMask.Active;
            }
            var segments = words[index].Segments;
            for (var part = 0; part < segments.Count; part++)
            {
                var segment = segments[part];
                var content = segment.Content.Bytes.Span;
                if (copyBytes)
                    content.CopyTo(bytes[position..]);
                if (!segment.IsGlobQuoted)
                    activity.Slice(position, content.Length).Fill(GlobMask.Active);
                position += content.Length;
            }
        }
    }
}

/// <summary>
/// Represents a single expanded segment with glob-quoting context.
/// </summary>
/// <param name="content">The segment content.</param>
/// <param name="isGlobQuoted">True when glob metacharacters should be treated literally.</param>
internal readonly struct ExpandedSegment(ShellValue content, bool isGlobQuoted)
{
    /// <summary>
    /// Gets the segment content.
    /// </summary>
    public ShellValue Content { get; } = content;

    /// <summary>
    /// Gets whether glob metacharacters should be treated literally for this segment.
    /// </summary>
    public bool IsGlobQuoted { get; } = isGlobQuoted;

    /// <summary>Protects this segment's bytes from IFS when splicing a case pattern operand.</summary>
    internal bool IsCasePatternIfsProtected { get; init; }

    /// <summary>Identifies a synthesized DEL carried by a selected case-pattern operand.</summary>
    internal bool IsCaseQuotedNull { get; init; }

    /// <summary>Carries the expansion-time treatment of Bash's quote bytes through selected operands.</summary>
    internal CaseQuoteBytes CaseQuoteBytes { get; init; }

    /// <summary>Carries the treatment of spaces chosen while expanding a selected operand.</summary>
    internal OperandSpaces Spaces { get; init; }
}

internal enum OperandSpaces : byte { Default, Exposed, Protected }
