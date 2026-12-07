using Lokad.Bash.Files;
using Lokad.Bash.Tree;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Helpers;

namespace Lokad.Bash.Tests;

public sealed class ByteAssignmentTargetTests
{
    // Bash 5.2.21/C.UTF-8 timing and value bytes; numeric diagnostic wording remains a separate gate.
    [Theory]
    [InlineData("""
        slice() { part=${value:1:2}; }
        value=$'z\u03bb\377q'
        slice
        printf '<%s>' "$part"
        unset value
        target='a bc'
        declare -n value=target
        slice
        printf '<%s>' "$part"
        unset -n value
        value=
        slice
        fallback=${missing:-7}
        printf '<%s:%s>' "$part" "$fallback"
        """, "3CCEBBFF3E3C20623E3C3A373E", "", 0)]
    [InlineData("i=0; a[ 1 + 1 ]=$'\\377\\u03bb'; printf '%s' \"${a[2]}\"\n", "FFCEBB", "", 0)]
    [InlineData("i=0; a[i++]=$'\\377'; printf '%s|%s' \"${a[0]}\" \"$i\"\n", "FF7C31", "", 0)]
    [InlineData("i=0; a[i++]=$((i+=10))$'\\377'; printf '%s|%s' \"$i\" \"${a[10]}\"\n", "31317C3130FF", "", 0)]
    [InlineData("""
        store() { arr[v=9,0]=$v; }
        v=$'A \377'
        store
        printf '<%s:%s>' "${arr[0]}" "$v"
        unset v
        target='b c'
        declare -n v=target
        store
        printf '<%s:%s>' "${arr[0]}" "$target"
        """, "3C4120FF3A393E3C6220633A393E", "", 0)]
    [InlineData("index=$'\\377'; a[$index]=$(printf rhs >&2); printf after\n", "", "7268736C696E6520313A20FF3A2073796E746178206572726F723A206F706572616E6420657870656374656420286572726F7220746F6B656E2069732022FF22290A", 1)]
    [InlineData("a[$(printf selector >&2)]=\"${missing:?$'\\377'}\"; printf after\n", "", "6C696E6520313A206D697373696E673A20FF0A", 1)]
    [InlineData("a=old; readonly a; declare -n r=a; r[0]=$(printf rhs >&2); printf after\n", "", "7268736C696E6520313A20723A20726561646F6E6C79207661726961626C650A", 1)]
    public async Task Evaluation_TargetSelectionPreservesByteValuesAndEffects(
        string script, string outputHex, string errorHex, int exitCode)
    {
        var result = await EndToEndHarness.RunScriptBytesAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), result.StdOut);
        Assert.Equal(Convert.FromHexString(errorHex), result.StdErr);
    }

    [Theory]
    [InlineData("false && a[", "]=$(printf forbidden >&2); printf done\n", "646F6E65", "", 0)]
    [InlineData("a[", "]=$(printf rhs >&2); printf after\n", "", "7268736C696E6520313A20FF3A2073796E746178206572726F723A206F706572616E6420657870656374656420286572726F7220746F6B656E2069732022FF22290A", 1)]
    [InlineData("a[", "]=${missing:?error}; printf after\n", "", "6C696E6520313A206D697373696E673A206572726F720A", 1)]
    [InlineData("a[0]=x; printf '%s' \"${a[", "]}\"; printf after\n", "", "6C696E6520313A20FF3A2073796E746178206572726F723A206F706572616E6420657870656374656420286572726F7220746F6B656E2069732022FF22290A", 1)]
    [InlineData("a[0]=x; ref='a[", "]'; printf '%s' \"${!ref}\"; printf after\n", "", "6C696E6520313A20FF3A2073796E746178206572726F723A206F706572616E6420657870656374656420286572726F7220746F6B656E2069732022FF22290A", 1)]
    [InlineData("x=set; printf '%s' \"${x:-${a[", "]}}\"; printf done\n", "736574646F6E65", "", 0)]
    [InlineData("a[ 1 + 1 ]='", "'; printf '%s' \"${a[2]}\"\n", "FF", "", 0)]
    [InlineData("declare -A a; false && a['", "']=value; printf done\n", "646F6E65", "", 0)]
    public async Task Evaluation_TargetSourceIsDecodedOnlyByItsReachedConsumer(
        string prefix, string suffix, string outputHex, string errorHex, int exitCode)
    {
        var source = ByteMemoryBuilder.CreateUnaccounted(0);
        source.Append(Utf8Text.Encode(prefix)).Append(0xff).Append(Utf8Text.Encode(suffix));
        var host = EndToEndHarness.WithMemoryBudget(EndToEndHarness.BuildTree([]), new Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.DefaultBytes));
        // This asserts reached effects and bytes, with the harness's normal integration deadline.
        var result = await EndToEndHarness.RunSourceBytesAsync(source.ToMemory(), host, TimeSpan.FromSeconds(10));

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), result.StdOut);
        Assert.Equal(Convert.FromHexString(errorHex), result.StdErr);
    }

    [Fact]
    public async Task PreparedByteCapturesSurviveReuseOfTheFixtureHost()
    {
        await using var host = new TestHost();
        var first = await EndToEndHarness.RunScriptBytesAsync("printf '\\377'; printf '\\376' >&2", host);
        var second = await EndToEndHarness.RunScriptBytesAsync("printf next", host);

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        Assert.Equal(new byte[] { 0xff }, first.StdOut);
        Assert.Equal(new byte[] { 0xfe }, first.StdErr);
        Assert.Equal("next"u8.ToArray(), second.StdOut);
        Assert.Empty(second.StdErr);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("é\r\n", "é\r\n")]
    public async Task PreparedTextFixtureReplacesPreviouslyConfiguredInput(string? input, string expected)
    {
        await using var host = new TestHost();
        host.SetStandardInput("previous input");

        var result = await EvaluationTestHelper.RunAsync("cat", input, host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task PreparedTextRunnerCopiesCallerInputBeforeReading()
    {
        await using var host = new TestHost();
        byte[] buffer = [0xff, (byte)'A', (byte)'B'];
        host.BeforeRead = () => buffer[1] = (byte)'X';

        var result = await EndToEndHarness.RunScriptAsync("cat", host, buffer.AsMemory(0, 2));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal((byte)'X', buffer[1]);
        Assert.Equal(new byte[] { 0xff, (byte)'A' }, host.StandardOutput.Content.ToArray());
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task PreparedByteSourceUsesConfiguredMalformedInput()
    {
        await using var host = new TestHost();
        byte[] input = [0xff, (byte)'\r', (byte)'\n'];
        host.SetStandardInputBytes(input);

        var result = await EndToEndHarness.RunSourceBytesAsync("cat"u8.ToArray(), host, TimeSpan.FromSeconds(10));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(input, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public void Parse_TargetRetainsSelectorBytesAndCarriageReturn()
    {
        var source = ByteMemoryBuilder.CreateUnaccounted(0);
        source.Append("ar\\\nr[1\r + '"u8).Append(0xff).Append("']\\\n=value"u8);

        var command = Assert.IsType<SimpleCommand>(Assert.Single(Parser.Parse(source.ToMemory()).Commands));
        var target = Assert.Single(command.Assignments).Target;
        Assert.Equal(Convert.FromHexString("6172725B310D202B2027FF275D"), target.Bytes.ToArray());
    }
}
