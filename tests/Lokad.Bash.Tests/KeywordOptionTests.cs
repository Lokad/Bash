using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed class KeywordOptionTests
{
    private const string Show = "show() { printf '[%s] <%s>' \"${item-unset}\" \"$#\"; printf ' <%s>' \"$@\"; printf '\\n'; }\n";

    [Theory]
    [InlineData("show before item=first", "[unset] <2> <before> <item=first>\n")]
    [InlineData("set -k; show before item=first; set +k; show after item=second",
        "[first] <1> <before>\n[unset] <2> <after> <item=second>\n")]
    [InlineData("set -o keyword; item=old; item=prefix show before item=\"$item-trailing\" \"$item\"; printf '[%s]' \"$item\"",
        "[prefix-trailing] <2> <before> <old>\n[old]")]
    [InlineData("set -k; text=item=expanded; show 'item=quoted' \"item\"=name \"$text\" item='right side'",
        "[right side] <3> <item=quoted> <item=name> <item=expanded>\n")]
    [InlineData("set -k; show before it\\\nem={one,two}; HOME=/synthetic; show before item=~",
        "[{one,two}] <1> <before>\n[/synthetic] <1> <before>\n")]
    [InlineData("set -k; export(){ show \"$@\"; }; export before item=temporary; printf '[%s]' \"${item-unset}\"",
        "[temporary] <1> <before>\n[unset]")]
    [InlineData("set -k; declare -a item=(one two) >/dev/null; printf '[%s]' \"${item-unset}\"", "[unset]")]
    [InlineData("set -k; command -v item=temporary echo; builtin printf '[%s]' before item=temporary after",
        "echo\n[before][after]")]
    [InlineData("set -k; $missing item=selected; $missing item[2]=second; printf '[%s][%s]' \"$item\" \"${item[2]}\"",
        "[selected][second]")]
    [InlineData("set -k; printf '%s' \"$(show before item=capture)\"; : | show before item=stage",
        "[capture] <1> <before>[stage] <1> <before>\n")]
    [InlineData("f(){ local -; set -k; show before item=inside; }; f; show before item=outside",
        "[inside] <1> <before>\n[unset] <2> <before> <item=outside>\n")]
    [InlineData("set -k; bash -c 'printf \"[%s] <%s>\" \"$item\" \"$*\"' child before item=inner after",
        "[inner] <before after>")]
    [InlineData("bash -k -c '[[ -o keyword ]] && echo before item=inner; case $SHELLOPTS in *keyword*) printf on;; esac' child",
        "before\non")]
    public Task ReachedAssignmentsUseTemporaryBindings(string body, string output) =>
        AssertBothReadersAsync(body, output, string.Empty);

    [Fact]
    public Task ArrayAssignmentWordDiagnosesTheUnexpandedTarget() =>
        AssertBothReadersAsync("set -k; idx=1; show before item[$idx]=invalid 'item[1]=literal'",
            "[unset] <2> <before> <item[1]=literal>\n", "line 2: `item[$idx]': not a valid identifier\n");

    [Fact]
    public Task QuotedSelectorKeepsItsAuthoredTarget() =>
        AssertBothReadersAsync("set -k; show before item['1']=invalid item=selected",
            "[selected] <1> <before>\n", "line 2: `item['1']': not a valid identifier\n");

    private static async Task AssertBothReadersAsync(string body, string output, string error)
    {
        var source = Show + body;
        await using var prepared = new TestHost();
        var preparedResult = await EndToEndHarness.RunScriptAsync(source, prepared);
        Assert.Equal(0, preparedResult.ExitCode);
        Assert.Equal(output, preparedResult.StdOut);
        Assert.Equal(error, preparedResult.StdErr);

        await using var streamed = new TestHost();
        var streamedResult = await streamed.RunAsync(source, CancellationToken.None);
        Assert.Equal(0, streamedResult.ExitCode);
        Assert.Equal(output, streamed.StandardOutput.TextContent);
        Assert.Equal(error, streamed.StandardError.TextContent);
    }
}
