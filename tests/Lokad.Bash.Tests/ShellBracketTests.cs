using System.Text.Json;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed partial class ShellBracketTests
{
    [Theory]
    [MemberData(nameof(ManagedReplayCases))]
    public Task SharedBracketRolesPreserveRecordedBytesAndCompleteEffects(string name, bool prepared) =>
        AssertBracketReplayAsync(ReplayCases[name], prepared);

    private static async Task AssertBracketReplayAsync(BracketReplayCase replay, bool prepared)
    {
        var governor = new MemoryGovernor(2 * 1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new ExportTestHost { MemoryBudget = owner };
        using var files = JsonDocument.Parse(replay.InputFilesJson);
        foreach (var file in files.RootElement.EnumerateObject())
            host.AddFile("/" + file.Name, file.Value.GetString() ?? throw new InvalidDataException());
        using var directories = JsonDocument.Parse(replay.InputDirectoriesJson);
        foreach (var directory in directories.RootElement.EnumerateArray())
            host.AddDirectory("/" + (directory.GetString() ?? throw new InvalidDataException()));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await ManagedReplay.RunAsync(replay.Script, prepared, host, owner, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(replay.StdoutHex, Convert.ToHexString(host.StandardOutput.Content.Span));
        ByteCaptureAssert.Empty(host.StandardError.Content);
        using var expected = JsonDocument.Parse(replay.FinalEntriesJson);
        var entries = host.CaptureEntries();
        Assert.Equal(expected.RootElement.EnumerateObject().Count(), entries.Count);
        foreach (var entry in expected.RootElement.EnumerateObject())
        {
            Assert.True(entries.TryGetValue(entry.Name, out var actual), entry.Name);
            Assert.Equal(entry.Value.GetString(), actual.Kind + ":" + actual.ContentHex);
        }
        ManagedReplay.AssertSettled(host, governor, owner, prepared);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetriedBracketsSelectTheSameOperandsAndPathnames(bool prepared)
    {
        const string source = """
            pattern='[[:digit:]abcdefghijklmnop]'
            value='!!!!!!!!!!!!5'
            tail='5!!!!!!!!!!!!'
            [[ $value == *$pattern ]] && printf match > effect
            case "$value" in *$pattern) printf '%s' case;; esac
            printf '<%s><%s><%s>\n' "${value#*$pattern}" "${tail%$pattern*}" "${value/$pattern/X}"
            printf '<%s>\n' *[[:digit:]abcdefghijklmnop].txt
            """;
        await AssertBracketReplayAsync(new BracketReplayCase(
            nameof(RetriedBracketsSelectTheSameOperandsAndPathnames), source,
            StdoutHex: Convert.ToHexString("case<><><!!!!!!!!!!!!X>\n<!!!!!!!!!!!!5.txt>\n"u8),
            InputFilesJson: """{"!!!!!!!!!!!!5.txt":"selected","!!!!!!!!!!!!Q.txt":"ignored"}""",
            InputDirectoriesJson: "[]",
            FinalEntriesJson: """{"!!!!!!!!!!!!5.txt":"File:73656C6563746564","!!!!!!!!!!!!Q.txt":"File:69676E6F726564","effect":"File:6D61746368"}"""),
            prepared);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScalarMembershipRetainsTheExplicitFixedClassProfile(bool prepared)
    {
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var source = "value=$'\\303\\251'; [[ $value == [[:alpha:]] ]]; printf '<%s>' \"$?\"; "
            + "[[ $value == [![:alpha:]] ]]; printf '<%s>' \"$?\"; "
            + "[[ $value == [![:ascii:]] ]]; printf '<%s>' \"$?\"; "
            + "[[ $value == [[.$value.]] ]]; printf '<%s>' \"$?\"; "
            + "value=$'\\377'; [[ $value == [![:ascii:]] ]]; printf '<%s>' \"$?\"";
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await BashScript.RunAsync(host, source, EvaluationOptions.Default, CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        // Scalar width follows UTF-8; class membership remains ASCII/C rather than locale-dependent.
        Assert.Equal("<1><0><0><0><0>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Empty(host.CaptureEntries());
        Assert.Equal(0, host.OpenFileCount);
        if (!prepared) Assert.Equal(0, governor.ReservedBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }
}
