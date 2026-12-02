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

    public async Task<long?> RunAsync(Func<Task<long?>> evaluate)
    {
        // Most roots complete using only immediate bindings and need no queue or wakeup.
        var result = evaluate();
        if (result.IsCompleted)
            return await result.ConfigureAwait(false);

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

    public Task<long?> Enqueue(Func<Task<long?>> evaluate)
    {
        var result = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Ready.Writer.TryWrite(() => _ = CompleteAsync());
        return result.Task;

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
