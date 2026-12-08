using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;

namespace Lokad.Bash;

/// <summary>
/// Executes evaluator requests through a Shell host. The operation retains its result
/// channel and execution claim; this layer owns host calls and nested engine execution.
/// </summary>
internal static class ShellOperationDispatcher
{
    public static Task DispatchAsync(
        EvaluationOperation operation,
        IBashHost host,
        CancellationToken cancellationToken)
    {
        operation.ClaimExecution();
        // Pass state to cached static callbacks instead of allocating a closure per request.
        var state = (Host: host, CancellationToken: cancellationToken);
        return operation switch
        {
            WriteOperation append => append.UseResult(state, static (request, state) =>
                state.Host.WriteAsync(request.FileDescriptor, request.Content, state.CancellationToken)),
            CloseDescriptorOperation close => close.UseResultForEvaluator(host, static (request, visitor) =>
                request.PipeInput is { } input ? input.CloseAsync(visitor) : visitor.CloseDescriptorAsync(request.Descriptor)),
            CreatePipeOperation pipe => pipe.UseResult(state, static (request, state) =>
                state.Host.CreatePipeAsync(lifetimeToken: state.CancellationToken, state.CancellationToken)),
            CreateReadablePipeOperation pipe => pipe.UseResult(state, static (request, state) =>
                state.Host is IReadablePipeHost readable
                    ? readable.CreateReadablePipeAsync(request.LifetimeToken, state.CancellationToken)
                    : Task.FromResult(ReadablePipeCreationResult.Unsupported)),
            StartReadablePipeProducerOperation producer => producer.UseResult(host, static (request, visitor) =>
                new ValueTask<Task<int>>(ExecuteReadablePipeProducerAsync(request, visitor))),
            StartPipeInputOperation input => input.UseResult(state, static (request, state) =>
                new ValueTask<OperationError?>(request.Writer.Start(state.Host, state.CancellationToken))),
            TerminalStatusesOperation terminals => terminals.UseResult(state, static (request, state) =>
                state.Host.GetTerminalStatusesAsync(request.Descriptors, state.CancellationToken)),
            PathInfosOperation paths => paths.UseResult(state, static (request, state) =>
                request.FileLookups?.GetOrBegin(state.Host) is { } scope
                    ? scope.ResolvePathsAsync(request.Paths, request.Request, FileSnapshotRequest.None, state.CancellationToken)
                    : state.Host.ResolvePathsAsync(request.Paths, request.Request, FileSnapshotRequest.None, state.CancellationToken)),
            ListDirectoryOperation directory => directory.UseResult(state, static (request, state) =>
                state.Host.ListDirectoryAsync(request.Path, request.FileLookups?.GetOrBegin(state.Host), state.CancellationToken)),
            OpenFileOperation file => file.UseResult(state, static (request, state) =>
                OpenFileAsync(request, state.Host, state.CancellationToken)),
            CloseCommandFileLookupScope lookups => lookups.UseResult(lookups.Scope, static (_, scope) => CloseFileLookupScopeAsync(scope)),
            ReadLineOperation { SourceDestination: { } destination } read => HandleReadLimitAsync(read.UseSourceResult(
                (state.Host, state.CancellationToken, Destination: destination), static (request, state) =>
                    DescriptorReader.ReadSourceAsync((state.Host, request.FileDescriptor),
                        static (item, window, token) => item.Host.ReadAsync(item.FileDescriptor, window, token),
                        state.Destination, state.CancellationToken))),
            ReadLineOperation read => HandleReadLimitAsync(read.UseResult(state, static (request, state) =>
                request.ReusableLine is { } reusableLine
                    ? DescriptorReader.ReadReusableLineAsync((state.Host, request.FileDescriptor),
                        static (source, read, token) => source.Host.ReadAsync(source.FileDescriptor, read, token),
                        reusableLine, state.CancellationToken)
                    : state.Host.ReadLinesAsync(request.FileDescriptor, request.Limit, request.DestinationBudget,
                        request.RetainImmutable, state.CancellationToken))),
            ReadRecordBatchOperation batch => HandleReadLimitAsync(batch.UseResult(state, static (request, state) =>
                DescriptorReader.ReadRecordBatchAsync((state.Host, request.Descriptor),
                    static (source, read, token) => source.Host.ReadAsync(source.Descriptor, read, token),
                    request.Delimiter, request.Limit, request.DestinationBudget, request.RetainImmutable, state.CancellationToken))),
            ReadInputOperation input => HandleReadLimitAsync(input.UseResult(state, static (request, state) =>
                ReadInputAsync(request, state.Host, state.CancellationToken))),
            ReadSubstitutionInputOperation input => input.UseResult(state, static (request, state) =>
                state.Host.TryReadAllBytesAsync(request.Descriptor, ByteMemoryBuilder.MaxMemoryBuilderBytes - 1,
                    request.DestinationBudget, state.CancellationToken)),
            CopySubstitutionInputOperation input => input.UseResult(state, static (request, state) =>
                CopySubstitutionInputAsync(request, state.Host, state.CancellationToken)),
            ResolveCommandsOperation resolve => resolve.UseResult(state, static (request, state) =>
                state.Host.ResolveCommandsAsync(
                    request.CommandNames, request.CurrentDirectory, request.Environment, state.CancellationToken)),
            ListCommandNamesOperation names => names.UseResult(state, static (request, state) =>
                state.Host.ListCommandNamesAsync(request.Prefix, request.CurrentDirectory, request.Environment,
                    request.ResultBudget, state.CancellationToken)),
            RunCommand command => command.UseResult(state, static (request, state) =>
                state.Host.RunCommandAsync(request.Command, request.SelectLaunchFailureReporting(), state.CancellationToken)),
            RunPipelineEvaluations pipeline => pipeline.UseResult(state, static (request, state) =>
                ExecutePipelineAsync(request.Stages, state.Host, state.CancellationToken)),
            RunCapturedEvaluation capture => capture.UseResult(state, static (request, state) =>
                ExecuteCaptureAsync(request, state.Host, state.CancellationToken)),
            ReadTimingOperation timing => timing.UseResult(host, static (_, host) =>
                new ValueTask<ShellTimingSnapshot>(host.Timing.Read())),
            _ => throw new InvalidOperationException($"Unsupported evaluation operation: {operation.GetType().Name}.")
        };

        static async ValueTask<ExceptionDispatchInfo?> CloseFileLookupScopeAsync(ICommandFileLookupScope scope)
        {
            try
            {
                await scope.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            catch (Exception failure)
            {
                // Return cleanup failure to the evaluator so its earlier failure stays primary.
                return ExceptionDispatchInfo.Capture(failure);
            }
        }

        static Task<FileOpenResult> OpenFileAsync(OpenFileOperation request, IBashHost host, CancellationToken cancellationToken)
        {
            var scope = request.FileLookups?.GetOrBegin(host);
            if (request.Mode == FileOpenMode.Read)
                return host.OpenFileAsync(request.Path, captured: null, scope, cancellationToken);
            var mode = request.Mode.ToWritable();
            return scope != null
                ? scope.OpenWritableFileAsync(request.Path, mode, FileCreationMode.OpenOrCreate, FileWriteRetention.AllowInMemory, cancellationToken)
                : host.OpenWritableFileAsync(request.Path, mode, FileCreationMode.OpenOrCreate, FileWriteRetention.AllowInMemory, cancellationToken);
        }

        static async ValueTask<SubstitutionInputCopyResult> CopySubstitutionInputAsync(
            CopySubstitutionInputOperation request, IBashHost host, CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var buffer = await host.ReadAsync(request.Input, DescriptorReadRequest.UpTo(8192), cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var content = buffer.Content;
                if (!content.IsEmpty)
                {
                    if (request.Output.IsClosed)
                        return SubstitutionInputCopyResult.DownstreamClosed;
                    var write = await host.WriteAsync(request.Output, content, cancellationToken).ConfigureAwait(false);
                    buffer.Consume(content.Length);
                    if (write.Error is { } writeError)
                        return SubstitutionInputCopyResult.WriteFailed(writeError);
                    if (!write.CanAcceptMore)
                        return SubstitutionInputCopyResult.DownstreamClosed;
                }
                if (buffer.Result.Error is { } error)
                    return SubstitutionInputCopyResult.ReadFailed(error);
                if (buffer.Result.ReachedEoF)
                    return SubstitutionInputCopyResult.ReachedEof;
            }
        }

        static async Task<CapturedEvaluationResult> ExecuteCaptureAsync(
            RunCapturedEvaluation request, IBashHost host, CancellationToken cancellationToken)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var producerFailed = false;
            var producer = RunProducerAsync();
            BoundedReadResult output;
            try
            {
                output = await host.TryReadAllBytesAsync(request.Input, request.MaximumBytes,
                    request.MemoryBudget, lifetime.Token).ConfigureAwait(false);
                if (output is not BoundedReadResult.Complete)
                    await AwaitCancellationCallbacksAsync(lifetime.CancelAsync()).ConfigureAwait(false);
            }
            catch (Exception captureFailure)
            {
                // Snapshot the cause before stopping the producer. A provider may report
                // cancellation with its own linked token.
                var canceledByProducer = captureFailure is OperationCanceledException
                    && Volatile.Read(ref producerFailed) && !cancellationToken.IsCancellationRequested;
                var canceledByCaller = captureFailure is OperationCanceledException
                    && !canceledByProducer && cancellationToken.IsCancellationRequested;
                await AwaitCancellationCallbacksAsync(lifetime.CancelAsync()).ConfigureAwait(false);
                try { await producer.ConfigureAwait(false); }
                catch (Exception) when (canceledByProducer)
                {
                    // Producer failure canceled the pending read. Preserve the actual cause.
                    throw;
                }
                catch { /* Preserve the capture failure after producer cleanup. */ }
                if (canceledByCaller)
                    cancellationToken.ThrowIfCancellationRequested();
                throw;
            }

            int exitCode;
            try
            {
                exitCode = await producer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception) when (
                !cancellationToken.IsCancellationRequested && output is not BoundedReadResult.Complete)
            {
                // Rejection stops the producer; cancellation and cleanup must not hide the capture failure.
                exitCode = 1;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new CapturedEvaluationResult(output, exitCode);

            async Task<int> RunProducerAsync()
            {
                try
                {
                    return await ExecuteStageAsync(request.Stage, host, lifetime.Token, reportFailure: null).ConfigureAwait(false);
                }
                catch
                {
                    // A failed writer close must also wake a reader still waiting for EOF.
                    Volatile.Write(ref producerFailed, true);
                    await AwaitCancellationCallbacksAsync(lifetime.CancelAsync()).ConfigureAwait(false);
                    throw;
                }
            }
        }

        static async ValueTask<ReadInputResult> ReadInputAsync(
            ReadInputOperation request, IBashHost host, CancellationToken cancellationToken)
        {
            var input = new ReadInputBuffer(request.Content, request.BackslashMode);
            var remaining = request.NormalizedByteLimit;
            var sourceRemaining = request.SourceByteLimit;
            while (true)
            {
                using var buffer = await host.ReadAsync(request.Descriptor,
                    DescriptorReadRequest.UpTo(DescriptorReader.BufferSize), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = buffer.Content.Span;
                if (buffer.Result.Error is { } error)
                {
                    // Preserve the custom record reader's cursor at the failed physical record.
                    if (request.FailedRecordDelimiter is { } delimiter)
                    {
                        var stop = bytes.IndexOf(delimiter);
                        buffer.Consume(stop < 0 ? bytes.Length : stop + 1);
                    }
                    return ReadInputResult.Failure(error);
                }

                var window = sourceRemaining is { } limit && limit < bytes.Length ? bytes[..limit] : bytes;
                var complete = input.Append(window, request.Delimiter, ref remaining, out var consumed,
                    cancellationToken);
                if (!complete && consumed < bytes.Length)
                    throw new ByteMemoryBuilder.LimitExceededException();
                sourceRemaining -= consumed;
                buffer.Consume(consumed);
                if (complete)
                    return ReadInputResult.Complete(input.FieldBackslashMode);
                if (buffer.Result.ReachedEoF)
                    return ReadInputResult.Incomplete(input.FieldBackslashMode);
            }
        }

        static async Task HandleReadLimitAsync(Task pending)
        {
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (ByteMemoryBuilder.LimitExceededException)
            {
                // Completion already delivered the failure to evaluation. The builtin reports
                // the limit with its redirections active; retaining it in Engine would override that result.
            }
        }

        static async Task<IReadOnlyList<int>> ExecutePipelineAsync(
            IReadOnlyList<PipelineEvaluationStage> stages,
            IBashHost host,
            CancellationToken cancellationToken)
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Exception? firstFailure = null;
            var stopCallbacks = Task.CompletedTask;
            Action<Exception> reportFailure = StopStages;
            var tasks = new Task<int>[stages.Count];
            for (var index = 0; index < stages.Count; index++)
                tasks[index] = ExecuteStageAsync(stages[index], host, lifetime.Token, reportFailure);

            try
            {
                // The nongeneric join avoids retaining a second vector of stage tasks.
                await Task.WhenAll((Task[])tasks).ConfigureAwait(false);
            }
            catch
            {
                await AwaitCancellationCallbacksAsync(stopCallbacks).ConfigureAwait(false);
                if (firstFailure != null)
                    ExceptionDispatchInfo.Capture(firstFailure).Throw();
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }

            var statuses = new int[tasks.Length];
            for (var index = 0; index < statuses.Length; index++)
                statuses[index] = tasks[index].Result;
            return statuses;

            void StopStages(Exception failure)
            {
                if (failure is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    return;
                if (Interlocked.CompareExchange(ref firstFailure, failure, null) == null)
                    stopCallbacks = lifetime.CancelAsync();
            }
        }
    }

    private static async Task AwaitCancellationCallbacksAsync(Task callbacks)
    {
        try { await callbacks.ConfigureAwait(false); }
        catch (AggregateException) { /* Preserve the outcome that stopped the evaluation. */ }
    }

    private static async Task<int> ExecuteReadablePipeProducerAsync(StartReadablePipeProducerOperation request, IBashHost host)
    {
        // A producer can reach a pending write before the caller opens the read path.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        try
        {
            return await ExecuteStageAsync(request.Stage, host, request.LifetimeToken, reportFailure: null).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (request.LifetimeToken.IsCancellationRequested
            && error.CancellationToken != request.LifetimeToken)
        {
            // Host I/O can report its own linked token when the producer's lifetime ends.
            throw new OperationCanceledException(error.Message, error, request.LifetimeToken);
        }
    }

    private static async Task<int> ExecuteStageAsync(
        PipelineEvaluationStage stage,
        IBashHost host,
        CancellationToken cancellationToken,
        Action<Exception>? reportFailure)
    {
        var engineOwnsFailure = false;
        var closeFailureReported = false;
        try
        {
            int? exitCode = null;
            var closeFailure = new DescriptorCloseResult(true, null, null);
            try
            {
                var evaluation = Engine.RunCoreAsync(stage.Evaluation, host, stage.Evaluation.Memory.Budget,
                    cancellationToken, reportFailure);
                engineOwnsFailure = true;
                var result = await evaluation.ConfigureAwait(false);
                engineOwnsFailure = false;
                exitCode = result.ExitCode;
            }
            finally
            {
                var descriptors = stage.DescriptorsToClose;
                var count = descriptors.Count;
                for (var index = 0; index < count; index++)
                {
                    var descriptor = descriptors[index];
                    // The request owns these streams through this awaited close;
                    // cleanup must not acquire new tracking storage after execution.
                    var result = await ShellDescriptorCleanup.TryCloseOwnedAsync(host, descriptor).ConfigureAwait(false);
                    stage.Evaluation.MarkDescriptorCleanupCompleted(descriptor);
                    if (exitCode == 0 && closeFailure.Closed && result.Exception is { } failure)
                    {
                        closeFailureReported = true;
                        reportFailure?.Invoke(failure.SourceException);
                    }
                    closeFailure = DescriptorCloseResult.FirstFailure(closeFailure, result);
                }
            }

            return await ShellDescriptorCleanup.SettleExitCodeAsync(exitCode.GetValueOrDefault(), closeFailure,
                host, stage.Evaluation, stage.Evaluation.Memory.Budget, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (!engineOwnsFailure && !closeFailureReported)
                reportFailure?.Invoke(error);
            throw;
        }
    }
}
