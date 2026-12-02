using System.Diagnostics.CodeAnalysis;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class PrintfTargetBindingTests
{
    [Fact]
    public async Task SettledFormatterClearsFailureAndVariableOutputState()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            printf 'bad:%Z'
            printf '<%s:%02d>' "$?" 7
            printf -v saved 'a\000b'
            printf '<%s>x\000y' "$saved"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("bad:<1:07><a>x\0y"u8.ToArray(), result.Host.StandardOutput.Content.ToArray());
        Assert.Contains("invalid format character", result.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettledDiagnosticScopeStartsTheNextBuiltinOpen()
    {
        var state = new Eval(Parser.Parse("printf '%d' nope; printf '%d' next"));

        var first = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(FileDescriptor.StdErr, first.FileDescriptor);
        first.SetResult(DescriptorWriteResult.Failure(new OperationError("Synthetic diagnostic failure\n")));

        var second = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(FileDescriptor.StdErr, second.FileDescriptor);
        Assert.True(second.Content.Span.IndexOf("next"u8) >= 0);
        second.SetResult(DescriptorWriteResult.Open);

        var output = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(FileDescriptor.StdOut, output.FileDescriptor);
        Assert.Equal("0"u8.ToArray(), output.Content.ToArray());
        output.SetResult(DescriptorWriteResult.Open);

        Assert.Null(await state.GetNextStep());
        Assert.Equal(1, state.LastExitCode);
    }

    [Theory]
    [InlineData(32, true, false, 2)]
    [InlineData(4096, false, false, 2)]
    [InlineData(4096, false, true, 1)]
    [InlineData(4096, true, false, 1)]
    public async Task InvalidTargetDiagnosticAdmitsThePendingRecord(int nameBytes, bool refuseRecord, bool failWrite, int status)
    {
        var name = new byte[nameBytes];
        name.AsSpan().Fill((byte)'x');
        name[0] = (byte)'-';
        // Keep target validation separate from admission of the full diagnostic.
        name[1] = (byte)'[';
        name[^1] = 0xff;
        byte[] expected = [.. "line 1: printf: `"u8, .. name, .. "': not a valid identifier\n"u8];
        var state = new Eval(Parser.Parse("printf -v \"$1\" '%s' sample 2>errors"));
        state.ReplacePositionalParameters([ShellValue.FromBytes(name)]);
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        var budget = new DiagnosticBudget(owner, expected.Length, refuseRecord);
        state.Memory.Budget = budget;

        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        var descriptor = new FileDescriptor(17);
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
        var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
        var pending = budget.Diagnostic?.Bytes;
        Assert.Equal(descriptor, write.FileDescriptor);
        var actual = write.Content.ToArray();
        write.SetResult(failWrite ? DescriptorWriteResult.Failure(new OperationError("Synthetic write failure\n"))
            : DescriptorWriteResult.Open);

        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, close.Descriptor);
        close.SetResult(null);
        Assert.Null(await state.GetNextStep());
        Assert.Equal(status, state.LastExitCode);

        Assert.Equal(nameBytes == 4096, budget.Attempted);
        if (refuseRecord && nameBytes == 4096)
        {
            Assert.Equal("printf: shared memory budget exhausted\n"u8.ToArray(), actual);
            Assert.Null(pending);
            return;
        }

        Assert.Equal(expected, actual);
        if (nameBytes == 4096)
        {
            Assert.Equal(expected.Length, pending);
            Assert.Equal(0, budget.Diagnostic?.Bytes);
        }
        else
        {
            Assert.Null(pending);
        }
    }

    [Fact]
    public async Task ShellClosedStderrDiscardsTheUsageRecordBeforeAdmission()
    {
        var name = "-[" + new string('x', 4094);
        var length = "line 1: printf: `"u8.Length + name.Length + "': not a valid identifier\n"u8.Length;
        var state = new Eval(Parser.Parse("printf -v \"$1\" '%s' sample 2>&-"));
        state.ReplacePositionalParameters([ShellValue.FromText(name)]);
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        var budget = new DiagnosticBudget(owner, length, refuseRecord: true);
        state.Memory.Budget = budget;

        var operation = await state.GetNextStep();
        if (operation is WriteOperation discarded)
        {
            discarded.SetResult(DescriptorWriteResult.WriteFailure);
            Assert.Null(await state.GetNextStep());
        }
        Assert.Null(operation);
        Assert.Equal(2, state.LastExitCode);
        Assert.False(budget.Attempted);
    }

    // Observe only the final record, independently of command workspace growth.
    private sealed class DiagnosticBudget(IMemoryBudget owner, long length, bool refuseRecord) : IMemoryBudget
    {
        public bool Attempted { get; private set; }
        public IMemoryReservation? Diagnostic { get; private set; }

        public IMemoryScope CreateScope() => owner.CreateScope();

        public bool TryReserve(long bytes, [NotNullWhen(true)] out IMemoryReservation? reservation)
        {
            if (bytes != length)
                return owner.TryReserve(bytes, out reservation);
            Attempted = true;
            reservation = null;
            if (refuseRecord || !owner.TryReserve(bytes, out reservation))
                return false;
            Diagnostic = reservation;
            return true;
        }
    }

    // Bash 5.2.37, LC_ALL=C: global aliases and explicit element writes remain within the prefix.
    [Theory]
    [InlineData("a=9; declare -n r=a; a=0 printf -v 'b[r++]' x; printf '<%s>' \"$a\" \"${!b[@]}\"", "<9><0>")]
    [InlineData("a=9; declare -n r=a; a= printf -v 'b[${r:=4}]' x; printf '<%s>' \"$a\" \"${!b[@]}\"", "<9><4>")]
    [InlineData("a=(old keep); declare -n r=a; a=0 printf -v 'b[${r[2]:=4}]' x; printf '<%s>' \"${a[2]-missing}\" \"${a[@]}\" \"${!b[@]}\"", "<missing><old><keep><4>")]
    [InlineData("a=9; declare -n r=a; f(){ a=0 printf -v 'b[(r++,r++)]' x; }; f; printf '<%s>' \"$a\" \"${!b[@]}\"", "<9><1>")]
    [InlineData("a=(old keep); f(){ local -n r=a; a=0 printf -v 'b[${r[2]:=4}]' x; }; f; printf '<%s>' \"${a[2]-missing}\" \"${a[@]}\" \"${!b[@]}\"", "<missing><old><keep><4>")]
    public async Task SelectorWritesThroughNamerefsStayInTheTemporaryPrefix(string script, string output)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(output, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    // Bash 5.2.37, LC_ALL=C: scalar writes through local aliases retain the caller but do not change prefix reads.
    [Theory]
    [InlineData("a=9; f(){ local -n r=a; a=0 printf -v 'b[(r++,r++)]' x; }; f; printf '<%s>' \"$a\" \"${!b[@]}\"", "<1><0>")]
    [InlineData("a=9; f(){ local -n r=a; a= printf -v 'b[${r:=4}+${r:=5}]' x; }; f; printf '<%s>' \"$a\" \"${!b[@]}\"", "<5><9>")]
    [InlineData("a=(old keep); f(){ local -n r=a; a=0 printf -v 'b[r++]' x; }; f; printf '<%s>' \"${a[@]}\" \"${!b[@]}\"", "<1><keep><0>")]
    [InlineData("a=9; f(){ local -n r=a; g(){ a=0 printf -v 'b[r++]' x; }; g; }; f; printf '<%s>' \"$a\" \"${!b[@]}\"", "<1><0>")]
    [InlineData("a=9; f(){ local a=8; local -n r=a; a=0 printf -v 'b[r++]' x; printf '<%s>' \"$a\" \"${!b[@]}\"; }; f; printf '<%s>' \"$a\"", "<1><0><9>")]
    [InlineData("a=9; declare -n hop=a; f(){ local -n r=hop; a=0 printf -v 'b[(r++,r++)]' x; }; f; printf '<%s>' \"$a\" \"${!b[@]}\"", "<1><0>")]
    [InlineData("a=9; f(){ local -n r=a; a=0 printf -v 'b[(r++,r++)]' 'abc%n' a; }; f; printf '<%s>' \"$a\" \"${!b[@]}\"", "<4><3>")]
    public async Task ScalarSelectorWritesThroughLocalNamerefsRetainOnlyTheCaller(string script, string output)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(output, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    // Bash 5.2.37, LC_ALL=C: the temporary scalar supplies index zero, not the saved array's maximum.
    [Theory]
    [InlineData("a=([5]=old); a=temp printf -v 'a[-1]' new; printf '<%s>' \"${!a[@]}\" \"${a[@]}\"", "<0><5><new><old>", "")]
    [InlineData("a=(old keep); a=temp printf -v 'a[-2]' new; printf '<%s>' \"$?\" \"${a[@]}\"", "<1><old><keep>", "line 1: a[-2]: bad array subscript\n")]
    public async Task PrefixNegativeIndicesUseTheActiveBinding(string script, string output, string error)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(output, result.StdOut);
        Assert.Equal(error, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    // Recorded byte-stream contracts; no fresh native comparison is implied.
    [Theory]
    [InlineData("i=0; printf -v 'a[i++]' '%s' value; printf '<%s><%s><%s>' \"$i\" \"${!a[@]}\" \"${a[@]}\"", "3C313E3C303E3C76616C75653E", "", 0)]
    [InlineData("declare -A a; k=plain; printf -v 'a[$k]' '%s' value; printf '<%s><%s>' \"${!a[@]}\" \"${a[$k]}\"", "3C706C61696E3E3C76616C75653E", "", 0)]
    [InlineData("declare -A a; k=$'\\377'; printf -v 'a[$k]' '%s' $'\\376'; printf '<%s><%s>' \"${!a[@]}\" \"${a[$k]}\"", "3CFF3E3CFE3E", "", 0)]
    [InlineData("declare -A a; printf -v $'a[\\377]' '%s' value; printf '<%s><%s>' \"${!a[@]}\" \"${a[@]}\"", "3CFF3E3C76616C75653E", "", 0)]
    [InlineData("declare -A a; printf $'-va[\\377]' '%s' value; printf '<%s><%s>' \"${!a[@]}\" \"${a[@]}\"", "3CFF3E3C76616C75653E", "", 0)]
    [InlineData("a=([5]=old); printf -v 'a[-1]' '%s' new; printf '<%s><%s>' \"${!a[@]}\" \"${a[@]}\"", "3C353E3C6E65773E", "", 0)]
    [InlineData("declare -A a=([k]=old); printf -v a '%s' new; printf '<%s><%s><%s>' \"${a[0]}\" \"${a[k]}\" \"${#a[@]}\"", "3C6E65773E3C6F6C643E3C323E", "", 0)]
    [InlineData("i=0; declare -n ref='a[i++]'; printf -v ref '%s' value; printf '<%s><%s><%s><%s>' \"$i\" \"${!a[@]}\" \"${a[@]}\" \"${!ref}\"", "3C313E3C303E3C76616C75653E3C615B692B2B5D3E", "", 0)]
    [InlineData("declare -A a; declare -n ref=a; k=$'\\377'; printf -v 'ref[$k]' '%s' value; printf '<%s><%s>' \"${!a[@]}\" \"${a[@]}\"", "3CFF3E3C76616C75653E", "", 0)]
    [InlineData("i=0; j=0; printf -v 'a[i++]' -v 'b[j++]' '%s' value; printf '<%s><%s><%s><%s>' \"$i\" \"$j\" \"${a[0]-missing}\" \"${!b[@]}\"", "3C303E3C313E3C6D697373696E673E3C303E", "", 0)]
    [InlineData("i=0; printf -v 'a[i++]'; printf '<%s><%s><%s>' \"$?\" \"$i\" \"${a[0]-missing}\"", "3C323E3C303E3C6D697373696E673E", "7072696E74663A2075736167653A207072696E7466205B2D76207661725D20666F726D6174205B617267756D656E74735D0A", 0)]
    [InlineData("i=0; printf -v 'a[i++]' '%Z'; printf '<%s><%s><%s><%s>' \"$?\" \"$i\" \"${!a[@]}\" \"${a[@]}\"", "3C313E3C313E3C303E3C3E", "6C696E6520313A207072696E74663A20605A273A20696E76616C696420666F726D6174206368617261637465720A", 0)]
    [InlineData("i=0; printf -v 'a[i]' 'abc%n' i; printf '<%s><%s><%s>' \"$i\" \"${!a[@]}\" \"${a[@]}\"", "3C333E3C333E3C6162633E", "", 0)]
    [InlineData("declare -A a; printf -v 'a[$(printf selector >&2; printf key)]' '%s' \"$(printf argument >&2; printf value)\"; printf '<%s>' \"${a[key]}\"", "3C76616C75653E", "617267756D656E7473656C6563746F72", 0)]
    [InlineData("i=0; readonly -a a=(old); printf -v 'a[i++]' '%s' value; printf '<%s><%s><%s>' \"$?\" \"$i\" \"${a[0]}\"", "3C313E3C313E3C6F6C643E", "6C696E6520313A20613A20726561646F6E6C79207661726961626C650A", 0)]
    [InlineData("a=old; declare -rn ref=a; printf -v ref '%s' new; printf '<%s><%s><%s>' \"$?\" \"$a\" \"${!ref}\"", "3C303E3C6E65773E3C613E", "", 0)]
    [InlineData("readonly a=old; declare -n ref=a; printf -v ref '%s' new; printf '<%s><%s>' \"$?\" \"$a\"", "3C313E3C6F6C643E", "6C696E6520313A20613A20726561646F6E6C79207661726961626C650A", 0)]
    [InlineData("printf -v 'a[-1]' '%s' value; printf '<%s>' \"$?\"", "3C313E", "6C696E6520313A20615B2D315D3A20626164206172726179207375627363726970740A", 0)]
    [InlineData("printf -v 'a[]' '%s' value; printf '<%s>' \"$?\"", "3C323E", "6C696E6520313A207072696E74663A2060615B5D273A206E6F7420612076616C6964206964656E7469666965720A", 0)]
    [InlineData("declare -A a; k=; printf -v 'a[$k]' '%s' value; printf '<%s><%s>' \"$?\" \"${#a[@]}\"", "3C313E3C303E", "6C696E6520313A20615B246B5D3A20626164206172726179207375627363726970740A", 0)]
    [InlineData("i=0; printf -v 'a[(i++,1/0)]' '%s' value; printf '<%s><%s>' \"$?\" \"$i\"", "", "6C696E6520313A2028692B2B2C312F30293A206469766973696F6E206279203020286572726F7220746F6B656E2069732022302922290A", 1)]
    [InlineData("i=outer; i=0 printf -v 'a[i++]' '%s' value; printf '<%s><%s>' \"$i\" \"${!a[@]}\"", "3C313E3C303E", "", 0)]
    [InlineData("a=outer; f(){ local -A a; k=$'\\377'; printf -v 'a[$k]' '%s' value; printf '<%s>' \"${a[$k]}\"; }; f; printf '<%s>' \"$a\"", "3C76616C75653E3C6F757465723E", "", 0)]
    [InlineData("printf -v $'\\377' '%s' value; printf '<%s>' \"$?\"", "3C323E", "6C696E6520313A207072696E74663A2060FF273A206E6F7420612076616C6964206964656E7469666965720A", 0)]
    [InlineData("declare -A a; printf -v 'a[0]' '%s' value; printf '<%s><%s>' \"$?\" \"${a[0]}\"", "3C303E3C76616C75653E", "", 0)]
    [InlineData("declare -A a; printf -v 'a[key]' 'a\\0b'; printf '<%s>' \"${a[key]}\"", "3C613E", "", 0)]
    [InlineData("declare -n ref; printf -v ref '%s' destination; printf '<%s><%s>' \"$ref\" \"${!ref}\"", "3C3E3C64657374696E6174696F6E3E", "", 0)]
    [InlineData("declare -n ref; printf -v ref '%s' 'bad name'; printf '<%s><%s>' \"$?\" \"${!ref}\"", "", "6C696E6520313A207072696E74663A2060626164206E616D65273A206E6F7420612076616C6964206964656E7469666965720A6C696E6520313A207265663A20696E76616C696420696E64697265637420657870616E73696F6E0A", 1)]
    [InlineData("declare -n ref; declare -n hop=ref; printf -v hop '%s' destination; printf '<%s><%s>' \"$?\" \"${!ref}\"", "", "6C696E6520313A207265663A20696E76616C696420696E64697265637420657870616E73696F6E0A", 1)]
    [InlineData("declare -rn ref; printf -v ref '%s' destination; printf '<%s>' \"$?\"", "3C313E", "6C696E6520313A207265663A20726561646F6E6C79207661726961626C650A", 0)]
    [InlineData("readonly a=old; printf -v a '%Z'; printf '<%s>' \"$?\"", "3C313E", "6C696E6520313A207072696E74663A20605A273A20696E76616C696420666F726D6174206368617261637465720A6C696E6520313A20613A20726561646F6E6C79207661726961626C650A", 0)]
    [InlineData("printf -v 'a[-1]' '%Z'; printf '<%s>' \"$?\"", "3C313E", "6C696E6520313A207072696E74663A20605A273A20696E76616C696420666F726D6174206368617261637465720A6C696E6520313A20615B2D315D3A20626164206172726179207375627363726970740A", 0)]
    [InlineData("i=0; printf -v 'a[i++]' -z format; printf '<%s><%s>' \"$?\" \"$i\"", "3C323E3C303E", "6C696E6520313A207072696E74663A202D7A3A20696E76616C6964206F7074696F6E0A7072696E74663A2075736167653A207072696E7466205B2D76207661725D20666F726D6174205B617267756D656E74735D0A", 0)]
    [InlineData("i=0; printf -v 'a[]' -v 'a[i++]' format; printf '<%s><%s>' \"$?\" \"$i\"", "3C323E3C303E", "6C696E6520313A207072696E74663A2060615B5D273A206E6F7420612076616C6964206964656E7469666965720A", 0)]
    [InlineData("! printf -v 'a[-1]' value; printf '<%s>' \"$?\"", "3C303E", "6C696E6520313A20615B2D315D3A20626164206172726179207375627363726970740A", 0)]
    [InlineData("printf $'-\\377'; printf '<%s>' \"$?\"", "3C323E", "6C696E6520313A207072696E74663A202DFF3A20696E76616C6964206F7074696F6E0A7072696E74663A2075736167653A207072696E7466205B2D76207661725D20666F726D6174205B617267756D656E74735D0A", 0)]
    [InlineData("printf -v 'a[@]' value; printf '<%s>' \"$?\"", "3C313E", "6C696E6520313A20615B405D3A20626164206172726179207375627363726970740A", 0)]
    [InlineData("printf -v 'a[*]' value; printf '<%s>' \"$?\"", "3C313E", "6C696E6520313A20615B2A5D3A20626164206172726179207375627363726970740A", 0)]
    [InlineData("declare -A a; printf -v 'a[@]' value; printf '<%s><%s>' \"$?\" \"${a[@]}\"", "3C303E3C76616C75653E", "", 0)]
    [InlineData("printf -v 'a[2147483648]' value; printf '<%s><%s>' \"${!a[@]}\" \"${a[@]}\"", "3C323134373438333634383E3C76616C75653E", "", 0)]
    [InlineData("i=0; printf -v 'a[(i++,-1)]' value; printf '<%s><%s>' \"$?\" \"$i\"", "3C313E3C313E", "6C696E6520313A20615B28692B2B2C2D31295D3A20626164206172726179207375627363726970740A", 0)]
    [InlineData("readonly -A a=(); printf -v 'a[$(printf selector >&2; printf key)]' value; printf '<%s>' \"$?\"", "3C313E", "73656C6563746F726C696E6520313A20613A20726561646F6E6C79207661726961626C650A", 0)]
    public async Task AssignsSelectedLocationAfterFormatting(
        string script, string outputHex, string errorHex, int exitCode)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), result.Host.StandardOutput.Content.ToArray());
        Assert.Equal(Convert.FromHexString(errorHex), result.Host.StandardError.Content.ToArray());
    }
}
