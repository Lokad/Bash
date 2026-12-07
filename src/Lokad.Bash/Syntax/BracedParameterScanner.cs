using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>Scans braced parameter expansions while honoring nested expansions, quotes, and substitutions.</summary>
internal static class BracedParameterScanner
{
    private static ReadOnlySpan<byte> ParameterNameTerminators => "#%^,:-=?+/@}"u8;
    private static readonly SearchValues<byte> PlainExpansionBoundaries = SearchValues.Create("}$'\"`\\[\r\n"u8);
    private enum ScanPhase { Lexical, Operand, Expansion }
    internal enum LexicalQuotes { Preserve, Unquoted, DoubleQuoted, RuntimeDoubleQuoted }

    /// <summary>Gets whether a validated position begins <c>${</c>.</summary>
    public static bool HasPrefix(ShellSource text, int startIndex) => TryReadOpener(text, startIndex, out _);

    internal static bool TryReadOpener(ShellSource text, int startIndex, out int end)
    {
        end = startIndex;
        return startIndex >= 0 && ShellSourceCursor.TryMatchLogicalText(text.AsSpan(), startIndex, "${", out end);
    }

    /// <summary>Recognizes a short physical expansion whose closing brace needs no nested scan.</summary>
    internal static bool TryScanPlainExpansion(ShellSource text, int startIndex, out int endIndex, out ShellSource payload) =>
        TryScanPlainExpansion(text, startIndex, out endIndex, out payload, out _);

    /// <summary>Also returns the payload-relative position of a checked aggregate selector, when present.</summary>
    internal static bool TryScanPlainExpansion(ShellSource text, int startIndex, out int endIndex, out ShellSource payload,
        out int? aggregateOpening)
    {
        endIndex = default;
        payload = default;
        aggregateOpening = null;
        var spelling = text.AsSpan()[startIndex..];
        if (!spelling.StartsWith("${"u8))
            return false;
        var leading = spelling.Slice(2, Math.Min(64, spelling.Length - 2));
        var boundary = leading.IndexOfAny(PlainExpansionBoundaries);
        int? selectorOpening = null;
        if (boundary >= 0 && leading[boundary] == (byte)'['
            && VariableNames.IsValidVariableName(leading[..boundary])
            && ArraySubscriptScanner.StartsWithLiteralAggregate(leading[boundary..]))
        {
            var selectorEnd = boundary + 3;
            var suffix = leading[selectorEnd..];
            if (suffix.IsEmpty || suffix[0] is not ((byte)'}' or (byte)':'))
                return false;
            var suffixBoundary = suffix.IndexOfAny(PlainExpansionBoundaries);
            selectorOpening = boundary;
            boundary = suffixBoundary < 0 ? -1 : selectorEnd + suffixBoundary;
        }
        if (boundary < 0 || leading[boundary] != (byte)'}')
            return false;
        var payloadStart = startIndex + 2;
        endIndex = payloadStart + boundary;
        payload = text.Slice(payloadStart, boundary);
        aggregateOpening = selectorOpening;
        return true;
    }

    /// <summary>Scans a complete braced expansion and returns its inclusive closing brace.</summary>
    public static bool TryScan(
        ShellSource text,
        int startIndex,
        out int endIndex,
        out ShellSource payload) =>
        TryScan(text, startIndex, out endIndex, out payload, out _);

    /// <summary>
    /// Scans a complete braced expansion and reports whether command substitution occurs
    /// at any nested depth.
    /// </summary>
    public static bool TryScan(
        ShellSource text,
        int startIndex,
        out int endIndex,
        out ShellSource payload,
        out bool containsCommandSubstitution)
    {
        var status = ScanCore(
            new ShellScanContext(),
            text,
            startIndex,
            out endIndex,
            out _,
            out payload,
            out containsCommandSubstitution,
            out _,
            out _,
            out _,
            out _,
            capturePayload: true);
        return status == BracedParameterScanStatus.Found;
    }

    /// <summary>Scans only the delimiter shape and reports a structured failure status.</summary>
    public static BracedParameterScanStatus Scan(
        ShellSource text,
        int startIndex,
        out int endIndex,
        out int errorIndex) =>
        Scan(text, startIndex, out endIndex, out errorIndex, out _);

    /// <summary>Scans delimiter shape and nested substitution without assembling the operand.</summary>
    internal static BracedParameterScanStatus Scan(
        ShellSource text,
        int startIndex,
        out int endIndex,
        out int errorIndex,
        out bool containsCommandSubstitution) =>
        ScanCore(
            new ShellScanContext(),
            text,
            startIndex,
            out endIndex,
            out errorIndex,
            out _,
            out containsCommandSubstitution,
            out _,
            out _,
            out _,
            out _,
            capturePayload: false);

    internal static BracedParameterScanStatus ScanShape(
        ShellScanContext context,
        ShellSource text,
        int startIndex,
        out int endIndex,
        out int errorIndex,
        out bool containsCommandSubstitution,
        out SubscriptDocumentReads documentReads,
        out int renderedLineAdjustment,
        out ParserFailure? error,
        out ParameterSubscriptFailure subscriptFailure,
        out bool hasLateSubscript,
        bool trackRenderedLines,
        bool resolveLateSubscripts,
        LexicalQuotes quotes,
        ref ParameterSpellingEdits edits, int? openerEnd = null) =>
        ScanCore(
            context,
            text,
            startIndex,
            out endIndex,
            out errorIndex,
            out _,
            out containsCommandSubstitution,
            out documentReads,
            out renderedLineAdjustment,
            out error,
            out subscriptFailure,
            out hasLateSubscript,
            capturePayload: false, trackRenderedLines, resolveLateSubscripts ? ScanPhase.Operand : ScanPhase.Lexical, quotes, ref edits, openerEnd);

    /// <summary>Captures normalized payload bytes while retaining the structural scan's lookahead context.</summary>
    /// <remarks>Without a destination allowance, the payload bytes and capture offsets can borrow the edit workspace.
    /// The caller disposes the workspace after consuming the spelling.</remarks>
    internal static BracedParameterScanStatus ScanWithPayload(
        ShellScanContext context,
        ShellSource text,
        int startIndex,
        MemoryCapacity? editedPayloadMemory,
        out int endIndex,
        out int errorIndex,
        out SourceSpelling spelling,
        out int renderedLineAdjustment,
        out ParserFailure? error,
        out ParameterSubscriptFailure subscriptFailure,
        bool trackRenderedLines,
        LexicalQuotes quotes,
        bool resolveLateSubscripts,
        bool projectNameArithmetic,
        bool normalizeLegacyCaptures,
        out bool hasSpellingEdits,
        out bool expandedQuoteSyntax,
        out PayloadWorkspace payloadWorkspace, int? openerEnd = null)
    {
        // Shape-only lookahead leaves these edits disabled, including inside arithmetic operands.
        var edits = new ParameterSpellingEdits
        {
            EditedPayloadMemory = editedPayloadMemory,
            ProjectNameArithmetic = projectNameArithmetic,
            NormalizeLegacyCaptures = normalizeLegacyCaptures
        };
        try
        {
            var status = ScanCore(context, text, startIndex, out endIndex, out errorIndex, out var payload, out var containsCommandSubstitution, out _,
                out renderedLineAdjustment, out error, out subscriptFailure, out _, capturePayload: true, trackRenderedLines,
                resolveLateSubscripts ? ScanPhase.Operand : ScanPhase.Lexical, quotes, ref edits, openerEnd);
            hasSpellingEdits = edits.HasEdits;
            expandedQuoteSyntax = edits.HasUnprotectedEdits;
            spelling = new SourceSpelling(payload, edits.Captures)
            {
                EndsAtDecodedNul = edits.EndsAtDecodedNul,
                HasShellIdentityOpener = edits.HasShellIdentityOpener,
                ContainsCommandSubstitution = containsCommandSubstitution
            };
            payloadWorkspace = status == BracedParameterScanStatus.Found ? edits.TakePayloadWorkspace(payload) : default;
            return status;
        }
        finally { edits.Dispose(); }
    }

    internal readonly struct PayloadWorkspace(MemoryCapacity? memory, long retainedBytes) : IDisposable
    {
        internal long RetainedBytes => retainedBytes;

        public void Dispose() => memory?.Dispose();
    }

    /// <summary>Reads an expansion within an already delimited word, including a selector spanning an early brace.</summary>
    internal static BracedParameterScanStatus ScanExpansion(
        ShellScanContext context,
        ShellSource text,
        int startIndex,
        bool doubleQuoted,
        bool capturePayload,
        bool retainSelectorDocuments,
        out int endIndex,
        out ShellSource payload,
        out ParserFailure? error,
        out ParameterSubscriptFailure subscriptFailure,
        out RejectedSelectorCapture rejectedSelector,
        out SelectorDocumentSpelling? selectorDocuments,
        out ExpansionDelimiterFailure? identityFailure)
    {
        var edits = new ParameterSpellingEdits { EditedPayloadMemory = context.SyntaxMemory, RetainSelectorDocuments = retainSelectorDocuments };
        try
        {
            var status = ScanCore(context, text, startIndex, out endIndex, out _, out payload, out _, out _, out _, out error,
                out subscriptFailure, out _, capturePayload, trackRenderedLines: false, ScanPhase.Expansion,
                doubleQuoted && context.ExtendedQuotesDisabled ? LexicalQuotes.RuntimeDoubleQuoted : LexicalQuotes.Preserve,
                ref edits);
            rejectedSelector = edits.RejectedSelector;
            selectorDocuments = edits.SelectorDocuments;
            identityFailure = edits.IdentityFailure;
            return status;
        }
        finally { edits.Dispose(); }
    }

    private static BracedParameterScanStatus ScanCore(
        ShellScanContext context,
        ShellSource text,
        int startIndex,
        out int endIndex,
        out int errorIndex,
        out ShellSource payload,
        out bool containsCommandSubstitution,
        out int renderedLineAdjustment,
        out ParserFailure? error,
        out ParameterSubscriptFailure subscriptFailure,
        out bool hasLateSubscript,
        bool capturePayload)
    {
        var edits = new ParameterSpellingEdits();
        return ScanCore(context, text, startIndex, out endIndex, out errorIndex, out payload, out containsCommandSubstitution,
            out _, out renderedLineAdjustment, out error, out subscriptFailure, out hasLateSubscript, capturePayload,
            trackRenderedLines: false, ScanPhase.Lexical, LexicalQuotes.Preserve, ref edits);
    }

    private static BracedParameterScanStatus ScanCore(
        ShellScanContext context,
        ShellSource text,
        int startIndex,
        out int endIndex,
        out int errorIndex,
        out ShellSource payload,
        out bool containsCommandSubstitution,
        out SubscriptDocumentReads documentReads,
        out int renderedLineAdjustment,
        out ParserFailure? error,
        out ParameterSubscriptFailure subscriptFailure,
        out bool hasLateSubscript,
        bool capturePayload,
        bool trackRenderedLines,
        ScanPhase phase,
        LexicalQuotes quotes,
        ref ParameterSpellingEdits edits, int? openerEnd = null)
    {
        endIndex = startIndex;
        errorIndex = startIndex;
        payload = ShellSource.Empty;
        containsCommandSubstitution = false;
        documentReads = SubscriptDocumentReads.None;
        renderedLineAdjustment = 0;
        error = null;
        subscriptFailure = ParameterSubscriptFailure.None;
        hasLateSubscript = false;
        if (openerEnd is not { } payloadStart && !TryReadOpener(text, startIndex, out payloadStart))
            return BracedParameterScanStatus.NotBraced;
        var reads = phase != ScanPhase.Lexical && quotes == LexicalQuotes.Preserve && !trackRenderedLines
            && !edits.ProjectNameArithmetic && context.HereDocumentReadAhead == null ? context.HereDocumentParameters : null;
        if (reads != null && reads.TryGet(text, startIndex, out var known) && context.TryReuseExpansionDepth(known.Depth))
        {
            endIndex = startIndex + known.Length - 1;
            if (capturePayload)
                payload = text.Slice(startIndex + 2, known.Length - 3);
            return BracedParameterScanStatus.Found;
        }
        if (!context.TryEnter())
            return BracedParameterScanStatus.InvalidNestedSyntax;

        var selectorDelimiters = default(SubscriptDelimiterSpans);
        try
        {
            if (phase == ScanPhase.Expansion
                && context.LegacyOrigin != LegacySubstitutionOrigin.HereDocument && context.HereDocumentReadAhead == null
                && !context.HasCommandSubstitutionLookahead
                && TryScanPlainExpansion(text, startIndex, out var plainEnd, out var plainPayload))
            {
                endIndex = plainEnd;
                if (capturePayload)
                    payload = plainPayload;
                return BracedParameterScanStatus.Found;
            }
            var start = ShellSourceCursor.SkipLineContinuations(text.AsSpan(), payloadStart);
            var lengthForm = start < text.Length && text[start] == (byte)'#';
            var nameStart = lengthForm ? start + 1 : start;
            var nameEnd = ReadSimpleNameEnd(text.AsSpan(), nameStart);
            var cursor = new ShellSourceCursor(text, nameEnd, context);
            var openingBracket = nameEnd > nameStart && nameEnd < text.Length
                && text[nameEnd] == (byte)'[' ? nameEnd : -1;
            var reusableDepth = reads != null && payloadStart == startIndex + 2 && openingBracket < 0
                && !text.AsSpan(payloadStart, nameEnd - payloadStart).Contains((byte)'\\') ? 1 : 0;
            var selectorDepth = 0;
            var selectorEnd = -1;
            var selectorDocuments = SubscriptDocumentReads.None;
            selectorDelimiters = new SubscriptDelimiterSpans(context.SyntaxMemory, capturePayload
                && (phase == ScanPhase.Expansion ? edits.RetainSelectorDocuments : quotes != LexicalQuotes.Preserve),
                includeBareCaptures: phase != ScanPhase.Expansion && lengthForm);
            var ignoredDelimiters = default(SubscriptDelimiterSpans);
            var doubleQuoted = quotes is LexicalQuotes.DoubleQuoted or LexicalQuotes.RuntimeDoubleQuoted;
            var readsDollarQuotes = quotes is LexicalQuotes.Unquoted or LexicalQuotes.DoubleQuoted;
            var quotePattern = doubleQuoted &&
                IsPatternOperator(text, nameEnd == nameStart ? ReadSpecialNameEnd(text, start) : nameEnd);
            var lateSelectorEnd = -1;
            var firstBrace = -1;
            var rejectedSelectorStart = -1;
            var rejectedSelectorDepth = 0;
            var resolveLateSubscripts = phase != ScanPhase.Lexical;
            ParserFailure? incompleteFailure = null;
            var identityOpener = -1;
            var consumedIdentityBrace = -1;
            while (!cursor.IsAtEnd)
            {
                if (cursor.TrySkipReadAheadBodies())
                {
                    reusableDepth = 0;
                    continue;
                }
                if (phase == ScanPhase.Lexical && cursor.TryConsumeShellIdentity())
                {
                    var second = cursor.Position - 1;
                    edits.HasShellIdentityOpener |= HasPrefix(text, second) || CommandSubstitutionScanner.HasPrefix(text, second);
                    continue;
                }
                if (phase != ScanPhase.Lexical && context.LegacyOrigin != LegacySubstitutionOrigin.HereDocument
                    && cursor.Position != identityOpener && (!cursor.IsQuoted || cursor.IsDoubleQuoted) && cursor.Current == (byte)'$'
                    && ShellSourceCursor.TryMatchLogicalText(text, context, cursor.Position, "$$", out var pairEnd)
                    && (HasPrefix(text, pairEnd - 1) || CommandSubstitutionScanner.HasPrefix(text, pairEnd - 1)))
                    identityOpener = pairEnd - 1;
                if (readsDollarQuotes && selectorDepth == 0 && !cursor.IsQuoted && cursor.Current == (byte)'$')
                {
                    var literalStart = cursor.Position;
                    var expandQuotes = !context.ExtendedQuotesDisabled || !doubleQuoted;
                    if (ShellSourceCursor.TryMatchLogicalText(text.AsSpan(), literalStart, "$'", out _))
                    {
                        if (!cursor.TryReadQuotedLiteralSource(out var literal, out _))
                            break;
                        // Bash retains literal quoting in unquoted operands and in pattern operators.
                        // Other double-quoted parameters receive decoded bytes as operand syntax.
                        if (expandQuotes || quotePattern)
                            edits.AddQuote(context, literalStart, cursor.Position, literal, protect: !doubleQuoted || quotePattern);
                        continue;
                    }
                    if (expandQuotes && ShellSourceCursor.TryMatchLogicalText(text.AsSpan(), literalStart, "$\"", out var contentStart))
                        edits.OmitLocalePrefix(context, literalStart, contentStart - 1);
                }
                if (cursor.TryConsumeQuoteOrEscape(quotes != LexicalQuotes.RuntimeDoubleQuoted || quotePattern || selectorDepth != 0))
                {
                    reusableDepth = 0;
                    continue;
                }

                var nestedStart = cursor.Position;
                var previousFailure = context.SubstitutionFailure;
                ref var delimiters = ref (selectorDepth == 0 ? ref ignoredDelimiters : ref selectorDelimiters);
                var nestedResult = cursor.SkipNestedExpansion(BracedParameterRecognition.All, trackRenderedLines, resolveLateSubscripts,
                    selectorDepth == 0 ? quotes : LexicalQuotes.Preserve, ref edits, ref delimiters);
                if (nestedResult is ShellNestedExpansionScan.Complete nested)
                {
                    if (reusableDepth != 0 && reads != null)
                        reusableDepth = nested.Kind == ShellNestedExpansionKind.Parameter && reads.TryGet(text, nestedStart, out var child)
                            ? Math.Max(reusableDepth, child.Depth + 1) : 0;
                    if (nestedStart == identityOpener && nested.Kind == ShellNestedExpansionKind.Parameter)
                        consumedIdentityBrace = nestedStart;
                    containsCommandSubstitution |= nested.ContainsCommandSubstitution;
                    // A surrounding brace reader visits operand captures but skips a bare array selector.
                    if (nested.DocumentReads != SubscriptDocumentReads.None)
                        documentReads |= (selectorDepth == 0 || lengthForm) && nested.Kind != ShellNestedExpansionKind.Parameter
                            ? SubscriptDocumentReads.Delimiter : nested.DocumentReads;
                    if (selectorDepth != 0)
                        selectorDocuments |= nested.DocumentReads;
                    renderedLineAdjustment += nested.RenderedLineAdjustment;
                    hasLateSubscript |= nested.HasLateSubscript;
                    if (nested.ParameterSubscriptFailure is ParameterSubscriptFailure.Direct or ParameterSubscriptFailure.Nested)
                        subscriptFailure = ParameterSubscriptFailure.Nested;
                    if (phase == ScanPhase.Expansion && capturePayload && selectorDepth != 0
                        && previousFailure == SubstitutionSyntaxFailure.None
                        && (context.SubstitutionFailure is SubstitutionSyntaxFailure.HereDocumentSeparator
                            or SubstitutionSyntaxFailure.NestedHereDocumentSeparator))
                    {
                        if (nested.Kind == ShellNestedExpansionKind.Command && !cursor.IsQuoted)
                        {
                            rejectedSelectorStart = nestedStart;
                            rejectedSelectorDepth = selectorDepth;
                        }
                        else if (!lengthForm)
                            edits.RejectedSelector = new RejectedSelectorCapture(default, NeedsParameterDiagnostic: true)
                            {
                                NeedsCaptureEofDiagnostic = nested.Kind == ShellNestedExpansionKind.Command && cursor.IsDoubleQuoted
                                    && !HasParameterNameTerminator(text.AsSpan(openingBracket + 1, nestedStart - openingBracket - 1))
                            };
                    }
                    if (nested.Kind == ShellNestedExpansionKind.Command
                        && (quotes != LexicalQuotes.Preserve || context.RetainSelectorQuoteDocuments && selectorDepth == 0)
                        && context.TryGetCommandSubstitution(text, nestedStart, out var cached))
                    {
                        if (cached.Substitution is CommandSubstitutionSyntax.Parsed normalized)
                        {
                            if (quotes != LexicalQuotes.Preserve
                                && (normalized.HasDiagnosticSpelling || selectorDepth == 0 && normalized.CanRenderBody))
                                edits.AddCapture(context, nestedStart, cursor.Position, normalized);
                            else if (quotes == LexicalQuotes.Preserve && context.RetainSelectorQuoteDocuments && capturePayload
                                && normalized is { Script.HasHereDocuments: true, HasDecodedNulWord: false })
                                edits.AddSelectorDocument(context, nestedStart, cursor.Position, normalized, CaptureDocumentRead.QuotedSelector);
                        }
                        else if (readsDollarQuotes && cached.Substitution is CommandSubstitutionSyntax.Legacy { RemovedLineContinuations: > 0 } legacy
                            && (selectorDepth == 0 || edits.NormalizeLegacyCaptures && text.TryGetViewOffset(legacy.Spelling, out _)))
                            edits.AddCapture(context, nestedStart, cursor.Position, legacy);
                    }
                    else if (nested.Kind == ShellNestedExpansionKind.Arithmetic && edits.ProjectNameArithmetic)
                        edits.AddArithmetic(context, text, nestedStart, cursor.Position, nested.ContainsCommandSubstitution);
                    else if (quotes != LexicalQuotes.Preserve && (nested.Kind == ShellNestedExpansionKind.Arithmetic
                            || nested.Kind == ShellNestedExpansionKind.Parameter && selectorDepth != 0)
                        && nested.ContainsCommandSubstitution
                        && (context.SubstitutionFailure is SubstitutionSyntaxFailure.HereDocumentSeparator
                            or SubstitutionSyntaxFailure.NestedHereDocumentSeparator or SubstitutionSyntaxFailure.MissingPipelinePrefixCommand
                            or SubstitutionSyntaxFailure.NestedPipelinePrefixCommand))
                        SyntaxRenderer.AddDiagnosticCaptureEdits(text, nestedStart, cursor.Position, context, ref edits);
                    else if (nested.Kind == ShellNestedExpansionKind.Arithmetic && nested.ContainsCommandSubstitution && edits.NormalizeLegacyCaptures)
                        AddArithmeticLegacyEdits(context, text, nestedStart, cursor.Position, ref edits);
                    continue;
                }

                if (nestedResult is ShellNestedExpansionScan.Incomplete incomplete)
                {
                    if (nestedStart == identityOpener)
                    {
                        var diagnostic = incomplete.Failure;
                        if (diagnostic == null && incomplete.Kind == ShellNestedExpansionKind.Command)
                            diagnostic = new ParserFailure(new SyntaxError("Unterminated command substitution.", text.Length), ParserFailureKind.Delimiter)
                            { UnclosedDelimiter = new UnclosedDelimiter(')', text.Length) };
                        edits.RecordIdentityFailure(text, nestedStart, incomplete.Kind, diagnostic);
                    }
                    errorIndex = cursor.Position;
                    if (phase != ScanPhase.Expansion)
                        incompleteFailure = incomplete.Failure;
                    var unclosedHereDocumentBacktick = phase == ScanPhase.Expansion
                        && context.LegacyOrigin == LegacySubstitutionOrigin.HereDocument
                        && incomplete.Failure?.UnclosedDelimiter?.Delimiter == '`';
                    if (incomplete.Kind == ShellNestedExpansionKind.Command && lateSelectorEnd < 0 && !unclosedHereDocumentBacktick)
                    {
                        error = incompleteFailure;
                        return BracedParameterScanStatus.UnterminatedCommandSubstitution;
                    }
                    if (resolveLateSubscripts && incomplete.ParameterSubscriptFailure != ParameterSubscriptFailure.None)
                        subscriptFailure = ParameterSubscriptFailure.Nested;
                    break;
                }

                if (nestedResult is ShellNestedExpansionScan.Invalid invalid)
                {
                    if (nestedStart == identityOpener)
                        edits.RecordIdentityFailure(text, nestedStart, invalid.Kind, invalid.Failure);
                    errorIndex = cursor.Position;
                    error = invalid.Failure;
                    return BracedParameterScanStatus.InvalidNestedSyntax;
                }

                if (!cursor.IsDoubleQuoted && cursor.Current == (byte)'}')
                {
                    if (selectorDepth != 0 && lateSelectorEnd >= 0)
                    {
                        cursor.Advance();
                        continue;
                    }
                    // Operand boundaries treat the leading '#' as an operator. A directly
                    // reached length expression scans its name through the array selector.
                    var failureBeforeLookahead = context.SubstitutionFailure;
                    if (selectorDepth != 0 && resolveLateSubscripts && (!lengthForm || phase == ScanPhase.Expansion)
                        && context.TryScanLateSubscript(text, openingBracket, cursor.Position, out lateSelectorEnd))
                    {
                        hasLateSubscript = true;
                        firstBrace = cursor.Position;
                        if (capturePayload)
                        {
                            context.SubstitutionFailure = failureBeforeLookahead;
                            cursor.Advance();
                        }
                        else
                        {
                            selectorDepth = 0;
                            cursor = new ShellSourceCursor(text, lateSelectorEnd + 1, context);
                        }
                        continue;
                    }

                    endIndex = cursor.Position;
                    if (selectorDepth != 0)
                        subscriptFailure = lengthForm ? ParameterSubscriptFailure.Length : ParameterSubscriptFailure.Direct;
                    if (reusableDepth != 0 && reads != null)
                    {
                        // The scan found only original payload bytes and reusable nested parameters.
                        if (phase == ScanPhase.Operand)
                            reads.Remember(text, startIndex, endIndex + 1 - startIndex, reusableDepth);
                        if (capturePayload)
                            payload = text.Slice(payloadStart, endIndex - payloadStart);
                    }
                    else if (capturePayload)
                        payload = edits.BuildPayload(context, text, payloadStart, endIndex, ref renderedLineAdjustment,
                            retainCaptures: phase != ScanPhase.Expansion);
                    if (phase == ScanPhase.Expansion && selectorDelimiters.Enabled
                        && selectorDocuments != SubscriptDocumentReads.None && selectorDepth == 0 && lateSelectorEnd < 0)
                    {
                        edits.SelectorDocuments = new SelectorDocumentSpelling((openingBracket + 1)..(selectorEnd - 1), selectorDelimiters);
                        // Expansion owns the ranges after the completed payload has been handed off.
                        selectorDelimiters = default;
                    }
                    return BracedParameterScanStatus.Found;
                }

                if (cursor.Position == openingBracket || selectorDepth != 0 && !cursor.IsQuoted)
                {
                    if (cursor.Current == (byte)'[')
                        selectorDepth++;
                    else if (cursor.Current == (byte)']')
                    {
                        if (selectorDepth == rejectedSelectorDepth)
                        {
                            edits.RejectedSelector = new RejectedSelectorCapture(
                                text.Slice(rejectedSelectorStart, cursor.Position - rejectedSelectorStart), NeedsParameterDiagnostic: false);
                            rejectedSelectorDepth = 0;
                        }
                        selectorDepth--;
                        if (selectorDepth == 0)
                        {
                            selectorEnd = cursor.Position + 1;
                            if (phase != ScanPhase.Expansion)
                            {
                                if (selectorDelimiters.Enabled && selectorDocuments != SubscriptDocumentReads.None && lateSelectorEnd < 0
                                    && context.SubstitutionFailure == SubstitutionSyntaxFailure.None)
                                    KeepSelectorDocuments(text[(openingBracket + 1)..cursor.Position], openingBracket + 1,
                                        context, selectorDelimiters.Ranges, ref edits);
                                selectorDelimiters.Release();
                            }
                            if (doubleQuoted)
                                quotePattern = IsPatternOperator(text, selectorEnd);
                        }
                    }
                }
                cursor.Advance();
            }

            errorIndex = cursor.Position;
            if (lateSelectorEnd >= 0)
            {
                subscriptFailure = lengthForm ? ParameterSubscriptFailure.Length : ParameterSubscriptFailure.Direct;
                var next = ShellSourceCursor.SkipLineContinuations(text.AsSpan(), lateSelectorEnd + 1);
                var completeName = next == text.Length || ParameterNameTerminators.Contains(text[next]);
                endIndex = completeName ? lateSelectorEnd : firstBrace;
                if (capturePayload)
                {
                    var payloadEnd = completeName ? endIndex + 1 : endIndex;
                    payload = ShellSourceCursor.PrepareExpansionSource(context,
                        text.Slice(payloadStart, payloadEnd - payloadStart), ref renderedLineAdjustment);
                }
                return completeName ? BracedParameterScanStatus.MissingBraceAfterSelector : BracedParameterScanStatus.Found;
            }
            if (hasLateSubscript)
                subscriptFailure = ParameterSubscriptFailure.Nested;
            if (consumedIdentityBrace >= 0)
                edits.IdentityFailure ??= new ExpansionDelimiterFailure(ShellNestedExpansionKind.Parameter, consumedIdentityBrace, null);
            if (phase == ScanPhase.Expansion && context.LegacyOrigin == LegacySubstitutionOrigin.HereDocument)
            {
                var operandStart = openingBracket >= 0 ? selectorEnd
                    : nameEnd != nameStart ? nameEnd : ReadSpecialNameEnd(text, start);
                // These special parameter spellings enter the brace reader even without a suffix.
                if (start < text.Length && (text[start] == (byte)'@'
                    || lengthForm && nameStart < text.Length && text[nameStart] is (byte)'@' or (byte)'?'))
                    return BracedParameterScanStatus.UnterminatedOperand;
                if (operandStart > start && operandStart < text.Length && ParameterNameTerminators.Contains(text[operandStart]))
                    return BracedParameterScanStatus.UnterminatedOperand;
            }
            if (phase != ScanPhase.Expansion)
                error = incompleteFailure ?? new ParserFailure(
                    new SyntaxError("Unterminated parameter expansion.", errorIndex), ParserFailureKind.Delimiter)
                {
                    UnclosedDelimiter = cursor.UnclosedQuote
                        ?? new UnclosedDelimiter('}', payloadStart - 1) { AtOpeningDelimiter = true }
                };
            return BracedParameterScanStatus.Unterminated;
        }
        finally
        {
            selectorDelimiters.Release();
            context.Exit();
        }

        static void AddArithmeticLegacyEdits(ShellScanContext context, ShellSource source, int start, int end,
            ref ParameterSpellingEdits edits)
        {
            var operand = source.Slice(start, end - start);
            var bytes = operand.AsSpan();
            if (bytes.IndexOf("\\\n"u8) < 0)
                return;
            for (var position = 0; position < bytes.Length; position++)
            {
                var next = bytes[position..].IndexOfAny((byte)'$', (byte)'`');
                if (next < 0)
                    break;
                position += next;
                if (!context.TryGetCommandSubstitution(operand, position, out var cached))
                    continue;
                if (cached.Substitution is CommandSubstitutionSyntax.Legacy { RemovedLineContinuations: > 0 } legacy)
                    edits.AddCapture(context, start + position, start + position + cached.Length, legacy);
                // A modern capture applies its own replay or authored spelling rules.
                position += cached.Length - 1;
            }
        }
    }

    private static void KeepSelectorDocuments(ShellSource source, int offset, ShellScanContext scan,
        IReadOnlyList<Range>? delimiters, ref ParameterSpellingEdits edits)
    {
        // A brace scan visits the complete selector. Double-quote discovery also
        // reads captures in a length expression, where the leading '#' starts an operator.
        var next = 0;
        var delimiterIndex = 0;
        while (true)
        {
            var position = SyntaxRenderer.FindNextCapture(source, scan, next, readAheadOnly: false,
                CancellationToken.None, out var capture);
            if (position < 0)
                return;
            next = position + capture.Length;
            if (capture.Substitution is CommandSubstitutionSyntax.Parsed { Script.HasHereDocuments: true, HasDecodedNulWord: false })
            {
                var read = IsInDelimiter(offset + position)
                    ? CaptureDocumentRead.QuotedSelector : CaptureDocumentRead.Selector;
                edits.AddSelectorDocument(scan, offset + position, offset + next, capture.Substitution, read);
            }
        }

        bool IsInDelimiter(int position)
        {
            if (delimiters == null)
                return false;
            while (delimiterIndex < delimiters.Count && delimiters[delimiterIndex].End.Value <= position)
                delimiterIndex++;
            return delimiterIndex < delimiters.Count && delimiters[delimiterIndex].Start.Value <= position;
        }
    }

    private static bool IsPatternOperator(ShellSource text, int position)
    {
        position = ShellSourceCursor.SkipLineContinuations(text.AsSpan(), position);
        return position < text.Length && "#%/^,"u8.Contains(text[position]);
    }

    private static bool HasParameterNameTerminator(ReadOnlySpan<byte> selectorPrefix)
    {
        // The unquoted parameter reader falls back to its name terminators when rereading a failed selector.
        for (var offset = 0; offset < selectorPrefix.Length; offset++)
        {
            var value = selectorPrefix[offset];
            if (value == (byte)'\\')
                offset++;
            else if (ParameterNameTerminators.Contains(value))
                return true;
        }
        return false;
    }

    private static int ReadSpecialNameEnd(ShellSource text, int position)
    {
        var bytes = text.AsSpan();
        if (position < bytes.Length && bytes[position] == (byte)'!')
            position = ShellSourceCursor.SkipLineContinuations(bytes, position + 1);
        if (position < bytes.Length && "@*#?-$!"u8.Contains(bytes[position]))
            return position + 1;
        while (position < bytes.Length && bytes[position] is >= (byte)'0' and <= (byte)'9')
            position = ShellSourceCursor.SkipLineContinuations(bytes, position + 1);
        return position;
    }

    /// <summary>Shares ordered edits on the physical backing through nested parameter scans.</summary>
    internal struct ParameterSpellingEdits
    {
        private List<Edit>? _edits;
        private MemoryCapacity? _scratch;
        private List<SpellingCapture>? _captures;
        private bool _hasQuoteEdits;
        private bool _endsAtCapture;
        private bool _payloadUsesWorkspace;

        internal readonly bool HasEdits => _edits != null;
        internal MemoryCapacity? EditedPayloadMemory { get; init; }
        internal RejectedSelectorCapture RejectedSelector { get; set; }
        internal bool RetainSelectorDocuments { get; init; }
        internal bool ProjectNameArithmetic { get; init; }
        internal bool NormalizeLegacyCaptures { get; init; }
        internal SelectorDocumentSpelling? SelectorDocuments { get; set; }
        internal bool HasUnprotectedEdits { get; private set; }
        internal bool HasShellIdentityOpener { get; set; }
        internal ExpansionDelimiterFailure? IdentityFailure { get; set; }

        internal void RecordIdentityFailure(ShellSource source, int opener, ShellNestedExpansionKind kind, ParserFailure? diagnostic)
        {
            if (kind == ShellNestedExpansionKind.Command && diagnostic?.UnexpectedToken == null
                && ShellSourceCursor.TryMatchLogicalText(source.AsSpan(), opener, "$((", out _))
                kind = ShellNestedExpansionKind.Arithmetic;
            IdentityFailure ??= new ExpansionDelimiterFailure(kind, opener, diagnostic);
        }
        internal bool EndsAtDecodedNul { get; private set; }
        internal readonly IReadOnlyList<SpellingCapture>? Captures => _captures;

        internal void AddQuote(ShellScanContext context, int start, int end, ShellSource literal, bool protect)
        {
            var edits = PrepareEdit(context);
            var before = _scratch?.Bytes ?? 0;
            var visible = context.HereDocumentReadAhead?.CopyWithoutBodies(literal, _scratch) ?? literal;
            var projectionCharge = (_scratch?.Bytes ?? 0) - before;
            var value = ShellEscapeDecoder.DecodeAnsiCValue(visible.ToValue(), _scratch, out var decodedNul);
            // An unchanged value still borrows its visible spelling through final assembly.
            if (projectionCharge != 0 && _scratch != null && !value.Bytes.Equals(visible.Bytes))
                _scratch.Resize(_scratch.Bytes - projectionCharge);
            edits.Add(new Edit(start, end, value, protect, null, EndsAtDecodedNul: !protect && decodedNul));
            _hasQuoteEdits = true;
            HasUnprotectedEdits |= !protect;
        }

        internal void OmitLocalePrefix(ShellScanContext context, int start, int end)
        {
            // The invariant locale leaves the surrounding double quotes and their payload intact.
            PrepareEdit(context).Add(new Edit(start, end, default, Protect: false, null, EndsAtDecodedNul: false));
            _hasQuoteEdits = true;
        }

        internal void AddCapture(ShellScanContext context, int start, int end, CommandSubstitutionSyntax capture)
        {
            var endsAtNul = capture is CommandSubstitutionSyntax.Parsed { AdjacentSpelling.EndsAtDecodedNul: true };
            PrepareEdit(context).Add(new Edit(start, end, default, Protect: false, capture, endsAtNul));
            _endsAtCapture |= endsAtNul;
        }

        internal void AddArithmetic(ShellScanContext context, ShellSource source, int start, int end,
            bool containsCommandSubstitution)
        {
            var workspace = _scratch;
            var before = workspace?.Bytes ?? 0;
            var projectionCharge = 0L;
            try
            {
                var spelling = ShellSourceCursor.ReadArithmeticSpelling(context, source, start, end, ref workspace,
                    context.SyntaxMemory?.Budget, containsCommandSubstitution, NormalizeLegacyCaptures);
                projectionCharge = (workspace?.Bytes ?? 0) - before;
                if (spelling.Operand is { Captures: null, EndsAtDecodedNul: false }
                    && spelling.OperandStart == start + spelling.Opening.Length && end == spelling.OperandEnd + spelling.Closing.Length
                    && source.Bytes.Slice(spelling.OperandStart, spelling.OperandEnd - spelling.OperandStart).Equals(spelling.Operand.Source.Bytes))
                    return;

                _scratch = workspace;
                var edits = PrepareEdit(context);
                using var output = ByteMemoryBuilder.CreateForPublication(0, _scratch);
                if (!SyntaxRenderer.TryAppendNameArithmetic(spelling, output, _scratch?.Budget))
                    throw new ByteMemoryBuilder.LimitExceededException();
                var value = ShellValue.FromBytes(output.TakeCompactMemory());
                edits.Add(new Edit(start, end, value, Protect: false, null, spelling.Operand.EndsAtDecodedNul));
                _hasQuoteEdits = true;
            }
            finally
            {
                if (!ReferenceEquals(workspace, _scratch))
                    workspace?.Dispose();
                else if (projectionCharge != 0 && workspace != null)
                    workspace.Resize(workspace.Bytes - projectionCharge);
            }
        }

        internal void AddSelectorDocument(ShellScanContext context, int start, int end, CommandSubstitutionSyntax capture,
            CaptureDocumentRead read) =>
            PrepareEdit(context).Add(new Edit(start, end, default, Protect: false, capture, EndsAtDecodedNul: false)
                { DocumentRead = read });

        private List<Edit> PrepareEdit(ShellScanContext context)
        {
            if (_edits == null)
            {
                context.GetWorkspace(ref _scratch)?.Grow(32);
                _edits = [];
            }
            _scratch?.PrepareListCapacity(_edits, 1);
            return _edits;
        }

        internal ShellSource BuildPayload(ShellScanContext context, ShellSource source, int start, int end,
            ref int adjustment, bool retainCaptures)
        {
            var payload = source.Slice(start, end - start);
            if (_edits == null)
            {
                var normalized = ShellSourceCursor.PrepareExpansionSource(context, payload, ref adjustment,
                    EditedPayloadMemory, ref _scratch);
                _payloadUsesWorkspace = _scratch != null && !normalized.IsEmpty;
                return normalized;
            }
            var payloadMemory = EditedPayloadMemory ?? _scratch;
            if (!_hasQuoteEdits && !_endsAtCapture && context.HereDocumentReadAhead == null && payload.AsSpan().IndexOf("\\\n"u8) < 0)
            {
                // Display-only edits can retain the operand bytes and the capture offsets.
                if (retainCaptures)
                {
                    foreach (var edit in _edits)
                        if (edit.Capture is { } capture)
                            KeepCapture(payloadMemory, edit.Start - start, edit.End - edit.Start, capture, edit.DocumentRead);
                }
                return payload;
            }
            using var output = _scratch is { } scratch ? new ByteMemoryBuilder(0, scratch)
                : ByteMemoryBuilder.CreateUnaccounted(0);
            foreach (var edit in _edits)
            {
                ShellSourceCursor.AppendExpansionSource(context, source.Slice(start, edit.Start - start), output, ref adjustment, ref _scratch);
                if (NormalizeLegacyCaptures && edit.Capture is CommandSubstitutionSyntax.Legacy legacy
                    && source.TryGetViewOffset(legacy.Spelling, out _))
                {
                    if (!CommandSubstitutionScanner.TryAppendLegacyWordSpelling(legacy, output, CancellationToken.None))
                        throw new ByteMemoryBuilder.LimitExceededException();
                }
                else if (edit.Capture is { } capture)
                {
                    var offset = output.Length;
                    ShellSourceCursor.AppendExpansionSource(context, source.Slice(edit.Start, edit.End - edit.Start), output, ref adjustment,
                        ref _scratch);
                    if (retainCaptures)
                        KeepCapture(payloadMemory, offset, output.Length - offset, capture, edit.DocumentRead);
                }
                else if (edit.Protect)
                {
                    if (!ShellArgumentEscaping.TryAppendLiteralSingleQuoted(output, edit.Value.Bytes.Span))
                        throw new ByteMemoryBuilder.LimitExceededException();
                }
                else
                    output.Append(edit.Value.Bytes.Span);
                if (edit.EndsAtDecodedNul)
                {
                    EndsAtDecodedNul = true;
                    break;
                }
                start = edit.End;
            }
            if (!EndsAtDecodedNul)
                ShellSourceCursor.AppendExpansionSource(context, source.Slice(start, end - start), output, ref adjustment, ref _scratch);
            _payloadUsesWorkspace = EditedPayloadMemory == null && output.Length != 0;
            return ShellSource.FromBytes(output.ToCompactMemory(payloadMemory));
        }

        private void KeepCapture(MemoryCapacity? memory, int offset, int length, CommandSubstitutionSyntax capture,
            CaptureDocumentRead read)
        {
            if (_captures == null)
            {
                memory?.Grow(32);
                _captures = [];
            }
            memory?.PrepareListCapacity(_captures, 1);
            _captures.Add(new SpellingCapture(offset, length, capture) { DocumentRead = read });
        }

        internal PayloadWorkspace TakePayloadWorkspace(ShellSource payload)
        {
            if (EditedPayloadMemory != null || _scratch is not { } workspace || (!_payloadUsesWorkspace && _captures == null))
                return default;

            var retained = _captures == null ? 0 : 32 + MemoryCapacity.ArrayBackingBytes<SpellingCapture>(_captures.Capacity);
            if (_payloadUsesWorkspace)
            {
                if (!MemoryMarshal.TryGetArray(payload.Bytes, out var array) || array.Array is not { } backing)
                    throw new InvalidOperationException("Rebuilt parameter spelling must have an array backing.");
                retained += MemoryCapacity.ArrayBackingBytes<byte>(backing.Length);
            }
            workspace.Resize(retained);
            workspace.ReleaseUnusedCapacityOnPublication();
            _scratch = null;
            return new PayloadWorkspace(workspace, retained);
        }

        internal readonly void Dispose() => _scratch?.Dispose();

        private readonly record struct Edit(int Start, int End, ShellValue Value, bool Protect,
            CommandSubstitutionSyntax? Capture, bool EndsAtDecodedNul)
        {
            internal CaptureDocumentRead DocumentRead { get; init; }
        }
    }

    private static int ReadSimpleNameEnd(ReadOnlySpan<byte> text, int start)
    {
        var index = ShellSourceCursor.SkipLineContinuations(text, start);
        if (index < text.Length && text[index] == (byte)'!')
            index = ShellSourceCursor.SkipLineContinuations(text, index + 1);
        var end = ShellSourceCursor.ReadIdentifierEnd(text, index);
        return end == index ? start : end;
    }
}

/// <summary>Tracks authored source and reusable parameter extents for one expanded here-document.</summary>
internal sealed class HereDocumentParameterReads(ShellSource source, IMemoryBudget budget) : IDisposable
{
    private readonly MemoryCapacity _memory = new(budget, 0);
    private Dictionary<int, Entry>? _extents;
    private int _lastOffset = -1;
    private bool _sourceHasNoPossibleComment;
    private bool? _sourceHasDoubleQuote;

    internal readonly record struct Extent(int Length, int Depth);
    private readonly record struct Entry(Extent Extent, int PreviousOffset);

    internal ShellSource Source => source;

    private bool ContainsSource(ShellSource view) => source.TryGetViewOffset(view, out _);

    internal void RetireExtents()
    {
        // Remove just the previous parameter's entries and reuse the dictionary's existing capacity.
        for (var offset = _lastOffset; offset >= 0 && _extents?.Remove(offset, out var entry) == true;)
            offset = entry.PreviousOffset;
        _lastOffset = -1;
    }

    internal bool HasPossibleArithmeticComment(ShellSource view)
    {
        if (_sourceHasNoPossibleComment && ContainsSource(view))
            return false;
        var result = ArithmeticExpansionScanner.HasPossibleExpansionComment(view.AsSpan());
        if (!result && source.Bytes.Equals(view.Bytes))
            _sourceHasNoPossibleComment = true;
        return result;
    }

    internal bool ContainsDoubleQuote(ShellSource view)
    {
        if (!ContainsSource(view))
            return view.AsSpan().Contains((byte)'"');
        var sourceHasQuote = _sourceHasDoubleQuote ??= source.AsSpan().Contains((byte)'"');
        return sourceHasQuote && (view.Length == source.Length || view.AsSpan().Contains((byte)'"'));
    }

    internal bool TryGet(ShellSource view, int start, out Extent extent)
    {
        if (_extents is { Count: > 0 } extents && source.TryGetViewOffset(view, out var offset)
            && extents.TryGetValue(offset + start, out var entry) && entry.Extent.Length <= view.Length - start)
        {
            extent = entry.Extent;
            return true;
        }
        extent = default;
        return false;
    }

    internal void Remember(ShellSource view, int start, int length, int depth)
    {
        if (!source.TryGetViewOffset(view, out var offset))
            return;
        var extents = _extents ??= [];
        var key = offset + start;
        if (!extents.ContainsKey(key) && _memory.TryPrepareDictionaryCapacity(extents, bytesPerEntry: 32))
        {
            extents.Add(key, new Entry(new Extent(length, depth), _lastOffset));
            _lastOffset = key;
        }
    }

    public void Dispose() => _memory.Dispose();
}

/// <summary>The narrowed diagnostic operand or the outer parameter failure after a rejected selector.</summary>
internal readonly record struct RejectedSelectorCapture(ShellSource Operand, bool NeedsParameterDiagnostic)
{
    internal bool NeedsCaptureEofDiagnostic { get; init; }
}

internal enum ParameterSubscriptFailure : byte { None, Direct, Nested, Length }

internal enum BracedParameterScanStatus
{
    /// <summary>The requested position does not begin <c>${</c>.</summary>
    NotBraced,

    /// <summary>A complete expansion and closing brace were found.</summary>
    Found,

    /// <summary>A complete array name precedes end of word without an enclosing brace.</summary>
    MissingBraceAfterSelector,

    /// <summary>The outer expansion or a non-command nested expansion is incomplete.</summary>
    Unterminated,
    /// <summary>An unclosed here-document parameter reached the brace-delimited operand reader.</summary>
    UnterminatedOperand,

    /// <summary>A nested command substitution is incomplete.</summary>
    UnterminatedCommandSubstitution,

    /// <summary>A nested expansion has a closing delimiter candidate but invalid syntax.</summary>
    InvalidNestedSyntax,
}

internal readonly record struct ExpansionDelimiterFailure(
    ShellNestedExpansionKind Kind, int Opener, ParserFailure? Diagnostic);
