using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class CaseExpansionLifetimeTests
{
    [Theory]
    [InlineData("written")]
    [InlineData("refused")]
    [InlineData("cancelled")]
    public async Task CaseRetiresSubjectPreparationBeforePatternDiagnostic(string settlement)
    {
        const int ArgumentCount = 128;
        const int ArgumentWidth = 64;
        var literal = await MeasureAsync("literal");
        var expanded = await MeasureAsync("\"$@\"");
        var joinedLength = ArgumentCount * ArgumentWidth + ArgumentCount - 1;
        Assert.Equal(MemoryCapacity.ArrayBackingBytes<byte>(joinedLength), expanded.Logical - literal.Logical);

        async Task<(long Reserved, long Logical)> MeasureAsync(string subject)
        {
            var state = new Eval(Parser.Parse("earlier=kept; case " + subject + " in \"${missing_value:?unavailable}\") body=run;; esac; after=1"));
            state.ReplacePositionalParameters(Enumerable.Range(0, ArgumentCount).Select(index => ShellValue.FromText(index.ToString("D3") + new string('x', ArgumentWidth - 3))).ToArray());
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
