using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class EvaluationTraceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraceObservesExpansionsAndWrappersOnceBeforeCommandRedirections(bool prepared)
    {
        const string script = """
            set -x
            v="$(printf step >>count; printf 'two words')" command printf '[%s]' "" $'\377' >out 2>local
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("step", host.ReadFile("/count"));
        Assert.Empty(host.ReadFile("/local"));
        Assert.Equal<byte>([.. "[]["u8, 0xff, (byte)']'], host.ReadFileBytes("/out"));
        Assert.Equal("++ printf step\n++ printf 'two words'\n"
            + "+ v='two words'\n+ command printf '[%s]' '' $'\\377'\n+ set +x\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePrefixUsesPriorStatusAndExpandsWithClosedStderr(bool prepared)
    {
        const string script = """
            f() { : child; }
            PS4='[$?]$(printf tick >>count; false) '
            set -x
            false
            printf '%s' "$?"
            { f; } 2>&-
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("1", host.StandardOutput.TextContent);
        Assert.Equal("tickticktickticktick", host.ReadFile("/count"));
        Assert.Equal("[0] false\n[1] printf %s 1\n[0] set +x\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraceDescriptorValidationAndUnsetRetainOtherHandles(bool prepared)
    {
        const string script = """
            exec 9>trace 8>&9
            BASH_XTRACEFD=9
            set -x
            : before 9>temporary
            BASH_XTRACEFD=6
            unset BASH_XTRACEFD
            printf alias >&8
            set +x
            : >&9
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(1, await RunAsync(script, host, prepared));
        Assert.Empty(host.ReadFile("/temporary"));
        Assert.Equal("+ : before\n+ BASH_XTRACEFD=6\n+ unset BASH_XTRACEFD\nalias", host.ReadFile("/trace"));
        Assert.Equal("line 5: BASH_XTRACEFD: 6: invalid value for trace file descriptor\n"
            + "+ printf alias\n+ set +x\nline 9: 9: Bad file descriptor\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraceRecordsReachedStructuredOperandsInOrder(bool prepared)
    {
        const string script = """
            set -x
            list=("$(printf x)" "two words")
            for item in "${list[@]}"; do
                case "$item" in
                    x) ((n=1));;
                    *) [[ "$item" == "two "* || -n "$(printf skipped >unreached)" ]];;
                esac
            done
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.False(host.FileExists("/unreached"));
        Assert.Equal("+ list=(\"$(printf x)\" \"two words\")\n++ printf x\n"
            + "+ for item in \"${list[@]}\"\n+ case \"$item\" in\n+ (( n=1 ))\n"
            + "+ for item in \"${list[@]}\"\n+ case \"$item\" in\n+ [[ two words == \\t\\w\\o\\ * ]]\n+ set +x\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task DirectAssignmentTracesBeforePublishingOrRejectingTheValue()
    {
        const string script = """
            value=old
            readonly fixed=kept
            PS4='[$value] '
            set -x
            value=new
            fixed=discard
            : reached
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared: false));
        Assert.Equal("[old] value=new\n[new] fixed=discard\nline 6: fixed: readonly variable\n"
            + "[new] : reached\n[new] set +x\n", host.StandardError.TextContent);
    }

    [Fact]
    public async Task ReopeningAClosedTraceDescriptorLeavesTracingOnStderr()
    {
        const string script = """
            exec 9>first
            BASH_XTRACEFD=9
            set -x
            exec 9>&-
            exec 9>next
            : reached
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared: true));
        Assert.Equal("+ exec\n", host.ReadFile("/first"));
        Assert.Empty(host.ReadFile("/next"));
        Assert.Equal("+ exec\n+ : reached\n+ set +x\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    private static async Task<int> RunAsync(string script, TestHost host, bool prepared)
    {
        if (!prepared)
            return (await host.RunAsync(script, CancellationToken.None)).ExitCode;
        using var memory = host.MemoryBudget.CreateScope();
        return (await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, memory, CancellationToken.None)).ExitCode;
    }
}
