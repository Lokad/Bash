using System;
using System.Threading;

namespace Lokad.Bash.Syntax;

/// <summary>
/// Represents a left-associative list of commands connected by a control operator.
/// </summary>
public sealed record ListCommand : ICommand
{
    private ICommand _left;
    private ListOperator _operator;
    private ICommand _right;
    private ListTraversal? _traversal;
    private bool _startsCommandUnit;
    private bool _startsReaderUnit;

    public ICommand Left { get => _left; init { _left = value; _traversal = null; } }
    public ListOperator Operator
    {
        get => _operator;
        init
        {
            if (_operator == value)
                return;
            // The original separator describes only the original operator.
            _operator = value;
            _startsCommandUnit = false;
            _startsReaderUnit = false;
            HasNewlineConnector = false;
            SeparatorSource = default;
            _traversal = null;
        }
    }
    public ICommand Right { get => _right; init { _right = value; _traversal = null; } }

    /// <summary>The right operand begins a new complete unit in a prepared root script.</summary>
    internal bool StartsCommandUnit { get => _startsCommandUnit; init { _startsCommandUnit = value; _traversal = null; } }
    /// <summary>The right operand advances the capture reader's diagnostic coordinate.</summary>
    internal bool StartsReaderUnit { get => _startsReaderUnit; init { _startsReaderUnit = value; _traversal = null; } }
    internal bool HasNewlineConnector { get; init; }
    internal Range SeparatorSource { get; init; }

    public ListCommand(ICommand Left, ListOperator Operator, ICommand Right)
    {
        _left = Left;
        _operator = Operator;
        _right = Right;
    }

    internal ListTraversal GetTraversal(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _traversal) is { } traversal)
            return traversal;
        var prepared = new ListTraversal(this, cancellationToken);
        // Concurrent readers can prepare independently; publication never waits for an evaluator.
        return Interlocked.CompareExchange(ref _traversal, prepared, null) ?? prepared;
    }

    public void Deconstruct(out ICommand Left, out ListOperator Operator, out ICommand Right) =>
        (Left, Operator, Right) = (this.Left, this.Operator, this.Right);
    public bool Equals(ListCommand? other) => CommandTreeStructure.AreEqual(this, other);
    public override int GetHashCode() => CommandTreeStructure.GetStructuralHashCode(this);
}
