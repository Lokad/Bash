using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

internal enum TildeExpansion { None, Leading, Assignment, Argument, AssignDefault }

/// <summary>
/// Expands source and literal parts into byte-valued words with preserved quoting.
/// </summary>
internal static partial class WordExpansion
{
    private enum SegmentReader { Word, HereDocumentOperand, TracePrefix }

    private static readonly SearchValues<byte> LiteralRunBoundaries = SearchValues.Create("$`\\"u8);
    private static readonly SearchValues<byte> AssignmentLiteralRunBoundaries = SearchValues.Create("$`\\=:"u8);

    internal static bool TryGetStandaloneQuotedAt(Word word, out bool braced)
    {
        braced = false;
        if (word.Parts is not [SourceWordPart { Kind: WordPartKind.DoubleQuoted } part])
            return false;
        var spelling = part.Source.AsSpan();
        braced = spelling.SequenceEqual("${@}"u8);
        return braced || spelling.SequenceEqual("$@"u8);
    }

    internal static bool TryGetStandaloneQuotedName(Word word, out ShellSource name, out string? preparedName) =>
        TryGetStandaloneName(word, WordPartKind.DoubleQuoted, out name, out preparedName);

    internal static bool TryGetStandaloneUnquotedName(Word word, out ShellSource name) =>
        TryGetStandaloneName(word, WordPartKind.Unquoted, out name, out _);

    private static bool TryGetStandaloneName(Word word, WordPartKind kind, out ShellSource name, out string? preparedName)
    {
        if (word.Parts is [SourceWordPart { EndsAtDecodedNul: false,
                ParameterSubscriptFailure: ParameterSubscriptFailure.None, SpellingCaptures: null } part]
            && part.Kind == kind
            && (part.ShortQuotedParameterName != null
                || part.Source.AsSpan() is [(byte)'$', .. var identifier] && VariableNames.IsValidVariableName(identifier)))
        {
            name = part.Source[1..];
            preparedName = part.ShortQuotedParameterName;
            return true;
        }

        name = default;
        preparedName = null;
        return false;
    }

    /// <summary>Resolves a quoted operand that may require array or nameref field selection.</summary>
    internal static async ValueTask<(ShellValue Value, IReadOnlyList<ExpandedWord>? Aggregate)?> ReadSelectedQuotedOperandAsync(
        Word word, ShellSource name, BindingName binding, ScopedEvaluation scope)
    {
        var cancellation = scope.Effects.CancellationToken;
        cancellation.ThrowIfCancellationRequested();
        if (scope.ExpansionWord == null)
            scope = scope with { ExpansionWord = word };
        var selection = await ReadSelectedShortParameterAsync(binding, name, scope, hereDocument: false).ConfigureAwait(false);
        if (selection is not { } reached || !scope.CanExpand)
            return null;
        var (value, aggregate) = reached;
        if (aggregate == null)
            return (value, null);

        var builder = new ExpandedWordBuilder(scope.Variables, scope.Effects.Memory, ExpansionPurpose.Normal,
            ImplicitEmptyPolicy.Preserve, cancellation);
        builder.BeginDoubleQuote();
        AppendShortParameterAggregate(aggregate, builder, allowWordSplitting: false, globQuoted: true,
            ExpansionQuoteContext.DoubleQuoted);
        builder.EndDoubleQuote();
        return (ShellValue.Empty, builder.Build());
    }

    internal static ValueTask<ShellValue> ExpandAssignmentValueAsync(Word word, ScopedEvaluation scope)
    {
        if (!scope.CanExpand)
            return ValueTask.FromResult(ShellValue.Empty);
        scope.Effects.CancellationToken.ThrowIfCancellationRequested();
        if (word.LiteralFields is { } literal)
            return ValueTask.FromResult(ExpandedWord.JoinValuesWithSpaces(literal, scope.Effects.Memory));
        if (TryGetStandaloneName(word, WordPartKind.Unquoted, out var name, out _))
        {
            if (BindingNameExpansion.TryReadPlainScalar(name, scope, out var value))
                return ValueTask.FromResult(scope.Effects.RetainOperandValue(value, out _));
        }
        else if (TryReadStandaloneAssignmentParameter(word, scope, out var projection))
            return ValueTask.FromResult(projection);

        return new(ExpandUnsplitValueAsync(word, scope, ExpansionPurpose.Assignment, TildeExpansion.Assignment));
    }

    internal static async Task<ShellValue> ExpandPromptStringAsync(ShellSource source, ScopedEvaluation scope)
    {
        scope = scope with { InTracePrefix = true };
        var builder = new ExpandedWordBuilder(scope.Variables, scope.Effects.Memory, ExpansionPurpose.Scalar,
            ImplicitEmptyPolicy.Preserve, scope.Effects.CancellationToken);
        await ExpandSegmentAsync(source, syntax: null, scope, builder, allowWordSplitting: false,
            globQuoted: true, ExpansionQuoteContext.HereDocument, new WordPosition(0, 0),
            assignment: null, originalWord: null, SegmentReader.TracePrefix, inheritAssignmentTildes: false,
            hereDocumentParameters: null).ConfigureAwait(false);
        return scope.CanExpand ? ExpandedWord.JoinValuesWithSpaces(builder.Build(), scope.Effects.Memory) : source.ToValue();
    }

    internal static Task<IReadOnlyList<ExpandedWord>> ExpandHereInputAsync(
        Word word, ScopedEvaluation scope, MemoryCapacity storage) =>
        ExpandWithoutBraceAsync(word, scope, allowWordSplitting: false, ExpansionPurpose.Assignment,
            TildeExpansion.Assignment, destination: null, storage, associativeInitializer: null);

    internal static async Task<ShellValue> ExpandCompoundValueAsync(Word word, ScopedEvaluation scope, ArrayKind kind,
        AssignmentContext context)
    {
        var indexed = kind == ArrayKind.Indexed && context != AssignmentContext.QuotedIndexedDeclaration;
        var purpose = indexed ? ExpansionPurpose.IndexedCompound : ExpansionPurpose.AssociativeCompound;
        var associative = kind == ArrayKind.Associative ? context : (AssignmentContext?)null;
        var fields = await ExpandWithoutBraceAsync(word, scope, allowWordSplitting: false, purpose,
            indexed ? TildeExpansion.Assignment : TildeExpansion.None, destination: null, scope.Effects.Memory.Workspace,
            associative).ConfigureAwait(false);
        return JoinInitializerValue(fields, scope, associative);
    }

    internal static async Task<ShellValue> ExpandAssociativeInitializerKeyAsync(ShellSource source, ScopedEvaluation scope,
        AssignmentContext context)
    {
        const ExpansionPurpose purpose = ExpansionPurpose.Scalar;
        var word = ReadSubscriptForExpansion(source, scope, GetOperandSyntax(purpose));
        var fields = await ExpandWithoutBraceAsync(word, scope, allowWordSplitting: false, purpose,
            TildeExpansion.None, destination: null, scope.Effects.Memory.Workspace, context).ConfigureAwait(false);
        return JoinInitializerValue(fields, scope, context);
    }

    private static ShellValue JoinInitializerValue(IReadOnlyList<ExpandedWord> fields, ScopedEvaluation scope,
        AssignmentContext? associative)
    {
        if (!scope.CanExpand)
            return ShellValue.Empty;

        var memory = scope.Effects.Memory;
        var cancellationToken = scope.Effects.CancellationToken;
        if (associative != AssignmentContext.Declaration)
            return ExpandedWord.JoinValuesWithSpaces(fields, memory);
        var delimiters = FieldSeparators.FromVariables(scope.Variables).CaseQuoteDelimiters;
        if ((delimiters & CaseQuoteBytes.Escape) == 0 || !ContainsQuotedEscape())
            return ExpandedWord.JoinValuesWithSpaces(fields, memory);

        // The compound value removes quote pairs across adjacent protected segments.
        var removal = (delimiters & CaseQuoteBytes.Null) != 0 ? QuoteEscapeRemoval.ControlBytes : QuoteEscapeRemoval.EscapePairs;
        using var output = new ByteMemoryBuilder(0, memory.Budget);
        var quotedStart = 0;
        for (var index = 0; index < fields.Count; index++)
        {
            if (index > 0)
                AppendUnquoted(" "u8);
            foreach (var segment in fields[index].Segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (segment.IsGlobQuoted)
                    output.Append(segment.Content.Bytes);
                else if (!segment.Content.IsEmpty)
                    AppendUnquoted(segment.Content.Bytes.Span);
            }
        }
        CompactQuotedTail();
        memory.Charge(32L + output.Capacity);
        return ShellValue.FromBytes(output.ToMemory());

        bool ContainsQuotedEscape()
        {
            foreach (var field in fields)
                foreach (var segment in field.Segments)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (segment.IsGlobQuoted && segment.Content.Bytes.Span.Contains(ShellEscapeDecoder.QuoteEscape))
                        return true;
                }
            return false;
        }

        void AppendUnquoted(ReadOnlySpan<byte> bytes)
        {
            CompactQuotedTail();
            output.Append(bytes);
            quotedStart = output.Length;
        }

        void CompactQuotedTail() => output.Truncate(quotedStart
            + ShellEscapeDecoder.RemoveQuoteEscapes(output.WrittenSpan[quotedStart..], removal, cancellationToken));
    }

    internal static Task<ShellValue> ExpandSubscriptAsync(
        ShellSource source, ScopedEvaluation scope, ExpansionPurpose purpose, bool allowLeadingTilde) =>
        ExpandSubscriptAsync(source, scope, purpose, allowLeadingTilde, GetOperandSyntax(purpose));

    private static Task<ShellValue> ExpandSubscriptAsync(
        ShellSource source, ScopedEvaluation scope, ExpansionPurpose purpose, bool allowLeadingTilde, ExpansionWordSyntax syntax) =>
        ExpandUnsplitValueAsync(ReadSubscriptForExpansion(source, scope, syntax), scope, purpose,
            allowLeadingTilde ? TildeExpansion.Leading : TildeExpansion.None);

    private static Word ReadSubscriptForExpansion(ShellSource source, ScopedEvaluation scope, ExpansionWordSyntax syntax)
    {
        var scan = CreateExpansionScanContext(scope);
        scan.RetainSelectorQuoteDocuments = scope.EchoSelectorOperands;
        return Tokenizer.ReadExpansionWord(source, syntax, ShellQuoteKind.None, scan);
    }

    private static async Task<ShellValue> ExpandUnsplitValueAsync(
        Word word, ScopedEvaluation scope, ExpansionPurpose purpose, TildeExpansion tildeExpansion)
    {
        var fields = await ExpandWithoutBraceAsync(word, scope, allowWordSplitting: false, purpose, tildeExpansion)
            .ConfigureAwait(false);
        return scope.CanExpand ? ExpandedWord.JoinValuesWithSpaces(fields, scope.Effects.Memory) : ShellValue.Empty;
    }

    /// <summary>
    /// Expands a scalar value or selects the first unsplit field for other consumers.
    /// </summary>
    /// <param name="word">The word to expand.</param>
    /// <param name="scope">The active bindings, lexical context and evaluator-owned effects.</param>
    /// <param name="purpose">Whether the consumer needs a complete scalar or an individual field.</param>
    /// <returns>The expanded content.</returns>
    public static async ValueTask<ShellValue> ExpandAsync(
        Word word,
        ScopedEvaluation scope,
        ExpansionPurpose purpose)
    {
        if (!scope.CanExpand)
            return ShellValue.Empty;

        scope.Effects.CancellationToken.ThrowIfCancellationRequested();
        var expanded = word.LiteralFields;
        if (expanded == null)
        {
            var alternatives = ExpandBraceAlternatives(word, scope);
            expanded = await (alternatives == null
                ? ExpandWordsAsync([word], scope, allowWordSplitting: false, purpose, TildeExpansion.Argument)
                : ExpandWordsAsync(alternatives, scope, allowWordSplitting: false, purpose, TildeExpansion.Leading))
                .ConfigureAwait(false);
        }
        return expanded.Count == 0 ? ShellValue.Empty : expanded[0].ToValue(scope.Effects.Memory);
    }

    /// <summary>
    /// Expands a word into one or more words, applying word splitting when needed.
    /// </summary>
    /// <param name="word">The word to expand.</param>
    /// <param name="scope">The active bindings, lexical context and evaluator-owned effects.</param>
    /// <returns>The expanded words.</returns>
    public static Task<IReadOnlyList<ExpandedWord>> ExpandToWordsAsync(
        Word word,
        ScopedEvaluation scope)
    {
        if (!scope.CanExpand)
            return Task.FromResult<IReadOnlyList<ExpandedWord>>([]);

        var alternatives = ExpandBraceAlternatives(word, scope);
        return alternatives == null
            ? ExpandWithoutBraceAsync(word, scope, allowWordSplitting: true, ExpansionPurpose.Normal, TildeExpansion.Argument)
            : ExpandBraceArgumentsAsync(alternatives, scope);
    }

    internal static IReadOnlyList<Word>? ExpandBraceAlternatives(Word word, ScopedEvaluation scope) =>
        word.LiteralFields == null && scope.Effects.BraceExpansionEnabled ? BraceExpansion.ExpandAlternatives(
            word, scope.Effects.Memory, scope.Effects.CancellationToken) : null;

    internal static ValueTask<bool> CheckWordSyntaxAsync(IReadOnlyList<Word> words, in ScopedEvaluation scope)
    {
        if (!scope.Effects.BraceExpansionEnabled)
            return ValueTask.FromResult(true);
        var echo = scope.Effects.CanEchoCaptureSource;
        var index = FindCandidate(words, 0, echo);
        return index == words.Count
            ? ValueTask.FromResult(true) : CheckCandidatesAsync(words, index, scope, echo);

        static int FindCandidate(IReadOnlyList<Word> words, int index, bool echo)
        {
            for (; index < words.Count; index++)
            {
                var word = words[index];
                if (word.HasDecodedNulCapture || word.HasBraceDelimiterCandidate || echo && word.HasCaptureDocuments)
                    break;
            }
            return index;
        }

        static async ValueTask<bool> CheckCandidatesAsync(IReadOnlyList<Word> words, int index,
            ScopedEvaluation scope, bool echo)
        {
            do
            {
                if (!await CheckWordSyntaxAsync(words[index], scope, protectSubscript: false).ConfigureAwait(false))
                    return false;
                index = FindCandidate(words, index + 1, echo);
            } while (index < words.Count);
            return true;
        }
    }

    internal static Task<bool> CheckWordSyntaxAsync(Word word, ScopedEvaluation scope) =>
        CheckWordSyntaxAsync(word, scope, protectSubscript: false);

    internal static async Task<bool> CheckWordSyntaxAsync(Word word, ScopedEvaluation scope, bool protectSubscript)
    {
        if (!scope.Effects.BraceExpansionEnabled)
            return true;
        if (word.HasCaptureDocuments && !scope.PreserveCommandSubstitutionSpelling && scope.Effects.CanEchoCaptureSource
            && HasOpeningBrace(word.Parts, scope))
            await BraceExpansion.EchoDocumentReadsAsync(word, scope).ConfigureAwait(false);
        if (word.HasDecodedNulCapture
            && await RejectDecodedNulCaptureAsync(word, scope, 0, word.Parts.Count).ConfigureAwait(false))
            return false;
        return !word.HasBraceDelimiterCandidate
            || await CheckBraceCandidateAsync(word, scope, protectSubscript).ConfigureAwait(false);

        static bool HasOpeningBrace(IReadOnlyList<WordPart> parts, ScopedEvaluation scope)
        {
            foreach (var part in parts)
                if (part is CommandSubstitutionWordPart { Substitution: CommandSubstitutionSyntax.Parsed capture }
                    ? scope.Effects.CaptureSpellingHasOpeningBrace(capture)
                    : part.GetUnexpandedValue().Bytes.Span.Contains((byte)'{'))
                    return true;
            return false;
        }
    }

    private static async Task<bool> RejectDecodedNulCaptureAsync(Word word, ScopedEvaluation scope, int firstPart, int endPart)
    {
        if (scope.PreserveCommandSubstitutionSpelling)
            return false;
        for (var index = firstPart; index < endPart; index++)
        {
            var part = word.Parts[index];
            var (capture, offset) = FindCapture(part);
            if (capture == null)
                continue;
            if (capture.Script.TruncatedAdjacentDelimiter is not '\0' and var delimiter)
            {
                await ReportWordSyntaxAsync(word, default,
                    delimiter == '}' ? WordSyntaxFailure.MissingBrace : WordSyntaxFailure.MissingArithmeticParenthesis,
                    scope, captures: null, quoteSegment: false).ConfigureAwait(false);
                return true;
            }

            // The ordinary capture reader sees the normalized capture and the rest of the enclosing word.
            var budget = scope.Effects.Memory.Budget;
            using var spelling = new ByteMemoryBuilder(0, budget);
            if (!SyntaxRenderer.TryAppendWordSource(word.Parts, index, offset, spelling, budget,
                    scope.Effects.CancellationToken))
                throw new ByteMemoryBuilder.LimitExceededException();
            var source = ShellSource.FromBytes(spelling.ToMemory());
            var start = part.IsDoubleQuoted ? 3 : 2;
            using var scratch = new MemoryCapacity(budget, 0);
            var context = new ShellScanContext
            {
                SyntaxMemory = scratch,
                LegacyOrigin = LegacySubstitutionOrigin.Script,
                RetainCaptureEofDelimiter = true
            };
            Parser.ScanCommandSubstitutionEnd(context, source, start, out _, out _, out _, out _, out _, out _, out var error);
            if (error is { Kind: ParserFailureKind.Limit } limit)
            {
                scope.Effects.SetFatalExpansionError(ExpansionFailureKind.CommandSubstitutionSyntax);
                await scope.Effects.ReportSyntaxErrorAsync(limit.Error).ConfigureAwait(false);
                return true;
            }
            if (error?.UnclosedDelimiter is { } eof)
            {
                var lines = source.AsSpan(start, Math.Max(start, eof.ReadPosition) - start).Count((byte)'\n');
                if (eof is { Delimiter: ')', AtOpeningDelimiter: false })
                    lines++;
                await scope.Effects.ReportReachedCaptureEofAsync(eof, lines, scope).ConfigureAwait(false);
                return true;
            }
        }
        return false;

        static (CommandSubstitutionSyntax.Parsed? Capture, int Offset) FindCapture(WordPart part)
        {
            if (part is CommandSubstitutionWordPart
                { Substitution: CommandSubstitutionSyntax.Parsed { HasDecodedNulWord: true } capture })
                return (capture, 0);
            if (part is SourceWordPart { SpellingCaptures: { } captures } source)
                foreach (var nested in captures)
                {
                    if (source.TryGetCaptureOffset(nested, out var offset)
                        && nested.Syntax is CommandSubstitutionSyntax.Parsed { HasDecodedNulWord: true } parsed)
                        return (parsed, offset);
                }
            return default;
        }
    }

    private static async Task<bool> CheckBraceCandidateAsync(Word word, ScopedEvaluation scope, bool protectSubscript)
    {
        var budget = scope.Effects.Memory.Budget;
        var cancellation = scope.Effects.CancellationToken;
        using var spelling = new ByteMemoryBuilder(0, budget);
        if (!SyntaxRenderer.TryAppendWordSource(word, spelling, budget, cancellation))
            throw new ByteMemoryBuilder.LimitExceededException();

        var source = ShellSource.FromBytes(spelling.ToMemory());
        using var normalized = source.AsSpan().IndexOf("\\\n"u8) >= 0 && source.AsSpan().Contains((byte)'`')
            ? new ByteMemoryBuilder(0, budget) : null;
        if (normalized != null)
        {
            // The projected bytes have their own builder. The diagnostic scan uses fresh lookahead.
            using (var spellingScratch = new MemoryCapacity(budget, 0))
                source = BraceExpansion.RemoveLegacyContinuations(source, spellingScratch, normalized, cancellation);
            if (normalized.Length != 0)
                spelling.Dispose();
        }
        int diagnosticStart;
        var closingBracket = -1;
        using (var scratch = new MemoryCapacity(budget, 0))
        {
            if (!BraceExpansion.TryFindUnclosedParenthesis(source, scratch, cancellation, out diagnosticStart))
                return true;
            if (protectSubscript && diagnosticStart == 0 && ArraySubscriptScanner.TryScan(
                    new ShellScanContext { SyntaxMemory = scratch }, source, 0, out var bracket))
                closingBracket = bracket;
        }

        if (closingBracket >= 0)
        {
            using var diagnostic = new ByteMemoryBuilder(0, budget);
            diagnostic.Append((byte)'\\').Append(source.AsSpan()[..closingBracket])
                .Append((byte)'\\').Append(source.AsSpan()[closingBracket..]);
            await ReportAsync(ShellValue.FromBytes(diagnostic.ToMemory())).ConfigureAwait(false);
        }
        else
            await ReportAsync(source[diagnosticStart..].ToValue()).ConfigureAwait(false);
        return false;

        Task ReportAsync(ShellValue value) => ReportWordSyntaxAsync(value, WordSyntaxFailure.MissingArithmeticParenthesis,
            scope, hereDocument: false);
    }

    internal static Task<IReadOnlyList<ExpandedWord>> ExpandBraceArgumentsAsync(
        IReadOnlyList<Word> alternatives, ScopedEvaluation scope) =>
        ExpandWordsAsync(alternatives, scope, allowWordSplitting: true, ExpansionPurpose.Normal, TildeExpansion.Leading);

    private static async Task<IReadOnlyList<ExpandedWord>> ExpandWordsAsync(
        IReadOnlyList<Word> words, ScopedEvaluation scope, bool allowWordSplitting, ExpansionPurpose purpose,
        TildeExpansion tildeExpansion)
    {
        var results = new List<ExpandedWord>();
        // Scalar consumers join fields per alternative before selecting their value.
        var joinFields = purpose is ExpansionPurpose.Scalar or ExpansionPurpose.Assignment or ExpansionPurpose.AssociativeCompound;

        foreach (var expansion in words)
        {
            var expanded = await ExpandWithoutBraceAsync(
                    expansion,
                    scope,
                    allowWordSplitting,
                    purpose,
                    tildeExpansion,
                    joinFields ? null : results,
                    scope.Effects.Memory.Workspace,
                    associativeInitializer: null)
                .ConfigureAwait(false);

            if (!scope.CanExpand)
                return [];

            if (joinFields)
                results.Add(ExpandedWord.JoinWithSpaces(expanded, scope.Effects.Memory));
        }

        return results;
    }

    /// <summary>
    /// Expands brace expressions into a set of words before other expansions.
    /// </summary>
    internal static IReadOnlyList<Word> ExpandBraceWords(Word word, ScopedEvaluation scope) =>
        ExpandBraceAlternatives(word, scope) ?? [word];

    /// <summary>Expands a source word without brace expansion or pathname lookup.</summary>
    public static Task<IReadOnlyList<ExpandedWord>> ExpandWithoutBraceAsync(
        Word word,
        ScopedEvaluation scope,
        bool allowWordSplitting,
        ExpansionPurpose purpose,
        TildeExpansion tildeExpansion) =>
        ExpandWithoutBraceAsync(word, scope, allowWordSplitting, purpose, tildeExpansion, destination: null,
            scope.Effects.Memory.Workspace, associativeInitializer: null);

    private static async Task<IReadOnlyList<ExpandedWord>> ExpandWithoutBraceAsync(
        Word word,
        ScopedEvaluation scope,
        bool allowWordSplitting,
        ExpansionPurpose purpose,
        TildeExpansion tildeExpansion,
        List<ExpandedWord>? destination,
        MemoryCapacity storage,
        AssignmentContext? associativeInitializer)
    {
        if (!scope.CanExpand)
            return [];
        scope.Effects.CancellationToken.ThrowIfCancellationRequested();
        if (word.LiteralFields is { } literal)
        {
            if (destination != null)
            {
                destination.AddRange(literal);
                return destination;
            }
            return literal;
        }
        if (word.Parts.Count == 0)
            return [];

        var builder = new ExpandedWordBuilder(
            scope.Variables, scope.Effects.Memory, purpose, ImplicitEmptyPolicy.Preserve, scope.Effects.CancellationToken,
            storage)
        {
            IsUnbracedQuotedAt = purpose == ExpansionPurpose.Normal && TryGetStandaloneQuotedAt(word, out var braced) && !braced,
            AssociativeInitializer = associativeInitializer,
        };
        await ExpandWordPartsAsync(word, scope, builder, allowWordSplitting, tildeExpansion)
            .ConfigureAwait(false);

        // Discard unfinished words before encoding or splitting can mask the first failure.
        if (!scope.CanExpand)
            return [];
        if (destination == null)
            return purpose == ExpansionPurpose.CasePattern ? builder.BuildCasePattern() : builder.Build();
        builder.AppendTo(destination);
        return destination;
    }

    private static Task ExpandWordPartsAsync(
        Word word,
        ScopedEvaluation scope,
        ExpandedWordBuilder builder,
        bool allowWordSplitting,
        TildeExpansion tildeExpansion) =>
        ExpandWordPartsAsync(word, scope, builder, allowWordSplitting, tildeExpansion, 0, word.Parts.Count, echoQuotes: true);

    private static async Task ExpandWordPartsAsync(
        Word word,
        ScopedEvaluation scope,
        ExpandedWordBuilder builder,
        bool allowWordSplitting,
        TildeExpansion tildeExpansion,
        int firstPart,
        int endPart,
        bool echoQuotes)
    {
        if (!scope.CanExpand)
            return;
        if (scope.ExpansionWord == null && word.Parts is not [{ Kind: WordPartKind.HereDocument }])
            scope = scope with { ExpansionWord = word };
        var checkReachedCaptures = word.HasDecodedNulCapture && !scope.Effects.BraceExpansionEnabled;
        if (word.HasDecodedNulCapture && !checkReachedCaptures
            && await RejectDecodedNulCaptureAsync(word, scope, firstPart, endPart).ConfigureAwait(false))
            return;
        if (endPart > firstPart && word.Parts[endPart - 1] is SourceWordPart { EndsAtDecodedNul: true } truncated
            && ShellSourceCursor.HasUnclosedParameter(truncated.Source, CreateExpansionScanContext(scope), skipComments: false,
                scope.Effects.CancellationToken))
        {
            await ReportParameterWordSyntaxAsync(word, truncated.Source, missingBrace: true, scope).ConfigureAwait(false);
            return;
        }
        if (word.HasIncompleteQuotedParameterSubscript)
        {
            for (var part = firstPart; part < endPart; part++)
            {
                if (word.Parts[part] is SourceWordPart { ParameterSubscriptFailure: not ParameterSubscriptFailure.None } failed)
                {
                    var failure = FindIncompleteQuotedSubscript(failed.Source, scope);
                    if (failure != ParameterSubscriptFailure.None)
                    {
                        await ReportParameterWordSyntaxAsync(failure == ParameterSubscriptFailure.Direct ? word : null,
                            failed.Source, missingBrace: true, scope).ConfigureAwait(false);
                        return;
                    }
                }
            }
        }
        var assignmentEquals = tildeExpansion == TildeExpansion.Argument ? FindAssignmentEquals(word, scope) : -1;
        var assignmentValue = tildeExpansion == TildeExpansion.Assignment;
        var assignment = assignmentValue || assignmentEquals >= 0
            ? new AssignmentTildes(word, assignmentEquals)
            : (AssignmentTildes?)null;
        // An assigning default expands its own leading tilde and leaves its suffix active.
        // Nested parameter words still inherit an assignment context.
        var assigningDefault = tildeExpansion == TildeExpansion.AssignDefault;
        var inheritAssignmentTildes = assigningDefault || assignmentValue && builder.Purpose != ExpansionPurpose.IndexedCompound;
        var position = new WordPosition(firstPart, 0);
        if (tildeExpansion != TildeExpansion.None
            && TryReadTildePrefix(word, position, scope, out var suffix, out var sign, out var ordinal))
        {
            if (!assignment.HasValue && !assigningDefault && suffix.Part < endPart
                && ((SourceWordPart)word.Parts[suffix.Part]).Source[suffix.Offset] == (byte)':')
                position = await ExpandTildeColonTailAsync(word, suffix, sign, ordinal, scope, builder, allowWordSplitting)
                    .ConfigureAwait(false) ?? position;
            else if (TryAppendTildeValue(sign, ordinal, scope, builder))
                position = suffix;
        }
        while (position.Part < endPart && scope.CanExpand)
        {
            var part = word.Parts[position.Part];
            var quoteEcho = echoQuotes && part.IsDoubleQuoted && word.HasCaptureDocuments
                && !scope.PreserveCommandSubstitutionSpelling && scope.Effects.CanEchoCaptureSource;
            if (checkReachedCaptures || quoteEcho)
            {
                var checkEnd = position.Part + 1;
                // A double-quoted segment is read before its first expansion.
                if (part.IsDoubleQuoted)
                    while (checkEnd < endPart && word.Parts[checkEnd].DoubleQuote == DoubleQuoteBoundary.Continuation)
                        checkEnd++;
                if (checkReachedCaptures
                    && await RejectDecodedNulCaptureAsync(word, scope, position.Part, checkEnd).ConfigureAwait(false))
                    return;
                if (quoteEcho)
                    await EchoCaptureDocumentsAsync(word.Parts, position.Part, checkEnd, scope).ConfigureAwait(false);
            }
            if (part is SourceWordPart { Kind: WordPartKind.Unquoted } source)
            {
                var next = await ExpandSegmentAsync(source.Source, source, scope, builder, allowWordSplitting, globQuoted: false,
                        ExpansionQuoteContext.Unquoted, position, assignment, word, SegmentReader.Word,
                        inheritAssignmentTildes, hereDocumentParameters: null)
                    .ConfigureAwait(false);
                if (next is { } selected)
                {
                    position = selected;
                    continue;
                }
            }
            else if (part.IsDoubleQuoted)
            {
                builder.BeginDoubleQuote();
                do
                {
                    await ExpandPartAsync(word.Parts[position.Part], word, scope, builder, allowWordSplitting)
                        .ConfigureAwait(false);
                    position = new WordPosition(position.Part + 1, 0);
                } while (scope.CanExpand && position.Part < endPart
                    && word.Parts[position.Part].DoubleQuote == DoubleQuoteBoundary.Continuation);
                if (scope.CanExpand)
                    builder.EndDoubleQuote();
                continue;
            }
            else
                await ExpandPartAsync(part, word, scope, builder, allowWordSplitting).ConfigureAwait(false);
            position = new WordPosition(position.Part + 1, 0);
        }
    }

    private static ParameterSubscriptFailure FindIncompleteQuotedSubscript(ShellSource source, ScopedEvaluation scope)
    {
        // The tokenizer flags the early brace. Check the complete quote segment before applying its expansions.
        var context = CreateExpansionScanContext(scope);
        var cursor = new ShellSourceCursor(source, 0, context);
        while (!cursor.IsAtEnd)
        {
            scope.Effects.CancellationToken.ThrowIfCancellationRequested();
            if (BracedParameterScanner.HasPrefix(source, cursor.Position))
            {
                var status = BracedParameterScanner.ScanExpansion(context, source, cursor.Position,
                    doubleQuoted: true, capturePayload: false, retainSelectorDocuments: false,
                    out var end, out _, out _, out var failure, out _, out _, out _);
                if (failure is ParameterSubscriptFailure.Direct or ParameterSubscriptFailure.Nested)
                    return failure;
                if (status == BracedParameterScanStatus.Found)
                {
                    cursor = new ShellSourceCursor(source, end + 1, context);
                    continue;
                }
            }
            if (cursor.SkipNestedExpansion(BracedParameterRecognition.All) is not ShellNestedExpansionScan.Complete)
                cursor.Advance();
        }
        return ParameterSubscriptFailure.None;
    }

    private static Task ReportParameterWordSyntaxAsync(Word? word, ShellSource segment, bool missingBrace,
        ScopedEvaluation scope, ShellScanContext? captures = null) =>
        ReportParameterWordSyntaxAsync(word, segment, missingBrace, scope, captures, quoteSegment: false);

    private static Task ReportParameterWordSyntaxAsync(Word? word, ShellSource segment, bool missingBrace,
        ScopedEvaluation scope, ShellScanContext? captures, bool quoteSegment) =>
        ReportWordSyntaxAsync(word, segment, ParameterSyntaxFailure(missingBrace), scope, captures, quoteSegment);

    private enum WordSyntaxFailure { BadSubstitution, MissingBrace, MissingArithmeticParenthesis, MissingArithmeticBracket, MissingBacktick }

    private static WordSyntaxFailure ParameterSyntaxFailure(bool missingBrace) =>
        missingBrace ? WordSyntaxFailure.MissingBrace : WordSyntaxFailure.BadSubstitution;

    private static async Task ReportWordSyntaxAsync(Word? word, ShellSource segment, WordSyntaxFailure failure,
        ScopedEvaluation scope, ShellScanContext? captures, bool quoteSegment)
    {
        if (word != null)
            word = scope.ExpansionWord ?? word;
        var hereDocument = failure == WordSyntaxFailure.MissingArithmeticParenthesis
            && scope.ExpansionOrigin == LegacySubstitutionOrigin.HereDocument;
        if (word == null && !quoteSegment || captures == null
            && word?.Parts is [SourceWordPart { Kind: WordPartKind.Unquoted, EndsAtDecodedNul: false }])
        {
            var spelling = word?.Parts is [SourceWordPart unquoted] ? unquoted.Source : segment;
            await ReportWordSyntaxAsync(spelling.ToValue(), failure, scope, hereDocument).ConfigureAwait(false);
            return;
        }
        using var source = new ByteMemoryBuilder(0, scope.Effects.Memory.Budget);
        if (word == null)
            source.Append((byte)'"').Append(segment.AsSpan()).Append((byte)'"');
        else if (!SyntaxRenderer.TryAppendWordSource(word, source, scope.Effects.Memory.Budget,
                scope.Effects.CancellationToken, captures))
            throw new ByteMemoryBuilder.LimitExceededException();
        await ReportWordSyntaxAsync(ShellValue.FromBytes(source.ToMemory()), failure, scope, hereDocument)
            .ConfigureAwait(false);
    }

    private static Task ReportParameterSyntaxAsync(ShellValue spelling, bool missingBrace, ScopedEvaluation scope, bool hereDocument) =>
        ReportWordSyntaxAsync(spelling, ParameterSyntaxFailure(missingBrace), scope, hereDocument);

    private static Task ReportWordSyntaxAsync(ShellValue spelling, WordSyntaxFailure failure, ScopedEvaluation scope, bool hereDocument)
    {
        var badSubstitution = ShellValue.FromText("bad substitution");
        ReadOnlySpan<ShellValue> subject = failure == WordSyntaxFailure.BadSubstitution ? [spelling] : [badSubstitution];
        ReadOnlySpan<ShellValue> message = failure switch
        {
            WordSyntaxFailure.MissingBrace => [ShellValue.FromText("no closing `}' in "), spelling],
            WordSyntaxFailure.MissingArithmeticParenthesis => [ShellValue.FromText("no closing `)' in "), spelling],
            WordSyntaxFailure.MissingArithmeticBracket => [ShellValue.FromText("no closing `]' in "), spelling],
            WordSyntaxFailure.MissingBacktick => [ShellValue.FromText("no closing \"`\" in "), spelling],
            _ => [badSubstitution]
        };
        if (!hereDocument)
            return scope.Effects.ReportParameterExpansionFailureAsync(subject, message, scope, ExpansionFailureKind.WordSyntax);
        return failure is WordSyntaxFailure.MissingArithmeticParenthesis or WordSyntaxFailure.MissingArithmeticBracket
            ? scope.Effects.ReportHereDocumentParameterFailureAsync(subject, message, scope, failure: null)
            : scope.Effects.ReportHereDocumentWordSyntaxAsync(subject, message, scope, missingBrace: failure == WordSyntaxFailure.MissingBrace);
    }

    // Lexical assignment operands still go through ordinary field processing.
    private static int FindAssignmentEquals(Word word, ScopedEvaluation scope)
    {
        if (word.Parts is not [SourceWordPart { Kind: WordPartKind.Unquoted } part, ..])
            return -1;
        var source = part.Source.AsSpan();
        if (source.IsEmpty || !VariableNames.IsNameStart((char)source[0]))
            return -1;
        var index = 1;
        while (index < source.Length && VariableNames.IsNamePart((char)source[index]))
            index++;
        if (index < source.Length && source[index] == (byte)'[')
        {
            if (!source[index..].Contains((byte)'=')
                || !ArraySubscriptScanner.TryScan(new ShellScanContext { SyntaxMemory = scope.Effects.Memory.Workspace },
                    part.Source, index, out var closing))
                return -1;
            index = closing + 1;
        }
        if (index < source.Length && source[index] == (byte)'+')
            index++;
        return index < source.Length && source[index] == (byte)'=' ? index : -1;
    }

    private readonly record struct WordPosition(int Part, int Offset);

    private readonly record struct AssignmentTildes(Word Word, int EqualsOffset);

    private static async Task ExpandPartAsync(
        WordPart part,
        Word word,
        ScopedEvaluation scope,
        ExpandedWordBuilder builder,
        bool allowWordSplitting)
    {
        if (part is BraceExpansionFailureWordPart failure)
        {
            if (failure.MissingParameterBrace)
                await ReportParameterSyntaxAsync(failure.Message, missingBrace: true, scope, hereDocument: false)
                    .ConfigureAwait(false);
            else
                await scope.Effects.ReportBraceExpansionFailureAsync(failure.Message, scope).ConfigureAwait(false);
            return;
        }
        if (part is QuotedExpansionFailureWordPart rejected)
        {
            await ReportExpansionDelimiterFailureAsync(rejected.Failure, rejected.Source, word, quoted: true, scope, captures: null)
                .ConfigureAwait(false);
            return;
        }

        switch (part.Kind)
        {
            case WordPartKind.DoubleQuoted:
                var quoted = (SourceWordPart)part;
                if (quoted.Source.IsEmpty)
                {
                    builder.MarkCurrentWordForEmission();
                    break;
                }

                await ExpandSegmentAsync(
                        quoted.Source,
                        quoted,
                        scope,
                        builder,
                        allowWordSplitting: false,
                        globQuoted: true,
                        ExpansionQuoteContext.DoubleQuoted, new WordPosition(0, 0), assignment: null,
                        originalWord: quoted.HasExpandedParameterQuoteSyntax || quoted.ExtendedQuotesDisabled ? word : null,
                        SegmentReader.Word, inheritAssignmentTildes: false, hereDocumentParameters: null)
                    .ConfigureAwait(false);
                break;
            case WordPartKind.CommandSubstitution:
                await ExpandCommandSubstitutionAsync(
                        ((CommandSubstitutionWordPart)part).Substitution,
                        scope,
                        builder,
                        allowWordSplitting,
                        globQuoted: false)
                    .ConfigureAwait(false);
                break;
            case WordPartKind.CommandSubstitutionQuoted:
                await ExpandCommandSubstitutionAsync(
                        ((CommandSubstitutionWordPart)part).Substitution,
                        scope,
                        builder,
                        allowWordSplitting: false,
                        globQuoted: true)
                    .ConfigureAwait(false);
                break;
            case WordPartKind.ProcessSubstitution:
                var path = await scope.Effects.ExpandProcessSubstitutionAsync(((ProcessSubstitutionWordPart)part).Body, scope)
                    .ConfigureAwait(false);
                if (!path.IsEmpty)
                    builder.AppendValue(path, globQuoted: true);
                break;
            case WordPartKind.HereDocument:
            {
                var document = (SourceWordPart)part;
                using var parameters = new HereDocumentParameterReads(document.Source, scope.Effects.Memory.Budget);
                await ExpandSegmentAsync(
                        document.Source,
                        document,
                        scope with { ExpansionOrigin = LegacySubstitutionOrigin.HereDocument, HereDocumentReads = parameters },
                        builder,
                        allowWordSplitting: false,
                        globQuoted: true,
                        ExpansionQuoteContext.HereDocument, new WordPosition(0, 0), assignment: null,
                        originalWord: null, SegmentReader.Word, inheritAssignmentTildes: false, parameters)
                    .ConfigureAwait(false);
                break;
            }
            case WordPartKind.SingleQuoted:
            case WordPartKind.Escaped:
                var literal = ((LiteralWordPart)part).Value;
                if (literal.IsEmpty)
                {
                    builder.MarkCurrentWordForEmission();
                }
                else
                {
                    builder.AppendValue(literal, globQuoted: true);
                }
                break;
            default:
                throw new NotSupportedException($"Unsupported word part kind '{part.Kind}'.");
        }
    }

    private static Task ReportExpansionDelimiterFailureAsync(ExpansionDelimiterFailure failure, ShellSource source, Word? word,
        bool quoted, ScopedEvaluation scope, ShellScanContext? captures) =>
        failure.Diagnostic?.UnexpectedToken != null || failure.Kind == ShellNestedExpansionKind.Command
            ? scope.Effects.ReportExpansionCaptureFailureAsync(failure, source, scope)
            : ReportWordSyntaxAsync(word, source,
                failure.Kind == ShellNestedExpansionKind.Arithmetic ? WordSyntaxFailure.MissingArithmeticParenthesis : WordSyntaxFailure.MissingBrace,
                scope, captures, quoteSegment: quoted);

    private static bool TryAppendTildeValue(byte sign, int? ordinal, ScopedEvaluation scope, ExpandedWordBuilder output)
    {
        if (!TryResolveTildePrefix(sign, ordinal, scope, out var value))
            return false;

        output.AppendValue(value, globQuoted: true);
        return true;
    }

    private static async Task<WordPosition?> ExpandTildeColonTailAsync(
        Word word, WordPosition colon, byte sign, int? ordinal, ScopedEvaluation scope,
        ExpandedWordBuilder output, bool allowWordSplitting)
    {
        // Bash inspects the spelling up to the first slash. A quote or escape
        // in that prefix rejects the tilde before its binding is read.
        var cancellation = scope.Effects.CancellationToken;
        var memory = scope.Effects.Memory;
        var end = new WordPosition(word.Parts.Count, 0);
        var suffix = end;
        var firstRenderedPart = end.Part;
        var slashInCapture = -1;
        var capturePart = -1;
        ByteMemoryBuilder? spelling = null;
        try
        {
            for (var index = colon.Part; index < end.Part; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                switch (word.Parts[index])
                {
                    case SourceWordPart { Kind: WordPartKind.Unquoted } source:
                    {
                        var begin = index == colon.Part ? colon.Offset : 0;
                        var bytes = source.Source.AsSpan()[begin..];
                        var delimiter = bytes.IndexOfAny("/\\\"'"u8);
                        if (delimiter >= 0)
                        {
                            if (bytes[delimiter] != (byte)'/')
                                return null;
                            suffix = new WordPosition(index, begin + delimiter);
                            bytes = bytes[..delimiter];
                        }
                        spelling?.Append(bytes);
                        break;
                    }
                    case CommandSubstitutionWordPart { Kind: WordPartKind.CommandSubstitution } command:
                    {
                        if (spelling == null)
                        {
                            firstRenderedPart = index;
                            spelling = new ByteMemoryBuilder(0, memory.Budget);
                        }
                        var begin = spelling.Length;
                        if (!SyntaxRenderer.TryAppendSubstitutionWord(command.Substitution, spelling,
                                memory.Budget, cancellation))
                            throw new ByteMemoryBuilder.LimitExceededException();
                        var bytes = spelling.ToMemory().Span[begin..];
                        var delimiter = bytes.IndexOfAny("/\\\"'"u8);
                        if (delimiter >= 0)
                        {
                            if (bytes[delimiter] != (byte)'/')
                                return null;
                            slashInCapture = begin + delimiter;
                            capturePart = index;
                        }
                        break;
                    }
                    default:
                        return null;
                }
                if (suffix != end || slashInCapture >= 0)
                    break;
            }

            if (!TryAppendTildeValue(sign, ordinal, scope, output))
                return null;

            var borrowedEnd = spelling == null ? suffix : new WordPosition(firstRenderedPart, 0);
            for (var index = colon.Part; index < borrowedEnd.Part || index == borrowedEnd.Part && borrowedEnd.Offset > 0; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                var source = ((SourceWordPart)word.Parts[index]).Source;
                var begin = index == colon.Part ? colon.Offset : 0;
                var limit = index == borrowedEnd.Part ? borrowedEnd.Offset : source.Length;
                output.AppendSource(source.Slice(begin, limit - begin), globQuoted: true);
            }
            if (spelling == null)
                return suffix;

            var prefixLength = slashInCapture >= 0 ? slashInCapture : spelling.Length;
            output.AppendSource(ShellSource.FromBytes(spelling.ToMemory()[..prefixLength]), globQuoted: true,
                retainCompactBacking: false);
            if (slashInCapture < 0)
                return suffix;

            // The outer word resumes inside the capture spelling. Its closing
            // delimiter and the following word parts now share this lexical context.
            if (!SyntaxRenderer.TryAppendWordSource(word.Parts, capturePart + 1, spelling,
                    memory.Budget, cancellation, normalizeLegacySpelling: true))
                throw new ByteMemoryBuilder.LimitExceededException();
            var tail = Tokenizer.ReadGeneratedWord(ShellSource.FromBytes(spelling.ToMemory()[slashInCapture..]), memory.Workspace);
            await ExpandWordPartsAsync(tail, scope with { ExpansionOrigin = LegacySubstitutionOrigin.Temporary },
                    output, allowWordSplitting, TildeExpansion.None)
                .ConfigureAwait(false);
            return end;
        }
        finally { spelling?.Dispose(); }
    }

    private static bool TryReadTildePrefix(
        Word word,
        WordPosition start,
        ScopedEvaluation scope,
        out WordPosition suffix,
        out byte sign,
        out int? ordinal)
    {
        suffix = new WordPosition(word.Parts.Count, 0);
        sign = 0;
        ordinal = null;
        // Read the whole prefix before looking up a binding. Even empty quoted
        // parts make an otherwise supported spelling ineligible.
        var startsWithTilde = false;
        for (var partIndex = start.Part; partIndex < word.Parts.Count; partIndex++)
        {
            scope.Effects.CancellationToken.ThrowIfCancellationRequested();
            if (word.Parts[partIndex] is not SourceWordPart { Kind: WordPartKind.Unquoted } source)
                return false;
            var bytes = source.Source.AsSpan();
            var begin = partIndex == start.Part ? start.Offset : 0;
            for (var offset = begin; offset < bytes.Length; offset++)
            {
                scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                var current = bytes[offset];
                if (!startsWithTilde)
                {
                    if (current != (byte)'~')
                        return false;
                    startsWithTilde = true;
                }
                else if (current is (byte)'/' or (byte)':')
                {
                    suffix = new WordPosition(partIndex, offset);
                    return true;
                }
                else if (!TryAppendTildeSelector(current, ref sign, ref ordinal))
                    return false;
            }
        }
        return startsWithTilde;
    }

    /// <summary>Expands the leading tilde of an already split search-path component.</summary>
    internal static (ReadOnlyMemory<byte> Prefix, ReadOnlyMemory<byte> Suffix) ExpandPathTilde(
        ReadOnlyMemory<byte> path, ScopedEvaluation scope)
    {
        if (path.Span is not [(byte)'~', ..])
            return (path, default);

        byte sign = 0;
        int? ordinal = null;
        var end = 1;
        for (; end < path.Length && path.Span[end] != (byte)'/'; end++)
        {
            scope.Effects.CancellationToken.ThrowIfCancellationRequested();
            if (!TryAppendTildeSelector(path.Span[end], ref sign, ref ordinal))
                return (path, default);
        }
        return TryResolveTildePrefix(sign, ordinal, scope, out var expanded)
            ? (expanded.Bytes, path[end..]) : (path, default);
    }

    private static bool TryAppendTildeSelector(byte current, ref byte sign, ref int? ordinal)
    {
        if (sign == 0 && ordinal == null && current is (byte)'+' or (byte)'-')
        {
            sign = current;
            return true;
        }
        if (current is < (byte)'0' or > (byte)'9')
            return false;

        // Arbitrary zero padding needs no buffer.
        var next = 10L * ordinal.GetValueOrDefault() + current - (byte)'0';
        if (next > int.MaxValue)
            return false;
        ordinal = (int)next;
        return true;
    }

    private static bool TryResolveTildePrefix(
        byte sign,
        int? ordinal,
        ScopedEvaluation scope,
        out ShellValue expanded)
    {
        if (ordinal is { } index)
        {
            var count = scope.Effects.DirectoryStackCount;
            if (index >= count)
            {
                expanded = ShellValue.Empty;
                return false;
            }
            var position = sign == (byte)'-' ? count - index - 1 : index;
            if (position == 0)
                return scope.Variables.TryGetExpansionValue("PWD", out expanded);

            expanded = scope.Effects.GetDirectoryStackEntry(position).Value;
            return true;
        }

        if (sign == (byte)'+')
        {
            if (scope.Variables.TryGetExpansionValue("PWD", out expanded))
                return true;

            expanded = scope.Effects.GetDirectoryStackEntry(0).Value;
            return true;
        }

        return scope.Variables.TryGetExpansionValue(sign == (byte)'-' ? "OLDPWD" : "HOME", out expanded);
    }

    private static async Task<WordPosition?> ExpandSegmentAsync(
        ShellSource content,
        SourceWordPart? syntax,
        ScopedEvaluation scope,
        ExpandedWordBuilder output,
        bool allowWordSplitting,
        bool globQuoted,
        ExpansionQuoteContext quoteContext,
        WordPosition start,
        AssignmentTildes? assignment,
        Word? originalWord,
        SegmentReader reader,
        bool inheritAssignmentTildes,
        HereDocumentParameterReads? hereDocumentParameters)
    {
        var length = content.Length;
        var inHereDocumentOperand = reader == SegmentReader.HereDocumentOperand;
        var inHereDocumentBody = quoteContext == ExpansionQuoteContext.HereDocument && reader == SegmentReader.Word;
        ShellScanContext? parameterScan = null;
        var checkArithmeticComments = false;
        var trackSourceIfs = output.Purpose == ExpansionPurpose.Normal && allowWordSplitting && !globQuoted
            && quoteContext == ExpansionQuoteContext.Unquoted;
        // Selected operands and here-document operands assign provenance to individual literal bytes.
        var literalBoundaries = inHereDocumentOperand || !globQuoted && output.OperandFields != ParameterOperandFields.Default
            ? null : assignment.HasValue ? AssignmentLiteralRunBoundaries : LiteralRunBoundaries;
        var sourceSeparators = 0;
        for (var index = start.Offset; index < length; index++)
        {
            if (!scope.CanExpand)
                return null;

            var value = content[index];
            // Substitutions can change IFS before the next literal run.
            if (trackSourceIfs && value is (byte)'$' or (byte)'`')
                sourceSeparators = 0;
            // Modern Bash removes unescaped double quotes within the selected parameter operand.
            if (inHereDocumentOperand && value == (byte)'"')
                continue;
            if (value == (byte)'\\' && syntax?.IsBraceExpanded == true)
            {
                if (++index == length)
                {
                    output.MarkCurrentWordForEmission();
                    break;
                }
                var escapedLength = Utf8Text.FirstCharacterLength(content.AsSpan()[index..]);
                output.AppendSource(content.Slice(index, escapedLength), globQuoted: true);
                index += escapedLength - 1;
                continue;
            }
            if (quoteContext == ExpansionQuoteContext.HereDocument
                && value == (byte)'\\'
                && index + 1 < length)
            {
                var escaped = content[index + 1];
                if (escaped == (byte)'\n')
                {
                    index++;
                    continue;
                }

                if (escaped is (byte)'$' or (byte)'`' or (byte)'\\'
                    || reader != SegmentReader.Word && escaped == (byte)'"'
                    || inHereDocumentOperand && escaped == (byte)'}')
                {
                    output.AppendSource(content.Slice(index + 1, 1), globQuoted);
                    index++;
                    continue;
                }
                var escapedBytes = content.AsSpan()[(index + 1)..];
                var size = Utf8Text.FirstCharacterLength(escapedBytes);
                var spelling = content.Slice(index, size + 1);
                if (inHereDocumentBody && IsHereDocumentSeparator(escapedBytes[..size]))
                    output.AppendSource(spelling, globQuoted: true);
                else
                    output.AppendHereDocumentUnprotected(spelling.ToValue());
                index += size;
                continue;
            }

            // A final backtick in the decoded trace prompt is literal.
            if (value == (byte)'`' && (reader != SegmentReader.TracePrefix || index + 1 < length)
                && quoteContext is ExpansionQuoteContext.Unquoted or ExpansionQuoteContext.HereDocument)
            {
                var legacyStatus = ScanCommandSubstitution(content, index, scope, readPromptSubstitution: false,
                    out var legacyScript, out var legacyEndIndex, out var legacyError);
                if (legacyStatus == ShellScanStatus.Complete)
                {
                    await ExpandCommandSubstitutionAsync(
                            legacyScript ?? throw new InvalidOperationException("A complete substitution requires executable syntax."),
                            scope,
                            output,
                            allowWordSplitting,
                            globQuoted)
                        .ConfigureAwait(false);
                    index = legacyEndIndex;
                    continue;
                }
                if (quoteContext == ExpansionQuoteContext.HereDocument
                    && legacyStatus is ShellScanStatus.Incomplete or ShellScanStatus.Invalid)
                {
                    if (legacyStatus == ShellScanStatus.Incomplete)
                        await ReportWordSyntaxAsync(content.Slice(index).ToValue(), WordSyntaxFailure.MissingBacktick, scope,
                            hereDocument: true).ConfigureAwait(false);
                    else
                        await scope.Effects.RejectHereDocumentSubstitutionAsync(legacyStatus, legacyError, content, scope,
                            interruptedCapture: false).ConfigureAwait(false);
                    return null;
                }
                if (syntax?.IsBraceExpanded == true && legacyStatus == ShellScanStatus.Incomplete && index + 1 < length)
                {
                    var message = BraceExpansionFailureWordPart.FormatMissingDelimiter(content.Slice(index), (byte)'`',
                        scope.Effects.Memory.Workspace);
                    await scope.Effects.ReportBraceExpansionFailureAsync(message, scope).ConfigureAwait(false);
                    return null;
                }
            }

            if (value != (byte)'$')
            {
                var literalLength = 1;
                if (literalBoundaries != null && !literalBoundaries.Contains(value))
                {
                    const int MaximumLiteralRun = 64 * 1024;
                    scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                    var scanLength = Math.Min(length - index, MaximumLiteralRun);
                    var boundary = content.AsSpan(index, scanLength).IndexOfAny(literalBoundaries);
                    literalLength = boundary < 0 ? scanLength : boundary;
                }
                var literal = content.Slice(index, literalLength);
                // In a here-document operand, punctuation handled by the word scanner
                // can participate in the enclosing body's IFS split.
                if (inHereDocumentOperand && value is (byte)':' or (byte)'=' or (byte)'~' or (byte)'\''
                    or (byte)'<' or (byte)'>' or (byte)'[')
                    output.AppendHereDocumentUnprotected(literal.ToValue());
                else
                    AppendLiteral(literal);
                // Only literal punctuation reached by this scan opens a prefix.
                // A colon inside a substitution is consumed with that substitution.
                if (assignment is { } tildes
                    && (start.Part == 0 && index == tildes.EqualsOffset
                        || value == (byte)':' && (start.Part != 0 || index > tildes.EqualsOffset))
                    && TryReadTildePrefix(tildes.Word, new WordPosition(start.Part, index + 1), scope,
                        out var suffix, out var tildeSign, out var tildeOrdinal)
                    && TryAppendTildeValue(tildeSign, tildeOrdinal, scope, output))
                {
                    if (suffix.Part != start.Part)
                        return suffix;
                    index = suffix.Offset - 1;
                }
                else
                    index += literalLength - 1;
                continue;
            }

            if (index + 1 >= length)
            {
                AppendLiteral(content.Slice(index, 1));
                continue;
            }

            var next = content[index + 1];
            if (next == (byte)'$')
            {
                output.AppendIntegerExpansion(scope.Effects.ShellIdentity, allowWordSplitting, globQuoted, quoteContext);
                index++;
                continue;
            }

            var prepared = syntax != null && syntax.TryGetArithmetic(index, out var captured)
                ? captured : (SourceWordPart.ArithmeticExpansion?)null;
            var arithmeticEnd = prepared?.End ?? -1;
            var expression = ShellSource.Empty;
            var arithmeticStatus = prepared.HasValue ? ShellScanStatus.Complete : ShellScanStatus.NotFound;
            ParserFailure? arithmeticError = null;
            var invalidQuotedBracket = prepared is { Operand: null, Bracketed: true };
            var missingReachedParenthesis = prepared is { Operand: null, Bracketed: false, Subshell: null };
            var reachedSubshell = prepared?.Subshell;
            var bracketed = prepared?.Bracketed ?? false;
            if (!prepared.HasValue && ArithmeticExpansionScanner.HasPrefix(content, index))
            {
                var context = quoteContext == ExpansionQuoteContext.HereDocument
                    ? CreateHereDocumentScanContext()
                    : new ShellScanContext
                    {
                        SyntaxMemory = scope.Effects.Memory.Workspace,
                        ExtendedQuotesDisabled = syntax is { ExtendedQuotesDisabled: true }
                    };
                arithmeticStatus = ArithmeticExpansionScanner.Scan(context, content, index, out var arithmetic);
                arithmeticEnd = arithmetic.EndIndex;
                expression = arithmetic.Expression.Source;
                bracketed = arithmetic.Bracketed;
                arithmeticError = arithmetic.Failure;
                invalidQuotedBracket = arithmeticStatus == ShellScanStatus.Complete && bracketed
                    && quoteContext == ExpansionQuoteContext.DoubleQuoted
                    && !ArithmeticExpansionScanner.TryPrepareDoubleQuotedBracketOperand(context, ref expression);
                if (arithmeticStatus == ShellScanStatus.Complete && !bracketed)
                {
                    var reached = ArithmeticExpansionScanner.ReadReachedArithmeticParentheses(context, content, index, arithmeticEnd,
                        arithmetic.ContainsCommandSubstitution, authoredSpelling: quoteContext == ExpansionQuoteContext.HereDocument);
                    arithmeticEnd = reached.End;
                    missingReachedParenthesis = reached.Missing;
                    reachedSubshell = reached.Subshell;
                }
            }
            if (arithmeticStatus == ShellScanStatus.Complete)
            {
                if (missingReachedParenthesis)
                {
                    await ReportMissingReachedParenthesisAsync().ConfigureAwait(false);
                    return null;
                }
                if (reachedSubshell != null)
                {
                    await ExpandCommandSubstitutionAsync(reachedSubshell, scope, output, allowWordSplitting, globQuoted)
                        .ConfigureAwait(false);
                    index = arithmeticEnd;
                    continue;
                }
                if (invalidQuotedBracket)
                {
                    await scope.Effects.ReportFatalExpansionAsync(ShellValue.FromText("$["),
                        ShellValue.FromText("bad substitution: no closing ']'"), ExpansionFailureKind.Arithmetic, scope)
                        .ConfigureAwait(false);
                    return null;
                }
                var arithmetic = prepared?.Operand;
                var arithmeticSource = arithmetic?.Source ?? expression;
                if (arithmetic is not { DirectOperand: not null }
                    && ArithmeticExpansionScanner.HasMissingCloserInOperandQuotes(arithmeticSource,
                        skipLegacyCaptures: bracketed, scope.Effects.Memory.Workspace))
                {
                    await ReportRejectedArithmeticOperandAsync(bracketed ? content : arithmeticSource, arithmetic, scope,
                            quoteContext == ExpansionQuoteContext.HereDocument)
                        .ConfigureAwait(false);
                    return null;
                }
                // Arithmetic and braced parameter operands start their own expansion.
                var operandScope = scope with
                {
                    PreserveCommandSubstitutionSpelling = false,
                    ExpansionWord = bracketed && quoteContext != ExpansionQuoteContext.DoubleQuoted ? null : scope.ExpansionWord
                };
                var arithmeticScan = arithmetic == null && syntax is { ExtendedQuotesDisabled: true }
                    ? CreateExpansionScanContext(operandScope, extendedQuotesDisabledAtRead: true) : null;
                var arithmeticDocumentRead = ArithmeticDocumentRead.None;
                if (!scope.PreserveCommandSubstitutionSpelling && scope.Effects.CanEchoCaptureSource)
                {
                    if (bracketed && scope.EchoSelectorOperands)
                        arithmeticDocumentRead = quoteContext == ExpansionQuoteContext.DoubleQuoted
                            ? ArithmeticDocumentRead.Operand : ArithmeticDocumentRead.Delimiters;
                    else if (!bracketed && scope.EchoSelectorOperands)
                        arithmeticDocumentRead = ArithmeticDocumentRead.SelectorParentheses;
                    else if (!bracketed && scope.ExpansionOrigin == LegacySubstitutionOrigin.HereDocument)
                        arithmeticDocumentRead = ArithmeticDocumentRead.Operand;
                }
                var trackIfs = output.Purpose == ExpansionPurpose.Normal;
                var priorIfsOverride = trackIfs ? scope.Variables.IndexedFieldSplittingOverride : null;
                var result = await ExpandArithmeticOperandAsync(arithmeticSource, arithmetic, operandScope,
                    ExpansionPurpose.ArithmeticSource, ShellValue.Empty, arithmeticScan, arithmeticDocumentRead).ConfigureAwait(false);
                if (result is { } number)
                {
                    if (trackIfs)
                    {
                        var currentIfsOverride = scope.Variables.IndexedFieldSplittingOverride;
                        output.PromotedIndexedIfsInArithmetic |= quoteContext == ExpansionQuoteContext.Unquoted
                            && priorIfsOverride?.SuppressesIndexedSplitting != true
                            && currentIfsOverride?.SuppressesIndexedSplitting == true;
                        output.RefreshedIndexedIfs |= priorIfsOverride != null && currentIfsOverride == null;
                    }
                    output.AppendIntegerExpansion(number, allowWordSplitting, globQuoted, quoteContext);
                }
                index = arithmeticEnd;
                continue;
            }

            CommandSubstitutionSyntax? script = null;
            ParserFailure? commandError = null;
            var endIndex = index;
            var commandStatus = arithmeticStatus == ShellScanStatus.NotFound && CommandSubstitutionScanner.HasPrefix(content, index)
                ? ScanCommandSubstitution(content, index, scope, reader == SegmentReader.TracePrefix,
                    out script, out endIndex, out commandError)
                : ShellScanStatus.NotFound;
            if (commandStatus == ShellScanStatus.Complete)
            {
                await ExpandCommandSubstitutionAsync(
                        script ?? throw new InvalidOperationException("A complete substitution requires executable syntax."),
                        scope,
                        output,
                        allowWordSplitting,
                        globQuoted)
                    .ConfigureAwait(false);
                index = endIndex;
                continue;
            }
            if (reader == SegmentReader.TracePrefix && commandError is { } rejected
                && TryGetPromptCaptureRead(rejected, content, index, out var payloadStart, out var readEnd))
            {
                if (payloadStart == length)
                    return null;
                if (!await scope.Effects.ReportTraceSubstitutionFailureAsync(rejected, content, payloadStart, scope).ConfigureAwait(false))
                    return null;
                // The reader returns the consumed string before its last byte.
                if (readEnd - payloadStart > 1)
                    await ExpandCommandSubstitutionAsync(new CommandSubstitutionSyntax.Recovered(
                            content.Slice(payloadStart, readEnd - payloadStart - 1)), scope, output, allowWordSplitting, globQuoted)
                        .ConfigureAwait(false);
                index = readEnd - 1;
                continue;
            }
            if (quoteContext == ExpansionQuoteContext.HereDocument
                && (commandStatus is ShellScanStatus.Incomplete or ShellScanStatus.Invalid
                    || arithmeticStatus is ShellScanStatus.Incomplete or ShellScanStatus.Invalid))
            {
                if (arithmeticError is { Kind: ParserFailureKind.HereDocumentArithmeticDelimiter, UnclosedDelimiter: { } missing })
                {
                    if (reader != SegmentReader.TracePrefix)
                        await ReportHereDocumentArithmeticDelimiterAsync(missing).ConfigureAwait(false);
                    else if (missing.Delimiter == ']')
                        output.AppendSource(content, globQuoted);
                }
                else
                    await scope.Effects.RejectHereDocumentSubstitutionAsync(
                        commandStatus == ShellScanStatus.NotFound ? arithmeticStatus : commandStatus, commandError ?? arithmeticError,
                        content, scope, interruptedCapture: commandStatus != ShellScanStatus.NotFound)
                    .ConfigureAwait(false);
                return null;
            }

            if (next == (byte)'-')
            {
                output.AppendExpansion(scope.Effects.ShellOptionFlags, allowWordSplitting, globQuoted);
                index++;
                continue;
            }
            if (next == (byte)'!')
            {
                if (scope.Effects.NounsetEnabled)
                {
                    await scope.Effects.ReportUnboundParameterAsync([content.Slice(index, 2).ToValue()], scope,
                        quoteContext == ExpansionQuoteContext.HereDocument).ConfigureAwait(false);
                    return null;
                }
                output.AppendExpansion(ShellValue.Empty, allowWordSplitting, globQuoted);
                index++;
                continue;
            }

            if (next == (byte)'?')
            {
                output.AppendIntegerExpansion(scope.Effects.LastExitCode ?? 0, allowWordSplitting, globQuoted, quoteContext);
                index++;
                continue;
            }

            if (next == (byte)'#')
            {
                output.AppendIntegerExpansion(scope.Variables.PositionalParameters.Count, allowWordSplitting, globQuoted, quoteContext);
                index++;
                continue;
            }

            if (next == (byte)'@')
            {
                var positional = scope.Variables.PositionalParameters;
                if (quoteContext == ExpansionQuoteContext.HereDocument)
                    output.AppendUnbracedHereDocumentAt(positional);
                else
                    output.AppendFields(positional, allowWordSplitting, globQuoted, quoteContext, AtFieldSource.UnbracedPositional);
                index++;
                continue;
            }

            if (next == (byte)'*')
            {
                var arguments = scope.Variables.PositionalParameters;
                if (quoteContext == ExpansionQuoteContext.HereDocument)
                    output.AppendHereDocumentFields(arguments, HereDocumentJoin.PositionalStar);
                else
                {
                    if (allowWordSplitting)
                        output.MarkAggregateFieldSplit();
                    output.AppendJoinedFields(arguments, allowWordSplitting, globQuoted, PositionalStarSplit.EvenWhenEmpty,
                        preserveQuotedEmpty: true);
                }
                index++;
                continue;
            }

            if (next is >= (byte)'0' and <= (byte)'9')
            {
                var position = next - (byte)'0';
                var arguments = scope.Variables.PositionalParameters;
                if (position == 0)
                    output.AppendExpansion(scope.Variables.ArgumentZero, allowWordSplitting, globQuoted);
                else if (position <= arguments.Count)
                    output.AppendExpansion(arguments[position - 1], allowWordSplitting, globQuoted);
                else if (scope.Effects.NounsetEnabled)
                {
                    await scope.Effects.ReportUnboundParameterAsync([content.Slice(index, 2).ToValue()], scope,
                        quoteContext == ExpansionQuoteContext.HereDocument).ConfigureAwait(false);
                    return null;
                }
                else if (quoteContext == ExpansionQuoteContext.DoubleQuoted)
                    output.AppendExpansion(ShellValue.Empty, allowWordSplitting, globQuoted);

                index++;
                continue;
            }

            if (BracedParameterScanner.HasPrefix(content, index))
            {
                if (parameterScan == null && reader == SegmentReader.Word
                    && quoteContext != ExpansionQuoteContext.HereDocument
                    && scope.ExpansionOrigin != LegacySubstitutionOrigin.HereDocument
                    && BracedParameterScanner.TryScanPlainExpansion(content, index, out var plainEnd, out var plainPayload))
                {
                    var extendedQuotesDisabled = syntax?.ExtendedQuotesDisabled
                        ?? ExpansionDisablesExtendedQuotes(scope, extendedQuotesDisabledAtRead: false);
                    var plainRead = BracedParameterRead.Plain(plainPayload, content, originalWord, extendedQuotesDisabled);
                    await ExpandBracedParameterAsync(plainRead,
                            scope with { PreserveCommandSubstitutionSpelling = false }, output, allowWordSplitting,
                            globQuoted, quoteContext, inheritAssignmentTildes)
                        .ConfigureAwait(false);
                    index = plainEnd;
                    continue;
                }

                if (parameterScan == null)
                {
                    parameterScan = quoteContext == ExpansionQuoteContext.HereDocument
                        ? CreateHereDocumentScanContext() : CreateExpansionScanContext(scope);
                    if (syntax != null)
                        parameterScan.ExtendedQuotesDisabled = syntax.ExtendedQuotesDisabled;
                    checkArithmeticComments = hereDocumentParameters?.HasPossibleArithmeticComment(content)
                        ?? ArithmeticExpansionScanner.HasPossibleExpansionComment(content.AsSpan());
                }
                if (inHereDocumentBody)
                    hereDocumentParameters?.RetireExtents();
                parameterScan.ReadArithmeticExpansionComments = checkArithmeticComments;
                var echoParameter = !scope.PreserveCommandSubstitutionSpelling && scope.Effects.CanEchoCaptureSource;
                var parameterStatus = BracedParameterScanner.ScanExpansion(parameterScan, content, index,
                    quoteContext == ExpansionQuoteContext.DoubleQuoted, capturePayload: true,
                    retainSelectorDocuments: echoParameter && reader != SegmentReader.TracePrefix,
                    out var closingIndex, out var payload, out var parameterError, out var subscriptFailure,
                    out var rejectedSelector, out var scannedSelector, out var identityFailure);
                using var selectorSpelling = scannedSelector;
                parameterScan.ReadArithmeticExpansionComments = false;
                if (parameterStatus != BracedParameterScanStatus.Found && identityFailure is { } rejectedIdentity)
                {
                    await ReportExpansionDelimiterFailureAsync(rejectedIdentity, content, originalWord,
                        quoteContext == ExpansionQuoteContext.DoubleQuoted, scope, parameterScan).ConfigureAwait(false);
                    return null;
                }
                var deferredDocumentEcho = ShellSource.Empty;
                IReadOnlyList<Range>? selectorDelimiters = null;
                if (parameterStatus == BracedParameterScanStatus.Found && echoParameter)
                {
                    if (selectorSpelling is { } selector && parameterScan.SubstitutionFailure == SubstitutionSyntaxFailure.None)
                    {
                        // The selector reads its captures before the rest of the parameter is prepared.
                        deferredDocumentEcho = content[selector.Selector.End.Value..(closingIndex + 1)];
                        selectorDelimiters = selector.Delimiters;
                    }
                    else
                        await EchoScannedCaptureDocumentsAsync(content[index..(closingIndex + 1)], parameterScan, scope)
                            .ConfigureAwait(false);
                }
                if (parameterScan.MissingReachedArithmeticParenthesis)
                {
                    await ReportMissingReachedParenthesisAsync().ConfigureAwait(false);
                    return null;
                }
                if (reader == SegmentReader.TracePrefix
                    && (parameterStatus is BracedParameterScanStatus.Unterminated or BracedParameterScanStatus.UnterminatedOperand
                        or BracedParameterScanStatus.MissingBraceAfterSelector
                        || parameterError is { Kind: ParserFailureKind.HereDocumentArithmeticDelimiter }))
                {
                    await ReportWordSyntaxAsync(content.ToValue(), WordSyntaxFailure.BadSubstitution, scope, hereDocument: true)
                        .ConfigureAwait(false);
                    return null;
                }
                if (subscriptFailure == ParameterSubscriptFailure.Nested)
                {
                    await ReportParameterWordSyntaxAsync(originalWord, content, missingBrace: true, scope).ConfigureAwait(false);
                    return null;
                }
                var closure = ParameterClosure.Closed;
                if (parameterStatus == BracedParameterScanStatus.MissingBraceAfterSelector)
                {
                    var hasOperator = closingIndex + 1 < content.Length;
                    if (subscriptFailure == ParameterSubscriptFailure.Length || quoteContext == ExpansionQuoteContext.DoubleQuoted
                        || !hasOperator && originalWord != null && start.Part + 1 != originalWord.Parts.Count)
                    {
                        await ReportParameterWordSyntaxAsync(originalWord, content, missingBrace: false, scope).ConfigureAwait(false);
                        return null;
                    }
                    closure = hasOperator ? ParameterClosure.MissingAfterOperator : ParameterClosure.Missing;
                }
                else if (parameterStatus != BracedParameterScanStatus.Found)
                {
                    if (syntax is { HasExpandedParameterQuoteSyntax: true }
                        || syntax is { ExtendedQuotesDisabled: true } && quoteContext == ExpansionQuoteContext.DoubleQuoted)
                    {
                        await ReportParameterWordSyntaxAsync(originalWord, content, missingBrace: true, scope, captures: null,
                            quoteSegment: quoteContext == ExpansionQuoteContext.DoubleQuoted).ConfigureAwait(false);
                        return null;
                    }
                    if (quoteContext == ExpansionQuoteContext.HereDocument)
                    {
                        if (reader == SegmentReader.TracePrefix
                            && parameterError is { Kind: ParserFailureKind.SubstitutionGrammar, UnexpectedToken: { } token })
                        {
                            if (await scope.Effects.ReportTraceSubstitutionFailureAsync(parameterError, content, token.CapturePayloadStart, scope)
                                .ConfigureAwait(false))
                                await ReportWordSyntaxAsync(content.ToValue(), WordSyntaxFailure.BadSubstitution, scope, hereDocument: true)
                                    .ConfigureAwait(false);
                        }
                        else if (parameterError is { Kind: ParserFailureKind.HereDocumentArithmeticDelimiter, UnclosedDelimiter: { } missing })
                            await ReportHereDocumentArithmeticDelimiterAsync(missing).ConfigureAwait(false);
                        else if (parameterStatus is BracedParameterScanStatus.Unterminated or BracedParameterScanStatus.UnterminatedOperand)
                            await ReportParameterSyntaxAsync(content.ToValue(),
                                parameterStatus == BracedParameterScanStatus.UnterminatedOperand, scope, hereDocument: true).ConfigureAwait(false);
                        else
                            await scope.Effects.RejectHereDocumentSubstitutionAsync(
                                parameterStatus == BracedParameterScanStatus.UnterminatedCommandSubstitution
                                    ? ShellScanStatus.Incomplete : ShellScanStatus.Invalid,
                                parameterError, content, scope, interruptedCapture: true).ConfigureAwait(false);
                        return null;
                    }
                    if (output.Purpose is ExpansionPurpose.Arithmetic or ExpansionPurpose.ArithmeticSource)
                    {
                        await scope.Effects.ReportFatalExpansionAsync(
                            [ShellValue.FromText("bad substitution")],
                            [ShellValue.FromText("no closing `}' in "), ShellValue.FromBytes(content.Bytes)],
                            ExpansionFailureKind.Parameter, scope)
                            .ConfigureAwait(false);
                        return null;
                    }
                    AppendLiteral(content.Slice(index, 1));
                    continue;
                }

                if (parameterScan.SubstitutionFailure != SubstitutionSyntaxFailure.None && !scope.PreserveCommandSubstitutionSpelling)
                {
                    var reportParameterDiagnostic = scope.SelectorParameterDiagnostics
                        ?? output.Purpose is ExpansionPurpose.Assignment or ExpansionPurpose.CompoundPrefix;
                    if (!reportParameterDiagnostic && rejectedSelector.NeedsParameterDiagnostic)
                        rejectedSelector = default;
                    await scope.Effects.ReportCommandSubstitutionSyntaxAsync(parameterScan.SubstitutionFailure, null, scope, globQuoted,
                        rejectedSelector)
                        .ConfigureAwait(false);
                    return null;
                }

                var read = new BracedParameterRead(payload, content, originalWord, parameterScan,
                    parameterScan.ExtendedQuotesDisabled, closure, deferredDocumentEcho, selectorDelimiters);
                await ExpandBracedParameterAsync(
                        read,
                        scope with { PreserveCommandSubstitutionSpelling = false },
                        output,
                        allowWordSplitting,
                        globQuoted,
                        quoteContext,
                        inheritAssignmentTildes)
                    .ConfigureAwait(false);
                index = closingIndex;
                continue;
            }

            if (VariableNames.IsNameStart((char)next))
            {
                var nameStart = index + 1;
                var nameEnd = nameStart + 1;
                while (nameEnd < length && VariableNames.IsNamePart((char)content[nameEnd]))
                {
                    nameEnd++;
                }

                var name = content.Slice(nameStart, nameEnd - nameStart);
                var selection = await ReadShortParameterAsync(name, scope,
                    quoteContext == ExpansionQuoteContext.HereDocument).ConfigureAwait(false);
                if (selection is not { } reached)
                    return null;
                var (selectedValue, aggregate) = reached;
                if (aggregate == null)
                    output.AppendExpansion(selectedValue, allowWordSplitting, globQuoted);
                else
                    AppendShortParameterAggregate(aggregate, output, allowWordSplitting, globQuoted, quoteContext);
                index = nameEnd - 1;
                continue;
            }

            AppendLiteral(content.Slice(index, 1));
        }
        return null;

        ShellScanContext CreateHereDocumentScanContext() => new()
        {
            SyntaxMemory = scope.Effects.Memory.Workspace,
            HereDocumentParameters = hereDocumentParameters,
            AuthoredHereDocument = hereDocumentParameters?.Source ?? default,
            LegacyOrigin = LegacySubstitutionOrigin.HereDocument,
            ExtendedQuotesDisabled = ExpansionDisablesExtendedQuotes(scope, extendedQuotesDisabledAtRead: false),
            ReadHereDocumentArithmeticDelimiters = true
        };

        Task ReportHereDocumentArithmeticDelimiterAsync(UnclosedDelimiter missing) => ReportWordSyntaxAsync(content.ToValue(),
            missing.Delimiter == ']' ? WordSyntaxFailure.MissingArithmeticBracket : WordSyntaxFailure.MissingArithmeticParenthesis,
            scope, hereDocument: true);

        Task ReportMissingReachedParenthesisAsync() => ReportWordSyntaxAsync(
            quoteContext == ExpansionQuoteContext.HereDocument ? null : scope.ExpansionWord,
            content, WordSyntaxFailure.MissingArithmeticParenthesis, scope, captures: null,
            quoteSegment: quoteContext == ExpansionQuoteContext.DoubleQuoted);

        static async Task ReportRejectedArithmeticOperandAsync(ShellSource spelling, ArithmeticSource? arithmetic,
            ScopedEvaluation scope, bool hereDocument)
        {
            if (arithmetic is not { Captures: { } retained } || !spelling.TryGetViewOffset(arithmetic.Source, out var offset))
            {
                await ReportWordSyntaxAsync(spelling.ToValue(), WordSyntaxFailure.MissingArithmeticParenthesis, scope, hereDocument)
                    .ConfigureAwait(false);
                return;
            }

            var captures = new ShellScanContext();
            captures.BorrowCommandSubstitutionLookahead(arithmetic.Source, retained);
            var budget = scope.Effects.Memory.Budget;
            using var rendered = new ByteMemoryBuilder(0, budget);
            // Legacy bracket syntax reports the enclosing segment as well as the operand.
            if (!rendered.TryAppend(spelling.AsSpan(0, offset))
                || !SyntaxRenderer.TryAppendSourceWithCaptures(arithmetic.Source, captures, rendered, budget,
                    scope.Effects.CancellationToken)
                || !rendered.TryAppend(spelling.AsSpan()[(offset + arithmetic.Source.Length)..]))
                throw new ByteMemoryBuilder.LimitExceededException();
            await ReportWordSyntaxAsync(ShellValue.FromBytes(rendered.ToMemory()), WordSyntaxFailure.MissingArithmeticParenthesis,
                scope, hereDocument).ConfigureAwait(false);
        }

        void AppendLiteral(ShellSource literal)
        {
            // A batched append copies into the result, just like the earlier byte-wise appends.
            var retainCompactBacking = literal.Length == 1;
            if (inHereDocumentBody)
                output.AppendHereDocumentLiteral(literal, retainCompactBacking);
            else if (trackSourceIfs)
                output.AppendUnquotedSource(literal, ref sourceSeparators, retainCompactBacking);
            else
                output.AppendSource(literal, globQuoted, retainCompactBacking);
        }

        bool IsHereDocumentSeparator(ReadOnlySpan<byte> bytes)
        {
            var separators = FieldSeparators.FromVariables(scope.Variables);
            var memory = scope.Effects.Memory;
            var cancellation = scope.Effects.CancellationToken;
            return Rune.DecodeFromUtf8(bytes, out var character, out _) == OperationStatus.Done
                ? separators.PrepareCharacters(scope.Variables, memory, cancellation).Contains(character)
                : separators.PrepareBytes(scope.Variables, memory, cancellation).Contains(bytes[0]);
        }

        static bool TryGetPromptCaptureRead(ParserFailure error, ShellSource source, int start, out int payloadStart, out int readEnd)
        {
            if (error is { Kind: ParserFailureKind.SubstitutionGrammar, UnexpectedToken: { } token }
                && source.AsSpan().Overlaps(token.Line.AsSpan(), out var lineStart))
            {
                payloadStart = token.CapturePayloadStart;
                readEnd = lineStart + token.Line.Length;
                return readEnd >= payloadStart;
            }
            if (error.UnclosedDelimiter is { Delimiter: ')', AtOpeningDelimiter: false }
                or { Delimiter: '"' or '\'' or '`', AtOpeningDelimiter: true }
                && ShellSourceCursor.TryMatchLogicalText(source.AsSpan(), start, "$(", out payloadStart))
            {
                readEnd = payloadStart + source.AsSpan()[payloadStart..].TrimEnd((byte)'\n').Length;
                return true;
            }
            payloadStart = readEnd = 0;
            return false;
        }
    }

    /// <summary>Reads an unbraced named parameter and preserves selected array fields.</summary>
    private static ValueTask<(ShellValue Value, ResolvedVariableReference.AggregateNameref? Aggregate)?> ReadShortParameterAsync(
        ShellSource name, in ScopedEvaluation scope, bool hereDocument)
    {
        var binding = (BindingName)name.ToUtf8String();
        return scope.CanExpand && scope.Variables.TryReadPlainScalar(binding, out var value)
            ? new((value, null))
            : ReadSelectedShortParameterAsync(binding, name, scope, hereDocument);
    }

    private static async ValueTask<(ShellValue Value, ResolvedVariableReference.AggregateNameref? Aggregate)?> ReadSelectedShortParameterAsync(
        BindingName binding, ShellSource name, ScopedEvaluation scope, bool hereDocument)
    {
        var target = await ResolveReferenceAsync(VariableReference.ForName(binding), ReferenceUse.ShortRead,
            scope, ExpansionPurpose.ArithmeticSource).ConfigureAwait(false);
        if (target is ResolvedVariableReference.AggregateNameref aggregate)
            return (ShellValue.Empty, aggregate);

        var value = ShellValue.Empty;
        var isSet = target != null && target.TryRead(scope.Variables, out value);
        if (!isSet && scope.CanExpand && scope.Effects.NounsetEnabled)
        {
            await scope.Effects.ReportUnboundParameterAsync([name.ToValue()], scope, hereDocument).ConfigureAwait(false);
            return null;
        }
        return (value, null);
    }

    private static void AppendShortParameterAggregate(ResolvedVariableReference.AggregateNameref aggregate,
        ExpandedWordBuilder output, bool allowWordSplitting, bool globQuoted, ExpansionQuoteContext quoteContext)
    {
        var fields = ReadAggregateNamerefFields(aggregate);
        AppendParameterFields(fields.Kind, fields.SelectedFields, output, allowWordSplitting, globQuoted,
            quoteContext, PositionalStarSplit.Default, AtFieldSource.Array, preserveQuotedEmpty: true);
    }

    private static Task<long?> ExpandArithmeticOperandAsync(
        ShellSource expression, ScopedEvaluation scope, ExpansionPurpose purpose, ShellValue command,
        ShellScanContext? scanContext) =>
        ExpandArithmeticOperandAsync(expression, null, scope, purpose, command, scanContext, ArithmeticDocumentRead.None);

    private static async Task<long?> ExpandArithmeticOperandAsync(
        ShellSource expression, ArithmeticSource? syntax, ScopedEvaluation scope, ExpansionPurpose purpose,
        ShellValue command, ShellScanContext? scanContext, ArithmeticDocumentRead documentRead)
    {
        var preparation = scope with { InTraceOperand = scope.InTracePrefix };
        var operand = await PrepareArithmeticAsync(expression, syntax, preparation, purpose, scanContext, documentRead)
            .ConfigureAwait(false);
        return operand == null ? null : await EvaluateArithmeticAsync(operand, scope, ArithmeticFailureMode.Expansion, command)
            .ConfigureAwait(false);
    }

    private static async Task ExpandCommandSubstitutionAsync(
        CommandSubstitutionSyntax script,
        ScopedEvaluation scope,
        ExpandedWordBuilder output,
        bool allowWordSplitting,
        bool globQuoted)
    {
        if (scope.PreserveCommandSubstitutionSpelling)
        {
            using var spelling = new ByteMemoryBuilder(0, scope.Effects.Memory.Budget);
            if (!SyntaxRenderer.TryAppendSubstitutionSource(script, spelling, scope.Effects.Memory.Budget,
                    scope.Effects.CancellationToken))
                throw new ByteMemoryBuilder.LimitExceededException();
            output.AppendExpansion(ShellValue.FromBytes(spelling.ToMemory()), allowWordSplitting, globQuoted);
            return;
        }

        if (script is CommandSubstitutionSyntax.Parsed { Script.HasHereDocuments: true } && scope.Effects.CanEchoCaptureSource)
            await scope.Effects.EchoCaptureDocumentsAsync(script).ConfigureAwait(false);

        if (script is CommandSubstitutionSyntax.Parsed { Failure: not SubstitutionSyntaxFailure.None } parsed)
        {
            await scope.Effects.ReportCommandSubstitutionSyntaxAsync(parsed.Failure, parsed, scope, globQuoted, default).ConfigureAwait(false);
            return;
        }

        if (script is CommandSubstitutionSyntax.AdjacentSubshell { MissingReachedParenthesis: true })
        {
            await ReportWordSyntaxAsync(scope.ExpansionWord, script.Source, WordSyntaxFailure.MissingArithmeticParenthesis,
                scope, captures: null, quoteSegment: globQuoted).ConfigureAwait(false);
            return;
        }

        if (script is CommandSubstitutionSyntax.Deferred { ReadWarnings: { } warnings })
        {
            await scope.Effects.ReportHereDocumentCaptureWarningsAsync(warnings, scope).ConfigureAwait(false);
            var coordinates = scope.Context.Coordinates with { Line = Evaluation.HereDocumentExpansionLine(scope) };
            scope = scope with { Context = scope.Context.WithCoordinates(coordinates) };
        }

        var result = await scope.Effects.ExecuteCommandSubstitutionAsync(script, scope).ConfigureAwait(false);
        output.AppendExpansion(result, allowWordSplitting, globQuoted);
    }

    private static ShellScanStatus ScanCommandSubstitution(
        ShellSource content,
        int startIndex,
        ScopedEvaluation scope,
        bool readPromptSubstitution,
        out CommandSubstitutionSyntax? script,
        out int endIndex,
        out ParserFailure? error)
    {
        var context = new ShellScanContext
        {
            SyntaxMemory = scope.Effects.Memory.Workspace,
            AuthoredHereDocument = scope.HereDocumentReads?.Source ?? default,
            LegacyOrigin = scope.ExpansionOrigin,
            ExtendedQuotesDisabled = ExpansionDisablesExtendedQuotes(scope, extendedQuotesDisabledAtRead: false),
            ReadPromptSubstitution = readPromptSubstitution,
            RetainCaptureEofDelimiter = readPromptSubstitution
        };
        return CommandSubstitutionScanner.ScanParsed(context, content, startIndex, doubleQuoted: false, out endIndex, out script, out error);
    }

    // A nested capture can reread preserved spelling when the reached setting enables extquote.
    private static bool ExpansionDisablesExtendedQuotes(ScopedEvaluation scope, bool extendedQuotesDisabledAtRead) =>
        (extendedQuotesDisabledAtRead || scope.ExpansionOrigin == LegacySubstitutionOrigin.HereDocument)
        && scope.Effects.ExtendedQuotesDisabled;

    internal static async Task<ExpandedWord> ExpandExpressionAsync(
        ShellSource expression,
        ScopedEvaluation scope,
        ExpansionPurpose purpose,
        bool allowWordSplitting)
    {
        if (expression.Length == 0)
            return new ExpandedWord([]);

        var words = await ExpandWithoutBraceAsync(
                Tokenizer.ReadExpansionWord(expression, GetOperandSyntax(purpose), ShellQuoteKind.None, scope.Effects.Memory.Workspace),
                scope, allowWordSplitting, purpose, purpose is ExpansionPurpose.Arithmetic or ExpansionPurpose.ArithmeticSource
                    ? TildeExpansion.None : TildeExpansion.Leading)
            .ConfigureAwait(false);
        if (words.Count == 0 || !scope.CanExpand)
            return new ExpandedWord([]);
        return ExpandedWord.JoinWithSpaces(words, scope.Effects.Memory);
    }

    /// <summary>Expands a selected operand once, retaining field provenance for its consumer.</summary>
    private static async Task<ExpandedWordBuilder?> ExpandOperatorWordAsync(
        ShellSource expression,
        ShellScanContext scanContext,
        ScopedEvaluation scope,
        ExpansionQuoteContext quoteContext,
        ExpansionPurpose purpose,
        ImplicitEmptyPolicy implicitEmptyPolicy,
        TildeExpansion tildeExpansion,
        ExpandedWordBuilder? enclosingWord)
    {
        if (expression.Length == 0)
            return null;

        var hereDocument = quoteContext == ExpansionQuoteContext.HereDocument;
        var inheritedQuotes = quoteContext != ExpansionQuoteContext.Unquoted;
        if ((inheritedQuotes || scope.EchoSelectorOperands && purpose is ExpansionPurpose.Arithmetic or ExpansionPurpose.ArithmeticSource)
            && (!hereDocument || scope.ExpansionOrigin != LegacySubstitutionOrigin.HereDocument)
            && !scope.PreserveCommandSubstitutionSpelling && scope.Effects.CanEchoCaptureSource)
            await EchoScannedCaptureDocumentsAsync(expression, scanContext, scope).ConfigureAwait(false);
        var word = hereDocument ? null
            : Tokenizer.ReadExpansionWord(expression, GetOperandSyntax(purpose),
                quoteContext == ExpansionQuoteContext.Unquoted ? ShellQuoteKind.None : ShellQuoteKind.Double, scanContext);
        var assigningHereDocument = hereDocument && enclosingWord != null;
        var builder = new ExpandedWordBuilder(
            scope.Variables, scope.Effects.Memory, purpose, implicitEmptyPolicy, scope.Effects.CancellationToken)
        {
            AssigningHereDocumentOperand = assigningHereDocument,
            IsParameterOperand = enclosingWord != null,
            AssociativeInitializer = purpose is ExpansionPurpose.AssociativeCompound or ExpansionPurpose.Scalar
                ? enclosingWord?.AssociativeInitializer : null,
            CaseOperand = purpose != ExpansionPurpose.CasePattern ? CasePatternOperand.None
                : enclosingWord?.PreservesCasePatternQuotedNulls == true ? CasePatternOperand.PreserveQuotedNulls
                : CasePatternOperand.SelectFields,
            InheritsDoubleQuotes = quoteContext == ExpansionQuoteContext.DoubleQuoted,
            OperandFields = purpose == ExpansionPurpose.Normal && quoteContext == ExpansionQuoteContext.Unquoted
                ? FieldSeparators.FromVariables(scope.Variables).IsEmpty
                    ? ParameterOperandFields.UnquotedWithEmptyIfs : ParameterOperandFields.Unquoted
                : ParameterOperandFields.Default,
        };
        if (word == null)
        {
            await ExpandHereDocumentOperandAsync(expression, scanContext, scope, builder).ConfigureAwait(false);
        }
        else
        {
            if (purpose is ExpansionPurpose.Arithmetic or ExpansionPurpose.ArithmeticSource)
                tildeExpansion = TildeExpansion.None;
            await ExpandWordPartsAsync(word, scope, builder, allowWordSplitting: false, tildeExpansion,
                0, word.Parts.Count, echoQuotes: !inheritedQuotes).ConfigureAwait(false);
        }
        if (!scope.CanExpand)
            return null;
        if (assigningHereDocument)
            enclosingWord?.IncludeOperand(builder);
        return builder;
    }

    private static async Task ExpandHereDocumentOperandAsync(ShellSource expression, ShellScanContext scanContext,
        ScopedEvaluation scope, ExpandedWordBuilder builder)
    {
        if (scope.ExpansionOrigin == LegacySubstitutionOrigin.HereDocument)
        {
            if (!scope.PreserveCommandSubstitutionSpelling && scope.Effects.CanEchoCaptureSource)
                await EchoScannedCaptureDocumentsAsync(expression, scanContext, scope).ConfigureAwait(false);
            if ((scanContext.HereDocumentParameters?.ContainsDoubleQuote(expression) ?? expression.AsSpan().Contains((byte)'"'))
                && expression.AsSpan().ContainsAny("$\\"u8))
                expression = RemoveQuotes(expression, scanContext, scope);
        }
        await ExpandSegmentAsync(expression, syntax: null, scope with { InTraceOperand = scope.InTracePrefix }, builder,
            allowWordSplitting: false, globQuoted: true, ExpansionQuoteContext.HereDocument, new WordPosition(0, 0),
            assignment: null, originalWord: null, SegmentReader.HereDocumentOperand, inheritAssignmentTildes: false,
            scanContext.HereDocumentParameters)
            .ConfigureAwait(false);

        static ShellSource RemoveQuotes(ShellSource source, ShellScanContext scanned, ScopedEvaluation scope)
        {
            ByteMemoryBuilder? projected = null;
            ShellScanContext? lookahead = null;
            var quoted = false;
            var inBackticks = false;
            var written = 0;
            var bytes = source.AsSpan();
            for (var index = 0; index < bytes.Length; index++)
            {
                scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                var current = bytes[index];
                if (current == (byte)'\\' && index + 1 < bytes.Length)
                {
                    if (quoted && !"$`\\\"\n"u8.Contains(bytes[index + 1]))
                        RemoveByte(index);
                    index += Utf8Text.FirstCharacterLength(bytes[(index + 1)..]);
                }
                else if (current == (byte)'`')
                    inBackticks = !inBackticks;
                else if (!inBackticks && current == (byte)'"')
                {
                    quoted = !quoted;
                    RemoveByte(index);
                }
                else if (!inBackticks && current == (byte)'$'
                    && (ShellSourceCursor.TryMatchLogicalText(bytes, index, "$(", out _)
                        || ShellSourceCursor.TryMatchLogicalText(bytes, index, "${", out _)))
                {
                    // Keep the authored grammar and quotes inside a nested expansion.
                    if (scanned.TryGetCommandSubstitution(source, index, out var capture))
                        index += capture.Length - 1;
                    else
                    {
                        lookahead ??= CreateExpansionScanContext(scope);
                        var cursor = new ShellSourceCursor(source, index, lookahead);
                        if (cursor.SkipNestedExpansion(BracedParameterRecognition.All) is ShellNestedExpansionScan.Complete)
                            index = cursor.Position - 1;
                    }
                }
            }
            if (projected == null)
                return source;
            projected.Append(bytes[written..]);
            return ShellSource.FromBytes(projected.ToMemory());

            void RemoveByte(int index)
            {
                projected ??= new ByteMemoryBuilder(0, scope.Effects.Memory.Workspace);
                projected.Append(source.AsSpan(written, index - written));
                written = index + 1;
            }
        }
    }

    private static ExpansionWordSyntax GetOperandSyntax(ExpansionPurpose purpose) => purpose switch
    {
        ExpansionPurpose.Arithmetic => ExpansionWordSyntax.Arithmetic,
        ExpansionPurpose.ArithmeticSource => ExpansionWordSyntax.ArithmeticSource,
        _ => ExpansionWordSyntax.Parameter,
    };

    private static ShellScanContext CreateExpansionScanContext(ScopedEvaluation scope) =>
        CreateExpansionScanContext(scope, extendedQuotesDisabledAtRead: false);

    private static ShellScanContext CreateExpansionScanContext(ScopedEvaluation scope, bool extendedQuotesDisabledAtRead) =>
        new()
        {
            SyntaxMemory = scope.Effects.Memory.Workspace,
            AuthoredHereDocument = scope.HereDocumentReads?.Source ?? default,
            LegacyOrigin = scope.ExpansionOrigin,
            ExtendedQuotesDisabled = ExpansionDisablesExtendedQuotes(scope, extendedQuotesDisabledAtRead)
        };

    private static ShellValue? TrySetWritableVariable(
        BindingName name,
        VariableBinding? binding,
        ShellValue value,
        ScopedEvaluation scope, bool exportArray)
    {
        if (binding is { } reached
            && Variables.GetNamerefAssignmentFailure(name, reached, value, scope.Effects.Memory) != NamerefAssignmentFailure.None)
            return null;

        return scope.SetExpansionValueIgnoringReadonly(name, value, exportArray);
    }
}
