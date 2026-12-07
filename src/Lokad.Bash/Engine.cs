using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Evaluation;

namespace Lokad.Bash;

/// <summary>
/// Drives evaluation by repeatedly executing operations until completion.
/// </summary>
/// <remarks>
/// The host executes published operations and returns their outcomes to the evaluator.
/// </remarks>
public sealed class Engine
{
    /// <summary>
    /// Runs evaluation until completion or cancellation.
    /// </summary>
    /// <param name="state">The evaluation state.</param>
    /// <param name="visitor">The operation visitor responsible for execution.</param>
    /// <returns>The final status and directory after evaluation and descriptor cleanup.</returns>
    public Task<RunResult> RunAsync(
        global::Lokad.Bash.Evaluation.Evaluation state,
        IBashHost visitor) =>
        RunAsync(state, visitor, CancellationToken.None);

    /// <summary>
    /// Runs evaluation until completion or cancellation.
    /// </summary>
    /// <param name="state">The evaluation state.</param>
    /// <param name="visitor">The operation visitor responsible for execution.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The final status and directory after evaluation and descriptor cleanup.</returns>
    public Task<RunResult> RunAsync(
        global::Lokad.Bash.Evaluation.Evaluation state,
        IBashHost visitor,
        CancellationToken cancellationToken) =>
        RunAsync(state, visitor, visitor.MemoryBudget, cancellationToken);

    /// <summary>Runs with a separate owner for evaluation values; host effects keep their host's owners.</summary>
    /// <remarks>The caller keeps evaluationMemory alive through this call and any retained evaluation values.</remarks>
    public Task<RunResult> RunAsync(
        global::Lokad.Bash.Evaluation.Evaluation state,
        IBashHost visitor,
        IMemoryBudget evaluationMemory,
        CancellationToken cancellationToken) =>
        RunCoreAsync(state, visitor, evaluationMemory, cancellationToken, reportFailure: null);

    /// <summary>A pipeline stage can report an escaping failure before draining its local resources.</summary>
    /// <remarks>
    /// The callback signals its peers and must return without throwing or waiting for them.
    /// A null evaluation memory retains the workspace installed by the caller.
    /// </remarks>
    internal static async Task<RunResult> RunCoreAsync(
        global::Lokad.Bash.Evaluation.Evaluation state,
        IBashHost visitor,
        IMemoryBudget? evaluationMemory,
        CancellationToken cancellationToken,
        Action<Exception>? reportFailure)
    {
        Exception? runFailure = null;
        IDisposable? timing = null;
        IDisposable? execution = null;
        var outcome = default(RunResult);
        try
        {
            if (evaluationMemory is null)
                evaluationMemory = state.Memory.Budget;
            else
                state.Memory.Budget = evaluationMemory;
            timing = visitor.Timing.BeginEvaluation();
            // Builtins and argument expansion can wait before any tool command starts.
            // Keep this producer connection through evaluation and descriptor cleanup.
            execution = visitor.Execution?.BeginEvaluation(state.GetStdOutDescriptor(), state.GetStdErrDescriptor());
            var actualVisitor = visitor;
            if (state.Options.Verbosity >= 1 && visitor is not LoggingBashHost)
            {
                actualVisitor = new LoggingBashHost(visitor);
            }

            var drivesFreshEvaluation = !state.HasStarted;
            if (drivesFreshEvaluation)
                state.EngineWrite = WriteAsync;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = state.EnsureRunning(cancellationToken);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var operation = await state.WaitForNextStepAsync(cancellationToken).ConfigureAwait(false);
                    if (operation == null)
                        break;

                    try
                    {
                        await ShellOperationDispatcher.DispatchAsync(operation, actualVisitor, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (MemoryBudgetExceededException)
                    {
                        // Dispatch already delivered the refusal to evaluation. Let the builtin
                        // handle it through its own redirected error descriptor.
                    }
                }
            }
            catch (Exception ex)
            {
                RecordFailure(ex);
                if (state.HasStarted)
                    await DrainCleanupAsync().ConfigureAwait(false);
            }

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<DescriptorWriteResult> WriteAsync(FileDescriptor descriptor, ReadOnlyMemory<byte> content)
            {
                try
                {
                    return await actualVisitor.WriteAsync(descriptor, content, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not MemoryBudgetExceededException)
                {
                    RecordFailure(exception);
                    throw;
                }
            }

            async Task DrainCleanupAsync()
            {
                while (true)
                {
                    EvaluationOperation? operation;
                    try
                    {
                        operation = await state.WaitForNextStepAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                        return;
                    }

                    if (operation == null)
                        return;

                    try
                    {
                        await ShellOperationDispatcher.DispatchAsync(operation, actualVisitor, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        // The operation result has already been returned to the evaluator. Keep draining so
                        // later descriptor-close operations still run before the original failure escapes.
                    }
                }
            }

            try
            {
                await state.Completion.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RecordFailure(ex);
            }
            finally
            {
                if (drivesFreshEvaluation)
                    state.EngineWrite = null;
            }

            var cleanupFailure = await TryCleanupDescriptorsAsync().ConfigureAwait(false);
            if (runFailure == null)
            {
                var exitCode = await ShellDescriptorCleanup.SettleExitCodeAsync(state.LastExitCode ?? 0, cleanupFailure,
                    actualVisitor, state, evaluationMemory, cancellationToken).ConfigureAwait(false);
                outcome = new RunResult(exitCode, state.CurrentDirectory);
            }

            async Task<DescriptorCloseResult> TryCleanupDescriptorsAsync()
            {
                var failure = new DescriptorCloseResult(true, null, null);
                while (state.TryGetDescriptorForCleanup(out var descriptor))
                {
                    var result = await ShellDescriptorCleanup.CloseAsync(actualVisitor, descriptor, earlierException: null)
                        .ConfigureAwait(false);
                    state.MarkDescriptorCleanupCompleted(descriptor);
                    if (reportFailure != null && runFailure == null && (state.LastExitCode ?? 0) == 0
                        && failure.Closed && result.Exception is { } closeFailure)
                        RecordFailure(closeFailure.SourceException);
                    failure = DescriptorCloseResult.FirstFailure(failure, result);
                }

                state.ReleaseDescriptorCleanupMemory();
                return failure;
            }
        }
        catch (Exception exception)
        {
            RecordFailure(exception);
        }
        finally
        {
            DisposeScope(execution);
            DisposeScope(timing);
        }

        if (runFailure != null)
            ExceptionDispatchInfo.Capture(runFailure).Throw();
        return outcome;

        void DisposeScope(IDisposable? scope)
        {
            try { scope?.Dispose(); }
            catch (Exception exception) { RecordFailure(exception); }
        }

        void RecordFailure(Exception exception)
        {
            if (Interlocked.CompareExchange(ref runFailure, exception, null) == null)
                reportFailure?.Invoke(exception);
        }
    }
}
