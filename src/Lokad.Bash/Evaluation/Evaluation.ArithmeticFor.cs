using System.Threading.Tasks;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    /// <summary>
    /// Evaluates an arithmetic for loop by running init, checking the condition, executing the body, and applying updates.
    /// </summary>
    /// <param name="arithmeticForCommand">The arithmetic for command to execute.</param>
    /// <param name="scope">The active bindings and lexical evaluation context.</param>
    /// <param name="negated">Whether to negate the final exit status.</param>
    /// <returns>The evaluation result, including flow control and exit status.</returns>
    private async ValueTask<EvaluationResult> EvaluateArithmeticForAsync(
        ArithmeticForCommand arithmeticForCommand,
        ScopedEvaluation scope,
        bool negated)
    {
        var initExpression = arithmeticForCommand.Initialization;
        var conditionExpression = arithmeticForCommand.Condition;
        var updateExpression = arithmeticForCommand.Update;

        _state.PreparationDiagnosticName = ArithmeticDiagnosticName;
        if (await EvaluateArithmeticForOperandAsync(initExpression, scope).ConfigureAwait(false) == null)
            return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated);

        var loopContext = scope.Context.WithLoopDepth(scope.Context.LoopDepth + 1);
        var lastBodyResult = EvaluationResult.FromExitCode(0);

        while (true)
        {
            CheckCancellation();
            // Only an omitted condition is true; an explicit arithmetic zero is false.
            if (!conditionExpression.Source.IsEmpty)
            {
                var condition = await EvaluateArithmeticForOperandAsync(conditionExpression, scope)
                    .ConfigureAwait(false);
                if (condition == null)
                    return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated);
                if (condition == 0)
                    break;
            }

            var bodyResult = await EvaluateCommandAsync(arithmeticForCommand.Body, scope with { Context = loopContext }, negated: false)
                .ConfigureAwait(false);
            if (bodyResult.TryPropagateLoopFlow(out var outward))
                return ApplyNegation(outward, negated);

            lastBodyResult = bodyResult.ConsumeLoopFlow();
            if (bodyResult.Flow == FlowControlKind.Break)
                return await FinalizeResultAsync(lastBodyResult, negated).ConfigureAwait(false);

            if (await EvaluateArithmeticForOperandAsync(updateExpression, scope).ConfigureAwait(false) == null)
                return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated);
        }

        return await FinalizeResultAsync(lastBodyResult, negated);
    }

    private ValueTask<long?> EvaluateArithmeticForOperandAsync(ArithmeticSource expression, in ScopedEvaluation scope)
    {
        // An omitted initialization or update has no arithmetic work to run.
        if (expression.Source.IsEmpty)
        {
            CheckCancellation();
            _state.PreparationDiagnosticName = ArithmeticDiagnosticName;
            return ValueTask.FromResult<long?>(scope.CanExpand ? 0 : null);
        }

        // Keep the command owner alive until the clause has finished, including suspended evaluation.
        var memory = Memory.BeginCommand(scope);
        ValueTask<long?> evaluation;
        try
        {
            evaluation = EvaluateArithmeticCommandOperandAsync(expression, scope, loopClause: true);
        }
        catch
        {
            memory.Dispose();
            throw;
        }

        if (!evaluation.IsCompletedSuccessfully)
            return AwaitArithmeticForOperandAsync(evaluation, memory);

        using (memory)
        {
            var value = evaluation.Result;
            _state.PreparationDiagnosticName = ArithmeticDiagnosticName;
            return ValueTask.FromResult(value);
        }
    }

    private async ValueTask<long?> AwaitArithmeticForOperandAsync(ValueTask<long?> evaluation, EvaluationMemory.Command memory)
    {
        using (memory)
        {
            var value = await evaluation.ConfigureAwait(false);
            _state.PreparationDiagnosticName = ArithmeticDiagnosticName;
            return value;
        }
    }
}
