using System.Reflection;
using Lokad.Bash.Evaluation;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

internal static class EvaluationInspection
{
    private static readonly FieldInfo StateField =
        typeof(Eval).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("The evaluation state field is missing.");

    internal static EvaluationState State(Eval evaluation) =>
        (EvaluationState?)StateField.GetValue(evaluation)
        ?? throw new InvalidOperationException("The evaluation state is missing.");
}
