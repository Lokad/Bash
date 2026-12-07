using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Helpers;

/// <summary>Matches text glob patterns with optional per-character quoting metadata.</summary>
/// <remarks>Text overloads retain UTF-16 code-unit matching; byte overloads use UTF-8 or malformed-input byte matching. Callers own pathname policies.</remarks>
public static class TextGlobMatcher
{
    private static readonly GlobSyntaxBytes OpeningBracket = new("["u8);

    /// <summary>Matches a pattern with every metacharacter active, without allocating a mask.</summary>
    public static bool IsMatch(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        var mask = default(GlobMaskSpan);
        return IsMatch(pattern, in mask, text);
    }

    /// <summary>Matches glob wildcards against text, supporting ?, *, and bracket expressions.</summary>
    public static bool IsMatch(ReadOnlySpan<char> pattern, in GlobMaskSpan mask, ReadOnlySpan<char> text) =>
        MatchText(pattern, in mask, text, CancellationToken.None) == GlobMatchResult.Match;

    /// <summary>Matches UTF-8 characters, falling back to bytes for malformed operands; returns a prefix length in bytes.</summary>
    public static GlobMatchResult MatchUtf8(
        ReadOnlySpan<byte> pattern, in GlobMaskSpan mask, ReadOnlySpan<byte> text,
        bool requireEnd, CancellationToken cancellationToken, out int length) =>
        MatchUtf8(pattern, in mask, text, requireEnd, memory: null, cancellationToken, out length);

    internal static GlobMatchResult MatchUtf8(
        ReadOnlySpan<byte> pattern, in GlobMaskSpan mask, ReadOnlySpan<byte> text,
        bool requireEnd, MemoryCapacity? memory, CancellationToken cancellationToken, out int length) =>
        MatchUtf8(pattern, in mask, text, requireEnd,
            !System.Text.Unicode.Utf8.IsValid(pattern) || !System.Text.Unicode.Utf8.IsValid(text),
            ignoreAsciiCase: false, memory, cancellationToken, out length);

    internal static GlobMatchResult MatchUtf8(
        ReadOnlySpan<byte> pattern, in GlobMaskSpan mask, ReadOnlySpan<byte> text,
        bool requireEnd, bool byteCharacters, bool ignoreAsciiCase, MemoryCapacity? memory,
        CancellationToken cancellationToken, out int length) =>
        Match(new PatternInput(new GlobInput(pattern, byteCharacters, reverse: false), mask, default, PatternTraversal.Forward, memory)
            { IgnoreAsciiCase = ignoreAsciiCase },
            new GlobInput(text, byteCharacters, reverse: false), requireEnd, shortestPrefix: false, cancellationToken, out _, out length);

    /// <summary>Matches a byte pattern against ASCII names, reusing a bounded set of bracket decisions.</summary>
    internal ref struct Utf8AsciiNameMatcher(
        ReadOnlySpan<byte> pattern, GlobMaskSpan mask, bool byteCharacters, MemoryCapacity memory)
    {
        private readonly ReadOnlySpan<byte> _pattern = pattern;
        private readonly GlobMaskSpan _mask = mask;
        private AsciiBracketCache _cached;
        private BracketScan _scan;

        public bool Matches(scoped ReadOnlySpan<byte> name, CancellationToken cancellationToken)
        {
            var input = new PatternInput(new GlobInput(_pattern, byteCharacters, reverse: false), _mask, default,
                PatternTraversal.Forward, memory)
            {
                Brackets = new PatternBrackets { Scan = _scan },
                AsciiBrackets = _cached
            };
            try
            {
                return MatchCore(ref input, new GlobInput(name, byteCharacters, reverse: false), requireEnd: true,
                    shortestPrefix: false, cancellationToken, out _, out _) == GlobMatchResult.Match;
            }
            finally
            {
                _scan = input.Brackets.Scan;
                input.ReleaseBracketMemory();
            }
        }
    }

    /// <summary>Finds a character-aligned prefix without rescanning every candidate length.</summary>
    internal static GlobMatchResult MatchUtf8Prefix(
        ReadOnlySpan<byte> pattern, in GlobMaskSpan mask, ReadOnlySpan<byte> text,
        bool shortest, bool byteCharacters, bool ignoreAsciiCase, MemoryCapacity? memory,
        CancellationToken cancellationToken, out int length) =>
        Match(new PatternInput(new GlobInput(pattern, byteCharacters, reverse: false), mask, default, PatternTraversal.Forward, memory)
            { IgnoreAsciiCase = ignoreAsciiCase },
            new GlobInput(text, byteCharacters, reverse: false), requireEnd: false, shortest, cancellationToken, out _, out length);

    /// <summary>Finds the leftmost, longest match in one shared search, using an implicit leading wildcard.</summary>
    internal static GlobMatchResult FindUtf8(
        ReadOnlySpan<byte> pattern, in GlobMaskSpan mask, ReadOnlySpan<byte> text,
        bool byteCharacters, bool ignoreAsciiCase, MemoryCapacity? memory,
        CancellationToken cancellationToken, out int start, out int length) =>
        Match(new PatternInput(new GlobInput(pattern, byteCharacters, reverse: false), mask, default, PatternTraversal.Search, memory)
            { IgnoreAsciiCase = ignoreAsciiCase },
            new GlobInput(text, byteCharacters, reverse: false), requireEnd: false, shortestPrefix: false, cancellationToken, out start, out length);

    internal static bool TryFindLiteral(ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> text, out int start, out int length)
    {
        start = text.IndexOf(pattern);
        length = pattern.Length;
        return start >= 0;
    }

    /// <summary>Reuses bracket preparation across successive searches under one caller's allowance.</summary>
    internal ref struct Utf8Search
    {
        private readonly ReadOnlySpan<byte> _pattern;
        private readonly GlobMaskSpan _mask;
        private readonly bool _literal;
        private readonly bool _ignoreAsciiCase;
        private readonly MemoryCapacity _memory;
        private PatternInput _input;
        private bool? _byteCharacters;

        public Utf8Search(ReadOnlySpan<byte> pattern, GlobMaskSpan mask, bool literal, bool ignoreAsciiCase, MemoryCapacity memory)
        {
            _pattern = pattern;
            _mask = mask;
            _literal = literal;
            _ignoreAsciiCase = ignoreAsciiCase;
            _memory = memory;
        }

        /// <summary>Searches a slice of the prepared subject, which is folded for a case-insensitive literal.</summary>
        public bool TryFindInPreparedSubject(scoped ReadOnlySpan<byte> preparedSubject, bool byteCharacters, CancellationToken cancellationToken,
            out int start, out int length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_literal)
                return TryFindLiteral(_pattern, preparedSubject, out start, out length);

            if (_byteCharacters != byteCharacters)
            {
                Dispose();
                _input = new PatternInput(new GlobInput(_pattern, byteCharacters, reverse: false), _mask, default,
                    PatternTraversal.Search, _memory) { IgnoreAsciiCase = _ignoreAsciiCase };
                _byteCharacters = byteCharacters;
            }

            return MatchCore(ref _input, new GlobInput(preparedSubject, byteCharacters, reverse: false), requireEnd: false,
                shortestPrefix: false, cancellationToken, out start, out length) == GlobMatchResult.Match;
        }

        public void Dispose()
        {
            _input.ReleaseBracketMemory();
            _byteCharacters = null;
        }
    }

    /// <summary>Matches a suffix by reading pattern atoms and text characters in reverse.</summary>
    internal static GlobMatchResult MatchUtf8Suffix(
        ReadOnlySpan<byte> pattern, in GlobMaskSpan mask, ReadOnlySpan<int> atoms, ReadOnlySpan<byte> text,
        bool shortest, bool byteCharacters, bool ignoreAsciiCase, MemoryCapacity? memory,
        CancellationToken cancellationToken, out int length) =>
        Match(new PatternInput(new GlobInput(pattern, byteCharacters, reverse: false), mask, atoms, PatternTraversal.Reverse, memory)
            { IgnoreAsciiCase = ignoreAsciiCase },
            new GlobInput(text, byteCharacters, reverse: true), requireEnd: false, shortest, cancellationToken, out _, out length);

    /// <summary>Prepares reverse atom offsets when they cannot be derived from the byte positions.</summary>
    /// <remarks>An empty result means one byte per atom. Active opening brackets use the offset table.</remarks>
    internal static ReadOnlyMemory<int> PrepareUtf8Atoms(ReadOnlySpan<byte> pattern, in GlobMaskSpan mask,
        bool byteCharacters, EvaluationMemory memory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pattern.Length >= Array.MaxLength)
            throw new ByteMemoryBuilder.LimitExceededException();
        if ((byteCharacters || pattern.IndexOfAnyExceptInRange((byte)0, (byte)127) < 0)
            && mask.IndexOfActiveByte(pattern, OpeningBracket, 0, cancellationToken) < 0)
            return default;

        var input = new GlobInput(pattern, byteCharacters, reverse: false);
        var count = 0;
        var scan = default(BracketScan);
        for (var position = 0; position < input.Length; count++)
            position = NextAtom(input, in mask, position, ref scan, cancellationToken);
        memory.Charge(checked(32L + 4L * count));
        cancellationToken.ThrowIfCancellationRequested();
        var offsets = new int[count];
        count = 0;
        scan = default;
        for (var position = 0; position < input.Length;)
        {
            offsets[count++] = position;
            position = NextAtom(input, in mask, position, ref scan, cancellationToken);
        }
        return offsets;

        static int NextAtom(GlobInput input, in GlobMaskSpan mask, int position,
            ref BracketScan scan, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = position;
            if (mask[position] == GlobMask.Active && input[position] == '[')
            {
                var members = new BracketMembership(-1, default, ignoreAsciiCase: false);
                _ = TryReadBracket(input, in mask, ref end, ref members, ref scan, cancellationToken, closingBracketKnown: false);
            }
            return end == position ? position + input.Width(position) : end;
        }
    }

    /// <summary>Checks bracket structure when a shell-word pattern has an active terminal escape.</summary>
    internal static bool HasIncompleteBracket(ReadOnlySpan<byte> pattern, in GlobMaskSpan mask,
        CancellationToken cancellationToken)
    {
        var input = new GlobInput(pattern, byteCharacters: false, reverse: false);
        var scan = default(BracketScan);
        for (var position = 0; position < pattern.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pattern[position] != (byte)'[' || mask[position] != GlobMask.Active)
            {
                position = mask.IndexOfActiveByte(pattern, OpeningBracket, position + 1, cancellationToken);
                if (position < 0)
                    return false;
            }

            var members = new BracketMembership(-1, default, ignoreAsciiCase: false);
            if (!TryReadBracket(input, in mask, ref position, ref members, ref scan, cancellationToken, closingBracketKnown: false))
                return true;
        }
        return false;
    }

    /// <summary>Matches a complete text value with cooperative cancellation.</summary>
    public static GlobMatchResult MatchText(
        ReadOnlySpan<char> pattern, in GlobMaskSpan mask, ReadOnlySpan<char> text,
        CancellationToken cancellationToken) =>
        Match(new PatternInput(new GlobInput(pattern, scalarCharacters: false), mask, default, PatternTraversal.Forward, memory: null),
            new GlobInput(text, scalarCharacters: false), requireEnd: true, shortestPrefix: false, cancellationToken, out _, out _);

    /// <summary>Retains bracket decisions for repeated scalar matches of one pathname component.</summary>
    internal struct PathComponentMatcher(
        ReadOnlyMemory<char> pattern, ReadOnlyMemory<byte> mask, MemoryCapacity memory, bool ignoreAsciiCase) : IDisposable
    {
        private PatternBrackets _brackets;

        public bool Matches(ReadOnlySpan<char> name, CancellationToken cancellationToken)
        {
            return MatchRepeated(new GlobInput(pattern.Span, scalarCharacters: true), new GlobMaskSpan(mask.Span),
                new GlobInput(name, scalarCharacters: true), memory, ignoreAsciiCase, pathname: false, ref _brackets,
                cancellationToken);
        }

        public void Dispose() => _brackets.Release(memory);
    }

    /// <summary>Matches a prepared path pattern against valid UTF-8 subjects and reuses bracket decisions.</summary>
    internal struct Utf8PathMatcher(
        ReadOnlyMemory<byte> pattern, GlobMask mask, MemoryCapacity memory, bool ignoreAsciiCase, int firstWildcard)
    {
        private readonly bool _byteCharacters = firstWildcard >= 0 && !System.Text.Unicode.Utf8.IsValid(pattern.Span);
        private PatternBrackets _brackets;

        public bool Matches(ReadOnlySpan<byte> subject, CancellationToken cancellationToken)
        {
            if (firstWildcard < 0)
                return MatchesLiteralPath(pattern.Span, subject, ignoreAsciiCase, cancellationToken);

            var spelling = pattern.Span;
            var activity = mask.AsSpan();
            if (firstWildcard > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (subject.Length < firstWildcard)
                    return false;
                for (var offset = 0; offset < firstWildcard;)
                {
                    var length = Math.Min(GlobMask.SyntaxScanBlockBytes, firstWildcard - offset);
                    if (!MatchesLiteralPath(spelling.Slice(offset, length), subject.Slice(offset, length),
                            ignoreAsciiCase, cancellationToken))
                        return false;
                    offset += length;
                }
                // The first active wildcard is ASCII and starts on a character boundary.
                spelling = spelling[firstWildcard..];
                subject = subject[firstWildcard..];
                var maskBytes = mask.Memory.Span;
                if (!maskBytes.IsEmpty)
                    activity = new GlobMaskSpan(maskBytes[firstWildcard..]);
            }

            return MatchRepeated(new GlobInput(spelling, _byteCharacters, reverse: false), activity,
                new GlobInput(subject, _byteCharacters, reverse: false), memory, ignoreAsciiCase, pathname: true,
                ref _brackets, cancellationToken);
        }
    }

    internal static bool MatchesLiteralPath(ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> subject,
        bool ignoreAsciiCase, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ignoreAsciiCase
            ? AsciiByte.EqualsIgnoringAsciiCase(pattern, subject, cancellationToken)
            : pattern.SequenceEqual(subject);
    }

    private static bool MatchRepeated(GlobInput pattern, GlobMaskSpan mask, GlobInput text, MemoryCapacity memory,
        bool ignoreAsciiCase, bool pathname, ref PatternBrackets brackets, CancellationToken cancellationToken)
    {
        var input = new PatternInput(pattern, mask, default, PatternTraversal.Forward, memory)
        {
            Brackets = brackets,
            RepeatedMatches = true,
            IgnoreAsciiCase = ignoreAsciiCase,
            Pathname = pathname
        };
        try
        {
            return MatchCore(ref input, text, requireEnd: true, shortestPrefix: false, cancellationToken, out _, out _)
                == GlobMatchResult.Match;
        }
        finally { brackets = input.Brackets; }
    }

    private static GlobMatchResult Match(PatternInput pattern, GlobInput text, bool requireEnd,
        bool shortestPrefix, CancellationToken cancellationToken, out int start, out int length)
    {
        try
        {
            return MatchCore(ref pattern, text, requireEnd, shortestPrefix, cancellationToken, out start, out length);
        }
        finally { pattern.ReleaseBracketMemory(); }
    }

    private static GlobMatchResult MatchCore(ref PatternInput pattern, scoped GlobInput text, bool requireEnd,
        bool shortestPrefix, CancellationToken cancellationToken, out int start, out int length)
    {
        start = -1;
        length = -1;
        var p = 0;
        var t = 0;
        var star = -1;
        var starSuffix = 0;
        var match = 0;
        var origin = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (p == pattern.Length && (!requireEnd || t == text.Length))
            {
                start = origin;
                length = t - origin;
                if (shortestPrefix)
                    return GlobMatchResult.Match;
            }
            if (t == text.Length)
                break;
            var atom = p < pattern.Length ? pattern[p] : -1;
            var activeSyntax = atom is '?' or '*' or '[' && pattern.HasActiveSyntax(p);
            if (activeSyntax && atom == '?' && (!pattern.Pathname || !text.IsSlash(t)))
            {
                p = pattern.Next(p);
                t += text.Width(t);
                continue;
            }
            if (activeSyntax && atom == '*')
            {
                star = p;
                p = pattern.Next(p);
                if (pattern.Pathname)
                {
                    if (!ReadPathnameWildcards(ref p, ref t, ref pattern, text, cancellationToken))
                        return GlobMatchResult.NoMatch;
                    // An unescaped slash immediately after a wildcard run selects the component boundary.
                    if (p < pattern.Length && pattern.IsActive(p, '/'))
                    {
                        t = text.FindForwardByte(t, (byte)'/', cancellationToken);
                        if (t < 0)
                            return GlobMatchResult.NoMatch;
                        p = pattern.Next(p);
                        t++;
                        star = -1;
                        continue;
                    }
                    if (p < pattern.Length && (t == text.Length || text.IsSlash(t)))
                        return GlobMatchResult.NoMatch;
                }
                // Bash's terminal pathname wildcard run can accept the remaining subject, including slashes.
                // In other contexts an authored final wildcard supplies the longest match at this origin.
                // The implicit search wildcard still selects the leftmost empty match.
                if (p == pattern.Length && !shortestPrefix && !pattern.IsSearchStar(star))
                {
                    start = origin;
                    length = text.Length - origin;
                    return GlobMatchResult.Match;
                }
                starSuffix = p;
                match = t;
                continue;
            }
            if (activeSyntax && atom == '[')
            {
                var bracketEnd = p;
                if (pattern.MatchBracket(ref bracketEnd, text[t], star >= 0, cancellationToken))
                {
                    p = bracketEnd;
                    t += text.Width(t);
                    continue;
                }
                if (bracketEnd != p)
                {
                    if (!TryAdvanceStar(ref p, ref t, star, starSuffix, ref match, ref origin, ref pattern,
                            text, length >= 0, cancellationToken))
                        break;
                    continue;
                }
            }
            if (atom >= 0 && pattern.LiteralEquals(atom, text[t]))
            {
                p = pattern.Next(p);
                t += text.Width(t);
                continue;
            }
            if (TryAdvanceStar(ref p, ref t, star, starSuffix, ref match, ref origin, ref pattern,
                    text, length >= 0, cancellationToken))
                continue;
            break;
        }
        while (p < pattern.Length && pattern.IsActive(p, '*'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            p = pattern.Next(p);
        }
        if (p == pattern.Length && (!requireEnd || t == text.Length))
        {
            start = origin;
            length = t - origin;
        }
        return length >= 0 ? GlobMatchResult.Match : GlobMatchResult.NoMatch;

        static bool TryAdvanceStar(ref int p, ref int t, int star, int suffix, ref int match, ref int origin,
            ref PatternInput pattern, scoped GlobInput text, bool found, CancellationToken cancellationToken)
        {
            // Once a search matches, keep its leftmost start while extending its own stars.
            if (star < 0 || match == text.Length || found && pattern.IsSearchStar(star))
                return false;
            var next = match + text.Width(match);
            if (text.CanSearchForwardBytes && text.Length - next >= 32 && !pattern.Pathname
                && pattern.TryGetCaseSensitiveAsciiLiteral(suffix, out var literal))
            {
                // An ASCII byte always starts a character in forward UTF-8 traversal.
                next = text.FindForwardByte(next, literal, cancellationToken);
                if (next < 0)
                    return false;
            }
            if (pattern.Pathname && next < text.Length && text.IsSlash(next))
                return false;
            match = next;
            p = suffix;
            t = match;
            if (pattern.IsSearchStar(star))
                origin = match;
            return true;
        }

        static bool ReadPathnameWildcards(ref int p, ref int t, ref PatternInput pattern, scoped GlobInput text,
            CancellationToken cancellationToken)
        {
            // Bash consumes the '?' atoms in a consecutive wildcard run before finding its suffix.
            while (p < pattern.Length)
            {
                var token = pattern[p];
                if (token is not ('*' or '?') || !pattern.IsActive(p, token))
                    break;
                cancellationToken.ThrowIfCancellationRequested();
                if (t < text.Length && text.IsSlash(t))
                    return false;
                if (token == '?')
                {
                    if (t == text.Length)
                        return false;
                    t += text.Width(t);
                }
                p = pattern.Next(p);
            }
            return true;
        }
    }

    // A valid but nonmatching class must not fall back to matching its opening bracket literally.
    private static bool TryReadBracket(GlobInput pattern, in GlobMaskSpan mask, ref int position,
        scoped ref BracketMembership members, ref BracketScan scan, CancellationToken cancellationToken,
        bool closingBracketKnown)
    {
        if (!closingBracketKnown && !scan.HasFollowingClose(pattern, in mask, position, cancellationToken))
            return false;
        var start = position;
        position++;
        if (position >= pattern.Length)
        {
            position = start;
            return false;
        }

        if (mask[position] == GlobMask.Active && pattern[position] is '!' or '^')
        {
            members.Negate = true;
            position++;
        }

        // A closing bracket is a literal member when it is first, including after negation.
        var firstMember = position;
        for (; position < pattern.Length
               && (pattern[position] != ']' || mask[position] != GlobMask.Active || position == firstMember);)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ReadMember(pattern, in mask, position, ref scan, cancellationToken, out var member))
            {
                position = start;
                return false;
            }
            var next = member.End;
            // A slash in member lookahead ends pathname matching while the bracket spelling still parses.
            if (members.Pathname && !member.IsSet && next < pattern.Length && pattern[next] == '/'
                && mask[next] == GlobMask.Active)
                members.StopBeforeSlash();
            if (!member.IsSet && next + 1 < pattern.Length && pattern[next] == '-' && mask[next] == GlobMask.Active
                && (pattern[next + 1] != ']' || mask[next + 1] != GlobMask.Active))
            {
                var endpoint = next + 1;
                var last = new BracketMember(endpoint + pattern.Width(endpoint), pattern[endpoint], default, IsSet: false);
                // Only a collating symbol is a range endpoint. A class/equivalence prefix
                // retains '[' as the ordinary endpoint, as in the existing bracket grammar.
                if (pattern[endpoint] == '[' && mask[endpoint] == GlobMask.Active && endpoint + 1 < pattern.Length
                    && pattern[endpoint + 1] == '.' && mask[endpoint + 1] == GlobMask.Active
                    && !ReadMember(pattern, in mask, endpoint, ref scan, cancellationToken, out last))
                {
                    position = start;
                    return false;
                }
                members.AddRange(member.Value, last.Value);
                position = last.End;
                continue;
            }
            if (member.Value >= 0)
                members.AddRange(member.Value, member.Value);
            else
                members.AddClass(member.Class);
            position = next;
        }

        if (position >= pattern.Length || pattern[position] != ']')
        {
            position = start;
            return false;
        }

        position++;
        return true;

        static bool ReadMember(GlobInput pattern, in GlobMaskSpan mask, int start, ref BracketScan scan,
            CancellationToken cancellationToken, out BracketMember member)
        {
            member = new(start + pattern.Width(start), pattern[start], default, IsSet: false);
            if (pattern[start] != '[' || mask[start] != GlobMask.Active || start + 1 >= pattern.Length
                || mask[start + 1] != GlobMask.Active)
                return true;
            var marker = pattern[start + 1];
            if (marker == '=')
            {
                // Equivalence elements have one unquoted character in the fixed profile.
                // Other spellings fall back to ordinary bracket members, not a locale lookup.
                var value = start + 2;
                if (value >= pattern.Length) return true;
                var closing = value + pattern.Width(value);
                if (closing + 1 < pattern.Length && Unquoted(in mask, value, closing)
                    && pattern[closing] == '=' && mask[closing] == GlobMask.Active
                    && pattern[closing + 1] == ']' && mask[closing + 1] == GlobMask.Active)
                    member = new(closing + 2, pattern[value], default, IsSet: true);
                return true;
            }
            if (marker is not (':' or '.'))
                return true;
            var close = scan.FindTerminator(pattern, in mask, start + 2, marker, cancellationToken);
            // A malformed class prefix retains ':' and its following name as ordinary
            // members, excluding the inner '['. An unfinished collating element makes
            // the enclosing bracket incomplete, retaining its literal fallback.
            if (close < 0)
            {
                if (marker != ':') return false;
                member = new(start + 2, ':', default, IsSet: false);
                return true;
            }
            if (marker == '.')
            {
                var value = start + 2;
                var single = value < close && value + pattern.Width(value) == close
                    && Unquoted(in mask, value, close) && mask[close] == GlobMask.Active;
                member = new(close + 2, single ? pattern[value] : -1, default, IsSet: false);
                return true;
            }

            var kind = ShellCharacterClass.Kind.None;
            var length = close - start - 2;
            if (length <= 6)
            {
                Span<byte> name = stackalloc byte[6];
                var count = 0;
                for (; count < length; count++)
                {
                    var character = pattern[start + 2 + count];
                    if (character > 127) break;
                    name[count] = (byte)character;
                }
                if (count == length)
                    _ = ShellCharacterClass.TryParse(name[..length], out kind);
            }
            // Quoting ordinary name letters does not change the class. The opening
            // markers and terminating ']' still retain their own structural masks.
            member = new(close + 2, -1, kind, IsSet: true);
            return true;

            static bool Unquoted(in GlobMaskSpan mask, int start, int end)
            {
                for (var index = start; index < end; index++)
                    if (mask[index] != GlobMask.Active) return false;
                return true;
            }
        }
    }

    private readonly record struct BracketMember(int End, int Value, ShellCharacterClass.Kind Class, bool IsSet);

    private ref struct BracketMembership(int value, Span<ulong> ranges, bool ignoreAsciiCase)
    {
        private readonly Span<ulong> _ranges = ranges;
        private readonly int _rangeValue = ignoreAsciiCase ? AsciiByte.ToLowerAscii(value) : value;
        private bool _stopped;
        public bool Pathname { get; init; }
        public bool CollectAsciiMembers { get; init; }
        public int RangeCount { get; private set; }
        public UInt128 AsciiMembers { get; private set; }
        public uint Classes { get; private set; }
        public bool Negate { get; set; }
        public bool Matched { get; private set; }

        public void StopBeforeSlash()
        {
            _stopped = true;
            if (Negate)
            {
                // The separator ends the bracket check before negation can admit a subject.
                RangeCount = 0;
                Classes = 0;
                Matched = false;
                Negate = false;
            }
        }

        public void AddRange(int lower, int upper)
        {
            if (_stopped)
                return;
            if (ignoreAsciiCase)
            {
                lower = AsciiByte.ToLowerAscii(lower);
                upper = AsciiByte.ToLowerAscii(upper);
            }
            if (lower < 0 || upper < lower)
                return;
            Matched |= _rangeValue >= lower && _rangeValue <= upper;
            if (!_ranges.IsEmpty)
                _ranges[RangeCount] = PackRange(lower, upper);
            if (CollectAsciiMembers && lower < 128)
                AsciiMembers |= (UInt128.MaxValue << lower) & (UInt128.MaxValue >> (127 - Math.Min(upper, 127)));
            RangeCount++;
        }

        public void AddClass(ShellCharacterClass.Kind kind)
        {
            if (_stopped)
                return;
            Matched |= ShellCharacterClass.Matches(kind, value);
            if (kind != ShellCharacterClass.Kind.None)
                Classes |= 1u << (int)kind;
        }
    }

    private static ulong PackRange(int lower, int upper) => ((ulong)(uint)lower << 32) | (uint)upper;
    private static int LowerBound(ulong range) => (int)(range >> 32);
    private static int UpperBound(ulong range) => (int)(uint)range;

    // Help supplies only ASCII names. Fixed scratch avoids a new memory-admission requirement.
    [InlineArray(4)]
    private struct AsciiBracketCache
    {
        private AsciiPreparedBracket _element0;
    }

    private readonly record struct AsciiPreparedBracket(int StartPlusOne, int End, UInt128 Members, uint Classes, bool Negate)
    {
        public bool Matches(int value) => (((Members >> value) & 1) != 0 || MatchesAsciiClass(Classes, value)) != Negate;
    }

    private static bool MatchesAsciiClass(uint classes, int value)
    {
        if (value > 127)
            return false;
        for (; classes != 0; classes &= classes - 1)
            if (ShellCharacterClass.Matches((ShellCharacterClass.Kind)BitOperations.TrailingZeroCount(classes), value))
                return true;
        return false;
    }

    private readonly record struct PreparedBracket(int End, ReadOnlyMemory<ulong> Ranges, uint Classes, bool Negate)
    {
        public bool Matches(int value, bool ignoreAsciiCase)
        {
            var candidate = ignoreAsciiCase ? AsciiByte.ToLowerAscii(value) : value;
            var ranges = Ranges.Span;
            var first = 0;
            var last = ranges.Length;
            while (first < last)
            {
                var middle = first + (last - first) / 2;
                var range = ranges[middle];
                if (candidate < LowerBound(range))
                    last = middle;
                else if (candidate > UpperBound(range))
                    first = middle + 1;
                else
                    return !Negate;
            }

            return MatchesAsciiClass(Classes, value) != Negate;
        }
    }

    /// <summary>Reuses terminal lookahead while literal fallback advances through overlapping candidates.</summary>
    private struct BracketScan
    {
        private int _lastClosingBracket;
        private int _classStart;
        private int _classEnd;
        private int _symbolStart;
        private int _symbolEnd;

        public bool HasFollowingClose(GlobInput pattern, in GlobMaskSpan mask, int start, CancellationToken cancellationToken)
        {
            // Zero is unscanned, -1 is absent, and a positive value is offset plus one.
            // Literal fallback can reach many '[' positions, which share the same last closing offset.
            if (_lastClosingBracket == 0)
            {
                var last = pattern.FindLastActiveClosingBracket(in mask, cancellationToken);
                _lastClosingBracket = last < 0 ? -1 : last + 1;
            }
            return _lastClosingBracket > start + 1;
        }

        public int FindTerminator(GlobInput pattern, in GlobMaskSpan mask, int start, int marker, CancellationToken cancellationToken)
        {
            ref var from = ref (marker == ':' ? ref _classStart : ref _symbolStart);
            ref var end = ref (marker == ':' ? ref _classEnd : ref _symbolEnd);
            // Zero is unscanned, -1 is an absent suffix terminator; a positive end
            // stores its physical offset plus one. Earlier candidates still rescan.
            if (end != 0 && from <= start && (end < 0 || start < end))
                return end < 0 ? -1 : end - 1;
            from = start;
            end = -1;
            for (var index = start; index + 1 < pattern.Length; index += pattern.Width(index))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (pattern[index] == marker && pattern[index + 1] == ']' && mask[index + 1] == GlobMask.Active)
                {
                    end = index + 1;
                    return index;
                }
            }
            return -1;
        }
    }

    private enum PatternTraversal { Forward, Reverse, Search }

    private struct PatternBrackets
    {
        public BracketScan Scan;
        public int FurthestPositionPlusOne;
        public Dictionary<int, PreparedBracket>? Prepared;
        public long Bytes;

        public void Refund(MemoryCapacity? memory, long bytes)
        {
            if (memory == null || bytes == 0)
                return;
            memory.Resize(memory.Bytes - bytes);
            Bytes -= bytes;
        }

        public void Release(MemoryCapacity? memory)
        {
            Refund(memory, Bytes);
            this = default;
        }
    }

    /// <summary>Maps traversal positions to original pattern atoms and their quoting metadata.</summary>
    private ref struct PatternInput
    {
        private const int PrepareBracketThreshold = 16;
        private readonly GlobInput _source;
        private readonly GlobMaskSpan _mask;
        private readonly ReadOnlySpan<int> _atoms;
        private readonly PatternTraversal _traversal;
        private readonly MemoryCapacity? _memory;
        public PatternBrackets Brackets;
        public Span<AsciiPreparedBracket> AsciiBrackets { get; init; }
        public bool RepeatedMatches { get; init; }
        public bool IgnoreAsciiCase { get; init; }
        public bool Pathname { get; init; }
        private bool Reverse => _traversal == PatternTraversal.Reverse;
        private bool Search => _traversal == PatternTraversal.Search;

        public PatternInput(GlobInput source, GlobMaskSpan mask, ReadOnlySpan<int> atoms,
            PatternTraversal traversal, MemoryCapacity? memory)
        {
            _source = source;
            _mask = mask;
            _atoms = atoms;
            _traversal = traversal;
            _memory = memory;
        }
        public int Length => (Reverse && !_atoms.IsEmpty ? _atoms.Length : _source.Length) + (Search ? 1 : 0);
        public bool IsSearchStar(int position) => Search && position == 0;
        private int Original(int position)
        {
            if (!Reverse)
                return position - (Search ? 1 : 0);
            return _atoms.IsEmpty ? _source.Length - 1 - position : _atoms[_atoms.Length - 1 - position];
        }
        public int this[int position] => IsSearchStar(position) ? '*' : _source[Original(position)];
        public bool LiteralEquals(int expected, int value) => expected == value
            || IgnoreAsciiCase && AsciiByte.ToLowerAscii(expected) == AsciiByte.ToLowerAscii(value);
        public bool HasActiveSyntax(int position) => IsSearchStar(position) || _mask[Original(position)] == GlobMask.Active;
        public bool IsActive(int position, int value) => this[position] == value && HasActiveSyntax(position);
        public bool TryGetCaseSensitiveAsciiLiteral(int position, out byte literal)
        {
            literal = 0;
            if (IgnoreAsciiCase || position >= Length)
                return false;
            var value = this[position];
            if ((uint)value > 127 || value is '*' or '?' or '[' && HasActiveSyntax(position))
                return false;
            literal = (byte)value;
            return true;
        }
        public int Next(int position) => Reverse || IsSearchStar(position) ? position + 1
            : position + _source.Width(Original(position));
        public bool MatchBracket(ref int position, int value, bool mayRetry, CancellationToken cancellationToken)
        {
            var cacheSlot = 0;
            for (; cacheSlot < AsciiBrackets.Length; cacheSlot++)
            {
                ref readonly var cached = ref AsciiBrackets[cacheSlot];
                if (cached.StartPlusOne == 0)
                    break;
                if (cached.StartPlusOne == position + 1)
                {
                    if (cached.End == position)
                        return false;
                    position = cached.End;
                    return cached.Matches(value);
                }
            }
            var collectAsciiMembers = cacheSlot < AsciiBrackets.Length;
            if (Brackets.Prepared is { } brackets && brackets.TryGetValue(position, out var prepared))
            {
                position = prepared.End;
                return prepared.Matches(value, IgnoreAsciiCase);
            }

            var original = Original(position);
            if (Reverse)
            {
                if (_atoms.IsEmpty)
                    return false;
                var following = _atoms.Length - position;
                var endOfAtom = following == _atoms.Length ? _source.Length : _atoms[following];
                if (endOfAtom == original + 1)
                    return false; // Atom preparation already established a literal '['.
            }
            var end = original;
            var members = new BracketMembership(value, default, IgnoreAsciiCase)
            {
                Pathname = Pathname,
                CollectAsciiMembers = collectAsciiMembers
            };
            // The reverse atom table already establishes that this bracket closes.
            if (!TryReadBracket(_source, in _mask, ref end, ref members, ref Brackets.Scan, cancellationToken,
                    closingBracketKnown: Reverse))
            {
                if (collectAsciiMembers)
                    AsciiBrackets[cacheSlot] = new(position + 1, position, default, 0, false);
                return false;
            }

            var endPosition = Reverse ? position + 1 : end + (Search ? 1 : 0);
            // A wildcard retry or another subject can revisit a wide bracket.
            // Keep small and unrevisited brackets allocation-free.
            if (collectAsciiMembers)
                AsciiBrackets[cacheSlot] = new(position + 1, endPosition, members.AsciiMembers, members.Classes, members.Negate);
            else if ((mayRetry || RepeatedMatches) && end - original >= PrepareBracketThreshold)
            {
                if (position < Brackets.FurthestPositionPlusOne)
                    PrepareBracket(position, original, endPosition, members.RangeCount, members.Classes,
                        members.Negate, cancellationToken);
                else
                    Brackets.FurthestPositionPlusOne = position + 1;
            }
            position = endPosition;
            return members.Matched != members.Negate;
        }

        private void PrepareBracket(int position, int original, int end, int rangeCount, uint classes, bool negate,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadOnlyMemory<ulong> normalized = default;
            if (rangeCount > 0)
            {
                ChargeBracketMemory(MemoryCapacity.ArrayBackingBytes<ulong>(rangeCount));
                cancellationToken.ThrowIfCancellationRequested();
                var ranges = new ulong[rangeCount];
                var members = new BracketMembership(-1, ranges, IgnoreAsciiCase) { Pathname = Pathname };
                _ = TryReadBracket(_source, in _mask, ref original, ref members, ref Brackets.Scan, cancellationToken,
                    closingBracketKnown: true);
                ranges.AsSpan().Sort();
                var used = 0;
                // Disjoint intervals allow membership queries even when source ranges overlap.
                foreach (var range in ranges)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (used == 0 || LowerBound(range) > UpperBound(ranges[used - 1]) + 1)
                    {
                        ranges[used++] = range;
                        continue;
                    }
                    var previous = ranges[used - 1];
                    ranges[used - 1] = PackRange(LowerBound(previous), Math.Max(UpperBound(previous), UpperBound(range)));
                }
                normalized = ranges.AsMemory(0, used);
            }

            if (Brackets.Prepared == null)
            {
                ChargeBracketMemory(128);
                cancellationToken.ThrowIfCancellationRequested();
                Brackets.Prepared = new Dictionary<int, PreparedBracket>();
            }
            var capacity = Brackets.Prepared.EnsureCapacity(0);
            if (Brackets.Prepared.Count == capacity)
            {
                var target = checked(Math.Max(4, capacity * 2));
                const int entryBytes = 64;
                var replacementBytes = 128 + entryBytes * (2L * target + 1);
                ChargeBracketMemory(replacementBytes);
                cancellationToken.ThrowIfCancellationRequested();
                var actual = Brackets.Prepared.EnsureCapacity(target);
                var retired = capacity == 0 ? 0 : 128L + entryBytes * capacity;
                Brackets.Refund(_memory, replacementBytes + retired - (128L + entryBytes * actual));
            }
            Brackets.Prepared.Add(position, new PreparedBracket(end, normalized, classes, negate));
        }

        private void ChargeBracketMemory(long bytes)
        {
            if (_memory == null)
                return;
            _memory.Grow(bytes);
            Brackets.Bytes += bytes;
        }

        public void ReleaseBracketMemory() => Brackets.Release(_memory);
    }

    // Text is traversed in its native byte/code-unit representation; no decoded or reversed copy is needed.
    private readonly ref struct GlobInput
    {
        private readonly ReadOnlySpan<char> _text;
        private readonly ReadOnlySpan<byte> _bytes;
        private readonly bool _utf8;
        private readonly bool _byteCharacters;
        private readonly bool _scalarText;
        private readonly bool _reverse;
        public GlobInput(ReadOnlySpan<char> text, bool scalarCharacters)
        {
            _text = text;
            _bytes = default;
            _utf8 = false;
            _byteCharacters = false;
            _scalarText = scalarCharacters;
            _reverse = false;
        }
        public GlobInput(ReadOnlySpan<byte> bytes, bool byteCharacters, bool reverse)
        {
            _bytes = bytes;
            _text = default;
            _utf8 = true;
            _byteCharacters = byteCharacters;
            _scalarText = false;
            _reverse = reverse;
        }
        public int Length => _utf8 ? _bytes.Length : _text.Length;
        public bool CanSearchForwardBytes => _utf8 && !_reverse;

        // The pathname matcher tests slash boundaries in the original byte coordinates.
        public bool IsSlash(int index) => _bytes[index] == (byte)'/';

        public int FindForwardByte(int start, byte value, CancellationToken cancellationToken)
        {
            Debug.Assert(CanSearchForwardBytes);
            const int ScanBytes = 4096;
            for (var position = start; position < _bytes.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(ScanBytes, _bytes.Length - position);
                var offset = _bytes.Slice(position, length).IndexOf(value);
                if (offset >= 0)
                    return position + offset;
                position += length;
            }
            return -1;
        }

        public int FindLastActiveClosingBracket(in GlobMaskSpan mask, CancellationToken cancellationToken)
        {
            Debug.Assert(!_reverse);
            // ASCII ']' occupies one byte or code unit at its original activity offset.
            return _utf8 ? LastIndexOfActive(_bytes, (byte)']', in mask, cancellationToken)
                : LastIndexOfActive(_text, ']', in mask, cancellationToken);

            static int LastIndexOfActive<T>(ReadOnlySpan<T> contents, T bracket, in GlobMaskSpan mask,
                CancellationToken cancellationToken) where T : IEquatable<T>
            {
                for (var end = contents.Length; end > 0;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var start = Math.Max(0, end - GlobMask.SyntaxScanBlockBytes);
                    var hit = contents[start..end].LastIndexOf(bracket);
                    if (hit >= 0)
                    {
                        var index = start + hit;
                        if (mask[index] == GlobMask.Active)
                            return index;
                        for (index--; index >= start; index--)
                        {
                            if (contents[index].Equals(bracket) && mask[index] == GlobMask.Active)
                                return index;
                        }
                    }
                    end = start;
                }
                return -1;
            }
        }

        // Advance over pairs while keeping indices in the original UTF-16 mask coordinates.
        private bool HasSurrogatePair(int index) =>
            _scalarText && index + 1 < _text.Length && char.IsSurrogatePair(_text[index], _text[index + 1]);

        public int Width(int index)
        {
            if (!_utf8) return HasSurrogatePair(index) ? 2 : 1;
            if (_byteCharacters) return 1;
            if (!_reverse) return Utf8Text.FirstCharacterLength(_bytes[index..]);
            return Utf8Text.LastCharacterLength(_bytes[..(_bytes.Length - index)]);
        }
        public int this[int index]
        {
            get
            {
                if (!_utf8)
                    return HasSurrogatePair(index) ? char.ConvertToUtf32(_text[index], _text[index + 1]) : _text[index];
                if (_byteCharacters) return _bytes[_reverse ? _bytes.Length - index - 1 : index];
                var status = _reverse
                    ? Rune.DecodeLastFromUtf8(_bytes[..(_bytes.Length - index)], out var rune, out _)
                    : Rune.DecodeFromUtf8(_bytes[index..], out rune, out _);
                return status == OperationStatus.Done ? rune.Value
                    : 0x110000 + _bytes[_reverse ? _bytes.Length - index - 1 : index];
            }
        }
    }
}

public enum GlobMatchResult { NoMatch, Match }
