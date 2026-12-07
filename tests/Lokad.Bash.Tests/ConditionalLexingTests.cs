using System.Text.Json;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed partial class ConditionalLexingTests
{
    [Theory]
    [BothExecutionModes("$'body\\nsuffix' == $'body\\nsuffix'", "'body\nsuffix' == 'body\nsuffix'")]
    [BothExecutionModes("-z $'\\0tail'", "-z ''")]
    [BothExecutionModes("$'\\x27' == $'\\x27'", "\\' == \\'")]
    [BothExecutionModes("'a.b' =~ ^$'a.b'$", "'a.b' =~ ^'a.b'$")]
    [BothExecutionModes("$\\\n'hello\\nworld' == $'hello\\nworld'", "'hello\nworld' == 'hello\nworld'")]
    [BothExecutionModes("\"$'marked\\ntext'\" == \"$'marked\\ntext'\"", "\"$'marked\\ntext'\" == \"$'marked\\ntext'\"")]
    [BothExecutionModes("\"$(printf %s $'a\\nb')\" == $'a\\nb'", "\"$(printf %s 'a\nb')\" == 'a\nb'")]
    [BothExecutionModes("! ! (yes&&yes) || no", "( -n yes && -n yes ) || -n no")]
    [BothExecutionModes("yes && # comment\n yes", "-n yes && -n yes")]
    [BothExecutionModes("$\\\n\"yes\" == yes", "\"yes\" == yes")]
    [BothExecutionModes("! ! ! \"\"", "! -n \"\"")]
    [BothExecutionModes("\"$([[ x ]]; printf a)$([[ $\"y\" == y ]] && printf b)\" == ab",
        "\"$([[ -n x ]]; printf a)$([[ \"y\" == y ]] && printf b)\" == ab")]
    [BothExecutionModes("${missing:-$'a\\nb'} == $'a\\nb'", "${missing:-'a\nb'} == 'a\nb'")]
    [BothExecutionModes("\"${missing:-$'a\\nb'}\" == $'a\\nb'", "\"${missing:-a\nb}\" == 'a\nb'")]
    [BothExecutionModes("\"${missing:-$'$(printf value)'}\" == value", "\"${missing:-$(printf value)}\" == value")]
    [BothExecutionModes("\"${missing:-$([[ value ]]; printf value)}\"", "-n \"${missing:-$([[ -n value ]]; printf value)}\"")]
    public async Task ConditionalDisplayRendersDecodedOperandsAndKeepsTheirMeaning(bool prepared, string condition, string spelling)
    {
        var script = "f(){ [[ " + condition + " ]] && printf hit; }; declare -f f; d=$(declare -f f); unset -f f; eval \"$d\"; f";
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None)
            : await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("f () \n{ \n    [[ " + spelling + " ]] && printf hit\n}\nhit", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("\"${v:-$'a\\0hidden'}\"\"$(printf dropped)\"$'tail' == a || x == x", "", "\"${v:-a == a || x == x", "")]
    [BothExecutionModes("\"${v:-$'a\\0hidden'}\" == \"${v:-$'a}\\0hidden'}\"", "", "\"${v:-a == \"${v:-a}", "")]
    [BothExecutionModes("x == x || \"${v:-$'a\\0hidden'}\" == a", "; f; printf '[%s]' \"$?\"", "x == x || \"${v:-a == a", "[0]")]
    [BothExecutionModes("\"$(((1)); printf %s \"${v:-$'a\\0hidden'}\")\"tail$(printf drop) == \"x\"", "",
        "\"$(((1)); printf %s \"${v:-a == \"x\"", "")]
    [BothExecutionModes("\"$(((1)); printf %s \"${v:-$'a\\0hidden'}\")\" == \"$(((1)); printf %s \"${v:-$'a}\\0hidden'}\")\"", "",
        "\"$(((1)); printf %s \"${v:-a == \"$(((1)); printf %s \"${v:-a}", "")]
    public async Task ConditionalDisplayEndsTheOperandAtDecodedNul(bool prepared, string condition, string invocation, string spelling, string output)
    {
        var script = "unset v\nf(){ [[ " + condition + " ]]; }; declare -f f" + invocation;
        await using var host = new TestHost();
        var exitCode = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, exitCode);
        Assert.Equal("f () \n{ \n    [[ " + spelling + " ]]\n}\n" + output, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ExportedConditionalKeepsItsCanonicalSpellingAndProtectedData()
    {
        const string script = "f(){ [[ \"$([[ yes ]]; printf yes)\" == $\"yes\" && (! \"\") ]]; }; "
            + "export -f f; bash -c 'declare -f f; f; printf \"[%s]\" \"$?\"'";
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("f () \n{ \n    [[ \"$([[ -n yes ]]; printf yes)\" == \"yes\" && ( ! -n \"\" ) ]]\n}\n[0]",
            result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.Host.OpenFileCount);
    }

    [Fact]
    public async Task ConditionalDisplayKeepsMalformedUtf8AndCarriageReturnAsBytes()
    {
        const string script = "f(){ [[ -n $'\\377\\r' ]]; }; type f";
        await using var host = new TestHost();
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        byte[] expected = [.. "f is a function\nf () \n{ \n    [[ -n '"u8, 0xff, 0x0d, .. "' ]]\n}\n"u8];
        Assert.Equal(expected, host.StandardOutput.Content.ToArray());
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [MemberData(nameof(ManagedReplayCases))]
    public async Task ConditionalLexicalRolesPreserveRecordedBytesAndCompleteEffects(string name, bool prepared)
    {
        var replay = ReplayCases[name];
        var governor = new MemoryGovernor(2 * 1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new ExportTestHost { MemoryBudget = owner };
        using var files = JsonDocument.Parse(replay.InputFilesJson);
        foreach (var file in files.RootElement.EnumerateObject())
            host.AddFile("/" + file.Name, file.Value.GetString() ?? throw new InvalidDataException());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (prepared && replay.InvalidSyntax)
        {
            // Complete preparation rejects invalid root syntax before any evaluation.
            Assert.Throws<SyntaxException>(() => Parser.Parse(replay.Script));
            ByteCaptureAssert.Empty(host.StandardOutput.Content);
            ByteCaptureAssert.Empty(host.StandardError.Content);
        }
        else
        {
            var result = await ManagedReplay.RunAsync(replay.Script, prepared, host, owner, deadline.Token);
            Assert.Equal(replay.ExitCode, result.ExitCode);
            Assert.Equal(replay.StdoutHex, Convert.ToHexString(host.StandardOutput.Content.Span));
            Assert.Equal(replay.HasStderr, !host.StandardError.Content.IsEmpty);
        }
        using var expected = JsonDocument.Parse(replay.FinalEntriesJson);
        var entries = host.CaptureEntries();
        Assert.Equal(expected.RootElement.EnumerateObject().Count(), entries.Count);
        foreach (var entry in expected.RootElement.EnumerateObject())
        {
            Assert.True(entries.TryGetValue(entry.Name, out var actual), entry.Name);
            Assert.Equal(FilePathKind.File, actual.Kind);
            Assert.Equal(entry.Value.GetString(), "File:" + actual.ContentHex);
        }
        ManagedReplay.AssertSettled(host, governor, owner, prepared);
    }

    [Theory]
    [InlineData("[[ '#' == # ]] && : >effect")]
    [InlineData("[[ x == # ]] fake close\n ]] && : >effect")]
    [InlineData("[[ x == x # inert \\\n&& ]] && : >effect")]
    [InlineData("[[ x || -n > ]] && : >effect")]
    [InlineData("[[ x =~ (a ]] && : >effect")]
    public async Task MissingOperandsCannotExecuteEarlierLookingClosingDelimiters(string invalid)
    {
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var source = ": >before\n" + invalid + "\n: >after";
        Assert.False(Parser.TryParse(source, out _, out _));
        var result = await host.RunAsync(source, CancellationToken.None);
        Assert.Equal(2, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.NotEmpty(host.StandardError.Content.ToArray());
        var entry = Assert.Single(host.CaptureEntries());
        Assert.Equal("before", entry.Key);
        Assert.Equal((FilePathKind.File, ""), entry.Value);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedConditionalSyntaxFitsOneSharedAllowanceWithoutExecutingTheSkippedTree(bool prepared)
    {
        var expression = "printf x >forbidden";
        for (var index = 0; index < 8; index++) expression = "[[ $(" + expression + ") ]]";
        var source = "false && " + expression + "; printf tail";
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        using var retained = owner.Reserve(16 * 1024);
        await using var host = new TestHost { MemoryBudget = owner };
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await BashScript.RunAsync(host, source, EvaluationOptions.Default, CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("tail", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Empty(host.CaptureEntries());
        Assert.Equal(0, host.OpenFileCount);
        if (!prepared) Assert.Equal(16 * 1024, governor.ReservedBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedConditionalSyntaxPreservesEarlierCommandUnitsAndRefundsNormalizationScratch(bool comments)
    {
        var expression = string.Join(comments ? " # inert ]] $( '\n&& " : " && ", Enumerable.Repeat("x == x", 800));
        var governor = new MemoryGovernor(48 * 1024);
        using var owner = governor.CreateScope();
        using var retained = owner.Reserve(8 * 1024);
        await using var host = new TestHost { MemoryBudget = owner };
        var result = await host.RunAsync(": >before\n[[ " + expression + " ]] && : >forbidden\n: >after", CancellationToken.None);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("memory", host.StandardError.TextContent, StringComparison.OrdinalIgnoreCase);
        var entry = Assert.Single(host.CaptureEntries());
        Assert.Equal("before", entry.Key);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(8 * 1024, governor.ReservedBytes);
        retained.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }
}
