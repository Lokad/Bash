using Lokad.Bash.Commands;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class EvaluationBashCommandTests
{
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
        Assert.Empty(host.StandardError.Content.ToArray());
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
        Assert.Empty(host.StandardError.Content.ToArray());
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
        Assert.Empty(host.StandardError.Content.ToArray());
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
        Assert.Empty(host.StandardError.Content.ToArray());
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
        Assert.Empty(host.StandardError.Content.ToArray());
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
        Assert.Empty(host.StandardError.Content.ToArray());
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
        Assert.Empty(host.StandardError.Content.ToArray());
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
        Assert.Equal("5", host.Value);
        Assert.Empty(host.StandardError.Content.ToArray());
    }

    private sealed class BashCommandExportHost : TestHost
    {
        internal string? Value { get; private set; }

        public override Task<CommandExecutionResult> RunCommandAsync(
            CommandInvocation command, CommandLaunchFailureReporting reporting, CancellationToken cancel)
        {
            Value = Assert.Single(command.Environment, entry => entry.Name == "BASH_COMMAND").Value.ToUtf8String();
            return Task.FromResult<CommandExecutionResult>(new CommandExecutionResult.Completed(0));
        }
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
        Assert.Empty(host.StandardError.Content.ToArray());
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
