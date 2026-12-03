using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Syntax;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>Script-owned arithmetic syntax. Expansion and binding outcomes are never cached.</summary>
internal sealed class ArithmeticSource
{
    public ShellSource Source { get; }
    public ArithmeticEvaluation.LexicalSyntax? Syntax { get; }
    public ArithmeticOperand? DirectOperand { get; }
    internal bool IsPositionalCount { get; }
    internal ArithmeticEvaluation.NameAssignment? PositionalCountAssignment { get; }
    internal ParameterLength? LengthExpansion { get; }
    internal Word? ParameterWord { get; }
    // A later operand reader may decode authored spelling that this reader preserved.
    internal bool ExtendedQuotesDisabled { get; init; }
    internal IReadOnlyList<ShellScanContext.CaptureRead>? Captures { get; init; }

    internal sealed record ParameterLength(BindingName Name, int Start, int End, ArithmeticEvaluation.NameAssignment? Assignment);

    public ArithmeticSource(ShellSource source) : this(source, null)
    {
    }

    internal ArithmeticSource(ShellSource source, MemoryCapacity? memory)
    {
        Source = source;
        var bytes = source.AsSpan();
        if (bytes.SequenceEqual("$#"u8))
        {
            IsPositionalCount = true;
            return;
        }
        // A bracket rules out the direct operand. If it is the first marker,
        // check only its suffix for expansion that may change the arithmetic syntax.
        var markers = "[$'\"\\`"u8;
        var markerOffset = bytes.IndexOfAny(markers);
        if (markerOffset >= 0
            && (bytes[markerOffset] != (byte)'[' || bytes[(markerOffset + 1)..].ContainsAny(markers[1..])))
        {
            if (bytes[markerOffset..].StartsWith("$#"u8)
                && ArithmeticEvaluation.PrepareParameterAssignment(source, markerOffset, markerOffset + 2, memory) is { } assignment)
            {
                PositionalCountAssignment = assignment;
                return;
            }
            if (bytes[markerOffset] == (byte)'$' && HasOnlySimpleParameterReads(source, out var length))
            {
                ParameterWord = Tokenizer.ReadArithmeticWord(source, ExpansionWordSyntax.ArithmeticSource,
                    new ShellScanContext { SyntaxMemory = memory });
                // Printable source around one length expansion can be copied without quote removal.
                if (length is { } bounds && bytes.IndexOfAnyExceptInRange((byte)0x20, (byte)0x7e) < 0)
                {
                    var name = source[(bounds.Start + 3)..(bounds.End - 1)];
                    memory?.Grow(checked(96L + 4L * name.Length));
                    LengthExpansion = new ParameterLength(name.ToUtf8String(), bounds.Start, bounds.End,
                        ArithmeticEvaluation.PrepareParameterAssignment(source, bounds.Start, bounds.End, memory));
                }
            }
            return;
        }
        Syntax = new ArithmeticEvaluation.LexicalSyntax(source, memory);
        if (markerOffset < 0)
            DirectOperand = ArithmeticOperand.FromSyntax(source, Syntax);
    }

    // With no selectors, quotes, captures or edited spelling, both arithmetic readers
    // tokenize ordinary named parameters and lengths identically.
    private static bool HasOnlySimpleParameterReads(ShellSource source, out (int Start, int End)? length)
    {
        length = null;
        var bytes = source.AsSpan();
        var next = 0;
        while (next < bytes.Length)
        {
            var relative = bytes[next..].IndexOfAny("$'\"\\`[]{}~\r\n\0\u0001"u8);
            if (relative < 0)
                break;
            var start = next + relative;
            if (bytes[start] != (byte)'$'
                || !BracedParameterScanner.TryScanPlainExpansion(source, start, out var end, out var payload))
                return false;
            var name = payload.AsSpan();
            var countsCharacters = name.StartsWith("#"u8);
            if (countsCharacters)
                name = name[1..];
            if (!VariableNames.IsValidVariableName(name))
                return false;
            length = next == 0 && countsCharacters ? (start, end + 1) : null;
            next = end + 1;
        }
        return next != 0;
    }

    internal static ArithmeticSource FromScannedOperand(ShellSource source, ShellScanContext context) =>
        new(source, context.SyntaxMemory)
        {
            ExtendedQuotesDisabled = context.ExtendedQuotesDisabled,
            Captures = RetainCaptures(source, context)
        };

    internal static IReadOnlyList<ShellScanContext.CaptureRead>? RetainCaptures(ShellSource operand, ShellScanContext context)
    {
        if (!context.HasCommandSubstitutionLookahead || context.ReadsCommandString || context.ReadPromptSubstitution
            || context.LegacyOrigin == LegacySubstitutionOrigin.HereDocument)
            return null;

        List<ShellScanContext.CaptureRead>? captures = null;
        var next = 0;
        while (next < operand.Length)
        {
            var start = FunctionDefinitionFormatter.FindNextCapture(operand, context, next, readAheadOnly: false,
                CancellationToken.None, out var parsed);
            if (start < 0)
                break;
            next = start + parsed.Length;
            // The reached operand reader has its own input framing and legacy capture origin.
            if (parsed.Substitution is not CommandSubstitutionSyntax.Parsed
                { CanRenderBody: true, HasDecodedNulWord: false, AdjacentSpelling: null, Script.HasHereDocuments: false })
                continue;
            if (context.LegacyOrigin != LegacySubstitutionOrigin.Temporary && operand.AsSpan(start, parsed.Length).Contains((byte)'`'))
                continue;
            if (captures == null)
            {
                context.SyntaxMemory?.Grow(32);
                captures = [];
            }
            context.SyntaxMemory?.PrepareListCapacity(captures, 1);
            captures.Add(new ShellScanContext.CaptureRead(start, parsed));
        }
        return captures;
    }
}

/// <summary>Immutable loop clauses, split once with the same quote/substitution boundary rules.</summary>
internal sealed class ArithmeticForSyntax
{
    private readonly int _firstSeparator;
    private readonly int _secondSeparator;

    public ShellSource Source { get; }
    public ArithmeticSource Initialization { get; }
    public ArithmeticSource Condition { get; }
    public ArithmeticSource Update { get; }

    public ArithmeticForSyntax(ShellSource source)
        : this(source, ShellSourceCursor.FindArithmeticForSeparators(source), null)
    {
    }

    private ArithmeticForSyntax(ShellSource source, ArithmeticForSeparators separators, ShellScanContext? context)
    {
        Source = source;
        _firstSeparator = separators.First ?? -1;
        _secondSeparator = separators.Second ?? -1;
        var (initialization, condition, update) = GetClauseSources();
        Initialization = Prepare(initialization, preserveLineOnly: false);
        // A parsed condition containing only blanks and LF evaluates as an explicit zero.
        Condition = Prepare(condition, preserveLineOnly: context != null);
        Update = Prepare(update, preserveLineOnly: false);

        ArithmeticSource Prepare(ShellSource clause, bool preserveLineOnly)
        {
            var operand = TrimLeadingBlanks(clause);
            if (operand.AsSpan().TrimEnd(" \t\n"u8).IsEmpty)
                operand = preserveLineOnly && !operand.IsEmpty ? clause : ShellSource.Empty;
            return context == null ? new ArithmeticSource(operand) : ArithmeticSource.FromScannedOperand(operand, context);
        }
    }

    internal static bool TryParse(ShellSource source, ArithmeticForSeparators separators, ShellScanContext context,
        [NotNullWhen(true)] out ArithmeticForSyntax? syntax, [NotNullWhen(false)] out string? error)
    {
        error = separators.Second == null ? "Arithmetic for header requires two semicolons."
            : separators.HasExtra ? "Arithmetic for header contains an extra semicolon." : null;
        if (error != null)
        {
            syntax = null;
            return false;
        }
        syntax = new ArithmeticForSyntax(source, separators, context);
        return true;
    }

    /// <summary>Retains emitted LF and trailing blanks, including in omitted clauses.</summary>
    internal (ShellSource Initialization, ShellSource Condition, ShellSource Update) GetClauseSpellings()
    {
        var (initialization, condition, update) = GetClauseSources();
        return (TrimLeadingBlanks(initialization), TrimLeadingBlanks(condition), TrimLeadingBlanks(update));
    }

    private (ShellSource Initialization, ShellSource Condition, ShellSource Update) GetClauseSources()
    {
        if (_firstSeparator < 0)
            return (Source, ShellSource.Empty, ShellSource.Empty);

        var initialization = Source.Slice(0, _firstSeparator);
        var conditionEnd = _secondSeparator < 0 ? Source.Length : _secondSeparator;
        var condition = Source.Slice(_firstSeparator + 1, conditionEnd - _firstSeparator - 1);
        var update = _secondSeparator < 0 ? ShellSource.Empty : Source.Slice(_secondSeparator + 1);
        return (initialization, condition, update);
    }

    private static ShellSource TrimLeadingBlanks(ShellSource clause) =>
        clause.Slice(clause.Length - clause.AsSpan().TrimStart(" \t"u8).Length);
}
