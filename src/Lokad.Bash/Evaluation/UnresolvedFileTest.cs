using System;

namespace Lokad.Bash.Evaluation;

/// <summary>Shell predicate operands before path or descriptor resolution in the evaluator.</summary>
internal readonly struct UnresolvedFileTest
{
    private readonly string? _firstPath;
    private readonly string? _secondPath;
    private readonly LogicalDescriptor _terminal;

    private UnresolvedFileTest(FilePredicateKind kind, string? firstPath, string? secondPath, LogicalDescriptor terminal)
    {
        Kind = kind;
        _firstPath = firstPath;
        _secondPath = secondPath;
        _terminal = terminal;
    }

    internal FilePredicateKind Kind { get; }
    internal string UnaryPath => !Kind.HasTwoPaths && _firstPath is { } path ? path
        : throw new InvalidOperationException("Expected a unary file predicate.");
    internal (string Left, string Right) ComparedPaths => _firstPath is { } left && _secondPath is { } right ? (left, right)
        : throw new InvalidOperationException("Expected a file comparison.");

    internal bool TryGetTerminal(out LogicalDescriptor descriptor)
    {
        descriptor = _terminal;
        return Kind.IsTerminal;
    }

    // Both grammars check UTF-8 before host path resolution. The caller owns the diagnostic.
    internal static bool TryCreatePaths(FilePredicateKind kind, ShellValue first, ShellValue? second,
        EvaluationMemory? memory, out UnresolvedFileTest test, out ShellValue invalidOperand)
    {
        if (kind.IsTerminal || kind.HasTwoPaths != second.HasValue)
            throw new InvalidOperationException("The file predicate requires different operands.");

        memory?.Charge(checked(4L * (first.Bytes.Length + (long)(second?.Bytes.Length ?? 0))));
        test = default;
        if (!first.TryGetUtf8Text(out var firstPath))
        {
            invalidOperand = first;
            return false;
        }
        string? secondPath = null;
        if (second is { } other && !other.TryGetUtf8Text(out secondPath))
        {
            invalidOperand = other;
            return false;
        }
        invalidOperand = default;
        test = new(kind, firstPath, secondPath, default);
        return true;
    }

    internal static bool TryCreateTerminal(long number, out UnresolvedFileTest test)
    {
        test = default;
        if (number is < 0 or > int.MaxValue)
            return false;

        test = new(FilePredicateKind.Terminal, null, null, new LogicalDescriptor((int)number));
        return true;
    }
}
