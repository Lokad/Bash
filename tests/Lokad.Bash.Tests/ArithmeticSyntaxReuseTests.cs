using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed class ArithmeticSyntaxReuseTests
{
    [Theory]
    [InlineData("&&", 0, 1, 1)]
    [InlineData("||", 1, 0, 0)]
    public async Task PreparedConditionalAssignmentReadsOnlyReachedBindings(string op, int skip, int reach, int skippedStatus)
    {
        var expression = $"(gate & 1) {op} (total += delta)";
        Assert.IsType<ArithmeticEvaluation.ConditionalAssignment>(
            new ArithmeticSource(ShellSource.FromText(expression)).Syntax?.Prepared.BindingOperation);
        var syntax = Parser.Parse($$"""
            step() { (( {{expression}} )); }
            set -u
            total=2 gate={{skip}}
            unset delta
            step
            printf '<%s:%s>' "$?" "$total"
            gate={{reach}} delta=4
            step
            printf '<%s:%s>' "$?" "$total"
            delta='total=100,3'
            step
            printf '<%s:%s>' "$?" "$total"
            """);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(syntax), host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<{skippedStatus}:2><0:6><0:9>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData("scalar", "<5::>")]
    [InlineData("array", "<8:keep:>")]
    [InlineData("alias", "<10::10>")]
    public async Task PreparedArithmeticNameSelectsTheReachedBindingKind(string kind, string expected)
    {
        var syntax = Parser.Parse("""
            case $1 in
                scalar) value=2 ;;
                array) value=(5 keep) ;;
                alias) other=7; declare -n value=other ;;
            esac
            ((value+=3))
            printf '<%s:%s:%s>' "$value" "${value[1]-}" "${other-}"
            """);
        await using var host = new TestHost();
        var evaluation = new Evaluation.Evaluation(syntax);
        evaluation.ReplacePositionalParameters([ShellValue.FromText(kind)]);
        var result = await new Engine().RunAsync(evaluation, host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public async Task PreparedPlainAssignmentOverwritesTheReachedValueWithoutReadingIt()
    {
        var assignment = Assert.IsType<ArithmeticEvaluation.NameAssignment.Atomic>(
            new ArithmeticSource(ShellSource.FromText("value=42")).Syntax?.Prepared.BindingOperation);
        Assert.Equal(42, assignment.Operand.Number);
        Assert.Null(assignment.Operand.Name);
        var syntax = Parser.Parse("""
            step() { ((value=42)); }
            marker=0 value='marker=81,9'
            step
            printf '<%s:%s>' "$value" "$marker"
            value=(5 keep)
            step
            printf '<%s:%s>' "${value[0]}" "${value[1]}"
            """);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(syntax), host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<42:0><42:keep>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Fact]
    public async Task PreparedCompoundAssignmentReadsTheLeftValueBeforeTheNamedOperand()
    {
        var assignment = Assert.IsType<ArithmeticEvaluation.NameAssignment.Atomic>(
            new ArithmeticSource(ShellSource.FromText("total+=operand")).Syntax?.Prepared.BindingOperation);
        Assert.NotNull(assignment.Operand.Name);
        var syntax = Parser.Parse("""
            step() { ((total+=operand)); }
            total=2
            operand='total=100,3'
            step
            printf '<%s>' "$total"
            unset operand
            target='total=200,4'
            declare -n operand=target
            step
            printf '<%s>' "$total"
            """);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(syntax), host);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<5><9>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Theory]
    [InlineData("total += delta + 1", false)]
    [InlineData("total += 1 - delta", true)]
    public void PreparedCompoundAssignmentRetainsTheBinaryOperand(string expression, bool constantFirst)
    {
        var arithmetic = new ArithmeticSource(ShellSource.FromText(expression));
        var assignment = Assert.IsType<ArithmeticEvaluation.NameAssignment.WithBinaryOperand>(arithmetic.Syntax?.Prepared.BindingOperation);

        BindingName expectedName = "delta";
        Assert.Equal(expectedName, assignment.Binary.Name.Name);
        Assert.Equal(1L, assignment.Binary.Constant);
        Assert.Equal(constantFirst, assignment.Binary.ConstantFirst);
    }

    [Theory]
    [InlineData("total = delta + 1")]
    [InlineData("total += delta++ + 1")]
    [InlineData("total += delta[0] + 1")]
    [InlineData("total += delta / 1")]
    [InlineData("total += delta && 1")]
    public void CompoundAssignmentPreparationLeavesOtherExpressionsToTheGrammar(string expression)
    {
        Assert.Null(new ArithmeticSource(ShellSource.FromText(expression)).Syntax?.Prepared.BindingOperation);
    }

    [Fact]
    public async Task PreparedUpdatePublishesToTheReachedBindingWithCurrentAttributes()
    {
        var syntax = Parser.Parse("""
            step() { ((value++)); }
            value='value=12,4'
            set -a
            step
            set +a
            printf '<%s:%s>' "$value" "${value@a}"
            unset value
            value=(7 keep)
            step
            printf '<%s:%s>' "${value[0]}" "${value[1]}"
            unset value
            target=8
            declare -n value=target
            step
            printf '<%s>' "$target"
            """);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(syntax), host);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<5:x><8:keep><9>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Fact]
    public async Task PreparedIntegerOperationsPreserveWrappingAndReturnedValues()
    {
        var syntax = Parser.Parse("""
            n=9223372036854775807
            rhs=7
            printf '<%s:%s:%s:%s:%s>' "$((n++))" "$n" "$((n+=rhs))" "$((rhs--))" "$rhs"
            n=-1
            ((++n))
            printf '<%s:%s>' "$?" "$n"
            ((n++))
            printf '<%s:%s>' "$?" "$n"
            """);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(syntax), host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<9223372036854775807:-9223372036854775808:-9223372036854775801:7:6><1:0><1:1>",
            host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Fact]
    public async Task PreparedIndexUsesLiveScalarAndEvaluatesStoredExpressions()
    {
        var syntax = Parser.Parse("""
            store() { items[index]=$1; }
            hits=0
            index=2
            store first
            index='hits+=1,4'
            store second
            index=010
            store third
            unset index
            target=6
            declare -n index=target
            store fourth
            printf '<%s:%s:%s:%s:%s>' "${items[2]}" "${items[4]}" "${items[8]}" "${items[6]}" "$hits"
            """);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(syntax), host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<first:second:third:fourth:1>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Fact]
    public async Task PreparedIndexUsesTheReachedArrayKindAndAttributes()
    {
        var syntax = Parser.Parse("""
            store() { items[index]=$1; }
            items=()
            index=3
            store before
            index=-1
            store after
            printf '<%s>' "${items[3]}"
            declare -au items
            index=4
            store mixed
            printf '<%s>' "${items[4]}"
            unset items
            declare -A items=()
            index=literal
            store associative
            printf '<%s>' "${items[index]}"
            """);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(syntax), host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<after><MIXED><associative>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Fact]
    public async Task PreparedPositionalCountReadsTheCurrentArgumentsAfterEachShift()
    {
        var syntax = Parser.Parse("""
            count=0
            while (($#)); do
                shift
                ((count+=1))
            done
            printf '<%s:%s>' "$count" "$#"
            """);

        await CheckAsync(0, "<0:0>");
        await CheckAsync(12, "<12:0>");

        async Task CheckAsync(int count, string expected)
        {
            await using var host = new TestHost();
            var evaluation = new Evaluation.Evaluation(syntax);
            evaluation.ReplacePositionalParameters(Enumerable.Repeat(ShellValue.FromText("argument"), count).ToArray());
            var result = await new Engine().RunAsync(evaluation, host);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(expected, host.StandardOutput.TextContent);
            ByteCaptureAssert.Empty(host.StandardError.Content);
        }
    }

    [Fact]
    public async Task PreparedArithmeticAssignmentReadsTheCurrentFunctionArguments()
    {
        Assert.NotNull(new ArithmeticSource(ShellSource.FromText("total+=$#")).PositionalCountAssignment);
        var syntax = Parser.Parse("""
            step() { ((total+=$#)); }
            total=0
            step
            step one two three
            step final
            printf '<%s:%s>' "$total" "$#"
            """);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(syntax), host);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<4:0>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Fact]
    public async Task PreparedArithmeticWordReadsEachEvaluatorsCurrentParameter()
    {
        var arithmetic = new ArithmeticSource(ShellSource.FromText("sum+=${#value}"));
        Assert.NotNull(arithmetic.ParameterWord);
        Assert.NotNull(arithmetic.LengthExpansion?.Assignment);
        var syntax = Parser.Parse("""
            value=$1
            sum=0
            ((sum+=${#value}))
            printf '<%s>' "$sum"
            """);

        await CheckAsync("a", "<1>");
        await CheckAsync("longer", "<6>");

        async Task CheckAsync(string value, string expected)
        {
            await using var host = new TestHost();
            var evaluation = new Evaluation.Evaluation(syntax);
            evaluation.ReplacePositionalParameters([ShellValue.FromText(value)]);
            var result = await new Engine().RunAsync(evaluation, host);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(expected, host.StandardOutput.TextContent);
            ByteCaptureAssert.Empty(host.StandardError.Content);
        }
    }

    [Fact]
    public async Task ArithmeticLengthRetainsAdjacentBytesAndUsesTheCurrentBinding()
    {
        Assert.NotNull(new ArithmeticSource(ShellSource.FromText("total+=1${#value}+2")).LengthExpansion);
        var syntax = Parser.Parse("""
            step() { ((total+=1${#value}+2)); }
            total=0
            value=$'\377\u03bb'; step
            printf '<%s>' "$total"
            unset value; value=([0]=word [2]=other); step
            printf '<%s>' "$total"
            unset value; target=x; declare -n value=target; step
            printf '<%s>' "$total"
            """);
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(syntax), host);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<14><30><43>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public void ReachedCaseReusesTheCompleteRenderedOperand()
    {
        var source = ShellSource.FromText("$(( $(case x in x) "
            + string.Concat(Enumerable.Repeat(":; ", 8)) + "printf 3;; esac) + 1 ))");
        var scan = new ShellScanContext();
        var status = ArithmeticExpansionScanner.ScanShape(scan, source, 0, out var shape);
        Assert.Equal(ShellScanStatus.Complete, status);
        Assert.True(shape.ContainsCommandSubstitution);
        Assert.Null(shape.Failure);

        var reached = Read();
        Assert.Equal(source.Length - 1, reached.End);
        Assert.False(reached.Missing);
        var body = Assert.IsType<CommandSubstitutionSyntax.AdjacentSubshell>(reached.Subshell);
        Assert.Contains("printf 3", body.Source.ToUtf8String(), StringComparison.Ordinal);

        const int iterations = 32;
        AllocationAssert.SustainedReuse(() => _ = Read(), iterations, maximumBytes: iterations * 5500);

        ArithmeticExpansionScanner.ReachedParentheses Read() =>
            ArithmeticExpansionScanner.ReadReachedArithmeticParentheses(scan, source, 0, shape.EndIndex,
                shape.ContainsCommandSubstitution, authoredSpelling: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedArithmeticCapturesShareTheDelimiterParse(bool prepared)
    {
        var operand = "$(printf reached >>events; printf 1)";
        for (var depth = 0; depth < 12; depth++)
            operand = "$(( $(printf '%s' \"" + operand + "\") + 1 ))";
        var source = "printf '%s\\n' \"" + operand + "\"\n";
        var governor = new MemoryGovernor(384 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };

        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("13\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("reached", host.ReadFile("/events"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task SettledArithmeticParsersClearErrorAndNestedBindingState()
    {
        var source = """
            expression='values[1] + 3'
            values=(4 7)
            (( values[0] / 0 ))
            printf '%s\n' "$?" "$((expression + 1))" "$((++values[0]))" "$((values[1]))"
            (( 8 / 0 ))
            status=$?
            expression='values[0] + 8'
            printf '%s\n' "$status" "$((2))" "$((expression + 1))"
            """;
        await using var host = new TestHost();

        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1\n11\n5\n7\n1\n2\n14\n", host.StandardOutput.TextContent);
        Assert.Equal(2, host.StandardError.TextContent.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public void ReachedSelectorsBorrowCaptureSyntaxOnlyFromItsOwnOperand()
    {
        var word = Tokenizer.ReadExpansionWord(ShellSource.FromText("$(( items[$(printf 0)] + $(printf 2) ))"),
            ExpansionWordSyntax.Parameter, ShellQuoteKind.None);
        var part = Assert.IsType<SourceWordPart>(Assert.Single(word.Parts));
        Assert.True(part.TryGetArithmetic(0, out var arithmetic));
        var operand = Assert.IsType<ArithmeticSource>(arithmetic.Operand);
        var captures = Assert.IsAssignableFrom<IReadOnlyList<ShellScanContext.CaptureRead>>(operand.Captures);
        Assert.Equal(2, captures.Count);

        var scan = new ShellScanContext();
        scan.BorrowCommandSubstitutionLookahead(operand.Source, captures);
        var selectorCapture = captures[0];
        var fromSelector = operand.Source.Slice(selectorCapture.Offset, selectorCapture.Parse.Length);
        Assert.True(scan.TryTakeCommandSubstitution(fromSelector, 0, out var borrowed));
        Assert.Same(selectorCapture.Parse.Substitution, borrowed.Substitution);
        Assert.Equal(selectorCapture.Parse.RequiredDepth, borrowed.RequiredDepth);
        Assert.False(scan.TryGetCommandSubstitution(fromSelector[..^1], 0, out _));
        Assert.False(scan.TryGetCommandSubstitution(ShellSource.FromBytes(fromSelector.Bytes.ToArray()), 0, out _));
        Assert.True(scan.TryGetCommandSubstitution(operand.Source, captures[1].Offset, out var sibling));
        Assert.Same(captures[1].Parse.Substitution, sibling.Substitution);
    }

    [Fact]
    public void CopiedWordKeepsArithmeticOffsetsAcrossAnEditedExpansion()
    {
        var word = Tokenizer.ReadExpansionWord(ShellSource.FromText("\"p$((1))/$\\\n[2]/$((3))tail\""),
            ExpansionWordSyntax.Parameter, ShellQuoteKind.None);
        var part = Assert.IsType<SourceWordPart>(Assert.Single(word.Parts));
        Assert.Equal("p$((1))/$[2]/$((3))tail", part.GetUtf8Text());

        AssertOperand(1, 6, "1");
        AssertOperand(8, 11, "2");
        AssertOperand(13, 18, "3");

        void AssertOperand(int start, int end, string expected)
        {
            Assert.True(part.TryGetArithmetic(start, out var arithmetic));
            Assert.Equal(end, arithmetic.End);
            var operand = Assert.IsType<ArithmeticSource>(arithmetic.Operand);
            Assert.Equal(expected, operand.Source.ToUtf8String());
            Assert.True(part.Source.TryGetViewOffset(operand.Source, out var operandStart));
            Assert.Equal(start + (arithmetic.Bracketed ? 2 : 3), operandStart);
        }
    }

    [Theory]
    [InlineData("\"$value\"", "$value", "value", -1)]
    [InlineData("\"$val\\\nue\"", "$value", "value", -1)]
    [InlineData("\"$value$((1))\"", "$value$((1))", null, 6)]
    [InlineData("\"$[1]\"", "$[1]", null, 0)]
    public void QuotedIdentifierAndArithmeticRetainTheirOwnPreparedForms(
        string spelling, string joined, string? name, int arithmeticStart)
    {
        var word = Tokenizer.ReadExpansionWord(ShellSource.FromText(spelling), ExpansionWordSyntax.Parameter, ShellQuoteKind.None);
        var part = Assert.IsType<SourceWordPart>(Assert.Single(word.Parts));

        Assert.Equal(joined, part.GetUtf8Text());
        Assert.Equal(name, part.ShortQuotedParameterName);
        if (arithmeticStart >= 0)
        {
            Assert.True(part.TryGetArithmetic(arithmeticStart, out var arithmetic));
            Assert.Equal("1", arithmetic.Operand?.Source.ToUtf8String());
        }
        else
            Assert.False(part.TryGetArithmetic(0, out _));
    }

    [Theory]
    [InlineData("$((value+1))")]
    [InlineData("$[value+1]")]
    public void SourceSlicesReuseArithmeticMetadataWithinTheirPhysicalBounds(string expansion)
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var memory = new MemoryCapacity(governor, 0);
        var original = Assert.IsType<SourceWordPart>(WordPart.FromSource(WordPartKind.Unquoted,
            ShellSource.FromText("name=" + expansion + "tail"), memory));
        Assert.True(original.TryGetArithmetic(5, out var cached));
        Assert.NotNull(cached.Operand);
        var admitted = memory.Bytes;
        var suffix = original.Slice(5, original.Source.Length - 5, memory);
        var arithmetic = suffix.Slice(0, suffix.Source.Length - 4, memory);

        Assert.True(arithmetic.TryGetArithmetic(0, out var selected));
        Assert.Same(cached.Operand, selected.Operand);
        Assert.Equal(cached.End - 5, selected.End);
        Assert.Equal(admitted, memory.Bytes);
        Assert.False(arithmetic.Slice(0, arithmetic.Source.Length - 1, memory).TryGetArithmetic(0, out _));
        memory.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(" \t\n ", 0L)]
    [InlineData("123", 123L)]
    [InlineData(" \t64#_ \n", 63L)]
    [InlineData("0x", 0L)]
    public void PreparedLiteralDoesNotAdmitUnusedLexicalIndexes(string expression, long expected)
    {
        var governor = new MemoryGovernor(0);
        using var memory = new MemoryCapacity(governor, 0);
        var source = new ArithmeticSource(ShellSource.FromText(expression), memory);
        Assert.Equal(expected, source.Syntax?.Prepared.LiteralValue);
        Assert.NotNull(source.DirectOperand);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("42", 42L)]
    [InlineData(" \t64#@ \n", 62L)]
    [InlineData("024", 20L)]
    [InlineData("0x", 0L)]
    [InlineData("18446744073709551616", 0L)]
    public async Task DynamicSingleNumberDoesNotAdmitGrammarContinuations(string expression, long expected)
    {
        var governor = new MemoryGovernor(0);
        using var memory = new MemoryCapacity(governor, 0);
        var operand = ArithmeticOperand.FromValue(ShellValue.FromText(expression));

        var result = await ArithmeticEvaluation.EvaluateAsync<string>(operand,
            static (_, _) => throw new InvalidOperationException("Unexpected binding."),
            static (_, _, _) => throw new InvalidOperationException("Unexpected write."),
            memory, CancellationToken.None);

        Assert.Equal(new ArithmeticResult(expected, null), result);
        Assert.Equal(0, governor.PeakBytes);
    }

    [Theory]
    [InlineData("value + 1", true, true)]
    [InlineData("array[0]", true, false)]
    [InlineData("array[", true, false)]
    [InlineData("1 + [2]", true, false)]
    [InlineData("$value + array[0]", false, false)]
    [InlineData("array[$index]", false, false)]
    [InlineData("array[0] + '1'", false, false)]
    [InlineData("array[0] + \\1", false, false)]
    public void ArithmeticSourceSelectsPreparationFromRawMarkers(string expression, bool lexical, bool direct)
    {
        var source = ShellSource.FromText(expression);
        var prepared = new ArithmeticSource(source);

        Assert.Equal(lexical, prepared.Syntax != null);
        Assert.Equal(direct, prepared.DirectOperand != null);
        if (prepared.DirectOperand is { } operand)
        {
            Assert.Same(prepared.Syntax, operand.Syntax);
            Assert.True(source.Bytes.Equals(operand.Value.Bytes));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("  64#_ \n")]
    [InlineData(" \t1 + 2\n ")]
    [InlineData(" \t1 + (a = 9), a")]
    [InlineData("1--a")]
    [InlineData("2#10 + a[0]")]
    [InlineData(" \t09\n ")]
    [InlineData("7\r")]
    [InlineData("09")]
    [InlineData("++1")]
    [InlineData("1--2")]
    [InlineData("a < 256")]
    [InlineData("a & 1")]
    [InlineData("a++")]
    [InlineData("a / 0")]
    [InlineData("a +")]
    [InlineData("a+++b")]
    [InlineData("a-- - --b")]
    [InlineData("a=b=3")]
    [InlineData("a+=(a=7,2)")]
    [InlineData("a?b++:c++")]
    [InlineData("(a&1) && (b+=a)")]
    [InlineData("(a&1) && (b+=a, b? c++ : a++)")]
    [InlineData("(a&1) && (b+=a), c++")]
    [InlineData("(a&1) && (b+=a) = c++")]
    [InlineData("(a!=0) && (b+= c)")]
    [InlineData("(a!=0) || (b+= c)")]
    [InlineData("(a!=0) && (b = c++ + a)")]
    [InlineData("(a? (b+=c) : (b=2)), b")]
    [InlineData("(a++ + b) || ((b+=2) && (c++ * b))")]
    [InlineData("(a-a) && ((1/0) | c++), (b++ + a)")]
    [InlineData("(a++ + (b=2)), (b + c++)")]
    [InlineData("(a + (b++ = 2))")]
    [InlineData("(a[0] + (b++ + c))")]
    [InlineData("((((((((((b=4), a++))))))))), c")]
    [InlineData("0&&(a=08)")]
    [InlineData("1||(a=1/0)")]
    [InlineData("a=1,++b@")]
    [InlineData("a=1,b++@")]
    [InlineData("a=1,b=(c=2)@")]
    [InlineData("a[0]+=b")]
    [InlineData("a[b[0]]++")]
    [InlineData("a=1,b[")]
    [InlineData("a=1,b=2=3")]
    [InlineData("a=1,1 ? b++ : c++")]
    [InlineData("a=1,0 ? b++ : c++")]
    [InlineData("a=1,1 ? b++ @ : c++")]
    [InlineData("a=1,1 ? b++ : c++ @")]
    [InlineData("a=1\r")]
    public async Task PreparedLexicalDecisionsPreserveBindingAndFailureOrder(string expression)
    {
        var source = ShellSource.FromText(expression);
        var dynamic = await TraceAsync(ArithmeticOperand.FromValue(source.ToValue()));
        var prepared = await TraceAsync(ArithmeticOperand.FromSyntax(source, new ArithmeticEvaluation.LexicalSyntax(source, null)));
        Assert.Equal(dynamic.Result, prepared.Result);
        Assert.Equal(dynamic.Trace, prepared.Trace);

        static async Task<(ArithmeticResult Result, IReadOnlyList<string> Trace)> TraceAsync(ArithmeticOperand operand)
        {
            var values = new Dictionary<string, long> { ["a"] = 1, ["b"] = 2, ["c"] = 3, ["a[0]"] = 5 };
            var trace = new List<string>();
            var result = await ArithmeticEvaluation.EvaluateAsync<string>(operand, Bind, Write);
            return (result, trace);

            ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
            {
                var name = reference.Syntax.ToValue(null).ToUtf8String();
                trace.Add($"bind:{name}:{use}");
                return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>(name,
                    use == ArithmeticReferenceUse.Read && values.TryGetValue(name, out var value) ? value : 0));
            }
            ValueTask<ArithmeticError?> Write(ArithmeticReference reference, string target, long value)
            {
                trace.Add($"write:{target}:{value}");
                values[target] = value;
                return ValueTask.FromResult<ArithmeticError?>(null);
            }
        }
    }

    [Fact]
    public async Task GroupedAssignmentKeepsLeftBindingWhileRightReadSuspends()
    {
        var source = new ArithmeticSource(ShellSource.FromText("(left += right)"));
        var operand = Assert.IsType<ArithmeticOperand>(source.DirectOperand);
        var right = new TaskCompletionSource<ArithmeticBinding<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var trace = new List<string>();
        var pending = ArithmeticEvaluation.EvaluateAsync<string>(operand, Read, Write).AsTask();
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.Equal(new[] { "left", "right" }, trace);
        }
        finally
        {
            right.TrySetResult(new ArithmeticBinding<string>("right", 5));
        }

        Assert.Equal(new ArithmeticResult(8, null), await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { "left", "right", "left=8" }, trace);

        ValueTask<ArithmeticBinding<string>> Read(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            Assert.Equal(ArithmeticReferenceUse.Read, use);
            var name = reference.Syntax.ToValue(null).ToUtf8String();
            trace.Add(name);
            return name == "right" ? new(right.Task) : new(new ArithmeticBinding<string>(name, 3));
        }

        ValueTask<ArithmeticError?> Write(ArithmeticReference reference, string target, long value)
        {
            trace.Add($"{target}={value}");
            return ValueTask.FromResult<ArithmeticError?>(null);
        }
    }

    [Fact]
    public async Task SharedSourceKeepsConcurrentBindingStateIndependent()
    {
        var source = new ArithmeticSource(ShellSource.FromText("value + 1"));
        var operand = Assert.IsType<ArithmeticOperand>(source.DirectOperand);
        var firstBinding = new TaskCompletionSource<ArithmeticBinding<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondBinding = new TaskCompletionSource<ArithmeticBinding<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = ArithmeticEvaluation.EvaluateAsync(operand, (_, _) => new ValueTask<ArithmeticBinding<string>>(firstBinding.Task), NoWrite).AsTask();
        var second = ArithmeticEvaluation.EvaluateAsync(operand, (_, _) => new ValueTask<ArithmeticBinding<string>>(secondBinding.Task), NoWrite).AsTask();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        secondBinding.SetResult(new ArithmeticBinding<string>("second", 40));
        firstBinding.SetResult(new ArithmeticBinding<string>("first", 4));
        Assert.Equal(new ArithmeticResult(5, null), await first);
        Assert.Equal(new ArithmeticResult(41, null), await second);

        static ValueTask<ArithmeticError?> NoWrite(ArithmeticReference reference, string target, long value) =>
            throw new InvalidOperationException("Unexpected write");
    }

    [Fact]
    public async Task ReusingAParsedScriptReadsFreshPositionalAndVariableState()
    {
        var script = Parser.Parse("sum=$1; for ((i=0;i<5;i++)); do ((sum+=i)); done; printf '%s' \"$sum\"");
        foreach (var start in new[] { 0, 100, -20 })
        {
            await using var host = new TestHost();
            var evaluation = new Evaluation.Evaluation(script);
            evaluation.ReplacePositionalParameters([ShellValue.FromText(start.ToString())]);
            var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal((start + 10).ToString(), host.StandardOutput.TextContent);
            ByteCaptureAssert.Empty(host.StandardError.Content);
        }
    }

    [Theory]
    [InlineData("""i=0; j=0; while ((i<3)); do printf '%s:%s|' "$((++i))" "$((j+=i))"; done""", "1:1|2:3|3:6|")]
    [InlineData("""printf '%s|%s' '$((9/0))' "\$((9/0))";""", "$((9/0))|$((9/0))")]
    [InlineData("""value=kept; i=0; printf '%s:%s' "${value:-$((++i))}" "$i";""", "kept:0")]
    [InlineData("""for expr in '1+2' '3*4'; do printf '%s|' "$(($expr))"; done""", "3|12|")]
    [InlineData("""a=(10 20); i=0; printf '%s:%s:%s' "$((a[i++]+=3))" "${a[0]}" "$i";""", "13:13:1")]
    [InlineData("""value=100; f() { local value=$1; printf '%s|' "$((++value))"; }; f 2; f 7; printf '%s' "$value";""", "3|8|100")]
    [InlineData("""i=2; printf '%s:%s' "$((1+$((i++))))" "$i";""", "3:3")]
    public async Task ReusedExpansionSyntaxPreservesQuotationLazinessAndFreshBindings(string source, string expected)
    {
        var script = Parser.Parse(source);
        for (var repetition = 0; repetition < 2; repetition++)
        {
            await using var host = new TestHost();
            var result = await new Engine().RunAsync(new Evaluation.Evaluation(script), host, CancellationToken.None);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(expected, host.StandardOutput.TextContent);
            ByteCaptureAssert.Empty(host.StandardError.Content);
        }
    }

    [Theory]
    [InlineData("", "body")]
    [InlineData(" \t", "body")]
    [InlineData(" \n\t", "")]
    [InlineData("0", "")]
    public async Task PublicArithmeticForConstructionKeepsParsedConditionSemantics(string condition, string expected)
    {
        var parsedScript = Parser.Parse($"for ((;{condition};)); do printf body; break; done");
        var parsed = Assert.IsType<ArithmeticForCommand>(Assert.Single(parsedScript.Commands));
        var constructed = new ArithmeticForCommand(parsed.Expression, parsed.Body);
        var initialized = new ArithmeticForCommand(ShellSource.FromText(";;"), parsed.Body) with { Expression = parsed.Expression };

        foreach (var script in new[] { parsedScript, new ParsedScript([constructed]), new ParsedScript([initialized]) })
        {
            await using var host = new TestHost();
            var result = await new Engine().RunAsync(new Evaluation.Evaluation(script), host);
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.True(host.StandardError.Content.IsEmpty);
        }
    }

    [Fact]
    public void RecordCopiesRebuildSyntaxOnlyForChangedExpressions()
    {
        var expression = ShellSource.FromText("value+1");
        var command = new ArithmeticCommand(Expression: expression);
        var same = command with { };
        Assert.Equal(command, same);
        Assert.Equal(command.GetHashCode(), same.GetHashCode());
        Assert.Same(command.Syntax, same.Syntax);
        same.Deconstruct(out var originalSource);
        Assert.True(expression.Bytes.Equals(originalSource.Bytes));

        var changed = command with { Expression = ShellSource.FromText("7") };
        Assert.NotEqual(command, changed);
        Assert.NotSame(command.Syntax, changed.Syntax);
        Assert.Equal(7, changed.Syntax.Syntax?.Prepared.LiteralValue);

        var body = Assert.Single(Parser.Parse(":").Commands);
        var loop = new ArithmeticForCommand(ShellSource.FromText("i=0;i<3;i++"), body);
        var loopCopy = loop with { Body = body };
        Assert.Equal(loop, loopCopy);
        Assert.Equal(loop.GetHashCode(), loopCopy.GetHashCode());
        Assert.Same(loop.Condition, loopCopy.Condition);
        var changedLoop = loop with { Expression = ShellSource.FromText("i=0;0;i++") };
        Assert.NotEqual(loop, changedLoop);
        Assert.Equal(0, changedLoop.Condition.Syntax?.Prepared.LiteralValue);
        Assert.NotSame(loop.Condition, changedLoop.Condition);
        changedLoop.Deconstruct(out var clauses, out var copiedBody);
        Assert.Equal("i=0;0;i++", clauses.ToUtf8String());
        Assert.Same(body, copiedBody);
    }
}
