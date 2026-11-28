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
