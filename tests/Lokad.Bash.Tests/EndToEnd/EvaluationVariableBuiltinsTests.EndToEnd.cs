using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Tree;
namespace Lokad.Bash.Tests.EndToEnd;

public sealed class EvaluationVariableBuiltinsTestsEndToEnd
{
    [Theory]
    [InlineData("test -v 'values[$((i++))]'", "1:0:10:unset")]
    [InlineData("[[ -v values[$((i++))] ]]", "0:1:10:unset")]
    [InlineData("unset 'values[$((i++))]'", "0:0:10:unset")]
    [InlineData("printf -v 'values[$((i++))]' %s 7", "0:0:10:7")]
    [InlineData("read -r 'values[$((i++))]' <<<7", "0:0:10:7")]
    public async Task AssocExpandOnceSelectsTheLiteralBuiltinKey(string command, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            shopt -s assoc_expand_once
            declare -A values=([0]=10)
            key='$((i++))'
            i=0
            {{command}}
            printf '%s:%s:%s:%s' "$?" "$i" "${values[0]-unset}" "${values[$key]-unset}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("printf -v \"values[$key]\" %s 7", "7")]
    [InlineData("read -r \"values[$key]\" <<<7", "7")]
    [InlineData("unset \"values[$key]\"", "unset")]
    public async Task AssocExpandOnceParsesQuoteBytesInABuiltinKey(string command, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            shopt -s assoc_expand_once
            declare -A values=([0]=10)
            key="x'y"
            values[$key]=20
            {{command}}
            printf '%s:%s:%s' "$?" "${values[0]}" "${values[$key]-unset}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0:10:" + expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("name=kept; ")]
    [InlineData("")]
    public async Task UnsetLeavesTheNameUnassignedAndReportsSuccess(string setup)
    {
        var script = setup + """unset name; printf '<%s><%s>' "$?" "${name-unset}" """;
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("<0><unset>", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_HashBuiltin_ReportsTheEmptyTable()
    {
        var result = await EvaluationTestHelper.RunAsync("hash");

        Assert.Equal("hash: hash table empty\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("hash -r")]
    [InlineData("hash -rr -l --")]
    [InlineData("hash -l 1>&-")]
    [InlineData("command hash -lr")]
    [InlineData("builtin hash -r")]
    [InlineData("option=-r; hash $option \"$@\"")]
    public async Task Evaluation_HashBuiltin_EmptyControlsSucceedUnderErrexit(string script)
    {
        var result = await EvaluationTestHelper.RunAsync("set -e; " + script + "; printf after");

        Assert.Equal("after", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("hash -- -r", 1, "")]
    [InlineData("hash -r -- --help", 1, "")]
    [InlineData("hash -rz --help", 2, "line 1: hash: -z: invalid option\nhash: usage: hash [-dlrt] [--] [name ...]\n")]
    [InlineData("hash -z 2>&-", 2, "")]
    [InlineData("hash -r --help 1>&-", 2, "")]
    [InlineData("hash 1>&-", 1, "line 1: hash: write error: Bad file descriptor\n")]
    public async Task Evaluation_HashBuiltin_RespectsTheOptionAndDescriptorBoundaries(
        string script, int status, string error)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(status, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal(error, result.StdErr);
    }

    [Theory]
    [InlineData("hash -d absent_one absent_two", 0, "")]
    [InlineData("hash -d", 1, "line 1: hash: -d: option requires an argument\n")]
    [InlineData("hash -t", 1, "line 1: hash: -t: option requires an argument\n")]
    [InlineData("hash -t -d --", 1, "line 1: hash: -d: option requires an argument\n")]
    [InlineData("hash -dt directory/name", 1, "line 1: hash: directory/name: not found\n")]
    [InlineData("command hash -t -- -name --help", 1, "line 1: hash: -name: not found\nline 1: hash: --help: not found\n")]
    [InlineData("builtin hash -rt echo 2>&-", 1, "")]
    public async Task Evaluation_HashBuiltin_UsesEmptyCacheEntrySemantics(string script, int status, string error)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(status, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal(error, result.StdErr);
    }

    [Fact]
    public async Task Evaluation_HashTargetMissUsesDefinitionLocationAndPreservesRawBytes()
    {
        await using var host = new TestHost();
        host.AddFile("/define.sh", "f() {\n command hash -t $'\\377' echo 2>diagnostic\n}\n");
        host.AddFile("/invoke.sh", ":\nf\n");
        var result = await host.RunAsync("source ./define.sh\nsource ./invoke.sh", CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        byte[] expected =
        [
            .. "./define.sh: line 2: hash: "u8, 0xff, .. ": not found\n"u8,
            .. "./define.sh: line 2: hash: echo: not found\n"u8
        ];
        Assert.Equal(expected, host.ReadFileBytes("/diagnostic"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task Evaluation_HashBuiltin_RoutesReachedHelpThroughRedirection()
    {
        var host = EndToEndHarness.BuildTree([]);
        var result = await EndToEndHarness.RunScriptAsync("command hash -r --help -z >usage", host);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.StartsWith("hash: hash [-dlrt] [--] [name ...]\n", host.ReadFile("/usage"), StringComparison.Ordinal);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task Evaluation_HashBuiltin_PreservesTheInvalidOptionByte()
    {
        var host = EndToEndHarness.BuildTree([]);
        var result = await EndToEndHarness.RunScriptAsync("hash $'-r\\377'", host);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.StdOut);
        byte[] expected = [.. "line 1: hash: -"u8, 0xff, .. ": invalid option\nhash: usage: hash [-dlrt] [--] [name ...]\n"u8];
        Assert.Equal(expected, host.StandardError.Content.ToArray());
    }

    [Fact]
    public async Task Evaluation_ShiftBuiltin_RemovesFirstParameter()
    {
        // This test verifies that "shift" removes the first positional parameter.
        // The script sets parameters, shifts once, and echoes $1; STDOUT must be "b\n".
        // If shift fails, the output would be "a\n".
        var script = @"set a b; shift; echo $1";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("b\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [BothExecutionModes("""
        drive() {
            shift
            printf '<%s:%s:%s:%s>\n' "$?" "${PIPESTATUS[0]}" "$#" "$_"
        }
        drive first second
        shift() { printf 'shadow\n'; }
        drive only
        unset -f shift
        drive first second
        """, "<0:0:1:shift>\nshadow\n<0:0:1:shift>\n<0:0:1:shift>\n", 0)]
    public async Task RepeatedArgumentlessShiftObservesTheCurrentFunctionBinding(
        bool prepared, string script, string expectedOutput, int expectedStatus)
    {
        await using var host = new TestHost();
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Syntax.Parser.Parse(script)), host)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Equal(expectedOutput, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
    }

    [Fact]
    public async Task Evaluation_ShiftBuiltin_RemovesExplicitCount()
    {
        // This test verifies that "shift N" removes N positional parameters.
        // The script shifts two parameters and echoes $1; STDOUT must be "c\n".
        // If the count is ignored, the output would be "b\n".
        var script = @"set a b c; shift 2; echo $1";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("c\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_ShiftBuiltin_TooLargeReturnsFailure()
    {
        // This test verifies that shifting more parameters than available fails.
        // The script sets two parameters and shifts three; it must emit no output and exit with code 1.
        // If the error is ignored, the exit code would be 0.
        var script = @"set a b; shift 3";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(1, result.ExitCode);
    }

    [Theory]
    [InlineData("", "", "<1:0>", "shift count out of range")]
    [InlineData("--", "", "<1:0>", "--: shift count out of range")]
    [InlineData("' +003\t'", "a b", "<1:2><a><b>", " +003\t: shift count out of range")]
    [InlineData("-- 3", "a b", "<1:2><a><b>", "--: shift count out of range")]
    [InlineData("2", "a b", "<0:0>", "")]
    public async Task ShiftVerboseReportsTheFirstOperandAndPreservesTheFrameOnFailure(
        string operands, string positionals, string output, string diagnostic)
    {
        var result = await EvaluationTestHelper.RunAsync($"shopt -s shift_verbose; set -- {positionals}; shift {operands}; "
            + "printf '<%s:%s>' \"$?\" \"$#\"; for arg; do printf '<%s>' \"$arg\"; done");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Equal(diagnostic.Length == 0 ? "" : "line 1: shift: " + diagnostic + "\n", result.StdErr);
    }

    [Theory]
    [InlineData("local -; ", "")]
    [InlineData("", "line 3: shift: 3: shift count out of range\n")]
    public async Task ShiftVerboseIsRestoredByLocalOptionSnapshots(string snapshot, string callerDiagnostic)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            report() { {{snapshot}}shopt -s shift_verbose; shift 3; }
            report one
            shift 3
            """);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal("line 1: shift: 3: shift count out of range\n" + callerDiagnostic, result.StdErr);
    }

    [Fact]
    public async Task ShiftVerboseUsesTheActiveStderrThroughNegation()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            shopt -s shift_verbose
            set -- one
            ! shift 3 2>note
            printf '%s:%s\n' "$?" "$1"
            shift 3 2>&-
            """, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("0:one\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("line 3: shift: 3: shift count out of range\n", host.ReadFile("/note"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task Evaluation_ShiftBuiltin_InvalidCountReturnsFailure()
    {
        var result = await EvaluationTestHelper.RunAsync("shift nope");

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal("line 1: shift: nope: numeric argument required\n", result.StdErr);
        Assert.Equal(1, result.ExitCode);
    }

    [Theory]
    [InlineData("shift --", "<0:2><b c><>", "")]
    [InlineData("shift -- +1", "<0:2><b c><>", "")]
    [InlineData("shift $'\\t\\r\\n\\v\\f+1 \\t'", "<0:2><b c><>", "")]
    [InlineData("shift -0", "<0:3><a><b c><>", "")]
    [InlineData("shift 4294967296", "<1:3><a><b c><>", "")]
    [InlineData("shift 9223372036854775807", "<1:3><a><b c><>", "")]
    [InlineData("shift 9223372036854775808", "<1:3><a><b c><>", "line 1: shift: 9223372036854775808: numeric argument required\n")]
    [InlineData("shift -9223372036854775808", "<1:3><a><b c><>", "line 1: shift: -9223372036854775808: shift count out of range\n")]
    [InlineData("shift -- -1", "<1:3><a><b c><>", "line 1: shift: --: shift count out of range\n")]
    [InlineData("shift nope extra", "<1:3><a><b c><>", "line 1: shift: nope: numeric argument required\n")]
    [InlineData("unset count; shift $count", "<0:2><b c><>", "")]
    [InlineData("count=; shift \"$count\"", "<1:3><a><b c><>", "line 1: shift: : numeric argument required\n")]
    public async Task Evaluation_ShiftBuiltin_ValidatesExpandedCountBeforeChangingFrame(
        string command, string output, string error)
    {
        var result = await EvaluationTestHelper.RunAsync("set -- a 'b c' ''; " + command
            + "; printf '<%s:%s>' \"$?\" \"$#\"; for arg; do printf '<%s>' \"$arg\"; done");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Equal(error, result.StdErr);
    }

    [Fact]
    public async Task Evaluation_ShiftBuiltin_SurplusFieldsExitThroughActiveRedirection()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "set -- a b; shift 1 \"$(printf once >fact)\" 2>err; printf unexpected", CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("once", host.ReadFile("/fact"));
        Assert.Equal("line 1: shift: too many arguments\n", host.ReadFile("/err"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task Evaluation_ShiftBuiltin_PreservesInvalidOperandBytes()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("shift $'\\377'", CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("6C696E6520313A2073686966743A20FF3A206E756D6572696320617267756D656E742072657175697265640A",
            Convert.ToHexString(host.StandardError.Content.Span));
    }

    [Fact]
    public async Task Evaluation_ShiftBuiltin_HelpPreservesPositionals()
    {
        var result = await EvaluationTestHelper.RunAsync(
            "set -- a b; shift --help; printf '<%s:%s>' \"$?\" \"$#\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.StartsWith("shift: shift [--] [n]\n", result.StdOut);
        Assert.EndsWith("<2:2>", result.StdOut);
    }

    [Fact]
    public async Task Evaluation_SetBuiltin_ReplacesPositionalParameters()
    {
        // This test verifies that "set" replaces positional parameters.
        // The script sets parameters and echoes them; STDOUT must be "a b\n".
        // If set fails, the output would be empty.
        var script = @"set a b; echo $1 $2";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a b\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_SetBuiltin_DoubleDashClearsParameters()
    {
        // This test verifies that "set --" clears positional parameters.
        // The script sets parameters, clears them, and echoes $#; STDOUT must be "0\n".
        // If parameters are not cleared, the output would be non-zero.
        var script = @"set a b; set --; echo $#";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("0\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_SetBuiltin_DoubleDashKeepsLeadingDashArgument()
    {
        // This test verifies that "set --" allows a leading dash argument.
        // The script sets "-- -x" and echoes $1; STDOUT must be "-x\n".
        // If "--" is ignored, the parameter would be treated as an option.
        var script = @"set -- -x; echo $1";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("-x\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_SetBuiltin_DoubleDashDropsUnquotedMissingExpansion()
    {
        var script = @"unset missing; set -- $missing; echo $#";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("0\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_SetBuiltin_DoubleDashPreservesQuotedMissingExpansion()
    {
        var script = @"unset missing; set -- ""$missing""; printf '[%s] %s\n' ""$1"" ""$#""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("[] 1\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_SetBuiltin_SingleDashLeavesParametersUnchanged()
    {
        // This test verifies that "set -" does not alter positional parameters.
        // The script sets parameters, runs "set -", and echoes them; STDOUT must be "a b\n".
        // If parameters are cleared, the output would be empty.
        var script = @"set a b; set -; echo $1 $2";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("a b\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_SetBuiltin_InvalidOptionReturnsFailure()
    {
        var script = @"set -C";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal("line 1: set: -C: unsupported option\n", result.StdErr);
        Assert.Equal(2, result.ExitCode);
    }
}
