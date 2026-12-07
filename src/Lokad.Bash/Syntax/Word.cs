using System;
using System.Buffers;
using System.Collections.Generic;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>
/// Represents a shell word with preserved quoting context.
/// </summary>
/// <remarks>
/// Word parts retain quoting and escapes for expansion.
/// </remarks>
public sealed class Word
{
    private static readonly SearchValues<byte> UnquotedExpansionMarkers = SearchValues.Create("$\\`{}~"u8);

    public Word(IReadOnlyList<WordPart> parts) : this(parts, unquotedLiteral: null) { }

    private Word(IReadOnlyList<WordPart> parts, ShellValue? unquotedLiteral)
    {
        Parts = parts;
        LiteralFields = unquotedLiteral is { } value ? CreateLiteralFields(value, quoted: false) : PrepareLiteral(parts);
        if (LiteralFields != null)
            return;
        var hasHash = false;
        var singlePart = parts.Count == 1;
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            if (!hasHash)
            {
                var bytes = part.GetUnexpandedValue().Bytes.Span;
                hasHash = bytes.Contains((byte)'#');
                if (hasHash && singlePart)
                    HasBraceDelimiterCandidate = bytes.Contains((byte)'{') && HasArithmeticOpening(bytes);
            }
            if (part is CommandSubstitutionWordPart { Substitution: CommandSubstitutionSyntax.Parsed direct })
            {
                HasCaptureDocuments |= direct.Script.HasHereDocuments;
                HasDecodedNulCapture |= direct.HasDecodedNulWord;
                HasRejectedCaptureSpelling |= direct.HasRejectedDisplaySpelling;
            }
            else if (part is SourceWordPart source)
            {
                HasIncompleteQuotedParameterSubscript |= source.ParameterSubscriptFailure != ParameterSubscriptFailure.None;
                if (source.SpellingCaptures is not { } captures)
                    continue;
                foreach (var capture in captures)
                {
                    if (!source.TryGetCaptureOffset(capture, out _)
                        || capture.Syntax is not CommandSubstitutionSyntax.Parsed parsed)
                        continue;
                    HasRejectedCaptureSpelling |= parsed.HasRejectedDisplaySpelling;
                    HasDecodedNulCapture |= parsed.HasDecodedNulWord;
                    HasCaptureDocuments |= parsed.Script.HasHereDocuments;
                    if (HasRejectedCaptureSpelling && HasDecodedNulCapture && HasCaptureDocuments)
                        break;
                }
            }
        }
        if (hasHash && !singlePart)
            HasBraceDelimiterCandidate = HasArithmeticAndOpeningBrace(parts);

        static bool HasArithmeticAndOpeningBrace(IReadOnlyList<WordPart> parts)
        {
            var hasBrace = false;
            var hasArithmetic = false;
            for (var index = 0; index < parts.Count; index++)
            {
                var bytes = parts[index].GetUnexpandedValue().Bytes.Span;
                hasBrace = hasBrace || bytes.Contains((byte)'{');
                hasArithmetic = hasArithmetic || HasArithmeticOpening(bytes);
                if (hasBrace && hasArithmetic)
                    return true;
            }
            return false;
        }

        static bool HasArithmeticOpening(ReadOnlySpan<byte> bytes) =>
            bytes.IndexOf("$(("u8) >= 0
            || bytes.IndexOf("\\\n"u8) >= 0 && bytes.Contains((byte)'$') && bytes.Contains((byte)'(');

        static IReadOnlyList<ExpandedWord>? PrepareLiteral(IReadOnlyList<WordPart> parts)
        {
            ShellValue value;
            bool quoted;
            if (parts is [LiteralWordPart literal])
            {
                value = literal.Value;
                quoted = true;
            }
            else if (parts is [SourceWordPart source])
            {
                var bytes = source.Source.AsSpan();
                if (source.Kind == WordPartKind.DoubleQuoted && bytes.IndexOfAny("$\\`"u8) < 0)
                    quoted = true;
                else if (source.Kind == WordPartKind.Unquoted && IsUnquotedLiteral(bytes))
                    quoted = false;
                else
                    return null;
                value = source.Source.ToValue();
            }
            else
                return null;
            return CreateLiteralFields(value, quoted);
        }

        static bool IsUnquotedLiteral(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
                return false;

            var marker = bytes.IndexOfAny(UnquotedExpansionMarkers);
            if (marker < 0)
                return true;
            if (marker == 0 || bytes[marker] != (byte)'~' || bytes[marker - 1] is (byte)':' or (byte)'=')
                return false;

            // An interior tilde can be literal. Everything before it has already been checked.
            var remaining = bytes[(marker + 1)..];
            return remaining.IndexOfAny("$\\`{}"u8) < 0
                && remaining.IndexOf(":~"u8) < 0 && remaining.IndexOf("=~"u8) < 0;
        }
    }

    private static IReadOnlyList<ExpandedWord> CreateLiteralFields(ShellValue value, bool quoted) =>
        [new ExpandedWord([new ExpandedSegment(value, quoted)])];

    /// <summary>Frozen literal expansion scaffolding borrowing immutable syntax bytes.</summary>
    internal IReadOnlyList<ExpandedWord>? LiteralFields { get; }
    internal BuiltinRegistration? PreparedBuiltin { get; private set; }
    internal bool HasIncompleteQuotedParameterSubscript { get; }
    internal bool HasRejectedCaptureSpelling { get; }
    internal bool HasBraceDelimiterCandidate { get; }
    internal bool HasDecodedNulCapture { get; }
    internal bool HasCaptureDocuments { get; }

    /// <summary>Freezes a reached command word's spelling while the parser owns the word.</summary>
    internal void PrepareBuiltin((ShellSource Spelling, BuiltinRegistration? Registration)? bareBuiltin)
    {
        if (PreparedBuiltin != null || LiteralFields is not [var field] || field.Segments is not [var segment])
            return;

        var bytes = segment.Content.Bytes;
        // A missing registration is reusable only for the spelling checked by the parser.
        var registration = bareBuiltin is { } lookup && bytes.Equals(lookup.Spelling.Bytes)
            ? lookup.Registration
            : BuiltinClassification.FindRegistration(bytes.Span);
        if (registration != null && !GlobPattern.RequiresExpansion(field))
            PreparedBuiltin = registration;
    }

    /// <summary>Removes an assignment prefix while retaining the already tokenized suffix.</summary>
    internal Word AfterSourcePrefix(SourceWordPart leading, int prefixLength, MemoryCapacity? memory)
    {
        var leadingLength = leading.Source.Length - prefixLength;
        var skippedParts = leadingLength > 0 ? 0 : 1;
        var partCount = Parts.Count;
        var count = partCount - skippedParts;
        if (count == 0)
            return new Word([]);

        memory?.Grow(MemoryCapacity.ArrayBackingBytes<WordPart>(count));
        var suffix = new WordPart[count];
        ShellValue? unquotedLiteral = null;
        if (skippedParts == 0)
        {
            var sliced = leading.Slice(prefixLength, leadingLength, memory);
            suffix[0] = sliced;
            // A literal unquoted part stays literal unless the slice exposes a leading tilde.
            if (LiteralFields != null && sliced.Kind == WordPartKind.Unquoted && sliced.Source[0] != (byte)'~')
                unquotedLiteral = sliced.Source.ToValue();
        }
        for (var index = 1; index < partCount; index++)
            suffix[index - skippedParts] = Parts[index];
        return new Word(suffix, unquotedLiteral);
    }

    /// <summary>
    /// Gets the parts that compose this word.
    /// </summary>
    public IReadOnlyList<WordPart> Parts { get; }
}
