using System;
using System.Collections.Generic;
using System.Threading;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Formatting;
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
    internal ShellValue? LiteralTail { get; private set; }
    internal IReadOnlyList<ShellValue>? LiteralFunctionArguments { get; private set; }
    internal bool HasLiteralPositionalArguments { get; private set; }
    internal IReadOnlyList<ShellValue>? LiteralPositionalArguments { get; private set; }
    internal bool HasPreparedPrintfArguments { get; private set; }

    internal void Prepare(MemoryCapacity? memory)
    {
        this[0].PrepareBuiltin();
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
                    LiteralTail = operand;
                else if (Count - 1 <= InlinePrintfArgumentCapacity
                    && format.Bytes.Span is not [(byte)'-', ..])
                    HasPreparedPrintfArguments = CanPreparePrintfArguments();
            }
            return;
        }
        if (Count == 1 || kind is not (BuiltinKind.Colon or BuiltinKind.True or BuiltinKind.False or BuiltinKind.Set))
            return;

        var last = ShellValue.Empty;
        for (var index = 1; index < Count; index++)
        {
            if (!TryReadLiteral(index, out var value))
                return;
            if (kind == BuiltinKind.Set && index == 1 && !value.Bytes.Span.SequenceEqual("--"u8))
                return;
            last = value;
        }
        if (builtin?.Kind == BuiltinKind.Set)
        {
            HasLiteralPositionalArguments = true;
            if (Count - 2 <= LiteralPositionalArgumentCapacity)
            {
                memory?.Grow(MemoryCapacity.ArrayBackingBytes<ShellValue>(Count));
                var operands = new ShellValue[Count];
                CopyLiteralPositionalArguments(operands, builtin.NameValue, CancellationToken.None);
                LiteralPositionalArguments = operands;
            }
        }
        else
            LiteralTail = last;

        bool CanPreparePrintfArguments()
        {
            // These operands need no syntax recovery, pathname lookup or effectful expansion.
            for (var index = 2; index < Count; index++)
                if (!TryReadLiteral(index, out _) && !WordExpansion.TryGetStandaloneQuotedName(this[index], out _, out _))
                    return false;
            return true;
        }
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
        for (var index = 1; index < Count; index++)
            if (!TryReadLiteral(index, out _))
                return null;

        memory?.Grow(MemoryCapacity.ArrayBackingBytes<ShellValue>(count));
        var arguments = new ShellValue[count];
        for (var index = 0; index < count; index++)
            _ = TryReadLiteral(index + 1, out arguments[index]);
        return arguments;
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
