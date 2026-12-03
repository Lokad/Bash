using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Tree;
namespace Lokad.Bash.Tests.EndToEnd;

public sealed class ArrayAssignmentTargetTestsEndToEnd
{
    [Theory]
    [BothExecutionModes]
    public async Task BareSelectorUsesTheReachedArrayKind(bool prepared)
    {
        const string script = """
            store() { a[i]=$1; }
            i=1; store first
            i=2; store second
            a[${i}]+=!
            printf '<%s:%s>' "${a[1]}" "${a[2]}"
            unset a
            declare -A a
            store literal
            printf '<%s:%s>' "${a[i]}" "${a[2]-missing}"
            """;
        await using var host = new TestHost();
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<first:second!><literal:missing>", host.StandardOutput.TextContent);
        Assert.Equal("", host.StandardError.TextContent);
    }

    [Theory]
    [BothExecutionModes]
    public async Task BareIndexedSelectorEvaluatesTheCurrentArithmeticBinding(bool prepared)
    {
        const string script = """
            i='j+1'; j=2; a[i]=first
            j=5; a[i]=second
            i='j++'; a[i]=third
            printf '<%s:%s:%s:%s>' "${a[3]}" "${a[6]}" "${a[5]}" "$j"
            """;
        await using var host = new TestHost();
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<first:second:third:6>", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
    }

    [Theory]
    [BothExecutionModes]
    public async Task BinarySelectorUsesTheReachedArrayKindAndArithmeticBinding(bool prepared)
    {
        const string script = """
            store() { a[i*2]=$1; }
            a=()
            i=2; store first
            i=3; store second
            i='j++'; j=4; store third
            printf '<%s:%s:%s:%s>' "${a[4]}" "${a[6]}" "${a[8]}" "$j"
            i=3; a[2-i]=tail
            printf '<%s>' "${a[8]}"
            unset a
            declare -A a
            store literal
            printf '<%s:%s>' "${a[i*2]}" "${a[6]-missing}"
            """;
        await using var host = new TestHost();
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<first:second:third:5><tail><literal:missing>", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
    }

    [Theory]
    [InlineData("arr[-1]=x", "line 1: arr[-1]: bad array subscript\n", true)]
    [InlineData("arr[1/0]=x", "line 1: 1/0: division by 0 (error token is \"0\")\n", false)]
    [InlineData("arr[$((1/0))]=x", "line 1: 1/0: division by 0 (error token is \"0\")\n", true)]
    [InlineData("arr[0]=$((1/0))", "line 1: 1/0: division by 0 (error token is \"0\")\n", true)]
    [InlineData("readonly arr; arr[0]=x", "line 1: arr: readonly variable\n", true)]
    [InlineData("readonly arr; arr=x", "line 1: arr: readonly variable\n", true)]
    [InlineData("declare -A arr; key=; arr[$key]=x", "line 1: arr[$key]: bad array subscript\n", true)]
    [InlineData("arr[${missing:?bad}]=x", "line 1: missing: bad\n", false)]
    [InlineData("readonly arr; : ${arr:=x}", "line 1: arr: readonly variable\n", true)]
    public async Task Evaluation_AssignmentFailures_RespectEvalAndSourceBoundaries(
        string assignment, string expectedError, bool recoverable)
    {
        var content = assignment + "; printf inside";
        var tree = EndToEndHarness.BuildTree([("/assignment", content)]);
        foreach (var (invocation, path) in new[] { ($"eval '{content}'", ""), ("source /assignment", "/assignment: ") })
        {
            var result = await EndToEndHarness.RunScriptAsync(
                invocation + "; printf 'after:%s' \"$?\"", tree, ReadOnlyMemory<byte>.Empty);

            Assert.Equal(recoverable ? "after:1" : string.Empty, result.StdOut);
            Assert.Equal(path + expectedError, result.StdErr);
            Assert.Equal(recoverable ? 0 : 1, result.ExitCode);
        }
    }

    [Theory]
    [BothExecutionModes("a[\\\n-3\n]=no", "<after:1>", "line 3: a[-3\n]: bad array subscript\n", null)]
    [BothExecutionModes("2>log declare 'a[-3]=first\nlast'", "<after:1>", "", "line 1: a[-3]: bad array subscript\n")]
    [BothExecutionModes("2>log declare +a -a arr", "<after:1>", "", "line 1: declare: arr: cannot destroy array variables in this way\n")]
    [BothExecutionModes("a[$(printf forbidden >&2)]='value' true", "<after:0>",
        "line 1: `a[$(printf forbidden 1>&2)]': not a valid identifier\n", null)]
    public async Task RejectedArrayTargetsRetainTheirSourceLineAndSpelling(
        bool prepared, string body, string output, string error, string? redirectedError)
    {
        var script = body + "\nprintf '<after:%s>' \"$?\"\n";
        await using var host = new TestHost();
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        if (redirectedError is not null)
            Assert.Equal(ShellValue.FromText(redirectedError).Bytes.ToArray(), host.ReadFileBytes("/log"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("values=(\n new\n) other=(\n more\n)", "line 5: values: readonly variable\n")]
    [BothExecutionModes("first=\"one\ntwo\" \\\nvalues=(\n new\n)", "line 4: values: readonly variable\n")]
    [BothExecutionModes("2>\"first\nsecond\" values=(\n new\n)", "line 4: values: readonly variable\n")]
    [BothExecutionModes("values=(\n new\n) |& cat", "line 5: values: readonly variable\n")]
    [BothExecutionModes("declare -n ref=values\ndeclare -a ref=(\n new\n)", "line 4: ref: readonly variable\n")]
    public async Task AssignmentDiagnosticUsesTheFirstCommandElement(bool prepared, string body, string diagnostic)
    {
        var script = "printf 'before\\n'\nvalues=(old); readonly values\n" + body
            + "\nprintf '<%s>:<%s>\\n' \"$?\" \"${values[0]}\"\n";
        await using var host = new TestHost();
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("before\n<1>:<old>\n", host.StandardOutput.TextContent);
        Assert.Equal(diagnostic, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("arr[\n0]=value", "<0:value>", "")]
    [BothExecutionModes("declare arr[ 0 ]=value", "<1:>", "line 1: declare: `arr[': not a valid identifier\nline 1: declare: `0': not a valid identifier\nline 1: declare: `]=value': not a valid identifier\n")]
    [BothExecutionModes("declare -a arr[\n0]=value", "<127:>", "line 1: declare: `arr[': not a valid identifier\nline 2: 0]=value: command not found\n")]
    [BothExecutionModes("typeset arr[\nprintf '<next>'; ]=value", "<next><127:>", "line 1: typeset: `arr[': not a valid identifier\nline 2: ]=value: command not found\n")]
    [BothExecutionModes("declare arr[\\\n0]=value", "<0:value>", "")]
    [BothExecutionModes("declare arr[\"\n0\"]=value", "<0:value>", "")]
    [BothExecutionModes("declare arr[$(cat <<EOF\n0\nEOF\n)]=value", "<0:value>", "")]
    [BothExecutionModes("declare -a arr=([\n0]=value)", "<0:value>", "")]
    public Task DeclarationSelectorsRespectTheLexicalWord(bool prepared, string body, string output, string error) =>
        AssertDeclarationAsync(prepared, body + "\nprintf '<%s:%s>' \"$?\" \"${arr[0]}\"\n", output, error);

    [Theory]
    [BothExecutionModes("declare arr[]; printf '<%s>' \"$?\"; declare -p arr 2>/dev/null || :",
        "<1>", "line 1: declare: `arr[]': not a valid identifier\n")]
    [BothExecutionModes("declare -a arr=(seed); command declare arr[\"\"]; printf '<%s:%s>' \"$?\" \"${arr[0]}\"",
        "<1:seed>", "line 1: declare: `arr[]': not a valid identifier\n")]
    [BothExecutionModes("f() { local arr[$empty]; printf '<%s>' \"$?\"; }; f",
        "<1>", "line 1: local: `arr[]': not a valid identifier\n")]
    [BothExecutionModes("declare -A arr; declare arr[\"]\"\n]=item; printf '<%s>' \"${arr[\"]\"]}\"",
        "<>", "line 1: declare: `arr[]': not a valid identifier\nline 2: ]=item: command not found\n")]
    [BothExecutionModes("declare -a arr=(seed); declare arr[]=new; printf '<%s:%s>' \"$?\" \"${arr[0]}\"",
        "<1:seed>", "line 1: arr[]: bad array subscript\n")]
    public Task DeclarationWithEmptySelectorUsesTheReachedOperandKind(bool prepared, string body, string output, string error) =>
        AssertDeclarationAsync(prepared, body + "\n", output, error);

    [Theory]
    [BothExecutionModes("i=0; declare 'arr[i++]'; printf '<%s:%s>\\n' \"$?\" \"$i\"; declare -p arr",
        "<0:0>\ndeclare -a arr\n", "")]
    [BothExecutionModes("readonly arr=seed; typeset arr[3]; declare -p arr",
        "declare -ar arr=([0]=\"seed\")\n", "")]
    [BothExecutionModes("declare -A arr=([key]=seed); builtin declare arr[0]; declare -p arr",
        "declare -A arr=([key]=\"seed\" )\n", "")]
    [BothExecutionModes("arr=seed; declare -n r=arr; command declare -r r[4]; declare -p r arr",
        "declare -n r=\"arr\"\ndeclare -ar arr=([0]=\"seed\")\n", "")]
    [BothExecutionModes("declare -n r=arr; declare r[0] arr[1]; declare -p r arr",
        "declare -a r\ndeclare -a arr\n", "")]
    [BothExecutionModes("declare -n r=arr; declare +n r[0]; declare -p r; declare -p arr 2>/dev/null || :",
        "declare -- r=\"arr\"\n", "")]
    [BothExecutionModes("arr=seed; f() { local arr=inner; declare -g arr[0]; declare -p arr; }; f; declare -p arr",
        "declare -- arr=\"inner\"\ndeclare -a arr=([0]=\"seed\")\n", "")]
    [BothExecutionModes("arr=seed; declare -n r='arr[0]'; declare -g r[1]; printf '<%s>\\n' \"$?\"; declare -p r arr",
        "<1>\ndeclare -n r=\"arr[0]\"\ndeclare -- arr=\"seed\"\n",
        "line 1: declare: `arr[0][1]': not a valid identifier\n")]
    [BothExecutionModes("declare -n r=s s=r; declare r[0]; declare -p r s",
        "declare -a r\ndeclare -n s=\"r\"\n", "line 1: warning: r: circular name reference\n")]
    [BothExecutionModes("arr=seed; declare -an arr[0]; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -- arr=\"seed\"\n", "line 1: declare: arr[0]: reference variable cannot be an array\n")]
    public Task NameOnlyDeclarationSelectorsPublishTheSelectedArray(bool prepared, string body, string output, string error) =>
        AssertDeclarationAsync(prepared, body + "\n", output, error);

    [Theory]
    [BothExecutionModes("declare +a arr[2]; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -a arr\n", "line 1: declare: arr: cannot destroy array variables in this way\n")]
    [BothExecutionModes("readonly arr=seed; typeset +a arr[2]; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<0>\ndeclare -r arr=\"\"\n", "")]
    [BothExecutionModes("arr=seed; i=4; declare +a 'arr[i++]'; printf '<%s:%s>\\n' \"$?\" \"$i\"; declare -p arr",
        "<0:4>\ndeclare -- arr=\"\"\n", "")]
    [BothExecutionModes("arr=seed; i=4; declare +a \"arr[$((i++))]\"; printf '<%s:%s>\\n' \"$?\" \"$i\"; declare -p arr",
        "<0:5>\ndeclare -- arr=\"\"\n", "")]
    [BothExecutionModes("i=3; declare +a 'arr[i++]=value'; printf '<%s:%s>\\n' \"$?\" \"$i\"; declare -p arr",
        "<1:3>\ndeclare -a arr=()\n", "line 1: declare: arr: cannot destroy array variables in this way\n")]
    [BothExecutionModes("declare -i arr=7; declare +a 'arr[2]=5'; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<0>\ndeclare -ai arr=([0]=\"\" [2]=\"5\")\n", "")]
    [BothExecutionModes("target=([3]=seed); declare -n arr=target; declare +a arr[2]; printf '<%s>\\n' \"$?\"; declare -p arr target",
        "<1>\ndeclare -n arr=\"target\"\ndeclare -a target=([3]=\"seed\")\n", "line 1: declare: arr: cannot destroy array variables in this way\n")]
    [BothExecutionModes("declare -n arr=target; declare +a arr[2]; printf '<%s>\\n' \"$?\"; declare -p arr target",
        "<1>\ndeclare -n arr=\"target\"\ndeclare -a target\n", "line 1: declare: target: cannot destroy array variables in this way\n")]
    [BothExecutionModes("target=([3]=seed); declare -n arr='target[3]'; declare +a arr[2]; printf '<%s>\\n' \"$?\"; declare -p arr target",
        "<1>\ndeclare -n arr=\"target[3]\"\ndeclare -a target=([3]=\"seed\")\n", "line 1: declare: `target[3][2]': not a valid identifier\n")]
    [BothExecutionModes("arr=seed; f(){ local arr=near; declare -g +a 'arr[2]=new'; printf '<%s>\\n' \"$?\"; declare -p arr; }; f; declare -p arr",
        "<0>\ndeclare -a arr=([0]=\"near\" [2]=\"new\")\ndeclare -- arr=\"\"\n", "")]
    [BothExecutionModes("arr=outer; f(){ local arr=old; local +a arr[2]; printf '<%s>\\n' \"$?\"; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -a arr=()\ndeclare -- arr=\"outer\"\n", "line 1: local: arr: cannot destroy array variables in this way\n")]
    [BothExecutionModes("arr=seed; declare +A arr[2]; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<0>\ndeclare -a arr=([0]=\"seed\")\n", "")]
    public Task ClearingIndexedAttributeUsesTheSelectedBindingBeforeTheSelector(bool prepared, string body, string output, string error) =>
        AssertDeclarationAsync(prepared, body + "\n", output, error);

    [Theory]
    [BothExecutionModes(":", "+a", "item[i++]", "declare -a item=()")]
    [BothExecutionModes("item=(old)", "+a -A", "item[i++]", "declare -a item=([0]=\"old\")")]
    [BothExecutionModes("declare -A item=([fixed]=old)", "+A", "item[$(printf reached >&2; printf fixed)]",
        "declare -A item=([fixed]=\"old\" )")]
    public Task ArrayAttributeRemovalRejectsTheReachedKindBeforeSelection(
        bool prepared, string setup, string flags, string reference, string expectedDeclaration) =>
        AssertDeclarationAsync(prepared, $"""
            i=0; {setup}; declare -n link='{reference}'
            declare {flags} link=new
            printf '<%s:%s>\n' "$?" "$i"; declare -p item
            """ + "\n", $"<1:0>\n{expectedDeclaration}\n", "line 2: declare: item: cannot destroy array variables in this way\n");

    [Theory]
    [BothExecutionModes("+a", true, "declare -- item=\"\"", "new")]
    [BothExecutionModes("+A", true, "declare -a item=([0]=\"old\")", "oldnew")]
    [BothExecutionModes("+A", false, "declare -a item=([0]=\"old\")", "oldnew")]
    public Task ArrayAttributeRemovalExposesThePreparedBindingToASelector(
        bool prepared, string flag, bool useNameref, string beforeAppend, string appended)
    {
        const string reference = "item[$(declare -p item >during; printf 0)]";
        var target = useNameref ? "link" : $"'{reference}'";
        var script = $"""
            item=old; declare -n link='{reference}'
            declare {flag} {target}+=new
            printf '<%s>\n' "$?"; IFS= read -r earlier <during; printf '%s\n' "$earlier"; declare -p item
            """;
        return AssertDeclarationAsync(prepared, script + "\n", $"<0>\n{beforeAppend}\ndeclare -a item=([0]=\"{appended}\")\n", "");
    }

    [Theory]
    [BothExecutionModes("+a", 1, "line 2: declare: item: cannot destroy array variables in this way\n")]
    [BothExecutionModes("+A", 0, "")]
    public Task NameOnlyArrayAttributeRemovalPreparesAnUninitializedBinding(bool prepared, string flag, int status, string error) =>
        AssertDeclarationAsync(prepared, $"""
            i=0; declare -n link='item[i++]'
            declare {flag} link
            printf '<%s:%s>\n' "$?" "$i"; declare -p item
            """ + "\n", $"<{status}:0>\ndeclare -a item\n", error);

    [Theory]
    [BothExecutionModes(":", "declare -a +a item", "<1:0>\ndeclare -a item\n",
        "line 2: declare: item: cannot destroy array variables in this way\n")]
    [BothExecutionModes(":", "declare +A -A item", "<1:0>\ndeclare -A item\n",
        "line 2: declare: item: cannot destroy array variables in this way\n")]
    [BothExecutionModes(":", "declare +a -a item=new", "<1:0>\ndeclare -a item=()\n",
        "line 2: declare: item: cannot destroy array variables in this way\n")]
    [BothExecutionModes("readonly item=old", "declare +a -a item", "<0:0>\ndeclare -r item=\"\"\n", "")]
    [BothExecutionModes("item=old", "declare -a +a item+=new", "<0:0>\ndeclare -a item=([0]=\"new\")\n", "")]
    [BothExecutionModes("item=old", "declare -a +a item='(new)'", "<0:0>\ndeclare -- item=\"\"\n", "")]
    [BothExecutionModes("item=old", "declare -a +a item=(new)", "<1:0>\ndeclare -a item=([0]=\"new\")\n",
        "line 2: declare: item: cannot destroy array variables in this way\n")]
    [BothExecutionModes("declare -A item=([fixed]=old)", "declare -a +a 'item[i++]=new'",
        "<1:0>\ndeclare -A item=([fixed]=\"old\" )\n", "line 2: declare: item: cannot convert associative to indexed array\n")]
    [BothExecutionModes("declare -A item=([fixed]=old); declare -n link=item", "declare +a -a link",
        "<1:0>\ndeclare -A item=([fixed]=\"old\" )\n", "line 2: declare: link: cannot convert associative to indexed array\n")]
    [BothExecutionModes("declare -n link='item[i++]'", "declare -a +a link=new", "<1:0>\ndeclare -a item=()\n",
        "line 2: declare: item: cannot destroy array variables in this way\n")]
    [BothExecutionModes("declare -n item", "declare +A -A item=next", "<1:0>\ndeclare -A item=()\n",
        "line 2: declare: item: cannot destroy array variables in this way\n")]
    [BothExecutionModes("item=(old)", "item=temporary command declare -a +a item+=new",
        "<0:0>\ndeclare -a item=([0]=\"oldnew\")\n", "")]
    public Task MixedArrayAttributesPrepareTheBindingBeforeRemovingTheRequestedKind(
        bool prepared, string setup, string command, string output, string error) =>
        AssertDeclarationAsync(prepared, "i=0; " + setup + "\n" + command
            + "\nprintf '<%s:%s>\\n' \"$?\" \"$i\"; declare -p item; :\n", output, error);

    [Theory]
    [BothExecutionModes]
    public Task MixedArrayAttributesValidateNamerefsAndContinueAcrossOperands(bool prepared) =>
        AssertDeclarationAsync(prepared, """
            item=(old)
            declare -a +a -n item next
            printf '<%s>\n' "$?"
            declare -p item next
            """ + "\n", "<1>\ndeclare -a item=([0]=\"old\")\ndeclare -a next\n",
            "line 2: declare: item: reference variable cannot be an array\n"
            + "line 2: declare: next: cannot destroy array variables in this way\n");

    [Theory]
    [BothExecutionModes]
    public Task MixedArrayAttributesKeepLocalAndGlobalDeclarationOwners(bool prepared) =>
        AssertDeclarationAsync(prepared, """
            declare item
            probe() {
                local item=inner
                declare -g -A +A item=new
                printf '<%s>\n' "$?"; declare -p item
                local +a -a item
                printf '<%s>\n' "$?"; declare -p item
            }
            probe; declare -p item
            """ + "\n", "<0>\ndeclare -a item=([0]=\"new\")\n<1>\ndeclare -a item=([0]=\"new\")\ndeclare -- item\n",
            "line 6: local: item: cannot destroy array variables in this way\n");

    [Theory]
    [BothExecutionModes]
    public Task GlobalAttributeRemovalPreparesItsOwnerBeforeAnActiveElementWrite(bool prepared) =>
        AssertDeclarationAsync(prepared, """
            i=1; item=outer; declare -n link='item[i++]'
            f() { local -a item=([1]=inner); declare -g +a link+=new; printf '<%s:%s>\n' "$?" "$i"; declare -p item; }; f
            declare -p item
            """ + "\n", "<0:2>\ndeclare -a item=([1]=\"innernew\")\ndeclare -- item=\"\"\n", "");

    [Theory]
    [BothExecutionModes(":", "link=new", "declare -n link=\"item[i++]\"\n")]
    [BothExecutionModes("export item", "+A link+=new", "declare -ax item=([0]=\"new\")\ndeclare -n link=\"item[i++]\"\n")]
    [BothExecutionModes("declare -A item=([0]=old)", "+A link=new", "declare -a item=([0]=\"new\")\ndeclare -n link=\"item[i++]\"\n")]
    public Task ATemporaryElementBindingCanWriteToAnExistingSavedSlotOnly(bool prepared, string setup, string operand, string bindings) =>
        AssertDeclarationAsync(prepared, $"""
            i=0; {setup}; declare -n link='item[i++]'
            item=scoped declare {operand}
            printf '<%s:%s>\n' "$?" "$i"; declare -p item link 2>/dev/null; :
            """ + "\n", "<0:1>\n" + bindings, "");

    [Theory]
    [BothExecutionModes]
    public Task ClearingIndexedAttributeKeepsTheScalarWhenAWriteBecomesReadonly(bool prepared) =>
        AssertDeclarationAsync(prepared, """
            i=0; item=old
            declare +a -r 'item[i++]+=new'
            printf '<%s:%s>\n' "$?" "$i"; declare -p item
            """ + "\n", "<0:1>\ndeclare -r item=\"\"\n", "line 2: item: readonly variable\n");

    [Theory]
    [BothExecutionModes("declare +n 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -a arr=()\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("declare -n middle; declare -nr arr=middle; declare +n -i 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr middle",
        "<1>\ndeclare -ai arr=()\ndeclare -n middle\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("dest=seed; declare -n arr=dest; declare +n 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr dest",
        "<1>\ndeclare -n arr=\"dest\"\ndeclare -a dest=([0]=\"seed\")\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("declare -nx arr=dest; declare +n -Ai 'arr[]+=new'; printf '<%s>\\n' \"$?\"; declare -p arr dest",
        "<1>\ndeclare -x arr=\"dest\"\ndeclare -Ai dest=()\n", "line 1: dest[]: bad array subscript\n")]
    [BothExecutionModes("declare -n middle=dest arr=middle; declare +n 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr middle dest",
        "<1>\ndeclare -n arr=\"middle\"\ndeclare -- middle=\"dest\"\ndeclare -a dest=()\n", "line 1: dest[]: bad array subscript\n")]
    [BothExecutionModes("dest=([2]=seed); declare -n arr='dest[2]'; declare +n 'arr[]+=a b'; printf '<%s>\\n' \"$?\"; declare -p arr dest",
        "<1>\ndeclare -n arr=\"dest[2]\"\ndeclare -a dest=([2]=\"seed\")\n",
        "line 1: declare: `dest[2][]+=a b': not a valid identifier\n")]
    [BothExecutionModes("dest=seed; declare -n arr=dest; f(){ local arr=near dest=inner; declare -g +n 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr dest; }; f; declare -p arr dest",
        "<1>\ndeclare -- arr=\"near\"\ndeclare -- dest=\"inner\"\ndeclare -n arr=\"dest\"\ndeclare -a dest=([0]=\"seed\")\n",
        "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("dest=seed; declare -nr arr=dest; declare +n 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr dest",
        "<1>\ndeclare -nr arr=\"dest\"\ndeclare -- dest=\"seed\"\n", "line 1: declare: arr: readonly variable\n")]
    [BothExecutionModes("declare -A dest=([key]=seed); declare -n arr=dest; declare +n -a 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr dest",
        "<1>\ndeclare -n arr=\"dest\"\ndeclare -A dest=([key]=\"seed\" )\n",
        "line 1: declare: arr: cannot convert associative to indexed array\n")]
    [BothExecutionModes("dest=seed; declare -n arr=dest; declare +A +n 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr dest",
        "<1>\ndeclare -n arr=\"dest\"\ndeclare -a dest=([0]=\"seed\")\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("dest=seed; declare -n arr=dest; dest=near declare +n 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr dest",
        "<1>\ndeclare -n arr=\"dest\"\ndeclare -- dest=\"seed\"\n", "line 1: arr[]: bad array subscript\n")]
    public Task EmptyElementAssignmentsWithNamerefClearPrepareTheReachedBinding(bool prepared, string body, string output, string error) =>
        AssertDeclarationAsync(prepared, body + "\n", output, error);

    [Theory]
    [BothExecutionModes("dest=seed; declare -rn arr=dest; i=3; declare 'arr[i++]=new'; printf '<%s:%s>\\n' \"$?\" \"$i\"; declare -p arr dest",
        "<1:3>\ndeclare -r arr\ndeclare -- dest=\"seed\"\n",
        "line 1: warning: arr: removing nameref attribute\nline 1: declare: arr: readonly variable\n")]
    [BothExecutionModes("dest=seed; declare -rn arr=dest; i=3; declare \"arr[$((i++))]=new\"; printf '<%s:%s>\\n' \"$?\" \"$i\"; declare -p arr dest",
        "<1:4>\ndeclare -r arr\ndeclare -- dest=\"seed\"\n",
        "line 1: warning: arr: removing nameref attribute\nline 1: declare: arr: readonly variable\n")]
    [BothExecutionModes("dest=seed; declare -rn arr=dest; declare -A 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr dest",
        "<1>\ndeclare -r arr\ndeclare -- dest=\"seed\"\n",
        "line 1: warning: arr: removing nameref attribute\nline 1: declare: arr: readonly variable\n")]
    public Task ReadonlyElementAssignmentDropsTheNamerefBeforeReportingFailure(bool prepared, string body, string output, string error) =>
        AssertDeclarationAsync(prepared, body + "\n", output, error);

    [Theory]
    [BothExecutionModes("arr=outer; f(){ local -r arr=old; local 'arr[]=new'; printf '<%s>\\n' \"$?\"; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -ar arr=()\ndeclare -- arr=\"outer\"\n", "line 1: local: arr: readonly variable\n")]
    [BothExecutionModes("arr=outer; f(){ local -r arr; local -A 'arr[key]=new'; printf '<%s>\\n' \"$?\"; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -Ar arr\ndeclare -- arr=\"outer\"\n", "line 1: local: arr: readonly variable\n")]
    [BothExecutionModes("arr=outer; f(){ local -r arr=''; local +a 'arr[2]=new'; printf '<%s>\\n' \"$?\"; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -ar arr=()\ndeclare -- arr=\"outer\"\n", "line 1: local: arr: readonly variable\n")]
    [BothExecutionModes("arr=outer; f(){ local -rxiu arr=11; local 'arr[2]=new'; printf '<%s>\\n' \"$?\"; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -airxu arr=()\ndeclare -- arr=\"outer\"\n", "line 1: local: arr: readonly variable\n")]
    [BothExecutionModes("arr=outer; f(){ local -r arr=old i=4; prefix=temp local 'arr[i++]=new'; printf '<%s:%s>\\n' \"$?\" \"$i\"; declare -p arr; }; f; declare -p arr",
        "<1:4>\ndeclare -ar arr=()\ndeclare -- arr=\"outer\"\n", "line 1: local: arr: readonly variable\n")]
    [BothExecutionModes("arr=outer; f(){ local -r arr=old; i=4; local \"arr[$((i++))]=$((i++))\"; printf '<%s:%s>\\n' \"$?\" \"$i\"; declare -p arr; }; f; declare -p arr",
        "<1:6>\ndeclare -ar arr=()\ndeclare -- arr=\"outer\"\n", "line 1: local: arr: readonly variable\n")]
    [BothExecutionModes("arr=outer; f(){ local -ar arr=([2]=old); local -A 'arr[key]=new'; printf '<%s>\\n' \"$?\"; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -ar arr=([2]=\"old\")\ndeclare -- arr=\"outer\"\n", "line 1: local: arr: readonly variable\n")]
    public Task ReadonlyLocalsPublishTheirArrayTypeBeforeRejectingAnElement(bool prepared, string body, string output, string error) =>
        AssertDeclarationAsync(prepared, body + "\n", output, error);

    [Theory]
    [BothExecutionModes("arr=global; g(){ local arr; printf '<%s>\\n' \"$?\"; declare -p arr; }; f(){ local -r arr=outer; g; declare -p arr; }; f; declare -p arr",
        "<0>\ndeclare -- arr\ndeclare -r arr=\"outer\"\ndeclare -- arr=\"global\"\n", "")]
    [BothExecutionModes("arr=global; g(){ local 'arr[2]=new'; printf '<%s>\\n' \"$?\"; declare -p arr; }; f(){ local -r arr=outer; mid; declare -p arr; }; mid(){ g; }; f; declare -p arr",
        "<0>\ndeclare -a arr=([2]=\"new\")\ndeclare -r arr=\"outer\"\ndeclare -- arr=\"global\"\n", "")]
    [BothExecutionModes("arr=global; g(){ local arr=(inner); printf '<%s>\\n' \"$?\"; declare -p arr; }; f(){ local -r arr=outer; g; declare -p arr; }; f; declare -p arr",
        "<0>\ndeclare -a arr=([0]=\"inner\")\ndeclare -r arr=\"outer\"\ndeclare -- arr=\"global\"\n", "")]
    [BothExecutionModes("readonly arr=global; f(){ local 'arr[2]=new'; printf '<%s>\\n' \"$?\"; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -r arr=\"global\"\ndeclare -r arr=\"global\"\n", "line 1: local: arr: readonly variable\n")]
    [BothExecutionModes("arr=global; g(){ local -I arr; printf '<%s>\\n' \"$?\"; declare -p arr; }; f(){ local -r arr=outer; g; declare -p arr; }; f; declare -p arr",
        "<0>\ndeclare -r arr=\"outer\"\ndeclare -r arr=\"outer\"\ndeclare -- arr=\"global\"\n", "")]
    [BothExecutionModes("arr=global; g(){ local -Iu 'arr[2]=new'; printf '<%s>\\n' \"$?\"; declare -p arr; }; f(){ local -r arr=outer; g; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -ar arr=()\ndeclare -r arr=\"outer\"\ndeclare -- arr=\"global\"\n", "line 1: local: arr: readonly variable\n")]
    [BothExecutionModes("arr=global; g(){ local -I +r arr; printf '<%s>\\n' \"$?\"; declare -p arr; }; f(){ local -r arr=outer; g; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -r arr=\"outer\"\ndeclare -r arr=\"outer\"\ndeclare -- arr=\"global\"\n", "line 1: local: arr: readonly variable\n")]
    [BothExecutionModes("arr=global; g(){ local -I arr=(inner); printf '<inside>'; }; f(){ local -r arr=outer; g; printf '<parent>'; }; f\ndeclare -p arr",
        "declare -- arr=\"global\"\n", "line 1: arr: readonly variable\n")]
    [BothExecutionModes("arr=global; g(){ prefix=temp eval \"local 'arr[2]=new'\"; printf '<%s>\\n' \"$?\"; declare -p arr; }; f(){ local -r arr=outer; g; declare -p arr; }; f; declare -p arr",
        "<0>\ndeclare -a arr=([2]=\"new\")\ndeclare -r arr=\"outer\"\ndeclare -- arr=\"global\"\n", "")]
    public Task NestedLocalDeclarationsSelectTheirOwnReadonlyState(bool prepared, string body, string output, string error) =>
        AssertDeclarationAsync(prepared, body + "\n", output, error);

    [Theory]
    [BothExecutionModes("arr=old; declare -n arr[2]=target; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -- arr=\"old\"\n", "line 1: declare: arr[2]: reference variable cannot be an array\n")]
    [BothExecutionModes("i=0; typeset -n 'arr[i++]=target'; printf '<%s:%s>' \"$?\" \"$i\"",
        "<1:0>", "line 1: typeset: arr[i++]: reference variable cannot be an array\n")]
    [BothExecutionModes("i=0; declare -an arr[$((i++))]=target; printf '<%s:%s>' \"$?\" \"$i\"",
        "<1:1>", "line 1: declare: arr[0]: reference variable cannot be an array\n")]
    [BothExecutionModes("f() { local arr=old; local -n arr[0]+=target; printf '<%s>\\n' \"$?\"; declare -p arr; }; f",
        "<1>\ndeclare -- arr=\"old\"\n", "line 1: local: arr[0]: reference variable cannot be an array\n")]
    public Task NamerefElementInitializersRejectTheSelectedName(bool prepared, string body, string output, string error) =>
        AssertDeclarationAsync(prepared, body + "\n", output, error);

    [Theory]
    [BothExecutionModes("declare -n arr[]=target; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -a arr=()\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("arr=old; declare -n 'arr[]=two words'; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -- arr=\"old\"\n", "line 1: declare: `two words': invalid variable name for name reference\n")]
    [BothExecutionModes("declare arr; declare -n arr[]=target; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -a arr\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("declare -i arr=3; declare -nx arr[]=target; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -ax arr=([0]=\"3\")\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("dest=old; declare -n arr=dest; declare -nA arr[]=target; printf '<%s>\\n' \"$?\"; declare -p arr dest",
        "<1>\ndeclare -A arr=([0]=\"dest\" )\ndeclare -- dest=\"old\"\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("arr=(old); declare -nA arr[]=target; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -a arr=([0]=\"old\")\n", "line 1: declare: arr: reference variable cannot be an array\n")]
    [BothExecutionModes("arr=outer; f() { local arr=old; local -nr arr[]=target; printf '<%s>\\n' \"$?\"; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -a arr=()\ndeclare -- arr=\"outer\"\n", "line 1: local: arr: reference variable cannot be an array\n")]
    [BothExecutionModes("arr=outer; f() { local arr=inner; declare -gn arr[]=target; printf '<%s>\\n' \"$?\"; declare -p arr; }; f; declare -p arr",
        "<1>\ndeclare -- arr=\"inner\"\ndeclare -a arr=([0]=\"outer\")\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("arr=old; arr=prefix declare -n arr[]=target; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -- arr=\"old\"\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("declare -Ai arr[]=target; printf '<%s>\\n' \"$?\"; declare -p arr",
        "<1>\ndeclare -Ai arr=()\n", "line 1: arr[]: bad array subscript\n")]
    [BothExecutionModes("dest=old; declare -n arr=dest; declare arr[]=target; printf '<%s>\\n' \"$?\"; declare -p arr dest",
        "<1>\ndeclare -a arr=()\ndeclare -- dest=\"old\"\n", "line 1: warning: arr: removing nameref attribute\nline 1: arr[]: bad array subscript\n")]
    public Task EmptyDeclarationAssignmentsPublishBeforeRejectingTheSelector(bool prepared, string body, string output, string error) =>
        AssertDeclarationAsync(prepared, body + "\n", output, error);

    private static async Task AssertDeclarationAsync(bool prepared, string script, string output, string error)
    {
        await using var host = new TestHost();
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task Evaluation_AssociativeSubscript_JoinsAggregateExpansionFields()
    {
        var script = @"set -- a b; declare -A map; map[""$@""]=value; printf '<%s>:<%s>\n' ""${map[a b]-missing}"" ""${map[a]-missing}""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("<value>:<missing>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_AssociativeSubscript_PreservesEscapedDollarInDoubleQuotes()
    {
        var script = @"x=wrong; declare -A map; map[""\$x""]=value; printf '<%s>:<%s>:<%s>\n' ""${!map[@]}"" ""${map[\$x]-missing}"" ""\$x""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("<$x>:<value>:<$x>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_ElementAssignment_IgnoresBracketsInsideParameterExpansion()
    {
        var script = @"unset missing; declare -A map; map[${missing:-[}]=value; key='['; printf '<%s>\n' ""${map[$key]-missing}""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("<value>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("arr[1/0]=bad")]
    [InlineData("arr=([1/0]=bad)")]
    public async Task Evaluation_IndexedAssignment_RejectsInvalidArithmeticSubscript(string assignment)
    {
        var script = $@"arr=(keep); {assignment}; status=$?; printf '%s:<%s>:%s\n' ""$status"" ""${{arr[0]}}"" ""${{#arr[@]}}""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal("line 1: 1/0: division by 0 (error token is \"0\")\n", result.StdErr);
        Assert.Equal(1, result.ExitCode);
    }

    [Theory]
    [BothExecutionModes("arr[1/0]=bad", "[1:1]declare -a arr=([7]=\"old\")\n", 4)]
    [BothExecutionModes("arr=([1/0]=bad [2]=later)", "[1:1]declare -a arr=()\n", 4)]
    [BothExecutionModes("arr=([1]=early [1/0]=bad [2]=later)", "[1:1]declare -a arr=([1]=\"early\")\n", 4)]
    [BothExecutionModes("arr+=([8]=early [1/0]=bad [9]=later)", "[1:1]declare -a arr=([7]=\"old\" [8]=\"early\")\n", 4)]
    [BothExecutionModes("f", "[1:7 0]declare -a arr=([7]=\"old\")\n", 2)]
    public async Task InvalidNumericIndexPublishesStatusInTheReachedScopeAndKeepsCompletedWrites(
        bool prepared, string assignment, string expectedOutput, int line)
    {
        var script = "declare -a arr=([7]=old)\nf() { local -a PIPESTATUS=(4 5); arr[1/0]=bad; }\n(exit 7) | true\n" + assignment
            + "; printf skipped\nprintf '[%s:%s]' \"$?\" \"${PIPESTATUS[*]}\"; declare -p arr";
        await using var host = new TestHost();
        var exitCode = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, exitCode);
        Assert.Equal(expectedOutput, host.StandardOutput.TextContent);
        Assert.Equal($"line {line}: 1/0: division by 0 (error token is \"0\")\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task Evaluation_ArrayElementSubscripts_ExpandByExistingArrayKind()
    {
        var script = @"index=2; key='a b'; arr[2]=old; arr[index]=new; declare -A map; map[""$key""]=value; map[@]=literal; printf '<%s>:<%s>:<%s>:<%s>\n' ""${arr[index]}"" ""${map[$key]}"" ""${map[""a b""]}"" ""${map[""@""]}""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("<new>:<value>:<value>:<literal>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_IndexedArray_NegativeAssignmentUsesScalarElementZero()
    {
        var script = @"x=old; x[-1]=new; printf '%s:<%s>:<%s>\n' ""$?"" ""$x"" ""${x[0]}""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("0:<new>:<new>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_Assignment_EmptyExpandedIndexedSubscriptUsesZero()
    {
        var script = @"index=; arr[$index]=value; printf '%s:<%s>\n' ""$?"" ""${arr[0]}""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("0:<value>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_Assignment_ExistingAssociativeArrayAcceptsNumericKey()
    {
        var script = @"declare -A map; map[1]=one; printf '<%s>\n' ""${map[1]}""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("<one>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_PlainAssignment_PreservesDeclaredArrayKinds()
    {
        var script = @"arr[2]=two; arr=zero; declare -A map; map[key]=value; map=numeric; printf '<%s><%s><%s><%s>\n' ""${arr[0]}"" ""${arr[2]}"" ""${map[0]}"" ""${map[key]}""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("<zero><two><numeric><value>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    // Bash 5.2.37 output/status; diagnostics use the engine's subject/message format.
    [Theory]
    [InlineData("arr[1 + 2]=three; printf '<%s>\\n' \"${arr[3]}\"", "<three>\n", "", 0)]
    [InlineData("arr[\"1\"]=value; printf '<%s>\\n' \"${arr[1]}\"", "<value>\n", "", 0)]
    [InlineData("arr['1']=value; printf after", "", "line 1: '1': syntax error: operand expected (error token is \"'1'\")\n", 1)]
    [InlineData("arr[$'\\x31']=value; printf after", "", "line 1: '1': syntax error: operand expected (error token is \"'1'\")\n", 1)]
    [InlineData("arr=(one two); arr[~0]=value; printf '<%s>\\n' \"${arr[1]}\"", "<value>\n", "", 0)]
    [InlineData("printf '<%s>\\n' arr[1 + 2]=three", "<arr[1>\n<+>\n<2]=three>\n", "", 0)]
    [InlineData("key=literal; printf '<%s>\\n' map[\"$key\"]=value", "<map[literal]=value>\n", "", 0)]
    [InlineData("arr=(old); readonly arr; arr[1]=new; printf after", "", "line 1: arr: readonly variable\n", 1)]
    [InlineData("arr=(old); arr[-2]=new; printf after", "", "line 1: arr[-2]: bad array subscript\n", 1)]
    [InlineData("arr[]=new; printf after", "", "line 1: arr[]: bad array subscript\n", 1)]
    [InlineData("declare -A map; key=; map[$key]=new; printf after", "", "line 1: map[$key]: bad array subscript\n", 1)]
    [InlineData("HOME=/home/test; declare -A map; map[~]=value; printf '<%s>\\n' \"${!map[@]}\"", "</home/test>\n", "", 0)]
    [InlineData("i=0; arr[$(printf 2; printf selector >&2)]=$(printf value; printf rhs >&2); printf '<%s>\\n' \"${arr[2]}\"", "<value>\n", "rhsselector", 0)]
    [InlineData("arr=(old); readonly arr; arr[$(printf 1; printf selector >&2)]=$(printf value; printf rhs >&2); printf after", "", "rhsselectorline 1: arr: readonly variable\n", 1)]
    [InlineData("arr=(old); arr[-2]=$(printf value; printf rhs >&2); printf after", "", "rhsline 1: arr[-2]: bad array subscript\n", 1)]
    [InlineData("arr[2]=old; declare -n ref=arr; ref[2]=new; printf '<%s>:<%s>\\n' \"${arr[2]}\" \"${ref[2]}\"", "<new>:<new>\n", "", 0)]
    [InlineData("x=wrong; declare -A map; map['$x']=value; printf '<%s>\\n' \"${map[\\$x]}\"", "<value>\n", "", 0)]
    [InlineData("declare -A map; map[\"a=b]\"]=value; printf '<%s>\\n' \"${map['a=b]']}\"", "<value>\n", "", 0)]
    [InlineData("ar\\\nr[1 \\\n+ 1]\\\n=two; printf '<%s>\\n' \"${arr[2]}\"", "<two>\n", "", 0)]
    [InlineData("HOME=/home/test; declare -A map; map[\"~\"]=value; printf '<%s>\\n' \"${!map[@]}\"", "<~>\n", "", 0)]
    [InlineData("i=0; arr[i++]=$((i+=10)); printf '<%s>:<%s>:<%s>\\n' \"$i\" \"${arr[10]-missing}\" \"${arr[0]-missing}\"", "<11>:<10>:<missing>\n", "", 0)]
    [InlineData("i=0; declare -A map; map[$((i++))]=$((i+=10)); printf '<%s>:<%s>:<%s>\\n' \"$i\" \"${map[10]-missing}\" \"${map[0]-missing}\"", "<11>:<10>:<missing>\n", "", 0)]
    public async Task Evaluation_ArrayAssignmentTarget_PreservesContextAndEffects(
        string script,
        string expectedOutput,
        string expectedError,
        int expectedExitCode)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
        Assert.Equal(expectedExitCode, result.ExitCode);
    }
}
