using System.Diagnostics.CodeAnalysis;

namespace Lokad.Bash.Evaluation;

/// <summary>Whether a reached reference needs its current value or only an assignment destination.</summary>
internal enum ArithmeticReferenceUse
{
    Read,
    Assign,
}

/// <summary>
/// A selected arithmetic location and value, or a binding failure. Selection may perform shell effects.
/// Read bindings must not reject a later readonly write before its right-hand side has executed.
/// </summary>
internal readonly struct ArithmeticBinding<TTarget>
{
    // Use the existing reference slot for the selection marker or the failure.
    private static readonly object SelectedState = new();
    private readonly object? _state;
    private readonly Bound _binding;

    internal ArithmeticBinding(TTarget target, long value)
    {
        if (target is null)
            throw new ArgumentNullException(nameof(target));

        _binding = new Bound(target, value);
        _state = SelectedState;
    }

    internal ArithmeticBinding(ArithmeticError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        _state = error;
    }

    internal bool TryGetSelection(out Bound selected, [NotNullWhen(false)] out ArithmeticError? error)
    {
        if (ReferenceEquals(_state, SelectedState))
        {
            selected = _binding;
            error = null;
            return true;
        }

        if (_state is not ArithmeticError failure)
            throw new InvalidOperationException("The arithmetic binding has not selected a target or reported a failure.");

        selected = default;
        error = failure;
        return false;
    }

    internal readonly record struct Bound(TTarget Target, long Value);
}

/// <summary>A completed arithmetic value or a failure with no usable numeric result.</summary>
internal readonly record struct ArithmeticResult(long Value, ArithmeticError? Error);
