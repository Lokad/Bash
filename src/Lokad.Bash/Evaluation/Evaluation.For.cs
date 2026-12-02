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
                frame.ExpandingForItemList = null;
                frame.ExpandingForItemPositionalBytes = 0;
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
            if (Tracing)
            {
                await TraceForAsync(forCommand, scope).ConfigureAwait(false);
                if (_state.HasPendingExpansionError)
                    return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated).ConfigureAwait(false);
            }
            _state.SelectBashCommand(forCommand, scope.Context.SourceMemory);
            var item = items[index];
            if (index + 1 == items.Count)
                RetireItems(ref items, Memory.Workspace);
            _state.PreparationDiagnosticName = default;
            var assignment = scope.Variables.AssignForIteration(name, item, Memory, integerEvaluated: false);
            if (assignment == ForAssignmentResult.NeedsIntegerEvaluation)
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
                RetireItems(ref items, Memory.Workspace);
                return await RejectIdentifierAsync(ReportInvalidAssignmentIdentifierAsync(ShellValue.Empty, item, scope)).ConfigureAwait(false);
            }
            if (assignment is ForAssignmentResult.EmptyTarget or ForAssignmentResult.IncompatibleAttributes)
                return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated).ConfigureAwait(false);
            if (assignment == ForAssignmentResult.Readonly)
            {
                RetireItems(ref items, Memory.Workspace);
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

        static void RetireItems(ref List<ShellValue>? items, MemoryCapacity workspace)
        {
            if (items == null)
                return;

            // The selected value survives independently of the list's backing.
            var capacity = items.Capacity;
            items = null;
            RefundForItemBacking(workspace, capacity, positionalBytes: 0);
            workspace.TrimExcess();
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
        RefundForItemBacking(workspace, capacity, command.ExpandingForItemPositionalBytes);
        workspace.TrimExcessAtHandoff();
        command.ExpandingForItemPositionalBytes = 0;
    }

    private static void RefundForItemBacking(MemoryCapacity workspace, int capacity, long positionalBytes) =>
        workspace.Resize(workspace.Bytes - MemoryCapacity.ArrayBackingBytes<ShellValue>(capacity) - positionalBytes);
}
