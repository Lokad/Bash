using System.Text;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Tests;

public sealed class ShellSourceScannerTests
{
    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, false, true)]
    public void AuthoredSpellingKeepsOnlyTheReturnedRangeBacking(bool quiet, bool document, bool splice, bool retainDocuments)
    {
        var source = ShellSource.FromText("aa\nbb\ncc\ndd\nee\n");
        var governor = new MemoryGovernor(4096);
        using var owner = governor.CreateScope();
        using var memory = new MemoryCapacity(owner, 0);
        memory.Grow(80);
        var context = new ShellScanContext { ScriptInput = source, TrackReaderSpelling = true, SyntaxMemory = memory };
        if (quiet)
            context.RecordQuietCaptureContinuation(0, source.Length);
        if (document)
            context.RecordEchoedCaptureDocument(source, 3, 7);
        if (splice)
            context.RecordHereDocumentSplice(source, 4);
        context.RecordHereDocumentEscapedEof(source);

        IReadOnlyList<Range>? documents = null;
        var spelling = retainDocuments ? context.TakeReaderSpelling(out documents) : context.TakeReaderSpelling();
        Range[] expected = (quiet, document, splice) switch
        {
            (true, true, true) => [0..3, 4..6, 7..15],
            (true, true, false) => [0..3, 7..15],
            (true, false, _) => [0..15],
            (false, _, true) => [4..6],
            _ => [],
        };
        Assert.Equal(expected, spelling.Omissions ?? []);
        Assert.True(spelling.EscapedEof);
        Assert.Equal(document && retainDocuments ? [3..7] : [], documents ?? []);
        var retainedBytes = 80 + BackingBytes(spelling.Omissions) + BackingBytes(documents);
        Assert.Equal(retainedBytes, memory.Bytes);
        memory.ReleaseUnusedCapacity();
        Assert.Equal(retainedBytes, governor.ReservedBytes);
        Assert.Equal(default, context.TakeReaderSpelling());

        static long BackingBytes(IReadOnlyList<Range>? ranges) => ranges == null ? 0
            : MemoryCapacity.ArrayBackingBytes<Range>(Assert.IsType<List<Range>>(ranges).Capacity);
    }

    [Fact]
    public void AuthoredSpellingRefusalRetiresUnpublishedRanges()
    {
        var source = ShellSource.FromText("aa\nbb\ncc\n");
        var governor = new MemoryGovernor(1024);
        using var owner = governor.CreateScope();
        using var memory = new MemoryCapacity(owner, 160);
        var context = new ShellScanContext { ScriptInput = source, TrackReaderSpelling = true, SyntaxMemory = memory };
        context.RecordQuietCaptureContinuation(0, source.Length);
        context.RecordEchoedCaptureDocument(source, 3, 6);
        memory.ReleaseUnusedCapacity();

        using (var held = governor.Reserve(governor.LimitBytes - governor.ReservedBytes))
            Assert.Throws<MemoryBudgetExceededException>(() => context.TakeReaderSpelling());

        Assert.Equal(160, memory.Bytes);
        Assert.Equal(default, context.TakeReaderSpelling());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompoundDiagnosticDrainRetiresTheIndexAndKeepsFirstOccurrenceOrder(bool refuseNext)
    {
        var governor = new MemoryGovernor(4096);
        using var first = new MemoryCapacity(governor, 80);
        using var following = new MemoryCapacity(governor, 80);
        var context = new ShellScanContext { SyntaxMemory = first };
        var item = new Word([]);
        CompoundItemReadDiagnostic Diagnostic(int line) => new(item, line, default, 0, SubstitutionSyntaxFailure.NestedSyntax);

        context.RecordCompoundItemDiagnostic(5, Diagnostic(11));
        var firstBytes = first.Bytes;
        context.RecordCompoundItemDiagnostic(5, Diagnostic(99));
        Assert.Equal(firstBytes, first.Bytes);
        context.RecordCompoundItemDiagnostic(10, Diagnostic(12));
        context.RecordCompoundItemDiagnostic(15, Diagnostic(13));
        context.RecordCompoundItemDiagnostic(20, Diagnostic(14));
        if (refuseNext)
        {
            var before = first.Bytes;
            // Admit the next index entry but leave no credit for growing the item list.
            first.Grow(48);
            first.ReleaseUnusedCapacity();
            first.Resize(before);
            using (var held = governor.Reserve(governor.LimitBytes - governor.ReservedBytes))
                Assert.Throws<MemoryBudgetExceededException>(() => context.RecordCompoundItemDiagnostic(25, Diagnostic(15)));
            Assert.Equal(before, first.Bytes);
        }

        var result = Assert.IsType<List<CompoundItemReadDiagnostic>>(context.TakeCompoundItemDiagnostics());
        Assert.Equal([11, 12, 13, 14], result.Select(diagnostic => diagnostic.EndLine));
        var retained = 80 + 32 + MemoryCapacity.ArrayBackingBytes<CompoundItemReadDiagnostic>(result.Capacity);
        Assert.Equal(retained, first.Bytes);
        Assert.Null(context.TakeCompoundItemDiagnostics());

        context.SyntaxMemory = following;
        context.RecordCompoundItemDiagnostic(5, Diagnostic(21));
        Assert.Equal(21, Assert.Single(context.TakeCompoundItemDiagnostics()!).EndLine);
        Assert.Equal(retained, first.Bytes);
        Assert.Equal(retained, following.Bytes);
    }

    [Theory]
    [InlineData("name", true)]
    [InlineData("name[element]", true)]
    [InlineData("name[]", true)]
    [InlineData("name[", false)]
    [InlineData("1name", false)]
    public void ReferenceShapeNeedsNoNameAdmission(string spelling, bool expected)
    {
        var budget = new MemoryGovernor(0);
        using var owner = budget.CreateScope();
        using var memory = new MemoryCapacity(owner, 0);

        Assert.Equal(expected, VariableReference.IsReferenceSpelling(ShellSource.FromText(spelling), memory));
        Assert.Equal(0, memory.Bytes);
        Assert.Equal(0, budget.PeakBytes);
    }

    [Theory]
    [InlineData("name", nameof(VariableReferenceKind.Name), "")]
    [InlineData("name[element]", nameof(VariableReferenceKind.Element), "element")]
    [InlineData("name[@]", nameof(VariableReferenceKind.At), "@")]
    [InlineData("name[*]", nameof(VariableReferenceKind.Star), "*")]
    public void BuiltinReferenceAdmitsItsMaterializedName(string spelling, string kind, string selector)
    {
        var budget = new MemoryGovernor(16);
        using var owner = budget.CreateScope();
        using var memory = new MemoryCapacity(owner, 0);

        Assert.True(VariableReference.TryParseBuiltinOperand(ShellSource.FromText(spelling), memory, null, out var reference));
        Assert.Equal("name", reference.Name.ToValue().ToUtf8String());
        Assert.Equal(kind, reference.Kind.ToString());
        Assert.Equal(selector, reference.Subscript.ToUtf8String());
        Assert.Equal(16, memory.Bytes);
    }

    [Theory]
    [InlineData("name[]")]
    [InlineData("name[")]
    [InlineData("name[element]tail")]
    [InlineData("1name[value]")]
    public void BuiltinReferenceRejectsMalformedOrEmptySelectorsBeforeNameAdmission(string spelling)
    {
        var budget = new MemoryGovernor(0);
        using var owner = budget.CreateScope();
        using var memory = new MemoryCapacity(owner, 0);

        Assert.False(VariableReference.TryParseBuiltinOperand(ShellSource.FromText(spelling), memory, null, out var reference));
        Assert.Equal(default(VariableReference), reference);
        Assert.Equal(0, memory.Bytes);
        Assert.Equal(0, budget.PeakBytes);
    }

    [Theory]
    [InlineData("subscript", false)]
    [InlineData("subscript", true)]
    [InlineData("reference", false)]
    [InlineData("reference", true)]
    [InlineData("assignment", false)]
    [InlineData("assignment", true)]
    public void SelectorClassificationAdmitsNestedPreparationWithoutExpandingIt(string role, bool legacy)
    {
        var governor = new MemoryGovernor(64);
        using var owner = governor.CreateScope();
        using var capacity = new MemoryCapacity(owner, 0);
        AssertFits("0");
        var literal = new string('0', 128);
        if (legacy)
            AssertFits("`printf " + literal + "`");

        var nested = Source(legacy ? "`printf " + literal + "\\\n0`" : "$(printf 0)");
        Assert.True(Scan(nested, null)); // Standalone caller preparation does not install a budget.
        Assert.Throws<MemoryBudgetExceededException>(() => Scan(nested, capacity));
        capacity.Dispose();
        Assert.Equal(0, governor.ReservedBytes); // Before disposing the supplied scope.

        void AssertFits(string selector)
        {
            Assert.True(Scan(Source(selector), capacity));
            capacity.Resize(0);
            capacity.ReleaseUnusedCapacity();
            Assert.Equal(0, governor.ReservedBytes);
        }

        ShellSource Source(string selector) => ShellSource.FromText(role switch
        {
            "subscript" => "[" + selector + "]",
            "reference" => "name[" + selector + "]",
            "assignment" => "name[" + selector + "]=value",
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        });

        bool Scan(ShellSource source, MemoryCapacity? memory) => role switch
        {
            "subscript" => ArraySubscriptScanner.TryScan(new ShellScanContext { SyntaxMemory = memory }, source, 0, out _),
            "reference" => VariableReference.TryParseSource(source, memory, out _),
            "assignment" => AssignmentWord.TrySplitOperand(source, memory, out _, out _, out _),
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
    }

    [Fact]
    public void CommandLookaheadSurvivesSourceSlicesWithoutCrossingTheirEnd()
    {
        var source = ShellSource.FromText("prefix$(printf value)suffix");
        const int Start = 6;
        var context = new ShellScanContext();
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsedForLaterReuse(
            context, source, Start, doubleQuoted: false, out var end, out var captured, out _));
        Assert.NotNull(captured);

        Assert.Equal(ShellScanStatus.Incomplete, CommandSubstitutionScanner.ScanParsed(
            context, source.Slice(Start, end - Start), 0, doubleQuoted: false, out _, out var clipped, out _));
        Assert.Null(clipped);

        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsed(
            context, source.Slice(Start, end - Start + 1), 0, doubleQuoted: false, out var slicedEnd, out var reused, out _));
        Assert.Equal(end - Start, slicedEnd);
        Assert.Same(captured, reused);
    }

    [Fact]
    public void ContinuedTokensRetainPhysicalSourceRanges()
    {
        const string Source = "\\\n true &\\\n& cat >\\\n> out";
        var tokenizer = new Tokenizer(ShellSource.FromText(Source));

        Assert.Equal("true", Source[tokenizer.NextToken().Source]);
        var separator = tokenizer.PeekToken();
        Assert.Equal("&\\\n&", Source[separator.Source]);
        Assert.Equal(separator.Source, tokenizer.NextToken().Source);
        Assert.Equal("cat", Source[tokenizer.NextToken().Source]);
        Assert.Equal(">\\\n>", Source[tokenizer.NextToken().Source]);
        Assert.Equal("out", Source[tokenizer.NextToken().Source]);
    }

    [Theory]
    [InlineData(";\\\ntail", ";", true)]
    [InlineData(";;\\\ntail", ";;", true)]
    [InlineData(";\\\n;\\\n&\\\ntail", ";\\\n;\\\n&", false)]
    [InlineData(">\\\ntail", ">", true)]
    [InlineData("<\\\ntail", "<", true)]
    [InlineData("|\\\ntail", "|", true)]
    [InlineData("|&\\\ntail", "|&", false)]
    [InlineData("<<\\\ntail", "<<", true)]
    [InlineData("<\\\n<\\\n-\\\ntail", "<\\\n<\\\n-", false)]
    [InlineData("&>\\\ntail", "&>", true)]
    [InlineData("&\\\n>\\\n>\\\ntail", "&\\\n>\\\n>", false)]
    public void ContinuedOperatorsRetainLookaheadAndConsumedRange(string source, string spelling, bool looksPastEnd)
    {
        var tokenizer = new Tokenizer(ShellSource.FromText(source));

        var token = tokenizer.NextToken();
        Assert.Equal(spelling, source[token.Source]);
        Assert.Equal(looksPastEnd, token.LooksPastEnd);
        Assert.Equal("tail", source[tokenizer.NextToken().Source]);
    }

    [Theory]
    [InlineData("|", true)]
    [InlineData("|&", false)]
    [InlineData(";;", true)]
    [InlineData(";;&", false)]
    [InlineData("&>", true)]
    [InlineData("&>>", false)]
    public void OperatorLookaheadRecordsAnAttemptAtEndOfInput(string source, bool looksPastEnd)
    {
        var tokenizer = new Tokenizer(ShellSource.FromText(source));

        var token = tokenizer.NextToken();
        Assert.Equal(source, source[token.Source]);
        Assert.Equal(looksPastEnd, token.LooksPastEnd);
        Assert.Equal(TokenKind.EndOfInput, tokenizer.NextToken().Kind);
    }

    [Fact]
    public void ContinuedOperatorSkipsPreviouslyCollectedBodiesBetweenCharacters()
    {
        const string Text = "<\\\nbody\n<\\\n-tail";
        var source = ShellSource.FromText(Text);
        var context = new ShellScanContext { ScriptInput = source };
        var readAhead = context.BeginHereDocumentReadAhead();
        var bodyStart = readAhead.FindBodyStart(afterCloser: 0);
        const int BodyLength = 5;
        readAhead.Add(afterCloser: 0, bodyStart, bodyStart + BodyLength, lineFeeds: 1, memory: null);

        var token = Tokenizer.ReadShellOperator(source, context, 0);

        Assert.Equal(RedirectionKind.HereDocumentStripTabs, token.RedirectionKind);
        Assert.False(token.LooksPastEnd);
        Assert.Equal("tail", Text[token.Source.End.Value..]);
    }

    [Fact]
    public void BufferedBodySkipUsesViewOffsetsAndTheLatestEndExclusiveRanges()
    {
        var source = ShellSource.FromText("head\nOne\nmid\nTwo\nMore\ntail");
        var reader = new HereDocumentReadAhead(source);
        Assert.Equal(5, reader.SkipBodies(source, 5));

        Assert.Equal(5, reader.FindBodyStart(afterCloser: 0));
        reader.Add(afterCloser: 0, beginning: 5, end: 9, lineFeeds: 1, memory: null);
        Assert.Equal(4, reader.SkipBodies(source, 4));
        Assert.Equal(9, reader.SkipBodies(source, 5));
        Assert.Equal(9, reader.SkipBodies(source, 9));
        Assert.Equal(13, reader.SkipBodies(source, 13));

        Assert.Equal(13, reader.FindBodyStart(afterCloser: 9));
        reader.Add(afterCloser: 9, beginning: 13, end: 17, lineFeeds: 1, memory: null);
        var interiorView = source.Slice(10, 9);
        Assert.Equal(2, reader.SkipBodies(interiorView, 2));
        Assert.Equal(7, reader.SkipBodies(interiorView, 3));
        Assert.Equal(1, reader.SkipBodies(source.Slice(15, 1), 0));
        Assert.Equal(17, reader.SkipBodies(source, 17));

        Assert.Equal(17, reader.FindBodyStart(afterCloser: 9));
        reader.Add(afterCloser: 9, beginning: 17, end: 22, lineFeeds: 1, memory: null);
        Assert.Equal(9, reader.SkipBodies(interiorView, 7));
        Assert.Equal(22, reader.SkipBodies(source, 17));
        Assert.Equal(22, reader.SkipBodies(source, 22));
        Assert.Equal(23, reader.SkipBodies(source, 23));
    }

    [Fact]
    public void BufferedBodyProjectionClipsRangesAndPreservesVisibleBytes()
    {
        var source = ShellSource.FromBytes(new byte[] { 1, 2, 0xff, 0, 0x0d, 6, 7, 8 });
        var reader = new HereDocumentReadAhead(source);
        reader.Add(0, 0, 2, 0, memory: null);
        reader.Add(0, 5, 7, 0, memory: null);
        Assert.Equal(new byte[] { 0xff, 0, 0x0d }, reader.CopyWithoutBodies(source.Slice(1, 5), resultMemory: null).Bytes.ToArray());
        var visible = source.Slice(2, 3);
        Assert.Equal(visible.Bytes, reader.CopyWithoutBodies(visible, resultMemory: null).Bytes);
        Assert.True(reader.CopyWithoutBodies(source.Slice(5, 2), resultMemory: null).IsEmpty);
    }

    [Fact]
    public void BufferedBodyProjectionAdmitsFinalBackingBeforeCopying()
    {
        var left = new string('a', 515);
        var right = new string('b', 517);
        const string body = "buffered\n";
        var source = ShellSource.FromText(left + body + right);
        var visibleLength = left.Length + right.Length;
        var reader = new HereDocumentReadAhead(source);
        reader.Add(0, left.Length, left.Length + body.Length, 1, memory: null);
        var governor = new MemoryGovernor(visibleLength);
        using var owner = governor.CreateScope();
        using var capacity = new MemoryCapacity(owner, 0);
        using (governor.Reserve(1))
            Assert.Throws<MemoryBudgetExceededException>(() => reader.CopyWithoutBodies(source, capacity));
        Assert.Equal(0, capacity.Bytes);
        Assert.Equal(0, governor.ReservedBytes);

        var view = reader.CopyWithoutBodies(source, capacity);
        Assert.Equal(left + right, view.ToUtf8String());
        Assert.Equal(visibleLength, governor.ReservedBytes);
        capacity.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("'pre", "'\\\n", "tail'", false, "pretail")]
    [InlineData("$'pre", "'\\\n", "tail'", false, "pretail")]
    [InlineData("$'pre\\", "h\n", "'", false, "pre\\")]
    [InlineData("$'pre\\", "h", "'", false, "pre\\")]
    [InlineData("'pre\\", "h\n", "'", false, "pre\\")]
    [InlineData("$'pre\\'", "body\n", "tail'", false, "pre'tail")]
    [InlineData("$'pre", "'\\\n", "tail", false, null)]
    [InlineData("$'pre", "'\\\n", "tail", true, "pretail")]
    public void QuotedLiteralBoundariesSkipBodiesAndPreservePhysicalEscapes(
        string prefix, string body, string tail, bool allowUnterminated, string? expected)
    {
        const string next = "next";
        var literalEnd = prefix.Length + body.Length + tail.Length;
        var source = ShellSource.FromText(prefix + body + tail + next);
        var view = tail.EndsWith('\'') ? source : source[..literalEnd];
        var context = new ShellScanContext { ScriptInput = source };
        context.BeginHereDocumentReadAhead().Add(0, prefix.Length, prefix.Length + body.Length,
            body.EndsWith('\n') ? 1 : 0, memory: null);
        var cursor = new ShellSourceCursor(view, 0, context);

        var complete = cursor.TryReadQuotedLiteral(out var value, allowUnterminated);

        Assert.Equal(expected != null, complete);
        Assert.Equal(expected ?? "", value.ToUtf8String());
        Assert.Equal(literalEnd, cursor.Position);
        if (!cursor.IsAtEnd)
            Assert.Equal(next, view[cursor.Position..].ToUtf8String());
    }

    [Theory]
    [InlineData("$\\\n(printf x)", WordPartKind.CommandSubstitution, "printf x")]
    [InlineData("$\\\n{value:-x}", WordPartKind.Unquoted, "${value:-x}")]
    [InlineData("$\\\n[1+2]", WordPartKind.Unquoted, "$[1+2]")]
    [InlineData("$\\\n(\\\n(1+2))", WordPartKind.Unquoted, "$((1+2))")]
    public void ContinuedExpansionOpenersPreservePayloadAndPhysicalTokenRange(string spelling, WordPartKind kind, string payload)
    {
        var source = ShellSource.FromText(spelling + " tail");
        using var tokenizer = new Tokenizer(source);
        var token = tokenizer.NextTokenCore();

        Assert.Equal(0..spelling.Length, token.Source);
        Assert.True(token.TryGetWordToken(out var word));
        var part = Assert.Single(word.Word.Parts);
        Assert.Equal(kind, part.Kind);
        Assert.Equal(payload, part.GetUnexpandedValue().ToUtf8String());
        Assert.Equal("tail", source[tokenizer.NextTokenCore().Source].ToUtf8String());
    }

    [Fact]
    public void ReachedArithmeticWithContinuedOpenersStartsAtTheOuterPayload()
    {
        const string spelling = "$\\\n(\\\n(1 # comment\n+2))";
        var context = new ShellScanContext { ReadArithmeticExpansionComments = true };
        var source = ShellSource.FromText(spelling + "tail");
        var cursor = new ShellSourceCursor(source, 0, context);

        var result = Assert.IsType<ShellNestedExpansionScan.Complete>(cursor.SkipNestedExpansion(BracedParameterRecognition.All));

        Assert.Equal(ShellNestedExpansionKind.Arithmetic, result.Kind);
        Assert.Equal(spelling.Length, cursor.Position);
        Assert.Equal("tail", source[cursor.Position..].ToUtf8String());
    }

    [Theory]
    [InlineData("$\\\n((1+\\\n2)\\\n)tail")]
    [InlineData("$\\\n[1+\\\n2]tail")]
    public void ContinuedExpansionClosersRetainPhysicalOffsets(string source)
    {
        Assert.True(ArithmeticExpansionScanner.TryScan(ShellSource.FromText(source), 0, out var end, out var expression));
        Assert.Equal("1+2", expression.ToUtf8String());
        Assert.Equal("tail", source[(end + 1)..]);
    }

    [Theory]
    [InlineData("before$'\\n'after", "before'\n'after", 1, 1)]
    [InlineData("before\\\nafter", "beforeafter", 0, -1)]
    [InlineData("$((1\\\n+2))", "$((1+2))", 0, -1)]
    public void MatchedPairSpellingTracksLineChangesOnlyForReplay(string text, string expected, int lines, int adjustment)
    {
        var source = ShellSource.FromText(text);

        var spelling = ShellSourceCursor.ReadAdjacentCaptureSpelling(new ShellScanContext(), source, 0, source.Length,
            workspace: null, prepareReplay: false, out var noReplay, out var noAdjustments, out var noLines);
        Assert.Equal(expected, spelling.Source.ToUtf8String());
        Assert.True(noReplay.IsEmpty);
        Assert.Null(noAdjustments);
        Assert.Equal(0, noLines);

        var replaySpelling = ShellSourceCursor.ReadAdjacentCaptureSpelling(new ShellScanContext(), source, 0, source.Length,
            workspace: null, prepareReplay: true, out var replay, out var adjustments, out var renderedLines);
        Assert.Equal(spelling.Source.Bytes.ToArray(), replaySpelling.Source.Bytes.ToArray());
        Assert.Equal(expected + ")", replay.ToUtf8String());
        Assert.Equal(lines, renderedLines);
        Assert.Equal(adjustment, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<SourceLineAdjustment>>(adjustments)).Delta);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MatchedPairSpellingProjectsTheSelectedCaptureAtItsRenderedOffset(bool prepareReplay)
    {
        const string prefix = "head\\\n\"";
        const string capture = "$(printf value)";
        var source = ShellSource.FromText(prefix + capture + "\"tail");
        var context = new ShellScanContext();
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsedForLaterReuse(
            context, source, prefix.Length, doubleQuoted: true, out _, out var selected, out _));

        var projected = ShellSourceCursor.ReadAdjacentCaptureSpelling(context, source, 0, source.Length,
            workspace: null, prepareReplay, out _, out _, out _);

        Assert.Equal("head\"" + capture + "\"tail", projected.Source.ToUtf8String());
        var projectedCapture = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<SpellingCapture>>(projected.Captures));
        Assert.Equal(5, projectedCapture.Offset);
        Assert.Equal(capture.Length, projectedCapture.Length);
        Assert.Same(selected, projectedCapture.Syntax);
        Assert.True(context.TryTakeCommandSubstitution(source, prefix.Length, out var cached));
        Assert.Same(selected, cached.Substitution);
    }

    [Fact]
    public void NestedArithmeticCanCountRenderedLinesWithoutPreparingReplay()
    {
        var source = ShellSource.FromText("$((1$'\\n'+2))");
        MemoryCapacity? workspace = null;

        var spelling = ShellSourceCursor.ReadArithmeticSpelling(new ShellScanContext(), source, 0, source.Length,
            ref workspace, budget: null, containsCommandSubstitution: false, normalizeLegacyCaptures: false);
        var counted = ShellSourceCursor.ReadArithmeticSpelling(new ShellScanContext(), source, 0, source.Length,
            ref workspace, budget: null, containsCommandSubstitution: false, normalizeLegacyCaptures: false, trackRenderedLines: true);

        Assert.Equal("1'\n'+2", spelling.Operand.Source.ToUtf8String());
        Assert.Equal(spelling.Operand.Source.Bytes.ToArray(), counted.Operand.Source.Bytes.ToArray());
        Assert.Equal(0, spelling.Lines);
        Assert.Equal(1, counted.Lines);
    }

    [Theory]
    [InlineData("a\\\nb", "ab")]
    [InlineData("'a\\\nb'", "'a\\\nb'")]
    [InlineData("\"a\\\nb\"", "\"ab\"")]
    [InlineData("a\\\\\nb", "a\\\\\nb")]
    [InlineData("a\\\r\nb", "a\\\r\nb")]
    [InlineData("$(printf '%s' 'a\\\nb')", "$(printf '%s' 'a\\\nb')")]
    public void LogicalTextUsesSharedQuoteAndEscapeRules(string source, string expected)
    {
        Assert.Equal(expected, ShellSourceCursor.RemoveLineContinuations(ShellSource.FromText(source)).ToUtf8String());
    }

    [Fact]
    public void CarriageReturnBetweenBackslashAndLineFeedPreservesSourceBacking()
    {
        var source = ShellSource.FromText("a\\\r\nb");
        using var memory = new MemoryCapacity(new MemoryGovernor(0), 0);
        var context = new ShellScanContext { SyntaxMemory = memory, LegacyOrigin = LegacySubstitutionOrigin.Script };

        var fresh = ShellSourceCursor.RemoveLineContinuations(source, memory, context.LegacyOrigin);
        var reused = ShellSourceCursor.RemoveLineContinuations(context, source);
        Assert.True(source.Bytes.Equals(fresh.Bytes));
        Assert.True(source.Bytes.Equals(reused.Bytes));
    }

    [Fact]
    public void TokenSourceRangesSurviveLookaheadAndPushback()
    {
        const string Source = "  cat 'a;b' && ls /";
        var tokenizer = new Tokenizer(ShellSource.FromText(Source));
        var first = tokenizer.NextToken();
        var second = tokenizer.NextToken();
        var separator = tokenizer.PeekToken();
        var physicalPosition = tokenizer.Position;
        tokenizer.PushBack(second);
        tokenizer.PushBack(first);

        Assert.Equal("cat", Source[tokenizer.NextToken().Source]);
        Assert.Equal("'a;b'", Source[tokenizer.NextToken().Source]);
        Assert.Equal("&&", Source[tokenizer.NextToken().Source]);
        Assert.Equal(separator.Source.End.Value, physicalPosition);
        Assert.Equal(physicalPosition, tokenizer.Position);
        Assert.Equal("ls", Source[tokenizer.NextToken().Source]);
    }

    [Fact]
    public void ContinuedArrayOpenerKeepsTheFailedArithmeticTokenDiagnostic()
    {
        const string text = "value=\\\n\\\n(( 1";
        var source = ShellSource.FromText(text);
        using var tokenizer = new Tokenizer(source) { TrackUnexpectedTokens = true };
        var assignment = tokenizer.NextTokenCore();
        Assert.Equal(TokenKind.Word, assignment.Kind);

        Assert.False(tokenizer.HasArrayAssignmentOpener(assignment));

        var failure = Assert.IsType<ParserFailure>(tokenizer.Failure);
        Assert.Equal(ParserFailureKind.ArrayDelimiter, failure.Kind);
        var unexpected = Assert.IsType<UnexpectedSyntax>(failure.UnexpectedToken);
        Assert.Equal("(", unexpected.Token.ToUtf8String());
        Assert.True(source.TryGetViewOffset(unexpected.Token, out var offset));
        Assert.Equal(text.LastIndexOf('('), offset);
    }

    [Fact]
    public void TokenizerResumeClearsLookaheadPushbackAndFailure()
    {
        const string text = "first\nnext )";
        using var tokenizer = new Tokenizer(ShellSource.FromText(text)) { TrackCommandLocations = true };

        Assert.Equal("first", text[tokenizer.PeekTokenCore().Source]);
        Assert.Equal(5, tokenizer.Position);
        Assert.Equal(0, tokenizer.ConsumedPosition);
        tokenizer.PushBack(Token.None());
        Assert.Equal(TokenKind.None, tokenizer.NextTokenCore().Kind);
        tokenizer.PushBack(Token.CloseParen() with { Source = 11..12 });
        Assert.True(tokenizer.HasPendingClosingParenthesis);

        tokenizer.RecordError("Sample tokenizer failure.", tokenizer.Position);
        Assert.Equal(TokenKind.EndOfInput, tokenizer.PeekTokenCore().Kind);
        Assert.Equal(TokenKind.EndOfInput, tokenizer.NextTokenCore().Kind);
        Assert.Equal(0, tokenizer.ConsumedPosition);

        tokenizer.ResumeCommandUnits(6);
        Assert.Null(tokenizer.Error);
        Assert.False(tokenizer.HasPendingClosingParenthesis);
        Assert.Equal(6, tokenizer.ConsumedPosition);
        Assert.Equal("next", text[tokenizer.NextTokenCore().Source]);
        Assert.Equal(10, tokenizer.ConsumedPosition);
        Assert.Equal(TokenKind.CloseParen, tokenizer.PeekTokenCore().Kind);
        Assert.True(tokenizer.HasPendingClosingParenthesis);
        Assert.Equal(TokenKind.CloseParen, tokenizer.NextTokenCore().Kind);
        Assert.Equal(12, tokenizer.ConsumedPosition);
    }

    [Fact]
    public void BracedParameterScanner_SkipsNestedArithmeticAndCommandExpansions()
    {
        const string Source = "${value:-$((map[$(printf ']')]+1))}tail";

        Assert.True(BracedParameterScanner.TryScan(
            ShellSource.FromText(Source),
            0,
            out var endIndex,
            out var payload,
            out var containsCommandSubstitution));

        Assert.Equal("value:-$((map[$(printf ']')]+1))", payload.ToUtf8String());
        Assert.True(containsCommandSubstitution);
        Assert.Equal("tail", Source[(endIndex + 1)..]);
    }

    [Fact]
    public void CommandSubstitutionScanner_SkipsClosingParenthesisInsideNestedParameter()
    {
        const string Source = "$(printf '%s' \"${value:-)}\")tail";

        var status = CommandSubstitutionScanner.Scan(ShellSource.FromText(Source), 0, out var endIndex, out var payload);

        Assert.Equal(ShellScanStatus.Complete, status);
        Assert.Equal("printf '%s' \"${value:-)}\"", payload.ToUtf8String());
        Assert.Equal("tail", Source[(endIndex + 1)..]);
    }

    [Fact]
    public void ArraySubscriptScanner_SkipsClosingBracketInsideCommandSubstitution()
    {
        const string Source = "map[$(printf ']')] + 1";

        var openingBracketIndex = Source.IndexOf('[');
        Assert.True(ArraySubscriptScanner.TryScan(
            ShellSource.FromText(Source),
            openingBracketIndex,
            out var closingBracketIndex));

        Assert.Equal(Source.LastIndexOf(']'), closingBracketIndex);
        Assert.Equal("$(printf ']')", Source[(openingBracketIndex + 1)..closingBracketIndex]);
    }

    [Fact]
    public void ShellSourceCursor_DoubleQuotedBackslashDoesNotEscapeOrdinaryCharacter()
    {
        var cursor = new ShellSourceCursor(ShellSource.FromText("\"\\q\""), 0);

        Assert.True(cursor.TryConsumeQuoteOrEscape());
        Assert.True(cursor.IsDoubleQuoted);
        Assert.True(cursor.TryConsumeQuoteOrEscape());

        Assert.Equal((byte)'q', cursor.Current);
    }

    [Theory]
    [InlineData("${value:-$((1 + 2)}tail")]
    [InlineData("${value:-$(echo &&)}tail")]
    public void BracedParameterScanner_InvalidNestedExpansionCannotCloseOuterExpansion(string source)
    {
        var status = BracedParameterScanner.Scan(ShellSource.FromText(source), 0, out _, out _);

        Assert.NotEqual(BracedParameterScanStatus.Found, status);
    }

    [Fact]
    public void ArithmeticExpansionScanner_InvalidNestedParameterCannotCloseOuterExpansion()
    {
        const string Source = "$((1 + ${value:-2) + 3))tail";

        Assert.False(ArithmeticExpansionScanner.TryScan(ShellSource.FromText(Source), 0, out _, out _));
    }

    [Fact]
    public void ArraySubscriptScanner_InvalidNestedCommandCannotCloseOuterSubscript()
    {
        const string Source = "map[$(echo] + next]";

        Assert.False(ArraySubscriptScanner.TryScan(ShellSource.FromText(Source), Source.IndexOf('['), out _));
    }

    [Fact]
    public void CommandSubstitutionScanner_DoesNotAcceptFirstParenthesisFromMalformedBody()
    {
        const string Source = "$(echo &&)tail";

        Assert.Equal(ShellScanStatus.Invalid, CommandSubstitutionScanner.Scan(ShellSource.FromText(Source), 0, out _, out _));
    }

    [Theory]
    [InlineData("plain", (int)ShellScanStatus.NotFound)]
    [InlineData("$(printf ok)", (int)ShellScanStatus.Complete)]
    [InlineData("$(printf ok", (int)ShellScanStatus.Incomplete)]
    [InlineData("$(printf ')'", (int)ShellScanStatus.Incomplete)]
    [InlineData("$(printf ok &&)", (int)ShellScanStatus.Invalid)]
    [InlineData("$(printf ok |)", (int)ShellScanStatus.Invalid)]
    public void CommandSubstitutionScanner_ReportsStructuredStatus(
        string source,
        int expected)
    {
        Assert.Equal((ShellScanStatus)expected, CommandSubstitutionScanner.Scan(ShellSource.FromText(source), 0, out _, out _));
    }

    [Theory]
    [InlineData("plain", (int)ShellScanStatus.NotFound)]
    [InlineData("$((1 + 2))", (int)ShellScanStatus.Complete)]
    [InlineData("$[a[1]+2]", (int)ShellScanStatus.Complete)]
    [InlineData("$[a[1]", (int)ShellScanStatus.Incomplete)]
    [InlineData("$[1 + $(printf ok &&)]", (int)ShellScanStatus.Invalid)]
    [InlineData("$((printf left);) $((2 + 3))", (int)ShellScanStatus.NotFound)]
    [InlineData("$((1 + 2)", (int)ShellScanStatus.Incomplete)]
    [InlineData("$((1 + $(printf ok &&) + 2))", (int)ShellScanStatus.Invalid)]
    public void ArithmeticExpansionScanner_ReportsStructuredStatus(
        string source,
        int expected)
    {
        Assert.Equal(
            (ShellScanStatus)expected,
            ArithmeticExpansionScanner.Scan(ShellSource.FromText(source), 0, out _, out _, out _));
    }

    [Theory]
    [InlineData("plain", (int)ShellScanStatus.NotFound)]
    [InlineData("[1]", (int)ShellScanStatus.Complete)]
    [InlineData("[1", (int)ShellScanStatus.Incomplete)]
    [InlineData("[$(printf ok &&)]", (int)ShellScanStatus.Invalid)]
    public void ArraySubscriptScanner_ReportsStructuredStatus(
        string source,
        int expected)
    {
        Assert.Equal((ShellScanStatus)expected, ArraySubscriptScanner.Scan(ShellSource.FromText(source), 0, out _));
    }

    [Theory]
    [InlineData("plain", (int)BracedParameterScanStatus.NotBraced)]
    [InlineData("${value}", (int)BracedParameterScanStatus.Found)]
    [InlineData("${value", (int)BracedParameterScanStatus.Unterminated)]
    [InlineData("${value:-$(printf ok &&)}", (int)BracedParameterScanStatus.InvalidNestedSyntax)]
    public void BracedParameterScanner_ReportsStructuredStatus(
        string source,
        int expected)
    {
        Assert.Equal(
            (BracedParameterScanStatus)expected,
            BracedParameterScanner.Scan(ShellSource.FromText(source), 0, out _, out _));
    }

    [Fact]
    public void CommandSubstitutionScanner_ScansManyCasePatternParentheses()
    {
        var source = new StringBuilder("$(case target in ");
        for (var index = 0; index < 1_000; index++)
            source.Append("pattern").Append(index).Append(") : ;; ");
        source.Append("target) printf found ;; esac)tail");

        var status = CommandSubstitutionScanner.Scan(
            ShellSource.FromText(source.ToString()),
            0,
            out var endIndex,
            out var payload);

        Assert.Equal(ShellScanStatus.Complete, status);
        Assert.EndsWith("esac", payload.ToUtf8String(), StringComparison.Ordinal);
        Assert.Equal("tail", source.ToString()[(endIndex + 1)..]);
    }

    [Fact]
    public void CommandSubstitutionScanner_RejectsExcessiveNestedCommands()
    {
        var depth = ShellSourceCursor.MaximumNestedExpansionDepth + 2;
        var source = string.Concat(Enumerable.Repeat("$(", depth))
            + ":"
            + new string(')', depth);

        Assert.Equal(
            ShellScanStatus.Invalid,
            CommandSubstitutionScanner.Scan(ShellSource.FromText(source), 0, out _, out _));
    }

    [Fact]
    public void CommandSubstitutionScanAllocationIsBoundedBySourceLength()
    {
        _ = CommandSubstitutionScanner.Scan(ShellSource.FromText(BuildCaseSubstitution(4)), 0, out _, out _);
        var smallerSource = BuildCaseSubstitution(100);
        var largerSource = BuildCaseSubstitution(200);
        var smallerAllocation = MeasureScanAllocation(smallerSource);
        var largerAllocation = MeasureScanAllocation(largerSource);

        Assert.True(
            largerAllocation <= smallerAllocation * 3 + 256 * 1024,
            $"Doubling case-pattern input allocated {smallerAllocation:N0} then {largerAllocation:N0} bytes.");

        static string BuildCaseSubstitution(int patternCount)
        {
            var source = new StringBuilder("$(case target in ");
            for (var index = 0; index < patternCount; index++)
                source.Append("pattern").Append(index).Append(") : ;; ");

            return source.Append("target) printf found ;; esac)").ToString();
        }

        static long MeasureScanAllocation(string source)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var status = CommandSubstitutionScanner.Scan(ShellSource.FromText(source), 0, out var endIndex, out var payload);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(ShellScanStatus.Complete, status);
            Assert.Equal(source.Length - 1, endIndex);
            Assert.False(payload.IsEmpty);
            return allocated;
        }
    }

    [Fact]
    public void NestedParameterScanAllocationIsLinearAndDepthIsBounded()
    {
        var shallow = BuildNestedParameter(64);
        var deep = BuildNestedParameter(128);
        var shallowAllocation = MeasureScanAllocation(shallow);
        var deepAllocation = MeasureScanAllocation(deep);

        Assert.True(
            deepAllocation <= shallowAllocation * 3 + 64 * 1024,
            $"Doubling nesting allocated {shallowAllocation:N0} then {deepAllocation:N0} bytes.");

        var excessive = BuildNestedParameter(ShellSourceCursor.MaximumNestedExpansionDepth + 2);
        Assert.Equal(
            BracedParameterScanStatus.InvalidNestedSyntax,
            BracedParameterScanner.Scan(ShellSource.FromText(excessive), 0, out _, out _));

        static string BuildNestedParameter(int depth) =>
            string.Concat(Enumerable.Repeat("${", depth))
            + "value"
            + new string('}', depth);

        static long MeasureScanAllocation(string source)
        {
            _ = BracedParameterScanner.TryScan(ShellSource.FromText(source), 0, out _, out _);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var iteration = 0; iteration < 100; iteration++)
            {
                if (!BracedParameterScanner.TryScan(ShellSource.FromText(source), 0, out _, out _))
                    throw new InvalidOperationException("Nested parameter scan unexpectedly failed.");
            }

            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
    }

    [Fact]
    public void ArraySubscriptLookahead_CachesCompleteAndIncompleteNestedBrackets()
    {
        const string Source = "a[\nb[\nc[0]=value";
        var context = new ShellScanContext();
        var lookahead = new ArraySubscriptScanner.Lookahead(ShellSource.FromText(Source), context);
        Assert.Equal(ShellScanStatus.Incomplete, lookahead.Scan(1, out _));

        // The first scan reserves all three openings. Cached lookups need no more syntax units.
        for (var index = 3; index < ShellScanContext.MaximumSyntaxUnits; index++)
            Assert.True(context.TryReserveSyntax());
        Assert.Equal(ShellScanStatus.Incomplete, lookahead.Scan(4, out _));
        Assert.Equal(ShellScanStatus.Complete, lookahead.Scan(7, out var closing));
        Assert.Equal(Source.IndexOf(']'), closing);
        Assert.False(context.ParsingLimitExceeded);
    }

    [Fact]
    public void ArraySubscriptLookaheadCachesAnUnclosedQuoteForBothPendingOpenings()
    {
        var source = ShellSource.FromText("a[b[\"text");
        var governor = new MemoryGovernor(512);
        var budget = new CountingMemoryBudget(governor);
        using var scratch = new MemoryCapacity(budget, 0);
        var lookahead = new ArraySubscriptScanner.Lookahead(source, new ShellScanContext(), scratch);

        Assert.Equal(ShellScanStatus.Incomplete, lookahead.ScanAssignment(1, out var outerEnd, out var outerFailure));
        Assert.Equal(1, outerEnd);
        Assert.NotNull(outerFailure);
        Assert.Equal("Unterminated double-quoted string.", outerFailure.Error.Message);
        Assert.Equal(source.Length, outerFailure.Error.Offset);
        Assert.Equal(512, scratch.Bytes);

        var calls = budget.AdmissionCalls;
        Assert.Equal(ShellScanStatus.Incomplete, lookahead.ScanAssignment(3, out var innerEnd, out var innerFailure));
        Assert.Equal(3, innerEnd);
        Assert.Same(outerFailure, innerFailure);
        Assert.Equal(ShellScanStatus.Incomplete, lookahead.ScanAssignment(1, out _, out var cachedOuterFailure));
        Assert.Same(outerFailure, cachedOuterFailure);
        Assert.Equal(calls, budget.AdmissionCalls);
    }

    [Fact]
    public void ArraySubscriptLookaheadRefusalKeepsAnEarlierCompletedNestedMatch()
    {
        var source = ShellSource.FromText("a[b[0]+c[1]]");
        var governor = new MemoryGovernor(512);
        var budget = new CountingMemoryBudget(governor);
        using var scratch = new MemoryCapacity(budget, 0);
        var lookahead = new ArraySubscriptScanner.Lookahead(source, new ShellScanContext(), scratch);

        Assert.Throws<MemoryBudgetExceededException>(() => lookahead.Scan(1, out _));
        Assert.Equal(512, scratch.Bytes);
        var calls = budget.AdmissionCalls;
        Assert.Equal(ShellScanStatus.Complete, lookahead.Scan(3, out var innerEnd));
        Assert.Equal(5, innerEnd);
        Assert.Equal(calls, budget.AdmissionCalls);
    }

    [Fact]
    public void ArrayAssignmentLookahead_CacheSharesTheSyntaxLimit()
    {
        var source = "a" + new string('[', ShellScanContext.MaximumSyntaxUnits + 1);

        var error = Assert.Throws<SyntaxException>(() => Parser.Parse(source));

        Assert.Contains("Script parsing limit exceeded", error.Message);
    }

    [Fact]
    public void ArithmeticLookahead_CacheSharesTheSyntaxLimit()
    {
        var source = ShellSource.FromText("1" + new string('[', ShellScanContext.MaximumSyntaxUnits + 1));

        var error = Assert.Throws<SyntaxException>(() => Tokenizer.ReadArithmeticWord(
            source, ExpansionWordSyntax.Arithmetic, new ShellScanContext()));

        Assert.Contains("Script parsing limit exceeded", error.Message);
    }

    [Fact]
    public void ArraySubscriptScanner_RejectsManyIncompleteSubscripts()
    {
        var incompleteSubscripts = string.Concat(Enumerable.Repeat("name[", 1_000));

        Assert.False(
            ArraySubscriptScanner.TryScan(
                ShellSource.FromText(incompleteSubscripts),
                incompleteSubscripts.IndexOf('['),
                out _));
    }
}
