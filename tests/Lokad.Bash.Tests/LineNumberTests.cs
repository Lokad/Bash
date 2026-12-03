using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class LineNumberTests
{
    private const string SelectStoredLine =
        "pick(){ while IFS= read -r row; do case $row in LINENO=*) printf '%s\\n' \"$row\";; esac; done; }\n";
    private const string ReadParentListing = "set > stored; pick < stored; : > stored\n";

    [Theory]
    [BothExecutionModes("\n ${probe:=$LINENO} == value\n", 3, 5)]
    [BothExecutionModes("\n (\n ${probe:=$LINENO} == value\n )\n", 5, 7)]
    [BothExecutionModes("\n ${probe:=$LINENO} == value ||\n -n yes\n", 5, 6)]
    public Task ConditionalPredicateUsesItsReachedLineAndRestoresTheCaller(bool prepared, string expression, int line, int after) =>
        CheckScriptAsync(prepared, ":\n[[ " + expression + " ]]\nprintf '%s:%s' \"$probe\" \"$LINENO\"\n", $"{line}:{after}");

    [Theory]
    [BothExecutionModes("[[\n -n yes\n]]", 3)]
    [BothExecutionModes("((\n 1\n))", 4)]
    public Task ExpressionRedirectionExpandsItsTargetAtTheExpressionLine(bool prepared, string expression, int line) =>
        CheckScriptAsync(prepared, ":\n" + expression + " 2>\"${file:=$LINENO}\"\nprintf '%s' \"$file\"\n", $"{line}",
            check: host => Assert.Equal("", host.ReadFile($"/{line}")));

    [Theory]
    [BothExecutionModes]
    public Task ForItemsAndTrailingRedirectionsUseTheirOwnLines(bool prepared) =>
        CheckScriptAsync(prepared, """
            :
            for \
             item in "$LINENO"; do
              printf '%s:%s\n' "$item" "$LINENO"
            done 2>"${file:=$LINENO}"
            printf '%s:%s\n' "$file" "$LINENO"
            """, "3:4\n5:6\n", check: host => Assert.Equal("", host.ReadFile("/5")));

    [Theory]
    [BothExecutionModes("2>", "body=4\nafter=8 file=7\n", "")]
    [BothExecutionModes("<", "after=8 file=7\n", "line 7: 7: No such file or directory\n")]
    public Task NestedCompoundRedirectionUsesTheCompletedReaderUnit(bool prepared, string op, string output, string diagnostic) =>
        CheckScriptAsync(prepared, ":\n{\n{\n printf 'body=%s\\n' \"$LINENO\"\n} " + op + "\"${file:=$LINENO}\"\n : reached\n}\n"
            + "printf 'after=%s file=%s\\n' \"$LINENO\" \"$file\"\n", output, static () => new TestHost(), setup: null, check: host =>
            {
                if (diagnostic.Length == 0)
                    Assert.Equal("", host.ReadFile("/7"));
            }, expectedError: diagnostic);

    [Theory]
    [BothExecutionModes("for i in once; do", "done")]
    [BothExecutionModes("case once in once)", ";;\nesac")]
    public Task CompoundRedirectionInheritsAForOrCaseExecutionLine(bool prepared, string opener, string closer) =>
        CheckScriptAsync(prepared, ":\n" + opener + "\n{\n printf 'body=%s\\n' \"$LINENO\"\n} 2>\"${file:=$LINENO}\"\n"
            + "printf 'after=%s file=%s\\n' \"$LINENO\" \"$file\"\n" + closer + "\n",
            "body=4\nafter=6 file=2\n", check: host => Assert.Equal("", host.ReadFile("/2")));

    [Theory]
    [BothExecutionModes("{", "}", "4:7\n8\n")]
    [BothExecutionModes("(", ")", "4:5\n8\n")]
    public Task GroupAndSubshellHereDocumentsUseTheirOwnRedirectionLines(bool prepared, string opener, string closer, string expected) =>
        CheckScriptAsync(prepared, ":\n" + opener + "\n IFS= read -r line\n printf '%s:%s\\n' \"$LINENO\" \"$line\"\n"
            + closer + " <<EOF\n$LINENO\nEOF\nprintf '%s\\n' \"$LINENO\"\n", expected);

    [Theory]
    [BothExecutionModes]
    public Task RenderedSubshellRedirectionUsesItsCloseBeforeRenderingTheOperand(bool prepared) =>
        CheckScriptAsync(prepared, """
            :
            got=$(
            (
             printf 'b=%s target=<%s>\n' "$LINENO" "$target"
            ) 2>"${target:=$LINENO}${unused:+
            ignored}"
            printf 'a=%s target=<%s>\n' "$LINENO" "$target"
            )
            printf '%s\n' "$got"
            """, "b=8 target=<8>\na=10 target=<>\n", check: host => Assert.Equal("", host.ReadFile("/8")));

    [Theory]
    [BothExecutionModes("fn\n", "body=3\nafter=5 file=1\n", 1)]
    [BothExecutionModes("export -f fn\nbash -c fn label\n", "body=2\nafter=4 file=0\n", 0)]
    public Task CompoundRedirectionUsesTheRetainedOrImportedFunctionBrace(bool prepared, string call, string expected, int line) =>
        CheckScriptAsync(prepared, "fn(){\nfor x in once; do\n printf 'body=%s\\n' \"$LINENO\"\n"
            + "done 2>\"${file:=$LINENO}\"\nprintf 'after=%s file=%s\\n' \"$LINENO\" \"$file\"\n}\n" + call,
            expected, check: host => Assert.Equal("", host.ReadFile($"/{line}")));

    [Theory]
    [BothExecutionModes("value=`\n [[\n ${probe:=$LINENO} == value\n ]]\n printf \"%s\" \"$probe\"\n`\nprintf '%s' \"$value\"\n", "8")]
    [BothExecutionModes("fn(){\n [[\n 'x\ny' == \"${probe:=$LINENO}\"\n ]]\n printf '%s' \"$probe\"\n}\nexport -f fn\nbash -c fn label\n", "1")]
    public Task ConditionalLineFollowsDecodedAndCompactReaders(bool prepared, string script, string expected) =>
        CheckScriptAsync(prepared, script, expected);

    private const string ContinuedArithmeticLoop =
        "for \\\n ((i=0,init=LINENO; test=LINENO,i<1; step=LINENO,i++)); do\n printf 'body=%s\\n' \"$LINENO\"\ndone";
    private const string ObserveArithmeticLoop =
        "printf 'status=%s after=%s target=%s clauses=%s:%s:%s\\n' \"$?\" \"$LINENO\" \"$file\" \"$init\" \"$test\" \"$step\"\n";

    [Theory]
    [BothExecutionModes]
    public Task ContinuedArithmeticLoopRunsItsClausesAtTheHeaderOpening(bool prepared) =>
        CheckScriptAsync(prepared, ":\n" + ContinuedArithmeticLoop + "\n" + ObserveArithmeticLoop,
            "body=4\nstatus=0 after=6 target= clauses=3:3:3\n");

    [Theory]
    [BothExecutionModes]
    public Task RepeatedWhilePreservesConditionAndFunctionLines(bool prepared) =>
        CheckScriptAsync(prepared, """
            i=0
            while ((
              line=LINENO, i<2
            )); do
              printf 'condition=%s body=%s\n' "$line" "$LINENO"
              probe() { printf 'function=%s\n' "$LINENO"; }
              probe
              ((i+=1))
            done
            printf 'condition=%s after=%s\n' "$line" "$LINENO"
            """, "condition=4 body=5\nfunction=6\ncondition=4 body=5\nfunction=6\ncondition=4 after=10\n");

    [Theory]
    [BothExecutionModes]
    public Task ContinuedArithmeticLoopExpandsItsRedirectionAtTheHeaderOpening(bool prepared) =>
        CheckScriptAsync(prepared, ":\n" + ContinuedArithmeticLoop + " 2>\"${file:=$LINENO}\"\n" + ObserveArithmeticLoop,
            "body=4\nstatus=0 after=6 target=3 clauses=3:3:3\n", check: host => Assert.Equal("", host.ReadFile("/3")));

    [Theory]
    [BothExecutionModes]
    public Task ContinuedArithmeticLoopInARetainedFunctionKeepsTheHeaderLine(bool prepared) =>
        CheckScriptAsync(prepared, "fn(){\n" + ContinuedArithmeticLoop + "\n}\nfn\n" + ObserveArithmeticLoop,
            "body=4\nstatus=0 after=8 target= clauses=3:3:3\n");

    [Theory]
    [BothExecutionModes("i=0; \n\ti<1;i++", "body=8\nafter=10\n")]
    [BothExecutionModes("i=0; i<1;\n\t", "body=8\nafter=10\n")]
    [BothExecutionModes("i=0; \n\t; i++", "after=10\n")]
    [BothExecutionModes("\\\ni=0; i<1; i++", "body=7\nafter=9\n")]
    public Task CapturedArithmeticLoopRendersClauseLineFeeds(bool prepared, string header, string expected) =>
        CheckScriptAsync(prepared, "got=$(\nfor ((" + header + ")); do printf 'body=%s\\n' \"$LINENO\"; break; done\n"
            + "printf 'after=%s\\n' \"$LINENO\"\n)\nprintf '%s\\n' \"$got\"\n", expected);

    [Theory]
    [BothExecutionModes]
    public Task ImportedArithmeticLoopKeepsItsRedirectionAndRenderedBodyLines(bool prepared) =>
        CheckScriptAsync(prepared, "fn(){\nfor ((\ni=0,init=LINENO; test=LINENO,i<1; step=LINENO,i++)); do\n"
            + "printf 'body=%s\\n' \"$LINENO\"\ndone 2>\"${file:=$LINENO}\"\n" + ObserveArithmeticLoop
            + "}\nexport -f fn\nbash -c fn label\n", "body=3\nstatus=0 after=5 target=0 clauses=0:0:0\n",
            check: host => Assert.Equal("", host.ReadFile("/0")));

    [Theory]
    [BothExecutionModes]
    public Task DisplayedArithmeticLoopKeepsTrailingBlanksAndLeadingLineFeeds(bool prepared) =>
        CheckScriptAsync(prepared, "f(){\nfor (( \n\ti=0 \t; \ti<1 \t; \ti++ \t)); do :; done\n}\ndeclare -f f\n",
            "f () \n{ \n    for ((\n\ti=0 \t; i<1 \t; i++ \t))\n    do\n        :;\n    done\n}\n");

    [Theory]
    [BothExecutionModes("export LINENO=27\n: |\n:\n", "LINENO=3\n")]
    [BothExecutionModes("export LINENO=27\n{\n:\n} |\n:\n", "LINENO=6\n")]
    [BothExecutionModes("export LINENO=27\n{\n:\n} | {\n:\n}\n", "LINENO=27\n")]
    [BothExecutionModes("shopt -s lastpipe\nexport LINENO=27\n{\n:\n} |\n:\n", "LINENO=27\n")]
    public Task ExportRefreshFollowsTheFirstForkedSimpleStage(bool prepared, string script, string expected) =>
        CheckScriptAsync(prepared, SelectStoredLine + script + ReadParentListing, expected);

    [Theory]
    [BothExecutionModes]
    public Task ExportRefreshInTheParentFollowsExportedWrites(bool prepared)
    {
        const string script = """
            export LINENO=27
            set | pick
            other=1
            set | pick
            export other=2
            set | pick

            """;
        return CheckScriptAsync(prepared, SelectStoredLine + script + ReadParentListing,
            "LINENO=3\nLINENO=3\nLINENO=7\nLINENO=7\n");
    }

    [Theory]
    [BothExecutionModes("$(:)", "LINENO=3\n")]
    [BothExecutionModes("$()", "LINENO=27\n")]
    [BothExecutionModes("$(< input)", "LINENO=27\n")]
    public Task ExportRefreshFollowsCommandSubstitutionWithAnEvaluator(bool prepared, string substitution, string expected) =>
        CheckScriptAsync(prepared, SelectStoredLine + "export LINENO=27\nvalue=" + substitution + "\n" + ReadParentListing,
            expected, host => host.AddFile("/input", "a\n"));

    [Theory]
    [BothExecutionModes("other=2 $(:)")]
    [BothExecutionModes("other=$(:) $(:)")]
    public Task CommandWordsThatExpandAwayStillDeferTheCaptureExport(bool prepared, string command) =>
        CheckScriptAsync(prepared, SelectStoredLine + "export LINENO=27\n" + command + "\n" + ReadParentListing, "LINENO=27\n");

    [Theory]
    [BothExecutionModes("other=2 printf 'child:%s\\n' \"$(show)\"", "27", "5")]
    [BothExecutionModes("other=$(show) report", "27", "27")]
    [BothExecutionModes("other=$(child=$(show); printf %s \"$child\") report", "5", "27")]
    [BothExecutionModes("other=$(show)\nreport", "5", "5")]
    [BothExecutionModes("set -k\nprintf 'child:%s\\n' \"$(show)\" other=2", "27", "6")]
    [BothExecutionModes("other=2 read -r row <<<\"$(show)\"\nprintf 'child:%s\\n' \"$row\"", "5", "5")]
    [BothExecutionModes("other=2 eval 'printf \"child:%s\\n\" \"$(show)\"'", "5", "5")]
    public Task CapturedExportFollowsTheReachedExpansionPhase(bool prepared, string command, string child, string parent) =>
        CheckScriptAsync(prepared, SelectStoredLine
            + "show(){ set > rows; pick < rows; : > rows; }\n"
            + "report(){ printf 'child:%s\\n' \"$other\"; }\n"
            + "export LINENO=27\n" + command + "\nprintf parent:\nshow\n",
            $"child:LINENO={child}\nparent:LINENO={parent}\n");

    [Theory]
    [BothExecutionModes(": \"$LINENO\"", "3\n3\nLINENO=4\n")]
    [BothExecutionModes("export other=64", "3\n5\nLINENO=5\n")]
    public Task HostLaunchUsesTheExportRevision(bool prepared, string intervening, string expected) =>
        CheckScriptAsync(prepared, SelectStoredLine + "export LINENO=27\n/usr/bin/printenv LINENO\n" + intervening
            + "\n/usr/bin/printenv LINENO\n" + ReadParentListing, expected, CreateLineNumberHost,
            setup: null, check: null, expectedError: "");

    [Theory]
    [BothExecutionModes("command -v /usr/bin/printenv > /dev/null", "LINENO=27\n")]
    [BothExecutionModes("unknown_lookup_only 2> /dev/null", "LINENO=27\n")]
    [BothExecutionModes("/absent_fixture_command 2> /dev/null", "LINENO=3\n")]
    [BothExecutionModes("/usr/bin/printenv LINENO 2> /dev/null < absent", "LINENO=3\n")]
    public Task StoredLineTracksWhetherTheHostLaunchWasReached(bool prepared, string invocation, string expected) =>
        CheckScriptAsync(prepared, SelectStoredLine + "export LINENO=27\n" + invocation + "\n" + ReadParentListing,
            expected, CreateLineNumberHost, setup: null, check: null, expectedError: "");

    [Theory]
    [BothExecutionModes("other=2 \\\n:", "LINENO=4\n")]
    [BothExecutionModes("IFS= read -r value < input", "LINENO=27\n")]
    public Task TemporaryBindingsUseTheirReachedRetirementBoundary(bool prepared, string command, string expected) =>
        CheckScriptAsync(prepared, SelectStoredLine + "export LINENO=27\n" + command + "\n" + ReadParentListing,
            expected, host => host.AddFile("/input", "value\n"));

    [Theory]
    [BothExecutionModes]
    public Task LocalShadowKeepsTheReachedValueInTheSavedBinding(bool prepared) =>
        CheckScriptAsync(prepared, SelectStoredLine + """
            export LINENO=27
            show() {
                local LINENO=64
                /usr/bin/printenv LINENO
            }
            show

            """ + ReadParentListing, "64\nLINENO=4\n", CreateLineNumberHost, setup: null, check: null, expectedError: "");

    [Theory]
    [BothExecutionModes("export -f f", "7")]
    [BothExecutionModes("export -nf missing 2>/dev/null", "7")]
    [BothExecutionModes("declare -fx f", "7")]
    [BothExecutionModes("f(){ true; }", "7")]
    [BothExecutionModes("unset -f f", "7")]
    [BothExecutionModes("readonly -f f", "5")]
    public Task FunctionChangesPublishTheReachedExportRevision(bool prepared, string operation, string line) =>
        CheckScriptAsync(prepared, SelectStoredLine + "f(){ :; }\nexport -f f\nexport LINENO=27\n: | :\n"
            + operation + "\nset | pick\n", $"LINENO={line}\n");

    [Theory]
    [BothExecutionModes("export LINENO=27", "set -a", "5")]
    [BothExecutionModes("export LINENO=27", "set -a +a", "3")]
    [BothExecutionModes("export SHELLOPTS LINENO", "set +f", "5")]
    [BothExecutionModes("export SHELLOPTS LINENO", "set -o > sink", "3")]
    [BothExecutionModes("export BASHOPTS LINENO", "shopt -s dotglob", "5")]
    [BothExecutionModes("export SHELLOPTS LINENO", "shopt -so noglob", "5")]
    public Task OptionPublicationInvalidatesTheReachedExport(bool prepared, string initial, string operation, string line) =>
        CheckScriptAsync(prepared, SelectStoredLine + initial + "\n: | :\n" + operation + "\nset | pick\n", $"LINENO={line}\n");

    [Theory]
    [BothExecutionModes]
    public Task RestoredFunctionOptionsInvalidateTheExport(bool prepared)
    {
        const string script = """
            export SHELLOPTS LINENO
            : | :
            f(){
                local -
                set -f
                set | pick
            }
            f
            set | pick
            """;
        return CheckScriptAsync(prepared, SelectStoredLine + script, "LINENO=7\nLINENO=10\n");
    }

    [Theory]
    [BothExecutionModes("LINENO=44", "44")]
    [BothExecutionModes("printf -v LINENO %s 44", "44")]
    [BothExecutionModes("declare LINENO=44", "5")]
    public Task AssignmentAndDeclarationPublishDifferentLineValues(bool prepared, string operation, string line) =>
        CheckScriptAsync(prepared, SelectStoredLine + "export LINENO=27\n: | :\n" + operation + "\nset | pick\n",
            $"LINENO={line}\n");

    [Theory]
    [BothExecutionModes("LINENO", "private")]
    [BothExecutionModes("BASH_ARGV0", "private")]
    [BothExecutionModes("BASH_SUBSHELL", "private")]
    [BothExecutionModes("BASHPID", "private")]
    [BothExecutionModes("BASH_COMMAND", "exported")]
    public Task AllexportPreservesSpecialAssignmentAttributes(bool prepared, string name, string visibility) =>
        CheckScriptAsync(prepared, $$"""
            set -a
            {{name}}=27
            case $(declare -p {{name}}) in
                declare\ -*x*\ {{name}}=*) printf 'exported\n';;
                *) printf 'private\n';;
            esac
            """, visibility + "\n");

    [Theory]
    [BothExecutionModes("declare", "exported")]
    [BothExecutionModes("readonly", "private")]
    public Task AllexportFollowsTheDeclarationAssignmentPhase(bool prepared, string declaration, string visibility) =>
        CheckScriptAsync(prepared, $$"""
            set -a
            {{declaration}} LINENO=27
            case $(declare -p LINENO) in
                declare\ -*x*\ LINENO=*) printf 'exported\n';;
                *) printf 'private\n';;
            esac
            """, visibility + "\n");

    [Theory]
    [BothExecutionModes("LINENO=42 after=$LINENO\nprintf '<%s>' \"$after\"\nprintf '<%s>' \"$LINENO\"", "<42><3>")]
    [BothExecutionModes("unset LINENO\nLINENO=42\nprintf '<%s>' \"$LINENO\"", "<42>")]
    [BothExecutionModes("f(){\nlocal LINENO=84\nprintf '<%s>' \"$LINENO\"\n}\nf\nprintf '<%s>' \"$LINENO\"", "<84><6>")]
    [BothExecutionModes("declare -n location=LINENO\n\nprintf '<%s>' \"$location\"", "<3>")]
    [BothExecutionModes(":\nprintf \\\n \"$LINENO\"", "3")]
    [BothExecutionModes(":\nprintf '%s' \\\n \"$LINENO\"", "2")]
    [BothExecutionModes("declare arr=(\n \"$LINENO\"\n); printf '%s' \"${arr[0]}\"", "3")]
    [BothExecutionModes("show2(){ printf 2; }; show3(){ printf 3; }\n\"show$LINENO\" \\\n; :", "3")]
    [BothExecutionModes("f(){\nprintf '<%s>' \"$LINENO\"\n}\nLINENO=42 f\nprintf '<%s>' \"$LINENO\"", "<42><5>")]
    [BothExecutionModes("\n[[ $LINENO = 2 &&\n $LINENO = 2 ]] && printf opening || printf later", "later")]
    [BothExecutionModes("\n(( LINENO == 2 \n )) && printf opening || printf later", "later")]
    [BothExecutionModes(":\nfor \\\n x \\\n in \"$LINENO\"; do printf '<%s:%s>\\n' \"$x\" \"$LINENO\"; done", "<3:4>\n")]
    [BothExecutionModes("\n\neval 'printf \"<%s>\" \"$LINENO\"\nprintf \"<%s>\" \"$LINENO\"'\nprintf '<%s>' \"$LINENO\"", "<4><5><5>")]
    [BothExecutionModes("trap 'printf \"<%s>\" \"$LINENO\"\nprintf \"<%s>\" \"$LINENO\"' EXIT\n\n: done", "<1><2>")]
    public Task BindingFollowsTheActiveCommandAndScope(bool prepared, string script, string expected) =>
        CheckScriptAsync(prepared, script, expected);

    [Theory]
    [BothExecutionModes("x=$(\nprintf '<%s>' \"$LINENO\"\n\n# skipped\n\nprintf '<%s>' \"$LINENO\"\n)", "[8:<7><8>]")]
    [BothExecutionModes("x=`\nprintf '<%s>' \"$LINENO\"\n\n# skipped\n\nprintf '<%s>' \"$LINENO\"\n`", "[8:<8><12>]")]
    [BothExecutionModes("x=`\nprintf '<%s>' \\\n \"$LINENO\"\nprintf '<%s>' \"$LINENO\"\n`", "[6:<6><7>]")]
    [BothExecutionModes("x=$(if true; then printf '<%s>' \"$LINENO\"; else :; fi; printf '<%s>' \"$LINENO\")", "[2:<2><5>]")]
    [BothExecutionModes("x=$(\ncat <<EOF\n$LINENO\nEOF\nprintf '<%s>' \"$LINENO\"\n)", "[7:6\n<10>]")]
    [BothExecutionModes("x=$(f(){\nprintf '<%s>' \"$LINENO\"\nprintf '<%s>' \"$LINENO\";\nprintf '<%s>' \"$LINENO\"\n}; f; printf '<%s>' \"$LINENO\")", "[6:<7><9><10><11>]")]
    [BothExecutionModes("x=$(printf '[%s]' \"${missing:-$(\n\nprintf '<%s>' \"$LINENO\"\n\nprintf '<%s>' \"$LINENO\")}\"\nprintf '<%s>' \"$LINENO\")", "[7:[<6><7>]<8>]")]
    [BothExecutionModes("x=$(printf '[%s]' \"$((1 + $(\n\nprintf %s \"$LINENO\"\n)))\"\nprintf '<%s>' \"$LINENO\")", "[6:[6]<6>]")]
    [BothExecutionModes("x=$([[ x == x &&\n y == y ]]; printf '<%s>' \"$LINENO\")", "[3:<2>]")]
    public Task CapturesFollowTheCoordinatesOfTheirOwnBody(bool prepared, string script, string expected) =>
        CheckScriptAsync(prepared, script + "\nprintf '[%s:%s]' \"$LINENO\" \"$x\"", expected);

    [Theory]
    [BothExecutionModes]
    public Task FunctionKeepsItsDefiningSourceAndCallerResumesItsOwn(bool prepared) =>
        CheckScriptAsync(prepared, "source fixture\n\nrun\nprintf '<%s>' \"$LINENO\"", "<3><4>",
            host => host.AddFile("/fixture", "\nrun(){\n  printf '<%s>' \"$LINENO\"\n}\n"));

    [Theory]
    [BothExecutionModes]
    public Task FirstCompleteRedirectionSetsTheSimpleCommandLine(bool prepared) =>
        CheckScriptAsync(prepared, ">\\\n out printf '<%s>' \"$LINENO\"", "",
            check: host => Assert.Equal("<2>", host.ReadFile("/out")));

    [Theory]
    [BothExecutionModes(">", "3")]
    [BothExecutionModes("> ", "2")]
    [BothExecutionModes("1>", "3")]
    public Task RedirectionLookaheadUsesTheNextLogicalCharacter(bool prepared, string redirection, string expected) =>
        CheckScriptAsync(prepared, ":\nprintf " + redirection + "\\\n out \"$LINENO\"", "",
            check: host => Assert.Equal(expected, host.ReadFile("/out")));

    [Theory]
    [BothExecutionModes]
    public Task RenderedCaptureUsesTheEndOfItsFirstOperand(bool prepared) =>
        CheckScriptAsync(prepared, ":\nx=$(printf \"one\n%s\" \"$LINENO\"); printf '%s' \"$x\"", "one\n4");

    [Theory]
    [BothExecutionModes]
    public Task MultilineArrayReaderCallbackStartsAtTheInvocationLine(bool prepared) =>
        CheckScriptAsync(prepared, """
            :
            :
            mapfile -tc1 -C 'printf "<%s>" "$LINENO"
            printf "<%s>" "$LINENO"; :' rows <input
            printf '[%s]' "$LINENO"
            """, "<3><4><3><4>[5]", host => host.AddFile("/input", "a\nb\n"));

    [Theory]
    [BothExecutionModes]
    public Task ContinuedArrayReaderOperandsKeepTheFirstElementLine(bool prepared) =>
        CheckScriptAsync(prepared, """
            :
            readarray -tc1 \
              -C 'printf "<%s>" "$LINENO"; :' rows <input
            printf '[%s]' "$LINENO"
            """, "<2><2>[4]", host => host.AddFile("/input", "a\nb\n"));

    [Theory]
    [BothExecutionModes("command \\\n mapfile \\\n -tc1 -n1", "<3>[5]")]
    [BothExecutionModes("command -p \\\n mapfile \\\n -tc1 -n1", "<2>[5]")]
    [BothExecutionModes("builtin \\\n < \\\n input \\\n mapfile -tc1 -n1", "<3>[6]")]
    [BothExecutionModes("prefix=value \\\n command \\\n mapfile -tc1 -n1", "<2>[5]")]
    public Task ArrayReaderWrapperUsesTheNextTokenAfterAnInitialWord(bool prepared, string invocation, string expected) =>
        CheckScriptAsync(prepared,
            ":\n" + invocation + " -C 'printf \"<%s>\" \"$LINENO\"; :' rows <input\nprintf '[%s]' \"$LINENO\"",
            expected, host => host.AddFile("/input", "a\n"));

    [Theory]
    [BothExecutionModes]
    public Task ArrayReaderCallbackUsesProjectedCaptureCoordinates(bool prepared) =>
        CheckScriptAsync(prepared, """
            :
            result=$(command -p \
              mapfile \
              -tc1 -C 'printf "<%s>" "$LINENO"; :' rows <input)
            printf '%s[%s]' "$result" "$LINENO"
            """, "<4>[5]", host => host.AddFile("/input", "a\n"));

    [Theory]
    [BothExecutionModes]
    public Task FunctionDefinedByArrayReaderCallbackKeepsItsDefiningLine(bool prepared) =>
        CheckScriptAsync(prepared, """
            mapfile -tc1 -n1 -C 'stashed(){
              printf "<%s>" "$LINENO"
            }; :' rows <input
            stashed
            printf '[%s]' "$LINENO"
            """, "<2>[5]", host => host.AddFile("/input", "a\n"));

    private static TestHost CreateLineNumberHost() => new LineNumberExportHost();

    private static Task CheckScriptAsync(bool prepared, string script, string expected,
        Action<TestHost>? setup = null, Action<TestHost>? check = null) =>
        CheckScriptAsync(prepared, script, expected, static () => new TestHost(), setup, check, expectedError: "");

    private static async Task CheckScriptAsync(bool prepared, string script, string expected, Func<TestHost> createHost,
        Action<TestHost>? setup, Action<TestHost>? check, string expectedError)
    {
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        await using var host = createHost();
        host.MemoryBudget = owner;
        setup?.Invoke(host);
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Equal(expectedError, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        check?.Invoke(host);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    private sealed class LineNumberExportHost : TestHost
    {
        private const string PrintEnvironment = "/usr/bin/printenv";

        public override async Task<IReadOnlyList<CommandLookupResult>> ResolveCommandsAsync(
            IReadOnlyList<string> names, ShellPath directory, IReadOnlyList<EnvironmentVariable> environment,
            CancellationToken cancellationToken)
        {
            var results = (await base.ResolveCommandsAsync(names, directory, environment, cancellationToken)).ToArray();
            for (var index = 0; index < names.Count; index++)
                if (names[index] == PrintEnvironment)
                    results[index] = new CommandLookupResult.Found(PrintEnvironment);
            return results;
        }

        public override async Task<CommandExecutionResult> RunCommandAsync(
            CommandInvocation command, CommandLaunchFailureReporting reporting, CancellationToken cancellationToken)
        {
            if (command.CommandName != PrintEnvironment)
                return await base.RunCommandAsync(command, reporting, cancellationToken);

            try
            {
                Assert.Equal("LINENO", Assert.Single(command.Arguments).ToUtf8String());
                foreach (var binding in command.Environment)
                {
                    if (binding.Name != "LINENO")
                        continue;
                    await WriteAsync(command.StdOut, binding.Value.Bytes, cancellationToken);
                    await WriteAsync(command.StdOut, "\n"u8.ToArray(), cancellationToken);
                    return new CommandExecutionResult.Completed(0);
                }
                return new CommandExecutionResult.Completed(1);
            }
            finally
            {
                foreach (var descriptor in command.DescriptorsToClose)
                    await CloseDescriptorAsync(descriptor);
            }
        }
    }
}
