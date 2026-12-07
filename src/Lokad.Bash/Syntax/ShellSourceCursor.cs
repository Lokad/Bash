using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>Traverses shell source while applying shared quote, escape, and nested-expansion rules.</summary>
internal sealed class ShellSourceCursor
{
    /// <summary>Bounds recursive scanner composition before it can threaten the CLR stack.</summary>
    internal const int MaximumNestedExpansionDepth = 256;

    /// <summary>The immutable complete source being scanned.</summary>
    private readonly ShellSource _text;

    /// <summary>The recursion budget shared by mutually recursive nested scanners.</summary>
    private readonly ShellScanContext _context;

    /// <summary>The currently open shell quote, if any.</summary>
    private ShellQuoteKind _quote;
    private int _quoteStart;

    /// <summary>Creates a cursor at one validated source position with no open quote.</summary>
    public ShellSourceCursor(ShellSource text, int position)
        : this(text, position, new ShellScanContext())
    {
    }

    internal ShellSourceCursor(ShellSource text, int position, ShellScanContext context)
    {
        if (position < 0 || position > text.Length)
            throw new System.ArgumentOutOfRangeException(nameof(position));

        _text = text;
        _context = context;
        Position = position;
    }

    internal ShellSourceCursor(ShellSource text, int position, ShellScanContext context, ShellQuoteKind quote)
        : this(text, position, context) => _quote = quote;

    /// <summary>Gets the next source position to inspect.</summary>
    public int Position { get; private set; }

    /// <summary>Gets whether no source byte remains.</summary>
    public bool IsAtEnd => Position >= _text.Length;

    /// <summary>Gets the current byte.</summary>
    /// <exception cref="System.InvalidOperationException">Thrown at end of input.</exception>
    public byte Current => !IsAtEnd
        ? _text[Position]
        : throw new System.InvalidOperationException("The shell source cursor is at end of input.");

    /// <summary>Gets whether scanning is inside single, double or ANSI-C quotes.</summary>
    public bool IsQuoted => _quote != ShellQuoteKind.None;

    /// <summary>Gets whether scanning is specifically inside double quotes.</summary>
    public bool IsDoubleQuoted => _quote == ShellQuoteKind.Double;

    /// <summary>Returns the open quote's closing character and physical opening position.</summary>
    internal UnclosedDelimiter? UnclosedQuote => !IsQuoted ? null
        : new UnclosedDelimiter(IsDoubleQuoted ? '"' : '\'', _quoteStart) { AtOpeningDelimiter = true };

    /// <summary>Advances one byte, never moving beyond the end position.</summary>
    public void Advance()
    {
        if (!IsAtEnd)
            Position++;
    }

    /// <summary>Skips a span already classified by the caller, retaining quote state.</summary>
    internal void Skip(int length) => Position += length;

    internal bool TrySkipBraceParameterOpener(out bool protectedParameter)
    {
        protectedParameter = false;
        if (Current != (byte)'$' || _quote is not (ShellQuoteKind.None or ShellQuoteKind.Double)
            || !TryMatchLogicalText(_text.AsSpan(), Position, "${", out var after))
            return false;
        protectedParameter = !IsDoubleQuoted;
        Position = after;
        return true;
    }

    internal bool TrySkipReadAheadBodies()
    {
        var next = _context.HereDocumentReadAhead?.SkipBodies(_text, Position) ?? Position;
        if (next == Position)
            return false;
        Position = next;
        return true;
    }

    internal bool TrySkipCommandSubstitutionLookahead()
    {
        if (Current is not ((byte)'$' or (byte)'`') || !_context.TryGetCommandSubstitution(_text, Position, out var cached))
            return false;
        Position += cached.Length;
        return true;
    }

    /// <summary>Consumes a backtick word in a projection that only needs its source boundary.</summary>
    internal bool TrySkipLegacySpelling(out bool hasContinuations)
    {
        hasContinuations = false;
        if (Current != (byte)'`' || _quote is ShellQuoteKind.Single or ShellQuoteKind.AnsiC
            || !CommandSubstitutionScanner.TryScanLegacySpelling(_context, _text, Position, IsDoubleQuoted,
                out var end, out hasContinuations))
            return false;
        Position = end + 1;
        return true;
    }

    /// <summary>Skips consecutive backslash-LF pairs, retaining physical source offsets.</summary>
    public static int SkipLineContinuations(ReadOnlySpan<byte> source, int position)
    {
        while (position < source.Length - 1 && source[position] == (byte)'\\' && source[position + 1] == (byte)'\n')
            position += 2;
        return position;
    }

    /// <summary>Reads an identifier from its first byte, retaining physical continuation offsets.</summary>
    internal static int ReadIdentifierEnd(ReadOnlySpan<byte> source, int start)
    {
        if (start == source.Length || !VariableNames.IsNameStart((char)source[start]))
            return start;
        var index = start;
        do { index = SkipLineContinuations(source, index + 1); }
        while (index < source.Length && VariableNames.IsNamePart((char)source[index]));
        return index;
    }

    /// <summary>Finds the last braced or dollar-quote spelling that could require a quote-mode reread.</summary>
    /// <remarks>Keep dollar quotes because decoding their bytes can introduce expansion syntax.</remarks>
    internal static int FindLastExtendedQuoteMarker(ReadOnlySpan<byte> source, CancellationToken cancellationToken)
    {
        const int ScanWindow = 4096;
        var end = source.Length;
        while (end > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = Math.Max(0, end - ScanWindow);
            var relative = source[start..end].LastIndexOf((byte)'$');
            if (relative < 0)
            {
                end = start;
                continue;
            }
            var dollar = start + relative;
            var next = SkipLineContinuations(source, dollar + 1);
            if (next < source.Length && source[next] is (byte)'{' or (byte)'\'' or (byte)'"')
                return dollar;
            end = dollar;
        }
        return -1;
    }

    internal bool TrySkipLineContinuations()
    {
        if (_quote is ShellQuoteKind.Single or ShellQuoteKind.AnsiC)
            return false;
        var next = SkipLineContinuations(_text.AsSpan(), Position);
        if (next == Position)
            return false;
        Position = next;
        return true;
    }

    /// <summary>Skips token spaces, tabs and backslash-LF pairs, but no physical newline or CR.</summary>
    public static int SkipTokenSpacing(ReadOnlySpan<byte> source, int position)
    {
        while (true)
        {
            position = SkipLineContinuations(source, position);
            if (position >= source.Length || source[position] is not ((byte)' ' or (byte)'\t'))
                return position;
            position++;
        }
    }

    /// <summary>Skips an already selected line comment; only LF ends it, including after backslash.</summary>
    internal static int SkipComment(ReadOnlySpan<byte> source, int position)
    {
        var length = source[position..].IndexOf((byte)'\n');
        return length < 0 ? source.Length : position + length;
    }

    internal bool TrySkipArithmeticExpansionComment()
    {
        if (IsQuoted || Current != (byte)'#' || Position == 0
            || _text[Position - 1] is not ((byte)' ' or (byte)'\t' or (byte)'\n'))
            return false;
        Position = SkipComment(_text.AsSpan(), Position);
        return true;
    }

    internal static bool HasUnclosedParameter(ShellSource source, ShellScanContext context, bool skipComments,
        CancellationToken cancellationToken)
    {
        var cursor = new ShellSourceCursor(source, 0, context);
        while (!cursor.IsAtEnd)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (skipComments && cursor.TrySkipArithmeticExpansionComment() || cursor.TryConsumeQuoteOrEscape())
                continue;
            switch (cursor.SkipNestedExpansion(BracedParameterRecognition.All))
            {
                case ShellNestedExpansionScan.Complete:
                    continue;
                case ShellNestedExpansionScan.Incomplete { Kind: ShellNestedExpansionKind.Parameter }:
                case ShellNestedExpansionScan.Invalid { Kind: ShellNestedExpansionKind.Parameter }:
                    return true;
                default:
                    cursor.Advance();
                    break;
            }
        }
        return false;
    }

    /// <summary>Checks reached arithmetic spelling, including the parentheses of unquoted nested captures.</summary>
    internal static bool HasBalancedOperandParentheses(ShellSource source, ShellScanContext context,
        ShellScanContext? authoredCaptures, IReadOnlyList<Range> renderedCaptures)
    {
        var cursor = new ShellSourceCursor(source, 0, context);
        var balance = 0;
        var nextCapture = 0;
        while (!cursor.IsAtEnd)
        {
            if (cursor.TryConsumeQuoteOrEscape(recognizeAnsiC: false))
                continue;
            if (cursor.IsDoubleQuoted && cursor.Current is (byte)'$' or (byte)'`')
            {
                while (nextCapture < renderedCaptures.Count && renderedCaptures[nextCapture].Start.Value < cursor.Position)
                    nextCapture++;
                if (nextCapture < renderedCaptures.Count && renderedCaptures[nextCapture].Start.Value == cursor.Position)
                {
                    cursor.Position = renderedCaptures[nextCapture++].End.Value;
                    continue;
                }
                if (authoredCaptures != null && authoredCaptures.TryGetCommandSubstitution(source, cursor.Position, out var cached))
                {
                    cursor.Position += cached.Length;
                    continue;
                }
                if (cursor.SkipNestedExpansion(BracedParameterRecognition.All) is ShellNestedExpansionScan.Complete)
                    continue;
            }
            if (!cursor.IsQuoted)
            {
                if (cursor.Current == (byte)'(')
                    balance++;
                else if (cursor.Current == (byte)')' && --balance < 0)
                    return false;
            }
            cursor.Advance();
        }
        return balance == 0;
    }

    /// <summary>Reads one ordinary or ANSI-C literal, retaining its physical span even after decoded NUL.</summary>
    internal bool TryReadQuotedLiteral(out ShellValue value, bool allowUnterminated)
    {
        value = default;
        if (!TryReadQuotedLiteralSource(out var payload, out var kind, allowUnterminated))
            return false;
        var memory = _context.SyntaxMemory;
        var before = memory?.Bytes ?? 0;
        payload = _context.HereDocumentReadAhead?.CopyWithoutBodies(payload, memory) ?? payload;
        var projectionCharge = (memory?.Bytes ?? 0) - before;
        try
        {
            // Literal arguments may survive source execution (for example, set -- 'value').
            // Keep their storage independent of the complete input buffer.
            if (kind == ShellQuoteKind.AnsiC)
                value = ShellEscapeDecoder.DecodeAnsiCValue(payload.AsSpan(), memory);
            else
            {
                memory?.Grow(checked(64L + payload.Length));
                value = ShellValue.FromBytes(payload.Bytes.ToArray());
            }
            return true;
        }
        finally
        {
            if (projectionCharge != 0 && memory != null)
                memory.Resize(memory.Bytes - projectionCharge);
        }
    }

    /// <summary>Advances over one literal and returns the physical source range of its payload.</summary>
    internal bool TryReadQuotedLiteralSource(out ShellSource payload, out ShellQuoteKind kind) =>
        TryReadQuotedLiteralSource(out payload, out kind, allowUnterminated: false);

    /// <summary>Copies the decoded literal into spelling and returns its temporary allowance.</summary>
    internal int AppendAnsiCLiteralSpelling(ByteMemoryBuilder output, ShellSource payload, MemoryCapacity? memory, bool countLines)
    {
        var before = memory?.Bytes ?? 0;
        long? decodeCharge = null;
        try
        {
            payload = _context.HereDocumentReadAhead?.CopyWithoutBodies(payload, memory) ?? payload;
            var decoded = ShellEscapeDecoder.DecodeAnsiCValue(payload.ToValue(), memory);
            decodeCharge = (memory?.Bytes ?? 0) - before;
            if (!ShellArgumentEscaping.TryAppendLiteralSingleQuoted(output, decoded.Bytes.Span))
                throw new ByteMemoryBuilder.LimitExceededException();
            return countLines ? decoded.Bytes.Span.Count((byte)'\n') : 0;
        }
        finally
        {
            if (memory != null)
            {
                // Output may grow against this same allowance after projection and decoding.
                var retained = decodeCharge is { } charge ? memory.Bytes - charge : before;
                if (retained != memory.Bytes)
                    memory.Resize(retained);
            }
        }
    }

    private bool TryReadQuotedLiteralSource(out ShellSource payload, out ShellQuoteKind kind, bool allowUnterminated)
    {
        payload = default;
        kind = Current == (byte)'$' ? ShellQuoteKind.AnsiC : ShellQuoteKind.Single;
        _ = TryConsumeQuoteOrEscape();
        var start = Position;
        var readAhead = _context.HereDocumentReadAhead;
        var body = FindNextBody();
        var ansiC = kind == ShellQuoteKind.AnsiC;
        while (!IsAtEnd && IsQuoted)
        {
            if (Position >= body.Start.Value)
            {
                Position = Math.Max(Position, body.End.Value);
                body = FindNextBody();
                continue;
            }

            var run = _text.AsSpan(Position, body.Start.Value - Position);
            if (run[0] != (byte)'\'' && (!ansiC || run[0] != (byte)'\\'))
            {
                var next = ansiC ? run[1..].IndexOfAny((byte)'\'', (byte)'\\') : run[1..].IndexOf((byte)'\'');
                Position += next < 0 ? run.Length : next + 1;
                if (next < 0)
                    continue;
            }
            // ANSI-C escapes consume one physical byte, including at a body boundary.
            _ = TryConsumeQuoteOrEscape();
        }
        if (IsQuoted && !allowUnterminated)
            return false;

        payload = _text.Slice(start, Position - start - (IsQuoted ? 0 : 1));
        return true;

        Range FindNextBody() => readAhead?.FindNextBody(_text, Position) ?? (_text.Length.._text.Length);
    }

    /// <summary>
    /// Matches an unquoted ASCII token across backslash-LF pairs. Failure leaves the returned
    /// offset at the start; success returns the physical position after its final character.
    /// </summary>
    public static bool TryMatchLogicalText(
        ReadOnlySpan<byte> source,
        int startIndex,
        ReadOnlySpan<char> expected,
        out int endIndex) => TryMatchLogicalText(source, default, null, startIndex, expected, out endIndex);

    internal static bool TryMatchLogicalText(ShellSource source, ShellScanContext context, int startIndex,
        ReadOnlySpan<char> expected, out int endIndex) =>
        TryMatchLogicalText(source.AsSpan(), source, context.HereDocumentReadAhead, startIndex, expected, out endIndex);

    private static bool TryMatchLogicalText(ReadOnlySpan<byte> bytes, ShellSource source, HereDocumentReadAhead? readAhead,
        int startIndex, ReadOnlySpan<char> expected, out int endIndex)
    {
        var position = startIndex;
        foreach (var character in expected)
        {
            position = SkipLogicalGap(bytes, source, readAhead, position);
            if (position >= bytes.Length || bytes[position] != character)
            {
                endIndex = startIndex;
                return false;
            }
            position++;
        }
        endIndex = position;
        return true;
    }

    internal static int SkipLogicalGap(ShellSource source, HereDocumentReadAhead? readAhead, int position) =>
        SkipLogicalGap(source.AsSpan(), source, readAhead, position);

    private static int SkipLogicalGap(ReadOnlySpan<byte> bytes, ShellSource source, HereDocumentReadAhead? readAhead, int position)
    {
        while (true)
        {
            position = SkipLineContinuations(bytes, position);
            var next = readAhead?.SkipBodies(source, position) ?? position;
            if (next == position)
                return position;
            position = next;
        }
    }


    /// <summary>
    /// Removes this lexical layer's continuations using the cursor's quote/escape rules.
    /// Nested expansions retain their source for their own parser, including heredoc data.
    /// </summary>
    public static ShellSource RemoveLineContinuations(ShellSource source) =>
        RemoveLineContinuations(source, syntaxMemory: null, LegacySubstitutionOrigin.Temporary);

    internal static ShellSource RemoveLineContinuations(
        ShellSource source, MemoryCapacity? syntaxMemory, LegacySubstitutionOrigin origin)
    {
        if (!HasLineContinuationPair(source))
            return source;
        var context = new ShellScanContext { SyntaxMemory = syntaxMemory, LegacyOrigin = origin };
        return ReadLexicalLayer(context, source, syntaxMemory, normalize: true, SeparatorScan.None, out _);
    }

    /// <summary>Normalizes a scanned payload without rebuilding its nested lookahead syntax.</summary>
    internal static ShellSource RemoveLineContinuations(ShellScanContext context, ShellSource source) =>
        ReadLexicalLayer(context, source, context.SyntaxMemory, normalize: HasLineContinuationPair(source), SeparatorScan.None, out _);

    internal static ShellSource PrepareExpansionSource(ShellScanContext context, ShellSource source, ref int renderedLineAdjustment)
    {
        MemoryCapacity? workspace = null;
        return PrepareExpansionSource(context, source, ref renderedLineAdjustment, context.SyntaxMemory, ref workspace);
    }

    /// <summary>Normalizes an operand under its requested owner or a workspace created for the normalized bytes.</summary>
    internal static ShellSource PrepareExpansionSource(ShellScanContext context, ShellSource source, ref int renderedLineAdjustment,
        MemoryCapacity? resultMemory, ref MemoryCapacity? workspace)
    {
        var before = (resultMemory ?? workspace)?.Bytes ?? 0;
        var expanded = RenderExpansionDocuments(context, source, ref renderedLineAdjustment, resultMemory, ref workspace,
            out var projected);
        if (!HasLineContinuationPair(expanded))
            return expanded;
        var memory = resultMemory ?? context.GetWorkspace(ref workspace);
        var temporaryBytes = 0L;
        if (projected && KeepProjectionForLexicalLookahead(context, expanded, memory) && memory != null)
            temporaryBytes = memory.Bytes - before;
        var normalized = ReadLexicalLayer(context, expanded, memory, normalize: true, SeparatorScan.None, out _);
        if (temporaryBytes != 0 && memory != null)
            memory.Resize(memory.Bytes - temporaryBytes);
        return normalized;
    }

    /// <summary>Appends normalized spelling to the caller's payload builder.</summary>
    internal static void AppendExpansionSource(ShellScanContext context, ShellSource source, ByteMemoryBuilder output,
        ref int renderedLineAdjustment, ref MemoryCapacity? workspace)
    {
        if (source.IsEmpty)
            return;
        var before = workspace?.Bytes ?? 0;
        var expanded = RenderExpansionDocuments(context, source, ref renderedLineAdjustment, resultMemory: null, ref workspace,
            out var projected);
        var temporaryBytes = (workspace?.Bytes ?? 0) - before;
        if (HasLineContinuationPair(expanded))
        {
            if (projected)
                KeepProjectionForLexicalLookahead(context, expanded, workspace);
            ScanLexicalLayer(context, expanded, output, SeparatorScan.None, out _);
        }
        else
            output.Append(expanded.AsSpan());
        if (temporaryBytes != 0 && workspace != null)
            workspace.Resize(workspace.Bytes - temporaryBytes);
    }

    private static ShellSource RenderExpansionDocuments(ShellScanContext context, ShellSource source,
        ref int renderedLineAdjustment, MemoryCapacity? resultMemory, ref MemoryCapacity? workspace, out bool projected)
    {
        var expanded = SyntaxRenderer.RenderReadAheadCaptures(source, context, resultMemory, ref workspace);
        projected = !expanded.Bytes.Equals(source.Bytes);
        if (projected)
            renderedLineAdjustment += source.AsSpan().Count((byte)'\n') - expanded.AsSpan().Count((byte)'\n');
        return expanded;
    }

    private static bool KeepProjectionForLexicalLookahead(ShellScanContext context, ShellSource source, MemoryCapacity? memory)
    {
        if (context.SyntaxMemory is not { } syntax || ReferenceEquals(syntax, memory))
            return false;
        // Nested lookahead uses views of this input as its cache keys.
        if (!MemoryMarshal.TryGetArray(source.Bytes, out var array) || array.Array is not { } backing)
            throw new InvalidOperationException("Projected document spelling must have an array backing.");
        syntax.Grow(MemoryCapacity.ArrayBackingBytes<byte>(backing.Length));
        return true;
    }

    /// <summary>Preserves the matched-pair spelling of an adjacent capture, including its final connector.</summary>
    /// <remarks>Computes rendered lines and replay offsets when replay is requested.</remarks>
    internal static SourceSpelling ReadAdjacentCaptureSpelling(ShellScanContext context, ShellSource input,
        int start, int end, MemoryCapacity? workspace, bool prepareReplay, out ShellSource projectedInput,
        out IReadOnlyList<SourceLineAdjustment>? lineAdjustments, out int renderedLines) =>
        ReadMatchedPairSpelling(context, input, start, end, workspace, context.SyntaxMemory, prepareReplay,
            trackRenderedLines: prepareReplay, normalizeLegacyCaptures: prepareReplay, ShellQuoteKind.None,
            out projectedInput, out lineAdjustments, out renderedLines);

    internal static SourceSpelling ReadNameWordSpelling(ShellScanContext context, ShellSource source, bool doubleQuoted) =>
        ReadMatchedPairSpelling(context, source, 0, source.Length, context.SyntaxMemory, context.SyntaxMemory,
            prepareReplay: false, trackRenderedLines: false, normalizeLegacyCaptures: false,
            doubleQuoted ? ShellQuoteKind.Double : ShellQuoteKind.None, out _, out _, out _);

    private static SourceSpelling ReadMatchedPairSpelling(ShellScanContext context, ShellSource input,
        int start, int end, MemoryCapacity? workspace, MemoryCapacity? resultMemory, bool prepareReplay, bool trackRenderedLines,
        bool normalizeLegacyCaptures, ShellQuoteKind initialQuote,
        out ShellSource projectedInput, out IReadOnlyList<SourceLineAdjustment>? lineAdjustments, out int renderedLines)
    {
        var source = input.Slice(start, end - start);
        var cursor = new ShellSourceCursor(source, 0, context) { _quote = initialQuote };
        ByteMemoryBuilder? output = null;
        MemoryCapacity? arithmeticWorkspace = null;
        List<SpellingCapture>? captures = null;
        List<SourceLineAdjustment>? changes = null;
        var written = 0;
        var delta = 0;
        var endsAtDecodedNul = false;
        var previousFailure = context.SubstitutionFailure;
        try
        {
            while (!cursor.IsAtEnd)
            {
                var first = cursor.Position;
                if (cursor.TrySkipLineContinuations())
                {
                    AppendBefore(first);
                    RecordLineChange(first, cursor.Position, replacementLines: 0);
                    written = cursor.Position;
                    continue;
                }

                if (!cursor.IsQuoted && cursor.Current == (byte)'$')
                {
                    if (TryMatchLogicalText(source.AsSpan(), first, "$'", out _))
                    {
                        if (!cursor.TryReadQuotedLiteralSource(out var value, out _))
                            break;
                        var lines = cursor.AppendAnsiCLiteralSpelling(AppendBefore(first), value, workspace, trackRenderedLines);
                        RecordLineChange(first, cursor.Position, lines);
                        written = cursor.Position;
                        continue;
                    }
                    if (TryMatchLogicalText(source.AsSpan(), first, "$\"", out var afterQuote))
                    {
                        AppendBefore(first);
                        // Retain the quote and let the cursor apply the ordinary double-quote rules.
                        cursor.Position = afterQuote - 1;
                        RecordLineChange(first, cursor.Position, replacementLines: 0);
                        written = cursor.Position;
                        continue;
                    }
                }

                if (cursor.TryConsumeQuoteOrEscape())
                    continue;
                if (!cursor.IsQuoted || cursor.IsDoubleQuoted)
                {
                    if (TryMatchLogicalText(source.AsSpan(), first, "${", out var payloadStart)
                        && BracedParameterScanner.ScanWithPayload(context, source, first, editedPayloadMemory: null, out var close, out _,
                            out var payload, out _, out _, out _, trackRenderedLines: false,
                            cursor.IsDoubleQuoted ? BracedParameterScanner.LexicalQuotes.DoubleQuoted
                                : BracedParameterScanner.LexicalQuotes.Unquoted,
                            resolveLateSubscripts: false, context.ProjectNameArithmetic, normalizeLegacyCaptures, out _, out _,
                            out var payloadWorkspace, openerEnd: payloadStart) == BracedParameterScanStatus.Found)
                    {
                        using var workspaceForPayload = payloadWorkspace;
                        cursor.Position = close + 1;
                        ProjectNested(first, payloadStart, close, cursor.Position, "${"u8, "}"u8, payload,
                            trackRenderedLines ? CountLines(payload) : 0);
                        if (payload.EndsAtDecodedNul)
                        {
                            endsAtDecodedNul = true;
                            break;
                        }
                        continue;
                    }

                    if (cursor.SkipNestedExpansion(BracedParameterRecognition.All, trackRenderedLines: false,
                            resolveLateSubscripts: false, out var selectedCapture) is ShellNestedExpansionScan.Complete expansion)
                    {
                        if (selectedCapture != null)
                        {
                            if (selectedCapture is CommandSubstitutionSyntax.Parsed capture
                                && (capture.CanRenderBody || !prepareReplay && (capture.HasDiagnosticSpelling || capture.AdjacentSpelling != null)))
                            {
                                if (captures == null)
                                {
                                    resultMemory?.Grow(32);
                                    captures = [];
                                }
                                resultMemory?.PrepareListCapacity(captures, 1);
                                captures.Add(new SpellingCapture(ProjectOffset(first), cursor.Position - first, capture));
                                if (trackRenderedLines && capture.Script.RenderedLineBreaks is { } lines)
                                    RecordLineChange(first, cursor.Position, lines);
                            }
                            else if (selectedCapture is CommandSubstitutionSyntax.Legacy { RemovedLineContinuations: > 0 } legacy)
                            {
                                var body = source.Slice(first + 1, cursor.Position - first - 2);
                                if (normalizeLegacyCaptures && source.TryGetViewOffset(legacy.Spelling, out _))
                                {
                                    // An adjacent replay uses the backtick reader's continuation rules even inside body quotes.
                                    var target = AppendBefore(first);
                                    var openingOffset = target.Length;
                                    if (!CommandSubstitutionScanner.TryAppendLegacyWordSpelling(legacy, target, CancellationToken.None))
                                        throw new ByteMemoryBuilder.LimitExceededException();
                                    written = cursor.Position;
                                    if (trackRenderedLines)
                                        RecordLineChange(first, written, target.WrittenSpan[openingOffset..].Count((byte)'\n'));
                                }
                                else if (HasLineContinuationPair(body))
                                {
                                    var target = AppendBefore(first).Append((byte)'`');
                                    var bodyOffset = target.Length;
                                    ScanLexicalLayer(context, body, target, SeparatorScan.None, out _);
                                    var lines = trackRenderedLines ? target.WrittenSpan[bodyOffset..].Count((byte)'\n') : 0;
                                    target.Append((byte)'`');
                                    written = cursor.Position;
                                    RecordLineChange(first, cursor.Position, lines);
                                }
                            }
                        }
                        else if (expansion.Kind == ShellNestedExpansionKind.Arithmetic)
                        {
                            var arithmetic = ReadArithmeticSpelling(context, source, first, cursor.Position, ref arithmeticWorkspace, workspace?.Budget,
                                expansion.ContainsCommandSubstitution, normalizeLegacyCaptures, trackRenderedLines);
                            ProjectNested(first, arithmetic.OperandStart, arithmetic.OperandEnd, cursor.Position,
                                arithmetic.Opening, arithmetic.Closing, arithmetic.Operand, arithmetic.Lines);
                            if (arithmeticWorkspace is { Bytes: > 0 })
                            {
                                // The surrounding spelling owns its own bytes and capture offsets.
                                arithmeticWorkspace.Resize(0);
                                arithmeticWorkspace.TrimExcess();
                            }
                            if (arithmetic.Operand.EndsAtDecodedNul)
                            {
                                endsAtDecodedNul = true;
                                break;
                            }
                        }
                        continue;
                    }
                }
                cursor.Advance();
            }

            lineAdjustments = changes;
            renderedLines = trackRenderedLines && !endsAtDecodedNul ? source.AsSpan().Count((byte)'\n') + delta : 0;
            projectedInput = ShellSource.Empty;
            if (output == null)
                return new SourceSpelling(source, captures);
            if (!endsAtDecodedNul)
                output.Append(source.AsSpan()[written..]);
            var length = output.Length;
            if (prepareReplay && !endsAtDecodedNul)
                output.Append((byte)')');
            arithmeticWorkspace?.ReleaseUnusedCapacityOnPublication();
            var bytes = ReferenceEquals(workspace, resultMemory)
                ? output.TakeCompactMemory() : output.ToCompactMemory(resultMemory);
            var normalized = ShellSource.FromBytes(bytes);
            var spelling = new SourceSpelling(normalized.Slice(0, length), captures) { EndsAtDecodedNul = endsAtDecodedNul };
            if (endsAtDecodedNul && trackRenderedLines)
                renderedLines = CountLines(spelling);
            if (!endsAtDecodedNul && prepareReplay)
                projectedInput = normalized;
            return spelling;
        }
        finally
        {
            arithmeticWorkspace?.Dispose();
            output?.Dispose();
            context.SubstitutionFailure = previousFailure;
        }

        ByteMemoryBuilder AppendBefore(int position)
        {
            output ??= ByteMemoryBuilder.CreateForPublication(0, workspace);
            output.Append(source.AsSpan(written, position - written));
            return output;
        }

        int ProjectOffset(int position) => output == null ? position : output.Length + position - written;

        void ProjectNested(int first, int bodyStart, int bodyEnd, int after, ReadOnlySpan<byte> opening,
            ReadOnlySpan<byte> closing, SourceSpelling spelling, int lines)
        {
            if (!spelling.EndsAtDecodedNul && bodyStart == first + opening.Length && after == bodyEnd + closing.Length
                && source.Slice(bodyStart, bodyEnd - bodyStart).Bytes.Equals(spelling.Source.Bytes))
                spelling.CopyCaptures(ProjectOffset(bodyStart), ref captures, resultMemory);
            else
            {
                var target = AppendBefore(first).Append(opening);
                spelling.CopyCaptures(target.Length, ref captures, resultMemory);
                target.Append(spelling.Source.AsSpan());
                if (!spelling.EndsAtDecodedNul)
                    target.Append(closing);
                written = after;
            }
            RecordLineChange(first, after, lines);
        }

        static int CountLines(SourceSpelling spelling)
        {
            var lines = spelling.Source.AsSpan().Count((byte)'\n');
            if (spelling.Captures is { } nested)
                foreach (var capture in nested)
                    if (capture.Syntax is CommandSubstitutionSyntax.Parsed { Script.RenderedLineBreaks: { } rendered })
                        lines += rendered - spelling.Source.AsSpan(capture.Offset, capture.Length).Count((byte)'\n');
            return lines;
        }

        void RecordLineChange(int first, int after, int replacementLines)
        {
            if (!trackRenderedLines)
                return;
            var difference = replacementLines - source.AsSpan(first, after - first).Count((byte)'\n');
            if (difference == 0)
                return;
            delta += difference;
            if (!prepareReplay)
                return;
            if (changes == null)
            {
                workspace?.Grow(32);
                changes = [];
            }
            workspace?.PrepareListCapacity(changes, 1);
            changes.Add(new SourceLineAdjustment(start + after, delta));
        }
    }

    /// <summary>Projects the operand of an arithmetic expansion whose delimiters have been matched.</summary>
    /// <remarks>An enclosing projection can request the rendered line count without building a replay.</remarks>
    internal static ArithmeticSpelling ReadArithmeticSpelling(ShellScanContext context, ShellSource source,
        int start, int after, ref MemoryCapacity? workspace, IMemoryBudget? budget, bool containsCommandSubstitution,
        bool normalizeLegacyCaptures, bool trackRenderedLines = false)
    {
        var bracketed = TryMatchLogicalText(source.AsSpan(), start, "$[", out var operandStart);
        var operandEnd = after - 1;
        if (!bracketed)
        {
            _ = TryMatchLogicalText(source.AsSpan(), start, "$((", out operandStart);
            // An expansion's final double closer can cross a line continuation.
            while (operandEnd >= operandStart + 2
                && source[operandEnd - 2] == (byte)'\\' && source[operandEnd - 1] == (byte)'\n')
                operandEnd -= 2;
            operandEnd--;
        }
        var body = source.Slice(operandStart, operandEnd - operandStart);
        var bytes = body.AsSpan();
        if (containsCommandSubstitution || bytes.IndexOf("\\\n"u8) >= 0
            || bytes.IndexOf("$'"u8) >= 0 || bytes.IndexOf("$\""u8) >= 0)
        {
            if (workspace == null && budget != null)
                workspace = new MemoryCapacity(budget, 0);
            var spelling = ReadMatchedPairSpelling(context, source, operandStart, operandEnd, workspace, workspace,
                prepareReplay: false, trackRenderedLines, normalizeLegacyCaptures, ShellQuoteKind.None, out _, out _, out var lines);
            return new ArithmeticSpelling(operandStart, operandEnd, bracketed, spelling, lines);
        }
        return new ArithmeticSpelling(operandStart, operandEnd, bracketed, new SourceSpelling(body, null),
            trackRenderedLines ? bytes.Count((byte)'\n') : 0);
    }

    internal readonly record struct ArithmeticSpelling(int OperandStart, int OperandEnd, bool Bracketed,
        SourceSpelling Operand, int Lines)
    {
        internal ReadOnlySpan<byte> Opening => Bracketed ? "$["u8 : "$(("u8;
        internal ReadOnlySpan<byte> Closing => Bracketed ? "]"u8 : "))"u8;
    }

    /// <summary>Finds separators while normalizing a loop header on its original source backing.</summary>
    internal static ShellSource ReadArithmeticForHeader(ShellScanContext context, ShellSource source,
        out ArithmeticForSeparators separators) =>
        ReadLexicalLayer(context, source, context.SyntaxMemory, normalize: HasLineContinuationPair(source),
            SeparatorScan.Validate, out separators);

    /// <summary>Finds clause boundaries in the spelling supplied to a caller-created AST.</summary>
    internal static ArithmeticForSeparators FindArithmeticForSeparators(ShellSource source)
    {
        ScanLexicalLayer(new ShellScanContext(), source, result: null, SeparatorScan.FirstTwo, out var separators);
        return separators;
    }

    private static bool HasLineContinuationPair(ShellSource source) => source.AsSpan().IndexOf("\\\n"u8) >= 0;

    private static ShellSource ReadLexicalLayer(ShellScanContext context, ShellSource source,
        MemoryCapacity? resultMemory, bool normalize, SeparatorScan separatorScan, out ArithmeticForSeparators separators)
    {
        using var result = normalize ? ShellScanContext.CreateByteBuilder(source.Length, resultMemory) : null;
        ScanLexicalLayer(context, source, result, separatorScan, out separators);
        return result == null ? source : ShellSource.FromBytes(result.ToMemory());
    }

    private static void ScanLexicalLayer(ShellScanContext context, ShellSource source,
        ByteMemoryBuilder? result, SeparatorScan separatorScan, out ArithmeticForSeparators separators)
    {
        separators = default;
        var findSeparators = separatorScan != SeparatorScan.None && source.AsSpan().Contains((byte)';');
        if (result == null && !findSeparators)
            return;

        var outputStart = result?.Length ?? 0;
        var written = 0;
        var cursor = new ShellSourceCursor(source, 0, context);
        while (!cursor.IsAtEnd)
        {
            var start = cursor.Position;
            if (result != null && cursor.TrySkipLineContinuations())
            {
                Replace(result, start, cursor.Position, []);
                continue;
            }

            var precedingQuote = cursor._quote;
            if (!cursor.TryConsumeQuoteOrEscape())
            {
                var nested = cursor.SkipNestedExpansion(BracedParameterRecognition.All);
                if (nested is ShellNestedExpansionScan.Complete { Kind: ShellNestedExpansionKind.ShellIdentity })
                {
                    if (result != null)
                        Replace(result, start, cursor.Position, "$$"u8);
                    continue;
                }
                if (nested is not ShellNestedExpansionScan.Complete)
                    cursor.Advance();
                else if (findSeparators && separatorScan == SeparatorScan.Validate
                    && ArithmeticExpansionScanner.HasMissingCaptureCloser(source, start, cursor.Position,
                        cursor.IsDoubleQuoted, context.SyntaxMemory))
                {
                    // An incomplete capture consumes the remaining clause spelling.
                    if (result == null)
                        break;
                    findSeparators = false;
                }
            }
            if (findSeparators && !separators.HasExtra && !cursor.IsQuoted && source[start] == (byte)';')
            {
                var offset = result == null ? start : result.Length - outputStart + start - written;
                separators = separators.First == null ? separators with { First = offset }
                    : separators.Second == null ? separators with { Second = offset }
                    : separators with { HasExtra = true };
            }
            if (result == null)
            {
                if (separators.HasExtra || (separatorScan == SeparatorScan.FirstTwo && separators.Second.HasValue))
                    break;
                continue;
            }
            if (precedingQuote == ShellQuoteKind.None && cursor._quote == ShellQuoteKind.AnsiC)
                Replace(result, start, cursor.Position, "$'"u8);
        }
        result?.Append(source.AsSpan()[written..]);

        void Replace(ByteMemoryBuilder output, int start, int end, ReadOnlySpan<byte> spelling)
        {
            output.Append(source.AsSpan(written, start - written)).Append(spelling);
            written = end;
        }
    }

    private enum SeparatorScan { None, FirstTwo, Validate }

    /// <summary>
    /// Consumes quote syntax, quoted content, or one backslash escape and updates quote
    /// state. In double quotes, backslash escapes only dollar, backtick, double quote,
    /// backslash, and newline; before any other character the backslash alone is consumed.
    /// ANSI-C quotes protect escaped apostrophes and suppress all nested expansions.
    /// </summary>
    /// <returns>True when at least the current character was consumed.</returns>
    public bool TryConsumeQuoteOrEscape() => TryConsumeQuoteOrEscape(recognizeAnsiC: true);

    internal bool TryConsumeQuoteOrEscape(bool recognizeAnsiC)
    {
        var current = Current;
        if (_quote == ShellQuoteKind.AnsiC)
        {
            if (current == (byte)'\'')
                _quote = ShellQuoteKind.None;
            Position += current == (byte)'\\' && Position + 1 < _text.Length ? 2 : 1;
            return true;
        }

        if (_quote == ShellQuoteKind.Single)
        {
            if (current == (byte)'\'')
                _quote = ShellQuoteKind.None;

            Position++;
            return true;
        }

        if (recognizeAnsiC && _quote == ShellQuoteKind.None && current == (byte)'$'
            && TryMatchLogicalText(_text.AsSpan(), Position, "$'", out var literalStart))
        {
            _quote = ShellQuoteKind.AnsiC;
            _quoteStart = literalStart - 1;
            Position = literalStart;
            return true;
        }

        if (current == (byte)'\\')
        {
            if (_quote != ShellQuoteKind.Double)
            {
                Position += Position + 1 < _text.Length ? 2 : 1;
                return true;
            }

            if (Position + 1 < _text.Length && IsDoubleQuoteEscape(_text[Position + 1]))
            {
                Position += 2;
                return true;
            }

            Position++;
            return true;
        }

        if (current == (byte)'"')
        {
            _quoteStart = Position;
            _quote = _quote == ShellQuoteKind.Double
                ? ShellQuoteKind.None
                : ShellQuoteKind.Double;
            Position++;
            return true;
        }

        if (_quote == ShellQuoteKind.None && current == (byte)'\'')
        {
            _quote = ShellQuoteKind.Single;
            _quoteStart = Position;
            Position++;
            return true;
        }

        return false;
    }

    internal static bool IsDoubleQuoteEscape(byte value) =>
        value is (byte)'$' or (byte)'`' or (byte)'"' or (byte)'\\' or (byte)'\n';

    internal bool TryConsumeShellIdentity()
    {
        if (_quote is ShellQuoteKind.Single or ShellQuoteKind.AnsiC || Current != (byte)'$'
            || !TryMatchLogicalText(_text, _context, Position, "$$", out var end))
            return false;
        Position = end;
        return true;
    }

    /// <summary>Finds an authored word boundary starting just after a shell identity pair inside quotes.</summary>
    internal static int FindWordEndInDoubleQuote(ShellScanContext context, ShellSource source, int position, int delimiterStart)
    {
        var cursor = new ShellSourceCursor(source, position, context) { _quote = ShellQuoteKind.Double };
        var failure = context.SubstitutionFailure;
        var rejected = context.RejectedCaptureReads;
        var lastRejected = context.LastRejectedCaptureRead;
        try
        {
            while (!cursor.IsAtEnd)
            {
                if (cursor.TrySkipReadAheadBodies())
                    continue;
                if (!cursor.IsQuoted && cursor.Position >= delimiterStart && Tokenizer.IsWordDelimiter(cursor.Current))
                    break;
                if (cursor.TryConsumeShellIdentity() || cursor.TryConsumeQuoteOrEscape())
                    continue;
                switch (cursor.SkipNestedExpansion(BracedParameterRecognition.All))
                {
                    case ShellNestedExpansionScan.Complete:
                        continue;
                    case ShellNestedExpansionScan.Incomplete or ShellNestedExpansionScan.Invalid:
                        return -1;
                }
                cursor.Advance();
            }
            return cursor.IsQuoted ? -1 : cursor.Position;
        }
        finally
        {
            context.SubstitutionFailure = failure;
            context.RejectedCaptureReads = rejected;
            context.LastRejectedCaptureRead = lastRejected;
        }
    }

    /// <summary>Bounds late selector lookahead within adjacent double-quoted segments of one word.</summary>
    internal static int FindDoubleQuoteEnd(ShellScanContext context, ShellSource source, int position)
    {
        var cursor = new ShellSourceCursor(source, position, context)
            { _quote = ShellQuoteKind.Double, _quoteStart = position - 1 };
        var failure = context.SubstitutionFailure;
        try
        {
            while (!cursor.IsAtEnd)
            {
                if (cursor.TrySkipReadAheadBodies())
                    continue;
                if (cursor.Current == (byte)'"')
                {
                    var next = SkipLineContinuations(source.AsSpan(), cursor.Position + 1);
                    if (next >= source.Length || source[next] != (byte)'"')
                        return cursor.Position;
                    cursor.Position = next + 1;
                    continue;
                }
                if (cursor.TryConsumeQuoteOrEscape())
                    continue;
                switch (cursor.SkipNestedExpansion(BracedParameterRecognition.All))
                {
                    case ShellNestedExpansionScan.Complete:
                        continue;
                    case ShellNestedExpansionScan.Incomplete or ShellNestedExpansionScan.Invalid:
                        return -1;
                    default:
                        cursor.Advance();
                        break;
                }
            }
            return -1;
        }
        finally { context.SubstitutionFailure = failure; }
    }

    /// <summary>
    /// Attempts to consume one nested arithmetic, parameter, or command substitution.
    /// A <see cref="ShellNestedExpansionScan.Complete"/> result advances past the closing
    /// delimiter; every other result leaves the cursor at the original position.
    /// Arithmetic commands leave unquoted parameter operands to their own delimiter rules;
    /// those operands are validated only when execution reaches the command.
    /// </summary>
    public ShellNestedExpansionScan SkipNestedExpansion(BracedParameterRecognition parameters, bool trackRenderedLines = false) =>
        SkipNestedExpansion(parameters, trackRenderedLines, resolveLateSubscripts: false);

    internal ShellNestedExpansionScan SkipNestedExpansion(BracedParameterRecognition parameters, bool trackRenderedLines,
        bool resolveLateSubscripts) =>
        SkipNestedExpansion(parameters, trackRenderedLines, resolveLateSubscripts, out _);

    private ShellNestedExpansionScan SkipNestedExpansion(BracedParameterRecognition parameters, bool trackRenderedLines,
        bool resolveLateSubscripts, out CommandSubstitutionSyntax? selectedCapture)
    {
        var edits = new BracedParameterScanner.ParameterSpellingEdits();
        var selector = default(SubscriptDelimiterSpans);
        return SkipNestedExpansion(parameters, trackRenderedLines, resolveLateSubscripts,
            BracedParameterScanner.LexicalQuotes.Preserve, ref edits, ref selector, out selectedCapture);
    }

    internal ShellNestedExpansionScan SkipNestedExpansion(BracedParameterRecognition parameters, bool trackRenderedLines,
        bool resolveLateSubscripts, BracedParameterScanner.LexicalQuotes quotes, ref BracedParameterScanner.ParameterSpellingEdits edits)
    {
        var selector = default(SubscriptDelimiterSpans);
        return SkipNestedExpansion(parameters, trackRenderedLines, resolveLateSubscripts, quotes, ref edits, ref selector);
    }

    internal ShellNestedExpansionScan SkipNestedExpansion(BracedParameterRecognition parameters, bool trackRenderedLines,
        bool resolveLateSubscripts, BracedParameterScanner.LexicalQuotes quotes, ref BracedParameterScanner.ParameterSpellingEdits edits,
        ref SubscriptDelimiterSpans selector) =>
        SkipNestedExpansion(parameters, trackRenderedLines, resolveLateSubscripts, quotes, ref edits, ref selector, out _);

    private ShellNestedExpansionScan SkipNestedExpansion(BracedParameterRecognition parameters, bool trackRenderedLines,
        bool resolveLateSubscripts, BracedParameterScanner.LexicalQuotes quotes, ref BracedParameterScanner.ParameterSpellingEdits edits,
        ref SubscriptDelimiterSpans selector, out CommandSubstitutionSyntax? selectedCapture)
    {
        selectedCapture = null;
        if (IsAtEnd || _quote is ShellQuoteKind.Single or ShellQuoteKind.AnsiC)
            return ShellNestedExpansionScan.NotFound.Instance;

        var start = Position;
        // Brackets belong to the surrounding word. A third dollar can begin its own expansion.
        if (_text[start] == (byte)'$' && TryMatchLogicalText(_text, _context, start, "$$", out var pairEnd)
            && (TryMatchLogicalText(_text, _context, pairEnd, "[", out _)
                || TryMatchLogicalText(_text, _context, pairEnd, "$", out _)))
        {
            Position = pairEnd;
            return ShellNestedExpansionScan.Complete.ShellIdentity;
        }

        UnclosedDelimiter? arithmeticOpening = null;
        var arithmeticOpener = ArithmeticExpansionScanner.ReadExpansionOpener(_text, start);
        // The here-document brace reader leaves bracketed expressions to the selected operand.
        if (arithmeticOpener.IsArithmetic
            && !(_context.ReadHereDocumentArithmeticDelimiters && arithmeticOpener.Bracketed)
            && !_context.TryGetCommandSubstitution(_text, start, out _))
        {
            // Within a selector, bracketed arithmetic leaves capture discovery to its contents.
            var transparent = selector.Enabled && !IsDoubleQuoted && arithmeticOpener.Bracketed;
            var ignored = default(SubscriptDelimiterSpans);
            ref var arithmeticSelector = ref (transparent ? ref selector : ref ignored);
            var status = _context.ReadArithmeticExpansionComments && arithmeticOpener.CommandEnd is { } commandEnd
                ? ArithmeticExpansionScanner.ScanReachedParentheses(_context, _text, start, out var arithmetic, commandEnd)
                : ArithmeticExpansionScanner.ScanShape(_context, _text, start, out arithmetic, trackRenderedLines, ref arithmeticSelector, arithmeticOpener);
            if (status == ShellScanStatus.Complete)
            {
                Position = arithmetic.EndIndex + 1;
                var documentReads = arithmetic.DocumentReads;
                if (!transparent && documentReads != SubscriptDocumentReads.None)
                    selector.Add(start..Position);
                return new ShellNestedExpansionScan.Complete(
                    ShellNestedExpansionKind.Arithmetic,
                    arithmetic.ContainsCommandSubstitution,
                    arithmetic.RenderedLineAdjustment)
                {
                    DocumentReads = IsDoubleQuoted && documentReads != SubscriptDocumentReads.None
                        ? SubscriptDocumentReads.Delimiter : documentReads,
                };
            }
            if (status != ShellScanStatus.NotFound)
                return ToFailure(status, ShellNestedExpansionKind.Arithmetic, arithmetic.Failure);
            arithmeticOpening = arithmetic.Failure?.UnclosedDelimiter;
        }

        if ((parameters == BracedParameterRecognition.All || IsDoubleQuoted)
            && BracedParameterScanner.TryReadOpener(_text, start, out var parameterOpenerEnd))
        {
            var nestedQuotes = quotes == BracedParameterScanner.LexicalQuotes.Unquoted && IsDoubleQuoted
                ? BracedParameterScanner.LexicalQuotes.DoubleQuoted : quotes;
            var status = BracedParameterScanner.ScanShape(
                _context,
                _text,
                start,
                out var endIndex,
                out _,
                out var containsCommandSubstitution,
                out var documentReads,
                out var renderedLineAdjustment,
                out var error,
                out var subscriptFailure,
                out var hasLateSubscript,
                trackRenderedLines, resolveLateSubscripts, nestedQuotes, ref edits, parameterOpenerEnd);
            if (status != BracedParameterScanStatus.Found)
            {
                return status is BracedParameterScanStatus.Unterminated
                    or BracedParameterScanStatus.UnterminatedCommandSubstitution
                    or BracedParameterScanStatus.MissingBraceAfterSelector
                    ? new ShellNestedExpansionScan.Incomplete(ShellNestedExpansionKind.Parameter)
                        { ParameterSubscriptFailure = subscriptFailure, Failure = error }
                    : new ShellNestedExpansionScan.Invalid(ShellNestedExpansionKind.Parameter, error?.InDoubleQuotes(IsDoubleQuoted));
            }

            Position = endIndex + 1;
            if ((documentReads & SubscriptDocumentReads.Delimiter) != 0)
                selector.Add(start..Position);
            return new ShellNestedExpansionScan.Complete(
                ShellNestedExpansionKind.Parameter,
                containsCommandSubstitution,
                renderedLineAdjustment)
            {
                ParameterSubscriptFailure = subscriptFailure, HasLateSubscript = hasLateSubscript,
                DocumentReads = documentReads,
            };
        }

        if (arithmeticOpener.CommandEnd != null || _text[start] == (byte)'`')
        {
            var status = CommandSubstitutionScanner.ScanParsedForLaterReuse(
                _context,
                _text,
                start,
                IsDoubleQuoted,
                out var endIndex,
                out var substitution,
                out var error, arithmeticOpener.CommandEnd ?? start + 1);
            if (status != ShellScanStatus.Complete)
                return ToFailure(status, ShellNestedExpansionKind.Command,
                    CommandSubstitutionScanner.KeepArithmeticOpeningAtEof(status, error, arithmeticOpening));

            selectedCapture = substitution;
            Position = endIndex + 1;
            var hasHereDocuments = substitution is CommandSubstitutionSyntax.Parsed { Script.HasHereDocuments: true };
            if (hasHereDocuments && (IsDoubleQuoted || selector.IncludeBareCaptures))
                selector.Add(start..Position);
            var renderedLineAdjustment = trackRenderedLines ? substitution switch
            {
                CommandSubstitutionSyntax.Parsed { Script.RenderedLineBreaks: { } breaks } =>
                    breaks - _text.AsSpan(start, Position - start).Count((byte)'\n'),
                CommandSubstitutionSyntax.Legacy legacy => -legacy.RemovedLineContinuations,
                _ => 0
            } : 0;
            return new ShellNestedExpansionScan.Complete(
                ShellNestedExpansionKind.Command,
                ContainsCommandSubstitution: true,
                renderedLineAdjustment)
            {
                DocumentReads = hasHereDocuments
                    ? IsDoubleQuoted ? SubscriptDocumentReads.Delimiter : SubscriptDocumentReads.Expansion
                    : SubscriptDocumentReads.None,
            };
        }

        return ShellNestedExpansionScan.NotFound.Instance;

        ShellNestedExpansionScan ToFailure(
            ShellScanStatus status,
            ShellNestedExpansionKind kind,
            ParserFailure? failure) =>
            status == ShellScanStatus.Incomplete && failure?.Kind != ParserFailureKind.HereDocumentArithmeticDelimiter
                && (kind != ShellNestedExpansionKind.Command || failure?.UnclosedDelimiter == null)
                ? new ShellNestedExpansionScan.Incomplete(kind)
                {
                    Failure = failure ?? (_text[start] == (byte)'`'
                        ? new ParserFailure(new SyntaxError("Unterminated command substitution.", _text.Length), ParserFailureKind.Delimiter)
                        {
                            UnclosedDelimiter = new UnclosedDelimiter('`', start) { AtOpeningDelimiter = true }
                        }
                        : null)
                }
                : new ShellNestedExpansionScan.Invalid(kind, failure?.InDoubleQuotes(IsDoubleQuoted));
    }

}

/// <summary>Lengths before the first two unquoted separators in an arithmetic loop's source.</summary>
internal readonly record struct ArithmeticForSeparators(int? First, int? Second, bool HasExtra);

/// <summary>Controls whether a delimiter scan consumes unquoted braced parameter operands.</summary>
internal enum BracedParameterRecognition
{
    All,
    DoubleQuotedOnly,
}

/// <summary>How the reader presents a final unpaired, unquoted backslash.</summary>
internal enum FinalBackslash { Invalid, Continuation, Literal }

/// <summary>Physical bytes omitted from verbose input and the string reader's synthetic EOF byte.</summary>
internal readonly record struct ReaderSpelling(IReadOnlyList<Range>? Omissions, bool EscapedEof);

/// <summary>Owns recursion bounds and temporary lookahead parses for one source traversal.</summary>
internal sealed class ShellScanContext
{
    // A token accounts for its command/word and associated collections. Word parts
    // are charged separately because one word can contain many quoted fragments.
    // Nested delimiter parsing and cached array brackets share this allowance.
    internal const int MaximumSyntaxUnits = 65536;
    internal const int MaximumCommandDepth = 64;
    private int _remainingSyntaxUnits = MaximumSyntaxUnits;
    private int _commandDepth;
    private int _nestedExpansionDepth;
    private ScanDepth _lookaheadPeak;
    private Dictionary<ReadOnlyMemory<byte>, CachedParse>? _commandSubstitutions;
    private ShellSource _retainedCaptureSource;
    private IReadOnlyList<CaptureRead>? _retainedCaptures;
    internal int HereDocumentCount { get; set; }
    private ShellSource _lateSubscriptSource;
    private int _lastClosingBracket = -1;
    private ArraySubscriptScanner.Lookahead? _lateSubscripts;

    /// <summary>One reached command unit's coarse syntax and payload allowance; null denotes caller-owned parsing.</summary>
    internal MemoryCapacity? SyntaxMemory { get; set; }
    internal HereDocumentParameterReads? HereDocumentParameters { get; init; }
    internal ShellSource AuthoredHereDocument { get; init; }
    internal bool ReadEmptyCommandUnit { get; set; }
    internal bool ExtendedQuotesDisabled { get; set; }
    internal bool RetainAuthoredReader { get; init; }
    internal bool DisplayOnly { get; init; }
    internal bool TrackReaderSpelling { get; set; }
    internal int ReaderEnd { get; set; }
    // Detached captures record physical echo bytes without becoming script input for grammar lookahead.
    internal ShellSource DetachedReaderInput { get; set; }
    private List<Range>? _readerSilences;
    private List<Range>? _readerDocuments;
    private List<Range>? _readerSplices;
    private bool _readerEscapedEof;
    private bool RecordsReaderSpelling => TrackReaderSpelling || RetainAuthoredReader || !DetachedReaderInput.IsEmpty;
    private ShellSource ReaderInput => DetachedReaderInput.IsEmpty ? ScriptInput : DetachedReaderInput;
    internal LegacySubstitutionOrigin LegacyOrigin { get; set; }
    internal bool PreserveDelimiterLookahead { get; set; }
    internal bool RetainCaptureLookahead { get; set; }
    internal bool RetainCaptureEofDelimiter { get; init; }
    internal bool ReadPromptSubstitution { get; init; }
    internal bool ProjectNameArithmetic { get; init; }
    internal bool ReadArithmeticExpansionComments { get; set; }
    internal bool ReadHereDocumentArithmeticDelimiters { get; set; }

    /// <summary>Records operand captures for double-quote reads without changing their spelling.</summary>
    internal bool RetainSelectorQuoteDocuments { get; set; }
    internal bool MissingReachedArithmeticParenthesis { get; set; }
    internal SubstitutionSyntaxFailure SubstitutionFailure { get; set; }
    internal int RejectedCaptureReads { get; set; }
    internal SubstitutionSyntaxFailure LastRejectedCaptureRead { get; set; }
    internal ShellSource ScriptInput { get; set; }
    internal int FunctionBraceLine { get; set; }
    internal HereDocumentReadAhead? HereDocumentReadAhead { get; private set; }
    private List<HereDocumentWarning>? _captureWarnings;
    private SourceLineCursor _scriptDiagnosticLines;
    private const int CompoundDiagnosticListBytes = 32;
    private const int CompoundDiagnosticIndexBytes = 128;
    private const int CompoundDiagnosticEntryBytes = 48;
    private (HashSet<int> Starts, List<CompoundItemReadDiagnostic> Items, MemoryCapacity? Owner)? _compoundItemDiagnostics;

    internal ByteMemoryBuilder CreateByteBuilder(int capacity) => CreateByteBuilder(capacity, SyntaxMemory);

    internal static ByteMemoryBuilder CreateByteBuilder(int capacity, MemoryCapacity? allowance) => allowance is { } memory
        ? new ByteMemoryBuilder(capacity, memory) : ByteMemoryBuilder.CreateUnaccounted(capacity);

    internal MemoryCapacity? GetWorkspace(ref MemoryCapacity? workspace) =>
        workspace ??= SyntaxMemory is { } syntax ? new MemoryCapacity(syntax.Budget, 0) : null;

    internal BoundedByteMemoryBuilder CreateBoundedByteBuilder(int capacity, int maximumLength) => SyntaxMemory is { } memory
        ? new BoundedByteMemoryBuilder(capacity, maximumLength, memory)
        : BoundedByteMemoryBuilder.CreateUnaccounted(capacity, maximumLength);

    // No completed unit can need a later lookup of its consumed source positions.
    internal void ClearCommandUnitLookahead()
    {
        _commandSubstitutions = null;
        HereDocumentReadAhead = null;
        ClearReaderSpelling();
    }

    internal void ClearDetachedReaderSpelling()
    {
        DetachedReaderInput = default;
        ClearReaderSpelling();
    }

    private void ClearReaderSpelling()
    {
        _readerSilences = null;
        _readerDocuments = null;
        _readerSplices = null;
        _readerEscapedEof = false;
    }

    internal void RecordQuietCaptureLines(ShellSource source, int payloadStart, int consumedEnd)
    {
        if (!RecordsReaderSpelling
            || consumedEnd <= payloadStart || consumedEnd > source.Length
            || !ReaderInput.TryGetViewOffset(source, out var sourceOffset))
            return;

        // The opener's lookahead joins leading backslash-LF pairs while the
        // enclosing reader still echoes input. Later lines are read quietly.
        var payload = source.AsSpan(payloadStart, consumedEnd - payloadStart);
        var firstByte = ShellSourceCursor.SkipLineContinuations(payload, 0);
        var newline = payload[firstByte..].IndexOf((byte)'\n');
        if (newline < 0)
            return;
        RecordQuietCaptureContinuation(sourceOffset + payloadStart + firstByte + newline + 1, sourceOffset + consumedEnd);
    }

    /// <summary>Records a continuation already located in the reader's input.</summary>
    internal void RecordQuietCaptureContinuation(int start, int end)
    {
        if (end <= start)
            return;
        var range = ExtendQuietCaptureContinuation(ReaderInput, start, end);

        _readerSilences ??= [];
        SyntaxMemory?.PrepareListCapacity(_readerSilences, 1);
        _readerSilences.Add(range);
    }

    internal static Range ExtendQuietCaptureContinuation(ShellSource source, int start, int end) =>
        start..source.FindNextPhysicalLineStart(end);

    internal void RecordEchoedCaptureDocument(ShellSource source, int start, int end)
    {
        if (!RecordsReaderSpelling || start == end
            || !ReaderInput.TryGetViewOffset(source, out var sourceOffset))
            return;
        _readerDocuments ??= [];
        SyntaxMemory?.PrepareListCapacity(_readerDocuments, 1);
        _readerDocuments.Add((sourceOffset + start)..(sourceOffset + end));
    }

    internal void RecordHereDocumentSplice(ShellSource source, int position)
    {
        if (!RecordsReaderSpelling || !ReaderInput.TryGetViewOffset(source, out var sourceOffset))
            return;
        var start = sourceOffset + position;
        _readerSplices ??= [];
        SyntaxMemory?.PrepareListCapacity(_readerSplices, 1);
        _readerSplices.Add(start..(start + 2));
    }

    internal void RecordHereDocumentEscapedEof(ShellSource source)
    {
        if (RecordsReaderSpelling && ReaderInput.TryGetViewOffset(source, out var offset)
            && offset + source.Length == ReaderInput.Length)
            _readerEscapedEof = true;
    }

    internal ReaderSpelling TakeReaderSpelling() => TakeReaderSpelling(retainDocuments: false, out _);

    internal ReaderSpelling TakeReaderSpelling(out IReadOnlyList<Range>? documentReads) =>
        TakeReaderSpelling(retainDocuments: true, out documentReads);

    private ReaderSpelling TakeReaderSpelling(bool retainDocuments, out IReadOnlyList<Range>? documentReads)
    {
        var ranges = _readerSilences;
        var documents = _readerDocuments;
        var splices = _readerSplices;
        var escapedEof = _readerEscapedEof;
        ClearReaderSpelling();
        var memory = SyntaxMemory;
        var unstaged = memory == null ? 0
            : memory.Bytes - BackingBytes(ranges) - BackingBytes(documents) - BackingBytes(splices);

        ReaderSpelling spelling;
        try
        {
            spelling = NormalizeReaderSpelling(ranges, documents, splices, escapedEof, memory);
        }
        catch (MemoryBudgetExceededException)
        {
            // Neither the staged ranges nor a partly constructed replacement survives refusal.
            memory?.Resize(unstaged);
            throw;
        }

        if (memory != null)
        {
            var released = retainDocuments ? 0 : BackingBytes(documents);
            if (!ReferenceEquals(spelling.Omissions, ranges))
                released += BackingBytes(ranges);
            if (!ReferenceEquals(spelling.Omissions, splices))
                released += BackingBytes(splices);
            if (released != 0)
                memory.Resize(memory.Bytes - released);
        }
        documentReads = retainDocuments ? documents : null;
        return spelling;

        static long BackingBytes(List<Range>? list) => MemoryCapacity.ArrayBackingBytes<Range>(list?.Capacity ?? 0);
    }

    internal static ReaderSpelling NormalizeReaderSpelling(List<Range>? ranges, List<Range>? documents,
        List<Range>? splices, bool escapedEof, MemoryCapacity? memory)
    {
        if (ranges != null && documents != null)
            ranges = ExcludeDocuments(ranges, documents);
        else if (ranges != null && splices == null)
            CombineOverlapping(ranges);
        if (splices != null)
        {
            if (ranges == null)
                ranges = splices;
            else
            {
                memory?.PrepareListCapacity(ranges, splices.Count);
                ranges.AddRange(splices);
            }
            CombineOverlapping(ranges);
        }
        return new ReaderSpelling(ranges, escapedEof);

        List<Range>? ExcludeDocuments(List<Range> quietRanges, List<Range> documents)
        {
            CombineOverlapping(quietRanges);
            CombineOverlapping(documents);
            // Here-document collection reads its own physical lines even within a quiet capture.
            var silences = new List<Range>();
            var documentIndex = 0;
            foreach (var range in quietRanges)
            {
                var start = range.Start.Value;
                var end = range.End.Value;
                while (documentIndex < documents.Count && documents[documentIndex].End.Value <= start)
                    documentIndex++;
                while (documentIndex < documents.Count && documents[documentIndex].Start.Value < end)
                {
                    var document = documents[documentIndex];
                    AddSilence(start, document.Start.Value);
                    start = document.End.Value;
                    if (start >= end)
                        break;
                    documentIndex++;
                }
                AddSilence(start, end);
            }
            return silences.Count == 0 ? null : silences;

            void AddSilence(int start, int end)
            {
                if (end <= start)
                    return;
                memory?.PrepareListCapacity(silences, 1);
                silences.Add(start..end);
            }
        }

        static void CombineOverlapping(List<Range> spans)
        {
            if (spans.Count < 2)
                return;
            spans.Sort(static (left, right) => left.Start.Value.CompareTo(right.Start.Value));
            var count = 1;
            for (var index = 1; index < spans.Count; index++)
            {
                var current = spans[index];
                var previous = spans[count - 1];
                if (current.Start.Value <= previous.End.Value)
                    spans[count - 1] = previous.Start..Math.Max(previous.End.Value, current.End.Value);
                else
                    spans[count++] = current;
            }
            spans.RemoveRange(count, spans.Count - count);
        }
    }

    internal bool CanReadAhead(ShellSource source) => !ScriptInput.IsEmpty && source.Bytes.Equals(ScriptInput.Bytes);

    internal bool ReadsCommandString { get; init; }
    internal bool ReadQuotedRecovery { get; set; } = true;
    internal bool ReadArrayRecovery { get; set; }

    internal FinalBackslash GetFinalBackslash(ShellSource source)
    {
        if (!CanReadAhead(source))
            return FinalBackslash.Invalid;
        return ReadsCommandString ? FinalBackslash.Literal : FinalBackslash.Continuation;
    }

    // Capture tokenizers count relative to their bodies. Reader diagnostics use the enclosing script.
    internal int GetScriptDiagnosticLine(int offset) => _scriptDiagnosticLines.GetLine(ScriptInput, offset)
        + (HereDocumentReadAhead?.GetBufferedLineAdvance(ScriptInput, offset) ?? 0);

    internal void RecordCompoundItemDiagnostic(int start, CompoundItemReadDiagnostic diagnostic)
    {
        if (_compoundItemDiagnostics is not { } pending)
        {
            var memory = SyntaxMemory;
            memory?.Grow(CompoundDiagnosticListBytes + CompoundDiagnosticIndexBytes);
            pending = ([], [], memory);
            _compoundItemDiagnostics = pending;
        }
        if (pending.Starts.Contains(start))
            return;
        // Covers the entry and growth of the temporary set until the command unit completes.
        var owner = pending.Owner;
        owner?.Grow(CompoundDiagnosticEntryBytes);
        try
        {
            owner?.PrepareListCapacity(pending.Items, 1);
        }
        catch (MemoryBudgetExceededException)
        {
            if (owner != null)
                owner.Resize(owner.Bytes - CompoundDiagnosticEntryBytes);
            throw;
        }
        pending.Starts.Add(start);
        pending.Items.Add(diagnostic);
    }

    internal IReadOnlyList<CompoundItemReadDiagnostic>? TakeCompoundItemDiagnostics()
    {
        if (_compoundItemDiagnostics is not { } pending)
            return null;
        _compoundItemDiagnostics = null;
        if (pending.Owner is { } owner)
            owner.Resize(owner.Bytes - CompoundDiagnosticIndexBytes - (long)CompoundDiagnosticEntryBytes * pending.Starts.Count);
        return pending.Items;
    }

    internal HereDocumentReadAhead BeginHereDocumentReadAhead()
    {
        if (HereDocumentReadAhead == null)
        {
            SyntaxMemory?.Grow(128);
            HereDocumentReadAhead = new HereDocumentReadAhead(ScriptInput);
        }
        return HereDocumentReadAhead;
    }

    internal void WarnPendingCaptureDocuments(int count, int readerLine, int sourceEchoOffset)
    {
        if (_captureWarnings == null)
        {
            SyntaxMemory?.Grow(32);
            _captureWarnings = [];
        }
        SyntaxMemory?.PrepareListCapacity(_captureWarnings, 1);
        _captureWarnings.Add(new HereDocumentWarning
        {
            PendingCaptureDocuments = count,
            ReaderLine = readerLine,
            SourceEchoOffset = sourceEchoOffset
        });
    }

    internal IReadOnlyList<HereDocumentWarning>? TakeHereDocumentWarnings(IReadOnlyList<HereDocumentWarning>? trailing)
    {
        if (_captureWarnings == null)
            return trailing;
        if (trailing != null)
            AppendCaptureWarnings(trailing);
        var warnings = _captureWarnings;
        _captureWarnings = null;
        return warnings;
    }

    internal void AppendCaptureWarnings(IReadOnlyList<HereDocumentWarning> warnings)
    {
        var pending = _captureWarnings ?? throw new InvalidOperationException("A capture warning must precede body warnings.");
        SyntaxMemory?.PrepareListCapacity(pending, warnings.Count);
        pending.AddRange(warnings);
    }

    internal bool HasCommandSubstitutionLookahead => _commandSubstitutions is { Count: > 0 } || _retainedCaptures != null;

    /// <summary>Borrows immutable capture syntax for a reached read of the same operand.</summary>
    internal void BorrowCommandSubstitutionLookahead(ShellSource source, IReadOnlyList<CaptureRead> captures)
    {
        _retainedCaptureSource = source;
        _retainedCaptures = captures;
    }

    /// <summary>Moves completed lookahead and its syntax allowance to a fresh reader with the same parsing mode.</summary>
    internal void TakeCommandSubstitutionLookahead(ShellScanContext scan)
    {
        if (scan._commandSubstitutions is not { Count: > 0 } || scan.ParsingLimitExceeded || scan.LimitError != null
            || scan.LegacyOrigin != LegacyOrigin || scan.ExtendedQuotesDisabled != ExtendedQuotesDisabled
            || scan.SyntaxMemory != SyntaxMemory)
            return;

        _remainingSyntaxUnits = scan._remainingSyntaxUnits;
        _commandSubstitutions = scan._commandSubstitutions;
        scan._commandSubstitutions = null;
    }

    internal bool TryScanLateSubscript(ShellSource source, int opening, int earlyBrace, out int closing)
    {
        if (!source.Bytes.Equals(_lateSubscriptSource.Bytes))
        {
            _lateSubscriptSource = source;
            _lastClosingBracket = source.AsSpan().LastIndexOf((byte)']');
            _lateSubscripts = null;
        }

        closing = -1;
        if (_lastClosingBracket <= earlyBrace)
            return false;
        _lateSubscripts ??= new ArraySubscriptScanner.Lookahead(source, this);
        if (_lateSubscripts.Scan(opening, out var end) != ShellScanStatus.Complete || end <= earlyBrace)
            return false;
        closing = end;
        return true;
    }

    internal bool TryTakeCommandSubstitution(ShellSource source, int startIndex, out CachedParse parsed)
        => TryFindCommandSubstitution(source, startIndex, take: true, out parsed);

    internal bool TryGetCommandSubstitution(ShellSource source, int startIndex, out CachedParse parsed)
        => TryFindCommandSubstitution(source, startIndex, take: false, out parsed);

    private bool TryFindCommandSubstitution(ShellSource source, int startIndex, bool take, out CachedParse parsed)
    {
        parsed = default;
        if ((uint)startIndex < (uint)source.Length && HasCommandSubstitutionLookahead)
        {
            var key = source.Bytes.Slice(startIndex, 0);
            var foundLocal = _commandSubstitutions?.TryGetValue(key, out parsed) == true;
            if ((foundLocal || TryGetRetainedCapture(source, startIndex, out parsed)) && parsed.Length <= source.Length - startIndex
                && _nestedExpansionDepth + parsed.RequiredDepth.Expansion <= ShellSourceCursor.MaximumNestedExpansionDepth
                && _commandDepth + parsed.RequiredDepth.Command <= MaximumCommandDepth)
            {
                RecordLookaheadDepth(_nestedExpansionDepth + parsed.RequiredDepth.Expansion, _commandDepth + parsed.RequiredDepth.Command);
                // The source spelling may be published after its operand has consumed the parse.
                if (take && foundLocal && parsed.Substitution is not CommandSubstitutionSyntax.Parsed { Script.HasReadAheadHereDocuments: true })
                    _commandSubstitutions?.Remove(key);
                return true;
            }
        }
        parsed = default;
        return false;
    }

    private bool TryGetRetainedCapture(ShellSource source, int startIndex, out CachedParse parsed)
    {
        if (_retainedCaptures is { } captures && _retainedCaptureSource.TryGetViewOffset(source, out var baseOffset))
        {
            var offset = baseOffset + startIndex;
            var first = 0;
            var last = captures.Count - 1;
            while (first <= last)
            {
                var middle = first + (last - first) / 2;
                var capture = captures[middle];
                if (capture.Offset == offset)
                {
                    parsed = capture.Parse;
                    return true;
                }
                if (capture.Offset < offset)
                    first = middle + 1;
                else
                    last = middle - 1;
            }
        }
        parsed = default;
        return false;
    }

    internal void StoreCommandSubstitution(
        ShellSource source, int startIndex, int length, CommandSubstitutionSyntax substitution)
    {
        var required = new ScanDepth(_lookaheadPeak.Expansion - _nestedExpansionDepth, _lookaheadPeak.Command - _commandDepth);
        StoreCommandSubstitution(source, startIndex, new CachedParse(length, substitution, required));
    }

    // A zero-length slice identifies a physical byte across source views.
    internal void StoreCommandSubstitution(ShellSource source, int startIndex, CachedParse parsed) =>
        (_commandSubstitutions ??= [])[source.Bytes.Slice(startIndex, 0)] = parsed;

    internal readonly record struct CachedParse(int Length, CommandSubstitutionSyntax Substitution, ScanDepth RequiredDepth);
    internal readonly record struct CaptureRead(int Offset, CachedParse Parse);

    internal readonly record struct ScanDepth(int Expansion, int Command);

    // Track the actual depths a tree needs, including any cached descendants.
    // An arithmetic lookahead can prepare a child at a different command depth.
    internal ScanDepth BeginLookahead()
    {
        var previous = _lookaheadPeak;
        _lookaheadPeak = new ScanDepth(_nestedExpansionDepth, _commandDepth);
        return previous;
    }

    internal void EndLookahead(ScanDepth previous) => RecordLookaheadDepth(previous.Expansion, previous.Command);

    private void RecordLookaheadDepth(int expansion, int command) => _lookaheadPeak =
        new ScanDepth(Math.Max(_lookaheadPeak.Expansion, expansion), Math.Max(_lookaheadPeak.Command, command));

    internal bool TryReuseExpansionDepth(int requiredDepth)
    {
        var depth = _nestedExpansionDepth + requiredDepth;
        if (depth > ShellSourceCursor.MaximumNestedExpansionDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            return false;
        RecordLookaheadDepth(depth, _commandDepth);
        return true;
    }

    internal bool ParsingLimitExceeded { get; private set; }

    /// <summary>Preserves hard parsing-limit failures across nested delimiter lookahead.</summary>
    internal SyntaxError? LimitError { get; private set; }

    internal void RecordLimitError(SyntaxError error) => LimitError ??= error;

    internal bool TryReserveSyntax() => TryReserveSyntax(SyntaxMemory);

    internal bool TryReserveSyntax(MemoryCapacity? owner)
    {
        if (_remainingSyntaxUnits == 0)
        {
            ParsingLimitExceeded = true;
            return false;
        }
        owner?.Grow(256); // Tokens/parts, command nodes, collections and prepared navigation.
        _remainingSyntaxUnits--;
        return true;
    }

    internal bool TryEnterCommand()
    {
        if (_commandDepth == MaximumCommandDepth)
        {
            ParsingLimitExceeded = true;
            return false;
        }
        _commandDepth++;
        RecordLookaheadDepth(_nestedExpansionDepth, _commandDepth);
        return true;
    }

    internal void ExitCommand() => _commandDepth--;

    /// <summary>Reserves one recursive scan level when the bounded budget permits it.</summary>
    public bool TryEnter()
    {
        if (_nestedExpansionDepth >= ShellSourceCursor.MaximumNestedExpansionDepth
            || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            return false;

        _nestedExpansionDepth++;
        RecordLookaheadDepth(_nestedExpansionDepth, _commandDepth);
        return true;
    }

    /// <summary>Returns one previously reserved recursive scan level.</summary>
    public void Exit() => _nestedExpansionDepth--;
}

/// <summary>Identifies the shell quote currently controlling delimiter recognition.</summary>
internal enum ShellQuoteKind
{
    /// <summary>No quote is open.</summary>
    None,

    /// <summary>A single quote is open; every character except the closing quote is literal.</summary>
    Single,

    /// <summary>An ANSI-C quote is open; backslash protects the next character from closing it.</summary>
    AnsiC,

    /// <summary>A double quote is open; selected dollar, backtick, and backslash processing remains active.</summary>
    Double,
}

/// <summary>Identifies the nested expansion whose delimiter scan was attempted.</summary>
internal enum ShellNestedExpansionKind
{
    /// <summary>The shell identity expansion.</summary>
    ShellIdentity,

    /// <summary>A <c>${...}</c> parameter expansion.</summary>
    Parameter,

    /// <summary>A parenthesized or bracketed arithmetic expansion.</summary>
    Arithmetic,

    /// <summary>A <c>$(...)</c> command substitution.</summary>
    Command,
}

/// <summary>Identifies the selector reader that first echoes a nested capture's documents.</summary>
[Flags]
internal enum SubscriptDocumentReads : byte { None = 0, Expansion = 1, Delimiter = 2 }

/// <summary>Records disjoint spans read by selector delimiters in source order.</summary>
internal struct SubscriptDelimiterSpans(MemoryCapacity? owner, bool enabled, bool includeBareCaptures)
{
    private List<Range>? _ranges;

    internal readonly bool Enabled => enabled;
    internal readonly bool IncludeBareCaptures => includeBareCaptures;
    internal readonly IReadOnlyList<Range>? Ranges => _ranges;

    internal void Add(Range range)
    {
        if (!Enabled)
            return;
        if (_ranges == null)
        {
            owner?.Grow(32);
            _ranges = [];
        }
        owner?.PrepareListCapacity(_ranges, 1);
        _ranges.Add(range);
    }

    internal void Release()
    {
        if (_ranges is not { } ranges)
            return;
        _ranges = null;
        owner?.Resize(owner.Bytes - 32 - MemoryCapacity.ArrayBackingBytes<Range>(ranges.Capacity));
    }
}

/// <summary>Represents every outcome of scanning one nested shell expansion.</summary>
internal abstract record ShellNestedExpansionScan
{
    private ShellNestedExpansionScan()
    {
    }

    /// <summary>The current source position does not begin a supported nested expansion.</summary>
    internal sealed record NotFound : ShellNestedExpansionScan
    {
        private NotFound()
        {
        }

        /// <summary>Gets the allocation-free result shared by all absent-prefix scans.</summary>
        internal static NotFound Instance { get; } = new();
    }

    /// <summary>A complete nested expansion was consumed.</summary>
    internal sealed record Complete(
        ShellNestedExpansionKind Kind,
        bool ContainsCommandSubstitution,
        int RenderedLineAdjustment = 0) : ShellNestedExpansionScan
    {
        internal static Complete ShellIdentity { get; } = new(ShellNestedExpansionKind.ShellIdentity, false);
        internal SubscriptDocumentReads DocumentReads { get; init; }
        internal ParameterSubscriptFailure ParameterSubscriptFailure { get; init; }
        internal bool HasLateSubscript { get; init; }
    }

    /// <summary>A nested prefix was present but input ended before it closed.</summary>
    internal sealed record Incomplete(ShellNestedExpansionKind Kind) : ShellNestedExpansionScan
    {
        internal ParameterSubscriptFailure ParameterSubscriptFailure { get; init; }
        internal ParserFailure? Failure { get; init; }
    }

    /// <summary>A nested prefix was present but contained malformed nested syntax.</summary>
    internal sealed record Invalid(ShellNestedExpansionKind Kind, ParserFailure? Failure) : ShellNestedExpansionScan;
}

/// <summary>Reports the four semantic outcomes shared by delimiter scanners.</summary>
internal enum ShellScanStatus
{
    /// <summary>The requested position does not begin the scanner's syntax form.</summary>
    NotFound,

    /// <summary>A complete, structurally valid form and its closing delimiter were found.</summary>
    Complete,

    /// <summary>A valid prefix reaches end of input before its closing delimiter.</summary>
    Incomplete,

    /// <summary>A delimiter candidate contains malformed nested syntax.</summary>
    Invalid,
}
