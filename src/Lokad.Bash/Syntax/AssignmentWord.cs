using System.Collections.Generic;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>
/// Represents a variable assignment word in a simple command.
/// </summary>
public readonly struct AssignmentWord
{
    /// <summary> Stores an empty word used when representing compound array assignments. </summary>
    private static readonly Word EmptyWord = new([]);

    /// <summary>Creates a scalar or element assignment with an unexpanded RHS.</summary>
    public AssignmentWord(ShellSource target, Word value, AssignmentOperator operation)
        : this(target, value, operation, preparedBareElement: null) { }

    private AssignmentWord(ShellSource target, Word value, AssignmentOperator operation,
        PreparedBareElement? preparedBareElement, string? preparedScalarName = null)
    {
        Target = target;
        Value = value;
        Operator = operation;
        ArrayValues = null;
        BareElement = preparedBareElement;
        PreparedScalarName = preparedScalarName;
    }

    /// <summary>Creates a compound assignment. The caller must not mutate the item list.</summary>
    public AssignmentWord(ShellSource target, IReadOnlyList<CompoundArrayItem> arrayValues, AssignmentOperator operation)
    {
        Target = target;
        Value = EmptyWord;
        Operator = operation;
        ArrayValues = arrayValues;
    }

    internal sealed record PreparedBareElement(VariableReference Reference, ArithmeticOperand Index);

    internal PreparedBareElement? BareElement { get; }
    internal string? PreparedScalarName { get; }

    internal static AssignmentWord FromParsedElement(ShellSource target, int nameLength, Word value,
        AssignmentOperator operation, MemoryCapacity? memory)
    {
        var subscript = target.Slice(nameLength + 1, target.Length - nameLength - 2);
        var plainName = VariableNames.IsValidVariableName(subscript.AsSpan());
        var binary = plainName ? null : ArithmeticEvaluation.LexicalSyntax.TryPrepareIndexBinary(subscript, memory);
        if (!plainName && binary == null)
            return new AssignmentWord(target, value, operation);

        // The name and operand belong to the immutable assignment syntax.
        memory?.Grow(checked(256L + 4L * nameLength));
        var reference = VariableReference.ForElement(target.Slice(0, nameLength).ToUtf8String(), subscript);
        var index = ArithmeticOperand.FromSyntax(subscript, binary ?? new ArithmeticEvaluation.LexicalSyntax(subscript, memory));
        return new AssignmentWord(target, value, operation, new PreparedBareElement(reference, index));
    }

    /// <summary>Splits an authored scalar assignment without interpreting quoted or expanded names.</summary>
    internal static bool TrySplitScalar(Word word, MemoryCapacity? memory, out AssignmentWord assignment)
    {
        assignment = default;
        // The tokenizer keeps the leading unquoted run in one part, including across backslash-LF.
        if (word.Parts is not [SourceWordPart { Kind: WordPartKind.Unquoted } part, ..])
            return false;
        var source = part.Source;
        var equals = source.AsSpan().IndexOf((byte)'=');
        if (equals < 0)
            return false;

        var append = equals > 0 && source[equals - 1] == (byte)'+';
        var name = source.AsSpan(0, append ? equals - 1 : equals);
        if (!VariableNames.IsValidVariableName(name))
            return false;

        // Keep the retained name independent of the original assignment word's value bytes.
        memory?.Grow(checked(MemoryCapacity.ArrayBackingBytes<byte>(name.Length) + 24L + 2L * name.Length));
        var target = ShellSource.FromBytes(name.ToArray());
        var operation = append ? AssignmentOperator.Append : AssignmentOperator.Replace;
        assignment = new AssignmentWord(target, word.AfterSourcePrefix(part, equals + 1, memory), operation,
            preparedBareElement: null, preparedScalarName: target.ToUtf8String());
        return true;
    }

    /// <summary>Finds assignment punctuation outside selectors without validating or expanding the target.</summary>
    internal static bool TrySplitOperand(
        ShellSource source, MemoryCapacity? memory,
        out ShellSource target, out ShellSource value, out AssignmentOperator operation)
    {
        for (var index = 0; index < source.Length; index++)
        {
            if (source[index] == (byte)'[')
            {
                if (!ArraySubscriptScanner.TryScan(new ShellScanContext { SyntaxMemory = memory }, source, index, out var closing))
                    break;
                index = closing;
                continue;
            }
            if (source[index] != (byte)'=') continue;

            var append = index > 0 && source[index - 1] == (byte)'+';
            target = source.Slice(0, append ? index - 1 : index);
            value = source.Slice(index + 1);
            operation = append ? AssignmentOperator.Append : AssignmentOperator.Replace;
            return true;
        }
        target = source;
        value = ShellSource.Empty;
        operation = AssignmentOperator.Replace;
        return false;
    }

    /// <summary>
    /// Gets the unexpanded variable name and optional selector.
    /// </summary>
    public ShellSource Target { get; }

    /// <summary>
    /// Gets the value word.
    /// </summary>
    public Word Value { get; }

    /// <summary>Gets whether to replace or append to the selected value.</summary>
    public AssignmentOperator Operator { get; }

    /// <summary>
    /// Gets the compound array values, if any.
    /// </summary>
    public IReadOnlyList<CompoundArrayItem>? ArrayValues { get; }

    /// <summary>
    /// Gets whether this assignment is a compound array assignment.
    /// </summary>
    public bool IsCompoundArrayAssignment => ArrayValues != null;
}

/// <summary>The operation written in an assignment.</summary>
public enum AssignmentOperator
{
    Replace,
    Append,
}

/// <summary>Retains the whole word for pair-form arrays and any syntactic element assignment.</summary>
public sealed record CompoundArrayItem(Word Word, CompoundArrayElement? Element);

/// <summary>Retains selector source until the destination array kind is known.</summary>
public sealed record CompoundArrayElement(ShellSource Subscript, Word Value, AssignmentOperator Operator);
