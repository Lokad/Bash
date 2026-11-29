using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Tree;
namespace Lokad.Bash.Tests.EndToEnd;

public sealed class NamerefInspectionTestsEndToEnd
{
    // Recorded status/output contracts; nonempty diagnostics are substring assertions.
    [Theory]
    [InlineData("target=value; declare -n ref=target; declare -n chain=ref; printf '%s:%s\\n' \"${!chain}\" \"${!ref}\"", "target:target\n", 0, "")]
    [InlineData("declare -n ref; declare -n chain=ref; printf '<%s>:<%s>\\n' \"${!chain}\" \"${!ref}\"", "", 1, "chain: invalid indirect expansion")]
    [InlineData("a=(zero one); i=0; declare -n ref='a[i++]'; declare -n chain=ref; printf '%s:%s\\n' \"${!chain}\" \"$i\"", "a[i++]:0\n", 0, "")]
    [InlineData("declare -n ref; printf '<%s>\\n' \"${!ref}\"", "", 1, "ref: invalid indirect expansion")]
    [InlineData("declare -n a=b; declare -n b=a; printf '<%s>\\n' \"${!a}\"; printf after", "", 1, "a: invalid indirect expansion")]
    [InlineData("declare target; declare -n ref=target; declare -n chain=ref; printf '%s\\n' \"${!chain}\"", "target\n", 0, "")]
    public async Task IndirectExpansion_InspectsTheTerminalNamerefWithoutEvaluatingItsSelector(
        string script, string expectedOutput, int expectedStatus, string diagnostic)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(expectedStatus, result.ExitCode);
        if (diagnostic.Length == 0)
            Assert.Empty(result.StdErr);
        else
            Assert.Contains(diagnostic, result.StdErr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""v=([3]='one two' [7]=''); declare -n r='v[@]'; IFS=:; show "$r"; show "${r}"; show "${!r}" "${#r}" """,
        "<2>[one two][]\n<1>[one two:\u007f]\n<2>[v[@]][0]\n")]
    [InlineData("""v=('one two' three); declare -n r='v[*]'; IFS=; show "$r"; show $r; show ${r} """,
        "<1>[one twothree]\n<2>[one two][three]\n<1>[one two three]\n")]
    [InlineData("""declare -n r='v[@]' s='v[*]'; set -u; show "$r"; show "$s"; show "${#r}" """,
        "<0>\n<1>[]\n<1>[0]\n")]
    [InlineData("""v=('one two' three); declare -n r='v[@]'; set -u; IFS=:; show "${#r}" "${r:1:3}" """,
        "<2>[13][ne ]\n")]
    [InlineData("""v=(a ''); declare -n r='v[@]'; IFS=:; x="${r}"; y=${r@Q}; show "$x" "$y" """,
        "<2>[a ][$'\\001a \\177']\n")]
    [InlineData("""actual=(first second); declare -n v=actual r='v[@]' chain=r; show "$chain"; show "${chain@k}" "${!chain}" """,
        "<2>[first][second]\n<2>['first second'][v[@]]\n")]
    [InlineData("""v=(''); declare -n r='v[*]'; show "${r:-fallback}" "${r:+present}" """,
        "<2>[][present]\n")]
    [InlineData("""v=(abc def); declare -n r='v[@]'; show "${r//a/$((v[0]=7))}" "${v[0]}" "$r" """,
        "<4>[7bc def][7][7][def]\n")]
    [InlineData("""
        v=('one two' ''); declare -n r='v[@]'; IFS=:
        IFS= read -r -d '' out <<EOF
        <$r>|<${r}>|<${r@Q}>
        EOF
        show "$out"
        """, "<1>[<one two >|<one two >|<$'one two:\\177'>\n]\n")]
    public async Task AggregateNamerefReadsKeepTheSelectedExpansionRole(string script, string expected)
    {
        const string Show = """show(){ printf '<%s>' "$#"; for arg; do printf '[%s]' "$arg"; done; printf '\n'; }; """;
        var memory = new MemoryGovernor(1024 * 1024);
        await using var host = new TestHost { MemoryBudget = memory };

        var result = await host.RunAsync(Show + script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, memory.ReservedBytes);
    }
}
