using System.Text;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed class PatternTraversalTests
{
    [Fact]
    public async Task ReachedFrozenCasePatternsReuseParsedFields()
    {
        const int alternatives = 1024;
        var body = string.Concat(Enumerable.Repeat("z?) test -e wrong;;\n", alternatives));
        var script = Parser.Parse("case \"$1\" in\n" + body + "esac\ntest -e after");
        FilePathResolutionResult[] exists = [FilePathResolutionResult.Success(FilePathInfo.FromKind(FilePathKind.File))];

        _ = await Measure();
        var allocations = new long[3];
        for (var index = 0; index < allocations.Length; index++)
            allocations[index] = await Measure();
        Array.Sort(allocations);
        Assert.True(allocations[1] < 100_000, $"A frozen case allocated {allocations[1]} bytes.");

        async Task<long> Measure()
        {
            var evaluation = new Evaluation.Evaluation(script);
            var governor = new MemoryGovernor(1024 * 1024);
            using var owner = governor.CreateScope();
            evaluation.Memory.Budget = owner;
            evaluation.ReplacePositionalParameters([ShellValue.FromText("aaaaaaaaaaaaaaaa")]);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var next = evaluation.GetNextStep();
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(next.IsCompletedSuccessfully);
            var after = Assert.IsType<PathInfosOperation>(await next);
            Assert.Equal("/after", Assert.Single(after.Paths).Path);
            after.SetResult(exists);
            Assert.Null(await evaluation.GetNextStep());
            Assert.Equal(0, evaluation.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return allocated;
        }
    }

    [Fact]
    public async Task NocasematchReplacementPreservesMatchedBytesAndLeavesRemovalCaseSensitive()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            shopt -s nocasematch
            v=AbCaBcAbC
            printf '<%s>\n' "${v/abc/X}" "${v//abc/<&>}" "${v/#[a]bc/<&>}" "${v/%[a]bc/<&>}"
            printf '<%s>\n' "${v/#abc/<&>}" "${v/%abc/<&>}"
            printf '<%s>\n' "${v#abc}" "${v%abc}"
            """);

        Assert.Equal("<XaBcAbC>\n<<AbC><aBc><AbC>>\n<<AbC>aBcAbC>\n<AbCaBc<AbC>>\n"
            + "<<AbC>aBcAbC>\n<AbCaBc<AbC>>\n<AbCaBcAbC>\n<AbCaBcAbC>\n",
            result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    public void LiteralCaseComparisonKeepsHighBytesAtBlockBoundaries(int highByteOffset)
    {
        var pattern = new byte[8195];
        var subject = new byte[pattern.Length];
        pattern.AsSpan().Fill((byte)'A');
        subject.AsSpan().Fill((byte)'a');
        Assert.True(AsciiByte.EqualsIgnoringAsciiCase(pattern, subject, CancellationToken.None));

        pattern[highByteOffset] = subject[highByteOffset] = 0xc1;
        Assert.True(AsciiByte.EqualsIgnoringAsciiCase(pattern, subject, CancellationToken.None));
        subject[highByteOffset] = 0xe1;
        Assert.False(AsciiByte.EqualsIgnoringAsciiCase(pattern, subject, CancellationToken.None));
        subject[highByteOffset] = pattern[highByteOffset];
        subject[^1] = (byte)'b';
        Assert.False(AsciiByte.EqualsIgnoringAsciiCase(pattern, subject, CancellationToken.None));
    }

    [Theory]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    public void PreparedLiteralFoldingKeepsNonAsciiBytesAndSearchOffsets(int highByteOffset)
    {
        var bytes = new byte[8195];
        bytes.AsSpan().Fill((byte)'A');
        bytes[highByteOffset] = 0xff;
        bytes[^1] = (byte)'Z';

        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        try
        {
            var needle = ShellValue.FromBytes(bytes);
            var pattern = ShellPattern.FromUnescaped(needle, null, memory, CancellationToken.None, ignoreAsciiCase: true);
            using var scratch = new MemoryCapacity(scope, 0);
            byte[] withPrefix = [(byte)'.', .. bytes];
            var subject = pattern.PrepareSubjectBytes(ShellValue.FromBytes(withPrefix), scratch, CancellationToken.None);
            Assert.Equal((byte)'a', subject[1]);
            Assert.Equal((byte)0xff, subject[highByteOffset + 1]);
            Assert.Equal((byte)'z', subject[^1]);
            Assert.Equal((byte)'A', withPrefix[1]);
            Assert.Equal((byte)'Z', bytes[^1]);
            Assert.True(pattern.TryFindInPreparedSubject(subject, byteCharacters: false, CancellationToken.None, out var offset, out var length));
            Assert.Equal(1, offset);
            Assert.Equal(bytes.Length, length);
            Assert.True(pattern.TryMatchPreparedPrefix(subject[1..], shortest: false, CancellationToken.None, out length));
            Assert.Equal(bytes.Length, length);
            Assert.True(pattern.TryMatchPreparedSuffix(subject, shortest: false, CancellationToken.None, out offset));
            Assert.Equal(1, offset);
            using (var search = pattern.CreateSearch(scratch))
            {
                Assert.True(search.TryFindInPreparedSubject(subject, byteCharacters: false, CancellationToken.None, out offset, out length));
                Assert.Equal(1, offset);
                Assert.Equal(bytes.Length, length);
            }

            var lowercase = ShellValue.FromBytes(subject.ToArray());
            var borrowed = pattern.PrepareSubjectBytes(lowercase, scratch, CancellationToken.None);
            Assert.True(borrowed.Overlaps(lowercase.Bytes.Span, out offset));
            Assert.Equal(0, offset);
            Assert.Equal(MemoryCapacity.ArrayBackingBytes<byte>(withPrefix.Length), scratch.Bytes);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void TerminalEscapeKeepsPreviouslyDecodedBytesAndActivity()
    {
        var raw = ShellValue.FromBytes(new byte[] { (byte)'\\', (byte)'*', 0xff, (byte)'\\' });
        var mask = new GlobMask(ReadOnlyMemory<byte>.Empty);
        var governor = new MemoryGovernor(1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            Assert.False(mask.TryUnescape(raw, memory, CancellationToken.None, out var decoded, out var activity));
            Assert.Equal(new byte[] { (byte)'*', 0xff, (byte)'\\' }, decoded.Bytes.ToArray());
            Assert.Equal(new byte[] { 0, GlobMask.Active, GlobMask.Active }, activity.Memory.ToArray());
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(4096, false)]
    [InlineData(4096, true)]
    public void TerminalEscapeChecksTheNextActiveBracketAfterAClosedExpression(int quotedCount, bool closeSecond)
    {
        var quoted = new string('[', quotedCount);
        ExpandedWord[] words =
        [
            new([
                new(ShellValue.FromText("[x]"), isGlobQuoted: false),
                new(ShellValue.FromText(quoted), isGlobQuoted: true),
                new(ShellValue.FromText(closeSecond ? @"[y]\" : @"[y\"), isGlobQuoted: false)
            ])
        ];
        var subject = Encoding.ASCII.GetBytes("x" + quoted + (closeSecond ? @"y\" : @"[y\"));
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var prepared = ShellPattern.FromWords(words, memory, CancellationToken.None);

            Assert.Equal(closeSecond, ShellPattern.MatchesWords(words, subject, memory, CancellationToken.None));
            if (closeSecond)
            {
                var accepted = Assert.IsType<ShellPattern>(prepared);
                Assert.True(accepted.TryMatchPreparedPrefix(subject, shortest: false, CancellationToken.None, out var length));
                Assert.Equal(subject.Length, length);
            }
            else
                Assert.Null(prepared);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    public void PatternPreparationPreservesActivityAcrossScanBoundaries(int escapeOffset)
    {
        var spelling = new byte[escapeOffset + 3];
        spelling.AsSpan().Fill((byte)'x');
        spelling[0] = (byte)'\\';
        spelling[1] = 0xff;
        "\\*?"u8.CopyTo(spelling.AsSpan(escapeOffset));
        var activity = new byte[spelling.Length];
        activity.AsSpan(1).Fill(GlobMask.Active);
        var mask = new GlobMask(activity);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            Assert.True(mask.TryUnescape(ShellValue.FromBytes(spelling), memory, CancellationToken.None,
                out var value, out var unescapedMask));
            byte[] expected = [.. spelling.AsSpan(0, escapeOffset), .. "*?"u8];
            Assert.Equal(expected, value.Bytes.ToArray());
            Assert.Equal((byte)0, unescapedMask.Memory.Span[0]);
            Assert.Equal((byte)0, unescapedMask.Memory.Span[escapeOffset]);
            Assert.Equal(GlobMask.Active, unescapedMask.Memory.Span[^1]);

            var pattern = ShellPattern.FromUnescaped(value, unescapedMask, memory, CancellationToken.None);
            expected[^1] = (byte)'z';
            Assert.True(pattern.TryMatchPreparedPrefix(expected, shortest: false, CancellationToken.None, out var length));
            Assert.Equal(expected.Length, length);
            expected[^2] = (byte)'y';
            Assert.False(pattern.TryMatchPreparedPrefix(expected, shortest: false, CancellationToken.None, out _));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PatternProjectionPreservesByteActivityAcrossSegments(bool quotedContent)
    {
        var word = new ExpandedWord([
            new(ShellValue.FromBytes(new byte[] { 0xc3 }), isGlobQuoted: false),
            new(ShellValue.Empty, isGlobQuoted: true),
            new(ShellValue.FromBytes(new byte[] { 0xa9, (byte)'*' }), isGlobQuoted: quotedContent),
            new(ShellValue.FromBytes(new byte[] { 0xff, (byte)'?' }), isGlobQuoted: false)
        ]);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var (value, mask) = ExpandedWord.JoinPatternWithSpaces([word], memory);
            Assert.Equal<byte>([0xc3, 0xa9, (byte)'*', 0xff, (byte)'?'], value.Bytes.ToArray());
            Assert.Equal<byte>(quotedContent ? [1, 0, 0, 1, 1] : [], Assert.IsType<GlobMask>(mask).Memory.ToArray());
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void AllActiveProjectionsShareAnEmptyMaskThroughEscaping()
    {
        ExpandedWord[] escaped = [new([new(ShellValue.FromText(@"\*"), isGlobQuoted: false)])];
        ExpandedWord[] wildcard = [new([new(ShellValue.FromText("?"), isGlobQuoted: false)])];
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var (escapedValue, escapedMask) = ExpandedWord.JoinPatternWithSpaces(escaped, memory);
            var source = Assert.IsType<GlobMask>(escapedMask);
            Assert.True(source.TryUnescape(escapedValue, memory, CancellationToken.None, out var value, out var mask));
            Assert.Equal(ShellValue.FromText("*"), value);
            Assert.Equal<byte>([0], mask.Memory.ToArray());

            var (_, wildcardMask) = ExpandedWord.JoinPatternWithSpaces(wildcard, memory);
            Assert.Same(source, wildcardMask);
            Assert.True(source.Memory.IsEmpty);
            Assert.True(ShellPattern.MatchesWords(wildcard, "a"u8, memory, CancellationToken.None));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("?\\*", "a*", "ab", false)]
    [InlineData("?\\*", "a*", "ab", true)]
    [InlineData("\\**", "*tail", "atail", false)]
    [InlineData("\\**", "*tail", "atail", true)]
    [InlineData("\\?", "?", "a", false)]
    [InlineData("\\?", "?", "a", true)]
    [InlineData("x\\", "x\\", "x", false)]
    [InlineData("x\\", "x\\", "x", true)]
    public void QuotedPatternPrefixPreservesActiveSyntaxAfterIt(
        string suffix, string match, string miss, bool prepare)
    {
        var prefix = new string('x', 4096) + "*";
        ExpandedWord[] words = [new([
            new(ShellValue.FromText(prefix), isGlobQuoted: true),
            new(ShellValue.FromText(suffix), isGlobQuoted: false)])];
        var matched = ShellValue.FromText(prefix + match).Bytes;
        var missed = ShellValue.FromText(prefix + miss).Bytes;
        var governor = new MemoryGovernor(512 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            if (prepare)
            {
                var pattern = ShellPattern.FromWords(words, memory, CancellationToken.None);
                Assert.NotNull(pattern);
                Assert.True(pattern.TryMatchPreparedPrefix(matched.Span, shortest: false, CancellationToken.None, out var length));
                Assert.Equal(matched.Length, length);
                Assert.False(pattern.TryMatchPreparedPrefix(missed.Span, shortest: false, CancellationToken.None, out _));
            }
            else
            {
                Assert.True(ShellPattern.MatchesWords(words, matched.Span, memory, CancellationToken.None));
                Assert.False(ShellPattern.MatchesWords(words, missed.Span, memory, CancellationToken.None));
            }
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData((byte)'?', (byte)0)]
    [InlineData((byte)1, GlobMask.Active)]
    [InlineData((byte)127, GlobMask.Active)]
    public void EscapeDecodingKeepsTheLastProtectedByteAndTheLiteralTail(byte protectedByte, byte activity)
    {
        var source = new byte[4 + 8192];
        source.AsSpan().Fill((byte)'x');
        source[0] = (byte)'\\';
        source[1] = (byte)'*';
        source[2] = (byte)'\\';
        source[3] = protectedByte;
        var inputActivity = new byte[source.Length];
        inputActivity.AsSpan().Fill(GlobMask.Active);
        inputActivity[3] = activity;
        inputActivity[4] = 0;
        inputActivity[^1] = 0;
        var governor = new MemoryGovernor(128 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var inputMask = new GlobMask(inputActivity);
            Assert.True(inputMask.TryUnescape(ShellValue.FromBytes(source), memory, CancellationToken.None,
                out var value, out var mask));
            Assert.Equal<byte>([(byte)'*', 1, protectedByte, .. source.AsSpan(4)], value.Bytes.ToArray());
            Assert.Equal<byte>([0, 0, GlobMask.Active, .. inputActivity.AsSpan(4)], mask.Memory.ToArray());
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void PatternJoinMarksSeparatorsActiveAroundAnEmptyField()
    {
        ExpandedWord[] fields = [
            new([new(ShellValue.FromText("q"), isGlobQuoted: false)]),
            new([new(ShellValue.FromBytes(new byte[] { 0xff, (byte)'*' }), isGlobQuoted: true)]),
            new([], isEmptyAggregateField: true),
            new([new(ShellValue.FromText("?"), isGlobQuoted: false)])
        ];
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var (value, mask) = ExpandedWord.JoinPatternWithSpaces(fields, memory);
            Assert.Equal<byte>([(byte)'q', (byte)' ', 0xff, (byte)'*', (byte)' ', (byte)' ', (byte)'?'],
                value.Bytes.ToArray());
            Assert.Equal<byte>([1, 1, 0, 0, 1, 1, 1], Assert.IsType<GlobMask>(mask).Memory.ToArray());
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void PatternJoinReadsLateActiveAggregateSegmentsDuringSizingAndCopying()
    {
        const int fields = 32;
        var quoted = new ObservedSegments(new(ShellValue.FromBytes(new byte[] { 0xff, (byte)'*' }), isGlobQuoted: true));
        var active = new ObservedSegments(new(ShellValue.FromText("?"), isGlobQuoted: false));
        var words = new ExpandedWord[fields + 2];
        Array.Fill(words, new ExpandedWord(quoted), 0, fields);
        words[fields] = new ExpandedWord([], isEmptyAggregateField: true);
        words[fields + 1] = new ExpandedWord(active);

        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var (value, mask) = ExpandedWord.JoinPatternWithSpaces(words, memory);
            Assert.Equal(2 * fields, quoted.Reads);
            Assert.Equal(2, active.Reads);

            byte[] expectedBytes = [.. Enumerable.Repeat(new byte[] { 0xff, (byte)'*', (byte)' ' }, fields)
                .SelectMany(field => field), (byte)' ', (byte)'?'];
            byte[] expectedMask = [.. Enumerable.Repeat(new byte[] { 0, 0, GlobMask.Active }, fields)
                .SelectMany(field => field), GlobMask.Active, GlobMask.Active];
            Assert.Equal(expectedBytes, value.Bytes.ToArray());
            Assert.Equal(expectedMask, Assert.IsType<GlobMask>(mask).Memory.ToArray());
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    private sealed class ObservedSegments(ExpandedSegment segment) : IReadOnlyList<ExpandedSegment>
    {
        public int Reads { get; private set; }
        public int Count => 1;
        public ExpandedSegment this[int index]
        {
            get
            {
                Assert.Equal(0, index);
                Reads++;
                return segment;
            }
        }

        public IEnumerator<ExpandedSegment> GetEnumerator() => Enumerable.Repeat(segment, 1).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void FullyQuotedPatternJoinRetainsSpacesAndEmptyFields()
    {
        ExpandedWord[] words = [
            new([new(ShellValue.FromText("?"), isGlobQuoted: true)]),
            new([], isEmptyAggregateField: true),
            new([new(ShellValue.FromText("\\*"), isGlobQuoted: true)])
        ];
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var (value, mask) = ExpandedWord.JoinPatternWithSpaces(words, memory);
            Assert.Equal(ShellValue.FromText("?  \\*"), value);
            Assert.Null(mask);
            Assert.True(ShellPattern.MatchesWords(words, "?  \\*"u8, memory, CancellationToken.None));
            Assert.False(ShellPattern.MatchesWords(words, "a  \\*"u8, memory, CancellationToken.None));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    public static IEnumerable<object[]> NamedBracketBoundaries()
    {
        (string Pattern, int[] Offsets)[] cases =
        [
            ("[[:digit:]]tail", [0, 11, 12, 13, 14]),
            ("[[:digit:][:alpha:]]z", [0, 20]),
            ("[[.a.]-[.c.]]x", [0, 13]),
            ("[[=a=]-[=c=]]x", [0, 13]),
            ("[[:unknown:]]", [0]),
            ("[[.ch.]]", [0]),
            ("[[.a]", [0, 1]),
            ("[[:digit:]", [0, 1])
        ];
        foreach (var (pattern, offsets) in cases)
        {
            yield return [pattern, offsets, false];
            yield return [pattern, offsets, true];
        }
    }

    [Theory]
    [MemberData(nameof(NamedBracketBoundaries))]
    public void NamedBracketAtomsHaveIndependentPhysicalBoundaries(string pattern, int[] expected, bool byteCharacters)
    {
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var mask = default(GlobMaskSpan);
            var bytes = Encoding.UTF8.GetBytes(pattern);
            Assert.Equal(expected, TextGlobMatcher.PrepareUtf8Atoms(bytes, in mask, byteCharacters, memory, CancellationToken.None).ToArray());
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void NamedAtomsKeepCharacterAlignedSearchPrefixAndBothSuffixDirections()
    {
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var mask = default(GlobMaskSpan);
            var pattern = ShellPattern.FromUnescaped(ShellValue.FromText("[[:digit:]]*"), new GlobMask(ReadOnlyMemory<byte>.Empty), memory, CancellationToken.None);
            Assert.True(pattern.TryMatchPreparedPrefix("55é"u8, true, CancellationToken.None, out var length));
            Assert.Equal(1, length);
            Assert.True(pattern.TryMatchPreparedPrefix("55é"u8, false, CancellationToken.None, out length));
            Assert.Equal(4, length);
            Assert.Equal(GlobMatchResult.Match,
                TextGlobMatcher.FindUtf8("[[:digit:]]*"u8, in mask, "é5x5z"u8, byteCharacters: false, ignoreAsciiCase: false, memory.Workspace,
                    CancellationToken.None, out var start, out length));
            Assert.Equal(2, start);
            Assert.Equal(4, length);
            Assert.True(pattern.TryMatchPreparedSuffix("é5x5z"u8, false, CancellationToken.None, out start));
            Assert.Equal(2, start);
            var retained = governor.ReservedBytes;
            Assert.True(pattern.TryMatchPreparedSuffix("é5x5z"u8, true, CancellationToken.None, out start));
            Assert.Equal(4, start);
            Assert.Equal(retained, governor.ReservedBytes);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("61C3A9F09F9982", false)]
    [InlineData("61FFC3A961", true)]
    public void TerminalWildcardKeepsPrefixLengthsAndTheLeftmostSearchOrigin(string hex, bool byteCharacters)
    {
        var text = Convert.FromHexString(hex);
        var mask = default(GlobMaskSpan);
        Assert.Equal(GlobMatchResult.Match, TextGlobMatcher.MatchUtf8Prefix("a*"u8, in mask, text,
            shortest: true, byteCharacters, ignoreAsciiCase: false, memory: null, CancellationToken.None, out var length));
        Assert.Equal(1, length);
        Assert.Equal(GlobMatchResult.Match, TextGlobMatcher.MatchUtf8Prefix("a*"u8, in mask, text,
            shortest: false, byteCharacters, ignoreAsciiCase: false, memory: null, CancellationToken.None, out length));
        Assert.Equal(text.Length, length);

        byte[] prefixed = [(byte)'z', .. text];
        Assert.Equal(GlobMatchResult.Match, TextGlobMatcher.FindUtf8("a*"u8, in mask, prefixed, byteCharacters,
            ignoreAsciiCase: false, memory: null, CancellationToken.None, out var start, out length));
        Assert.Equal(1, start);
        Assert.Equal(text.Length, length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForwardStarRetriesKeepTheFirstStartAndExtendToTheLastLiteral(bool malformed)
    {
        var gap = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("é", 4096)));
        if (malformed)
            gap[0] = 0xff;
        byte[] text = [.. gap, (byte)'a', .. gap, (byte)'*', .. gap, (byte)'*', .. gap];
        var mask = new GlobMaskSpan([GlobMask.Active, GlobMask.Active, 0]);

        Assert.Equal(GlobMatchResult.Match, TextGlobMatcher.FindUtf8("a**"u8, in mask, text,
            byteCharacters: malformed, ignoreAsciiCase: false, memory: null, CancellationToken.None,
            out var start, out var length));
        Assert.Equal(gap.Length, start);
        Assert.Equal(2 * gap.Length + 3, length);

        var active = default(GlobMaskSpan);
        Assert.Equal(GlobMatchResult.NoMatch, TextGlobMatcher.FindUtf8("a*b"u8, in active, text,
            byteCharacters: malformed, ignoreAsciiCase: false, memory: null, CancellationToken.None,
            out _, out _));
    }

    [Fact]
    public void TerminalWildcardUsesTheSelectedDirectionForSuffixes()
    {
        var mask = default(GlobMaskSpan);
        int[] atoms = [0, 1];
        Assert.Equal(GlobMatchResult.Match, TextGlobMatcher.MatchUtf8Suffix("*é"u8, in mask, atoms,
            "aé🙂é"u8, shortest: false, byteCharacters: false, ignoreAsciiCase: false, memory: null, CancellationToken.None, out var length));
        Assert.Equal("aé🙂é"u8.Length, length);
        Assert.Equal(GlobMatchResult.Match, TextGlobMatcher.MatchUtf8Suffix("*é"u8, in mask, atoms,
            "aé🙂é"u8, shortest: true, byteCharacters: false, ignoreAsciiCase: false, memory: null, CancellationToken.None, out length));
        Assert.Equal(2, length);
    }

    [Fact]
    public void EmptySearchAndQuotedTerminalStarKeepTheirOwnMatchingRules()
    {
        var mask = default(GlobMaskSpan);
        Assert.Equal(GlobMatchResult.Match, TextGlobMatcher.FindUtf8(ReadOnlySpan<byte>.Empty, in mask, "é🙂"u8,
            byteCharacters: false, ignoreAsciiCase: false, memory: null, CancellationToken.None, out var start, out var length));
        Assert.Equal(0, start);
        Assert.Equal(0, length);

        var quoted = new GlobMaskSpan([GlobMask.Active, 0]);
        Assert.False(TextGlobMatcher.IsMatch("a*", in quoted, "aé"));
        Assert.True(TextGlobMatcher.IsMatch("a*", in quoted, "a*"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TraversalsKeepQuotedAndIncompleteSyntaxLiteral(bool malformed)
    {
        byte[] atom = malformed ? [0xff] : "🙂"u8.ToArray();
        byte[] final = malformed ? [0xfe] : "é"u8.ToArray();
        byte[] bytes = [(byte)'A', .. atom, .. "[*?"u8];
        byte[] activity = new byte[bytes.Length];
        activity.AsSpan().Fill(GlobMask.Active);
        activity[^2] = 0;
        byte[] text = [(byte)'a', .. atom, .. "[*"u8, .. final];
        byte[] prefixed = [(byte)'x', .. text];
        var governor = new MemoryGovernor(4096);
        var memory = new EvaluationMemory(governor);
        try
        {
            var mask = new GlobMaskSpan(activity);
            Assert.Equal(GlobMatchResult.Match, TextGlobMatcher.MatchUtf8(bytes, in mask, text,
                requireEnd: true, malformed, ignoreAsciiCase: true, memory.Workspace, CancellationToken.None, out var length));
            Assert.Equal(text.Length, length);

            var pattern = ShellPattern.FromUnescaped(ShellValue.FromBytes(bytes), new GlobMask(activity),
                memory, CancellationToken.None, ignoreAsciiCase: true);
            Assert.True(pattern.TryFindInPreparedSubject(prefixed, malformed, CancellationToken.None, out var start, out length));
            Assert.Equal(1, start);
            Assert.Equal(text.Length, length);
            Assert.True(pattern.TryMatchPreparedSuffix(prefixed, shortest: true, malformed, CancellationToken.None, out start));
            Assert.Equal(1, start);

            text[atom.Length + 2] = (byte)'x';
            Assert.False(pattern.TryMatchPreparedPrefix(text, shortest: false, malformed, CancellationToken.None, out _));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void SearchAndSuffixTraversalMatchExhaustiveCandidateSelection()
    {
        var texts = Words(["a", "b"], 5).ToArray();
        var patterns = Words(["a", "b", "?", "*", "[ab]", "[!a]"], 3)
            .Concat(["[", "[]", "[]]", "[]a]", "[a-b]", "[^b]", "*[a-b]*a"]);
        var memory = new EvaluationMemory(new MemoryGovernor(1024 * 1024));
        try
        {
            foreach (var pattern in patterns)
            {
                var encoded = Encoding.UTF8.GetBytes(pattern);
                var mask = default(GlobMaskSpan);
                var atoms = TextGlobMatcher.PrepareUtf8Atoms(encoded, in mask, byteCharacters: true, memory, CancellationToken.None);
                foreach (var text in texts)
                {
                    var bytes = Encoding.UTF8.GetBytes(text);
                    var expectedStart = -1;
                    var expectedLength = -1;
                    var longestSuffixStart = -1;
                    var shortestSuffixStart = -1;
                    for (var start = 0; start <= bytes.Length; start++)
                    {
                        for (var end = bytes.Length; end >= start; end--)
                        {
                            if (TextGlobMatcher.MatchUtf8(encoded, in mask, bytes.AsSpan(start, end - start),
                                    requireEnd: true, byteCharacters: true, ignoreAsciiCase: false, memory.Workspace,
                                    CancellationToken.None, out _) != GlobMatchResult.Match)
                                continue;
                            if (expectedStart < 0)
                            {
                                expectedStart = start;
                                expectedLength = end - start;
                            }
                            if (end == bytes.Length)
                            {
                                if (longestSuffixStart < 0) longestSuffixStart = start;
                                shortestSuffixStart = start;
                            }
                        }
                    }
                    var found = TextGlobMatcher.FindUtf8(encoded, in mask, bytes, byteCharacters: true,
                        ignoreAsciiCase: false, memory.Workspace, CancellationToken.None, out var actualStart, out var actualLength);
                    Assert.True((expectedStart >= 0) == (found == GlobMatchResult.Match), $"search {pattern} / {text}");
                    if (expectedStart >= 0)
                    {
                        Assert.Equal(expectedStart, actualStart);
                        Assert.Equal(expectedLength, actualLength);
                    }
                    foreach (var shortest in new[] { false, true })
                    {
                        var expected = shortest ? shortestSuffixStart : longestSuffixStart;
                        var matched = TextGlobMatcher.MatchUtf8Suffix(encoded, in mask, atoms.Span, bytes,
                            shortest, byteCharacters: true, ignoreAsciiCase: false, memory.Workspace, CancellationToken.None, out var suffixLength);
                        Assert.True((expected >= 0) == (matched == GlobMatchResult.Match), $"suffix {shortest} {pattern} / {text}");
                        if (expected >= 0) Assert.Equal(expected, bytes.Length - suffixLength);
                    }
                }
            }
        }
        finally { memory.Finish(retainVariables: false); }

        static IEnumerable<string> Words(string[] atoms, int maximum)
        {
            var layer = new[] { "" };
            yield return "";
            for (var depth = 0; depth < maximum; depth++)
            {
                layer = layer.SelectMany(prefix => atoms.Select(atom => prefix + atom)).ToArray();
                foreach (var value in layer) yield return value;
            }
        }
    }

    [Theory]
    [InlineData("5")]
    [InlineData("j")]
    [InlineData("x")]
    [InlineData("k")]
    [InlineData("Ω")]
    [InlineData("ê")]
    [InlineData("😃")]
    public void RetriedBracketRetainsMembershipAndBoundsAcrossTraversals(string member)
    {
        const string bracket = "[[:digit:][=j=][.x.]a-gd-kΑ-ΩΒ-Δé-ê😀-😅]";
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        var mask = new GlobMask(ReadOnlyMemory<byte>.Empty);
        var before = new string('!', 12) + "☀";
        var forward = Encoding.UTF8.GetBytes(before + member);
        var reverse = Encoding.UTF8.GetBytes(member + before);
        try
        {
            var headValue = ShellValue.FromText("*" + bracket);
            ExpandedWord[] words = [new([new(headValue, isGlobQuoted: false)])];
            Assert.True(ShellPattern.MatchesWords(words, forward, memory, CancellationToken.None));
            Assert.False(ShellPattern.MatchesWords(words, Encoding.UTF8.GetBytes(before), memory, CancellationToken.None));
            var head = ShellPattern.FromUnescaped(headValue, mask, memory, CancellationToken.None);
            Assert.True(head.TryMatchPreparedPrefix(forward, shortest: true, CancellationToken.None, out var length));
            Assert.Equal(forward.Length, length);

            var tail = Prepare(bracket + "*");
            Assert.True(tail.TryMatchPreparedSuffix(reverse, shortest: true, CancellationToken.None, out var start));
            Assert.Equal(0, start);

            var search = Prepare(bracket);
            var reservation = memory.Workspace.Bytes;
            Assert.True(search.TryFindInPreparedSubject(forward, byteCharacters: false, CancellationToken.None, out start, out length));
            Assert.Equal(Encoding.UTF8.GetByteCount(before), start);
            Assert.Equal(Encoding.UTF8.GetByteCount(member), length);
            Assert.Equal(reservation, memory.Workspace.Bytes);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);

        ShellPattern Prepare(string pattern) =>
            ShellPattern.FromUnescaped(ShellValue.FromText(pattern), mask, memory, CancellationToken.None);
    }

    [Fact]
    public void RepeatedSearchKeepsItsBracketUntilTheCharacterProfileChanges()
    {
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var value = ShellValue.FromText("[é" + new string('a', 32) + "]");
            var mask = new GlobMask(ReadOnlyMemory<byte>.Empty);
            var pattern = ShellPattern.FromUnescaped(value, mask, memory, CancellationToken.None);
            var initial = memory.Workspace.Bytes;
            using (var search = pattern.CreateSearch(memory.Workspace))
            {
                Assert.True(search.TryFindInPreparedSubject("a"u8, false, CancellationToken.None, out _, out _));
                Assert.Equal(initial, memory.Workspace.Bytes);

                Assert.True(search.TryFindInPreparedSubject("é"u8, false, CancellationToken.None, out var start, out var length));
                Assert.Equal(0, start);
                Assert.Equal(2, length);
                var scalar = memory.Workspace.Bytes;
                Assert.True(scalar > initial);
                Assert.True(search.TryFindInPreparedSubject("é"u8, false, CancellationToken.None, out _, out _));
                Assert.Equal(scalar, memory.Workspace.Bytes);

                Assert.True(search.TryFindInPreparedSubject([0xC3], true, CancellationToken.None, out start, out length));
                Assert.Equal(0, start);
                Assert.Equal(1, length);
                Assert.Equal(initial, memory.Workspace.Bytes);
                Assert.True(search.TryFindInPreparedSubject([0xA9], true, CancellationToken.None, out _, out _));
                Assert.True(memory.Workspace.Bytes > initial);
            }
            Assert.Equal(initial, memory.Workspace.Bytes);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void RetriedBracketsKeepIndependentQuotedAndNegatedMembership()
    {
        var pattern = "*[a-cxyzxyzxyzxyzxyz][![:digit:]xyzxyzxyzxyz]z"u8;
        var activity = new byte[pattern.Length];
        activity.AsSpan().Fill(GlobMask.Active);
        activity[pattern.IndexOf((byte)'-')] = 0;
        var mask = new GlobMask(activity).AsSpan();
        Assert.Equal(GlobMatchResult.Match,
            TextGlobMatcher.MatchUtf8(pattern, in mask, "aaaaaaaaaaaa-agz"u8, true, CancellationToken.None, out _));
        Assert.Equal(GlobMatchResult.NoMatch,
            TextGlobMatcher.MatchUtf8(pattern, in mask, "aaaaaaaaaaaabgz"u8, true, CancellationToken.None, out _));
        Assert.Equal(GlobMatchResult.NoMatch,
            TextGlobMatcher.MatchUtf8(pattern, in mask, "aaaaaaaaaaaa-5z"u8, true, CancellationToken.None, out _));
    }

    [Fact]
    public void RetriedBracketMatchesRawBytesInMalformedValues()
    {
        var pattern = ("*[abcdefghijklmno"u8.ToArray()).Concat(new byte[] { 0xff, (byte)']' }).ToArray();
        var text = ("!!!!!!!!!!!!"u8.ToArray()).Append((byte)0xff).ToArray();
        var mask = default(GlobMaskSpan);
        Assert.Equal(GlobMatchResult.Match,
            TextGlobMatcher.MatchUtf8(pattern, in mask, text, true, CancellationToken.None, out var length));
        Assert.Equal(text.Length, length);
    }

    [Fact]
    public void SingleComparisonBorrowsAnUnescapedLiteralPattern()
    {
        byte[] bytes = [0xff, (byte)'x'];
        ExpandedWord[] words = [new([new(ShellValue.FromBytes(bytes), isGlobQuoted: false)])];
        var governor = new MemoryGovernor(0);
        var memory = new EvaluationMemory(governor);
        try
        {
            Assert.True(ShellPattern.MatchesWords(words, bytes, memory, CancellationToken.None));
            Assert.False(ShellPattern.MatchesWords(words, [0xfe, (byte)'x'], memory, CancellationToken.None));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullyQuotedPatternsMatchBytesWithoutAdmittingAMask(bool prepareMatcher)
    {
        var bytes = new byte[16 * 1024];
        bytes.AsSpan().Fill(0xff);
        bytes[0] = (byte)'?';
        bytes[^1] = (byte)'\\';
        var different = (byte[])bytes.Clone();
        different[0] = (byte)'a';
        ExpandedWord[] words = [new([new(ShellValue.FromBytes(bytes), isGlobQuoted: true)])];
        var governor = new MemoryGovernor(prepareMatcher ? 256 : 0);
        var memory = new EvaluationMemory(governor);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            if (prepareMatcher)
            {
                var pattern = ShellPattern.FromWords(words, memory, CancellationToken.None);
                Assert.NotNull(pattern);
                Assert.True(pattern.TryMatchPreparedPrefix(bytes, shortest: true, CancellationToken.None, out var length));
                Assert.Equal(bytes.Length, length);
                Assert.False(pattern.TryMatchPreparedSuffix(different, shortest: false, CancellationToken.None, out _));
                Assert.Throws<OperationCanceledException>(() =>
                    ShellPattern.FromWords(words, memory, cancelled.Token));
            }
            else
            {
                Assert.True(ShellPattern.MatchesWords(words, bytes, memory, CancellationToken.None));
                Assert.False(ShellPattern.MatchesWords(words, different, memory, CancellationToken.None));
                Assert.Throws<OperationCanceledException>(() =>
                    ShellPattern.MatchesWords(words, bytes, memory, cancelled.Token));
            }
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(prepareMatcher ? 256L : 0L, governor.PeakBytes);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SubjectEncodingIsClassifiedByTheFirstActiveUtf8Pattern(bool malformedSubject)
    {
        byte[] subject = malformedSubject ? [0xc3, 0xa9, 0xff] : [0xc3, 0xa9];
        var governor = new MemoryGovernor(16 * 1024);
        var memory = new EvaluationMemory(governor);
        bool? subjectHasMalformedUtf8 = null;
        try
        {
            Assert.False(Match(ShellValue.FromText("?"), quoted: true));
            Assert.Null(subjectHasMalformedUtf8);
            Assert.False(Match(ShellValue.FromBytes(new byte[] { 0xff, (byte)'?' }), quoted: false));
            Assert.Null(subjectHasMalformedUtf8);
            Assert.Equal(!malformedSubject, Match(ShellValue.FromText("?"), quoted: false));
            Assert.Equal(malformedSubject, subjectHasMalformedUtf8);
            Assert.Equal(malformedSubject, Match(ShellValue.FromText("???"), quoted: false));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);

        bool Match(ShellValue pattern, bool quoted) =>
            ShellPattern.MatchesWords([new ExpandedWord([new(pattern, isGlobQuoted: quoted)])],
                subject, memory, CancellationToken.None, ignoreAsciiCase: false, ref subjectHasMalformedUtf8);
    }

    [Fact]
    public async Task CaseRetestKeepsItsOriginalSubjectEncodingAcrossVariableWrites()
    {
        var result = await EvaluationTestHelper.RunAsync(
            "value=$'\\303\\251'; case \"$value\" in '?'|$'\\377'?) printf wrong;; "
            + "?) printf scalar; value=$'\\303\\251\\377' ;;& "
            + "??) printf wrong;; ?) printf ':retest';; esac\n"
            + "case \"$value\" in ??) printf wrong;; ???) printf ':bytes';; esac");

        Assert.Equal("scalar:retest:bytes", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MalformedBytesSelectByteTraversalForActiveGlob(bool activeWildcard)
    {
        var governor = new MemoryGovernor(16 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            byte[] spelling = [0xff, (byte)'?'];
            byte[] activity = [0, activeWildcard ? GlobMask.Active : (byte)0];
            byte[] subject = [0xff, (byte)'?', (byte)'x', 0xff, (byte)'?'];
            var pattern = ShellPattern.FromUnescaped(ShellValue.FromBytes(spelling), new GlobMask(activity),
                memory, CancellationToken.None);

            Assert.Equal(activeWildcard, pattern.RequiresByteCharacters);
            Assert.Equal(activeWildcard, pattern.UsesByteCharacters(subject));
            Assert.True(pattern.TryMatchPreparedPrefix(subject, shortest: true, CancellationToken.None, out var length));
            Assert.Equal(2, length);
            Assert.True(pattern.TryMatchPreparedSuffix(subject, shortest: false, CancellationToken.None, out var start));
            Assert.Equal(3, start);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetriedBracketScratchRefundsOnRefusalOrCancellation(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var governor = new MemoryGovernor(cancel ? 128 * 1024 : 8 * 1024);
        var admission = new CountingMemoryBudget(governor);
        var memory = new EvaluationMemory(admission);
        try
        {
            var pattern = ShellValue.FromText("*[" + new string('a', 4096) + "z]");
            ExpandedWord[] words = [new([new(pattern, isGlobQuoted: false)])];
            var baseline = memory.Workspace.Bytes;
            Assert.True(ShellPattern.MatchesWords(words, "z"u8, memory, CancellationToken.None));
            Assert.Equal(baseline, memory.Workspace.Bytes);
            if (cancel)
            {
                admission.ReservationUpdated += cancellation.Cancel;
                var failure = Assert.ThrowsAny<OperationCanceledException>(() =>
                    ShellPattern.MatchesWords(words, "!!!z"u8, memory, cancellation.Token));
                Assert.Equal(cancellation.Token, failure.CancellationToken);
            }
            else
                Assert.Throws<MemoryBudgetExceededException>(() =>
                    ShellPattern.MatchesWords(words, "!!!z"u8, memory, cancellation.Token));
            Assert.Equal(baseline, memory.Workspace.Bytes);
            Assert.True(ShellPattern.MatchesWords(words, "z"u8, memory, CancellationToken.None));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("*b")]
    [InlineData("b*")]
    [InlineData("zz")]
    public async Task LargeNoMatchRemovalAndReplacementPreserveTheValue(string pattern)
    {
        var governor = new MemoryGovernor(4 * 1024 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        var script = "x='" + new string('a', 65_536) + "'; pattern='" + pattern + "'; "
            + "head=${x#$pattern}; tail=${x%$pattern}; long=${x%%$pattern}; first=${x/$pattern/X}; all=${x//$pattern/X}; "
            + "printf '%s:%s:%s:%s:%s' \"${#head}\" \"${#tail}\" \"${#long}\" \"${#first}\" \"${#all}\"";
        var result = await host.RunAsync(script, CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("65536:65536:65536:65536:65536", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void SuffixAtomPreparationIsAdmittedAndReusedWithoutReversingTheInput()
    {
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        var bytes = Encoding.UTF8.GetBytes(new string('a', 262_144) + "b");
        try
        {
            var pattern = ShellPattern.FromUnescaped(ShellValue.FromText("[a]*b"), new GlobMask(ReadOnlyMemory<byte>.Empty), memory, CancellationToken.None);
            var before = memory.Workspace.Bytes;
            Assert.True(pattern.TryMatchPreparedSuffix(bytes, shortest: false, CancellationToken.None, out var start));
            Assert.Equal(0, start);
            Assert.True(memory.Workspace.Bytes > before);
            var reserved = governor.ReservedBytes;
            Assert.True(pattern.TryMatchPreparedSuffix(bytes, shortest: true, CancellationToken.None, out start));
            Assert.Equal(bytes.Length - 2, start);
            Assert.Equal(reserved, governor.ReservedBytes);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("b", false)]
    [InlineData("[b]", false)]
    [InlineData("b", true)]
    public void SuffixWithOneByteAtomsFitsWithoutAnOffsetTable(string ending, bool malformedUtf8)
    {
        var governor = new MemoryGovernor(8 * 1024);
        var memory = new EvaluationMemory(governor);
        var bytes = Encoding.UTF8.GetBytes("*" + new string('a', 4096) + ending);
        if (malformedUtf8)
            bytes[1] = 0xff;
        var activity = new byte[bytes.Length];
        activity.AsSpan().Fill(GlobMask.Active);
        if (ending[0] == '[')
            activity[bytes.Length - ending.Length] = 0;

        try
        {
            var pattern = ShellPattern.FromUnescaped(ShellValue.FromBytes(bytes), new GlobMask(activity), memory, CancellationToken.None);
            var before = memory.Workspace.Bytes;
            Assert.True(pattern.TryMatchPreparedSuffix(bytes.AsSpan(1), shortest: true, CancellationToken.None, out var start));
            Assert.Equal(0, start);
            Assert.Equal(before, memory.Workspace.Bytes);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SuffixBracketNearTheStartOfAWidePatternKeepsBothMatchBounds(bool byteCharacters)
    {
        var governor = new MemoryGovernor(128 * 1024);
        var memory = new EvaluationMemory(governor);
        var suffix = new string('t', 4096) + "é";
        var value = ShellValue.FromText("*[[:digit:]]" + suffix);
        var pattern = ShellPattern.FromUnescaped(value, GlobMask.AllActive, memory, CancellationToken.None);
        var matching = Encoding.UTF8.GetBytes("prefix5" + suffix);
        var nonmatching = Encoding.UTF8.GetBytes("prefixx" + suffix);

        Assert.True(pattern.TryMatchPreparedSuffix(matching, shortest: true, byteCharacters, CancellationToken.None, out var start));
        Assert.Equal("prefix".Length, start);
        var retained = governor.ReservedBytes;
        Assert.True(pattern.TryMatchPreparedSuffix(matching, shortest: false, byteCharacters, CancellationToken.None, out start));
        Assert.Equal(0, start);
        Assert.False(pattern.TryMatchPreparedSuffix(nonmatching, shortest: true, byteCharacters, CancellationToken.None, out start));
        Assert.Equal(-1, start);
        Assert.Equal(retained, governor.ReservedBytes);

        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefusalOrCancellationBeforeAtomAllocationRefundsTheOwner(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var governor = new MemoryGovernor(cancel ? 128 * 1024 : 8 * 1024);
        var admission = new CountingMemoryBudget(governor);
        var memory = new EvaluationMemory(admission);
        try
        {
            var pattern = ShellPattern.FromUnescaped(ShellValue.FromText("*[ab]" + new string('a', 4096) + "b"),
                new GlobMask(ReadOnlyMemory<byte>.Empty), memory, cancellation.Token);
            if (cancel)
            {
                admission.ReservationUpdated += cancellation.Cancel;
                var failure = Assert.ThrowsAny<OperationCanceledException>(() => pattern.TryMatchPreparedSuffix("ab"u8, false, cancellation.Token, out _));
                Assert.Equal(cancellation.Token, failure.CancellationToken);
            }
            else
                Assert.Throws<MemoryBudgetExceededException>(() => pattern.TryMatchPreparedSuffix("ab"u8, false, cancellation.Token, out _));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnclosedBracketsKeepExplicitAtomBoundariesInBothDirections(bool byteCharacters)
    {
        var governor = new MemoryGovernor(128 * 1024);
        var memory = new EvaluationMemory(governor);
        var bytes = Encoding.UTF8.GetBytes("é" + new string('[', 512));
        var mask = default(GlobMaskSpan);
        try
        {
            var expected = byteCharacters ? Enumerable.Range(0, bytes.Length)
                : Enumerable.Range(2, 512).Prepend(0);
            var atoms = TextGlobMatcher.PrepareUtf8Atoms(bytes, in mask, byteCharacters, memory, CancellationToken.None);
            Assert.Equal(expected, atoms.ToArray());
            Assert.Equal(GlobMatchResult.Match,
                TextGlobMatcher.MatchUtf8Suffix(bytes, in mask, atoms.Span, bytes,
                    shortest: false, byteCharacters, ignoreAsciiCase: false, memory.Workspace, CancellationToken.None, out var length));
            Assert.Equal(bytes.Length, length);
            Assert.Equal(GlobMatchResult.Match,
                TextGlobMatcher.FindUtf8(bytes, in mask, bytes, byteCharacters,
                    ignoreAsciiCase: false, memory.Workspace, CancellationToken.None, out var start, out length));
            Assert.Equal(0, start);
            Assert.Equal(bytes.Length, length);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }
}
