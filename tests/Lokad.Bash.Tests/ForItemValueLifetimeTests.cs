using System.Text;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class ForItemValueLifetimeTests
{
    private const int Many = 48;
    private const int Few = 4;
    private const int PartWidth = 72;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JoinedItemsRetireTheirCopyBeforeAReachedDiagnostic(bool readOnly)
    {
        var borrowed = await ObserveAsync(Repeat("\"$2\""), [], 0, readOnly);
        var joined = await ObserveAsync(Repeat("\"$1\"tail"), [], 0, readOnly);

        // The intermediate word representation remains charged. Only its direct byte join has retired.
        var joinCharge = 4L * Many * (PartWidth + "tail".Length);
        Assert.Equal(joinCharge, joined.Report - borrowed.Report);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchedItemsRetireTheirCopiesBeforeAReachedDiagnostic(bool readOnly)
    {
        var paths = Enumerable.Range(0, Many).Select(index => "file-" + new string('t', PartWidth) + index.ToString("D2")).ToArray();
        var narrow = await ObserveAsync("file-*", paths[..Few], 1, readOnly);
        var wide = await ObserveAsync("file-*", paths, 1, readOnly);

        Assert.Equal(narrow.Lookup, wide.Lookup);
        Assert.Equal(narrow.Report, wide.Report);
    }

    [Fact]
    public async Task UnmatchedItemsRetireTheirJoinedFallbacksBeforeAReachedDiagnostic()
    {
        var borrowed = await ObserveAsync(Repeat("$3"), [], Many, readOnly: false);
        var joined = await ObserveAsync(Repeat("\"$1\"*"), [], Many, readOnly: false);
        var fallbackCharge = 4L * Many * (PartWidth + 1);
        var retired = (joined.Lookup - borrowed.Lookup) - (joined.Report - borrowed.Report);
        Assert.Equal(fallbackCharge, retired);
    }

    private static string Repeat(string operand) => string.Join(' ', Enumerable.Repeat(operand, Many));

    private static async Task<(long Lookup, long Report)> ObserveAsync(string operands, string[] paths, int lookupCount, bool readOnly)
    {
        var part = new string('t', PartWidth);
        var text = part + "tail";
        var setup = readOnly ? "readonly item=original" : "item=original";
        var required = readOnly ? "" : " \"${missing_value:?$2}\"";
        var script = $"earlier=kept\n{setup}\nfor item in first {operands} \"${{published:=$2}}\"{required}; do body=run; done\n";
        var state = new Eval(Parser.Parse(script));
        state.ReplacePositionalParameters([ShellValue.FromText(part), ShellValue.FromText(text), ShellValue.FromText(part + "*")]);
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        state.Memory.Budget = owner;

        long lookupBytes = 0;
        for (var index = 0; index < lookupCount; index++)
        {
            var lookup = Assert.IsType<ListDirectoryOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal("/", lookup.Path.Path);
            lookupBytes = state.Memory.Workspace.Bytes;
            lookup.SetResult(DirectoryListingResult.Success(paths.Select(name => new DirectoryEntry(name, FilePathKind.File)).ToArray()));
        }

        var report = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
        Assert.Equal(FileDescriptor.StdErr, report.FileDescriptor);
        var expected = readOnly ? "line 3: item: readonly variable\n" : $"line 3: missing_value: {text}\n";
        Assert.Equal(expected, Encoding.UTF8.GetString(report.Content.Span));
        Assert.Equal(ShellValue.FromText("kept"), state.Variables["earlier"]);
        Assert.Equal(ShellValue.FromText("original"), state.Variables["item"]);
        Assert.Equal(ShellValue.FromText(text), state.Variables["published"]);
        Assert.False(state.Variables.ContainsKey("body"));
        var reportBytes = state.Memory.Workspace.Bytes;
        report.SetResult(DescriptorWriteResult.Open);
        Assert.Null(await state.GetNextStep(deadline.Token));
        Assert.Equal(1, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
        return (lookupBytes, reportBytes);
    }
}
