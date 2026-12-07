using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Tests;

public sealed class ParserCommandUnitTests
{
    [Fact]
    public void WordTokenKeepsTheOriginalWordAndOperandRange()
    {
        using var tokenizer = new Tokenizer(ShellSource.FromText("echo {"));
        Assert.False(default(Token).TryGetWordToken(out _));
        var command = tokenizer.NextToken();
        Assert.True(command.TryGetWordToken(out var commandWord));
        Assert.Equal(0..4, commandWord.Source);
        Assert.Same(command.Word, commandWord.Word);

        var brace = tokenizer.NextToken();
        Assert.Equal(TokenKind.OpenBrace, brace.Kind);
        Assert.False(brace.TryGetWordToken(out _));
        Assert.True(tokenizer.TryGetOperandWord(brace, out var operand));
        Assert.Equal(5..6, operand.Source);
        var literal = Assert.IsType<SourceWordPart>(Assert.Single(operand.Word.Parts));
        Assert.Equal(WordPartKind.Unquoted, literal.Kind);
        Assert.Equal("{", literal.GetUtf8Text());
    }

    [Fact]
    public void LocationUpdatesRequireAnExistingIdentity()
    {
        var source = ShellSource.FromText("1");
        var first = new ArithmeticCommand(source);
        var later = new ArithmeticCommand(source);
        var missing = new ArithmeticCommand(source);
        Assert.Equal(later, missing);

        var governor = new MemoryGovernor(1024);
        using var memory = new MemoryCapacity(governor, 0);
        var locations = new CommandLocations();
        var physical = new CommandLocation(1, 2, 3) { UnitReadLine = 4 };
        locations.Add(first, physical, memory);
        locations.Add(later, physical, memory);
        var admitted = memory.Bytes;

        Assert.Null(locations.UpdateExisting(missing, 0, static (_, _) => throw new InvalidOperationException()));
        Assert.False(locations.TryGet(missing, out _));
        Assert.Equal(physical, locations.UpdateExisting(first, 5, static (old, value) => old with { UnitReadLine = value }));
        Assert.Equal(physical, locations.UpdateExisting(later, 6, static (old, value) => old with { UnitReadLine = value }));
        Assert.True(locations.TryGet(first, out var firstUpdate));
        Assert.True(locations.TryGet(later, out var laterUpdate));
        Assert.Equal(physical with { UnitReadLine = 5 }, firstUpdate);
        Assert.Equal(physical with { UnitReadLine = 6 }, laterUpdate);
        Assert.Equal(admitted, memory.Bytes);
    }

    [Fact]
    public void CommandUnitsRetainTheWholeSourceSizeLimit()
    {
        using var commands = Parser.TryParseCommandUnits(new byte[Parser.MaximumScriptBytes + 1]).GetEnumerator();

        Assert.True(commands.MoveNext());
        var error = Assert.IsType<CommandUnitParseResult.Failed>(commands.Current).Error;

        Assert.Equal(Parser.ScriptSizeLimitMessage, error.Message);
        Assert.False(commands.MoveNext());
    }

    [Theory]
    [InlineData("value=changed\n'unterminated")]
    [InlineData("value=changed;\n'unterminated")]
    public void LaterLexicalFailureDoesNotPreventPublishingACompleteUnit(string source)
    {
        using var commands = Parser.TryParseCommandUnits(ShellSource.FromText(source).Bytes).GetEnumerator();

        Assert.True(commands.MoveNext());
        Assert.IsType<SimpleCommand>(Assert.IsType<CommandUnitParseResult.Parsed>(commands.Current).Command);
        Assert.True(commands.MoveNext());
        Assert.IsType<CommandUnitParseResult.Failed>(commands.Current);
        Assert.False(commands.MoveNext());
    }

    [Fact]
    public void SameLineSyntaxFailureDoesNotPublishPartialCommands()
    {
        using var commands = Parser.TryParseCommandUnits("value=changed; )\n"u8.ToArray()).GetEnumerator();

        Assert.True(commands.MoveNext());
        Assert.IsType<CommandUnitParseResult.Failed>(commands.Current);
        Assert.False(commands.MoveNext());
    }

    [Fact]
    public void LaterUnitErrorsRetainAbsoluteByteOffsetsAndFullScriptValidation()
    {
        var source = "printf 'é'\n)"u8.ToArray();
        var wholeScriptError = Assert.Throws<SyntaxException>(() => Parser.Parse(source));
        using var commands = Parser.TryParseCommandUnits(source).GetEnumerator();
        Assert.True(commands.MoveNext());

        Assert.True(commands.MoveNext());
        var unitError = Assert.IsType<CommandUnitParseResult.Failed>(commands.Current).Error;

        Assert.Equal(source.Length - 1, unitError.Offset);
        Assert.Equal(wholeScriptError.Offset, unitError.Offset);
        Assert.Equal(wholeScriptError.Message, unitError.Message);
        Assert.False(commands.MoveNext());
    }

    [Theory]
    [InlineData(": >'a\nb'\n", 1, 2, 1)]
    [InlineData(": 2>'a\nb'\n", 1, 2, 1)]
    [InlineData(": {out}>'a\nb'\n", 1, 2, 1)]
    [InlineData(": >'a\nb' 'later\nword'\n", 3, 3, 1)]
    public void MultilineRedirectionsKeepTheLastCommandWordLine(
        string source, int lastWordLine, int endLine, int diagnosticLine)
    {
        var bytes = ShellSource.FromText(source).Bytes;
        var script = Parser.Parse(bytes);
        var unit = Assert.IsType<CommandUnitParseResult.Parsed>(Assert.Single(Parser.TryParseCommandUnits(bytes)));

        AssertLocation(Assert.Single(script.Commands), script.Locations);
        AssertLocation(unit.Command, unit.Locations);

        void AssertLocation(ICommand command, CommandLocations? locations)
        {
            Assert.NotNull(locations);
            Assert.True(locations.TryGet(command, out var location));
            Assert.Equal(lastWordLine, location.LastWordLine);
            Assert.Equal(endLine, location.EndLine);
            Assert.Equal(diagnosticLine, location.RedirectionDiagnosticLine);
        }
    }

    [Fact]
    public void LaterHereDocumentsDoNotChangeEarlierCompletedUnits()
    {
        using var commands = Parser.TryParseCommandUnits(
            "cat <<EOF\nfirst\nEOF\ncat <<EOF\nsecond\nEOF\n"u8.ToArray()).GetEnumerator();
        Assert.True(commands.MoveNext());
        var first = Assert.IsType<SimpleCommand>(Assert.IsType<CommandUnitParseResult.Parsed>(commands.Current).Command);
        var firstBody = Assert.Single(Assert.Single(first.Redirections).Target.Parts);
        Assert.Equal("first\n", firstBody.GetUtf8Text());

        Assert.True(commands.MoveNext());
        var second = Assert.IsType<SimpleCommand>(Assert.IsType<CommandUnitParseResult.Parsed>(commands.Current).Command);
        Assert.Equal("second\n", Assert.Single(Assert.Single(second.Redirections).Target.Parts).GetUtf8Text());
        Assert.Equal("first\n", firstBody.GetUtf8Text());
        Assert.False(commands.MoveNext());
    }

    [Theory]
    [InlineData("a[0]=value\n", true, 0)]
    [InlineData("a[0]=value; )\n", false, 0)]
    [InlineData("{ :; } <<EOF\nbody\nEOF\n", true, 3)]
    [InlineData("{ :; } <<EOF; )\nbody\nEOF\n", false, 0)]
    public void PublishingAUnitRefundsReaderScratch(string source, bool succeeds, int documentLine)
    {
        var governor = new MemoryGovernor(64 * 1024);
        var budget = new CountingMemoryBudget(governor);
        using var owner = budget.CreateScope();
        using var syntax = new MemoryCapacity(owner, 0);
        var context = new ShellScanContext { SyntaxMemory = syntax };
        using var commands = Parser.TryParseCommandUnits(ShellSource.FromText(source).Bytes, context).GetEnumerator();

        Assert.True(commands.MoveNext());
        var reservedAtHandoff = governor.ReservedBytes;
        Assert.True(reservedAtHandoff > 0);
        Assert.True(budget.ReservationCalls >= 2);
        Assert.True(governor.PeakBytes > reservedAtHandoff);
        if (succeeds)
        {
            var unit = Assert.IsType<CommandUnitParseResult.Parsed>(commands.Current);
            Assert.NotNull(unit.Locations);
            Assert.True(unit.Locations.TryGet(unit.Command, out var location));
            Assert.Equal(documentLine, location.CompoundHereDocumentLine);
        }
        else
        {
            var unit = Assert.IsType<CommandUnitParseResult.Failed>(commands.Current);
            Assert.Equal(source.IndexOf(')'), unit.Error.Offset);
        }

        commands.Dispose();
        Assert.Equal(reservedAtHandoff, governor.ReservedBytes);
    }
}
