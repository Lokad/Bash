using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Formatting;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>
/// Represents a simple command made of assignments, words, and redirections.
/// </summary>
/// <remarks>
/// Captures the syntactic form before any expansions are applied.
/// Callers must not mutate the lists or declaration map after construction.
/// Declaration entries retain the parsed assignment independently of the word's ordinary form;
/// a compound operand's word contains only its leading target, not serialized list syntax.
/// </remarks>
/// <param name="Assignments">The leading assignment words.</param>
/// <param name="Words">The command name and arguments.</param>
/// <param name="Redirections">The redirections associated with the command.</param>
/// <param name="DeclarationAssignments">Assignments recognized in declaration position, keyed by their word identity.</param>
public sealed record SimpleCommand(
    IReadOnlyList<AssignmentWord> Assignments,
    IReadOnlyList<Word> Words,
    IReadOnlyList<Redirection> Redirections,
    IReadOnlyDictionary<Word, AssignmentWord> DeclarationAssignments) : ICommand
{
    internal bool IsEmpty => Assignments.Count == 0 && Words.Count == 0 && Redirections.Count == 0;

    /// <summary>An empty command explicitly reached through a pipeline prefix.</summary>
    internal bool IsBarePipelinePrefix { get; init; }

    // Only ordinary words with a possible indexed assignment need the authored selector spelling.
    internal IReadOnlyDictionary<Word, ShellSource>? KeywordArraySources { get; init; }

    internal static IReadOnlyDictionary<Word, AssignmentWord> NoDeclarationAssignments { get; } =
        new Dictionary<Word, AssignmentWord>();
}

/// <summary>Parser-owned words with preparation for literal command operands.</summary>
internal sealed class PreparedSimpleCommandWords : List<Word>
{
    internal const int InlinePrintfArgumentCapacity = 8;
    private const int LiteralFunctionArgumentCapacity = 8;
    private const int LiteralPositionalArgumentCapacity = 32;

    private enum LiteralOperandKind : byte { None, PrintfOutput, SetPositionals }
    private LiteralOperandKind _literalOperandKind;

    [InlineArray(LiteralFunctionArgumentCapacity)]
    private struct LiteralFunctionArgumentsBuffer
    {
        private ShellValue _first;
    }

    [InlineArray(LiteralPositionalArgumentCapacity + 2)]
    private struct LiteralPositionalArgumentsBuffer
    {
        private ShellValue _first;
    }

    internal readonly struct PreparedPrintfOperand
    {
        internal PreparedPrintfOperand(ShellValue literal) => Spelling = literal;

        internal PreparedPrintfOperand(ShellSource name, string? preparedName)
        {
            Spelling = name.ToValue();
            VariableName = preparedName;
            IsVariable = true;
        }

        internal ShellValue Spelling { get; }
        internal string? VariableName { get; }
        internal bool IsVariable { get; }
    }

    [InlineArray(InlinePrintfArgumentCapacity)]
    private struct PrintfOperandBuffer
    {
        private PreparedPrintfOperand _first;
    }

    internal ShellValue? LiteralLastArgument { get; private set; }
    internal ShellValue? LiteralPrintfOutput => _literalOperandKind == LiteralOperandKind.PrintfOutput ? LiteralLastArgument : null;
    internal IReadOnlyList<ShellValue>? LiteralFunctionArguments { get; private set; }
    internal IReadOnlyList<ShellValue>? LiteralPrintfAssignmentArguments { get; private set; }
    internal bool HasLiteralPositionalArguments => _literalOperandKind == LiteralOperandKind.SetPositionals;
    internal IReadOnlyList<ShellValue>? LiteralPositionalArguments { get; private set; }
    internal ReadOnlyMemory<PreparedPrintfOperand> PrintfOperands { get; private set; }

    internal void Prepare((ShellSource Spelling, BuiltinRegistration? Registration)? bareBuiltin, MemoryCapacity? memory)
    {
        this[0].PrepareBuiltin(bareBuiltin);
        var builtin = this[0].PreparedBuiltin;
        var kind = builtin?.Kind;
        if (kind == null)
        {
            LiteralFunctionArguments = PrepareLiteralFunctionArguments(memory);
            return;
        }
        if (kind == BuiltinKind.Printf)
        {
            if (Count > 1 && TryReadLiteral(1, out var format))
            {
                if (Count == 3 && PrintfFormatting.IsPlainStringFormat(format)
                    && TryReadLiteral(2, out var operand) && PrintfFormatting.TryBorrowStringArgument(operand, out _))
                {
                    LiteralLastArgument = operand;
                    _literalOperandKind = LiteralOperandKind.PrintfOutput;
                }
                else if (Count - 1 <= InlinePrintfArgumentCapacity
                    && format.Bytes.Span is not [(byte)'-', ..])
                    PrintfOperands = PreparePrintfOperands(format, memory);
                else if (Count == 5 && format.Bytes.Span.SequenceEqual("-v"u8)
                    && TryReadLiteral(2, out var destination) && VariableNames.IsValidVariableName(destination.Bytes.Span)
                    && TryReadLiteral(3, out var assignmentFormat) && PrintfFormatting.IsPlainStringFormat(assignmentFormat)
                    && TryReadLiteral(4, out var value))
                {
                    memory?.Grow(MemoryCapacity.ArrayBackingBytes<ShellValue>(4));
                    LiteralPrintfAssignmentArguments = new[] { format, destination, assignmentFormat, value };
                }
            }
            return;
        }
        if (Count == 1 || kind is not (BuiltinKind.Colon or BuiltinKind.True or BuiltinKind.False or BuiltinKind.Set))
            return;

        if (builtin is { Kind: BuiltinKind.Set })
        {
            PrepareLiteralPositionalArguments(memory, builtin.NameValue);
            return;
        }

        var last = ShellValue.Empty;
        for (var index = 1; index < Count; index++)
        {
            if (!TryReadLiteral(index, out var value))
                return;
            last = value;
        }
        LiteralLastArgument = last;
    }

    private ReadOnlyMemory<PreparedPrintfOperand> PreparePrintfOperands(ShellValue format, MemoryCapacity? memory)
    {
        PrintfOperandBuffer buffer = default;
        Span<PreparedPrintfOperand> operands = buffer[..(Count - 1)];
        operands[0] = new PreparedPrintfOperand(format);
        for (var index = 1; index < operands.Length; index++)
        {
            if (TryReadLiteral(index + 1, out var value))
                operands[index] = new PreparedPrintfOperand(value);
            else if (WordExpansion.TryGetStandaloneQuotedName(this[index + 1], out var name, out var preparedName))
                operands[index] = new PreparedPrintfOperand(name, preparedName);
            else
                return default;
        }
        memory?.Grow(MemoryCapacity.ArrayBackingBytes<PreparedPrintfOperand>(operands.Length));
        return operands.ToArray();
    }

    private void PrepareLiteralPositionalArguments(MemoryCapacity? memory, ShellValue name)
    {
        if (!TryReadLiteral(1, out var separator) || !separator.Bytes.Span.SequenceEqual("--"u8))
            return;

        LiteralPositionalArgumentsBuffer buffer = default;
        Span<ShellValue> operands = Count - 2 <= LiteralPositionalArgumentCapacity ? buffer[..Count] : default;
        for (var index = 2; index < Count; index++)
        {
            if (!TryReadLiteral(index, out var value))
                return;
            if (!operands.IsEmpty)
                operands[index] = value;
        }

        if (!operands.IsEmpty)
        {
            operands[0] = name;
            operands[1] = separator;
            memory?.Grow(MemoryCapacity.ArrayBackingBytes<ShellValue>(Count));
            LiteralPositionalArguments = operands.ToArray();
        }
        _literalOperandKind = LiteralOperandKind.SetPositionals;
    }

    internal void CopyLiteralPositionalArguments(Span<ShellValue> operands, ShellValue name,
        CancellationToken cancellationToken)
    {
        operands[0] = name;
        for (var index = 1; index < operands.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadLiteral(index, out operands[index]))
                throw new InvalidOperationException("Missing prepared literal positional argument.");
        }
    }

    private ShellValue[]? PrepareLiteralFunctionArguments(MemoryCapacity? memory)
    {
        var count = Count - 1;
        if (count < 1 || count > LiteralFunctionArgumentCapacity || !TryReadLiteral(0, out _))
            return null;
        LiteralFunctionArgumentsBuffer buffer = default;
        Span<ShellValue> arguments = buffer[..count];
        for (var index = 0; index < arguments.Length; index++)
            if (!TryReadLiteral(index + 1, out arguments[index]))
                return null;

        memory?.Grow(MemoryCapacity.ArrayBackingBytes<ShellValue>(count));
        return arguments.ToArray();
    }

    internal bool TryReadLiteral(int index, out ShellValue value)
    {
        if (this[index].LiteralFields is [var field] && field.Segments is [var segment]
            && !GlobPattern.RequiresExpansion(field))
        {
            value = segment.Content;
            return true;
        }
        value = default;
        return false;
    }
}
