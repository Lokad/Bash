using System.Text;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class ParserHereDocumentTests
{
    private const string TwoDocuments = "{\ncat <<LEFT\nleft\nLEFT\ncat <<RIGHT\nright\nRIGHT\n}\n";

    [Theory]
    [InlineData(WordPartKind.Unquoted, true)]
    [InlineData(WordPartKind.SingleQuoted, false)]
    [InlineData(WordPartKind.DoubleQuoted, false)]
    public void SinglePartDelimiterRetainsItsBytesAndQuotePolicy(WordPartKind kind, bool expands)
    {
        var source = ShellSource.FromBytes(new byte[] { 0xff, (byte)'\r' });
        var word = new Word([WordPart.FromSource(kind, source)]);

        var delimiter = HereDocumentReader.GetHereDocumentDelimiter(word, memory: null, out var allowExpansion, out var scratch);

        Assert.Null(scratch);
        Assert.True(delimiter.Bytes.Equals(source.Bytes));
        Assert.Equal(expands, allowExpansion);
    }

    [Fact]
    public void MultipartDelimiterCombinesBytesAndKeepsQuoteProtection()
    {
        var literal = WordPart.FromValue(WordPartKind.Escaped, ShellValue.FromBytes(new byte[] { 0xff }));
        var word = new Word([WordPart.FromText(WordPartKind.Unquoted, "E"), literal]);

        var delimiter = HereDocumentReader.GetHereDocumentDelimiter(word, memory: null, out var allowExpansion, out var scratch);
        using var joined = scratch;

        Assert.NotNull(joined);
        Assert.Equal(new byte[] { (byte)'E', 0xff }, delimiter.Bytes.ToArray());
        Assert.False(allowExpansion);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void MultipartDelimiterChargeSurvivesOnlyWhenPublishedInAWarning(bool matched, bool allowsEof)
    {
        byte[] delimiter = [(byte)'E', 0xff, (byte)'\r'];
        byte[] input = matched ? [.. "body\n"u8, .. delimiter, (byte)'\n'] : "body\n"u8.ToArray();
        var borrowed = new Word([WordPart.FromValue(WordPartKind.SingleQuoted, ShellValue.FromBytes(delimiter))]);
        var multipart = new Word([WordPart.FromText(WordPartKind.Unquoted, "E"),
            WordPart.FromValue(WordPartKind.Escaped, ShellValue.FromBytes(delimiter.AsMemory(1)))]);

        var borrowedBytes = Read(borrowed);
        var multipartBytes = Read(multipart);

        Assert.Equal(allowsEof ? MemoryCapacity.ArrayBackingBytes<byte>(16) : 0, multipartBytes - borrowedBytes);

        long Read(Word word)
        {
            var governor = new MemoryGovernor(64 * 1024);
            using var memory = new MemoryCapacity(governor, 0);
            var tokenizer = new Tokenizer(ShellSource.FromBytes(input), 0, new ShellScanContext { SyntaxMemory = memory })
            {
                AllowEofHereDocuments = allowsEof
            };
            var reader = new HereDocumentReader();
            reader.Enqueue(new Redirection(RedirectionKind.HereDocument, null, word, "", null));

            Assert.Equal(matched || allowsEof, reader.TryReadBodies(tokenizer, out var lineFeeds));
            Assert.Equal(matched ? 2 : 1, lineFeeds);
            if (allowsEof)
                Assert.Equal(delimiter, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<HereDocumentWarning>>(reader.TakeWarnings())).Delimiter.Bytes.ToArray());
            else
                Assert.Null(reader.Warnings);
            return memory.Bytes;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneratedVerboseDelimiterOwnsScratchOnlyThroughItsWrite(bool downstreamClosed)
    {
        byte[] bytes = [(byte)'E', 0xff, (byte)'\r'];
        var delimiter = new Word([WordPart.FromText(WordPartKind.Unquoted, "E"),
            WordPart.FromValue(WordPartKind.Escaped, ShellValue.FromBytes(bytes.AsMemory(1)))]);
        var body = new Word([WordPart.FromText(WordPartKind.SingleQuoted, "body\n")]);
        var document = new Redirection(RedirectionKind.HereDocument, null, body, "", delimiter);
        var script = new ParsedScript([new SimpleCommand([], [], [document], SimpleCommand.NoDeclarationAssignments)])
        {
            HasHereDocuments = true
        };
        var capture = new CommandSubstitutionSyntax.Parsed(default, script, SubstitutionSyntaxFailure.None,
            preserveAdjacentOpening: false);
        var evaluation = new Eval(new ParsedScript([]), EvaluationOptions.Default, EvaluationDescriptorSetup.Standard,
            "bash", [], ShellValue.FromText("bash"), [], ShellOptions.Default | ShellOption.Verbose, commandString: false);
        using var budget = new MemoryGovernor(64 * 1024).CreateScope();
        evaluation.Memory.Budget = budget;
        var scope = new ScopedEvaluation(evaluation, Variables.CreateEmpty(), default);
        using var command = evaluation.Memory.BeginCommand(scope);
        var writes = new List<(FileDescriptor Descriptor, byte[] Bytes, long WorkspaceBytes)>();
        var delimiterWrite = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        evaluation.EngineWrite = (descriptor, content) =>
        {
            writes.Add((descriptor, content.ToArray(), evaluation.Memory.Workspace.Bytes));
            return writes.Count == 2 ? new ValueTask<DescriptorWriteResult>(delimiterWrite.Task)
                : ValueTask.FromResult(DescriptorWriteResult.Open);
        };

        var echo = evaluation.EchoCaptureDocumentsAsync(capture);
        try
        {
            Assert.False(echo.IsCompleted);
            Assert.Equal(2, writes.Count);
            Assert.Equal("body\n"u8.ToArray(), writes[0].Bytes);
            Assert.Equal(bytes, writes[1].Bytes);
            Assert.Equal(MemoryCapacity.ArrayBackingBytes<byte>(16), writes[1].WorkspaceBytes - writes[0].WorkspaceBytes);
        }
        finally
        {
            delimiterWrite.SetResult(downstreamClosed ? DescriptorWriteResult.Closed : DescriptorWriteResult.Open);
            await echo;
        }

        Assert.Equal(writes[0].WorkspaceBytes, evaluation.Memory.Workspace.Bytes);
        Assert.Equal(downstreamClosed ? 2 : 3, writes.Count);
        Assert.All(writes, write => Assert.Equal(FileDescriptor.StdErr, write.Descriptor));
        if (!downstreamClosed)
        {
            Assert.Equal("\n"u8.ToArray(), writes[2].Bytes);
            Assert.Equal(writes[0].WorkspaceBytes, writes[2].WorkspaceBytes);
        }
    }

    [Fact]
    public void MissingDelimiterFormattingPreservesTheAdmittedSuffixBytes()
    {
        using var memory = new MemoryCapacity(new MemoryGovernor(256), 0);
        var suffix = ShellSource.FromBytes(new byte[] { 0xff, (byte)'\r', (byte)'\n' });

        var message = BraceExpansionFailureWordPart.FormatMissingDelimiter(suffix, (byte)'`', memory);

        byte[] expected = [.. "no closing \"`\" in "u8, 0xff, (byte)'\r', (byte)'\n'];
        Assert.Equal(expected, message.Bytes.ToArray());
        Assert.True(memory.Bytes >= expected.Length);
    }

    [Theory]
    [InlineData("cat <<END\n", "END\n")]
    [InlineData("cat <<-END\n", "\tEND\n")]
    [InlineData("cat <<'END'\n", "END")]
    public void ContiguousBodyRetainsItsExactSourceSlice(string header, string closing)
    {
        byte[] bytes = [.. Encoding.ASCII.GetBytes(header), 0xff, (byte)'\r', (byte)'\n',
            .. Encoding.ASCII.GetBytes(closing)];
        var script = Parser.Parse(bytes);
        var command = Assert.IsType<SimpleCommand>(Assert.Single(script.Commands));
        var body = Assert.Single(Assert.Single(command.Redirections).Target.Parts).GetUnexpandedValue();

        Assert.True(body.Bytes.Equals((ReadOnlyMemory<byte>)bytes.AsMemory(header.Length, 3)));
    }

    [Theory]
    [InlineData("a\\\nb\nE\\\nND\ntail", true, false, true, "ab\n", 4)]
    [InlineData("a\\\nb\nEND", false, false, true, "a\\\nb\n", 2)]
    [InlineData("\ta\r\n\tEND\n", true, true, true, "a\r\n", 2)]
    [InlineData("\\\n", true, false, false, "", 1)]
    [InlineData("body", true, false, false, "body\n", 0)]
    [InlineData("", true, false, false, "", 0)]
    public void BodyReaderReportsPhysicalLineFeedsIndependentlyOfTheCollectedText(
        string source, bool joinContinuations, bool stripTabs, bool matched, string text, int lineFeeds)
    {
        var tokenizer = new Tokenizer(ShellSource.FromText(source)) { AllowEofHereDocuments = true };

        Assert.Equal(matched, tokenizer.TryReadHereDocument(ShellSource.FromText("END"), stripTabs, joinContinuations,
            out var body, out _, out var consumedLineFeeds));
        Assert.Equal(text, body.ToUtf8String());
        Assert.Equal(lineFeeds, consumedLineFeeds);
    }

    [Theory]
    [InlineData("$(printf 'END')", "$(printf 'END')", true)]
    [InlineData("\"$(printf \"END\")\"", "$(printf END)", false)]
    [InlineData("''$(printf 'END')", "$(printf END)", false)]
    [InlineData("`printf 'END'`", "`printf 'END'`", true)]
    [InlineData("`printf 'E\\\nND'`", "`printf 'END'`", true)]
    [InlineData("${x:-\"END END\"}", "${x:-\"END END\"}", true)]
    [InlineData("${x:-'END'}''", "${x:-END}", false)]
    [InlineData("$((1 + \"2\"))", "$((1 + \"2\"))", true)]
    [InlineData("$[1 + 2]", "$[1 + 2]", true)]
    [InlineData("$'pre\\x2d'$(printf 'END')", "pre-$(printf END)", false)]
    [InlineData("$(printf $'E\\x4eD')", "$(printf 'END')", true)]
    [InlineData("$(printf \"$(printf E\\\nND)\")", "$(printf \"$(printf END)\")", true)]
    [InlineData("$\\\n(printf END)", "$(printf END)", true)]
    public void StructuredDelimiterKeepsSpellingAndBodyPolicy(string spelling, string closing, bool expands)
    {
        var script = Parser.Parse("cat <<" + spelling + "\n$value\n" + closing + "\nprintf tail\n");
        var commands = Assert.IsType<ListCommand>(Assert.Single(script.Commands));
        var command = Assert.IsType<SimpleCommand>(commands.Left);
        var tail = Assert.IsType<SimpleCommand>(commands.Right);
        Assert.Equal("tail", Assert.Single(tail.Words[1].Parts).GetUtf8Text());
        var redirection = Assert.Single(command.Redirections);
        Assert.NotNull(redirection.HereDocumentDelimiter);
        var syntax = Assert.IsType<HereDocumentDelimiterSyntax>(redirection.DelimiterSyntax);
        Assert.Equal(spelling, syntax.Spelling.ToUtf8String());
        Assert.Equal(closing, syntax.Value.ToUtf8String());
        Assert.Equal(expands, syntax.AllowsExpansion);
        var body = Assert.Single(redirection.Target.Parts);
        Assert.Equal(expands ? WordPartKind.HereDocument : WordPartKind.SingleQuoted, body.Kind);
        Assert.Equal("$value\n", body.GetUtf8Text());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void JoinedDelimiterKeepsFollowingErrorsAtTheirPhysicalOffset(bool bytes)
    {
        const string Source = "cat <<END\nπ\nE\\\nND\n)";
        SyntaxError? error;
        if (bytes)
        {
            var source = System.Text.Encoding.UTF8.GetBytes(Source);
            Assert.False(Parser.TryParse(source, out _, out error));
            Assert.NotNull(error);
            Assert.Equal(source.Length - 1, error.Offset);
        }
        else
        {
            Assert.False(Parser.TryParse(Source, out _, out error));
            Assert.NotNull(error);
            Assert.Equal(Source.Length - 1, error.Offset);
        }
        Assert.Contains("Unexpected token", error.Message);
    }

    [Theory]
    [InlineData("time cat <<END\nbody\nEND\n", false)]
    [InlineData("time -p cat <<END\nbody\nEND\n", true)]
    public void CompletingTimedBodiesRetainsTheWrapperAndProvisionalDelimiter(string source, bool portable)
    {
        var tokenizer = new Tokenizer(ShellSource.FromText(source));
        Assert.True(Parser.TryParsePipeline(tokenizer, out var parsed, out var error), error?.Message);
        var provisional = Assert.IsType<TimedCommand>(parsed);
        var originalCommand = Assert.IsType<SimpleCommand>(provisional.Inner);
        var original = Assert.Single(originalCommand.Redirections);
        var reader = tokenizer.HereDocuments;
        Assert.NotNull(reader);

        var completed = Assert.IsType<TimedCommand>(reader.Complete(provisional, tokenizer.Locations, budget: null));
        var command = Assert.IsType<SimpleCommand>(completed.Inner);
        var redirection = Assert.Single(command.Redirections);
        Assert.Equal(portable, completed.Portable);
        Assert.Equal("body\n", Assert.Single(redirection.Target.Parts).GetUtf8Text());
        Assert.Same(original.Target, redirection.HereDocumentDelimiter);
        Assert.Equal("END", Assert.Single(original.Target.Parts).GetUtf8Text());
        Assert.Same(originalCommand.Words, command.Words);
        Assert.Same(originalCommand.Assignments, command.Assignments);
    }

    [Fact]
    public void CompletingBodies_PreservesProvisionalNodesAndUnchangedCollections()
    {
        var tokenizer = new Tokenizer(ShellSource.FromText("cat <<END | cat\nbody\nEND\n"))
        {
            TrackCommandLocations = true
        };
        Assert.True(Parser.TryParsePipeline(tokenizer, out var parsed, out var error), error?.Message);
        var provisional = Assert.IsType<PipelineCommand>(parsed);
        var left = Assert.IsType<SimpleCommand>(provisional.Left);
        var original = Assert.Single(left.Redirections);
        Assert.Equal("END", Assert.Single(original.Target.Parts).GetUtf8Text());

        Assert.NotNull(tokenizer.HereDocuments);
        var locations = tokenizer.Locations;
        Assert.NotNull(locations);
        Assert.True(locations.TryGet(left, out var sourceLocation));
        var completed = Assert.IsType<PipelineCommand>(tokenizer.HereDocuments.Complete(provisional, locations, budget: null));
        var completedLeft = Assert.IsType<SimpleCommand>(completed.Left);
        Assert.False(locations.TryGet(left, out _));
        Assert.True(locations.TryGet(completedLeft, out var completedLocation));
        Assert.Equal(sourceLocation, completedLocation);
        var redirection = Assert.Single(completedLeft.Redirections);
        Assert.Equal("body\n", Assert.Single(redirection.Target.Parts).GetUtf8Text());
        Assert.Same(original.Target, redirection.HereDocumentDelimiter);
        Assert.Equal("END", Assert.Single(original.Target.Parts).GetUtf8Text());
        Assert.Same(left.Words, completedLeft.Words);
        Assert.Same(left.Assignments, completedLeft.Assignments);
        Assert.Same(left.DeclarationAssignments, completedLeft.DeclarationAssignments);
        Assert.Same(provisional.Right, completed.Right);
    }

    [Fact]
    public void CompletingCaseBodiesKeepsContinuationPatternsAndLocations()
    {
        var tokenizer = new Tokenizer(ShellSource.FromText(
            "case a in a) cat <<LEFT;& b) cat <<RIGHT;;& c) :;; esac\nleft\nLEFT\nright\nRIGHT\n"))
        {
            TrackCommandLocations = true
        };
        Assert.True(Parser.TryParsePipeline(tokenizer, out var parsed, out var error), error?.Message);
        var original = Assert.IsType<CaseCommand>(parsed);
        var reader = Assert.IsType<HereDocumentReader>(tokenizer.HereDocuments);
        var locations = Assert.IsType<CommandLocations>(tokenizer.Locations);
        Assert.True(locations.TryGet(original.Items[0].Body, out var firstLocation));
        Assert.True(locations.TryGet(original.Items[1].Body, out var secondLocation));

        var completed = Assert.IsType<CaseCommand>(reader.Complete(original, locations, budget: null));

        AssertArm(0, CaseContinuation.FallThrough, firstLocation, "left\n");
        AssertArm(1, CaseContinuation.Retest, secondLocation, "right\n");
        Assert.Same(original.Items[2], completed.Items[2]);

        void AssertArm(int index, CaseContinuation continuation, CommandLocation expectedLocation, string expectedBody)
        {
            var before = original.Items[index];
            var after = completed.Items[index];
            Assert.Equal(continuation, after.Continuation);
            Assert.Same(before.Patterns, after.Patterns);
            Assert.NotSame(before.Body, after.Body);
            Assert.True(locations.TryGet(after.Body, out var location));
            Assert.Equal(expectedLocation, location);
            Assert.False(locations.TryGet(before.Body, out _));
            var changed = Assert.Single(Assert.IsType<SimpleCommand>(after.Body).Redirections);
            var originalRedirection = Assert.Single(Assert.IsType<SimpleCommand>(before.Body).Redirections);
            Assert.Same(originalRedirection.Target, changed.HereDocumentDelimiter);
            Assert.Equal(expectedBody, Assert.Single(changed.Target.Parts).GetUtf8Text());
        }
    }

    [Theory]
    [InlineData("time (cat <<DOC\nbody\nDOC\n)\n", false)]
    [InlineData("time -p (cat <<DOC\nbody\nDOC\n)\n", true)]
    public void CompletingSubshellBodiesKeepsElevatedTimingSpelling(string source, bool portable)
    {
        var tokenizer = new Tokenizer(ShellSource.FromText(source));
        Assert.True(Parser.TryParsePipeline(tokenizer, out var parsed, out var error), error?.Message);
        var original = Assert.IsType<SubshellCommand>(parsed);
        var reader = Assert.IsType<HereDocumentReader>(tokenizer.HereDocuments);

        var completed = Assert.IsType<SubshellCommand>(reader.Complete(original, tokenizer.Locations, budget: null));

        Assert.Equal(portable, original.AuthoredTimingPortable);
        Assert.Equal(portable, completed.AuthoredTimingPortable);
        var timed = Assert.IsType<TimedCommand>(completed.Body);
        var redirection = Assert.Single(Assert.IsType<SimpleCommand>(timed.Inner).Redirections);
        Assert.Equal("body\n", Assert.Single(redirection.Target.Parts).GetUtf8Text());
    }

    [Fact]
    public void CompletingElifBodies_ReusesTheOtherClauses()
    {
        var tokenizer = new Tokenizer(ShellSource.FromText("if false; then :;\n"
            + "elif cat <<CHECK; then cat <<BODY\ncheck\nCHECK\nbody\nBODY\n"
            + "elif true; then :; fi\n"));
        Assert.True(Parser.TryParsePipeline(tokenizer, out var parsed, out var error), error?.Message);
        var provisional = Assert.IsType<IfCommand>(parsed);
        var reader = Assert.IsType<HereDocumentReader>(tokenizer.HereDocuments);
        var completed = Assert.IsType<IfCommand>(reader.Complete(provisional, tokenizer.Locations, budget: null));

        Assert.Equal(2, completed.ElifClauses.Count);
        Assert.Same(provisional.ElifClauses[1], completed.ElifClauses[1]);
        Assert.Same(provisional.ThenBody, completed.ThenBody);
        AssertBody(provisional.ElifClauses[0].Condition, completed.ElifClauses[0].Condition, "CHECK", "check\n");
        AssertBody(provisional.ElifClauses[0].Body, completed.ElifClauses[0].Body, "BODY", "body\n");

        static void AssertBody(ICommand provisional, ICommand completed, string delimiter, string body)
        {
            var original = Assert.Single(Assert.IsType<SimpleCommand>(provisional).Redirections);
            var replacement = Assert.Single(Assert.IsType<SimpleCommand>(completed).Redirections);
            Assert.Same(original.Target, replacement.HereDocumentDelimiter);
            Assert.Equal(delimiter, Assert.Single(original.Target.Parts).GetUtf8Text());
            Assert.Equal(body, Assert.Single(replacement.Target.Parts).GetUtf8Text());
        }
    }

    [Fact]
    public void CompletingUntilReplacesBothChildrenAndKeepsTheirLocations()
    {
        var tokenizer = new Tokenizer(ShellSource.FromText("until cat <<CHECK\ncondition\nCHECK\n"
            + "do cat <<BODY\nbody\nBODY\ndone\n")) { TrackCommandLocations = true };
        Assert.True(Parser.TryParsePipeline(tokenizer, out var parsed, out var error), error?.Message);
        var original = Assert.IsType<UntilCommand>(parsed);
        var reader = Assert.IsType<HereDocumentReader>(tokenizer.HereDocuments);
        var locations = Assert.IsType<CommandLocations>(tokenizer.Locations);
        Assert.True(locations.TryGet(original.Condition, out var conditionLocation));
        Assert.True(locations.TryGet(original.Body, out var bodyLocation));

        var completed = Assert.IsType<UntilCommand>(reader.Complete(original, locations, budget: null));

        AssertBody(completed.Condition, conditionLocation, "condition\n");
        AssertBody(completed.Body, bodyLocation, "body\n");

        void AssertBody(ICommand command, CommandLocation expectedLocation, string expectedBody)
        {
            var redirection = Assert.Single(Assert.IsType<SimpleCommand>(command).Redirections);
            Assert.Equal(expectedBody, Assert.Single(redirection.Target.Parts).GetUtf8Text());
            Assert.True(locations.TryGet(command, out var location));
            Assert.Equal(expectedLocation, location);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParserRefundsCompletionBackingWhileTheSyntaxOwnerIsLive(bool streamed)
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var syntaxMemory = new MemoryCapacity(owner, 0);
        var context = new ShellScanContext { SyntaxMemory = syntaxMemory };
        var source = Encoding.UTF8.GetBytes(TwoDocuments);
        var command = streamed
            ? Assert.IsType<CommandUnitParseResult.Parsed>(Assert.Single(Parser.TryParseCommandUnits(source, context))).Command
            : Assert.Single(Parser.Parse(source, context).Commands);

        Assert.True(governor.ReservedBytes > 0);
        Assert.True(governor.PeakBytes > governor.ReservedBytes);
        var list = Assert.IsType<ListCommand>(Assert.IsType<GroupCommand>(command).Body);
        Assert.Equal("left\n", Body(list.Left));
        Assert.Equal("right\n", Body(list.Right));
        syntaxMemory.Dispose();
        Assert.Equal(0, governor.ReservedBytes);

        static string Body(ICommand command) =>
            Assert.Single(Assert.Single(Assert.IsType<SimpleCommand>(command).Redirections).Target.Parts).GetUtf8Text();
    }

    [Fact]
    public void RefusedCompletionKeepsProvisionalLocationsAndRefundsScratch()
    {
        var tokenizer = new Tokenizer(ShellSource.FromText(TwoDocuments)) { TrackCommandLocations = true };
        Assert.True(Parser.TryParsePipeline(tokenizer, out var parsed, out var error), error?.Message);
        var provisional = Assert.IsType<GroupCommand>(parsed);
        var body = Assert.IsType<ListCommand>(provisional.Body);
        var reader = Assert.IsType<HereDocumentReader>(tokenizer.HereDocuments);
        var locations = Assert.IsType<CommandLocations>(tokenizer.Locations);
        var governor = new MemoryGovernor(512);
        using var owner = governor.CreateScope();

        Assert.Throws<MemoryBudgetExceededException>(() => reader.Complete(provisional, locations, owner));
        Assert.True(governor.PeakBytes > 0);
        Assert.Equal(0, governor.ReservedBytes);
        Assert.True(locations.TryGet(provisional, out _));
        Assert.True(locations.TryGet(body.Left, out _));
        Assert.True(locations.TryGet(body.Right, out _));
    }

    [Fact]
    public void LongListsWithBodies_CompleteWithoutRecursiveTreeTraversal()
    {
        var source = "f(){ " + string.Concat(Enumerable.Repeat(":; ", 10000)) + "cat <<END; }\nbody\nEND\n";
        var function = Assert.IsType<FunctionDefinition>(Assert.Single(Parser.Parse(source).Commands));
        var list = Assert.IsType<ListCommand>(Assert.IsType<GroupCommand>(function.Body).Body);
        var command = Assert.IsType<SimpleCommand>(list.Right);
        var body = Assert.Single(Assert.Single(command.Redirections).Target.Parts);
        Assert.Equal("body\n", body.GetUtf8Text());
        var count = 1;
        ICommand current = list.Left;
        while (current is ListCommand preceding) { count++; current = preceding.Left; }
        Assert.Equal(10000, count);
    }

    [Theory]
    [InlineData("cat <<END | cat", "END", "", 1)]
    [InlineData("cat <<END; printf after", "END", "", 1)]
    [InlineData("{ cat; } <<END", "END", "", 1)]
    [InlineData("cat <<ONE | cat <<TWO\nfirst\nONE\nmissing second delimiter\n", "TWO", "missing second delimiter\n", 3)]
    public void EofCompletesBodiesAndRetainsWarningsOnTheUnit(string source, string delimiter, string body, int line)
    {
        var script = Parser.Parse(source);
        var command = Assert.Single(script.Commands);
        var anchor = command is ListCommand sequence ? sequence.Left : command;
        var locations = Assert.IsType<CommandLocations>(script.Locations);
        var warning = Assert.Single(locations.GetReadDiagnostics(anchor).HereDocumentWarnings ?? []);
        Assert.Equal(line, warning.Line);
        Assert.Equal(delimiter, warning.Delimiter.ToUtf8String());

        var redirection = Assert.Single(Redirections(command), entry =>
            entry.HereDocumentDelimiter is { } word && Assert.Single(word.Parts).GetUtf8Text() == delimiter);
        Assert.Equal(body, Assert.Single(redirection.Target.Parts).GetUtf8Text());

        static IEnumerable<Redirection> Redirections(ICommand node) => node switch
        {
            PipelineCommand pipeline => Redirections(pipeline.Left).Concat(Redirections(pipeline.Right)),
            ListCommand list => Redirections(list.Left).Concat(Redirections(list.Right)),
            RedirectedCommand redirected => redirected.Redirections,
            SimpleCommand simple => simple.Redirections,
            _ => []
        };
    }
}
