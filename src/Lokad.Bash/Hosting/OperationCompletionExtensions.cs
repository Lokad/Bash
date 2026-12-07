using System;
using System.Threading.Tasks;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;

namespace Lokad.Bash;

/// <summary>
/// Settles evaluator requests with the existing dispatch error policies. Explicit callback
/// state keeps synchronous host throws inside the completion guard without captured delegates.
/// </summary>
internal static class OperationCompletionExtensions
{
    /// <summary>Delivers the outcome to evaluation and propagates failures to the engine.</summary>
    public static Task UseResult<T, TRequest, TState>(
        this TRequest request,
        TState state,
        Func<TRequest, TState, Task<T>> invoke)
        where TRequest : EvaluationOperation<T> =>
        CompleteAsync<T, TRequest, TState, Func<TRequest, TState, Task<T>>, T>(
            request, state, invoke, static (action, request, state) => new ValueTask<T>(action(request, state)),
            static (request, result) => request.SetResult(result));

    /// <summary>Consumes a value task once, also propagating failures to the engine.</summary>
    public static Task UseResult<T, TRequest, TState>(
        this TRequest request,
        TState state,
        Func<TRequest, TState, ValueTask<T>> invoke)
        where TRequest : EvaluationOperation<T> =>
        CompleteAsync<T, TRequest, TState, Func<TRequest, TState, ValueTask<T>>, T>(
            request, state, invoke, static (action, request, state) => action(request, state),
            static (request, result) => request.SetResult(result));

    /// <summary>Settles a filled source destination through the line operation's existing completion guard.</summary>
    internal static Task UseSourceResult<TState>(this ReadLineOperation request, TState state,
        Func<ReadLineOperation, TState, ValueTask<ByteReadResult>> invoke) =>
        CompleteAsync<ReadResult, ReadLineOperation, TState, Func<ReadLineOperation, TState, ValueTask<ByteReadResult>>, ByteReadResult>(
            request, state, invoke, static (action, request, state) => action(request, state),
            static (request, result) => request.SetSourceOutcome(result));

    /// <summary>Delivers close failure to the evaluator so its cleanup can preserve the earlier cause.</summary>
    public static Task UseResultForEvaluator<T, TRequest, TState>(
        this TRequest request,
        TState state,
        Func<TRequest, TState, Task<T>> invoke)
        where TRequest : EvaluationOperation<T> =>
        CompleteAsync<T, TRequest, TState, Func<TRequest, TState, Task<T>>, T>(
            request, state, invoke, static (action, request, state) => new ValueTask<T>(action(request, state)),
            static (request, result) => request.SetResult(result), propagateFailure: false);

    private static async Task CompleteAsync<T, TRequest, TState, TAction, TReply>(
        TRequest request,
        TState state,
        TAction action,
        Func<TAction, TRequest, TState, ValueTask<TReply>> invoke,
        Action<TRequest, TReply> publish,
        bool propagateFailure = true)
        where TRequest : EvaluationOperation<T>
    {
        try
        {
            var result = await invoke(action, request, state).ConfigureAwait(false);
            publish(request, result);
        }
        catch (OperationCanceledException ex)
        {
            request.TrySetCanceled(ex.CancellationToken);
            if (propagateFailure)
                throw;
        }
        catch (Exception ex)
        {
            request.TrySetException(ex);
            if (propagateFailure)
                throw;
        }
    }
}
