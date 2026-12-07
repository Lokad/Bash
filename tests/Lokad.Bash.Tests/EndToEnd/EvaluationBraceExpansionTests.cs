using System.Globalization;
using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Tree;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Tests.EndToEnd;

public sealed class EvaluationBraceExpansionTests
{
    [Fact]
    public async Task BraceOptionSelectsLiteralOrGeneratedFieldsAndRedirections()
    {
        await using var host = EndToEndHarness.BuildTree([]);
        var result = await EvaluationTestHelper.RunAsync("""
            set +B
            printf 'literal:<%s>\n' p{a,b}
            declare -a saved=( p{a,b} )
            printf 'literal\n' >output{3..3}
            set -B
            printf 'expanded:<%s>\n' p{a,b}
            printf 'array:<%s>\n' "${saved[@]}"
            printf 'expanded\n' >output{3..3}
            """, tree: host);

        Assert.Equal("literal:<p{a,b}>\nexpanded:<pa>\nexpanded:<pb>\narray:<p{a,b}>\n", result.StdOut);
        Assert.Equal("literal\n", host.ReadFile("/output{3..3}"));
        Assert.Equal("expanded\n", host.ReadFile("/output3"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task BraceOptionFollowsTheFunctionScopeAndCapture()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            f() {
                local -
                shopt -ou braceexpand
                printf 'local:<%s>\n' "$-" "$SHELLOPTS"
                [[ -o braceexpand ]] || printf 'off\n'
                printf 'capture:<%s>\n' "$(printf '<%s>' p{a,b})"
            }
            f
            test -o braceexpand && printf 'on\n'
            printf 'parent:<%s>\n' "$-" p{a,b}
            """);

        Assert.Equal("local:<>\nlocal:<pipefail>\noff\ncapture:<<p{a,b}>>\non\nparent:<B>\nparent:<pa>\nparent:<pb>\n",
            result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("{a,{b,c}}{1..2}", "a1 a2 b1 b2 c1 c2")]
    [InlineData("{a,b}\"x\"{1..2}", "ax1 ax2 bx1 bx2")]
    [InlineData("'{1..1000000000}'", "{1..1000000000}")]
    [InlineData("{01..03}", "01 02 03")]
    [InlineData("{-02..01}", "-02 -01 000 001")]
    [InlineData("{-02..0001}", "-002 -001 0000 0001")]
    [InlineData("{+123..01..122}", "0123 0001")]
    [InlineData("{+01..+3}", "1 2 3")]
    [InlineData("{-00..2}", "000 001 002")]
    [InlineData("{001..7..-2}", "001 003 005 007")]
    [InlineData("{5..1..2}", "5 3 1")]
    [InlineData("{3..1..-0}", "3 2 1")]
    [InlineData("{1..3..}", "{1..3..}")]
    [InlineData("{1..3..9223372036854775808}", "{1..3..9223372036854775808}")]
    [InlineData("{1..3..-9223372036854775808}", "{1..3..-9223372036854775808}")]
    [InlineData("{3..1..-9223372036854775808}", "3")]
    [InlineData("{-9223372036854775808..-9223372036854775806}", "-9223372036854775808 -9223372036854775807 -9223372036854775806")]
    [InlineData("{9223372036854775806..9223372036854775807}", "9223372036854775806 9223372036854775807")]
    [InlineData("{09223372036854775806..9223372036854775807}", "-0000000000000000002 -0000000000000000001")]
    [InlineData("{-1..9223372036854775806..9223372036854775807}", "{-1..9223372036854775806..9223372036854775807}")]
    [InlineData("{-9223372036854775808..9223372036854775807..9223372036854775807}", "{-9223372036854775808..9223372036854775807..9223372036854775807}")]
    [InlineData("{2147483646..2147483647}", "2147483646 2147483647")]
    [InlineData("{-2147483647..-2147483648}", "-2147483647 -2147483648")]
    [InlineData("{2147483647..2147483647}", "2147483647")]
    [InlineData("{-2147483648..-2147483648}", "-2147483648")]
    [InlineData("{-2147483648..2147483647..2147483647}", "-2147483648 -1 2147483646")]
    [InlineData("{2147483647..-2147483648..-2147483648}", "2147483647 -1")]
    [InlineData("{a..z..2147483647}", "a")]
    [InlineData("{z..a..-2147483648}", "z")]
    public async Task ExpansionPreservesOrderQuotingAndIntegerEndpoints(string word, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync("echo " + word);

        Assert.Equal(expected + "\n", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("{a..e..-2}", "<a><c><e>")]
    [InlineData("{e..a..2}", "<e><c><a>")]
    [InlineData("{a..1} {@..C} {é..ê}", "<{a..1}><{@..C}><{é..ê}>")]
    [InlineData("{Z..a}", "<Z><[><><]><^><_><`><a>")]
    [InlineData("{a..Z}", "<a><`><_><^><]><><[><Z>")]
    [InlineData("p{Y..a..3}$suffix", "<pYend><p$suffix><p_end>")]
    [InlineData("{,x} tail", "<x><tail>")]
    public async Task CharacterRangesPreserveExactFields(string words, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync("suffix=end; printf '<%s>' " + words);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("pre{a,\"b c\"}post", "<preapost><preb cpost>")]
    [InlineData("{a,b\\,c}", "<a><b,c>")]
    [InlineData("{a,}", "<a>")]
    [InlineData("{a,\"\"}", "<a><>")]
    [InlineData("{a,${x:-{b,c}},z}", "<a><{b,c}><z>")]
    [InlineData("{a,\"$(printf '%s' 'b c')\"}", "<a><b c>")]
    [InlineData("x{a,{b,c}", "<x{a,b><x{a,c>")]
    [InlineData("{{a,b}}{1,2}", "<{a}1><{a}2><{b}1><{b}2>")]
    [InlineData("{x}{a,b}{y}", "<{x}a{y}><{x}b{y}>")]
    [InlineData("{a,{x}b,{y},c}", "<a><{x}b><{y}><c>")]
    [InlineData("{a..{x}}{1,2}", "<{a..{x}}1><{a..{x}}2>")]
    [InlineData("{{a,b}..c} {{a..b}..c}{x,y}", "<a..c><b..c><{{a..b}..c}x><{{a..b}..c}y>")]
    public async Task BraceGrammarTraversesOpaqueFragmentsAndInvalidParents(string source, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync("printf '<%s>' " + source);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task OutermostLiteralAndListGroupsKeepLaterAndEnclosingSequenceCounts()
    {
        var prefix = new string('x', 4097);
        var source = "printf '<%s>\\n' {" + prefix + ",first}{a..'x,y'} {" + prefix + "}{b..d} {{a,'b,c'}..d}";
        var result = await EvaluationTestHelper.RunAsync(source);

        Assert.Equal($"<{prefix}a..x,y>\n<firsta..x,y>\n<{{{prefix}}}b>\n<{{{prefix}}}c>\n<{{{prefix}}}d>\n<a..d>\n<b,c..d>\n",
            result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [BothExecutionModes("""unset x; printf '<%s>' "${x:-"{1..3}"}" """, "<1><2><3>")]
    [BothExecutionModes("""x=live; printf '<%s>' "${x:-"{a,b}"}" """, "<live><live>")]
    [BothExecutionModes("""unset x; printf '<%s>' "${x:="{a,b}"}" "$x" """, "<a><a><a>")]
    [BothExecutionModes("""unset x; values=("${x:-"{a,b}"}"); printf '<%s>' "${values[@]}" """, "<a><b>")]
    [BothExecutionModes("""unset x; printf '<%s>' "${x:-"{a,b}"}"{1,2} """, "<a1><a2><b1><b2>")]
    [BothExecutionModes("""set +B; unset x; printf '<%s>' "${x:-"{a,b}"}" """, "<{a,b}>")]
    public async Task NestedQuoteBraceChoicesPrecedeParameterSelection(bool prepared, string script, string output)
    {
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("""{left,"${x:-"a,b"}",right}""", "\"${x:-\"a")]
    [BothExecutionModes("\"${x:-\"{Z..a}\"}\"", "\"${x:-\"\\\"}\"")]
    public async Task GeneratedQuoteBoundariesRetainTheFailingParameterSpelling(
        bool prepared, string word, string spelling)
    {
        var script = "unset x\nprintf '<%s>' " + word + "\nprintf '[%s]' \"$?\"\n";
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("[1]", host.StandardOutput.TextContent);
        Assert.Equal("line 2: bad substitution: no closing `}' in " + spelling + "\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes]
    public async Task NestedQuoteChoicesRetainTheReachedCaptureAndNeighborEffects(bool prepared)
    {
        const string Script = """
            unset x
            printf '<%s>' "$(printf pre; printf P >> effects)${x:-"{a,$(printf b; printf B >> effects)}"}$(printf post; printf S >> effects)"
            """;
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(Script, host)).ExitCode
            : (await host.RunAsync(Script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<preapost><prebpost>", host.StandardOutput.TextContent);
        Assert.Equal("PSPBS", host.ReadFile("/effects"));
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes]
    public async Task QuotedBraceChoicesKeepDocumentReadsInTheReachedQuotePass(bool prepared)
    {
        await using var host = new TestHost();
        host.AddFile("/part.sh", """
            set -v
            printf "<%s>" "${x:-"{left,$(
            IFS= read -r field <<DOC
            inside
            DOC
            printf '%s' "$field"
            )}"}"
            set +v
            """ + "\n");
        const string Script = "unset x\nsource ./part.sh\n";
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(Script, host)).ExitCode
            : (await host.RunAsync(Script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<left><inside>", host.StandardOutput.TextContent);
        Assert.Equal("printf \"<%s>\" \"${x:-\"{left,$(\n"
            + string.Concat(Enumerable.Repeat("inside\nDOC\n", 9)) + "set +v\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes]
    public async Task NestedQuoteBraceChoicesRejectAmbiguousRedirectionBeforeOpening(bool prepared)
    {
        await using var host = new TestHost();
        const string Script = "unset x\nprintf hi > \"${x:-\"{a,b}\"}\"\nprintf '<status:%s>' \"$?\"\n";
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(Script, host)).ExitCode
            : (await host.RunAsync(Script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<status:1>", host.StandardOutput.TextContent);
        Assert.Equal("line 2: \"${x:-\"{a,b}\"}\": ambiguous redirect\n", host.StandardError.TextContent);
        Assert.Empty(host.CaptureEntries());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public void QuoteRereadReleasesTheFirstScanBeforeExpandingTheSelectedSpelling()
    {
        const string script = """printf '%s' {left,"${x:-"a,b"}",right}{1,2}""";
        var command = Assert.IsType<SimpleCommand>(Assert.Single(Parser.Parse(script).Commands));
        var governor = new MemoryGovernor(15 * 1024);
        using var owner = governor.CreateScope();
        using var retained = owner.Reserve(4096);

        var expanded = BraceExpansion.Expand(command.Words[^1], new EvaluationMemory(owner), CancellationToken.None);

        Assert.Equal(["left1", "left2", "\"${x:-\"a1", "\"${x:-\"a2", "b}1", "b}2", "right1", "right2"],
            expanded.Select(static word => string.Concat(word.Parts.Select(static part => part.GetUtf8Text()))));
        Assert.Equal(WordPartKind.DoubleQuoted, expanded[4].Parts[1].Kind);
        Assert.Equal(4096, retained.Bytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    public async Task BraceGrammarPreservesProtectedCommasAfterLiteralRuns(int width)
    {
        var prefix = new string('p', width);
        var suffix = new string('q', width);
        const string group = "{a,\"b,c\",${value:-fallback},escaped\\,comma}";
        var result = await EvaluationTestHelper.RunAsync("printf '<%s>' " + prefix + group + suffix);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<{prefix}a{suffix}><{prefix}b,c{suffix}><{prefix}fallback{suffix}><{prefix}escaped,comma{suffix}>",
            result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("\\", true)]
    [InlineData("\\\\", false)]
    public async Task BraceSequenceChecksQuotedCommasAcrossALongLiteral(string escape, bool keepsBraces)
    {
        var payload = new string('x', 4095) + escape + ",tail";
        var result = await EvaluationTestHelper.RunAsync("printf '<%s>' {bad..'" + payload + "'}");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(keepsBraces ? "<{bad.." + payload + "}>" : "<bad.." + payload + ">", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task BraceBranchesReuseQuotedSubstitutionsAndPreserveTheirEffects()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "f(){ printf '<%s>' pre{a,\"$(printf b; printf x >>effects)\"}{1,2}post; }; f; f",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Concat(Enumerable.Repeat("<prea1post><prea2post><preb1post><preb2post>", 2)),
            host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal("xxxx", host.ReadFile("/effects"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task BraceGeneratedArgumentsExpandLeadingTildesAndKeepAssignmentTildesLiteral()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            HOME=/root
            printf '<%s>' item=~:~ item=~:{a,b} item=path:{left,~} {~,tail}
            declare item={left,~}
            printf '<%s>' "$item"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<item=/root:/root><item=~:a><item=~:b><item=path:left><item=path:~></root><tail><~>",
            result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task DeepLiteralBraceParentsExposeTheInnerChoice()
    {
        var left = new string('{', 1024);
        var right = new string('}', 1024);
        var result = await EvaluationTestHelper.RunAsync("printf '<%s>' " + left + "{a,b}" + right);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<{left}a{right}><{left}b{right}>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task LiteralOuterSequenceDoesNotMaterializeItsInnerRange()
    {
        var governor = new MemoryGovernor(128 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        var result = await host.RunAsync("printf '<%s>' {{1..1000000000}..z}{a,b}", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<{{1..1000000000}..z}a><{{1..1000000000}..z}b>", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task FragmentProductIsAdmittedBeforeAnyBranchEffects()
    {
        var governor = new MemoryGovernor(128 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        var word = string.Concat(Enumerable.Repeat("{a,\"b\"}", 12));
        var result = await host.RunAsync("printf prior\nprintf '<%s>' " + word +
            "$(printf reached >effect)\nprintf ':%s:after' \"$?\"", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("prior:1:after", host.StandardOutput.TextContent);
        Assert.Equal("shell: shared memory budget exhausted\n", host.StandardError.TextContent);
        Assert.False(host.FileExists("/effect"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task GeneratedBacktickWithUnquotedSuffixDiagnosesIncompleteSubstitution()
    {
        var result = await EvaluationTestHelper.RunAsync(":\nprintf '<%s>' \\\nprefix{Z..a}suffix");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal("line 2: bad substitution: no closing \"`\" in `suffix\n", result.StdErr);
    }

    [Theory]
    [InlineData("""p{Y..a..3}"s" """, """<pYs><p"s><p_s>""")]
    [InlineData("""p{Y..a..3}"$v" """, """<pYone two><p"one><two><p_one two>""")]
    [InlineData("""p{Y..a..3}"x"$v""", """<pYxone><two><p"xone two><p_xone><two>""")]
    [InlineData("""p{Y..a..3}'$v'""", "<pY$v><p'one><two><p_$v>")]
    [InlineData("""p{Y..a..3}\$v""", """<pY$v><p\one><two><p_$v>""")]
    public async Task GeneratedEscapeChangesTheAdjacentQuoteContext(string word, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync("v='one two'; printf '<%s>' " + word);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("\"s\"")]
    [InlineData("$(printf s)")]
    [InlineData("'s'")]
    public async Task GeneratedBacktickReadsAdjacentSyntaxInItsDiagnostic(string suffix)
    {
        var result = await EvaluationTestHelper.RunAsync("printf '<%s>' {Z..a}" + suffix);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal("line 1: bad substitution: no closing \"`\" in `" + suffix + "\n", result.StdErr);
    }

    [Theory]
    [InlineData(":\neval 'printf %s p{Z..a}suffix\nprintf next'", 3)]
    [InlineData(":\neval ':\n:\nprintf %s p{Z..a}suffix\nprintf next'", 7)]
    public async Task GeneratedBacktickUsesTheEvalReaderLine(string script, int line)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("next", result.StdOut);
        Assert.Equal($"line {line}: bad substitution: no closing \"`\" in `suffix\n", result.StdErr);
    }

    [Theory]
    [InlineData("suffix")]
    [InlineData("\"suffix\"")]
    public async Task GeneratedBacktickKeepsTheSourceLineThroughRedirectedStderr(string suffix)
    {
        await using var host = new TestHost();
        host.AddFile("/part", "printf before\nprintf '<%s>' {Z..a}" + suffix + "\nprintf '|after:%s|' \"$?\"\n");

        var result = await host.RunAsync(". ./part 2>diagnostics\nprintf '|outer:%s|' \"$?\"\n", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("before|after:1||outer:0|", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal("./part: line 2: bad substitution: no closing \"`\" in `" + suffix + "\n",
            host.ReadFile("/diagnostics"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task GeneratedBacktickUsesTheRetainedFunctionSource()
    {
        await using var host = new TestHost();
        host.AddFile("/part", "f(){\n  printf before\n  printf '<%s>' {Z..a}\"suffix\"\n  printf skipped\n}\n");

        var result = await host.RunAsync(". ./part\nf\nprintf '|outer:%s|' \"$?\"\n", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("before|outer:1|", host.StandardOutput.TextContent);
        Assert.Equal("./part: line 3: bad substitution: no closing \"`\" in `\"suffix\"\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task GeneratedEscapeCanMakeAnAdjacentCommandSubstitutionLiteral()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "printf '<%s>' p{Y..a..3}$(printf ok; printf x >>effect)", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<pYok><p$(printf ok; printf x >> effect)><p_ok>", host.StandardOutput.TextContent);
        Assert.Equal("xx", host.ReadFile("/effect"));
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task AnEscapedSubstitutionShowsTheNormalizedCompoundSpelling()
    {
        var result = await EvaluationTestHelper.RunAsync("printf '<%s>' p{Y..a..3}$(case yes in yes) printf y;; esac)");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<pYy><p$(case yes in \n    yes)\n        printf y\n    ;;\nesac)><p_y>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("$( (printf yes) )", "yes")]
    [InlineData("$(f(){ printf yes; }; f)", "yes")]
    [InlineData("$(read -r var <<EOF\nyes\nEOF\nprintf '%s' \"$var\")", "yes")]
    public async Task ACommandSubstitutionStillRunsAfterItsOuterQuoteIsEscaped(string substitution, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync("printf '<%s>' p{Y..a..3}\"" + substitution + "\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<pY{expected}><p\"{expected}><p_{expected}>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task GeneratedBacktickFailureRetainsPrecedingBranchEffects()
    {
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        var result = await host.RunAsync(
            "printf '<%s>' p{Y..a..7}\"$(printf ok; printf x >>effect)\"\nprintf ':%s' \"$?\"",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(":1", host.StandardOutput.TextContent);
        Assert.Equal("x", host.ReadFile("/effect"));
        Assert.Equal("line 1: bad substitution: no closing \"`\" in `\"$(printf ok; printf x >> effect)\"\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task GeneratedSubstitutionFailureDiscardsItsStreamingCommandUnit()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "printf prior >first\nprintf '%s' p{Z..a}s >body\nprintf tail >after", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("line 2: bad substitution: no closing \"`\" in `s\n", host.StandardError.TextContent);
        Assert.Equal("prior", host.ReadFile("/first"));
        Assert.Equal("tail", host.ReadFile("/after"));
        Assert.False(host.FileExists("/body"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task WideRangeRespectsMemoryAllowanceBeforePublishingFields()
    {
        var governor = new MemoryGovernor(128 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        var result = await host.RunAsync(
            "printf prior\nprintf '<%s>' {2147483648..2148483648}\nprintf ':%s:after' \"$?\"",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("prior:1:after", host.StandardOutput.TextContent);
        Assert.Equal("shell: shared memory budget exhausted\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task NumericPaddingCanExceedTheFormerStackBuffer()
    {
        var zeros = new string('0', 40);
        var result = await EvaluationTestHelper.RunAsync("echo {" + zeros + "1..2}");

        Assert.Equal(zeros + "1 " + zeros + "2\n", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task RepeatedSingletonExpansionCannotExhaustTheStack()
    {
        var word = string.Concat(Enumerable.Repeat("{1..1}", 300));
        var result = await EvaluationTestHelper.RunAsync("echo " + word);

        Assert.Equal(new string('1', 300) + "\n", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(128)]
    [InlineData(1024)]
    public void ClosedLiteralGroupsReuseScanStorage(int groups)
    {
        var governor = new MemoryGovernor(5 * 1024);
        using var owner = governor.CreateScope();
        using var retained = owner.Reserve(4096);
        var memory = new EvaluationMemory(owner);
        var word = new Word([WordPart.FromText(WordPartKind.Unquoted, string.Concat(Enumerable.Repeat("{x}", groups)))]);

        Assert.Same(word, Assert.Single(BraceExpansion.Expand(word, memory, CancellationToken.None)));
        Assert.True(governor.PeakBytes > 4096);
        Assert.Equal(4096, governor.ReservedBytes);
        Assert.Equal(0, memory.Workspace.Bytes);
    }

    [Fact]
    public void BraceScanExpandsTheFirstEligiblePartAfterQuotedBraces()
    {
        var prefix = WordPart.FromText(WordPartKind.DoubleQuoted, "{literal}");
        var run = new string('p', 8192);
        var word = new Word([prefix, WordPart.FromText(WordPartKind.Unquoted, run + "{a,b}")]);
        var governor = new MemoryGovernor(128 * 1024);
        var memory = new EvaluationMemory(governor);

        var expanded = BraceExpansion.Expand(word, memory, CancellationToken.None);

        Assert.Collection(expanded, first => Check(first, "a"), second => Check(second, "b"));
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);

        void Check(Word result, string suffix)
        {
            Assert.Same(prefix, result.Parts[0]);
            Assert.Equal(run + suffix, string.Concat(result.Parts.Skip(1).Select(part => part.GetUtf8Text())));
        }
    }

    [Fact]
    public void ProtectedBraceWordKeepsItsSourceWithoutRenderingIt()
    {
        var word = new Word([WordPart.FromText(WordPartKind.DoubleQuoted,
            new string('p', 16 * 1024) + """${x:-"\{a,b}"}""")]);
        var governor = new MemoryGovernor(8192);
        using var owner = governor.CreateScope();
        using var retained = owner.Reserve(4096);
        var memory = new EvaluationMemory(owner);

        Assert.Same(word, Assert.Single(BraceExpansion.Expand(word, memory, CancellationToken.None)));
        Assert.Equal(4096, governor.PeakBytes);
        Assert.Equal(4096, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("\\\n", "", false, true)]
    [InlineData("\\\n", "", true, true)]
    [InlineData("\\\\\n", "\\\\\n", false, true)]
    [InlineData("\\$\\\n", "\\$", true, true)]
    [InlineData("\\\n", "\\\n", false, false)]
    public void BraceSpellingProjectsBackticksWithoutDecodingTheirPayload(
        string authored, string expected, bool doubleQuoted, bool closed)
    {
        var field = new string('p', 4096);
        var first = doubleQuoted ? "prefix\"`" : "prefix`";
        var last = !closed ? "" : doubleQuoted ? "`\"suffix" : "`suffix";
        var source = ShellSource.FromText(first + field + authored + field + last);
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        using var scratch = new MemoryCapacity(owner, 0);
        using var output = new ByteMemoryBuilder(0, owner);

        var spelling = BraceExpansion.RemoveLegacyContinuations(source, scratch, output, CancellationToken.None);
        Assert.Equal(first + field + expected + field + last, spelling.ToUtf8String());
        Assert.Equal(authored == expected, source.TryGetViewOffset(spelling, out _));
        Assert.Equal(0, scratch.Bytes);
    }

    [Fact]
    public void BraceDiagnosticSkipsArithmeticTextInsideAnOpaqueBacktickWord()
    {
        var field = new string('p', 4096);
        var source = ShellSource.FromText("prefix`" + field + "\\$((1 # ignored\n" + field + "`suffix");
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        using var scratch = new MemoryCapacity(owner, 0);

        Assert.False(BraceExpansion.TryFindUnclosedParenthesis(source, scratch, CancellationToken.None, out _));
        Assert.Equal(0, scratch.Bytes);
        Assert.Equal(0, governor.PeakBytes);
    }

    [Fact]
    public async Task BraceDiagnosticReleasesSpellingLookaheadBeforeCheckingArithmetic()
    {
        var field = new string('p', 4096);
        var capture = "$(printf '%s' \"$(printf '%s' '" + field + " # literal')\")";
        var source = "{left,right}prefix\\\n" + string.Concat(Enumerable.Repeat(capture, 16)) + "`printf marker`$((1))";
        var word = new Word([WordPart.FromText(WordPartKind.Unquoted, source)]);
        Assert.True(word.HasBraceDelimiterCandidate);
        var governor = new MemoryGovernor(300 * 1024);
        using var owner = governor.CreateScope();
        var evaluation = new global::Lokad.Bash.Evaluation.Evaluation(Parser.Parse(string.Empty));
        evaluation.Memory.Budget = owner;
        var scope = new ScopedEvaluation(evaluation, Variables.CreateEmpty(), default);

        Assert.True(await WordExpansion.CheckWordSyntaxAsync(word, scope));
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task BraceDiagnosticSkipsLegacyProjectionWithoutBackticks()
    {
        var field = new string('p', 4096);
        var capture = "$(printf '%s' '" + field + " # literal')";
        Assert.Equal(await CountAdmissions("__"), await CountAdmissions("\\\n"));

        async Task<(long Reservations, long Admissions)> CountAdmissions(string separator)
        {
            var source = "{left,right}prefix" + separator + capture + "$((1))";
            var word = new Word([WordPart.FromText(WordPartKind.Unquoted, source)]);
            Assert.True(word.HasBraceDelimiterCandidate);
            var governor = new MemoryGovernor(128 * 1024);
            var budget = new CountingMemoryBudget(governor);
            using var owner = budget.CreateScope();
            var evaluation = new global::Lokad.Bash.Evaluation.Evaluation(Parser.Parse(string.Empty));
            evaluation.Memory.Budget = owner;

            Assert.True(await WordExpansion.CheckWordSyntaxAsync(word, new ScopedEvaluation(evaluation, Variables.CreateEmpty(), default)));
            Assert.Equal(0, governor.ReservedBytes);
            return (budget.ReservationCalls, budget.AdmissionCalls);
        }
    }

    [Fact]
    public void QuotedChoicesReuseAdjacentCaptureParts()
    {
        var script = Parser.Parse("""printf '<%s>' "$(printf pre)${x:-"{a,b}"}$(printf post)" """);
        var word = Assert.IsType<SimpleCommand>(Assert.Single(script.Commands)).Words[^1];
        using var owner = new MemoryGovernor(1024 * 1024).CreateScope();
        var memory = new EvaluationMemory(owner);

        var expanded = BraceExpansion.Expand(word, memory, CancellationToken.None);

        Assert.Equal(2, expanded.Count);
        Assert.IsType<CommandSubstitutionWordPart>(word.Parts[0]);
        Assert.IsType<CommandSubstitutionWordPart>(word.Parts[^1]);
        Assert.All(expanded, branch =>
        {
            Assert.Same(word.Parts[0], branch.Parts[0]);
            Assert.Same(word.Parts[^1], branch.Parts[^1]);
        });
    }

    [Fact]
    public void GeneratedSequenceWordsKeepTheirBytesAfterScratchIsReleased()
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        using var retained = owner.Reserve(4096);
        var memory = new EvaluationMemory(owner);
        var word = new Word([WordPart.FromText(WordPartKind.Unquoted, "{01..64}")]);

        var expanded = BraceExpansion.Expand(word, memory, CancellationToken.None);

        Assert.Equal(64, expanded.Count);
        Assert.Equal("01", Assert.Single(expanded[0].Parts).GetUtf8Text());
        Assert.Equal("64", Assert.Single(expanded[^1].Parts).GetUtf8Text());
        Assert.True(governor.ReservedBytes > 4096);
        Assert.True(governor.ReservedBytes < governor.PeakBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BraceSequenceReadsBothDotsAtTheEdgeOfAScanWindow(bool paddedStart)
    {
        var padding = new string('0', 4094);
        var spelling = paddedStart ? "{" + padding + "1..3..2}" : "{1.." + padding + "3..2}";
        var word = new Word([WordPart.FromText(WordPartKind.Unquoted, spelling)]);
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);

        var expanded = BraceExpansion.Expand(word, memory, CancellationToken.None);

        Assert.Equal([padding + "1", padding + "3"],
            expanded.Select(branch => Assert.Single(branch.Parts).GetUtf8Text()));
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("list")]
    [InlineData("range")]
    [InlineData("product")]
    [InlineData("nested")]
    public void WideChoicesReuseTraversalStorageWithinTheAllowance(string shape)
    {
        const int Width = 1024;
        var governor = new MemoryGovernor(560 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        var spelling = shape switch
        {
            "list" => "p{" + string.Join(',', Enumerable.Range(1, Width).Select(Label)) + "}q",
            "range" => "p{0001..1024}q",
            "product" => "p{a,b}{0001..0512}q",
            "nested" => "p{a{0001..0512},b{0001..0512}}q",
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        var word = new Word([WordPart.FromText(WordPartKind.Unquoted, spelling)]);

        var expanded = BraceExpansion.Expand(word, memory, CancellationToken.None);

        var grouped = shape is "product" or "nested";
        var expected = Enumerable.Range(0, Width).Select(index => grouped
            ? $"p{(index < Width / 2 ? 'a' : 'b')}{Label(index % (Width / 2) + 1)}q"
            : $"p{Label(index + 1)}q");
        Assert.Equal(expected, expanded.Select(result => Assert.Single(result.Parts).GetUtf8Text()));
        Assert.True(governor.ReservedBytes < governor.PeakBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);

        static string Label(int index) => index.ToString("D4", CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(WordPartKind.Unquoted, 1)]
    [InlineData(WordPartKind.SingleQuoted, 3)]
    public void GeneratedWordsSizePartStorageFromMergedSourceRuns(WordPartKind middleKind, int partCount)
    {
        using var owner = new MemoryGovernor(1024 * 1024).CreateScope();
        var memory = new EvaluationMemory(owner);
        var word = new Word([
            WordPart.FromText(WordPartKind.Unquoted, "{a,b}" + string.Concat(Enumerable.Repeat("{1..1}", 64))),
            WordPart.FromText(middleKind, "x"),
            WordPart.FromText(WordPartKind.Unquoted, "{2..2}"),
        ]);

        var expanded = BraceExpansion.Expand(word, memory, CancellationToken.None);

        Assert.Equal(2, expanded.Count);
        for (var index = 0; index < expanded.Count; index++)
        {
            var parts = Assert.IsType<List<WordPart>>(expanded[index].Parts);
            Assert.Equal(partCount, parts.Count);
            Assert.Equal(partCount, parts.Capacity);
            Assert.Equal((index == 0 ? "a" : "b") + new string('1', 64) + "x2",
                string.Concat(parts.Select(static part => part.GetUtf8Text())));
            if (middleKind == WordPartKind.SingleQuoted)
                Assert.Equal(middleKind, parts[1].Kind);
        }
    }

    [Fact]
    public void GeneratedEscapeRebuildsWideTailsWithinTheirAllowance()
    {
        var source = "printf '<%s>' {001..032}\"head\"{Y..a..3}"
            + string.Concat(Enumerable.Repeat("\"z\"", 256));
        var command = Assert.IsType<SimpleCommand>(Assert.Single(Parser.Parse(source).Commands));
        var word = command.Words[^1];
        var governor = new MemoryGovernor(6_660_000);
        using var owner = governor.CreateScope();
        using var retained = owner.Reserve(4096);
        var memory = new EvaluationMemory(owner);

        var expanded = BraceExpansion.Expand(word, memory, CancellationToken.None);

        Assert.Equal(96, expanded.Count);
        Assert.Equal("001", expanded[0].Parts[0].GetUtf8Text());
        Assert.Equal("032", expanded[^1].Parts[0].GetUtf8Text());
        Assert.Equal("head", word.Parts[1].GetUtf8Text());
        Assert.All(expanded, result => Assert.Same(word.Parts[1], result.Parts[1]));
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void RefusedScanReleasesItsOwnChargeBeforeCallerDisposal()
    {
        var governor = new MemoryGovernor(12288);
        using var owner = governor.CreateScope();
        using var retained = owner.Reserve(4096);
        var memory = new EvaluationMemory(owner);
        var word = new Word([WordPart.FromText(WordPartKind.Unquoted, new string('{', 128) + "x" + new string('}', 128))]);

        Assert.Throws<MemoryBudgetExceededException>(() => BraceExpansion.Expand(word, memory, CancellationToken.None));
        Assert.True(governor.PeakBytes > 4096);
        Assert.Equal(4096, governor.ReservedBytes);
    }

    [Fact]
    public void ExpansionHonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() =>
            BraceExpansion.Expand(new Word([WordPart.FromText(WordPartKind.Unquoted, "{1..1000}")]),
                new EvaluationMemory(new MemoryGovernor(TestMemoryBudget.EvaluationBytes)), cancellation.Token));
    }
}
