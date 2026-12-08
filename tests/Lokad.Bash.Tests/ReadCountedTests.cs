using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed class ReadCountedTests
{
    [Fact]
    public async Task RepeatedScalarReadsReuseEvaluatorAdmission()
    {
        const int Records = 1000;
        var governor = new MemoryGovernor(1024 * 1024);
        var budget = new CountingMemoryBudget(governor);
        using var owner = budget.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var input = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("a b\n", Records)));

        var result = await EndToEndHarness.RunScriptAsync("while read -r value; do :; done", host, input);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.StdErr);
        Assert.InRange(budget.AdmissionCalls, 1, Records / 16);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("-rn3", "abcdef\n", "<0><abc><0><def>")]
    [InlineData("-rn3", "ab\ncd\n", "<0><ab><0><cd>")]
    [InlineData("-rn2", "ab\ncd\n", "<0><ab><0><>")]
    [InlineData("-rN3", "ab\ncd\n", "<0><ab\n><0><cd>")]
    [InlineData("-rN2 -n3", "ab\ncd\n", "<0><ab\n><0><cd>")]
    [InlineData("-rN3", "ab", "<1><ab><1><>")]
    [InlineData("-rn0", "abcdef\n", "<0><><0><abcdef>")]
    [InlineData("-r -d ''", "a\0bc\n", "<0><a><0><bc>")]
    [InlineData("-r -d ''", "ab", "<1><ab><1><>")]
    [InlineData("-rn2 -d ''", "a\0bc\n", "<0><a><0><bc>")]
    [InlineData("-rn2", "a\0bc\n", "<0><ab><0><c>")]
    [InlineData("-n2", "a\\\nbcd\n", "<0><ab><0><cd>")]
    [InlineData("-n2", "a\\\0bc\n", "<0><a><0><bc>")]
    public async Task ReadStoppingRulePreservesTheFollowingInput(string options, string data, string expected)
    {
        var script = $"IFS= read {options} value; first=$?; IFS= read -r tail; "
            + """printf '<%s><%s><%s><%s>' "$first" "$value" "$?" "$tail" """;
        var host = EndToEndHarness.BuildTree([]);
        var result = await EndToEndHarness.RunScriptAsync(script, host, ShellValue.FromText(data).Bytes);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("", "-n0 value 0>/dev/null", 1)]
    [InlineData("", "-N0 value 0>>/dev/null", 1)]
    [InlineData("exec 3>/dev/null; exec 8<&3; ", "-u8 -N0 value", 1)]
    [InlineData("exec 3>/dev/null; exec 3</dev/null; ", "-u3 -n0 value", 0)]
    [InlineData("", "-N0 value </dev/null", 0)]
    [InlineData("", "-n0 value 0<>/dev/null", 0)]
    public async Task ZeroCountUsesTheNullDescriptorModeWithoutReading(string setup, string operands, int status)
    {
        var script = setup + $"value=old; read {operands}; " + """printf '<%s><%s>' "$?" "$value" """;
        var host = EndToEndHarness.BuildTree([]);
        var result = await EndToEndHarness.RunScriptAsync(script, host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<{status}><>", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, host.ReadCallCount);
    }

    [Theory]
    [InlineData("-n0")]
    [InlineData("-N0")]
    public async Task ZeroCountSkipsRecordBufferAdmission(string option)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var budget = new CountingMemoryBudget(governor);
        using var owner = budget.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };

        var result = await EndToEndHarness.RunScriptAsync($"read {option} value", host, "next\n"u8.ToArray());

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, host.ReadCallCount);
        Assert.Equal(0, budget.EmptyReservationCalls);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task FailedZeroCountReplacesTheArrayBeforeErrexit()
    {
        const string script = """
            values=(old prior)
            trap 'printf "<%s>" "${#values[@]}"' EXIT
            set -e
            read -a values -n0 0>/dev/null
            echo reached
            """;
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("<0>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("value=old; read -n0 value 0>out", "<1><>")]
    [InlineData("exec 3>>out; value=old; read -u3 -N0 value", "<1><>")]
    [InlineData("exec 3>out; exec 8<&3-; read -u8 -N0 value", "<1><>")]
    [InlineData(": {fd}>out; read -u \"$fd\" -n0 value", "<1><>")]
    [InlineData("exec 3>out; : {fd}<&3; exec 3<&-; read -u \"$fd\" -n0 value", "<1><>")]
    [InlineData("exec 3>out; exec 3<input; read -u3 -N0 value", "<0><>")]
    [InlineData("exec 3<>input; read -u3 -N0 value", "<0><>")]
    public async Task ZeroCountUsesTheSelectedFileAccessWithoutReading(string setupAndRead, string expected)
    {
        var host = EndToEndHarness.BuildTree([("/input", "next\n")]);
        var result = await EndToEndHarness.RunScriptAsync(
            setupAndRead + """; printf '<%s><%s>' "$?" "$value" """, host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, host.ReadCallCount);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ZeroCountSeesTheSavedAccessAfterTemporaryRedirection()
    {
        var host = EndToEndHarness.BuildTree([("/input", "next\n")]);
        var result = await EndToEndHarness.RunScriptAsync("""
            exec 3>out
            { read -u3 -n0 value; printf '<%s>' "$?"; } 3<input
            read -u3 -N0 value
            printf '<%s><%s>' "$?" "$value"
            """, host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<0><1><>", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, host.ReadCallCount);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("exec 3>out; (read -u3 -n0 value; printf '<%s>' \"$?\")", "<1>")]
    [InlineData("exec 0>out; printf '%s' \"$(read -N0 value; printf '<%s>' \"$?\")\"", "<1>")]
    [InlineData("printf '%s' \"$(read -N0 value 0<&1; printf '<%s>' \"$?\")\"", "<1>")]
    [InlineData("exec 0>out; bash -c 'read -N0 value; printf \"<%s>\" \"$?\"'", "<1>")]
    [InlineData("(read -n0 value <&1; exit \"$?\") | :; printf '<%s><%s>' \"${PIPESTATUS[0]}\" \"${PIPESTATUS[1]}\"", "<1><0>")]
    [InlineData("exec 0>out; : | { read -n0 value; printf '<%s>' \"$?\"; }", "<0>")]
    public async Task ZeroCountUsesTheChildStreams(string script, string expected)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.Host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes]
    public async Task ExactCountSkipsFieldListAdmissionForNamedDestinations(bool prepared)
    {
        var limitedByDelimiter = await ObserveAsync("-rn3");
        var exact = await ObserveAsync("-rN3");

        Assert.Equal(limitedByDelimiter - 1, exact);

        async Task<long> ObserveAsync(string option)
        {
            var governor = new MemoryGovernor(1024 * 1024);
            var budget = new CountingMemoryBudget(governor);
            using var owner = budget.CreateScope();
            await using var host = new TestHost { MemoryBudget = owner };
            var script = $"read {option} first second; "
                + """printf '<%s:%s:%s>' "$?" "$first" "$second" """;
            var input = "abcdef\n"u8.ToArray();
            host.SetStandardInputBytes(input);
            var status = prepared ? (await EndToEndHarness.RunWithConfiguredInputAsync(script, host)).ExitCode
                : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

            Assert.Equal(0, status);
            Assert.Equal("<0:abc:>", host.StandardOutput.TextContent);
            ByteCaptureAssert.Empty(host.StandardError.Content);
            Assert.Equal(0, host.OpenFileCount);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return budget.ReservationCalls;
        }
    }

    [Theory]
    [InlineData("-n6", "<><a:b:c>", "<><a><b><c>")]
    [InlineData("-N6", "<:a:b:c><>", "<:a:b:c>")]
    public async Task ExactCountDisablesScalarAndArrayFieldSplitting(string option, string scalar, string array)
    {
        var script = $"IFS=: read {option} a b <<< ':a:b:c'; printf '<%s><%s>' \"$a\" \"$b\"; "
            + $"IFS=: read {option} -a fields <<< ':a:b:c'; printf '<%s>' \"${{fields[@]}}\"";
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(scalar + array, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("-n -1", "-1")]
    [InlineData("-N2147483648", "2147483648")]
    [InlineData("-n --help", "--help")]
    public async Task InvalidCountLeavesTheDescriptorAndBindingUntouched(string options, string operand)
    {
        var script = $"value=seed; read {options} value; first=$?; IFS= read -r tail; "
            + """printf '<%s><%s><%s>' "$first" "$value" "$tail" """;
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]), "abc\n"u8.ToArray());

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1><seed><abc>", result.StdOut);
        Assert.Equal($"line 1: read: {operand}: invalid number\n", result.StdErr);
    }

    [Fact]
    public async Task ReadCountCarriesEscapeAcrossDescriptorWindows()
    {
        var bytes = new byte[DescriptorReader.BufferSize + 4];
        bytes[DescriptorReader.BufferSize - 1] = (byte)'\\';
        "xyz\n"u8.CopyTo(bytes.AsSpan(DescriptorReader.BufferSize));
        var result = await EndToEndHarness.RunScriptAsync(
            """IFS= read -n1 value; first=$?; IFS= read -r tail; printf '<%s><%s><%s>' "$first" "$value" "$tail" """,
            EndToEndHarness.BuildTree([]), bytes);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<0><x><yz>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ReadCountUsesTheByteBoundaryInsideUtf8()
    {
        var result = await EndToEndHarness.RunScriptBytesAsync(
            """IFS= read -rn1 value; IFS= read -r tail; printf '<%s><%s>' "$value" "$tail" """,
            EndToEndHarness.BuildTree([]), "éx\n"u8.ToArray());

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new byte[] { (byte)'<', 0xc3, (byte)'>', (byte)'<', 0xa9, (byte)'x', (byte)'>' },
            result.StdOut);
        Assert.Empty(result.StdErr);
    }
}
