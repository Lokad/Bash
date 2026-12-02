using System.Collections.Generic;
using System.Threading.Tasks;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    /// <summary>
    /// Evaluates a for-in loop by expanding items and executing the body for each value.
    /// </summary>
    private async Task<EvaluationResult> EvaluateForAsync(
        ForCommand forCommand,
        ScopedEvaluation scope,
        bool negated)
    {
        if (!forCommand.InvalidName.IsEmpty)
        {
            var coordinates = scope.Context.Coordinates;
            var line = coordinates.ExecutionLine;
            if (line == 0)
                line = coordinates.FunctionBodyLine != 0 ? coordinates.FunctionBodyLine : coordinates.Line;
            return await RejectIdentifierAsync(ReportInvalidIdentifierAsync(forCommand.InvalidName, scope, line)).ConfigureAwait(false);
        }
        BindingName name = forCommand.Name;
        if (!name.IsIdentifier)
            return await RejectIdentifierAsync(ReportInvalidIdentifierAsync(GetDiagnosticName(name), scope)).ConfigureAwait(false);

        // An explicit empty list has no words to validate or expand.
        if (forCommand.Items.Count == 0)
            return await FinalizeResultAsync(EvaluationResult.FromExitCode(0), negated).ConfigureAwait(false);

        if (!await WordExpansion.CheckWordSyntaxAsync(forCommand.Items, scope).ConfigureAwait(false))
            return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated).ConfigureAwait(false);

        List<ShellValue>? items = new();
        var frame = Memory.ActiveCommand;
        var scratchBeforeItems = frame != null && !scope.Variables.BorrowsBindings && scope.Context.GlobalPrefixes == null
            && scope.ExpansionWriteTarget == null && scope.SelectorBindings == null
            ? Memory.CaptureScratchBytes(scope) : (long?)null;
        var stagedValueBytes = 0L;
        if (frame != null)
            frame.ExpandingForItemList = items;
        try
        {
            foreach (var word in forCommand.Items)
            {
                await AppendOperandValuesAsync(word, scope, items).ConfigureAwait(false);
                if (_state.HasPendingExpansionError)
                    return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated).ConfigureAwait(false);
            }
        }
        finally
        {
            if (frame != null)
            {
                stagedValueBytes = frame.ExpandingForItemValueBytes;
                frame.ExpandingForItemList = null;
                frame.ExpandingForItemValueBytes = 0;
            }
        }

        var loopContext = scope.Context.WithLoopDepth(scope.Context.LoopDepth + 1);
        if (items.Count == 0)
        {
            return await FinalizeResultAsync(EvaluationResult.FromExitCode(0), negated);
        }

        var lastBodyResult = EvaluationResult.FromExitCode(0);
        for (var index = 0; items != null; index++)
        {
            CheckCancellation();
            var tracedIteration = Tracing;
            if (tracedIteration)
            {
                await TraceForAsync(forCommand, scope).ConfigureAwait(false);
                if (_state.HasPendingExpansionError)
                    return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated).ConfigureAwait(false);
            }
            _state.SelectBashCommand(forCommand, scope.Context.SourceMemory);
            var item = items[index];
            if (index + 1 == items.Count)
                RetireItems(ref items, Memory.Workspace, valueBytes: 0);
            _state.PreparationDiagnosticName = default;
            var assignment = scope.Variables.AssignForIteration(name, item, Memory, integerEvaluated: false);
            var evaluateInteger = assignment == ForAssignmentResult.NeedsIntegerEvaluation;
            if (evaluateInteger)
            {
                var integer = await AwaitWordExpansionAsync(
                    WordExpansion.EvaluateIntegerAssignmentAsync(item, null, scope, ShellValue.Empty).AsTask()).ConfigureAwait(false);
                if (!integer.HasValue)
                    return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated).ConfigureAwait(false);
                // Arithmetic can change the binding before the computed value is assigned.
                assignment = scope.Variables.AssignForIteration(name, integer.Value, Memory, integerEvaluated: true);
            }
            if (assignment == ForAssignmentResult.InvalidTarget)
            {
                RetireItems(ref items, Memory.Workspace, valueBytes: 0);
                return await RejectIdentifierAsync(ReportInvalidAssignmentIdentifierAsync(ShellValue.Empty, item, scope)).ConfigureAwait(false);
            }
            if (assignment is ForAssignmentResult.EmptyTarget or ForAssignmentResult.IncompatibleAttributes)
                return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated).ConfigureAwait(false);
            if (assignment == ForAssignmentResult.Readonly)
            {
                // An immediate first rejection has published no item. Tracing or integer evaluation can reuse the workspace.
                var immediate = index == 0 && !tracedIteration && !evaluateInteger;
                item = default;
                if (!immediate || scratchBeforeItems is not { } scratch || frame == null
                    || HasFunctionPrefixOwner(scope.Context.FunctionContext)
                    || !frame.TryReleaseAbandonedForItems(ref items, scratch, stagedValueBytes))
                    RetireItems(ref items, Memory.Workspace, immediate ? stagedValueBytes : 0);
                await ReportCommandDiagnosticAsync([GetDiagnosticName(name)], [ShellValue.FromText("readonly variable")], scope)
                    .ConfigureAwait(false);
                // A readonly loop assignment exits with errexit enabled, even in a tested position.
                if (_state.ErrexitEnabled)
                    return EvaluationResult.Exit(1);
                return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated).ConfigureAwait(false);
            }

            var bodyResult = await EvaluateCommandAsync(forCommand.Body, scope with { Context = loopContext }, negated: false)
                .ConfigureAwait(false);
            if (bodyResult.TryPropagateLoopFlow(out var outward))
                return ApplyNegation(outward, negated);

            lastBodyResult = bodyResult.ConsumeLoopFlow();
            if (bodyResult.Flow == FlowControlKind.Break)
                return await FinalizeResultAsync(lastBodyResult, negated).ConfigureAwait(false);
        }

        return await FinalizeResultAsync(lastBodyResult, negated);

        static bool HasFunctionPrefixOwner(FunctionContext? function)
        {
            // Saved function prefixes can own bindings outside the current retained estimate.
            for (; function != null; function = function.Enclosing)
                if (function.PrefixBindings is { PrefixNames.Count: > 0 })
                    return true;
            return false;
        }

        static void RetireItems(ref List<ShellValue>? items, MemoryCapacity workspace, long valueBytes)
        {
            if (items == null && valueBytes == 0)
                return;

            var capacity = items?.Capacity ?? 0;
            items = null;
            RefundForItemBacking(workspace, capacity, valueBytes);
            if (valueBytes == 0)
                workspace.TrimExcess();
            else
                workspace.TrimExcessAtHandoff();
        }

        async Task<EvaluationResult> RejectIdentifierAsync(Task diagnostic)
        {
            await diagnostic.ConfigureAwait(false);
            // Identifier failures end the loop without triggering errexit at the loop boundary.
            return await FinalizeResultAsync(EvaluationResult.FromExitCode(1).WithTestedStatus(true), negated)
                .ConfigureAwait(false);
        }
    }

    private void RetireStagedForItemsAfterExpansionFailure(ScopedEvaluation scope)
    {
        // Prompt expansion can restore its temporary failure and resume the enclosing operand.
        if (scope.InTracePrefix || Memory.ActiveCommand is not { ExpandingForItemList: { Capacity: > 0 } items } command)
            return;

        // The staged sequence has no consumer. The active operand and published values keep their charges.
        var capacity = items.Capacity;
        items.Clear();
        items.Capacity = 0;
        var workspace = Memory.Workspace;
        RefundForItemBacking(workspace, capacity, command.ExpandingForItemValueBytes);
        workspace.TrimExcessAtHandoff();
        command.ExpandingForItemValueBytes = 0;
    }

    private static void RefundForItemBacking(MemoryCapacity workspace, int capacity, long valueBytes) =>
        workspace.Resize(workspace.Bytes - MemoryCapacity.ArrayBackingBytes<ShellValue>(capacity) - valueBytes);
}
