using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Tree;
namespace Lokad.Bash.Tests.EndToEnd;

public sealed class ArithmeticValuesTestsEndToEnd
{
    [Theory]
    [InlineData("i+1", "<0:-1><0:-1><1:0><0:2><0:5>")]
    [InlineData("1+i", "<0:-1><0:-1><1:0><0:2><0:5>")]
    [InlineData("i-1", "<0:-3><0:-5><0:-6><0:-6><0:-5>")]
    [InlineData("1-i", "<0:3><0:5><0:6><0:6><0:5>")]
    public async Task CompoundAssignmentReadsTheCurrentBinaryOperandEachIteration(string rhs, string expected)
    {
        var source = $"sum=0; for ((i=-2;i<3;i++)); do ((sum+={rhs})); printf '<%s:%s>' \"$?\" \"$sum\"; done";
        var result = await EvaluationTestHelper.RunPreparedWithoutFixturesAsync(source);

        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("sum=2; ((sum+=sum+1)); printf '<%s:%s>' \"$?\" \"$sum\"; ((sum+=1+sum)); printf '<%s:%s>' \"$?\" \"$sum\"", "<0:5><0:11>")]
    [InlineData("sum=-9223372036854775808; i=9223372036854775807; ((sum+=i+1)); printf '<%s:%s>' \"$?\" \"$sum\"", "<1:0>")]
    [InlineData("sum=9223372036854775807; i=0; ((sum+=1+i)); printf '<%s:%s>' \"$?\" \"$sum\"", "<0:-9223372036854775808>")]
    [InlineData("ticks=2; sum='ticks+=1'; i='ticks*=10'; ((sum+=i+1)); printf '<%s:%s:%s>' \"$?\" \"$sum\" \"$ticks\"", "<0:34:30>")]
    [InlineData("a=(10 20 30 40); slot=0; i='slot+=2'; ((a[slot++]+=i+1)); printf '<%s:%s:%s>' \"$?\" \"$slot\" \"${a[*]}\"", "<0:3:14 20 30 40>")]
    [InlineData("a=(10 20); declare -n sum='a[1]'; i=2; ((sum+=1+i)); printf '<%s:%s:%s>' \"$?\" \"$sum\" \"${a[*]}\"", "<0:23:10 23>")]
    public async Task CompoundAssignmentWithBinaryRhsPreservesValuesAndEffects(string source, string expected)
    {
        var result = await EvaluationTestHelper.RunPreparedWithoutFixturesAsync(source);

        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("printf '%s\\n' \"$((-9223372036854775808))\"", "-9223372036854775808\n")]
    [InlineData("value=18446744073709551617; ((value += 1)); printf '%s:%s\\n' \"$?\" \"$value\"", "0:2\n")]
    [InlineData("x=9223372036854775807; ((x++)); printf '%s:%s\\n' \"$?\" \"$x\"", "0:-9223372036854775808\n")]
    [InlineData("let 'x=-9223372036854775808' 'x/=-1'; printf '%s:%s\\n' \"$?\" \"$x\"; let 'x-=x'; printf '%s:%s\\n' \"$?\" \"$x\"", "0:-9223372036854775808\n1:0\n")]
    [InlineData("for ((i=9223372036854775807; i>0; ++i)); do printf '%s\\n' \"$i\"; done; printf '%s\\n' \"$i\"", "9223372036854775807\n-9223372036854775808\n")]
    [InlineData("value=-18446744073709551617; printf '%s\\n' \"$((value))\"", "-1\n")]
    [InlineData("x=9223372036854775807; printf '%s:' \"$((x++))\" \"$x\" \"$((--x))\"; printf '%s\\n' \"$x\"", "9223372036854775807:-9223372036854775808:9223372036854775807:9223372036854775807\n")]
    public async Task ArithmeticConsumers_PreserveSigned64BitValues(string script, string expected)
    {
        var result = await EvaluationTestHelper.RunPreparedWithoutFixturesAsync(script);

        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }
}
