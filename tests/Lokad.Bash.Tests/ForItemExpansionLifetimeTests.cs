using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class ForItemExpansionLifetimeTests
{
    [Fact]
    public async Task FatalExpansionInASubstitutionKeepsTheOuterForItems()
    {
        var result = await EvaluationTestHelper.RunAsync(
            """for item in before "$(: "${missing_value:?child}")" after; do printf '<%s>' "$item"; done""");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<before><><after>", result.StdOut);
        Assert.Equal("line 1: missing_value: child\n", result.StdErr);
    }

    [Fact]
    public async Task FatalItemExpansionPreservesAValuePublishedByTheFailingOperand()
    {
        const string required = "\"${unset_value:?${GLOBIGNORE:=$pattern}}\"";
        var failureFirst = await ObserveAsync(required + " \"$@\"");
        var stagingFirst = await ObserveAsync("\"$@\" " + required);
        Assert.Equal(failureFirst, stagingFirst);

        static async Task<(long Workspace, long Reserved)> ObserveAsync(string items)
        {
            var state = new Eval(Parser.Parse("for item in " + items + "; do body=run; done"));
            var pattern = ShellValue.FromText(new string('p', 4096));
            state.SetVariable("pattern", pattern);
            state.ReplacePositionalParameters(Enumerable.Repeat(ShellValue.FromText(new string('q', 64)), 256).ToArray());
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            state.Memory.Budget = owner;

            var report = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdErr, report.FileDescriptor);
            Assert.Equal(pattern, state.Variables["GLOBIGNORE"]);
            Assert.Equal("line 1: unset_value: " + pattern.ToUtf8String() + "\n", System.Text.Encoding.UTF8.GetString(report.Content.Span));
            var active = Assert.IsType<EvaluationMemory.Command>(state.Memory.ActiveCommand);
            var retained = active.Scope.Variables.EstimatedMemoryBytes + state.RetainedShellStateBytes
                + state.RetainedFunctionMemoryBytes + state.RetainedDescriptorMemoryBytes + state.RetainedTrapMemoryBytes;
            Assert.True(state.Memory.Workspace.Bytes >= retained);
            var pending = (state.Memory.Workspace.Bytes, governor.ReservedBytes);
            report.SetResult(DescriptorWriteResult.Open);
            Assert.Null(await state.GetNextStep(deadline.Token));
            Assert.False(state.Variables.ContainsKey("item"));
            Assert.False(state.Variables.ContainsKey("body"));
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return pending;
        }
    }

    [Fact]
    public async Task ReachedNestedSubstitutionAndTraceKeepStagedItems()
    {
        var result = await EvaluationTestHelper.RunAsync(
            """PS4='trace> '; set -x; for item in before "$(printf '%s' child)" after; do printf '<%s>' "$item"; done""");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<before><child><after>", result.StdOut);
        Assert.Contains("printf %s child", result.StdErr);
        Assert.Contains("printf '<%s>' before", result.StdErr);
        Assert.Contains("printf '<%s>' after", result.StdErr);
    }

    [Theory]
    [InlineData("", "\"$((counter=7,1/0))\"", "line 3: counter=7,1/0: division by 0 (error token is \"0\")", "7", 1)]
    [InlineData("sample=abc\n", "\"${sample:counter=7,1/0}\"", "line 4: sample: counter=7,1/0: division by 0 (error token is \"0\")", "7", 1)]
    [InlineData("readonly locked\n", "\"${locked:=value}\"", "line 4: locked: readonly variable", "0", 2)]
    [InlineData("values=(one)\nset -e\n", "\"${values[-2]}\"", "line 5: values: bad array subscript", "0", 1)]
    [InlineData("sample=abc\n", "\"${sample:2:-2}\"", "line 4: -2: substring expression < 0", "0", 1)]
    [InlineData("", "$'\\377'*", "shell: pathname pattern must be valid UTF-8", "0", 1)]
    [InlineData("", "\"$(< $'\\377')\"", "shell: text value must be valid UTF-8", "0", 1)]
    public async Task PublishedSelectionFailureRetiresStagedItemsBeforeTheDiagnostic(
        string setup, string failingItem, string diagnostic, string counter, int exitCode)
    {
        var before = await ObserveAsync(failingItem + " \"$@\"");
        var after = await ObserveAsync("\"$@\" " + failingItem);
        Assert.Equal(before.Logical, after.Logical);
        Assert.True(after.Reserved <= before.Reserved + 512,
            $"The diagnostic held {before.Reserved} bytes before staging and {after.Reserved} after staging.");

        async Task<(long Logical, long Reserved)> ObserveAsync(string items)
        {
            var state = new Eval(Parser.Parse("earlier=kept\ncounter=0\n" + setup
                + "for item in " + items + "; do body=run; done\n"));
            var value = ShellValue.FromText(new string('p', 64));
            state.ReplacePositionalParameters(Enumerable.Repeat(value, 128).ToArray());
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            state.Memory.Budget = owner;

            var report = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdErr, report.FileDescriptor);
            Assert.Equal(diagnostic + "\n", ShellValue.FromBytes(report.Content).ToUtf8String());
            Assert.Equal(ShellValue.FromText("kept"), state.Variables["earlier"]);
            Assert.Equal(ShellValue.FromText(counter), state.Variables["counter"]);
            Assert.False(state.Variables.ContainsKey("item"));
            Assert.False(state.Variables.ContainsKey("body"));
            var pending = (state.Memory.Workspace.Bytes, governor.ReservedBytes);
            report.SetResult(DescriptorWriteResult.Open);
            Assert.Null(await state.GetNextStep(deadline.Token));
            Assert.Equal(exitCode, state.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return pending;
        }
    }

    [Theory]
    [InlineData("prompt='${missing_value:?prompt}'", "\"${prompt@P}\"", "${missing_value:?prompt}", "missing_value: prompt")]
    [InlineData("sample=abc; prompt='${sample:2:-2}'", "\"${prompt@P}\"", "${sample:2:-2}", "-2: substring expression < 0")]
    [InlineData("values=(one)", "\"${values[-2]}\"", "", "values: bad array subscript")]
    public async Task ARecoveredDiagnosticPreservesPreviouslyStagedItems(
        string setup, string middle, string value, string diagnostic)
    {
        var result = await EvaluationTestHelper.RunAsync(setup + "\n"
            + "for item in before " + middle + " after; do printf '<%s>' \"$item\"; done\n");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<before><{value}><after>", result.StdOut);
        Assert.Equal($"line 2: {diagnostic}\n", result.StdErr);
    }

    [Fact]
    public async Task FailglobKeepsStagedItemsForTheLookupAndRetiresThemBeforeStderr()
    {
        const int ArgumentCount = 128;
        const int ArgumentWidth = 64;
        var before = await ObserveAsync("\"q\"* \"$@\"");
        var after = await ObserveAsync("\"$@\" \"q\"*");
        var stagedBytes = MemoryCapacity.ArrayBackingBytes<ShellValue>(ArgumentCount)
            + ArgumentCount * MemoryCapacity.ArrayBackingBytes<byte>(ArgumentWidth);
        Assert.Equal(stagedBytes, after.LookupLogical - before.LookupLogical);
        Assert.Equal(before.DiagnosticLogical, after.DiagnosticLogical);
        Assert.InRange(after.DiagnosticReserved - before.DiagnosticReserved, -512, 512);

        static async Task<(long LookupLogical, long DiagnosticLogical, long DiagnosticReserved)> ObserveAsync(string items)
        {
            var state = new Eval(Parser.Parse("earlier=kept\nshopt -s failglob\nfor item in " + items + "; do body=run; done\n"));
            var value = ShellValue.FromText(new string('p', ArgumentWidth));
            state.ReplacePositionalParameters(Enumerable.Repeat(value, ArgumentCount).ToArray());
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            state.Memory.Budget = owner;

            var lookup = Assert.IsType<ListDirectoryOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal("/", lookup.Path.Path);
            var lookupLogical = state.Memory.Workspace.Bytes;
            lookup.SetResult(DirectoryListingResult.Success([]));
            var report = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdErr, report.FileDescriptor);
            Assert.Equal("line 3: no match: q*\n"u8.ToArray(), report.Content.ToArray());
            Assert.Equal(ShellValue.FromText("kept"), state.Variables["earlier"]);
            Assert.False(state.Variables.ContainsKey("item"));
            Assert.False(state.Variables.ContainsKey("body"));
            var pending = (lookupLogical, state.Memory.Workspace.Bytes, governor.ReservedBytes);
            report.SetResult(DescriptorWriteResult.Open);
            Assert.Null(await state.GetNextStep(deadline.Token));
            Assert.Equal(1, state.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return pending;
        }
    }

    [Theory]
    [InlineData("written", false)]
    [InlineData("refused", false)]
    [InlineData("cancelled", false)]
    [InlineData("written", true)]
    public async Task FatalItemExpansionRetiresTheStagedListBeforeTheDiagnostic(string settlement, bool slicedArguments)
    {
        const int ArgumentCount = 128;
        const int ArgumentWidth = 64;
        const string required = "\"${missing_value:?unavailable}\"";
        const string quotedArguments = "\"$@\"";
        var before = await MeasureAsync(required + " " + quotedArguments);
        var after = await MeasureAsync(quotedArguments + " " + required);
        Assert.Equal(before.Logical, after.Logical);
        Assert.True(Math.Abs(after.Reserved - before.Reserved) <= 512,
            $"The diagnostic held {before.Reserved} bytes before staging and {after.Reserved} after staging.");

        async Task<(long Reserved, long Logical)> MeasureAsync(string items)
        {
            var state = new Eval(Parser.Parse("earlier=kept; for item in " + items + "; do body=run; done; after=1"));
            var arguments = Enumerable.Range(0, ArgumentCount).Select(index =>
            {
                var text = index.ToString("D3") + new string('x', ArgumentWidth - 3);
                if (!slicedArguments)
                    return ShellValue.FromText(text);
                var backing = new byte[4096];
                System.Text.Encoding.ASCII.GetBytes(text, backing.AsSpan(1));
                return ShellValue.FromBytes(backing.AsMemory(1, ArgumentWidth));
            }).ToArray();
            Assert.All(arguments, value => Assert.Equal(!slicedArguments, value.TryGetCompactArrayCapacity(out _)));
            state.ReplacePositionalParameters(arguments);
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var cancellation = new CancellationTokenSource();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            state.Memory.Budget = owner;
            var completion = state.EnsureRunning(cancellation.Token);
            var report = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdErr, report.FileDescriptor);
            Assert.Equal("line 1: missing_value: unavailable\n"u8.ToArray(), report.Content.ToArray());
            Assert.Equal(ShellValue.FromText("kept"), state.Variables["earlier"]);
            Assert.False(state.Variables.ContainsKey("item"));
            Assert.False(state.Variables.ContainsKey("body"));
            Assert.False(state.Variables.ContainsKey("after"));
            var pending = (governor.ReservedBytes, state.Memory.Workspace.Bytes);
            if (settlement == "cancelled")
            {
                cancellation.Cancel();
                var endedEarly = await Task.WhenAny(completion, Task.Delay(50)) == completion;
                var stillPending = (governor.ReservedBytes, state.Memory.Workspace.Bytes);
                report.SetResult(DescriptorWriteResult.Open);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
                Assert.False(endedEarly);
                Assert.Equal(pending, stillPending);
            }
            else
            {
                report.SetResult(settlement == "refused" ? DescriptorWriteResult.WriteFailure : DescriptorWriteResult.Open);
                Assert.Null(await state.GetNextStep(deadline.Token));
                await completion;
                Assert.Equal(1, state.LastExitCode);
            }
            Assert.False(state.Variables.ContainsKey("after"));
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return pending;
        }
    }
}
