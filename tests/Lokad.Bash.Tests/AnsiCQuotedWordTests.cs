using System.Runtime.InteropServices;
using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed class AnsiCQuotedWordTests
{
    [Theory]
    [InlineData("printf '%s' \"$ordinary\" $$\n", -1)]
    [InlineData("$name $\\\n{word} $next", 6)]
    [InlineData("$'literal' $\\\n\"locale\" $42", 11)]
    [InlineData("a$\\\n\\\n'quoted'", 1)]
    public void QuoteModeRereadDetectionUsesLogicalDollarIntroducers(string source, int expected)
    {
        var spelling = ShellSource.FromText(source);
        Assert.Equal(expected, ShellSourceCursor.FindLastExtendedQuoteMarker(spelling.AsSpan(), CancellationToken.None));
    }

    [Theory]
    [InlineData("$'probe-f'", "probe-f")]
    [InlineData("$''", "")]
    [InlineData("$'a b\\tc'", "a b\tc")]
    [InlineData("$'\\a\\b\\e\\E\\f\\n\\r\\t\\v'", "\u0007\b\u001b\u001b\f\n\r\t\u000b")]
    [InlineData("$'\\\\\\\"\\'\\?'", "\\\"'?")]
    [InlineData("$'\\q\\z\\x\\u\\U'", "\\q\\z\\x\\u\\U")]
    [InlineData("$'\\x41F'", "AF")]
    [InlineData("$'\\1017\\0101'", "A7\b1")]
    [InlineData("$'\\u03bb\\U0001f642'", "λ🙂")]
    [InlineData("$'\\303\\251'", "é")]
    [InlineData("$'left\\0right'", "left")]
    [InlineData("$'left\\x00right'", "left")]
    [InlineData("$'left\\u0000right'", "left")]
    [InlineData("$'\\cA\\c?\\c@tail'", "\u0001\u007f")]
    [InlineData("$'\\c\\\\'", "\u001c")]
    [InlineData("$'tail\\c'", "tail\\c")]
    [InlineData("$'a\\\nb'", "a\\\nb")]
    [InlineData("$'a\rb'", "a\rb")]
    [InlineData("$\\\n'a\\tb'", "a\tb")]
    [InlineData("$'${missing}$(printf effect)`printf effect`$((1+2))'", "${missing}$(printf effect)`printf effect`$((1+2))")]
    [InlineData("$'\\c!\\c0\\c~'", "\u0001\u0010\u001e")]
    [InlineData("$'\\c\\''", "\u001c'")]
    public void Tokenizer_DecodesLiteralWithoutLosingSourceRange(string source, string expected)
    {
        var tokenizer = new Tokenizer(ShellSource.FromText(source + " tail"));

        var token = tokenizer.NextToken();
        Assert.True(token.TryGetWordToken(out var wordToken));
        var word = Assert.IsType<WordToken>(wordToken).Word;
        var part = Assert.Single(word.Parts);
        Assert.Equal(WordPartKind.SingleQuoted, part.Kind);
        Assert.Equal(expected, part.GetUtf8Text());
        Assert.Equal(ShellSource.FromText(source).Bytes.ToArray(), ShellSource.FromText(source + " tail").Bytes[token.Source].ToArray());
        Assert.True(tokenizer.NextToken().TryGetWordToken(out var trailing));
        Assert.Equal("tail", Assert.Single(Assert.IsType<WordToken>(trailing).Word.Parts).GetUtf8Text());
    }

    [Theory]
    [InlineData("printf '<%q>\\n' pre$'a\\tb'post\n\n", "<$'prea\\tbpost'>\n")]
    [InlineData("printf '<%q>\\n' pre$'a\\0b'post\n\n", "<preapost>\n")]
    [InlineData("printf '<%q>\\n' '$''a\\tb'\n\n", "<\\$a\\\\tb>\n")]
    [InlineData("printf '<%q>\\n' \"$'a\\tb'\"\n\n", "<\\$\\'a\\\\tb\\'>\n")]
    [InlineData("printf '<%q>\\n' \\$'a\\tb'\n\n", "<\\$a\\\\tb>\n")]
    [InlineData("unset v; printf '<%q>\\n' \"${v:-$'a\\tb'}\"\n\n", "<$'a\\tb'>\n")]
    [InlineData("unset v; printf '<%q>\\n' ${v:-$'a\\'b}c'}\n\n", "<a\\'b\\}c>\n")]
    [InlineData("printf '<%q>\\n' \"$(printf '%s' $'a\\'b)c')\"\n\n", "<a\\'b\\)c>\n")]
    [InlineData("a=($'a\\tb' $'c\\'d'); printf '<%q>\\n' \"${a[@]}\"\n\n", "<$'a\\tb'>\n<c\\'d>\n")]
    [InlineData("case \"'\" in $'\\'') printf hit;; *) printf miss;; esac\n\n", "hit")]
    [InlineData("cat <<$'E\\x4fF'\nbody\nEOF\n\n\n", "body\n")]
    [InlineData("cat <<EOF\n$'a\\tb'\nEOF\n\n\n", "$'a\\tb'\n")]
    [InlineData("printf '%s' $'\\u03bb\\U0001f642'\n\n", "λ🙂")]
    public async Task Evaluation_PreservesQuotedContexts(string script, string expected)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [BothExecutionModes("v=ready\nprintf '[%s]' \"${v:-$'a\\0hidden'}\"\nprintf '<after:%s>' \"$?\"\n",
        0, "<after:1>", "line 2: bad substitution: no closing `}' in \"${v:-a\n")]
    [BothExecutionModes("unset v outer\nprintf '[%s]' \"${outer:-${v:-$'a\\x00hidden'}}\"\nprintf '<after:%s>' \"$?\"\n",
        0, "<after:1>", "line 2: bad substitution: no closing `}' in \"${outer:-${v:-a\n")]
    [BothExecutionModes("unset v; n=0\nprintf '[arg:%s]' \"$((++n))${v:-$'a\\0hidden'}\"\nprintf '[next:%s n:%s]' \"$?\" \"$n\"\n",
        0, "[next:1 n:0]", "line 2: bad substitution: no closing `}' in \"$((++n))${v:-a\n")]
    [BothExecutionModes("unset v; n=0\nprintf '[arg:%s]' \"$((++n))\" \"${v:-$'a\\0hidden'}\" 2>err\n"
        + "printf '[next:%s n:%s]' \"$?\" \"$n\"\n",
        0, "[next:1 n:1]", "line 2: bad substitution: no closing `}' in \"${v:-a\n")]
    [BothExecutionModes("unset v\nprintf '[%s]' \"$(printf seen >&2; printf str)${v:-$'a\\0hidden'}\"\nprintf '<after:%s>' \"$?\"\n",
        0, "<after:1>", "line 2: bad substitution: no closing `}' in \"$(printf seen 1>&2; printf str)${v:-a\n")]
    [BothExecutionModes("unset v\nprintf '[%s]' \"${v:-$'a}\\0hidden'}\"\nprintf '<after:%s>' \"$?\"\n",
        0, "[a]<after:0>", "")]
    [BothExecutionModes("unset v\ntrap 'printf \"EXIT:%s\" \"$?\"' EXIT\nset -e\nprintf '%s' \"${v:-$'a\\0hidden'}\"\nprintf bad\n",
        1, "EXIT:1", "line 4: bad substitution: no closing `}' in \"${v:-a\n")]
    public Task DecodedNulEndsAWordWithAnUnprotectedParameterOperand(bool prepared, string script, int status, string stdout, string stderr) =>
        AssertExpansionAsync(prepared, script, status, stdout, stderr);

    [Theory]
    [BothExecutionModes("n=0; unset v\nprintf '[%s]' \"$((++n))\" \"$(printf inner >&2; printf %s \"${v:-$'a\\0hidden'}\")\" 2>err\n"
        + "printf '[next:%s n:%s]' \"$?\" \"$n\"",
        0, "[next:1 n:0]", "command substitution: line 3: unexpected EOF while looking for matching `\"'\n")]
    [BothExecutionModes("n=0; unset v\nprior=$((++n)) value=$(printf inner >&2; printf %s \"${v:-$'a\\0hidden'}\")\n"
        + "printf '[next:%s n:%s]' \"$?\" \"$n\"",
        0, "[next:1 n:1]", "command substitution: line 3: unexpected EOF while looking for matching `}'\n")]
    [BothExecutionModes("unset v\nprintf '[%s]' \"$(((1)); false && printf %s \"${v:-$'a\\0hidden'}\"; printf skipped)\"\n"
        + "printf '[next:%s]' \"$?\"",
        0, "[next:1]", "line 2: bad substitution: no closing `}' in \"$(((1)); false && printf %s \"${v:-a\n")]
    [BothExecutionModes("unset v\nprintf '[%s]' \"$(((1)); printf %s \"${v:-$'a}\\0hidden'}\"; printf skipped)\"\n"
        + "printf '[next:%s]' \"$?\"",
        0, "[next:1]", "line 2: bad substitution: no closing `)' in \"$(((1)); printf %s \"${v:-a}\n")]
    [BothExecutionModes("unset v\nprintf '[%s]' \"$(((1)); x=$(printf %s \"${v:-$'a\\0hidden'}\"); printf skipped)\"\n"
        + "printf '[next:%s]' \"$?\"",
        0, "[next:1]", "command substitution: line 3: unexpected EOF while looking for matching `\"'\n")]
    [BothExecutionModes("a=ready; unset v\nprintf '[%s]' \"${a:-$(printf inner >&2; printf %s \"${v:-$'a\\0hidden'}\")}\"\n"
        + "printf '[next:%s]' \"$?\"",
        0, "[next:1]", "command substitution: line 4: unexpected EOF while looking for matching `)'\n")]
    [BothExecutionModes("a=ready; unset v\nprintf '[%s]' ${a:-$(((1)); printf inner >&2; printf %s \"${v:-$'a\\0hidden'}\")}\n"
        + "printf '[next:%s]' \"$?\"",
        0, "[next:1]", "line 2: bad substitution: no closing `}' in ${a:-$(((1)); printf inner >&2; printf %s \"${v:-a\n")]
    [BothExecutionModes("unset v\ntrap 'printf \"[exit:%s]\" \"$?\"' EXIT\nset -e\n"
        + "if printf '[%s]' \"$(printf inner >&2; printf %s \"${v:-$'a\\0hidden'}\")\"; then printf skipped; fi\nprintf after",
        2, "[exit:2]", "command substitution: line 5: unexpected EOF while looking for matching `\"'\n")]
    public Task DecodedNulCaptureFailsBeforeItsBodyRuns(bool prepared, string script, int status, string stdout, string stderr) =>
        AssertExpansionAsync(prepared, script, status, stdout, stderr);

    [Theory]
    [BothExecutionModes("$((++n))$(printf inner >&2; printf %s \"${v:-$'a\\0hidden'}\")",
        "[next:1 n:1]", "command substitution: line 4: unexpected EOF while looking for matching `}'\n")]
    [BothExecutionModes("\"$((++n))$(printf inner >&2; printf %s \"${v:-$'a\\0hidden'}\")\"",
        "[next:1 n:0]", "command substitution: line 4: unexpected EOF while looking for matching `\"'\n")]
    public Task DisabledBraceExpansionChecksDamagedCapturesAtTheReachedQuoteBoundary(
        bool prepared, string word, string stdout, string stderr) =>
        AssertExpansionAsync(prepared, "set +B\nn=0; unset v\nprintf '[%s]' " + word
            + "\nprintf '[next:%s n:%s]' \"$?\" \"$n\"\n", 0, stdout, stderr);

    [Theory]
    [BothExecutionModes]
    public Task ExtendedQuotesFollowTheReaderUnitAndTheFunctionDefinition(bool prepared)
    {
        const string script = """
            {
                shopt -u extquote
                printf '<group:%s>' "${v:-$'A\nB'}"
            }
            f() { printf '<function:%s>' "${v:-$'A\nB'}"; }
            printf '<line:%s:%s>' "$LINENO" "${v:-$'A\nB'}"
            shopt -s extquote; f
            printf '<next:%s>' "${v:-$'A\nB'}"
            """;

        return AssertExpansionAsync(prepared, script, 0, "<group:A\nB><line:6:$'A\\nB'><function:$'A\\nB'><next:A\nB>", "");
    }

    [Theory]
    [BothExecutionModes]
    public Task ExtendedQuotesDistinguishModernAndBacktickReaders(bool prepared)
    {
        const string script = """
            modern=$(
                shopt -u extquote
                printf '%s' "${v:-$'A\nB'}"
            )
            legacy=`
                shopt -u extquote
                printf '%s' "${v:-$'A\nB'}"
            `
            shopt -u extquote
            next=$(
                shopt -s extquote
                printf '%s' "${v:-$'A\nB'}"
            )
            printf '<%s><%s><%s><%s>' "$modern" "$legacy" "$next" "${v:-$'A\nB'}"
            """;

        return AssertExpansionAsync(prepared, script, 0, "<A\nB><$'A\\nB'><A\nB><$'A\\nB'>", "");
    }

    [Theory]
    [BothExecutionModes]
    public Task DisabledExtendedQuotesPreserveTheDollarDuringLocaleQuoteRemoval(bool prepared)
    {
        const string script = """
            A=prefix
            shopt -u extquote
            printf '<%s>' "${v:-$"A B"}"
            """;

        return AssertExpansionAsync(prepared, script, 0, "<prefix B>", "");
    }

    private const string ArithmeticQuoteModeCapture = """$(if test "${missing:-$'x'}" = x; then printf 3; else printf 4; fi)""";

    [Theory]
    [BothExecutionModes("printf '%s' \"$[ CAPTURE + 1 ]\"", "5")]
    [BothExecutionModes("printf '%s' \"$(( CAPTURE + 1 ))\"", "5")]
    [BothExecutionModes("printf '%s' $[ CAPTURE + 1 ]", "5")]
    [BothExecutionModes("printf '%s' $(( CAPTURE + 1 ))", "5")]
    [BothExecutionModes("(( picked=CAPTURE + 1 )); printf '%s' \"$picked\"", "5")]
    [BothExecutionModes("for (( i=CAPTURE; i<5; i++ )); do printf '%s' \"$i\"; done", "4")]
    [BothExecutionModes("printf '%s' \"${letters: CAPTURE}\"", "efg")]
    [BothExecutionModes("printf '%s' \"${letters:0: CAPTURE}\"", "abcd")]
    public Task ArithmeticOperandsKeepTheReadQuoteMode(bool prepared, string command, string expected) =>
        AssertExpansionAsync(prepared, "letters=abcdefg\nshopt -u extquote\n"
            + command.Replace("CAPTURE", ArithmeticQuoteModeCapture, StringComparison.Ordinal) + "\n", 0, expected, "");

    [Theory]
    [BothExecutionModes("-s", "-s", "4")]
    [BothExecutionModes("-s", "-u", "4")]
    [BothExecutionModes("-u", "-s", "4")]
    [BothExecutionModes("-u", "-u", "5")]
    public Task ArithmeticCaptureInAFunctionUsesReadAndReachedQuoteModes(bool prepared, string read, string reached, string expected)
    {
        var script = $"shopt {read} extquote\nf() {{ printf '%s' \"$(( {ArithmeticQuoteModeCapture} + 1 ))\"; }}\n"
            + $"shopt {reached} extquote; f\n";
        return AssertExpansionAsync(prepared, script, 0, expected, "");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModernInputRereadsPreservedQuotesAndKeepsTheCallerAssignment(bool prepared)
    {
        const string script = """
            shopt -u extquote
            f() { printf '<%s><%s>' "$(<"${path:=$'sample'}")" "$path"; }
            shopt -s extquote
            f
            """;

        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        host.AddFile("/sample", "data\n");
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<data><sample>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes]
    public Task RenderedCaptureKeepsRereadFunctionSyntaxThroughExit(bool prepared)
    {
        const string script = """
            shopt -u extquote
            text=$(
                shopt -s extquote
                f() { printf '<%s>' "${v:-$'A\nB'}"; }
                trap f EXIT
            )
            printf '%s' "$text"
            """;

        return AssertExpansionAsync(prepared, script, 0, "<A\nB>", "");
    }

    private static async Task AssertExpansionAsync(bool prepared, string script, int status, string stdout, string stderr)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(stdout, host.StandardOutput.TextContent);
        Assert.Equal(stderr, host.StandardError.TextContent);
        Assert.False(await EndToEndHarness.FileExistsAsync(host, "/err"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task Invocation_PassesDecodedSeparatorInsteadOfCommandLocalEscapeSpelling()
    {
        var evaluation = new Evaluation.Evaluation(Parser.Parse("sort -t $'\\t' -k2,2nr /file.tsv"));
        var operation = Assert.IsType<RunCommand>(await evaluation.GetNextStep());

        Assert.Equal(new[] { "-t", "\t", "-k2,2nr", "/file.tsv" }, operation.Command.Arguments.Select(argument => argument.ToUtf8String()));
        operation.SetResult(new CommandExecutionResult.Completed(0));
        Assert.Null(await evaluation.GetNextStep());
    }

    [Theory]
    [InlineData("$'a\\'")]
    [InlineData("$'a")]
    [InlineData("$'\\0unterminated")]
    public void Tokenizer_RejectsUnterminatedQuotesEvenAfterNul(string source)
    {
        Assert.Throws<SyntaxException>(() => Parser.Parse("printf '%s' " + source));
    }

    [Theory]
    [InlineData("$\\\n'a\\\nb'\\\ntail", "$'a\\\nb'tail")]
    [InlineData("$'a\\'\\\nb'\\\ntail", "$'a\\'\\\nb'tail")]
    [InlineData("'$'\\\n'a\\\nb'", "'$''a\\\nb'")]
    public void LogicalText_PreservesQuotedLineContinuations(string source, string expected)
    {
        Assert.Equal(expected, ShellSourceCursor.RemoveLineContinuations(ShellSource.FromText(source)).ToUtf8String());
    }

    [Fact]
    public void NestedScanner_DoesNotTreatQuotedDelimitersOrSubstitutionsAsSyntax()
    {
        const string Source = "${value:-$'a\\'b}$(effect)'}tail";

        Assert.True(BracedParameterScanner.TryScan(ShellSource.FromText(Source), 0, out var closing, out var payload, out var command));
        Assert.Equal("tail", Source[(closing + 1)..]);
        Assert.Equal("value:-$'a\\'b}$(effect)'", payload.ToUtf8String());
        Assert.False(command);
    }

    [Theory]
    [InlineData("377", new byte[] { 0xff }, 3)]
    [InlineData("uD800", new byte[] { 0xed, 0xa0, 0x80 }, 5)]
    [InlineData("U00200000", new byte[] { 0xf8, 0x88, 0x80, 0x80, 0x80 }, 9)]
    [InlineData("cλ", new byte[] { 0x0e, 0xbb }, 2)]
    public void EscapePrimitive_PreservesNonUnicodeBytes(string source, byte[] expected, int consumed)
    {
        Span<byte> bytes = stackalloc byte[ShellEscapeDecoder.MaximumEscapeBytes];

        var result = ShellEscapeDecoder.Decode(ShellSource.FromText(source).AsSpan(), ShellEscapeMode.AnsiCQuoted, bytes);

        Assert.Equal(ShellEscapeStatus.Decoded, result.Status);
        // Original fixture lengths are UTF-16; the decoder now counts source bytes.
        Assert.Equal(ShellSource.FromText(source[..consumed]).Length, result.Consumed);
        Assert.Equal(expected, bytes[..result.Written].ToArray());
    }

    // Check native bytes without requiring a UTF-8 string conversion.
    [Theory]
    [InlineData("\\377", new byte[] { 0xff })]
    [InlineData("\\uD800", new byte[] { 0xed, 0xa0, 0x80 })]
    [InlineData("\\U00200000", new byte[] { 0xf8, 0x88, 0x80, 0x80, 0x80 })]
    [InlineData("\\cλ", new byte[] { 0x0e, 0xbb })]
    [InlineData("\\c🙂", new byte[] { 0x10, 0x9f, 0x99, 0x82 })]
    [InlineData("\\303\\251", new byte[] { 0xc3, 0xa9 })]
    [InlineData("\\0tail", new byte[] { })]
    [InlineData("\\U80000000", new byte[] { })]
    [InlineData("\\x{1234567890abcdef41}", new byte[] { (byte)'A' })]
    [InlineData("\\x{1042", new byte[] { (byte)'B' })]
    [InlineData("\\x{43no}", new byte[] { (byte)'C', (byte)'n', (byte)'o', (byte)'}' })]
    [InlineData("pre\\x{}tail", new byte[] { (byte)'p', (byte)'r', (byte)'e' })]
    public void ValueDecoder_PreservesNativeBytes(string value, byte[] expected)
    {
        Assert.Equal(expected, ShellEscapeDecoder.DecodeAnsiCValue(ShellSource.FromText(value).AsSpan()).Bytes.ToArray());
    }

    [Theory]
    [InlineData("\\", "\\")]
    [InlineData("\\0ignored", "")]
    public void ValueDecoder_PreservesLiteralRunsAfterTheFirstEscape(string suffix, string expectedSuffix)
    {
        var run = new string('x', 4096) + "\rλ";
        var source = ShellSource.FromText("\\t" + run + "\\q" + run + suffix);
        var expected = ShellValue.FromText("\t" + run + "\\q" + run + expectedSuffix);

        Assert.Equal(expected, ShellEscapeDecoder.DecodeAnsiCValue(source.AsSpan()));
    }

    [Theory]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(4097)]
    public void QuoteRemovalCompactsOnlySelectedPairsAcrossLiteralRuns(int width)
    {
        var run = new byte[width];
        run.AsSpan().Fill((byte)'x');
        run[^2] = 0xff;
        run[^1] = (byte)'\r';
        byte[] input = [1, 1, .. run, 1, 127, 1, 32, 1, 128, 1];
        (QuoteEscapeRemoval Mode, byte[] Expected)[] cases =
        [
            (QuoteEscapeRemoval.None, input),
            (QuoteEscapeRemoval.EscapePairs, [1, .. run, 1, 127, 1, 32, 1, 128, 1]),
            (QuoteEscapeRemoval.ControlBytes, [1, .. run, 127, 1, 32, 1, 128, 1]),
            (QuoteEscapeRemoval.ControlBytesAndSpaces, [1, .. run, 127, 32, 1, 128, 1])
        ];
        foreach (var (mode, expected) in cases)
        {
            var buffer = (byte[])input.Clone();
            var end = ShellEscapeDecoder.RemoveQuoteEscapes(buffer, mode, CancellationToken.None);
            Assert.Equal(expected, buffer[..end]);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("\\q\\xg\\")]
    public void UnchangedLiteralOwnsOneExactCopy(string suffix)
    {
        var expected = ShellSource.FromText(new string('x', 4096) + suffix).Bytes.ToArray();
        var input = expected.ToArray();
        var governor = new MemoryGovernor(input.Length);
        using var memory = new MemoryCapacity(governor, 0);

        var decoded = ShellEscapeDecoder.DecodeAnsiCValue(input, memory);

        Assert.Equal(input.Length, memory.Bytes);
        input.AsSpan().Clear();
        Assert.Equal(expected, decoded.Bytes.ToArray());
        memory.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void UnchangedEscapedValueKeepsItsAlreadyOwnedBacking()
    {
        var input = ShellValue.FromText("text\\q\\xg\\");
        var governor = new MemoryGovernor(0);
        using var memory = new MemoryCapacity(governor, 0);

        var decoded = ShellEscapeDecoder.DecodeAnsiCValue(input, memory);

        Assert.True(decoded.Bytes.Equals(input.Bytes));
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("")]
    [InlineData("pre\\q")]
    public void FirstDecodedNulRetainsOnlyTheLiteralPrefix(string prefix)
    {
        var input = ShellValue.FromText(prefix + "\\0" + new string('x', 4096));
        var expected = ShellValue.FromText(prefix);
        var governor = new MemoryGovernor(expected.Bytes.Length);
        using var memory = new MemoryCapacity(governor, 0);

        var decoded = ShellEscapeDecoder.DecodeAnsiCValue(input, memory, out var decodedNul);

        Assert.True(decodedNul);
        Assert.Equal(expected, decoded);
        Assert.Equal(expected.Bytes.Length, memory.Bytes);
        Assert.Equal(expected.Bytes.Length, governor.PeakBytes);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "\u0001prefix")]
    public void ParameterEscapeStopsBeforeQuoteMarkersInDiscardedSuffix(bool emptyIfs, string prefix)
    {
        var input = ShellValue.FromText(prefix + "\\x00" + new string('x', 4096) + "\u0001\u007f");
        var expected = ShellValue.FromText(prefix);
        var governor = new MemoryGovernor(expected.Bytes.Length);
        using var memory = new MemoryCapacity(governor, 0);

        var decoded = ShellEscapeDecoder.DecodeParameterEscapes(input, emptyIfs, memory);

        Assert.Equal(expected, decoded);
        Assert.Equal(expected.Bytes.Length, memory.Bytes);
        Assert.Equal(expected.Bytes.Length, governor.PeakBytes);
    }

    [Theory]
    [InlineData("grow", false)]
    [InlineData("grow", true)]
    [InlineData("compact", false)]
    [InlineData("compact", true)]
    [InlineData("remove-quote-markers", true)]
    public void ChangedEscapeValueKeepsOnlyItsPublishedBacking(string role, bool transform)
    {
        var prefix = new string('p', 4096);
        var (authored, expected) = role switch
        {
            "grow" => (prefix + "\\x41", prefix + "A"),
            "compact" => ("\\x41\\0" + prefix, "A"),
            "remove-quote-markers" => (prefix + "\u0001\u007f", prefix + "\u007f"),
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
        var source = ShellValue.FromText(authored);
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var memory = new MemoryCapacity(owner, 0);
        var nul = false;

        var value = transform ? ShellEscapeDecoder.DecodeParameterEscapes(source, emptyIfs: false, memory)
            : ShellEscapeDecoder.DecodeAnsiCValue(source, memory, out nul);

        Assert.Equal(expected, value.ToUtf8String());
        Assert.Equal(!transform && role == "compact", nul);
        Assert.False(source.Bytes.Equals(value.Bytes));
        Assert.True(MemoryMarshal.TryGetArray(value.Bytes, out var array));
        var capacity = Assert.IsType<byte[]>(array.Array).Length;
        if (role == "compact")
            Assert.Equal(1, capacity);
        Assert.Equal(MemoryCapacity.ArrayBackingBytes<byte>(capacity), memory.Bytes);
        memory.ReleaseUnusedCapacity();
        Assert.Equal(memory.Bytes, governor.ReservedBytes);
        memory.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void EscapeDecoderRefundsUnpublishedBackingAfterGrowthRefusal()
    {
        const long existing = 128;
        var prefix = new string('p', 4096);
        var source = ShellValue.FromText(prefix + "\\x41");
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var memory = new MemoryCapacity(owner, existing);

        using (governor.Reserve(governor.LimitBytes - existing - 1024))
        {
            var before = governor.ReservedBytes;
            Assert.Throws<MemoryBudgetExceededException>(() => ShellEscapeDecoder.DecodeAnsiCValue(source, memory));
            Assert.True(governor.PeakBytes > before);
            Assert.Equal(existing, memory.Bytes);
            memory.ReleaseUnusedCapacity();
            Assert.Equal(before, governor.ReservedBytes);
        }

        var value = ShellEscapeDecoder.DecodeAnsiCValue(source, memory);
        Assert.Equal(prefix + "A", value.ToUtf8String());
        Assert.True(MemoryMarshal.TryGetArray(value.Bytes, out var array));
        Assert.Equal(existing + MemoryCapacity.ArrayBackingBytes<byte>(Assert.IsType<byte[]>(array.Array).Length), memory.Bytes);
        memory.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnchangedQuoteNormalizationSkipsStagingCopy(bool adjacentCapture)
    {
        const int repetitions = 32;
        var literal = new string('x', 8192) + "\\q";
        var source = ShellSource.FromText(adjacentCapture ? "((1)); printf '%s' $'" + literal + "'"
            : "${missing:-$'" + literal + "'}");
        ShellSource projected = default;

        AllocationAssert.SustainedReuse(() => projected = Normalize(), repetitions, maximumBytes: 20480L * repetitions);

        var expected = (adjacentCapture ? "((1)); printf '%s' '" : "missing:-'") + literal + "'";
        Assert.Equal(expected, projected.ToUtf8String());

        ShellSource Normalize()
        {
            var context = new ShellScanContext();
            if (adjacentCapture)
                return ShellSourceCursor.ReadAdjacentCaptureSpelling(context, source, 0, source.Length,
                    workspace: null, prepareReplay: true, out _, out _, out _).Source;
            var status = BracedParameterScanner.ScanWithPayload(context, source, 0, editedPayloadMemory: null,
                out _, out _, out var spelling,
                out _, out _, out _, trackRenderedLines: true, BracedParameterScanner.LexicalQuotes.Unquoted,
                resolveLateSubscripts: false, projectNameArithmetic: false, normalizeLegacyCaptures: false, out _, out _, out _);
            if (status != BracedParameterScanStatus.Found)
                throw new InvalidOperationException("Expected a complete braced operand.");
            return spelling.Source;
        }
    }
}
