using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tree;
namespace Lokad.Bash.Tests.EndToEnd;

public sealed class EvaluationFunctionTestsEndToEnd
{
    [Fact]
    public async Task ShoptLocalInheritanceCopiesValuesAndAttributesIntoTheNewLocal()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            declare -iu amount=9
            f() { local amount+=2; declare -p amount; }
            shopt -s localvar_inherit
            f
            shopt -u localvar_inherit
            f
            declare -p amount
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("declare -iu amount=\"11\"\ndeclare -- amount=\"2\"\ndeclare -iu amount=\"9\"\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("local -a slot", "declare -a slot\n")]
    [InlineData("local -A slot", "declare -A slot\n")]
    [InlineData("local slot=([120]=prior)", "declare -a slot=([120]=\"prior\")\n")]
    [InlineData("init='slot=([120]=prior)'; local -a \"$init\"", "declare -a slot=([120]=\"prior\")\n")]
    public async Task ShoptLocalInheritanceConvertsAnUnsetReferenceIntoAnOrdinaryArray(string declaration, string output)
    {
        var result = await EvaluationTestHelper.RunAsync("shopt -s localvar_inherit\n"
            + "f() { local -n slot; " + declaration + "; declare -p slot; }\nf");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("f() printf wrong")]
    [InlineData("function f x=wrong")]
    [InlineData("function f() >out")]
    [InlineData("f() g(){ :; }")]
    [InlineData("if false; then f() printf wrong; fi")]
    [InlineData("outer(){ function f x=wrong; }")]
    public async Task InvalidFunctionBodiesRejectTheUnitBeforeInvocation(string definition)
    {
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await host.RunAsync("printf before\n" + definition + "\nf; printf after", deadline.Token);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal("before", host.StandardOutput.TextContent);
        Assert.NotEmpty(host.StandardError.Content.ToArray());
        Assert.False(host.FileExists("/out"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("f() >out (printf wrong)", ">")]
    [InlineData("function f() 2>out ( | printf wrong)", "2")]
    [InlineData("function f x=1 (printf wrong)", "x=1")]
    [InlineData("f() g() >out (printf wrong)", "g")]
    public async Task InvalidFunctionBodyReportsItsOpeningToken(string definition, string token)
    {
        var script = "printf before >before\n" + definition + "\nprintf wrong";
        Assert.Throws<SyntaxException>(() => Parser.Parse(script));

        await using var host = new TestHost();
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(host.StandardOutput.Content.ToArray());
        Assert.Equal($"syntax error near unexpected token `{token}'\n`{definition}'\n", host.StandardError.TextContent);
        Assert.Equal("before", host.ReadFile("/before"));
        Assert.False(host.FileExists("/out"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task SourcedInvalidFunctionBodyReportsTheReachedLocation()
    {
        await using var host = new TestHost();
        const string definition = "f() <<END (printf wrong)";
        host.AddFile("/input", "printf before >before\n" + definition + "\nignored\nEND\n");
        var result = await host.RunAsync("source ./input\nprintf 'status:%s' \"$?\"", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("status:2", host.StandardOutput.TextContent);
        Assert.Equal($"./input: line 2: syntax error near unexpected token `<<'\n./input: line 2: `{definition}'\n",
            host.StandardError.TextContent);
        Assert.Equal("before", host.ReadFile("/before"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("{fd}>>out", "{fd}>", "f() {fd}>>out (printf wrong)")]
    [InlineData("{fd['key space']}>out", "space']}>", "f() {fd['key space']}>out (printf wrong)")]
    [InlineData("{fd}>\\\nout", "o", "out (printf wrong)")]
    public async Task RejectedFunctionDescriptorUsesItsPhysicalLookahead(string prefix, string token, string line)
    {
        var script = $"printf before >before\nf() {prefix} (printf wrong)\nprintf later";
        Assert.Throws<SyntaxException>(() => Parser.Parse(script));

        await using var host = new TestHost();
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(host.StandardOutput.Content.ToArray());
        Assert.Equal($"syntax error near `{token}'\n`{line}'\n", host.StandardError.TextContent);
        Assert.Equal("before", host.ReadFile("/before"));
        Assert.False(host.FileExists("/out"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task RejectedFunctionDescriptorAtContinuedEofHasNoTokenText()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(": >before\nf() {fd}>\\\n", CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(host.StandardOutput.Content.ToArray());
        Assert.Equal("syntax error\n", host.StandardError.TextContent);
        Assert.True(host.FileExists("/before"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("f() x=(  one\t \"two three\" )", "x=(one \"two three\")")]
    [InlineData("function f x[1 + 2]+=(one)tail", "x[1 + 2]+=(one)tail")]
    [InlineData("function f () x=($(printf value >out))", "x=($(printf value > out))")]
    [InlineData("f() x=''=(one)", "x=''=")]
    public async Task InvalidFunctionBodyReportsTheCompleteAdjacentArrayToken(string definition, string token)
    {
        var script = "printf before >before\n" + definition + "\nprintf wrong";
        Assert.Throws<SyntaxException>(() => Parser.Parse(script));

        await using var host = new TestHost();
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(host.StandardOutput.Content.ToArray());
        Assert.Equal($"syntax error near unexpected token `{token}'\n`{definition}'\n", host.StandardError.TextContent);
        Assert.Equal("before", host.ReadFile("/before"));
        Assert.False(host.FileExists("/out"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("a[1 + 2]", "a[1 + 2]")]
    [InlineData("a[1 + 2]=value", "a[1 + 2]=value")]
    [InlineData("a[1 + 2]=", "a[1 + 2]=")]
    [InlineData("a[1 + 2][3 + 4]", "a[1 + 2][3")]
    [InlineData("a[1 + $(printf 2 >out)]=value", "a[1 + $(printf 2 > out)]=value")]
    [InlineData("a[1\t+\t2]=value", "$'a[1\\t+\\t2]=value'")]
    public async Task RejectedIndexedFunctionBodyReportsTheCompleteWord(string word, string token)
    {
        var definition = $"f() {word} (printf wrong)";
        var script = $"printf before >before\n{definition}\nprintf later";
        Assert.Throws<SyntaxException>(() => Parser.Parse(script));

        await using var host = new TestHost();
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(host.StandardOutput.Content.ToArray());
        Assert.Equal($"syntax error near unexpected token `{token}'\n`{definition}'\n", host.StandardError.TextContent);
        Assert.Equal("before", host.ReadFile("/before"));
        Assert.False(host.FileExists("/out"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task SourcedRejectedIndexedBodyReportsThePhysicalSuffixLine()
    {
        await using var host = new TestHost();
        host.AddFile("/input", "f() a[1 + \\\n2]=value (printf wrong)\n");
        var result = await host.RunAsync("source ./input\nprintf 'status:%s' \"$?\"", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("status:2", host.StandardOutput.TextContent);
        Assert.Equal("./input: line 2: syntax error near unexpected token `a[1 + 2]=value'\n"
            + "./input: line 2: `2]=value (printf wrong)'\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task SourcedRejectedArrayBodyUsesThePhysicalCloserLine()
    {
        await using var host = new TestHost();
        host.AddFile("/input", "f() x=(one # ignored\n\\\ntwo)\n");
        var result = await host.RunAsync("source ./input\nprintf 'status:%s' \"$?\"", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("status:2", host.StandardOutput.TextContent);
        Assert.Equal("./input: line 3: syntax error near unexpected token `x=(one two)'\n./input: line 3: `two)'\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task MalformedArrayBodyUsesTheExistingArrayRecoveryBoundary()
    {
        const string definition = "f() x=(one (two))";
        var script = definition + "\nprintf 'later:%s' \"$?\"";
        Assert.Throws<SyntaxException>(() => Parser.Parse(script));

        await using var host = new TestHost();
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("later:1", host.StandardOutput.TextContent);
        Assert.Equal($"syntax error near unexpected token `('\n`{definition}'\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("function f (x=inner; printf '%s' \"$x\"); x=outer; f; printf ':%s' \"$x\"", "inner:outer")]
    [InlineData("function f (x=inner; printf '%s' \"$x\") >out; x=outer; [ -e out ] && printf unwanted; f; printf '%s:' \"$x\"; cat out", "outer:inner")]
    [InlineData("printf '<%s>' \"$(function f (printf yes); f)\"", "<yes>")]
    [InlineData("function f () ((x=3)); f; printf '%s' \"$x\"", "3")]
    [InlineData("function f ( ) { printf yes; }; f", "yes")]
    public async Task FunctionBodiesPreserveCompoundKindsAndInvocationEffects(string source, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(source);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("x=global; f() { x=inner eval \"unset x; export x=body\"; }; x=outer f; printf \"%s\" \"$x\"", "body")]
    [InlineData("x=global; f() { x=inner eval \"unset x; readonly x=after\"; }; x=outer f; printf \"%s\" \"$x\"", "after")]
    [InlineData("x=global; f() { local x=local; unset x; x=inner eval \"export x=body\"; }; x=outer f; printf \"%s\" \"$x\"", "body")]
    [InlineData("x=global; f() { local x=local; unset x; g() { export x=body; }; x=inner g; }; x=outer f; printf \"%s\" \"$x\"", "body")]
    [InlineData("x=global; f() { x=inner eval \"unset x; local x=after; export x\"; }; x=outer f; printf \"%s\" \"$x\"", "after")]
    [InlineData("x=global; f() { x=inner eval \"export x; guard=temp eval \\\"unset x\\\"; x=after\"; }; x=outer f; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; f() { x=inner eval \"guard=temp eval \\\"unset x; export x=body\\\"\"; }; x=outer f; printf \"%s\" \"$x\"", "body")]
    public async Task Evaluation_AttributePromotion_CanStartANewPrefixLifetime(string script, string expectedOutput)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    // Bash: direct attribute builtins own their prefixes; eval/source in a function forward eligible promotions.
    [Theory]
    [InlineData("x=global; f() { x=middle export x=body; }; x=outer f; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; f() { x=middle readonly x=body; }; x=outer f; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; f() { x=inner eval \"export x=body\"; }; x=outer f; printf \"%s\" \"$x\"", "body")]
    [InlineData("x=global; f() { x=inner eval \"readonly x=body\"; }; x=outer f; printf \"%s\" \"$x\"", "body")]
    [InlineData("x=global; f() { x=middle eval \"export x=body\"; }; f; printf \"%s\" \"$x\"", "body")]
    [InlineData("x=global; f() { x=inner eval \"export x=body; unset x\"; }; x=outer f; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; x=middle eval \"export x=body\"; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; f() { x=middle eval \"g() { export x=body; }; g\"; }; x=outer f; printf \"%s\" \"$x\"", "body")]
    [InlineData("declare -n ref=target; target=global; f() { ref=inner export ref=body; }; ref=outer f; printf \"%s\" \"$target\"", "body")]
    public async Task Evaluation_AttributePromotion_RespectsTheOwningPrefixScope(string script, string expectedOutput)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    // Bash: recreating an unset local does not revive its inherited function-prefix lifetime.
    [Theory]
    [InlineData("x=global; f() { local x=local; unset x; export x=after; }; x=temp f; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; f() { local x=local; export x; unset x; x=after; }; x=temp f; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; f() { local x=local; unset x; local x=after; export x; }; x=temp f; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; f() { x=inner eval \"local x=local; unset x; export x=after\"; }; x=temp f; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; f() { local x=local; guard=mid eval \"unset x; export x=after\"; }; x=temp f; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; f() { local x=local; declare -n ref=x; unset ref; export x=after; }; x=temp f; printf \"%s\" \"$x\"", "global")]
    [InlineData("x=global; f() { local x=local; export x=body; }; x=temp f; printf \"%s\" \"$x\"", "body")]
    [InlineData("x=global; f() { local x=local; x=mid unset x; export x=after; }; x=temp f; printf \"%s\" \"$x\"", "after")]
    [InlineData("x=global; f() { local x=local; g() { unset x; export x=after; }; g; }; x=temp f; printf \"%s\" \"$x\"", "after")]
    public async Task Evaluation_LocalPromotion_EndsWhenItsBindingIsUnset(string script, string expectedOutput)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("x=outer; f() { y=changed; return 7; }; x=temp f; status=$?; printf '%s:%s:%s' \"$x\" \"$y\" \"$status\"", "outer:changed:7")]
    [InlineData("x=outer; f() { guard=temp eval 'export x=body'; }; x=temp f; printf '%s' \"$x\"", "body")]
    [InlineData("x=outer; f() { (export x=body); }; x=temp f; printf '%s' \"$x\"", "outer")]
    [InlineData("x=outer; f() { value=$(export x=body); }; x=temp f; printf '%s' \"$x\"", "outer")]
    [InlineData("x=outer; f() { export x=body | :; }; x=temp f; printf '%s' \"$x\"", "outer")]
    [InlineData("set -- a b; f() { set -- inner; }; guard=temp f arg; printf '%s:%s' \"$#\" \"$1\"", "2:a")]
    [InlineData("arr=(old); guard=temp eval 'arr[0]=new'; printf '%s' \"${arr[0]}\"", "new")]
    [InlineData("arr=(old); arr=temp eval 'arr[0]=new'; printf '%s' \"${arr[0]}\"", "old")]
    public async Task Evaluation_CommandPrefixes_PreserveEffectsAndNestedIsolation(string script, string expectedOutput)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_NestedFunction_UsesDynamicLocalScope()
    {
        var script = @"value=global; inner() { printf 'inner=<%s>\n' ""$value""; value=changed; }; outer() { local value=outer; inner; printf 'outer=<%s>\n' ""$value""; }; outer; printf 'global=<%s>\n' ""$value""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("inner=<outer>\nouter=<changed>\nglobal=<global>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionAssignmentPrefixPreservesUnrelatedSideEffects()
    {
        var script = @"x=outer; f() { x=inner; y=set; }; x=temporary f; printf '<%s>:<%s>\n' ""$x"" ""${y-missing}""";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("<outer>:<set>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionCommandScopeAndNestedLoopPreserveFlowKinds()
    {
        var script = "value=outer; flow() { "
            + "for item in skipped; do continue; printf 'unreachable-continue\\n'; done; "
            + "for item in visible; do printf 'item=<%s>:value=<%s>\\n' \"$item\" \"$value\"; "
            + "break; printf 'unreachable-break\\n'; done; "
            + "for item in returned; do return 7; done; printf 'unreachable\\n'; }; "
            + "value=prefix flow; status=$?; "
            + "printf 'status=<%s>:after=<%s>\\n' \"$status\" \"$value\"";

        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("item=<visible>:value=<prefix>\nstatus=<7>:after=<outer>\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }


    [Fact]
    public async Task Evaluation_FunctionInvocation_AssignmentPrefixDoesNotAffectArgumentExpansion()
    {
        var script = @"x=outer; f() { echo arg:$1 env:$x; }; x=temp f $x; echo after:$x";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("arg:outer env:temp\nafter:outer\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_PreservesPreparationAndBodyEffects()
    {
        var script = @"unset prepared executed; f() { executed=$prepared; }; X=${prepared:=temporary} f; echo ${prepared-unset}/$executed";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("temporary/temporary\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_AssignmentPrefixPreservesDirectoryVariablesChangedByBody()
    {
        var script = @"f() { cd /target; }; x=temp f; pwd; echo $PWD";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("/target\n/target\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_ExplicitAttributesPromotePrefixedNames()
    {
        var script = @"x=outer; y=outer; f() { export x=body; readonly y=body; }; x=temp y=temp f; echo $x/$y";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("body/body\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_ExplicitAttributesPromoteResolvedNamerefTargets()
    {
        var script = @"declare -n export_ref=export_target; declare -n readonly_ref=readonly_target; export_target=outer; readonly_target=outer; f() { export export_ref=exported; readonly readonly_ref=locked; }; export_ref=temp readonly_ref=temp f; echo $export_target/$readonly_target";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("exported/locked\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_AttributesPreservePrefixedNamerefTargets()
    {
        var script = @"declare -n export_ref=export_target; declare -n readonly_ref=readonly_target; export_target=outer; readonly_target=outer; f() { export export_ref; readonly readonly_ref; }; export_ref=temp readonly_ref=temp f; echo $export_target/$readonly_target";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("temp/temp\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_NestedFunctionInvocation_ExplicitExportPromotesOuterPrefixedName()
    {
        var script = @"x=outer; outer() { inner() { export x=body; }; inner; }; x=temp outer; echo $x";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("body\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_UnsetCancelsExplicitExportPromotion()
    {
        var script = @"x=outer; f() { export x; unset x; }; x=temp f; echo ${x-unset}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("outer\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_ReassignmentAfterUnsetPromotesFinalValue()
    {
        var script = @"x=outer; f() { export x; unset x; x=after; }; x=temp f; echo ${x-unset}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("after\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_NestedFunctionInvocation_CanceledInnerPromotionDoesNotReachOuterPrefix()
    {
        var script = @"x=global; inner() { export x; unset x; }; outer() { x=middle inner; echo $x; }; x=outer outer; echo $x";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("outer\nglobal\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_ExportedLocalDoesNotEscapeUnrelatedPrefix()
    {
        var script = @"x=global; f() { local x=local; export x=body; }; y=temp f; echo $x";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("global\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_DeclareAndTypesetLocalsDoNotEscapeUnrelatedPrefix()
    {
        var script = @"x=global; y=global; f() { declare x=local; typeset y=local; }; prefix=temp f; echo $x/$y";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("global/global\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_DeclareRestoresArrayAndNamerefBindings()
    {
        var script = @"arr=(global); target=global; declare -n ref=target; f() { declare -a arr; arr[0]=local; declare -n ref=other; }; f; echo ${arr[0]}/$ref";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("global/global\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_RedeclaringLocalArraysPreservesTheirContents()
    {
        var script = @"f() { declare -a arr; declare -A map; arr[0]=indexed; map[key]=associative; declare -a arr; declare -A map; echo ${arr[0]}/${map[key]}; }; f";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("indexed/associative\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_DeclarePromotesItsOwnPrefixIntoLocalScope()
    {
        var script = @"x=global; f() { x=temp declare x=local; echo $x; }; f; echo $x";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("local\nglobal\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_LocalShadowsNamerefWithoutLeakingTarget()
    {
        var script = @"target=global; declare -n ref=target; f() { local ref=local; echo $ref/$target; }; guard=temp f; echo $ref/$target";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("local/global\nglobal/global\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_DeclareShadowsReadonlyNamerefTarget()
    {
        var script = @"readonly target=global; declare -n ref=target; f() { declare ref=local; echo $ref/$target; }; guard=temp f; echo $ref/$target";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("local/global\nglobal/global\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }
    [Fact]
    public async Task Evaluation_FunctionDefinition_DoesNotEmitOperations()
    {
        // This test verifies that defining a function does not execute its body.
        // The script defines a function that would echo "hi" if run; a correct implementation must
        // produce no output, no STDERR, and exit with code 0.
        // If the body runs during definition, STDOUT would contain "hi\n".
        var script = @"foo() { echo hi; }";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionDefinition_AllowsFollowingCommands()
    {
        // This test verifies that a function definition does not block subsequent commands.
        // The script defines a function and then echoes "after"; a correct run must emit "after\n",
        // leave STDERR empty, and exit 0.
        // If evaluation stops after the definition, STDOUT would be empty.
        var script = @"foo() { echo hi; }; echo after";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("after\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionDefinition_NegationInvertsExitStatus()
    {
        // This test verifies that "!" negates the exit status of a function definition command.
        // The script "! foo() { echo hi; }" should produce no output and return exit code 1.
        // If negation is ignored, the exit code would remain 0.
        var script = @"! foo() { echo hi; }";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_ExecutesBodyCommands()
    {
        // This test verifies that invoking a function executes its body in order.
        // The script defines foo to echo "first" and "second", then calls foo and echoes "third".
        // A correct run must emit "first\nsecond\nthird\n" with no STDERR and exit code 0.
        // If the function body is skipped or reordered, STDOUT will not match.
        var script = @"foo() { echo first; echo second; }; foo; echo third";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("first\nsecond\nthird\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_UsesLastBodyExitStatus()
    {
        // This test verifies that a function's exit status is the status of its last command.
        // The script defines foo to run "true; false", then uses "foo && echo after".
        // A correct implementation must skip "echo after", emit no output, and return exit code 1.
        // If the function status is not the last command, "after\n" would appear.
        var script = @"foo() { true; false; }; foo && echo after";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_ReturnBuiltin_ExitsFunctionWithStatus()
    {
        // This test verifies that "return <status>" exits a function immediately with that status.
        // The script echoes "start", returns 7, and then tries to echo "after" inside the function.
        // A correct run must emit only "start\n", no STDERR, and exit with code 7.
        // If "return" does not stop the function, STDOUT would include "after\n".
        var script = @"foo() { echo start; return 7; echo after; }; foo";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("start\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(7, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_ReturnBuiltin_UsesLastExitStatusWhenOmitted()
    {
        // This test verifies that "return" without an argument uses the last command's exit status.
        // The script runs "false" then "return" inside the function, so the function must exit 1
        // with no output and no STDERR.
        // If the last status is ignored, the exit code would be 0.
        var script = @"foo() { false; return; echo after; }; foo";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_SetsAndRestoresPositionalParameters()
    {
        // This test verifies that function calls receive their own positional parameters and restore
        // the caller's parameters afterward.
        // The script sets outer parameters, calls foo with inner parameters, echoes inner args inside
        // the function, and then echoes $1 afterward. A correct run must emit:
        // "inner1\ninner2\nouter1\n".
        // If parameters are not restored, the final echo would print "inner1" instead.
        var script = @"set outer1 outer2; foo() { echo $1; shift; echo $1; }; foo inner1 inner2; echo $1";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("inner1\ninner2\nouter1\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_FunctionInvocation_ReturnRestoresPositionalParameters()
    {
        // This test verifies that returning from a function restores positional parameters.
        // The script sets outer parameters, calls foo with a different parameter, returns immediately,
        // and then echoes $1. A correct run must emit "outer\n" and exit with code 0.
        // If restoration fails, STDOUT would show the inner argument instead.
        var script = @"set outer; foo() { return 0; echo after; }; foo inner; echo $1";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("outer\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_LocalBuiltin_AssignsAndClearsVariable()
    {
        // This test verifies that "local" assigns within a function and clears afterward.
        // The script sets a local variable, echoes it inside the function, then echoes a default
        // value outside. A correct run must emit "baz\nunset\n".
        // If the local variable leaks, the second line would be "baz".
        var script = @"foo() { local bar=baz; echo $bar; }; foo; echo ${bar:-unset}";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("baz\nunset\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_LocalBuiltin_RestoresPreviousValue()
    {
        // This test verifies that "local" restores a previous value on function exit.
        // The script sets bar=old, then uses local bar=new inside the function and echoes it;
        // afterward it echoes bar again. A correct run must emit "new\nold\n".
        // If restoration fails, the final line would be "new\n".
        var script = @"bar=old; foo() { local bar=new; echo $bar; }; foo; echo $bar";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("new\nold\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_LocalBuiltin_OutsideFunctionReturnsFailure()
    {
        var script = @"local foo";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal("line 1: local: can only be used in a function\n", result.StdErr);
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CallerBuiltin_ReportsFunctionName()
    {
        // This test verifies that "caller" reports the current function name.
        // The script defines foo and calls caller inside it, so STDOUT must be "0 foo\n".
        // If the function context is missing, caller would fail or emit different output.
        var script = @"foo() { caller; }; foo";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal("0 foo\n", result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Evaluation_CallerBuiltin_OutsideFunctionReturnsFailure()
    {
        // This test verifies that "caller" fails when not inside a function.
        // The script "caller" must emit no output and return exit code 1.
        // If it reports a name, STDOUT would be non-empty.
        var script = @"caller";
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(string.Empty, result.StdOut);
        Assert.Equal(string.Empty, result.StdErr);
        Assert.Equal(1, result.ExitCode);
    }

    [Theory]
    [InlineData("caller -abc", "-a: invalid option")]
    [InlineData("caller 0x1", "0x1: invalid hex number")]
    [InlineData("caller -- --help", "--help: invalid number")]
    [InlineData("caller ''", ": invalid number")]
    public async Task CallerValidatesOperandsBeforeLookingForAFrame(string script, string diagnostic)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal($"line 1: caller: {diagnostic}\ncaller: usage: caller [expr]\n", result.StdErr);
    }

    [Fact]
    public async Task CallerSelectsEnclosingFunctionsThroughAnEvalPrefix()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            inner() {
                unset missing
                caller $missing
                prefix=value eval 'caller -- +0'
                caller ' 1 '
                caller -- -1
                printf 'negative:%s\n' "$?"
                caller 2
                printf 'past-end:%s\n' "$?"
            }
            middle() { inner; }
            outer() { middle; }
            outer
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0 inner\n0 middle\n0 outer\nnegative:1\npast-end:1\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1>&-")]
    public async Task CallerHelpCanBeRequestedWithoutAFunctionFrame(string redirection)
    {
        var result = await EvaluationTestHelper.RunAsync("builtin caller --help " + redirection);

        Assert.Equal(2, result.ExitCode);
        if (redirection.Length == 0)
            Assert.StartsWith("caller: caller [expr]\n", result.StdOut);
        else
            Assert.Empty(result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [BothExecutionModes("FUNCNAME[1]=; caller 0 1>&-", 0)]
    [BothExecutionModes("unset FUNCNAME; caller 0 1>&-", 1)]
    public async Task CallerWithClosedStdoutStillSelectsAnIndexedFrame(bool prepared, string command, int status)
    {
        await using var host = new TestHost();
        host.AddFile("/body", $"inner() {{ {command}; }}\nouter() {{ inner; }}\nouter\n");
        const string script = "bash ./body";

        var result = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(status, result);
        Assert.True(host.StandardOutput.Content.IsEmpty);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task CallerInterleavesSourceAndFunctionFramesUntilTheirInvocationsReturn()
    {
        await using var host = new TestHost();
        host.AddFile("/outer", """
            g() { prefix=value . /inner; }
            g
            printf 'inner-return:%s\n' "$?"
            caller
            caller 0
            """);
        host.AddFile("/inner", """
            caller
            another=value eval 'caller 0'
            (caller 1)
            caller 2
            caller 3
            printf 'past-end:%s\n' "$?"
            return 7
            """);
        var result = await host.RunAsync("""
            f() {
                source /outer
                printf 'outer-return:%s\n' "$?"
                caller
                caller 0
                printf 'function-end:%s\n' "$?"
            }
            f
            caller
            printf 'root:%s\n' "$?"
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0 source\n0 g\n0 source\n0 f\npast-end:1\ninner-return:7\n"
            + "0 source\n0 f\nouter-return:0\n0 f\nfunction-end:1\nroot:1\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task NamedFileCallerUsesTheSourceLineAndFunctionArrays()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", """
            f() {
                printf '%s\n' "${FUNCNAME[*]}"
                caller
                caller 0
                caller 1
            }
            g() { f; }
            g
            declare -p FUNCNAME
            caller
            """);

        var result = await host.RunAsync("bash ./unit", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("f g main\n7 ./unit\n7 g ./unit\n8 main ./unit\ndeclare -a FUNCNAME\n0 NULL\n",
            host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task AnIndexedFuncnameReplacementParticipatesInLaterCalls()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", """
            unset FUNCNAME
            FUNCNAME=([0]=custom [3]=prior)
            f() { printf '%s:%s\n' "${!FUNCNAME[*]}" "${FUNCNAME[*]}"; caller 0; }
            f
            printf '%s:%s\n' "${!FUNCNAME[*]}" "${FUNCNAME[*]}"
            """);

        var result = await host.RunAsync("bash ./unit", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0 1 4:f custom prior\n4 custom ./unit\n0 3:custom prior\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
    }

    [Fact]
    public async Task FuncnameElementRemovalKeepsSparsePositionsThroughCallReturn()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", """
            f() { unset 'FUNCNAME[0]'; printf '<%s>:%s\n' "${!FUNCNAME[*]}" "${FUNCNAME[*]}"; }
            g() { f; printf '<%s>:%s\n' "${!FUNCNAME[*]}" "${FUNCNAME[*]}"; }
            g
            printf '<%s>:%s\n' "${!FUNCNAME[*]}" "${FUNCNAME[*]}"
            """);

        var result = await host.RunAsync("bash ./unit", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1 2>:g main\n<1>:main\n<>:\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
    }

    [Fact]
    public async Task CallReturnPopsTheReplacementValueOfTheSameFuncnameBinding()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            unset FUNCNAME
            FUNCNAME=([2]=kept)
            f() { FUNCNAME=([2]=new [5]=later); declare -p FUNCNAME; }
            f
            declare -p FUNCNAME
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("declare -a FUNCNAME=([2]=\"new\" [5]=\"later\")\ndeclare -a FUNCNAME=([4]=\"later\")\n",
            result.StdOut);
    }

    [Theory]
    [InlineData(":", "declare -a names=([2]=\"kept\")\n")]
    [InlineData("declare -n FUNCNAME=other", "declare -a names=([0]=\"f\" [3]=\"kept\")\n")]
    public async Task FuncnameNamerefPopsOnlyTheStillSelectedIndexedBinding(string change, string after)
    {
        var result = await EvaluationTestHelper.RunAsync("unset FUNCNAME\n"
            + "names=([2]=kept); other=(other)\n"
            + "declare -n FUNCNAME=names\n"
            + "f() { declare -p names; " + change + "; }\n"
            + "f; declare -p names\n");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("declare -a names=([0]=\"f\" [3]=\"kept\")\n" + after, result.StdOut);
    }

    [Theory]
    [InlineData("FUNCNAME")]
    [InlineData("BASH_SOURCE")]
    [InlineData("BASH_LINENO")]
    public async Task CompoundCallArrayAssignmentDiscardsTheActiveFunctionUnit(string name)
    {
        await using var host = new TestHost();
        host.AddFile("/unit", "f() {\n"
            + "  printf 'before\\n'\n"
            + "  " + name + "=(value)\n"
            + "  printf 'after\\n'\n"
            + "}\nf\n"
            + "printf 'returned:%s:%s\\n' \"$?\" \"$FUNCNAME\"\n"
            + "f() { :; }; f\n"
            + "printf 'restored:%s:%s\\n' \"$?\" \"$FUNCNAME\"\n");

        var result = await host.RunAsync("bash ./unit", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("before\nreturned:1:main\nrestored:0:\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
    }
}
