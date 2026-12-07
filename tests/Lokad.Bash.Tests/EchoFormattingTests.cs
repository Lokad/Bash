using Lokad.Bash.Commands;
using Lokad.Bash.Formatting;
using Lokad.Bash.Memory;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed class EchoFormattingTests
{
    [Theory]
    [InlineData(new string[] { }, 0, "\n")]
    [InlineData(new[] { "-n" }, 1, "")]
    [InlineData(new[] { "-n", "-n", "value" }, 2, "value")]
    [InlineData(new[] { "-nnn", "value" }, 1, "value")]
    [InlineData(new[] { "-nn", "-n" }, 2, "")]
    [InlineData(new[] { "-n", "-nn", "", "value", "" }, 2, " value ")]
    [InlineData(new[] { "-nn", "--", "-n" }, 1, "-- -n")]
    [InlineData(new[] { "-n", "-nx", "-nn" }, 1, "-nx -nn")]
    [InlineData(new[] { "-nx", "-n" }, 0, "-nx -n\n")]
    [InlineData(new[] { "-", "-nn" }, 0, "- -nn\n")]
    [InlineData(new[] { "", "-nn" }, 0, " -nn\n")]
    [InlineData(new[] { "value", "-nn" }, 0, "value -nn\n")]
    public void FormatsLeadingNewlineOptionsAndSizesTheRemainingOperands(
        string[] arguments, int firstArgument, string expected)
    {
        var operands = arguments.Select(ShellValue.FromText).ToArray();
        var bytes = ShellValue.FromText(expected).Bytes;
        var format = EchoFormatting.GetOutputFormat(operands);

        Assert.Equal(firstArgument, format.FirstArgument);
        Assert.Equal(firstArgument != 0, format.SuppressNewline);
        Assert.Equal(bytes.Length, format.Length);
        var governor = new MemoryGovernor(bytes.Length);
        using (var output = governor.CreateScope())
        {
            Assert.Equal(bytes.ToArray(), EchoFormatting.Format(operands, format, output).ToArray());
            Assert.Equal(bytes.Length, governor.ReservedBytes);
        }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void PreservesRawBytesInTheFirstNonOption()
    {
        ShellValue[] operands =
        [
            ShellValue.FromText("-nn"),
            ShellValue.FromBytes(new byte[] { (byte)'-', (byte)'n', 0xff }),
            ShellValue.FromText("-n")
        ];
        var expected = new byte[] { (byte)'-', (byte)'n', 0xff, (byte)' ', (byte)'-', (byte)'n' };
        var format = EchoFormatting.GetOutputFormat(operands);
        using var output = new MemoryGovernor(expected.Length).CreateScope();

        Assert.Equal(1, format.FirstArgument);
        Assert.Equal(expected, EchoFormatting.Format(operands, format, output).ToArray());
    }

    [Theory]
    [InlineData("-nn", "value", "value")]
    [InlineData("-nne", @"a\tb", "a\tb")]
    [InlineData("-e", @"\cignored", "")]
    public async Task HostedEchoUsesExpandedOperands(string flags, string operand, string expected)
    {
        await using var host = EndToEndHarness.BuildTree([]);
        ShellValue[] arguments = [ShellValue.FromText(flags), ShellValue.FromText(operand)];
        var command = new CommandInvocation("echo", arguments, new ShellPath("/"), [],
            stdIn: null, stdOut: null, stdErr: null);

        var completion = await host.RunCommandAsync(command, CommandLaunchFailureReporting.Host, CancellationToken.None);

        Assert.Equal(0, Assert.IsType<CommandExecutionResult.Completed>(completion).ShellExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public void EvaluatorFormattingReusesAnUnchangedOperandWithoutOutputAllowance()
    {
        ReadOnlyMemory<byte> payload = new byte[] { 0, (byte)'\\', (byte)'c', (byte)'\r', 0xff, 0 }.AsMemory(1, 4);
        ShellValue[] operands = [ShellValue.FromText("-e"), ShellValue.FromText("-nnE"), ShellValue.FromBytes(payload)];
        var governor = new MemoryGovernor(0);
        var formatted = EchoFormatting.Format(operands, escapesByDefault: false, governor, out var output);
        using var owner = output;

        Assert.True(payload.Equals(formatted));
        Assert.Null(owner);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("-nne", false, "410DFF")]
    [InlineData("-nne", false, "415C7A5C78475C315C")]
    [InlineData("-nne", false, "")]
    [InlineData("-n", true, "415C7AFF")]
    public void EnabledEscapesCanLeaveOneOperandBorrowed(string option, bool escapesByDefault, string operandHex)
    {
        var raw = Convert.FromHexString("00" + operandHex + "00");
        ReadOnlyMemory<byte> operand = raw.AsMemory(1, raw.Length - 2);
        ShellValue[] arguments = [ShellValue.FromText(option), ShellValue.FromBytes(operand)];
        var governor = new MemoryGovernor(0);
        var formatted = EchoFormatting.Format(arguments, escapesByDefault, governor, out var output);
        using var owner = output;

        Assert.True(operand.Equals(formatted));
        Assert.Null(owner);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("-nn", null)]
    [InlineData("-e", @"\cignored")]
    public void EmptyEvaluatorOutputNeedsNoBuilder(string option, string? operand)
    {
        ShellValue[] arguments = operand == null
            ? [ShellValue.FromText(option)]
            : [ShellValue.FromText(option), ShellValue.FromText(operand)];
        var governor = new MemoryGovernor(0);
        var formatted = EchoFormatting.Format(arguments, escapesByDefault: false, governor, out var output);
        using var owner = output;

        Assert.True(formatted.IsEmpty);
        Assert.Null(owner);
        AllocationAssert.SustainedReuse(() => EchoFormatting.Format(arguments, escapesByDefault: false, governor, out _),
            iterations: 64, maximumBytes: 0);
        Assert.Equal(0, governor.PeakBytes);
    }

    [Theory]
    [InlineData(@"a\tb", "610962")]
    [InlineData(@"a\cignored", "61")]
    public void DecodingAndStoppingKeepTheirOwnedOutput(string operand, string expectedHex)
    {
        ShellValue[] arguments = [ShellValue.FromText("-ne"), ShellValue.FromText(operand)];
        var expected = Convert.FromHexString(expectedHex);
        var governor = new MemoryGovernor(expected.Length);
        var formatted = EchoFormatting.Format(arguments, escapesByDefault: false, governor, out var output);

        using (output)
        {
            Assert.NotNull(output);
            Assert.Equal(expected, formatted.ToArray());
            Assert.Equal(expected.Length, governor.ReservedBytes);
        }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void RefusedFormattingRetiresItsScopeBeforeReturning()
    {
        ShellValue[] arguments = [ShellValue.FromText("value")];
        var governor = new MemoryGovernor(0);
        IMemoryScope? output = null;

        Assert.Throws<MemoryBudgetExceededException>(() =>
            EchoFormatting.Format(arguments, escapesByDefault: false, governor, out output));
        Assert.Null(output);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(new[] { "-eE", @"a\tb" }, 1, false, "a\\tb\n")]
    [InlineData(new[] { "-E", "-e", @"a\tb" }, 2, false, "a\tb\n")]
    [InlineData(new[] { "-Enne", @"a\tb" }, 1, true, "a\tb")]
    [InlineData(new[] { "-e", "-nE", @"a\tb" }, 2, true, "a\\tb")]
    [InlineData(new[] { "-nex", @"a\tb", "-n" }, 0, false, "-nex a\\tb -n\n")]
    [InlineData(new[] { "-e", "-Ex", @"a\tb", "-n" }, 1, false, "-Ex a\tb -n\n")]
    [InlineData(new[] { "-e", "--", "-n", @"a\tb" }, 1, false, "-- -n a\tb\n")]
    [InlineData(new[] { "-e" }, 1, false, "\n")]
    [InlineData(new[] { "-en", "-E" }, 2, true, "")]
    public void EscapeOptionsUseTheLastReachedFlagAndConsumeOnlyCompleteGroups(
        string[] arguments, int first, bool suppressNewline, string expected)
    {
        var operands = arguments.Select(ShellValue.FromText).ToArray();
        var format = EchoFormatting.GetOutputFormat(operands);
        var bytes = ShellValue.FromText(expected).Bytes;
        using var owner = new MemoryGovernor(bytes.Length).CreateScope();

        Assert.Equal(new EchoFormatting.OutputFormat(first, suppressNewline, bytes.Length), format);
        Assert.Equal(bytes.ToArray(), EchoFormatting.Format(operands, format, owner).ToArray());
    }

    [Theory]
    [InlineData('e', "a\tb")]
    [InlineData('E', @"a\tb")]
    public void SuppliedFormatKeepsItsNewlinePolicyAcrossLaterEscapeOptions(char lastFlag, string payload)
    {
        ShellValue[] operands =
        [
            ShellValue.FromText("-n"),
            ShellValue.FromText("-" + new string('n', 256) + lastFlag),
            ShellValue.FromText(@"a\tb")
        ];
        var computed = EchoFormatting.GetOutputFormat(operands);
        Assert.Equal(new EchoFormatting.OutputFormat(2, true, payload.Length), computed);

        var governor = new MemoryGovernor(payload.Length + 1);
        var prepared = EchoFormatting.Format(operands, escapesByDefault: false, governor, out var computedOwner);
        using (computedOwner)
        {
            Assert.Equal(payload, ShellValue.FromBytes(prepared).ToUtf8String());
        }
        Assert.Equal(0, governor.ReservedBytes);

        var supplied = computed with { SuppressNewline = false, Length = computed.Length + 1 };
        using (var owner = governor.CreateScope())
        {
            var formatted = EchoFormatting.Format(operands, supplied, owner);
            Assert.Equal(payload + "\n", ShellValue.FromBytes(formatted).ToUtf8String());
            Assert.Equal(supplied.Length, governor.ReservedBytes);
        }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(@"\a\b\e\E\f\n\r\t\v\\", "07081B1B0C0A0D090B5C0A")]
    [InlineData(@"\1\12\123\777", "5C315C31325C3132335C3737370A")]
    [InlineData(@"\01\012\01234\0777\0000Z\08\09\0", "010A5334FF005A00380039000A")]
    [InlineData(@"\x4/Q\x41/Z\x4142", "042F51412F5A4134320A")]
    [InlineData(@"\xG\z\u", "5C78475C7A5C750A")]
    [InlineData(@"\?\u00E9\U0001F642", "5C3FC3A9F09F99820A")]
    [InlineData(@"\uD800\U00110000\U7FFFFFFF\UFFFFFFFF", "EDA080F4908080FDBFBFBFBFBF0A")]
    [InlineData(@"a\0b\x00c", "61006200630A")]
    public void EscapeGrammarPreservesLiteralEscapesAndWritesDecodedBytes(string operand, string expected)
    {
        var operands = new[] { ShellValue.FromText("-e"), ShellValue.FromText(operand) };
        var bytes = Convert.FromHexString(expected);
        var governor = new MemoryGovernor(bytes.Length);
        using var owner = governor.CreateScope();
        var display = EchoFormatting.GetOutputFormat(operands);

        Assert.Equal(bytes.Length, display.Length);
        Assert.Equal(bytes, EchoFormatting.Format(operands, display, owner).ToArray());
        Assert.Equal(bytes.Length, governor.ReservedBytes);
    }

    [Fact]
    public void StopEscapeAdmitsOnlyTheReachedOutputIncludingPrecedingSeparators()
    {
        var operands = new[]
        {
            ShellValue.FromText("-e"),
            ShellValue.FromText("head"),
            ShellValue.Empty,
            ShellValue.FromText(@"\c" + new string('x', 128 * 1024)),
            ShellValue.FromText(new string('y', 128 * 1024))
        };
        var governor = new MemoryGovernor(6);
        var display = EchoFormatting.GetOutputFormat(operands);
        Assert.True(display.SuppressNewline);
        Assert.Equal(6, display.Length);

        using (var owner = governor.CreateScope())
        {
            Assert.Equal("head  "u8.ToArray(), EchoFormatting.Format(operands, display, owner).ToArray());
            Assert.Equal(6, governor.ReservedBytes);
        }
        Assert.Equal(0, governor.ReservedBytes);
    }
}
