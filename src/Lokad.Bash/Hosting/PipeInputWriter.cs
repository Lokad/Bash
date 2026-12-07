using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash;

/// <summary>
/// Owns a here-input payload and its pipe endpoints. The write progresses independently
/// of the evaluator; its reader's last owner settles both endpoints before returning.
/// </summary>
internal sealed class PipeInputWriter
{
    private readonly PipeDescriptors _pipe;
    private readonly IMemoryScope _memory;
    private readonly ByteMemoryBuilder _content;
    private CancellationTokenSource? _lifetime;
    private CancellationToken _callerCancellation;
    private Task<PipeInputFailure>? _completion;
    private TaskCompletionSource<DescriptorCloseResult>? _readerClose;
    private bool _stopping;

    public PipeInputWriter(
        PipeDescriptors pipe, IReadOnlyList<ExpandedWord> fields, int length, bool appendNewline, IMemoryBudget budget)
    {
        _pipe = pipe;
        _memory = budget.CreateScope();
        try
        {
            _memory.Reserve(512); // Pump and completion channels; the evaluator owns registration capacity.
            _content = new ByteMemoryBuilder(checked(length + (appendNewline ? 1 : 0)), _memory);
            ExpandedWord.CopyJoinedValueTo(fields, _content.AppendSpan(length));
            if (appendNewline) _content.Append((byte)'\n');
        }
        catch
        {
            _memory.Dispose();
            throw;
        }
    }

    /// <summary>Starts host work without waiting for pipe capacity; reports an already completed failure.</summary>
    public OperationError? Start(IBashHost host, CancellationToken cancellationToken)
    {
        _callerCancellation = cancellationToken;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _completion = WriteAndCloseAsync(host, _lifetime.Token);
        if (!_completion.IsCompletedSuccessfully) return null;
        var result = _completion.Result;
        result.Exception?.Throw();
        return result.Error;

        async Task<PipeInputFailure> WriteAndCloseAsync(IBashHost writerHost, CancellationToken token)
        {
            var failure = default(PipeInputFailure);
            try
            {
                var write = await writerHost.WriteAsync(_pipe.Write, _content.ToMemory(), token).ConfigureAwait(false);
                if (write.IsError) failure = new PipeInputFailure(write.Error, null);
            }
            catch (OperationCanceledException) when (Volatile.Read(ref _stopping) && !_callerCancellation.IsCancellationRequested)
            {
                // Closing an unused/overridden here-input stops its producer without failing the command.
            }
            catch (Exception exception)
            {
                failure = new PipeInputFailure(null, ExceptionDispatchInfo.Capture(exception));
            }
            finally
            {
                // The write ends the host's payload borrow. Writer close uses only the handle.
                _content.Dispose();
            }
            var close = await ShellDescriptorCleanup.TryCloseOwnedAsync(writerHost, _pipe.Write).ConfigureAwait(false);
            failure = failure.WithClose(close);
            if (failure.HasFailure)
            {
                // A writer-close failure must not strand a consumer still waiting for EOF.
                await CloseReaderAsync(writerHost).ConfigureAwait(false);
            }
            return failure;
        }
    }

    /// <summary>Retires the reader, stops an unused producer and awaits every borrowed write and close.</summary>
    public async Task<OperationError?> CloseAsync(IBashHost host)
    {
        Volatile.Write(ref _stopping, true);
        var reader = CloseReaderAsync(host);
        ExceptionDispatchInfo? cancellationFailure = null;
        try { _lifetime?.Cancel(); }
        catch (Exception exception) { cancellationFailure = ExceptionDispatchInfo.Capture(exception); }
        try
        {
            var writer = _completion is { } completion
                ? await completion.ConfigureAwait(false)
                : default(PipeInputFailure).WithClose(
                    await ShellDescriptorCleanup.TryCloseOwnedAsync(host, _pipe.Write).ConfigureAwait(false));
            var failure = writer.WithClose(await reader.ConfigureAwait(false));
            if (!failure.HasFailure && cancellationFailure != null)
                failure = new PipeInputFailure(null, cancellationFailure);
            failure.Exception?.Throw();
            return failure.Error;
        }
        finally
        {
            // An operation canceled before dispatch still owns the admitted payload.
            if (_completion == null)
                _content.Dispose();
            _memory.Dispose();
            _lifetime?.Dispose();
        }
    }

    private readonly record struct PipeInputFailure(OperationError? Error, ExceptionDispatchInfo? Exception)
    {
        public bool HasFailure => Error != null || Exception != null;

        public PipeInputFailure WithClose(DescriptorCloseResult close) =>
            HasFailure ? this : new PipeInputFailure(close.Error, close.Exception);
    }

    private Task<DescriptorCloseResult> CloseReaderAsync(IBashHost host)
    {
        if (Volatile.Read(ref _readerClose) is { } previous)
            return previous.Task;
        var candidate = new TaskCompletionSource<DescriptorCloseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var existing = Interlocked.CompareExchange(ref _readerClose, candidate, null);
        if (existing != null) return existing.Task;
        _ = CompleteAsync();
        return candidate.Task;

        async Task CompleteAsync() => candidate.SetResult(
            await ShellDescriptorCleanup.TryCloseOwnedAsync(host, _pipe.Read).ConfigureAwait(false));
    }
}
