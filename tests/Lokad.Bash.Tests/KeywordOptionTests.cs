using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed class KeywordOptionTests
{
    private const string Show = "show() { printf '[%s] <%s>' \"${item-unset}\" \"$#\"; printf ' <%s>' \"$@\"; printf '\\n'; }\n";

    [Theory]
    [BothExecutionModes("show before item=first", "[unset] <2> <before> <item=first>\n")]
    [BothExecutionModes("set -k; show before item=first; set +k; show after item=second",
        "[first] <1> <before>\n[unset] <2> <after> <item=second>\n")]
    [BothExecutionModes("set -o keyword; item=old; item=prefix show before item=\"$item-trailing\" \"$item\"; printf '[%s]' \"$item\"",
        "[prefix-trailing] <2> <before> <old>\n[old]")]
    [BothExecutionModes("set -k; text=item=expanded; show 'item=quoted' \"item\"=name \"$text\" item='right side'",
        "[right side] <3> <item=quoted> <item=name> <item=expanded>\n")]
    [BothExecutionModes("set -k; show before it\\\nem={one,two}; HOME=/synthetic; show before item=~",
        "[{one,two}] <1> <before>\n[/synthetic] <1> <before>\n")]
    [BothExecutionModes("set -k; export(){ show \"$@\"; }; export before item=temporary; printf '[%s]' \"${item-unset}\"",
        "[temporary] <1> <before>\n[unset]")]
    [BothExecutionModes("set -k; declare -a item=(one two) >/dev/null; printf '[%s]' \"${item-unset}\"", "[unset]")]
    [BothExecutionModes("set -k; command -v item=temporary echo; builtin printf '[%s]' before item=temporary after",
        "echo\n[before][after]")]
    [BothExecutionModes("set -k; $missing item=selected; $missing item[2]=second; printf '[%s][%s]' \"$item\" \"${item[2]}\"",
        "[selected][second]")]
    [BothExecutionModes("set -k; printf '%s' \"$(show before item=capture)\"; : | show before item=stage",
        "[capture] <1> <before>[stage] <1> <before>\n")]
    [BothExecutionModes("f(){ local -; set -k; show before item=inside; }; f; show before item=outside",
        "[inside] <1> <before>\n[unset] <2> <before> <item=outside>\n")]
    [BothExecutionModes("set -k; bash -c 'printf \"[%s] <%s>\" \"$item\" \"$*\"' child before item=inner after",
        "[inner] <before after>")]
    [BothExecutionModes("bash -k -c '[[ -o keyword ]] && echo before item=inner; case $SHELLOPTS in *keyword*) printf on;; esac' child",
        "before\non")]
    public Task ReachedAssignmentsUseTemporaryBindings(bool prepared, string body, string output) =>
        AssertKeywordAsync(prepared, body, output, string.Empty);

    [Theory]
    [BothExecutionModes]
    public Task ArrayAssignmentWordDiagnosesTheUnexpandedTarget(bool prepared) =>
        AssertKeywordAsync(prepared, "set -k; idx=1; show before item[$idx]=invalid 'item[1]=literal'",
            "[unset] <2> <before> <item[1]=literal>\n", "line 2: `item[$idx]': not a valid identifier\n");

    [Theory]
    [BothExecutionModes]
    public Task QuotedSelectorKeepsItsAuthoredTarget(bool prepared) =>
        AssertKeywordAsync(prepared, "set -k; show before item['1']=invalid item=selected",
            "[selected] <1> <before>\n", "line 2: `item['1']': not a valid identifier\n");

    private static async Task AssertKeywordAsync(bool prepared, string body, string output, string error)
    {
        var source = Show + body;
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(source, host)).ExitCode
            : (await host.RunAsync(source, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
    }
}
