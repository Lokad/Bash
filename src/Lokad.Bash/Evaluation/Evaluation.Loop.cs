using System.Threading.Tasks;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    /// <summary>
    /// Evaluates while/until loops with proper flow-control handling.
    /// </summary>
    private ValueTask<EvaluationResult> EvaluateLoopAsync(
        LoopKind kind,
        ICommand condition,
        ICommand body,
        in ScopedEvaluation scope,
        bool negated)
    {
        var loopContext = scope.Context.WithLoopDepth(scope.Context.LoopDepth + 1);
        var conditionScope = scope with { Context = loopContext.WithErrexitIgnored() };
        var bodyScope = scope with { Context = loopContext };
        var conditionLocation = PrepareLoopCommandLocation(condition, ref conditionScope);
        var bodyLocation = PrepareLoopCommandLocation(body, ref bodyScope);
        return EvaluateLoopIterationsAsync(kind, condition, body, conditionScope, bodyScope,
            conditionLocation, bodyLocation, negated);
    }

    private async ValueTask<EvaluationResult> EvaluateLoopIterationsAsync(
        LoopKind kind,
        ICommand condition,
        ICommand body,
        ScopedEvaluation conditionScope,
        ScopedEvaluation bodyScope,
        CommandLocationSelection conditionLocation,
        CommandLocationSelection bodyLocation,
        bool negated)
    {
        var lastBodyResult = EvaluationResult.FromExitCode(0);

        while (true)
        {
            CheckCancellation();
            var conditionResult = await EvaluateCommandAsync(condition, conditionScope, negated: false, conditionLocation)
                .ConfigureAwait(false);
            if (conditionResult.Flow is FlowControlKind.Return or FlowControlKind.Exit)
                return ApplyNegation(conditionResult, negated);

            var shouldRun = kind == LoopKind.While
                ? conditionResult.ExitCode == 0
                : conditionResult.ExitCode != 0;
            if (conditionResult.Flow is FlowControlKind.Break or FlowControlKind.Continue)
            {
                // A failed gate retains the previous body status. If the gate admits
                // the body, pending flow skips it and leaves the tested condition status.
                var settled = shouldRun ? conditionResult.ConsumeLoopFlow().WithTestedStatus(true) : lastBodyResult;
                var flow = conditionResult.WithExitCode(settled.ExitCode).WithTestedStatus(settled.TestedStatus);
                if (flow.TryPropagateLoopFlow(out var outward))
                    return ApplyNegation(outward, negated);
                if (!shouldRun || flow.Flow == FlowControlKind.Break)
                    return FinalizeResult(settled, negated);

                lastBodyResult = settled;
                continue;
            }
            if (!shouldRun)
            {
                return FinalizeResult(lastBodyResult, negated);
            }

            var bodyResult = await EvaluateCommandAsync(body, bodyScope, negated: false, bodyLocation).ConfigureAwait(false);
            if (TryFinishLoopBody(bodyResult, negated, out lastBodyResult))
                return lastBodyResult;
        }
    }

    // On continuation, the result becomes the loop's last body status.
    private bool TryFinishLoopBody(EvaluationResult body, bool negated, out EvaluationResult result)
    {
        if (body.TryPropagateLoopFlow(out var outward))
        {
            result = ApplyNegation(outward, negated);
            return true;
        }

        result = body.ConsumeLoopFlow();
        if (body.Flow != FlowControlKind.Break)
            return false;

        result = FinalizeResult(result, negated);
        return true;
    }

    private CommandLocationSelection PrepareLoopCommandLocation(ICommand command, ref ScopedEvaluation scope)
    {
        var coordinates = scope.Context.Coordinates;
        if (_pipelineStageSource != null || command is not (ArithmeticCommand or ConditionalCommand or ListCommand or SimpleCommand))
            return CommandLocationSelection.Resolve;
        if (coordinates.Locations is not { } locations)
            return CommandLocationSelection.Missing;
        if (!locations.GetReadDiagnostics(command).IsEmpty)
            return CommandLocationSelection.Resolve;

        // A loop repeats the same source coordinates. The reached command still selects
        // the live function brace line and restores LINENO at its own boundary.
        var hasLocation = locations.TryGet(command, out var location);
        if (hasLocation)
        {
            if (coordinates.FunctionBraceBeforeUnit == null && command is not ListCommand)
                coordinates = SelectPreparedUnitReadLine(coordinates, location);
            coordinates = coordinates.At(command, location);
        }
        scope = scope with { Context = scope.Context.WithCoordinates(coordinates) };
        return hasLocation ? CommandLocationSelection.Located : CommandLocationSelection.Missing;
    }
}
