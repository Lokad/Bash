using System.Threading.Tasks;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    /// <summary>
    /// Evaluates if/elif/else by executing the first body whose condition succeeds.
    /// </summary>
    private async ValueTask<EvaluationResult> EvaluateIfAsync(
        IfCommand ifCommand,
        ScopedEvaluation scope,
        bool negated)
    {
        var originalIgnoreErrexit = scope.Context.ErrexitIgnored;
        scope = scope with { Context = scope.Context.WithErrexitIgnored() };
        var clauseIndex = -1;
        EvaluationResult conditionResult;
        do
        {
            var condition = clauseIndex < 0 ? ifCommand.Condition : ifCommand.ElifClauses[clauseIndex].Condition;
            conditionResult = await EvaluateCommandAsync(condition, scope, negated: false).ConfigureAwait(false);
            if (conditionResult.Flow != FlowControlKind.None)
                return ApplyNegation(conditionResult, negated);
            if (conditionResult.ExitCode == 0)
                break;
            clauseIndex++;
        }
        while (clauseIndex < ifCommand.ElifClauses.Count);

        ICommand? body;
        if (conditionResult.ExitCode != 0)
            body = ifCommand.ElseBody;
        else
            body = clauseIndex < 0 ? ifCommand.ThenBody : ifCommand.ElifClauses[clauseIndex].Body;

        // With no selected body, the if command succeeds regardless of its failed conditions.
        if (body == null)
            return ApplyNegation(EvaluationResult.FromExitCode(0), negated);

        scope = scope with { Context = scope.Context with { ErrexitIgnored = originalIgnoreErrexit } };
        var result = await EvaluateCommandAsync(body, scope, negated: false).ConfigureAwait(false);
        return ApplyNegation(result, negated);
    }
}
