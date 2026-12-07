using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;

namespace Lokad.Bash.Tests;

public enum DiagnosticWriteSettlement { Written, Refused, Canceled }

internal static class SteppedDiagnosticWrite
{
    internal static async Task SettleAsync<T>(WriteOperation report, DiagnosticWriteSettlement settlement,
        Task completion, CancellationTokenSource cancellation, T pending, Func<T> measurePending)
    {
        switch (settlement)
        {
            case DiagnosticWriteSettlement.Written:
                report.SetResult(DescriptorWriteResult.Open);
                return;
            case DiagnosticWriteSettlement.Refused:
                report.SetResult(DescriptorWriteResult.WriteFailure);
                return;
            case DiagnosticWriteSettlement.Canceled:
                bool endedEarly;
                T stillPending;
                Exception? terminal;
                try
                {
                    cancellation.Cancel();
                    endedEarly = await Task.WhenAny(completion, Task.Delay(50)) == completion;
                    stillPending = measurePending();
                }
                finally
                {
                    report.SetResult(DescriptorWriteResult.Open);
                    terminal = await Record.ExceptionAsync(() => completion);
                }
                var canceled = Assert.IsAssignableFrom<OperationCanceledException>(terminal);
                Assert.Equal(cancellation.Token, canceled.CancellationToken);
                Assert.False(endedEarly);
                Assert.Equal(pending, stillPending);
                return;
            default:
                throw new ArgumentOutOfRangeException(nameof(settlement));
        }
    }
}
