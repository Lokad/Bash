using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private ProcessSubstitution? _processSubstitutions;

    internal async Task<ShellValue> ExpandProcessSubstitutionAsync(CommandSubstitutionSyntax body, ScopedEvaluation scope)
    {
        CheckCancellation();
        // The command keeps this registration and its child startup state through settlement.
        Memory.Charge(512);
        PrepareOwnedDescriptors(2);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_cancellationToken);
        var substitution = new ProcessSubstitution(_processSubstitutions, lifetime);
        try
        {
            var result = await CreateReadablePipeOperation.AsTask(PublishOperation, lifetime.Token).ConfigureAwait(false);
            if (result.Descriptors is not { } pipe)
            {
                CheckCancellation();
                SetExpansionError(1);
                await ReportOperationErrorAsync(result.Error.GetValueOrDefault()).ConfigureAwait(false);
                return ShellValue.Empty;
            }

            substitution.Pipe = pipe;
            TrackOwnedDescriptor(pipe.Read);
            TrackOwnedDescriptor(pipe.Write);
            _processSubstitutions = substitution;
            CheckCancellation();

            var script = body is CommandSubstitutionSyntax.Parsed { Failure: SubstitutionSyntaxFailure.None, PreserveAdjacentOpening: false } parsed
                ? parsed.Script
                : new ParsedScript([new ScriptCommand(body.Source)]);
            var child = CreateSubstitution(scope, script, pipe.Write, hereDocumentWarningLine: 0,
                finalInput: null, renderedCapture: null, forkKind: ShellForkKind.ProcessSubstitution);
            substitution.Child = child;
            substitution.Completion = await StartReadablePipeProducerOperation.AsTask(PublishOperation,
                new PipelineEvaluationStage(child, [pipe.Write]), lifetime.Token).ConfigureAwait(false);
            MarkDescriptorCleanupCompleted(pipe.Write);
            CheckCancellation();

            var path = result.Path?.Path ?? throw new InvalidOperationException("A readable pipe requires a path.");
            Memory.Charge(checked(32L + Utf8Text.StrictUtf8.GetByteCount(path)));
            return ShellValue.FromText(path);
        }
        finally
        {
            if (!ReferenceEquals(_processSubstitutions, substitution))
                lifetime.Dispose();
        }
    }

    private async Task<OperationError?> FinishProcessSubstitutionsAsync(ProcessSubstitution? previous, bool operationFailed)
    {
        var first = _processSubstitutions;
        _processSubstitutions = previous;
        ExceptionDispatchInfo? failure = null;
        OperationError? closeError = null;

        // Retire every read path before joining producers. An unread producer may be blocked.
        for (var item = first; item != previous && item != null; item = item.Previous)
        {
            if (item.Completion is { IsCompleted: false })
                item.Stopping = item.Lifetime.CancelAsync();
            await CloseAsync(item.Pipe.Read).ConfigureAwait(false);
            if (item.Completion == null)
                await CloseAsync(item.Pipe.Write).ConfigureAwait(false);
        }

        for (var item = first; item != previous && item != null; item = item.Previous)
        {
            try
            {
                if (item.Completion is { } completion)
                    await completion.ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (error.CancellationToken == item.Lifetime.Token) { }
            catch (Exception error) { RecordFailure(error); }

            try { await item.Stopping.ConfigureAwait(false); }
            catch (Exception error) { RecordFailure(error); }
            finally { item.Lifetime.Dispose(); }

            if (item.Child is not { } child)
                continue;
            try
            {
                if (await child.TransferDescriptorCleanupToAsync(this).ConfigureAwait(false) is { } refusal)
                    RecordFailure(refusal);
            }
            catch (Exception error) { RecordFailure(error); }
            finally { child.ReleaseFunctions(); }
        }

        if (operationFailed)
            return null;
        failure?.Throw();
        return closeError;

        async Task CloseAsync(FileDescriptor descriptor)
        {
            try
            {
                var error = await CloseOwnedDescriptorAsync(descriptor).ConfigureAwait(false);
                closeError ??= error;
            }
            catch (Exception error) { RecordFailure(error); }
        }

        void RecordFailure(Exception error) => failure ??= ExceptionDispatchInfo.Capture(error);
    }

    private sealed class ProcessSubstitution(ProcessSubstitution? previous, CancellationTokenSource lifetime)
    {
        internal ProcessSubstitution? Previous { get; } = previous;
        internal CancellationTokenSource Lifetime { get; } = lifetime;
        internal PipeDescriptors Pipe { get; set; }
        internal Evaluation? Child { get; set; }
        internal Task<int>? Completion { get; set; }
        internal Task Stopping { get; set; } = Task.CompletedTask;
    }
}
