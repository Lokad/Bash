using System.Runtime.InteropServices;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed class CommandSubstitutionSyntaxTests
{
    [Fact]
    public void VariantsProjectTheSameSourceThroughTheirPositionalAndInheritedMembers()
    {
        var original = ShellSource.FromText("printf before");
        var updated = ShellSource.FromText("printf after");
        CommandSubstitutionSyntax[] captures =
        [
            new CommandSubstitutionSyntax.Parsed(original, Parser.Parse(":"), SubstitutionSyntaxFailure.None, false),
            new CommandSubstitutionSyntax.Legacy(original, ShellSource.FromText("`printf before`"), LegacySubstitutionOrigin.Script),
            new CommandSubstitutionSyntax.Deferred(original),
            new CommandSubstitutionSyntax.AdjacentSubshell(original),
            new CommandSubstitutionSyntax.Recovered(original)
        ];

        foreach (var capture in captures)
        {
            var edited = capture with { Source = updated };
            Assert.NotEqual(capture, edited);
            Assert.Equal(capture, edited with { Source = original });
            Assert.Equal(original, capture.Source);
            Assert.Equal(updated, edited.Source);
            Assert.Equal(updated, edited switch
            {
                CommandSubstitutionSyntax.Parsed(var source, _, _, _) => source,
                CommandSubstitutionSyntax.Legacy(var source, _, _) => source,
                CommandSubstitutionSyntax.Deferred(var source) => source,
                CommandSubstitutionSyntax.AdjacentSubshell(var source) => source,
                CommandSubstitutionSyntax.Recovered(var source) => source,
                _ => throw new InvalidOperationException("Unknown capture variant.")
            });
        }
    }

    [Theory]
    [BothExecutionModes(false)]
    [BothExecutionModes(true)]
    public async Task RepeatedHereDocumentBackticksKeepOnlyLiveSyntax(bool prepared, bool projected)
    {
        const string operand = "$prefix`printf item`";
        var document = projected ? "${missing:-\"" + operand + "\"}" : "${missing:-" + operand + "}";
        var script = "prefix=prefix:\nfor ((i=0;i<96;i++)); do\n" +
            "  IFS= read -r line <<EOF\n" + document + "\nEOF\n" +
            "  if [[ $? != 0 ]]; then printf failed; exit 1; fi\n" +
            "done\nprintf '%s:%s' \"$i\" \"$line\"\n";
        var governor = new MemoryGovernor(80 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var exitCode = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, exitCode);
        Assert.Equal("96:prefix:item", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedHereDocumentBackticksPreserveAuthoredSpelling(bool projected)
    {
        const string capture = "$(printf '%s' $(printf '%s' `printf item`))";
        var document = ShellSource.FromText("prefix:" + capture + "\n");
        var input = projected ? ShellSource.FromText(capture) : document.Slice("prefix:".Length, capture.Length);
        var context = new ShellScanContext
        {
            AuthoredHereDocument = document,
            LegacyOrigin = LegacySubstitutionOrigin.HereDocument
        };
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsed(
            context, input, 0, doubleQuoted: false, out _, out var syntax, out _));
        var legacy = Assert.IsType<CommandSubstitutionSyntax.Legacy>(GetPrintArgument(GetPrintArgument(syntax)));
        Assert.Equal(LegacySubstitutionOrigin.HereDocument, legacy.Origin);
        Assert.Equal("`printf item`", legacy.Spelling.ToUtf8String());
        Assert.Equal(!projected, legacy.HasAuthoredHereDocumentSpelling);

        static CommandSubstitutionSyntax GetPrintArgument(CommandSubstitutionSyntax? captureSyntax)
        {
            var parsed = Assert.IsType<CommandSubstitutionSyntax.Parsed>(captureSyntax);
            var print = Assert.IsType<SimpleCommand>(Assert.Single(parsed.Script.Commands));
            return Assert.IsType<CommandSubstitutionWordPart>(Assert.Single(print.Words[2].Parts)).Substitution;
        }
    }

    [Theory]
    [InlineData("value=$(time)")]
    [InlineData("value=\"$(false; time)\"")]
    [InlineData("value=$(! !)")]
    [InlineData("value=$(time\\\n)")]
    public void PipelinePrefixBeforeSubstitutionCloseRequiresATerminator(string source)
    {
        Assert.Throws<SyntaxException>(() => Parser.Parse(source));
    }

    [Theory]
    [InlineData("v=$(for ((i=7)); do :; done)")]
    [InlineData("printf '%s' \"$(printf '%s' \"$(for ((i=7)); do :; done)\")\"")]
    [InlineData("v=\"${missing:-$(for ((i=7)); do :; done)}\"")]
    [InlineData("v=$((1 + $(for ((i=7)); do :; done)))")]
    [InlineData("[[ \"$(for ((i=7)); do :; done)\" == yes ]]")]
    [InlineData("v=$\\\n(for ((i=7)); do :; done)")]
    public void NestedGrammarFailurePreservesMessageAndSourceCoordinates(string command)
    {
        var source = "# é\n" + command;
        var expectedOffset = source.IndexOf("((i=7", StringComparison.Ordinal);
        Assert.False(Parser.TryParse(source, out _, out var textError));
        Assert.NotNull(textError);
        Assert.Equal("Arithmetic for header requires two semicolons.", textError.Message);
        Assert.Equal(expectedOffset, textError.Offset);

        Assert.False(Parser.TryParse(System.Text.Encoding.UTF8.GetBytes(source), out _, out var byteError));
        Assert.NotNull(byteError);
        Assert.Equal(textError.Message, byteError.Message);
        Assert.Equal(expectedOffset + 1, byteError.Offset);
    }

    [Theory]
    [InlineData("$(printf ok |)", (int)ShellScanStatus.Invalid, "Expected command after pipeline operator.")]
    [InlineData("$(printf ok |", (int)ShellScanStatus.Incomplete, null)]
    [InlineData("$(printf ')'", (int)ShellScanStatus.Incomplete, null)]
    public void FailedLookaheadReportsOnlyTheDiagnosedBodyError(string source, int expected, string? message)
    {
        var context = new ShellScanContext();
        Assert.Equal((ShellScanStatus)expected, CommandSubstitutionScanner.ScanParsedForLaterReuse(
            context, ShellSource.FromText(source), 0, doubleQuoted: false, out _, out var rejected, out var error));
        Assert.Null(rejected);
        Assert.Equal(message, error?.Error.Message);

        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsed(
            context, ShellSource.FromText("$(printf valid)"), 0, doubleQuoted: false, out _, out var accepted, out var laterError));
        Assert.IsType<CommandSubstitutionSyntax.Parsed>(accepted);
        Assert.Null(laterError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HereDocumentExpansionReportsChildDiagnosticBeforeAnyCaptureEffects(bool prepared)
    {
        const string Source = """
            value=prior
            IFS= read -r value <<END
            $(: >inside; for ((i=7)); do : >body; break; done)
            END
            printf '%s:%s' "$?" "$value"
            """;
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new EndToEnd.TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new global::Lokad.Bash.Evaluation.Evaluation(Parser.Parse(Source)),
                host, owner, CancellationToken.None)
            : await BashScript.RunAsync(host, Source, EvaluationOptions.Default, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1:prior", host.StandardOutput.TextContent);
        Assert.Equal("command substitution: line 3: syntax error: arithmetic expression required\n"
            + "command substitution: line 3: syntax error: `((i=7))'\n",
            host.StandardError.TextContent);
        Assert.Empty(host.CaptureEntries());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenderedHereDocumentSeparatorFailurePrecedesAllCaptureEffects(bool prepared)
    {
        const string source = """
            value=before
            value=$(printf prefix >trace
            { cat <<DOC
            body
            DOC
            }; # The original grammar can read the separator across this gap.
            printf tail)
            printf '<%s:%s>' "$?" "$value"
            """;
        await using var host = new EndToEnd.TestHost();
        var status = await RunAsync(source, host, prepared);

        Assert.Equal(0, status);
        Assert.Equal("<1:before>", host.StandardOutput.TextContent);
        Assert.Equal("command substitution: line 12: syntax error near unexpected token `printf'\n"
            + "command substitution: line 12: ` } printf tail)'\n", host.StandardError.TextContent);
        Assert.Empty(host.CaptureEntries());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("cat <<DOC; printf same; printf last\nbody\nDOC", "leftbody\nsamelast")]
    [BothExecutionModes("{ cat; } <<DOC; printf same\nbody\nDOC", "leftbody\nsame")]
    [BothExecutionModes("printf unused | cat <<DOC; printf same\nbody\nDOC", "leftbody\nsame")]
    [BothExecutionModes("{ cat <<DOC; printf same; printf last\nbody\nDOC\n}; printf after", "leftbody\nsameafter")]
    public async Task CaptureExecutesLaterCommandsAfterDrainingHereDocument(bool prepared, string commands, string expectedCapture)
    {
        var source = "value=$(\nprintf left\n" + commands + "\n); printf '<%s:%s>' \"$?\" \"$value\"";
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        Assert.Equal(0, await RunAsync(source, host, prepared));
        Assert.Equal("<0:" + expectedCapture + ">", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Empty(host.CaptureEntries());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedHereDocumentCaptureUnderErrexitReportsOnlyTheToken(bool prepared)
    {
        const string source = "set -e\nvalue=$({ cat <<DATA\nbody\nDATA\n}; printf extra)\nprintf unreached\n";
        await using var host = new TestHost();
        var status = await RunAsync(source, host, prepared);

        Assert.Equal(2, status);
        Assert.Empty(host.StandardOutput.TextContent);
        Assert.Equal("command substitution: line 9: syntax error near unexpected token `printf'\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("value=\"${missing:-", "}tail\"", " } printf extra)}tail\"", 9)]
    [BothExecutionModes("value='first\nsecond'\"", "tail\"", " } printf extra)tail\"", 10)]
    [BothExecutionModes("value=$(( ", " + \\\n1 ))", " } printf extra) + 1 ))", 10)]
    [BothExecutionModes("value=x$[ ", " + 1 ]tail", " } printf extra) + 1 ", 9)]
    [BothExecutionModes("value=\"x$[ ", " + 1 ]tail\"", " } printf extra) + 1 ]tail\"", 9)]
    [BothExecutionModes("value=\"${map[1+", "+2]:-fallback}tail\"", " } printf extra)+2", 9)]
    [BothExecutionModes("declare \\\n value=\"", "tail\"", " } printf extra)tail\"", 10)]
    [BothExecutionModes("declare earlier='one\ntwo' value=\"", "tail\"", " } printf extra)tail\"", 7)]
    [BothExecutionModes("printf \"", "tail\"", " } printf extra)tail\"", 9)]
    public async Task RejectedCaptureReportsTheReachedWordSpelling(bool prepared, string prefix, string suffix, string lineText, int line)
    {
        var source = "value=initial\n" + prefix + "$({ cat <<DATA\nbody\nDATA\n}; printf extra)" + suffix
            + "\nprintf 'after:%s:<%s>\\n' \"$?\" \"$value\"\n";
        await using var host = new TestHost();
        var status = await RunAsync(source, host, prepared);

        Assert.Equal(0, status);
        Assert.Equal("after:1:<initial>\n", host.StandardOutput.TextContent);
        Assert.Equal($"command substitution: line {line}: syntax error near unexpected token `printf'\n"
            + $"command substitution: line {line}: `{lineText}'\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("", "<inside><body><stop>", "line 2: warning: here-document at line 2 delimited by end-of-file (wanted `STOP')\n")]
    [BothExecutionModes("false && ", "<body><stop>", "")]
    public async Task AdjacentCaptureLeavesPendingDocumentLinesToTheOuterReader(
        bool prepared, string condition, string expectedOutput, string expectedError)
    {
        var source = "body(){ printf '<body>'; }; STOP(){ printf '<stop>'; }\n"
            + condition + "printf '<%s>' \"$((printf inside); cat <<STOP)\"\nbody\nSTOP\n";
        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(source, host, prepared));
        Assert.Equal(expectedOutput, host.StandardOutput.TextContent);
        Assert.Equal(expectedError, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes]
    public async Task AdjacentCaptureLeavesTheRestOfItsEnclosingHereDocumentToExpansion(bool prepared)
    {
        const string source = ":\ncat <<OUTER\n$((printf inside); cat <<STOP)\nbody\nSTOP\nOUTER\n";
        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(source, host, prepared));
        Assert.Equal("inside\nbody\nSTOP\n", host.StandardOutput.TextContent);
        Assert.Equal("line 2: warning: here-document at line 2 delimited by end-of-file (wanted `STOP')\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("\"`printf '%s' '1\\\n2'`\"", "<12>", 2, 3)]
    [BothExecutionModes("\"${unset_value:-`printf '%s' 1\\\n2`}\"", "<12>", 2, 3)]
    [BothExecutionModes("\"${unset_value:-`printf '%s' \"1\\\n2\"`}\"", "<12>", 2, 3)]
    [BothExecutionModes("\"$((1 + `printf '%s' '1\\\n2'`))\"", "<13>", 2, 3)]
    [BothExecutionModes("\"${unset_value:-$((1 + `printf '%s' '1\\\n2'`))}\"", "<13>", 2, 3)]
    [BothExecutionModes("\"$((1 + ${unset_value:-`printf '%s' '1\\\n2'`}))\"", "<13>", 2, 3)]
    [BothExecutionModes("\"$((printf '%s' \"`printf '%s' '1\\\n2'`\"); printf '|middle=%s' \"$LINENO\")\"", "<12|middle=2>", 2, 3)]
    [BothExecutionModes("\"`printf '%s' 12`\"", "<12>", 1, 2)]
    public async Task AdjacentCaptureUsesBacktickContinuationLinesInsideTheCapture(
        bool prepared, string operand, string value, int inside, int outside)
    {
        var source = "value=$((printf '<%s>' " + operand + "); printf '|inside=%s' \"$LINENO\")\n"
            + "printf '<%s|outside=%s>\\n' \"$value\" \"$LINENO\"\n";
        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(source, host, prepared));
        Assert.Equal($"<{value}|inside={inside}|outside={outside}>\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("\"`printf '%s' '1\\\n2'`\"", "\"`printf '%s' '12'`\"")]
    [BothExecutionModes("\"${unset_value:-`printf '%s' \"1\\\n2\"`}\"", "\"${unset_value:-`printf '%s' \"12\"`}\"")]
    [BothExecutionModes("\"$((1 + `printf '%s' '1\\\n2'`))\"", "\"$((1 + `printf '%s' '12'`))\"")]
    [BothExecutionModes("\"${unset_value:-$((1 + `printf '%s' '1\\\n2'`))}\"", "\"${unset_value:-$((1 + `printf '%s' '12'`))}\"")]
    public async Task AdjacentCaptureDisplaysNormalizedBackticks(bool prepared, string operand, string normalized)
    {
        var source = "report() {\n    value=$((printf '<%s>' " + operand + "); printf '|inside=%s' \"$LINENO\")\n"
            + "    printf '%s\\n' \"$value\"\n}\ndeclare -f report\n";
        var expected = "report () \n{ \n    value=$((printf '<%s>' " + normalized + "); printf '|inside=%s' \"$LINENO\");\n"
            + "    printf '%s\\n' \"$value\"\n}\n";
        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(source, host, prepared));
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
    }

    [Theory]
    [BothExecutionModes("items", "'1\\\n2'", "indexed", 4, 5)]
    [BothExecutionModes("fields", "\"1\\\n2\"", "associative", 4, 5)]
    [BothExecutionModes("items", "12", "indexed", 3, 4)]
    public async Task AdjacentCaptureUsesBacktickContinuationLinesInArraySelectors(
        bool prepared, string array, string key, string value, int replayLine, int physicalEnd)
    {
        var source = "items[12]=indexed\ndeclare -A fields=([12]=associative)\n"
            + "value=$((printf '<%s>' \"${" + array + "[`printf '%s' " + key + "`]}\"); printf '|inside=%s' \"$LINENO\")\n"
            + "printf '<%s|outside=%s>\\n' \"$value\" \"$LINENO\"\n";
        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(source, host, prepared));
        Assert.Equal($"<<{value}>|inside={replayLine}|outside={physicalEnd}>\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes]
    public async Task AdjacentCaptureWarningUsesTheSourcedLineAndReachedDescriptor(bool prepared)
    {
        await using var host = new TestHost();
        host.AddFile("/fixture", ":\nprintf '<%s>' \"$(\\\n(printf inside); cat <<STOP)\"\n");
        Assert.Equal(0, await RunAsync("source ./fixture 2>log\n", host, prepared));
        Assert.Equal("<inside>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("./fixture: line 2: warning: here-document at line 2 delimited by end-of-file (wanted `STOP')\n",
            host.ReadFile("/log"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenderedHereDocumentCanJoinPipelineArgumentsAndKeepTheirLine(bool prepared)
    {
        const string source = """
            value=$({ : <<DOC
            body
            DOC
            } | printf '<%s>' "$LINENO"; printf tail)
            printf '[%s:%s]' "$?" "$value"
            """;
        await using var host = new EndToEnd.TestHost();
        var status = await RunAsync(source, host, prepared);

        Assert.Equal(0, status);
        Assert.Equal("[0:<7><printf><tail>]", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOmittedSeparatorStillCompletesPendingHereDocumentInput(bool prepared)
    {
        const string source = """
            value=$(cat <<DOC; printf '<%s>' "$LINENO";
            $LINENO
            DOC
            printf tail
            printf '[%s]' "$LINENO")
            printf '[%s:%s]' "$?" "$value"
            """;
        await using var host = new EndToEnd.TestHost();
        var status = await RunAsync(source, host, prepared);

        Assert.Equal(0, status);
        Assert.Equal("[0:5\n<8><printf><tail>[9]]", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AParameterOperandInAHereDocumentUsesItsSourceSeparators(bool prepared)
    {
        const string source = """
            cat <<END
            ${none:-$({ : <<DOC
            body
            DOC
            }; printf tail)}
            END
            """;
        await using var host = new EndToEnd.TestHost();
        var status = await RunAsync(source, host, prepared);

        Assert.Equal(0, status);
        Assert.Equal("tail\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public void ReplayedSeparatorRetainsNestedCaptureSyntaxFromTheSameSource()
    {
        const string input = """
            $({ : <<DOC
            body
            DOC
            } | printf '%s' "$(printf nested)"; printf tail)
            """;
        var source = ShellSource.FromText(input);
        var context = new ShellScanContext();
        var nestedStart = input.IndexOf("$(printf nested)", StringComparison.Ordinal);
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsedForLaterReuse(
            context, source, nestedStart, doubleQuoted: false, out _, out var cachedSubstitution, out _));
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsed(
            context, source, 0, doubleQuoted: false, out _, out var capture, out var error));
        Assert.Null(error);
        var script = Assert.IsType<CommandSubstitutionSyntax.Parsed>(capture);
        var pipeline = Assert.IsType<PipelineCommand>(Assert.Single(script.Script.Commands));
        var right = Assert.IsType<SimpleCommand>(pipeline.Right);
        Assert.Equal(5, right.Words.Count);
        var nested = Assert.IsType<CommandSubstitutionWordPart>(Assert.Single(right.Words[2].Parts));
        Assert.Same(cachedSubstitution, nested.Substitution);
    }

    private static async Task<int> RunAsync(string source, EndToEnd.TestHost host, bool prepared) => prepared
        ? (await EndToEnd.EndToEndHarness.RunScriptAsync(source, host)).ExitCode
        : (await BashScript.RunAsync(host, source, EvaluationOptions.Default, CancellationToken.None)).ExitCode;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdjacentSubshellReportsReachedCaptureFailureAfterEarlierCompleteUnits(bool prepared)
    {
        const string Source = """
            value=$((printf earlier); : >kept
            (: >discarded; for ((i=7)); do : >body; break; done); printf discarded)
            printf '%s:<%s>' "$?" "$value"
            """;
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new EndToEnd.TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new global::Lokad.Bash.Evaluation.Evaluation(Parser.Parse(Source)),
                host, owner, CancellationToken.None)
            : await BashScript.RunAsync(host, Source, EvaluationOptions.Default, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("2:<earlier>", host.StandardOutput.TextContent);
        Assert.Equal("command substitution: line 3: syntax error: arithmetic expression required\n"
            + "command substitution: line 3: syntax error: `((i=7))'\n", host.StandardError.TextContent);
        Assert.Equal("kept", Assert.Single(host.CaptureEntries()).Key);
        Assert.Equal(0, host.OpenFileCount);
        if (!prepared)
            Assert.Equal(0, governor.ReservedBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task SkippedAdjacentSubshellDefersGrammarWhileFollowingCommandRuns()
    {
        var result = await EndToEnd.EvaluationTestHelper.RunAsync(
            "false && value=$((fi);); printf '%s' \"$?\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("value=$((fi);")]
    [InlineData("value=$( (fi);)")]
    public void DeferredAdjacentSubshellRequiresAnAdjacentOpenerAndOuterCloser(string source)
    {
        Assert.False(Parser.TryParse(source, out _, out _));
    }

    [Theory]
    [BothExecutionModes("\n", "for ((i=7)); do : >loop; break; done", "2:early/EXIT:2", true, 5, false)]
    [BothExecutionModes("; ", "for ((i=7)); do : >loop; break; done", "2:/EXIT:2", false, 3, false)]
    [BothExecutionModes("\n", "inner=$(for ((i=7)); do : >loop; break; done)", "1:early/EXIT:1", true, 5, false)]
    [BothExecutionModes("\n", "inner=\"$(for ((i=7)); do : >loop; break; done)\"", "2:early/EXIT:2", true, 5, true)]
    [BothExecutionModes("; ", "inner=\"$(for ((i=7)); do : >loop; break; done)\"", "0:early/EXIT:0", true, 3, true)]
    public async Task FailedBacktickCaptureKeepsEarlierCompleteUnits(
        bool prepared, string separator, string malformed, string output, bool earlierUnit, int line, bool quoteRecovery)
    {
        var script = "value=`trap 'printf \"/EXIT:%s\" \"$?\"' EXIT\nprintf early; : >early"
            + separator + malformed + "`\nprintf '%s:%s' \"$?\" \"$value\"";
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new EndToEnd.TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new global::Lokad.Bash.Evaluation.Evaluation(Parser.Parse(script)),
                host, owner, CancellationToken.None)
            : await BashScript.RunAsync(host, script, EvaluationOptions.Default, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        var diagnostics = $"command substitution: line {line}: syntax error: arithmetic expression required\n"
            + $"command substitution: line {line}: syntax error: `((i=7))'\n";
        if (quoteRecovery)
            diagnostics += $"command substitution: line {line}: unexpected EOF while looking for matching `\"'\n";
        Assert.Equal(diagnostics, host.StandardError.TextContent);
        Assert.Equal(earlierUnit ? new[] { "early" } : [], host.CaptureEntries().Keys);
        Assert.Equal(0, host.OpenFileCount);
        if (!prepared)
            Assert.Equal(0, governor.ReservedBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task BacktickExitInAnEarlierUnitSkipsSubsequentSyntaxFailure()
    {
        var result = await EndToEnd.EvaluationTestHelper.RunAsync(
            "value=`printf earlier\nexit 7\nfi`\nprintf '%s:%s' \"$?\" \"$value\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("7:earlier", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [BothExecutionModes(1, "<\"left><right\">", "<left right>")]
    [BothExecutionModes(2, "<\"left><right\">", "<\"left><right\">")]
    [BothExecutionModes(3, "<\\left right\\>", "<\"left><right\">")]
    [BothExecutionModes(4, "<\\left right\\>", "<\\left right\\>")]
    [BothExecutionModes(5, "<\\\"left><right\\\">", "<\\left right\\>")]
    public async Task BacktickPayloadEscapesFollowExplicitDoubleQuotes(bool prepared, int slashes, string bare, string quoted)
    {
        var escape = new string('\\', slashes);
        var capture = $"""`printf '<%s>' {escape}"left right{escape}"`""";
        var source = $$"""
            bare={{capture}}
            quoted="{{capture}}"
            inherited="${missing:-{{capture}}}"
            explicit=${missing:-"{{capture}}"}
            embedded="${missing:-"{{capture}}"}"
            printf '%s\n' "$bare" "$quoted" "$inherited" "$explicit" "$embedded"
            """;

        await using var host = new EndToEnd.TestHost();
        Assert.Equal(0, await RunAsync(source, host, prepared));
        Assert.Equal($"{bare}\n{quoted}\n{bare}\n{quoted}\n{bare}\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
    }

    [Fact]
    public async Task FailedBacktickInHereDocumentKeepsCapturedBytes()
    {
        var result = await EndToEnd.EvaluationTestHelper.RunAsync("""
            IFS= read -r value <<END
            `printf earlier
            inner=$(for ((i=7)); do : >loop; break; done)`
            END
            printf '%s:%s' "$?" "$value"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0:earlier", result.StdOut);
        Assert.Equal("command substitution: line 2: syntax error: arithmetic expression required\n"
            + "command substitution: line 2: syntax error: `((i=7))'\n", result.StdErr);
        Assert.False(result.Host.FileExists("/loop"));
        Assert.Equal(0, result.Host.OpenFileCount);
    }

    [Fact]
    public async Task ReachedLegacyTreesSharePhysicalSyntaxAndRefundAfterLastUser()
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var allowance = governor.CreateScope();
        var owner = new SourceMemory(allowance.CreateScope());
        var source = ShellSource.FromText("`printf stable`");
        var legacy = ReadBackticks(source);
        var users = Enumerable.Range(0, 8).Select(index => Task.Run(() =>
        {
            using var borrow = new SourceMemory.Borrow(owner);
            Assert.True(owner.TryPrepareLegacy(ReadBackticks(source), extendedQuotesDisabled: false, CancellationToken.None, out var result, out _));
            return result;
        })).ToArray();

        var prepared = await Task.WhenAll(users);
        Assert.All(prepared, tree => Assert.Same(prepared[0], tree));
        var retained = governor.ReservedBytes;
        Assert.True(retained > 0);
        Assert.True(owner.TryPrepareLegacy(legacy, extendedQuotesDisabled: false, CancellationToken.None, out var replay, out _));
        Assert.Same(prepared[0], replay);
        Assert.Equal(retained, governor.ReservedBytes);

        var independentlySpelled = ReadBackticks(ShellSource.FromText(source.ToUtf8String()));
        Assert.True(owner.TryPrepareLegacy(independentlySpelled, extendedQuotesDisabled: false, CancellationToken.None, out var different, out _));
        Assert.NotSame(replay, different);
        using (new SourceMemory.Borrow(owner))
        {
            owner.Release();
            Assert.True(governor.ReservedBytes > retained);
        }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void LegacyPrepareRefusalAndCancellationLeaveTheOwnerUsable()
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var allowance = governor.CreateScope();
        var owner = new SourceMemory(allowance.CreateScope());
        var legacy = ReadBackticks(ShellSource.FromText("`printf value`"));
        using (governor.Reserve(governor.LimitBytes - 256))
            Assert.Throws<MemoryBudgetExceededException>(() =>
                owner.TryPrepareLegacy(legacy, extendedQuotesDisabled: false, CancellationToken.None, out _, out _));
        Assert.Equal(0, governor.ReservedBytes);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            owner.TryPrepareLegacy(legacy, extendedQuotesDisabled: false, canceled.Token, out _, out _));
        Assert.Equal(0, governor.ReservedBytes);

        Assert.True(owner.TryPrepareLegacy(legacy, extendedQuotesDisabled: false, CancellationToken.None, out _, out _));
        Assert.True(governor.ReservedBytes > 0);
        owner.Release();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void BacktickCachesDistinguishExplicitDoubleQuotesOnTheSameSource()
    {
        var source = ShellSource.FromText("""`printf '%s' \"left right\"`""");
        var context = new ShellScanContext { LegacyOrigin = LegacySubstitutionOrigin.Script };
        var bare = Scan(doubleQuoted: false);
        var quoted = Scan(doubleQuoted: true);
        Assert.Same(quoted, Scan(doubleQuoted: true));
        Assert.Equal(bare.Spelling.Bytes, quoted.Spelling.Bytes);
        Assert.Equal("printf '%s' \\\"left right\\\"", bare.Source.ToUtf8String());
        Assert.Equal("printf '%s' \"left right\"", quoted.Source.ToUtf8String());

        var governor = new MemoryGovernor(64 * 1024);
        var owner = new SourceMemory(governor.CreateScope());
        try
        {
            Assert.True(owner.TryPrepareLegacy(bare, extendedQuotesDisabled: false, CancellationToken.None, out var bareTree, out _));
            Assert.True(owner.TryPrepareLegacy(quoted, extendedQuotesDisabled: false, CancellationToken.None, out var quotedTree, out _));
            Assert.NotSame(bareTree, quotedTree);
            Assert.True(owner.TryPrepareLegacy(bare, extendedQuotesDisabled: false, CancellationToken.None, out var bareReplay, out _));
            Assert.Same(bareTree, bareReplay);
            Assert.True(owner.TryPrepareLegacy(quoted, extendedQuotesDisabled: false, CancellationToken.None, out var quotedReplay, out _));
            Assert.Same(quotedTree, quotedReplay);
        }
        finally
        {
            owner.Release();
        }
        Assert.Equal(0, governor.ReservedBytes);

        CommandSubstitutionSyntax.Legacy Scan(bool doubleQuoted)
        {
            Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsedForLaterReuse(
                context, source, 0, doubleQuoted, out var end, out var substitution, out _));
            Assert.Equal(source.Length - 1, end);
            return Assert.IsType<CommandSubstitutionSyntax.Legacy>(substitution);
        }
    }

    [Theory]
    [InlineData("`plain é`", false, "plain é", true, 0)]
    [InlineData("`a\\q\\\"b`", false, "a\\q\\\"b", true, 0)]
    [InlineData("`a\\q\\\"b`", true, "a\\q\"b", false, 0)]
    [InlineData("`a\\\nb\\$c\\`d\\\\e`", false, "ab$c`d\\e", false, 1)]
    public void LegacyScannerBorrowsUneditedPayload(string text, bool doubleQuoted, string payload, bool borrowed,
        int continuations)
    {
        var source = ShellSource.FromText(text);
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsed(
            new ShellScanContext(), source, 0, doubleQuoted, out var end, out var syntax, out _));
        var legacy = Assert.IsType<CommandSubstitutionSyntax.Legacy>(syntax);
        Assert.Equal(source.Length - 1, end);
        Assert.Equal(source.Bytes, legacy.Spelling.Bytes);
        Assert.Equal(payload, legacy.Source.ToUtf8String());
        Assert.Equal(borrowed, source.TryGetViewOffset(legacy.Source, out _));
        Assert.Equal(continuations, legacy.RemovedLineContinuations);
    }

    [Theory]
    [InlineData("literal")]
    [InlineData("continued")]
    [InlineData("escaped")]
    [InlineData("buffered")]
    [InlineData("incomplete")]
    public void LegacyScannerRetainsOnlyPublishedPayloadBacking(string role)
    {
        const string buffered = "already read `\n";
        var field = new string('p', 4096);
        var (authored, visible) = role switch
        {
            "literal" => (field + field, field + field),
            "escaped" => (field + "\\$" + field, field + "\\$" + field),
            "buffered" => (field + buffered + "\\\n" + field, field + "\\\n" + field),
            _ => (field + "\\\n" + field, field + "\\\n" + field)
        };
        var closed = role != "incomplete";
        var source = ShellSource.FromText("`" + authored + (closed ? "`" : ""));
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var context = new ShellScanContext { SyntaxMemory = syntax, ScriptInput = source };
        if (role == "buffered")
            context.BeginHereDocumentReadAhead().Add(0, 1 + field.Length, 1 + field.Length + buffered.Length, 1, syntax);
        var admitted = syntax.Bytes;
        var status = CommandSubstitutionScanner.ScanParsed(context, source, 0, doubleQuoted: false,
            out var end, out var capture, out _);

        if (closed)
        {
            Assert.Equal(ShellScanStatus.Complete, status);
            Assert.Equal(source.Length - 1, end);
            var legacy = Assert.IsType<CommandSubstitutionSyntax.Legacy>(capture);
            Assert.Equal("`" + visible + "`", legacy.Spelling.ToUtf8String());
            Assert.Equal(field + (role == "escaped" ? "$" : "") + field, legacy.Source.ToUtf8String());
            if (role == "literal")
            {
                Assert.True(source.TryGetViewOffset(legacy.Source, out _));
                Assert.Equal(admitted, syntax.Bytes);
            }
            else
            {
                Assert.False(source.TryGetViewOffset(legacy.Source, out _));
                Assert.True(MemoryMarshal.TryGetArray(legacy.Source.Bytes, out var payload));
                var backing = Assert.IsType<byte[]>(payload.Array);
                var spellingCharge = role == "buffered" ? legacy.Spelling.Length : 0;
                Assert.Equal(MemoryCapacity.ArrayBackingBytes<byte>(backing.Length) + spellingCharge, syntax.Bytes - admitted);
            }
        }
        else
        {
            Assert.Equal(ShellScanStatus.Incomplete, status);
            Assert.Equal(0, end);
            Assert.Null(capture);
            Assert.Equal(admitted, syntax.Bytes);
        }
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(syntax.Bytes, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyScannerReturnsUnpublishedBackingAfterRefusal(bool buffered)
    {
        const string body = "already read `\n";
        var field = new string('p', 4096);
        var large = ShellSource.FromText("`" + field + (buffered ? body : "") + "\\\n" + field + "`");
        var small = ShellSource.FromText("`first\\\nlast`");
        var governor = new MemoryGovernor(buffered ? 15000 : 6000);
        using var owner = governor.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var context = new ShellScanContext { SyntaxMemory = syntax, ScriptInput = large };
        if (buffered)
            context.BeginHereDocumentReadAhead().Add(0, 1 + field.Length, 1 + field.Length + body.Length, 1, syntax);
        var admitted = syntax.Bytes;

        Assert.Throws<MemoryBudgetExceededException>(() => CommandSubstitutionScanner.ScanParsed(
            context, large, 0, doubleQuoted: false, out _, out _, out _));
        Assert.InRange(governor.PeakBytes, buffered ? 2 * field.Length : field.Length, governor.LimitBytes);
        Assert.Equal(admitted, syntax.Bytes);
        syntax.ReleaseUnusedCapacity();
        Assert.Equal(admitted, governor.ReservedBytes);
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsed(
            context, small, 0, doubleQuoted: false, out var end, out var capture, out _));
        Assert.Equal(small.Length - 1, end);
        Assert.Equal("firstlast", Assert.IsType<CommandSubstitutionSyntax.Legacy>(capture).Source.ToUtf8String());
    }

    [Theory]
    [InlineData("`first", "last`", true, 0)]
    [InlineData("`first\\\n", "last`", false, 1)]
    [InlineData("`first", "la\\\nst`", false, 1)]
    public void LegacyScannerKeepsSpellingAndPayloadAroundBufferedBody(string prefix, string suffix, bool shared,
        int continuations)
    {
        const string body = "already read `\n";
        var source = ShellSource.FromText(prefix + body + suffix);
        var context = new ShellScanContext { ScriptInput = source };
        context.BeginHereDocumentReadAhead().Add(0, prefix.Length, prefix.Length + body.Length, 1, memory: null);
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsed(
            context, source, 0, doubleQuoted: false, out var end, out var syntax, out _));
        var legacy = Assert.IsType<CommandSubstitutionSyntax.Legacy>(syntax);
        Assert.Equal(source.Length - 1, end);
        Assert.Equal(prefix + suffix, legacy.Spelling.ToUtf8String());
        Assert.Equal("firstlast", legacy.Source.ToUtf8String());
        Assert.Equal(continuations, legacy.RemovedLineContinuations);
        Assert.Equal(shared, legacy.Spelling.TryGetViewOffset(legacy.Source, out var offset));
        if (shared)
            Assert.Equal(1, offset);
    }

    [Fact]
    public void LegacyScannerSharesProjectedSpellingWhenBodyCoversOpener()
    {
        const string hidden = "`buffered\n";
        const string visible = "tail`";
        var source = ShellSource.FromText(hidden + visible);
        var context = new ShellScanContext { ScriptInput = source };
        context.BeginHereDocumentReadAhead().Add(0, 0, hidden.Length, 1, memory: null);
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsed(
            context, source, 0, doubleQuoted: false, out var end, out var syntax, out _));
        var legacy = Assert.IsType<CommandSubstitutionSyntax.Legacy>(syntax);
        Assert.Equal(source.Length - 1, end);
        Assert.Equal(visible, legacy.Spelling.ToUtf8String());
        Assert.Equal("tail", legacy.Source.ToUtf8String());
        Assert.True(legacy.Spelling.TryGetViewOffset(legacy.Source, out var offset));
        Assert.Equal(0, offset);
    }

    [Fact]
    public void LegacyScannerKeepsPhysicalEscapesAtBufferedBodyBoundaries()
    {
        const string preceding = "prefix\n";
        const string firstRun = "`left\\";
        const string firstBody = "`hidden\n";
        const string middleRun = "middle\\";
        const string secondBody = "\n";
        const string lastRun = "last`";
        const string capture = firstRun + firstBody + middleRun + secondBody + lastRun;
        var source = ShellSource.FromText(preceding + capture + "\ntail");
        var context = new ShellScanContext { ScriptInput = source };
        var reader = context.BeginHereDocumentReadAhead();
        var firstStart = preceding.Length + firstRun.Length;
        reader.Add(0, firstStart, firstStart + firstBody.Length, 1, memory: null);
        var secondStart = firstStart + firstBody.Length + middleRun.Length;
        reader.Add(0, secondStart, secondStart + secondBody.Length, 1, memory: null);

        var clipped = source.Slice(preceding.Length, firstRun.Length + 2);
        Assert.Equal(ShellScanStatus.Incomplete, CommandSubstitutionScanner.ScanParsed(
            context, clipped, 0, doubleQuoted: false, out var unfinished, out var rejected, out _));
        Assert.Equal(0, unfinished);
        Assert.Null(rejected);

        var view = source.Slice(preceding.Length, capture.Length);
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsed(
            context, view, 0, doubleQuoted: false, out var end, out var syntax, out _));
        var legacy = Assert.IsType<CommandSubstitutionSyntax.Legacy>(syntax);
        Assert.Equal(view.Length - 1, end);
        Assert.Equal(firstRun + middleRun + lastRun, legacy.Spelling.ToUtf8String());
        Assert.Equal("left`middlelast", legacy.Source.ToUtf8String());
        Assert.Equal(1, legacy.RemovedLineContinuations);
    }

    private static CommandSubstitutionSyntax.Legacy ReadBackticks(ShellSource source)
    {
        var context = new ShellScanContext { LegacyOrigin = LegacySubstitutionOrigin.Script };
        Assert.Equal(ShellScanStatus.Complete,
            CommandSubstitutionScanner.ScanParsed(context, source, 0, doubleQuoted: false, out _, out var syntax, out _));
        return Assert.IsType<CommandSubstitutionSyntax.Legacy>(syntax);
    }

    [Fact]
    public void TokenizerConsumesTheLookaheadObjectWithoutKeepingItsCacheEntry()
    {
        var source = ShellSource.FromText("$(printf retained)");
        var context = new ShellScanContext();
        Assert.Equal(ShellScanStatus.Complete,
            CommandSubstitutionScanner.ScanParsedForLaterReuse(context, source, 0, doubleQuoted: false, out var end, out var first, out _));
        var retained = Assert.IsType<CommandSubstitutionSyntax.Parsed>(first);
        Assert.Equal("printf retained", retained.Source.ToUtf8String());
        Assert.NotEmpty(retained.Script.Commands);
        Assert.Equal(ShellScanStatus.Complete,
            CommandSubstitutionScanner.ScanParsedForLaterReuse(context, source, 0, doubleQuoted: false, out _, out var lookedAgain, out _));
        Assert.Same(first, lookedAgain);

        var tokenizer = new Tokenizer(source, 0, context);
        Assert.True(tokenizer.NextToken().TryGetWordToken(out var token));
        var part = Assert.IsType<CommandSubstitutionWordPart>(Assert.Single(token.Word.Parts));
        Assert.Same(first, part.Substitution);
        Assert.Equal(end + 1, tokenizer.Position);
        Assert.False(context.TryGetCommandSubstitution(source, 0, out _));
    }

    [Fact]
    public void LookaheadKeysUseSourceStorageAndPosition()
    {
        var source = ShellSource.FromText("$(printf one)$(printf two)");
        var context = new ShellScanContext();
        Assert.Equal(ShellScanStatus.Complete,
            CommandSubstitutionScanner.ScanParsedForLaterReuse(context, source, 0, doubleQuoted: false, out var end, out var first, out _));
        Assert.False(context.TryGetCommandSubstitution(ShellSource.FromText(source.ToUtf8String()), 0, out _));
        Assert.False(context.TryGetCommandSubstitution(source, end + 1, out _));
        Assert.True(context.TryTakeCommandSubstitution(source, 0, out var cached));
        Assert.Same(first, cached.Substitution);
        Assert.False(context.TryTakeCommandSubstitution(source, 0, out _));
    }

    [Fact]
    public void AdjacentSubshellLookaheadCanTransferToADeeperCommand()
    {
        var source = ShellSource.FromText("$((printf retained);)");
        var context = new ShellScanContext();
        var cursor = new ShellSourceCursor(source, 0, context);
        var selected = Assert.IsType<ShellNestedExpansionScan.Complete>(
            cursor.SkipNestedExpansion(BracedParameterRecognition.All));
        Assert.Equal(ShellNestedExpansionKind.Command, selected.Kind);
        Assert.True(context.TryGetCommandSubstitution(source, 0, out var cached));
        Assert.True(context.TryEnterCommand());
        try
        {
            var tokenizer = new Tokenizer(source, 0, context);
            Assert.True(tokenizer.NextToken().TryGetWordToken(out var token));
            var part = Assert.IsType<CommandSubstitutionWordPart>(Assert.Single(token.Word.Parts));
            Assert.Same(cached.Substitution, part.Substitution);
            Assert.Equal(source.Length, tokenizer.Position);
            Assert.False(context.TryGetCommandSubstitution(source, 0, out _));
        }
        finally { context.ExitCommand(); }
    }

    [Fact]
    public void TransferredLookaheadStillRequiresHeadroomForDescendantCommands()
    {
        var source = ShellSource.FromText("$( (printf retained) )");
        var context = new ShellScanContext();
        Assert.Equal(ShellScanStatus.Complete,
            CommandSubstitutionScanner.ScanParsedForLaterReuse(context, source, 0, doubleQuoted: false, out _, out _, out _));
        var depth = ShellScanContext.MaximumCommandDepth - 1;
        for (var level = 0; level < depth; level++)
            Assert.True(context.TryEnterCommand());
        try
        {
            Assert.False(context.TryGetCommandSubstitution(source, 0, out _));
            Assert.Equal(ShellScanStatus.Invalid,
                CommandSubstitutionScanner.ScanParsed(context, source, 0, doubleQuoted: false, out _, out _, out _));
            Assert.Contains("Command nesting", Assert.IsType<SyntaxError>(context.LimitError).Message);
        }
        finally
        {
            for (var level = 0; level < depth; level++)
                context.ExitCommand();
        }
    }

    [Fact]
    public void NestedAdjacentSubshellsReuseLookaheadWithBoundedAllocation()
    {
        _ = Measure(2);
        var small = Measure(8);
        var large = Measure(24);
        Assert.True(large < 4 * small + 64 * 1024,
            $"Tripling the source depth allocated {small:N0} then {large:N0} bytes.");

        static long Measure(int depth)
        {
            var script = "leaf";
            for (var level = 0; level < depth; level++)
                script = "$((printf '%s' \"" + script + "\");)";
            var source = ShellSource.FromText("printf '%s' \"" + script + "\"");
            var before = GC.GetAllocatedBytesForCurrentThread();
            var parsed = Parser.Parse(source.Bytes);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Single(parsed.Commands);
            return allocated;
        }
    }

    [Fact]
    public void CachedBodiesDoNotBypassAnExhaustedNestingBudget()
    {
        var source = ShellSource.FromText("$(printf retained)");
        var context = new ShellScanContext();
        Assert.Equal(ShellScanStatus.Complete,
            CommandSubstitutionScanner.ScanParsedForLaterReuse(context, source, 0, doubleQuoted: false, out _, out var first, out _));
        var depth = 0;
        while (context.TryEnter()) depth++;
        try
        {
            Assert.Equal(ShellScanStatus.Invalid,
                CommandSubstitutionScanner.ScanParsed(context, source, 0, doubleQuoted: false, out _, out var rejected, out _));
            Assert.Null(rejected);
        }
        finally
        {
            for (var level = 0; level < depth; level++) context.Exit();
        }
        Assert.True(context.TryTakeCommandSubstitution(source, 0, out var cached));
        Assert.Same(first, cached.Substitution);
    }

    [Fact]
    public void CachedBodiesDoNotBypassCommandNestingLimits()
    {
        var source = ShellSource.FromText("$(printf retained)");
        var context = new ShellScanContext();
        Assert.Equal(ShellScanStatus.Complete,
            CommandSubstitutionScanner.ScanParsedForLaterReuse(context, source, 0, doubleQuoted: false, out _, out _, out _));
        for (var depth = 0; depth < ShellScanContext.MaximumCommandDepth; depth++)
            Assert.True(context.TryEnterCommand());

        Assert.False(context.TryGetCommandSubstitution(source, 0, out _));
        Assert.Equal(ShellScanStatus.Invalid,
            CommandSubstitutionScanner.ScanParsed(context, source, 0, doubleQuoted: false, out _, out var rejected, out _));
        Assert.Null(rejected);
        var error = Assert.IsType<SyntaxError>(context.LimitError);
        Assert.Contains("Command nesting", error.Message);
    }

    [Fact]
    public void RetainedTreeContainsCompletedHereDocumentBodies()
    {
        var word = Tokenizer.ReadExpansionWord(ShellSource.FromText("$(cat <<'END'\nbody\nEND\n)"), ExpansionWordSyntax.Parameter, ShellQuoteKind.None);
        var part = Assert.IsType<CommandSubstitutionWordPart>(Assert.Single(word.Parts));
        var parsed = Assert.IsType<CommandSubstitutionSyntax.Parsed>(part.Substitution);
        var command = Assert.IsType<SimpleCommand>(Assert.Single(parsed.Script.Commands));
        var redirection = Assert.Single(command.Redirections);
        Assert.Equal("body\n", Assert.Single(redirection.Target.Parts).GetUtf8Text());
        Assert.NotNull(redirection.HereDocumentDelimiter);
        Assert.Equal("END", Assert.Single(redirection.HereDocumentDelimiter.Parts).GetUtf8Text());
    }

    [Fact]
    public void LegacySyntaxKeepsItsExecutionTimeFailure()
    {
        const string source = "`if`";
        var word = Tokenizer.ReadExpansionWord(ShellSource.FromText(source), ExpansionWordSyntax.Parameter, ShellQuoteKind.None);
        var part = Assert.IsType<CommandSubstitutionWordPart>(Assert.Single(word.Parts));
        var legacy = Assert.IsType<CommandSubstitutionSyntax.Legacy>(part.Substitution);
        Assert.Equal(source, legacy.Spelling.ToUtf8String());
        Assert.Equal("if", legacy.Source.ToUtf8String());
        Assert.Throws<SyntaxException>(() => Parser.Parse(legacy.Source.Bytes));
    }

    [Fact]
    public void DeferredHereDocumentCompletesWhenItsSourceIsRead()
    {
        var word = Tokenizer.ReadExpansionWord(ShellSource.FromText("$(cat <<END)"), ExpansionWordSyntax.Parameter,
            ShellQuoteKind.None);
        var part = Assert.IsType<CommandSubstitutionWordPart>(Assert.Single(word.Parts));
        var deferred = Assert.IsType<CommandSubstitutionSyntax.Deferred>(part.Substitution);
        Assert.Equal("cat <<END", deferred.Source.ToUtf8String());
        var script = Parser.Parse(deferred.Source.Bytes);
        var command = Assert.IsType<SimpleCommand>(Assert.Single(script.Commands));
        Assert.Empty(Assert.Single(Assert.Single(command.Redirections).Target.Parts).GetUtf8Text());
        var warning = Assert.Single(script.Locations?.GetReadDiagnostics(command).HereDocumentWarnings ?? []);
        Assert.Equal("END", warning.Delimiter.ToUtf8String());
    }

    private const string MatchingParenthesisEof = "unexpected EOF while looking for matching `)'\n";
    private const string MissingCaptureBodyOnLineTwo =
        "warning: here-document at line 2 delimited by end-of-file (wanted `END')\n";
    private const string PendingDocumentWarning = "warning: command substitution: 1 unterminated here-document\n";
    private const string ReadAheadWarning = "line 1: " + PendingDocumentWarning;

    [Theory]
    [BothExecutionModes("v=$(cat <<END); printf '<%s:%s>' \"$v\" \"$LINENO\"\nbody\nEND\nprintf '<%s>' \"$LINENO\"", "<body:3><4>", ReadAheadWarning, 0)]
    [BothExecutionModes("false && v=$(cat <<END)\nprintf tail\n", "", ReadAheadWarning
        + "line 2: warning: here-document at line 1 delimited by end-of-file (wanted `END')\n", 1)]
    [BothExecutionModes("false && v=$(cat <<END)\n$(printf forbidden >&2)\nEND\nprintf tail", "tail", ReadAheadWarning, 0)]
    [BothExecutionModes("exit 7\nv=$(cat <<END)\nbody\nEND", "", "", 7)]
    [BothExecutionModes("exit 7; v=$(cat <<END)\nbody\nEND", "", ReadAheadWarning, 7)]
    [BothExecutionModes("a=$(cat <<A) b=$(cat <<B); printf '<%s:%s>' \"$a\" \"$b\"\none\nA\ntwo\nB\nprintf tail", "<one:two>tail",
        ReadAheadWarning + "line 3: " + PendingDocumentWarning, 0)]
    [BothExecutionModes("v=$(cat <<FIRST <<SECOND); printf '<%s>' \"$v\"\none\nFIRST\ntwo\nSECOND", "<two>",
        "line 1: warning: command substitution: 2 unterminated here-documents\n", 0)]
    [BothExecutionModes("v=$(cat <<A <<B); printf '<%s:%s>' \"$v\" \"$LINENO\"\na\\\nb\nA\nx\\\ny\nB\nprintf '<%s>' \"$LINENO\"",
        "<xy:7><8>", "line 1: warning: command substitution: 2 unterminated here-documents\n", 0)]
    [BothExecutionModes("a=$(cat <<A) b=$(cat <<B); printf '<%s:%s:%s>' \"$a\" \"$b\" \"$LINENO\"\na\\\nb\nA\nx\\\ny\nB\nprintf '<%s>' \"$LINENO\"",
        "<ab:xy:7><8>", ReadAheadWarning + "line 4: " + PendingDocumentWarning, 0)]
    [BothExecutionModes("cat <<OUTER; v=$(cat <<INNER); printf '<%s>' \"$v\"\nin\nINNER\nout\nOUTER\nprintf tail", "out\n<in>tail",
        ReadAheadWarning, 0)]
    [BothExecutionModes("printf '<%s>' \"$(cat <<A)\"\none\nA\nprintf '<%s>' \"$(cat <<B)\"\ntwo\nB", "<one><two>",
        ReadAheadWarning + "line 4: " + PendingDocumentWarning, 0)]
    [BothExecutionModes("f() { printf '<%s>' \"$(cat <<END)\"; }\nbody\nEND\nf; f", "<body><body>", ReadAheadWarning, 0)]
    [BothExecutionModes("f() { printf '<%s>' \"$(cat <<END)\"; }; declare -f f\nbody\nEND",
        "f () \n{ \n    printf '<%s>' \"$(cat <<END\nbody\nEND\n)\"\n}\n", ReadAheadWarning, 0)]
    [BothExecutionModes("printf '<%s>' \"${missing:-$(cat <<END)\nbody\nEND\nsuffix}\"", "<body\nsuffix>", ReadAheadWarning, 0)]
    [BothExecutionModes("v=$((1 + $(cat <<END)\n4\nEND\n)); printf '<%s>' \"$v\"", "<5>", ReadAheadWarning, 0)]
    [BothExecutionModes("v=$(cat <<END) &\\\nbody\nEND\n& printf '<%s>' \"$v\"", "<body>", ReadAheadWarning, 0)]
    [BothExecutionModes("v=$((1 + $(cat <<END) )\\\n4\nEND\n); printf '<%s>' \"$v\"", "<5>", ReadAheadWarning, 0)]
    [BothExecutionModes("v=$(cat <<END); printf '<%s:%s>' \"$v\" 'head\nbody\nEND\nsuffix'", "<body:head\nsuffix>", ReadAheadWarning, 0)]
    [BothExecutionModes("arr[$(cat <<END)]=item\n0\nEND\nprintf '<%s>' \"${arr[0]}\"", "<item>", ReadAheadWarning, 0)]
    [BothExecutionModes("declare arr[\"$(cat <<END)\"]=item extra=other\n0\nEND\nprintf '<%s:%s>' \"${arr[0]}\" \"$extra\"",
        "<item:other>", ReadAheadWarning, 0)]
    [BothExecutionModes("declare -a arr=([$(cat <<END)]=item)\n0\nEND\nprintf '<%s>' \"${arr[0]}\"", "<item>", ReadAheadWarning, 0)]
    [BothExecutionModes("false && declare arr[$(cat <<END)]=unused\n$(printf skipped >&2)\nEND\nprintf '<%s:%s>' \"$?\" \"${arr[0]}\"",
        "<1:>", ReadAheadWarning, 0)]
    [BothExecutionModes("declare arr[$(cat <<A)]=first arr[$(cat <<B)]=second\n0\nA\n1\nB\nprintf '<%s:%s>' \"${arr[0]}\" \"${arr[1]}\"",
        "<first:second>", ReadAheadWarning + "line 3: " + PendingDocumentWarning, 0)]
    [BothExecutionModes("f() { arr[$(cat <<END)]=item\n0\nEND\nprintf '<%s>' \"${arr[0]}\"; }\ntext=$(declare -f f); unset -f f; eval \"$text\"; f",
        "<item>", ReadAheadWarning, 0)]
    [BothExecutionModes("arr[$(printf selector >&2; cat <<A)]=$(printf value; printf rhs >&2; cat <<B)\n0\nA\n!\nB\nprintf '<%s>' \"${arr[0]}\"",
        "<value!>", ReadAheadWarning + "line 3: " + PendingDocumentWarning + "rhsselector", 0)]
    [BothExecutionModes("cat <<OUTER\n<$(cat <<INNER)>\nbody\nINNER\nOUTER\nprintf tail", "tail", "line 1: " + MatchingParenthesisEof, 0)]
    public async Task PendingCaptureBodiesAreCollectedWhileReadingTheHeader(
        bool prepared, string source, string output, string diagnostics, int exitCode)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(diagnostics, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("printf before\n\ncat <<OUTER\nhead\n$(cat <<END)\nbody\nOUTER\nprintf '<%s>' \"$?\"",
        "before<1>", "line 5: warning: here-document at line 4 delimited by end-of-file (wanted `END')\n"
        + "line 3: " + MatchingParenthesisEof)]
    [BothExecutionModes("cat <<OUTER\n$(cat <<END\nbody\nOUTER\nprintf '<%s>' \"$?\"",
        "<1>", "line 3: " + MissingCaptureBodyOnLineTwo + "command substitution: line 4: " + MatchingParenthesisEof)]
    [BothExecutionModes("cat <<OUTER\n<$(cat <<END)>\nOUTER\nprintf '<%s>' \"$?\"",
        "<>\n<0>", "line 2: " + MissingCaptureBodyOnLineTwo
        + "line 1: warning: here-document at line 1 delimited by end-of-file (wanted `END')\n")]
    [BothExecutionModes("cat <<OUTER\n$(cat <<END)\n\nOUTER\nprintf tail",
        "\n\ntail", "line 3: " + MissingCaptureBodyOnLineTwo
        + "line 1: warning: here-document at line 1 delimited by end-of-file (wanted `END')\n")]
    [BothExecutionModes("printf before\neval 'cat <<OUTER\nhead\n$(cat <<END)\ntext\nOUTER\nprintf tail'\nprintf after",
        "beforetailafter", "line 9: warning: here-document at line 8 delimited by end-of-file (wanted `END')\n"
        + "eval: line 7: " + MatchingParenthesisEof)]
    public async Task ExpandedHereDocumentCaptureUsesTheReaderThatReachedEof(bool prepared, string source, string output, string diagnostics)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(diagnostics, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    private const string RejectedDocumentBody = "\n$(cat <<INNER)\nbody\nOUTER\n";
    private const string InnerDocumentWarning = " delimited by end-of-file (wanted `INNER')\n";
    private const string DocumentOnFirstLine =
        "line 3: warning: here-document at line 2" + InnerDocumentWarning + "line 1: " + MatchingParenthesisEof;
    private const string CompoundDocumentOnFirstLine =
        "line 6: warning: here-document at line 5" + InnerDocumentWarning + "line 4: " + MatchingParenthesisEof;
    private const string CompoundDocumentOnSecondLine =
        "line 7: warning: here-document at line 6" + InnerDocumentWarning + "line 5: " + MatchingParenthesisEof;

    [Theory]
    [BothExecutionModes("{ cat; } <<OUTER; printf same" + RejectedDocumentBody + "printf '<next:%s>' \"$?\"",
        "<next:1>", CompoundDocumentOnFirstLine, 0)]
    [BothExecutionModes("if :; then cat; fi <<OUTER || printf same" + RejectedDocumentBody + "printf '<next:%s>' \"$?\"",
        "<next:1>", CompoundDocumentOnFirstLine, 0)]
    [BothExecutionModes("! for x in one; do cat; done <<OUTER; printf same" + RejectedDocumentBody + "printf '<next:%s>' \"$?\"",
        "<next:1>", CompoundDocumentOnFirstLine, 0)]
    [BothExecutionModes("(cat) <<OUTER; printf '<same:%s>' \"$?\"" + RejectedDocumentBody + "printf '<next:%s>' \"$?\"",
        "<same:1><next:0>", DocumentOnFirstLine, 0)]
    [BothExecutionModes("(exit 7) | (exit 4)\n{ cat; } <<OUTER" + RejectedDocumentBody
        + "printf '<next:%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"",
        "<next:4:7 4>", CompoundDocumentOnSecondLine, 0)]
    [BothExecutionModes("f() { { cat; } <<OUTER; printf same" + RejectedDocumentBody + "printf function; }\nf || printf caller\n"
        + "printf '<next:%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"",
        "<next:1:1>", DocumentOnFirstLine, 0)]
    [BothExecutionModes("printf prior\n\nf() {\n:\n{ cat; } <<OUTER; printf same" + RejectedDocumentBody
        + "}\nf\nprintf '<next:%s>' \"$?\"",
        "prior<next:1>", "line 5: warning: here-document at line 4" + InnerDocumentWarning + "line 3: " + MatchingParenthesisEof, 0)]
    [BothExecutionModes("printf prior\n\n((\n1\n)) <<OUTER; printf same" + RejectedDocumentBody + "printf '<next:%s>' \"$?\"",
        "prior<next:1>", "line 5: warning: here-document at line 9" + InnerDocumentWarning + "line 8: " + MatchingParenthesisEof, 0)]
    [BothExecutionModes("printf prior\n[[ x ]] <<OUTER; printf same\n$(cat <<INNER)\n\n\nOUTER\nprintf '<next:%s>' \"$?\"",
        "priorsame<next:0>", "line 2: warning: here-document at line 7" + InnerDocumentWarning
        + "line 2: warning: here-document at line 6" + InnerDocumentWarning, 0)]
    [BothExecutionModes("v=$(\n{ cat; } <<OUTER" + RejectedDocumentBody + "{ cat; } <<SECOND\n$(cat <<OTHER)\nmore\nSECOND\n"
        + "printf inside\n); printf '<capt:%s:%s>' \"$?\" \"$v\"",
        "<capt:1:>", "line 16: warning: here-document at line 15" + InnerDocumentWarning
        + "command substitution: line 14: " + MatchingParenthesisEof, 0)]
    [BothExecutionModes("v=$( if :; then { cat; } <<OUTER; printf same" + RejectedDocumentBody + "printf inner; fi\n"
        + "printf inside ); printf '<capt:%s:%s>' \"$?\" \"$v\"",
        "<capt:1:>", "line 15: warning: here-document at line 14" + InnerDocumentWarning
        + "command substitution: line 13: " + MatchingParenthesisEof, 0)]
    [BothExecutionModes("f() {\nv=$(\n{ cat; } <<OUTER; printf same" + RejectedDocumentBody
        + "printf inside\n); printf '<capt:%s:%s>' \"$?\" \"$v\"\n}\nf\n",
        "<capt:1:>", "line 13: warning: here-document at line 12" + InnerDocumentWarning
        + "command substitution: line 11: " + MatchingParenthesisEof, 0)]
    [BothExecutionModes("cat <<FIRST\n$( { cat; } <<OUTER; printf same" + RejectedDocumentBody
        + "printf inside )\nFIRST\nprintf '<next:%s>' \"$?\"",
        "\n<next:0>", "line 6: warning: here-document at line 5" + InnerDocumentWarning
        + "command substitution: line 4: " + MatchingParenthesisEof, 0)]
    [BothExecutionModes("set -e; trap 'printf \"<exit:%s>\" \"$?\"' EXIT\n{ cat; } <<OUTER || printf same"
        + RejectedDocumentBody + "printf next", "<exit:2>", CompoundDocumentOnSecondLine, 2)]
    [BothExecutionModes("set -e; trap 'printf \"<exit:%s>\" \"$?\" >&2' EXIT\n{ cat; } 2>errors <<OUTER"
        + RejectedDocumentBody + "printf next", "", "", 2, CompoundDocumentOnSecondLine + "<exit:2>")]
    [BothExecutionModes("(exit 5)\nsource ./part; printf '<caller:%s>' \"$?\"\nprintf '<next:%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"",
        "<loaded:1:1><caller:0><next:0:0>",
        "./part: line 7: warning: here-document at line 6" + InnerDocumentWarning + "./part: line 5: " + MatchingParenthesisEof,
        0, null, "\n{ cat; } <<OUTER; printf same" + RejectedDocumentBody
            + "printf '<loaded:%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"\n")]
    public async Task RejectedHereDocumentUsesItsCommandUnitBoundary(
        bool prepared, string source, string output, string diagnostics, int exitCode, string? redirectedDiagnostics = null, string? loadedSource = null)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        if (loadedSource != null)
            host.AddFile("/part", loadedSource);
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(diagnostics, host.StandardError.TextContent);
        if (redirectedDiagnostics != null)
            Assert.Equal(redirectedDiagnostics, host.ReadFile("/errors"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task CaptureReadAheadPreservesRawBodyBytes()
    {
        byte[] source = [.. "printf '<%s>' \"$(cat <<END)\"\n"u8, 0xff, 0x0d, .. "\nEND"u8];
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new byte[] { (byte)'<', 0xff, 0x0d, (byte)'>' }, host.StandardOutput.Content.ToArray());
        Assert.Equal(ReadAheadWarning, host.StandardError.TextContent);
    }

    [Theory]
    [BothExecutionModes]
    public async Task ReadAheadBodyBytesSurviveAssignmentSelectorRendering(bool prepared)
    {
        byte[] source = [.. "declare -A arr; arr[$(cat <<'END')]=item\n"u8, 0xff, 0x0d,
            .. "\nEND\nprintf '<%s:%s>' \"${!arr[@]}\" \"${arr[$'\\377\\r']}\""u8];
        byte[] expected = [(byte)'<', 0xff, 0x0d, .. ":item>"u8];
        await using var host = new TestHost();
        var script = prepared ? Parser.Parse(source)
            : new ParsedScript([new ScriptCommand(ShellSource.FromBytes(source))]);
        var result = await new Engine().RunAsync(
            ShellEvaluationStartup.CreateForNewHost(script, EvaluationOptions.Default), host, CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.Content.ToArray());
        Assert.Equal(ReadAheadWarning, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("$(printf inner", 3)]
    [InlineData("$(printf inner |\n\n", 4)]
    [InlineData("$(printf inner\\\n", 4)]
    [InlineData("$(time\\\n", 5)]
    [InlineData("$(! \\\n", 4)]
    public async Task EndOfInputInCaptureReportsTheReachedScriptLine(string capture, int line)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("printf prior\nvalue=" + capture, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("prior", host.StandardOutput.TextContent);
        Assert.Equal($"line {line}: " + MatchingParenthesisEof, host.StandardError.TextContent);
    }

    [Theory]
    [InlineData("printf prior\nv=$(cat <<END\nbody\n)\nprintf tail", "prior",
        "line 5: " + MissingCaptureBodyOnLineTwo + "line 6: " + MatchingParenthesisEof, 2)]
    [InlineData("printf prior; printf '%s' \"$(cat <<END\nbody\n)\"", "",
        "line 3: warning: here-document at line 1 delimited by end-of-file (wanted `END')\nline 4: " + MatchingParenthesisEof, 2)]
    [InlineData("exit 7\nv=$(cat <<END\nbody\n)", "", "", 7)]
    [InlineData("printf prior\nv=$(cat <<END", "prior", "line 2: " + MissingCaptureBodyOnLineTwo + "line 3: " + MatchingParenthesisEof, 2)]
    [InlineData("printf prior\nv=$(cat <<END\\\n", "prior", "line 4: " + MatchingParenthesisEof, 2)]
    [InlineData("printf prior\nv=$(cat <<END\nbody\nEND\n", "prior", "line 5: " + MatchingParenthesisEof, 2)]
    [InlineData("printf prior\nv=$(cat <<FIRST <<SECOND\nbody\nFIRST\nbody\n)", "prior",
        "line 6: warning: here-document at line 4 delimited by end-of-file (wanted `SECOND')\nline 7: " + MatchingParenthesisEof, 2)]
    [InlineData("printf prior\nv=${x:-$(printf '%s' \"$(cat <<END\nbody\n)\")}\n", "prior",
        "line 4: " + MissingCaptureBodyOnLineTwo + "line 5: " + MatchingParenthesisEof, 2)]
    [InlineData("printf prior\na=(\"$(cat <<END\nbody\n)\")", "prior",
        "line 4: " + MissingCaptureBodyOnLineTwo + "line 5: " + MatchingParenthesisEof, 1)]
    [InlineData("printf prior\neval 'v=$(cat <<END\nbody\n)' && printf unexpected; printf tail", "priortail",
        "line 6: warning: here-document at line 4 delimited by end-of-file (wanted `END')\n" + "eval: line 7: " + MatchingParenthesisEof, 0)]
    public async Task EndOfInputInHereDocumentCaptureReportsAtTheReachedReadBoundary(
        string source, string output, string diagnostics, int exitCode)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(diagnostics, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task EndOfInputInConditionalCapturePreservesTheUnexpectedTokenByte()
    {
        var source = "printf prior\n[[ $(cat <<END\nbody\n) == body ]] && printf unexpected";
        await using var host = new TestHost();
        var result = await host.RunAsync(source, CancellationToken.None);

        byte[] diagnostic = [.. Utf8Text.Encode("line 4: " + MissingCaptureBodyOnLineTwo + "line 5: " + MatchingParenthesisEof).Span,
            .. "line 5: unexpected token `"u8, 0xff, .. "' in conditional command\n"u8];
        Assert.Equal(2, result.ExitCode);
        Assert.Equal("prior", host.StandardOutput.TextContent);
        Assert.Equal(diagnostic, host.StandardError.Content.ToArray());
    }

    [Fact]
    public void PreparedParserRejectsAnUnclosedHereDocumentCaptureAtTheInputEnd()
    {
        const string source = "printf prior\nv=$(cat <<END\nbody\n)\n";
        Assert.False(Parser.TryParse(source, out var script, out var error));
        Assert.Null(script);
        Assert.Equal(new SyntaxError(MatchingParenthesisEof.TrimEnd('\n'), source.Length), error);
    }

    [Fact]
    public void RetainedBodyPreservesInvalidUtf8LiteralBytes()
    {
        var source = ShellSource.FromBytes("$(printf '"u8.ToArray().Concat(new byte[] { 0xff }).Concat("')"u8.ToArray()).ToArray());
        var word = Tokenizer.ReadExpansionWord(source, ExpansionWordSyntax.Parameter, ShellQuoteKind.None);
        var part = Assert.IsType<CommandSubstitutionWordPart>(Assert.Single(word.Parts));
        var parsed = Assert.IsType<CommandSubstitutionSyntax.Parsed>(part.Substitution);
        var command = Assert.IsType<SimpleCommand>(Assert.Single(parsed.Script.Commands));
        Assert.Equal(new byte[] { 0xff }, Assert.Single(command.Words[1].Parts).GetUnexpandedValue().Bytes.ToArray());
        Assert.True(parsed.Source.Bytes.Equals(source.Bytes.Slice(2, source.Length - 3)));
    }
}
