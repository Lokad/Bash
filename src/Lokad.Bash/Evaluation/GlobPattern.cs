using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Lokad.Bash.Commands;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>
/// Represents a glob pattern with per-character quoting metadata.
/// </summary>
internal sealed class GlobPattern
{
    private static readonly SearchValues<byte> PathnameMarkersUtf8 = SearchValues.Create("*?[]/"u8);
    private static readonly SearchValues<char> PathnameMarkers = SearchValues.Create("*?[]/");
    private static readonly SearchValues<byte> LeadingQuoteMarkers = SearchValues.Create("*?[]\\"u8);

    private GlobPattern(
        string pattern,
        GlobMask metaMask,
        ShellValue original)
    {
        Pattern = pattern;
        MetaMask = metaMask;
        Original = original;
    }

    /// <summary>
    /// Gets the flattened pattern content.
    /// </summary>
    public string Pattern { get; }

    internal ShellValue Original { get; }

    /// <summary>
    /// Gets the activity of syntax-relevant characters.
    /// </summary>
    private GlobMask MetaMask { get; }

    /// <summary>
    /// Gets whether the pattern is absolute.
    /// </summary>
    public bool IsAbsolute => Pattern.Length > 0 && Pattern[0] == '/';

    internal static bool MayRequireExpansion(ReadOnlySpan<byte> unquoted) => unquoted.ContainsAny(PathnameMarkersUtf8);

    /// <summary>Tests quote-aware fields before allocating pathname metadata.</summary>
    internal static bool RequiresExpansion(ExpandedWord word)
    {
        var hasClosingBracket = false;
        for (var segmentIndex = word.Segments.Count - 1; segmentIndex >= 0; segmentIndex--)
        {
            var segment = word.Segments[segmentIndex];
            // Glob operators are ASCII; inspect bytes without decoding individual segments.
            var bytes = segment.Content.Bytes.Span;
            if (segment.IsGlobQuoted)
            {
                // A quoted slash still separates pathname components.
                if (hasClosingBracket && bytes.Contains((byte)'/'))
                    hasClosingBracket = false;
                continue;
            }
            while (true)
            {
                var index = bytes.LastIndexOfAny(PathnameMarkersUtf8);
                if (index < 0)
                    break;
                if (ScanMetacharacter(bytes[index], active: true, ref hasClosingBracket))
                    return true;
                bytes = bytes[..index];
            }
        }
        return false;
    }

    internal static bool RequiresExpansion(ReadOnlySpan<char> pattern, in GlobMaskSpan mask)
    {
        var hasClosingBracket = false;
        while (true)
        {
            var index = pattern.LastIndexOfAny(PathnameMarkers);
            if (index < 0)
                return false;
            if (ScanMetacharacter(pattern[index], mask[index] == GlobMask.Active, ref hasClosingBracket))
                return true;
            pattern = pattern[..index];
        }
    }

    private static bool ScanMetacharacter(int character, bool active, ref bool hasClosingBracket)
    {
        if (character == '/')
            hasClosingBracket = false;
        if (!active)
            return false;
        if (character is '*' or '?' || character == '[' && hasClosingBracket)
            return true;

        // An unmatched '[' is literal, including the command name of the test builtin.
        if (character == ']')
            hasClosingBracket = true;
        return false;
    }

    /// <summary>Matches the whole pattern as text, without pathname component boundaries.</summary>
    public bool IsMatch(ReadOnlySpan<char> text) => IsMatch(text, CancellationToken.None);

    public bool IsMatch(ReadOnlySpan<char> text, CancellationToken cancellationToken)
    {
        var mask = MetaMask.AsSpan();
        return TextGlobMatcher.MatchText(Pattern.AsSpan(), in mask, text, cancellationToken) == GlobMatchResult.Match;
    }

    /// <summary>
    /// Builds a text glob with quoting metadata, rejecting non-UTF-8 input without throwing.
    /// </summary>
    public static bool TryFromExpandedWord(
        ExpandedWord word, EvaluationMemory memory, [NotNullWhen(true)] out GlobPattern? result) =>
        TryFromExpandedWord(word, memory, memory.Workspace, out result);

    /// <summary>Owns the decoded pattern and mask separately from the bytes returned on a literal fallback.</summary>
    internal static bool TryFromExpandedWord(
        ExpandedWord word, EvaluationMemory memory, MemoryCapacity patternMemory, [NotNullWhen(true)] out GlobPattern? result)
    {
        if (word.Segments.Count == 0)
        {
            result = new GlobPattern(string.Empty, GlobMask.AllActive, ShellValue.Empty);
            return true;
        }

        var value = word.ToValue(memory);
        memory.Charge(patternMemory, checked(4L * value.Bytes.Length));
        if (!value.TryGetUtf8Text(out var pattern))
        {
            result = null;
            return false;
        }
        var needsMask = false;
        var sawUnquotedContent = false;
        ReadOnlySpan<byte> precedingQuote = default;
        for (var index = 0; index < word.Segments.Count; index++)
        {
            var segment = word.Segments[index];
            var bytes = segment.Content.Bytes.Span;
            if (bytes.IsEmpty)
                continue;
            if (!segment.IsGlobQuoted)
            {
                // Keep exact quote ownership when quoted and unquoted bytes share a component.
                if (!sawUnquotedContent && !precedingQuote.IsEmpty && precedingQuote[^1] != '/' && bytes[0] != '/')
                {
                    needsMask = true;
                    break;
                }
                sawUnquotedContent = true;
                continue;
            }
            // Before the first unquoted bytes, no bracket expression can reach into these literals.
            if (sawUnquotedContent || bytes.ContainsAny(LeadingQuoteMarkers))
            {
                needsMask = true;
                break;
            }
            precedingQuote = bytes;
        }
        if (!needsMask && (sawUnquotedContent || precedingQuote.IsEmpty))
        {
            result = new GlobPattern(pattern, GlobMask.AllActive, value);
            return true;
        }

        memory.Charge(patternMemory, checked(4L * pattern.Length));
        var maskBytes = new byte[pattern.Length];
        // In valid UTF-8, equal byte and UTF-16 lengths mean every byte is ASCII.
        if (pattern.Length == value.Bytes.Length)
        {
            var offset = 0;
            for (var index = 0; index < word.Segments.Count; index++)
            {
                var segment = word.Segments[index];
                var length = segment.Content.Bytes.Length;
                if (!segment.IsGlobQuoted)
                    maskBytes.AsSpan(offset, length).Fill(GlobMask.Active);
                offset += length;
            }
            result = new GlobPattern(pattern, new GlobMask(maskBytes), value);
            return true;
        }

        var utf8 = value.Bytes.Span;
        var byteOffset = 0;
        var segmentEnd = 0;
        var textOffset = 0;
        for (var index = 0; index < word.Segments.Count; index++)
        {
            var segment = word.Segments[index];
            segmentEnd += segment.Content.Bytes.Length;
            if (byteOffset >= segmentEnd)
                continue;

            // A split scalar belongs to the segment containing its first byte.
            var end = segmentEnd;
            while (end < utf8.Length && (utf8[end] & 0xc0) == 0x80)
                end++;
            // One-scalar segments can use the validated lead byte without counting a span.
            var length = (end - byteOffset) switch
            {
                1 => 1,
                2 when utf8[byteOffset] >= 0xc0 => 1,
                3 when utf8[byteOffset] >= 0xe0 => 1,
                4 when utf8[byteOffset] >= 0xf0 => 2,
                _ => Utf8Text.StrictUtf8.GetCharCount(utf8[byteOffset..end]),
            };
            if (!segment.IsGlobQuoted)
                maskBytes.AsSpan(textOffset, length).Fill(GlobMask.Active);
            textOffset += length;
            byteOffset = end;
        }

        result = new GlobPattern(pattern, new GlobMask(maskBytes), value);
        return true;
    }

    /// <summary>Finds the next nonempty component in the original pattern and mask coordinates.</summary>
    public bool TryReadPathComponent(ref int cursor, out Range component)
    {
        var span = Pattern.AsSpan();
        while (cursor < span.Length && span[cursor] == '/')
            cursor++;
        if (cursor == span.Length)
        {
            component = default;
            return false;
        }

        var separator = span[cursor..].IndexOf('/');
        var end = separator < 0 ? span.Length : cursor + separator;
        component = cursor..end;
        cursor = end;
        return true;
    }

    public GlobMaskSpan GetMask(Range component) => new(GetMaskMemory(component).Span);

    /// <summary>Only two active stars forming an entire pathname component select recursive expansion.</summary>
    internal bool IsRecursiveComponent(Range component)
    {
        if (!Pattern.AsSpan(component).SequenceEqual("**"))
            return false;
        var mask = GetMask(component);
        return mask[0] == GlobMask.Active && mask[1] == GlobMask.Active;
    }

    internal ReadOnlyMemory<byte> GetMaskMemory(Range component) =>
        MetaMask.Memory.IsEmpty ? default : MetaMask.Memory[component];
}
