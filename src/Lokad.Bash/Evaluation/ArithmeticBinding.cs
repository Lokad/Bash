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
    private readonly Bound _binding;

    internal ArithmeticBinding(TTarget target, long value) : this(new Bound(target, value)) { }

    private ArithmeticBinding(Bound binding) => _binding = binding;

    internal ArithmeticBinding(ArithmeticError error) => Error = error;

    internal Bound? Selected => Error == null ? _binding : null;
    internal ArithmeticError? Error { get; }

    internal readonly record struct Bound(TTarget Target, long Value);

    public static implicit operator ArithmeticBinding<TTarget>(Bound binding) => new(binding);
}

/// <summary>A completed arithmetic value or a failure with no usable numeric result.</summary>
internal readonly record struct ArithmeticResult(long Value, ArithmeticError? Error);
