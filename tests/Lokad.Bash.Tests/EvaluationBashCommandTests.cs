using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class EvaluationBashCommandTests
{
    [Fact]
    public void CompactionRetainsTheOriginalCommandUntilRenderingFits()
    {
        var script = Parser.Parse(": preserved");
        var state = new EvaluationState(script, ShellPath.Root, inheritedDescriptorTable: null);
        var governor = new MemoryGovernor(128 * 1024);
        var memory = new EvaluationMemory(governor);
        state.SetShellMemory(memory);
        try
        {
            var sourceOwner = new SourceMemory(governor.CreateScope());
            try
            {
                sourceOwner.SyntaxMemory.Grow(32 * 1024);
                state.SelectBashCommand(Assert.Single(script.Commands), sourceOwner);
                using (governor.Reserve(governor.LimitBytes - governor.ReservedBytes))
                {
                    state.CompactBashCommandSource(sourceOwner, CancellationToken.None);
                    var selectedOwner = state.RetainPipelineCommandSource(memory);
                    try { Assert.Same(sourceOwner, selectedOwner); }
                    finally { selectedOwner?.Release(); }
                }

                state.CompactBashCommandSource(sourceOwner, CancellationToken.None);
            }
            finally { sourceOwner.Release(); }

            Assert.Equal(0, sourceOwner.SyntaxMemory.Bytes);
            Assert.Equal(ShellValue.FromText(": preserved"), state.ReadBashCommand());
            var renderedOwner = state.RetainPipelineCommandSource(memory);
            try
            {
                Assert.NotNull(renderedOwner);
                Assert.NotSame(sourceOwner, renderedOwner);
            }
            finally { renderedOwner?.Release(); }
        }
        finally
        {
            state.ReleaseBashCommand();
            memory.Finish(retainVariables: false);
        }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void ForkedArithmeticBorrowsItsOperandWhileTheReaderRestoresTheOriginalSelection()
    {
        var script = Parser.Parse(":");
        var state = new EvaluationState(script, ShellPath.Root, inheritedDescriptorTable: null);
        var governor = new MemoryGovernor(128 * 1024);
        var memory = new EvaluationMemory(governor);
        var authored = ShellSource.FromText("1+2");
        var expanded = ShellValue.FromText("30+40");
        var owner = new SourceMemory(governor.CreateScope());
        try
        {
            owner.SyntaxMemory.Grow(1024);
            state.SelectBashArithmetic(authored.ToValue(), authored, owner);
            Assert.Equal(authored.ToValue(), state.ReadBashCommand());
            state.SetShellMemory(memory);

            using (state.SaveBashCommand())
            {
                var previous = memory.Workspace.Bytes;
                state.SelectBashArithmetic(expanded, authored, owner);
                Assert.Equal(previous + Variables.EstimateValueBytes(expanded), memory.Workspace.Bytes);
                var fork = state.CloneForSubshell(memory, inheritedExitBindings: null);
                try
                {
                    fork.SetShellMemory(memory);
                    var forkBytes = memory.Workspace.Bytes;
                    var inheritedOwner = fork.RetainPipelineCommandSource(memory);
                    try { Assert.Null(inheritedOwner); }
                    finally { inheritedOwner?.Release(); }
                    Assert.Equal(forkBytes, memory.Workspace.Bytes);
                    Assert.Equal(ShellValue.FromText("((30+40))"), fork.ReadBashCommand());
                }
                finally { fork.ReleaseBashCommand(); }
                Assert.Equal(ShellValue.FromText("((30+40))"), state.ReadBashCommand());
            }
            Assert.Equal(ShellValue.FromText("((1+2))"), state.ReadBashCommand());
        }
        finally
        {
            state.ReleaseBashCommand();
            owner.Release();
            memory.Finish(retainVariables: false);
        }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommandProjectionUsesNormalizedBytesBeforeRedirectionAndExpansion(bool prepared)
    {
        const string source = """
            2>diagnostic   prefix=one   printf '%s\n'   "$BASH_COMMAND" $'A\t\377'   # comment
            IFS= read -r text <<EOF
            $BASH_COMMAND
            EOF
            printf '%s\n' "$text"
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal<byte>([.. "prefix=one printf '%s\\n' \"$BASH_COMMAND\" 'A\t"u8, 0xff,
            .. "' 2> diagnostic\nA\t"u8, 0xff, .. "\nIFS= read -r text <<EOF\n"u8], host.StandardOutput.Content.ToArray());
        Assert.Equal("", host.ReadFile("/diagnostic"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExitKeepsTheLastReachedCommandAfterItsFunctionIsUnset(bool prepared)
    {
        const string source = """
            f() { unset -f f; : retired; }
            trap 'printf "first=%s\n" "$BASH_COMMAND"; ( printf "child=%s\n" "$BASH_COMMAND" ); printf "last=%s\n" "$BASH_COMMAND"' EXIT
            f
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("first=: retired\nchild=printf \"child=%s\\n\" \"$BASH_COMMAND\"\nlast=: retired\n",
            host.StandardOutput.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACompoundPipelineStageReadsThePreviousSimpleStage(bool prepared)
    {
        const string source = """
            trap 'printf "exit=%s\n" "$BASH_COMMAND"' EXIT
            : lead | for text in "$BASH_COMMAND"; do printf '%s\n' "$text"; done
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal(": lead\nexit=: lead\n", host.StandardOutput.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstCompoundStageCanReadThePrecedingReaderUnit(bool prepared)
    {
        const string source = """
            : prior unit
            for text in "$BASH_COMMAND"; do printf '%s\n' "$text"; done | cat
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal(": prior unit\n", host.StandardOutput.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALoadedReaderRestoresTheInvokingCommandOnCompletion(bool prepared)
    {
        const string source = """
            trap 'printf "exit=%s\n" "$BASH_COMMAND"' EXIT
            eval 'source ./unit'
            """;
        await using var host = new TestHost();
        host.AddFile("/unit", "printf 'loaded=%s\\n' \"$BASH_COMMAND\"\n");

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("loaded=printf 'loaded=%s\\n' \"$BASH_COMMAND\"\nexit=eval 'source ./unit'\n", host.StandardOutput.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExitDuringNestedReadersSeesTheOutermostInvocation(bool prepared)
    {
        const string source = """
            trap 'printf "exit=<%s>\n" "$BASH_COMMAND"' EXIT
            source ./outer
            """;
        await using var host = new TestHost();
        host.AddFile("/outer", "eval 'source ./inner'\n");
        host.AddFile("/inner", "exit 7\n");

        Assert.Equal(7, await RunAsync(source, prepared, host));
        Assert.Equal("exit=<source ./outer>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturningMapfileCallbackRestoresTheMapfileCommand(bool prepared)
    {
        const string source = """
            callback() { printf 'callback=<%s>\n' "$BASH_COMMAND"; }
            mapfile -t -c 1 -C callback data <<< word
            for text in "$BASH_COMMAND"; do printf '<%s>\n' "$text"; done
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("callback=<printf 'callback=<%s>\\n' \"$BASH_COMMAND\">\n"
            + "<mapfile -t -c 1 -C callback data <<< word>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExitDuringMapfileCallbackSeesTheMapfileCommand(bool prepared)
    {
        const string source = """
            trap 'printf "exit=<%s>\n" "$BASH_COMMAND"' EXIT
            mapfile -t -c 1 -C 'exit 7; :' data <<< word
            """;
        await using var host = new TestHost();

        Assert.Equal(7, await RunAsync(source, prepared, host));
        Assert.Equal("exit=<mapfile -t -c 1 -C 'exit 7; :' data <<< word>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IntegerAssignmentToBashCommandEvaluatesArithmetic(bool prepared)
    {
        const string source = """
            i=0
            declare -i BASH_COMMAND=i++
            BASH_COMMAND=i++
            printf 'counter=<%s>\n' "$i"
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("counter=<2>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidIntegerAssignmentToBashCommandDiscardsTheReaderUnit(bool prepared)
    {
        const string source = """
            declare -i BASH_COMMAND
            BASH_COMMAND=1+; printf 'same unit\n'
            printf 'status=<%s>\n' "$?"
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("status=<1>\n", host.StandardOutput.TextContent);
        Assert.Equal("line 2: 1+: syntax error: operand expected (error token is \"+\")\n",
            host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IntegerLoopAssignmentToBashCommandEvaluatesEachItem(bool prepared)
    {
        const string source = """
            i=0
            declare -i BASH_COMMAND=0
            for BASH_COMMAND in 'i++' 'i++'; do :; done
            printf 'counter=<%s>\n' "$i"
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("counter=<2>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IntegerAppendUsesTheStoredValueAcrossUnreadCommands(bool prepared)
    {
        const string source = """
            i=0
            declare -i BASH_COMMAND=5
            : unread
            BASH_COMMAND+=i++
            BASH_COMMAND+=i++
            printf 'counter=<%s>\n' "$i"
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("counter=<2>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadingBashCommandRefreshesTheStoredIntegerAppendOperand(bool prepared)
    {
        const string source = """
            i=0
            declare -i BASH_COMMAND=5
            : "$BASH_COMMAND"
            : unread
            BASH_COMMAND+=i++; printf 'same unit\n'
            printf 'status=<%s> counter=<%s>\n' "$?" "$i"
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("status=<1> counter=<0>\n", host.StandardOutput.TextContent);
        Assert.Equal("line 5: : \"$BASH_COMMAND\": syntax error: operand expected (error token is \": \"$BASH_COMMAND\"\")\n",
            host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AChildInheritsAnIndependentStoredBashCommandOperand(bool prepared)
    {
        const string source = """
            i=0
            declare -i BASH_COMMAND=5
            ( BASH_COMMAND+=i++; printf 'child=<%s>\n' "$i"; : "$BASH_COMMAND" )
            BASH_COMMAND+=i++
            printf 'parent=<%s>\n' "$i"
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("child=<1>\nparent=<1>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExportedBashCommandSuppliesTheStoredValueToTheHost(bool prepared)
    {
        const string source = """
            declare -ix BASH_COMMAND=5
            cat
            """;
        await using var host = new BashCommandExportHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal(["5"], host.Values);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BashCommandExportSurvivesReadsUntilTheNextAssignment(bool prepared)
    {
        const string source = """
            declare -ix BASH_COMMAND=5
            cat
            printf 'live=<%s>\n' "$BASH_COMMAND"
            cat
            BASH_COMMAND=7
            cat
            """;
        await using var host = new BashCommandExportHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal(["5", "5", "7"], host.Values);
        Assert.Equal("live=<printf 'live=<%s>\\n' \"$BASH_COMMAND\">\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearingTheBashCommandNamerefPreservesTheCachedExport(bool prepared)
    {
        const string source = """
            declare -nx BASH_COMMAND=saved
            cat
            declare -p BASH_COMMAND
            declare +n BASH_COMMAND
            cat
            """;
        await using var host = new BashCommandExportHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal(["saved", "saved"], host.Values);
        Assert.Equal("declare -nx BASH_COMMAND=\"declare -p BASH_COMMAND\"\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalBashCommandUsesItsOwnExportAfterTheEnvironmentChanges(bool prepared)
    {
        const string source = """
            declare -ix BASH_COMMAND=5
            cat
            f() {
                local -I BASH_COMMAND
                : "$BASH_COMMAND"
                cat
                export other=one
                cat
            }
            f
            cat
            """;
        await using var host = new BashCommandExportHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal(["5", "5", ": \"$BASH_COMMAND\"", "5"], host.Values);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [BothExecutionModes(true)]
    [BothExecutionModes(false)]
    public async Task RedirectionOnAFoundCommandCanSeedTheBashCommandExport(bool prepared, bool fail)
    {
        var source = $$"""
            declare -ix BASH_COMMAND=5
            cat {{(fail ? "<missing" : ">sink")}}
            : "$BASH_COMMAND"
            cat
            """;
        await using var host = new BashCommandExportHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal(fail ? ["5"] : new[] { "5", "5" }, host.Values);
        Assert.Equal(fail ? "line 2: missing: No such file or directory\n" : "", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetiringABashCommandPrefixCachesTheRestoredBinding(bool prepared)
    {
        const string source = """
            declare -ix BASH_COMMAND=5
            BASH_COMMAND=temporary cat
            : "$BASH_COMMAND"
            cat
            """;
        await using var host = new BashCommandExportHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal(["temporary", "BASH_COMMAND=temporary cat"], host.Values);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimplePipelineStagesSeedTheParentsBashCommandExport(bool prepared)
    {
        const string source = """
            declare -ix BASH_COMMAND=5
            : | :
            : "$BASH_COMMAND"
            cat
            """;
        await using var host = new BashCommandExportHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal(["5"], host.Values);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedStartupKeepsTheBashCommandExportFlagWithAnEmptyValueCell(bool prepared)
    {
        const string source = """
            BASH_COMMAND=inherited bash -c 'cat; declare -p BASH_COMMAND; cat'
            """;
        await using var host = new BashCommandExportHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal([null, "declare -p BASH_COMMAND"], host.Values);
        Assert.Equal("declare -x BASH_COMMAND=\"declare -p BASH_COMMAND\"\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    private sealed class BashCommandExportHost : TestHost
    {
        internal List<string?> Values { get; } = [];

        public override Task<CommandExecutionResult> RunCommandAsync(
            CommandInvocation command, CommandLaunchFailureReporting reporting, CancellationToken cancel)
        {
            if (command.CommandName == "bash")
                return base.RunCommandAsync(command, reporting, cancel);
            Values.Add(command.Environment.Where(entry => entry.Name == "BASH_COMMAND")
                .Select(entry => entry.Value.ToUtf8String()).SingleOrDefault());
            return Task.FromResult<CommandExecutionResult>(new CommandExecutionResult.Completed(0));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BashCommandNamerefReadsTheLiveTarget(bool prepared)
    {
        const string source = """
            saved=old
            true=live
            declare -n BASH_COMMAND=saved
            true
            for item in "${BASH_COMMAND-absent}"; do printf '<%s>\n' "$item"; done
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("<live>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOrdinaryWriteThroughBashCommandUsesTheStoredTarget(bool prepared)
    {
        const string source = """
            saved=old
            true=live
            declare -n BASH_COMMAND=saved
            BASH_COMMAND=first
            true
            for item in "$BASH_COMMAND"; do :; done
            BASH_COMMAND=last
            printf 'saved=<%s> true=<%s>\n' "$saved" "$true"
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("saved=<first> true=<last>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidStoredBashCommandTargetReportsTheAuthoredAssignmentCommand(bool prepared)
    {
        const string source = """
            saved=old
            item=changed
            declare -n BASH_COMMAND=saved
            : "$BASH_COMMAND"
            first=one BASH_COMMAND=$item last=three
            printf 'status=<%s> saved=<%s> first=<%s> last=<%s>\n' "$?" "$saved" "$first" "${last-absent}"
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("status=<1> saved=<old> first=<one> last=<absent>\n", host.StandardOutput.TextContent);
        Assert.Equal("line 4: : \"$BASH_COMMAND\": invalid variable name for name reference\n"
            + "line 5: `first=one BASH_COMMAND=$item last=three': not a valid identifier\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearingTheBashCommandNamerefAttributeRestoresScalarProjection(bool prepared)
    {
        const string source = """
            saved=old
            declare -n BASH_COMMAND=saved
            declare -p BASH_COMMAND
            declare +n BASH_COMMAND
            declare -p BASH_COMMAND
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("declare -n BASH_COMMAND=\"declare -p BASH_COMMAND\"\n"
            + "declare -- BASH_COMMAND=\"declare -p BASH_COMMAND\"\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsettingBashCommandWithoutNamerefFlagUsesTheLiveTarget(bool prepared)
    {
        const string source = """
            saved=old
            declare -n BASH_COMMAND=saved
            unset -v BASH_COMMAND
            declare -p saved BASH_COMMAND
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("declare -- saved=\"old\"\ndeclare -n BASH_COMMAND=\"declare -p saved BASH_COMMAND\"\n",
            host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InheritingTheBashCommandNamerefKeepsALocalDynamicScalar(bool prepared)
    {
        const string source = """
            saved=old
            declare -n BASH_COMMAND=saved
            f() { local -I BASH_COMMAND; declare -p BASH_COMMAND; printf 'local=<%s>\n' "$BASH_COMMAND"; }
            f
            declare -p BASH_COMMAND
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("declare -- BASH_COMMAND=\"declare -p BASH_COMMAND\"\n"
            + "local=<printf 'local=<%s>\\n' \"$BASH_COMMAND\">\n"
            + "declare -n BASH_COMMAND=\"declare -p BASH_COMMAND\"\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArithmeticLoopTraceSeesThePrecedingReachedCommand(bool prepared)
    {
        const string source = """
            number=1
            PS4='[${BASH_COMMAND}] '
            set -x
            for (( i=0; i<$number; i++ )); do : body; done
            """;
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(source, prepared, host));
        Assert.Equal("[set -x] (( i=0 ))\n[((i=0))] (( i<1 ))\n[: body] : body\n"
            + "[: body] (( i++  ))\n[((i++ ))] (( i<1 ))\n", host.StandardError.TextContent);
    }

    [Fact]
    public async Task StreamedCommandProjectionLetsThePreviousWideUnitRetire()
    {
        var unit = string.Join("; ", Enumerable.Repeat(": word", 64));
        var source = unit + "; : prior\n"
            + "for text in \"$BASH_COMMAND\"; do printf '%s\\n' \"$text\"; done; " + unit + "\n";
        var governor = new MemoryGovernor(192 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };

        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(": prior\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    private static async Task<int> RunAsync(string source, bool prepared, TestHost host)
    {
        var memory = new MemoryGovernor(2 * 1024 * 1024);
        host.MemoryBudget = memory;
        using var owner = memory.CreateScope();
        if (!prepared)
        {
            var result = await host.RunAsync(source, CancellationToken.None);
            Assert.Equal(0, host.OpenFileCount);
            Assert.Equal(0, memory.ReservedBytes);
            return result.ExitCode;
        }

        var evaluator = new Eval(Parser.Parse(source));
        try
        {
            var result = await new Engine().RunAsync(evaluator, host, owner, CancellationToken.None);
            Assert.Equal(0, host.OpenFileCount);
            return result.ExitCode;
        }
        finally
        {
            evaluator.ReleaseFunctions();
            owner.Dispose();
            Assert.Equal(0, memory.ReservedBytes);
        }
    }
}
