using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Tree;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class ParameterTransformTests
{
    [Fact]
    public async Task GlobalLiteralByteReplacementPreservesOtherBytesAcrossBlocks()
    {
        var input = new byte[8195];
        input.AsSpan().Fill((byte)'a');
        input[0] = 0xff;
        "é"u8.CopyTo(input.AsSpan(4096));
        input[^1] = (byte)'A';
        var expected = input.Select(value => value == (byte)'a' ? (byte)'b' : value).ToArray();

        await MeasureFieldsAsync("\"${x//a/b}\"",
            variables => Assert.True(variables.TrySetScalar("x", ShellValue.FromBytes(input))),
            fields => Assert.Equal(expected, Assert.Single(Assert.Single(fields).Segments).Content.Bytes.ToArray()));
    }

    [Theory]
    [InlineData("x='éλtail'; printf '<%s><%s>' \"${x#é?}\" \"${x/é?/R}\"", "3C7461696C3E3C527461696C3E")]
    [InlineData("x='éA'; pattern=$'\\251?'; printf '<%s><%s>' \"${x%$pattern}\" \"${x/$pattern/R}\"", "3CC33E3CC3523E")]
    [InlineData("x=$'éλ\\377tail'; printf '<%s><%s>' \"${x#é?}\" \"${x/é?/R}\"", "3CBBFF7461696C3E3C52BBFF7461696C3E")]
    public async Task RemovalAndReplacementSelectCharacterModeFromPatternAndSubject(string script, string expectedHex)
    {
        await using var host = new TestHost();

        var result = await EndToEndHarness.RunScriptBytesAsync(script, host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(expectedHex), result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData(":", "<a!ba><&!ba><&ba>")]
    [InlineData("shopt -u patsub_replacement", "<&!ba><&!ba><\\&ba>")]
    [InlineData("shopt -u patsub_replacement; shopt -s patsub_replacement", "<a!ba><&!ba><&ba>")]
    public async Task ReplacementOptionControlsMatchAndEscapeProcessing(string options, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            {{options}}
            value=aba
            escaped='\&'
            printf '<%s>' "${value/a/&!}" "${value/a/'&!'}" "${value/a/$escaped}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task UnquotedReplacementScalarPreservesAllStoredBytes()
    {
        byte[] replacement = [0xff, 1, (byte)'&', 0x7f, (byte)'\\', (byte)'&', (byte)' '];
        byte[] expected = [0xff, 1, (byte)'x', 0x7f, (byte)'&', (byte)' ', (byte)'y'];
        await MeasureFieldsAsync("\"${x/x/$replacement}\"", variables =>
        {
            Assert.True(variables.TrySetScalar("x", ShellValue.FromText("xy")));
            Assert.True(variables.TrySetScalar("replacement", ShellValue.FromBytes(replacement)));
        }, fields => Assert.Equal(expected, Assert.Single(Assert.Single(fields).Segments).Content.Bytes.ToArray()));
    }

    [Theory]
    [InlineData("-s", "<preapost&endba><pre&post\\&endba><preapost&endba><arraba><ba><newaba><b>")]
    [InlineData("-u", "<pre&post\\&endba><pre&post\\&endba><pre&post\\&endba><arr&ba><ba><new&ba><b>")]
    public async Task ReplacementUsesTheCurrentScalarAndPreservesQuotedAndAliasedOperands(string option, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            shopt {{option}} patsub_replacement
            value=aba
            template='pre&post\&end'
            declare -n alias=template
            array=([0]='arr&')
            empty=''
            printf '<%s>' "${value/a/$template}" "${value/a/"$template"}" "${value/a/$alias}" "${value/a/$array}" "${value/a/$empty}"
            template='new&'
            printf '<%s>' "${value/a/$template}" "${value//a}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ScalarReplacementKeepsAnEmptyQuotedArgumentAndTheMatchedSpelling()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            shopt -s patsub_replacement nocasematch
            value=x
            replacement=''
            set -- "${value//x/$replacement}" next
            printf '%s:<%s>:<%s>|' "$#" "$1" "$2"
            value=x.X
            replacement='new&'
            assigned=${value//x/$replacement}
            printf '<%s><%s>' "$assigned" "${value//x/$replacement}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("2:<>:<next>|<newx.newX><newx.newX>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task MissingReplacementStillReportsAnUnboundVariableOnAMiss()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            set -u
            value=present
            printf '<%s>' "${value/x/$missing}"
            printf after
            """);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal("line 3: missing: unbound variable\n", result.StdErr);
    }

    [Fact]
    public async Task WideReplacementTemplateReplaysAcrossMatchesAndPositionalFields()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            set -- a .b ab
            template='pre&|\&|\\|&|&|&|&|&|\q|\'
            printf '<%s>' "${@//[ab]/$template}"
            """);

        var a = Apply("a");
        var b = Apply("b");
        Assert.Equal($"<{a}><.{b}><{a}{b}>", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);

        static string Apply(string capture) => $"pre{capture}|&|\\|{capture}|{capture}|{capture}|{capture}|{capture}|\\q|\\";
    }

    [Fact]
    public async Task ReplacementOperandIsReachedWhenEveryPatternMatchMisses()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            set -- ab ba
            unset reached
            printf '<%s>' "${@//z/${reached:=&}}"
            printf ':%s' "$reached"
            """);

        Assert.Equal("<ab><ba>:&", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData(":", "<a*x! a*y! A*Z A*X z><a*x! a*y A*Z A*X z>")]
    [InlineData("shopt -s nocasematch", "<a*x! a*y! A*Z! A*X! z><a*x! a*y A*Z A*X! z>")]
    public async Task ReplacementDistinguishesEscapedWildcardFromReachedWildcard(string options, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            {{options}}
            value='a*x a*y A*Z A*X z'
            glob='a\*?'
            literal='a\*x'
            printf '<%s>' "${value//$glob/&!}" "${value//$literal/&!}"
            """);

        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData(":", "< & \u007fba>")]
    [InlineData("shopt -u patsub_replacement", "< & ba>")]
    public async Task ReplacementOptionControlsEmptyAggregateFields(string options, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            {{options}}
            value=aba
            set -- '' '&' ''
            IFS=:
            printf '<%s>' "${value/a/"$@"}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ReplacementOptionPersistsOutsideFunctionAndIsInheritedByCaptures()
    {
        var result = await EvaluationTestHelper.RunAsync("""
            value=aba
            f() { local -; shopt -u patsub_replacement; }
            f
            shopt -p patsub_replacement
            printf '<%s><%s><%s>' "$(printf %s "${value/a/&!}")" \
                "$(shopt -s patsub_replacement; printf %s "${value/a/&!}")" "${value/a/&!}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("shopt -u patsub_replacement\n<&!ba><a!ba><&!ba>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("^")]
    [InlineData("^^")]
    [InlineData("@U")]
    public async Task UnchangedCaseConversionUsesOrdinaryExpansionWorkspace(string operation)
    {
        var subject = new string('A', 16 * 1024);
        var plain = await MeasureAsync("\"$x\"");
        var converted = await MeasureAsync($"\"${{x{operation}}}\"");
        Assert.InRange(converted - plain, 0, 4096);

        async Task<long> MeasureAsync(string source)
        {
            var governor = new MemoryGovernor(4 * 1024 * 1024);
            using var owner = governor.CreateScope();
            var evaluation = new Eval(Parser.Parse(string.Empty));
            evaluation.Memory.Budget = owner;
            var variables = Variables.CreateEmpty();
            Assert.True(variables.TrySetScalar("x", ShellValue.FromText(subject)));
            var scope = new ScopedEvaluation(evaluation, variables, default);
            var tokenizer = new Tokenizer(ShellSource.FromText(source));
            Assert.True(tokenizer.NextToken().TryGetWordToken(out var token));
            var word = Assert.IsType<WordToken>(token).Word;

            long workspace;
            using (evaluation.Memory.BeginCommand(scope))
            {
                var before = evaluation.Memory.Workspace.Bytes;
                var result = await WordExpansion.ExpandAsync(word, scope, ExpansionPurpose.Scalar);
                workspace = evaluation.Memory.Workspace.Bytes - before;
                Assert.Equal(subject, result.ToUtf8String());
            }
            evaluation.Memory.Finish(retainVariables: false);
            Assert.Equal(0, governor.ReservedBytes);
            return workspace;
        }
    }

    [Theory]
    [InlineData(true, 4095)]
    [InlineData(true, 4096)]
    [InlineData(false, 4097)]
    public async Task CaseConversionResumesAfterUnchangedAscii(bool uppercase, int asciiLength)
    {
        var ascii = new byte[asciiLength];
        ascii.AsSpan().Fill(uppercase ? (byte)'X' : (byte)'x');
        byte[] input = [.. ascii, 0xff, .. (uppercase ? "éa"u8 : "KA"u8), .. ascii, (byte)'!'];
        byte[] expected = [.. ascii, 0xff, .. (uppercase ? "ÉA"u8 : "ka"u8), .. ascii, (byte)'!'];
        var source = uppercase ? "\"${x@U}\"" : "\"${x@L}\"";

        await MeasureFieldsAsync(source,
            variables => Assert.True(variables.TrySetScalar("x", ShellValue.FromBytes(input))),
            words => Assert.Equal(expected, Assert.Single(Assert.Single(words).Segments).Content.Bytes.ToArray()));
    }

    [Theory]
    [InlineData("A", 65)]
    [InlineData("$'\\377'", 255)]
    public async Task CapitalizedAssignmentLowersAsciiAfterTheFirstCharacter(string first, int firstByte)
    {
        var middle = new string('x', 4096);
        var script = $"declare -c value; value={first}{middle}B; printf '%s' \"$value\"";
        var result = await EndToEndHarness.RunScriptBytesAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal<byte>([(byte)firstByte, .. System.Text.Encoding.ASCII.GetBytes(middle), (byte)'b'],
            result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task UnchangedArrayCaseConversionUsesOrdinaryFieldWorkspace()
    {
        var values = Enumerable.Range(0, 512).Select(index => ShellValue.FromText($"ITEM {index}")).ToArray();
        var plain = await MeasureArrayFieldsAsync("\"${items[@]}\"", values, CheckFields);
        var converted = await MeasureArrayFieldsAsync("\"${items[@]^^}\"", values, CheckFields);

        Assert.InRange(converted - plain, 0, 4096);

        void CheckFields(IReadOnlyList<ExpandedWord> words)
        {
            Assert.Equal(values.Length, words.Count);
            for (var index = 0; index < values.Length; index++)
            {
                var field = Assert.Single(words[index].Segments);
                Assert.True(field.IsGlobQuoted);
                Assert.Equal(values[index], field.Content);
            }
        }
    }

    [Theory]
    [InlineData("\\377", 0xff)]
    [InlineData("\u0001\u007f", 0x7f)]
    public async Task JoinedEscapeConversionRetainsOnlyEmittedWorkspace(string suffix, byte decodedSuffix)
    {
        const int count = 128;
        const int prefixLength = 256;
        var raw = ShellValue.FromText(new string('A', prefixLength) + suffix);
        var decodedBytes = new byte[prefixLength + 1];
        decodedBytes.AsSpan(0, prefixLength).Fill((byte)'A');
        decodedBytes[^1] = decodedSuffix;
        var decoded = ShellValue.FromBytes(decodedBytes);
        var plain = await MeasureArrayFieldsAsync("\"${items[*]}\"",
            Enumerable.Repeat(decoded, count).ToArray(), CheckJoined);
        var converted = await MeasureArrayFieldsAsync("\"${items[*]@E}\"",
            Enumerable.Repeat(raw, count).ToArray(), CheckJoined);

        Assert.InRange(converted - plain, 0, 4096);

        void CheckJoined(IReadOnlyList<ExpandedWord> words)
        {
            var field = Assert.Single(Assert.Single(words).Segments);
            Assert.True(field.IsGlobQuoted);
            var bytes = field.Content.Bytes.Span;
            Assert.Equal(count * (decoded.Bytes.Length + 1) - 1, bytes.Length);
            for (var index = 0; index < count; index++)
            {
                if (index != 0)
                    Assert.Equal((byte)':', bytes[index * (decoded.Bytes.Length + 1) - 1]);
                Assert.True(bytes.Slice(index * (decoded.Bytes.Length + 1), decoded.Bytes.Length)
                    .SequenceEqual(decoded.Bytes.Span));
            }
        }
    }

    [Theory]
    [InlineData(":", "\u0001 ")]
    [InlineData("", " ")]
    public async Task EscapeTransformationDistinguishesLiteralAndDecodedQuoteBytes(string ifs, string escapedSpace)
    {
        var result = await EndToEndHarness.RunScriptAsync($$"""
            IFS='{{ifs}}'
            value=$'\001\177|\001\001|\001 |\\001\\177|\\001\177|\001\\001\177'
            printf '<%s>' "${value@E}"
            """, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<\u007f|\u0001|{escapedSpace}|\u0001\u007f|\u0001\u007f|\u0001\u007f>", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("@", "<\u0001c\u0001 \u0001\u0001x \u007f>")]
    [InlineData("*", "<\u0001c\u0001:\u0001\u0001x\u0001:\u007f>")]
    public async Task EscapeTransformationRetainsQuoteBytesInAnUnquotedAggregateNamerefAssignment(string selector, string expected)
    {
        var result = await EndToEndHarness.RunScriptAsync($$"""
            IFS=:
            items=($'c\001' $'\001\001x' $'\001\177')
            declare -n ref='items[{{selector}}]'
            result=${ref@E}
            printf '<%s>' "$result"
            """, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task EscapeTransformationDecodesBracedHexInsideSelectedValues()
    {
        var result = await EndToEndHarness.RunScriptAsync("""
            items=('\x{41}' '\x{1042}' 'x\x{}tail' '\x{43')
            printf '[%s]' "${items[@]@E}"
            """, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[A][B][x][C]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("@", 2 * 1024 * 1024)]
    [InlineData("*", 5 * 512 * 1024)]
    public async Task NextProjectedFieldUsesTheAllowanceFromTheConsumedField(string aggregate, long limit)
    {
        const int width = 150 * 1024;
        var bytes = new byte[width];
        bytes.AsSpan().Fill((byte)'a');
        bytes[^2] = 0xff;
        bytes[^1] = (byte)'\r';
        var raw = ShellValue.FromBytes(bytes);
        await MeasureFieldsAsync($"\"${{items[{aggregate}]^^}}\"",
            variables => Assert.True(variables.TryAssignArray("items", [raw, raw], ArrayKind.Indexed)),
            Check, new MemoryGovernor(limit));

        void Check(IReadOnlyList<ExpandedWord> words)
        {
            if (aggregate == "@")
            {
                Assert.Equal(2, words.Count);
                Assert.All(words, word =>
                {
                    var segment = Assert.Single(word.Segments);
                    Assert.True(segment.IsGlobQuoted);
                    CheckField(segment.Content.Bytes.Span);
                });
                return;
            }
            var joined = Assert.Single(Assert.Single(words).Segments);
            Assert.True(joined.IsGlobQuoted);
            var value = joined.Content.Bytes.Span;
            Assert.Equal(2 * width + 1, value.Length);
            Assert.Equal((byte)':', value[width]);
            CheckField(value[..width]);
            CheckField(value[(width + 1)..]);
        }

        static void CheckField(ReadOnlySpan<byte> field)
        {
            Assert.Equal(width, field.Length);
            Assert.Equal(-1, field[..^2].IndexOfAnyExcept((byte)'A'));
            Assert.Equal(0xff, field[^2]);
            Assert.Equal((byte)'\r', field[^1]);
        }
    }

    [Theory]
    [InlineData("@")]
    [InlineData("*")]
    public async Task PositionalAssignmentRetainsOnlyEmittedWorkspace(string aggregate)
    {
        const string prefix = "set -- ";
        var padding = new string('x', 250);
        var values = Enumerable.Range(0, 128).Select(index => ShellValue.FromText($"{index:D3} {padding}")).ToArray();
        var rendered = values.Select(value => ShellValue.FromText($"'{value.ToUtf8String()}'")).ToArray();
        var plain = await MeasureFieldsAsync($"\"$prefix${aggregate}\"", variables =>
        {
            variables.PositionalParameters = rendered;
            Assert.True(variables.TrySetScalar("prefix", ShellValue.FromText(prefix)));
        }, CheckFields);
        var converted = await MeasureFieldsAsync($"\"${{{aggregate}@A}}\"", variables => variables.PositionalParameters = values,
            CheckFields);

        Assert.InRange(converted - plain, 0, 4096);

        void CheckFields(IReadOnlyList<ExpandedWord> words)
        {
            if (aggregate == "*")
            {
                var segment = Assert.Single(Assert.Single(words).Segments);
                Assert.True(segment.IsGlobQuoted);
                Assert.Equal(prefix + string.Join(':', rendered.Select(value => value.ToUtf8String())), segment.Content.ToUtf8String());
                return;
            }
            Assert.Equal(rendered.Length, words.Count);
            for (var index = 0; index < words.Count; index++)
            {
                var segment = Assert.Single(words[index].Segments);
                Assert.True(segment.IsGlobQuoted);
                Assert.Equal((index == 0 ? prefix : string.Empty) + rendered[index].ToUtf8String(), segment.Content.ToUtf8String());
            }
        }
    }

    private static Task<long> MeasureArrayFieldsAsync(
        string source, IReadOnlyList<ShellValue> values, Action<IReadOnlyList<ExpandedWord>> check) =>
        MeasureFieldsAsync(source, variables => Assert.True(variables.TryAssignArray("items", values, ArrayKind.Indexed)), check);

    private static Task<long> MeasureFieldsAsync(
        string source, Action<Variables> prepare, Action<IReadOnlyList<ExpandedWord>> check) =>
        MeasureFieldsAsync(source, prepare, check, new MemoryGovernor(4 * 1024 * 1024));

    private static async Task<long> MeasureFieldsAsync(
        string source, Action<Variables> prepare, Action<IReadOnlyList<ExpandedWord>> check, MemoryGovernor governor)
    {
        using var owner = governor.CreateScope();
        var evaluation = new Eval(Parser.Parse(string.Empty));
        evaluation.Memory.Budget = owner;
        var variables = Variables.CreateEmpty();
        prepare(variables);
        Assert.True(variables.TrySetScalar("IFS", ShellValue.FromText(":")));
        var scope = new ScopedEvaluation(evaluation, variables, default);
        var tokenizer = new Tokenizer(ShellSource.FromText(source));
        Assert.True(tokenizer.NextToken().TryGetWordToken(out var token));

        long workspace;
        using (evaluation.Memory.BeginCommand(scope))
        {
            var before = evaluation.Memory.Workspace.Bytes;
            var words = await WordExpansion.ExpandToWordsAsync(token.Word, scope);
            workspace = evaluation.Memory.Workspace.Bytes - before;
            check(words);
        }
        evaluation.Memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
        return workspace;
    }

    [Theory]
    [InlineData("b", true)]
    [InlineData("z", false)]
    public async Task QuotedReplacementWorkspaceFollowsEmittedBytes(string subject, bool matched)
    {
        const int width = 64 * 1024;
        var prefix = new string('x', width - 1);
        var plain = await MeasureAsync(prefix + "x");
        var withAmpersand = await MeasureAsync(prefix + "&");
        Assert.Equal(plain, withAmpersand);

        async Task<long> MeasureAsync(string replacement)
        {
            var governor = new MemoryGovernor(4 * 1024 * 1024);
            using var owner = governor.CreateScope();
            var evaluation = new Eval(Parser.Parse(string.Empty));
            evaluation.Memory.Budget = owner;
            var variables = Variables.CreateEmpty();
            Assert.True(variables.TrySetScalar("x", ShellValue.FromText(subject)));
            Assert.True(variables.TrySetScalar("r", ShellValue.FromText(replacement)));
            var scope = new ScopedEvaluation(evaluation, variables, default);
            var tokenizer = new Tokenizer(ShellSource.FromText("\"${x//b/\"$r\"}\""));
            Assert.True(tokenizer.NextToken().TryGetWordToken(out var token));
            var word = Assert.IsType<WordToken>(token).Word;

            using (evaluation.Memory.BeginCommand(scope))
            {
                var baseline = evaluation.Memory.Workspace.Bytes;
                var result = await WordExpansion.ExpandAsync(word, scope, ExpansionPurpose.Scalar);
                Assert.Equal(matched ? replacement : subject, result.ToUtf8String());
                var workspace = evaluation.Memory.Workspace.Bytes - baseline;
                // Only a match retains the emitted replacement backing.
                Assert.InRange(workspace, 0, (matched ? 6L : 4L) * width);
            }
            evaluation.Memory.Finish(retainVariables: false);
            Assert.Equal(0, governor.ReservedBytes);
            return governor.PeakBytes;
        }
    }

    [Theory]
    [InlineData(4094, false)]
    [InlineData(4095, false)]
    [InlineData(4096, false)]
    [InlineData(4094, true)]
    [InlineData(4095, true)]
    [InlineData(4096, true)]
    public async Task ReplacementMarkersPreserveLiteralRunsAcrossScanBlocks(int literalLength, bool mixed)
    {
        var literal = new string('x', literalLength);
        var quoted = mixed ? "&" : "";
        await MeasureFieldsAsync("\"${x//[ab]/$pre\"$part\"$post}\"", variables =>
        {
            Assert.True(variables.TrySetScalar("x", ShellValue.FromText("a.b")));
            Assert.True(variables.TrySetScalar("pre", ShellValue.FromText("&" + literal)));
            Assert.True(variables.TrySetScalar("part", ShellValue.FromText(quoted)));
            Assert.True(variables.TrySetScalar("post", ShellValue.FromText(@"\&\\\q&\")));
        }, words =>
        {
            var field = Assert.Single(Assert.Single(words).Segments);
            Assert.Equal(Replace("a") + "." + Replace("b"), field.Content.ToUtf8String());
        });

        string Replace(string match) => match + literal + quoted + @"&\\q" + match + "\\";
    }

    [Fact]
    public async Task EscapeDecodingKeepsThePlainByteValue()
    {
        var bytes = new byte[16 * 1024];
        bytes.AsSpan().Fill(0xff);
        var original = ShellValue.FromBytes(bytes);
        var governor = new MemoryGovernor(4 * 1024 * 1024);
        using var owner = governor.CreateScope();
        var evaluation = new Eval(Parser.Parse(string.Empty));
        evaluation.Memory.Budget = owner;
        var variables = Variables.CreateEmpty();
        Assert.True(variables.TrySetScalar("x", original));
        var scope = new ScopedEvaluation(evaluation, variables, default);
        var tokenizer = new Tokenizer(ShellSource.FromText("\"${x@E}\""));
        Assert.True(tokenizer.NextToken().TryGetWordToken(out var token));
        var word = Assert.IsType<WordToken>(token).Word;

        using (evaluation.Memory.BeginCommand(scope))
        {
            var result = await WordExpansion.ExpandAsync(word, scope, ExpansionPurpose.Scalar);
            Assert.True(original.Bytes.Equals(result.Bytes));
        }
        evaluation.Memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValueQuotingAdmitsTheActualRenderedBytesBeforeOpeningOutput(bool denseEscapes)
    {
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var state = new Eval(Parser.Parse("""printf before; : "${value@Q}" >effect"""));
        var bytes = new byte[32 * 1024];
        bytes.AsSpan().Fill(denseEscapes ? (byte)0xff : (byte)'x');
        state.SetVariable("value", ShellValue.FromBytes(bytes));

        var result = await new Engine().RunAsync(state, host, owner, CancellationToken.None);

        Assert.Equal(denseEscapes ? 1 : 0, result.ExitCode);
        Assert.Equal("before", host.StandardOutput.TextContent);
        Assert.Equal(denseEscapes, host.StandardError.TextContent.Contains("shared memory", StringComparison.Ordinal));
        Assert.Equal(!denseEscapes, host.CaptureEntries().ContainsKey("effect"));
        Assert.Equal(bytes, state.Variables["value"].Bytes.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("""x=; declare y; export z; show "${x@A}" "${y@A}" "${z@A}" "${missing@A}" """,
        "<4>[x=''][][declare -x z][]\n")]
    [InlineData("""a=([4]='two words'); readonly a; show "${a@a}" "${a[9]@a}" "${a[@]@a}"; show "${a[4]@A}" "${a[9]@A}" """,
        "<3>[ar][ar][ar]\n<2>[declare -ar a='two words'][declare -ar a]\n")]
    [InlineData("""a=('two words'); show "pre${a[@]@A}post"; IFS=:; show "${a[@]@A}"; show "${a[*]@A}" """,
        "<3>[predeclare][-a][a=([0]=\"two words\")post]\n<1>[declare -a a=([0]=\"two words\")]\n<1>[declare -a a=([0]=\"two words\")]\n")]
    [InlineData("""declare -a a; show "${a[@]@a}"; show "${a[@]@A}"; a=(); show "${a[@]@a}"; show "${a[@]@A}"; show "${a[@]@K}" """,
        "<1>[a]\n<3>[declare][-a][a]\n<0>\n<3>[declare][-a][a=()]\n<0>\n")]
    [InlineData("""a=([4]='two words' [12]=''); d="${a[*]@A}"; unset a; eval "$d"; show "${a[4]}" "${a[12]+present}" "${!a[@]}" """,
        "<4>[two words][present][4][12]\n")]
    [InlineData("""a=([9223372036854775807]=last [2]='' [10]=ten [0]=zero); show "${!a[@]}"; IFS=:; show "${!a[*]}"; show "${a[@]@k}"; show "${a[@]@K}" """,
        "<4>[0][2][10][9223372036854775807]\n<1>[0:2:10:9223372036854775807]\n<8>[0][zero][2][][10][ten][9223372036854775807][last]\n<1>[0 \"zero\" 2 \"\" 10 \"ten\" 9223372036854775807 \"last\"]\n")]
    [InlineData("""a=([4]='two words' [9]=''); show "${a[@]@K}"; show "pre${a[@]@k}post"; show pre${a[@]@k}post""",
        "<1>[4 \"two words\" 9 \"\"]\n<4>[pre4][two words][9][post]\n<5>[pre4][two][words][9][post]\n")]
    [InlineData("""declare -A m=(['b key']='two words' ['a key']=''); show "${m[@]@K}"; show "${m[@]@k}"; show "${m[*]@A}" """,
        "<1>[\"a key\" \"\" \"b key\" \"two words\" ]\n<4>[a key][][b key][two words]\n<1>[declare -A m=([\"a key\"]=\"\" [\"b key\"]=\"two words\" )]\n")]
    [InlineData("""a=([4]='two words' [9]=''); IFS=:; x="${a[@]@k}"; show "$x"; [[ ${a[@]@k} == '4 two words 9 ' ]] && show match""",
        "<1>[4:two words:9:]\n<1>[match]\n")]
    [InlineData("""a=(one two ''); IFS=:; x="${a[@]@a}"; show "$x"; show "${a[@]@a}"; show "${a[*]@a}" """,
        "<1>[a:a:a]\n<3>[a][a][a]\n<1>[a:a:a]\n")]
    [InlineData("""set -- 'first value' ''; show "${@@A}"; IFS=:; show "${*@A}"; show "${@@a}" """,
        "<4>[set][--]['first value']['']\n<1>[set -- 'first value':'']\n<2>[][]\n")]
    [InlineData("""a=(zero one two); declare -n r='a[i++]'; i=0; show "${r@A}" "$i"; i=0; show "${!r@A}" "$i"; i=0; p='a[i++]'; show "${!p@A}" "$i" """,
        "<2>[][1]\n<2>[declare -a a='zero'][1]\n<2>[declare -a a='one'][2]\n")]
    [InlineData("""export x=value; declare -n r=x; show "${r@A}" "${!r@A}" "${!r@K}" """,
        "<3>[declare -x x='value'][declare -x x='x']['x']\n")]
    [InlineData("""declare -x v; declare -n r=v; set -u; show "${!r@A}" "${!r@a}"; v=; show "${!r@A}" """,
        "<2>[declare -x v][x]\n<1>[declare -x v='v']\n")]
    [InlineData("""declare -x v; p=v; show "${!p@A}" "${!p@a}" """,
        "<2>[][]\n")]
    [InlineData("""p='v[@]'; set -u; show "${!p@A}"; show "${!p@a}"; declare -x v; show "${!p@A}" "${!p@a}" """,
        "<0>\n<0>\n<2>[declare -x v][x]\n")]
    [InlineData("""v=; p='v[@]'; show "${!p@a}"; show "${!p@A}"; p='v[*]'; show "${!p@a}" """,
        "<0>\n<1>[v='']\n<1>[]\n")]
    [InlineData("""a=([2]=word [4]=''); declare -n r='a[@]'; p='a[@]'; show "${!r@k}"; show "${!p@k}" """,
        "<1>[2 word 4 \u007f]\n<4>[2][word][4][]\n")]
    [InlineData("""a=([2]=''); declare -n r='a[@]'; IFS=:; show "pre${!r@k}post"; x="${!r@k}"; show "$x" """,
        "<1>[pre2:\u007fpost]\n<1>[2:]\n")]
    [InlineData("""a=(); declare -a b; declare -n r='a[@]' s='b[@]'; p='a[@]'; show "${!r@K}"; show "${!s@K}"; show "${!p@K}" """,
        "<1>[()]\n<1>[]\n<0>\n")]
    [InlineData("""declare -A a=(); declare -n r='a[*]'; show "${!r@K}" """,
        "<1>[()]\n")]
    [InlineData("""v='two words'; declare -n r='v[@]'; p='v[@]'; show "${!p@K}" "${!r@K}"; v=; show "${!p@k}" """,
        "<2>['two words']['v[@]']\n<1>['']\n")]
    [InlineData("""declare -n r='a[@]'; p='a[@]'; set -u; show "${!r@k}"; show "${!r@K}"; show "${!p@k}" """,
        "<1>[]\n<1>[]\n<0>\n")]
    public async Task InspectionTransformsRetainSupportedFields(string script, string expected)
    {
        const string Show = """show(){ printf '<%s>' "$#"; for arg; do printf '[%s]' "$arg"; done; printf '\n'; }; """;
        var result = await EndToEndHarness.RunScriptAsync(Show + script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("@")]
    [InlineData("*")]
    public async Task ValueTransformsEmitEmptyTextForAMissingIndirectNamerefAggregate(string selector)
    {
        var result = await EndToEndHarness.RunScriptAsync($$"""
            set -u
            declare -n ref='items[{{selector}}]'
            show() { printf '<%s>' "$#"; for arg; do printf '[%s]' "$arg"; done; }
            show "${!ref@U}"
            show ${!ref@Q}
            out=${!ref@E}
            show "$out"
            """, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1>[]<0><1>[]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("@")]
    [InlineData("*")]
    public async Task CasePatternRunsForAMissingIndirectNamerefAggregate(string selector)
    {
        var result = await EndToEndHarness.RunScriptAsync($$"""
            set -u
            declare -n ref='items[{{selector}}]'
            printf '[%s]' "left${!ref^^$(printf read >pattern; printf i)}right"
            """, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[leftright]", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal("read", result.Host.ReadFile("/pattern"));
        Assert.Equal(0, result.Host.OpenFileCount);
    }

    [Theory]
    [InlineData("k")]
    [InlineData("K")]
    public async Task AnIndirectStarInspectionOfAnEmptyArrayReportsAnUnboundVariable(string transform)
    {
        await using var host = new TestHost();
        var script = "a=()\np='a[*]'\nset -u\nprintf '%s' \"${!p@" + transform + "}\"\nprintf reached";

        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal("line 4: !p: unbound variable\n", host.StandardError.TextContent);
    }

    [Fact]
    public async Task EmptyIndirectStarNounsetUsesTheReachedExpansionContext()
    {
        const string Script = """
            set -u
            items=()
            p='items[*]'
            set -- ${!p@k}
            out=${!p@Q}
            printf '[%s][%s]\n' "$#" "$out"
            ptr='*'
            other=${!ptr^^$(printf unexpected >pattern)}
            printf reached
            """;
        var result = await EndToEndHarness.RunScriptAsync(Script, EndToEndHarness.BuildTree([]));

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("[0][]\n", result.StdOut);
        Assert.Equal("line 8: !ptr: unbound variable\n", result.StdErr);
        Assert.False(result.Host.FileExists("/pattern"));
        Assert.Equal(0, result.Host.OpenFileCount);
    }

    [Theory]
    [InlineData("\"${!p}\"")]
    [InlineData("\"${!p@Q}\"")]
    [InlineData("\"${!p@a}\"")]
    public async Task AQuotedEmptyIndirectStarFailsBeforeTheCommandRuns(string expression)
    {
        var script = "set -u\np='items[*]'\nprintf '[%s]' " + expression + "\nprintf reached";
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal("line 3: !p: unbound variable\n", result.StdErr);
    }

    [Theory]
    [InlineData("items[@]", "A\u0001\u007f  b")]
    [InlineData("!pointer", "A\u0001\u007f  b")]
    [InlineData("!reference", "A\u0001\u007f  b")]
    [InlineData("@", "A\u007f  b")]
    public async Task UnquotedAtCaseAssignmentUsesSpacesAndPreservesQuoteBytes(string selection, string replaced)
    {
        var upper = "${" + selection + "^^}";
        var replace = "${" + selection + "/a/A}";
        var valueTransform = "${" + selection + "@U}";
        var result = await EndToEndHarness.RunScriptAsync($$"""
            items=($'a\177' '' b)
            set -- "${items[@]}"
            pointer='items[@]'
            declare -n reference='items[@]'
            IFS=:
            first={{upper}}
            declare second={{replace}}
            third="{{upper}}"
            fourth={{valueTransform}}
            printf '[%s]' "$first" "$second" "$third" "$fourth"
            """, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"[A\u0001\u007f  B][{replaced}][A\u007f::B][A\u007f::B]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task QuotedJoinedIndirectAtKeepsEmptyMarkersOnlyForValueFields()
    {
        const string Script = """
            IFS=:
            items=('' '\t' $'\177' '')
            declare -n ref='items[@]'
            pointer='items[@]'
            printf '[%s]\n' "${!ref@E}" "${!ref^^}" "${!ref@Q}"
            printf '<%s>' "${!pointer^^}"
            """;
        var result = await EndToEndHarness.RunScriptAsync(Script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[\u007f:\t:\u007f:\u007f]\n[\u007f:\\T:\u007f:\u007f]\n['':'\\t':$'\\177':'']\n<><\\T><\u007f><>",
            result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("declare")]
    [InlineData("export")]
    [InlineData("local")]
    [InlineData("readonly")]
    public async Task DeclarationStarTransformsUseSpacesOnlyInUnquotedAssignmentOperands(string builtin)
    {
        var result = await EndToEndHarness.RunScriptAsync($$"""
            IFS=
            items=(one '' 'two words')
            f() {
                {{builtin}} first=${items[*]@U}
                {{builtin}} second="${items[*]@U}"
                ordinary=${items[*]@U}
                printf '[%s]' "$first" "$second" "$ordinary"
            }
            f
            """, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[ONE  TWO WORDS][ONETWO WORDS][ONETWO WORDS]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task IndirectNamerefStarJoinsUnquotedArrayTransformsWithEmptyIfs()
    {
        const string Script = """
            IFS=
            items=(one '' 'two words')
            declare -n ref='items[*]'
            printf '[%s]' ${!ref^^}
            fields=(${!ref@k})
            printf '<%s><%s>' "${#fields[@]}" "${fields[0]}"
            printf '[%s]' ${items[*]^^}
            """;
        var result = await EndToEndHarness.RunScriptAsync(Script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[ONE  TWO WORDS]<1><0 one 1  2 two words>[ONE][TWO WORDS]", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task MissingIndirectNamerefAggregateReachesBothReplacementOperands()
    {
        const string Script = """
            declare -n ref='items[@]'
            printf '[%s]' "${!ref/$(printf pattern >selected; printf i)/$(printf replacement >value; printf I)}"
            """;
        var result = await EndToEndHarness.RunScriptAsync(Script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[]", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal("pattern", result.Host.ReadFile("/selected"));
        Assert.Equal("replacement", result.Host.ReadFile("/value"));
        Assert.Equal(0, result.Host.OpenFileCount);
    }

    [Fact]
    public async Task InspectionTransformsUseSpaceJoinedFieldsInHereDocuments()
    {
        const string Script = "a=(one 'two words'); set -- 'first value' last; IFS=:; cat <<EOF\n"
            + "${a[@]@k}\n${a[*]@k}\n${@@A}\n${*@A}\nEOF\n";
        var result = await EndToEndHarness.RunScriptAsync(Script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0 one 1 two words\n0 one 1 two words\nset -- 'first value' 'last'\nset -- 'first value' 'last'\n",
            result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task KeyValueTransformsKeepMalformedUtf8AtTheByteBoundary()
    {
        const string Script = """a=([4]=$'x\377y' [9]=''); printf '[%s]' "${a[@]@K}" "${a[@]@k}" """;
        var result = await EndToEndHarness.RunScriptBytesAsync(Script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString("5B34202427785C333737792720392022225D5B345D5B78FF795D5B395D5B5D"),
            result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DeclarationRenderingAdmitsExpandedBytesBeforeOpeningOutput(bool denseEscapes, bool array)
    {
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var source = array
            ? """items=("$value"); printf before; : "${items[*]@A}" >effect"""
            : """printf before; : "${value@A}" >effect""";
        var state = new Eval(Parser.Parse(source));
        var bytes = new byte[32 * 1024];
        bytes.AsSpan().Fill(denseEscapes ? (byte)0xff : (byte)'x');
        state.SetExportedVariable("value", ShellValue.FromBytes(bytes));

        var result = await new Engine().RunAsync(state, host, owner, CancellationToken.None);

        Assert.Equal(denseEscapes ? 1 : 0, result.ExitCode);
        Assert.Equal("before", host.StandardOutput.TextContent);
        Assert.Equal(denseEscapes, host.StandardError.TextContent.Contains("shared memory", StringComparison.Ordinal));
        Assert.Equal(!denseEscapes, host.CaptureEntries().ContainsKey("effect"));
        Assert.Equal(bytes, state.Variables["value"].Bytes.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("a=abc", "1|<>|2;0|<>|2")]
    [InlineData("a=(abc)", "1|<>|2;0|<>|2")]
    [InlineData("a=(abc '')", "1|<''>|2;1|<''>|2")]
    [InlineData("a=([1]=abc)", "1|<>|1;0|<>|1")]
    [InlineData("declare -A a=([0]=abc)", "1|<>|2;0|<>|2")]
    public async Task IndirectQuoteDistinguishesUnsetAndEmptySelections(string setup, string expectedOutput)
    {
        var result = await EvaluationTestHelper.RunAsync(setup
            + "; p='a[$((i++))]'; f(){ printf '%s|' \"$#\"; printf '<%s>' \"$@\"; }; "
            + "i=0; f \"${!p@Q}\"; printf '|%s;' \"$i\"; i=0; f ${!p@Q}; printf '|%s' \"$i\"");

        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    // Reconciled from the saved Bash 5.2.37 parameter-operator cases.
    [Theory]
    [InlineData("x=abcabc; printf '<%s>\\n' \"${x/a/Z}\" \"${x//a/Z}\" \"${x/#a/Z}\" \"${x/%c/Z}\"\n", "<Zbcabc>\n<ZbcZbc>\n<Zbcabc>\n<abcabZ>\n", "", 0)]
    [InlineData("x=abcabc; printf '<%s>\\n' \"${x/a*c/Z}\" \"${x//?/Z}\" \"${x//a/\\&}\" \"${x//a/&X}\"\n", "<Z>\n<ZZZZZZ>\n<&bc&bc>\n<aXbcaXbc>\n", "", 0)]
    [InlineData("x='a/b'; printf '<%s>\\n' \"${x/\\//X}\" \"${x/'a'/Z}\"\n", "<aXb>\n<Z/b>\n", "", 0)]
    [InlineData("x=abC; printf '<%s>\\n' \"${x^}\" \"${x^^}\" \"${x,}\" \"${x,,}\" \"${x^^[ab]}\"\n", "<AbC>\n<ABC>\n<abC>\n<abc>\n<ABC>\n", "", 0)]
    [InlineData("x=\"a'b\"; printf '<%s>\\n' \"${x@Q}\"; unset x; printf 'argc='; f(){ printf '%s\\n' \"$#\"; }; f \"${x@Q}\"\n", "<'a'\\''b'>\nargc=1\n", "", 0)]
    [InlineData("x=''; printf '<%s>\\n' \"${x/*/X}\" \"${x//*/X}\"; x=abc; printf '<%s>\\n' \"${x//x*/X}\" \"${x//a*/X}\"\n", "<X>\n<X>\n<abc>\n<X>\n", "", 0)]
    [InlineData("unset x; printf '<%s>\\n' \"${x/$(printf bad >&2)/$(printf bad >&2)}\"\n", "<>\n", "", 0)]
    [InlineData("unset x; printf '<%s>\\n' \"${x^^$(printf bad >&2)}\"\n", "<>\n", "", 0)]
    [InlineData("x=abC; printf '<%s>\\n' \"${x@U}\" \"${x@u}\" \"${x@L}\"\n", "<ABC>\n<AbC>\n<abc>\n", "", 0)]
    [InlineData("x=abcabc; p=a; r='&X'; printf '<%s>\\n' \"${x//$p/$r}\" \"${x//$p/\"$r\"}\" \"${x//a/'&X'}\"\n", "<aXbcaXbc>\n<&Xbc&Xbc>\n<&Xbc&Xbc>\n", "", 0)]
    [InlineData("a=([2]=abcdef [3]=uvwxyz); p='a[i++]'; i=2; printf '<%s>\\n' \"${!p/a/Z}\" \"$i\"\n", "<uvwxyz>\n<4>\n", "", 0)]
    [InlineData("a=([2]=abcdef [3]=uvwxyz); p='a[i++]'; i=2; printf '<%s>\\n' \"${!p@Q}\" \"$i\"\n", "<'uvwxyz'>\n<4>\n", "", 0)]
    [InlineData("a=([2]=abc); p='a[i++]'; i=2; printf '<%s>\\n' \"${!p/$(printf pattern >&2; printf a)/$(printf replacement >&2; printf X)}\" \"$i\"\n", "<>\n<4>\n", "patternreplacement", 0)]
    public async Task SavedValueOperators(string script, string expectedOutput, string expectedError, int expectedStatus)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));
        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
    }

    // Linux Bash 5.2.21 / C.UTF-8. Keep effects, argument counts and literal replacement bytes observable.
    [Theory]
    [InlineData("x=abc; printf '<%s>' \"${x/#/X}\" \"${x/%/X}\" \"${x//?/X}\" \"${x//*/X}\" \"${x//*/&X}\" \"${x//z*/X}\" \"${x/a*}\"", "<Xabc><abcX><XXX><X><abcX><abc><>")]
    [InlineData("x=ababa; printf '<%s>' \"${x//a?/X}\" \"${x/*b/X}\" \"${x/%a*/X}\" \"${x/#b/X}\" \"${x//[ab]/X}\"", "<XXa><Xa><X><ababa><XXXXX>")]
    [InlineData("x=abc; r='\\&'; printf '<%s>' \"${x/b/$r}\" \"${x/b/\"$r\"}\"; r='\\\\&'; printf '<%s>' \"${x/b/$r}\"", "<a&c><a\\&c><a\\bc>")]
    [InlineData("x='a/b'; p='/'; r='/&/'; printf '<%s>' \"${x/$p/$r}\" \"${x/$(printf /)/X}\" \"${x/a/${missing:-X/Y}}\"", "<a///b><aXb><X/Y/b>")]
    [InlineData("x='*ab'; p='*'; printf '<%s>' \"${x/\"$p\"/X}\" \"${x/'*'/X}\" \"${x/\\*/X}\" \"${x/$p/X}\"", "<Xab><Xab><Xab><X>")]
    [InlineData("x='abc'; printf '<%s>' \"${x//a/}\" \"${x//a}\" \"${x//}\" \"${x/}\"", "<bc><bc><abc><abc>")]
    [InlineData("x=''; printf '<%s>' \"${x/*/X}\" \"${x//*/X}\" \"${x/#/X}\" \"${x/%/X}\" \"${x//?/X}\"", "<X><X><X><X><>")]
    [InlineData("x=abc; printf '<%s>' \"${x^^a}\" \"${x^b}\" \"${x^^''}\" \"${x^^[ab]}\" \"${x@u}\" \"${x@U}\"; x=ABC; printf '<%s>' \"${x,,[AB]}\" \"${x,B}\" \"${x@L}\"", "<Abc><abc><abc><ABc><Abc><ABC><abC><ABC><abc>")]
    [InlineData("x='éλ🙂z'; printf '<%s>' \"${x@U}\" \"${x//?/X}\" \"${x/λ/Y}\" \"${x^^[éλ]}\"", "<ÉΛ🙂Z><XXXX><éY🙂z><ÉΛ🙂z>")]
    [InlineData("x='🙂a'; printf '<%s>' \"${x//[🙂]/X}\" \"${x/%?/X}\" \"${x/#?/X}\"", "<Xa><🙂X><Xa>")]
    [InlineData("a=([2]='a b' [7]='' [9]=cat); IFS=:; f(){ printf '%s|' \"$#\"; printf '<%s>' \"$@\"; }; f \"${a[@]//a/X}\"; f \"${a[*]@U}\"; f \"${a[@]@Q}\"; f \"${a[*]@Q}\"", "3|<X b><><cXt>1|<A B::CAT>3|<'a b'><''><'cat'>1|<'a b':'':'cat'>")]
    [InlineData("set -- 'a b' '' c; f(){ printf '%s|' \"$#\"; printf '<%s>' \"$@\"; }; f \"${@@Q}\"; f \"${*//?/X}\"; set --; f \"${@@Q}\"; f \"${*@Q}\"", "3|<'a b'><''><'c'>1|<XXX  X>0|<>1|<>")]
    [InlineData("unset x; f(){ printf '%s|' \"$#\"; printf '<%s>' \"$@\"; }; f \"${x@Q}\"; x=''; f \"${x@Q}\"; unset a; f \"${a[@]@Q}\"; a=(''); f \"${a[@]@Q}\"", "1|<>1|<''>0|<>1|<''>")]
    [InlineData("x='a b'; f(){ printf '%s|' \"$#\"; printf '<%s>' \"$@\"; }; f ${x@Q}; f \"${x@Q}\"; f pre\"${x@Q}\"post", "2|<'a><b'>1|<'a b'>1|<pre'a b'post>")]
    [InlineData("a=(aa bb); printf '<%s>' \"${a[@]//${a[0]:=x}/X}\" \"${a[@]}\"", "<X><bb><aa><bb>")]
    [InlineData("x=abc; printf '<%s>' \"${x//a/$((i+=1))}\" \"$i\"; unset x; printf '<%s>' \"${x//${y:=a}/${z:=b}}\" \"$y\" \"$z\"", "<1bc><1><><><>")]
    [InlineData("a=(one two three); i=0; p='a[i++]'; printf '%s|%s' \"${!p@U}\" \"$i\"", "TWO|2")]
    [InlineData("readonly x='a b'; q=${x@Q}; eval \"y=$q\"; printf '%s|%s' \"$x\" \"$y\"", "a b|a b")]
    [InlineData("x='/a/b/'; printf '<%s>' \"${x///}\" \"${x////Z}\" \"${x///b/_}\" \"${x///_}\"", "<ab><ZaZbZ></a_/></a/b/>")]
    [InlineData("x='ab/xy'; printf '<%s>' \"${x///?/Z}\" \"${x/#/Z}\" \"${x/%/Z}\" \"${x/#//Z}\" \"${x/%//Z}\"", "<abZy><Zab/xy><ab/xyZ></Zab/xy><ab/xy/Z>")]
    [InlineData("a=('' xyz); printf '<%s>' \"${a[@]//x/${a[0]:=new}}\" \"${a[@]}\"", "<new><newyz><new><xyz>")]
    [InlineData("a=(abc def); printf '<%s>' \"${a[@]//a/$((a[9]=9))}\" \"${a[@]}\"", "<9bc><def><9><abc><def><9>")]
    [InlineData("a=('' xyz); declare -n p=a; printf '<%s>' \"${p[*]//x/${a[0]:=new}}\"", "<new newyz>")]
    [InlineData("a=('' xyz); p='a[@]'; printf '<%s>' \"${!p//x/${a[0]:=new}}\"", "<new><newyz>")]
    [InlineData("declare -A a=([key]=''); printf '<%s>' \"${a[@]//x/${a[key]:=new}}\"", "<new>")]
    [InlineData("a=(abc def); printf '<%s>' \"${a[@]^^$((a[0]=7))}\" \"${a[@]}\"", "<7><def><7><def>")]
    [InlineData("a=(ABC DEF); printf '<%s>' \"${a[*],,${a[9]:=D}}\" \"${a[@]}\"", "<ABC dEF d><ABC><DEF><D>")]
    [InlineData("x=one; printf '<%s>' \"${x//o/$((x=9))}\" \"$x\"", "<9ne><9>")]
    [InlineData("x=abc; r='\\'; printf '<%s>' \"${x/b/$r'&'}\" \"${x/b/$r\\&}\" \"${x/b/$r\"&\"}\" \"${x/b/$r\"$r\"&}\"", "<a\\bc><a\\bc><a\\bc><a\\&c>")]
    [InlineData("x=abc; r='\\'; printf '<%s>' \"${x/b/\"$r\"&}\" \"${x/b/$r\"$r\"}\" \"${x/b/\"$r\"$r'&'}\"", "<a\\bc><a\\\\c><a\\\\bc>")]
    [InlineData("x=abcabc; p='#a'; printf '<%s>' \"${x/$p/Z}\" \"${x/\"$p\"/Z}\" \"${x//$p/Z}\"; p='%c'; printf '<%s>' \"${x/$p/Z}\" \"${x/\"$p\"/Z}\" \"${x//$p/Z}\"", "<Zbcabc><abcabc><abcabc><abcabZ><abcabc><abcabc>")]
    [InlineData("x='#abc#abc'; p='#a'; printf '<%s>' \"${x/$p/Z}\" \"${x/\"$p\"/Z}\" \"${x//$p/Z}\" \"${x/#$p/Z}\"", "<#abc#abc><Zbc#abc><ZbcZbc><Zbc#abc>")]
    [InlineData("x=abc; p=''; printf '<%s>' \"${x/${p}#a/Z}\" \"${x/${p}%c/Z}\" \"${x/$(printf '#a')/Z}\" \"${x/$'#a'/Z}\" \"${x/\\#a/Z}\"", "<Zbc><abZ><Zbc><abc><abc>")]
    [InlineData("x=abc; p='#'; q='%'; printf '<%s>' \"${x/$p/Z}\" \"${x/$q/Z}\"; p='\\#'; x='#abc'; printf '<%s>' \"${x/$p/Z}\"", "<Zabc><abcZ><Zabc>")]
    [InlineData("x='a*b'; p='\\*'; printf '<%s>' \"${x//$p/X}\" \"${x//\"$p\"/X}\"; x='a\\b'; p='\\\\'; printf '<%s>' \"${x/$p/X}\"", "<aXb><a*b><aXb>")]
    [InlineData("x=aba; p='\\a'; printf '<%s>' \"${x^^$p}\" \"${x^^\"$p\"}\"; x=ABA; p='\\A'; printf '<%s>' \"${x,,$p}\"", "<AbA><aba><aBa>")]
    [InlineData("x='a]b'; p='[\\]]'; printf '<%s>' \"${x//$p/X}\"; x='a-b'; p='[a\\-c]'; printf '<%s>' \"${x//$p/X}\"", "<aXb><XXb>")]
    [InlineData("x='a*b'; p='\\'; printf '<%s>' \"${x/$p*/X}\" \"${x/$p'*'/X}\"; x='a\\*b'; printf '<%s>' \"${x/$p'*'/X}\"", "<aXb><a*b><a\\*b>")]
    [InlineData("x=$'a\\001*b'; p='\\'; printf '<%s>' \"${x/$p'*'/X}\"; x=$'a\\001\\001b'; p=$'\\\\\\001'; printf '<%s>' \"${x/$p/X}\"", "<aX><aXb>")]
    [InlineData("x=abc; p='\\'; printf '<%s>' \"${x/$p/${y:=X}}\" \"$y\" \"${x^^$p}\"; x='a\\b'; printf '<%s>' \"${x/$p/X}\" \"${x/\"$p\"/X}\"", "<abc><X><abc><a\\b><aXb>")]
    [InlineData("a=(abc def); p='\\'; printf '<%s>' \"${a[@]/$p/${a[9]:=X}}\" \"${a[@]}\"", "<abc><def><X><abc><def><X>")]
    [InlineData("x=$'a\\377b'; p=$'\\\\\\377'; printf '<%s>' \"${x/$p/X}\"; x='aλb'; p='\\λ'; printf '<%s>' \"${x/$p/X}\"", "<aXb><aXb>")]
    [InlineData("x='a/b'; p='/'; printf '<%s>' \"${x/$p/Z}\" \"${x/${p}a/Z}\"; x='a#b'; p=''; printf '<%s>' \"${x/$p\\#/Z}\"", "<aZb><a/b><aZb>")]
    [InlineData("x=ababab; p='[a]'; printf '<%s>' \"${x^^$p}\"; p='[b]'; printf '<%s>' \"${x^^$p}\"", "<AbAbAb><aBaBaB>")]
    public async Task ValueOperatorsRetainFieldsAndQuoting(string script, string expectedOutput)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("x=aBc; p=''; printf '<%s>' \"${x^^$p}\" \"${x^$p}\" \"${x^^\"$p\"}\"", "<ABC><ABc><aBc>")]
    [InlineData("unset p; x=AbC; printf '<%s>' \"${x,,$p}\" \"${x,$p}\"", "<abc><abC>")]
    [InlineData("a=(''); x=abc; printf '<%s>' \"${x^^${a[@]}}\" \"${x^^${a[0]}}\"; a=(); printf '<%s>' \"${x^^${a[*]}}\"", "<abc><ABC><ABC>")]
    [InlineData("set --; x=abc; printf '<%s>' \"${x^^\"$@\"}\" \"${x^^$*}\" \"${x^^\"$*\"}\"", "<ABC><ABC><abc>")]
    [InlineData("set -- ''; unset p; x=abc; printf '<%s>' \"${x^^${p:-$p}}\" \"${x^^${p:-$@}}\" \"${x^^${p:-''}}\"", "<ABC><abc><abc>")]
    [InlineData("a=(abc Def ''); IFS=:; p=''; printf '<%s>' \"${a[@]^^$p}\" \"${a[*]^^$p}\"", "<ABC><DEF><><ABC:DEF:>")]
    public async Task CasePatternsDistinguishMissingAndEmptyFields(string script, string expectedOutput)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData(@"t*?\", "<trail*\\><trail*\\><trail*\\><trail*\\>")]
    [InlineData(@"t*\*\", "<><><><>")]
    public async Task ParameterRemovalPreservesEscapingBeforeATerminalBackslash(string pattern, string expected)
    {
        var script = $$"""
            p='{{pattern}}'; v='trail*\'
            printf '<%s>' "${v#$p}" "${v##$p}" "${v%$p}" "${v%%$p}"
            """;
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task EmptyCasePatternCaptureRunsOnceBeforeConversion()
    {
        const string script = "x=abc; printf '<%s>' \"${x^^$(printf first >>seen)}\" \"${x^^\"$(printf second >>seen)\"}\"";
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<ABC><abc>", result.StdOut);
        Assert.Equal("firstsecond", result.Host.ReadFile("/seen"));
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("x=$'\\377aλ'; printf '%s' \"${x@U}\"", "FF41CE9B")]
    [InlineData("x=$'\\377aλ'; printf '%s|%s' \"${x^}\" \"${x^^}\"", "FF61CEBB7CFF41CE9B")]
    [InlineData("x='aé'; p=$'[\\303][\\251]'; printf '%s' \"${x^^$p}\"", "61C389")]
    [InlineData("x=$'a\\377é'; p='?'; printf '%s' \"${x^^$p}\"", "41FFC389")]
    [InlineData("x='𐐨é'; printf '%s|%s' \"${x^}\" \"${x^^}\"", "F0909080C3A97CF0909080C389")]
    [InlineData("x='AK𐐀'; printf '%s' \"${x,,}\"", "616BF09090A8")]
    [InlineData("x=$'\\377aλ'; printf '%s' \"${x//?/X}\"", "585858")]
    [InlineData("x=$'\\377€λ'; printf '%s' \"${x//??/X}\"", "5858CEBB")]
    [InlineData("x=$'a\\377b'; printf '%s' \"${x/$'\\377'/$'\\376'}\"", "61FE62")]
    [InlineData("x=$'\\377abc\\376'; a=$'\\377'; b=$'\\376'; printf '<%s><%s><%s>' \"${x#$a}\" \"${x%$b}\" \"${x/$b/X}\"",
        "3C616263FE3E3CFF6162633E3CFF616263583E")]
    [InlineData("x=$'a\\377a\\377a'; printf '<%s><%s>' \"${x//a/X}\" \"${x//$'\\377'/Y}\"",
        "3C58FF58FF583E3C61596159613E")]
    [InlineData("x=$'a\\377b'; printf '%s' \"${x//a/$'\\376&'}\"", "FE26FF62")]
    [InlineData("x=$'\\377'; printf '%s' \"${x@Q}\"", "24275C33373727")]
    [InlineData("x='\\377'; printf '%s' \"${x@E}\"", "FF")]
    [InlineData("x='\\uD800'; printf '%s' \"${x@E}\"", "EDA080")]
    [InlineData("x='\\U00200000'; printf '%s' \"${x@E}\"", "F888808080")]
    [InlineData("x='\\cλ'; printf '%s' \"${x@E}\"", "0EBB")]
    [InlineData("x='\\c🙂'; printf '%s' \"${x@E}\"", "109F9982")]
    [InlineData("x='\\303\\251'; printf '%s' \"${x@E}\"", "C3A9")]
    [InlineData("x='\\0tail'; printf '%s' \"${x@E}\"", "")]
    [InlineData("x='\\U80000000'; printf '%s' \"${x@E}\"", "")]
    [InlineData("x=$'\\377λ\\n'; q=${x@Q}; eval \"y=$q\"; printf '%s' \"$y\"", "FFCEBB0A")]
    [InlineData("x='eλeλeλ'; printf '%s' \"${x^^[e]}\"", "45CEBB45CEBB45CEBB")]
    [InlineData("a=('éaéa' 'ééa'); p=$'[\\303][\\251]'; printf '<%s>' \"${a[@]^^$p}\"", "3CC38961C389613E3CC389C389613E")]
    [InlineData("x=$'a\\377λ\\377a'; p='[aλ]'; printf '%s' \"${x^^$p}\"", "41FFCE9BFF41")]
    public async Task ValueOperatorsPreserveRawBytes(string script, string expectedHex)
    {
        var result = await EndToEndHarness.RunScriptBytesAsync(script, EndToEndHarness.BuildTree([]));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(expectedHex), result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task GlobalReplacementResumesScalarMatchingAcrossUtf8BlockBoundary(int split)
    {
        var padding = 4096 - 4 + split;
        var evaluation = new Eval(Parser.Parse("printf '%s' \"${x//?/X}\""));
        var subject = new byte[5 + padding];
        subject[0] = 0xff;
        "🙂"u8.CopyTo(subject.AsSpan(1));
        subject.AsSpan(5).Fill((byte)'a');
        evaluation.SetVariable("x", ShellValue.FromBytes(subject));
        await using var host = new TestHost();

        await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, evaluation.LastExitCode);
        Assert.Equal(new string('X', padding + 2), host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Theory]
    [InlineData("x=abc; printf '%s' \"${x/${bad:?pattern}/$(printf late >&2)}\"; printf after", "line 1: bad: pattern\n")]
    [InlineData("x=abc; printf '%s' \"${x/$(printf first >&2; printf a)/${bad:?replacement}}\"; printf after", "firstline 1: bad: replacement\n")]
    public async Task FailedOperandsStopLaterEffects(string script, string expectedError)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
    }

    [Fact]
    public async Task UnsuccessfulReplacementCompletesWithoutExecutionGas()
    {
        var evaluation = new global::Lokad.Bash.Evaluation.Evaluation(Parser.Parse("printf '%s' \"${x//*z/Y}\"; printf after"));
        evaluation.SetVariable("x", ShellValue.FromText(new string('a', 2000)));
        var host = EndToEndHarness.WithMemoryBudget(EndToEndHarness.BuildTree([]), new Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.DefaultBytes));

        await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, evaluation.LastExitCode);
        Assert.Equal(new string('a', 2000) + "after", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
    }
}
