using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Lokad.Bash.Evaluation;

/// <summary>
/// Starts nested numeric evaluations from one pump, not from a parent's binding callback stack.
/// Only the outer evaluation pumps; nested callers await their queued result.
/// </summary>
internal sealed class ArithmeticWorkQueue
{
    private Channel<Action>? _ready;

    private Channel<Action> Ready => LazyInitializer.EnsureInitialized(ref _ready, static () =>
        Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
        }));

    // Most roots complete using only immediate bindings and need no queue or wakeup.
    public ValueTask<long?> RunAsync(ValueTask<long?> evaluation) =>
        evaluation.IsCompleted ? evaluation : PumpAsync(evaluation.AsTask());

    private async ValueTask<long?> PumpAsync(Task<long?> result)
    {
        // The wakeup and the pump both observe a pending root.
        var ready = Ready;
        _ = WakeWhenDoneAsync(result, ready.Writer);
        while (!result.IsCompleted)
        {
            var step = await ready.Reader.ReadAsync().ConfigureAwait(false);
            step();
        }
        return await result.ConfigureAwait(false);
    }

    private static async Task WakeWhenDoneAsync(Task<long?> result, ChannelWriter<Action> ready)
    {
        try { await result.ConfigureAwait(false); }
        catch { /* The pump observes the original result. */ }
        ready.TryWrite(static () => { });
    }

    public ValueTask<long?> Enqueue(Func<ValueTask<long?>> evaluate)
    {
        var result = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Ready.Writer.TryWrite(() => _ = CompleteAsync());
        return new ValueTask<long?>(result.Task);

        async Task CompleteAsync()
        {
            // Numeric work is not a host request: settle it here without entering the host dispatcher.
            try
            {
                result.SetResult(await evaluate().ConfigureAwait(false));
            }
            catch (OperationCanceledException error)
            {
                result.TrySetCanceled(error.CancellationToken);
            }
            catch (Exception error)
            {
                result.TrySetException(error);
            }
        }
    }
}
