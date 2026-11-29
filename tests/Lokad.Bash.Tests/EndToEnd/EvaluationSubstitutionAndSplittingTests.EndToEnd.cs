using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tree;
namespace Lokad.Bash.Tests.EndToEnd;

public sealed class EvaluationSubstitutionAndSplittingTestsEndToEnd
{
    private const string ReportForegroundStatus = "printf '<%s|%s>' \"$?\" \"${PIPESTATUS[*]-unset}\"";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShellIdentityInBracedOperandsFailsAtTheReachedBoundary(bool prepared)
    {
        const string script = """
            value=old
            value="$(printf quiet >&2)${value:-$$(open}"
            printf '<%s|%s>' "$?" "$value"
            value=$(printf kept >&2)${value:-$(printf quiet >&2)$${open}
            printf '<%s|%s>' "$?" "$value"
            true || value="${value:-$${skipped}"
            printf '<%s|%s>' "$?" "$value"
            """;

        await using var host = new TestHost();
        using var owner = host.MemoryBudget.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1|old><1|old><0|old>", host.StandardOutput.TextContent);
        Assert.Equal("command substitution: line 3: unexpected EOF while looking for matching `\"'\n"
            + "keptline 4: bad substitution: no closing `}' in $(printf kept 1>&2)${value:-$(printf quiet 1>&2)$${open}\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuotedShellIdentityFailurePrecedesEffectsInItsOwnQuote(bool prepared)
    {
        const string script = """
            value=old
            true || value="$$(quiet"
            value="$(printf suppressed >&2)$$(open"
            printf '<%s|%s>' "$?" "$value"
            value="$(printf kept >&2)""$${open"
            printf '<%s|%s>' "$?" "$value"
            value="$$(if )"
            printf '<%s|%s>' "$?" "$value"
            value="$$(
            open"
            printf '<%s|%s>' "$?" "$value"
            """;

        await using var host = new TestHost();
        using var owner = host.MemoryBudget.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1|old><1|old><1|old><1|old>", host.StandardOutput.TextContent);
        Assert.Equal("command substitution: line 4: unexpected EOF while looking for matching `\"'\n"
            + "keptline 5: bad substitution: no closing `}' in \"$(printf kept 1>&2)\"\"$${open\"\n"
            + "command substitution: line 8: syntax error near unexpected token `)'\n"
            + "command substitution: line 8: `if )\"'\n"
            + "command substitution: line 12: unexpected EOF while looking for matching `\"'\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShellIdentityLeavesBracketsToTheSurroundingWord(bool prepared)
    {
        const string script = """
            parent=$$
            suffix=Z
            value="$$[4 + 0"
            [[ $value == "$parent"'[4 + 0' ]] || exit 11
            value="${missing:-$$[$(printf %s "$suffix")}"
            [[ $value == "$parent"'[Z' ]] || exit 12
            [[ "$\
            $[left" == "$parent"'[left' ]] || exit 13
            [[ "$$$$[left" == "$parent$parent"'[left' ]] || exit 14
            [[ "$$$[3 + 4]" == "${parent}7" ]] || exit 15
            [[ "\$$[3 + 4]" == '$7' ]]
            """;

        await using var host = new TestHost();
        using var owner = host.MemoryBudget.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(host.StandardOutput.Content.IsEmpty);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnquotedShellIdentityLeavesFollowingBytesToTheWordReader(bool prepared)
    {
        const string script = """
            parent=$$
            value=$${open
            [[ $value == "$parent"'{open' ]] || exit 11
            value=$${word:-"A B"}
            [[ $value == "$parent"'{word:-A B}' ]] || exit 12
            value=${unset:-$${word:-A\ B}}
            [[ $value == "$parent"'{word:-A B}' ]] || exit 13
            set -- $${word:-A B}
            [[ $# == 2 && $1 == "$parent"'{word:-A' && $2 == 'B}' ]] || exit 14
            set -- $$[4 + 0]
            [[ $# == 3 && $1 == "$parent"'[4' && $2 == + && $3 == '0]' ]]
            """;

        await using var host = new TestHost();
        using var owner = host.MemoryBudget.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(host.StandardOutput.Content.IsEmpty);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShellIdentityExpandsInForksAndGeneratedDocumentOperands(bool prepared)
    {
        const string script = """
            parent=$$
            [[ $parent =~ ^[1-9][0-9]*$ && "${$}" == "$parent" && ${#$} == ${#parent} ]] || exit 11
            IFS= read -r document <<DOC
            ${missing:-"$"${ignored}}
            DOC
            [[ $document == "${parent}{ignored}" ]] || exit 12
            [[ "$(printf %s "$(( $$ + 0 ))")" == "$parent" ]] || exit 13
            ( [[ $$ == "$parent" ]] ) || exit 14
            printf '%s\n' "$parent" | { IFS= read -r observed; [[ $$ == "$observed" ]]; } || exit 15
            result=$(eval 'printf "%s" "${$}"')
            [[ $result == "$parent" ]] || exit 16
            quoted="${missing:-$$(printf "%s" "A B")}"
            [[ $quoted == "$parent"'(printf "%s" "A B")' ]]
            """;

        await using var host = new TestHost();
        using var owner = host.MemoryBudget.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(host.StandardOutput.Content.IsEmpty);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedShellIdentityFollowsTheReplacedShell(bool prepared)
    {
        const string script = """
            parent=$$
            verify='[[ $$ == "$1" && $$ != "$2" && $$ =~ ^[1-9][0-9]*$ ]]'
            bash -c 'before=$$; [[ $before != "$2" ]] || exit 20; exec bash -c "$1" _ "$before" "$2"' _ "$verify" "$parent" || exit 21
            (exec bash -c '[[ $$ != "$1" && $$ =~ ^[1-9][0-9]*$ ]]' _ "$parent") || exit 22
            exec bash -c '[[ $$ == "$1" && $$ =~ ^[1-9][0-9]*$ ]]' _ "$parent"
            """;

        await using var host = new TestHost();
        using var owner = host.MemoryBudget.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(host.StandardOutput.Content.IsEmpty);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("printf '[%s]' \"$value\"", "[temporary][caller]")]
    [InlineData("f", "[temporary][temporary][caller]")]
    [InlineData("printf '[%s]' \"$value\" | cat", "[temporary][caller]")]
    [InlineData("(printf '[%s]' \"$value\"; printf '[%s]' \"$value\")", "[temporary][caller][temporary]")]
    [InlineData("printf '[%s]' \"$value\" >missing/file", "[caller]")]
    public async Task AssignmentCaptureRetiresPrefixesAtTheReachedCommandBoundary(string command, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            value=caller
            f() { printf '[%s]' "$value"; printf '[%s]' "$value"; }
            value=temporary recorded=$({{command}}; printf '[%s]' "$value") eval 'printf "%s" "$recorded"'
            printf ':%s' "$value"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected + ":caller", result.StdOut);
    }

    [Theory]
    [InlineData("value+=tail", "callertail")]
    [InlineData("export value", "temporary")]
    [InlineData("declare value=changed", "caller")]
    [InlineData("other=arg printf -v value %s changed", "changed")]
    [InlineData("value=inner printf -v value %s changed", "changed")]
    public async Task AssignmentCapturePublishesOnlyWritesThatSurvivePrefixRetirement(string command, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            value=caller
            value=temporary recorded=$({{command}}; printf '%s' "$value") eval 'printf "%s" "$recorded"'
            printf ':%s' "$value"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected + ":caller", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task NestedAssignmentCapturesRestoreTheOriginalSlotsOfOverlappingPrefixes()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            value=caller
            value=outer observed=$(
                value=inner written=$(printf '[%s]' "$value"; printf '[%s]' "$value") eval 'printf "%s" "$written"'
                printf '[%s]' "$value"
            ) eval 'printf "%s" "$observed"'
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[inner][caller][caller]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("", "<1|unset>")]
    [InlineData("! (exit 7) | :\n", "<1|1>")]
    [InlineData("(exit 7) | (exit 3)\n", "<3|7 3>")]
    public async Task RejectedBarePrefixRecoversTheReachedRootStatus(string before, string expected)
    {
        var script = before + "value=$(!;); printf skipped\n" + ReportForegroundStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Contains("syntax error near unexpected token `)'", host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("eval", false)]
    [InlineData("source", false)]
    [InlineData("eval", true)]
    [InlineData("source", true)]
    public async Task RejectedBarePrefixPublishesInTheLoadedReader(string builtin, bool testedWithErrexit)
    {
        var reader = "(exit 7) | (exit 3)\nvalue=$(!;)\n" + ReportForegroundStatus + "\n";
        var invocation = builtin == "eval" ? "eval " + ShellArgumentEscaping.EscapeArgument(reader) : "source ./reader";
        var script = (testedWithErrexit ? "set -e; if " + invocation + "; then printf then; else printf else; fi" : invocation)
            + "\n" + ReportForegroundStatus;

        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            if (builtin == "source")
                host.AddFile("/reader", reader);
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(testedWithErrexit ? "<1|1>then<0|0>" : "<1|1><0|0>", host.StandardOutput.TextContent);
            Assert.Contains("syntax error near unexpected token `)'", host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task RejectedBarePrefixPublishesBeforeAForkedReaderExits()
    {
        var action = ShellArgumentEscaping.EscapeArgument(ReportForegroundStatus + " >trap-out");
        var script = "( trap " + action + " EXIT; source ./reader; printf skipped )\n" + ReportForegroundStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            host.AddFile("/reader", "(exit 7) | (exit 3)\nvalue=$(!;)\nprintf skipped >later\n");
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<1|1>", host.StandardOutput.TextContent);
            Assert.Equal("<1|1>", host.ReadFile("/trap-out"));
            Assert.False(await EndToEndHarness.FileExistsAsync(host, "/later"));
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("$(!;)", "XY")]
    [InlineData("$(printf yielded; time;)", "XyieldedY")]
    public async Task HereDocumentExpandsTheAuthoredTerminatedBarePrefix(string substitution, string expected)
    {
        var script = "TIMEFORMAT=\nread -r value <<EOF\nX" + substitution + "Y\nEOF\nprintf '%s' \"$value\"\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Empty(host.StandardError.Content.ToArray());
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("earlier body line\nX$(!)Y", 3, ")", "!)Y")]
    [InlineData("X$(printf skipped >effect;\ntime)Y", 4, ")", "time)Y")]
    [InlineData("X$(ti\\\nme)Y", 3, ")", "time)Y")]
    [InlineData("X$(;)Y", 3, ";", ";)Y")]
    [InlineData("X${unset_value:-$(printf >)}Y", 3, ")", "printf >)}Y")]
    [InlineData("X$(read -r inner <<INNER >\ninput\nINNER\n)Y", 5, "newline", "read -r inner <<INNER >")]
    public async Task HereDocumentReportsTheReachedCaptureToken(string body, int line, string token, string spelling)
    {
        var script = "value=seed\nread -r value <<EOF\n" + body + "\nEOF\nprintf '<%s|%s>' \"$?\" \"$value\"\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<1|seed>", host.StandardOutput.TextContent);
            Assert.Equal($"command substitution: line {line}: syntax error near unexpected token `{token}'\n"
                + $"command substitution: line {line}: `{spelling}'\n", host.StandardError.TextContent);
            Assert.False(await EndToEndHarness.FileExistsAsync(host, "/effect"));
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("2>diagnostic", true)]
    [InlineData("2>&-", false)]
    public async Task HereDocumentCaptureDiagnosticUsesTheReachedStderr(string redirect, bool writesFile)
    {
        var script = "read -r value " + redirect + " <<EOF\nλ$(time)€\r\nEOF\n" + ReportForegroundStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<1|unset>", host.StandardOutput.TextContent);
            Assert.Empty(host.StandardError.Content.ToArray());
            if (writesFile)
                Assert.Equal("command substitution: line 2: syntax error near unexpected token `)'\n"
                    + "command substitution: line 2: `time)€\r'\n", host.ReadFile("/diagnostic"));
            else
                Assert.False(await EndToEndHarness.FileExistsAsync(host, "/diagnostic"));
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("", "X$(!)Y", "<1|unset>")]
    [InlineData("true\n", "X$(!)Y", "<1|1>")]
    [InlineData("(exit 7) | (exit 3)\n", "X$(!)Y", "<3|7 3>")]
    [InlineData("", "X$(printf incomplete", "<1|unset>")]
    [InlineData("", "X$(printf 'unclosed quote", "<1|1>")]
    [InlineData("", "$(read -r inner <<INNER)\nbody", "<1|1>")]
    public async Task RejectedHereDocumentDiscardsTheRootUnit(string previous, string body, string expected)
    {
        var script = previous + "read -r value <<EOF; printf same\n" + body + "\nEOF\n" + ReportForegroundStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("( : )", "<3|3>")]
    [InlineData(": | read -r value", "<3|0 3>")]
    [InlineData("./absent", "<3|3>")]
    public async Task RejectedHereDocumentPublishesTheFailedChildStatus(string command, string expected)
    {
        var script = "(exit 7) | (exit 3)\n" + command + " <<EOF\nX$(!)Y\nEOF\n" + ReportForegroundStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("set -e\n", "read -r value 2>errors <<EOF || printf skipped", "X$(!)Y", "<2|0>", 4)]
    [InlineData("", "read -r value 2>errors <<EOF; printf skipped", "X$(printf '%s' \"$(!)\")Y", "<2|2>", 3)]
    public async Task RejectedHereDocumentRunsExitWithItsReachedStatusAndStderr(
        string options, string command, string body, string exitState, int line)
    {
        var action = ShellArgumentEscaping.EscapeArgument(ReportForegroundStatus + " >&2");
        var script = options + "trap " + action + " EXIT\n" + command + "\n" + body + "\nEOF\nprintf skipped\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(2, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Empty(host.StandardOutput.Content.ToArray());
            Assert.Empty(host.StandardError.Content.ToArray());
            var diagnostics = host.ReadFile("/errors");
            Assert.StartsWith($"command substitution: line {line}: syntax error near unexpected token `)'\n", diagnostics);
            Assert.EndsWith(exitState, diagnostics);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("source", false)]
    [InlineData("eval", false)]
    [InlineData("source", true)]
    public async Task RejectedHereDocumentPublishesStatusInTheLoadedReader(string builtin, bool forked)
    {
        var content = "(exit 7) | (exit 3)\nread -r value <<EOF; printf skipped\nX$(!)Y\nEOF\n" + ReportForegroundStatus + "\n";
        var invocation = builtin == "source" ? "source ./reader" : "eval " + ShellArgumentEscaping.EscapeArgument(content);
        var action = ShellArgumentEscaping.EscapeArgument(ReportForegroundStatus + " >trap-out");
        var script = (forked ? "( trap " + action + " EXIT; " + invocation + "; printf skipped )" : invocation)
            + "\n" + ReportForegroundStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            if (builtin == "source")
                host.AddFile("/reader", content);
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(forked ? "<1|1>" : "<1|1><0|0>", host.StandardOutput.TextContent);
            if (forked)
                Assert.Equal("<1|1>", host.ReadFile("/trap-out"));
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task RejectedHereDocumentStopsTheEnclosingCapture()
    {
        const string script = "captured=$(\nprintf earlier\n(exit 7) | (exit 3)\nread -r value <<EOF\nX$(!)Y\nEOF\n"
            + "printf skipped\n)\nprintf '<%s|%s>' \"$?\" \"$captured\"\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<1|earlier>", host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("read -r value")]
    [InlineData("{ :; }")]
    [InlineData("value=ready")]
    public async Task RejectedHereDocumentKeepsOnlyTheReachedRedirection(string command)
    {
        var script = ": seed\n" + command + " 2>errors <<EOF 3>late\nX$(!)Y\nEOF\nprintf after >&2\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Empty(host.StandardError.Content.ToArray());
            Assert.EndsWith("after", host.ReadFile("/errors"));
            Assert.False(await EndToEndHarness.FileExistsAsync(host, "/late"));
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("source")]
    [InlineData("eval")]
    public async Task RejectedHereDocumentPreservesWithinTheLoadedInvocation(string builtin)
    {
        const string reader = "read -r value 2>errors <<EOF\nX$(!)Y\nEOF\nprintf inside >&2\n";
        var invocation = builtin == "source" ? "source ./reader" : "eval " + ShellArgumentEscaping.EscapeArgument(reader);
        var script = invocation + " 2>invocation\nprintf parent >&2\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            if (builtin == "source")
                host.AddFile("/reader", reader);
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("parent", host.StandardError.TextContent);
            Assert.EndsWith("inside", host.ReadFile("/errors"));
            Assert.Empty(host.ReadFile("/invocation"));
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task RejectedHereDocumentKeepsTheCapturedChildsExitMapping()
    {
        const string script = "captured=$(trap 'printf child >&2' EXIT\nread -r value 2>errors <<EOF\nX$(!)Y\nEOF\n"
            + "printf skipped\n)\nprintf '<%s|%s>' \"$?\" \"$captured\"; printf parent >&2\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<1|>", host.StandardOutput.TextContent);
            Assert.Equal("parent", host.StandardError.TextContent);
            Assert.EndsWith("child", host.ReadFile("/errors"));
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    private const string ReportPipelineBinding = "printf '<%s|%s|%s>' \"$?\" \"${PIPESTATUS[*]-unset}\" \"${PIPESTATUS@a}\"\n";
    private const string RejectedDocument = "read -r value <<EOF\nX$(!)Y\nEOF\n";

    [Theory]
    [InlineData(RejectedDocument)]
    [InlineData("read -r value <<EOF\nX$(printf incomplete\nEOF\n")]
    [InlineData("f() { :; }\n" + RejectedDocument)]
    [InlineData("for item in; do :; done\n" + RejectedDocument)]
    [InlineData("value=$(!;)\n")]
    public async Task FreshCaptureRecoveryKeepsTheEmptyPipelineBinding(string rejection)
    {
        var script = rejection + ReportPipelineBinding + "(exit 7) | (exit 3)\n" + ReportPipelineBinding + "declare -p PIPESTATUS\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<1|unset|a><3|unset|a>declare -a PIPESTATUS=()\n", host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task RecoveredPipelineBindingKeepsItsEmptyArrayDuringElementAndWholeAssignments()
    {
        const string script = RejectedDocument + "PIPESTATUS=(8 9)\n"
            + "assigned=$((PIPESTATUS[0]=8)) observed=${PIPESTATUS[0]-missing}\n"
            + "printf '<%s|%s>' \"$assigned\" \"$observed\"\nreadonly -a PIPESTATUS=(1 2)\ndeclare -p PIPESTATUS\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<8|missing>declare -ar PIPESTATUS=()\n", host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("( unset PIPESTATUS; ", ")\n")]
    [InlineData("f() { local -a PIPESTATUS=(8); ", "}\nf\n")]
    public async Task RecoveredPipelineBindingSurvivesChildResetAndLocalShadowing(string enter, string leave)
    {
        var script = RejectedDocument + enter + ReportPipelineBinding + leave + ReportPipelineBinding;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<0|0|a><0|unset|a>", host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task UnsettingTheRecoveredPipelineBindingResumesPublication()
    {
        const string script = RejectedDocument + "unset PIPESTATUS\n(exit 7) | (exit 3)\n" + ReportPipelineBinding;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<3|7 3|a>", host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstLoadedReaderKeepsItsRecoveredPipelineBindingInTheCaller(bool source)
    {
        const string reader = RejectedDocument + ReportPipelineBinding;
        var invocation = source ? "source ./reader" : "eval " + ShellArgumentEscaping.EscapeArgument(reader);
        var script = invocation + "\n" + ReportPipelineBinding;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            if (source)
                host.AddFile("/reader", reader);
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<1|unset|a><0|unset|a>", host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    private static async Task<int> RunSubstitutionFixtureAsync(string script, TestHost host, bool prepared) => prepared
        ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
        : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

    private const string ReportLineAndStatus = "printf '<%s|%s>' \"$LINENO\" \"$?\"\n";
    private const string BadDocumentBody = "$( ! )\nDOC\n";
    private const string DiscardedDocumentCommand = ": <<DOC\n" + BadDocumentBody;

    [Theory]
    [InlineData("")]
    [InlineData(DiscardedDocumentCommand)]
    public async Task UnsettingTemporaryIfsReexposesTheInitialBinding(string prior)
    {
        const string inspect = "printf '<%s|%s>' \"${IFS+set}\" \"${IFS-unset}\"\n";
        var script = prior + "IFS=: eval " + ShellArgumentEscaping.EscapeArgument("unset IFS; " + inspect) + "\n" + inspect;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<set| \t\n><set| \t\n>", host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task ASubshellCanUnsetItsOwnInitialIfs()
    {
        const string inspect = "printf '<%s>' \"${IFS-unset}\"\n";
        const string script = "( unset IFS; " + inspect + ")\n" + inspect;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<unset>< \t\n>", host.StandardOutput.TextContent);
            Assert.Empty(host.StandardError.Content.ToArray());
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData(DiscardedDocumentCommand, "<2|1><3|0>")]
    [InlineData(": <<DOC\nhead\n$( ! )\ntail\nDOC\n", "<2|1><3|0>")]
    [InlineData(": <<DOC; printf skipped\n" + BadDocumentBody, "<2|1><3|0>")]
    [InlineData("printf \\\n%s \\\nskipped <<DOC\n" + BadDocumentBody, "<3|1><4|0>")]
    [InlineData("value=seed \\\n: <<DOC\n" + BadDocumentBody, "<2|1><3|0>")]
    [InlineData(": <<FIRST <<DOC\nfirst\nsecond\nFIRST\n" + BadDocumentBody, "<2|1><3|0>")]
    [InlineData(DiscardedDocumentCommand + ": <<GOOD\nfirst\nsecond\nGOOD\n", "<6|0><7|0>")]
    [InlineData("false && : <<DOC\n" + BadDocumentBody, "<4|1><5|0>")]
    [InlineData(": <<'DOC'\n" + BadDocumentBody, "<4|0><5|0>")]
    [InlineData(": <<DOC\n`printf incomplete\nDOC\n", "<2|1><3|0>")]
    public async Task RejectedDocumentRebasesTheRemainingReaderLines(string prior, string expected)
    {
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(prior + ReportLineAndStatus + ReportLineAndStatus, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("{\n" + DiscardedDocumentCommand + "printf skipped\n}\n", "<3|1><4|0>")]
    [InlineData("{\n:\n} <<DOC\n" + BadDocumentBody, "<6|1><7|0>")]
    [InlineData("f() {\n" + DiscardedDocumentCommand + "printf skipped\n}\nf\n", "<8|1><9|0>")]
    [InlineData("(\n" + DiscardedDocumentCommand + ReportLineAndStatus + ")\n", "<7|1><8|0>")]
    [InlineData(": <<DOC | :\n" + BadDocumentBody, "<4|1><5|0>")]
    public async Task DocumentFailureAdjustsOnlyTheReaderThatResumesItsUnit(string prior, string expected)
    {
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(prior + ReportLineAndStatus + ReportLineAndStatus, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task SuccessiveDiscardedDocumentsRebaseLaterCommandsAndDiagnostics()
    {
        const string script = DiscardedDocumentCommand + ReportLineAndStatus
            + ": <<DOC\nhead\n$( ! )\ntail\nDOC\n"
            + "declare -p absent\n" + ReportLineAndStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<2|1><5|1>", host.StandardOutput.TextContent);
            Assert.Contains("command substitution: line 4: syntax error", host.StandardError.TextContent);
            Assert.Contains("line 4: declare: absent: not found", host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task StreamedParserDiagnosticUsesTheRebasedReaderCoordinate()
    {
        const string script = DiscardedDocumentCommand + "for ((; ; ; extra)); do :; done\n";
        await using var host = new TestHost();
        Assert.Equal(2, (await host.RunAsync(script, CancellationToken.None)).ExitCode);
        Assert.Contains("line 2: syntax error: `;' unexpected", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(true, "<2|1><3|0><2|0><3|0>")]
    [InlineData(false, "<7|1><8|0><7|0><8|0>")]
    public async Task ALoadedReaderRestoresItsCallersLineCount(bool source, string expected)
    {
        const string reader = DiscardedDocumentCommand + ReportLineAndStatus + ReportLineAndStatus;
        var invocation = source ? ". ./reader" : "eval " + ShellArgumentEscaping.EscapeArgument(reader);
        var script = invocation + "\n" + ReportLineAndStatus + ReportLineAndStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            if (source)
                host.AddFile("/reader", reader);
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task FunctionExitActionRebasesItsOwnReaderLines()
    {
        var action = ShellArgumentEscaping.EscapeArgument(DiscardedDocumentCommand + ReportLineAndStatus + ReportLineAndStatus);
        var script = "f() { trap " + action + " EXIT; exit 0; }\nf\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<2|1><3|0>", host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    private const string MalformedArithmeticHeader = "$(for (( ; ; ; )); do :; done)";
    private const string UnclosedBacktickBody = "prefix `printf sample";
    private const string UnclosedParameterBody = "prefix ${v:-sample";
    private const string InspectDocumentStatus = "printf '<%s|%s>' \"$?\" \"${PIPESTATUS[*]-unset}\"\n";

    [Theory]
    [InlineData(MalformedArithmeticHeader, 2, "`;' unexpected", " ; ; ; ", 0)]
    [InlineData("$(for (( 1 )); do :; done)", 2, "arithmetic expression required", " 1 ", 0)]
    [InlineData("head\n$(\nfor (( ; ; ; )); do :; done)", 3, "`;' unexpected", " ; ; ; ", 0)]
    [InlineData("head\n${v:-$(\nfor (( ; ; ; )); do :; done)}", 3, "`;' unexpected", " ; ; ; ", 0)]
    [InlineData("$(\n:\n: $(\nfor (( ; ; ; )); do :; done)\n)", 5, "`;' unexpected", " ; ; ; ", 2)]
    public async Task HereDocumentCaptureReportsArithmeticHeaderAtTheReachedLine(string body, int line, string reason,
        string expression, int status)
    {
        var script = ": <<DOC\n" + body + "\nDOC\n" + InspectDocumentStatus;
        var prefix = $"command substitution: line {line}: syntax error: ";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(status, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(status == 0 ? "<1|unset>" : "", host.StandardOutput.TextContent);
            Assert.Equal(prefix + reason + "\n" + prefix + $"`(({expression}))'\n", host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData(UnclosedBacktickBody + "\nlast", "bad substitution: no closing \"`\" in `printf sample\nlast\n\n")]
    [InlineData("first\n" + UnclosedBacktickBody + "\\\nlast", "bad substitution: no closing \"`\" in `printf samplelast\n\n")]
    [InlineData("first \\`literal `printf sample", "bad substitution: no closing \"`\" in `printf sample\n\n")]
    [InlineData("prefix ${v:-`printf sample}", "bad substitution: no closing `}' in prefix ${v:-`printf sample}\n\n")]
    [InlineData("${a:-${b:-`printf sample}}", "bad substitution: no closing `}' in ${a:-${b:-`printf sample}}\n\n")]
    public async Task HereDocumentWordSyntaxReportsTheReachedSpelling(string body, string diagnostic)
    {
        var script = ": <<DOC; printf skipped\n" + body + "\nDOC\n" + ReportLineAndStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<2|1>", host.StandardOutput.TextContent);
            Assert.Equal("line 1: " + diagnostic, host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    private const string IncompleteArithmeticBody = "X$((1+2)Y";

    [Theory]
    [InlineData(IncompleteArithmeticBody, ')', IncompleteArithmeticBody)]
    [InlineData("$((1+2", ')', "$((1+2")]
    [InlineData("X$(\\\n(1+2)Y", ')', IncompleteArithmeticBody)]
    [InlineData("X${value:-$((1+2)Y}Z", ')', "X${value:-$((1+2)Y}Z")]
    [InlineData("X$[1+2Y", ']', "X$[1+2Y")]
    public async Task IncompleteHereDocumentArithmeticDiscardsTheUnitAndReportsItsBytes(
        string body, char delimiter, string spelling)
    {
        var script = "value=seed\nread -r value <<DOC; printf skipped\n"
            + body + "\nDOC\n" + InspectDocumentStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<1|1>", host.StandardOutput.TextContent);
            Assert.Equal($"line 2: bad substitution: no closing `{delimiter}' in {spelling}\n\n", host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("X$((printf inner);)Y", "<XinnerY>", "")]
    [InlineData("X${value:-$[1+2Y}Z", "<XseedZ>", "")]
    [InlineData("X${absent:-$[1+2Y}Z", "<seed>", "line 2: bad substitution: no closing `]' in $[1+2Y\n")]
    public async Task HereDocumentArithmeticDelimitersRespectCommandAndOperandSelection(
        string body, string output, string error)
    {
        var script = "value=seed\nIFS= read -r value <<DOC\n" + body + "\nDOC\nprintf '<%s>' \"$value\"\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(output, host.StandardOutput.TextContent);
            Assert.Equal(error, host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("set -e\nif read -r value <<DOC\n", "then printf yes; else printf no; fi\n", 2, 1, "")]
    [InlineData("f(){\nread -r value <<DOC\n", "printf skipped; }\nf; printf skipped\n", 2, 0, "<1|1>")]
    public async Task IncompleteHereDocumentArithmeticPropagatesPastTestedAndFunctionCommands(
        string prefix, string suffix, int line, int status, string output)
    {
        var script = prefix + IncompleteArithmeticBody + "\nDOC\n" + suffix + InspectDocumentStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(status, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(output, host.StandardOutput.TextContent);
            Assert.Equal($"line {line}: bad substitution: no closing `)' in {IncompleteArithmeticBody}\n\n",
                host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData(UnclosedBacktickBody, "<1|1>")]
    [InlineData(UnclosedParameterBody, "<1|1>")]
    [InlineData(MalformedArithmeticHeader, "<7|7>")]
    public async Task HereDocumentWordSyntaxReplacesThePreviousStatusOnRecovery(string body, string expected)
    {
        var script = "(exit 7)\n: <<DOC; printf skipped\n" + body + "\nDOC\n" + InspectDocumentStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData(UnclosedBacktickBody, "<1|1>", 1, "line 3: bad substitution: no closing \"`\" in `printf sample\n\n")]
    [InlineData(UnclosedParameterBody, "<1|0>", 1, "line 3: bad substitution: no closing `}' in prefix ${v:-sample\n\n")]
    [InlineData("${probe", "<1|1>", 1, "line 3: ${probe\n: bad substitution\n")]
    [InlineData(MalformedArithmeticHeader, "<2|0>", 2, "command substitution: line 4: syntax error: `;' unexpected\n")]
    public async Task HereDocumentSyntaxSelectsErrexitStatusBeforeExitAction(string body, string expected, int status,
        string diagnostic)
    {
        var script = "set -e\ntrap " + ShellArgumentEscaping.EscapeArgument(InspectDocumentStatus.TrimEnd('\n'))
            + " EXIT\n: <<DOC\n" + body + "\nDOC\nprintf skipped\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(status, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(diagnostic, host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData(UnclosedBacktickBody)]
    [InlineData(UnclosedParameterBody)]
    public async Task TestedSourceRecoversFromHereDocumentWordSyntax(string body)
    {
        const string invocation = "set -e\nif . ./reader; then printf then; else printf else; fi\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            host.AddFile("/reader", ": <<DOC; printf skipped\n" + body + "\nDOC\n" + ReportLineAndStatus);
            Assert.Equal(0, await RunSubstitutionFixtureAsync(invocation, host, prepared));
            Assert.Equal("<2|1>then", host.StandardOutput.TextContent);
            Assert.StartsWith("./reader: line 1: bad substitution: ", host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData(UnclosedBacktickBody)]
    [InlineData(UnclosedParameterBody)]
    public async Task HereDocumentWordRecoveryRestoresTheReachedDiagnosticDescriptor(string body)
    {
        var script = "trap 'printf exit >&2' EXIT\n: 2>errors <<DOC\n" + body + "\nDOC\n" + InspectDocumentStatus;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<1|1>", host.StandardOutput.TextContent);
            Assert.Equal("exit", host.StandardError.TextContent);
            Assert.StartsWith("line 2: bad substitution: ", host.ReadFile("/errors"));
            Assert.EndsWith("\n\n", host.ReadFile("/errors"));
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task RejectedHereDocumentArithmeticHeaderPublishesBeforeCaptureExitAction()
    {
        var script = "v=$(trap " + ShellArgumentEscaping.EscapeArgument(InspectDocumentStatus.TrimEnd('\n'))
            + " EXIT\n(exit 7)\n: 2>errors <<DOC\n" + MalformedArithmeticHeader + "\nDOC\n)\nprintf '%s' \"$v\"\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("<1|1>", host.StandardOutput.TextContent);
            Assert.Contains("syntax error: `;' unexpected", host.ReadFile("/errors"));
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    private const string InspectTemporaryPrefix = "probe=temp declare -p probe\n";
    private const string InspectFieldSeparators = "set -- left right; printf '[%s|%s]' \"$IFS\" \"$*\"";

    [Theory]
    [InlineData(RejectedDocument, "declare -- probe=\"base\"\n")]
    [InlineData("read -r value <<EOF\nX$(printf incomplete\nEOF\n", "declare -- probe=\"base\"\n")]
    [InlineData("read -r value <<EOF\nX$(printf 'incomplete)\nEOF\n", "declare -- probe=\"base\"\n")]
    [InlineData("read -r value <<EOF\nX`printf incomplete\nEOF\n", "declare -x probe=\"temp\"\n")]
    [InlineData("value=$(!;)\n", "declare -x probe=\"temp\"\n")]
    public async Task RejectedModernHereDocumentCaptureUsesTheCallerBinding(string recovery, string expected)
    {
        var script = "probe=base\n" + recovery + InspectTemporaryPrefix;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData(": 3>&-", false)]
    [InlineData(": 3>&1", false)]
    [InlineData(": <<EOF\nEOF", false)]
    [InlineData(": <<'EOF'\n$probe\nEOF", false)]
    [InlineData(": <<EOF\nplain\nEOF", true)]
    [InlineData(": 3<&absent", true)]
    [InlineData(": 3>$probe", true)]
    [InlineData("fd=1; : 3>&\"$fd\"", true)]
    [InlineData(": 3<<<literal", true)]
    [InlineData("( : 3>sink )", false)]
    [InlineData("<input", false)]
    public async Task ReachedOperandExpansionRestoresTemporaryLookupInItsOwnShell(string redirect, bool restores)
    {
        var script = "probe=base\n" + RejectedDocument + redirect + "\n" + InspectTemporaryPrefix;
        var expected = restores ? "declare -x probe=\"temp\"\n" : "declare -- probe=\"base\"\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            host.AddFile("/input", "");
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("p=1; p=4 let 'q=p'; printf '%s' \"$q\"", "1")]
    [InlineData("prefix=only builtin test -v prefix; printf '%s' \"$?\"", "1")]
    [InlineData("p=1; p=4 declare p=7; printf '%s' \"$p\"", "7")]
    [InlineData("p=1; p=4 export p; printf '%s' \"$p\"", "4")]
    [InlineData("p=1; p=4 unset p; printf '%s' \"$p\"", "1")]
    public async Task RecoveredBuiltinLookupDistinguishesExplicitTemporaryOperations(string command, string expected)
    {
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(RejectedDocument + command, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("", "[:|left/right]")]
    [InlineData("IFS=:; ", "[:|left:right]")]
    [InlineData(": 3>sink; ", "[:|left:right]")]
    [InlineData("( : 3>sink ); ", "[:|left/right]")]
    [InlineData("$( : 3>sink ); ", "[:|left/right]")]
    [InlineData("IFS=, eval ':'; ", "[:|left:right]")]
    public async Task RecoveredPrefixKeepsCallerSeparatorsUntilTheActiveBindingIsRefreshed(string before, string expected)
    {
        var reader = ShellArgumentEscaping.EscapeArgument(before + InspectFieldSeparators);
        var script = "IFS=/\n" + RejectedDocument + "IFS=: eval " + reader;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Fact]
    public async Task ExpansionChildResumesPrefixLookupWhileTheCallerRemainsSuppressed()
    {
        var script = "probe=base\n" + RejectedDocument + "( " + InspectTemporaryPrefix + ")\n"
            + "captured=$( " + InspectTemporaryPrefix + ")\nprintf '%s\\n' \"$captured\"\n" + InspectTemporaryPrefix;
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal("declare -- probe=\"base\"\ndeclare -x probe=\"temp\"\ndeclare -- probe=\"base\"\n",
                host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("", "<1>")]
    [InlineData(" -N 8", "<8>")]
    public async Task RecoveredReadUsesCallerSeparatorsForOrdinaryRecords(string options, string expected)
    {
        const string setup = "printf -v payload '%8s' x\nread -r skipped <<FIRST <<EOF\n$payload\nFIRST\nX$(!)Y\nEOF\n";
        var script = setup + "IFS= read -r" + options + " value\nprintf '<%s>' \"${#value}\"\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            Assert.Equal(0, await RunSubstitutionFixtureAsync(script, host, prepared));
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BareTimeSubstitutionPreservesAssignmentAndAbandonsTheCurrentCommandUnit(bool prepared)
    {
        const string source = "TIMEFORMAT=\nvalue=seed\n"
            + "value=$(printf child >effect; time;); printf same;\n"
            + "printf '<%s:%s>' \"$?\" \"$value\"\n";
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(source, host)).ExitCode
            : (await host.RunAsync(source, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<1:seed>", host.StandardOutput.TextContent);
        Assert.Equal("command substitution: line 4: syntax error near unexpected token `)'\n"
            + "command substitution: line 4: `printf child > effect; time )'\n", host.StandardError.TextContent);
        Assert.False(await EndToEndHarness.FileExistsAsync(host, "/effect"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NestedBareTimeFailsOnlyWhenTheEnclosingSubstitutionIsReached(bool prepared, bool reached)
    {
        var source = "TIMEFORMAT=\nprintf earlier\n" + (reached ? "" : "true || ")
            + "value=$(printf child >effect; true || inner=$(time;); :)\nprintf later\n";
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(source, host)).ExitCode
            : (await host.RunAsync(source, CancellationToken.None)).ExitCode;

        Assert.Equal(reached ? 2 : 0, status);
        Assert.Equal(reached ? "earlier" : "earlierlater", host.StandardOutput.TextContent);
        if (reached)
            Assert.Equal("command substitution: line 4: syntax error near unexpected token `)'\n"
                + "command substitution: line 4: `printf child > effect; true || inner=$(time ); :)'\n",
                host.StandardError.TextContent);
        else
            Assert.Empty(host.StandardError.Content.ToArray());
        Assert.False(await EndToEndHarness.FileExistsAsync(host, "/effect"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("$((time;);)", "<0:>", "")]
    [InlineData("$( (time;);)", "<1:seed>", "command substitution: line 4: syntax error near unexpected token `)'\n"
        + "command substitution: line 4: ` ( time  ))'\n")]
    public async Task AdjacentSubshellOpeningPreservesItsFinalTimingSeparator(string substitution, string expected, string diagnostic)
    {
        var result = await EvaluationTestHelper.RunAsync("TIMEFORMAT=\nvalue=seed\nvalue=" + substitution
            + "\nprintf '<%s:%s>' \"$?\" \"$value\"\n");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Equal(diagnostic, result.StdErr);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BareTimeSubstitutionTerminatesAnErrexitEnabledScriptEvenInATestedGroup(bool prepared)
    {
        const string source = "TIMEFORMAT=\nset -e\n{ value=$(time;); printf inside; } || printf fallback\nprintf later\n";
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(source, host)).ExitCode
            : (await host.RunAsync(source, CancellationToken.None)).ExitCode;

        Assert.Equal(2, status);
        Assert.Empty(host.StandardOutput.Content.ToArray());
        Assert.Equal("command substitution: line 4: syntax error near unexpected token `)'\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData("$(!;)", "! )")]
    [InlineData("$(! time -p;)", "time -p ! )")]
    [InlineData("\"${missing:-$(time;)}\"", "time )}\"")]
    public async Task FinalBarePrefixReportsTheRenderedCaptureAndPreservesTheAssignment(string operand, string displayed)
    {
        var source = "TIMEFORMAT=\nvalue=seed\nvalue=" + operand + "\nprintf '<%s:%s>' \"$?\" \"$value\"\n";
        foreach (var prepared in new[] { false, true })
        {
            await using var host = new TestHost();
            var status = prepared
                ? (await EndToEndHarness.RunScriptAsync(source, host)).ExitCode
                : (await host.RunAsync(source, CancellationToken.None)).ExitCode;

            Assert.Equal(0, status);
            Assert.Equal("<1:seed>", host.StandardOutput.TextContent);
            Assert.Equal("command substitution: line 4: syntax error near unexpected token `)'\n"
                + $"command substitution: line 4: `{displayed}'\n", host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
        }
    }

    [Theory]
    [InlineData("printf '%s' \"${missing:-$(cat <<'EOF'\na\\\nb\nEOF\n)}\"", "a\\\nb")]
    [InlineData("printf '%s' \"$\\\n((1+\\\n1))\"", "2")]
    [InlineData("value=2; printf '%s' \"$(( $\\\n{value} + 1 ))\"", "3")]
    [InlineData("printf '<%s>' a\r\nprintf end", "<a\r>end")]
    public async Task Evaluation_LogicalContinuationsPreserveNestedAndCarriageReturnData(
        string script, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
    }


    [Fact]
    public async Task Evaluation_CommandSubstitution_AcceptsContinuedOpener()
    {
        var result = await EvaluationTestHelper.RunAsync("printf '%s' $\\\n(printf ok)");

        Assert.Equal("ok", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_ParameterExpansion_AcceptsContinuedOpener()
    {
        var result = await EvaluationTestHelper.RunAsync("value=ok; printf '%s' $\\\n{value}");

        Assert.Equal("ok", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("printf '%s' $\\\n((1+1))")]
    [InlineData("printf '%s' $(\\\n(1+1))")]
    [InlineData("printf '%s' $((1+\\\n1))")]
    [InlineData("printf '%s' $((1+1)\\\n)")]
    public async Task Evaluation_ArithmeticExpansion_AcceptsLogicalContinuations(string script)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("2", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_UnquotedCarriageReturn_RemainsWordContent()
    {
        var result = await EvaluationTestHelper.RunAsync("printf '<%s>' a\rb");

        Assert.Equal("<a\rb>", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitution_UsesCapturedOutput()
    {
        // This test verifies that command substitution captures STDOUT and inserts it into the command line.
        // The script "echo $(echo hi)" must output "hi\n".
        // If substitution is skipped, STDOUT would be empty.
        var script = @"echo $(echo hi)";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("hi\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitution_StripsTrailingNewlines()
    {
        // This test verifies that command substitution strips trailing newlines.
        // The script echoes the result of printf with two trailing newlines; STDOUT must be "hi\n".
        // If newlines are not stripped, the output would contain extra blank lines.
        var script = @"echo $(printf 'hi\n\n')";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("hi\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitution_SplitsUnquotedOutput()
    {
        // This test verifies that unquoted command substitution is subject to word splitting.
        // The script prints "a b" via substitution and passes it to printf, which must output "a|b".
        // If splitting does not occur, the output would be "a b|".
        var script = @"printf '%s|%s' $(printf 'a b')";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a|b", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitution_SkipsSplitInDoubleQuotes()
    {
        // This test verifies that quoted command substitution suppresses word splitting.
        // The script passes "$(printf 'a b')" as a single argument to printf and "tail" as the second.
        // The output must be "a b|tail".
        // If splitting occurs, the first two words would be "a" and "b".
        var script = @"printf '%s|%s' ""$(printf 'a b')"" tail";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a b|tail", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("empty=; for x in $empty y; do printf '[%s]\\n' \"$x\"; done", "[y]\n")]
    [InlineData("for x in $(true) y; do printf '[%s]\\n' \"$x\"; done", "[y]\n")]
    [InlineData("empty=; for x in \"$empty\" y; do printf '[%s]\\n' \"$x\"; done", "[]\n[y]\n")]
    [InlineData("for x in \"\" y; do printf '[%s]\\n' \"$x\"; done", "[]\n[y]\n")]
    [InlineData("for x in '' y; do printf '[%s]\\n' \"$x\"; done", "[]\n[y]\n")]
    [InlineData("empty=; for x in $empty\"\" y; do printf '[%s]\\n' \"$x\"; done", "[]\n[y]\n")]
    public async Task Evaluation_WordSplitting_DistinguishesImplicitAndExplicitEmptyFields(
        string script,
        string expectedStdOut)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expectedStdOut, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("unset missing; sh -c 'echo \"$#\"' runner $missing", "0\n")]
    [InlineData("unset missing; sh -c 'echo \"$#\"' runner \"$missing\"", "1\n")]
    [InlineData("sh -c 'echo \"$#\"' runner \"\"", "1\n")]
    public async Task Evaluation_CommandArguments_DistinguishImplicitAndExplicitEmptyFields(
        string script,
        string expectedStdOut)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expectedStdOut, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitution_AllowsFunctionDefinitionParens()
    {
        var script = @"echo ""$(f() { echo hi; }; f)""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("hi\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitution_AllowsNestedSubshellParens()
    {
        var script = @"echo ""$( (echo hi) )""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("hi\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitution_AllowsNestedSubstitutionWithSubshellParens()
    {
        var script = @"echo ""$(echo $( (echo hi) ))""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("hi\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitution_AllowsLeadingTerminatorBeforeNestedSubshellParens()
    {
        var script = "echo \"$(\n(echo hi)\n)\"";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("hi\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitution_AllowsCasePatternParens()
    {
        var script = @"echo ""$(case x in x) echo hi ;; esac)""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("hi\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitution_DoesNotLeakAssignments()
    {
        var script = @"x=outer; echo ""$(x=inner)""; echo ""$x""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("\nouter\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_LegacyBacktickCommandSubstitution_UsesCapturedOutput()
    {
        var script = @"echo `echo hi`";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("hi\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_LegacyBacktickCommandSubstitution_SplitsUnquotedOutput()
    {
        var script = @"printf '%s|%s' `printf 'a b'`";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a|b", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_LegacyBacktickCommandSubstitution_SkipsSplitInDoubleQuotes()
    {
        var script = @"printf '%s|%s' ""`printf 'a b'`"" tail";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a b|tail", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_EscapedLegacyBackticks_AreLiteral()
    {
        var script = @"echo \`echo hi\`";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("`echo hi`\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_LegacyBacktickCommandSubstitution_ExpandsInsideBracedParameterDefault()
    {
        var script = @"echo ${missing:-`printf hi`}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("hi\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitutionInsideBracedParameterDefault_AllowsClosingBraceInPayload()
    {
        var script = @"echo ${missing:-$(printf '}')}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("}\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_LegacyBacktickCommandSubstitutionInsideBracedParameterDefault_AllowsClosingBraceInPayload()
    {
        var script = @"echo ${missing:-`printf '}'`}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("}\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitutionInsideSingleQuotedBracedParameterDefault_IsLiteral()
    {
        var script = @"echo ${missing:-'$(printf hi)'}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("$(printf hi)\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_LegacyBacktickCommandSubstitutionInsideSingleQuotedBracedParameterDefault_IsLiteral()
    {
        var script = @"echo ${missing:-'`printf hi`'}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("`printf hi`\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CommandSubstitutionInsideDoubleQuotedBracedParameterDefault_ExpandsWithoutQuoteLiterals()
    {
        var script = @"echo ${missing:-""$(printf hi)""}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("hi\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_SingleQuotedBracedParameterDefault_AllowsClosingBraceLiteral()
    {
        var script = @"echo ${missing:-'}'}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("}\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_DoubleQuotedBracedParameterDefault_AllowsClosingBraceLiteral()
    {
        var script = @"echo ${missing:-""}""}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("}\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_WordSplitting_UsesDefaultIfs()
    {
        // This test verifies that default IFS splits on whitespace.
        // The script expands "a b" into two arguments and prints them as "a|b".
        // If default splitting is disabled, the output would be "a b|".
        var script = @"var=""a b""; printf '%s|%s' $var";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a|b", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_WordSplitting_UsesCustomIfs()
    {
        // This test verifies that IFS controls splitting characters.
        // The script sets IFS=, and splits "a,b,c" into three arguments, printing "a|b|c".
        // If IFS is ignored, the output would be "a,b,c||".
        var script = @"IFS=,; var=""a,b,c""; printf '%s|%s|%s' $var";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a|b|c", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_WordSplitting_PreservesEmptyFieldsForNonWhitespaceIfs()
    {
        // Count arguments: printf's missing-argument padding hides a spurious trailing field.
        var script = @"IFS=,; var=""a,,b,""; set -- $var; printf 'count=%s' ""$#""; for item in ""$@""; do printf ':<%s>' ""$item""; done";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("count=3:<a>:<>:<b>", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("set --; x=' : '; y=': '", """$x"$@"$y""", "1<>")]
    [InlineData("set --; x=' '; y=':'", "$x${missing:-$@}$y", "0")]
    [InlineData("set --; x=' : '; y=': '", """$x"${missing:-$@}"$y""", "1<>")]
    [InlineData("set -- '' a ''; x=' '; y=':'", "$x$*$y", "2<a><>")]
    [InlineData("set -- '' a ''; x=' '; y=':'", "$x${*}$y", "3<><a><>")]
    [InlineData("a=('' a ''); x=' '; y=':'", "$x${a[@]:0}$y", "2<a><>")]
    [InlineData("a=(); x=' '; y=':'", "$x${!a[*]}$y", "1<>")]
    [InlineData("x=' : '; y=': '", "$x$y", "2<><>")]
    public async Task AggregateSplittingCombinesLeadingWhitespaceWithTheNextIfsSeparator(
        string setup, string word, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            IFS=': '
            unset missing
            {{setup}}
            set -- {{word}}
            printf '%s' "$#"
            for item; do printf '<%s>' "$item"; done
            """);

        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_WordSplitting_RespectsEmptyIfs()
    {
        // This test verifies that empty IFS disables splitting.
        // The script sets IFS= and expands "a b" into a single argument, printing "a b".
        // If splitting still happens, the output would be "a|b".
        var script = @"IFS=; var=""a b""; printf '%s' $var";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a b", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData(":", ':')]
    [InlineData("readonly IFS", ':')]
    [InlineData("export IFS", ':')]
    [InlineData(": 3>&-", ':')]
    [InlineData(": >scratch", '=')]
    [InlineData("f() { :; }; f", '=')]
    [InlineData("IFS=, :", '=')]
    [InlineData("IFS[61]=value", '=')]
    public async Task IndexedIfsSeparatesCurrentSplittingFromTheSavedJoin(string command, char join)
    {
        var script = "IFS=([58]=value); (( IFS[61]=7 )); " + command + "\n"
            + "value='left:middle=right'; printf '<%s>' $value\n"
            + "set -- left right; values=(left right); printf '[%s][%s]' \"$*\" \"${values[*]}\"\n";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal($"<left:middle><right>[left{join}right][left{join}right]", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task ReadUsesTheCurrentIndexWhileQuotedStarKeepsTheSavedJoin()
    {
        const string script = """
            IFS=([58]=value)
            (( IFS[61]=7 ))
            read -r left right <<'DATA'
            left:middle=right
            DATA
            printf '<%s><%s>' "$left" "$right"
            set -- left right
            printf '[%s]' "$*"
            """;
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("<left:middle><right>[left:right]", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("58", "61", ":")]
    [InlineData("256", "317", "")]
    [InlineData("58", "256", " ")]
    public async Task IndexedIfsAssignmentJoinsFollowTheSavedSeparatorWhenCurrentSeparatorsExist(
        string initial, string current, string separator)
    {
        var script = "IFS=([" + initial + "]=x); (( IFS[" + current + "]=7 ));\n"
            + """
            a=([1]=left [3]=right)
            set -- left right
            keys="${!a[@]}" quoted="${@@Q}" inspect="${a[@]@k}"
            b=( [0]="$@" [1]="${a[@]}" )
            printf '[%s][%s][%s][%s][%s]' "$keys" "$quoted" "$inspect" "${b[0]}" "${b[1]}"
            """;
        var result = await EvaluationTestHelper.RunAsync(script);

        var values = $"left{separator}right";
        Assert.Equal($"[1{separator}3]['left'{separator}'right'][1{separator}left{separator}3{separator}right][{values}][{values}]",
            result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("1", "515", "\\001", "\u0001", false)]
    [InlineData("127", "515", "\\177", "\u007f", false)]
    [InlineData("1", "258", "\\001", "\u0001", true)]
    [InlineData("127", "32573", "\\177", "\u007f", true)]
    public async Task IndexedIfsSeparatesInsertedJoinBytesFromFieldValues(
        string initial, string current, string escape, string marker, bool delimiter)
    {
        var script = "IFS=([" + initial + "]=x); (( IFS[" + current + "]=7 ));\n"
            + "set -- $'le" + escape + "ft' right\n"
            + """
            a=("$@")
            printf '[%s][%s]' "$*" "${a[*]}"
            printf '<%s>' $*
            printf '<%s>' ${a[*]}
            """;
        var result = await EvaluationTestHelper.RunAsync(script);

        var quoted = $"[le{marker}ft{marker}right]";
        var unquoted = delimiter ? "<le><ft><right>" : $"<le{marker}ftright>";
        Assert.Equal(quoted + quoted + unquoted + unquoted, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("IFS=(); value=$'left\\377right'; printf '<%s>' $value; set -- left right; printf '[%q]' \"$*\"",
        "<left><right>[$'left\\377right']")]
    [InlineData("IFS=:; (( IFS[61]=7 )); value='left=right'; printf '<%s>' $value; set -- left right; printf '[%s]' \"$*\"",
        "<left=right>[left:right]")]
    [InlineData("separator=([61]=x); declare -n IFS=separator; unset separator; separator=:; value='left:right'; printf '<%s>' $value; set -- left right; printf '[%s]' \"$*\"",
        "<left><right>[left:right]")]
    public async Task IndexedIfsUsesTheDeterministicBindingProfile(string script, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }
}
