using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Commands;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

/// <summary>
/// Expands brace expressions in unquoted source before other expansions.
/// </summary>
/// <remarks>
/// Supports comma lists and sequence expressions.
/// </remarks>
internal static class BraceExpansion
{
    private const int ScanBlockBytes = 4096;
    private static readonly SearchValues<byte> BraceScanMarkers = SearchValues.Create("{},.$`\\\"'"u8);

    private readonly record struct Position(int Part, int Offset);
    private readonly record struct Boundary(Position Position, int BraceIndex)
    {
        public Boundary AfterDelimiter() => this with { Position = Position with { Offset = Position.Offset + 1 } };
    }

    private readonly record struct FragmentRange(Boundary Start, Boundary End);
    private readonly record struct DocumentCapture(Position Start, Position End, CommandSubstitutionSyntax.Parsed Syntax);
    private readonly record struct DocumentRead(FragmentRange Range, bool ScanBraces);
    private enum BraceKind { None, Alternatives, Sequence, LiteralSequence }
    private readonly record struct Sequence(long Start, Int128 Step, int Count, int Width, bool IsCharacter);

    private sealed class Brace(Boundary opening, int previousCommas)
    {
        public Boundary Opening { get; } = opening;
        public int PreviousCommas { get; } = previousCommas;
        public Boundary Closing { get; set; }
        public BraceKind Kind { get; set; }
        public bool HasNestedBrace { get; set; }
        public bool HasSequenceSeparator { get; set; }
        public List<Boundary>? Commas { get; set; }
        public Sequence? Sequence { get; set; }
        public ShellSource[]? SequenceValues { get; set; }
        public int ExpansionCount { get; set; }

        public int AlternativeCount => (Commas?.Count ?? 0) + 1;
        public int ChoiceCount => Sequence?.Count ?? AlternativeCount;

        public FragmentRange Alternative(int index)
        {
            if (Commas is not { } commas)
                return new FragmentRange(Opening.AfterDelimiter(), Closing);
            var start = index == 0 ? Opening : commas[index - 1];
            var end = index == commas.Count ? Closing : commas[index];
            return new FragmentRange(start.AfterDelimiter(), end);
        }
    }

    private readonly record struct Continuation(FragmentRange Range, int Next);
    private readonly record struct Fragment(ShellSource Source, WordPart? Opaque, bool GeneratedPunctuation, int QuotedPart);
    // Counts mark the shared prefix and suffix links to restore before taking a sibling.
    private readonly record struct Choice(Brace Brace, int Suffix, int FragmentCount, int ContinuationCount, int NextIndex);

    /// <summary>Expands brace expressions across existing lexical parts in encounter order.</summary>
    public static IReadOnlyList<Word> Expand(Word word, EvaluationMemory memory, CancellationToken cancellationToken) =>
        ExpandAlternatives(word, memory, cancellationToken) ?? [word];

    /// <summary>Uses the legacy reader's continuation rules before scanning brace syntax.</summary>
    internal static ShellSource RemoveLegacyContinuations(ShellSource spelling, MemoryCapacity scratch,
        ByteMemoryBuilder output, CancellationToken cancellationToken)
    {
        var cursor = new ShellSourceCursor(spelling, 0, new ShellScanContext { SyntaxMemory = scratch });
        var bytes = spelling.AsSpan();
        var written = 0;
        while (!cursor.IsAtEnd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cursor.TryConsumeQuoteOrEscape())
                continue;
            var start = cursor.Position;
            if (cursor.TrySkipLegacySpelling(out var hasContinuations))
            {
                if (!hasContinuations)
                    continue;
                if (!CommandSubstitutionScanner.TryAppendContinuedLegacySpelling(bytes[written..cursor.Position], start - written,
                    output, cancellationToken))
                    throw new ByteMemoryBuilder.LimitExceededException();
                written = cursor.Position;
                continue;
            }
            if (!ShellSourceCursor.TryMatchLogicalText(bytes, start, "$(", out _)
                || cursor.SkipNestedExpansion(BracedParameterRecognition.DoubleQuotedOnly) is not ShellNestedExpansionScan.Complete)
                cursor.Advance();
        }
        if (written == 0)
            return spelling;
        output.Append(bytes[written..]);
        return ShellSource.FromBytes(output.ToMemory());
    }

    /// <summary>Checks the reached delimiter pass before materializing alternatives.</summary>
    internal static bool TryFindUnclosedParenthesis(ShellSource spelling, MemoryCapacity scratch,
        CancellationToken cancellationToken, out int diagnosticStart)
    {
        diagnosticStart = 0;
        if (!ArithmeticExpansionScanner.HasPossibleExpansionComment(spelling.AsSpan()))
            return false;

        var bytes = spelling.AsSpan();
        var context = new ShellScanContext { SyntaxMemory = scratch, ReadArithmeticExpansionComments = true };
        var cursor = new ShellSourceCursor(spelling, 0, context);
        while (!cursor.IsAtEnd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = cursor.Position;
            if (cursor.TryConsumeQuoteOrEscape(recognizeAnsiC: false))
                continue;
            // The brace reader treats backticks as ordinary bytes inside double quotes.
            if (!cursor.IsQuoted && cursor.TrySkipLegacySpelling(out _))
                continue;
            if (cursor.Current == (byte)'$' && ShellSourceCursor.TryMatchLogicalText(bytes, start, "$(", out _))
            {
                var result = cursor.SkipNestedExpansion(BracedParameterRecognition.DoubleQuotedOnly);
                if (context.MissingReachedArithmeticParenthesis)
                {
                    diagnosticStart = FindDiagnosticStart(start);
                    return true;
                }
                if (result is ShellNestedExpansionScan.Complete)
                    continue;
            }
            cursor.Advance();
        }
        return false;

        int FindDiagnosticStart(int failure)
        {
            // After a complete brace, the brace reader processes its suffix separately.
            var source = new SourceWordPart(WordPartKind.Unquoted, spelling, scratch);
            var braces = Scan([source], scratch, cancellationToken);
            var position = 0;
            for (var index = 0; index < braces.Count;)
            {
                var brace = braces[index];
                if (brace.Kind == BraceKind.None)
                {
                    index++;
                    continue;
                }
                if (brace.Closing.Position.Offset >= failure)
                    break;
                position = brace.Closing.Position.Offset + 1;
                index = brace.Closing.BraceIndex;
            }
            return position;
        }
    }

    internal static IReadOnlyList<Word>? ExpandAlternatives(Word word, EvaluationMemory memory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        for (var index = 0; index < word.Parts.Count; index++)
            if (word.Parts[index] is SourceWordPart source && CanScan(source) && source.Source.AsSpan().Contains((byte)'{'))
                return ExpandOrReread(word, memory, cancellationToken, partWithOpeningBrace: index);
        return null;
    }

    private static IReadOnlyList<Word>? ExpandOrReread(Word word, EvaluationMemory memory,
        CancellationToken cancellationToken, int partWithOpeningBrace)
    {
        var alternatives = ExpandScannedAlternatives(word, memory, cancellationToken, rereadWord: false,
            partWithOpeningBrace, out var needsReread);
        if (!needsReread)
            return alternatives;

        // A cut through an authored quote or generated escape can change later lexical parts.
        // The abandoned scan has finished and its scratch has settled before rendering the original word.
        using var spelling = new ShellScanContext { SyntaxMemory = memory.Workspace }
            .CreateBoundedByteBuilder(0, ByteMemoryBuilder.MaxMemoryBuilderBytes - 1);
        if (!SyntaxRenderer.TryAppendWordSource(word, spelling, memory.Budget, cancellationToken))
            throw new ByteMemoryBuilder.LimitExceededException();
        var source = ShellSource.FromBytes(spelling.DetachSnapshot());
        var extendedQuotesDisabled = word.Parts.Any(static part => part is SourceWordPart { ExtendedQuotesDisabled: true });
        var projected = new Word([new SourceWordPart(WordPartKind.Unquoted, source, memory.Workspace, extendedQuotesDisabled)]);
        return ExpandScannedAlternatives(projected, memory, cancellationToken, rereadWord: true, partWithOpeningBrace: -1, out _);
    }

    private static IReadOnlyList<Word>? ExpandScannedAlternatives(Word word, EvaluationMemory memory,
        CancellationToken cancellationToken, bool rereadWord, int partWithOpeningBrace, out bool needsReread)
    {
        using var scratch = new MemoryCapacity(memory.Budget, 0);
        var braces = Scan(word.Parts, scratch, cancellationToken, keepLiteralGroups: false,
            renderedQuotes: rereadWord, partWithOpeningBrace);
        needsReread = braces.Count != 0 && !rereadWord
            && word.Parts.Any(static part => part.Kind == WordPartKind.DoubleQuoted) && RequiresWordReread();
        if (needsReread || braces.Count == 0)
            return null;

        // Invalid and unclosed groups remain literal. Link around them so their valid
        // descendants can be found without revisiting the enclosing text.
        scratch.Grow(MemoryCapacity.ArrayBackingBytes<int>(braces.Count + 1));
        var nextBrace = new int[braces.Count + 1];
        nextBrace[^1] = braces.Count;
        for (var index = braces.Count - 1; index >= 0; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var brace = braces[index];
            if (brace.Kind == BraceKind.LiteralSequence)
            {
                nextBrace[index] = nextBrace[brace.Closing.BraceIndex];
                continue;
            }
            if (brace.Kind == BraceKind.None)
            {
                nextBrace[index] = nextBrace[index + 1];
                continue;
            }

            nextBrace[index] = index;
            if (brace.Sequence is { } sequence)
            {
                brace.ExpansionCount = sequence.Count;
                continue;
            }

            long count = 0;
            for (var alternative = 0; alternative < brace.AlternativeCount && count < Array.MaxLength; alternative++)
                count += Count(brace.Alternative(alternative));
            brace.ExpansionCount = (int)Math.Min(count, Array.MaxLength);
        }

        if (nextBrace[0] == braces.Count)
            return null;

        var wholeWord = new FragmentRange(new(new(0, 0), 0), new(new(word.Parts.Count, 0), braces.Count));
        var total = Count(wholeWord);
        if (total >= Array.MaxLength)
            throw new ByteMemoryBuilder.LimitExceededException();

        memory.Charge(checked(256L * total));
        var result = new List<Word>(total);
        var choices = new List<Choice>();
        var fragments = new List<Fragment>();
        var continuations = new List<Continuation>();
        const int End = -1;
        var continuation = Continue(wholeWord, End);
        while (true)
        {
            while (continuation != End)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (range, remainder) = continuations[continuation];
                var index = nextBrace[range.Start.BraceIndex];
                if (index >= range.End.BraceIndex)
                {
                    AppendRange(range.Start.Position, range.End.Position);
                    continuation = remainder;
                    continue;
                }

                var brace = braces[index];
                AppendRange(range.Start.Position, brace.Opening.Position);
                var suffix = Continue(new(brace.Closing.AfterDelimiter(), range.End), remainder);
                if (brace.ChoiceCount > 1)
                {
                    scratch.PrepareListCapacity(choices, 1);
                    choices.Add(new Choice(brace, suffix, fragments.Count, continuations.Count, NextIndex: 1));
                }
                continuation = Select(brace, 0, suffix);
            }

            cancellationToken.ThrowIfCancellationRequested();
            result.Add(Materialize(CollectionsMarshal.AsSpan(fragments), word.Parts, memory, cancellationToken, rereadWord));
            if (choices.Count == 0)
                return result;

            var choice = choices[^1];
            fragments.RemoveRange(choice.FragmentCount, fragments.Count - choice.FragmentCount);
            continuations.RemoveRange(choice.ContinuationCount, continuations.Count - choice.ContinuationCount);
            if (choice.NextIndex + 1 == choice.Brace.ChoiceCount)
                choices.RemoveAt(choices.Count - 1);
            else
                choices[^1] = choice with { NextIndex = choice.NextIndex + 1 };
            continuation = Select(choice.Brace, choice.NextIndex, choice.Suffix);
        }

        int Select(Brace brace, int index, int suffix)
        {
            if (brace.Sequence is not { } sequence)
                return Continue(brace.Alternative(index), suffix);

            var values = brace.SequenceValues ??= MaterializeSequence(sequence, memory, scratch, cancellationToken);
            var value = values[index];
            var part = brace.Opening.Position.Part;
            Append(value, null, sequence.IsCharacter && value[0] is (byte)'\\' or (byte)'`',
                word.Parts[part].Kind == WordPartKind.DoubleQuoted ? part : -1);
            return suffix;
        }

        int Continue(FragmentRange range, int next)
        {
            if (range.Start.Position == range.End.Position)
                return next;
            var index = continuations.Count;
            scratch.PrepareListCapacity(continuations, 1);
            continuations.Add(new Continuation(range, next));
            return index;
        }

        int Count(FragmentRange range)
        {
            long count = 1;
            for (var index = nextBrace[range.Start.BraceIndex]; index < range.End.BraceIndex;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var brace = braces[index];
                count *= brace.ExpansionCount;
                if (count >= Array.MaxLength)
                    return Array.MaxLength;
                index = nextBrace[brace.Closing.BraceIndex];
            }
            return (int)count;
        }

        bool RequiresWordReread()
        {
            for (var index = 0; index < braces.Count;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var brace = braces[index];
                index = brace.Kind == BraceKind.LiteralSequence ? brace.Closing.BraceIndex : index + 1;
                if (brace.Kind is BraceKind.None or BraceKind.LiteralSequence)
                    continue;
                var opening = brace.Opening.Position.Part;
                var closing = brace.Closing.Position.Part;
                if (word.Parts[opening].Kind == WordPartKind.DoubleQuoted)
                {
                    if (opening != closing || brace.Sequence is { IsCharacter: true } sequence
                        && (Includes(sequence, (byte)'\\') || Includes(sequence, (byte)'`')))
                        return true;
                }
                else if (word.Parts[closing].Kind == WordPartKind.DoubleQuoted)
                    return true;
                if (brace.Commas != null)
                    foreach (var boundary in brace.Commas)
                        if (boundary.Position.Part != opening
                            && word.Parts[boundary.Position.Part].Kind == WordPartKind.DoubleQuoted)
                            return true;
            }
            return false;

            static bool Includes(Sequence sequence, byte value)
            {
                var distance = (Int128)value - sequence.Start;
                var index = distance / sequence.Step;
                return index >= 0 && index < sequence.Count && distance % sequence.Step == 0;
            }
        }

        void AppendRange(Position start, Position end)
        {
            for (var partIndex = start.Part; partIndex < word.Parts.Count && partIndex <= end.Part; partIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (partIndex == end.Part && end.Offset == 0)
                    break;
                var part = word.Parts[partIndex];
                if (part is SourceWordPart { Kind: WordPartKind.Unquoted } source)
                {
                    var begin = partIndex == start.Part ? start.Offset : 0;
                    var limit = partIndex == end.Part ? end.Offset : source.Source.Length;
                    if (begin < limit)
                        Append(source.Source.Slice(begin, limit - begin), null, generatedPunctuation: false,
                            quotedPart: -1);
                }
                else if (part is SourceWordPart { Kind: WordPartKind.DoubleQuoted } quoted
                    && (partIndex == start.Part && start.Offset != 0 || partIndex == end.Part))
                {
                    var begin = partIndex == start.Part ? start.Offset : 0;
                    var limit = partIndex == end.Part ? end.Offset : quoted.Source.Length;
                    if (begin < limit)
                        Append(quoted.Source.Slice(begin, limit - begin), null, generatedPunctuation: false, partIndex);
                }
                else
                    Append(default, part, generatedPunctuation: false, quotedPart: -1);
            }
        }

        void Append(ShellSource source, WordPart? opaque, bool generatedPunctuation, int quotedPart)
        {
            cancellationToken.ThrowIfCancellationRequested();
            scratch.PrepareListCapacity(fragments, 1);
            fragments.Add(new Fragment(source, opaque, generatedPunctuation, quotedPart));
        }
    }

    /// <summary>Reports the document reads in the brace reader's prefix, group, alternatives and suffix visits.</summary>
    internal static async Task EchoDocumentReadsAsync(Word word, ScopedEvaluation scope)
    {
        using var scratch = new MemoryCapacity(scope.Effects.Memory.Budget, 0);
        var cancellation = scope.Effects.CancellationToken;
        var captures = new List<DocumentCapture>();
        for (var part = 0; part < word.Parts.Count; part++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (word.Parts[part] is CommandSubstitutionWordPart { Substitution: CommandSubstitutionSyntax.Parsed direct })
                Add(new Position(part, 0), new Position(part + 1, 0), direct);
            else if (word.Parts[part] is SourceWordPart { SpellingCaptures: { } nested } source)
                foreach (var span in nested)
                {
                    if (source.TryGetCaptureOffset(span, out var offset)
                        && span.Syntax is CommandSubstitutionSyntax.Parsed parsed)
                        Add(new Position(part, offset), new Position(part, offset + span.Length), parsed);
                }
        }
        if (captures.Count == 0)
            return;

        var braces = Scan(word.Parts, scratch, cancellation, keepLiteralGroups: true);
        var pending = new List<DocumentRead>();
        Push(new FragmentRange(new(new(0, 0), 0), new(new(word.Parts.Count, 0), braces.Count)), scanBraces: true);
        while (pending.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var read = pending[^1];
            pending.RemoveAt(pending.Count - 1);
            var (start, end) = read.Range;
            if (!read.ScanBraces || start.BraceIndex >= end.BraceIndex)
            {
                for (var index = FirstCaptureAt(start.Position); index < captures.Count; index++)
                {
                    var capture = captures[index];
                    if (Compare(capture.End, end.Position) > 0)
                        break;
                    await scope.Effects.EchoCaptureDocumentsAsync(capture.Syntax).ConfigureAwait(false);
                }
                continue;
            }

            var brace = braces[start.BraceIndex];
            var bodyStart = brace.Opening.AfterDelimiter();
            if (brace.Kind == BraceKind.None)
            {
                // A rejected opening scans for its closer before the reader moves past it.
                Push(new(bodyStart, end), scanBraces: true);
                Push(new(bodyStart, end), scanBraces: false);
            }
            else
            {
                Push(new(brace.Closing.AfterDelimiter(), end), scanBraces: true);
                if (brace.Kind == BraceKind.Alternatives)
                    for (var alternative = brace.AlternativeCount - 1; alternative >= 0; alternative--)
                    {
                        var arm = brace.Alternative(alternative);
                        Push(arm, scanBraces: true);
                        Push(arm, scanBraces: false);
                    }
                var body = new FragmentRange(bodyStart, brace.Closing);
                Push(body, scanBraces: false);
                Push(body, scanBraces: false);
            }
            Push(new(start, brace.Opening), scanBraces: false);
        }

        void Add(Position start, Position end, CommandSubstitutionSyntax.Parsed syntax)
        {
            if (!syntax.Script.HasHereDocuments)
                return;
            scratch.PrepareListCapacity(captures, 1);
            captures.Add(new DocumentCapture(start, end, syntax));
        }

        void Push(FragmentRange range, bool scanBraces)
        {
            var index = FirstCaptureAt(range.Start.Position);
            if (index == captures.Count || Compare(captures[index].End, range.End.Position) > 0)
                return;
            scratch.PrepareListCapacity(pending, 1);
            pending.Add(new DocumentRead(range, scanBraces));
        }

        int FirstCaptureAt(Position position)
        {
            var low = 0;
            var high = captures.Count;
            while (low < high)
            {
                var mid = low + (high - low) / 2;
                if (Compare(captures[mid].Start, position) < 0)
                    low = mid + 1;
                else
                    high = mid;
            }
            return low;
        }

        static int Compare(Position left, Position right) =>
            left.Part != right.Part ? left.Part.CompareTo(right.Part) : left.Offset.CompareTo(right.Offset);
    }

    private static List<Brace> Scan(IReadOnlyList<WordPart> parts, MemoryCapacity scratch, CancellationToken cancellationToken) =>
        Scan(parts, scratch, cancellationToken, keepLiteralGroups: false);

    private static bool CanScan(SourceWordPart source) => source.Kind == WordPartKind.Unquoted
        || source.Kind == WordPartKind.DoubleQuoted && source.Source.AsSpan().Contains((byte)'"');

    private static List<Brace> Scan(IReadOnlyList<WordPart> parts, MemoryCapacity scratch, CancellationToken cancellationToken,
        bool keepLiteralGroups) => Scan(parts, scratch, cancellationToken, keepLiteralGroups, renderedQuotes: false, partWithOpeningBrace: -1);

    private static List<Brace> Scan(IReadOnlyList<WordPart> parts, MemoryCapacity scratch, CancellationToken cancellationToken,
        bool keepLiteralGroups, bool renderedQuotes, int partWithOpeningBrace)
    {
        const int BraceBytes = 192;
        var braces = new List<Brace>();
        var open = new List<Brace>();
        var context = new ShellScanContext { SyntaxMemory = scratch };
        var rawCommas = 0;
        var parameterBraces = 0;
        for (var partIndex = 0; partIndex < parts.Count; partIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var part = parts[partIndex];
            var rawOffset = 0;
            var alreadyScreened = partIndex == partWithOpeningBrace;
            if (part is not SourceWordPart wordPart || !alreadyScreened && !CanScan(wordPart))
            {
                if (open.Count != 0 && part.Kind != WordPartKind.Escaped)
                {
                    var opaque = part.GetUnexpandedValue().Bytes.Span;
                    CountRawCommas(opaque, opaque.Length, ref rawOffset);
                }
                continue;
            }

            var source = wordPart.Source;
            var bytes = source.AsSpan();
            if (!alreadyScreened && bytes.IndexOfAny("{},."u8) < 0)
                continue;
            var quotedPart = part.Kind == WordPartKind.DoubleQuoted;
            context.ExtendedQuotesDisabled = wordPart.ExtendedQuotesDisabled;
            var cursor = new ShellSourceCursor(source, 0, context, quotedPart ? ShellQuoteKind.Double : ShellQuoteKind.None);
            var nextCapture = 0;
            while (!cursor.IsAtEnd)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var offset = cursor.Position;
                if (!BraceScanMarkers.Contains(cursor.Current))
                {
                    // Plain bytes cannot change the cursor's quote or brace state.
                    var next = offset + 1;
                    var window = bytes.Slice(next, Math.Min(bytes.Length - next, ScanBlockBytes - 1));
                    var marker = window.IndexOfAny(BraceScanMarkers);
                    cursor.Skip(1 + (marker < 0 ? window.Length : marker));
                    continue;
                }

                if (cursor.TryConsumeQuoteOrEscape())
                    continue;
                if (cursor.Current is (byte)'$' or (byte)'`')
                {
                    // In double quotes the brace pass consumes only the opening delimiter of
                    // a parameter. Inner quote pairs can expose braces before parameter lookup.
                    if ((quotedPart || renderedQuotes || !cursor.IsQuoted)
                        && cursor.TrySkipBraceParameterOpener(out var protectedParameter))
                    {
                        if (protectedParameter)
                            parameterBraces++;
                        continue;
                    }
                    if ((!cursor.IsQuoted || quotedPart) && wordPart.TryGetArithmetic(offset, out var arithmetic))
                    {
                        cursor.Skip(arithmetic.End + 1 - offset);
                        continue;
                    }
                    if (quotedPart && wordPart.SpellingCaptures is { } captures)
                    {
                        var absolute = wordPart.SourceOffset + offset;
                        while (nextCapture < captures.Count && captures[nextCapture].Offset < absolute)
                            nextCapture++;
                        if (nextCapture < captures.Count)
                        {
                            var capture = captures[nextCapture];
                            if (capture.Syntax is CommandSubstitutionSyntax.Parsed
                                && wordPart.TryGetCaptureOffset(capture, out var captureOffset) && captureOffset == offset)
                            {
                                cursor.Skip(capture.Length);
                                continue;
                            }
                        }
                    }
                    if (cursor.SkipNestedExpansion(BracedParameterRecognition.DoubleQuotedOnly) is ShellNestedExpansionScan.Complete)
                        continue;
                }

                if (!cursor.IsQuoted)
                {
                    if (parameterBraces != 0)
                    {
                        if (cursor.Current == (byte)'{') parameterBraces++;
                        if (cursor.Current == (byte)'}') parameterBraces--;
                    }
                    else
                    {
                        switch (cursor.Current)
                        {
                            case (byte)'{':
                                if (open.Count == 0)
                                {
                                    // Only comma counts inside the current group affect its expansion.
                                    rawOffset = offset + 1;
                                    rawCommas = 0;
                                }
                                else
                                {
                                    CountRawCommas(bytes, offset, ref rawOffset);
                                    open[^1].HasNestedBrace = true;
                                }
                                scratch.PrepareListCapacity(braces, 1);
                                scratch.PrepareListCapacity(open, 1);
                                scratch.Grow(BraceBytes);
                                var candidate = new Brace(new(new(partIndex, offset), braces.Count + 1), rawCommas);
                                braces.Add(candidate);
                                open.Add(candidate);
                                break;
                            case (byte)',' when open.Count != 0:
                                scratch.Grow(64);
                                (open[^1].Commas ??= []).Add(new(new(partIndex, offset), braces.Count));
                                break;
                            case (byte)'.' when open.Count != 0
                                && bytes[offset..].StartsWith(".."u8)
                                && (offset + 2 == bytes.Length || bytes[offset + 2] != (byte)'}'):
                                open[^1].HasSequenceSeparator = true;
                                break;
                            case (byte)'}' when open.Count != 0:
                                var brace = open[^1];
                                open.RemoveAt(open.Count - 1);
                                // The next top-level opening resets the counters. Only an enclosing
                                // group or a sequence without exposed commas needs this final count.
                                if (open.Count != 0 || brace.HasSequenceSeparator && brace.Commas == null)
                                    CountRawCommas(bytes, offset, ref rawOffset);
                                else if (rawOffset < offset)
                                    cancellationToken.ThrowIfCancellationRequested();
                                brace.Closing = new(new(partIndex, offset), braces.Count);
                                var opening = brace.Opening;
                                if (brace.Commas != null || brace.HasSequenceSeparator && rawCommas != brace.PreviousCommas)
                                    brace.Kind = BraceKind.Alternatives;
                                else if (brace.HasSequenceSeparator)
                                {
                                    brace.Kind = BraceKind.LiteralSequence;
                                    if (opening.Position.Part == partIndex && !brace.HasNestedBrace
                                        && TryParseSequence(bytes[(opening.Position.Offset + 1)..offset],
                                            cancellationToken, out var parsed))
                                    {
                                        brace.Sequence = parsed;
                                        brace.Kind = BraceKind.Sequence;
                                    }
                                }
                                else if (!keepLiteralGroups && opening.BraceIndex == braces.Count)
                                {
                                    // Earlier boundaries still point to the next reached group at this index.
                                    braces.RemoveAt(braces.Count - 1);
                                    scratch.Resize(scratch.Bytes - BraceBytes);
                                }
                                break;
                        }
                    }
                }
                cursor.Advance();
            }
            if (open.Count != 0)
                CountRawCommas(bytes, bytes.Length, ref rawOffset);
        }
        return braces;

        // A sequence-shaped group containing a comma in its raw body expands
        // that body as alternatives, even when the comma is nested or protected.
        void CountRawCommas(ReadOnlySpan<byte> bytes, int end, ref int offset)
        {
            while (offset < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (bytes[offset] == (byte)'\\')
                {
                    offset += 2;
                    continue;
                }
                if (end - offset < 16)
                {
                    if (bytes[offset++] == (byte)',')
                        rawCommas++;
                    continue;
                }

                // Count commas in unescaped runs, keeping cancellation checks between bounded scans.
                var window = bytes.Slice(offset, Math.Min(end - offset, ScanBlockBytes));
                var escape = window.IndexOf((byte)'\\');
                var literalLength = escape < 0 ? window.Length : escape;
                rawCommas += window[..literalLength].Count((byte)',');
                offset += literalLength + (escape < 0 ? 0 : 2);
            }
        }
    }

    private static Word Materialize(ReadOnlySpan<Fragment> fragments, IReadOnlyList<WordPart> original,
        EvaluationMemory memory, CancellationToken cancellationToken, bool rereadWord)
    {
        if (fragments.IsEmpty)
            return new Word([]);

        var partCount = 0;
        var adjoining = -2;
        foreach (ref readonly var fragment in fragments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Adjacent source fragments become one part. Each opaque part breaks the run.
            var isSource = fragment.Opaque == null;
            if (!isSource || adjoining != fragment.QuotedPart)
                partCount++;
            adjoining = isSource ? fragment.QuotedPart : -2;
        }

        memory.Charge(MemoryCapacity.ArrayBackingBytes<WordPart>(partCount));
        var parts = new List<WordPart>(partCount);
        var rebuildFrom = -1;
        for (var index = 0; index < fragments.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (fragments[index].Opaque is { } part)
            {
                parts.Add(part);
                index++;
                continue;
            }

            // Rejoin adjacent unquoted pieces so suffixes keep their original
            // parameter, tilde, generated escape and pathname semantics.
            var source = fragments[index].Source;
            var generatedPunctuation = fragments[index].GeneratedPunctuation;
            var quotedPart = fragments[index].QuotedPart;
            long length = source.Length;
            var end = index + 1;
            while (end < fragments.Length && fragments[end].Opaque == null && fragments[end].QuotedPart == quotedPart)
            {
                cancellationToken.ThrowIfCancellationRequested();
                length += fragments[end].Source.Length;
                generatedPunctuation |= fragments[end].GeneratedPunctuation;
                end++;
            }

            if (quotedPart >= 0)
            {
                var quoted = (SourceWordPart)original[quotedPart];
                var rewritten = ReadQuotedPart(fragments[index..end], quoted, length, memory, cancellationToken);
                memory.PrepareListCapacity(parts, rewritten.Parts.Count);
                for (var partIndex = 0; partIndex < rewritten.Parts.Count; partIndex++)
                    parts.Add(rewritten.Parts[partIndex]);
                index = end;
                continue;
            }

            if (end > index + 1)
            {
                if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
                    throw new ByteMemoryBuilder.LimitExceededException();
                memory.Charge(checked(32L + length));
                var combined = new byte[(int)length];
                var destination = combined.AsSpan();
                for (; index < end; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bytes = fragments[index].Source.AsSpan();
                    bytes.CopyTo(destination);
                    destination = destination[bytes.Length..];
                }
                source = ShellSource.FromBytes(combined);
            }

            if (rereadWord)
                return Tokenizer.ReadGeneratedWord(source, new ShellScanContext
                {
                    SyntaxMemory = memory.Workspace,
                    LegacyOrigin = LegacySubstitutionOrigin.Temporary,
                    ExtendedQuotesDisabled = original[0] is SourceWordPart { ExtendedQuotesDisabled: true },
                }, reportMissingParameterBrace: true);

            if (rebuildFrom < 0 && generatedPunctuation && end < fragments.Length)
                rebuildFrom = parts.Count;
            parts.Add(new SourceWordPart(WordPartKind.Unquoted, source, memory.Workspace) { IsBraceExpanded = true });
            index = end;
        }

        if (rebuildFrom >= 0)
        {
            // A generated escape or backtick can reinterpret an adjacent lexical part.
            // Re-read only that tail. Earlier parts keep their original expansion syntax.
            var tailCount = parts.Count - rebuildFrom;
            var spelling = new ShellScanContext { SyntaxMemory = memory.Workspace }
                .CreateBoundedByteBuilder(0, ByteMemoryBuilder.MaxMemoryBuilderBytes - 1);
            if (!SyntaxRenderer.TryAppendWordSource(parts, rebuildFrom, spelling, memory.Budget,
                    cancellationToken, normalizeLegacySpelling: false))
                throw new ByteMemoryBuilder.LimitExceededException();
            var rebuilt = Tokenizer.ReadGeneratedWord(ShellSource.FromBytes(spelling.ToMemory()), memory.Workspace);
            parts.RemoveRange(rebuildFrom, tailCount);
            memory.PrepareListCapacity(parts, rebuilt.Parts.Count);
            parts.AddRange(rebuilt.Parts);
        }
        return new Word(parts);
    }

    private static Word ReadQuotedPart(ReadOnlySpan<Fragment> fragments, SourceWordPart original, long length,
        EvaluationMemory memory, CancellationToken cancellationToken)
    {
        if (length + 2 >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();
        memory.Charge(checked(34L + length));
        var bytes = new byte[(int)length + 2];
        bytes[0] = bytes[^1] = (byte)'"';
        var source = ShellSource.FromBytes(bytes);
        var context = new ShellScanContext
        {
            SyntaxMemory = memory.Workspace,
            LegacyOrigin = LegacySubstitutionOrigin.Temporary,
            ExtendedQuotesDisabled = original.ExtendedQuotesDisabled,
            // Preserve the rebuilt quote's document reads before any operand is selected.
            RetainSelectorQuoteDocuments = original.SpellingCaptures != null,
        };
        var offset = 1;
        var nextCapture = 0;
        using var captureMemory = original.SpellingCaptures == null ? null : new MemoryCapacity(memory.Budget, 0);
        List<ShellScanContext.CaptureRead>? lookahead = null;
        foreach (ref readonly var fragment in fragments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fragment.Source.AsSpan().CopyTo(bytes.AsSpan(offset));
            if (captureMemory != null && original.SpellingCaptures is { } captures
                && original.Source.TryGetViewOffset(fragment.Source, out var sourceOffset))
            {
                var start = original.SourceOffset + sourceOffset;
                var end = start + fragment.Source.Length;
                while (nextCapture < captures.Count && captures[nextCapture].Offset < end)
                {
                    var capture = captures[nextCapture++];
                    if (capture.TryGetOffsetIn(start, fragment.Source.Length, out var captureOffset)
                        && capture.Syntax is CommandSubstitutionSyntax.Parsed)
                    {
                        if (lookahead == null)
                        {
                            captureMemory.Grow(32);
                            lookahead = [];
                        }
                        captureMemory.PrepareListCapacity(lookahead, 1);
                        lookahead.Add(new ShellScanContext.CaptureRead(offset + captureOffset,
                            new ShellScanContext.CachedParse(capture.Length, capture.Syntax, default)));
                    }
                }
            }
            offset += fragment.Source.Length;
        }
        if (lookahead != null)
            context.BorrowCommandSubstitutionLookahead(source, lookahead);
        var word = Tokenizer.ReadGeneratedWord(source, context, reportMissingParameterBrace: false);
        if (word.Parts.Count != 0 && word.Parts[0].DoubleQuote == DoubleQuoteBoundary.Start)
            word.Parts[0].DoubleQuote = original.DoubleQuote;
        return word;
    }

    /// <summary>
    /// Parses a bounded sequence before preparing any of its values.
    /// </summary>
    /// <param name="source">The source bytes inside braces.</param>
    /// <param name="sequence">The parsed sequence and its length.</param>
    /// <returns>True when the content is a valid sequence expression.</returns>
    /// <param name="cancellationToken">Cancels computation and pending reads.</param>
    private static bool TryParseSequence(
        ReadOnlySpan<byte> source,
        CancellationToken cancellationToken,
        out Sequence sequence)
    {
        sequence = default;
        var first = IndexOfDoubleDot(source, 0, cancellationToken);
        if (first < 0) return false;

        var second = IndexOfDoubleDot(source, first + 2, cancellationToken);
        var startSpan = source[..first];
        var endSpan = second >= 0
            ? source.Slice(first + 2, second - first - 2)
            : source[(first + 2)..];

        long increment = 1;
        if (second >= 0 && !Integers.TryParseNumber(source[(second + 2)..], out increment))
            return false;
        var step = increment == 0 ? 1 : Int128.Abs(increment);

        if (Integers.TryParseNumber(startSpan, out var startValue)
            && Integers.TryParseNumber(endSpan, out var endValue))
        {
            var difference = (Int128)endValue - startValue;
            var distance = Int128.Abs(difference);
            // The Bash 5.2 subtraction guard leaves room for the first value and terminator.
            if (distance > long.MaxValue
                || startValue < 0 && difference > long.MaxValue - 2
                || startValue > 0 && difference < long.MinValue + 3)
                return false;

            var width = IsPadded(startSpan) || IsPadded(endSpan) ? Math.Max(startSpan.Length, endSpan.Length) : 0;
            return TryCreateSequence(startValue, endValue, distance, width, isCharacter: false, out sequence);
        }

        if (IsLetter(startSpan) && IsLetter(endSpan))
        {
            var start = startSpan[0];
            var end = endSpan[0];
            return TryCreateSequence(start, end, Math.Abs(end - start), 0, isCharacter: true, out sequence);
        }

        return false;

        bool TryCreateSequence(long start, long end, Int128 distance, int width, bool isCharacter, out Sequence range)
        {
            range = default;
            // An ascending range must be able to reverse a negative increment.
            if (start < end && increment == long.MinValue)
                return false;
            // Widen magnitude and count to cover long.MinValue and avoid an overflowing terminal step.
            var count = distance / step + 1;
            if (count > int.MaxValue - 2)
                return false;
            range = new Sequence(start, start <= end ? step : -step, (int)count, width, isCharacter);
            return true;
        }

        static bool IsPadded(ReadOnlySpan<byte> endpoint)
        {
            var digits = endpoint[0] == (byte)'-' ? endpoint[1..] : endpoint;
            return digits.Length > 1 && digits[0] == (byte)'0';
        }

        static bool IsLetter(ReadOnlySpan<byte> token) =>
            token.Length == 1 && AsciiByte.ToLowerAscii(token[0]) is >= (byte)'a' and <= (byte)'z';

        static int IndexOfDoubleDot(ReadOnlySpan<byte> span, int start, CancellationToken cancellationToken)
        {
            while (span.Length - start >= 2)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var windowLength = Math.Min(ScanBlockBytes, span.Length - start);
                var index = span.Slice(start, windowLength).IndexOf(".."u8);
                if (index >= 0)
                    return start + index;
                // The next window must still consider a pair starting at this window's last byte.
                start += windowLength - 1;
            }
            return -1;
        }
    }

    private static ShellSource[] MaterializeSequence(
        Sequence sequence, EvaluationMemory memory, MemoryCapacity scratch, CancellationToken cancellationToken)
    {
        var maximumValueBytes = sequence.IsCharacter ? 1 : Math.Max(20, sequence.Width);
        scratch.Grow(MemoryCapacity.ArrayBackingBytes<ShellSource>(sequence.Count));
        // A generated value can become a returned word's source bytes.
        memory.Charge(checked(sequence.Count * MemoryCapacity.ArrayBackingBytes<byte>(maximumValueBytes)));
        var values = new ShellSource[sequence.Count];
        for (var index = 0; index < values.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = (long)(sequence.Start + index * sequence.Step);
            values[index] = sequence.IsCharacter
                ? ShellSource.FromBytes(new byte[] { (byte)value })
                : FormatNumber(value, sequence.Width);
        }
        return values;

        static ShellSource FormatNumber(long value, int width)
        {
            // The pinned Bash 5.2 builds narrow padded output to signed int after stepping in intmax_t.
            if (width != 0)
                value = unchecked((int)value);
            Span<byte> text = stackalloc byte[20];
            if (!Utf8Formatter.TryFormat(value, text, out var written))
                throw new InvalidOperationException("A signed decimal must fit its format buffer.");

            var padding = Math.Max(0, width - written);
            var bytes = new byte[written + padding];
            var signWidth = value < 0 ? 1 : 0;
            if (signWidth != 0)
                bytes[0] = (byte)'-';
            bytes.AsSpan(signWidth, padding).Fill((byte)'0');
            text[signWidth..written].CopyTo(bytes.AsSpan(signWidth + padding));
            return ShellSource.FromBytes(bytes);
        }
    }

}
