using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Lokad.Bash.Syntax;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>Script-owned arithmetic syntax. Expansion and binding outcomes are never cached.</summary>
internal sealed class ArithmeticSource
{
    public ShellSource Source { get; }
    public ArithmeticEvaluation.LexicalSyntax? Syntax { get; }
    public ArithmeticOperand? DirectOperand { get; }
    // A later operand reader may decode authored spelling that this reader preserved.
    internal bool ExtendedQuotesDisabled { get; init; }
    internal IReadOnlyList<ShellScanContext.CaptureRead>? Captures { get; init; }

    public ArithmeticSource(ShellSource source) : this(source, null)
    {
    }

    internal ArithmeticSource(ShellSource source, MemoryCapacity? memory)
    {
        Source = source;
        var bytes = source.AsSpan();
        // A bracket rules out the direct operand. If it is the first marker,
        // check only its suffix for expansion that may change the arithmetic syntax.
        var markers = "[$'\"\\`"u8;
        var markerOffset = bytes.IndexOfAny(markers);
        if (markerOffset >= 0
            && (bytes[markerOffset] != (byte)'[' || bytes[(markerOffset + 1)..].ContainsAny(markers[1..])))
            return;
        Syntax = new ArithmeticEvaluation.LexicalSyntax(source, memory);
        if (markerOffset < 0)
            DirectOperand = ArithmeticOperand.FromSyntax(source, Syntax);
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
    public ShellSource Source { get; }
    public ArithmeticSource Initialization { get; }
    public ArithmeticSource Condition { get; }
    public ArithmeticSource Update { get; }

    public ArithmeticForSyntax(ShellSource source)
        : this(source, Split(source, ShellSourceCursor.FindArithmeticForSeparators(source), false), null)
    {
    }

    private ArithmeticForSyntax(ShellSource source,
        (ShellSource Initialization, ShellSource Condition, ShellSource Update) clauses, ShellScanContext? context)
    {
        Source = source;
        Initialization = Prepare(clauses.Initialization);
        Condition = Prepare(clauses.Condition);
        Update = Prepare(clauses.Update);

        ArithmeticSource Prepare(ShellSource operand) => context == null ? new ArithmeticSource(operand)
            : ArithmeticSource.FromScannedOperand(operand, context);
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
        syntax = new ArithmeticForSyntax(source, Split(source, separators, true), context);
        return true;
    }

    private static (ShellSource Initialization, ShellSource Condition, ShellSource Update) Split(
        ShellSource expression, ArithmeticForSeparators separators, bool preserveLineOnlyCondition)
    {
        if (separators.First is not int firstSeparator)
            return (PrepareClause(expression, preserveLineOnly: false), ShellSource.Empty, ShellSource.Empty);

        var init = PrepareClause(expression.Slice(0, firstSeparator), preserveLineOnly: false);
        var conditionEnd = separators.Second ?? expression.Length;
        var conditionSource = expression.Slice(firstSeparator + 1, conditionEnd - firstSeparator - 1);
        var condition = PrepareClause(conditionSource, preserveLineOnlyCondition);
        var update = separators.Second is int secondSeparator
            ? PrepareClause(expression.Slice(secondSeparator + 1), preserveLineOnly: false) : ShellSource.Empty;
        return (init, condition, update);

        static ShellSource PrepareClause(ShellSource clause, bool preserveLineOnly)
        {
            var text = clause.AsSpan().TrimStart(" \t"u8);
            // A condition containing only blanks and LF still evaluates as an explicit zero.
            if (text.TrimEnd(" \t\n"u8).IsEmpty)
                return preserveLineOnly && !text.IsEmpty ? clause : ShellSource.Empty;
            return clause.Slice(clause.Length - text.Length);
        }
    }
}
