using Lokad.Bash.Files;
using Lokad.Bash.Tree;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests;

public sealed class ByteHereDocumentTests
{
    private const string EofWarning = "line 2: warning: here-document at line 1 delimited by end-of-file (wanted `END')\n";

    [Theory]
    [BothExecutionModes("cat <<END\nbody", "body\n", EofWarning, 0)]
    [BothExecutionModes("cat <<END\n\\\n", "", EofWarning, 0)]
    [BothExecutionModes("cat <<END\none\ntwo\n", "one\ntwo\n",
        "line 3: warning: here-document at line 1 delimited by end-of-file (wanted `END')\n", 0)]
    [BothExecutionModes("cat <<END\nbody\\\n", "body\n",
        "line 3: warning: here-document at line 1 delimited by end-of-file (wanted `END')\n", 0)]
    [BothExecutionModes("cat <<END \\\n", "",
        "line 2: warning: here-document at line 2 delimited by end-of-file (wanted `END')\n", 0)]
    [BothExecutionModes("cat <<FIRST <<SECOND\nbody", "",
        "line 2: warning: here-document at line 1 delimited by end-of-file (wanted `FIRST')\n"
        + "line 2: warning: here-document at line 2 delimited by end-of-file (wanted `SECOND')\n", 0)]
    [BothExecutionModes("exit 9\ncat <<END\nbody", "", "", 9)]
    [BothExecutionModes("exit 9; cat <<END\nbody", "", EofWarning, 9)]
    [BothExecutionModes("printf 'prior\\n' >&2\nprintf 'same\\n' >&2; cat <<END\nbody", "body\n",
        "prior\nline 3: warning: here-document at line 2 delimited by end-of-file (wanted `END')\nsame\n", 0)]
    [BothExecutionModes("false && cat <<END\n$(printf forbidden >&2)\n", "", EofWarning, 1)]
    public async Task EofWarningsBelongToTheReachedCommandUnit(bool prepared, string source, string output, string error, int exitCode)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("bash -c 'cat <<END\n\\' label", "5CFF0A", "label: " + EofWarning)]
    [InlineData("eval 'cat <<END\n\\'", "5CFF0A",
        "line 3: warning: here-document at line 2 delimited by end-of-file (wanted `END')\n")]
    [InlineData("source ./script", "5CFF0A", "./script: " + EofWarning)]
    [InlineData("bash ./script", "", "./script: " + EofWarning)]
    [InlineData("bash -c 'cat <<-END\n\talpha\\\\\\' label", "616C7068615C5CFF0A", "label: " + EofWarning)]
    [InlineData("bash -c 'cat <<END\n\\\n' label", "", "label: " + EofWarning)]
    [InlineData("bash -c 'cat <<\"END\"\n\\' label", "5C0A", "label: " + EofWarning)]
    [InlineData("bash -c 'cat <<END\n\\\\' label", "5C0A", "label: " + EofWarning)]
    public async Task TerminalHereDocumentEscapeUsesTheActiveReader(string source, string outputHex, string error)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        host.AddFile("/script", "cat <<END\n\\");

        var result = await host.RunAsync(source + "\nprintf '[%s]' \"$?\"\n", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex + "5B305D"), host.StandardOutput.Content.ToArray());
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task EofWarningPreservesLiteralDelimiterBytes()
    {
        byte[] source = [.. "cat <<'"u8, 0xff, .. "'\nbody"u8];
        byte[] warning = [.. "line 2: warning: here-document at line 1 delimited by end-of-file (wanted `"u8, 0xff, .. "')\n"u8];
        await using var host = new TestHost();
        var result = await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("body\n", host.StandardOutput.TextContent);
        Assert.Equal(warning, host.StandardError.Content.ToArray());
    }

    [Theory]
    [BothExecutionModes("IFS=:; set -- left right; a=([2]=left [40]=right)",
        "[$*][${!a[*]}][${a[*]}][${a[*]:2}]", "[left right][2 40][left:right][left right]")]
    [BothExecutionModes("IFS=:; set -- a b; p_a=1; p_b=2",
        "[${*^^}][${*/a/z}][${!p_*}]", "[A:B][z:b][p_a:p_b]")]
    [BothExecutionModes("IFS=:; set -- a b; p_a=1; p_b=2",
        "[$@][${*^^}][${*/a/z}][${!p_*}]", "[a b][A B][z b][p_a p_b]")]
    [BothExecutionModes("IFS=:; set -- a b; p_a=1; p_b=2",
        "[${*^^}][${*/a/z}][${!p_*}]\n[$@]", "[A B][z b][p_a p_b]\n[a b]")]
    [BothExecutionModes("IFS=:; set --; p_a=1; p_b=2",
        "[${!p_*}][${missing:-$@}]", "[p_a p_b][]")]
    [BothExecutionModes("IFS=:; set -- 'a:p' 'b:q'; p_a=1; p_b=2",
        "[${x:=$@-${!p_*}}][$x][${!p_*}]", "[a:p b:q-p_a:p_b][a:p b:q-p_a:p_b][p_a p_b]")]
    [BothExecutionModes("IFS=:; set -- a b; v='left:right'",
        "L:L[${missing:-left:right}][$v][$@]", "L:L[left right][left:right][a b]")]
    [BothExecutionModes("IFS=; set -- '' ''",
        "[$@][$*][${*:-missing}][${*:+alternate}]", "[ ][ ][ ][alternate]")]
    [BothExecutionModes("IFS=' '; set -- '' ' a  b ' '' ''",
        "[$@][$*][${*^^}][${*:1}]", "[  a  b   ][ a b ][  A  B  ][  a  b  ]")]
    public async Task AggregateBodyJoinsPreserveExpansionProvenance(bool prepared, string setup, string body, string expected)
    {
        var source = setup + "\ncat <<END\n" + body + "\nEND\n";
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(ShellEvaluationStartup.CreateForNewHost(Parser.Parse(source),
                    Evaluation.EvaluationOptions.Default), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected + "\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuredDelimiterRetainsMalformedUtf8(bool prepared)
    {
        byte[] source = [
            .. "x=VALUE\ncat <<$(printf "u8, 0xff, .. ")\n$x\n$(printf "u8, 0xff, .. ")\nprintf tail"u8
        ];
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var script = prepared ? Parser.Parse(source)
            : new ParsedScript([new ScriptCommand(ShellSource.FromBytes(source))]);

        var result = await new Engine().RunAsync(ShellEvaluationStartup.CreateForNewHost(script, Evaluation.EvaluationOptions.Default),
            host, owner, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("VALUE\ntail", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, "4CFF5C0A52", "4CFF520A")]
    [InlineData(true, "4CFF5C0A52", "4CFF520A")]
    [InlineData(false, "4C5C0D", "4C5C0D0A")]
    [InlineData(true, "4C5C0D", "4C5C0D0A")]
    [InlineData(false, "4C5C0A0D52", "4C0D520A")]
    [InlineData(true, "4C5C0A0D52", "4C0D520A")]
    public async Task ContinuationCollectionPreservesMalformedBytesAndCarriageReturns(
        bool prepared, string bodyHex, string outputHex)
    {
        byte[] source = [.. "cat <<END\n"u8, .. Convert.FromHexString(bodyHex), .. "\nEND\n"u8];
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var script = prepared ? Parser.Parse(source)
            : new ParsedScript([new ScriptCommand(ShellSource.FromBytes(source))]);
        var evaluation = ShellEvaluationStartup.CreateForNewHost(script, Evaluation.EvaluationOptions.Default);
        var result = await new Engine().RunAsync(evaluation, host, owner, cancellation.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), host.StandardOutput.Content.ToArray());
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("one '' two", "\\001", "L${!ref@P}R", "204C206F206E2065202020742077206F2052200A")]
    [BothExecutionModes("one '' two", "\\177", "L${!ref@E}R", "4C6F6E6520202074776F520A")]
    [BothExecutionModes("one '' two", ":", "L${!ref@E}R", "4C6F6E65202074776F520A")]
    [BothExecutionModes("''", "\\177", "L${!ref@E}R", "4C520A")]
    [BothExecutionModes("", "\\001", "L${!ref@P}R", "204C2052200A")]
    [BothExecutionModes("$'a\\377b' $'c\\177d'", "\\001", "L${!ref@E}R", "204C206120FF20622020637F20642052200A")]
    [BothExecutionModes("one '' two", "\\001\\177", "L${missing:-${!ref@P}}R", "204C20206F206E206520202020742077206F2052200A")]
    [BothExecutionModes("one '' two", "\\001\\177", "L${missing:-M${other:-${!ref@P}}N}R",
        "204C20204D2020206F206E206520202020742077206F204E2052200A")]
    [BothExecutionModes("$'a\\001b' $'c\\177d'", "\\001", "L${present:+M${!ref@E}N}R", "204C204D20617F7F20622020637F2064204E2052200A")]
    [BothExecutionModes("", "\\001\\177", "L${missing:-M${!ref@E}N}R", "204C20204D204E2052200A")]
    [BothExecutionModes("one '' two", "\\001\\177", "L${missing:+${!ref@P}}R", "4C520A")]
    [BothExecutionModes("one '' two", "\\177", "L${missing:-M$@N${!ref@E}O}R",
        "4C4D6F6E65202020202074776F4E6F6E6520202074776F4F520A")]
    [BothExecutionModes("one '' two", "\\001", "L$@R", "204C206F206E20657F2020742077206F2052200A")]
    [BothExecutionModes("''", "\\177", "L$@R", "4C20520A")]
    [BothExecutionModes("''", "\\177", "L${@}R", "4C520A")]
    public async Task IndirectPositionalTransformsSelectFieldsAtReachedHereDocumentBoundaries(
        bool prepared, string positionals, string separator, string body, string expectedHex)
    {
        var source = $$"""
            shopt -u promptvars
            set -- {{positionals}}
            ref='@'
            present=on
            IFS=$'{{separator}}'
            cat <<END
            {{body}}
            END
            """;

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, cancellation.Token)
            : await host.RunAsync(source, cancellation.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(expectedHex), host.StandardOutput.Content.ToArray());
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("2", "LM$@N$((24))OR", "LMfirst secondN 4OR\n<2>")]
    [BothExecutionModes("2", "LM${!ref@E}N${?}OR", "LMfirst secondN OR\n<2>")]
    [BothExecutionModes("2", "LM$@N${#text}OR", "LMfirst secondN OR\n<2>")]
    [BothExecutionModes("2", "LM$@N2$value-OR", "LMfirst secondN22-OR\n<2>")]
    [BothExecutionModes("2", "LM$((24))OR", "LM24OR\n<2>")]
    [BothExecutionModes(":", "L${missing:-M${!ref@E}N$((IFS=0))}$((IFS=1))R", "LMfirst secondN R\n<:>")]
    public async Task HereDocumentNumbersSelectFieldsAtTheReachedAggregateBoundary(
        bool prepared, string separator, string body, string expected)
    {
        var source = $$"""
            set -- first second
            ref='@'
            text=ab
            value=2
            IFS=$'{{separator}}'
            ret() { return 2; }
            ret
            cat <<END
            {{body}}
            END
            printf '<%s>' "$IFS"
            """;

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, cancellation.Token)
            : await host.RunAsync(source, cancellation.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes(125)]
    [BothExecutionModes(126)]
    public async Task AggregateQuoteEncodingKeepsUtf8AndMalformedBytesAcrossChunkBoundaries(bool prepared, int prefixWidth)
    {
        var prefix = new string('x', prefixWidth);
        byte[] value = [.. Utf8Text.Encode(prefix).Span, 0xf0, 0x9f, 0x99, 0x82, 0xff, 0xc3, 0x7f];
        byte[] expected = [.. "<"u8, .. value, .. "24:"u8, .. value, .. ">\n<"u8, .. value, (byte)'>'];
        var source = $$"""
            value=$'{{prefix}}\360\237\231\202\377\303\177'
            set -- "$value"
            IFS=$'\177'
            cat <<END
            <$value$((24)):$@>
            END
            printf '<%s>' "${*@E}"
            """;

        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.Content.ToArray());
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes(@"\001", "<$@<", "< a b c< \n")]
    [BothExecutionModes(@"\001", @"\<$@\<", "\\< a b c\\< \n")]
    [BothExecutionModes(@"\001", "$mark${@}$mark", " < a b c < \n")]
    [BothExecutionModes(@"\074", "<$@<", " abc \n")]
    [BothExecutionModes(@"\001:", ":$@:", "   a b c   \n")]
    [BothExecutionModes(@"\001", "A${missing:-<$@<}Z", " A< a b c< Z \n")]
    [BothExecutionModes(@"\001", "L<<R", "L<<R\n")]
    public async Task LiteralHereDocumentPunctuationPreservesItsExpansionOrigin(
        bool prepared, string separator, string body, string expected)
    {
        var source = $$"""
            set -- abc
            mark='<'
            IFS=$'{{separator}}'
            cat <<END
            {{body}}
            END
            """;
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("one '' two", " :", "${missing:-$@:}", "Lone  twoZ\n")]
    [BothExecutionModes("one ''", ":", "${outer:-${missing:-$@:}}", "Lone Z\n")]
    [BothExecutionModes("abc", ":", "${outer:-${missing:-$@::}:}", "Labc Z\n")]
    [BothExecutionModes("abc", ":", "${missing:-$@:R}", "Labc RZ\n")]
    [BothExecutionModes("one ''", ":", "${missing:-$@}", "Lone Z\n")]
    [BothExecutionModes("abc", ":<", "${missing:-$@<}", "LabcZ\n")]
    [BothExecutionModes("abc", ":", "${missing:-$@$mark}", "Labc:Z\n")]
    public async Task SelectedHereDocumentOperandsConsumeTheirOwnTrailingSeparator(
        bool prepared, string positionals, string separator, string body, string expected)
    {
        var source = $$"""
            set -- {{positionals}}
            mark=':'
            IFS=$'{{separator}}'
            cat <<END
            L{{body}}Z
            END
            """;
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("one '' two", @"\001", "$@", " L o n e     t w o R \n|x|one  two")]
    [BothExecutionModes("abc", @"\001", "${!ref@E}", " L a b c R \n|x|abc")]
    [BothExecutionModes("''", @"\001", "${@}", " L R \n|x|")]
    [BothExecutionModes(@"$'a\001b' $'c\177d'", @"\001", "${!ref@E}", " L a   b   c\u007f d R \n|x|a\u0001b c\u007fd")]
    [BothExecutionModes(@"$'a\001b' $'c\177d'", @"\177", "${items[@]}", "La\u0001b c\u007fdR\n|x|a\u0001b c\u007fd")]
    [BothExecutionModes(@"$'a\001'", @"\001", "$*", "LaR\n|x|a")]
    [BothExecutionModes(@"$'a\001b' $'c\177d'", ":", "$*", "Lab cdR\n|x|ab cd")]
    public async Task HereDocumentDefaultAssignmentStoresTheValueBeforeSelectingBodyFields(
        bool prepared, string positionals, string separator, string operand, string expected)
    {
        var source = $$"""
            set -- {{positionals}}
            items=("$@")
            ref=@
            IFS=$'{{separator}}'
            read -r -d '' <<END
            L${saved:={{operand}}}R
            END
            printf '%s|%s|%s' "$REPLY" "${saved+x}" "$saved"
            """;
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes(@"$'\177'", ":", "$*", "4C520A")]
    [BothExecutionModes(@"$'a\001'", ":", "$*", "4C6101520A")]
    [BothExecutionModes(@"$'a\001\001b'", ":", "${*}", "4C610162520A")]
    [BothExecutionModes(@"$'a\001\177b'", ":", "${!ref}", "4C617F62520A")]
    [BothExecutionModes(@"$'a\001\377b'", ":", "$*", "4C61FF62520A")]
    [BothExecutionModes(@"$'\177'", @"\177", "$*|$@", "4C207C7F520A")]
    [BothExecutionModes(@"$'a\001\177b' ''", ":", "${outer:-M${missing:-$*|$@}N}",
        "4C4D617F62207C61017F62204E520A")]
    [BothExecutionModes(@"$'\177'", ":", "${*:1}", "4C7F520A")]
    public async Task HereDocumentPositionalStarRemovesQuotesAfterTheReachedJoin(
        bool prepared, string positionals, string separator, string body, string expected)
    {
        var source = $$"""
            set -- {{positionals}}
            ref='*'
            IFS=$'{{separator}}'
            cat <<END
            L{{body}}R
            END
            """;
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(expected), host.StandardOutput.Content.ToArray());
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("C", @"a\001\303\251b", "204C6120C3A962207C2061202020C3A920622052200A")]
    [BothExecutionModes("C.UTF-8", @"a\001\303\251b", "204C6120C3A962207C2061202020C3A920622052200A")]
    [BothExecutionModes("C", @"a\001\342\202\254b", "204C6120E282AC62207C2061202020E282AC20622052200A")]
    [BothExecutionModes("C", @"a\001\360\237\230\200b", "204C6120F09F988062207C2061202020F09F988020622052200A")]
    [BothExecutionModes("C", @"a\001\303\377b", "204C6120C3FF62207C2061202020C320FF20622052200A")]
    public async Task HereDocumentAtFieldSelectionUsesInvariantCharacterBoundaries(
        bool prepared, string locale, string value, string expected)
    {
        var source = $$"""
            export LC_ALL={{locale}}
            set -- $'{{value}}'
            IFS=$'\001'
            cat <<END
            L$*|$@R
            END
            """;
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(source, host)).ExitCode
            : (await host.RunAsync(source, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(Convert.FromHexString(expected), host.StandardOutput.Content.ToArray());
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes(4094, @"\001", @"\303\251\001\342\202\254\177tail", true,
        "C3A97F7F20E282AC7F207420612069206C7F7F206C206120732074200A")]
    [BothExecutionModes(4095, @"\001", @"\303\001\377\177tail", true,
        "C37F7F20FF7F207420612069206C7F7F206C206120732074200A")]
    [BothExecutionModes(4096, @"\001", @"\303\251\001\342\202\254\177tail", true,
        "C3A97F7F20E282AC7F207420612069206C7F7F206C206120732074200A")]
    [BothExecutionModes(4095, @"\177", @"\303\001\377\177tail", false,
        "C301FF7F7461696C2020202020202020206C6173740A")]
    [BothExecutionModes(4095, ":", @"\303\001\377\177tail", false, "C301FF7F7461696C20206C6173740A")]
    public async Task SelectedHereDocumentFieldsPreserveBytesAcrossSearchWindows(
        bool prepared, int prefixWidth, string separator, string suffix, bool spacedPrefix, string outputTailHex)
    {
        var prefix = new string('x', prefixWidth);
        var source = $$$"""
            set -- $'{{{prefix}}}{{{suffix}}}' '' last
            IFS=$'{{{separator}}}'
            cat <<END
            ${missing:-${missing:-start $@}}
            END
            """;
        var outputPrefix = spacedPrefix ? " s t a r t   " + string.Concat(Enumerable.Repeat("x ", prefixWidth)) : "start " + prefix;
        byte[] expected = [.. Utf8Text.Encode(outputPrefix).Span, .. Convert.FromHexString(outputTailHex)];
        var governor = new MemoryGovernor(4 * 1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.True(result.ExitCode == 0, host.StandardError.TextContent);
        Assert.Equal(expected, host.StandardOutput.Content.ToArray());
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("''", @"\177", "${missing:-$@}", "LR\n")]
    [BothExecutionModes("''", @"\177", "${missing:-\"$@\"}", "LR\n")]
    [BothExecutionModes("''", @"\001\177", "${outer:-${missing:-$@}}", " L R \n")]
    [BothExecutionModes("''", @" \177", "${present:+$@}", "LR\n")]
    [BothExecutionModes("''", @"\177", "$@", "L R\n")]
    [BothExecutionModes("'' ''", @"\177", "${missing:-$@}", "L     R\n")]
    [BothExecutionModes(@"$'\177'", @"\177", "${missing:-$@}", "L\u007fR\n")]
    public async Task SelectedHereDocumentOperandsOmitOneEmptyAtField(
        bool prepared, string positionals, string separator, string body, string expected)
    {
        var source = $$"""
            set -- {{positionals}}
            present=yes
            IFS=$'{{separator}}'
            cat <<END
            L{{body}}R
            END
            """;
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, 8, 56)]
    [InlineData(true, 8, 56)]
    [InlineData(false, 24, 160)]
    [InlineData(true, 24, 160)]
    public async Task NestedHereDocumentOperandsJoinWithinTheBodyAllowance(bool prepared, int depth, int allowanceKiB)
    {
        var operand = string.Concat(Enumerable.Repeat("${missing:-word ", depth)) + "$@" + new string('}', depth);
        var source = $$"""
            set -- left right
            IFS=$'\001'
            cat <<END
            {{operand}}
            END
            """;
        var expected = string.Concat(Enumerable.Repeat(" w o r d  ", depth)) + " l e f t\u007f r i g h t \n";
        var governor = new MemoryGovernor(allowanceKiB * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, 16, "left right", "left right", 18)]
    [InlineData(true, 16, "left right", "left right", 16)]
    [BothExecutionModes(3, "left '' right", "left                 right", 64)]
    public async Task NestedHereDocumentDelOperandsPreserveSelectedFields(bool prepared, int depth,
        string arguments, string expectedFields, int allowanceKiB)
    {
        var operand = string.Concat(Enumerable.Repeat("${missing:-word ", depth)) + "$@" + new string('}', depth);
        var source = $$"""
            set -- {{arguments}}; IFS=$'\177'
            cat <<EOF
            {{operand}}
            EOF
            """;
        var expected = string.Concat(Enumerable.Repeat("word ", depth)) + expectedFields + '\n';
        var governor = new MemoryGovernor(allowanceKiB * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedHereDocumentOperandsRetainMatchingEncodedFields(bool prepared)
    {
        const int depth = 24;
        var value = new string('x', 160);
        var operand = string.Concat(Enumerable.Repeat("${missing:-", depth)) + "$@" + new string('}', depth);
        var source = $$"""
            set -- {{value}} right
            IFS=$'\177'
            cat <<END
            L{{operand}}R
            END
            """;
        var governor = new MemoryGovernor(32 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("L" + value + " rightR\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes(@"\001", "7F7F207420612069206C200A")]
    [BothExecutionModes(@"\177", "7F20202020207461696C0A")]
    public async Task NestedHereDocumentOperandsKeepQuotePairsAcrossParts(bool prepared, string separator, string outputHex)
    {
        const string operand = "${outer:-$*${inner:-${a[@]}}}";
        var source = $$"""
            set -- $'\001'; a=('' tail); IFS=$'{{separator}}'
            cat <<EOF
            {{operand}}
            EOF
            """;
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), host.StandardOutput.Content.ToArray());
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("", "7F207F20722069206720682074200A")]
    [BothExecutionModes("${cells[IFS=2]}", "7F0172696768740A")]
    public async Task NestedHereDocumentOperandsReselectLeadingEmptyFields(bool prepared, string suffix, string outputHex)
    {
        const string operand = "${outer:-$escape${selected:-${selected:-$@}}}";
        var source = $$"""
            set -- '' right; escape=$'\001'; cells=([0]=zero); IFS=$'\001'
            cat <<EOT
            {{operand}}{{suffix}}
            EOT
            """;
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), host.StandardOutput.Content.ToArray());
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes]
    public async Task NestedHereDocumentKeepsTheSegmentThatSuppliesItsOutput(bool prepared)
    {
        const string source = """
            set -- $'\177'; a=(left right); IFS=$'\001'
            cat <<END
            ${outer:-$*${inner:-${a[@]}}}
            END
            """;
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(" l e f t\u007f r i g h t \n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, "left right", @"\001", "$@", " L l e f t\u007f r i g h t l e f t\u007f r i g h t R \n|\u0001")]
    [InlineData(true, "left right", @"\001", "$@", " L l e f t\u007f r i g h t l e f t\u007f r i g h t R \n|\u0001")]
    [InlineData(false, @"$'\177'", @"\177", "$*", "L\u007fR\n|\u007f")]
    [InlineData(true, @"$'\177'", @"\177", "$*", "L\u007fR\n|\u007f")]
    [InlineData(false, "left right", @"\001", "${cells[IFS=2]}", "Lleft\u007frightR\n|2")]
    [InlineData(true, "left right", @"\001", "${cells[IFS=2]}", "Lleft\u007frightR\n|2")]
    public async Task NestedHereDocumentOperandsRecheckChangedInputs(
        bool prepared, string values, string separator, string suffix, string expected)
    {
        var operand = "${outer:-${mid:-${inner:-$@}}" + suffix + "}";
        var source = $$"""
            set -- {{values}}
            cells=([0]=zero)
            IFS=$'{{separator}}'
            read -r -d '' <<END
            L{{operand}}R
            END
            printf '%s|%s' "$REPLY" "$IFS"
            """;
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, "unset guard", "\"${missing:-M${missing:-${val\\\nue}}N}\"", "LMVNR\n|0")]
    [InlineData(true, "unset guard", "\"${missing:-M${missing:-${val\\\nue}}N}\"", "LMVNR\n|0")]
    [InlineData(false, "unset guard", "${missing:-M${missing:-${cells[n+=1]}}N}", "LMoneNR\n|1")]
    [InlineData(true, "unset guard", "${missing:-M${missing:-${cells[n+=1]}}N}", "LMoneNR\n|1")]
    [InlineData(false, "guard=kept", "${missing:-M${missing:-${cells[n+=1]}}N}", "LkeptR\n|0")]
    [InlineData(true, "guard=kept", "${missing:-M${missing:-${cells[n+=1]}}N}", "LkeptR\n|0")]
    [InlineData(false, "unset guard", "${missing:-M${missing:-$(printf sub)}N}${missing:-S}${missing:-$(printf sub)}", "LMsubNSsubR\n|0")]
    [InlineData(true, "unset guard", "${missing:-M${missing:-$(printf sub)}N}${missing:-S}${missing:-$(printf sub)}", "LMsubNSsubR\n|0")]
    public async Task NestedHereDocumentBraceReadsPreserveProjectionAndReachedEffects(
        bool prepared, string setup, string operand, string expected)
    {
        var source = $$"""
            {{setup}}
            value=V
            n=0
            cells=([1]=one [2]=two)
            IFS=:
            read -r -d '' <<END
            L${guard:-{{operand}}}R
            END
            printf '%s|%s' "$REPLY" "$n"
            """;
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void HereDocumentSourceChecksUseTheCurrentViewAfterProjection()
    {
        var budget = new MemoryGovernor(1024);
        var plain = ShellSource.FromText("plain text");
        using var plainReads = new HereDocumentParameterReads(plain, budget);
        Assert.False(plainReads.ContainsDoubleQuote(plain));
        Assert.False(plainReads.HasPossibleArithmeticComment(plain));

        var decorated = ShellSource.FromText("plain text \"quote\" # comment");
        Assert.True(plainReads.ContainsDoubleQuote(decorated));
        Assert.True(plainReads.HasPossibleArithmeticComment(decorated));

        using var decoratedReads = new HereDocumentParameterReads(decorated, budget);
        Assert.True(decoratedReads.ContainsDoubleQuote(decorated));
        Assert.True(decoratedReads.HasPossibleArithmeticComment(decorated));
        Assert.False(decoratedReads.ContainsDoubleQuote(decorated.Slice(0, plain.Length)));
        Assert.False(decoratedReads.HasPossibleArithmeticComment(decorated.Slice(0, plain.Length)));
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void HereDocumentReadsRetireSiblingEntriesAndReuseCapacity()
    {
        const int siblings = 48;
        var budget = new MemoryGovernor(4096);
        var source = ShellSource.FromText(new string('x', 4 * siblings));
        using var reads = new HereDocumentParameterReads(source, budget);
        var reserved = 0L;
        for (var sibling = 0; sibling < siblings; sibling++)
        {
            var view = source.Slice(4 * sibling, sibling % 2 == 0 ? 4 : 2);
            reads.Remember(view, 0, view.Length, depth: 2);
            reads.Remember(view, 1, view.Length - 1, depth: 1);
            Assert.True(reads.TryGet(view, 0, out var outer));
            Assert.True(reads.TryGet(view, 1, out var inner));
            Assert.Equal(view.Length, outer.Length);
            Assert.Equal(view.Length - 1, inner.Length);
            if (sibling == 0)
                reserved = budget.ReservedBytes;
            Assert.True(reserved > 0);
            Assert.Equal(reserved, budget.ReservedBytes);

            reads.RetireExtents();
            Assert.False(reads.TryGet(view, 0, out _));
            Assert.False(reads.TryGet(view, 1, out _));
        }
        reads.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    public static IEnumerable<object[]> MalformedSubstitutions()
    {
        const string MissingEscapedBacktick = "line 3: bad substitution: no closing \"`\" in `\n\n";
        (string Body, string Diagnostic)[] cases =
        [
            ("${v", "line 3: ${v\n: bad substitution\n"),
            ("$(printf sub", "command substitution: line 5: unexpected EOF while looking for matching `)'\n"),
            ("`printf sub", "line 3: bad substitution: no closing \"`\" in `printf sub\n\n"),
            ("\\`printf sub`", MissingEscapedBacktick),
            ("\\\\\\`printf sub`", MissingEscapedBacktick),
            ("$((1+2)", "line 3: bad substitution: no closing `)' in $((1+2)\n\n"),
            ("$(if)", "command substitution: line 4: syntax error near unexpected token `)'\ncommand substitution: line 4: `if)'\n"),
        ];
        foreach (var (body, diagnostic) in cases)
            foreach (var prepared in new[] { false, true })
                yield return [body, prepared, diagnostic];
    }

    [Theory]
    [MemberData(nameof(MalformedSubstitutions))]
    public async Task ReachedMalformedSubstitutionsFailSetupBeforeTheTargetRuns(string body, bool prepared, string diagnostic)
    {
        var source = "target(){ printf forbidden; }\nprintf before\ntarget <<END\n" + body
            + "\nEND\nprintf ':after:%s' \"$?\"";
        var memory = new MemoryGovernor(1024 * 1024);
        await using var host = new TestHost { MemoryBudget = memory };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        RunResult result;
        using (var owner = memory.CreateScope())
            result = prepared
                ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, deadline.Token)
                : await host.RunAsync(source, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("before:after:1", host.StandardOutput.TextContent);
        Assert.Equal(diagnostic, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Theory]
    [InlineData("${v", false)]
    [InlineData("$(if)", false)]
    [InlineData("`printf sub", false)]
    [InlineData("$((1+2)", false)]
    [InlineData("${v", true)]
    [InlineData("$(if)", true)]
    [InlineData("`printf sub", true)]
    [InlineData("$((1+2)", true)]
    public async Task QuotedAndSkippedBodiesDoNotValidateSubstitutions(string body, bool quoted)
    {
        var source = quoted ? "cat <<'END'\n" + body + "\nEND\n"
            : "if false; then cat <<END\n" + body + "\nEND\nfi\nprintf after";
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await host.RunAsync(source, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(quoted ? body + "\n" : "after", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("2>&-")]
    [InlineData("2>err")]
    public async Task SubstitutionFailureUsesTheReachedDiagnosticDescriptor(string redirect)
    {
        var source = "target(){ printf forbidden; }\nprintf before\ntarget " + redirect + " <<END\n${v\nEND\nprintf ':after:%s' \"$?\"";
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await host.RunAsync(source, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("before:after:1", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        if (redirect == "2>err")
            Assert.NotEmpty(host.ReadFileBytes("/err"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ExpandedValuesRemainLiteralHereDocumentData()
    {
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await host.RunAsync("value='${v'; cat <<END\n$value\nEND\n", deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("${v\n", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("shopt -u extquote\n", "before $(printf '%s' \"${missing:-$'A\\nB'}\") after",
        "before $'A\\nB' after\n")]
    [BothExecutionModes("shopt -s extquote\n", "before $(shopt -u extquote\nprintf '%s' \"${missing:-$'A\\nB'}\") after",
        "before $'A\\nB' after\n")]
    [BothExecutionModes("shopt -u extquote\n", "before ${missing:-$(shopt -s extquote\nprintf '%s' \"${missing:-$'A\\nB'}\")} after",
        "before A\nB after\n")]
    [BothExecutionModes("shopt -s extquote\n", "$(shopt -u extquote; printf '%s' \"${missing:-$'A\\nB'}\")",
        "A\nB\n")]
    [BothExecutionModes("shopt -u extquote\n", "$(<\"${missing:-$'file'}\")", "authored\n")]
    public async Task ModernHereDocumentCaptureUsesTheReachedQuoteMode(bool prepared, string prefix, string body, string expected)
    {
        var source = prefix + "cat <<END\n" + body + "\nEND\n";
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        host.AddFile("/file", "plain\n");
        host.AddFile("/$'file'", "authored\n");
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("$[ ", " ]", "-s", "4\n")]
    [BothExecutionModes("$[ ", " ]", "-u", "5\n")]
    [BothExecutionModes("$(( ", " ))", "-s", "4\n")]
    [BothExecutionModes("$(( ", " ))", "-u", "5\n")]
    public async Task HereDocumentArithmeticCaptureUsesTheReachedQuoteMode(
        bool prepared, string opening, string closing, string option, string expected)
    {
        const string Operand = "$(if test \"${missing:-$'x'}\" = x; then printf 3; else printf 4; fi) + 1";
        var source = "shopt " + option + " extquote\ncat <<END\n" + opening + Operand + closing + "\nEND\n";
        await using var host = new TestHost();
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("${missing:-$\"ta\"g}", "word|", null)]
    [BothExecutionModes("${missing:-\"$tag\"z}", "joined|", null)]
    [BothExecutionModes("${missing:-$\"{\"tag\"}\"}", "word|", null)]
    [BothExecutionModes("${missing:-$\"1\"2:$\"?\"}", "first2:1|", null)]
    [BothExecutionModes("${missing:-$\"(printf generated; printf ran >effect)\"}", "generated|", "ran")]
    [BothExecutionModes("${tag:+$\"(printf selected; printf ran >effect)\"}", "selected|", "ran")]
    [BothExecutionModes("${tag:-$\"(printf skipped; printf ran >effect)\"}", "word|", null)]
    [BothExecutionModes("${missing:-$\"((1+2))\":$\"[1+2]\"}", "3:3|", null)]
    [BothExecutionModes("${missing:-\"$(printf '<%s>' \"a b\")\"}", "<a b>|", null)]
    [BothExecutionModes("${missing:-\"a\\qb\":\\$\"ta\"g}", "aqb:$tag|", null)]
    [BothExecutionModes("${missing:=$\"ta\"g}", "word|word", null)]
    public async Task SelectedHereDocumentOperandRemovesQuotesBeforeRecognizingExpansions(
        bool prepared, string operand, string expected, string? effect)
    {
        var source = "tag=word; tagz=joined; set -- first second\nfalse\n"
            + "read -r line <<END\n" + operand + "\nEND\nprintf '%s|%s' \"$line\" \"$missing\"\n";
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(effect, host.FileExists("/effect") ? host.ReadFile("/effect") : null);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlierOperandEffectsSurviveFailedHereDocumentSetup(bool prepared)
    {
        const string Source = "value=old; i=0; printf before; read -r value <<END\n$((i++)) ${v\nEND\n"
            + "printf ':after:%s:%s:%s' \"$?\" \"$value\" \"$i\"";
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = prepared
            ? await new Engine().RunAsync(new Evaluation.Evaluation(Parser.Parse(Source)), host, deadline.Token)
            : await host.RunAsync(Source, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("before:after:1:old:1", host.StandardOutput.TextContent);
        Assert.NotEmpty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("v=set")]
    [InlineData("unset v")]
    public async Task NestedMalformedCommandSyntaxRejectsTheHereDocumentStructure(string initial)
    {
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await host.RunAsync(initial + "; cat <<END\n${v:-$(if)}\nEND\nprintf ':after:%s' \"$?\"", deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(":after:1", host.StandardOutput.TextContent);
        Assert.NotEmpty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(1, false, false, "5C220A")]
    [InlineData(2, false, false, "5C220A")]
    [InlineData(3, false, false, "5C5C220A")]
    [InlineData(4, false, false, "5C5C220A")]
    [InlineData(1, true, false, "5C220A")]
    [InlineData(2, true, false, "5C5C220A")]
    [InlineData(1, false, true, "5C220A")]
    [InlineData(2, true, true, "5C5C220A")]
    public async Task HereDocumentQuoteEscapesKeepTheirOwnContext(
        int backslashes, bool quoted, bool stripTabs, string outputHex)
    {
        var indent = stripTabs ? "\t" : "";
        var delimiter = quoted ? "'END'" : "END";
        var source = "cat " + (stripTabs ? "<<-" : "<<") + delimiter + "\n"
            + indent + new string('\\', backslashes) + "\"\n" + indent + "END\n";
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await host.RunAsync(source, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), host.StandardOutput.Content.ToArray());
        Assert.Empty(host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
    }

    // Bash 5.2.21/C.UTF-8: shared headers retain byte values and lexical expansion order.
    [Theory]
    [InlineData("x=$'\\377'; cat <<ONE; printf after\n$x\nONE\n", "FF0A6166746572", "")]
    [InlineData("x=$'\\377'; cat <<'ONE'; printf after\n$x\nONE\n", "24780A6166746572", "")]
    [InlineData("x=$'\\377'; cat <<ONE | cat\n$x\nONE\n", "FF0A", "")]
    [InlineData("x=$'\\377'; cat <<ONE | cat <<TWO\nignored\nONE\n$x\nTWO\n", "FF0A", "")]
    [InlineData("printf '\\u03bb'; cat <<ONE; printf '\\U0001f642'\nvalue\nONE\n", "CEBB76616C75650AF09F9982", "")]
    [InlineData("x=$'\\377'; false && cat <<ONE; printf done\n$x\nONE\n", "646F6E65", "")]
    [InlineData("cat <<ONE <<TWO; printf after\n$(printf first >&2; printf one)\nONE\n$(printf second >&2; printf two)\nTWO\n", "74776F0A6166746572", "66697273747365636F6E64")]
    [InlineData("cat <<''; printf after\nbody\n\n", "626F64790A6166746572", "")]
    [InlineData("cat <<''\n\nprintf after\n", "6166746572", "")]
    [InlineData("cat <<-'' | cat\n\tbody\r\n\t\nprintf after\n", "626F64790D0A6166746572", "")]
    public async Task Evaluation_SharedBodiesPreserveValuesAndEffects(string script, string outputHex, string errorHex)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), result.Host.StandardOutput.Content.ToArray());
        Assert.Equal(Convert.FromHexString(errorHex), result.Host.StandardError.Content.ToArray());
    }

    [Theory]
    [InlineData("cat <<'ONE'; printf after\n", "\nONE\n", "FF0A6166746572")]
    [InlineData("cat <<ONE | cat <<'TWO'\nfirst\nONE\n", "\r\nTWO\nprintf after\n", "FF0D0A6166746572")]
    [InlineData("f(){ cat <<'END'; }; f\n", "\nEND\n", "FF0A")]
    [InlineData("x=$(cat <<ONE | cat\n", "\nONE\n); printf '%s' \"$x\"\n", "FF")]
    [InlineData("cat <<$'\\377'; printf after\nbody\n", "\n", "626F64790A6166746572")]
    [InlineData("cat <<-'END' | cat\n\t", "\r\n\tEND\n", "FF0D0A")]
    [InlineData("false && cat <<'END'; printf done\n", "\nEND\n", "646F6E65")]
    [InlineData("x=value; cat <<ONE | cat\n", "$x\nONE\n", "FF76616C75650A")]
    public async Task Evaluation_SharedBodiesRetainRawSourceBytes(string prefix, string suffix, string outputHex)
    {
        var source = ByteMemoryBuilder.CreateUnaccounted(0);
        source.Append(Utf8Text.Encode(prefix)).Append(0xff).Append(Utf8Text.Encode(suffix));
        var host = EndToEndHarness.WithMemoryBudget(EndToEndHarness.BuildTree([]), new Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.DefaultBytes));
        var result = await EndToEndHarness.RunSourceAsync(source.ToMemory(), host, TimeSpan.FromSeconds(5));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), result.Host.StandardOutput.Content.ToArray());
        Assert.Empty(result.Host.StandardError.Content.ToArray());
    }

    [Fact]
    public void Parse_CompletedPipelineRetainsRawDelimiterAndBodySeparately()
    {
        var source = ByteMemoryBuilder.CreateUnaccounted(0);
        source.Append("cat <<'"u8).Append(0xff).Append("' | cat\nbody\r\n"u8).Append(0xff).Append((byte)'\n');

        var pipeline = Assert.IsType<PipelineCommand>(Assert.Single(Parser.Parse(source.ToMemory()).Commands));
        var command = Assert.IsType<SimpleCommand>(pipeline.Left);
        var redirection = Assert.Single(command.Redirections);
        Assert.NotNull(redirection.HereDocumentDelimiter);
        var delimiter = Assert.Single(redirection.HereDocumentDelimiter.Parts);
        Assert.Equal(new byte[] { 0xff }, delimiter.GetUnexpandedValue().Bytes.ToArray());
        Assert.Equal(WordPartKind.SingleQuoted, delimiter.Kind);
        var body = Assert.Single(redirection.Target.Parts);
        Assert.Equal("body\r\n"u8.ToArray(), body.GetUnexpandedValue().Bytes.ToArray());
        Assert.Equal(WordPartKind.SingleQuoted, body.Kind);
    }

    // Display is a source contract, not executable Bash output; byte-valued argv cannot flatten to text.
    [Theory]
    [InlineData("cat <<END; printf '🙂'\nbodyλ\nEND", 0)]
    [InlineData("cat <<'λ' | cat\n🙂\nλ", 2)]
    [InlineData("cat <<END; printf $'\\377'\nλ\nEND", 0)]
    [InlineData("printf $'\\377' <<END\nλ\nEND", 0)]
    public void Display_SharedRegionsRetainUnicodeSourceBoundaries(string region, int stageCount)
    {
        var chain = ShellCommandParser.TryParseChain("printf 'pré'; " + region + "\nprintf after");

        Assert.NotNull(chain);
        Assert.Equal(new[] { "printf 'pré'", region, "printf after" }, chain.Select(segment => segment.Text));
        var stages = chain[1].Stages;
        if (stageCount == 0)
            Assert.Null(stages);
        else
        {
            Assert.NotNull(stages);
            Assert.Equal(stageCount, stages.Count);
        }
        Assert.NotEmpty(Parser.Parse(chain[1].Text).Commands);
    }
}
