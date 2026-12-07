using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>Scans arithmetic expansions and commands with shared nesting rules and distinct closing delimiters.</summary>
internal static class ArithmeticExpansionScanner
{
    /// <summary>Gets whether a position begins parenthesized or bracketed arithmetic.</summary>
    public static bool HasPrefix(ShellSource text, int startIndex) =>
        ReadExpansionOpener(text, startIndex).IsArithmetic;

    /// <summary>Physical ends of the arithmetic opener and its command-substitution prefix, if present.</summary>
    internal readonly record struct Opener(int End, int? CommandEnd)
    {
        internal bool Bracketed => CommandEnd == null;
        internal bool IsArithmetic => End > CommandEnd.GetValueOrDefault();
    }

    /// <summary>Classifies arithmetic and retains a matched command opener even when there is no second parenthesis.</summary>
    internal static Opener ReadExpansionOpener(ShellSource text, int start)
    {
        if (start < 0)
            return default;
        var span = text.AsSpan();
        if (ShellSourceCursor.TryMatchLogicalText(span, start, "$[", out var end))
            return new Opener(end, CommandEnd: null);
        if (!ShellSourceCursor.TryMatchLogicalText(span, start, "$(", out var commandEnd))
            return default;
        return ShellSourceCursor.TryMatchLogicalText(span, commandEnd, "(", out end)
            ? new Opener(end, commandEnd) : new Opener(commandEnd, commandEnd);
    }

    /// <summary>Scans a complete arithmetic expansion and returns its inclusive final delimiter.</summary>
    public static bool TryScan(
        ShellSource text,
        int startIndex,
        out int endIndex,
        out ShellSource expression) =>
        Scan(text, startIndex, out endIndex, out expression, out _) == ShellScanStatus.Complete;

    /// <summary>
    /// Scans a complete arithmetic expansion and reports command substitution at any nested depth.
    /// </summary>
    public static bool TryScan(
        ShellSource text,
        int startIndex,
        out int endIndex,
        out ShellSource expression,
        out bool containsCommandSubstitution) =>
        Scan(text, startIndex, out endIndex, out expression, out containsCommandSubstitution)
            == ShellScanStatus.Complete;

    /// <summary>Scans an arithmetic expansion and reports a structured completion status.</summary>
    public static ShellScanStatus Scan(
        ShellSource text,
        int startIndex,
        out int endIndex,
        out ShellSource expression,
        out bool containsCommandSubstitution)
    {
        var status = Scan(new ShellScanContext(), text, startIndex, out var result);
        endIndex = result.EndIndex;
        expression = result.Expression.Source;
        containsCommandSubstitution = result.ContainsCommandSubstitution;
        return status;
    }

    internal struct ScanResult
    {
        public int EndIndex;
        public SourceSpelling Expression;
        public bool ContainsCommandSubstitution;
        public SubscriptDocumentReads DocumentReads;
        public bool Bracketed;
        public ArithmeticForSeparators ForSeparators;
        public int RenderedLineAdjustment;
        public ParserFailure? Failure;
    }

    internal static ShellScanStatus Scan(ShellScanContext context, ShellSource text, int startIndex, out ScanResult result,
        bool trackRenderedLines = false, bool trackIncompleteDelimiter = false, Opener? opener = null) =>
        ScanCore(context, text, startIndex, out result, captureExpression: true, form: ArithmeticForm.Expansion,
            trackRenderedLines, trackIncompleteDelimiter, opener);

    internal static ShellScanStatus ScanShape(ShellScanContext context, ShellSource text, int startIndex, out ScanResult result,
        bool trackIncompleteDelimiter = true, Opener? opener = null) =>
        ScanCore(context, text, startIndex, out result, captureExpression: false, form: ArithmeticForm.Expansion,
            trackRenderedLines: false, trackIncompleteDelimiter, opener);

    internal static ShellScanStatus ScanShape(ShellScanContext context, ShellSource text, int startIndex, out ScanResult result,
        bool trackRenderedLines, ref SubscriptDelimiterSpans selector, Opener opener) =>
        ScanCore(context, text, startIndex, out result, captureExpression: false, form: ArithmeticForm.Expansion,
            trackRenderedLines, trackIncompleteDelimiter: true, ref selector, opener);

    /// <summary>
    /// Scans a command with adjacent closers, sharing the tokenizer's nesting budget.
    /// NotFound leaves nested-subshell prefixes to the shell grammar and returns the
    /// first closer when the fallback consumed the last line break of a file.
    /// </summary>
    internal static ShellScanStatus ScanCommand(ShellScanContext context, ShellSource text, int startIndex, out ScanResult result) =>
        ScanCore(context, text, startIndex, out result, captureExpression: true, form: ArithmeticForm.Command,
            trackRenderedLines: false, trackIncompleteDelimiter: false);

    internal static ShellScanStatus ScanForHeader(ShellScanContext context, ShellSource text, int startIndex, out ScanResult result) =>
        ScanCore(context, text, startIndex, out result, captureExpression: true, form: ArithmeticForm.ForHeader,
            trackRenderedLines: false, trackIncompleteDelimiter: false);

    /// <summary>Bounds adjacent subshell spelling after arithmetic selection and a failed body parse.</summary>
    internal static bool TryScanAdjacentSubshell(ShellScanContext context, ShellSource text, int startIndex, Opener opener,
        out int endIndex)
    {
        var status = ScanCore(context, text, startIndex, out var result, captureExpression: false,
            form: ArithmeticForm.AdjacentSubshell, trackRenderedLines: false, trackIncompleteDelimiter: false, opener);
        endIndex = result.EndIndex;
        return status == ShellScanStatus.Complete;
    }

    // Reached readers can match parentheses without executing the command grammar.
    internal static ShellScanStatus ScanReachedParentheses(ShellScanContext context, ShellSource text, int startIndex,
        out ScanResult result, int? openerEnd = null) =>
        ScanCore(context, text, startIndex, out result, captureExpression: false, form: ArithmeticForm.ReachedParentheses,
            trackRenderedLines: false, trackIncompleteDelimiter: true,
            openerEnd is { } end ? new Opener(end, end) : null);

    internal static bool HasPossibleExpansionComment(ReadOnlySpan<byte> source)
    {
        while (source.IndexOf((byte)'#') is >= 0 and var hash)
        {
            if (hash > 0 && source[hash - 1] is (byte)' ' or (byte)'\t' or (byte)'\n')
                return true;
            source = source[(hash + 1)..];
        }
        return false;
    }

    /// <summary>Checks expansions in quotes while reading the raw arithmetic operand.</summary>
    internal static bool HasMissingCloserInOperandQuotes(ShellSource source, bool skipLegacyCaptures, MemoryCapacity? memory)
    {
        var spelling = source.AsSpan();
        if (!spelling.Contains((byte)'"') || !HasPossibleExpansionComment(spelling))
            return false;

        var context = new ShellScanContext { SyntaxMemory = memory, ReadArithmeticExpansionComments = true };
        var cursor = new ShellSourceCursor(source, 0, context);
        while (!cursor.IsAtEnd)
        {
            if (cursor.TryConsumeQuoteOrEscape(recognizeAnsiC: false))
                continue;
            if (cursor.IsDoubleQuoted || skipLegacyCaptures && !cursor.IsQuoted && cursor.Current == (byte)'`')
            {
                var nested = cursor.SkipNestedExpansion(BracedParameterRecognition.All);
                if (context.MissingReachedArithmeticParenthesis)
                    return true;
                if (nested is ShellNestedExpansionScan.Complete)
                    continue;
            }
            cursor.Advance();
        }
        return false;
    }

    /// <summary>Checks the capture spelling during a read for arithmetic operand separators.</summary>
    internal static bool HasMissingCaptureCloser(ShellSource source, int start, int end, bool quoted, MemoryCapacity? memory)
    {
        var spelling = source.AsSpan(start, end - start);
        if (!ShellSourceCursor.TryMatchLogicalText(spelling, 0, "$(", out var commandEnd)
            || quoted && !ShellSourceCursor.TryMatchLogicalText(spelling, commandEnd, "(", out _)
            || !HasPossibleExpansionComment(spelling))
            return false;

        var context = new ShellScanContext { SyntaxMemory = memory, ReadArithmeticExpansionComments = true };
        _ = ScanReachedParentheses(context, source[..end], start, out _, start + commandEnd);
        return context.MissingReachedArithmeticParenthesis;
    }

    internal readonly record struct ReachedParentheses(int End, CommandSubstitutionSyntax.AdjacentSubshell? Subshell, bool Missing);

    internal static ReachedParentheses ReadReachedArithmeticParentheses(ShellScanContext context, ShellSource text,
        int start, int authoredEnd, bool containsCommandSubstitution, bool authoredSpelling)
    {
        var reached = HasPossibleExpansionComment(text.AsSpan(start, authoredEnd - start + 1))
            ? RescanReachedArithmeticParentheses(text, start, authoredEnd, context.SyntaxMemory, out _)
            : new ReachedParentheses(authoredEnd, null, false);
        if (reached.Missing || reached.Subshell != null || !containsCommandSubstitution)
            return reached;

        _ = ShellSourceCursor.TryMatchLogicalText(text.AsSpan(), start, "$((", out var operandStart);
        var operandEnd = authoredEnd - 1;
        while (operandEnd >= operandStart + 2 && text[operandEnd] == (byte)'\n' && text[operandEnd - 1] == (byte)'\\')
            operandEnd -= 2;
        var operand = text.Slice(operandStart, operandEnd - operandStart);

        // The outer pair can be complete even when the reached operand spelling
        // is unbalanced. Ordinary words contain rendered nested captures.
        using var scratch = context.SyntaxMemory is { } memory ? new MemoryCapacity(memory.Budget, 0) : null;
        var quotes = new ShellScanContext { SyntaxMemory = scratch, ExtendedQuotesDisabled = context.ExtendedQuotesDisabled };
        if (authoredSpelling)
            return ShellSourceCursor.HasBalancedOperandParentheses(operand, quotes, context, []) ? reached
                : new ReachedParentheses(authoredEnd, ReadAdjacentBody(text, start, authoredEnd, context.SyntaxMemory), false);

        using var rendered = scratch == null ? ByteMemoryBuilder.CreateUnaccounted(0) : new ByteMemoryBuilder(0, scratch);
        var writer = new ArithmeticOperandSpelling(rendered, scratch);
        rendered.Append((byte)'(');
        RenderOperand(writer);
        if (ShellSourceCursor.HasBalancedOperandParentheses(ShellSource.FromBytes(rendered.ToMemory()[1..]), quotes, null, writer.Captures))
            return reached;
        // The balance projection already has the full capture when it omitted no word parts.
        if (writer.OmittedQuotedWordParts)
        {
            rendered.Truncate(1);
            RenderOperand(rendered);
        }
        rendered.Append((byte)')');
        return new ReachedParentheses(authoredEnd,
            new CommandSubstitutionSyntax.AdjacentSubshell(ShellSource.FromBytes(rendered.ToCompactMemory(context.SyntaxMemory))), false);

        void RenderOperand(IByteMemoryWriter output)
        {
            if (!SyntaxRenderer.TryAppendSourceWithCaptures(operand, context, output, scratch?.Budget, CancellationToken.None))
                throw new ByteMemoryBuilder.LimitExceededException();
        }
    }

    internal sealed class ArithmeticOperandSpelling(ByteMemoryBuilder output, MemoryCapacity? memory) : ISubstitutionSpellingWriter
    {
        private readonly List<Range> _captures = [];

        internal IReadOnlyList<Range> Captures => _captures;
        internal bool OmittedQuotedWordParts { get; set; }

        public int EnterSubstitution()
        {
            var index = _captures.Count;
            // The caller keeps the subshell's opening parenthesis before the checked operand.
            var start = output.Length - 1;
            memory?.PrepareListCapacity(_captures, 1);
            _captures.Add(start..start);
            return index;
        }

        public void LeaveSubstitution(int index) => _captures[index] = _captures[index].Start..(output.Length - 1);

        public bool TryAppend(ReadOnlySpan<byte> bytes) => output.TryAppend(bytes);

        public bool TryAppend(byte value) => output.TryAppend(value);

        public bool TryAppend(int count, byte value) => output.TryAppend(count, value);
    }

    internal static bool TrySelectCommentedAdjacentSubshell(ShellSource text, int start, int commandOpenerEnd, int? commandEnd, bool quoted,
        MemoryCapacity? memory, out int end,
        [NotNullWhen(true)] out CommandSubstitutionSyntax.AdjacentSubshell? substitution)
    {
        end = start;
        substitution = null;
        if (!ShellSourceCursor.TryMatchLogicalText(text.AsSpan(), commandOpenerEnd, "(", out var arithmeticOpenerEnd))
            return false;
        if (commandEnd is int completeEnd
            && !HasPossibleExpansionComment(text.AsSpan(start, completeEnd - start + 1)))
            return false;

        var context = new ShellScanContext { SyntaxMemory = memory };
        if (!TryScanAdjacentSubshell(context, text, start, new Opener(arithmeticOpenerEnd, commandOpenerEnd), out var authoredEnd)
            || !HasPossibleExpansionComment(text.AsSpan(start, authoredEnd - start + 1)))
            return false;

        var limit = authoredEnd + 1;
        var reached = RescanReachedArithmeticParentheses(text[..limit], start, authoredEnd, memory, out var complete, commandOpenerEnd);
        // Only an unresolved span can need a later closer in the enclosing quote.
        if (quoted && !complete && limit < text.Length && text[limit] != (byte)'"')
        {
            while (limit < text.Length && text[limit] != (byte)'"')
            {
                if (text[limit] == (byte)'\\' && limit + 1 < text.Length)
                    limit++;
                limit++;
            }
            reached = RescanReachedArithmeticParentheses(text[..limit], start, authoredEnd, memory, out _, commandOpenerEnd);
        }
        if (!reached.Missing && reached.Subshell == null)
            return false;

        end = reached.End;
        substitution = reached.Subshell ?? ReadAdjacentBody(text, start, end, memory, commandOpenerEnd) with { MissingReachedParenthesis = true };
        return true;
    }

    private static ReachedParentheses RescanReachedArithmeticParentheses(ShellSource text, int start, int authoredEnd,
        MemoryCapacity? memory, out bool complete, int? commandOpenerEnd = null)
    {
        var context = new ShellScanContext { SyntaxMemory = memory, ReadArithmeticExpansionComments = true };
        var status = ScanReachedParentheses(context, text, start, out var scan, commandOpenerEnd);
        var reachedEnd = scan.EndIndex;
        complete = status == ShellScanStatus.Complete;
        if (context.MissingReachedArithmeticParenthesis)
            return new ReachedParentheses(authoredEnd, null, true);
        if (complete && reachedEnd != authoredEnd)
            return new ReachedParentheses(reachedEnd, ReadAdjacentBody(text, start, reachedEnd, memory, commandOpenerEnd), false);
        return new ReachedParentheses(authoredEnd, null, false);
    }

    private static CommandSubstitutionSyntax.AdjacentSubshell ReadAdjacentBody(ShellSource text, int start, int end,
        MemoryCapacity? memory, int? commandOpenerEnd = null)
    {
        if (commandOpenerEnd is not { } bodyStart)
            _ = ShellSourceCursor.TryMatchLogicalText(text.AsSpan(), start, "$(", out bodyStart);
        var context = new ShellScanContext { SyntaxMemory = memory };
        var body = ShellSourceCursor.RemoveLineContinuations(context, text.Slice(bodyStart, end - bodyStart));
        return new CommandSubstitutionSyntax.AdjacentSubshell(body);
    }

    private static ParserFailure? ReadPartialCommandCloser(ShellScanContext context, ShellSource text,
        int expressionStart, int closer, bool forHeader, ref int endIndex)
    {
        var afterCloser = closer + 1;
        var following = text.AsSpan()[afterCloser..];
        if (!forHeader)
        {
            if (following.StartsWith("\\\n"u8) || following.SequenceEqual("\\"u8))
                return new ParserFailure(new SyntaxError("Invalid arithmetic command.", afterCloser),
                    ParserFailureKind.ContinuedArithmeticCloser);
            if (!following.IsEmpty && following[0] != (byte)'\n')
                return null;

            if (expressionStart == closer)
            {
                // The fallback reader sees an empty subshell in its replayed prefix.
                return new ParserFailure(new SyntaxError("Invalid arithmetic command.", closer), ParserFailureKind.Grammar)
                {
                    UnexpectedToken = new UnexpectedSyntax(text.Slice(closer, 1), text.Slice(closer - 1, 2), afterCloser)
                };
            }

            // A file reader can resume nested-subshell parsing after the physical LF.
            if (!context.ReadsCommandString)
            {
                if (following.Length <= 1)
                    endIndex = closer;
                return null;
            }
        }

        var line = text.GetPhysicalLine(afterCloser, out var lineStart);
        // The for header rejects immediately after the raw lookahead byte. Its
        // diagnostic includes the byte under the reader's resulting cursor.
        var end = afterCloser - lineStart;
        if (forHeader)
            end += Math.Min(2, line.Length - end);
        var kind = forHeader ? ParserFailureKind.Grammar : ParserFailureKind.Delimiter;
        return new ParserFailure(new SyntaxError("Invalid arithmetic command.", closer), kind)
        {
            UnexpectedToken = new UnexpectedSyntax(line.GetNearToken(end), line, afterCloser)
            {
                UseNearPrefix = true
            }
        };
    }

    private static ShellScanStatus ScanCore(
        ShellScanContext context,
        ShellSource text,
        int startIndex,
        out ScanResult result,
        bool captureExpression,
        ArithmeticForm form,
        bool trackRenderedLines,
        bool trackIncompleteDelimiter,
        Opener? opener = null)
    {
        var selector = default(SubscriptDelimiterSpans);
        return ScanCore(context, text, startIndex, out result,
            captureExpression, form, trackRenderedLines, trackIncompleteDelimiter, ref selector, opener);
    }

    private static ShellScanStatus ScanCore(
        ShellScanContext context,
        ShellSource text,
        int startIndex,
        out ScanResult result,
        bool captureExpression,
        ArithmeticForm form,
        bool trackRenderedLines,
        bool trackIncompleteDelimiter,
        ref SubscriptDelimiterSpans selector,
        Opener? opener)
    {
        result = new ScanResult { EndIndex = startIndex };
        if (startIndex < 0)
            return ShellScanStatus.NotFound;

        var span = text.AsSpan();
        var isCommand = form is ArithmeticForm.Command or ArithmeticForm.ForHeader;
        var reachedParentheses = form == ArithmeticForm.ReachedParentheses;
        var adjacentSubshell = form == ArithmeticForm.AdjacentSubshell;
        var hereDocument = context.ReadHereDocumentArithmeticDelimiters
            && form is ArithmeticForm.Expansion or ArithmeticForm.ReachedParentheses;
        trackIncompleteDelimiter |= hereDocument;
        int expressionStart;
        int? commandOpenerEnd = null;
        if (form == ArithmeticForm.Expansion)
        {
            var expansion = opener ?? ReadExpansionOpener(text, startIndex);
            if (!expansion.IsArithmetic)
                return ShellScanStatus.NotFound;
            expressionStart = expansion.End;
            commandOpenerEnd = expansion.CommandEnd;
            result.Bracketed = expansion.Bracketed;
        }
        else if (opener is { } known)
            expressionStart = known.End;
        else if (!ShellSourceCursor.TryMatchLogicalText(span, startIndex,
            isCommand ? "((" : adjacentSubshell ? "$((" : "$(", out expressionStart))
            return ShellScanStatus.NotFound;
        if (!context.TryEnter())
            return ShellScanStatus.Invalid;

        try
        {
            var cursor = new ShellSourceCursor(text, expressionStart, context);
            var opening = result.Bracketed ? (byte)'[' : (byte)'(';
            var closing = result.Bracketed ? (byte)']' : (byte)')';
            var depth = adjacentSubshell ? 1 : 0;
            var readComments = reachedParentheses && context.ReadArithmeticExpansionComments;
            var sawComment = false;
            while (!cursor.IsAtEnd)
            {
                if (cursor.TrySkipReadAheadBodies())
                    continue;
                if (cursor.TryConsumeQuoteOrEscape())
                    continue;
                if (readComments && cursor.TrySkipArithmeticExpansionComment())
                {
                    sawComment = true;
                    continue;
                }

                var nestedEdits = new BracedParameterScanner.ParameterSpellingEdits();
                var nestedResult = cursor.SkipNestedExpansion(isCommand
                    ? BracedParameterRecognition.DoubleQuotedOnly
                    : BracedParameterRecognition.All, trackRenderedLines, resolveLateSubscripts: false,
                    BracedParameterScanner.LexicalQuotes.Preserve, ref nestedEdits, ref selector);
                if (nestedResult is ShellNestedExpansionScan.Complete nested)
                {
                    result.ContainsCommandSubstitution |= nested.ContainsCommandSubstitution;
                    // Only parenthesized arithmetic rereads its captures as part of a selector's delimiters.
                    if (nested.DocumentReads != SubscriptDocumentReads.None)
                        result.DocumentReads |= result.Bracketed ? nested.DocumentReads : SubscriptDocumentReads.Delimiter;
                    result.RenderedLineAdjustment += nested.RenderedLineAdjustment;
                    continue;
                }

                if (nestedResult is ShellNestedExpansionScan.Incomplete incomplete)
                {
                    if (trackIncompleteDelimiter)
                    {
                        // The unquoted arithmetic reader matches its own pair before expanding parameter operands.
                        var failure = incomplete.Failure;
                        result.Failure = hereDocument || !cursor.IsQuoted && failure?.UnclosedDelimiter?.Delimiter == '}'
                            ? ReadIncomplete() : failure ?? ReadIncomplete();
                    }
                    return ShellScanStatus.Incomplete;
                }
                if (nestedResult is ShellNestedExpansionScan.Invalid invalid)
                {
                    result.Failure = invalid.Failure;
                    return ShellScanStatus.Invalid;
                }

                if (cursor.IsQuoted)
                {
                    cursor.Advance();
                    continue;
                }

                if (cursor.Current == opening)
                {
                    depth++;
                    cursor.Advance();
                    continue;
                }

                if (cursor.Current != closing)
                {
                    cursor.Advance();
                    continue;
                }

                if (depth > 0)
                {
                    depth--;
                    cursor.Advance();
                    continue;
                }

                if (adjacentSubshell || reachedParentheses)
                {
                    result.EndIndex = cursor.Position;
                    return ShellScanStatus.Complete;
                }

                // Brackets use a single closer. Expansion parentheses can cross a
                // continuation, while arithmetic command closers must be adjacent.
                var closingEnd = cursor.Position + (result.Bracketed ? 1 : 2);
                var closed = result.Bracketed || (isCommand
                    ? span[cursor.Position..].StartsWith("))"u8)
                    : ShellSourceCursor.TryMatchLogicalText(text, context, cursor.Position, "))", out closingEnd));
                if (!closed)
                {
                    if (isCommand)
                    {
                        result.Failure = ReadPartialCommandCloser(context, text, expressionStart, cursor.Position,
                            form == ArithmeticForm.ForHeader, ref result.EndIndex);
                        return result.Failure == null ? ShellScanStatus.NotFound : ShellScanStatus.Invalid;
                    }

                    // This closes the subshell opener in a command substitution.
                    // A later pair belongs to another lexical boundary.
                    if (hereDocument)
                        return ReadHereDocumentAdjacentCloser(out result.Failure);
                    if (trackIncompleteDelimiter)
                        result.Failure = ReadIncomplete();
                    return ShellSourceCursor.SkipLineContinuations(span, cursor.Position + 1) == text.Length
                        ? ShellScanStatus.Incomplete
                        : ShellScanStatus.NotFound;
                }

                result.EndIndex = closingEnd - 1;
                if (captureExpression)
                {
                    var source = text.Slice(expressionStart, cursor.Position - expressionStart);
                    if (trackRenderedLines && result.ContainsCommandSubstitution && context.SubstitutionFailure is
                        SubstitutionSyntaxFailure.HereDocumentSeparator or SubstitutionSyntaxFailure.NestedHereDocumentSeparator
                        or SubstitutionSyntaxFailure.MissingPipelinePrefixCommand or SubstitutionSyntaxFailure.NestedPipelinePrefixCommand)
                    {
                        var edits = new BracedParameterScanner.ParameterSpellingEdits { EditedPayloadMemory = context.SyntaxMemory };
                        try
                        {
                            SyntaxRenderer.AddDiagnosticCaptureEdits(source, 0, source.Length, context, ref edits);
                            var normalized = edits.BuildPayload(context, source, 0, source.Length, ref result.RenderedLineAdjustment,
                                retainCaptures: true);
                            result.Expression = new SourceSpelling(normalized, edits.Captures);
                        }
                        finally { edits.Dispose(); }
                    }
                    else
                    {
                        var normalized = form == ArithmeticForm.ForHeader
                            ? ShellSourceCursor.ReadArithmeticForHeader(context,
                                SyntaxRenderer.RenderReadAheadCaptures(source, context), out result.ForSeparators)
                            : ShellSourceCursor.PrepareExpansionSource(context, source, ref result.RenderedLineAdjustment);
                        var captures = trackRenderedLines && result.ContainsCommandSubstitution && context.RetainCaptureLookahead
                            && normalized.Bytes.Equals(source.Bytes) && source.AsSpan().Contains((byte)'\n')
                            ? SyntaxRenderer.RetainMultilineCaptures(source, context) : null;
                        result.Expression = new SourceSpelling(normalized, captures);
                    }
                }
                return ShellScanStatus.Complete;
            }

            if (isCommand || trackIncompleteDelimiter)
                result.Failure = ReadIncomplete();
            context.MissingReachedArithmeticParenthesis |= sawComment;
            return ShellScanStatus.Incomplete;

            ParserFailure ReadIncomplete() => new(
                new SyntaxError(isCommand ? "Unterminated arithmetic command." : "Unterminated arithmetic expansion.", startIndex),
                isCommand ? ParserFailureKind.IncompleteArithmeticCommand : hereDocument
                    ? ParserFailureKind.HereDocumentArithmeticDelimiter : ParserFailureKind.Delimiter)
            {
                UnclosedDelimiter = (hereDocument ? null : cursor.UnclosedQuote)
                    ?? new UnclosedDelimiter((char)closing, expressionStart - 1) { AtOpeningDelimiter = true }
            };

            ShellScanStatus ReadHereDocumentAdjacentCloser(out ParserFailure? failure)
            {
                // The reached expansion reads the outer pair before attempting the subshell grammar.
                var comments = context.ReadArithmeticExpansionComments;
                try
                {
                    context.ReadArithmeticExpansionComments = true;
                    var status = ScanReachedParentheses(context, text, startIndex, out var reached, commandOpenerEnd);
                    failure = reached.Failure;
                    return status == ShellScanStatus.Complete ? ShellScanStatus.NotFound : status;
                }
                finally { context.ReadArithmeticExpansionComments = comments; }
            }
        }
        finally
        {
            context.Exit();
        }
    }

    /// <summary>Applies an enclosing double quote before expanding a bracketed operand.</summary>
    internal static bool TryPrepareDoubleQuotedBracketOperand(ShellScanContext context, ref ShellSource expression)
    {
        if (!expression.AsSpan().Contains((byte)'"'))
            return true;

        ByteMemoryBuilder? normalized = null;
        var runStart = 0;
        var cursor = new ShellSourceCursor(expression, 0, context);
        while (!cursor.IsAtEnd)
        {
            var position = cursor.Position;
            if (cursor.Current == (byte)'"')
                return false;
            if (cursor.Current == (byte)'\\' && position + 1 < expression.Length)
            {
                // The enclosing quote removes only the escape before a double quote here.
                // Other escapes belong to the bracketed operand's own expansion.
                if (expression[position + 1] == (byte)'"')
                {
                    normalized ??= context.CreateByteBuilder(expression.Length);
                    normalized.Append(expression.Bytes[runStart..position]);
                    normalized.Append((byte)'"');
                    runStart = position + 2;
                }
                cursor.Advance();
                cursor.Advance();
                continue;
            }
            if ((CommandSubstitutionScanner.HasPrefix(expression, position)
                    || BracedParameterScanner.HasPrefix(expression, position))
                && cursor.SkipNestedExpansion(BracedParameterRecognition.All) is ShellNestedExpansionScan.Complete)
                continue;
            cursor.Advance();
        }

        if (normalized != null)
        {
            normalized.Append(expression.Bytes[runStart..]);
            expression = ShellSource.FromBytes(normalized.ToMemory());
        }
        return true;
    }

    private enum ArithmeticForm
    {
        Expansion,
        Command,
        ForHeader,
        AdjacentSubshell,
        ReachedParentheses,
    }
}
