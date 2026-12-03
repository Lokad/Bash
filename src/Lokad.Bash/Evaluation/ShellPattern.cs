using System.Text;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>A prepared byte-valued shell-word pattern, independent of pathname component policies.</summary>
internal sealed class ShellPattern
{
    private readonly ShellValue _value;
    private readonly GlobMask? _mask;
    private readonly bool _literal;
    private readonly bool _ignoreAsciiCase;
    private readonly EvaluationMemory _memory;
    private ReadOnlyMemory<int>? _scalarAtoms;
    private ReadOnlyMemory<int>? _byteAtoms;

    private ShellPattern(ShellValue value, GlobMask? mask, bool literal, bool ignoreAsciiCase, EvaluationMemory memory)
    {
        _value = value;
        _mask = mask;
        _literal = literal;
        _ignoreAsciiCase = ignoreAsciiCase;
        RequiresByteCharacters = !literal && !System.Text.Unicode.Utf8.IsValid(value.Bytes.Span);
        _memory = memory;
    }

    public bool IsEmpty => _value.IsEmpty;
    public bool RequiresByteCharacters { get; }
    private GlobMaskSpan Mask => _mask == null ? default : _mask.AsSpan();

    /// <summary>Prepares a shell-word pattern, returning null if it cannot match any subject.</summary>
    public static ShellPattern? FromWords(
        IReadOnlyList<ExpandedWord> words, EvaluationMemory memory, CancellationToken cancellationToken)
        => TryPrepareWords(words, memory, cancellationToken, out var value, out var mask, out var literal)
            ? Retain(value, mask, literal, ignoreAsciiCase: false, memory, cancellationToken) : null;

    /// <summary>Retains an already unescaped value and its quoting metadata for this command's matching.</summary>
    public static ShellPattern FromUnescaped(ShellValue value, GlobMask? mask, EvaluationMemory memory, CancellationToken cancellationToken)
        => FromUnescaped(value, mask, memory, cancellationToken, ignoreAsciiCase: false);

    internal static ShellPattern FromUnescaped(ShellValue value, GlobMask? mask, EvaluationMemory memory,
        CancellationToken cancellationToken, bool ignoreAsciiCase)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var literal = mask == null || mask.AsSpan().IsLiteral(value.Bytes.Span, cancellationToken);
        return Retain(value, mask, literal, ignoreAsciiCase, memory, cancellationToken);
    }

    private static ShellPattern Retain(ShellValue value, GlobMask? mask, bool literal, bool ignoreAsciiCase,
        EvaluationMemory memory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (literal && ignoreAsciiCase)
            value = FoldAscii(value, memory.Workspace, cancellationToken);
        memory.Charge(256);
        return new ShellPattern(value, mask, literal, ignoreAsciiCase, memory);
    }

    /// <summary>Compares expanded words once without retaining a prepared matcher.</summary>
    public static bool MatchesWords(IReadOnlyList<ExpandedWord> words, ReadOnlySpan<byte> text,
        EvaluationMemory memory, CancellationToken cancellationToken) =>
        MatchesWords(words, text, memory, cancellationToken, ignoreAsciiCase: false);

    internal static bool MatchesWords(IReadOnlyList<ExpandedWord> words, ReadOnlySpan<byte> text,
        EvaluationMemory memory, CancellationToken cancellationToken, bool ignoreAsciiCase)
    {
        bool? subjectHasMalformedUtf8 = null;
        return MatchesWords(words, text, memory, cancellationToken, ignoreAsciiCase, ref subjectHasMalformedUtf8);
    }

    /// <summary>Reuses the UTF-8 classification across comparisons with the same immutable subject.</summary>
    public static bool MatchesWords(IReadOnlyList<ExpandedWord> words, ReadOnlySpan<byte> text,
        EvaluationMemory memory, CancellationToken cancellationToken, bool ignoreAsciiCase, ref bool? subjectHasMalformedUtf8)
    {
        if (!TryPrepareWords(words, memory, cancellationToken, out var value, out var activity, out var literal))
            return false;
        var bytes = value.Bytes.Span;
        if (literal)
            return ignoreAsciiCase ? AsciiByte.EqualsIgnoringAsciiCase(bytes, text, cancellationToken) : text.SequenceEqual(bytes);

        var mask = activity == null ? default : activity.AsSpan();
        var byteCharacters = !System.Text.Unicode.Utf8.IsValid(bytes);
        if (!byteCharacters)
        {
            subjectHasMalformedUtf8 ??= !System.Text.Unicode.Utf8.IsValid(text);
            byteCharacters = subjectHasMalformedUtf8.Value;
        }
        return TextGlobMatcher.MatchUtf8(bytes, in mask, text,
            requireEnd: true, byteCharacters, ignoreAsciiCase, memory.Workspace, cancellationToken, out _) == GlobMatchResult.Match;
    }

    private static bool TryPrepareWords(IReadOnlyList<ExpandedWord> words, EvaluationMemory memory,
        CancellationToken cancellationToken, out ShellValue value, out GlobMask? mask, out bool literal)
    {
        (value, mask) = ExpandedWord.JoinPatternWithSpaces(words, memory);
        cancellationToken.ThrowIfCancellationRequested();
        if (mask == null)
        {
            literal = true;
            return true;
        }

        var complete = mask.TryUnescapeAndClassify(value, memory, cancellationToken, out value, out var unescapedMask, out literal);
        mask = unescapedMask;
        if (complete)
            return true;

        // Bash reads a final backslash literally unless a star's wildcard run reaches it.
        var bytes = value.Bytes.Span;
        var activity = unescapedMask.AsSpan();
        for (var index = bytes.Length - 2; index >= 0; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (activity[index] != GlobMask.Active)
                break;
            if (bytes[index] == (byte)'*')
                return false;
            if (bytes[index] != (byte)'?')
                break;
        }
        // A terminal escape inside an incomplete bracket makes the pattern fail.
        return !TextGlobMatcher.HasIncompleteBracket(bytes, in activity, cancellationToken);
    }

    /// <summary>Selects byte traversal for a glob with malformed pattern or subject bytes.</summary>
    public bool UsesByteCharacters(ReadOnlySpan<byte> text) =>
        !_literal && (RequiresByteCharacters || !System.Text.Unicode.Utf8.IsValid(text));

    /// <summary>Normalizes a literal search subject once while preserving its byte offsets.</summary>
    internal ReadOnlySpan<byte> GetMatchBytes(ShellValue value, MemoryCapacity scratch, CancellationToken cancellationToken) =>
        (_literal && _ignoreAsciiCase ? FoldAscii(value, scratch, cancellationToken) : value).Bytes.Span;

    internal bool TryGetCaseSensitiveLiteralByte(out byte value)
    {
        if (_literal && !_ignoreAsciiCase && _value.Bytes.Span is [var literal])
        {
            value = literal;
            return true;
        }

        value = default;
        return false;
    }

    private static ShellValue FoldAscii(ShellValue value, MemoryCapacity owner, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = value.Bytes.Span;
        var first = source.IndexOfAnyInRange((byte)'A', (byte)'Z');
        if (first < 0)
            return value;
        owner.Grow(MemoryCapacity.ArrayBackingBytes<byte>(source.Length));
        var folded = new byte[source.Length];
        source[..first].CopyTo(folded);
        for (var offset = first; offset < folded.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = Math.Min(AsciiByte.CaseBlockBytes, folded.Length - offset);
            var block = source.Slice(offset, length);
            var output = folded.AsSpan(offset, length);
            // The span routine leaves the suffix starting at its first non-ASCII byte to the byte-preserving path.
            Ascii.ToLower(block, output, out var written);
            for (var index = written; index < length; index++)
                output[index] = AsciiByte.ToLowerAscii(block[index]);
            offset += length;
        }
        return ShellValue.FromBytes(folded);
    }

    public bool TryMatchPrefix(ReadOnlySpan<byte> text, bool shortest, CancellationToken cancellationToken, out int length) =>
        TryMatchPrefix(text, shortest, UsesByteCharacters(text), cancellationToken, out length);

    public bool TryMatchPrefix(ReadOnlySpan<byte> text, bool shortest, bool byteCharacters, CancellationToken cancellationToken, out int length)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_literal)
        {
            length = _value.Bytes.Length;
            return text.StartsWith(_value.Bytes.Span);
        }
        var mask = Mask;
        return TextGlobMatcher.MatchUtf8Prefix(_value.Bytes.Span, in mask, text,
            shortest, byteCharacters, _ignoreAsciiCase, _memory.Workspace, cancellationToken, out length) == GlobMatchResult.Match;
    }

    public bool TryFind(ReadOnlySpan<byte> text, bool byteCharacters, CancellationToken cancellationToken, out int start, out int length)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_literal)
            return TextGlobMatcher.TryFindLiteral(_value.Bytes.Span, text, out start, out length);

        var mask = Mask;
        return TextGlobMatcher.FindUtf8(_value.Bytes.Span, in mask, text,
            byteCharacters, _ignoreAsciiCase, _memory.Workspace, cancellationToken, out start, out length) == GlobMatchResult.Match;
    }

    public TextGlobMatcher.Utf8Search CreateSearch(MemoryCapacity scratch) =>
        new(_value.Bytes.Span, Mask, _literal, _ignoreAsciiCase, scratch);

    public bool TryMatchSuffix(ReadOnlySpan<byte> text, bool shortest, CancellationToken cancellationToken, out int start) =>
        TryMatchSuffix(text, shortest, UsesByteCharacters(text), cancellationToken, out start);

    public bool TryMatchSuffix(ReadOnlySpan<byte> text, bool shortest, bool byteCharacters, CancellationToken cancellationToken, out int start)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_literal)
        {
            start = text.Length - _value.Bytes.Length;
            return start >= 0 && text.EndsWith(_value.Bytes.Span);
        }
        ref var prepared = ref (byteCharacters ? ref _byteAtoms : ref _scalarAtoms);
        var mask = Mask;
        prepared ??= TextGlobMatcher.PrepareUtf8Atoms(_value.Bytes.Span, in mask, byteCharacters, _memory, cancellationToken);
        var matched = TextGlobMatcher.MatchUtf8Suffix(_value.Bytes.Span, in mask, prepared.Value.Span, text,
            shortest, byteCharacters, _ignoreAsciiCase, _memory.Workspace, cancellationToken, out var length) == GlobMatchResult.Match;
        start = matched ? text.Length - length : -1;
        return matched;
    }
}
