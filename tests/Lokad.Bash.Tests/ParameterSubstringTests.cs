using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class ParameterSubstringTests
{
    [Theory]
    [InlineData("$name", false, "abcd")]
    [InlineData("$name", true, "abcd")]
    [InlineData("${name:1:2}", false, "bc")]
    [InlineData("${name[@]:0:1}", true, "abcd")]
    public async Task StandaloneAssignmentRetainsTheValueWithoutItsLookupName(string template, bool indexed, string expected)
    {
        Assert.Equal(await MeasureWorkspaceAsync("n"), await MeasureWorkspaceAsync("longer_binding_identifier"));

        async Task<long> MeasureWorkspaceAsync(string name)
        {
            var governor = new MemoryGovernor(64 * 1024);
            using var owner = governor.CreateScope();
            var evaluation = new Eval(Parser.Parse(string.Empty));
            evaluation.Memory.Budget = owner;
            var variables = Variables.CreateEmpty();
            var value = ShellValue.FromText("abcd");
            if (indexed)
                Assert.True(variables.TryAssignArray(name, [value], ArrayKind.Indexed));
            else
                Assert.True(variables.TrySetScalar(name, value));
            var scope = new ScopedEvaluation(evaluation, variables, default);
            var tokenizer = new Tokenizer(ShellSource.FromText(template.Replace("name", name, StringComparison.Ordinal)));
            Assert.True(tokenizer.NextToken().TryGetWordToken(out var token));
            long retained;
            using (evaluation.Memory.BeginCommand(scope))
            {
                var previous = evaluation.Memory.Workspace.Bytes;
                var result = await WordExpansion.ExpandAssignmentValueAsync(token.Word, scope);
                Assert.Equal(ShellValue.FromText(expected), result);
                retained = evaluation.Memory.Workspace.Bytes - previous;
            }
            evaluation.Memory.Finish(retainVariables: false);
            Assert.Equal(0, governor.ReservedBytes);
            return retained;
        }
    }

    [Theory]
    [InlineData("value", "0x2:8#2", "1<cd>")]
    [InlineData("value", " -4:-1", "1<cde>")]
    [InlineData("@", " +2:2", "2<><two words>")]
    [InlineData("*", "0x2:8#2", "1< two words>")]
    public async Task LiteralBoundsPreserveScalarAndPositionalSliceFields(string parameter, string bounds, string expected)
    {
        var slice = "${" + parameter + ":" + bounds + "}";
        var result = await EvaluationTestHelper.RunAsync($$"""
            unset IFS
            value=abcdef
            set -- head '' 'two words' last
            set -- "{{slice}}"
            printf '%s' "$#"; for field; do printf '<%s>' "$field"; done
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OffsetReusesTheCaptureReadWhileLocatingTheLength(bool prepared)
    {
        var capture = "$(" + string.Concat(Enumerable.Repeat(":; ", 128)) + "printf 1)";
        var lengthPeak = await MeasureBoundAsync("0:" + capture);
        var offsetPeak = await MeasureBoundAsync(capture + ":1");

        Assert.True(offsetPeak <= lengthPeak + 16 * 1024,
            $"Offset peak {offsetPeak} exceeded length peak {lengthPeak} by more than 16 KiB.");

        async Task<long> MeasureBoundAsync(string bound)
        {
            var script = "value=aaaaaa\nprintf '%s' \"${value:" + bound + "}\"\n";
            var governor = new MemoryGovernor(1024 * 1024);
            using var owner = governor.CreateScope();
            await using var host = new TestHost { MemoryBudget = owner };
            var result = prepared
                ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, owner, CancellationToken.None)
                : await host.RunAsync(script, CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("a", host.StandardOutput.TextContent);
            Assert.Empty(host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return governor.PeakBytes;
        }
    }

    [Theory]
    [InlineData("items[@]")]
    [InlineData("!ref")]
    [InlineData("@")]
    public async Task AtSliceAssignmentUsesTheReachedQuoteContext(string parameter)
    {
        var slice = "${" + parameter + ":1}";
        var result = await EvaluationTestHelper.RunAsync($$"""
            IFS=:
            items=([1]='left X' [3]='' [5]='right Y')
            declare -n ref='items[@]'
            set -- 'left X' '' 'right Y'
            joined={{slice}}
            declare quoted="{{slice}}"
            printf '<%s>' "$joined" "$quoted"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<left X  right Y><left X::right Y>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("${items[@]:2:1}", "items[@]:2:1", 5)]
    [InlineData("${items[*]:2:1}", "items[*]:2:1", 5)]
    [InlineData("${items[@]}", "items[@]", 5)]
    [InlineData("${items:2:1}", "items:2:1", null)]
    public void ShortBracedScanReturnsTheCheckedAggregateOffset(string spelling, string expectedPayload, int? expectedOpening)
    {
        var source = ShellSource.FromText(spelling);

        Assert.True(BracedParameterScanner.TryScanPlainExpansion(source, 0, out var end, out var payload, out var opening));
        Assert.Equal(source.Length - 1, end);
        Assert.Equal(expectedPayload, payload.ToUtf8String());
        Assert.Equal(expectedOpening, opening);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleIndexedSliceAssignmentsSelectPresentEntries(bool prepared)
    {
        const string script = """
            items=([2]=head [7]=$'two bytes\r' [10]='')
            first=${items[@]:3:1}
            empty=${items[@]:10:1}
            absent=${items[@]:11:1}
            declare -n alias=items
            through_alias=${alias[@]:3:1}
            alternate=${items[@]:+1:1}
            printf '<%s:%s:%s:%s:%s>' "$first" "$empty" "$absent" "$through_alias" "$alternate"
            """;
        await using var host = new TestHost();
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<two bytes\r:::two bytes\r:1:1>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Fact]
    public async Task PlainSliceAndLengthPrecedeNestedFallbackInTheSameWord()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            value=abcdef
            unset missing
            printf '<%s>\n' "${value:1:3}${#value}${missing:-$(printf reached >&2; printf tail)}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<bcd6tail>\n", result.StdOut);
        Assert.Equal("reached", result.StdErr);
    }

    [Fact]
    public async Task UnquotedStarSliceInADeclarationUsesSpacesWithEmptyIfs()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            IFS=
            items=(left '' 'right Y')
            declare joined=${items[*]:0}
            ordinary=${items[*]:0}
            declare quoted="${items[*]:0}"
            printf '<%s>' "$joined" "$ordinary" "$quoted"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<left  right Y><leftright Y><leftright Y>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task CompoundValuesChooseTheirStarSliceJoinWithEmptyIfs()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            IFS=
            items=(ab '' cd)
            indexed=([7]=${items[*]:0:3} [8]="${items[*]:0:3}")
            declare -A keyed=([plain]=${items[*]:0:3} [fallback]=${unset_value:-${items[*]:0:3}})
            unset IFS
            printf '<%s>' "${indexed[7]}" "${indexed[8]}" "${keyed[plain]}" "${keyed[fallback]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<ab  cd><abcd><abcd><ab  cd>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task IndexedSliceOperandAppliesIfsBeforeStoringOneElement()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            IFS=$': \t'
            items=('a:b x' ' ' 'y z')
            keyed=([7]=${unset_value:-${items[@]:0:3}})
            plain=([7]=${items[@]:0:3})
            IFS=
            set -- ab '' cd
            positional=([7]=${unset_value:-${*:1:3}})
            unset IFS
            printf '<%s>' "${keyed[7]}" "${#keyed[@]}" "${plain[7]}" "${positional[7]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<a b x  y z><1><a:b x: :y z><ab cd>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task IndexedNamerefSliceMeasuresTheJoinedScalarBeforeStoringIt()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            IFS=:
            items=(ab '' cd)
            declare -n reference='items[@]'
            output=([7]=${reference:1:3} [8]="${reference:1:3}")
            unset IFS
            printf '<%s>' "${output[7]}" "${output[8]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<b::><b:\u007f>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task IndexedSliceInterpretsRawQuoteBytesBeforeStoringTheValue()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            IFS=$'\177'
            items=($'a\001 b' $'\177' $'z\001')
            plain=([7]=${items[@]:0:3})
            quoted=([7]="${items[@]:0:3}")
            IFS=$'\001'
            escaped=([7]=${items[@]:0:3})
            unset IFS
            printf '<%s>' "${plain[7]}" "${quoted[7]}" "${escaped[7]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<a\u0001 bz\u0001><a\u0001 b\u007fz\u0001><a b\u0001z>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task StandaloneQuotedPositionalsKeepTheirSpellingThroughFieldSelection()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            set -- ab '' xy
            IFS=$'\177'
            short=("$@")
            braced=("${@}")
            set -- "${@}"
            unset IFS
            printf '<%s>' "${#short[@]}" "${#braced[@]}" "$#"
            printf '[%s]' "$@"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<3><6><6>[ab][][][][][xy]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task QuotedAtSliceKeepsItsOperandFieldsAndUsesTheFinalIfs()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            items=(ab '' xy)
            IFS=$'\177'
            selected=("${unset_value:-${items[@]:0:3}}")
            set -- "${items[@]:0:3}"$((IFS=2))
            unset IFS
            printf '<%s>' "${#selected[@]}" "$#"
            printf '[%s]' "${selected[0]}" "${selected[9]}" "$1"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<10><1>[ab][xy][abxy]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task QuotedStarSliceRemovesEscapesAfterTheSuffixIsAppended()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            items=($'a\001 b' $'\177' $'\001')
            IFS=$'\001'
            set -- "P${items[*]:0:3}-S"
            unset IFS
            printf '<%s>[%s]' "$#" "$1"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1>[Pa\u0001 b\u0001\u007f\u0001\u0001-S]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task IndexedQuotedAtSliceStoresOneRejoinedValue()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            items=(ab '' cd)
            IFS=$'\001'
            dest=([7]="${items[@]:0:3}")
            unset IFS
            printf '<%s>[%s]' "${#dest[@]}" "${dest[7]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1>[\u0001a\u0001b\u007f\u007f\u0001c\u0001d]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task QuotedIndirectAtConsumesTheNonWhitespaceDelimiterAfterSpace()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            set -- $'a\001 b' $'\177' $'\001'
            pointer='@'
            IFS=$': \001'
            set -- "${!pointer:1:3}"
            unset IFS
            printf '<%s>[%s][%s][%s]' "$#" "$3" "$8" "$9"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<10>[a][b][]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task IndexedDefaultOperandKeepsQuoteBytesUntilItRejoins()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            plain=(ab '' xy)
            controls=($'a\001 b' $'\177' $'z\001')
            IFS=$'\001'
            unquoted=([7]=${missing:-${controls[@]:0:3}})
            quoted=([7]=${missing:-"${plain[@]:0:3}"})
            changing=([7]=${missing:-${plain[@]:0:3}$((IFS=2))})
            IFS=$'\177'
            nested=([7]=${missing:-${other:-${plain[@]:0:3}}})
            IFS=:
            ordinary=([7]=${missing:-${plain[@]:0:3}$((IFS=2))})
            IFS=' '
            space=([7]=${missing:-${plain[@]:0:3}})
            unset IFS
            printf '[%s]' "${unquoted[7]}" "${quoted[7]}" "${changing[7]}" "${nested[7]}"
            printf '[%s]' "${ordinary[7]}" "${space[7]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[a  b \u007f z][\u007fa\u007fb\u007f\u007f\u007fx\u007fy][ab\u0001xy][ab   xy][ab::xy][ab  xy]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task UnquotedScalarNamerefSliceRemovesPairsBeforeSelectingItsBounds()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            items=(ab '' cd)
            declare -n reference='items[*]'
            IFS=$'\001'
            values=([7]=${reference:1:3} [8]=${missing:-${reference:4:2}})
            unset IFS
            printf '[%s]' "${values[7]}" "${values[8]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[bc][d]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ScalarSliceInputQuotingDependsOnTheSourceAndDestination()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            value=$'ab\001\001xy'
            array=("$value")
            declare -n element='array[0]'
            IFS=$'\001'
            simple=${value:3:2}
            reference=${element:3:2}
            declare declaration=${value:3:2}
            indexed=([1]=${value:3:2} [2]=${array[0]:3:2} [3]=${element:3:2})
            unset IFS
            printf '[%s]' "$simple" "$reference" "$declaration" "${indexed[1]}" "${indexed[2]}" "${indexed[3]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[x][xy][x][xy][x][xy]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ScalarSliceQuoteRemovalSeesTheWholeAssignmentWord()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            escape=$'\001'
            null=$'\177'
            IFS=$'\001'
            standalone=${escape:0}
            adjacent=${escape:0}${escape:0}
            selected=${missing:-${escape:0}}$null
            declare prefixed=${escape:0}
            declare quoted=${escape:0}"$null"
            IFS=$'\177'
            indexed=([7]=${escape:0}$null)
            unset IFS
            printf '[%s]' "$standalone" "$adjacent" "$selected" "$prefixed" "$quoted" "${indexed[7]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[\u0001][\u0001][\u0001][][\u0001][\u0001]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ScalarSliceUsesTheReachedIfsToQuoteItsResult()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            value=$'ab\001\001xy'
            IFS=$'\001'
            indexed=([7]=${value:1:(IFS=58,3)})
            IFS=$'\001'
            simple=${value:1:(IFS=58,3)}
            IFS=$'\001'
            later=${value:0}$((IFS=58))
            unset IFS
            printf '[%s]' "${indexed[7]}" "$simple" "$later"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[b\u0001x][b\u0001\u0001][ab\u0001xy58]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ScalarSliceArgumentsPreserveSourceAndExpansionDelimiters()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            v=$'ab\001\001 cd'
            delimiter=:
            IFS=$':\001'
            show :${v:0}:
            show $delimiter${v:0}$delimiter
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("5[][][ab][ cd][]\n3[][ab][ cd]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ArgumentSliceQuotingFollowsTheSelectedSource()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            v=$'ab\001\001cd'
            a=("$v")
            declare -n ref='a[0]'
            IFS=$'\001'
            show ${v:1:3}
            show ${a[0]:1:3}
            show ${ref:1:3}
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("2[b][c]\n2[b][]\n2[b][c]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task LaterIfsChangePreservesQuoteProvenanceForGlobbing()
    {
        var tree = EndToEndHarness.BuildTree([("/one.txt", ""), ("/two.txt", ""), ("/none.bin", "")]);
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            v=$'\001*.txt\001'
            IFS=$'\001'
            show ${v:0}
            show ${v:0}$((IFS=58))
            """, tree);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("3[][one.txt][two.txt]\n1[*.txt5]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task SliceAndAggregateOperandsRetainTheirSeparateFieldSelectionStages()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            set -- a '' '*.txt'
            a=("$@")
            v=$'\001*.txt\001'
            IFS=$'\001'
            show ${missing:-${a[@]:0:4}${v:0}}
            set -- a '' b
            a=("$@")
            v=$'c\001\001d\177'
            IFS=$'\177'
            show ${missing:-"${a[@]:0:4}"${v:0}}
            IFS=$'\001'
            show ${a[@]:0:4}"${v:0}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1[a  *.txt *.txt]\n10[a][][][][][][][][][bc\u0001\u0001d]\n9[a][][b][c][][][][][d\u007f]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task UnquotedAggregateSlicesRemoveQuoteBytesWhenSelectingFields()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            a=($'a\001 b' '' $'\177z')
            IFS=$' \001:'
            show ${a[@]:0:3}
            IFS=$'\177'
            show ${none:-${a[@]:0:3}}
            show ${none:-${a[*]:0:3}}
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("3[a][b][z]\n3[a\u0001 b ][ ][ z]\n4[a\u0001 b][][][z]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task SelectedIndirectPositionalAtChoosesFieldsBeforeRejoining()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            set -- $'a\001 b' '' $'\177z'
            at=@ star='*'
            IFS=$'\177'
            show ${none:-${!at:1:3}}
            show ${none:-${!star:1:3}}
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1[a\u0001 b   z]\n2[a\u0001 b  ][z]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task AggregateNamerefSliceBoundsReadTheReachedOperandQuoting()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            a=($'a\001 b' '' $'\177z')
            declare -n ra='a[@]' rs='a[*]'
            IFS=$'\001'
            show ${none:-${ra:0:3}}
            IFS=$'\177'
            show ${none:-${ra:0:3}}
            IFS=$'\001'
            show ${rs:0:3}$((IFS=58))
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("2[][a]\n1[\u0001a\u0001]\n2[a ][]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task UnquotedSlicesKeepTheirJoinWhenAnEmptyIfsChanges()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            set -- $'a\001 b' '' $'\177z'
            a=("$@")
            IFS=
            IFS[256]=separator
            show ${a[@]:0:3}$((IFS[383]=7))
            unset IFS
            IFS=
            IFS[256]=separator
            show ${*:1:3}$((IFS[383]=7))
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("6[a][][][ b  ][][z7]\n3[a\u0001][b][\u007fz7]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task EmptyScalarIfsKeepsAnIndirectSliceTogetherInAnIndexedInitializer()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            a=($'\001' $'p\177B' '' $'\177' $'\011')
            declare -n ref='a[@]'
            IFS=
            out=(${!ref:0})
            show "${out[@]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1[\u0001 p\u007fB  \u007f \t]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ArithmeticPromotionRetainsTheSliceJoinBeforeAndDuringTheContainingWord()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            a=('a b' '' 'z')
            IFS=:
            ((IFS[318]=7))
            show ${a[@]:0:3}7
            unset IFS
            IFS=' :'
            show ${a[*]:0:3}$((IFS[383]=7))
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1[a b::z7]\n1[a b  z7]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ArithmeticPromotionKeepsAnExplicitlyEmptyJoin()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            a=($'a\001 b' '' $'\177z')
            IFS=
            ((IFS[383]=7))
            set -- ${a[@]:0:3}7
            printf '%s' "$#"
            printf '[%s]' "$@"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1[a\u0001 b\u007fz7]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ArithmeticPromotionFromUnsetIfsKeepsDefaultFieldSplitting()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            a=('a b' '' 'c')
            unset IFS
            set -- $((IFS[383]=7))${a[@]:0:3}
            printf '%s' "$#"
            printf '[%s]' "$@"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("3[7a][b][c]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task SelectedAtSlicesSplitOnOrdinarySeparatorsBeforeRejoining()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            show() { printf '%s' "$#"; printf '[%s]' "$@"; printf '\n'; }
            set -- 'a b:c' '' 'd:e'
            a=("$@")
            at=@
            IFS=:
            show ${none:-${a[@]:0:3}}
            show ${none:-${!at:1:3}}
            IFS=': '
            show ${none:-${a[@]:0:3}}
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1[a b c  d e]\n1[a b c  d e]\n6[a][b][c][][d][e]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [BothExecutionModes("((IFS[383]=7))\nset -- ${*:1:3}", "2[a][bz]")]
    [BothExecutionModes("((IFS[383]=7))\nset -- \"7${*:1:3}\"", "1[7a bz]")]
    [BothExecutionModes("set -- \"$((IFS[383]=7))\"${*:1:3}", "2[7a][bz]")]
    [BothExecutionModes("set -- $((IFS[383]=7))${*:1:3}", "1[7a bz]")]
    public async Task DirectStarSlicesSelectFieldsAtTheReachedPromotionPhase(
        bool prepared, string command, string expected)
    {
        var script = $$"""
            set -- 'a b' '' 'z'
            IFS=
            {{command}}
            printf '%s:' "${IFS[383]}"
            unset IFS; printf '%s' "$#"; for v; do printf '[%s]' "$v"; done; printf '\n'
            """;
        var memory = new MemoryGovernor(1024 * 1024);
        using var owner = memory.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("7:" + expected + "\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Fact]
    public async Task LaterArithmeticPromotionSuppressesTheIndirectSliceSpaceSplit()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            set -- $'a\001 b' '' $'\177z'
            at=@
            IFS=
            set -- ${!at:1:3}$((IFS[383]=7))
            unset IFS
            printf '%s' "$#"
            printf '[%s]' "$@"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1[a b  z7]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task SelectedArithmeticPrefixExposesQuoteBytesInAnArraySlice()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            set -- $'a\001 b' '' $'\177z'
            a=("$@"); yes=y
            IFS=$'\177'
            set -- ${yes:+$((IFS[383]=7))}${a[@]:0:3}
            unset IFS; printf '%s' "$#"; for v; do printf '[%s]' "$v"; done; printf '\n'
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1[7a bz]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ArithmeticIfsRefreshSplitsRetainedIndirectSliceBytes()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            set -- $'a\001 b' '' $'\177z'
            star='*'
            IFS=
            ((IFS[383]=7))
            set -- ${!star:1:3}$((IFS=58))
            unset IFS; printf '%s' "$#"; for v; do printf '[%s]' "$v"; done; printf '\n'
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("3[a][ b  ][z58]\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [BothExecutionModes("", "257", "IFS=58", "5[a][][ b\u007fz][5][8]\n")]
    [BothExecutionModes(":", "383", "IFS=58", "7[a][][ b][][z][5][8]\n")]
    [BothExecutionModes("", "257", "58", "1[a\u0001 b\u007fz58]\n")]
    public async Task QuotedArithmeticSuffixUsesTheReachedSeparatorsForScalarSliceSpaces(
        bool prepared, string initialIfs, string index, string suffix, string expected)
    {
        var script = $$"""
            value=$'a\001 b\177z'
            IFS={{initialIfs}}
            ((IFS[{{index}}]=7))
            set -- ${value:0:8}"$(({{suffix}}))"
            unset IFS
            printf '%s' "$#"; for item; do printf '[%s]' "$item"; done; printf '\n'
            """;

        await using var host = new TestHost();
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task AssociativeSliceBoundsFollowTheFixedBashProfile()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            v=$'ab\001\001cd'
            list=("$v")
            declare -n ref='list[0]'
            IFS=$'\001'
            declare -A named=([scalar]=${v:3:2} [member]=${list[0]:3:2} [alias]=${ref:3:2})
            declare -A pairs=(k ${v:3:2})
            declare -A direct
            direct=([k]=${v:3:2})
            direct+=([k]+=${ref:3:2})
            unset IFS
            printf '[%s]' "${named[scalar]}" "${named[member]}" "${named[alias]}" "${pairs[k]}" "${direct[k]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[cd][c][cd][cd][cdcd]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task AssociativeDeclarationsCompactQuotePairsAfterAssemblingTheSliceWord()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            v=$'\001'
            q=$'\177\001'
            IFS=$'\001'
            declare -A keyed=([k]=${v:0}"$q")
            declare -A paired=(k ${missing:-${v:0}}"$q")
            declare -A assigned
            assigned=([k]=${v:0}"$q")
            unset IFS
            printf '[%s]' "${keyed[k]}" "${paired[k]}" "${assigned[k]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[\u0001][\u0001][\u0001\u0001]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task AssociativeInitializerKeysUseTheSliceQuoteStages()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            v=$'a\001\001b'
            a=("$v")
            IFS=$'\001'
            declare -A written
            written=([key${v:0:5}]=payload)
            declare -A quoted=(["key${v:0:5}"]=payload)
            declare -A paired=(key${a[0]:0:5} payload)
            unset IFS
            printf '[%s]' "${!written[@]}" "${!quoted[@]}" "${!paired[@]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[keyab][keya\u0001b][keya\u0001b]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task AssociativeQuotedValuesRemovePairsAcrossAdjacentSegments()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            escape=$'\001'
            pair=$'a\001\177b\001\001'
            IFS=$'\001'
            declare -A first=([adjacent]="$escape""$escape" [value]="${pair:0}")
            declare -A direct
            direct=([adjacent]="$escape""$escape")
            IFS=$'\001\177'
            declare -A second=([value]="${pair:0}")
            unset IFS
            printf '[%s]' "${first[adjacent]}" "${first[value]}" "${second[value]}" "${direct[adjacent]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[\u0001][a\u0001\u007fb\u0001][a\u007fb\u0001][\u0001\u0001]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("@")]
    [InlineData("*")]
    public async Task IndirectPositionalSliceSplitsSpacesInArgumentsAndCompoundElements(string selection)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            IFS=
            set -- 'a b' '' 'c d'
            pointer='{{selection}}'
            printf '[%s]' ${!pointer:1:3}
            items=(${!pointer:1:3})
            printf '|%s|' "${items[@]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[a][b][c][d]|a||b||c||d|", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task StarSliceAssignmentRemovesQuoteBytesAcrossTheSelectedJoin()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            IFS=:
            items=($'alpha\001' $'\001\177' $'p\177q' $'\001')
            joined=${items[*]:0:3}
            single=${items[*]:3:1}
            dropped=${items[*]:0:1}
            printf '[%s]' "$joined" "$single" "$dropped"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[alpha:\u007f:pq][\u0001][alpha]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("001", "abcd\u007f e f\u0001  q", "abcd\u007f ef\u0001  q")]
    [InlineData("177", "ab\u0001cd e f\u0001 \u0001 q", "ab\u0001cd ef\u0001 \u0001 q")]
    public async Task SliceAssignmentUsesIfsToProtectTheOtherQuoteByte(string octal, string at, string star)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            IFS=$'\{{octal}}'
            items=($'ab\001cd\177 e' $'f\001\177 \001 q')
            value=${items[@]:0:2}
            declare declared=${items[*]:0:2}
            printf '<%s>' "$value" "$declared"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<{at}><{star}>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("@")]
    [InlineData("*")]
    public async Task IndirectPositionalSliceKeepsEscapedSpacesAndEmptyFields(string selection)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            IFS=
            set -- $'a\001 b' $'\177' $'\001'
            pointer='{{selection}}'
            printf '[%s]' ${!pointer:1:3}
            printf '|%s|' x${!pointer:3:1}y
            value=${!pointer:3:1}
            declare declared=${!pointer:3:1}
            printf '<%s>' "$value" "$declared"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[a b][][\u0001]|xy|<\u0001><>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData(":", "a\u0001\u0001 ")]
    [InlineData("", "a\u0001 \u0001")]
    public async Task ScalarNamerefSliceSelectsTheProtectedSpelling(string ifs, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            IFS='{{ifs}}'
            items=($'a\001 b' $'p\177q')
            declare -n reference='items[@]'
            value=${reference:1:4}
            declare declared=${reference:1:4}
            printf '<%s>' "$value" "$declared"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<{expected}><{expected}>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ScalarNamerefSliceUsesTheQuoteDelimiterInIfs()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            IFS=$'\001'
            items=($'\177' $'\001')
            declare -n reference='items[@]'
            value=${reference:1:2}
            declare declared=${reference:1:2}
            single=${reference:2:1}
            declare declared_single=${reference:2:1}
            printf '<%s>' "$value" "$declared" "$single" "$declared_single"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("< >< ><\u0001><>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task IndirectAtSliceSeparatesAnEmptyRangeFromASelectedEmptyField()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            IFS=:
            set -- one '' two
            pointer='@'
            show() { printf '<%s>' "$#"; for arg; do printf '[%s]' "$arg"; done; }
            show "${!pointer:2:0}"
            show "${!pointer:2:1}"
            items=([2]='' [4]=two)
            declare -n ref='items[@]'
            show "${!ref:2:1}" "${!ref:2:2}"
            scalar=''
            pointer='scalar[@]'
            show "${!pointer:0:1}" "${!pointer:1:1}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<0><1>[]<2>[][\u007f:two]<1>[]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task IndirectSliceSelectsTheSeparatorAfterTheBoundChangesIfs()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            IFS=
            set -- 'a2b x' '' tail
            pointer='@'
            show() { printf '<%s>' "$#"; for arg; do printf '[%s]' "$arg"; done; }
            show "${!pointer:(IFS=2,1):2}"
            printf 'ifs=[%s]' "$IFS"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1>[a2b x ]ifs=[2]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("@", "<0>")]
    [InlineData("*", "<1>[]")]
    public async Task AnIndirectPositionalSliceWithNoArgumentsSkipsItsBounds(string selection, string indirect)
    {
        await using var host = new TestHost();
        var result = await EndToEndHarness.RunScriptAsync($$"""
            BASH_ARGV0=entry
            set --
            IFS=:
            pointer='{{selection}}'
            show() { printf '<%s>' "$#"; for arg; do printf '[%s]' "$arg"; done; }
            show "${!pointer:$(printf offset >indirect; printf 0):1}"
            show "${@:$(printf direct >seen; printf 0):1}"
            """, host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(indirect + "<1>[entry]", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.False(host.FileExists("/indirect"));
        Assert.Equal("direct", host.ReadFile("/seen"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ScalarLengthAndSlicesKeepCharacterBoundariesAcrossAsciiBlocks()
    {
        var result = await EvaluationTestHelper.RunBytesAsync($$"""
            v='{{new string('x', 4095)}}'$'\u03bb\377\U0001f642''{{new string('z', 4097)}}'
            printf '%s|%s|%s|%s|%s|%s' "${#v}" "${v:4095:3}" "${v:4096:1}" "${v: -4100:3}" "${v: -4098:1}" "${v:4094: -4096}"
            """);

        byte[] expected = [.. "8195|λ"u8, 0xff, .. "🙂|"u8, 0xff, .. "|λ"u8, 0xff, .. "🙂|🙂|xλ"u8, 0xff, .. "🙂z"u8];
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task EmptySubstringOffsetTerminatesATestedCommandWithErrexit()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            v=abc; set -e
            if printf 'value=<%s>' "${v:}"; then printf branch; fi
            printf after
            """, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal("line 2: ${v:}: bad substitution\n", host.StandardError.TextContent);
    }

    [Fact]
    public async Task EmptySubstringOffsetPublishesFailureBeforeExitAction()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            v=abc; set -e
            trap 'printf "exit=<%s> pipeline=<%s>" "$?" "$PIPESTATUS"' EXIT
            printf 'value=<%s>' "${v:}"
            printf after
            """, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("exit=<1> pipeline=<1>", host.StandardOutput.TextContent);
        Assert.Equal("line 3: ${v:}: bad substitution\n", host.StandardError.TextContent);
    }

    [Fact]
    public async Task EmptySubstringOffsetInASourcedHereDocumentKeepsBodySpellingAndRecovers()
    {
        await using var host = new TestHost();
        host.AddFile("/body", "read value <<EOF\n${v:}\nEOF\nprintf 'inner=<%s>' \"$?\"\n");
        var result = await host.RunAsync("v=abc; source ./body 2>diagnostic\nprintf 'after=<%s>' \"$?\"\n",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("inner=<1>after=<0>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("./body: line 1: ${v:}\n: bad substitution\n", host.ReadFile("/diagnostic"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("set -- dropped '' $'\\377' tail; shift; printf '<%s>' \"${@:1:2}\"", "3C3E3CFF3E")]
    [InlineData("set -- dropped '' tail; shift; IFS=:; printf '<%s>' \"${*: -2:2}\"", "3C3A7461696C3E")]
    [InlineData("set -- value; f(){ printf '<%s>' \"$#\"; }; f \"${@:0:0}\"; f \"${@:0:1}\"; f \"${@:2:1}\"",
        "3C303E3C313E3C303E")]
    public async Task PositionalSliceUsesTheShiftedWindowAndArity(string script, string expected)
    {
        await using var host = new TestHost();
        var result = await EndToEndHarness.RunScriptAsync(script, host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, Convert.ToHexString(host.StandardOutput.Content.Span));
        Assert.Empty(result.StdErr);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("declare -A a=([z]=last); printf '<%s>' \"${a[@]:1:${a[a]:=2}}\"", "<2><last>")]
    [InlineData("declare -A a=([z]=last [a]=first [m]=middle); unset 'a[a]'; declare -n b=a; printf '<%s>' \"${b[@]:2:1}\"", "<last>")]
    public async Task AssociativeSliceUsesByteOrdinalsAfterEntryChanges(string script, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("declare -A a=([key]=value); show left \"${a[@]:1:0}\" right", "[3]<left><value><right>")]
    [InlineData("declare -A a=([key]=''); show \"${a[@]: -1:0}\"", "[1]<>")]
    [InlineData("declare -A a=([key]=value); i=1; j=0; show \"${a[*]:i++:j++}\" \"$i\" \"$j\"", "[3]<value><2><1>")]
    [InlineData("declare -A a=([key]='two words'); show ${a[@]:0:0}", "[2]<two><words>")]
    [InlineData("declare -A a=([key]=value); i=0; show \"${a[@]:2:i++}\" \"$i\"", "[1]<0>")]
    [InlineData("a=(value); set -- value; show \"${a[@]:1:0}\" \"${@:1:0}\"", "[0]")]
    public async Task ZeroLengthAssociativeSliceIncludesTheReachedEntry(string body, string expected)
    {
        const string Show = "show(){ printf '[%s]' \"$#\"; for field; do printf '<%s>' \"$field\"; done; }\n";
        var result = await EvaluationTestHelper.RunAsync(Show + body);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("x=abc; a=(1 2); eval 'printf \"%s\" \"${x:${a[@]:0:2}:1}\"'; printf 'after:%s' \"$?\"", "after:1", "line 1: x: 1 2: syntax error in expression (error token is \"2\")\n")]
    [InlineData("x=abc; a=(1 2); eval 'printf \"%s\" \"${x:0:${a[@]:0:2}}\"'; printf 'after:%s' \"$?\"", "after:1", "line 1: x: 1 2: syntax error in expression (error token is \"2\")\n")]
    [InlineData("x=abc; set -- 1 2; eval 'printf \"%s\" \"${x:${@:1:2}:1}\"'; printf 'after:%s' \"$?\"", "after:1", "line 1: x: 1 2: syntax error in expression (error token is \"2\")\n")]
    [InlineData("a=(1 2); eval 'printf \"%s\" \"$((${a[@]:0:2}))\"'; printf 'after:%s' \"$?\"", "after:1", "line 1: 1 2: syntax error in expression (error token is \"2\")\n")]
    [InlineData("x=abc; a=('' 1); printf '<%s>' \"${x:${a[@]:0:2}:1}\"", "<b>", "")]
    [InlineData("x=abc; a=(1 2); IFS=:; eval 'printf \"%s\" \"${x:${a[@]:0:2}:1}\"'; printf 'after:%s' \"$?\"", "after:1", "line 1: x: 1 2: syntax error in expression (error token is \"2\")\n")]
    [InlineData("x=abc; eval \"printf '%s' \\\"\\${x:1:'2'}\\\"\"; printf 'after:%s' \"$?\"", "after:1", "line 1: x: '2': syntax error: operand expected (error token is \"'2'\")\n")]
    [InlineData("x=abc; eval 'printf \"%s\" \"${x:1:\\2}\"'; printf 'after:%s' \"$?\"", "after:1", "line 1: x: \\2: syntax error: operand expected (error token is \"\\2\")\n")]
    [InlineData("x=abc; printf '<%s>' \"${x:1:\"2\"}\"", "<bc>", "")]
    [InlineData("printf '<%s>' \"$((\"2\"))\"", "<2>", "")]
    [InlineData("eval \"printf '%s' \\\"\\$(('2'))\\\"\"; printf 'after:%s' \"$?\"", "after:1", "line 1: '2': syntax error: operand expected (error token is \"'2'\")\n")]
    [InlineData("x=abc; printf '<%s>' \"${x:~0:1}\"", "<c>", "")]
    [InlineData("x=abcdef; a=(1 1); IFS=+; printf '<%s>' \"${x:${a[*]:0:2}:1}\"", "<c>", "")]
    [InlineData("x=abc; printf '<%s>' \"${x:1:$'2'}\"", "<bc>", "")]
    [InlineData("x=abc; n=21; printf '<%s>|<%s>|<%s>' \"$((${n#'2'}))\" \"${x:${n#'2'}:1}\" \"${x:0:${n#'2'}}\"", "<1>|<b>|<a>", "")]
    [InlineData("x=abc; n=21; printf '<%s>|<%s>|<%s>' \"$((${n##'2'}))\" \"${x:${n##'2'}:1}\" \"${x:0:${n##'2'}}\"", "<1>|<b>|<a>", "")]
    [InlineData("x=abc; n=12; printf '<%s>|<%s>|<%s>' \"$((${n%'2'}))\" \"${x:${n%'2'}:1}\" \"${x:0:${n%'2'}}\"", "<1>|<b>|<a>", "")]
    [InlineData("x=abc; n=12; printf '<%s>|<%s>|<%s>' \"$((${n%%'2'}))\" \"${x:${n%%'2'}:1}\" \"${x:0:${n%%'2'}}\"", "<1>|<b>|<a>", "")]
    [InlineData("x=abc; n=21; printf '<%s>' \"${x:${n#'$(printf BAD >&2; printf 2)'}:1}\"", "<>", "")]
    [InlineData("n=21; printf '<%s>' \"$((${n#'$(printf BAD >&2; printf 2)'}))\"", "<21>", "")]
    [InlineData("x=abc; n=21; unset p; printf '<%s>' \"${x:${n#${p:-'2'}}:1}\"", "<b>", "")]
    [InlineData("x=abc; n=21; printf '<%s>' \"${x:${n#\\2}:1}\"", "<b>", "")]
    [InlineData("x=abc; n=21; printf '<%s>' \"${x:${n#$(printf 2)}:$(printf length >&2; printf 1)}\"", "<b>", "length")]
    [InlineData("x=abc; n=21; printf '<%s>' \"${x:${n#'2'}:$(printf length >&2; printf 1)}\"", "<b>", "length")]
    [InlineData("x=abc; n=21; printf '<%s>' \"${x:${n#$((1+1))}:1}\"", "<b>", "")]
    public async Task ArithmeticOperandsRetainFieldsAndSyntax(string script, string output, string error)
    {
        var result = await EvaluationTestHelper.RunAsync(script);
        Assert.Equal(output, result.StdOut);
        Assert.Equal(error, result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("${x:$n:1}", "783A20FF", 0)]
    [InlineData("${x:0:$n}", "783A20FF", 0)]
    [InlineData("$(($n))", "FF", 0)]
    [InlineData("${x:i++,$n:1}", "783A20692B2B2CFF", 1)]
    [InlineData("${x:0:i++,$n}", "783A20692B2B2CFF", 1)]
    [InlineData("$((i++,$n))", "692B2B2CFF", 1)]
    public async Task MalformedArithmeticBytesReportRecoverableErrors(string operand, string expressionHex, int writes)
    {
        var result = await EndToEndHarness.RunScriptBytesAsync(
            "x=abc; n=$'\\377'; i=0; eval 'printf bad\"" + operand + "\"'; printf 'after:%s:%s' \"$?\" \"$i\"",
            EndToEndHarness.BuildTree([]));

        Assert.Equal("after:1:" + writes, System.Text.Encoding.UTF8.GetString(result.StdOut));
        Assert.Equal(0, result.ExitCode);
        byte[] expected = [.. "line 1: "u8, .. Convert.FromHexString(expressionHex), .. ": syntax error: operand expected (error token is \""u8,
            0xff, .. "\")\n"u8];
        Assert.Equal(expected, result.StdErr);
    }

    [Theory]
    [InlineData("${files[@]:1}", "</two words>\n</three>\n")]
    [InlineData("${files[@]:1:1}", "</two words>\n")]
    [InlineData("${files[@]}", "</one>\n</two words>\n</three>\n")]
    public async Task ArraySliceRetainsFilenameArguments(string expansion, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(
            "files=(/one '/two words' /three); for f in \"" + expansion + "\"; do printf '<%s>\\n' \"$f\"; done");

        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("a=([2]=abcdef); p='a[i++]'; i=2; printf '<%s>\\n' \"${!p:1:3}\" \"$i\"\n", "<>\n<4>\n", "", 0)]
    [InlineData("a=([2]=abcdef [3]=uvwxyz); p='a[i++]'; i=2; printf '<%s>\\n' \"${!p:1:3}\" \"$i\"\n", "<vwx>\n<4>\n", "", 0)]
    [InlineData("a=([2]=abcdef [3]=uvwxyz [4]=MNOPQR); p='a[i++]'; i=2; printf '<%s>\\n' \"${!p:i++:2}\" \"$i\"\n", "<yz>\n<5>\n", "", 0)]
    [InlineData("a=([3]=uvwxyz); p='a[i++]'; i=2; j=0; printf '<%s>\\n' \"${!p:j++:2}\" \"$i\" \"$j\"\n", "<>\n<3>\n<0>\n", "", 0)]
    [InlineData("a=([2]='' [3]=uvwxyz); p='a[i++]'; i=2; printf '<%s>|%s' \"${!p:1:3}\" \"$i\"", "<vwx>|4", "", 0)]
    [InlineData("a=([2]=abcdef [3]=uvwxyz); p='a[i++]'; i=2; printf '<%s>|%s' \"${!p:99:$(printf bad >&2; printf 1)}\" \"$i\"", "<>|4", "", 0)]
    [InlineData("a=(abc def); p='a[$(printf selected >&2; printf 0)]'; printf '<%s>' \"${!p:$(printf offset >&2; printf 1):$(printf length >&2; printf 1)}\"", "<b>", "selectedselectedoffsetlength", 0)]
    [InlineData("a=(abc def); p='a[i++]'; i=0; eval 'printf \"%s\" \"${!p:}\"'; printf 'after:%s' \"$i\"", "after:1", "line 1: ${!p:}: bad substitution\n", 0)]
    [InlineData("a=([2]=abcdef [3]=uvwxyz); i=2; printf '<%s>\\n' \"${a[i++]:i++:2}\" \"$i\"\n", "<de>\n<4>\n", "", 0)]
    [InlineData("a=([2]=abcdef [3]=uvwxyz); i=2; declare -n p='a[i++]'; printf '<%s>|%s' \"${p:1:3}\" \"$i\"", "<bcd>|3", "", 0)]
    [InlineData("a=(abcdef uvwxyz); i=0; declare -n r='a[i++]'; declare -n q=r; p=q; printf '<%s>|%s' \"${!p:1:2}\" \"$i\"", "<bc>|1", "", 0)]
    [InlineData("a=(abcdef uvwxyz); i=0; declare -n r='a[i++]'; p=(r); printf '<%s>|%s' \"${!p[@]:1:2}\" \"$i\"", "<bc>|1", "", 0)]
    [InlineData("a=(abcdef uvwxyz); i=0; declare -n r='a[i++]'; p=r; printf '<%s>|%s' \"${!p:i++:i++}\" \"$i\"", "<bc>|3", "", 0)]
    [InlineData("a=(abcdef uvwxyz); i=0; declare -n r=a; p='r[i++]'; printf '<%s>|%s' \"${!p:1:2}\" \"$i\"", "<vw>|2", "", 0)]
    [InlineData("a=([5]=five); printf '<%s>\\n' \"${a[@]:${a[2]:=2}:2}\"; printf 'all=<%s>\\n' \"${a[@]}\"\n", "<2>\n<five>\nall=<2>\nall=<five>\n", "", 0)]
    [InlineData("a=([5]=five); printf '<%s>\\n' \"${a[@]:2:${a[2]:=2}}\"; printf 'all=<%s>\\n' \"${a[@]}\"\n", "<2>\n<five>\nall=<2>\nall=<five>\n", "", 0)]
    [InlineData("a=([2]=two); printf '<%s>\\n' \"${a[@]:${a[9]:=-1}:1}\"; printf 'all=<%s>\\n' \"${a[@]}\"\n", "<-1>\nall=<two>\nall=<-1>\n", "", 0)]
    [InlineData("a=([2]=two); printf '<%s>\\n' \"${a[@]: -1:${a[9]:=1}}\"; printf 'all=<%s>\\n' \"${a[@]}\"\n", "<two>\nall=<two>\nall=<1>\n", "", 0)]
    [InlineData("a=([2]=two [5]=five [9]=nine); p='a[@]'; printf '<%s>\\n' \"${!p:3:1}\"\n", "<five>\n", "", 0)]
    [InlineData("a=([2]=two [5]=five); i=0; printf '<%s>\\n' \"${!a[@]:i++:$(printf bad >&2; printf 2)}\"; printf after\n", "", "line 1: two five: invalid variable name\n", 1)]
    [InlineData("files=([2]=/two [5]='/five words' [9]=/nine); for f in \"${files[@]:3:1}\"; do printf '<%s>\\n' \"$f\"; done", "</five words>\n", "", 0)]
    [InlineData("a=([2]='' [9]=last); for f in \"${a[@]:2:1}\"; do printf '<%s>' \"$f\"; done", "<>", "", 0)]
    [InlineData("x=abc; eval 'printf \"${x:}\"'; printf 'after:%s' \"$?\"", "after:1", "line 1: ${x:}: bad substitution\n", 0)]
    [InlineData("a=([2]=two [5]=five [9]=nine); printf '<%s>\\n' \"${a[@]:3:1}\" \"${a[@]:3:2}\" \"${a[@]:6}\" \"${a[@]:0:2}\"\n", "<five>\n<five>\n<nine>\n<nine>\n<two>\n<five>\n", "", 0)]
    [InlineData("a=([2]=two [5]=five [9]=nine); printf '<%s>\\n' \"${a[@]: -1}\" \"${a[@]: -5:2}\" \"${a[@]: -11:2}\"\n", "<nine>\n<five>\n<nine>\n", "", 0)]
    [InlineData("a=([2]=two [5]=five); printf '<%s>\\n' \"${a[@]:2:-1}\"; printf after\n", "", "line 1: -1: substring expression < 0\n", 1)]
    [InlineData("unset a; i=0; printf '<%s>\\n' \"${a[@]:i++:i++}\" \"$i\"; a=(); printf '<%s>\\n' \"${a[@]:i++:i++}\" \"$i\"\n", "<0>\n<0>\n", "", 0)]
    [InlineData("a=([2]=two [5]=five); i=0; printf '<%s>\\n' \"${a[@]:6:i++}\" \"$i\" \"${a[@]:99:i++}\" \"$i\" \"${a[@]: -99:i++}\" \"$i\"\n", "<0>\n<0>\n<0>\n", "", 0)]
    [InlineData("a=([2]=two [5]=five); printf '<%s>\\n' \"${a[@]:6:-1}\"; printf after\n", "<>\nafter", "", 0)]
    [InlineData("set -- one two three; printf '<%s>\\n' \"${@:1:2}\" \"${@:2}\" \"${@:4}\"\n", "<one>\n<two>\n<two>\n<three>\n", "", 0)]
    [InlineData("set -- one two; printf '<%s>\\n' \"${@:1:-1}\"; printf after\n", "", "line 1: -1: substring expression < 0\n", 1)]
    [InlineData("set -- one two; i=0; printf '<%s>\\n' \"${@:3:i++}\" \"$i\" \"${@:99:i++}\" \"$i\" \"${@: -99:i++}\" \"$i\"\n", "<1>\n<1>\n<1>\n", "", 0)]
    [InlineData("set -- 'a b' '' c; IFS=:; f(){ printf 'n=%s\\n' \"$#\"; printf '<%s>\\n' \"$@\"; }; f \"${*:2:2}\"; f \"${@:2:2}\"\n", "n=1\n<:c>\nn=2\n<>\n<c>\n", "", 0)]
    [InlineData("x=abcdef; printf '<%s>\\n' \"${x[@]:0:1}\" \"${x[@]:1:1}\" \"${x[@]: -1:1}\" \"${x[@]: -2:1}\"\n", "<a>\n<b>\n<f>\n<e>\n", "", 0)]
    [InlineData("a=([2]=two [5]=five); declare -n p=a; printf '<%s>\\n' \"${p[@]:3:1}\"\n", "<five>\n", "", 0)]
    [InlineData("a=([9223372036854775807]=last); printf '<%s>\\n' \"${a[@]: -1:1}\" \"${a[@]:9223372036854775807:1}\"\n", "<last>\n<last>\n", "", 0)]
    [InlineData("x=abcdef; printf '<%s>\\n' \"${x:2}\" \"${x:1:3}\" \"${x: -2}\" \"${x:1:-1}\"\n", "<cdef>\n<bcd>\n<ef>\n<bcde>\n", "", 0)]
    [InlineData("x=abcdef; i=1; printf '<%s>\\n' \"${x:i++:i++}\" \"$i\"\n", "<bc>\n<3>\n", "", 0)]
    [InlineData("unset x; i=1; printf '<%s>\\n' \"${x:$(printf effect >&2; printf 1):i++}\" \"$i\"\n", "<>\n<1>\n", "", 0)]
    [InlineData("x=abcdef; printf '<%s>\\n' \"${x:1?2:3:2}\" \"${x:(1?2:3):2}\"\n", "<cd>\n<cd>\n", "", 0)]
    [InlineData("x=abc; i=0; printf '<%s>\\n' \"${x:99:i++}\" \"$i\" \"${x: -99:i++}\" \"$i\"\n", "<>\n<0>\n<>\n<0>\n", "", 0)]
    [InlineData("x=abc; printf '<%s>\\n' \"${x:2:-2}\"; printf after\n", "", "line 1: -2: substring expression < 0\n", 1)]
    [InlineData("a=(abcdef); printf '%s' \"${a[0]:1:3}\"", "bcd", "", 0)]
    [InlineData("a=(); a[2]=''; a[9]=last; for f in \"${a[@]:2:1}\"; do printf '<%s>' \"$f\"; done", "<>", "", 0)]
    [InlineData("a=(); a[2]=''; a[9]=last; for f in \"${a[@]:2:0}\"; do printf bad; done", "", "", 0)]
    [InlineData("a=('a b' '' c); IFS=:; printf '<%s>' \"${a[*]:1:2}\"", "<:c>", "", 0)]
    [InlineData("x=abc; eval 'printf bad\"${x:1/0}\"'; printf '%s' \"$?\"", "1", "line 1: x: 1/0: division by 0 (error token is \"0\")\n", 0)]
    [InlineData("x=abc; eval 'printf bad\"${x:2:-2}\"'; printf '%s' \"$?\"", "1", "line 1: -2: substring expression < 0\n", 0)]
    [InlineData("a=(a b c); i=0; eval 'printf \"${a[@]:i++:1/0}\"'; printf '%s:%s' \"$?\" \"$i\"", "1:1", "line 1: a[@]: 1/0: division by 0 (error token is \"0\")\n", 0)]
    [InlineData("a=([2]='a b' [5]='' [9]=c); IFS=:; f(){ printf 'n=%s\\n' \"$#\"; printf '<%s>\\n' \"$@\"; }; f \"${a[*]:3:2}\"; f \"${a[@]:3:2}\"\n", "n=1\n<:c>\nn=2\n<>\n<c>\n", "", 0)]
    [InlineData("a=([2]=two [5]=''); f(){ printf 'n=%s\\n' \"$#\"; printf '<%s>\\n' \"$@\"; }; f \"${a[@]:6}\"; f \"${a[*]:6}\"; f \"${a[@]:5:0}\"; f \"${a[@]:5:1}\"\n", "n=0\n<>\nn=1\n<>\nn=0\n<>\nn=1\n<>\n", "", 0)]
    [InlineData("set -- one two; f(){ printf 'n=%s\\n' \"$#\"; [ \"$1\" = \"$0\" ] && printf zero; }; f \"${@:0:1}\"; printf '\\n'; f \"${@:0:2}\"\n", "n=1\nzero\nn=2\nzero", "", 0)]
    [InlineData("a=([2]='' [9]=last); f(){ printf 'n=%s\\n' \"$#\"; printf '<%s>\\n' \"$@\"; }; f pre\"${a[@]:3:0}\"post; f pre\"${a[@]:2:1}\"post\n", "n=1\n<prepost>\nn=1\n<prepost>\n", "", 0)]
    [InlineData("a=([2]=two); printf '<%s>\\n' \"${a[@]:3:${a[9]:=1}}\"; printf 'all=<%s>\\n' \"${a[@]}\"\n", "<>\nall=<two>\n", "", 0)]
    [InlineData("a=([2]=two [9]=nine); i=0; printf '<%s>\\n' \"${a[@]:3:i++}\" \"$i\"; printf '<%s>\\n' \"${a[@]:3:-1}\"; printf after\n", "<1>\n", "line 1: -1: substring expression < 0\n", 1)]
    [InlineData("x=''; i=0; f(){ printf 'n=%s\\n' \"$#\"; printf '<%s>\\n' \"$@\"; }; f \"${x[@]:i++:i++}\"; printf 'i=%s\\n' \"$i\"\n", "n=1\n<>\ni=2\n", "", 0)]
    [InlineData("sh -c 'set --; i=0; f(){ printf \"n=%s\\n\" \"$#\"; printf \"<%s>\\n\" \"$@\"; }; f \"${@:0:1}\"; f \"${@:i++:i++}\"; printf \"i=%s\\n\" \"$i\"' chosen-zero\n", "n=1\n<chosen-zero>\nn=1\n<chosen-zero>\ni=2\n", "", 0)]
    [InlineData("sh -c 'set -- one two three; f(){ printf \"n=%s\\n\" \"$#\"; printf \"<%s>\\n\" \"$@\"; }; f \"${@: -4:1}\"; f \"${@: -5:1}\"' chosen-zero\n", "n=1\n<chosen-zero>\nn=0\n<>\n", "", 0)]
    [InlineData("x=abc; i=0; printf '<%s>\\n' \"${x:3:i++}\" \"$i\"; printf '<%s>\\n' \"${x:3:-1}\"; printf after\n", "<>\n<1>\n", "line 1: -1: substring expression < 0\n", 1)]
    [InlineData("x=abcdef; i=1; printf '<%s>\\n' \"${x:$(printf 2):i?2:1}\" \"$i\"\n", "<cd>\n<1>\n", "", 0)]
    [InlineData("declare -A a; a[one]=ONE; a[two]=TWO; printf '<%s>\\n' \"${a[@]:0:1}\" \"${a[@]:1:1}\" \"${a[@]:2:1}\"", "<ONE>\n<ONE>\n<TWO>\n", "", 0)]
    [InlineData("x=abcdef; declare -A m=(['a)b']=1); printf '<%s>' \"${x:m[a)b]:$(printf length >&2; printf 1)}\"", "<b>", "length", 0)]
    [InlineData("x=abcdef; declare -A m=(['a)(b)c']=3); printf '<%s>' \"${x:m[a)(b)c]:1}\"", "<d>", "", 0)]
    [InlineData("x=abcdef; declare -A m=(['a(b']=2); printf '<%s>' \"${x:m[a(b]}\"\nprintf 'after:%s' \"$?\"", "after:1", "line 1: bad substitution: no closing `)' in m[a(b]\n", 0)]
    [InlineData("x=abcdef; declare -A m=(['a(b']=2); printf '<%s>' \"${x:$(printf 0; : >offset)+m[a(b]:$(printf 1; : >length)}\"\nprintf 'after:%s' \"$?\"; if [[ -e offset || -e length ]]; then printf side; fi",
        "after:1", "line 1: bad substitution: no closing `)' in $(printf 0; : > offset)+m[a(b]:$(printf 1; : > length)\n", 0)]
    [InlineData("x=abc; set -e\nif printf '%s' \"${x:(1:2}\"; then printf inside; fi\nprintf after", "",
        "line 2: bad substitution: no closing `)' in (1:2\n", 1)]
    [InlineData("x=abc; printf '%s' \"${x:(1+\r2:2}\"\nprintf 'after:%s' \"$?\"", "after:1",
        "line 1: bad substitution: no closing `)' in (1+\r2:2\n", 0)]
    [InlineData("x=$'a\\u03bb\\U0001f642z'; printf '<%s><%s><%s>\\n' \"${x:4:$(printf end >&2; printf 1)}\""
        + " \"${x:5:$(printf skipped >&2; printf 1)}\" \"${x: -5:$(printf skipped >&2; printf 1)}\"", "<><><>\n", "end", 0)]
    public async Task SubstringsPreserveFieldsAndOperandEffects(string script, string expected, string error, int status)
    {
        var result = await EvaluationTestHelper.RunAsync(script);
        Assert.Equal(expected, result.StdOut);
        Assert.Equal(error, result.StdErr);
        Assert.Equal(status, result.ExitCode);
    }

    [Theory]
    [InlineData("a=(one); printf '%s' \"${a[@]:0: \t-2#1 \t}\"; printf after", " \t-2#1 \t", "", 1)]
    [InlineData("a=(one); n=-1; printf '%s' \"${a[@]:1?0:9:$n}\"; printf after", "$n", "", 1)]
    [InlineData("set -- one; printf '%s' \"${@:1:\"-1\"}\"; printf after", "\"-1\"", "", 1)]
    [InlineData("x=abc; printf '%s' \"${x:2:0-2}\"; printf after", "0-2", "", 1)]
    [InlineData("a=(one); n=a-1; printf '%s' \"${a[@]:0:${n:1}}\"; printf after", "${n:1}", "", 1)]
    [InlineData("a=(one); printf '%s' \"${a[@]:0:0\\\n-1}\"; printf after", "0-1", "", 1)]
    [InlineData("a=(one); i=-1; eval 'printf \"%s\" \"${a[@]:0:i++}\"'; printf '%s:%s' \"$?\" \"$i\"",
        "i++", "1:0", 0)]
    public async Task RejectedLengthReportsItsSource(string script, string subject, string output, int status)
    {
        var result = await EvaluationTestHelper.RunAsync(script);
        Assert.Equal(output, result.StdOut);
        Assert.Equal("line 1: " + subject + ": substring expression < 0\n", result.StdErr);
        Assert.Equal(status, result.ExitCode);
    }

    [Theory]
    [InlineData("2>diagnostic", true)]
    [InlineData("2>&-", false)]
    public async Task RejectedLengthRendersTheReachedCaptureThroughActiveStderr(string redirection, bool writesDiagnostic)
    {
        await using var host = new TestHost();
        var result = await EndToEndHarness.RunScriptAsync(
            "a=(one)\n{ printf before; printf '%s' \"${a[@]:0:0\\\n+$(printf reached >>seen; printf -- -1)}\";"
            + $" printf inside; }} {redirection}\nprintf 'after:%s' \"$?\"\n", host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("beforeafter:1", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal("reached", host.ReadFile("/seen"));
        Assert.Equal(writesDiagnostic, await EndToEndHarness.FileExistsAsync(host, "/diagnostic"));
        if (writesDiagnostic)
            Assert.Equal("line 2: 0+$(printf reached >> seen; printf -- -1): substring expression < 0\n",
                host.ReadFile("/diagnostic"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("${value:$(printf off >offset; printf 1)+(1:2}",
        "bad substitution: no closing `)' in $(printf off > offset; printf 1)+(1:2", null)]
    [BothExecutionModes("${value:4:$(printf ran >>length; printf -- -7)}",
        "$(printf ran >> length; printf -- -7): substring expression < 0", "ran")]
    public async Task SourcedSubstringDiagnosticsKeepTheirPrefixThroughRedirection(bool prepared, string expansion, string diagnostic, string? lengthEffect)
    {
        const string script = ". ./part 2>diagnostic\nprintf '<outer:%s>' \"$?\"\n";
        var body = "value=abcdef\nprintf '<%s>' \"" + expansion + "\"\nprintf '<inner:%s>' \"$?\"\n";
        await using var host = new TestHost();
        host.AddFile("/part", body);
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;
        Assert.Equal(0, status);
        Assert.Equal("<inner:1><outer:0>", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal("./part: line 2: " + diagnostic + "\n", host.ReadFile("/diagnostic"));
        Assert.False(host.FileExists("/offset"));
        Assert.Equal(lengthEffect, host.FileExists("/length") ? host.ReadFile("/length") : null);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("x=$'\\377\\u03bb\\U0001f642z'; printf '%s|%s|%s' \"${x:0:1}\" \"${x:1:2}\" \"${x: -1}\"\n", "FF7CCEBBF09F99827C7A", "", 0)]
    [InlineData("x=$'\\360\\237\\377z'; printf '%s|%s' \"${x:1:2}\" \"${x: -3:2}\"\n", "9FFF7C9FFF", "", 0)]
    [InlineData("a=([2]=x [9]=last); a[2]=$'\\377'; printf '<%s>' \"${a[@]:0:2}\"\n", "3CFF3E3C6C6173743E", "", 0)]
    [InlineData("set -- $'\\377' $'\\u03bb' z; IFS=$'\\377'; printf '%s' \"${*:1:2}\"\n", "FFFFCEBB", "", 0)]
    [InlineData("x=$'\\377'; printf '%s' \"${x:9:$(printf bad >&2; printf 1)}\"; printf after\n", "6166746572", "", 0)]
    [InlineData("x=$'\\377'; printf '%s' \"${x:1:$(printf effect >&2; printf 0)}\"; printf after\n", "6166746572", "656666656374", 0)]
    [InlineData("x=$'\\377'; message=$'\\377'; printf '%s' \"${x:0:${missing:?$message}}$(printf bad >&2)\"; printf after\n", "", "6C696E6520313A206D697373696E673A20FF0A", 1)]
    [InlineData("x=$'a\\360\\237z\\316\\273b'; printf '%s|%s|%s' \"${x:2:2}\" \"${x:3:-1}\" \"${x: -4:-2}\"", "9F7A7C7ACEBB7C9F7A", "", 0)]
    public async Task SubstringsPreserveValueBytes(string script, string expectedHex, string errorHex, int status)
    {
        var result = await EndToEndHarness.RunScriptBytesAsync(script, EndToEndHarness.BuildTree([]));
        Assert.Equal(Convert.FromHexString(expectedHex), result.StdOut);
        Assert.Equal(Convert.FromHexString(errorHex), result.StdErr);
        Assert.Equal(status, result.ExitCode);
    }
}
