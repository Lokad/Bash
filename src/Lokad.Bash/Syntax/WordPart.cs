using System;
using System.Collections.Generic;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>
/// Represents a segment of a word with a specific quoting context.
/// </summary>
public abstract class WordPart
{
    private protected WordPart(WordPartKind kind)
    {
        Kind = kind;
    }

    /// <summary>
    /// Gets the quoting context of the segment.
    /// </summary>
    public WordPartKind Kind { get; }

    /// <summary>Set by tokenization before a word is published.</summary>
    internal DoubleQuoteBoundary DoubleQuote { get; set; }

    internal bool IsDoubleQuoted => DoubleQuote != DoubleQuoteBoundary.None
        || Kind is WordPartKind.DoubleQuoted or WordPartKind.CommandSubstitutionQuoted;

    /// <summary>
    /// Decodes source or literal bytes at a text-only consumer boundary.
    /// Implementations must reject invalid UTF-8 rather than replace its bytes.
    /// </summary>
    public abstract string GetUtf8Text();

    /// <summary>Returns literal bytes or source bytes without evaluating expansion syntax.</summary>
    public abstract ShellValue GetUnexpandedValue();

    /// <summary>Creates a source segment or an already-literal text segment according to its quote kind.</summary>
    public static WordPart FromText(WordPartKind kind, string text) =>
        FromSource(kind, ShellSource.FromText(text));

    /// <summary>Retains source bytes, applying only the part's literal/source distinction.</summary>
    internal static WordPart FromSource(WordPartKind kind, ShellSource source) => FromSource(kind, source, null);

    internal static WordPart FromSource(WordPartKind kind, ShellSource source, MemoryCapacity? memory) => kind switch
    {
        WordPartKind.SingleQuoted or WordPartKind.Escaped => FromValue(kind, source.ToValue()),
        WordPartKind.CommandSubstitution or WordPartKind.CommandSubstitutionQuoted =>
            new CommandSubstitutionWordPart(kind, new CommandSubstitutionSyntax.Deferred(source)),
        WordPartKind.ProcessSubstitution => throw new ArgumentOutOfRangeException(nameof(kind)),
        _ => new SourceWordPart(kind, source, memory),
    };

    /// <summary>Creates a non-expanding literal segment without decoding its bytes.</summary>
    public static LiteralWordPart FromValue(WordPartKind kind, ShellValue value)
    {
        if (kind is not (WordPartKind.SingleQuoted or WordPartKind.Escaped))
            throw new ArgumentOutOfRangeException(nameof(kind));
        return new LiteralWordPart(kind, value);
    }
}

/// <summary>Source bytes whose expansion syntax has not yet been evaluated.</summary>
public sealed class SourceWordPart : WordPart
{
    private readonly IReadOnlyDictionary<int, ArithmeticExpansion> _arithmetic;
    private static readonly IReadOnlyDictionary<int, ArithmeticExpansion> NoArithmetic = new Dictionary<int, ArithmeticExpansion>();

    /// <summary>Brace sequences can synthesize escapes after the original word was tokenized.</summary>
    internal bool IsBraceExpanded { get; init; }
    // The bytes still carry nested expansion operands in source form.
    internal int RenderedLineAdjustment { get; init; }
    internal ParameterSubscriptFailure ParameterSubscriptFailure { get; init; }
    internal bool HasExpandedParameterQuoteSyntax { get; init; }
    internal bool ExtendedQuotesDisabled { get; }
    internal bool EndsAtDecodedNul { get; init; }
    internal int DisplayCheckedPrefixLength { get; init; }

    internal int GetDisplayCheckedPrefixLength() =>
        IsBraceExpanded || ExtendedQuotesDisabled || EndsAtDecodedNul || HasExpandedParameterQuoteSyntax
            ? 0
            : DisplayCheckedPrefixLength;
    internal IReadOnlyList<SpellingCapture>? SpellingCaptures { get; init; }
    internal int SourceOffset { get; }
    internal string? ShortQuotedParameterName { get; }

    internal bool TryGetCaptureOffset(SpellingCapture capture, out int offset) =>
        capture.TryGetOffsetIn(SourceOffset, Source.Length, out offset);

    /// <summary>The selected lexical span and its reached arithmetic or adjacent subshell.</summary>
    internal readonly record struct ArithmeticExpansion(int End, int RequiredEnd, ArithmeticSource? Operand, bool Bracketed,
        CommandSubstitutionSyntax.AdjacentSubshell? Subshell, bool HasCaptureFreeTokenizerSpelling);

    // Offsets in the word part being assembled. The final operand borrows its compact backing.
    internal readonly record struct ScannedArithmetic(int Start, int End, int OperandLength, bool Bracketed,
        CommandSubstitutionSyntax.AdjacentSubshell? Subshell, IReadOnlyList<ShellScanContext.CaptureRead>? Captures,
        bool IsCaptureFree);

    internal struct ArithmeticReads
    {
        private ScannedArithmetic? _first;
        private List<ScannedArithmetic>? _remaining;

        internal void Add(ScannedArithmetic expansion, MemoryCapacity? memory)
        {
            if (_first == null)
            {
                _first = expansion;
                return;
            }
            if (_remaining == null)
            {
                memory?.Grow(32);
                _remaining = [];
            }
            memory?.PrepareListCapacity(_remaining, 1);
            _remaining.Add(expansion);
        }

        internal readonly bool TryGet(int index, ref int next, out ScannedArithmetic expansion)
        {
            if (next == 0 && _first is { } first)
            {
                if (index < first.Start)
                {
                    expansion = default;
                    return false;
                }
                next++;
                if (first.Start == index)
                {
                    expansion = first;
                    return true;
                }
            }
            if (_remaining != null)
            {
                while (next <= _remaining.Count && _remaining[next - 1].Start < index)
                    next++;
                if (next <= _remaining.Count && _remaining[next - 1].Start == index)
                {
                    expansion = _remaining[next++ - 1];
                    return true;
                }
            }
            expansion = default;
            return false;
        }

        internal readonly void Release(MemoryCapacity? memory)
        {
            if (memory != null && _remaining != null)
                memory.Resize(memory.Bytes - 32 - MemoryCapacity.ArrayBackingBytes<ScannedArithmetic>(_remaining.Capacity));
        }
    }

    internal SourceWordPart(WordPartKind kind, ShellSource source, MemoryCapacity? memory)
        : this(kind, source, memory, extendedQuotesDisabled: false) { }

    internal SourceWordPart(WordPartKind kind, ShellSource source, MemoryCapacity? memory, bool extendedQuotesDisabled)
        : this(kind, source, memory, extendedQuotesDisabled, default) { }

    internal SourceWordPart(WordPartKind kind, ShellSource source, MemoryCapacity? memory, bool extendedQuotesDisabled,
        ArithmeticReads scannedArithmetic)
        : base(kind)
    {
        Source = source;
        ExtendedQuotesDisabled = extendedQuotesDisabled;
        try
        {
            if (kind == WordPartKind.DoubleQuoted && source.AsSpan() is [(byte)'$', .. var identifier]
                && VariableNames.IsValidVariableName(identifier))
            {
                memory?.Grow(24L + 2L * identifier.Length);
                ShortQuotedParameterName = source[1..].ToUtf8String();
                _arithmetic = NoArithmetic;
            }
            else
                _arithmetic = PrepareArithmetic(kind, source, memory, extendedQuotesDisabled, scannedArithmetic);
        }
        finally { scannedArithmetic.Release(memory); }
    }

    private SourceWordPart(WordPartKind kind, ShellSource source,
        IReadOnlyDictionary<int, ArithmeticExpansion> arithmetic, int offset, bool extendedQuotesDisabled) : base(kind)
    {
        Source = source;
        _arithmetic = arithmetic;
        SourceOffset = offset;
        ExtendedQuotesDisabled = extendedQuotesDisabled;
    }

    /// <summary>Assignment and descriptor punctuation borrow the same immutable lexical metadata.</summary>
    internal SourceWordPart Slice(int start, int length, MemoryCapacity? memory)
    {
        var source = Source.Slice(start, length);
        if (length != 0 && Source.Length > 2L * length)
        {
            memory?.Grow(checked(32L + length));
            source = ShellSource.FromBytes(source.Bytes.ToArray());
        }
        return new(Kind, source, _arithmetic, checked(SourceOffset + start), ExtendedQuotesDisabled)
        {
            DoubleQuote = DoubleQuote,
            IsBraceExpanded = IsBraceExpanded,
            RenderedLineAdjustment = RenderedLineAdjustment,
            ParameterSubscriptFailure = ParameterSubscriptFailure,
            HasExpandedParameterQuoteSyntax = HasExpandedParameterQuoteSyntax,
            EndsAtDecodedNul = EndsAtDecodedNul && start + length == Source.Length,
            SpellingCaptures = SpellingCaptures
        };
    }

    internal bool TryGetArithmetic(int start, out ArithmeticExpansion expansion)
    {
        if (_arithmetic.TryGetValue(checked(start + SourceOffset), out var cached)
            && cached.RequiredEnd < (long)SourceOffset + Source.Length)
        {
            expansion = cached with { End = cached.End - SourceOffset, RequiredEnd = cached.RequiredEnd - SourceOffset };
            return true;
        }
        expansion = default;
        return false;
    }

    /// <summary>Returns the tokenizer's closing position when display uses the same arithmetic spelling.</summary>
    internal bool TryGetDisplayArithmeticEnd(int start, out int end)
    {
        end = 0;
        if (IsBraceExpanded || ExtendedQuotesDisabled || EndsAtDecodedNul || HasExpandedParameterQuoteSyntax
            || !TryGetArithmetic(start, out var expansion) || !expansion.HasCaptureFreeTokenizerSpelling)
            return false;

        // The unedited expansion survived publication. Keep the display scan for operands with
        // quote, continuation, nested expansion, selector, or comment handling.
        var openingLength = expansion.Bracketed ? 2 : 3;
        var closingLength = expansion.Bracketed ? 1 : 2;
        var operand = Source.AsSpan(start + openingLength, expansion.End - start + 1 - openingLength - closingLength);
        if (operand.ContainsAny("$`'\"\\[]#\r\n"u8))
            return false;

        end = expansion.End;
        return true;
    }

    internal void ReuseArithmeticCapturesForSpelling(ShellScanContext context, ShellSource source)
    {
        if (_arithmetic.Count == 0)
            return;
        foreach (var expansion in _arithmetic.Values)
            if (expansion.Operand is { Captures: { } captures } operand && source.TryGetViewOffset(operand.Source, out var offset))
                foreach (var capture in captures)
                    context.StoreCommandSubstitution(source, offset + capture.Offset, capture.Parse);
    }

    private static IReadOnlyDictionary<int, ArithmeticExpansion> PrepareArithmetic(
        WordPartKind kind, ShellSource source, MemoryCapacity? memory, bool extendedQuotesDisabled,
        ArithmeticReads scannedArithmetic)
    {
        Dictionary<int, ArithmeticExpansion>? result = null;
        var bytes = source.AsSpan();
        var cursor = 0;
        var nextScanned = 0;
        while (cursor < bytes.Length)
        {
            var dollar = bytes[cursor..].IndexOf((byte)'$');
            if (dollar < 0)
                break;
            var index = cursor + dollar;
            cursor = index + 1;
            // An unescaped pair is consumed before arithmetic preparation reaches the second dollar.
            if ((index == 0 || bytes[index - 1] != (byte)'\\')
                && ShellSourceCursor.TryMatchLogicalText(bytes, index, "$$", out var pairEnd))
            {
                cursor = pairEnd;
                continue;
            }
            if (scannedArithmetic.TryGet(index, ref nextScanned, out var scanned))
            {
                var operandStart = index + (scanned.Bracketed ? 2 : 3);
                Store(index, scanned.End, source.Slice(operandStart, scanned.OperandLength), scanned.Bracketed,
                    new ArithmeticExpansionScanner.ReachedParentheses(scanned.End, scanned.Subshell, false), invalidBracket: false,
                    scanned.Captures, hasCaptureFreeTokenizerSpelling: scanned.IsCaptureFree);
                continue;
            }
            if (!ArithmeticExpansionScanner.HasPrefix(source, index))
                continue;
            var context = new ShellScanContext { SyntaxMemory = memory, ExtendedQuotesDisabled = extendedQuotesDisabled };
            var status = ArithmeticExpansionScanner.Scan(context, source, index, out var arithmetic);
            if (status != ShellScanStatus.Complete)
                continue;
            var expression = arithmetic.Expression.Source;
            var end = arithmetic.EndIndex;
            var containsCommandSubstitution = arithmetic.ContainsCommandSubstitution;
            var bracketed = arithmetic.Bracketed;
            var reached = bracketed ? new ArithmeticExpansionScanner.ReachedParentheses(end, null, false)
                : ArithmeticExpansionScanner.ReadReachedArithmeticParentheses(context, source, index, end, containsCommandSubstitution,
                    authoredSpelling: kind == WordPartKind.HereDocument);
            var invalidBracket = bracketed && kind == WordPartKind.DoubleQuoted
                && !ArithmeticExpansionScanner.TryPrepareDoubleQuotedBracketOperand(context, ref expression);
            var captures = kind != WordPartKind.HereDocument && containsCommandSubstitution && !invalidBracket
                && !reached.Missing && reached.Subshell == null ? ArithmeticSource.RetainCaptures(expression, context) : null;
            Store(index, end, expression, bracketed, reached, invalidBracket, captures, hasCaptureFreeTokenizerSpelling: false);
        }
        return result ?? NoArithmetic;

        void Store(int index, int end, ShellSource expression, bool bracketed,
            ArithmeticExpansionScanner.ReachedParentheses reached, bool invalidBracket,
            IReadOnlyList<ShellScanContext.CaptureRead>? captures, bool hasCaptureFreeTokenizerSpelling)
        {
            memory?.Grow(256);
            var operand = invalidBracket || reached.Missing || reached.Subshell != null
                ? null
                : new ArithmeticSource(expression, memory) { ExtendedQuotesDisabled = extendedQuotesDisabled, Captures = captures };
            var requiredEnd = Math.Max(end, reached.End);
            (result ??= new Dictionary<int, ArithmeticExpansion>())
                .Add(index, new ArithmeticExpansion(reached.End, requiredEnd, operand, bracketed, reached.Subshell,
                    hasCaptureFreeTokenizerSpelling));
            cursor = requiredEnd + 1;
        }
    }

    /// <summary>Gets unexpanded syntax without text conversion.</summary>
    internal ShellSource Source { get; }

    public override string GetUtf8Text() => Source.ToUtf8String();

    public override ShellValue GetUnexpandedValue() => Source.ToValue();
}

internal enum DoubleQuoteBoundary : byte { None, Start, Continuation }

/// <summary>A failed expansion check to report before entering its double-quoted section.</summary>
internal sealed class QuotedExpansionFailureWordPart(ShellSource source, ExpansionDelimiterFailure failure)
    : WordPart(WordPartKind.Unquoted)
{
    internal ShellSource Source { get; } = source;
    internal ExpansionDelimiterFailure Failure { get; } = failure;
    public override string GetUtf8Text() => string.Empty;
    public override ShellValue GetUnexpandedValue() => ShellValue.Empty;
}

/// <summary>A failed substitution in generated syntax, reported in expansion order.</summary>
internal sealed class BraceExpansionFailureWordPart(ShellValue message, bool missingParameterBrace) : WordPart(WordPartKind.Unquoted)
{
    internal BraceExpansionFailureWordPart(ShellValue message) : this(message, missingParameterBrace: false) { }

    internal ShellValue Message { get; } = message;
    internal bool MissingParameterBrace { get; } = missingParameterBrace;
    public override string GetUtf8Text() => Message.ToUtf8String();
    public override ShellValue GetUnexpandedValue() => Message;

    internal static ShellValue FormatMissingDelimiter(ShellSource suffix, byte delimiter, MemoryCapacity memory)
    {
        var message = ShellScanContext.CreateByteBuilder(0, memory);
        message.Append("no closing \""u8).Append(delimiter).Append("\" in "u8).Append(suffix.Bytes);
        return ShellValue.FromBytes(message.ToMemory());
    }
}

/// <summary>Quoted or unquoted substitution syntax shared by tokenization and execution.</summary>
internal sealed class CommandSubstitutionWordPart : WordPart
{
    internal CommandSubstitutionWordPart(WordPartKind kind, CommandSubstitutionSyntax substitution) : base(kind)
    {
        if (kind is not (WordPartKind.CommandSubstitution or WordPartKind.CommandSubstitutionQuoted))
            throw new ArgumentOutOfRangeException(nameof(kind));
        Substitution = substitution;
    }

    internal CommandSubstitutionSyntax Substitution { get; }

    public override string GetUtf8Text() => Substitution.Source.ToUtf8String();

    public override ShellValue GetUnexpandedValue() => Substitution.Source.ToValue();
}

internal sealed class ProcessSubstitutionWordPart(ShellSource spelling, CommandSubstitutionSyntax body)
    : WordPart(WordPartKind.ProcessSubstitution)
{
    internal CommandSubstitutionSyntax Body { get; } = body;

    public override string GetUtf8Text() => spelling.ToUtf8String();

    public override ShellValue GetUnexpandedValue() => spelling.ToValue();
}

/// <summary>Already-decoded literal bytes, protected from expansion.</summary>
public sealed class LiteralWordPart : WordPart
{
    internal LiteralWordPart(WordPartKind kind, ShellValue value) : base(kind)
    {
        Value = value;
    }

    /// <summary>Gets literal bytes without interpreting them as source or UTF-8 text.</summary>
    public ShellValue Value { get; }

    public override string GetUtf8Text() => Value.ToUtf8String();

    public override ShellValue GetUnexpandedValue() => Value;
}
