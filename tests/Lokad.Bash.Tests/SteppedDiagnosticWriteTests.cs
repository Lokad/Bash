using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;

namespace Lokad.Bash.Tests;

public sealed class SteppedDiagnosticWriteTests
{
    [Fact]
    public async Task FailingPendingProbeStillAcknowledgesAndSettlesTheDiagnosticWrite()
    {
        using var cancellation = new CancellationTokenSource();
        var acknowledgement = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var report = new WriteOperation(acknowledgement, FileDescriptor.StdErr, "diagnostic"u8.ToArray());
        var completion = CompleteAsync();
        var expected = new InvalidOperationException("Synthetic failure measuring the pending write.");

        var observed = await Record.ExceptionAsync(() => SteppedDiagnosticWrite.SettleAsync(report,
            DiagnosticWriteSettlement.Canceled, completion, cancellation, pending: 0, () => throw expected));

        Assert.Same(expected, observed);
        Assert.True(acknowledgement.Task.IsCompletedSuccessfully);
        Assert.Equal(DescriptorWriteResult.Open, await acknowledgement.Task);
        Assert.True(completion.IsCanceled);

        async Task CompleteAsync()
        {
            await acknowledgement.Task;
            cancellation.Token.ThrowIfCancellationRequested();
        }
    }
}
