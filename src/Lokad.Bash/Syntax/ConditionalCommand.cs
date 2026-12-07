namespace Lokad.Bash.Syntax;

/// <summary>
/// Represents a conditional command of the form [[ expression ]].
/// </summary>
public sealed class ConditionalCommand : ICommand
{
    /// <summary>Parses the conditional structure, preserving word syntax for later expansion.</summary>
    public ConditionalCommand(ShellSource expression)
    {
        Expression = expression;
        if (!ConditionalParser.TryParse(expression, out var condition, out var spelling, out var error))
            throw error.ToException();
        Condition = condition;
        Spelling = spelling;
    }

    internal ConditionalCommand(ShellSource expression, ConditionalExpression condition, SourceSpelling spelling)
    {
        Expression = expression;
        Condition = condition;
        Spelling = spelling;
    }

    /// <summary>The unexpanded spelling of the conditional expression.</summary>
    /// <remarks>
    /// Direct construction retains the supplied spelling. Script parsing trims space, tab, and LF at both
    /// boundaries and omits continuations and comments recognized by the conditional reader.
    /// </remarks>
    public ShellSource Expression { get; }
    /// <summary>Canonical conditional syntax for definition display and export.</summary>
    internal SourceSpelling Spelling { get; }
    internal ConditionalExpression Condition { get; }
}
