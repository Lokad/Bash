using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class SourceMemoryLifetimeTests
{
    private const int PaddingBytes = 32768;
    private const string SelectorCapture = "$(read -r item <<I\n1\nI\nprintf '%s' \"$item\")";

    [Theory]
    [InlineData("./library", false)]
    [InlineData("./bibliothèque", true)]
    public void IndependentReaderSharesItsAdmittedNameAfterTheOriginalReaderRetires(string path, bool commandString)
    {
        var input = ShellValue.FromText(path);
        var bytes = MemoryCapacity.ArrayBackingBytes<byte>(input.Bytes.Length);
        var governor = new MemoryGovernor(2 * bytes);
        var kind = commandString ? SourceMemory.ReaderKind.CommandString : SourceMemory.ReaderKind.Script;
        SourceMemory? independent = null;
        try
        {
            var original = new SourceMemory(governor.CreateScope(), parent: null, kind);
            ReadOnlyMemory<byte> ownedName;
            try
            {
                original.OwnDiagnosticName(input);
                ownedName = Assert.NotNull(original.GetDiagnosticName(inFunction: false)).Bytes;
                Assert.False(input.Bytes.Equals(ownedName));
                using (governor.Reserve(1))
                    Assert.Throws<MemoryBudgetExceededException>(() => SourceMemory.CreateIndependentReader(governor, original));
                Assert.Equal(bytes, governor.ReservedBytes);

                independent = SourceMemory.CreateIndependentReader(governor, original);
                Assert.Equal(2 * bytes, governor.ReservedBytes);
            }
            finally { original.Release(); }

            Assert.Equal(bytes, governor.ReservedBytes);
            Assert.Equal(kind, independent.Kind);
            var received = Assert.NotNull(independent.GetDiagnosticName(inFunction: false));
            Assert.Equal(input, received);
            Assert.True(ownedName.Equals(received.Bytes));
            Assert.Equal(commandString ? SourceMemory.EnvironmentDiagnosticName : input,
                independent.GetDiagnosticName(inFunction: true));
        }
        finally { independent?.Release(); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("plain", false)]
    [InlineData("plain", true)]
    [InlineData("modern", false)]
    [InlineData("modern", true)]
    [InlineData("legacy", false)]
    [InlineData("legacy", true)]
    [InlineData("capture", false)]
    [InlineData("capture", true)]
    public void BracedNameArithmeticReleasesItsProjectionAfterRendering(string role, bool retained)
    {
        const string prefix = "${item:-";
        const string capture = "$(printf 3)";
        var first = new string('p', 4096);
        var last = new string('q', 4096);
        var opening = role == "legacy" ? "$[" : "$((";
        var closing = role == "legacy" ? "]" : "))";
        var authoredOperand = role == "plain" ? "2+3" : first + "\\\n + " + (role == "capture" ? capture : "$'3'") + " + " + last;
        var projectedOperand = role == "plain" ? authoredOperand : first + " + " + (role == "capture" ? capture : "'3'") + " + " + last;
        var source = ShellSource.FromText(prefix + opening + authoredOperand + closing + "}");
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax, RetainCaptureLookahead = true };
        var captureStart = -1;
        CommandSubstitutionSyntax? captured = null;
        if (role == "capture")
        {
            var shape = new BracedParameterScanner.ParameterSpellingEdits();
            Assert.Equal(BracedParameterScanStatus.Found, BracedParameterScanner.ScanShape(scan, source, 0,
                out _, out _, out var containsCapture, out _, out _, out var shapeError, out _, out _,
                trackRenderedLines: false, resolveLateSubscripts: false, BracedParameterScanner.LexicalQuotes.Preserve, ref shape));
            shape.Dispose();
            Assert.True(containsCapture);
            Assert.Null(shapeError);
            captureStart = prefix.Length + opening.Length + first.Length + "\\\n + ".Length;
            Assert.True(scan.TryGetCommandSubstitution(source, captureStart, out var cached));
            captured = cached.Substitution;
        }
        var before = syntax.Bytes;

        var status = BracedParameterScanner.ScanWithPayload(scan, source, 0, retained ? syntax : null,
            out var end, out _, out var spelling, out _, out var error, out _, trackRenderedLines: true,
            BracedParameterScanner.LexicalQuotes.Unquoted, resolveLateSubscripts: false, projectNameArithmetic: true, normalizeLegacyCaptures: false,
            out _, out _, out var workspace);
        using (workspace)
        {
            Assert.Equal(BracedParameterScanStatus.Found, status);
            Assert.Equal(source.Length - 1, end);
            Assert.Null(error);
            Assert.Null(spelling.Captures);
            Assert.Equal("item:-" + opening + projectedOperand + closing, spelling.Source.ToUtf8String());
            Assert.Equal(role == "plain", source.TryGetViewOffset(spelling.Source, out _));
            var backing = role == "plain" ? 0 : SpellingBackingBytes(spelling.Source);
            Assert.Equal(retained ? backing : 0, syntax.Bytes - before);
            Assert.Equal(retained ? 0 : backing, workspace.RetainedBytes);
            if (captured != null)
            {
                Assert.True(scan.TryGetCommandSubstitution(source, captureStart, out var cached));
                Assert.Same(captured, cached.Substitution);
            }
        }
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
        syntax.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("matched-name", "tail", "tail")]
    [InlineData("matched-name", "\\x41", "A")]
    [InlineData("ansi-token", "\\x41", "A")]
    [InlineData("ordinary-token", "\\q", "\\q")]
    [InlineData("braced", "tail", "tail")]
    [InlineData("braced", "\\x41", "A")]
    [InlineData("literal-braced", "\\x41", "A")]
    public void BufferedQuotedLiteralProjectionSettlesWithItsConsumer(string role, string tail, string decodedTail)
    {
        const string body = "body\n";
        var prefix = new string('p', 4096);
        var braced = role is "braced" or "literal-braced";
        var opening = (braced ? "${item:-" : "") + (role == "ordinary-token" ? "'" : "$'") + prefix;
        var closing = tail + "'" + (braced ? "}" : "");
        var decoded = prefix + decodedTail;

        Assert.Equal(Read(intersects: false), Read(intersects: true));

        long Read(bool intersects)
        {
            var physical = intersects ? opening + body + closing : opening + closing + "\n" + body;
            var bodyStart = physical.IndexOf(body, StringComparison.Ordinal);
            var source = ShellSource.FromText(physical);
            var view = source[..(intersects ? source.Length : opening.Length + closing.Length)];
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var syntax = new MemoryCapacity(owner, 0);
            var scan = new ShellScanContext { SyntaxMemory = syntax, ScriptInput = source, ExtendedQuotesDisabled = role == "literal-braced" };
            scan.BeginHereDocumentReadAhead().Add(0, bodyStart, bodyStart + body.Length, 1, syntax);
            var admitted = syntax.Bytes;
            if (braced)
            {
                var quotes = role == "literal-braced" ? BracedParameterScanner.LexicalQuotes.DoubleQuoted
                    : BracedParameterScanner.LexicalQuotes.Unquoted;
                var status = BracedParameterScanner.ScanWithPayload(scan, view, 0, editedPayloadMemory: null,
                    out var end, out _, out var spelling, out _, out var error, out _, trackRenderedLines: true,
                    quotes, resolveLateSubscripts: false, projectNameArithmetic: false, normalizeLegacyCaptures: false, out _, out _, out var workspace);
                using (workspace)
                {
                    Assert.Equal(BracedParameterScanStatus.Found, status);
                    Assert.Null(error);
                    Assert.Equal(view.Length - 1, end);
                    var operand = role == "literal-braced" ? "$'" + prefix + tail + "'" : "'" + decoded + "'";
                    Assert.Equal("item:-" + operand, spelling.Source.ToUtf8String());
                    if (intersects || role == "braced")
                        Assert.Equal(SpellingBackingBytes(spelling.Source), workspace.RetainedBytes);
                }
            }
            else if (role == "matched-name")
            {
                var spelling = ShellSourceCursor.ReadNameWordSpelling(scan, view, doubleQuoted: false);
                Assert.Equal("'" + decoded + "'", spelling.Source.ToUtf8String());
            }
            else
            {
                var cursor = new ShellSourceCursor(view, 0, scan);
                Assert.True(cursor.TryReadQuotedLiteral(out var value, allowUnterminated: false));
                Assert.Equal(decoded, value.ToUtf8String());
                Assert.Equal(view.Length, cursor.Position);
                Assert.False(view.TryGetViewOffset(ShellSource.FromBytes(value.Bytes), out _));
            }
            syntax.ReleaseUnusedCapacity();
            Assert.Equal(syntax.Bytes, governor.ReservedBytes);
            return syntax.Bytes - admitted;
        }
    }

    [Theory]
    [InlineData("tail", "tail", true)]
    [InlineData("tail", "tail", false)]
    [InlineData("\\x41", "A", true)]
    [InlineData("\\x41", "A", false)]
    [InlineData("\\n", "\n", true)]
    [InlineData("\\n", "\n", false)]
    [InlineData("\\0tail", "", true)]
    [InlineData("\\0tail", "", false)]
    [InlineData("\\x27", "'", true)]
    [InlineData("\\x27", "'", false)]
    [InlineData("\\q", "\\q", true)]
    [InlineData("\\q", "\\q", false)]
    public void SpellingAssemblyReleasesDecodedAnsiCLiterals(string authoredTail, string decodedTail, bool delimiter)
    {
        const string suffix = "${item}";
        var prefix = new string('p', 4096);
        var literal = "$'" + prefix + authoredTail + "'";
        var decoded = prefix + decodedTail;
        var authored = literal + (delimiter ? suffix : "");
        var source = ShellSource.FromText(authored);
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax };

        var retained = delimiter ? ReadDelimiter() : ReadAdjacent();

        Assert.Equal(retained, syntax.Bytes);
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(retained, governor.ReservedBytes);
        syntax.Dispose();
        Assert.Equal(0, governor.ReservedBytes);

        long ReadDelimiter()
        {
            var tokenizer = new Tokenizer(source);
            Assert.True(tokenizer.NextToken().TryGetWordToken(out var declaration));
            var word = Assert.IsType<WordToken>(declaration).Word;
            var result = Assert.IsType<HereDocumentDelimiterSyntax>(HereDocumentDelimiterSyntax.Prepare(word, source, scan));
            Assert.Equal(authored, result.Spelling.ToUtf8String());
            Assert.Equal(decoded + suffix, result.Value.ToUtf8String());
            Assert.False(result.AllowsExpansion);
            return 96 + SpellingBackingBytes(result.Spelling) + SpellingBackingBytes(result.Value);
        }

        long ReadAdjacent()
        {
            var result = ShellSourceCursor.ReadAdjacentCaptureSpelling(scan, source, 0, source.Length,
                syntax, prepareReplay: true, out var replay, out var edits, out var lines);
            var normalized = "'" + decoded.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
            Assert.Equal(normalized, result.Source.ToUtf8String());
            Assert.Equal(normalized + ")", replay.ToUtf8String());
            Assert.Equal(replay[..^1].Bytes, result.Source.Bytes);
            var expectedLines = decodedTail == "\n" ? 1 : 0;
            Assert.Equal(expectedLines, lines);
            var backing = SpellingBackingBytes(result.Source);
            if (expectedLines == 0)
            {
                Assert.Null(edits);
                return backing;
            }
            var changes = Assert.IsType<List<SourceLineAdjustment>>(edits);
            Assert.Equal(new SourceLineAdjustment(source.Length, expectedLines), Assert.Single(changes));
            return backing + 32 + MemoryCapacity.ArrayBackingBytes<SourceLineAdjustment>(changes.Capacity);
        }
    }

    [Theory]
    [InlineData("name", 256, true)]
    [InlineData("name", 4096, true)]
    [InlineData("adjacent-shared", 4096, true)]
    [InlineData("adjacent-scratch", 4096, true)]
    [InlineData("adjacent-scratch", 4096, false)]
    public void MatchedPairSpellingKeepsOnlyPublishedBackingAndLineAdjustments(string role, int width, bool continued)
    {
        var first = new string('p', width);
        var last = new string('q', width);
        var source = ShellSource.FromText(first + (continued ? "\\\n" : "") + last);
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        using var scratch = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax };
        var workspace = role == "adjacent-scratch" ? scratch : syntax;
        var replay = ShellSource.Empty;
        IReadOnlyList<SourceLineAdjustment>? edits = null;
        var renderedLines = 0;

        var spelling = role == "name" ? ShellSourceCursor.ReadNameWordSpelling(scan, source, doubleQuoted: false)
            : ShellSourceCursor.ReadAdjacentCaptureSpelling(scan, source, 0, source.Length, workspace,
                prepareReplay: true, out replay, out edits, out renderedLines);

        Assert.Equal(first + last, spelling.Source.ToUtf8String());
        Assert.Null(spelling.Captures);
        Assert.Equal(0, renderedLines);
        Assert.Equal(!continued, source.TryGetViewOffset(spelling.Source, out _));
        var adjustmentCharge = 0L;
        if (continued && role != "name")
        {
            Assert.Equal(first + last + ")", replay.ToUtf8String());
            Assert.Equal(replay[..^1].Bytes, spelling.Source.Bytes);
            var changes = Assert.IsType<List<SourceLineAdjustment>>(edits);
            Assert.Equal(new SourceLineAdjustment(width + 2, -1), Assert.Single(changes));
            adjustmentCharge = 32 + MemoryCapacity.ArrayBackingBytes<SourceLineAdjustment>(changes.Capacity);
        }
        else
        {
            Assert.Null(edits);
            Assert.True(replay.IsEmpty);
        }
        var backing = continued ? SpellingBackingBytes(spelling.Source) : 0;
        Assert.Equal(backing + (ReferenceEquals(workspace, syntax) ? adjustmentCharge : 0), syntax.Bytes);
        Assert.Equal(ReferenceEquals(workspace, scratch) ? adjustmentCharge : 0, scratch.Bytes);
        scratch.Dispose();
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
        syntax.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(6, "plain", true)]
    [InlineData(4096, "plain", true)]
    [InlineData(4096, "plain", false)]
    [InlineData(4096, "quoted", true)]
    [InlineData(4096, "quoted", false)]
    [InlineData(4096, "quotes-only", true)]
    [InlineData(4096, "quotes-only", false)]
    public void StructuredDelimiterValueRetainsOnlyPublishedSpellingAndValue(int width, string form, bool continued)
    {
        const string suffix = "${item}";
        var prefix = new string('p', width);
        var authoredPrefix = form switch
        {
            "plain" => prefix,
            "quoted" => "'" + prefix + "'",
            "quotes-only" => new string('\'', width),
            _ => throw new ArgumentOutOfRangeException(nameof(form))
        };
        var spelling = authoredPrefix + (continued ? "\\\n" : "") + suffix;
        var value = (form == "quotes-only" ? "" : prefix) + suffix;
        var source = ShellSource.FromText(spelling);
        var tokenizer = new Tokenizer(source);
        Assert.True(tokenizer.NextToken().TryGetWordToken(out var declaration));
        var word = Assert.IsType<WordToken>(declaration).Word;
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax };

        var delimiter = Assert.IsType<HereDocumentDelimiterSyntax>(HereDocumentDelimiterSyntax.Prepare(word, source, scan));

        Assert.Equal(spelling, delimiter.Spelling.ToUtf8String());
        Assert.Equal(value, delimiter.Value.ToUtf8String());
        Assert.Equal(form == "plain", delimiter.AllowsExpansion);
        var spellingBacking = SpellingBackingBytes(delimiter.Spelling);
        if (form == "plain" && !continued)
        {
            var part = Assert.IsType<SourceWordPart>(Assert.Single(word.Parts));
            Assert.Equal(part.Source.Bytes, delimiter.Spelling.Bytes);
            Assert.Equal(delimiter.Spelling.Bytes, delimiter.Value.Bytes);
            spellingBacking = 0;
        }
        var valueBacking = delimiter.Spelling.Bytes.Equals(delimiter.Value.Bytes) ? 0 : SpellingBackingBytes(delimiter.Value);
        Assert.Equal(96 + spellingBacking + valueBacking, syntax.Bytes);
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
        syntax.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(0, 6, true)]
    [InlineData(4096, 4096, true)]
    [InlineData(0, 6, false)]
    [InlineData(4096, 4096, false)]
    public void BufferedCapturePublicationChargesOnlyTheFinalBacking(int prefixWidth, int bodyWidth, bool retained)
    {
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var (scan, view, expected) = PrepareBufferedCapture(syntax, prefixWidth, bodyWidth);
        syntax.ReleaseUnusedCapacity();
        var admitted = syntax.Bytes;
        MemoryCapacity? workspace = null;

        var spelling = SyntaxRenderer.RenderReadAheadCaptures(view, scan, retained ? syntax : null, ref workspace);
        using (workspace)
        {
            Assert.Equal(expected, spelling.ToUtf8String());
            Assert.False(view.TryGetViewOffset(spelling, out _));
            var backing = SpellingBackingBytes(spelling);
            Assert.Equal(admitted + (retained ? backing : 0), syntax.Bytes);
            Assert.Equal(retained ? 0 : backing, workspace?.Bytes ?? 0);
            syntax.ReleaseUnusedCapacity();
            workspace?.ReleaseUnusedCapacity();
            Assert.Equal(admitted + backing, governor.ReservedBytes);
        }
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
        syntax.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void BufferedCaptureGrowthRefusalReleasesUnpublishedBackingBeforeRetry()
    {
        const int prefixWidth = 4096;
        const long existingScratch = 128;
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var (scan, view, expected) = PrepareBufferedCapture(syntax, prefixWidth, bodyWidth: 4096);
        syntax.ReleaseUnusedCapacity();
        var admitted = syntax.Bytes;
        using var scratch = new MemoryCapacity(owner, existingScratch);
        MemoryCapacity? workspace = scratch;

        using (governor.Reserve(governor.LimitBytes - governor.ReservedBytes - 8192))
        {
            var before = governor.ReservedBytes;
            Assert.Throws<MemoryBudgetExceededException>(() =>
                SyntaxRenderer.RenderReadAheadCaptures(view, scan, resultMemory: null, ref workspace));
            Assert.True(governor.PeakBytes - before >= prefixWidth);
            Assert.Equal(existingScratch, scratch.Bytes);
            scratch.ReleaseUnusedCapacity();
            Assert.Equal(before, governor.ReservedBytes);
        }
        var spelling = SyntaxRenderer.RenderReadAheadCaptures(view, scan, resultMemory: null, ref workspace);
        Assert.Equal(expected, spelling.ToUtf8String());
        Assert.Equal(existingScratch + SpellingBackingBytes(spelling), scratch.Bytes);
        scratch.Dispose();
        Assert.Equal(admitted, governor.ReservedBytes);
    }

    private static (ShellScanContext Scan, ShellSource View, string Expected) PrepareBufferedCapture(
        MemoryCapacity syntax, int prefixWidth, int bodyWidth)
    {
        const string authored = "$(printf fixed <<DOC)";
        var prefix = new string('q', prefixWidth);
        var body = new string('p', bodyWidth);
        var source = ShellSource.FromText(prefix + authored + "\n" + body + "\nDOC\n");
        var scan = new ShellScanContext { SyntaxMemory = syntax, ScriptInput = source, RetainCaptureLookahead = true };
        scan.BeginHereDocumentReadAhead();
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsedForLaterReuse(
            scan, source, prefixWidth, doubleQuoted: false, out var end, out var captured, out _));
        Assert.True(Assert.IsType<CommandSubstitutionSyntax.Parsed>(captured).Script.HasReadAheadHereDocuments);
        Assert.Equal(prefixWidth + authored.Length, end + 1);
        return (scan, source[..(end + 1)], prefix + "$(printf fixed <<DOC\n" + body + "\nDOC\n)");
    }

    [Theory]
    [InlineData(6, "", "", true)]
    [InlineData(4096, "", "", true)]
    [InlineData(4096, "\\\n", "", true)]
    [InlineData(4096, "$'tail'", "tail", false)]
    public void BufferedStructuredDelimitersReuseTheVisibleBacking(
        int width, string authoredMiddle, string logicalMiddle, bool allowsExpansion)
    {
        const string body = "body\n";
        const string expansion = "$(printf delimiter)";
        var prefix = new string('p', width);
        var spelling = prefix + authoredMiddle + expansion;
        var value = prefix + logicalMiddle + expansion;
        var tokenizer = new Tokenizer(ShellSource.FromText(spelling));
        Assert.True(tokenizer.NextToken().TryGetWordToken(out var declaration));
        var word = Assert.IsType<WordToken>(declaration).Word;

        var retainedCopy = Read(bodyInside: false);
        var retainedProjection = Read(bodyInside: true);
        Assert.InRange(retainedProjection, retainedCopy - 32, retainedCopy);

        long Read(bool bodyInside)
        {
            var input = bodyInside ? prefix + body + authoredMiddle + expansion : spelling + "\n" + body;
            var source = ShellSource.FromText(input);
            var bodyStart = input.IndexOf(body, StringComparison.Ordinal);
            var view = source[..(bodyInside ? source.Length : spelling.Length)];
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var syntax = new MemoryCapacity(owner, 0);
            var scan = new ShellScanContext { SyntaxMemory = syntax, ScriptInput = source };
            scan.BeginHereDocumentReadAhead().Add(0, bodyStart, bodyStart + body.Length, 1, syntax);
            var admitted = syntax.Bytes;

            var delimiter = Assert.IsType<HereDocumentDelimiterSyntax>(HereDocumentDelimiterSyntax.Prepare(word, view, scan));
            Assert.Equal(spelling, delimiter.Spelling.ToUtf8String());
            Assert.Equal(value, delimiter.Value.ToUtf8String());
            Assert.Equal(allowsExpansion, delimiter.AllowsExpansion);
            Assert.False(source.TryGetViewOffset(delimiter.Spelling, out _));
            Assert.Equal(authoredMiddle.Length == 0, delimiter.Spelling.Bytes.Equals(delimiter.Value.Bytes));
            syntax.ReleaseUnusedCapacity();
            Assert.Equal(syntax.Bytes, governor.ReservedBytes);
            return syntax.Bytes - admitted;
        }
    }

    [Fact]
    public void StructuredDelimiterKeepsTheRenderedCaptureBacking()
    {
        const string authored = "$(printf fixed <<DOC)";
        const string rendered = "$(printf fixed <<DOC\nbody\nDOC\n)";
        var source = ShellSource.FromText(authored + "\nbody\nDOC\n");
        var tokenizer = new Tokenizer(ShellSource.FromText(authored));
        Assert.True(tokenizer.NextToken().TryGetWordToken(out var declaration));
        var word = Assert.IsType<WordToken>(declaration).Word;
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax, ScriptInput = source, RetainCaptureLookahead = true };
        scan.BeginHereDocumentReadAhead();
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsedForLaterReuse(
            scan, source, 0, doubleQuoted: false, out var end, out var captured, out _));
        Assert.True(Assert.IsType<CommandSubstitutionSyntax.Parsed>(captured).Script.HasReadAheadHereDocuments);
        var view = source[..(end + 1)];

        var admitted = syntax.Bytes;
        var visible = SyntaxRenderer.RenderReadAheadCaptures(view, scan);
        Assert.Equal(rendered, visible.ToUtf8String());
        var projectionCharge = syntax.Bytes - admitted;
        var delimiter = Assert.IsType<HereDocumentDelimiterSyntax>(HereDocumentDelimiterSyntax.Prepare(word, view, scan));

        Assert.Equal(rendered, delimiter.Spelling.ToUtf8String());
        Assert.Equal(delimiter.Spelling.Bytes, delimiter.Value.Bytes);
        Assert.True(delimiter.AllowsExpansion);
        Assert.Equal(projectionCharge + 96, syntax.Bytes - admitted - projectionCharge);
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(4096)]
    public void BufferedConditionalRangesWriteToTheirFinalBacking(int width)
    {
        Assert.Equal(Read(bodyInOperand: false), Read(bodyInOperand: true));

        long Read(bool bodyInOperand)
        {
            const string body = "body\n";
            var word = new string('p', width);
            var head = "[[ -n  " + word[..(width / 2)] + "\\\n";
            var tail = word[(width / 2)..] + " ]]";
            var text = bodyInOperand ? head + body + tail : head + tail + "\n" + body;
            var source = ShellSource.FromText(text);
            var bodyStart = text.IndexOf(body, StringComparison.Ordinal);
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var syntax = new MemoryCapacity(owner, 0);
            var scan = new ShellScanContext { SyntaxMemory = syntax, ScriptInput = source };
            scan.BeginHereDocumentReadAhead().Add(0, bodyStart, bodyStart + body.Length, 1, syntax);
            var admitted = syntax.Bytes;
            var reader = new Tokenizer(source, 0, scan);

            Assert.True(ConditionalParser.TryReadCommand(source, 0..2, reader, out var value, out var end, out _, out var error));
            Assert.Null(error);
            Assert.Equal(text.IndexOf("]]", StringComparison.Ordinal) + 2, end);
            var command = Assert.IsType<ConditionalCommand>(value);
            Assert.Equal("-n  " + word, command.Expression.ToUtf8String());
            Assert.Equal("-n " + word, command.Spelling.Source.ToUtf8String());
            var unary = Assert.IsType<ConditionalExpression.Unary>(command.Condition);
            var operand = Assert.IsType<SourceWordPart>(Assert.Single(unary.Operand.Parts));
            Assert.Equal(word, operand.Source.ToUtf8String());
            var published = SpellingBackingBytes(command.Expression) + SpellingBackingBytes(command.Spelling.Source)
                + SpellingBackingBytes(operand.Source);
            syntax.ReleaseUnusedCapacity();
            Assert.Equal(syntax.Bytes, governor.ReservedBytes);
            return syntax.Bytes - admitted - published;
        }
    }

    private static long SpellingBackingBytes(ShellSource source)
    {
        Assert.True(MemoryMarshal.TryGetArray(source.Bytes, out var array));
        return MemoryCapacity.ArrayBackingBytes<byte>(Assert.IsType<byte[]>(array.Array).Length);
    }

    [Theory]
    [InlineData("", "$'tail'", "item:-prefix\n'tail'", false)]
    [InlineData("$'tail'", "text", "item:-'tail'prefix\ntext", false)]
    [InlineData("", "text", "item:-prefix\ntext", false)]
    [InlineData("", "text", "item:-prefix\ntext", true)]
    public void BufferedParameterFragmentsSettleInTheRequestedOwner(string before, string after, string expected, bool retained)
    {
        const string buffered = "body\n";
        var prefix = "${item:-" + before + "prefix\n";
        var source = ShellSource.FromText(prefix + buffered + after + "}");
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax, ScriptInput = source };
        var readAhead = scan.BeginHereDocumentReadAhead();
        var bodyStart = readAhead.FindBodyStart(afterCloser: 0);
        Assert.Equal(prefix.Length, bodyStart);
        readAhead.Add(0, bodyStart, bodyStart + buffered.Length, 1, syntax);
        var admitted = syntax.Bytes;

        var status = BracedParameterScanner.ScanWithPayload(scan, source, 0, retained ? syntax : null,
            out var end, out _, out var spelling, out var adjustment, out var error, out _, trackRenderedLines: true,
            BracedParameterScanner.LexicalQuotes.Unquoted, resolveLateSubscripts: false, projectNameArithmetic: false, normalizeLegacyCaptures: false,
            out _, out _, out var workspace);
        using (workspace)
        {
            Assert.Equal(BracedParameterScanStatus.Found, status);
            Assert.Equal(source.Length - 1, end);
            Assert.Equal(1, adjustment);
            Assert.Null(error);
            Assert.Equal(expected, spelling.Source.ToUtf8String());
            Assert.Equal(retained ? expected.Length : 0, syntax.Bytes - admitted);
            Assert.Equal(!retained, workspace.RetainedBytes > 0);
        }
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BufferedCaptureRenderingSettlesAfterParameterAssembly(bool ansiEdit)
    {
        const string prefix = "${item:-";
        var source = ShellSource.FromText(prefix + "$(printf fixed <<DOC)" + (ansiEdit ? "$'tail'" : "") + "}\nbody\nDOC\n");
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax, ScriptInput = source, RetainCaptureLookahead = true };
        var shapeEdits = new BracedParameterScanner.ParameterSpellingEdits();
        var shape = BracedParameterScanner.ScanShape(scan, source, 0, out var closing, out _, out var hasCaptures, out _, out _,
            out var shapeError, out _, out _, trackRenderedLines: false, resolveLateSubscripts: false,
            BracedParameterScanner.LexicalQuotes.Preserve, ref shapeEdits);
        shapeEdits.Dispose();
        Assert.Equal(BracedParameterScanStatus.Found, shape);
        Assert.True(hasCaptures);
        Assert.Null(shapeError);
        Assert.True(scan.TryGetCommandSubstitution(source, prefix.Length, out var cached));
        Assert.True(Assert.IsType<CommandSubstitutionSyntax.Parsed>(cached.Substitution).Script.HasReadAheadHereDocuments);
        var admitted = syntax.Bytes;

        var status = BracedParameterScanner.ScanWithPayload(scan, source, 0, editedPayloadMemory: null,
            out var end, out _, out var spelling, out var adjustment, out var error, out _, trackRenderedLines: true,
            BracedParameterScanner.LexicalQuotes.Unquoted, resolveLateSubscripts: false, projectNameArithmetic: false, normalizeLegacyCaptures: false,
            out _, out _, out var workspace);
        using (workspace)
        {
            Assert.Equal(BracedParameterScanStatus.Found, status);
            Assert.Null(error);
            Assert.Equal(closing, end);
            Assert.Equal(0, adjustment);
            Assert.Equal(admitted, syntax.Bytes);
            Assert.NotNull(spelling.Captures);
            var capture = Assert.Single(spelling.Captures);
            Assert.Same(cached.Substitution, capture.Syntax);
            Assert.Equal("$(printf fixed <<DOC\nbody\nDOC\n)", spelling.Source.Slice(capture.Offset, capture.Length).ToUtf8String());
            Assert.Equal(ansiEdit ? "'tail'" : "", spelling.Source[(capture.Offset + capture.Length)..].ToUtf8String());
        }
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
    }

    [Fact]
    public void BufferedSpellingKeepsLineContinuationAndLookaheadAccountingSeparate()
    {
        const string prefix = "left\\\n";
        const string body = "body\n";
        const string capture = "$(printf text)";
        var source = ShellSource.FromText(prefix + body + capture);
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax, ScriptInput = source };
        var readAhead = scan.BeginHereDocumentReadAhead();
        readAhead.Add(0, prefix.Length, prefix.Length + body.Length, 1, syntax);
        var admitted = syntax.Bytes;
        var adjustment = 0;
        MemoryCapacity? workspace = null;
        try
        {
            var spelling = ShellSourceCursor.PrepareExpansionSource(scan, source, ref adjustment, resultMemory: null, ref workspace);

            Assert.Equal("left" + capture, spelling.ToUtf8String());
            Assert.Equal(1, adjustment);
            Assert.True(scan.HasCommandSubstitutionLookahead);
            Assert.True(syntax.Bytes - admitted >= prefix.Length + capture.Length);
            Assert.Equal(prefix.Length + capture.Length, Assert.IsType<MemoryCapacity>(workspace).Bytes);
        }
        finally { workspace?.Dispose(); }
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("pre\\\nfix", "item:-prefix", false)]
    [InlineData("pre\\\nfix$'tail'", "item:-prefix'tail'", true)]
    [InlineData("$'tail'pre\\\nfix", "item:-'tail'prefix", true)]
    public void ParameterContinuationFragmentsWriteToTheirFinalBacking(string operand, string expected, bool edited)
    {
        var source = ShellSource.FromText("${item:-" + operand + "}");
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax };

        var status = BracedParameterScanner.ScanWithPayload(scan, source, 0, edited ? null : syntax,
            out var end, out _, out var spelling, out var adjustment, out var error, out _, trackRenderedLines: true,
            BracedParameterScanner.LexicalQuotes.Unquoted, resolveLateSubscripts: false, projectNameArithmetic: false, normalizeLegacyCaptures: false,
            out var hasEdits, out _, out var workspace);
        using (workspace)
        {
            Assert.Equal(BracedParameterScanStatus.Found, status);
            Assert.Equal(source.Length - 1, end);
            Assert.Equal(0, adjustment);
            Assert.Null(error);
            Assert.Equal(edited, hasEdits);
            Assert.Equal(expected, spelling.Source.ToUtf8String());
            Assert.True(MemoryMarshal.TryGetArray(spelling.Source.Bytes, out var array));
            var capacity = Assert.IsType<byte[]>(array.Array).Length;
            Assert.Equal(edited ? 0 : capacity, syntax.Bytes);
            Assert.Equal(edited ? MemoryCapacity.ArrayBackingBytes<byte>(capacity) : 0, workspace.RetainedBytes);
        }
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(4096)]
    public void TokenizedContinuationPayloadRetainsOnlyTheFinishedWord(int width)
    {
        var left = new string('p', width / 2);
        var right = new string('p', width - width / 2);
        var (authored, authoredBytes) = Read(left + right);
        var (projected, projectedBytes) = Read(left + "\\\n" + right);

        Assert.Equal(authored, projected);
        Assert.Equal(authoredBytes, projectedBytes);

        (string Text, long SyntaxWithoutBacking) Read(string operand)
        {
            var source = ShellSource.FromText("${item:-" + operand + "}");
            var governor = new MemoryGovernor(64 * 1024);
            using var owner = governor.CreateScope();
            using var syntax = new MemoryCapacity(owner, 0);
            var tokenizer = new Tokenizer(source, 0, new ShellScanContext { SyntaxMemory = syntax });

            Assert.True(tokenizer.NextToken().TryGetWordToken(out var declaration));
            var part = Assert.IsType<SourceWordPart>(Assert.Single(Assert.IsType<WordToken>(declaration).Word.Parts));

            Assert.True(MemoryMarshal.TryGetArray(part.Source.Bytes, out var array));
            var capacity = Assert.IsType<byte[]>(array.Array).Length;
            syntax.ReleaseUnusedCapacity();
            Assert.Equal(syntax.Bytes, governor.ReservedBytes);
            return (part.GetUtf8Text(), syntax.Bytes - MemoryCapacity.ArrayBackingBytes<byte>(capacity));
        }
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("$(( ", " ))")]
    [InlineData("$[ ", " ]")]
    public void AdjacentArithmeticRetainsOnlyPublishedCaptureOffsets(string opening, string closing)
    {
        const string capture = "$(printf 3)";
        var separator = opening.Length == 0 ? " " : " + ";
        var source = ShellSource.FromText("printf " + opening + string.Join(separator, Enumerable.Repeat(capture, 4)) + closing);
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax, RetainCaptureLookahead = true };
        var cursor = new ShellSourceCursor(source, "printf ".Length, scan);
        while (!cursor.IsAtEnd)
        {
            if (cursor.Current == (byte)'$')
                Assert.IsType<ShellNestedExpansionScan.Complete>(cursor.SkipNestedExpansion(BracedParameterRecognition.All));
            else
                cursor.Advance();
        }
        var before = syntax.Bytes;

        SourceSpelling spelling;
        using (var workspace = new MemoryCapacity(owner, 0))
        {
            spelling = ShellSourceCursor.ReadAdjacentCaptureSpelling(scan, source, 0, source.Length,
                workspace, prepareReplay: true, out _, out _, out _);
            Assert.Equal(0, workspace.Bytes);
        }

        Assert.Equal(source.Bytes, spelling.Source.Bytes);
        var offsets = Assert.IsType<List<SpellingCapture>>(spelling.Captures);
        Assert.Equal(4, offsets.Count);
        for (var index = 0; index < offsets.Count; index++)
        {
            var start = "printf ".Length + opening.Length + index * (capture.Length + separator.Length);
            Assert.True(scan.TryGetCommandSubstitution(source, start, out var cached));
            Assert.Same(cached.Substitution, offsets[index].Syntax);
            Assert.Equal(start, offsets[index].Offset);
            Assert.Equal(capture.Length, offsets[index].Length);
        }
        Assert.Equal(32 + MemoryCapacity.ArrayBackingBytes<SpellingCapture>(offsets.Capacity), syntax.Bytes - before);
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("$(( ", " ))", false)]
    [InlineData("$(( ", " ))", true)]
    [InlineData("$[ ", " ]", false)]
    [InlineData("$[ ", " ]", true)]
    public void MatchedPairReleasesArithmeticOperandsAfterProjection(string opening, string closing, bool adjacent)
    {
        const int count = 4;
        var field = new string('p', 512);
        var authored = opening + field + "\\\n + $'3'" + closing;
        var normalized = opening + field + " + '3'" + closing;
        var source = ShellSource.FromText(string.Join(' ', Enumerable.Repeat(authored, count)));
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax };

        SourceSpelling spelling;
        if (adjacent)
        {
            using var workspace = new MemoryCapacity(owner, 0);
            spelling = ShellSourceCursor.ReadAdjacentCaptureSpelling(scan, source, 0, source.Length,
                workspace, prepareReplay: true, out var replay, out var changes, out var renderedLines);
            Assert.Equal(spelling.Source.Bytes, replay[..^1].Bytes);
            Assert.Equal((byte)')', replay[^1]);
            Assert.Equal(0, renderedLines);
            var adjustments = Assert.IsType<List<SourceLineAdjustment>>(changes);
            Assert.Equal(count, adjustments.Count);
            for (var index = 0; index < count; index++)
                Assert.Equal(new SourceLineAdjustment((index + 1) * (authored.Length + 1) - 1, -index - 1), adjustments[index]);
            Assert.Equal(32 + MemoryCapacity.ArrayBackingBytes<SourceLineAdjustment>(adjustments.Capacity), workspace.Bytes);
        }
        else
            spelling = ShellSourceCursor.ReadNameWordSpelling(scan, source, doubleQuoted: false);

        Assert.Equal(string.Join(' ', Enumerable.Repeat(normalized, count)), spelling.Source.ToUtf8String());
        Assert.Null(spelling.Captures);
        Assert.Equal(SpellingBackingBytes(spelling.Source), syntax.Bytes);
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
        syntax.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("plain", false)]
    [InlineData("plain", true)]
    [InlineData("single", false)]
    [InlineData("single", true)]
    [InlineData("double", false)]
    [InlineData("double", true)]
    [InlineData("escaped", false)]
    [InlineData("escaped", true)]
    [InlineData("buffered", false)]
    [InlineData("buffered", true)]
    public void MatchedPairWritesLegacyBodyToPublishedSpelling(string role, bool adjacent)
    {
        const string prefix = "prefix ";
        const string opening = "`printf ";
        const string suffix = "` suffix";
        const string buffered = "buffered\n";
        var word = new string('p', 4096);
        var (authored, normalized) = role switch
        {
            "single" => ("'q\\\nr' " + word + "\\\ns", (adjacent ? "'qr' " : "'q\\\nr' ") + word + "s"),
            "double" => ("\"q" + word + "\\\nr\"", "\"q" + word + "r\""),
            "escaped" => ("q\\\\\nr " + word + "\\\ns", "q\\\\\nr " + word + "s"),
            "buffered" => (word + buffered + "\\\nq", word + buffered + "q"),
            _ => (word, word)
        };
        var source = ShellSource.FromText(prefix + opening + authored + suffix);
        var modified = role != "plain";
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax, RetainCaptureLookahead = true, ScriptInput = source };
        if (role == "buffered")
        {
            var bodyStart = prefix.Length + opening.Length + word.Length;
            scan.BeginHereDocumentReadAhead().Add(0, bodyStart, bodyStart + buffered.Length, 1, syntax);
        }
        var cursor = new ShellSourceCursor(source, prefix.Length, scan);
        Assert.IsType<ShellNestedExpansionScan.Complete>(cursor.SkipNestedExpansion(BracedParameterRecognition.All));
        var captureEnd = prefix.Length + opening.Length + authored.Length + 1;
        Assert.Equal(captureEnd, cursor.Position);
        Assert.True(scan.TryGetCommandSubstitution(source, prefix.Length, out var cached));
        var legacy = Assert.IsType<CommandSubstitutionSyntax.Legacy>(cached.Substitution);
        Assert.Equal(modified, legacy.RemovedLineContinuations > 0);
        var admitted = syntax.Bytes;

        SourceSpelling spelling;
        if (adjacent)
        {
            using var workspace = new MemoryCapacity(owner, 0);
            spelling = ShellSourceCursor.ReadAdjacentCaptureSpelling(scan, source, 0, source.Length,
                workspace, prepareReplay: true, out var replay, out var changes, out var renderedLines);
            Assert.Equal(normalized.Count(c => c == '\n'), renderedLines);
            if (modified)
            {
                var adjustment = normalized.Count(c => c == '\n') - authored.Count(c => c == '\n');
                Assert.Equal(new SourceLineAdjustment(captureEnd, adjustment),
                    Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<SourceLineAdjustment>>(changes)));
                Assert.Equal(spelling.Source.Bytes, replay[..^1].Bytes);
                Assert.Equal((byte)')', replay[^1]);
            }
            else
            {
                Assert.Null(changes);
                Assert.True(replay.IsEmpty);
            }
        }
        else
            spelling = ShellSourceCursor.ReadNameWordSpelling(scan, source, doubleQuoted: false);

        Assert.Null(spelling.Captures);
        Assert.Equal(prefix + opening + normalized + suffix, spelling.Source.ToUtf8String());
        Assert.Equal(!modified, source.TryGetViewOffset(spelling.Source, out _));
        Assert.True(scan.TryGetCommandSubstitution(source, prefix.Length, out var reread));
        Assert.Same(legacy, reread.Substitution);
        Assert.Equal(modified ? SpellingBackingBytes(spelling.Source) : 0, syntax.Bytes - admitted);
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 16)]
    [InlineData(true, 1)]
    [InlineData(true, 16)]
    public void BracedWordRetainsOnlyPublishedCaptureOffsets(bool conditional, int count)
    {
        Assert.Equal(Read(withCaptures: false), Read(withCaptures: true));

        long Read(bool withCaptures)
        {
            const string capture = "$(printf text)";
            const string opening = "${item:-";
            var operand = opening + string.Concat(Enumerable.Repeat(withCaptures ? capture : "text", count)) + "}";
            var prefix = conditional ? "[[ -n " : "";
            var source = ShellSource.FromText(prefix + operand + (conditional ? " ]]" : ""));
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var syntax = new MemoryCapacity(owner, 0);
            var scan = new ShellScanContext { SyntaxMemory = syntax, RetainCaptureLookahead = true };
            var edits = new BracedParameterScanner.ParameterSpellingEdits();
            var status = BracedParameterScanner.ScanShape(scan, source, prefix.Length, out _, out _,
                out var hasCaptures, out _, out _, out var shapeError, out _, out _, trackRenderedLines: false,
                resolveLateSubscripts: false, BracedParameterScanner.LexicalQuotes.Preserve, ref edits);
            edits.Dispose();
            Assert.Equal(BracedParameterScanStatus.Found, status);
            Assert.Equal(withCaptures, hasCaptures);
            Assert.Null(shapeError);
            var before = syntax.Bytes;

            var reader = new Tokenizer(source, 0, scan);
            Word word;
            long displayBytes = 0;
            if (conditional)
            {
                Assert.True(ConditionalParser.TryReadCommand(source, 0..2, reader, out var value, out _, out _, out var error));
                Assert.Null(error);
                var command = Assert.IsType<ConditionalCommand>(value);
                var display = command.Spelling;
                Assert.Equal("-n " + operand, display.Source.ToUtf8String());
                if (!source.TryGetViewOffset(display.Source, out _))
                    displayBytes += SpellingBackingBytes(display.Source);
                displayBytes += CaptureBytes(display.Captures, offset: 3);
                word = Assert.IsType<ConditionalExpression.Unary>(command.Condition).Operand;
            }
            else
            {
                Assert.True(reader.NextToken().TryGetWordToken(out var declaration));
                word = Assert.IsType<WordToken>(declaration).Word;
            }
            var part = Assert.IsType<SourceWordPart>(Assert.Single(word.Parts));
            Assert.Equal(operand, part.GetUtf8Text());
            var result = syntax.Bytes - before - SpellingBackingBytes(part.Source)
                - CaptureBytes(part.SpellingCaptures, offset: 0) - displayBytes;
            syntax.ReleaseUnusedCapacity();
            Assert.Equal(syntax.Bytes, governor.ReservedBytes);
            syntax.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return result;

            long CaptureBytes(IReadOnlyList<SpellingCapture>? captures, int offset)
            {
                if (!withCaptures)
                {
                    Assert.Null(captures);
                    return 0;
                }
                var list = Assert.IsType<List<SpellingCapture>>(captures);
                Assert.Equal(count, list.Count);
                for (var index = 0; index < count; index++)
                {
                    var operandOffset = opening.Length + index * capture.Length;
                    Assert.True(scan.TryGetCommandSubstitution(source, prefix.Length + operandOffset, out var cached));
                    Assert.Same(cached.Substitution, list[index].Syntax);
                    Assert.Equal(operandOffset + offset, list[index].Offset);
                    Assert.Equal(capture.Length, list[index].Length);
                }
                return 32 + MemoryCapacity.ArrayBackingBytes<SpellingCapture>(list.Capacity);
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(16)]
    public void TokenizedWordRetainsOnlyPublishedBacking(int width)
    {
        var (authored, authoredBytes, authoredBacking) = Read("${item:-'text'}");
        var (edited, editedBytes, editedBacking) = Read("${item:-$'text'}");

        Assert.Equal(authored, edited);
        Assert.Equal(authoredBytes - authoredBacking, editedBytes - editedBacking);

        (string Text, long Bytes, long Backing) Read(string operand)
        {
            var source = ShellSource.FromText(string.Concat(Enumerable.Repeat(operand, width)));
            var governor = new MemoryGovernor(64 * 1024);
            using var owner = governor.CreateScope();
            using var syntax = new MemoryCapacity(owner, 0);
            var tokenizer = new Tokenizer(source, 0, new ShellScanContext { SyntaxMemory = syntax });

            var token = tokenizer.NextToken();

            Assert.True(token.TryGetWordToken(out var declaration));
            var part = Assert.IsType<SourceWordPart>(Assert.Single(Assert.IsType<WordToken>(declaration).Word.Parts));
            Assert.True(MemoryMarshal.TryGetArray(part.Source.Bytes, out var array));
            var capacity = Assert.IsType<byte[]>(array.Array).Length;
            syntax.ReleaseUnusedCapacity();
            Assert.Equal(syntax.Bytes, governor.ReservedBytes);
            var bytes = syntax.Bytes;
            syntax.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return (part.GetUtf8Text(), bytes, MemoryCapacity.ArrayBackingBytes<byte>(capacity));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(16)]
    public void ConditionalDisplayRetainsOnlyPublishedBacking(int width)
    {
        var (authored, authoredBytes) = Read("${item:-'text'}", borrowed: true);
        var (edited, editedBytes) = Read("${item:-$'text'}", borrowed: false);

        Assert.Equal(authored, edited);
        Assert.Equal(authoredBytes, editedBytes);

        (string Display, long SyntaxWithoutBacking) Read(string operand, bool borrowed)
        {
            var source = ShellSource.FromText("[[ " + string.Join(" && ", Enumerable.Repeat("-n " + operand, width)) + " ]]");
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var syntax = new MemoryCapacity(owner, 0);
            var reader = new Tokenizer(source, 0, new ShellScanContext { SyntaxMemory = syntax });

            Assert.True(ConditionalParser.TryReadCommand(source, 0..2, reader, out var value, out var end, out _, out var error));
            Assert.Null(error);
            Assert.Equal(source.Length, end);
            var command = Assert.IsType<ConditionalCommand>(value);
            var display = command.Spelling.Source;
            Assert.Equal(borrowed, source.TryGetViewOffset(display, out _));
            var retainedBacking = borrowed ? 0 : SpellingBackingBytes(display);
            var term = command.Condition;
            while (term is ConditionalExpression.Logical logical)
            {
                retainedBacking += UnaryBacking(logical.Right);
                term = logical.Left;
            }
            retainedBacking += UnaryBacking(term);
            syntax.ReleaseUnusedCapacity();
            Assert.Equal(syntax.Bytes, governor.ReservedBytes);
            return (display.ToUtf8String(), syntax.Bytes - retainedBacking);
        }

        static long UnaryBacking(ConditionalExpression expression)
        {
            var term = Assert.IsType<ConditionalExpression.Unary>(expression);
            return SpellingBackingBytes(Assert.IsType<SourceWordPart>(Assert.Single(term.Operand.Parts)).Source);
        }
    }

    [Theory]
    [InlineData("${item:-text}", "item:-text", true)]
    [InlineData("${item:-$'text'}", "item:-text", false)]
    [InlineData("${item:-$'te\\0suffix'}", "item:-te", false)]
    public void ParameterPayloadRetainsOnlyPublishedBacking(string text, string expected, bool borrowed)
    {
        var source = ShellSource.FromText(text);
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax };

        var status = BracedParameterScanner.ScanWithPayload(scan, source, 0, syntax, out _, out _, out var spelling,
            out _, out var error, out _, trackRenderedLines: false, BracedParameterScanner.LexicalQuotes.DoubleQuoted,
            resolveLateSubscripts: true, projectNameArithmetic: false, normalizeLegacyCaptures: false, out _, out _, out _);

        Assert.Equal(BracedParameterScanStatus.Found, status);
        Assert.Null(error);
        Assert.Equal(expected, spelling.Source.ToUtf8String());
        AssertSpellingCharge(source, spelling.Source, syntax, governor, borrowed, before: 0);
    }

    [Theory]
    [InlineData("printf 'word'", "printf 'word'", true)]
    [InlineData("printf $'word'", "printf 'word'", false)]
    [InlineData("printf $(( $'3' ))", "printf $(( '3' ))", false)]
    [InlineData("printf ${item:-$'text'}", "printf ${item:-'text'}", false)]
    [InlineData("printf ${item:-$'one'} ${item:-$'two'}", "printf ${item:-'one'} ${item:-'two'}", false)]
    public void AdjacentCaptureSpellingRetainsOnlyPublishedBacking(string text, string expected, bool borrowed)
    {
        var source = ShellSource.FromText(text);
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax };

        SourceSpelling spelling;
        ShellSource replay;
        using (var workspace = new MemoryCapacity(owner, 0))
            spelling = ShellSourceCursor.ReadAdjacentCaptureSpelling(scan, source, 0, source.Length,
                workspace, prepareReplay: true, out replay, out _, out _);

        Assert.Equal(expected, spelling.Source.ToUtf8String());
        if (borrowed)
            Assert.True(replay.IsEmpty);
        else
        {
            Assert.Equal(expected + ")", replay.ToUtf8String());
            Assert.Equal(replay[..^1].Bytes, spelling.Source.Bytes);
        }
        AssertSpellingCharge(source, spelling.Source, syntax, governor, borrowed, before: 0);
    }

    [Theory]
    [InlineData("3", true)]
    [InlineData("3", false)]
    [InlineData("\"3\"", false)]
    public void ArithmeticFallbackRetainsOnlyPublishedBacking(string word, bool authored)
    {
        var steps = string.Concat(Enumerable.Repeat(":; ", 8));
        var source = ShellSource.FromText("$(( $(case x in x) " + steps + "printf " + word + ";; esac) + 1 ))");
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax };
        var status = ArithmeticExpansionScanner.ScanShape(scan, source, 0, out var shape);
        Assert.Equal(ShellScanStatus.Complete, status);
        Assert.True(shape.ContainsCommandSubstitution);
        Assert.Null(shape.Failure);
        var before = syntax.Bytes;

        var result = ArithmeticExpansionScanner.ReadReachedArithmeticParentheses(scan, source, 0, shape.EndIndex,
            shape.ContainsCommandSubstitution, authored);

        Assert.False(result.Missing);
        var subshell = Assert.IsType<CommandSubstitutionSyntax.AdjacentSubshell>(result.Subshell);
        Assert.Contains("printf " + word, subshell.Source.ToUtf8String(), StringComparison.Ordinal);
        AssertSpellingCharge(source, subshell.Source, syntax, governor, authored, before);
    }

    private static void AssertSpellingCharge(ShellSource input, ShellSource result, MemoryCapacity syntax,
        MemoryGovernor governor, bool borrowed, long before)
    {
        Assert.Equal(borrowed, input.TryGetViewOffset(result, out _));
        Assert.True(MemoryMarshal.TryGetArray(result.Bytes, out var backing));
        var expected = borrowed ? 0 : MemoryCapacity.ArrayBackingBytes<byte>(backing.Array!.Length);
        Assert.Equal(expected, syntax.Bytes - before);
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
        syntax.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReachedParameterReadReleasesItsSpellingEdits(bool closed)
    {
        const string prefix = "${word:-$(printf x)";
        var source = ShellSource.FromText(closed ? prefix + "}" : prefix);
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var scan = new ShellScanContext { SyntaxMemory = syntax, ExtendedQuotesDisabled = true };

        var status = BracedParameterScanner.ScanExpansion(scan, source, 0, doubleQuoted: true,
            capturePayload: true, retainSelectorDocuments: false, out var end, out var payload,
            out var error, out _, out _, out var selector, out _);
        using var selectorDocuments = selector;

        Assert.Null(error);
        if (closed)
        {
            Assert.Equal(BracedParameterScanStatus.Found, status);
            Assert.Equal(source.Length - 1, end);
            Assert.Equal(source[2..end].Bytes, payload.Bytes);
        }
        else
        {
            Assert.Equal(BracedParameterScanStatus.Unterminated, status);
            Assert.True(payload.IsEmpty);
        }
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
    }

    [Fact]
    public void ReachedParameterReadOmitsUnusedCaptureProjection()
    {
        var source = ShellSource.FromText("${word:-$(printf x)}");
        var governor = new MemoryGovernor(64 * 1024);
        Assert.Equal(ObserveSyntaxBytes(doubleQuoted: false), ObserveSyntaxBytes(doubleQuoted: true));

        long ObserveSyntaxBytes(bool doubleQuoted)
        {
            using var owner = governor.CreateScope();
            using var syntax = new MemoryCapacity(owner, 0);
            var scan = new ShellScanContext { SyntaxMemory = syntax, ExtendedQuotesDisabled = true };
            var status = BracedParameterScanner.ScanExpansion(scan, source, 0, doubleQuoted,
                capturePayload: true, retainSelectorDocuments: false, out var end, out var payload,
                out var error, out _, out _, out var selector, out _);
            using var selectorDocuments = selector;

            Assert.Equal(BracedParameterScanStatus.Found, status);
            Assert.Equal(source.Length - 1, end);
            Assert.Null(error);
            Assert.Equal(source[2..end].Bytes, payload.Bytes);
            return syntax.Bytes;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task SelectorEchoAllowanceReturnsToWorkspaceBeforeOutput(int width)
    {
        var (bareBytes, bareEcho) = await ObserveAllowanceAsync(SelectorCapture);
        var (wrappedBytes, wrappedEcho) = await ObserveAllowanceAsync("\"" + SelectorCapture + "\"");
        Assert.Equal(bareBytes, wrappedBytes);
        Assert.Equal(string.Concat(Enumerable.Repeat("1\nI\n", width)), bareEcho);
        Assert.Equal(string.Concat(Enumerable.Repeat("1\nI\n", 5 * width)), wrappedEcho);

        async Task<(long Bytes, string Echo)> ObserveAllowanceAsync(string selector)
        {
            var args = string.Join(' ', Enumerable.Repeat("${#unknown[" + selector + "]}", width));
            var evaluation = new Eval(Parser.Parse("set -v; printf '<%s>' " + args + "; set +v\n"));
            var governor = new MemoryGovernor(1024 * 1024);
            using var owner = governor.CreateScope();
            evaluation.Memory.Budget = owner;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var echo = new StringBuilder();
            long? bytes = null;
            while (await evaluation.GetNextStep(deadline.Token) is { } step)
            {
                var write = Assert.IsType<WriteOperation>(step);
                try
                {
                    var content = Encoding.UTF8.GetString(write.Content.Span);
                    if (write.FileDescriptor == FileDescriptor.StdErr)
                        echo.Append(content);
                    else
                    {
                        Assert.Equal(FileDescriptor.StdOut, write.FileDescriptor);
                        Assert.Equal(string.Concat(Enumerable.Repeat("<0>", width)), content);
                        Assert.Null(bytes);
                        bytes = evaluation.Memory.Workspace.Bytes;
                    }
                }
                finally { write.SetResult(DescriptorWriteResult.Open); }
            }
            Assert.NotNull(bytes);
            Assert.Equal(0, evaluation.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return (bytes.Value, echo.ToString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenderedCaptureHandoffKeepsOneBufferCharge(bool indexUnits)
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var input = new RenderedCaptureInput(owner,
            indexUnits ? RenderedCaptureInput.Tracking.CommandUnits : RenderedCaptureInput.Tracking.None);
        input.Render(Parser.Parse("first=one\nsecond=two\n"), CancellationToken.None);
        var rendered = input.Source.Bytes;
        var before = governor.ReservedBytes;
        var peak = governor.PeakBytes;

        var source = input.DetachSource(owner);
        var retained = governor.ReservedBytes;

        Assert.True(rendered.Equals(source.Bytes), "The reader should borrow the same backing buffer.");
        Assert.InRange(retained, rendered.Length, before);
        Assert.Equal(indexUnits, retained < before);
        Assert.Equal(peak, governor.PeakBytes);
        input.Dispose();
        Assert.Equal(retained, governor.ReservedBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RenderedCaptureNormalizesQuietRangesAroundPhysicalDocumentLines(bool document, bool empty)
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var input = new RenderedCaptureInput(owner, RenderedCaptureInput.Tracking.Verbose);
        var writer = (ISubstitutionSpellingWriter)input;
        var start = writer.EnterSubstitution();
        Assert.True(input.TryAppend("$(first\n"u8));
        if (document)
        {
            var documentStart = input.Length;
            Assert.True(input.TryAppend("payload\r\nEOF\n"u8));
            input.RecordDocumentLines(documentStart);
        }
        var quietStart = input.Length;
        if (!empty)
            Assert.True(input.TryAppend("last)"u8));
        writer.LeaveSubstitution(start);
        Assert.True(input.TryAppend(" tail\r\n"u8));
        var quietEnd = input.Length;
        Assert.True(input.TryAppend("next\n"u8));

        input.Render(new ParsedScript([]), CancellationToken.None);

        Assert.False(input.Spelling.EscapedEof);
        if (empty)
            Assert.Null(input.Spelling.Omissions);
        else
        {
            var omissions = Assert.IsAssignableFrom<IReadOnlyList<Range>>(input.Spelling.Omissions);
            Assert.Equal(quietStart..quietEnd, Assert.Single(omissions));
            Assert.Equal("last) tail\r\n", input.Source[quietStart..quietEnd].ToUtf8String());
        }
        var retained = input.Source.Bytes;
        Assert.Equal(retained, input.DetachSource(owner).Bytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void CopyingASmallWordSliceStillRebasesBorrowedCaptureCoordinates()
    {
        var syntax = new CommandSubstitutionSyntax.Deferred(ShellSource.FromText(":"));
        SpellingCapture[] captures =
        [
            new(0, 1, syntax),
            new(3, 2, syntax),
            new(4, 2, syntax) { DocumentRead = CaptureDocumentRead.Selector },
            new(6, 2, syntax),
            new(7, 0, syntax) { DocumentRead = CaptureDocumentRead.QuotedSelector },
            new(8, 0, syntax),
        ];
        var original = new SourceWordPart(WordPartKind.Unquoted, ShellSource.FromText("0123456789ab"), memory: null)
        {
            SpellingCaptures = captures
        };

        var copy = original.Slice(3, 8, memory: null).Slice(1, 3, memory: null);

        Assert.Equal("456", copy.Source.ToUtf8String());
        Assert.False(original.Source.TryGetViewOffset(copy.Source, out _));
        Assert.Same(captures, copy.SpellingCaptures);
        Assert.False(copy.TryGetCaptureOffset(captures[0], out _));
        Assert.False(copy.TryGetCaptureOffset(captures[1], out _));
        Assert.True(copy.TryGetCaptureOffset(captures[2], out var first));
        Assert.Equal(0, first);
        Assert.False(copy.TryGetCaptureOffset(captures[3], out _));
        Assert.True(copy.TryGetCaptureOffset(captures[4], out var end));
        Assert.Equal(copy.Source.Length, end);
        Assert.False(copy.TryGetCaptureOffset(captures[5], out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedQuoteModeChangeReusesSyntaxPastTheLastPossibleMarker(bool markerInSuffix)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        using var owner = budget.CreateScope();
        await using var host = new TestHost { MemoryBudget = budget };
        bool? ownsParsedSuffix = null;
        host.BeforeAppend = (_, content, _) =>
        {
            if (content.Span.SequenceEqual("reached"u8))
                ownsParsedSuffix = scopes.Any(scope => scope.Depth > 1 && scope.OwnBytes >= PaddingBytes);
        };
        var operand = markerInSuffix ? "\"${unset:-$'marker'}\"" : "ordinary";
        var script = "before=\"${unset:-$'earlier'}\"\nshopt -u extquote\nprintf reached; : '" +
            new string('a', PaddingBytes) + "' " + operand + "\n";

        var result = await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("reached", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(markerInSuffix, ownsParsedSuffix);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("eval")]
    [InlineData("source")]
    [InlineData("import")]
    public async Task PublishedFunctionKeepsTheCompletedSyntaxReservation(string reader)
    {
        const string Definition = "probe(){ printf body; }\n";
        var input = Encoding.UTF8.GetBytes(Definition);
        var governor = new MemoryGovernor(1024 * 1024);
        long syntaxBytes;
        using (var parserOwner = governor.CreateScope())
        using (var syntax = new MemoryCapacity(parserOwner, 0))
        {
            var parser = new ShellScanContext { SyntaxMemory = syntax, ReadsCommandString = reader != "import" };
            if (reader == "import")
            {
                syntax.Grow(32L + input.Length);
                Assert.True(Parser.TryParseScript(input, parser, out _, out _));
            }
            else
                Assert.IsType<CommandUnitParseResult.Parsed>(Parser.TryParseCommandUnits(input, parser).First());
            syntaxBytes = syntax.Bytes;
        }

        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        using var owner = budget.CreateScope();
        await using var host = new TestHost { MemoryBudget = budget };
        if (reader == "source")
            host.AddFile("/fixture", Definition);
        var invocation = reader switch
        {
            "source" => "source /fixture; ",
            "eval" => "eval '" + Definition + "'; ",
            _ => "",
        };
        var evaluation = new Eval(Parser.Parse(invocation + "printf loaded; probe; unset -f probe"));
        if (reader == "import")
            evaluation.SetInheritedFunctions("bash", [new ExportedFunction(input)], imports: null);

        IMemoryReservation? retained = null;
        host.BeforeAppend = (_, content, _) =>
        {
            if (content.Span.SequenceEqual("loaded"u8))
                retained = Assert.Single(scopes.SelectMany(scope => scope.Reservations), item => item.Bytes == syntaxBytes);
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await new Engine().RunAsync(evaluation, host, owner, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("loadedbody", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.NotNull(retained);
        Assert.Equal(0, retained.Bytes);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task DeferredCaptureKeepsTheCompletedSyntaxThroughExecution()
    {
        const string Body = "printf body\n";
        var governor = new MemoryGovernor(1024 * 1024);
        long syntaxBytes;
        using (var parserOwner = governor.CreateScope())
        using (var syntax = new MemoryCapacity(parserOwner, 0))
        {
            var parser = new ShellScanContext { SyntaxMemory = syntax };
            Assert.True(Parser.TryParseScript(Encoding.UTF8.GetBytes(Body), parser, out _, out _));
            syntaxBytes = syntax.Bytes;
        }

        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        using var owner = budget.CreateScope();
        await using var host = new TestHost { MemoryBudget = budget };
        var capture = new Word([WordPart.FromText(WordPartKind.CommandSubstitutionQuoted, Body)]);
        var command = Assert.IsType<SimpleCommand>(Assert.Single(Parser.Parse("printf '%s'").Commands));
        var evaluation = new Eval(new ParsedScript([command with { Words = [.. command.Words, capture] }]));
        evaluation.Memory.Budget = owner;

        IMemoryReservation? retained = null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await evaluation.GetNextStep(deadline.Token) is { } operation)
        {
            if (operation is RunCapturedEvaluation)
                retained = Assert.Single(scopes.SelectMany(scope => scope.Reservations), item => item.Bytes == syntaxBytes);
            await ShellOperationDispatcher.DispatchAsync(operation, host, deadline.Token);
        }
        await evaluation.Completion;

        Assert.Equal(0, evaluation.LastExitCode);
        Assert.Equal("body", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.NotNull(retained);
        Assert.Equal(0, retained.Bytes);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(4096, false, false)]
    [InlineData(4096, false, true)]
    [InlineData(16384, false, true)]
    [InlineData(4096, true, true)]
    public async Task FragmentedSourceUsesItsParserBufferForImmutableWindows(int finalBytes, bool cancel, bool sizeKnown)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        using var owner = budget.CreateScope();
        var first = Records("value=prefix", 384);
        var middle = Records("value+=-middle", 64);
        await using var host = new WindowedSourceHost(first.Length, middle.Length)
            { MemoryBudget = budget, PreparedReadSizeKnown = sizeKnown };
        const string Definition = "probe(){ printf '%s' \"$value\" $'\\377\\r'; }\n#";
        host.AddFile("/a", first + middle + Definition + new string('x', finalBytes - Definition.Length - 1) + "\n");
        var sourceBytesAtRead = new List<long>();
        host.BeforeRead = () => sourceBytesAtRead.Add(SourceBackingBytes());
        var state = new Eval(Parser.Parse("source /a; probe; unset -f probe"));
        state.Memory.Budget = owner;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        host.BeforeReadBuffer = _ =>
        {
            if (cancel && host.ReadCallCount == 3)
                cancellation.Cancel();
        };
        var completion = state.EnsureRunning(cancellation.Token);
        var token = deadline.Token;
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep(token));
        await ShellOperationDispatcher.DispatchAsync(open, host, token);

        var read = Assert.IsType<ReadLineOperation>(await state.GetNextStep(token));
        var batch = Assert.IsType<RecordedScope>(read.DestinationBudget);
        var admissions = new List<long>();
        batch.ReservationAdmitted = admissions.Add;
        var dispatch = ShellOperationDispatcher.DispatchAsync(read, host, cancellation.Token);
        if (cancel)
        {
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
            Assert.Equal(cancellation.Token, canceled.CancellationToken);
        }
        else
            await dispatch;
        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep(token));
        var liveSourceBytes = SourceBackingBytes();
        await ShellOperationDispatcher.DispatchAsync(close, host, token);

        if (cancel)
        {
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(token));
            Assert.Equal(cancellation.Token, canceled.CancellationToken);
            Assert.False(state.Variables.ContainsKey("value"));
            ByteCaptureAssert.Empty(host.StandardOutput.Content);
        }
        else
        {
            var write = Assert.IsType<WriteOperation>(await state.GetNextStep(token));
            Assert.Equal<byte>([.. "prefix-middle"u8, 0xff, 13], write.Content.ToArray());
            await ShellOperationDispatcher.DispatchAsync(write, host, token);
            Assert.Null(await state.GetNextStep(token));
            await completion.WaitAsync(token);
            Assert.Equal(0, state.LastExitCode);
        }

        const int ParserCapacity = 64 * 1024;
        var inputBytes = first.Length + middle.Length + finalBytes;
        var initialCapacity = sizeKnown ? Math.Min(inputBytes, ParserCapacity) : ParserCapacity;
        var fits = inputBytes <= initialCapacity;
        Assert.Empty(admissions);
        Assert.Equal(new long[] { 0, initialCapacity, initialCapacity }, sourceBytesAtRead);
        var retained = fits ? initialCapacity : inputBytes;
        Assert.Equal(cancel ? 0 : retained, liveSourceBytes);
        Assert.Equal(3, host.ReadCallCount);
        Assert.Equal(0, host.OpenFileCount);
        Assert.DoesNotContain(scopes, scope => scope.OwnBytes >= first.Length);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);

        long SourceBackingBytes() => scopes.Where(scope => scope.OwnBytes >= first.Length).Sum(scope => scope.OwnBytes);

        static string Records(string assignment, int width) =>
            assignment + " #" + new string('x', width - assignment.Length - 3) + "\n"
            + string.Concat(Enumerable.Repeat("#" + new string('x', width - 2) + "\n", 127));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 4096)]
    [InlineData(false, 4096)]
    public async Task TerminalSourceWindowFillsTheParserBufferWithOneRead(bool terminated, int extraLines)
    {
        var governor = new MemoryGovernor(16 * 1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        using var owner = budget.CreateScope();
        await using var host = new TestHost { MemoryBudget = budget };
        var body = "probe(){ printf '%s' $'\\377\\r'; }\n" + string.Concat(Enumerable.Repeat("#\n", extraLines))
            + "#" + new string('x', PaddingBytes) + (terminated ? "\n" : "x");
        host.AddFile("/a", body);
        var beforeRead = 0L;
        host.BeforeRead = () => beforeRead = governor.ReservedBytes;
        var state = new Eval(Parser.Parse("source /a; probe; unset -f probe"));
        state.Memory.Budget = owner;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;

        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep(token));
        await ShellOperationDispatcher.DispatchAsync(open, host, token);
        var read = Assert.IsType<ReadLineOperation>(await state.GetNextStep(token));
        var batch = Assert.IsType<RecordedScope>(read.DestinationBudget);
        await ShellOperationDispatcher.DispatchAsync(read, host, token);
        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep(token));

        Assert.Equal(read.FileDescriptor, close.Descriptor);
        Assert.Equal(1, host.ReadCallCount);
        Assert.Equal(0, batch.OwnBytes);
        var source = Assert.Single(scopes, scope => scope.OwnBytes >= PaddingBytes);
        Assert.Equal(body.Length, source.OwnBytes);
        Assert.Equal(body.Length, governor.PeakBytes - beforeRead);
        await ShellOperationDispatcher.DispatchAsync(close, host, token);

        var write = Assert.IsType<WriteOperation>(await state.GetNextStep(token));
        Assert.True(write.FileDescriptor == FileDescriptor.StdOut, Encoding.UTF8.GetString(write.Content.Span));
        Assert.Equal(new byte[] { 0xff, 13 }, write.Content.ToArray());
        // The source owns its displayed path after the descriptor closes and while the function runs.
        Assert.Equal(body.Length + MemoryCapacity.ArrayBackingBytes<byte>("/a"u8.Length), source.OwnBytes);
        Assert.Equal(0, host.OpenFileCount);
        await ShellOperationDispatcher.DispatchAsync(write, host, token);
        Assert.Null(await state.GetNextStep(token));
        await state.Completion;
        Assert.Equal(0, state.LastExitCode);
        Assert.Equal(0, source.OwnBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    private sealed class WindowedSourceHost(int firstMaximum, int secondMaximum) : TestHost
    {
        public override ValueTask<DescriptorReadBuffer> ReadAsync(FileDescriptor descriptor, DescriptorReadRequest request,
            CancellationToken cancellationToken)
        {
            var maximum = ReadCallCount switch
            {
                0 => firstMaximum,
                1 => secondMaximum,
                _ => request.MaximumBytes,
            };
            return base.ReadAsync(descriptor, new DescriptorReadRequest(request.MinimumBytes, Math.Min(maximum, request.MaximumBytes)),
                cancellationToken);
        }
    }

    public static IEnumerable<object[]> Lifetimes()
    {
        var cases = new (string Name, string Script, string A, string B, string[] Marks, int[] Owners)[]
        {
            ("normalized conditional definition", "source /a; printf @loaded; f; unset -f f; printf @retired",
                "f(){ [[ $(printf x) == x # inert ]] $( '\n ]]; }", "", ["@loaded", "@retired"], [1, 0]),
            ("shared definitions", "source /a; printf @loaded; unset -f f; printf @one; g; unset -f g; printf @retired",
                "f(){ :; }; g(){ :; }", "", ["@loaded", "@one", "@retired"], [1, 1, 0]),
            ("active unset", "source /a; f; printf @retired",
                "f(){ unset -f f; printf @active; }", "", ["@active", "@retired"], [1, 0]),
            ("active eval replacement", "source /a; f; printf @retired; f",
                "f(){ eval 'f(){ :; }'; printf @active; }", "", ["@active", "@retired"], [1, 0]),
            ("active source replacement", "source /a; f; printf @remaining; f; unset -f f; printf @retired",
                "f(){ source /b; printf @active; }", "f(){ :; }", ["@active", "@remaining", "@retired"], [2, 1, 0]),
            ("nested definition from another source", "source /a; printf @loaded; source /b; printf @nested; g; unset -f g; printf @retired",
                "f(){ g(){ :; }; }", "f; unset -f f", ["@loaded", "@nested", "@retired"], [1, 1, 0]),
            ("nested definition through tested loop", "source /a; f; printf @nested; g; unset -f g; printf @retired",
                "f(){ unset -f f; while :; do if :; then g(){ :; }; fi; break; done; }", "", ["@nested", "@retired"], [1, 0]),
            ("eval owns separate syntax", "source /a; printf @retired; f",
                "eval 'f(){ :; }'", "", ["@retired"], [0]),
            ("unreached definition", "source /a; printf @retired",
                "if false; then f(){ :; }; fi", "", ["@retired"], [0]),
            ("subshell inherited namespace", "source /a; (unset -f f); printf @parent; f; unset -f f; printf @retired",
                "f(){ :; }", "", ["@parent", "@retired"], [1, 0]),
            ("subshell local namespace", "(source /a; printf @child); printf @retired",
                "f(){ :; }", "", ["@child", "@retired"], [1, 0]),
            ("unused capture namespace", "source /a; value=$(:); printf @parent; unset -f f; printf @retired",
                "f(){ :; }", "", ["@parent", "@retired"], [1, 0]),
            ("invoked capture namespace", "source /a; value=$(f); printf @parent; unset -f f; printf @retired",
                "f(){ printf x; }", "", ["@parent", "@retired"], [1, 0]),
            ("invoked pipeline namespace", "source /a; f | :; printf @parent; unset -f f; printf @retired",
                "f(){ :; }", "", ["@parent", "@retired"], [1, 0]),
            ("unset pipeline namespaces", "source /a; { unset -f f; } | { unset -f f; }; printf @parent; unset -f f; printf @retired",
                "f(){ :; }", "", ["@parent", "@retired"], [1, 0]),
            ("pipeline local namespace", "source /a | :; printf @retired",
                "f(){ :; }", "", ["@retired"], [0]),
            ("active syntax in pipeline", "source /a; f; printf @retired",
                "f(){ unset -f f; { g(){ :; }; printf @child >/marker; } | :; }", "", ["@child", "@retired"], [1, 0]),
            ("prefixed eval invocation", "prefix=1 source /a; prefix=2 eval 'f'; printf @retired",
                "f(){ unset -f f; printf @active; }", "", ["@active", "@retired"], [1, 0]),
            ("attribute copies and readonly refusal", "source /a; export -f f; printf @exported; export -nf f; printf @ordinary; readonly -f f; source /a 2>/errors; printf @readonly",
                "f(){ :; }", "", ["@exported", "@ordinary", "@readonly"], [1, 1, 1]),
            ("return after publication", "source /a || :; printf @loaded; f; unset -f f; printf @retired",
                "f(){ :; }; return 7", "", ["@loaded", "@retired"], [1, 0]),
            ("late syntax after publication", "source /a 2>/errors || :; printf @loaded; f; unset -f f; printf @retired",
                "f(){ :; }\n(\n", "", ["@loaded", "@retired"], [1, 0])
        };
        foreach (var prepared in new[] { false, true })
        foreach (var sample in cases)
            yield return [prepared, sample.Name, sample.Script, sample.A, sample.B, sample.Marks, sample.Owners];
    }

    [Theory]
    [MemberData(nameof(Lifetimes))]
    public async Task SourceReservationsFollowLiveSyntax(
        bool prepared, string name, string script, string a, string b, string[] marks, int[] owners)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        await using var host = new TestHost { MemoryBudget = budget };
        host.AddFile("/a", a + "\n#" + new string('a', PaddingBytes) + "\n");
        if (b.Length > 0) host.AddFile("/b", b + "\n#" + new string('b', 2 * PaddingBytes) + "\n");
        var snapshots = new ConcurrentDictionary<string, long[]>();
        host.BeforeAppend = (_, content, _) =>
        {
            if (!content.IsEmpty && content.Span[0] == (byte)'@')
                snapshots[System.Text.Encoding.ASCII.GetString(content.Span)] = scopes
                    .Where(s => s.Depth > 1 && s.OwnBytes >= PaddingBytes)
                    .Select(s => s.OwnBytes).Order().ToArray();
        };
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var owner = budget.CreateScope();

        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, cancel.Token)
            : await BashScript.RunAsync(host, script, Evaluation.EvaluationOptions.Default, cancel.Token);

        Assert.Equal(0, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(marks.Length, snapshots.Count);
        for (var index = 0; index < marks.Length; index++)
        {
            Assert.True(snapshots.TryGetValue(marks[index], out var live), name + ": " + marks[index]);
            Assert.Equal(owners[index], live.Length);
        }
        if (name == "nested definition from another source")
            Assert.Equal(snapshots["@loaded"], snapshots["@nested"]);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("slice")]
    [InlineData("joined")]
    public async Task EvalRetainsOnlyAdmittedSourceUntilFunctionRetirement(string form)
    {
        const string definition = "f(){ printf active; }\n#";
        const int sourceLength = PaddingBytes + 1;
        var multipleOperands = form == "joined";
        var payload = new string('x', sourceLength - definition.Length - (multipleOperands ? 2 : 0));
        var evalOperands = multipleOperands ? """ "$definition" '' "$payload" """ : """ "$script" """;
        var evaluation = new Eval(Parser.Parse("eval --" + evalOperands
            + "; unset script definition payload; printf loaded; f; unset -f f; printf retired"));
        if (multipleOperands)
        {
            evaluation.SetVariable("definition", ShellValue.FromText(definition));
            evaluation.SetVariable("payload", ShellValue.FromText(payload));
        }
        else if (form == "slice")
        {
            const int offset = 64;
            var backing = new byte[sourceLength + 2 * offset];
            Encoding.UTF8.GetBytes(definition + payload, backing.AsSpan(offset, sourceLength));
            evaluation.SetVariable("script", ShellValue.FromBytes(backing.AsMemory(offset, sourceLength)));
        }
        else
            evaluation.SetVariable("script", ShellValue.FromText(definition + payload));

        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        using var owner = budget.CreateScope();
        await using var host = new TestHost { MemoryBudget = budget };
        var observed = new List<long>();
        host.BeforeAppend = (_, _, _) => observed.Add(scopes.Where(scope => scope.Depth > 1 && scope.OwnBytes >= sourceLength)
            .Sum(scope => scope.OwnBytes));

        var result = await new Engine().RunAsync(evaluation, host, owner, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("loadedactiveretired", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(new long[] { sourceLength, sourceLength, 0 }, observed);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, "plain")]
    [InlineData(true, "plain")]
    [InlineData(false, "replace")]
    [InlineData(true, "replace")]
    [InlineData(false, "unset")]
    [InlineData(true, "unset")]
    [InlineData(false, "eval")]
    [InlineData(true, "eval")]
    [InlineData(false, "eval-unset")]
    [InlineData(true, "eval-unset")]
    [InlineData(false, "subshell")]
    [InlineData(true, "subshell")]
    public async Task RepeatedSourcesReuseTheSharedAllowance(bool prepared, string kind)
    {
        var body = kind switch
        {
            "plain" => ":",
            "replace" or "subshell" => "f(){ :; }",
            "unset" => "f(){ :; }; unset -f f",
            "eval" => "eval 'f(){ :; }'",
            "eval-unset" => "eval 'f(){ :; }; unset -f f'",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var governor = new MemoryGovernor(65536);
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/unit", body + "\n#" + new string('a', 2048) + "\n");
        var invocation = kind == "subshell" ? "(source /unit)" : "source /unit";
        var script = $"i=0; while ((i<128)); do {invocation} || break; ((i+=1)); done; unset -f f; printf '%s' \"$i\"";
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var owner = governor.CreateScope();

        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, cancel.Token)
            : await BashScript.RunAsync(host, script, Evaluation.EvaluationOptions.Default, cancel.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("128", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task ActiveSourceSurvivesPendingWorkAndCancellation(bool prepared, bool close, bool cancel)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        await using var host = new PendingHost(close, "pending"u8.ToArray()) { MemoryBudget = budget };
        host.AddFile("/a", "f(){ unset -f f; printf pending; }\n#" + new string('a', PaddingBytes) + "\n");
        const string Script = "source /a; f >/out; :";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var owner = budget.CreateScope();
        var running = prepared
            ? new Engine().RunAsync(new Eval(Parser.Parse(Script)), host, owner, cancellation.Token)
            : BashScript.RunAsync(host, Script, Evaluation.EvaluationOptions.Default, cancellation.Token);
        try
        {
            await host.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(scopes, s => s.Depth > 1 && s.OwnBytes >= PaddingBytes);
            if (cancel)
            {
                cancellation.Cancel();
                Assert.False(running.IsCompleted);
                Assert.Single(scopes, s => s.Depth > 1 && s.OwnBytes >= PaddingBytes);
            }
        }
        finally
        {
            host.Release.TrySetResult();
            if (cancel)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await running);
            else
                Assert.Equal(0, (await running).ExitCode);
        }
        Assert.DoesNotContain(scopes, s => s.Depth > 1 && s.OwnBytes >= PaddingBytes);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerboseKeepsTheLoadedSourceThroughACanceledWrite(bool prepared)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        var body = "#" + new string('a', PaddingBytes) + "\nprintf unreached\n";
        await using var host = new PendingHost(close: false, Encoding.UTF8.GetBytes(body)) { MemoryBudget = budget };
        host.AddFile("/child", body);
        const string script = "set -v; . ./child";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var owner = budget.CreateScope();
        var running = prepared
            ? new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, cancellation.Token)
            : BashScript.RunAsync(host, script, Evaluation.EvaluationOptions.Default, cancellation.Token);
        try
        {
            await host.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var admitted = Assert.Single(scopes, scope => scope.Depth > 1 && scope.OwnBytes >= PaddingBytes);
            cancellation.Cancel();
            Assert.False(running.IsCompleted);
            Assert.True(admitted.OwnBytes >= PaddingBytes);
        }
        finally
        {
            host.Release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await running);
        }

        Assert.DoesNotContain(scopes, scope => scope.Depth > 1 && scope.OwnBytes >= PaddingBytes);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChildBorrowsTheActiveSourceThroughACanceledCallerWrite(bool prepared)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        await using var host = new PendingHost(close: false, "0 source\n"u8.ToArray()) { MemoryBudget = budget };
        host.AddFile("/a", "(caller >/out)\n#" + new string('a', PaddingBytes) + "\n");
        const string Script = "source /a";
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var owner = budget.CreateScope();
        var running = prepared
            ? new Engine().RunAsync(new Eval(Parser.Parse(Script)), host, owner, cancellation.Token)
            : BashScript.RunAsync(host, Script, Evaluation.EvaluationOptions.Default, cancellation.Token);
        try
        {
            await host.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var active = Assert.Single(scopes, scope => scope.Depth > 1 && scope.OwnBytes >= PaddingBytes);
            cancellation.Cancel();
            Assert.False(running.IsCompleted);
            Assert.True(active.OwnBytes >= PaddingBytes);
        }
        finally
        {
            host.Release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await running);
        }

        Assert.DoesNotContain(scopes, scope => scope.Depth > 1 && scope.OwnBytes >= PaddingBytes);
        Assert.Equal(0, host.OpenFileCount);
        // A prepared evaluation can leave retained values with its supplied owner.
        Assert.Equal(prepared ? Assert.IsType<RecordedScope>(owner).OwnBytes : 0L, governor.ReservedBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedNestedDispatchRetiresUndispatchedNamespaces(bool capture)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        await using var host = new TestHost { MemoryBudget = budget };
        host.AddFile("/a", "f(){ :; }\n#" + new string('a', PaddingBytes) + "\n");
        using var owner = budget.CreateScope();
        var command = capture ? "value=$(f)" : "f | :";
        var evaluation = new Eval(Parser.Parse($"source /a; {command}; unset -f f"));
        evaluation.Memory.Budget = owner;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var refused = false;
        while (await evaluation.GetNextStep(cancel.Token) is { } operation)
        {
            if (operation is RunPipelineEvaluations pipeline)
            {
                Assert.False(capture);
                Assert.All(pipeline.Stages, stage => Assert.False(stage.Evaluation.HasStarted));
                foreach (var stage in pipeline.Stages)
                    foreach (var descriptor in stage.DescriptorsToClose)
                        Assert.Null(await host.CloseDescriptorAsync(descriptor));
                operation.ClaimExecution();
                Assert.True(pipeline.TrySetException(new MemoryBudgetExceededException()));
                refused = true;
            }
            else if (operation is RunCapturedEvaluation captured)
            {
                Assert.True(capture);
                Assert.False(captured.Stage.Evaluation.HasStarted);
                foreach (var descriptor in captured.Stage.DescriptorsToClose)
                    Assert.Null(await host.CloseDescriptorAsync(descriptor));
                operation.ClaimExecution();
                Assert.True(captured.TrySetException(new MemoryBudgetExceededException()));
                refused = true;
            }
            else
                await ShellOperationDispatcher.DispatchAsync(operation, host, cancel.Token);
        }
        await evaluation.Completion;

        Assert.True(refused);
        Assert.Contains("shared memory budget exhausted", host.StandardError.TextContent);
        Assert.DoesNotContain(scopes, s => s.Depth > 1 && s.OwnBytes >= PaddingBytes);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task RefusedPipelinePreparationClosesBothEndsAndRetiresTheSourceBeforeCallerDisposal()
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        await using var host = new TestHost();
        host.AddFile("/a", "f(){ printf unexpected; }\n#" + new string('a', PaddingBytes) + "\n");
        using var owner = budget.CreateScope();
        var evaluation = new Eval(Parser.Parse("source /a; f | :; status=$?; unset -f f; printf '%s' \"$status\""));
        evaluation.Memory.Budget = owner;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        IMemoryReservation? hold = null;
        var endpoints = new HashSet<FileDescriptor>();
        var closed = new HashSet<FileDescriptor>();
        try
        {
            while (await evaluation.GetNextStep(deadline.Token) is { } operation)
            {
                Assert.IsNotType<RunPipelineEvaluations>(operation);
                if (operation is CreatePipeOperation create)
                {
                    Assert.Empty(endpoints);
                    Assert.Single(scopes, scope => scope.Depth > 1 && scope.OwnBytes >= PaddingBytes);
                    var result = await host.CreatePipeAsync(deadline.Token, deadline.Token);
                    var pipe = Assert.IsType<PipeDescriptors>(result.Descriptors);
                    endpoints.Add(pipe.Read);
                    endpoints.Add(pipe.Write);
                    // At the pending pipe operation the evaluator has finished its prior admissions.
                    // Refuse the next preparation growth while giving the host its ordinary budget.
                    evaluation.Memory.ReleaseUnusedCapacity();
                    hold = governor.Reserve(governor.LimitBytes - governor.ReservedBytes);
                    create.ClaimExecution();
                    create.SetResult(result);
                    continue;
                }
                if (operation is CloseDescriptorOperation close && endpoints.Contains(close.Descriptor))
                {
                    Assert.True(closed.Add(close.Descriptor));
                    Assert.Single(scopes, scope => scope.Depth > 1 && scope.OwnBytes >= PaddingBytes);
                    if (closed.Count == endpoints.Count)
                        hold?.Dispose();
                }
                await ShellOperationDispatcher.DispatchAsync(operation, host, deadline.Token);
            }
            await evaluation.Completion;
        }
        finally { hold?.Dispose(); }

        Assert.Equal(2, endpoints.Count);
        Assert.True(endpoints.SetEquals(closed));
        Assert.Equal("1", host.StandardOutput.TextContent);
        Assert.Contains("shared memory budget exhausted", host.StandardError.TextContent);
        Assert.DoesNotContain(scopes, scope => scope.Depth > 1 && scope.OwnBytes >= PaddingBytes);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparedRootRetainsOnlySourceOwnersNeededBySurvivingDefinitions(bool trap)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        await using var host = new TestHost { MemoryBudget = budget };
        var body = trap ? "f(){ unset -f f; trap 'g(){ :; }' EXIT; exit; }" : "f(){ :; }";
        host.AddFile("/a", body + "\n#" + new string('a', PaddingBytes) + "\n");
        using var owner = budget.CreateScope();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var result = await new Engine().RunAsync(new Eval(Parser.Parse(trap ? "source /a; f" : "source /a")),
            host, owner, cancel.Token);

        Assert.Equal(0, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(trap ? 0 : 1, scopes.Count(s => s.Depth > 1 && s.OwnBytes >= PaddingBytes));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("type", null)]
    [InlineData("type -a", null)]
    [InlineData("type -t", "function\nfile\n")]
    [InlineData("type -at", "function\nfile\nfile\n")]
    [InlineData("type -p", "/bin/other\n")]
    [InlineData("command -v", "f\n/bin/other\n")]
    public async Task CommandQueryKeepsTheSelectedOutputAcrossHostLookup(string query, string? expectedOutput)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        var evaluation = new Eval(Parser.Parse($"source /a; {query} f other; unset -f f"));
        var replacement = Assert.IsType<FunctionDefinition>(Assert.Single(Parser.Parse("f(){ printf new; }").Commands));
        var liveAtLookup = -1;
        var liveAtWrite = -1;
        await using var host = new LookupHost(() =>
        {
            evaluation.SetExportedFunction(replacement);
            liveAtLookup = scopes.Count(s => s.Depth > 1 && s.OwnBytes >= PaddingBytes);
        }, () => liveAtWrite = scopes.Count(s => s.Depth > 1 && s.OwnBytes >= PaddingBytes)) { MemoryBudget = budget };
        host.AddFile("/a", "f(){ printf old; }\n#" + new string('a', PaddingBytes) + "\n");
        using var owner = budget.CreateScope();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var result = await new Engine().RunAsync(evaluation, host, owner, cancel.Token);

        Assert.Equal(0, result.ExitCode);
        var stdout = host.GetOutput(FileDescriptor.StdOut);
        if (expectedOutput == null)
        {
            Assert.Equal(1, liveAtLookup);
            Assert.Equal(1, liveAtWrite);
            Assert.Contains("old", stdout);
            Assert.DoesNotContain("new", stdout);
        }
        else
        {
            Assert.Equal(0, liveAtLookup);
            Assert.Equal(0, liveAtWrite);
            Assert.Equal(expectedOutput, stdout);
        }
        Assert.Empty(host.GetOutput(FileDescriptor.StdErr));
        Assert.DoesNotContain(scopes, s => s.Depth > 1 && s.OwnBytes >= PaddingBytes);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("export -f a", "-Fx", "declare -fx a\ndeclare -fx z\n")]
    [InlineData("readonly -f a z", "-Fr", "declare -fr a\n")]
    public async Task FunctionListingChecksReachedAttributesAfterHostWrites(string attributes, string filter, string expected)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var scopes = new ConcurrentBag<RecordedScope>();
        var budget = new RecordingBudget(governor, depth: 0, scopes);
        var evaluation = new Eval(Parser.Parse($"a(){{ :; }}\nsource /definitions\n{attributes}\ndeclare {filter}\n"));
        var replacement = Assert.IsType<FunctionDefinition>(Assert.Single(Parser.Parse("z(){ :; }").Commands));
        var inserted = Assert.IsType<FunctionDefinition>(Assert.Single(Parser.Parse("b(){ :; }").Commands));
        await using var host = new TestHost { MemoryBudget = budget };
        host.AddFile("/definitions", "z(){ :; }\n#" + new string('z', PaddingBytes) + "\n");
        using var owner = budget.CreateScope();
        var updated = false;
        host.BeforeAppend = (descriptor, _, _) =>
        {
            if (descriptor != FileDescriptor.StdOut || updated)
                return;
            updated = true;
            Assert.Single(scopes, scope => scope.Depth > 1 && scope.OwnBytes >= PaddingBytes);
            evaluation.SetExportedFunction(replacement);
            evaluation.SetExportedFunction(inserted);
            Assert.DoesNotContain(scopes, scope => scope.Depth > 1 && scope.OwnBytes >= PaddingBytes);
        };
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var result = await new Engine().RunAsync(evaluation, host, owner, cancel.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.True(updated);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    private sealed class LookupHost(Action lookup, Action beforeWrite) : MockFileSystem
    {
        public override Task<IReadOnlyList<CommandLookupResult>> ResolveCommandsAsync(
            IReadOnlyList<string> names, ShellPath directory,
            IReadOnlyList<EnvironmentVariable> environment, CancellationToken cancellationToken)
        {
            lookup();
            return Task.FromResult<IReadOnlyList<CommandLookupResult>>(names
                .Select(name => (CommandLookupResult)new CommandLookupResult.Found("/bin/" + name)).ToArray());
        }

        public override ValueTask<DescriptorWriteResult> WriteAsync(
            FileDescriptor descriptor, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            if (descriptor == FileDescriptor.StdOut)
                beforeWrite();
            return base.WriteAsync(descriptor, content, cancellationToken);
        }
    }

    private sealed class PendingHost(bool close, ReadOnlyMemory<byte> marker) : MockFileSystem
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private FileDescriptor? _output;

        public override async ValueTask<DescriptorWriteResult> WriteAsync(
            FileDescriptor descriptor, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            if (content.Span.SequenceEqual(marker.Span))
            {
                _output = descriptor;
                if (!close)
                {
                    Started.TrySetResult();
                    await Release.Task.ConfigureAwait(false);
                }
            }
            // Completion consumes the borrowed payload even when cancellation arrived meanwhile.
            return await base.WriteAsync(descriptor, content, CancellationToken.None).ConfigureAwait(false);
        }

        public override async Task<OperationError?> CloseDescriptorAsync(FileDescriptor descriptor)
        {
            if (close && descriptor == _output)
            {
                Started.TrySetResult();
                await Release.Task.ConfigureAwait(false);
            }
            return await base.CloseDescriptorAsync(descriptor).ConfigureAwait(false);
        }
    }

    // Observe actual budget owners, not evaluator fields or GC reachability. Host effects
    // keep their own allowance; the large child admissions here are the synthetic sources.
    private class RecordingBudget(IMemoryBudget inner, int depth, ConcurrentBag<RecordedScope> scopes) : IMemoryBudget
    {
        private readonly ConcurrentBag<IMemoryReservation> _reservations = [];
        public int Depth => depth;
        public IEnumerable<IMemoryReservation> Reservations => _reservations;
        public long OwnBytes => _reservations.Sum(r => r.Bytes);
        public Action<long>? ReservationAdmitted { get; set; }
        public IMemoryScope CreateScope()
        {
            var scope = new RecordedScope(inner.CreateScope(), depth + 1, scopes);
            scopes.Add(scope);
            return scope;
        }
        public bool TryReserve(long bytes, [NotNullWhen(true)] out IMemoryReservation? reservation)
        {
            if (!inner.TryReserve(bytes, out reservation)) return false;
            _reservations.Add(reservation);
            ReservationAdmitted?.Invoke(bytes);
            return true;
        }
    }

    private sealed class RecordedScope(IMemoryScope inner, int depth, ConcurrentBag<RecordedScope> scopes)
        : RecordingBudget(inner, depth, scopes), IMemoryScope
    {
        public void Dispose() => inner.Dispose();
    }
}
