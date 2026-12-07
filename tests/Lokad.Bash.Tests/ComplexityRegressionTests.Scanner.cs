using Lokad.Bash.Helpers;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed partial class ComplexityRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnePatternCaseArmsUseCompactStorage(bool streamed)
    {
        const int Arms = 128;
        const int Repeats = 3;
        var input = ShellSource.FromText("case x in\n" + string.Concat(Enumerable.Repeat("a)  ;;\n", Arms)) + "esac\n").Bytes;

        Assert.Equal(Arms, ParseCase().Items.Count);
        AllocationAssert.SustainedReuse(() => _ = ParseCase(), Repeats, maximumBytes: Repeats * 70_000);

        CaseCommand ParseCase() => (CaseCommand)(streamed
            ? ((CommandUnitParseResult.Parsed)Parser.TryParseCommandUnits(input).Single()).Command
            : Parser.Parse(input).Commands[0]);
    }

    [Fact]
    public void ContinuedMixedExpansionAllocationStaysWithinDepthGrowthAllowance()
    {
        _ = Parser.Parse(BuildMixedExpansion(2, continued: true));
        var smaller = Measure(4);
        var larger = Measure(8);

        Assert.True(larger <= smaller * 4 + 64 * 1024,
            $"Doubling continued expansion depth allocated {smaller:N0} then {larger:N0} bytes.");

        static long Measure(int depth)
        {
            var source = BuildMixedExpansion(depth, continued: true);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var script = Parser.Parse(source);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Single(script.Commands);
            return allocated;
        }
    }

    [Fact]
    public void RejectedNameArithmeticSpellingBoundsAllocation()
    {
        const int Depth = 12;
        const int Repeats = 3;
        const string LocaleWord = "$\"2\"";
        var name = "p" + Enumerable.Range(0, Depth).Aggregate(LocaleWord,
            (operand, _) => "${hole:-$(( " + operand + " ))}");
        var input = ShellSource.FromText("function " + name + " { :; }").Bytes;

        var definition = Assert.IsType<FunctionDefinition>(Assert.Single(Parser.Parse(input).Commands));
        Assert.True(definition.Name.Syntax.HasFlag(FunctionNameSyntax.Invalid));
        Assert.Equal(name.Replace(LocaleWord, "\"2\""), definition.Name.Value.ToUtf8String());
        AllocationAssert.SustainedReuse(() => _ = Parser.Parse(input), Repeats, maximumBytes: Repeats * 128 * 1024);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    public async Task MixedExpansionContinuationsPreserveExecution(int depth, bool continued)
    {
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await host.RunAsync(BuildMixedExpansion(depth, continued), deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("v", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    private static string BuildMixedExpansion(int depth, bool continued)
    {
        var value = "v";
        for (var index = 0; index < depth; index++)
            value = "$(printf %s ${x:-" + (continued ? "\\\n" : "") + value + "})";
        return "printf %s \"" + value + "\"";
    }

    [Fact]
    public void CommandChainParsingAllocationScalesWithSourceLength()
    {
        _ = ShellCommandParser.TryParseChain("cat a | sort; cat b");
        var smaller = Measure(100);
        var larger = Measure(200);

        Assert.True(
            larger <= smaller * 3 + 64 * 1024,
            $"Doubling chain input allocated {smaller:N0} then {larger:N0} bytes.");

        static long Measure(int count)
        {
            var source = string.Join(";", Enumerable.Repeat("cat a | sort", count));
            var before = GC.GetAllocatedBytesForCurrentThread();
            var segments = ShellCommandParser.TryParseChain(source);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.NotNull(segments);
            Assert.Equal(count, segments.Count);
            Assert.All(segments, segment => Assert.Equal("cat a | sort", segment.Text));
            return allocated;
        }
    }

    [Fact]
    public void IfBodyKeywordChecksReuseStorageAcrossCommands()
    {
        const int iterations = 6;
        var body = string.Concat(Enumerable.Repeat(":; ", 128)) + ":;";
        var ifText = "if :; then " + body + " fi";
        var groupText = ("{ :; " + body + " }").PadRight(ifText.Length);
        var conditional = ShellSource.FromText(ifText).Bytes;
        var group = ShellSource.FromText(groupText).Bytes;
        Assert.IsType<IfCommand>(Assert.Single(Parser.Parse(conditional).Commands));
        Assert.IsType<GroupCommand>(Assert.Single(Parser.Parse(group).Commands));

        var conditionalBytes = AllocationAssert.MeasureAllocatedBytes(() => Parser.Parse(conditional), iterations);
        var groupBytes = AllocationAssert.MeasureAllocatedBytes(() => Parser.Parse(group), iterations);
        Assert.True(conditionalBytes.Median <= groupBytes.Median + 3 * 1024 * iterations,
            $"Parsing the if and group allocated {conditionalBytes} and {groupBytes} bytes over {iterations} parses per sample.");
    }

    [Fact]
    public void CommandDisplayDecodesALargeSinglePartWithoutCopyingItsBytes()
    {
        var argument = new string('a', 64 * 1024);
        var source = "show '" + argument + "'";
        _ = ShellCommandParser.TryParse(source);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = ShellCommandParser.TryParse(source);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.NotNull(result);
        Assert.Equal("show", result.Value.Name);
        Assert.Equal(argument, Assert.Single(result.Value.Arguments));
        Assert.True(allocated <= 290 * 1024, $"Single-part display allocated {allocated:N0} bytes.");
    }

    [Fact]
    public void CommandChainTrimsPaddingBeforeDecodingItsText()
    {
        var source = " \t" + new string(' ', 64 * 1024) + "show 'é🙂'\t ; λ \r \t";
        _ = ShellCommandParser.TryParseChain(source);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = ShellCommandParser.TryParseChain(source);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Equal("show 'é🙂'", result[0].Text);
        Assert.Equal("λ \r", result[1].Text);
        Assert.True(allocated <= 128 * 1024, $"Padded chain display allocated {allocated:N0} bytes.");
    }

    [Fact]
    public void CompoundArraySubscriptScanDoesNotAllocatePerOrdinaryCharacter()
    {
        var expectedIndex = "outer[" + new string('a', 100_000) + "]";
        var source = "[" + expectedIndex + "]=value";
        var shellSource = ShellSource.FromText(source);
        _ = ReadItem();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var item = ReadItem();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.NotNull(item.Element);
        Assert.Equal(expectedIndex, item.Element.Subscript.ToUtf8String());
        Assert.Equal("value", Assert.Single(item.Element.Value.Parts).GetUtf8Text());
        Assert.True(
            allocated < source.Length * 8L,
            $"Splitting a {source.Length:N0}-character subscript allocated {allocated:N0} bytes.");

        CompoundArrayItem ReadItem()
        {
            // Warm code, not bracket matches: each measurement must scan fresh input.
            var tokenizer = new Tokenizer(shellSource);
            Assert.True(tokenizer.NextToken().TryGetWordToken(out var token));
            Assert.True(tokenizer.TryReadCompoundArrayItem(token, declaration: false, out var item, out var error), error?.Message);
            return item;
        }
    }
}
