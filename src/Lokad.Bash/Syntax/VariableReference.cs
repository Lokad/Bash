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
    public static bool TryParse(string text, out VariableReference reference)
        => TryParse(text, memory: null, out reference);

    internal static bool TryParse(string text, EvaluationMemory? memory, out VariableReference reference)
    {
        if (!text.Contains('['))
        {
            reference = default;
            if (!VariableNames.IsValidVariableName(text.AsSpan()))
                return false;
            reference = new VariableReference(text, VariableReferenceKind.Name, ShellSource.Empty);
            return true;
        }
        memory?.Charge(checked(4L * (System.Text.Encoding.UTF8.GetByteCount(text))));
        return TryParse(ShellSource.FromText(text), memory, out reference);
    }

    public static bool TryParse(ShellSource text, out VariableReference reference)
        => TryParse(text, memory: null, out reference);

    internal static bool TryParse(ShellSource text, EvaluationMemory? memory, out VariableReference reference)
        => TryParseSource(text, memory?.Workspace, out reference);

    /// <summary>Recognizes a storable nameref target without expanding its selector.</summary>
    internal static bool TryParseNamerefTarget(ShellValue value, EvaluationMemory? memory, out VariableReference reference) =>
        TryParse(ShellSource.FromBytes(value.Bytes), memory, out reference)
        && reference is not { Kind: VariableReferenceKind.Element, Subscript.IsEmpty: true };

    internal static bool TryParseSource(ShellSource text, MemoryCapacity? memory, out VariableReference reference) =>
        TryParseSource(text, memory, recognizeAnsiC: true, literalAssociativeVariables: null, out reference);

    internal static bool TryParseExpandedOperand(ShellSource text, MemoryCapacity memory, out VariableReference reference) =>
        TryParseSource(text, memory, recognizeAnsiC: false, literalAssociativeVariables: null, out reference);

    internal static bool TryParseBuiltinOperand(ShellSource text, MemoryCapacity memory, Variables? literalAssociativeVariables,
        out VariableReference reference) =>
        TryParseSource(text, memory, recognizeAnsiC: true, literalAssociativeVariables, out reference);

    private static bool TryParseSource(ShellSource text, MemoryCapacity? memory, bool recognizeAnsiC,
        Variables? literalAssociativeVariables, out VariableReference reference)
    {
        reference = default;
        var opening = text.AsSpan().IndexOf((byte)'[');
        memory?.Grow(checked(4L * (opening < 0 ? text.Length : opening)));
        if (opening < 0)
        {
            if (!VariableNames.IsValidVariableName(text.AsSpan()))
                return false;

            reference = new VariableReference(text.ToUtf8String(), VariableReferenceKind.Name, ShellSource.Empty);
            return true;
        }

        var nameSource = text.Slice(0, opening);
        if (!VariableNames.IsValidVariableName(nameSource.AsSpan()))
            return false;

        BindingName? name = null;
        if (literalAssociativeVariables != null)
            name = (BindingName)nameSource.ToUtf8String();
        var literal = name is { } selected && literalAssociativeVariables?.ResolvesAssociativeArray(selected) == true;
        var complete = literal
            ? ArraySubscriptScanner.TryScanLiteral(text, opening, out var closing)
            : ArraySubscriptScanner.TryScan(new ShellScanContext { SyntaxMemory = memory }, text, opening, recognizeAnsiC, out closing);
        if (!complete || closing != text.Length - 1)
            return false;
        var subscript = text.Slice(opening + 1, closing - opening - 1);
        reference = ForElement(name ?? nameSource.ToUtf8String(), subscript);
        return true;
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
