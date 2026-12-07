using System;
using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>A variable name with an optional, unexpanded array selector.</summary>
internal readonly record struct VariableReference
{
    private VariableReference(BindingName name, VariableReferenceKind kind, ShellSource subscript)
    {
        Name = name;
        Kind = kind;
        Subscript = subscript;
    }

    public BindingName Name { get; }
    public VariableReferenceKind Kind { get; }

    /// <summary>Retains quotes and escapes until the destination array kind is known.</summary>
    public ShellSource Subscript { get; }

    public bool IsAggregate => Kind is VariableReferenceKind.At or VariableReferenceKind.Star;

    /// <summary>Recognizes the unquoted name and optional selector inside a descriptor prefix.</summary>
    internal static bool TryReadDescriptorTarget(ShellScanContext context, ShellSource word,
        out ShellSource spelling, out bool hasSelector)
    {
        spelling = default;
        hasSelector = false;
        var bytes = word.AsSpan();
        if (bytes.Length < 3 || bytes[0] != (byte)'{')
            return false;
        var closingBrace = bytes.Length - 1;
        while (closingBrace >= 2 && bytes[closingBrace] == (byte)'\n' && bytes[closingBrace - 1] == (byte)'\\')
            closingBrace -= 2;
        if (closingBrace < 2 || bytes[closingBrace] != (byte)'}')
            return false;
        var start = ShellSourceCursor.SkipLineContinuations(bytes, 1);
        var end = ShellSourceCursor.ReadIdentifierEnd(bytes, start);
        if (end == start)
            return false;
        if (end == closingBrace)
        {
            spelling = word.Slice(start, end - start);
            return true;
        }
        if (bytes[end] != (byte)'['
            || !ArraySubscriptScanner.TryScanWord(context, word, end, closingBrace, out var close)
            || ShellSourceCursor.SkipLineContinuations(bytes, end + 1) == close
            || ShellSourceCursor.SkipLineContinuations(bytes, close + 1) != closingBrace)
            return false;
        spelling = word.Slice(start, close + 1 - start);
        hasSelector = true;
        return true;
    }

    /// <summary>Creates a reference to an already selected binding, including literal local names.</summary>
    public static VariableReference ForName(BindingName name) => new(name, VariableReferenceKind.Name, ShellSource.Empty);

    /// <summary>Admits and decodes a whole identifier that the caller has already validated.</summary>
    internal static VariableReference ForValidatedName(ShellSource name, MemoryCapacity? memory) =>
        ForName(MaterializeName(name, memory));

    internal ShellValue ToValue(EvaluationMemory? memory)
    {
        var nameLength = Name.ByteLength;
        var length = nameLength + (Kind == VariableReferenceKind.Name ? 0L : Subscript.Length + 2L);
        if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();
        memory?.Charge(checked(4L * (Kind == VariableReferenceKind.Name ? nameLength : nameLength + length)));
        var name = Name.ToValue();
        return Kind == VariableReferenceKind.Name ? name
            : ShellValue.FromBytes(ByteMemoryBuilder.CreateUnaccounted((int)length)
                .Append(name.Bytes).Append((byte)'[').Append(Subscript.Bytes).Append((byte)']').ToMemory());
    }

    /// <summary>Recognizes a whole reference without expanding or flattening its selector.</summary>
    internal static bool TryParse(ShellSource text, EvaluationMemory? memory, out VariableReference reference)
        => TryParseSource(text, memory?.Workspace, out reference);

    /// <summary>Recognizes a storable nameref target without expanding its selector.</summary>
    internal static bool TryParseNamerefTarget(ShellValue value, EvaluationMemory? memory, out VariableReference reference) =>
        TryParseSource(ShellSource.FromBytes(value.Bytes), memory?.Workspace, recognizeAnsiC: true,
            literalAssociativeVariables: null, out reference, requireNonemptySelector: true);

    internal static bool TryParseSource(ShellSource text, MemoryCapacity? memory, out VariableReference reference) =>
        TryParseSource(text, memory, recognizeAnsiC: true, literalAssociativeVariables: null, out reference);

    internal static bool TryParseExpandedOperand(ShellSource text, MemoryCapacity memory, out VariableReference reference) =>
        TryParseSource(text, memory, recognizeAnsiC: false, literalAssociativeVariables: null, out reference);

    /// <summary>Recognizes an expanded builtin operand with a nonempty selector when brackets are present.</summary>
    internal static bool TryParseBuiltinOperand(ShellSource text, MemoryCapacity memory, Variables? literalAssociativeVariables,
        out VariableReference reference) =>
        TryParseSource(text, memory, recognizeAnsiC: true, literalAssociativeVariables, out reference,
            requireNonemptySelector: true);

    /// <summary>Checks the syntax without retaining a binding name.</summary>
    internal static bool IsReferenceSpelling(ShellSource text, MemoryCapacity? memory) =>
        TryReadNameSpelling(text, out var name)
        && (name.Length == text.Length || TryReadSelector(text, name, memory, recognizeAnsiC: true,
            literalAssociativeVariables: null, requireNonemptySelector: false, out _));

    private static bool TryParseSource(ShellSource text, MemoryCapacity? memory, bool recognizeAnsiC,
        Variables? literalAssociativeVariables, out VariableReference reference, bool requireNonemptySelector = false)
    {
        reference = default;
        if (!TryReadNameSpelling(text, out var name))
            return false;

        if (name.Length == text.Length)
        {
            reference = ForValidatedName(name, memory);
            return true;
        }

        if (!TryReadSelector(text, name, memory, recognizeAnsiC, literalAssociativeVariables, requireNonemptySelector,
            out var selectedName))
            return false;

        reference = ForElement(selectedName ?? MaterializeName(name, memory),
            text.Slice(name.Length + 1, text.Length - name.Length - 2));
        return true;
    }

    private static bool TryReadNameSpelling(ShellSource text, out ShellSource name)
    {
        var opening = text.AsSpan().IndexOf((byte)'[');
        name = opening < 0 ? text : text.Slice(0, opening);
        return VariableNames.IsValidVariableName(name.AsSpan());
    }

    private static bool TryReadSelector(ShellSource text, ShellSource name, MemoryCapacity? memory, bool recognizeAnsiC,
        Variables? literalAssociativeVariables, bool requireNonemptySelector, out BindingName? selectedName)
    {
        selectedName = null;
        var opening = name.Length;
        var selector = text.AsSpan()[opening..];
        if (requireNonemptySelector && selector.SequenceEqual("[]"u8))
            return false;

        // A bare identifier or aggregate marker needs no nested delimiter scan or live binding lookup.
        if (selector.Length > 2 && selector[^1] == (byte)']'
            && (selector.Length == 3 && ArraySubscriptScanner.StartsWithLiteralAggregate(selector)
                || VariableNames.IsValidVariableName(selector[1..^1])))
            return true;

        if (literalAssociativeVariables != null)
            selectedName = MaterializeName(name, memory);
        var literal = selectedName is { } selected && literalAssociativeVariables?.ResolvesAssociativeArray(selected) == true;
        var complete = literal
            ? ArraySubscriptScanner.TryScanLiteral(text, opening, out var closing)
            : ArraySubscriptScanner.TryScan(new ShellScanContext { SyntaxMemory = memory }, text, opening, recognizeAnsiC, out closing);
        return complete && closing == text.Length - 1;
    }

    private static BindingName MaterializeName(ShellSource name, MemoryCapacity? memory)
    {
        memory?.Grow(4L * name.Length);
        return name.ToUtf8String();
    }

    /// <summary>Creates a selector from an already separated name and subscript.</summary>
    public static VariableReference ForElement(BindingName name, ShellSource subscript) =>
        new(name, subscript.AsSpan() switch
        {
            [(byte)'@'] => VariableReferenceKind.At,
            [(byte)'*'] => VariableReferenceKind.Star,
            _ => VariableReferenceKind.Element,
        }, subscript);
}

internal enum VariableReferenceKind
{
    Name,
    Element,
    At,
    Star,
}
