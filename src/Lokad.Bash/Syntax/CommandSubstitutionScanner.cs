using System;
using System.Threading;
using Lokad.Bash.Helpers;

namespace Lokad.Bash.Syntax;

/// <summary>Scans command substitution payloads, honoring the delimiter rules of each form.</summary>
internal static class CommandSubstitutionScanner
{
    /// <summary>Writes a backtick word as read, with its lexical continuations removed.</summary>
    internal static bool TryAppendLegacyWordSpelling(CommandSubstitutionSyntax.Legacy legacy, IByteMemoryWriter output,
        CancellationToken cancellationToken) => legacy.RemovedLineContinuations == 0
        ? output.TryAppend(legacy.Spelling.AsSpan())
        : TryAppendContinuedLegacySpelling(legacy.Spelling.AsSpan(), opening: 0, output, cancellationToken);

    /// <summary>Writes an unchanged prefix followed by a complete backtick word with known continuations.</summary>
    internal static bool TryAppendContinuedLegacySpelling(ReadOnlySpan<byte> spelling, int opening, IByteMemoryWriter output,
        CancellationToken cancellationToken)
    {
        var start = 0;
        for (var index = opening + 1; index + 1 < spelling.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (spelling[index] != (byte)'\\' || !IsLegacyEscape(spelling[index + 1]))
                continue;
            if (spelling[index + 1] == (byte)'\n')
            {
                if (!output.TryAppend(spelling[start..index]))
                    return false;
                start = index + 2;
            }
            index++;
        }
        return output.TryAppend(spelling[start..]);
    }

    /// <summary>Locates a backtick word without constructing an executable payload.</summary>
    internal static bool TryScanLegacySpelling(ShellScanContext context, ShellSource source, int start,
        bool doubleQuoted, out int end, out bool hasContinuations)
    {
        var quoteMode = doubleQuoted ? LegacyQuoteMode.DoubleQuoted : LegacyQuoteMode.Unquoted;
        var status = ScanLegacyBackticks(context, source, start, quoteMode, decodePayload: false,
            out end, out var removedLineContinuations, out _);
        hasContinuations = status == ShellScanStatus.Complete && removedLineContinuations > 0;
        return status == ShellScanStatus.Complete;
    }

    private static bool IsLegacyEscape(byte value) => value is (byte)'$' or (byte)'`' or (byte)'\\' or (byte)'\n';

    /// <summary>Gets whether a position can begin a command substitution after arithmetic selection.</summary>
    public static bool HasPrefix(ShellSource text, int startIndex) => TryReadOpener(text, startIndex, out _);

    internal static bool TryReadOpener(ShellSource text, int startIndex, out int end)
    {
        end = startIndex;
        if (startIndex < 0 || startIndex >= text.Length)
            return false;

        if (text[startIndex] == (byte)'`')
        {
            end = startIndex + 1;
            return true;
        }

        return ShellSourceCursor.TryMatchLogicalText(text.AsSpan(), startIndex, "$(", out end);
    }

    /// <summary>
    /// Distinguishes absent, complete, incomplete, and malformed substitutions.
    /// A complete result supplies the inclusive closing delimiter and payload.
    /// </summary>
    public static ShellScanStatus Scan(
        ShellSource text,
        int startIndex,
        out int endIndex,
        out ShellSource payload)
    {
        var context = new ShellScanContext();
        var opener = ArithmeticExpansionScanner.ReadExpansionOpener(text, startIndex);
        var arithmetic = ArithmeticExpansionScanner.ScanShape(context, text, startIndex, out _, opener: opener);
        if (arithmetic != ShellScanStatus.NotFound)
        {
            endIndex = startIndex;
            payload = ShellSource.Empty;
            return ShellScanStatus.NotFound;
        }

        var status = ScanParsedForLaterReuse(context, text, startIndex, doubleQuoted: false, out endIndex, out var substitution, out _, opener.CommandEnd);
        payload = substitution?.Source ?? ShellSource.Empty;
        return status;
    }

    /// <summary>Transfers a lookahead parse to its consuming tokenizer, or parses it once here.</summary>
    internal static ShellScanStatus ScanParsed(
        ShellScanContext context,
        ShellSource text,
        int startIndex,
        bool doubleQuoted,
        out int endIndex,
        out CommandSubstitutionSyntax? substitution,
        out ParserFailure? error, int? openerEnd = null) =>
        ScanParsed(context, text, startIndex, doubleQuoted, context.PreserveDelimiterLookahead || context.RetainCaptureLookahead,
            out endIndex, out substitution, out error, openerEnd);

    /// <summary>Keeps a structural lookahead result until tokenization reaches the same source position.</summary>
    internal static ShellScanStatus ScanParsedForLaterReuse(
        ShellScanContext context,
        ShellSource text,
        int startIndex,
        bool doubleQuoted,
        out int endIndex,
        out CommandSubstitutionSyntax? substitution,
        out ParserFailure? error, int? openerEnd = null) =>
        ScanParsed(context, text, startIndex, doubleQuoted, keepLookahead: true, out endIndex, out substitution, out error, openerEnd);

    /// <summary>Uses the arithmetic opener only when its adjacent-subshell fallback runs out of input.</summary>
    internal static ParserFailure? KeepArithmeticOpeningAtEof(
        ShellScanStatus status, ParserFailure? failure, UnclosedDelimiter? arithmeticOpening) =>
        status == ShellScanStatus.Incomplete && arithmeticOpening != null
            && failure?.UnclosedDelimiter is { Delimiter: ')', AtOpeningDelimiter: false }
            ? failure with { UnclosedDelimiter = arithmeticOpening } : failure;

    private static ShellScanStatus ScanParsed(ShellScanContext context, ShellSource text, int startIndex,
        bool doubleQuoted, bool keepLookahead, out int endIndex, out CommandSubstitutionSyntax? substitution, out ParserFailure? error,
        int? openerEnd)
    {
        error = null;
        var quoteMode = doubleQuoted ? LegacyQuoteMode.DoubleQuoted : LegacyQuoteMode.Unquoted;
        var found = keepLookahead ? context.TryGetCommandSubstitution(text, startIndex, out var cached)
            : context.TryTakeCommandSubstitution(text, startIndex, out cached);
        if (found && (cached.Substitution is not CommandSubstitutionSyntax.Legacy legacy
                      || legacy.QuoteMode == LegacyQuoteMode.NoEscapedQuote || legacy.QuoteMode == quoteMode))
        {
            endIndex = startIndex + cached.Length - 1;
            substitution = cached.Substitution;
            RecordSyntaxFailure(context, substitution);
            return ShellScanStatus.Complete;
        }
        var previousPeak = context.BeginLookahead();
        var readArithmeticComments = context.ReadArithmeticExpansionComments;
        var readHereDocumentArithmetic = context.ReadHereDocumentArithmeticDelimiters;
        try
        {
            // A nested command reader locates its syntax before the command's words expand.
            context.ReadArithmeticExpansionComments = false;
            context.ReadHereDocumentArithmeticDelimiters = false;
            var status = ScanParsedCore(context, text, startIndex, quoteMode, out endIndex, out substitution, out error, openerEnd);
            // Reading the same capture again must reuse the bodies already taken from its source.
            if (substitution != null
                && (keepLookahead || substitution is CommandSubstitutionSyntax.Parsed { Script.HasReadAheadHereDocuments: true }))
                context.StoreCommandSubstitution(text, startIndex, endIndex - startIndex + 1, substitution);
            RecordSyntaxFailure(context, substitution);
            return status;
        }
        finally
        {
            context.ReadArithmeticExpansionComments = readArithmeticComments;
            context.ReadHereDocumentArithmeticDelimiters = readHereDocumentArithmetic;
            context.EndLookahead(previousPeak);
        }
    }

    private static void RecordSyntaxFailure(ShellScanContext context, CommandSubstitutionSyntax? substitution)
    {
        if (substitution is not CommandSubstitutionSyntax.Parsed parsed)
            return;
        if (context.SubstitutionFailure == SubstitutionSyntaxFailure.None)
            context.SubstitutionFailure = parsed.Failure;
        if (parsed.HasRejectedDisplaySpelling)
        {
            context.RejectedCaptureReads++;
            context.LastRejectedCaptureRead = parsed.Failure;
        }
    }

    private static ShellScanStatus ScanParsedCore(
        ShellScanContext context,
        ShellSource text,
        int startIndex,
        LegacyQuoteMode quoteMode,
        out int endIndex,
        out CommandSubstitutionSyntax? substitution,
        out ParserFailure? error,
        int? openerEnd)
    {
        substitution = null;
        error = null;
        endIndex = startIndex;
        if (openerEnd is not { } payloadStart && !TryReadOpener(text, startIndex, out payloadStart))
            return ShellScanStatus.NotFound;

        if (text[startIndex] == (byte)'`')
            return ScanLegacyBackticks(context, text, startIndex, quoteMode, decodePayload: true, out endIndex, out _, out substitution);
        if (!context.TryEnter())
            return ShellScanStatus.Invalid;

        var enclosingFailure = context.SubstitutionFailure;
        context.SubstitutionFailure = SubstitutionSyntaxFailure.None;
        try
        {
            var status = Parser.ScanCommandSubstitutionEnd(
                context,
                text,
                payloadStart,
                out endIndex,
                out var parsed,
                out var failure,
                out var preserveAdjacentOpening,
                out var adjacentSpelling,
                out var deferredWarnings,
                out error);
            if (status == ShellScanStatus.Complete)
            {
                context.RecordQuietCaptureLines(text, payloadStart, endIndex + 1);
                var payload = text.Slice(payloadStart, endIndex - payloadStart);
                substitution = parsed switch
                {
                    null when preserveAdjacentOpening =>
                        new CommandSubstitutionSyntax.AdjacentSubshell(ShellSourceCursor.RemoveLineContinuations(context, payload)),
                    null => new CommandSubstitutionSyntax.Deferred(payload) { ReadWarnings = deferredWarnings },
                    _ => new CommandSubstitutionSyntax.Parsed(payload, parsed, failure, preserveAdjacentOpening, adjacentSpelling)
                };
            }
            else if (status == ShellScanStatus.Incomplete && error is { UnclosedDelimiter: not null })
            {
                context.RecordQuietCaptureLines(text, payloadStart, text.Length);
                error = error with { Error = error.Error with { Offset = startIndex } };
            }
            else if (status == ShellScanStatus.Invalid && error is { UnclosedDelimiter: null } && context.LimitError == null
                && ShellSourceCursor.TryMatchLogicalText(text.AsSpan(), payloadStart, "(", out var arithmeticOpenerEnd)
                && ArithmeticExpansionScanner.TryScanAdjacentSubshell(context, text, startIndex,
                    new ArithmeticExpansionScanner.Opener(arithmeticOpenerEnd, payloadStart), out var adjacentEnd))
            {
                endIndex = adjacentEnd;
                substitution = new CommandSubstitutionSyntax.AdjacentSubshell(text.Slice(payloadStart, endIndex - payloadStart));
                error = null;
                status = ShellScanStatus.Complete;
            }

            return status;
        }
        finally
        {
            context.SubstitutionFailure = enclosingFailure;
            context.Exit();
        }
    }

    private static ShellScanStatus ScanLegacyBackticks(
        ShellScanContext context,
        ShellSource source,
        int substitutionStart,
        LegacyQuoteMode quoteMode,
        bool decodePayload,
        out int closingIndex,
        out int removedLineContinuations,
        out CommandSubstitutionSyntax? legacyPayload)
    {
        legacyPayload = null;
        closingIndex = substitutionStart;
        removedLineContinuations = 0;
        ByteMemoryBuilder? builder = null;
        var input = source.AsSpan();
        var readAhead = context.HereDocumentReadAhead;
        var payloadStart = substitutionStart + 1;
        var position = payloadStart;
        var runStart = position;
        var body = FindNextBody(substitutionStart);
        var openingWidth = substitutionStart < body.Start.Value ? 1 : 0;
        var decodedQuoteMode = LegacyQuoteMode.NoEscapedQuote;
        try
        {
            while (position < input.Length)
            {
                if (position >= body.Start.Value)
                {
                    if (position < body.End.Value)
                    {
                        builder?.Append(input[runStart..position]);
                        runStart = position = body.End.Value;
                    }
                    body = FindNextBody(position);
                    continue;
                }

                var current = input[position];
                if (current is not ((byte)'`' or (byte)'\\'))
                {
                    var offset = input[(position + 1)..body.Start.Value].IndexOfAny((byte)'`', (byte)'\\');
                    if (offset < 0)
                    {
                        position = body.Start.Value;
                        continue;
                    }
                    position += offset + 1;
                    current = input[position];
                }

                if (current == (byte)'`')
                {
                    if (!decodePayload)
                    {
                        closingIndex = position;
                        return ShellScanStatus.Complete;
                    }
                    builder?.Append(input[runStart..position]);
                    var spelling = source.Slice(substitutionStart, position - substitutionStart + 1);
                    spelling = readAhead?.CopyWithoutBodies(spelling, context.SyntaxMemory) ?? spelling;
                    var payload = builder == null ? spelling.Slice(openingWidth, spelling.Length - openingWidth - 1)
                        : ShellSource.FromBytes(builder.DetachSnapshot());
                    legacyPayload = new CommandSubstitutionSyntax.Legacy(payload, spelling, context.LegacyOrigin)
                    {
                        HasAuthoredHereDocumentSpelling = context.LegacyOrigin == LegacySubstitutionOrigin.HereDocument
                            && context.AuthoredHereDocument.TryGetViewOffset(spelling, out _),
                        RemovedLineContinuations = removedLineContinuations,
                        QuoteMode = decodedQuoteMode
                    };
                    closingIndex = position;
                    return ShellScanStatus.Complete;
                }

                if (current == (byte)'\\' && position + 1 < input.Length)
                {
                    // Legacy escapes take the following physical byte, even at a buffered body boundary.
                    var next = input[position + 1];
                    if (next == (byte)'"')
                        decodedQuoteMode = quoteMode;
                    if (IsLegacyEscape(next) || next == (byte)'"' && quoteMode == LegacyQuoteMode.DoubleQuoted)
                    {
                        if (decodePayload)
                        {
                            if (builder == null && readAhead != null && runStart != payloadStart)
                            {
                                // Recover visible bytes before the first escape only when decoding needs a separate payload.
                                builder = ByteMemoryBuilder.CreateForPublication(0, context.SyntaxMemory);
                                readAhead.AppendWithoutBodies(builder, source.Slice(payloadStart, position - payloadStart));
                            }
                            else
                            {
                                builder ??= ByteMemoryBuilder.CreateForPublication(0, context.SyntaxMemory);
                                if (position != runStart)
                                    builder.Append(input[runStart..position]);
                            }
                        }
                        if (next == (byte)'\n')
                            removedLineContinuations++;
                        else
                            builder?.Append(next);
                        position += 2;
                        runStart = position;
                        continue;
                    }
                }

                position++;
            }

            return ShellScanStatus.Incomplete;
        }
        finally
        {
            builder?.Dispose();
        }

        Range FindNextBody(int at) => readAhead?.FindNextBody(source, at) ?? (source.Length..source.Length);
    }
}
