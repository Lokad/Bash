using System;
using System.Collections.Generic;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

internal static partial class WordExpansion
{
    private static readonly ShellValue DeclareWord = ShellValue.FromText("declare");
    private static readonly ShellValue SetWord = ShellValue.FromText("set");
    private static readonly ShellValue EndOptionsWord = ShellValue.FromText("--");
    private static readonly ShellValue PositionalAssignmentPrefix = ShellValue.FromText("set -- ");
    private static readonly ShellValue SpaceSeparator = ShellValue.FromText(" ");
    private static readonly ShellValue EmptyArraySpelling = ShellValue.FromText("()");

    private static bool UsesDeclarationStarJoin(VariableReferenceKind kind, ExpansionQuoteContext quoteContext,
        ExpandedWordBuilder output, ScopedEvaluation scope) =>
        kind == VariableReferenceKind.Star && quoteContext == ExpansionQuoteContext.Unquoted
        && output.Purpose == ExpansionPurpose.Assignment && scope.InDeclarationAssignment
        && FieldSeparators.FromVariables(scope.Variables).IsEmpty;

    private static ParameterFieldJoin SelectAssignmentAtJoin(ParameterValue parameter, ExpandedWordBuilder output,
        ExpansionQuoteContext quoteContext, bool transformsFields)
    {
        var join = parameter.FieldJoin;
        if (join is not (ParameterFieldJoin.Default or ParameterFieldJoin.IfsOrSpace)
            || output.Purpose != ExpansionPurpose.Assignment || parameter.Kind != VariableReferenceKind.At
            || quoteContext == ExpansionQuoteContext.HereDocument)
            return join;
        return transformsFields && parameter.RangeSource != null && quoteContext == ExpansionQuoteContext.DoubleQuoted
            ? ParameterFieldJoin.QuotedAtAssignment : ParameterFieldJoin.IfsOrSpace;
    }

    private static ShellValue QuoteParameterField(ShellValue field, MemoryCapacity memory)
    {
        using var rendered = new ByteMemoryBuilder(0, memory);
        if (!ShellArgumentEscaping.TryAppendQuoted(rendered, field.Bytes.Span, ShellQuoteStyle.SingleQuoted))
            throw new ByteMemoryBuilder.LimitExceededException();
        return ShellValue.FromBytes(rendered.DetachSnapshot());
    }

    private static bool TryAppendTransformedFieldJoin(ParameterValue parameter, ParameterFieldJoin join,
        IEnumerable<ShellValue> fields, ExpandedWordBuilder output, ScopedEvaluation scope, bool allowWordSplitting,
        bool globQuoted, ExpansionQuoteContext quoteContext, bool indirectPositional)
    {
        if (indirectPositional)
        {
            if (parameter.Kind == VariableReferenceKind.At)
            {
                var ifs = FieldSeparators.FromVariables(scope.Variables);
                if (TryAppendHereDocumentTransformedAt(fields, output, scope, quoteContext, ifs))
                    return true;
                if (quoteContext == ExpansionQuoteContext.DoubleQuoted)
                {
                    // A lone empty field keeps its marker when SOH is the only quote byte in a non-space IFS.
                    var markSingleEmpty = ifs.HasNonSpaceFirst && ifs.CaseQuoteDelimiters == CaseQuoteBytes.Escape;
                    if (output.TryAppendQuotedTransformedAtWithControlIfs(fields, quoteContext, ifs, join, markSingleEmpty))
                        return true;
                }
            }
            else if (parameter.Kind == VariableReferenceKind.Star && quoteContext == ExpansionQuoteContext.DoubleQuoted
                && parameter.FieldCount > 1 && output.Purpose != ExpansionPurpose.Assignment)
            {
                // The positional count lets the projection keep each field admitted until consumption.
                fields = MarkEmptyFields(fields);
            }
        }
        return output.TryAppendSelectedFields(join, fields, allowWordSplitting, globQuoted, quoteContext);

        static IEnumerable<ShellValue> MarkEmptyFields(IEnumerable<ShellValue> fields)
        {
            foreach (var field in fields)
                yield return MarkEmptyJoinedField(field);
        }
    }

    private static bool TryAppendHereDocumentTransformedAt(IEnumerable<ShellValue> fields, ExpandedWordBuilder output,
        ScopedEvaluation scope, ExpansionQuoteContext quoteContext, FieldSeparators ifs)
    {
        if (quoteContext != ExpansionQuoteContext.HereDocument || scope.ExpansionOrigin != LegacySubstitutionOrigin.HereDocument
            || output.IsParameterOperand || ifs.CaseQuoteDelimiters == CaseQuoteBytes.None)
            return false;

        // Here-document expansion selects fields from the complete quoted body.
        output.AppendHereDocumentTransformedAt(fields);
        return true;
    }

    private static bool TryAppendFieldlessTransformedAt(IEnumerable<ShellValue> fields, ExpandedWordBuilder output,
        ScopedEvaluation scope, ExpansionQuoteContext quoteContext)
    {
        var ifs = FieldSeparators.FromVariables(scope.Variables);
        return TryAppendHereDocumentTransformedAt(fields, output, scope, quoteContext, ifs)
            || output.SelectsScalarTransformedAt && output.TryAppendQuotedTransformedAtWithControlIfs(
                fields, quoteContext, ifs, ParameterFieldJoin.Space, markSingleEmpty: false);
    }

    private static ShellValue MarkEmptyJoinedField(ShellValue value) =>
        value.IsEmpty ? ShellValue.FromByte(CaseQuoting.CaseQuoteNull) : value;

    /// <summary>Admits projected fields through consumption by the word builder.</summary>
    private static IEnumerable<ShellValue> ProjectParameterFields(
        IEnumerable<ShellValue> fields, Func<ShellValue, MemoryCapacity, ShellValue> project, ScopedEvaluation scope)
    {
        using var scratch = new MemoryCapacity(scope.Effects.Memory.Budget, 0);
        var cancellationToken = scope.Effects.CancellationToken;
        foreach (var field in fields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Before advancing, the emitter has copied the previous field or admitted its backing.
            var hadPrevious = scratch.Bytes != 0;
            if (hadPrevious)
                scratch.Resize(0);
            var projected = project(field, scratch);
            if (hadPrevious)
                scratch.TrimExcess();
            yield return projected;
        }
    }

    private static void ExpandInspectionTransform(
        byte transform, ParameterValue parameter, ScopedEvaluation scope, ExpandedWordBuilder output,
        bool allowWordSplitting, bool globQuoted, ExpansionQuoteContext quoteContext, PositionalStarSplit starSplit,
        bool indirectPositional)
    {
        var assignmentContext = output.Purpose is ExpansionPurpose.Assignment or ExpansionPurpose.AssociativeCompound
            or ExpansionPurpose.IndexedCompound or ExpansionPurpose.IndexedCompoundOperand;
        var scalarContext = output.Purpose is ExpansionPurpose.Scalar or ExpansionPurpose.CaseSubject
            or ExpansionPurpose.ConditionalScalar || assignmentContext;
        var hereDocument = quoteContext == ExpansionQuoteContext.HereDocument;
        var cancellationToken = scope.Effects.CancellationToken;
        var budget = scope.Effects.Memory.Budget;
        var kind = parameter.Kind;
        var positional = parameter.RangeSource is ParameterSource.Positional;
        if (transform == 'A' && positional)
        {
            if (parameter.IsSet)
                EmitPositionalAssignment();
            else
                Emit([]);
            return;
        }

        var entireArray = parameter.RangeSource is ParameterSource.Indexed or ParameterSource.Associative;
        if (transform is (byte)'K' or (byte)'k')
        {
            if (!parameter.IsSet)
            {
                if (!indirectPositional || kind != VariableReferenceKind.At
                    || !TryAppendFieldlessTransformedAt(parameter.Fields, output, scope, quoteContext))
                    Emit(parameter.Fields);
            }
            else if (entireArray)
            {
                if (transform == 'K')
                    EmitSerializedPairs();
                else
                    EmitValues(PairFields(parameter.RangeSource switch
                    {
                        ParameterSource.Indexed indexed => indexed.Array.Entries,
                        ParameterSource.Associative associative => associative.Array.Entries,
                        _ => throw new InvalidOperationException("Expected an array parameter.")
                    }, quoteContext == ExpansionQuoteContext.DoubleQuoted && !assignmentContext
                        && parameter.FieldJoin == ParameterFieldJoin.IfsOrSpace));
            }
            else
                EmitValues(QuoteFields(parameter.SelectedFields));
            return;
        }

        var binding = parameter.InspectionBinding;
        if (binding == null && parameter.Target is { } target && !target.Name.IsEmpty)
        {
            var owner = target.ReadOwner ?? scope.Variables;
            // A bare name that reaches an element still reads the value, but it has
            // no declaration of its own. Explicit subscripts use the array's declaration.
            if ((target.IsWholeBindingRead || parameter.Source?.Kind == VariableReferenceKind.Element)
                && !owner.TryGetNameref(target.Name, out _))
                binding = new VariableBinding(VariableReference.ForName(target.Name), owner);
        }
        var attributes = binding is { } selected
            ? selected.Owner.GetDeclarationAttributes(selected.Name)
            : ShellValue.Empty;
        if (transform == 'a')
        {
            if (entireArray)
            {
                var count = parameter.RangeSource switch
                {
                    ParameterSource.Indexed indexed => indexed.Array.IsInitialized ? indexed.Array.Count : 1,
                    ParameterSource.Associative associative => associative.Array.IsInitialized ? associative.Array.Count : 1,
                    _ => 0
                };
                EmitValues(RepeatAttributes(count));
            }
            else if (positional)
                EmitValues(RepeatAttributes(parameter.Fields.Count));
            else if (!attributes.IsEmpty || kind is not (VariableReferenceKind.At or VariableReferenceKind.Star) || parameter.IsSet)
                output.AppendExpansion(attributes, allowWordSplitting, globQuoted);
            else
                Emit([]);
            return;
        }

        var includeValue = parameter.IsSet && !parameter.InspectionDeclarationOnly;
        if (binding is { } assignment && (!attributes.IsEmpty || includeValue))
            EmitAssignment(assignment, attributes, entireArray);
        else if (kind is VariableReferenceKind.At or VariableReferenceKind.Star)
            Emit([]);
        else
            output.AppendExpansion(ShellValue.Empty, allowWordSplitting, globQuoted);

        void Emit(IEnumerable<ShellValue> fields)
        {
            if (!output.TryAppendSelectedFields(parameter.FieldJoin, fields, allowWordSplitting, globQuoted, quoteContext))
                AppendParameterFields(kind, fields, output, allowWordSplitting, globQuoted, quoteContext,
                    starSplit, AtFieldSource.Other, preserveQuotedEmpty: false);
        }

        void EmitValues(IEnumerable<ShellValue> fields)
        {
            var fieldJoin = transform == 'k' && UsesDeclarationStarJoin(kind, quoteContext, output, scope)
                ? ParameterFieldJoin.Space : SelectAssignmentAtJoin(parameter, output, quoteContext, transformsFields: true);
            if (TryAppendTransformedFieldJoin(parameter, fieldJoin, fields, output, scope, allowWordSplitting, globQuoted,
                    quoteContext, indirectPositional))
                return;
            if (kind == VariableReferenceKind.Star && parameter.RangeSource != null
                && quoteContext == ExpansionQuoteContext.DoubleQuoted)
                output.AppendQuotedTransformedStarFields(fields);
            else if (hereDocument && kind is VariableReferenceKind.At or VariableReferenceKind.Star)
                output.AppendSeparatedFields(fields, SpaceSeparator, allowWordSplitting, globQuoted);
            else if (assignmentContext && kind == VariableReferenceKind.At)
                output.AppendJoinedFields(fields, allowWordSplitting, globQuoted);
            else
                Emit(fields);
        }

        IEnumerable<ShellValue> RepeatAttributes(int count)
        {
            for (var index = 0; index < count; index++)
                yield return attributes;
        }

        static IEnumerable<ShellValue> PairFields(IEnumerable<KeyValuePair<ShellValue, ShellValue?>> pairs, bool preserveJoinedEmpty)
        {
            foreach (var (key, value) in pairs)
            {
                yield return key;
                var field = value.GetValueOrDefault();
                yield return preserveJoinedEmpty && field.IsEmpty ? ShellValue.FromByte(CaseQuoting.CaseQuoteNull) : field;
            }
        }

        IEnumerable<ShellValue> QuoteFields(IEnumerable<ShellValue> fields) =>
            ProjectParameterFields(fields, QuoteParameterField, scope);

        void EmitSerializedPairs()
        {
            if (parameter.FieldCount == 0)
            {
                output.AppendExpansion(EmptyArraySpelling, allowWordSplitting, globQuoted);
                return;
            }
            using var rendered = new ByteMemoryBuilder(0, budget);
            switch (parameter.RangeSource)
            {
                case ParameterSource.Indexed indexed:
                    Span<byte> digits = stackalloc byte[NumberFormatting.MaximumNumberLength];
                    foreach (var (position, value) in indexed.Array.EntriesByPosition)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (rendered.Length != 0)
                            rendered.Append((byte)' ');
                        rendered.Append(NumberFormatting.FormatNumber(position, digits));
                        AppendValue(value);
                    }
                    break;
                case ParameterSource.Associative associative:
                    foreach (var (key, value) in associative.Array.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AppendQuoted(rendered, key, ShellQuoteStyle.AssociativeKey);
                        AppendValue(value);
                        rendered.Append((byte)' ');
                    }
                    break;
                default:
                    throw new InvalidOperationException("Expected an array parameter.");
            }
            output.AppendExpansion(ShellValue.FromBytes(rendered.ToMemory()), allowWordSplitting, globQuoted);

            void AppendValue(ShellValue? value)
            {
                rendered.Append((byte)' ');
                AppendQuoted(rendered, value.GetValueOrDefault(), ShellQuoteStyle.DoubleQuoted);
            }
        }

        void EmitAssignment(VariableBinding selected, ShellValue flags, bool entireArray)
        {
            using var rendered = new ByteMemoryBuilder(0, budget);
            var separators = FieldSeparators.FromVariables(scope.Variables);
            var separate = entireArray && parameter.FieldJoin == ParameterFieldJoin.Default && !scalarContext
                && (kind == VariableReferenceKind.At && quoteContext == ExpansionQuoteContext.DoubleQuoted
                    && (separators.IsEmpty || separators.Bytes.Span.Contains((byte)' '))
                    || allowWordSplitting && separators.IsEmpty);
            if (!flags.IsEmpty)
            {
                if (!separate)
                    rendered.Append("declare "u8);
                rendered.Append((byte)'-').Append(flags.Bytes);
                if (!separate)
                    rendered.Append((byte)' ');
            }
            var prefixLength = rendered.Length;
            rendered.Append(selected.Name.ToValue().Bytes);
            if (entireArray)
            {
                if (!selected.Owner.TryAppendArrayAssignment(selected.Name, rendered, cancellationToken))
                    throw new ByteMemoryBuilder.LimitExceededException();
            }
            else if (includeValue)
            {
                rendered.Append((byte)'=');
                AppendQuoted(rendered, parameter.Value, ShellQuoteStyle.SingleQuoted);
            }
            var assignment = rendered.ToMemory();
            if (separate)
                output.AppendFields([DeclareWord, ShellValue.FromBytes(assignment[..prefixLength]), ShellValue.FromBytes(assignment[prefixLength..])],
                    allowWordSplitting, globQuoted, quoteContext);
            else
                output.AppendExpansion(ShellValue.FromBytes(assignment), allowWordSplitting, globQuoted);
        }

        void EmitPositionalAssignment()
        {
            var quoted = QuoteFields(parameter.Fields);
            if (parameter.FieldJoin != ParameterFieldJoin.Default || scalarContext || hereDocument
                || kind == VariableReferenceKind.Star && !allowWordSplitting)
            {
                output.AppendExpansion(PositionalAssignmentPrefix, allowWordSplitting, globQuoted);
                EmitValues(quoted);
                return;
            }
            var separators = FieldSeparators.FromVariables(scope.Variables);
            if (!separators.IsEmpty && !separators.Bytes.Span.Contains((byte)' '))
            {
                output.AppendExpansion(PositionalAssignmentPrefix, allowWordSplitting, globQuoted);
                output.AppendFields(quoted, allowWordSplitting, globQuoted, quoteContext);
            }
            else if (separators.IsEmpty && output.Purpose == ExpansionPurpose.Normal && starSplit != PositionalStarSplit.Default)
                output.AppendJoinedFields(PrefixedFields(quoted), allowWordSplitting, globQuoted, starSplit,
                    preserveQuotedEmpty: false);
            else
                output.AppendFields(PrefixedFields(quoted), allowWordSplitting, globQuoted, quoteContext);

            static IEnumerable<ShellValue> PrefixedFields(IEnumerable<ShellValue> values)
            {
                yield return SetWord;
                yield return EndOptionsWord;
                foreach (var value in values)
                    yield return value;
            }
        }

        static void AppendQuoted(ByteMemoryBuilder rendered, ShellValue value, ShellQuoteStyle style)
        {
            if (!ShellArgumentEscaping.TryAppendQuoted(rendered, value.Bytes.Span, style))
                throw new ByteMemoryBuilder.LimitExceededException();
        }
    }
}
