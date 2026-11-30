using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class SubshellLevelTests
{
    [Theory]
    [BothExecutionModes("""show(){ printf '<%s>' "$BASH_SUBSHELL"; }; show; (show; (show); show); show""", "<0><1><2><1><0>")]
    [BothExecutionModes("""show(){ printf '<%s>' "$BASH_SUBSHELL"; }; printf '%s' "$(show)" "`show`"; show""", "<1><1><0>")]
    [BothExecutionModes("""
        f(){ printf '<%s:%s:%s>' "$1" "$mark" "$BASH_SUBSHELL"; }
        mark=$BASH_SUBSHELL f "$BASH_SUBSHELL" | { raw=$(cat); printf '%s' "$raw"; }
        """, "<0:0:1>")]
    [BothExecutionModes("""show(){ printf '<%s>' "$BASH_SUBSHELL"; }; : | (show; (show)); show""", "<1><2><0>")]
    [BothExecutionModes("""BASH_SUBSHELL=7; BASH_SUBSHELL+=2; printf '<%s>' "$BASH_SUBSHELL"; (printf '<%s>' "$BASH_SUBSHELL")""", "<2><3>")]
    [BothExecutionModes("""BASH_SUBSHELL=7; declare -n level=BASH_SUBSHELL; level+=2; printf '<%s>' "$level"; (printf '<%s>' "$level")""", "<72><73>")]
    [BothExecutionModes("""BASH_SUBSHELL=7; BASH_SUBSHELL=word; printf '<%s>' "$BASH_SUBSHELL"; (printf '<%s>' "$BASH_SUBSHELL")""", "<0><1>")]
    [BothExecutionModes("""export BASH_SUBSHELL=8; bash -c 'declare -p BASH_SUBSHELL' fixture; printf '<%s>' "$BASH_SUBSHELL" """, "declare -x BASH_SUBSHELL=\"0\"\n<8>")]
    [BothExecutionModes("""unset BASH_SUBSHELL; BASH_SUBSHELL=ordinary; (printf '<%s>' "$BASH_SUBSHELL")""", "<ordinary>")]
    [BothExecutionModes("""BASH_SUBSHELL=4; f(){ local -I BASH_SUBSHELL=8; (printf '<%s>' "$BASH_SUBSHELL"); }; f; printf '<%s>' "$BASH_SUBSHELL" """, "<9><8>")]
    [BothExecutionModes("""
        BASH_SUBSHELL=3
        (f(){ local BASH_SUBSHELL=hidden; declare -g BASH_SUBSHELL=8; printf '<%s>' "$BASH_SUBSHELL"; }
        f; printf '<%s>' "$BASH_SUBSHELL")
        printf '<%s>' "$BASH_SUBSHELL"
        """, "<hidden><8><3>")]
    public Task ExpansionAndExecutionSeeTheirOwnSubshellLevels(bool prepared, string script, string expected) =>
        CheckScriptAsync(prepared, script, expected, trace: null);

    [Theory]
    [BothExecutionModes("""
        parent=$BASHPID
        [[ $parent =~ ^[1-9][0-9]*$ && $$ == "$parent" ]] || exit 10
        show(){ [[ $BASHPID == "$parent" ]]; }
        show && eval show || exit 11
        ( [[ $BASHPID != "$parent" && $$ == "$parent" ]] ) || exit 12
        first=$(printf '%s' "$BASHPID"); second=$(printf '%s' "$BASHPID")
        [[ -n $first && $first != "$parent" && $first != "$second" && $BASHPID == "$parent" ]]
        """, "")]
    [BothExecutionModes("""
        parent=$BASHPID
        i=0
        BASHPID=i++
        declare BASHPID=i++
        printf -v BASHPID '%s' i++
        [[ $i == 0 && $BASHPID == "$parent" ]] || exit 13
        unset BASHPID
        BASHPID=ordinary
        (printf '%s' "$BASHPID")
        """, "ordinary")]
    [BothExecutionModes("""
        parent=$BASHPID
        f(){
            local -I BASHPID=ignored
            [[ $BASHPID == "$parent" ]] || return 14
            export BASHPID
            unset BASHPID
            [[ ! -v BASHPID ]] || return 15
            declare -p BASHPID
            BASHPID=ignored
            [[ $BASHPID == "$parent" ]]
        }
        f && [[ $BASHPID == "$parent" ]]
        """, "declare -i BASHPID\n")]
    [BothExecutionModes("""
        parent=$BASHPID
        show(){ printf '<%s>' "$BASHPID"; }
        f(){ local BASHPID=local; show; (show); }
        BASHPID=prefix show; f
        [[ $BASHPID == "$parent" ]]
        """, "<prefix><local><local>")]
    [BothExecutionModes("""
        parent=$BASHPID
        bash -c '[[ $BASHPID == "$$" && $BASHPID != "$1" ]]' probe "$parent" || exit 16
        (exec bash -c '[[ $$ == "$BASHPID" && $BASHPID == "$1" && $BASHPID != "$2" ]]' probe "$BASHPID" "$parent") || exit 17
        exec bash -c '[[ $$ == "$BASHPID" && $BASHPID == "$1" ]]' probe "$parent"
        """, "")]
    public Task CurrentShellIdentityFollowsTheBindingAndFork(bool prepared, string script, string expected) =>
        CheckScriptAsync(prepared, script, expected, trace: null);

    [Theory]
    [BothExecutionModes("phase=$BASHPID emit \"$BASHPID\" >\"stage$((BASHPID == parent))\" | :", "/stage0", "child")]
    [BothExecutionModes("shopt -s lastpipe; : | phase=$BASHPID emit \"$BASHPID\" >\"stage$((BASHPID == parent))\"", "/stage1", "caller")]
    [BothExecutionModes(">\"stage$((BASHPID == parent))\" | :", "/stage0", "")]
    public Task CurrentShellIdentityIsSetBeforePipelineExpansion(bool prepared, string pipeline, string path, string content) =>
        CheckScriptAsync(prepared, """
            parent=$BASHPID
            emit(){
                [[ $1 == "$phase" && $1 == "$BASHPID" ]] || return 18
                if [[ $1 == "$parent" ]]; then printf caller; else printf child; fi
            }
            """ + "\n" + pipeline + "\n[[ $BASHPID == \"$parent\" ]]", "", (path, content));

    [Theory]
    [BothExecutionModes("""show >"trace$((++BASH_SUBSHELL))" | :""", "/trace2", "<2>")]
    [BothExecutionModes("""(show) >"trace$BASH_SUBSHELL" | :""", "/trace1", "<1>")]
    [BothExecutionModes(""" >"trace$BASH_SUBSHELL" | :""", "/trace0", "")]
    public Task RedirectionsSeeTheReachedStageLevel(bool prepared, string stage, string path, string content) =>
        CheckScriptAsync(prepared, "show(){ printf '<%s>' \"$BASH_SUBSHELL\"; }; " + stage + "; show", "<0>", (path, content));

    private static async Task CheckScriptAsync(bool prepared, string script, string expected, (string Path, string Content)? trace)
    {
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        if (trace is { } file)
            Assert.Equal(file.Content, host.ReadFile(file.Path));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }
}
