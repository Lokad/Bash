using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class LastArgumentTests
{
    [Theory]
    [BothExecutionModes("v='first last'; : $v; printf '<%s>' \"$_\"", "<last>", 0)]
    [BothExecutionModes("v='first last'; : \"$v\"; printf '<%s>' \"$_\"", "<first last>", 0)]
    [BothExecutionModes("unset missing; true $missing; printf '<%s>' \"$_\"", "<true>", 0)]
    [BothExecutionModes("unset missing; builtin : 'quoted*' $missing; printf '<%s>' \"$_\"", "<quoted*>", 0)]
    [BothExecutionModes("pwd -LP -- \"$(printf -- -z)\" ''; printf '<%s:%s>' \"$?\" \"$_\"", "/\n<0:>", 0)]
    [BothExecutionModes(": first ''; printf '<%s>' \"$_\"; _=manual; printf '<%s>' \"$_\"", "<><>", 0)]
    [BothExecutionModes("f(){ printf '<%s>' \"$_\"; : body; }; : earlier; f call; printf '<%s>' \"$_\"", "<earlier><call>", 0)]
    [BothExecutionModes(": outer; (: inner); : first | : last; printf '<%s>' \"$_\"", "<outer>", 0)]
    [BothExecutionModes("declare -a v=(one two); printf '<%s>' \"$_\"; command --; printf '<%s>' \"$_\"", "<v><-->", 0)]
    [BothExecutionModes("builtin declare v='two words'; printf '<%s:%s>' \"$_\" \"$v\"", "<v=two words:two words>", 0)]
    [BothExecutionModes("v=old; declare v+=; printf '<%s:%s>' \"$_\" \"$v\"", "<v+=:old>", 0)]
    [BothExecutionModes("declare -a scratch=(one) v+='* $x $(ghost)'; printf '<%s>' \"$_\"", "<v+=* $x $(ghost)>", 0)]
    [BothExecutionModes("f(){ local; printf '<%s>' \"$_\"; }; f", "<local>", 0)]
    [BothExecutionModes("builtin test; printf '<%s:%s>' \"$?\" \"$_\"", "<1:test>", 0)]
    [BothExecutionModes("declare -n _=target; : tail; printf '<%s:%s>' \"$_\" \"$target\"", "<tail:tail>", 0)]
    [BothExecutionModes("trap 'printf \"<%s>\" \"$_\"' EXIT; set -e; false last", "<last>", 1)]
    [BothExecutionModes("trap 'printf \"<%s>\" \"$_\"' EXIT; : prior; exit 7", "<prior>", 7)]
    public async Task CompletedCommandsPublishTheirLastExpandedArgument(bool prepared, string script, string output, int status)
    {
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var actual = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(status, actual.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task LiteralOnlyFixedStatusTailDoesNotNeedOperandStorage()
    {
        var withoutOperand = await PeakAsync(":");
        var withOperand = await PeakAsync(": ':'");

        Assert.Equal(withoutOperand, withOperand);

        static async Task<long> PeakAsync(string source)
        {
            var governor = new MemoryGovernor(256 * 1024);
            using var owner = governor.CreateScope();
            await using var host = new TestHost { MemoryBudget = owner };
            var evaluation = new Eval(Parser.Parse(source));
            var result = await new Engine().RunAsync(evaluation, host, owner, CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(ShellValue.FromText(":"), evaluation.Variables["_"]);
            Assert.Empty(host.StandardError.TextContent);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return governor.PeakBytes;
        }
    }

    [Fact]
    public async Task RepeatedPlainArgumentKeepsTheOwnedBytes()
    {
        var value = ShellValue.FromBytes(new byte[] { 0xff, 0x0d });
        var evaluation = new Eval(Parser.Parse(": $'\\377\\r'; : $'\\377\\r'"));
        evaluation.SetVariable("_", value);
        await using var host = new TestHost();

        var result = await new Engine().RunAsync(evaluation, host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(value.Bytes, evaluation.Variables["_"].Bytes);
        Assert.Empty(host.StandardError.TextContent);
    }

    [Fact]
    public async Task RedirectionReadsThePriorArgumentAndTheNewBindingPreservesBytes()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            : target
            : $'\377\r' >"$_"
            printf '%s' "$_"
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new byte[] { 0xff, 0x0d }, host.StandardOutput.Content.ToArray());
        Assert.Equal("target", Assert.Single(host.CaptureEntries()).Key);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("export item[0]+=b", "<1:item[0]:unset>", "line 1: export: `item[0]': not a valid identifier\n")]
    [InlineData("command readonly item[0]={a,b}", "<1:item[0]:unset>",
        "line 1: readonly: `item[0]': not a valid identifier\nline 1: readonly: `item[0]': not a valid identifier\n")]
    [InlineData("export 'item[0]'=b keep=yes", "<1:keep=yes:yes>",
        "line 1: export: `item[0]': not a valid identifier\n")]
    [InlineData("export item[0]=b 2>&-", "<1:item[0]:unset>", "")]
    [InlineData("export(){ :; }; export item[0]={a,b}", "<0:item[0]=b:unset>", "")]
    public async Task RejectedFinalElementAssignmentPublishesTheName(string command, string output, string error)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(command + "\nprintf '<%s:%s:%s>' \"$?\" \"$_\" \"${keep-unset}\"",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ReadonlyLastArgumentKeepsThePreviousBinding()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            : prior; readonly _
            : tail
            printf '<%s>' "$_"
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<prior>", host.StandardOutput.TextContent);
        Assert.Equal(string.Concat(Enumerable.Repeat("_: readonly variable\n", 3)), host.StandardError.TextContent);
    }

    [Fact]
    public async Task LastArgumentRetainsOnlyItsByteSlice()
    {
        var backing = new byte[16 * 1024];
        var payload = backing.AsMemory(1024, 2048);
        payload.Span.Fill(0xff);
        var state = new Eval(Parser.Parse(": \"$1\""));
        state.ReplacePositionalParameters([ShellValue.FromBytes(payload)]);
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };

        var result = await new Engine().RunAsync(state, host, owner, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var retained = state.Variables["_"];
        Assert.True(retained.Bytes.Span.SequenceEqual(payload.Span));
        Assert.True(retained.TryGetCompactArrayCapacity(out var capacity));
        Assert.Equal(payload.Length, capacity);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }
}
