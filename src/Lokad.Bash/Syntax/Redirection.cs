using System.Collections.Generic;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>
/// Represents a redirection on a simple or compound command.
/// </summary>
public sealed class Redirection
{
    private readonly int _literalSourceDescriptor = -1;

    /// <summary>
    /// Initializes a new instance of the <see cref="Redirection"/> class.
    /// </summary>
    /// <param name="kind">The redirection operator kind.</param>
    /// <param name="fileDescriptor">An optional file descriptor override.</param>
    /// <param name="target">The target word, or completed here-document body.</param>
    /// <param name="variableName">The optional variable name for descriptor allocation.</param>
    /// <param name="hereDocumentDelimiter">The delimiter of a completed here-document; null otherwise.</param>
    public Redirection(RedirectionKind kind, int? fileDescriptor, Word target, string variableName, Word? hereDocumentDelimiter)
        : this(kind, fileDescriptor, target, variableName, hereDocumentDelimiter, descriptorTarget: null, memory: null)
    {
    }

    internal Redirection(RedirectionKind kind, int? fileDescriptor, Word target, string variableName,
        Word? hereDocumentDelimiter, ShellSource? descriptorTarget, MemoryCapacity? memory)
    {
        Kind = kind;
        FileDescriptor = fileDescriptor;
        Target = target;
        VariableName = variableName;
        HereDocumentDelimiter = hereDocumentDelimiter;
        DescriptorTarget = descriptorTarget;
        DescriptorOperand = target;
        if (kind is RedirectionKind.DuplicateInput or RedirectionKind.DuplicateOutput)
        {
            DescriptorOperand = WithoutMoveSuffix(target, memory);
            _literalSourceDescriptor = ReadLiteralSourceDescriptor(target, MovesDescriptor);
        }

        static Word WithoutMoveSuffix(Word word, MemoryCapacity? memory)
        {
            if (word.Parts.Count == 0) return word;
            var last = word.Parts[^1];
            if (last.Kind is not (WordPartKind.Unquoted or WordPartKind.Escaped)) return word;
            var value = last.GetUnexpandedValue();
            if (value.Bytes.IsEmpty || value.Bytes.Span[^1] != (byte)'-') return word;
            if (word.Parts.Count == 1 && value.Bytes.Length == 1 && last.Kind == WordPartKind.Unquoted)
                return word;
            memory?.Grow(checked(128L + 32L * word.Parts.Count));
            var parts = new List<WordPart>(word.Parts.Count);
            for (var index = 0; index < word.Parts.Count - 1; index++) parts.Add(word.Parts[index]);
            if (value.Bytes.Length > 1)
                parts.Add(last is SourceWordPart source
                    ? source.Slice(0, source.Source.Length - 1, memory)
                    : WordPart.FromValue(last.Kind, ShellValue.FromBytes(value.Bytes[..^1])));
            return new Word(parts);
        }
    }

    /// <summary>
    /// Gets the redirection operator kind.
    /// </summary>
    public RedirectionKind Kind { get; }

    /// <summary>
    /// Gets the optional file descriptor that the redirection applies to.
    /// </summary>
    public int? FileDescriptor { get; }

    /// <summary>
    /// Gets the target word, or completed here-document body.
    /// </summary>
    public Word Target { get; }

    /// <summary>
    /// Gets the optional variable name used for descriptor allocation.
    /// </summary>
    public string VariableName { get; }

    /// <summary>Retains the parsed delimiter separately from the completed body in Target.</summary>
    public Word? HereDocumentDelimiter { get; }

    internal int DefaultFileDescriptor => Kind switch
    {
        RedirectionKind.Input or RedirectionKind.InputOutput or RedirectionKind.DuplicateInput
            or RedirectionKind.CloseInput or RedirectionKind.HereString or RedirectionKind.HereDocument
            or RedirectionKind.HereDocumentStripTabs => 0,
        _ => 1
    };

    internal HereDocumentDelimiterSyntax? DelimiterSyntax { get; init; }

    /// <summary>Retains the parsed ASCII name and any bracketed selector as one normalized byte range.</summary>
    internal ShellSource? DescriptorTarget { get; }

    internal ShellSource? DescriptorElement =>
        DescriptorTarget is { } spelling && spelling.Length > VariableName.Length ? spelling : null;

    internal VariableReference DescriptorVariable => DescriptorElement is { } element
        ? VariableReference.ForElement(VariableName, element.Slice(VariableName.Length + 1, element.Length - VariableName.Length - 2))
        : VariableReference.ForName(VariableName);

    internal ShellValue DescriptorVariableSpelling => DescriptorTarget?.ToValue() ?? ShellValue.FromText(VariableName);

    /// <summary>Source-final move syntax is prepared once; expanded digits followed by '-' remain ordinary words.</summary>
    internal bool MovesDescriptor => !ReferenceEquals(Target, DescriptorOperand);
    internal Word DescriptorOperand { get; }

    /// <summary>Gets the prepared numeric source of an authored duplication or move.</summary>
    internal bool TryGetLiteralDescriptor(out int descriptor)
    {
        descriptor = _literalSourceDescriptor < 0 ? 0 : _literalSourceDescriptor;
        return _literalSourceDescriptor >= 0;
    }

    private static int ReadLiteralSourceDescriptor(Word target, bool movesDescriptor)
    {
        if (!Parser.TryGetPlainUnquotedSource(target, out var source))
            return -1;
        var bytes = source.AsSpan();
        if (movesDescriptor)
            bytes = bytes[..^1];
        return !bytes.StartsWith("-"u8) && Integers.TryParseExitStatus(bytes, out var descriptor) ? descriptor : -1;
    }
}
