using Lokad.Bash.Files;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Tests.EndToEnd;

public sealed class ConditionalEvaluationTestsEndToEnd
{
    [Fact]
    public async Task ConditionalEvaluation_EmptyExpressionIsASyntaxError()
    {
        var result = await RunCommandUnitConditionAsync(string.Empty);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("syntax error", result.StdErr);
    }

    [Fact]
    public async Task ConditionalEvaluation_SingleTokenNonEmptyIsTrue()
    {
        var result = await RunCommandUnitConditionAsync("value");
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("set --", "<1><1><0>")]
    [InlineData("set -- ''", "<1><1><0>")]
    [InlineData("set -- '' ''", "<0><0><1>")]
    public async Task ConditionalLengthPredicatesCountSpacesBetweenEmptyFields(string setup, string expected)
    {
        var result = await EvaluationTestHelper.RunPreparedWithoutFixturesAsync($"""
            {setup}
            [[ "$@" ]]
            printf '<%s>' "$?"
            [[ -n "$@" ]]
            printf '<%s>' "$?"
            [[ -z "$@" ]]
            printf '<%s>' "$?"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ConditionalEvaluation_ParseError_UnterminatedQuote()
    {
        var result = await RunCommandUnitConditionAsync("\"unterminated");
        Assert.NotEqual(0, result.ExitCode);
    }

    [Fact]
    public async Task ConditionalEvaluation_ParseError_UnbalancedParenthesis()
    {
        var result = await RunCommandUnitConditionAsync("( -n a");
        Assert.NotEqual(0, result.ExitCode);
    }

    [Fact]
    public async Task ConditionalEvaluation_ParseError_MissingOperand()
    {
        var result = await RunCommandUnitConditionAsync("-n");
        Assert.NotEqual(0, result.ExitCode);
    }

    [Fact]
    public async Task ConditionalEvaluation_RespectsOperatorPrecedence()
    {
        var result = await RunCommandUnitConditionAsync("-n a || -n \"\" && -n b");
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task ConditionalEvaluation_ParenthesesOverridePrecedence()
    {
        var result = await RunCommandUnitConditionAsync("( -n \"\" || -n a ) && -n \"\"");
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public async Task ConditionalEvaluation_NotOperatorNegates()
    {
        var result = await RunCommandUnitConditionAsync("! -n a");
        Assert.Equal(1, result.ExitCode);
    }

    [Theory]
    [MemberData(nameof(PatternMatchData))]
    public async Task ConditionalEvaluation_EvaluatesPatternMatches(
        string left,
        string op,
        string right,
        bool expected)
    {
        var result = await RunCommandUnitConditionAsync($"{left} {op} {right}");
        Assert.Equal(expected ? 0 : 1, result.ExitCode);
    }

    [Theory]
    [InlineData("set -- 'a*' z; IFS=:", "'a* z' == $@", "'aab z' == $@")]
    [InlineData("a=('a*' z); IFS=$'\\t '", "'a* z-more' == ${a[@]}*", "'aab z-more' == ${a[@]}*")]
    [InlineData("a=('a.' z); IFS=:", "'a. z' =~ ^${a[@]}$", "'ab z' =~ ^${a[@]}$")]
    [InlineData("a=('a*' z); IFS=", "'a*z' == ${a[*]}", "'aabz' == ${a[*]}")]
    [InlineData("set -- 'a*' z; IFS=", "'aabz' == $*", "'bz' == $*")]
    [InlineData("set -- 'a*' z; IFS=:; unset missing", "'a* z' == ${missing:-$@}", "'aab z' == ${missing:-$@}")]
    [InlineData("a=('a*' ''); IFS=:", "'aab' == ${a[@]:0}", "'aab' == ${a[@]}")]
    [InlineData("a=('a*' ''); IFS=:", "'AAB' == ${a[@]^}", "'bab' == ${a[@]^}")]
    [InlineData("a=('a*' z); IFS=", "'A*Z' == ${a[*]@U}", "'AABZ' == ${a[*]@U}")]
    [InlineData("declare -A a=([x]='a*b'); IFS=", "\"'a*b'\" == ${a[*]@Q}", "\"'a1b'\" == ${a[*]@Q}")]
    [InlineData("set -- 'a*' z; IFS=' :'", "'aab z' == $@", "'aab z' != $@")]
    public async Task ConditionalPatternOperandsRetainAggregateQuoteAndFieldBoundaries(
        string setup, string matches, string misses)
    {
        var script = $"{setup}\n[[ {matches} ]]\nprintf '<%s>' \"$?\"\n[[ {misses} ]]\nprintf '<%s>' \"$?\"\n";
        var result = await EvaluationTestHelper.RunPreparedWithoutFixturesAsync(script);

        Assert.Equal("<0><1>", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [MemberData(nameof(RegexMatchData))]
    public async Task ConditionalEvaluation_EvaluatesRegexMatches(
        string left,
        string op,
        string right,
        bool expected)
    {
        var result = await RunCommandUnitConditionAsync($"{left} {op} {right}");
        Assert.Equal(expected ? 0 : 1, result.ExitCode);
    }

    [Theory]
    [MemberData(nameof(NumericComparisonData))]
    public async Task ConditionalEvaluation_EvaluatesNumericComparisons(
        string left,
        string op,
        string right,
        bool expected)
    {
        var result = await RunCommandUnitConditionAsync($"{left} {op} {right}");
        Assert.Equal(expected ? 0 : 1, result.ExitCode);
    }

    [Theory]
    [MemberData(nameof(StringComparisonData))]
    public async Task ConditionalEvaluation_EvaluatesStringComparisons(
        string left,
        string op,
        string right,
        bool expected)
    {
        var result = await RunCommandUnitConditionAsync($"{left} {op} {right}");
        Assert.Equal(expected ? 0 : 1, result.ExitCode);
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("-L")]
    public async Task ConditionalEvaluation_QueriesLinkAliasesWithoutFollowingTheFinalLink(string op)
    {
        var host = new TestOperationVisitor([]);
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.SymbolicLink));
        var evaluation = new Evaluation.Evaluation(Parser.Parse($"[[ {op} /link ]]"));

        await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, evaluation.LastExitCode);
        var lookup = Assert.Single(Assert.Single(host.PathInfoBatches));
        Assert.Equal("/link", lookup.Path);
        Assert.Equal(FileLinkFollowing.NoFollow, lookup.LinkFollowing);
    }

    [Fact]
    public async Task ConditionalEvaluation_RejectsAPathAsATerminalDescriptor()
    {
        await using var host = EndToEndHarness.BuildTree([("/file", "content\n")]);
        var result = await RunCommandUnitConditionAsync("-t /file", host);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ConditionalEvaluation_RecognizesDistinctFiles()
    {
        var now = DateTimeOffset.UtcNow;
        var tree = EndToEndHarness.BuildTree(
            [("/dir", now)],
            [("/left", "one\n", now), ("/right", "two\n", now)]);
        var result = await EndToEndHarness.RunScriptAsync("[[ /left -ef /right ]]", tree);
        Assert.Equal(1, result.ExitCode);
    }

    [Theory]
    [InlineData("old", "-ot", "new", 0)]
    [InlineData("new", "-nt", "old", 0)]
    [InlineData("old", "-nt", "new", 1)]
    [InlineData("new", "-ot", "old", 1)]
    [InlineData("new", "-nt", "same", 1)]
    [InlineData("new", "-ot", "same", 1)]
    [InlineData("new", "-nt", "new", 1)]
    [InlineData("new", "-ot", "new", 1)]
    [InlineData("new", "-nt", "missing", 0)]
    [InlineData("missing", "-ot", "new", 0)]
    [InlineData("new", "-ot", "missing", 1)]
    [InlineData("missing", "-nt", "new", 1)]
    [InlineData("missing", "-nt", "also-missing", 1)]
    [InlineData("missing", "-ot", "also-missing", 1)]
    [InlineData("dir", "-ot", "new", 0)]
    [InlineData("new", "-nt", "dir", 0)]
    [InlineData("new", "-nt", "", 0)]
    [InlineData("", "-ot", "new", 0)]
    [InlineData("new", "-ot", "", 1)]
    [InlineData("", "-nt", "new", 1)]
    [InlineData("", "-nt", "missing", 1)]
    [InlineData("missing", "-ot", "", 1)]
    [InlineData("", "-nt", "", 1)]
    [InlineData("", "-ot", "", 1)]
    [InlineData("new/", "-nt", "missing", 1)]
    [InlineData("missing", "-ot", "new/", 1)]
    [InlineData("new", "-nt", "old/", 0)]
    [InlineData("old/", "-ot", "new", 0)]
    [InlineData("dir/", "-ot", "new", 0)]
    [InlineData("new", "-nt", "dir/", 0)]
    [InlineData("missing-parent/../new", "-nt", "missing", 1)]
    [InlineData("missing", "-ot", "missing-parent/../new", 1)]
    [InlineData("new", "-nt", "missing-parent/../old", 0)]
    [InlineData("missing-parent/../old", "-ot", "new", 0)]
    [InlineData("old/../new", "-nt", "missing", 1)]
    [InlineData("missing", "-ot", "old/../new", 1)]
    [InlineData("dir/../new", "-nt", "old", 0)]
    [InlineData("old", "-ot", "dir/../new", 0)]
    [InlineData("../new", "-nt", "old", 0)]
    [InlineData("old", "-ot", "../../dir/../new", 0)]
    [InlineData("missing-parent/../../new", "-nt", "missing", 1)]
    [InlineData("missing", "-ot", "../old/../new", 1)]
    public async Task FileTimeComparisons_UseModificationTimesAndMissingOperandRules(
        string left, string op, string right, int expected)
    {
        var oldTime = DateTimeOffset.UnixEpoch;
        var newTime = oldTime.AddSeconds(1);
        await using var tree = EndToEndHarness.BuildTree(
            [("/dir", oldTime)],
            [("/old", "one\n", oldTime), ("/new", "two\n", newTime), ("/same", "three\n", newTime)]);
        var leftOperand = left.Length == 0 ? "''" : $"/{left}";
        var rightOperand = right.Length == 0 ? "''" : $"/{right}";
        foreach (var script in new[]
        {
            $"test {leftOperand} {op} {rightOperand}",
            $"[[ {leftOperand} {op} {rightOperand} ]]"
        })
        {
            var result = await EndToEndHarness.RunScriptAsync(script, tree);
            Assert.Equal(expected, result.ExitCode);
            Assert.Empty(result.StdOut);
            Assert.Empty(result.StdErr);
        }
    }

    [Fact]
    public async Task ConditionalEvaluation_CompletesFileTestsWithLogicalOperators()
    {
        var tree = EndToEndHarness.BuildTree(["/dir"], [("/file", "content\n")]);
        var result = await EndToEndHarness.RunScriptAsync("[[ -f /file && -n a ]]", tree);
        Assert.Equal(0, result.ExitCode);
    }

    public static IEnumerable<object[]> NumericComparisonData()
    {
        yield return ["1", "-eq", "1", true];
        yield return ["1", "-ne", "2", true];
        yield return ["1", "-lt", "2", true];
        yield return ["2", "-le", "2", true];
        yield return ["3", "-gt", "2", true];
        yield return ["3", "-ge", "3", true];
        yield return ["-2", "-lt", "0", true];
        yield return ["-1", "-gt", "1", false];
    }

    public static IEnumerable<object[]> StringComparisonData()
    {
        yield return ["a", "=", "a", true];
        yield return ["a", "==", "a", true];
        yield return ["a", "!=", "b", true];
        yield return ["a", "<", "b", true];
        yield return ["b", ">", "a", true];
    }

    public static IEnumerable<object[]> PatternMatchData()
    {
        yield return ["foo", "==", "f*", true];
        yield return ["foo", "==", "f?o", true];
        yield return ["foo", "==", "f[oa]o", true];
        yield return ["foo", "!=", "f*", false];
        yield return ["bar", "!=", "f*", true];
    }

    public static IEnumerable<object[]> RegexMatchData()
    {
        yield return ["foo", "=~", "^f.*o$", true];
        yield return ["foo", "=~", "^bar", false];
    }

    [Theory]
    [InlineData("test -a /dir && [[ -e /file ]]", 0)]
    [InlineData("[ -f /file ] && [[ -d /dir ]]", 0)]
    [InlineData("test -d /file || [[ -f /dir ]]", 1)]
    [InlineData("test -e /missing || [[ -a /missing ]]", 1)]
    [InlineData("[[ ! -b /file && ! -c /dir && ! -p /missing && ! -S /file ]]", 0)]
    public async Task PathKinds_DistinguishFilesDirectoriesAndMissingPaths(string script, int exitCode)
    {
        var tree = EndToEndHarness.BuildTree(["/dir"], [("/file", "content\n")]);
        var result = await EndToEndHarness.RunScriptAsync(script, tree);
        Assert.Equal(exitCode, result.ExitCode);
    }

    [Theory]
    [InlineData("file", 0)]
    [InlineData("empty", 1)]
    [InlineData("missing", 1)]
    [InlineData("dir", 1)]
    [InlineData("''", 1)]
    [InlineData("file/", 1)]
    [InlineData("file/.", 1)]
    [InlineData("file/../file", 1)]
    [InlineData("missing/../file", 1)]
    [InlineData("dir/../file", 0)]
    [InlineData("dir//../file", 0)]
    [InlineData("/../../file", 0)]
    [InlineData("dir/../../file", 0)]
    public async Task NonEmptyPredicates_PreserveSizeAndTraversalSemantics(string operand, int exitCode)
    {
        foreach (var format in new[] { "test -s {0}", "[[ -s {0} ]]" })
        {
            await using var tree = EndToEndHarness.BuildTree(["/dir"], [("/file", "content"), ("/empty", "")]);
            var result = await EndToEndHarness.RunScriptAsync(string.Format(format, operand), tree);
            Assert.Equal(exitCode, result.ExitCode);
            Assert.Empty(result.StdOut);
            Assert.Empty(result.StdErr);
        }
    }

    private static async Task<(int ExitCode, string StdErr)> RunCommandUnitConditionAsync(string expression)
    {
        await using var host = new TestHost();
        return await RunCommandUnitConditionAsync(expression, host);
    }

    private static async Task<(int ExitCode, string StdErr)> RunCommandUnitConditionAsync(string expression, TestHost host)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var script = string.IsNullOrEmpty(expression) ? "[[ ]]" : $"[[ {expression} ]]";
        var result = await host.RunAsync(script, deadline.Token);
        return (result.ExitCode, host.StandardError.TextContent);
    }
}
