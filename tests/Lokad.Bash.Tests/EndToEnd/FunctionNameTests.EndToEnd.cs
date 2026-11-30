using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Tree;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Tests.EndToEnd;

public sealed class FunctionNameTestsEndToEnd
{
    // Git Bash 5.2.37, empty environment; omit the synthetic root filename in diagnostics.
    [Theory]
    [InlineData("function probe-f { printf '<ran>\\n'; };\ndeclare -F -- 'probe-f';\n'probe-f';\nprintf 'status=%s\\n' \"$?\"", "probe-f\n<ran>\nstatus=0\n", "", 0)]
    [InlineData("probe-f() { printf '<ran>\\n'; };\ndeclare -F -- 'probe-f';\n'probe-f';\nprintf 'status=%s\\n' \"$?\"", "probe-f\n<ran>\nstatus=0\n", "", 0)]
    [InlineData("probe.f() { printf '<ran>\\n'; };\ndeclare -F -- 'probe.f';\n'probe.f';\nprintf 'status=%s\\n' \"$?\"", "probe.f\n<ran>\nstatus=0\n", "", 0)]
    [InlineData("probe/f() { printf '<ran>\\n'; };\ndeclare -F -- 'probe/f';\n'probe/f';\nprintf 'status=%s\\n' \"$?\"", "probe/f\n<ran>\nstatus=0\n", "", 0)]
    [InlineData("123() { printf '<ran>\\n'; };\ndeclare -F -- '123';\n'123';\nprintf 'status=%s\\n' \"$?\"", "123\n<ran>\nstatus=0\n", "", 0)]
    [InlineData("function -f { printf '<ran>\\n'; };\ndeclare -F -- '-f';\n'-f';\nprintf 'status=%s\\n' \"$?\"", "-f\n<ran>\nstatus=0\n", "", 0)]
    [InlineData("function a=b { printf '<ran>\\n'; };\ndeclare -F -- 'a=b';\n'a=b';\nprintf 'status=%s\\n' \"$?\"", "<ran>\nstatus=0\n", "line 2: declare: cannot use `-f' to make functions\n", 0)]
    [InlineData("a[1]() { printf '<ran>\\n'; };\ndeclare -F -- 'a[1]';\n'a[1]';\nprintf 'status=%s\\n' \"$?\"", "a[1]\n<ran>\nstatus=0\n", "", 0)]
    [InlineData("function 'two words' { printf '<ran>\\n'; };\ndeclare -F -- 'two words';\n'two words';\nprintf 'status=%s\\n' \"$?\"", "status=127\n", "line 1: `'two words'': not a valid identifier\nline 3: two words: command not found\n", 0)]
    [InlineData("'probe-f'() { printf '<ran>\\n'; };\ndeclare -F -- 'probe-f';\n'probe-f';\nprintf 'status=%s\\n' \"$?\"", "status=127\n", "line 1: `'probe-f'': not a valid identifier\nline 3: probe-f: command not found\n", 0)]
    [InlineData("probe\\-f() { printf '<ran>\\n'; };\ndeclare -F -- 'probe-f';\n'probe-f';\nprintf 'status=%s\\n' \"$?\"", "status=127\n", "line 1: `probe\\-f': not a valid identifier\nline 3: probe-f: command not found\n", 0)]
    [InlineData("function ! { printf '<ran>\\n'; };\ndeclare -F -- '!';\n'!';\nprintf 'status=%s\\n' \"$?\"", "!\n<ran>\nstatus=0\n", "", 0)]
    [InlineData("@() { printf '<ran>\\n'; };\ndeclare -F -- '@';\n'@';\nprintf 'status=%s\\n' \"$?\"", "@\n<ran>\nstatus=0\n", "", 0)]
    [InlineData("~() { printf '<ran>\\n'; };\ndeclare -F -- '~';\n'~';\nprintf 'status=%s\\n' \"$?\"", "~\n<ran>\nstatus=0\n", "", 0)]
    [InlineData("function a$b { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `a$b': not a valid identifier\n", 0)]
    [InlineData("a$b() { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `a$b': not a valid identifier\n", 0)]
    [InlineData("function a$(printf effect) { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `a$(printf effect)': not a valid identifier\n", 0)]
    [InlineData("function prefix$( printf   $\"x\" ;   )suffix { printf body; }\nprintf 'status=<%s>\\n' \"$?\"\n", "status=<1>\n", "line 1: `prefix$(printf \"x\")suffix': not a valid identifier\n", 0)]
    [InlineData("function prefix$(printf part # comment\n) { printf body; }\nprintf 'status=<%s>\\n' \"$?\"\n", "status=<1>\n", "line 2: `prefix$(printf part)': not a valid identifier\n", 0)]
    [InlineData("function prefix$(printf ${hole:-$\"part\"}) { printf body; }\nprintf 'status=<%s>\\n' \"$?\"\n", "status=<1>\n", "line 1: `prefix$(printf ${hole:-\"part\"})': not a valid identifier\n", 0)]
    [InlineData("function pre$(( $( printf $\"2\" ; ) + 1 ))post { printf body; }\nprintf 'status=<%s>\\n' \"$?\"\n", "status=<1>\n", "line 1: `pre$(( $(printf \"2\") + 1 ))post': not a valid identifier\n", 0)]
    [InlineData("shopt -u extquote\nfunction pre$(printf \"$(( ${hole:-$\"2\"} + 1 ))\")post { printf body; }\nprintf 'status=<%s>\\n' \"$?\"\n", "status=<1>\n", "line 2: `pre$(printf \"$(( ${hole:-\"2\"} + 1 ))\")post': not a valid identifier\n", 0)]
    [InlineData("shopt -u extquote\nfunction prefix\"${hole:-$\"part\"}\" { printf body; }\nprintf 'status=<%s>\\n' \"$?\"\n", "status=<1>\n", "line 2: `prefix\"${hole:-$\"part\"}\"': not a valid identifier\n", 0)]
    [InlineData("function prefix$(cat <<-'END'\n\t$\"part\"\n\tEND\n)suffix { printf body; }\nprintf 'status=<%s>\\n' \"$?\"\n", "status=<1>\n", "line 4: `prefix$(cat <<-'END'\n$\"part\"\nEND\n)suffix': not a valid identifier\n", 0)]
    [InlineData("a`printf effect`() { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=0\ndeclare -f a`printf effect`\n", "", 0)]
    [InlineData("function pre`printf a\\\nb`post { printf body; }\ndeclare -F\n'pre`printf ab`post'", "declare -f pre`printf ab`post\nbody", "", 0)]
    [InlineData("function pre`printf a\\\\\nb`post { printf body; }\ndeclare -F", "declare -f pre`printf a\\\\\nb`post\n", "", 0)]
    [InlineData("1=x() { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=0\ndeclare -f 1=x\n", "", 0)]
    [InlineData("a+b=c() { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=0\ndeclare -f a+b=c\n", "", 0)]
    [InlineData("*() { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=0\ndeclare -f *\n", "", 0)]
    [InlineData("a'b'() { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `a'b'': not a valid identifier\n", 0)]
    [InlineData("function a\"b\" { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `a\"b\"': not a valid identifier\n", 0)]
    [InlineData("pre$\"part\"post() { printf body; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `pre\"part\"post': not a valid identifier\n", 0)]
    [InlineData("function $\"\" { printf body; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `\"\"': not a valid identifier\n", 0)]
    [InlineData("function $'a\\x62'$\"c\"() { printf body; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `'ab'\"c\"': not a valid identifier\n", 0)]
    [InlineData("function a`printf $\"part\"`$\"post\" { printf body; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `a`printf $\"part\"`\"post\"': not a valid identifier\n", 0)]
    [InlineData("function 'a$\"b\"' { printf body; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `'a$\"b\"'': not a valid identifier\n", 0)]
    [InlineData("function pre\\$\"part\" { printf body; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=1\n", "line 1: `pre\\$\"part\"': not a valid identifier\n", 0)]
    [InlineData("outer() { function pre$\"part\"post { printf body; }; }\ndeclare -f outer\nouter\nprintf 'invocation=<%s>\\n' \"$?\"\n", "outer () \n{ \n    function pre\"part\"post () \n    { \n        printf body\n    }\n}\ninvocation=<1>\n", "line 1: `pre\"part\"post': not a valid identifier\n", 0)]
    [InlineData("probe\\\n-f() { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=0\ndeclare -f probe-f\n", "", 0)]
    [InlineData("Ã©() { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=0\ndeclare -f Ã©\n", "", 0)]
    [InlineData("[() { :; }; printf 'definition=%s\\n' \"$?\"; declare -F", "definition=0\ndeclare -f [\n", "", 0)]
    [InlineData("probe-f(){ printf old; }; 'probe-f'; export -f -- probe-f; declare -Fp -- probe-f; (unset -f -- probe-f; declare -F -- probe-f); declare -Fp -- probe-f; unset -f -- probe-f; declare -Fp -- probe-f", "olddeclare -fx probe-f\ndeclare -fx probe-f\n", "line 1: declare: probe-f: not found\n", 1)]
    [InlineData("function -f { printf old; }; readonly -f -- -f; function -f { printf new; }; printf 'status=%s\\n' \"$?\"; '-f'; unset -f -- -f; printf 'status=%s\\n' \"$?\"; declare -Fp -- -f", "status=1\noldstatus=1\ndeclare -fr -f\n", "line 1: -f: readonly function\nline 1: unset: -f: cannot unset: readonly function\n", 0)]
    [InlineData("probe_f(){ printf old; }; 'probe_f'(){ printf new; }; printf 'status=%s\\n' \"$?\"; probe_f; declare -F", "status=1\nolddeclare -f probe_f\n", "line 1: `'probe_f'': not a valid identifier\n", 0)]
    [InlineData("false && 'bad-name'(){ printf bad; }; printf 'status=%s\\n' \"$?\"; ! 'bad-name'(){ :; }; printf 'negated=%s\\n' \"$?\"; declare -F", "status=1\nnegated=0\n", "line 1: `'bad-name'': not a valid identifier\n", 0)]
    [InlineData("i=0; function probe_$((i+=1)) { printf bad; }; printf 'status=%s i=%s\\n' \"$?\" \"$i\"; declare -F", "status=1 i=0\n", "line 1: `probe_$((i+=1))': not a valid identifier\n", 0)]
    [InlineData("function a=b { printf literal; }; 'a=b'; declare -Fp 'a=b'; declare -f 'a=b'; printf 'status=%s\\n' \"$?\"; export -f 'a=b'; declare -Fp 'a=b'; unset -f 'a=b'; declare -F", "literaldeclare -f a=b\nstatus=1\ndeclare -f a=b\n", "line 1: declare: cannot use `-f' to make functions\nline 1: export: a=b: cannot export\n", 0)]
    [InlineData("probe-f \\\n( \\\n ) { printf yes; }; 'probe-f'", "yes", "", 0)]
    [InlineData("function { \\\n( \\\n) { printf hit; }; '{'", "hit", "", 0)]
    [InlineData("function } \\\n( \\\n) (printf hit); '}'", "hit", "", 0)]
    [InlineData("outer(){ 'bad-name'(){ :; }; printf 'status=%s\\n' \"$?\"; }; declare -f outer; outer", "outer () \n{ \n    function 'bad-name' () \n    { \n        :\n    };\n    printf 'status=%s\\n' \"$?\"\n}\nstatus=1\n", "line 1: `'bad-name'': not a valid identifier\n", 0)]
    [InlineData("probe-f(){ :; }; declare -f probe-f; type probe-f", "probe-f () \n{ \n    :\n}\nprobe-f is a function\nprobe-f () \n{ \n    :\n}\n", "", 0)]
    [InlineData("function a`printf effect` { :; }; declare -f 'a`printf effect`'; 'a`printf effect`'; printf 'status=%s\\n' \"$?\"", "a`printf effect` () \n{ \n    :\n}\nstatus=0\n", "", 0)]
    [InlineData("function probe-f { :; }; export -f 'probe-f'; printf 'status=%s\\n' \"$?\"; declare -Fp 'probe-f'", "status=0\ndeclare -fx probe-f\n", "", 0)]
    [InlineData("function probe/f { :; }; export -f 'probe/f'; printf 'status=%s\\n' \"$?\"; declare -Fp 'probe/f'", "status=1\ndeclare -f probe/f\n", "line 1: export: probe/f: cannot export\n", 0)]
    [InlineData("function a=b { :; }; export -f 'a=b'; printf 'status=%s\\n' \"$?\"; declare -Fp 'a=b'", "status=1\ndeclare -f a=b\n", "line 1: export: a=b: cannot export\n", 0)]
    [InlineData("function probe/f { :; }; declare -fx probe/f; printf 'status=%s\\n' \"$?\"; declare -Fp probe/f", "status=0\ndeclare -fx probe/f\n", "", 0)]
    [InlineData("function probe/f { :; }; f(){ local -fx probe/f; }; f; printf 'status=%s\\n' \"$?\"; declare -Fp probe/f", "status=0\ndeclare -fx probe/f\n", "", 0)]
    [InlineData("function probe/f { :; }; export -fn probe/f; printf 'status=%s\\n' \"$?\"; declare -Fp probe/f", "status=0\ndeclare -f probe/f\n", "", 0)]
    [InlineData("function a='b' { :; }; printf 'status=%s\\n' \"$?\"; declare -F", "status=1\n", "line 1: `a='b'': not a valid identifier\n", 0)]
    public async Task Evaluation_FunctionNames_PreserveLiteralGrammarAndLifecycle(
        string script, string expectedOutput, string expectedError, int expectedStatus)
    {
        var result = await EndToEndHarness.RunScriptAsync(script,
            EndToEndHarness.BuildTree(Array.Empty<(string Path, string Content)>()));

        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
    }

    [Fact]
    public async Task InvalidFunctionDefinitionInEvalUsesTheSourcedCallerLine()
    {
        await using var host = new TestHost();
        host.AddFile("/loaded", ":\neval \"function 'sample' { printf body; }\"\nprintf '<%s>' \"$?\"\n");

        var result = await host.RunAsync(":\n:\nsource ./loaded", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1>", host.StandardOutput.TextContent);
        Assert.Equal("./loaded: line 2: `'sample'': not a valid identifier\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task InvalidNamesInSeparateCaptureUnitsEachUseTheirRenderedReaderLine()
    {
        var result = await EvaluationTestHelper.RunAsync(":\ntext=$(\n  for 'x' in value; do\n    :\n  done\n"
            + "  function 'y' {\n    :\n  }\n  :\n)\nprintf '<%s>' \"$text\"\n");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<>", result.StdOut);
        Assert.Equal("line 13: `'x'': not a valid identifier\nline 17: `'y'': not a valid identifier\n", result.StdErr);
    }

    [Fact]
    public async Task InvalidNamesInAFunctionSubshellUseTheClosingLine()
    {
        var result = await EvaluationTestHelper.RunAsync(":\nf(){\n (\n  for 'x' in value; do\n   :\n  done\n"
            + "  function 'y' {\n   :\n  }\n )\n}\nf\n");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal("line 10: `'x'': not a valid identifier\nline 10: `'y'': not a valid identifier\n", result.StdErr);
    }

    [Fact]
    public async Task InvalidNestedDefinitionsUseTheRetainedFunctionBrace()
    {
        var result = await EvaluationTestHelper.RunAsync(":\nouter()\n{\n"
            + "  function 'first' ()\n  { :; }\n  function 'second' ()\n  { :; }\n"
            + "  function 'third' () ( : )\n}\nouter\n");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal("line 7: `'first'': not a valid identifier\nline 7: `'second'': not a valid identifier\n"
            + "line 7: `'third'': not a valid identifier\n", result.StdErr);
    }

    [Fact]
    public async Task InvalidNestedDefinitionInReloadedFunctionKeepsLinenoSeparate()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            outer()
            {
                printf 'before=<%s>\n' "$LINENO";
                function 'reject' ()
                { printf body; }
                status=$?; printf 'after=<%s,%s>\n' "$LINENO" "$status"; return "$status"
            }
            saved=$(declare -f outer)
            unset -f outer
            eval "$saved"
            outer
            printf 'status=<%s>\n' "$?"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("before=<12>\nafter=<18,1>\nstatus=<1>\n", result.StdOut);
        Assert.Equal("line 14: `'reject'': not a valid identifier\n", result.StdErr);
    }

    [Theory]
    [InlineData(":\n:\n(\n for i in a; do\n function 'reject' ()\n { printf body; }\ndone\n)\n",
        "line 4: `'reject'': not a valid identifier\n")]
    [InlineData(":\nouter()\n{\n case yes in\n yes) {\n function 'reject' ()\n { :; }\n };;\n esac\n}\nouter\n",
        "line 4: `'reject'': not a valid identifier\n")]
    [InlineData(":\nouter()\nif :; then\n function 'reject' ()\n ( : )\nfi\nouter\n",
        "`'reject'': not a valid identifier\n")]
    public async Task InvalidNestedDefinitionUsesItsEnclosingContext(string script, string expectedDiagnostic)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal(expectedDiagnostic, result.StdErr);
    }

    [Theory]
    [InlineData("a=b() { :; }")]
    [InlineData("a[1]=x() { :; }")]
    [InlineData("a='b'() { :; }")]
    [InlineData("if() { :; }")]
    [InlineData("!() { :; }")]
    public void Parse_FunctionNames_DoNotBroadenAssignmentsOrReservedGrammar(string script) =>
        Assert.Throws<SyntaxException>(() => Parser.Parse(script));
}
