using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tree;
namespace Lokad.Bash.Tests.EndToEnd;

public sealed class EvaluationForTestsEndToEnd
{
    private const string CaseForListStart = "case x in x) for k in ";
    private const string CaseForListEnd = "; do printf '<%s>' \"$k\"; : >body; done ;; esac";

    [Fact]
    public async Task OpenCaseRejectsEsacAsTheFirstForItemBeforeExecution()
    {
        var unit = CaseForListStart + "esac" + CaseForListEnd;
        var script = "printf prior >before\n" + unit + "\n: >after";
        Assert.Throws<SyntaxException>(() => Parser.Parse(script));

        await using var host = new TestHost();
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(host.StandardOutput.TextContent);
        Assert.Equal($"syntax error near unexpected token `esac'\n`{unit}'\n", host.StandardError.TextContent);
        Assert.Equal("prior", host.ReadFile("/before"));
        Assert.False(await EndToEndHarness.FileExistsAsync(host, "/body"));
        Assert.False(await EndToEndHarness.FileExistsAsync(host, "/after"));
    }

    [Theory]
    [BothExecutionModes("esac", 2, "")]
    [BothExecutionModes("esac next", 2, "")]
    [BothExecutionModes("\"esac\"", 0, "<esac>")]
    [BothExecutionModes("e\\sac", 0, "<esac>")]
    [BothExecutionModes("next esac", 0, "<next><esac>")]
    public async Task EvalReadsTheFirstForItemInTheOpenCase(
        bool prepared, string words, int evalStatus, string bodyOutput)
    {
        var unit = CaseForListStart + words + CaseForListEnd;
        var script = "printf prior >before\neval '" + unit.Replace("'", "'\"'\"'", StringComparison.Ordinal)
            + "'\nprintf '[%s]' \"$?\"; : >after";
        var expectedError = evalStatus == 0 ? "" :
            $"eval: line 2: syntax error near unexpected token `esac'\neval: line 2: `{unit}'\n";

        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(bodyOutput + $"[{evalStatus}]", host.StandardOutput.TextContent);
        Assert.Equal(expectedError, host.StandardError.TextContent);
        Assert.Equal("prior", host.ReadFile("/before"));
        Assert.Equal(evalStatus == 0, await EndToEndHarness.FileExistsAsync(host, "/body"));
        Assert.True(await EndToEndHarness.FileExistsAsync(host, "/after"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task BraceBodyRedirectionWrapsAllIterations()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "set -- a \"\" b; for x; { printf '<%s>' \"$x\"; } >out; printf tail",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("tail", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("<a><><b>", host.ReadFile("/out"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task BraceBodyCompletesHereDocumentOnEachIteration()
    {
        var result = await EvaluationTestHelper.RunAsync(
            "for x in a b; { cat <<END\n$x\nEND\n}");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("a\nb\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("IFS=:; value=left,right; for IFS in ,; do set -- $value; printf '<%s:%s:%s>' \"$#\" \"$1\" \"$2\"; done",
        "<2:left:right>")]
    [InlineData("set -- -ab; getopts ab option; printf '<%s>' \"$option\"; for OPTIND in 1; "
        + "do getopts ab option; printf '<%s>' \"$option\"; getopts ab option; printf '<%s>' \"$option\"; done",
        "<a><a><b>")]
    public async Task IterationPublishesLiveScalarShellState(string script, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(script);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [BothExecutionModes]
    public async Task SplitItemsKeepOwnedBytesAcrossJoiningAndRebinding(bool prepared)
    {
        const string script = "IFS=:; value=$'left::\\377'; suffix=:tail; saved=(); "
            + "for part in $value\"$suffix\"; do saved+=(\"$part\"); value=changed; done; "
            + "printf '<%s>' \"${saved[@]}\"";
        await using var host = new TestHost();

        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        byte[] expected = [.."<left><><"u8, 0xff, ..":tail>"u8];
        Assert.Equal(expected, host.StandardOutput.Content.ToArray());
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public async Task Evaluation_ForCommand_RebindsNamerefWithoutMutatingItsTarget()
    {
        var script = @"arr=(a b); i=1; declare -n ref='arr[i]'; for ref in x; do :; done; ref=updated; printf '<%s>:<%s>\n' ""${arr[1]}"" ""$x""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("<b>:<updated>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("target=old; first=one; second=two; declare -n ref=target; for ref in first second; do printf '<%s>\\n' \"$ref\"; ref=changed; done; printf '<%s>:<%s>:<%s>:<%s>\\n' \"$target\" \"$first\" \"$second\" \"$ref\"", "<one>\n<two>\n<old>:<changed>:<changed>:<changed>\n")]
    [InlineData("target=old; declare -n ref=target; for ref in; do ref=wrong; done; ref=changed; printf '<%s>\\n' \"$target\"", "<changed>\n")]
    [InlineData("readonly target=old; declare -n ref=target; for ref in first; do ref=changed; done; printf '<%s>:<%s>\\n' \"$target\" \"$first\"", "<old>:<changed>\n")]
    public async Task Evaluation_ForCommand_PreservesNamerefBindings(string script, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expected, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("readonly x=old", "$x", "<old>:1")]
    [InlineData("declare -ar x=(old keep)", "${x[1]}", "<keep>:1")]
    [InlineData("declare -nr x=old; old=original", "$x", "<original>:1")]
    public async Task ReadonlyLoopVariableSkipsBodyAndReportsFailure(string setup, string value, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(
            setup + "; for x in new later; do printf body; done; printf '<%s>:%s' \"" + value + "\" \"$?\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Equal("line 1: x: readonly variable\n", result.StdErr);
    }

    [Fact]
    public async Task ReadonlyLoopReportsTheEndOfTheContinuedVariableName()
    {
        var result = await EvaluationTestHelper.RunAsync(
            ":\nreadonly target=old\nfor \\\n tar\\\nget \\\n in seed; do printf body; done\n"
            + "printf '<%s:%s>' \"$?\" \"$target\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1:old>", result.StdOut);
        Assert.Equal("line 5: target: readonly variable\n", result.StdErr);
    }

    [Theory]
    [InlineData("''", "line 1: `': not a valid identifier\n")]
    [InlineData("'arr[1'", "line 1: `arr[1': not a valid identifier\n")]
    [InlineData("'arr[]'", "line 1: `arr[]': not a valid identifier\n")]
    [InlineData("$'bad\\377name'", "line 1: `bad\u00ffname': not a valid identifier\n")]
    public async Task InvalidNamerefLoopItemPreservesBindingAndDiagnosticBytes(string item, string expectedError)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "old=original; declare -n ref=old; for ref in " + item +
            "; do printf body; done; printf '%s:<%s>' \"$?\" \"$ref\"", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1:<original>", host.StandardOutput.TextContent);
        Assert.Equal(expectedError, System.Text.Encoding.Latin1.GetString(host.StandardError.Content.Span));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task InvalidNamerefLoopItemUsesLoopRedirectionAfterSuccessfulIteration()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "old=old; next=next; declare -n ref=old; " +
            "for ref in next bad-name old; do printf '<%s>' \"$ref\"; ref=changed; done 2>err; " +
            "printf '<%s>:<%s>:<%s>:<%s>' \"$?\" \"$ref\" \"$old\" \"$next\"", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<next><1>:<changed>:<old>:<changed>", host.StandardOutput.TextContent);
        Assert.Equal("line 1: `bad-name': not a valid identifier\n", host.ReadFile("/err"));
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("readonly x=old", "line 1: x: readonly variable\n", 1, "")]
    [InlineData("declare -nr x=old", "line 1: `bad-name': not a valid identifier\n", 0, "fallback:1")]
    public async Task TestedLoopAssignmentFailureDistinguishesReadonlyFromInvalidTarget(
        string setup, string expectedError, int exitCode, string expectedOutput)
    {
        var result = await EvaluationTestHelper.RunAsync(
            "set -e; " + setup + "; for x in bad-name; do printf body; done || printf 'fallback:%s' \"$?\"");

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
    }

    [Fact]
    public async Task InvalidNamerefLoopItemDoesNotTriggerErrexit()
    {
        var result = await EvaluationTestHelper.RunAsync(
            "set -e; declare -n ref=old; for ref in bad-name; do printf body; done; printf 'after:%s' \"$?\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("after:1", result.StdOut);
        Assert.Equal("line 1: `bad-name': not a valid identifier\n", result.StdErr);
    }

    [Theory]
    [InlineData("declare -a x=([2]=keep)", "${x[2]}")]
    [InlineData("declare -A x=([key]=keep)", "${x[key]}")]
    public async Task LoopAssignmentUpdatesElementZeroAndKeepsOtherEntries(string setup, string otherElement)
    {
        var result = await EvaluationTestHelper.RunAsync(
            setup + "; for x in new; do printf '<%s>' \"$x\"; done; printf '<%s>:<%s>' \"$x\" \"" + otherElement + "\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<new><new>:<keep>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidLoopNamePreservesEarlierEffectsAndSkipsItemExpansion(bool prepared)
    {
        await using var host = new TestHost();
        const string script = "set -e; printf prior >prior; " +
            "for bad-name in \"$(printf value >expanded)\"; do printf body >body; done; printf 'loop:%s' \"$?\"";
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("loop:1", host.StandardOutput.TextContent);
        Assert.Equal("line 1: `bad-name': not a valid identifier\n", host.StandardError.TextContent);
        Assert.Equal("prior", host.ReadFile("/prior"));
        Assert.False(host.FileExists("/expanded"));
        Assert.False(host.FileExists("/body"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("1name", "1name", 1)]
    [InlineData("na\\me", "na\\me", 1)]
    [InlineData("bad-\\\nname", "bad-name", 2)]
    [InlineData("$'n\\141me'", "'name'", 1)]
    [InlineData("$\"name\"", "\"name\"", 1)]
    [InlineData("prefix$({ printf x;   printf y; })", "prefix$({ printf x; printf y; })", 1)]
    [InlineData("prefix${hole:-${other:-$\\\n\"item\"}}", "prefix${hole:-${other:-\"item\"}}", 2)]
    [InlineData("prefix${hole:-'$\"item\"'}", "prefix${hole:-'$\"item\"'}", 1)]
    [InlineData("prefix`printf a\\\nb`", "prefix`printf ab`", 2)]
    [InlineData("prefix${hole:-`printf a\\\nb`}", "prefix${hole:-`printf ab`}", 2)]
    [InlineData("p${array[$(( $\"2\" ))]}z", "p${array[$(( \"2\" ))]}z", 1)]
    [InlineData("p${hole:-'$(($\"2\" + 1))'}$(( $\"3\" ))z", "p${hole:-'$(($\"2\" + 1))'}$(( \"3\" ))z", 1)]
    [InlineData("p$(( $\"2\" )\\\n)z", "p$(( \"2\" ))z", 2)]
    [InlineData("{", "{", 1)]
    public async Task InvalidLoopNamesReportUnexpandedSpelling(string token, string spelling, int line)
    {
        var result = await EvaluationTestHelper.RunAsync("for " + token + " in; do printf body; done");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal($"line {line}: `{spelling}': not a valid identifier\n", result.StdErr);
    }

    [Fact]
    public async Task ReplacingAnInvalidLoopNameExecutesWithTheNewName()
    {
        var parsed = Parser.Parse("for old-name in payload; do printf '%s' \"$item\"; done");
        var loop = Assert.IsType<ForCommand>(Assert.Single(parsed.Commands));
        var relatedCopy = loop with { Items = loop.Items.ToArray() };
        Assert.Equal("old-name", relatedCopy.InvalidName.ToUtf8String());

        var evaluation = new Evaluation.Evaluation(new ParsedScript([relatedCopy with { Name = "item" }]));
        await using var host = new TestHost();

        var result = await new Engine().RunAsync(evaluation, host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("payload", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public async Task InvalidLoopNameReportsTheSourcedLineThroughItsRedirection()
    {
        await using var host = new TestHost();
        host.AddFile("/loaded", ":\nfor 'item' in one; do printf body; done 2>log\nprintf '<%s>' \"$?\"\n");

        var result = await host.RunAsync(":\n:\nsource ./loaded", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("./loaded: line 2: `'item'': not a valid identifier\n", host.ReadFile("/log"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidLoopNameUsesTheCompletedUnitLine(bool prepared)
    {
        const string script = ":\nfor 'x' in one; do\n  printf body\ndone; : \\\n argument\n"
            + "printf 'after:%s' \"$LINENO\"\n";
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("after:6", host.StandardOutput.TextContent);
        Assert.Equal("line 5: `'x'': not a valid identifier\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(":\n:\nfor value in item\ndo\n for 'reject' in item\n do\n printf body\n done\ndone\n", 3)]
    [InlineData(":\nouter()\n{\ncase yes in\n yes) for value in item\n do\n for 'reject' in item\n do\n printf body\n done\n"
        + " done;;\nesac\n}\nouter\n", 5)]
    public async Task InvalidLoopNameUsesTheNearestEnclosingExecutionLine(string script, int line)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal($"line {line}: `'reject'': not a valid identifier\n", result.StdErr);
    }

    [Fact]
    public async Task InvalidLoopNameInEvalUsesTheLastWordBeforeTrailingRedirections()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(":\neval \"for 'x' in value; do\n :\ndone\" 2>log \\\n >out\nprintf after\n",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("after", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("line 6: `'x'': not a valid identifier\n", host.ReadFile("/log"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task DisplayedFunctionRetainsItsInvalidLoopNameUntilInvocation()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "f(){ for \"name\" in one; do printf body; done; }; " +
            "declare -f f >display; eval \"$(declare -f f)\"; printf ready; f; printf ':%s' \"$?\"",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("ready:1", host.StandardOutput.TextContent);
        Assert.Equal("line 2: `\"name\"': not a valid identifier\n", host.StandardError.TextContent);
        Assert.Contains("for \"name\" in one;", host.ReadFile("/display"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task RuntimeSourcePreservesInvalidLoopNameBytes()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("eval $'for bad\\377name in one; do :; done'", CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("line 1: `bad\u00ffname': not a valid identifier\n",
            System.Text.Encoding.Latin1.GetString(host.StandardError.Content.Span));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task InvalidLoopNameInsideSubstitutionIsAReachedFailure()
    {
        var result = await EvaluationTestHelper.RunAsync(
            "if false; then for \"never\"; do printf body; done; fi; " +
            "value=$(for bad-name in one; do printf body; done); printf 'status:%s value:<%s>' \"$?\" \"$value\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("status:1 value:<>", result.StdOut);
        Assert.Equal("line 4: `bad-name': not a valid identifier\n", result.StdErr);
    }

    [Fact]
    public async Task Evaluation_ForCommand_ExecutesBodyForEachItem()
    {
        // This test verifies that a "for" loop iterates over each list item in order.
        // The script "for i in a b; do echo $i; done" must emit "a\nb\n" with no STDERR and exit 0.
        // If iteration is skipped or order is wrong, STDOUT will not match.
        var script = @"for i in a b; do echo $i; done";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a\nb\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [BothExecutionModes("", "0")]
    [BothExecutionModes("! ", "1")]
    public async Task ExplicitEmptyForListPreservesBindingAndOpensTrailingRedirection(
        bool prepared, string prefix, string loopStatus)
    {
        await using var host = new TestHost();
        var script = "item=prior\n" + prefix + "for item in; do printf body; done >output\n"
            + "printf '<%s:%s>' \"$?\" \"$item\"";
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal($"<{loopStatus}:prior>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Empty(host.ReadFile("/output"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task Evaluation_ForCommand_NegationInvertsExitStatus()
    {
        // This test verifies that "!" negates the exit status of a "for" loop.
        // The script "! for i in a; do echo $i; done" must still echo "a\n" but return exit code 1.
        // If negation is ignored, the exit code would remain 0.
        var script = @"! for i in a; do echo $i; done";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_ForCommand_GlobbedItemsWithIfBody()
    {
        // This test verifies that for-loops can iterate over globbed directory items and execute
        // nested if statements without syntax errors.
        // The script uses */ and .*/ globs, so STDERR must remain empty and exit code must be 0.
        var script = @"for d in */ .*/; do if [ -d ""$d"" ]; then echo ""$d""; fi; done";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.NotEmpty(result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.NotEqual(2, result.ExitCode);
    }
}
