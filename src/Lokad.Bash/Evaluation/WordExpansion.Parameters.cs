using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Text.Unicode;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

internal enum CaseTransformation { Lowercase, Uppercase, Capitalize }

internal static partial class WordExpansion
{
    private const int ParameterCharacterBlockBytes = 4096;
    private static readonly SearchValues<byte> VerbatimPatternOperandBytes = SearchValues.Create(
        "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_.*?-"u8);
    private static readonly SearchValues<byte> UnchangedUpperAscii = UnchangedCaseAscii((byte)'a');
    private static readonly SearchValues<byte> UnchangedLowerAscii = UnchangedCaseAscii((byte)'A');

    private static SearchValues<byte> UnchangedCaseAscii(byte firstChanged)
    {
        Span<byte> values = stackalloc byte[128 - 26];
        var count = 0;
        for (var value = 0; value < 128; value++)
            if (value < firstChanged || value >= firstChanged + 26)
                values[count++] = (byte)value;
        return SearchValues.Create(values);
    }

    // Array sources keep the selected owner. Some operators consume it after applying operand effects.
    private abstract record ParameterSource
    {
        internal sealed record Indexed(IndexedArray Array) : ParameterSource;
        internal sealed record Associative(AssociativeArray Array) : ParameterSource;
        internal sealed record LiteralSlice(ParameterSource Source, long Offset, long? Length) : ParameterSource;
        // A direct computed slice resolves this binding at its reached bounds.
        internal sealed record DeferredSlice(VariableBinding Binding) : ParameterSource;
        internal sealed record Positional(IReadOnlyList<ShellValue> Arguments, ShellValue ArgumentZero) : ParameterSource
        {
            internal IEnumerable<ShellValue> ValuesFrom(long first, int count)
            {
                if (count == 0)
                    yield break;
                if (first == 0)
                {
                    yield return ArgumentZero;
                    first = 1;
                    count--;
                }

                // The positional window supports direct indexing after shift.
                var start = (int)(first - 1);
                var end = (int)Math.Min(start + (long)count, Arguments.Count);
                for (var index = start; index < end; index++)
                    yield return Arguments[index];
            }
        }
        internal sealed record Keys(IEnumerable<ShellValue> Values, int KeyCount) : ParameterSource;

        public int Count => this switch
        {
            Indexed indexed => indexed.Array.Count,
            Associative associative => associative.Array.Count,
            Positional positional => positional.Arguments.Count,
            Keys keys => keys.KeyCount,
            LiteralSlice slice => slice.Source.Count,
            _ => throw new InvalidOperationException("Unknown parameter source.")
        };

        public IEnumerable<ShellValue> Fields => this switch
        {
            Indexed indexed => indexed.Array.PresentValues,
            Associative associative => associative.Array.PresentValues,
            Positional positional => positional.Arguments,
            Keys keys => keys.Values,
            LiteralSlice slice => slice.Source.Fields,
            _ => throw new InvalidOperationException("Unknown parameter source.")
        };
    }

    private readonly struct SelectorCaptureSelection(MemoryCapacity workspace, long bytes,
        List<CommandSubstitutionSyntax>? captures) : IDisposable
    {
        internal List<CommandSubstitutionSyntax>? Captures => captures;

        public void Dispose()
        {
            if (bytes != 0)
                workspace.Resize(workspace.Bytes - bytes);
        }
    }

    private static BracedParameterExpression ParseBracedParameterExpression(ShellSource content, EvaluationMemory memory)
    {
        var modifier = ParameterModifier.None;
        var start = 0;
        if (content.Length > 1 && content[0] is (byte)'#' or (byte)'!'
            && (VariableNames.IsNamePart((char)content[1])
                || content.Length == 2 && IsSpecial(content[1]) && (content[0] == (byte)'#' || content[1] != (byte)'-')
                || content[0] == (byte)'!' && content[1] is (byte)'@' or (byte)'*' or (byte)'#' or (byte)'?'))
        {
            modifier = content[0] == (byte)'#' ? ParameterModifier.Length : ParameterModifier.Indirect;
            start = 1;
        }
        var end = ReadPrimaryEnd(start);
        if (end < 0)
            return new(ShellSource.Empty, BracedParameterOperatorKind.IncompleteSubscript, ShellSource.Empty, false, modifier);
        if (end == start)
            return Invalid();
        if (modifier == ParameterModifier.Indirect
            && GetSpecialParameterKind(content.AsSpan(start, end - start)) == SpecialParameterKind.BackgroundProcess)
            return Invalid();
        if (end == content.Length)
            return Make(BracedParameterOperatorKind.None, end, false);
        if (modifier == ParameterModifier.Length)
            return Invalid();

        var current = content[end];
        if (modifier == ParameterModifier.Indirect && end == content.Length - 1
            && current is (byte)'@' or (byte)'*' && VariableNames.IsNameStart((char)content[start]))
            return Make(current == (byte)'@' ? BracedParameterOperatorKind.NamesAt : BracedParameterOperatorKind.NamesStar,
                content.Length, false);

        var usesColon = current == (byte)':' && end + 1 < content.Length && content[end + 1] is (byte)'-' or (byte)'+' or (byte)'=' or (byte)'?';
        var operation = usesColon ? content[end + 1] : current;
        var wordStart = end + (usesColon ? 2 : 1);
        var kind = operation switch
        {
            (byte)'-' => BracedParameterOperatorKind.UseDefault,
            (byte)'+' => BracedParameterOperatorKind.UseAlternate,
            (byte)'=' => BracedParameterOperatorKind.AssignDefault,
            (byte)'?' => BracedParameterOperatorKind.ErrorIfUnset,
            (byte)':' => BracedParameterOperatorKind.Substring,
            (byte)'/' => BracedParameterOperatorKind.Replace,
            (byte)'^' => BracedParameterOperatorKind.UpperFirst,
            (byte)',' => BracedParameterOperatorKind.LowerFirst,
            (byte)'@' => BracedParameterOperatorKind.Transform,
            (byte)'#' => BracedParameterOperatorKind.RemovePrefixShortest,
            (byte)'%' => BracedParameterOperatorKind.RemoveSuffixShortest,
            _ => BracedParameterOperatorKind.Invalid,
        };
        if (kind == BracedParameterOperatorKind.Invalid)
            return Invalid();
        if (wordStart < content.Length && content[wordStart] == operation)
        {
            kind = operation switch
            {
                (byte)'#' => BracedParameterOperatorKind.RemovePrefixLongest,
                (byte)'%' => BracedParameterOperatorKind.RemoveSuffixLongest,
                (byte)'^' => BracedParameterOperatorKind.UpperAll,
                (byte)',' => BracedParameterOperatorKind.LowerAll,
                _ => kind,
            };
            if (operation is (byte)'#' or (byte)'%' or (byte)'^' or (byte)',')
                wordStart++;
        }
        return Make(kind, wordStart, usesColon);

        BracedParameterExpression Make(BracedParameterOperatorKind kind, int wordStart, bool usesColon) =>
            new(content.Slice(start, end - start), kind, content.Slice(wordStart), usesColon, modifier);

        BracedParameterExpression Invalid() =>
            new(ShellSource.Empty, BracedParameterOperatorKind.Invalid, ShellSource.Empty, false, ParameterModifier.None);

        int ReadPrimaryEnd(int position)
        {
            if (position >= content.Length)
                return position;
            var first = content[position];
            if (VariableNames.IsNameStart((char)first))
            {
                while (++position < content.Length && VariableNames.IsNamePart((char)content[position])) { }
                if (position < content.Length && content[position] == (byte)'[')
                {
                    if (ArraySubscriptScanner.StartsWithLiteralAggregate(content.AsSpan()[position..]))
                        return position + 3;
                    return ArraySubscriptScanner.TryScan(new ShellScanContext { SyntaxMemory = memory.Workspace },
                        content, position, out var closing) ? closing + 1 : -1;
                }
                return position;
            }
            if (first is >= (byte)'0' and <= (byte)'9')
            {
                while (++position < content.Length && content[position] is >= (byte)'0' and <= (byte)'9') { }
                return position;
            }
            return IsSpecial(first) ? position + 1 : position;
        }

        static bool IsSpecial(byte value) => value is (byte)'@' or (byte)'*' or (byte)'#' or (byte)'?' or (byte)'-' or (byte)'$' or (byte)'!';
    }

    private static Task ExpandBracedParameterAsync(
        ShellSource content,
        ShellScanContext? scanContext,
        bool extendedQuotesDisabledAtRead,
        ScopedEvaluation scope,
        ExpandedWordBuilder output,
        bool allowWordSplitting,
        bool globQuoted,
        ExpansionQuoteContext quoteContext,
        bool assignmentTildes,
        ShellSource segment,
        Word? originalWord,
        ParameterClosure closure,
        ShellSource deferredDocumentEcho,
        IReadOnlyList<Range>? selectorDelimiters)
    {
        var memory = scope.Effects.Memory;
        var parsed = ParseBracedParameterExpression(content, memory);
        VariableReference? preparedReference = null;
        if (output.Purpose == ExpansionPurpose.Assignment && quoteContext == ExpansionQuoteContext.Unquoted
            && closure == ParameterClosure.Closed && deferredDocumentEcho.IsEmpty && selectorDelimiters == null
            && parsed.Modifier == ParameterModifier.None
            && parsed.Kind is BracedParameterOperatorKind.RemovePrefixShortest or BracedParameterOperatorKind.RemovePrefixLongest
                or BracedParameterOperatorKind.RemoveSuffixShortest or BracedParameterOperatorKind.RemoveSuffixLongest
            && scope.CanExpand && VariableNames.IsValidVariableName(parsed.Name.AsSpan())
            && TryReadVerbatimPatternOperand(parsed.Word, out var direct)
            && VariableReference.TryParse(parsed.Name, memory, out var reference))
        {
            preparedReference = reference;
            if (scope.Variables.TryReadPlainScalar(reference.Name, out var value) && !value.IsEmpty)
            {
                var cancellationToken = scope.Effects.CancellationToken;
                var pattern = ShellPattern.FromUnescaped(direct, GlobMask.AllActive, memory, cancellationToken);
                using var scratch = new MemoryCapacity(memory.Budget, 0);
                output.AppendExpansion(ProjectPatternRemoval(value, pattern, parsed.Kind, scratch, cancellationToken),
                    allowWordSplitting, globQuoted);
                return Task.CompletedTask;
            }
        }

        return ExpandPreparedBracedParameterAsync(content, parsed, preparedReference, scanContext, extendedQuotesDisabledAtRead,
            scope, output, allowWordSplitting, globQuoted, quoteContext, assignmentTildes, segment, originalWord,
            closure, deferredDocumentEcho, selectorDelimiters);
    }

    private static async Task ExpandPreparedBracedParameterAsync(
        ShellSource content,
        BracedParameterExpression parsed,
        VariableReference? preparedReference,
        ShellScanContext? scanContext,
        bool extendedQuotesDisabledAtRead,
        ScopedEvaluation scope,
        ExpandedWordBuilder output,
        bool allowWordSplitting,
        bool globQuoted,
        ExpansionQuoteContext quoteContext,
        bool assignmentTildes,
        ShellSource segment,
        Word? originalWord,
        ParameterClosure closure,
        ShellSource deferredDocumentEcho,
        IReadOnlyList<Range>? selectorDelimiters)
    {
        if (parsed.Kind is BracedParameterOperatorKind.Invalid or BracedParameterOperatorKind.IncompleteSubscript)
        {
            if (parsed.Kind == BracedParameterOperatorKind.IncompleteSubscript && quoteContext == ExpansionQuoteContext.Unquoted)
                await ReportParameterWordSyntaxAsync(originalWord, segment, missingBrace: false, scope).ConfigureAwait(false);
            else
                await ReportBadSubstitutionAsync(renderCaptures: false).ConfigureAwait(false);
            return;
        }
        var transform = parsed.Kind == BracedParameterOperatorKind.Transform && parsed.Word.Length == 1 ? parsed.Word[0] : (byte)0;
        var inspection = transform is (byte)'a' or (byte)'A' or (byte)'K' or (byte)'k';
        var transformsValue = "QEUuL"u8.Contains(transform);
        var projectsWithPattern = parsed.Kind is BracedParameterOperatorKind.Replace
            or BracedParameterOperatorKind.UpperFirst or BracedParameterOperatorKind.UpperAll
            or BracedParameterOperatorKind.LowerFirst or BracedParameterOperatorKind.LowerAll;
        var removesPattern = parsed.Kind is BracedParameterOperatorKind.RemovePrefixShortest
            or BracedParameterOperatorKind.RemovePrefixLongest or BracedParameterOperatorKind.RemoveSuffixShortest
            or BracedParameterOperatorKind.RemoveSuffixLongest;
        // Only unquoted source arithmetic carries its ANSI-C quote rules into indices and bounds.
        var arithmeticPurpose = output.Purpose == ExpansionPurpose.ArithmeticSource
            && quoteContext == ExpansionQuoteContext.Unquoted
                ? ExpansionPurpose.ArithmeticSource : ExpansionPurpose.Arithmetic;
        using var selectorCaptures = ReadSelectorCaptures();
        ShellSource? indirectName = null;
        ParameterValue? initialRemovalValue = null;
        if (selectorDelimiters != null)
        {
            // The name extraction and array-reference checks revisit the selector before selection.
            var visits = parsed.Modifier switch
            {
                ParameterModifier.Length => 4,
                ParameterModifier.Indirect => 7,
                _ => 5,
            };
            await EchoSelectorDelimitersAsync(visits).ConfigureAwait(false);
        }
        var parameter = await ReadParameterAsync().ConfigureAwait(false);
        if (!scope.CanExpand)
            return;
        // The later reference checks run before the operator word is read.
        if (selectorDelimiters != null && parsed.Modifier == ParameterModifier.None)
            await EchoSelectorDelimitersAsync(2).ConfigureAwait(false);
        if (!deferredDocumentEcho.IsEmpty && scope.Effects.CanEchoCaptureSource)
            await EchoScannedCaptureDocumentsAsync(deferredDocumentEcho, GetScanContext(), scope).ConfigureAwait(false);
        // A reached value operator extracts and validates the selected array element again.
        if (selectorDelimiters != null && parsed.Modifier == ParameterModifier.None && parameter.IsSet
            && (removesPattern || projectsWithPattern
                || parsed.Kind is BracedParameterOperatorKind.Substring or BracedParameterOperatorKind.Transform))
            await EchoSelectorDelimitersAsync(3).ConfigureAwait(false);
        if (closure != ParameterClosure.Closed)
        {
            await ReportParameterWordSyntaxAsync(originalWord, segment, closure == ParameterClosure.MissingAfterOperator, scope,
                    quoteContext == ExpansionQuoteContext.Unquoted ? scanContext : null)
                .ConfigureAwait(false);
            return;
        }
        if (scope.Effects.NounsetEnabled && !parameter.IsSet
            && parameter.Kind is not (VariableReferenceKind.At or VariableReferenceKind.Star)
            && parsed.Kind is not (BracedParameterOperatorKind.UseDefault or BracedParameterOperatorKind.UseAlternate
                or BracedParameterOperatorKind.AssignDefault or BracedParameterOperatorKind.ErrorIfUnset))
        {
            var name = parsed.Name;
            if (parsed.Modifier == ParameterModifier.Length && name.AsSpan().IndexOf((byte)'[') is >= 0 and var bracket)
                await scope.Effects.ReportUnboundArrayLengthAsync(name[..bracket].ToValue(), scope,
                    quoteContext == ExpansionQuoteContext.HereDocument).ConfigureAwait(false);
            else
                await scope.Effects.ReportUnboundParameterAsync(parsed.Modifier == ParameterModifier.Indirect
                        ? [ShellValue.FromText("!"), name.ToValue()] : [name.ToValue()], scope,
                    quoteContext == ExpansionQuoteContext.HereDocument).ConfigureAwait(false);
            return;
        }
        var positionalStar = parsed.Modifier == ParameterModifier.None && parameter.Kind == VariableReferenceKind.Star
            && parameter.RangeSource is ParameterSource.Positional;
        var indirectPositionalTransform = parsed.Modifier == ParameterModifier.Indirect
            && parsed.Kind == BracedParameterOperatorKind.Transform && parameter.RangeSource is ParameterSource.Positional;
        var starSplit = PositionalStarSplit.Default;
        if (positionalStar)
        {
            starSplit = projectsWithPattern || parsed.Kind is BracedParameterOperatorKind.Substring or BracedParameterOperatorKind.Transform
                ? PositionalStarSplit.WhenPresent : PositionalStarSplit.EvenWhenEmpty;
        }
        if (inspection)
        {
            MarkAggregateStarSplit();
            ExpandInspectionTransform(transform, parameter, scope, output, allowWordSplitting, globQuoted, quoteContext, starSplit,
                indirectPositionalTransform);
            return;
        }

        switch (parsed.Kind)
        {
            case BracedParameterOperatorKind.None:
            case BracedParameterOperatorKind.NamesAt:
            case BracedParameterOperatorKind.NamesStar:
                Emit(parameter.SelectedFields);
                return;
            case BracedParameterOperatorKind.Substring:
                if (parsed.Word.IsEmpty)
                {
                    await ReportBadSubstitutionAsync(renderCaptures: false).ConfigureAwait(false);
                    return;
                }
                var nameLength = parsed.Name.Length + (parsed.Modifier == ParameterModifier.Indirect ? 1 : 0);
                MarkAggregateStarSplit();
                await ExpandSubstringAsync(parsed.Word, content[..nameLength].ToValue(), parameter, scope, output,
                        allowWordSplitting, globQuoted, quoteContext, arithmeticPurpose, starSplit, extendedQuotesDisabledAtRead,
                        parsed.Modifier == ParameterModifier.Indirect)
                    .ConfigureAwait(false);
                return;
            case BracedParameterOperatorKind.Replace:
            case BracedParameterOperatorKind.UpperFirst:
            case BracedParameterOperatorKind.UpperAll:
            case BracedParameterOperatorKind.LowerFirst:
            case BracedParameterOperatorKind.LowerAll:
            case BracedParameterOperatorKind.Transform:
                await EmitValueOperatorAsync().ConfigureAwait(false);
                return;
            case BracedParameterOperatorKind.UseDefault:
                if (!IsAvailable())
                {
                    await AppendParameterWordAsync().ConfigureAwait(false);
                }
                else
                {
                    Emit(parameter.SelectedFields);
                }

                return;
            case BracedParameterOperatorKind.UseAlternate:
                if (IsAvailable())
                {
                    await AppendParameterWordAsync().ConfigureAwait(false);
                }
                else
                {
                    // An unavailable @ aggregate retains zero versus one empty field.
                    if (parameter.Kind == VariableReferenceKind.At)
                        Emit(parameter.SelectedFields);
                    else if (parameter.Kind == VariableReferenceKind.Star && parameter.IsSet
                             && quoteContext == ExpansionQuoteContext.DoubleQuoted)
                        output.AppendEmptyAggregateField();
                    else if (positionalStar && allowWordSplitting && output.Purpose == ExpansionPurpose.Normal)
                        Emit([]);
                    else
                        output.AppendExpansion(ShellValue.Empty, allowWordSplitting, globQuoted);
                }

                return;
            case BracedParameterOperatorKind.AssignDefault:
                if (!IsAvailable())
                {
                    var special = GetSpecialParameterKind(parsed.Name.AsSpan());
                    var assignmentPrefix = parsed.Modifier switch
                    {
                        ParameterModifier.None when special != SpecialParameterKind.None => "$",
                        ParameterModifier.Indirect when special is SpecialParameterKind.At or SpecialParameterKind.Star => "$!",
                        _ => null,
                    };
                    if (assignmentPrefix != null)
                    {
                        await ReportParameterTargetFailureAsync([ShellValue.FromText(assignmentPrefix), parsed.Name.ToValue()],
                            "cannot assign in this way").ConfigureAwait(false);
                        return;
                    }
                    var assignmentPurpose = output.Purpose switch
                    {
                        ExpansionPurpose.Arithmetic or ExpansionPurpose.ArithmeticSource => output.Purpose,
                        _ when quoteContext == ExpansionQuoteContext.HereDocument => ExpansionPurpose.Scalar,
                        _ => ExpansionPurpose.Assignment,
                    };
                    var operand = await ExpandOperatorWordAsync(
                            parsed.Word, GetScanContext(), scope, quoteContext, assignmentPurpose,
                            ImplicitEmptyPolicy.Preserve, TildeExpansion.AssignDefault,
                            quoteContext == ExpansionQuoteContext.HereDocument ? output : null)
                        .ConfigureAwait(false);
                    if (!scope.CanExpand)
                        return;

                    var budget = scope.Effects.Memory;
                    var expanded = ExpandedWord.JoinValuesWithSpaces(operand?.Build() ?? [], budget);
                    // Indirect defaults can assign bare names only, after the RHS has expanded.
                    if (parsed.Modifier == ParameterModifier.Indirect
                        && parameter.Source is not { Kind: VariableReferenceKind.Name })
                    {
                        if (indirectName is { } invalidTarget)
                            await ReportParameterTargetFailureAsync([invalidTarget.ToValue()], "invalid variable name").ConfigureAwait(false);
                        else
                        {
                            // An absent argument or empty aggregate supplied no name.
                            await ReportParameterTargetFailureAsync([ShellValue.FromText("!"), parsed.Name.ToValue()],
                                "invalid indirect expansion").ConfigureAwait(false);
                        }
                        return;
                    }
                    var target = parameter.Target;
                    var assignmentSource = parameter.Source;
                    var elementNameref = false;
                    if (assignmentSource is { Kind: VariableReferenceKind.Name } namedReference
                        && scope.Variables.TryResolveBinding(namedReference.Name, selectOwner: null, out var binding))
                    {
                        elementNameref = binding.Reference.Kind != VariableReferenceKind.Name;
                        if (binding.IsArrayNameref
                            && TryFollowArrayNamerefProjections(ref binding, scope, BindingResolution.Referent, MissingProjectedLiteral.SelectElement)
                            && !binding.IsArrayNameref)
                        {
                            assignmentSource = binding.Reference;
                            elementNameref = binding.Reference.Kind != VariableReferenceKind.Name;
                        }
                    }
                    if (assignmentSource is { } reference && (reference.Kind != VariableReferenceKind.Name || elementNameref))
                    {
                        // A default write repeats selection after its RHS, for either array kind.
                        if (selectorDelimiters != null)
                            await EchoSelectorDelimitersAsync(2).ConfigureAwait(false);
                        target = await ResolveReferenceAsync(reference, ReferenceUse.Assign, GetSelectionScope(), arithmeticPurpose).ConfigureAwait(false);
                    }
                    if (!scope.CanExpand)
                        return;
                    var action = assignmentSource is { Kind: VariableReferenceKind.Name } namedSource
                        ? await PrepareNamerefAssignmentAsync(namedSource.Name, expanded, AssignmentOperator.Replace, scope,
                            ExpansionFailureKind.NamerefDefault, assignmentCommand: null).ConfigureAwait(false)
                        : new NamerefAssignmentResult(NamerefAssignmentAction.Assign, expanded);
                    if (action.Action == NamerefAssignmentAction.Fail)
                        return;
                    ShellValue? assigned = action.Value;
                    if (action.Action == NamerefAssignmentAction.Assign)
                    {
                        if (!elementNameref && assignmentSource is { Kind: VariableReferenceKind.Name } named)
                        {
                            var resolved = scope.Variables.ResolveNamerefName(named.Name);
                            var assignsArgumentZero = scope.Variables.IsDynamicArgumentZero(resolved);
                            if (!assignsArgumentZero && scope.Variables.IsIntegerBinding(resolved) && !scope.Variables.IsReadonly(resolved))
                                assigned = await EvaluateIntegerAssignmentAsync(expanded, null, scope, ShellValue.Empty).ConfigureAwait(false);
                            if (assigned is { } value && scope.CanExpand)
                                assigned = !named.Name.IsEmpty && !scope.Variables.IsReadonlyWriteTarget(named.Name, out var writableBinding)
                                    ? TrySetWritableVariable(named.Name, writableBinding, value, scope, scope.Effects.AllexportEnabled) : null;
                            // Bash installs the default but expands the previously empty dynamic value.
                            if (assignsArgumentZero && assigned.HasValue)
                                assigned = ShellValue.Empty;
                        }
                        else if (target != null && parameter.Source is { } source)
                        {
                            target = target.SelectPrefixElementWrite(source, scope);
                            var destination = target.ReadOwner ?? scope.Variables;
                            assigned = await target.AssignValueAsync(scope, destination, source.Name, expanded,
                                AssignmentOperator.Replace, ShellValue.Empty, DeclarationWrite.Ordinary).ConfigureAwait(false);
                            if (assigned.HasValue)
                                target.ExportArrayAssignment(scope, destination, source.Kind);
                            if (elementNameref && assigned.HasValue)
                            {
                                if (!destination.TryReadDirectoryStackValue(target.Name, default, out var arrayScalar))
                                    destination.TryGetExpansionValue(target.Name, out arrayScalar);
                                assigned = arrayScalar;
                            }
                            else if (assigned.HasValue && destination.IsDirectoryStackBinding(target.Name))
                                assigned = ShellValue.Empty;
                        }
                        else
                            assigned = null;
                    }
                    if (assigned is { } stored && scope.CanExpand)
                    {
                        output.AppendExpansion(stored, allowWordSplitting, globQuoted);
                    }
                    else if (scope.CanExpand)
                    {
                        var subject = parameter.Source is { Kind: VariableReferenceKind.Element } element
                            ? element.Name.ToValue()
                            : assignmentSource != parameter.Source && assignmentSource is { } projected
                                ? projected.Name.ToValue()
                                : target?.Name.ToValue() ?? parsed.Name.ToValue();
                        await scope.Effects.ReportParameterDefaultFailureAsync([subject], [ShellValue.FromText("readonly variable")], scope)
                            .ConfigureAwait(false);
                    }
                }
                else
                {
                    Emit(parameter.SelectedFields);
                }

                return;
            case BracedParameterOperatorKind.ErrorIfUnset:
                if (!IsAvailable())
                {
                    ShellValue message;
                    if (parsed.Word.IsEmpty)
                        message = ShellValue.FromText(parsed.UsesColon ? "parameter null or not set" : "parameter not set");
                    else
                    {
                        var messageWord = await ExpandExpressionAsync(parsed.Word, scope, ExpansionPurpose.ErrorMessage, allowWordSplitting: true)
                            .ConfigureAwait(false);
                        message = messageWord.ToValue(scope.Effects.Memory);
                    }
                    if (scope.CanExpand)
                        await ReportRequiredParameterFailureAsync(message)
                            .ConfigureAwait(false);
                }
                else
                {
                    Emit(parameter.SelectedFields);
                }

                return;
            case BracedParameterOperatorKind.RemovePrefixShortest:
            case BracedParameterOperatorKind.RemovePrefixLongest:
            case BracedParameterOperatorKind.RemoveSuffixShortest:
            case BracedParameterOperatorKind.RemoveSuffixLongest:
            {
                if (!ReachesRemoval(initialRemovalValue ?? parameter))
                {
                    Emit(parameter.SelectedFields);
                    return;
                }

                var budget = scope.Effects.Memory;
                var cancellationToken = scope.Effects.CancellationToken;
                ShellPattern? pattern;
                if (TryReadVerbatimPatternOperand(parsed.Word, out var direct))
                {
                    pattern = ShellPattern.FromUnescaped(direct, GlobMask.AllActive, budget, cancellationToken);
                }
                else
                {
                    var operand = await ExpandOperatorWordAsync(
                            parsed.Word, GetScanContext(), scope, ExpansionQuoteContext.Unquoted, ExpansionPurpose.Scalar,
                            ImplicitEmptyPolicy.Preserve, TildeExpansion.Leading, enclosingWord: null)
                        .ConfigureAwait(false);
                    if (!scope.CanExpand)
                        return;
                    pattern = ShellPattern.FromWords(operand?.Build() ?? [], budget, cancellationToken);
                }
                EmitTransformedFields(RemoveField);
                return;

                ShellValue RemoveField(ShellValue value, MemoryCapacity scratch) =>
                    pattern == null ? value : ProjectPatternRemoval(value, pattern, parsed.Kind, scratch, cancellationToken);
            }
            default:
                throw new InvalidOperationException($"Unexpected braced parameter operator '{parsed.Kind}'.");
        }

        void MarkAggregateStarSplit()
        {
            // Plain braced positional stars and named key stars only use the ordinary field split.
            var arrayValues = parameter.Kind == VariableReferenceKind.Star && parameter.Source is { IsAggregate: true }
                && (parsed.Modifier == ParameterModifier.None || indirectName.HasValue);
            var indirectStar = indirectName is { } selected && selected.AsSpan() is [(byte)'*'];
            if (allowWordSplitting && (arrayValues || indirectStar))
                output.MarkAggregateFieldSplit();
        }

        bool ReachesRemoval(ParameterValue value) =>
            (!parsed.Word.IsEmpty || parsed.Kind is BracedParameterOperatorKind.RemovePrefixLongest
                or BracedParameterOperatorKind.RemoveSuffixLongest)
            && value.IsSet && (value.Kind is VariableReferenceKind.At or VariableReferenceKind.Star || !value.Value.IsEmpty);

        bool IsAvailable()
        {
            if (!parameter.IsSet || !parsed.UsesColon || parameter.AggregateNamerefProjection)
                return parameter.IsSet;

            var count = parameter.FieldCount;
            if (count == 0)
                return false;
            if (count == 1 && parameter.Fields.Count == 1)
                return !parameter.Fields[0].IsEmpty;
            if (count > 1 && (parameter.Kind != VariableReferenceKind.Star || !globQuoted
                || quoteContext == ExpansionQuoteContext.HereDocument && parameter.RangeSource is ParameterSource.Positional
                || !FieldSeparators.FromVariables(scope.Variables).IsEmpty))
                return true;

            foreach (var field in parameter.SelectedFields)
            {
                scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                if (!field.IsEmpty)
                    return true;
            }
            return false;
        }

        Task ReportRequiredParameterFailureAsync(ShellValue message)
        {
            ReadOnlySpan<ShellValue> name = parsed.Modifier == ParameterModifier.Indirect
                ? [ShellValue.FromText("!"), parsed.Name.ToValue()] : [parsed.Name.ToValue()];
            return quoteContext == ExpansionQuoteContext.HereDocument
                ? scope.Effects.ReportHereDocumentParameterFailureAsync(name, [message], scope,
                    new ExpansionFailure(ExpansionFailureKind.RequiredParameter))
                : scope.Effects.ReportParameterExpansionFailureAsync(name, [message], scope, ExpansionFailureKind.RequiredParameter);
        }

        async Task AppendParameterWordAsync()
        {
            if (quoteContext == ExpansionQuoteContext.HereDocument)
            {
                ExpandedWordBuilder.HereDocumentOperand? boundary =
                    scope.ExpansionOrigin == LegacySubstitutionOrigin.HereDocument && !output.IsParameterOperand
                    ? output.BeginHereDocumentOperand() : null;
                await ExpandHereDocumentOperandAsync(parsed.Word, GetScanContext(), scope, output)
                    .ConfigureAwait(false);
                if (boundary is { } selected && scope.CanExpand)
                    output.EndHereDocumentOperand(selected);
                return;
            }

            var purpose = output.Purpose switch
            {
                ExpansionPurpose.IndexedCompound => ExpansionPurpose.IndexedCompoundOperand,
                ExpansionPurpose.ParameterReplacement => ExpansionPurpose.Scalar,
                _ => output.Purpose,
            };
            var emptyPolicy = purpose switch
            {
                ExpansionPurpose.Scalar when output.EmptyPolicy == ImplicitEmptyPolicy.PreserveAggregate => output.EmptyPolicy,
                ExpansionPurpose.Scalar or ExpansionPurpose.CaseSubject or ExpansionPurpose.ConditionalScalar
                    or ExpansionPurpose.ConditionalPattern or ExpansionPurpose.CasePattern
                    or ExpansionPurpose.Assignment or ExpansionPurpose.AssociativeCompound
                    or ExpansionPurpose.IndexedCompoundOperand or ExpansionPurpose.Arithmetic
                    or ExpansionPurpose.ArithmeticSource => ImplicitEmptyPolicy.Preserve,
                _ => ImplicitEmptyPolicy.Remove,
            };
            var operand = await ExpandOperatorWordAsync(
                    parsed.Word, GetScanContext(), scope, quoteContext, purpose,
                    emptyPolicy, assignmentTildes ? TildeExpansion.Assignment : TildeExpansion.Leading,
                    enclosingWord: output)
                .ConfigureAwait(false);
            if (scope.CanExpand)
                output.AppendSelectedOperand(operand, allowWordSplitting, globQuoted, quoteContext);
        }

        ScopedEvaluation GetSelectionScope() =>
            selectorDelimiters != null ? scope with { EchoSelectorOperands = true } : scope;

        ShellScanContext GetScanContext()
        {
            if (scanContext != null)
                return scanContext;
            scanContext = CreateExpansionScanContext(scope);
            scanContext.ExtendedQuotesDisabled = extendedQuotesDisabledAtRead;
            return scanContext;
        }

        async Task EchoSelectorDelimitersAsync(int visits)
        {
            if (selectorCaptures.Captures is not { } captures)
                return;
            for (var visit = 0; visit < visits && scope.Effects.CanEchoCaptureSource; visit++)
            {
                foreach (var capture in captures)
                    await scope.Effects.EchoCaptureDocumentsAsync(capture).ConfigureAwait(false);
            }
        }

        SelectorCaptureSelection ReadSelectorCaptures()
        {
            if (selectorDelimiters == null)
                return default;
            var memory = scope.Effects.Memory;
            var workspace = memory.Workspace;
            var before = workspace.Bytes;
            List<CommandSubstitutionSyntax>? captures = null;
            try
            {
                foreach (var span in selectorDelimiters)
                {
                    var source = segment[span];
                    for (var next = 0; next < source.Length;)
                    {
                        var position = FunctionDefinitionFormatter.FindNextCapture(source, GetScanContext(), next, readAheadOnly: false,
                            scope.Effects.CancellationToken, out var capture);
                        if (position < 0)
                            break;
                        next = position + capture.Length;
                        if (capture.Substitution is not CommandSubstitutionSyntax.Parsed { Script.HasHereDocuments: true })
                            continue;
                        if (captures == null)
                        {
                            const int initialCapacity = 4;
                            memory.Charge(32 + MemoryCapacity.ArrayBackingBytes<CommandSubstitutionSyntax>(initialCapacity));
                            captures = new List<CommandSubstitutionSyntax>(initialCapacity);
                        }
                        else
                            memory.PrepareListCapacity(captures, 1);
                        captures.Add(capture.Substitution);
                    }
                }
                return new SelectorCaptureSelection(workspace, workspace.Bytes - before, captures);
            }
            catch
            {
                workspace.Resize(before);
                throw;
            }
        }

        async ValueTask<ParameterValue> ReadParameterAsync()
        {
            var budget = scope.Effects.Memory;
            if (parsed.Kind is BracedParameterOperatorKind.NamesAt or BracedParameterOperatorKind.NamesStar)
            {
                var prefix = parsed.Name;
                var decodedPrefix = Ascii.IsValid(prefix.AsSpan()) ? (BindingName?)null
                    : BindingNameExpansion.FromValue(prefix.ToValue(), budget);
                List<ShellValue>? names = null;
                HashSet<BindingName>? selected = null;
                var function = scope.Context.FunctionContext;
                while (function != null && function.Locals.NonEmptySavedBindings == null)
                    function = function.Enclosing;

                // The active store has unique names. Only saved bindings can repeat them.
                using var selectionMemory = function == null ? null : new MemoryCapacity(budget.Budget, 0);
                AddNames(scope.Variables.AssignedNames);
                for (; function != null; function = function.Enclosing)
                    if (function.Locals.NonEmptySavedBindings is { } saved)
                        AddNames(saved.AssignedNames);

                names?.Sort(ShellValue.ByteOrder);
                return new ParameterValue(parsed.Kind == BracedParameterOperatorKind.NamesAt
                    ? VariableReferenceKind.At : VariableReferenceKind.Star, names is null ? [] : names, names != null, null, null);

                void AddNames(IEnumerable<BindingName> assigned)
                {
                    foreach (var name in assigned)
                    {
                        scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                        if (!name.StartsWith(prefix.AsSpan(), decodedPrefix, budget) || selected?.Contains(name) == true)
                            continue;
                        if (selectionMemory != null)
                        {
                            budget.Charge(selectionMemory, Variables.BindingNameSelectionBytes);
                            (selected ??= []).Add(name);
                        }
                        var matches = names ??= [];
                        budget.PrepareListCapacity(matches, 1);
                        if (name.NeedsValueEncoding)
                            budget.Charge(MemoryCapacity.ArrayBackingBytes<byte>(name.ByteLength));
                        matches.Add(name.ToValue());
                    }
                }
            }

            var name = parsed.Name;
            var syntax = preparedReference is { } reference
                ? new ParameterReadSyntax(name, SpecialParameterKind.None, reference)
                : ReadSyntax(name, GetSpecialParameterKind(name.AsSpan()));
            if (parsed.Modifier != ParameterModifier.Indirect
                || parsed.Kind == BracedParameterOperatorKind.None && syntax.Reference is { IsAggregate: true })
                return await ReadValueAsync(syntax, parsed.Modifier).ConfigureAwait(false);

            // A bare nameref initially supplies its referent's spelling. Value operators
            // can use that referent to select an array or inspect a scalar binding.
            if (syntax.Reference is { Kind: VariableReferenceKind.Name } binding
                && scope.Variables.HasNamerefAttribute(binding.Name))
            {
                var found = scope.Variables.TryResolveReadBinding(binding.Name,
                    BindingResolution.LastExpansionNameref, out var terminal);
                var projected = found && terminal.IsArrayNameref;
                if (projected)
                    found = TryFollowArrayNamerefProjections(ref terminal, scope, BindingResolution.LastExpansionNameref,
                        MissingProjectedLiteral.Unassigned);
                var referent = ShellValue.Empty;
                if (found && terminal.IsArrayNameref)
                {
                    if (terminal.Owner.IndexedArrays.TryGetValue(terminal.Name, out var array))
                    {
                        referent = GetIndexedArrayNamerefSpelling(array.MaxIndex);
                        found = !referent.IsEmpty;
                        if (parsed.Kind == BracedParameterOperatorKind.None)
                            referent = UnquoteIndexedNamerefSpelling(referent);
                    }
                }
                else if (found && terminal.Owner.TryGetNameref(terminal.Name, out referent))
                    found = !referent.IsEmpty;
                else if (found && projected)
                {
                    referent = terminal.Name.ToValue();
                    if (parsed.Kind == BracedParameterOperatorKind.None)
                        referent = UnquoteIndexedNamerefSpelling(referent);
                }
                else
                    found = false;
                if (!found)
                {
                    await ReportParameterTargetFailureAsync([name.ToValue()], "invalid indirect expansion").ConfigureAwait(false);
                    return new ParameterValue(VariableReferenceKind.Name, [], false, null, null);
                }
                var initial = new ParameterValue(VariableReferenceKind.Name, [referent], true, null, null);
                if (!ReachesOperatorSelection(initial))
                    return initial;
                if (removesPattern)
                    initialRemovalValue = initial;
                return await SelectOperatorValueAsync(
                    ReadSyntax(ShellSource.FromBytes(referent.Bytes), GetSpecialParameterKind(referent.Bytes.Span)),
                    initial, referent, fromNameref: true)
                    .ConfigureAwait(false);
            }

            var source = await ReadValueAsync(syntax, ParameterModifier.None).ConfigureAwait(false);
            if (!scope.CanExpand)
                return source;
            if (!source.IsSet)
            {
                if (selectorDelimiters != null)
                    await EchoSelectorDelimitersAsync(2).ConfigureAwait(false);
                if (source.Kind is VariableReferenceKind.At or VariableReferenceKind.Star)
                    return new ParameterValue(VariableReferenceKind.Name, [ShellValue.Empty], false, null, null);
                if (syntax.Special == SpecialParameterKind.Positional)
                    return source;
                // A selected element can be absent while its base variable still exists.
                if (syntax.Reference is { Kind: VariableReferenceKind.Element } && source.Target is { } location
                    && (location.ReadOwner ?? scope.Variables).HasBindingOrAttributes(location.Name))
                    return source;
                await ReportParameterTargetFailureAsync([name.ToValue()], "invalid indirect expansion").ConfigureAwait(false);
                return source;
            }

            var targetName = JoinIndirectFields(source);
            var targetSource = ShellSource.FromBytes(targetName.Bytes);
            indirectName = targetSource;
            var target = ParseBracedParameterExpression(targetSource, scope.Effects.Memory);
            var special = GetSpecialParameterKind(targetName.Bytes.Span);
            if (target.Kind != BracedParameterOperatorKind.None || target.Modifier != ParameterModifier.None
                || special == SpecialParameterKind.None
                    && (targetName.IsEmpty || !VariableNames.IsNameStart((char)targetName.Bytes.Span[0])))
            {
                await ReportParameterTargetFailureAsync([targetName], "invalid variable name").ConfigureAwait(false);
                return new ParameterValue(VariableReferenceKind.Name, [], false, null, null);
            }

            var targetSyntax = ReadSyntax(targetSource, special);
            var value = await ReadValueAsync(targetSyntax, ParameterModifier.None).ConfigureAwait(false);
            if (special == SpecialParameterKind.BackgroundProcess && scope.Effects.NounsetEnabled)
            {
                // Indirection expands the selected spelling before reaching the outer operator.
                await scope.Effects.ReportIndirectUnboundParameterAsync(ShellValue.FromText("$!"), scope,
                    quoteContext == ExpansionQuoteContext.HereDocument).ConfigureAwait(false);
                if (scope.CanExpand)
                    await ReportBadSubstitutionAsync(renderCaptures: true).ConfigureAwait(false);
                return value;
            }
            // A quoted star join supplies no name value when its selected aggregate is empty.
            // Indirect positional star also joins in unsplit scalar contexts.
            if (scope.Effects.NounsetEnabled && !value.IsSet && value.Kind == VariableReferenceKind.Star
                && (quoteContext != ExpansionQuoteContext.Unquoted
                    || special == SpecialParameterKind.Star && !allowWordSplitting))
                return new ParameterValue(VariableReferenceKind.Name, [ShellValue.Empty], false, value.Source, value.Target);
            if (!scope.CanExpand || !ReachesOperatorSelection(value))
                return value;

            if (removesPattern)
                initialRemovalValue = value;
            // A source selector can mutate the first target before changing its kind.
            var initialScalar = value.RangeSource != null && syntax.Reference is { Kind: VariableReferenceKind.Element }
                ? JoinIndirectFields(value) : value.Value;
            var nextSource = await ReadValueAsync(syntax, ParameterModifier.None).ConfigureAwait(false);
            if (!scope.CanExpand)
                return value;
            if (!nextSource.IsSet)
                return new ParameterValue(VariableReferenceKind.Name, [ShellValue.Empty],
                    parsed.Kind != BracedParameterOperatorKind.Transform, null, null);
            var selectedName = JoinIndirectFields(nextSource);
            var selectedSyntax = selectedName.Equals(targetName) ? targetSyntax
                : ReadSyntax(ShellSource.FromBytes(selectedName.Bytes), GetSpecialParameterKind(selectedName.Bytes.Span));
            return await SelectOperatorValueAsync(selectedSyntax, value, initialScalar, fromNameref: false).ConfigureAwait(false);

            bool ReachesOperatorSelection(ParameterValue initial) => parsed.Kind switch
            {
                BracedParameterOperatorKind.Transform => initial.IsSet || transform is (byte)'a' or (byte)'A',
                BracedParameterOperatorKind.Substring => initial.IsSet && !parsed.Word.IsEmpty,
                _ when projectsWithPattern => initial.IsSet,
                _ => removesPattern && ReachesRemoval(initial),
            };

            ShellValue JoinIndirectFields(ParameterValue source)
            {
                if (source.Kind is not (VariableReferenceKind.At or VariableReferenceKind.Star))
                    return source.Value;
                var joined = new ExpandedWordBuilder(scope.Variables, budget, ExpansionPurpose.Scalar, ImplicitEmptyPolicy.Preserve, scope.Effects.CancellationToken);
                var fields = source.SelectedFields;
                // Positional @ joins with spaces; array @ also uses spaces when IFS is empty.
                if (source.Kind == VariableReferenceKind.At
                    && (source.RangeSource is ParameterSource.Positional || FieldSeparators.FromVariables(scope.Variables).IsEmpty))
                    joined.AppendFields(fields, allowWordSplitting: false, globQuoted: true, ExpansionQuoteContext.DoubleQuoted);
                else
                    joined.AppendJoinedFields(fields, allowWordSplitting: false, globQuoted: true);
                return ExpandedWord.JoinValuesWithSpaces(joined.Build(), budget);
            }

            static ShellValue UnquoteIndexedNamerefSpelling(ShellValue spelling)
            {
                var bytes = spelling.Bytes.Span;
                if (bytes.Length < 2 || !bytes.Contains(CaseQuoting.CaseQuoteEscape))
                    return spelling;

                // A bare indirect expansion consumes quote bytes from the projected index spelling.
                Span<byte> decoded = stackalloc byte[sizeof(long)];
                var written = 0;
                for (var index = 0; index < bytes.Length; index++)
                {
                    if (bytes[index] == CaseQuoting.CaseQuoteEscape)
                        index++;
                    if (index < bytes.Length)
                        decoded[written++] = bytes[index];
                }
                return written switch
                {
                    0 => ShellValue.Empty,
                    1 => ShellValue.FromByte(decoded[0]),
                    _ => ShellValue.FromBytes(decoded[..written].ToArray()),
                };
            }

            async ValueTask<ParameterValue> SelectOperatorValueAsync(
                ParameterReadSyntax selected, ParameterValue initial, ShellValue initialScalar, bool fromNameref)
            {
                VariableBinding? selectedBinding = null;
                var useSelectedValue = selected.Special is SpecialParameterKind.At or SpecialParameterKind.Star
                    || selected.Reference is { Kind: VariableReferenceKind.Element, Subscript.IsEmpty: false };
                if (!useSelectedValue && selected.Reference is { Kind: not VariableReferenceKind.Element } reference)
                {
                    if (scope.Variables.TryResolveBinding(reference.Name, selectOwner: null, out var binding)
                        && binding.Reference.Kind == VariableReferenceKind.Name && binding.Owner.HasBinding(binding.Name))
                    {
                        selectedBinding = binding;
                        useSelectedValue = binding.Owner.IndexedArrays.ContainsKey(binding.Name)
                            || binding.Owner.AssociativeArrays.ContainsKey(binding.Name);
                    }
                }
                if (!useSelectedValue)
                {
                    if (fromNameref && selectedBinding == null && selected.Reference is { IsAggregate: true } missingAggregate
                        && (projectsWithPattern || transform is (byte)'k' or (byte)'K' || transformsValue))
                    {
                        var fieldJoin = missingAggregate.Kind == VariableReferenceKind.At
                            ? ParameterFieldJoin.IfsOrSpace : ParameterFieldJoin.Default;
                        // Pattern operands are reached from the initial nameref even when the selected array is absent.
                        return new ParameterValue(missingAggregate.Kind, [ShellValue.Empty], projectsWithPattern, null, null)
                            { FieldJoin = fieldJoin };
                    }
                    var fieldKind = VariableReferenceKind.Name;
                    var isSet = initial.IsSet;
                    var declarationOnly = false;
                    if (!fromNameref && parsed.Kind == BracedParameterOperatorKind.Substring
                        && selected.Reference is { Kind: VariableReferenceKind.At })
                        fieldKind = VariableReferenceKind.At;
                    if (inspection && selected.Reference is { } inspected)
                    {
                        if (fromNameref)
                        {
                            // The spelling remains available even when the selected declaration has no value.
                            declarationOnly = transform == 'A' && selectedBinding is { } variable
                                && variable.Owner.IsUnassignedScalar(variable.Name);
                        }
                        else if (inspected.Kind == VariableReferenceKind.At)
                        {
                            fieldKind = VariableReferenceKind.At;
                            // An absent attribute list contributes no field for a selected @.
                            isSet = transform != 'a' && isSet;
                        }
                        else if (inspected.Kind == VariableReferenceKind.Star && !isSet && selectedBinding == null)
                            fieldKind = VariableReferenceKind.Star;
                        else if (inspected.Kind == VariableReferenceKind.Name && !isSet)
                            selectedBinding = null;
                    }
                    return new ParameterValue(fieldKind, [initialScalar], isSet, null, null)
                        { InspectionBinding = selectedBinding, InspectionDeclarationOnly = declarationOnly };
                }

                var value = await ReadValueAsync(selected, ParameterModifier.None).ConfigureAwait(false);
                var join = ParameterFieldJoin.Default;
                // The initial read determines whether the enclosing word recognizes
                // separate at fields. A newly selected at aggregate still uses its
                // operator's separators without introducing that word-level behavior.
                if (value.RangeSource is ParameterSource.Positional
                    && (removesPattern || parsed.Kind is BracedParameterOperatorKind.Transform or BracedParameterOperatorKind.Substring))
                {
                    var ifs = FieldSeparators.FromVariables(scope.Variables);
                    if (initial.Kind != VariableReferenceKind.At || !ifs.IsEmpty && !ifs.Bytes.Span.Contains((byte)' '))
                        join = ParameterFieldJoin.Space;
                }
                else if (value.Kind == VariableReferenceKind.At && initial.Kind != VariableReferenceKind.At)
                    join = ParameterFieldJoin.IfsOrSpace;
                else if (fromNameref && value.Kind == VariableReferenceKind.Star && allowWordSplitting
                    && quoteContext == ExpansionQuoteContext.Unquoted
                    && value.RangeSource is (ParameterSource.Indexed or ParameterSource.Associative
                        or ParameterSource.LiteralSlice { Source: ParameterSource.Indexed or ParameterSource.Associative }))
                {
                    if (parsed.Kind == BracedParameterOperatorKind.Substring)
                        join = ParameterFieldJoin.SpaceWithEmptyIfs;
                    else if ((projectsWithPattern || transformsValue || transform == 'k')
                        && FieldSeparators.FromVariables(scope.Variables).IsEmpty)
                        join = ParameterFieldJoin.Space;
                }
                // Pattern and arithmetic operands are reached according to the first read.
                var emptySerialization = fromNameref && transform == 'K'
                    && value.RangeSource is (ParameterSource.Indexed { Array.IsInitialized: true, Array.Count: 0 }
                        or ParameterSource.Associative { Array.IsInitialized: true, Array.Count: 0 });
                return value with
                {
                    FieldJoin = join,
                    IsSet = parsed.Kind == BracedParameterOperatorKind.Transform ? value.IsSet || emptySerialization : initial.IsSet
                };
            }

            ParameterReadSyntax ReadSyntax(ShellSource name, SpecialParameterKind special) =>
                new(name, special, special == SpecialParameterKind.None
                    && VariableReference.TryParse(name, budget, out var reference) ? reference : null);

            async ValueTask<ParameterValue> ReadValueAsync(ParameterReadSyntax syntax, ParameterModifier modifier)
            {
                if (syntax.Special != SpecialParameterKind.None)
                {
                    var special = ReadSpecialParameter(syntax.Name.AsSpan(), syntax.Special, scope);
                    if (modifier != ParameterModifier.Length)
                        return special;
                    var length = special.Kind is VariableReferenceKind.At or VariableReferenceKind.Star
                        ? special.Fields.Count : CountParameterCharacters(special.Fields[0], scope);
                    return new ParameterValue(VariableReferenceKind.Name,
                        [ShellValue.FromInteger(length)], special.IsSet || special.RangeSource is ParameterSource.Positional
                            || syntax.Special == SpecialParameterKind.BackgroundProcess,
                        null, null);
                }
                if (syntax.Reference is not { } reference)
                {
                    await ReportSubstitutionFailureAsync("unsupported special parameter", ExpansionFailureKind.Parameter)
                        .ConfigureAwait(false);
                    return new ParameterValue(VariableReferenceKind.Name, [], false, null, null);
                }

                if (reference.Kind == VariableReferenceKind.Element && reference.Subscript.Length == 0)
                {
                    await ReportBadSubstitutionAsync(renderCaptures: false).ConfigureAwait(false);
                    return new ParameterValue(reference.Kind, [], false, reference, null);
                }

                if (modifier == ParameterModifier.Length && reference.Kind == VariableReferenceKind.Name
                    && scope.Variables.TryReadPlainScalar(reference.Name, out var scalarValue))
                    return ReadCharacterLength(scalarValue, isSet: true, scope);

                if (modifier == ParameterModifier.None && parsed.Modifier == ParameterModifier.None
                    && (removesPattern || parsed.Kind == BracedParameterOperatorKind.Replace)
                    && reference.Kind == VariableReferenceKind.Name
                    && scope.Variables.TryReadPlainScalar(reference.Name, out var patternValue))
                {
                    scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                    return new ParameterValue(reference.Kind, [patternValue], true, reference, null);
                }

                if (reference.IsAggregate)
                {
                    var selected = await ResolveReadBindingAsync(reference,
                        modifier == ParameterModifier.Length ? ReferenceUse.Length : ReferenceUse.Read,
                        scope, scope.Variables).ConfigureAwait(false);
                    var variables = selected?.Owner ?? scope.Variables;
                    var resolved = selected is { Reference.Kind: VariableReferenceKind.Name } binding
                        ? binding.Name : BindingName.Empty;
                    if (modifier == ParameterModifier.Length)
                    {
                        var metadata = variables.GetArrayMetadata(resolved);
                        var scalarExists = metadata == null && variables.TryGetScalar(resolved, out _);
                        var length = metadata?.Count ?? (scalarExists ? 1 : 0);
                        return new ParameterValue(VariableReferenceKind.Name,
                            [ShellValue.FromInteger(length)], metadata?.IsInitialized == true || scalarExists, null, null);
                    }

                    // Operators that consume the array after expanding an operand keep the command-owned source.
                    var detachBorrowed = parsed.Kind is not (BracedParameterOperatorKind.None
                        or BracedParameterOperatorKind.UseDefault or BracedParameterOperatorKind.UseAlternate
                        or BracedParameterOperatorKind.AssignDefault or BracedParameterOperatorKind.ErrorIfUnset
                        or BracedParameterOperatorKind.Transform or BracedParameterOperatorKind.Substring);
                    if (detachBorrowed && parsed.Modifier == ParameterModifier.None
                        && (removesPattern || projectsWithPattern)
                        && variables.IsBorrowedBinding(resolved))
                    {
                        // Literal patterns and replacements cannot change the selected array before projection.
                        detachBorrowed = parsed.Word.AsSpan().IndexOfAny("$`~"u8) >= 0;
                    }
                    var (array, map) = variables.SelectExpansionArray(resolved, detachBorrowed);
                    ParameterSource.DeferredSlice? deferredSlice = null;
                    (long Offset, long? Length)? literalSliceBounds = null;
                    if (parsed.Kind == BracedParameterOperatorKind.Substring && (array?.Count ?? map?.Count) is > 0)
                    {
                        // An empty slice source skips its bounds. A nonempty source can stay
                        // borrowed when both reached bounds are already integer literals.
                        literalSliceBounds = ReadLiteralSliceBounds(parsed.Word, scope.Effects.CancellationToken);
                        if (literalSliceBounds == null)
                        {
                            // Indirection can evaluate more selectors before returning the final operand.
                            if (parsed.Modifier == ParameterModifier.Indirect)
                                (array, map) = variables.SelectExpansionArray(resolved, detachBorrowed: true);
                            else if (selected is { } sliceBinding && variables.IsBorrowedBinding(resolved))
                                deferredSlice = new ParameterSource.DeferredSlice(sliceBinding);
                        }
                    }
                    var scalar = ShellValue.Empty;
                    var count = array?.Count ?? map?.Count ?? (variables.TryGetScalar(resolved, out scalar) ? 1 : 0);

                    if (modifier == ParameterModifier.None)
                    {
                        ParameterSource? source = deferredSlice != null ? deferredSlice
                            : array != null ? new ParameterSource.Indexed(array)
                            : map != null ? new ParameterSource.Associative(map) : null;
                        if (source != null && literalSliceBounds is { } bounds)
                            source = new ParameterSource.LiteralSlice(source, bounds.Offset, bounds.Length);
                        return new ParameterValue(reference.Kind, source == null && count != 0 ? [scalar] : [], count != 0, reference, null)
                            { RangeSource = source, InspectionBinding = inspection ? selected : null };
                    }

                    if (count == 0)
                        return new ParameterValue(reference.Kind, [], false, reference, null);
                    var keys = array?.PresentKeys ?? map?.PresentKeys;
                    if (keys == null)
                        return new ParameterValue(reference.Kind, [ShellValue.FromInteger(0)], true, reference, null);

                    // Indirect aggregate keys are consumed synchronously. The word builder
                    // owns the emitted fields and admits any retained or copied backing.
                    return new ParameterValue(reference.Kind, [], true, reference, null)
                        { RangeSource = new ParameterSource.Keys(keys, count) };
                }

                var target = await ResolveReferenceAsync(reference,
                        modifier == ParameterModifier.Length ? ReferenceUse.Length
                            : parsed.Kind == BracedParameterOperatorKind.AssignDefault ? ReferenceUse.DefaultRead : ReferenceUse.Read,
                        GetSelectionScope(), arithmeticPurpose)
                    .ConfigureAwait(false);
                if (target is ResolvedVariableReference.AggregateNameref aggregate)
                    return ReadBracedAggregateNameref(aggregate, reference, modifier);
                var value = ShellValue.Empty;
                var isSet = target != null && target.TryRead(scope.Variables, out value);
                if (target is { Name.IsEmpty: true } && reference.Kind == VariableReferenceKind.Name
                    && parsed.Kind == BracedParameterOperatorKind.AssignDefault && modifier == ParameterModifier.None)
                {
                    // A failed local lookup can still see the original global nameref spelling.
                    var global = scope.Context.GetGlobalBindingOwner(reference.Name, scope.Variables);
                    isSet = !ReferenceEquals(global, scope.Variables) && global.TryGetNameref(reference.Name, out value);
                }
                if (modifier != ParameterModifier.Length)
                    return new ParameterValue(reference.Kind, [value], isSet, reference, target);

                if (!isSet && scope.Effects.NounsetEnabled && reference.Kind == VariableReferenceKind.Element && target != null)
                    isSet = HasAssignedBase(target, scope.Variables);
                return ReadCharacterLength(value, isSet, scope);

                static ParameterValue ReadCharacterLength(ShellValue value, bool isSet, ScopedEvaluation scope) =>
                    new(VariableReferenceKind.Name, [ShellValue.FromInteger(CountParameterCharacters(value, scope))], isSet, null, null);

                // Special parameters are values, not assignable variable locations.
                static ParameterValue ReadSpecialParameter(ReadOnlySpan<byte> name, SpecialParameterKind kind, ScopedEvaluation scope)
                {
                    if (kind is SpecialParameterKind.At or SpecialParameterKind.Star)
                        return new ParameterValue(kind == SpecialParameterKind.At ? VariableReferenceKind.At : VariableReferenceKind.Star,
                            scope.Variables.PositionalParameters, scope.Variables.PositionalParameters.Count != 0, null, null)
                            { RangeSource = new ParameterSource.Positional(scope.Variables.PositionalParameters, scope.Variables.ArgumentZero) };

                    var value = ShellValue.Empty;
                    var isSet = true;
                    switch (kind)
                    {
                        case SpecialParameterKind.Status:
                            value = ShellValue.FromInteger(scope.Effects.LastExitCode ?? 0);
                            break;
                        case SpecialParameterKind.Count:
                            value = ShellValue.FromInteger(scope.Variables.PositionalParameters.Count);
                            break;
                        case SpecialParameterKind.Flags:
                            value = scope.Effects.ShellOptionFlags;
                            break;
                        case SpecialParameterKind.ShellIdentity:
                            value = ShellValue.FromInteger(scope.Effects.ShellIdentity);
                            break;
                        case SpecialParameterKind.BackgroundProcess:
                            // Background execution is not supported, so no shell-owned job can set this parameter.
                            isSet = false;
                            break;
                        case SpecialParameterKind.Positional:
                            // Overflowing decimal positions are syntactically valid but have no argument.
                            isSet = Integers.TryParseNumber(name, out var position)
                                && position <= scope.Variables.PositionalParameters.Count;
                            if (isSet)
                                value = position == 0 ? scope.Variables.ArgumentZero : scope.Variables.PositionalParameters[(int)position - 1];
                            break;
                    }
                    return new ParameterValue(VariableReferenceKind.Name, [value], isSet, null, null);
                }
            }

            ParameterValue ReadBracedAggregateNameref(
                ResolvedVariableReference.AggregateNameref target, VariableReference source, ParameterModifier modifier)
            {
                var length = modifier == ParameterModifier.Length;
                if (length && !scope.Effects.NounsetEnabled)
                    return new ParameterValue(VariableReferenceKind.Name, [ShellValue.FromInteger(0)], true, null, null);

                var aggregate = ReadAggregateNamerefFields(target);
                if (length)
                {
                    var measured = aggregate.IsSet && aggregate.RangeSource != null
                        ? JoinFields(aggregate, readingLength: true)
                        : ShellValue.FromInteger(CountParameterCharacters(aggregate.Value, scope));
                    return new ParameterValue(VariableReferenceKind.Name, [measured], true, null, null);
                }
                var value = ShellValue.Empty;
                if (aggregate.IsSet && (!inspection || transform is (byte)'k' or (byte)'K'))
                    value = aggregate.RangeSource == null ? aggregate.Value : JoinFields(aggregate, readingLength: false);
                return new ParameterValue(VariableReferenceKind.Name, [value], aggregate.IsSet, source, null)
                    { AggregateNamerefProjection = true };

                ShellValue JoinFields(ParameterValue fields, bool readingLength)
                {
                    var at = fields.Kind == VariableReferenceKind.At;
                    var ifs = FieldSeparators.FromVariables(scope.Variables);
                    var hereDocument = quoteContext == ExpansionQuoteContext.HereDocument;
                    var assignment = !hereDocument && output.Purpose is (ExpansionPurpose.Assignment or ExpansionPurpose.IndexedCompound
                        or ExpansionPurpose.IndexedCompoundOperand or ExpansionPurpose.AssociativeCompound);
                    var projectsValue = parsed.Kind is not (BracedParameterOperatorKind.None or BracedParameterOperatorKind.UseDefault
                        or BracedParameterOperatorKind.UseAlternate or BracedParameterOperatorKind.AssignDefault
                        or BracedParameterOperatorKind.ErrorIfUnset);
                    // Value operators in an unquoted assignment see Bash's protected scalar spelling.
                    var slice = parsed.Kind == BracedParameterOperatorKind.Substring;
                    var indexedSlice = slice && (output.Purpose == ExpansionPurpose.IndexedCompound
                        || output.Purpose == ExpansionPurpose.IndexedCompoundOperand
                            && (!at || !ifs.HasNonSpaceFirst));
                    var encode = !readingLength && projectsValue && assignment && !indexedSlice
                        && quoteContext == ExpansionQuoteContext.Unquoted;
                    var separator = scope.Variables.FirstFieldJoin(ifs);
                    var commandSlice = slice && !readingLength && output.Purpose == ExpansionPurpose.Normal
                        && quoteContext == ExpansionQuoteContext.Unquoted;
                    // An at projection in a selected operand can receive the quoted assignment join.
                    var quotedOperandAt = commandSlice && at && output.IsParameterOperand && !ifs.IsEmpty
                        && separator.Bytes.Span is not [(byte)' '];
                    if (quotedOperandAt || at && (ifs.IsEmpty || assignment && !indexedSlice || hereDocument && !projectsValue)
                        || !readingLength && ifs.IsEmpty && (allowWordSplitting || commandSlice || indexedSlice
                            && quoteContext == ExpansionQuoteContext.Unquoted))
                        separator = SpaceSeparator;
                    var quotedScalar = quoteContext == ExpansionQuoteContext.DoubleQuoted && (!assignment || projectsValue)
                        || hereDocument && projectsValue;
                    var markEmpty = at && !readingLength && (encode || quotedOperandAt || quotedScalar && fields.FieldCount > 1);
                    var quoteFields = at && !readingLength && quotedScalar && quoteContext == ExpansionQuoteContext.DoubleQuoted
                        && (slice || parsed.Kind == BracedParameterOperatorKind.None)
                        && separator.Bytes.Span is [CaseQuoting.CaseQuoteEscape];
                    var decodeUnquotedFields = slice && !readingLength && !encode && !quotedOperandAt
                        && quoteContext == ExpansionQuoteContext.Unquoted && (indexedSlice || commandSlice)
                        && (ifs.CaseQuoteDelimiters & CaseQuoteBytes.Escape) != 0;
                    var protectNull = decodeUnquotedFields && (ifs.CaseQuoteDelimiters & CaseQuoteBytes.Null) == 0;
                    var memory = scope.Effects.Memory;
                    using var joined = new ByteMemoryBuilder(0, memory.Budget);
                    var first = true;
                    foreach (var field in fields.SelectedFields)
                    {
                        scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                        if (!first)
                        {
                            if (encode && !at)
                                AppendEncoded(separator.Bytes.Span);
                            else
                                joined.Append(separator.Bytes);
                        }
                        first = false;
                        if (markEmpty && field.IsEmpty)
                            joined.Append(CaseQuoting.CaseQuoteNull);
                        else if (encode)
                            AppendEncoded(field.Bytes.Span);
                        else if (quoteFields || quotedOperandAt)
                            AppendQuoted(field.Bytes.Span);
                        else if (protectNull)
                            AppendWithProtectedNulls(field.Bytes.Span);
                        else
                            joined.Append(field.Bytes);
                    }
                    if (decodeUnquotedFields || quotedOperandAt)
                        joined.Truncate(ShellEscapeDecoder.RemoveQuoteEscapes(joined.WrittenSpan,
                            QuoteEscapeRemoval.ControlBytes, scope.Effects.CancellationToken));
                    if (quoteFields && joined.Length > 1)
                    {
                        // The aggregate is read as one scalar before an operator selects its bounds.
                        var bytes = joined.WrittenSpan;
                        var written = 0;
                        for (var read = 0; read < bytes.Length;)
                        {
                            scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                            if (bytes[read] == CaseQuoting.CaseQuoteEscape)
                            {
                                read++;
                                if (read == bytes.Length)
                                    break;
                            }
                            var length = Utf8Text.FirstCharacterLength(bytes[read..]);
                            bytes.Slice(read, length).CopyTo(bytes[written..]);
                            written += length;
                            read += length;
                        }
                        joined.Truncate(written);
                    }
                    if (readingLength)
                        return ShellValue.FromInteger(CountParameterCharacters(ShellValue.FromBytes(joined.ToMemory()), scope));
                    if (encode && joined.Length == 0)
                        joined.Append(CaseQuoting.CaseQuoteNull);
                    if (joined.Length == 0)
                        return ShellValue.Empty;
                    memory.Charge(32L + joined.Capacity);
                    return ShellValue.FromBytes(joined.ToMemory());

                    void AppendQuoted(ReadOnlySpan<byte> bytes)
                    {
                        while (!bytes.IsEmpty)
                        {
                            scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                            var length = Utf8Text.FirstCharacterLength(bytes);
                            joined.Append(CaseQuoting.CaseQuoteEscape);
                            joined.Append(bytes[..length]);
                            bytes = bytes[length..];
                        }
                    }

                    void AppendWithProtectedNulls(ReadOnlySpan<byte> bytes)
                    {
                        while (bytes.IndexOf(CaseQuoting.CaseQuoteNull) is >= 0 and var index)
                        {
                            scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                            joined.Append(bytes[..index]);
                            joined.Append(CaseQuoting.CaseQuoteEscape);
                            joined.Append(CaseQuoting.CaseQuoteNull);
                            bytes = bytes[(index + 1)..];
                        }
                        joined.Append(bytes);
                    }

                    void AppendEncoded(ReadOnlySpan<byte> bytes)
                    {
                        // An isolated quoted null survives as one marker rather than an escaped byte.
                        if (bytes is [CaseQuoting.CaseQuoteNull])
                        {
                            joined.Append(bytes);
                            return;
                        }
                        foreach (var item in bytes)
                        {
                            if (slice && item is (CaseQuoting.CaseQuoteEscape or CaseQuoting.CaseQuoteNull))
                            {
                                joined.Append(item);
                                continue;
                            }
                            if (item == CaseQuoting.CaseQuoteEscape)
                            {
                                if (transform == 'E')
                                    joined.Append(item);
                                continue;
                            }
                            if ((item != (byte)' ' || !ifs.IsEmpty) && (item != CaseQuoting.CaseQuoteNull || transform != 'E'))
                                joined.Append(CaseQuoting.CaseQuoteEscape);
                            joined.Append(item);
                        }
                    }
                }
            }
        }

        Task ReportSubstitutionFailureAsync(string message, ExpansionFailureKind kind) =>
            scope.Effects.ReportFatalExpansionAsync(
                [ShellValue.FromText("${"), ShellValue.FromBytes(content.Bytes), ShellValue.FromText("}")],
                [ShellValue.FromText(message)], kind, scope);

        async Task ReportBadSubstitutionAsync(bool renderCaptures)
        {
            if (quoteContext == ExpansionQuoteContext.HereDocument)
            {
                await ReportParameterSyntaxAsync(segment.ToValue(), missingBrace: false, scope, hereDocument: true)
                    .ConfigureAwait(false);
                return;
            }

            var budget = scope.Effects.Memory.Budget;
            using var rendered = renderCaptures && scanContext?.HasCommandSubstitutionLookahead == true
                ? new ByteMemoryBuilder(0, budget) : null;
            var spelling = content.ToValue();
            if (rendered != null)
            {
                if (!FunctionDefinitionFormatter.TryAppendSourceWithCaptures(content, GetScanContext(), rendered,
                        budget, scope.Effects.CancellationToken))
                    throw new ByteMemoryBuilder.LimitExceededException();
                spelling = ShellValue.FromBytes(rendered.ToMemory());
            }
            ReadOnlySpan<ShellValue> subject = [ShellValue.FromText("${"), spelling, ShellValue.FromText("}")];
            ReadOnlySpan<ShellValue> message = [ShellValue.FromText("bad substitution")];
            await scope.Effects.ReportParameterExpansionFailureAsync(subject, message, scope, ExpansionFailureKind.WordSyntax)
                .ConfigureAwait(false);
        }

        Task ReportParameterTargetFailureAsync(ReadOnlySpan<ShellValue> subject, string message) =>
            scope.Effects.ReportParameterExpansionFailureAsync(subject, [ShellValue.FromText(message)], scope, ExpansionFailureKind.ParameterTarget);

        void Emit(IEnumerable<ShellValue> fields) => EmitFields(fields, projected: false);

        void EmitFields(IEnumerable<ShellValue> fields, bool projected)
        {
            MarkAggregateStarSplit();
            if (parsed.Modifier == ParameterModifier.Length
                || parsed.Modifier == ParameterModifier.None && parsed.Kind == BracedParameterOperatorKind.None
                    && GetSpecialParameterKind(parsed.Name.AsSpan()) is SpecialParameterKind.Status
                        or SpecialParameterKind.Count or SpecialParameterKind.ShellIdentity)
            {
                output.AppendIntegerExpansion(parameter.Value, allowWordSplitting, globQuoted, quoteContext);
                return;
            }
            var fieldJoin = parameter.FieldJoin;
            if (projected && projectsWithPattern && output.Purpose == ExpansionPurpose.Assignment
                && quoteContext == ExpansionQuoteContext.Unquoted && parameter.Kind == VariableReferenceKind.At)
                fieldJoin = parsed.Kind == BracedParameterOperatorKind.Replace && parameter.RangeSource is ParameterSource.Positional
                    ? ParameterFieldJoin.Space : ParameterFieldJoin.AssignmentSpace;
            else if (projected && transformsValue && UsesDeclarationStarJoin(parameter.Kind, quoteContext, output, scope))
                fieldJoin = ParameterFieldJoin.Space;
            else if (projected || parameter.RangeSource is ParameterSource.Keys && quoteContext == ExpansionQuoteContext.DoubleQuoted)
                fieldJoin = SelectAssignmentAtJoin(parameter, output, quoteContext,
                    transformsFields: projected && parsed.Kind == BracedParameterOperatorKind.Transform);
            if (!projected && parsed.Kind == BracedParameterOperatorKind.None && parameter.Kind == VariableReferenceKind.At
                && fieldJoin != ParameterFieldJoin.Default && quoteContext == ExpansionQuoteContext.DoubleQuoted
                && output.TryAppendQuotedAtWithControlIfs(fields, quoteContext,
                    FieldSeparators.FromVariables(scope.Variables), fieldJoin, markSingleEmpty: false))
                return;
            var appended = projected && indirectPositionalTransform
                ? TryAppendTransformedFieldJoin(parameter, fieldJoin, fields, output, scope, allowWordSplitting, globQuoted,
                    quoteContext, indirectPositional: true)
                : output.TryAppendSelectedFields(fieldJoin, fields, allowWordSplitting, globQuoted, quoteContext);
            if (appended)
                return;
            if (projected && parsed.Kind == BracedParameterOperatorKind.Transform && parameter.Kind == VariableReferenceKind.Star
                && parameter.RangeSource != null && quoteContext == ExpansionQuoteContext.DoubleQuoted)
            {
                output.AppendQuotedTransformedStarFields(fields);
                return;
            }
            if (output.Purpose == ExpansionPurpose.ConditionalPattern && quoteContext == ExpansionQuoteContext.Unquoted
                && parameter.Kind == VariableReferenceKind.Star && parameter.RangeSource is ParameterSource.Indexed or ParameterSource.Associative
                && parsed.Kind is BracedParameterOperatorKind.None or BracedParameterOperatorKind.Transform
                && FieldSeparators.FromVariables(scope.Variables).IsEmpty)
            {
                // These array joins retain literal pattern bytes when the join separator is empty.
                output.AppendSeparatedFields(fields, ShellValue.Empty, allowWordSplitting: false, globQuoted: true);
                return;
            }
            if (quoteContext == ExpansionQuoteContext.HereDocument && parameter.Kind == VariableReferenceKind.Star)
            {
                HereDocumentJoin? join = parsed.Kind switch
                {
                    BracedParameterOperatorKind.NamesStar => HereDocumentJoin.UnprotectedIfs,
                    BracedParameterOperatorKind.Replace or BracedParameterOperatorKind.UpperFirst
                        or BracedParameterOperatorKind.UpperAll or BracedParameterOperatorKind.LowerFirst
                        or BracedParameterOperatorKind.LowerAll => HereDocumentJoin.IfsBetweenProtectedValues,
                    BracedParameterOperatorKind.Transform => HereDocumentJoin.SpaceBetweenProtectedValues,
                    _ when removesPattern || parameter.RangeSource is ParameterSource.Keys => HereDocumentJoin.SpaceBetweenProtectedValues,
                    _ when parameter.RangeSource is ParameterSource.Positional => HereDocumentJoin.PositionalStar,
                    _ => null,
                };
                if (join is { } mode)
                {
                    output.AppendHereDocumentFields(fields, mode);
                    return;
                }
            }
            var source = (parameter.RangeSource, parsed.Kind) switch
            {
                _ when projected => AtFieldSource.Projected,
                (ParameterSource.Indexed or ParameterSource.Associative, _)
                    when parsed.Kind == BracedParameterOperatorKind.None || output.Purpose == ExpansionPurpose.CasePattern => AtFieldSource.Array,
                (ParameterSource.Positional, BracedParameterOperatorKind.None or BracedParameterOperatorKind.UseDefault
                    or BracedParameterOperatorKind.AssignDefault or BracedParameterOperatorKind.ErrorIfUnset) => AtFieldSource.Positional,
                _ => AtFieldSource.Other,
            };
            var preserveQuotedEmpty = parameter.Kind == VariableReferenceKind.Star
                ? !projected || parameter.RangeSource == null
                : projected && parameter.IsSet;
            AppendParameterFields(parameter.Kind, fields, output, allowWordSplitting, globQuoted, quoteContext, starSplit,
                source, preserveQuotedEmpty);
        }

        // Operand expansion may have changed which values the selected array holds.
        void EmitTransformedFields(Func<ShellValue, MemoryCapacity, ShellValue> project)
        {
            if (output.Purpose == ExpansionPurpose.Assignment && quoteContext == ExpansionQuoteContext.Unquoted
                && parsed.Modifier == ParameterModifier.None && parameter is
                {
                    Kind: VariableReferenceKind.Name or VariableReferenceKind.Element,
                    RangeSource: null, FieldJoin: ParameterFieldJoin.Default, Fields: [var field],
                })
            {
                scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                using var scratch = new MemoryCapacity(scope.Effects.Memory.Budget, 0);
                output.AppendExpansion(project(field, scratch), allowWordSplitting, globQuoted);
                return;
            }

            if (quoteContext == ExpansionQuoteContext.DoubleQuoted && output.Purpose == ExpansionPurpose.Normal
                && parameter.FieldJoin == ParameterFieldJoin.IfsOrSpace && parameter.Kind == VariableReferenceKind.At
                && parameter.RangeSource is (ParameterSource.Indexed or ParameterSource.Associative) && parameter.FieldCount > 1
                && (projectsWithPattern || transformsValue && transform != 'Q'))
            {
                EmitFields(ProjectParameterFields(parameter.SelectedFields,
                    (value, scratch) => value.IsEmpty ? ShellValue.FromByte(CaseQuoting.CaseQuoteNull) : project(value, scratch),
                    scope), projected: true);
            }
            else
                EmitFields(ProjectParameterFields(parameter.SelectedFields, project, scope), projected: true);
        }

        async Task EmitPromptFieldsAsync()
        {
            var selected = parameter.Kind is VariableReferenceKind.At or VariableReferenceKind.Star
                ? parameter.SelectedFields : null;
            var firstNonLiteral = 0;
            if (selected != null)
            {
                var first = scope.Effects.FindFirstNonLiteralPromptField(selected, scope, out var decodeOnly);
                if (!first.HasValue)
                {
                    if (scope.CanExpand)
                        EmitFields(selected, projected: true);
                    return;
                }
                if (decodeOnly)
                {
                    if (scope.CanExpand)
                        EmitFields(ProjectParameterFields(selected,
                            (field, scratch) => scope.Effects.DecodePromptParameter(field, scope, scratch), scope), projected: true);
                    return;
                }
                firstNonLiteral = first.Value;
            }

            var memory = scope.Effects.Memory;
            using var storage = new MemoryCapacity(memory.Budget, 0);
            if (selected == null)
            {
                var expanded = await scope.Effects.ExpandPromptParameterAsync(parameter.Value, scope, storage).ConfigureAwait(false);
                if (scope.CanExpand)
                    EmitFields([expanded], projected: true);
                return;
            }

            // Reached prompt expansions can write bindings, including the source array.
            var fields = new List<ShellValue>();
            foreach (var field in selected)
            {
                scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                memory.PrepareListCapacity(storage, fields, 1);
                memory.Charge(storage, Variables.EstimateValueBytes(field));
                fields.Add(field);
            }
            for (var index = firstNonLiteral; index < fields.Count; index++)
            {
                fields[index] = await scope.Effects.ExpandPromptParameterAsync(fields[index], scope, storage).ConfigureAwait(false);
                if (!scope.CanExpand)
                    return;
            }
            EmitFields(fields, projected: true);
        }

        async Task EmitValueOperatorAsync()
        {
            if (!parameter.IsSet)
            {
                if (!(transformsValue || transform == (byte)'P') || !indirectPositionalTransform || parameter.Kind != VariableReferenceKind.At
                    || !TryAppendFieldlessTransformedAt(parameter.Fields, output, scope, quoteContext))
                    Emit(parameter.Fields);
                return;
            }

            var budget = scope.Effects.Memory;
            var cancellationToken = scope.Effects.CancellationToken;
            if (parsed.Kind == BracedParameterOperatorKind.Transform)
            {
                if (transform == (byte)'P')
                {
                    await EmitPromptFieldsAsync().ConfigureAwait(false);
                    return;
                }
                if (!transformsValue)
                {
                    await ReportInvalidTransformAsync().ConfigureAwait(false);
                    return;
                }
                var emptyIfs = transform == 'E' && FieldSeparators.FromVariables(scope.Variables).IsEmpty;
                EmitTransformedFields((value, scratch) => transform switch
                {
                    (byte)'E' => ShellEscapeDecoder.DecodeParameterEscapes(value, emptyIfs, scratch),
                    (byte)'Q' => QuoteParameterField(value, scratch),
                    _ => TransformCase(value, transform == (byte)'L' ? CaseTransformation.Lowercase : CaseTransformation.Uppercase,
                        transform == (byte)'u', matcher: null, scratch, cancellationToken)
                });
                return;
            }

            if (parsed.Kind == BracedParameterOperatorKind.Replace)
            {
                var mode = ParameterReplacementMode.First;
                var operand = parsed.Word;
                if (!operand.IsEmpty && operand[0] == (byte)'/')
                {
                    mode = ParameterReplacementMode.All;
                    operand = operand[1..];
                }
                var separator = FindReplacementSeparator(operand, mode);
                var pattern = await ExpandOperandAsync(separator < 0 ? operand : operand[..separator],
                    ExpansionPurpose.Scalar, needsMask: true)
                    .ConfigureAwait(false);
                if (!scope.CanExpand)
                    return;
                // Anchors can come from an expansion, but quoted prefixes and global replacements stay literal.
                if (mode == ParameterReplacementMode.First && !pattern.Value.IsEmpty
                    && pattern.Mask is { } patternMask && patternMask.AsSpan()[0] == GlobMask.Active
                    && pattern.Value.Bytes.Span[0] is (byte)'#' or (byte)'%')
                {
                    mode = pattern.Value.Bytes.Span[0] == (byte)'#' ? ParameterReplacementMode.Prefix : ParameterReplacementMode.Suffix;
                    pattern = new ParameterOperand(ShellValue.FromBytes(pattern.Value.Bytes[1..]),
                        patternMask.Memory.IsEmpty ? patternMask : new GlobMask(patternMask.Memory[1..]));
                }
                var canMatch = TryUnescapePattern(pattern, out pattern);
                var matchReplacement = scope.Effects.PatternReplacementExpandsMatch;
                var replacement = await ExpandOperandAsync(separator < 0 ? ShellSource.Empty : operand[(separator + 1)..],
                    matchReplacement ? ExpansionPurpose.ParameterReplacement : ExpansionPurpose.Scalar,
                    needsMask: matchReplacement).ConfigureAwait(false);
                if (!scope.CanExpand)
                    return;
                var matcher = canMatch ? ShellPattern.FromUnescaped(pattern.Value, pattern.Mask, budget, cancellationToken,
                    scope.Effects.IgnoreCaseInPatterns) : null;
                var replacementMask = replacement.Mask;
                var syntaxStart = replacementMask == null ? -1
                    : replacement.Value.Bytes.Span.IndexOfAny((byte)'&', (byte)'\\');
                var activity = replacementMask?.Memory ?? default;
                using var encoded = matcher != null && syntaxStart >= 0 && !activity.IsEmpty
                    ? new ByteMemoryBuilder(0, budget.Budget)
                    : null;
                ReadOnlyMemory<byte>? template = null;
                EmitTransformedFields((value, scratch) => matcher == null ? value : Replace(value, matcher, mode, scratch));
                return;

                int FindReplacementSeparator(ShellSource source, ParameterReplacementMode mode)
                {
                    // After the global marker, a leading slash belongs to the pattern.
                    var start = mode == ParameterReplacementMode.All && !source.IsEmpty && source[0] == (byte)'/' ? 1 : 0;
                    var cursor = new ShellSourceCursor(source, start,
                        new ShellScanContext { SyntaxMemory = scope.Effects.Memory.Workspace });
                    while (!cursor.IsAtEnd)
                    {
                        if (cursor.TryConsumeQuoteOrEscape()
                            || cursor.SkipNestedExpansion(BracedParameterRecognition.All) is ShellNestedExpansionScan.Complete)
                            continue;
                        if (!cursor.IsQuoted && cursor.Current == (byte)'/')
                            return cursor.Position;
                        cursor.Advance();
                    }
                    return -1;
                }

                int NextReplacementMarker(ReadOnlySpan<byte> bytes, int start)
                {
                    while (start < bytes.Length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (bytes[start] is (byte)'&' or (byte)'\\')
                            return start;

                        var block = bytes.Slice(start, Math.Min(ParameterCharacterBlockBytes, bytes.Length - start));
                        var index = block.IndexOfAny((byte)'&', (byte)'\\');
                        if (index >= 0)
                            return start + index;
                        start += block.Length;
                    }
                    return -1;
                }

                ReadOnlyMemory<byte> EncodeReplacement()
                {
                    if (encoded == null)
                        return replacement.Value.Bytes;
                    var bytes = replacement.Value.Bytes.Span;
                    var mask = new GlobMaskSpan(activity.Span);
                    var copiedThrough = 0;
                    for (var index = NextReplacementMarker(bytes, syntaxStart); index >= 0;
                        index = NextReplacementMarker(bytes, index + 1))
                    {
                        // Preserve quoted escapes in one stream: an earlier unquoted backslash can consume them.
                        if (mask[index] == GlobMask.Active)
                            continue;
                        encoded.Append(bytes[copiedThrough..index]).Append((byte)'\\');
                        copiedThrough = index;
                    }
                    return encoded.Length == 0
                        ? replacement.Value.Bytes
                        : encoded.Append(bytes[copiedThrough..]).ToMemory();
                }

                ShellValue Replace(ShellValue value, ShellPattern pattern, ParameterReplacementMode mode, MemoryCapacity scratch)
                {
                    var bytes = value.Bytes.Span;
                    if (pattern.IsEmpty && mode is ParameterReplacementMode.First or ParameterReplacementMode.All)
                        return value;
                    if (mode == ParameterReplacementMode.All && syntaxStart < 0 && replacement.Value.Bytes.Span is [var newByte]
                        && pattern.TryGetCaseSensitiveLiteralByte(out var oldByte))
                        return ReplaceAllLiteralBytes(value, oldByte, newByte, scratch);
                    var matchBytes = pattern.GetMatchBytes(value, scratch, cancellationToken);
                    var byteCharacters = pattern.UsesByteCharacters(bytes);
                    var validSuffixStart = -1;
                    var replaced = false;
                    using var builder = new ByteMemoryBuilder(0, scratch);
                    using var search = mode == ParameterReplacementMode.All ? pattern.CreateSearch(scratch) : default;
                    var position = 0;
                    var copiedThrough = 0;
                    do
                    {
                        int offset;
                        int length;
                        bool found;
                        if (mode == ParameterReplacementMode.Prefix)
                        {
                            offset = 0;
                            found = pattern.TryMatchPrefix(matchBytes[position..], shortest: false, byteCharacters, cancellationToken, out length);
                        }
                        else if (mode == ParameterReplacementMode.Suffix)
                        {
                            found = pattern.TryMatchSuffix(matchBytes[position..], shortest: false, byteCharacters, cancellationToken, out offset);
                            length = found ? bytes.Length - position - offset : 0;
                        }
                        else if (mode == ParameterReplacementMode.All)
                            found = search.TryFind(matchBytes[position..], byteCharacters, cancellationToken, out offset, out length);
                        else
                            found = pattern.TryFind(matchBytes[position..], byteCharacters, cancellationToken, out offset, out length);
                        if (!found)
                            break;
                        replaced = true;
                        position += offset;
                        Append(bytes[copiedThrough..position]);
                        AppendReplacement(bytes.Slice(position, length));
                        position += length;
                        copiedThrough = position;
                        if (mode != ParameterReplacementMode.All || position == bytes.Length)
                            break;
                        if (length == 0)
                            position += byteCharacters ? 1 : Utf8Text.FirstCharacterLength(bytes[position..]);
                        if (byteCharacters && !pattern.RequiresByteCharacters
                            && position < bytes.Length && position >= validSuffixStart)
                        {
                            // Only another global search needs the boundary, which later matches reuse.
                            if (validSuffixStart < 0)
                                validSuffixStart = position + FindValidSuffixStart(bytes[position..]);
                            byteCharacters = position < validSuffixStart || (bytes[position] & 0xc0) == 0x80;
                        }
                    } while (position < bytes.Length);
                    if (!replaced)
                        return value;
                    Append(bytes[copiedThrough..]);
                    return ShellValue.FromBytes(builder.DetachSnapshot());

                    int FindValidSuffixStart(ReadOnlySpan<byte> source)
                    {
                        const int BlockBytes = 4096;
                        for (var end = source.Length; end > 0;)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var start = Math.Max(0, end - BlockBytes);
                            var boundary = Math.Max(0, start - 3);
                            // Include any valid scalar that crosses the block boundary.
                            while (start > boundary && (source[start] & 0xc0) == 0x80)
                                start--;

                            if (!Utf8.IsValid(source[start..end]))
                            {
                                // The last malformed byte lies inside this block. Decode its valid tail.
                                while (end > start)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    if (Rune.DecodeLastFromUtf8(source[start..end], out _, out var width) != OperationStatus.Done)
                                        return end;
                                    end -= width;
                                }
                            }
                            end = start;
                        }
                        return 0;
                    }

                    void AppendReplacement(ReadOnlySpan<byte> match)
                    {
                        // Operand expansion is eager; template spelling is needed only after a match.
                        if (syntaxStart < 0)
                        {
                            Append(replacement.Value.Bytes.Span);
                            return;
                        }
                        var insert = (template ??= EncodeReplacement()).Span;
                        var literalStart = 0;
                        for (var index = NextReplacementMarker(insert, syntaxStart); index >= 0;
                            index = NextReplacementMarker(insert, index + 1))
                        {
                            if (insert[index] == (byte)'&')
                            {
                                Append(insert[literalStart..index]);
                                Append(match);
                                literalStart = index + 1;
                            }
                            else if (insert[index] == (byte)'\\' && index + 1 < insert.Length
                                && insert[index + 1] is (byte)'&' or (byte)'\\')
                            {
                                Append(insert[literalStart..index]);
                                literalStart = ++index;
                            }
                        }
                        Append(insert[literalStart..]);
                    }

                    void Append(ReadOnlySpan<byte> content)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        builder.Append(content);
                    }
                }

                ShellValue ReplaceAllLiteralBytes(ShellValue value, byte oldByte, byte newByte, MemoryCapacity scratch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (oldByte == newByte)
                        return value;

                    var source = value.Bytes.Span;
                    var firstMatch = source.IndexOf(oldByte);
                    if (firstMatch < 0)
                        return value;

                    scratch.Grow(MemoryCapacity.ArrayBackingBytes<byte>(source.Length));
                    var result = new byte[source.Length];
                    source[..firstMatch].CopyTo(result);
                    for (var start = firstMatch; start < source.Length;)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var count = Math.Min(ParameterCharacterBlockBytes, source.Length - start);
                        source.Slice(start, count).Replace(result.AsSpan(start, count), oldByte, newByte);
                        start += count;
                    }
                    return ShellValue.FromBytes(result);
                }
            }

            var caseOperand = parsed.Word.IsEmpty ? null
                : await ExpandOperandWordAsync(parsed.Word, ExpansionPurpose.Scalar, ImplicitEmptyPolicy.PreserveAggregate)
                    .ConfigureAwait(false);
            if (!scope.CanExpand)
                return;
            if (parameter.RangeSource == null && parameter.Fields is [var field] && field.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EmitFields(parameter.Fields, projected: true);
                return;
            }
            // A missing field selects all characters. A present empty field matches none.
            var caseFields = caseOperand?.Build() ?? [];
            var casePattern = caseFields.Count == 0 ? null : JoinOperandFields(caseFields);
            var canMatchCase = casePattern == null || TryUnescapePattern(casePattern, out casePattern);
            var caseMatcher = canMatchCase && casePattern != null
                ? new CasePatternMatcher(casePattern, budget.Workspace) : null;
            var conversion = parsed.Kind is BracedParameterOperatorKind.UpperFirst or BracedParameterOperatorKind.UpperAll
                ? CaseTransformation.Uppercase : CaseTransformation.Lowercase;
            var firstOnly = parsed.Kind is BracedParameterOperatorKind.UpperFirst or BracedParameterOperatorKind.LowerFirst;
            EmitTransformedFields((value, scratch) =>
                canMatchCase ? TransformCase(value, conversion, firstOnly, caseMatcher, scratch, cancellationToken) : value);

            bool TryUnescapePattern(ParameterOperand operand, out ParameterOperand pattern)
            {
                if (operand.Mask == null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pattern = operand;
                    return true;
                }
                var success = operand.Mask.TryUnescape(operand.Value, budget, cancellationToken, out var value, out var mask);
                pattern = new ParameterOperand(value, mask);
                return success;
            }

            async ValueTask<ParameterOperand> ExpandOperandAsync(ShellSource source, ExpansionPurpose purpose, bool needsMask)
            {
                if (TryReadVerbatimPatternOperand(source, out var direct))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return new ParameterOperand(direct, needsMask ? GlobMask.AllActive : null);
                }
                var operand = await ExpandOperandWordAsync(source, purpose, ImplicitEmptyPolicy.Preserve).ConfigureAwait(false);
                var fields = operand?.Build() ?? [];
                return needsMask ? JoinOperandFields(fields)
                    : new ParameterOperand(ExpandedWord.JoinValuesWithSpaces(fields, budget), null);
            }

            Task<ExpandedWordBuilder?> ExpandOperandWordAsync(
                ShellSource source, ExpansionPurpose purpose, ImplicitEmptyPolicy emptyPolicy) =>
                ExpandOperatorWordAsync(source, GetScanContext(), scope, ExpansionQuoteContext.Unquoted,
                    purpose, emptyPolicy, TildeExpansion.Leading, enclosingWord: null);

            ParameterOperand JoinOperandFields(IReadOnlyList<ExpandedWord> fields)
            {
                var (value, mask) = ExpandedWord.JoinPatternWithSpaces(fields, budget);
                return new ParameterOperand(value, mask);
            }
        }

        async Task ReportInvalidTransformAsync()
        {
            var hereDocument = quoteContext == ExpansionQuoteContext.HereDocument;
            var wholeWord = quoteContext == ExpansionQuoteContext.Unquoted && originalWord?.Parts.Count > 1 ? originalWord : null;
            if (hereDocument || wholeWord == null && segment.AsSpan().IndexOf("$("u8) < 0)
            {
                await scope.Effects.ReportInvalidParameterTransformAsync(segment.ToValue(), scope, hereDocument).ConfigureAwait(false);
                return;
            }
            var budget = scope.Effects.Memory.Budget;
            using var spelling = new ByteMemoryBuilder(0, budget);
            var cancellationToken = scope.Effects.CancellationToken;
            var written = wholeWord == null
                ? FunctionDefinitionFormatter.TryAppendSourceWithCaptures(segment, GetScanContext(), spelling, budget, cancellationToken)
                : FunctionDefinitionFormatter.TryAppendWordSource(wholeWord, spelling, budget, cancellationToken, scanContext);
            if (!written)
                throw new ByteMemoryBuilder.LimitExceededException();
            await scope.Effects.ReportInvalidParameterTransformAsync(ShellValue.FromBytes(spelling.ToMemory()), scope, hereDocument: false)
                .ConfigureAwait(false);
        }

        static async Task ExpandSubstringAsync(
            ShellSource expression, ShellValue name, ParameterValue parameter, ScopedEvaluation scope,
            ExpandedWordBuilder output, bool allowWordSplitting, bool globQuoted, ExpansionQuoteContext quoteContext,
            ExpansionPurpose arithmeticPurpose, PositionalStarSplit starSplit, bool extendedQuotesDisabledAtRead, bool indirect)
        {
            var cancellationToken = scope.Effects.CancellationToken;
            var source = parameter.RangeSource;
            var commandSlice = output.Purpose == ExpansionPurpose.Normal && (allowWordSplitting || output.IsParameterOperand);
            if (!parameter.IsSet && (indirect || source is not ParameterSource.Positional))
            {
                if (source is ParameterSource.Positional)
                    EmitEmptyRange();
                else
                    Emit(parameter.Kind is VariableReferenceKind.At or VariableReferenceKind.Star ? parameter.Fields : [parameter.Value],
                        preserveQuotedEmpty: false);
                return;
            }

            var associativeSlice = output.AssociativeInitializer.HasValue;
            var scalarSlice = source == null && !indirect && (commandSlice || !parameter.AggregateNamerefProjection)
                && parameter.Kind is VariableReferenceKind.Name or VariableReferenceKind.Element
                && quoteContext == ExpansionQuoteContext.Unquoted
                && (commandSlice || associativeSlice || output.Purpose is ExpansionPurpose.Assignment or ExpansionPurpose.IndexedCompound
                    or ExpansionPurpose.IndexedCompoundOperand);
            var value = source == null ? parameter.Value.Bytes : default;
            var initialControls = (commandSlice || associativeSlice) && scalarSlice
                ? FieldSeparators.FromVariables(scope.Variables).CaseQuoteDelimiters : CaseQuoteBytes.None;
            var partialQuotes = scalarSlice && !parameter.AggregateNamerefProjection ? ScalarSliceInputQuoteRemoval() : QuoteEscapeRemoval.None;
            using var scalarInput = partialQuotes == QuoteEscapeRemoval.None ? null
                : new ByteMemoryBuilder(scope.Effects.Memory.Budget, value.Length);
            if (scalarInput != null)
            {
                scalarInput.Append(value);
                scalarInput.Truncate(ShellEscapeDecoder.RemoveQuoteEscapes(scalarInput.WrittenSpan, partialQuotes, cancellationToken));
                value = scalarInput.ToMemory();
            }

            VariableBinding? borrowedBinding = null;
            if (source is ParameterSource.DeferredSlice deferred)
            {
                borrowedBinding = deferred.Binding;
                source = null;
            }
            var separator = -1;
            ShellScanContext? lengthScan = null;
            long start;
            long? length = null;
            if (source is ParameterSource.LiteralSlice bounds)
            {
                start = bounds.Offset;
                length = bounds.Length;
                source = bounds.Source;
            }
            else if ((source is null or ParameterSource.Positional) && borrowedBinding == null
                && ReadLiteralSliceBounds(expression, cancellationToken) is { } literalBounds)
            {
                start = literalBounds.Offset;
                length = literalBounds.Length;
            }
            else
            {
                var boundsScan = new ShellScanContext
                {
                    SyntaxMemory = scope.Effects.Memory.Workspace,
                    ExtendedQuotesDisabled = ExpansionDisablesExtendedQuotes(scope, extendedQuotesDisabledAtRead)
                };
                if (!TryFindSeparator(boundsScan, out separator))
                {
                    if (boundsScan.HasCommandSubstitutionLookahead)
                    {
                        using var spelling = new ByteMemoryBuilder(0, scope.Effects.Memory.Budget);
                        if (!FunctionDefinitionFormatter.TryAppendSourceWithCaptures(expression, boundsScan, spelling,
                                scope.Effects.Memory.Budget, scope.Effects.CancellationToken))
                            throw new ByteMemoryBuilder.LimitExceededException();
                        await ReportUnclosedOffsetAsync(ShellValue.FromBytes(spelling.ToMemory()), scope).ConfigureAwait(false);
                    }
                    else
                        await ReportUnclosedOffsetAsync(expression.ToValue(), scope).ConfigureAwait(false);
                    return;
                }

                var offsetSource = separator < 0 ? expression : expression[..separator];
                DetachForBound(offsetSource, cancellationToken, ref borrowedBinding, ref source);
                var offsetScan = CreateExpansionScanContext(scope, extendedQuotesDisabledAtRead);
                offsetScan.TakeCommandSubstitutionLookahead(boundsScan);
                var offset = await ExpandArithmeticOperandAsync(offsetSource, scope, arithmeticPurpose, name, offsetScan)
                    .ConfigureAwait(false);
                if (offset is not { } selectedOffset)
                    return;
                start = selectedOffset;
            }

            if (source == null && borrowedBinding is { } selectedBinding)
                source = ReadSliceSource(selectedBinding, detachBorrowed: false);
            var scalarStart = 0;
            if (source == null)
            {
                if (FindScalarBoundary(value.Span, start) is not { } position)
                {
                    if (parameter.Kind is VariableReferenceKind.At or VariableReferenceKind.Star)
                        EmitEmptyRange();
                    else
                        Emit([ShellValue.Empty], preserveQuotedEmpty: false);
                    return;
                }
                scalarStart = position;
            }
            else
            {
                // Offset effects precede the negative-origin lookup; length effects precede enumeration.
                var maximum = source switch
                {
                    ParameterSource.Indexed indexed => indexed.Array.MaxIndex ?? -1,
                    ParameterSource.Associative associative => associative.Array.Count,
                    ParameterSource.Positional positional => (long)positional.Arguments.Count + 1,
                    _ => 0,
                };
                if (start < 0)
                    start = source switch
                    {
                        // Add the negative offset first to avoid overflow at long.MaxValue.
                        ParameterSource.Indexed or ParameterSource.Associative => maximum + start + 1,
                        _ => maximum + start,
                    };
                if (start < 0 || start > maximum)
                {
                    EmitEmptyRange();
                    return;
                }
            }

            if (separator >= 0)
            {
                var lengthSource = expression[(separator + 1)..];
                DetachForBound(lengthSource, cancellationToken, ref borrowedBinding, ref source);
                lengthScan = CreateExpansionScanContext(scope, extendedQuotesDisabledAtRead);
                // A rejected bound renders the same parsed captures used during expansion.
                lengthScan.PreserveDelimiterLookahead = true;
                length = await ExpandArithmeticOperandAsync(lengthSource, scope, arithmeticPurpose, name, lengthScan)
                    .ConfigureAwait(false);
                if (length == null)
                    return;
            }

            if (source != null)
            {
                if (length < 0)
                {
                    await ReportInvalidLengthAsync(expression, separator, lengthScan, scope).ConfigureAwait(false);
                    return;
                }
                var count = (int)Math.Min(length ?? int.MaxValue, int.MaxValue);
                switch (source)
                {
                    case ParameterSource.Indexed indexed:
                        if (IndexedArrayIndex.TryCreate(start, out var first))
                            Emit(indexed.Array.ValuesFrom(first, count), preserveQuotedEmpty: false);
                        return;
                    case ParameterSource.Associative associative:
                        // Keep the platform's unsigned byte order rather than native Bash hash traversal.
                        // Bash includes the selected entry even when the requested length is zero.
                        Emit(associative.Array.ValuesFrom((int)Math.Max(0, start - 1), Math.Max(1, count)), preserveQuotedEmpty: false);
                        return;
                    case ParameterSource.Positional positional:
                        if (count == 0 || start > positional.Arguments.Count)
                            EmitEmptyRange();
                        else
                            Emit(positional.ValuesFrom(start, count), preserveQuotedEmpty: false);
                        return;
                }
            }

            var selected = value[scalarStart..];
            if (length is { } amount)
            {
                int selectedBytes;
                if (amount < 0)
                {
                    if (FindScalarBoundary(value.Span, amount) is not { } end || end < scalarStart)
                    {
                        await ReportInvalidLengthAsync(expression, separator, lengthScan, scope).ConfigureAwait(false);
                        return;
                    }
                    selectedBytes = end - scalarStart;
                }
                else
                    selectedBytes = ScalarSliceLength(selected, amount, scope);
                selected = selected[..selectedBytes];
            }
            if (scalarSlice)
            {
                var reached = FieldSeparators.FromVariables(scope.Variables);
                var delimiters = reached.CaseQuoteDelimiters;
                if ((commandSlice || associativeSlice) && (initialControls | delimiters) != CaseQuoteBytes.None)
                {
                    output.AppendSliceValue(ShellValue.FromBytes(selected),
                        commandSlice ? SliceQuoteRemoval.SplitFields : SliceQuoteRemoval.Assignment, reached);
                    return;
                }
                if (commandSlice && allowWordSplitting && reached.SuppressesIndexedSplitting)
                {
                    output.AppendScalarSliceWithSuppressedSplitting(ShellValue.FromBytes(selected), globQuoted);
                    return;
                }
                if (!commandSlice && delimiters != CaseQuoteBytes.None && (output.Purpose != ExpansionPurpose.Assignment
                    || (CaseQuoting.GetCaseQuoteBytes(selected.Span) & delimiters) != 0))
                {
                    var removal = output.Purpose == ExpansionPurpose.Assignment && !scope.InDeclarationAssignment
                        ? SliceQuoteRemoval.Assignment : SliceQuoteRemoval.PrefixedAssignment;
                    output.AppendSliceValue(ShellValue.FromBytes(selected), removal, reached);
                    return;
                }
            }
            if (!indirect && !parameter.AggregateNamerefProjection && output.Purpose == ExpansionPurpose.Normal
                && quoteContext == ExpansionQuoteContext.DoubleQuoted && parameter.Kind is VariableReferenceKind.Name or VariableReferenceKind.Element)
                output.MarkQuotedScalarSlice();
            Emit([ShellValue.FromBytes(selected)], preserveQuotedEmpty: true);

            QuoteEscapeRemoval ScalarSliceInputQuoteRemoval()
            {
                // A bare reference to an element is read as a scalar before its bounds.
                // Split words and compound array values can also read scalar names without assignment-RHS protection.
                if (parameter.Source is not { Kind: VariableReferenceKind.Name })
                    return QuoteEscapeRemoval.None;
                var elementNameref = parameter.Target is ResolvedVariableReference.Indexed { IsWholeBindingRead: false }
                    or ResolvedVariableReference.Associative { IsWholeBindingRead: false };
                var unprotectedScalar = output.Purpose != ExpansionPurpose.Assignment && parameter.Target is ResolvedVariableReference.Scalar;
                if (!elementNameref && !unprotectedScalar)
                    return QuoteEscapeRemoval.None;
                var delimiters = commandSlice || associativeSlice ? initialControls : FieldSeparators.FromVariables(scope.Variables).CaseQuoteDelimiters;
                if ((delimiters & CaseQuoteBytes.Escape) == 0)
                    return QuoteEscapeRemoval.None;
                var removeNullQuotes = (delimiters & CaseQuoteBytes.Null) != 0;
                if (value.Span.IndexOf("\x01\x01"u8) < 0 && (!removeNullQuotes || value.Span.IndexOf("\x01\x7f"u8) < 0))
                    return QuoteEscapeRemoval.None;
                return removeNullQuotes ? QuoteEscapeRemoval.ControlBytes : QuoteEscapeRemoval.EscapePairs;
            }

            static void DetachForBound(ShellSource operand, CancellationToken cancellationToken,
                ref VariableBinding? borrowed, ref ParameterSource? source)
            {
                if (borrowed is not { } binding || ArithmeticEvaluation.IsReferenceFree(operand.AsSpan(), cancellationToken))
                    return;
                source = ReadSliceSource(binding, detachBorrowed: true);
                borrowed = null;
            }

            static ParameterSource ReadSliceSource(VariableBinding binding, bool detachBorrowed)
            {
                var (indexed, associative) = binding.Owner.SelectExpansionArray(binding.Name, detachBorrowed);
                return indexed != null ? new ParameterSource.Indexed(indexed) : associative != null
                    ? new ParameterSource.Associative(associative)
                    : throw new InvalidOperationException("The borrowed slice no longer has array backing.");
            }

            int? FindScalarBoundary(ReadOnlySpan<byte> bytes, long offset)
            {
                if (offset < -bytes.Length || offset > bytes.Length)
                    return null;
                if (offset >= 0)
                {
                    var size = AdvanceParameterCharacters(bytes, (int)offset, scope, out var reached);
                    return reached == offset ? size : null;
                }

                var position = bytes.Length;
                var remaining = -(int)offset;
                while (remaining > 0)
                {
                    if (position == 0)
                        return null;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (bytes[position - 1] >= 0x80)
                    {
                        position -= Utf8Text.LastCharacterLength(bytes[..position]);
                        remaining--;
                        continue;
                    }

                    var width = Math.Min(ParameterCharacterBlockBytes, Math.Min(remaining, position));
                    var last = bytes.Slice(position - width, width).LastIndexOfAnyExceptInRange((byte)0, (byte)0x7f);
                    var ascii = width - last - 1;
                    position -= ascii;
                    remaining -= ascii;
                }
                return position;
            }

            void EmitEmptyRange()
            {
                if (source is (null or ParameterSource.Positional) && indirect && parameter.Kind == VariableReferenceKind.At
                    && quoteContext == ExpansionQuoteContext.DoubleQuoted && output.Purpose == ExpansionPurpose.Normal)
                    output.AppendFields([], allowWordSplitting, globQuoted, quoteContext);
                else
                    Emit([], preserveQuotedEmpty: false);
            }

            // Use the IFS reached after evaluating the bounds and enumerate the selected fields once.
            void Emit(IEnumerable<ShellValue> fields, bool preserveQuotedEmpty)
            {
                var join = parameter.FieldJoin;
                var indirectPositional = indirect && source is ParameterSource.Positional;
                var indexedCompound = output.Purpose is ExpansionPurpose.IndexedCompound or ExpansionPurpose.IndexedCompoundOperand;
                var associativeCompound = output.Purpose == ExpansionPurpose.AssociativeCompound;
                FieldSeparators? reachedIfs = null;
                if (quoteContext == ExpansionQuoteContext.Unquoted)
                {
                    var ifs = reachedIfs = FieldSeparators.FromVariables(scope.Variables);
                    if (commandSlice && source != null)
                    {
                        output.MarkUnquotedAggregateSlice();
                        var at = parameter.Kind == VariableReferenceKind.At;
                        var defaultIndexedIfs = source is ParameterSource.Positional && ReferenceEquals(ifs, FieldSeparators.Default)
                            && ReferenceEquals(scope.Variables.IndexedFieldSplittingOverride, ifs);
                        if (ifs.SuppressesIndexedSplitting)
                        {
                            var saved = scope.Variables.FirstFieldJoin(ifs);
                            if (saved.IsEmpty && indirectPositional && allowWordSplitting)
                            {
                                output.AppendCommandSliceFields(fields, SpaceSeparator, ifs, CaseQuoteBytes.Escape | CaseQuoteBytes.Null,
                                    at, CommandSliceSplit.IfsOrSpaces);
                                return;
                            }
                            // The direct star keeps its space scan across an already promoted empty IFS.
                            if (saved.IsEmpty && !at && !indirectPositional && source is ParameterSource.Positional
                                && allowWordSplitting && !output.PromotedIndexedIfsInArithmetic)
                            {
                                var rawQuotes = output.PromotedIndexedIfsInOperand ? CaseQuoteBytes.Null : CaseQuoteBytes.None;
                                output.AppendCommandSliceFields(fields, saved, ifs, rawQuotes, at: false, CommandSliceSplit.Spaces);
                                return;
                            }
                            if (output.PromotedIndexedIfsInOperand && source is (ParameterSource.Indexed or ParameterSource.Associative)
                                && saved.Bytes.Span is [CaseQuoting.CaseQuoteEscape or CaseQuoting.CaseQuoteNull])
                            {
                                // The selected prefix exposes the slice's quote bytes for final removal.
                                output.AppendCommandSliceFields(fields, saved, ifs, CaseQuoteBytes.Escape | CaseQuoteBytes.Null,
                                    at, CommandSliceSplit.Ifs);
                                return;
                            }
                            if (!indirectPositional || !saved.IsEmpty)
                            {
                                var separator = indirectPositional ? SpaceSeparator : saved;
                                if (allowWordSplitting)
                                    output.AppendCommandSliceFields(fields, separator, ifs, CaseQuoteBytes.None, at, CommandSliceSplit.Ifs);
                                else
                                    output.AppendSeparatedFields(fields, separator, allowWordSplitting, globQuoted);
                                return;
                            }
                        }
                        else if (defaultIndexedIfs && !indirectPositional && !at && allowWordSplitting)
                        {
                            output.AppendSeparatedFields(fields, SpaceSeparator, allowWordSplitting, globQuoted);
                            return;
                        }
                        else if (ifs.CaseQuoteDelimiters != CaseQuoteBytes.None
                            || at && output.IsParameterOperand && ifs.HasNonSpaceFirst
                            || defaultIndexedIfs && indirectPositional && allowWordSplitting
                            || ifs.IsEmpty && ifs.UsesIndexedBinding && allowWordSplitting && !indirectPositional)
                        {
                            var separator = indirectPositional || ifs.IsEmpty ? SpaceSeparator : ifs.First;
                            var split = ifs.IsEmpty && !at && source is ParameterSource.Positional
                                ? CommandSliceSplit.Spaces : CommandSliceSplit.IfsOrSpaces;
                            output.AppendCommandSliceFields(fields, separator, ifs, ifs.CaseQuoteDelimiters, at, split);
                            return;
                        }
                    }
                    if (indirectPositional && ifs.IsEmpty && allowWordSplitting)
                    {
                        output.AppendRawSliceFields(fields, SpaceSeparator, SliceQuoteRemoval.SplitOnSpaces, protectedQuote: null);
                        return;
                    }
                    if (output.Purpose == ExpansionPurpose.Assignment)
                    {
                        var declaration = scope.InDeclarationAssignment;
                        var removal = declaration ? SliceQuoteRemoval.PrefixedAssignment : SliceQuoteRemoval.Assignment;
                        if (indirectPositional)
                        {
                            output.AppendRawSliceFields(fields, SpaceSeparator, removal, protectedQuote: null);
                            return;
                        }
                        if (source != null && parameter.Kind == VariableReferenceKind.Star && !declaration)
                        {
                            output.AppendRawSliceFields(fields, scope.Variables.FirstFieldJoin(ifs), removal, protectedQuote: null);
                            return;
                        }
                        if ((source != null || parameter.AggregateNamerefProjection)
                            && ifs.CaseQuoteDelimiters is not CaseQuoteBytes.None and var delimiters)
                        {
                            var joinSeparator = parameter.Kind switch
                            {
                                VariableReferenceKind.At => SpaceSeparator,
                                VariableReferenceKind.Star => scope.Variables.FirstFieldJoin(ifs),
                                _ => ShellValue.Empty,
                            };
                            output.AppendRawSliceFields(fields, joinSeparator, removal, ProtectQuoteByte(delimiters));
                            return;
                        }
                    }

                    if (indexedCompound || associativeCompound)
                    {
                        // The indexed initializer keeps the [index]= prefix during quote removal.
                        var removal = indexedCompound ? SliceQuoteRemoval.PrefixedAssignment : SliceQuoteRemoval.Assignment;
                        var delimiters = ifs.CaseQuoteDelimiters;
                        if (indirectPositional && ifs.IsEmpty)
                        {
                            output.AppendRawSliceFields(fields, SpaceSeparator, removal, protectedQuote: null);
                            return;
                        }
                        if (associativeCompound && !output.IsParameterOperand && source != null && !indirectPositional
                            && parameter.Kind == VariableReferenceKind.Star && (ifs.IsEmpty || delimiters != CaseQuoteBytes.None))
                        {
                            output.AppendRawSliceFields(fields, scope.Variables.FirstFieldJoin(ifs), removal, protectedQuote: null);
                            return;
                        }

                        var splitOperand = indexedCompound && output.IsParameterOperand && ifs.HasNonSpaceFirst
                            && (parameter.Kind == VariableReferenceKind.At
                                || indirect && source is (ParameterSource.Indexed or ParameterSource.Associative));
                        if (splitOperand)
                        {
                            // The operand selects fields before the indexed value rejoins them.
                            output.AppendIndexedSliceOperandFields(fields, indirectPositional ? SpaceSeparator : ifs.First, delimiters);
                            return;
                        }

                        if (!splitOperand && delimiters != CaseQuoteBytes.None
                            && (parameter.AggregateNamerefProjection || indexedCompound && source != null
                                || associativeCompound && parameter.Kind == VariableReferenceKind.Star
                                    && source != null && !indirectPositional))
                        {
                            var separator = indirectPositional ? SpaceSeparator
                                : source != null ? scope.Variables.FirstFieldJoin(ifs) : ShellValue.Empty;
                            output.AppendRawSliceFields(fields, separator, removal, ProtectQuoteByte(delimiters));
                            return;
                        }

                        if (ifs.IsEmpty && (indexedCompound || output.IsParameterOperand)
                            && parameter.Kind == VariableReferenceKind.Star)
                        {
                            join = ParameterFieldJoin.Space;
                            if (indexedCompound && output.IsParameterOperand && !indirect && source is ParameterSource.Positional)
                                fields = OmitUnquotedEmptyFields(fields, cancellationToken);
                        }
                    }
                }
                if (indirectPositional && quoteContext != ExpansionQuoteContext.HereDocument)
                {
                    var ifs = reachedIfs ?? FieldSeparators.FromVariables(scope.Variables);
                    join = quoteContext == ExpansionQuoteContext.Unquoted || parameter.Kind == VariableReferenceKind.Star
                        || !ifs.IsEmpty && !ifs.Bytes.Span.Contains((byte)' ')
                        ? ParameterFieldJoin.Space : ParameterFieldJoin.Default;
                }
                if (parameter.Kind == VariableReferenceKind.At && output.Purpose == ExpansionPurpose.Assignment
                    && quoteContext != ExpansionQuoteContext.HereDocument && !indirectPositional)
                    join = quoteContext == ExpansionQuoteContext.DoubleQuoted ? ParameterFieldJoin.IfsOrSpace : ParameterFieldJoin.Space;
                else if (UsesDeclarationStarJoin(parameter.Kind, quoteContext, output, scope))
                    join = ParameterFieldJoin.Space;

                if (quoteContext == ExpansionQuoteContext.DoubleQuoted && source != null)
                {
                    if (parameter.Kind == VariableReferenceKind.At && (join != ParameterFieldJoin.Default || indirectPositional)
                        && output.TryAppendQuotedAtWithControlIfs(fields, quoteContext,
                            reachedIfs ?? FieldSeparators.FromVariables(scope.Variables),
                            indirectPositional ? ParameterFieldJoin.Space : join, markSingleEmpty: true))
                        return;
                    if (parameter.Kind == VariableReferenceKind.Star && !indirectPositional
                        && output.Purpose is (ExpansionPurpose.Normal or ExpansionPurpose.IndexedCompound
                            or ExpansionPurpose.IndexedCompoundOperand or ExpansionPurpose.AssociativeCompound))
                    {
                        var starSeparator = scope.Variables.FirstFieldJoin(FieldSeparators.FromVariables(scope.Variables));
                        if (output.TryAppendQuotedJoinedFields(fields, starSeparator, quoteEmptyFields: false))
                            return;
                    }
                }

                if (quoteContext == ExpansionQuoteContext.DoubleQuoted
                    && (output.Purpose == ExpansionPurpose.Normal && parameter.Kind == VariableReferenceKind.At
                            && parameter.FieldJoin == ParameterFieldJoin.IfsOrSpace
                            && source is (ParameterSource.Indexed or ParameterSource.Associative)
                        || (output.Purpose == ExpansionPurpose.Normal || indexedCompound) && indirectPositional
                            && parameter.Kind == VariableReferenceKind.Star))
                    fields = MarkJoinedEmptyFields(fields);

                if (output.TryAppendSelectedFields(join, fields, allowWordSplitting, globQuoted, quoteContext))
                    return;
                if (quoteContext == ExpansionQuoteContext.HereDocument && parameter.Kind == VariableReferenceKind.Star)
                    output.AppendHereDocumentFields(fields, HereDocumentJoin.SpaceBetweenProtectedValues);
                else
                    AppendParameterFields(parameter.Kind, fields, output, allowWordSplitting, globQuoted, quoteContext,
                        starSplit, AtFieldSource.Projected, preserveQuotedEmpty);
            }

            static byte? ProtectQuoteByte(CaseQuoteBytes delimiters) => delimiters switch
            {
                CaseQuoteBytes.Escape => CaseQuoting.CaseQuoteNull,
                CaseQuoteBytes.Null => CaseQuoting.CaseQuoteEscape,
                _ => null,
            };

            static IEnumerable<ShellValue> OmitUnquotedEmptyFields(IEnumerable<ShellValue> fields, CancellationToken cancellationToken)
            {
                foreach (var field in fields)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!field.IsEmpty)
                        yield return field;
                }
            }

            static IEnumerable<ShellValue> MarkJoinedEmptyFields(IEnumerable<ShellValue> fields)
            {
                using var iterator = fields.GetEnumerator();
                if (!iterator.MoveNext())
                    yield break;
                var first = iterator.Current;
                if (!iterator.MoveNext())
                {
                    yield return first;
                    yield break;
                }
                yield return MarkEmptyJoinedField(first);
                do
                    yield return MarkEmptyJoinedField(iterator.Current);
                while (iterator.MoveNext());
            }

            static async Task ReportInvalidLengthAsync(ShellSource expression, int separator, ShellScanContext? lengthScan,
                ScopedEvaluation scope)
            {
                var detail = ShellValue.FromText("substring expression < 0");
                if (scope.Effects.GetStdErrDescriptor().IsClosed)
                {
                    await scope.Effects.ReportFatalExpansionAsync(ShellValue.Empty, detail, ExpansionFailureKind.Arithmetic, scope)
                        .ConfigureAwait(false);
                    return;
                }
                // The literal fast path accepted only numeric bounds, so its first colon is the delimiter.
                var delimiter = separator >= 0 ? separator : expression.AsSpan().IndexOf((byte)':');
                var spelling = expression[(delimiter + 1)..];
                if (lengthScan is { HasCommandSubstitutionLookahead: true })
                {
                    using var rendered = new ByteMemoryBuilder(0, scope.Effects.Memory.Budget);
                    if (!FunctionDefinitionFormatter.TryAppendSourceWithCaptures(spelling, lengthScan, rendered,
                            scope.Effects.Memory.Budget, scope.Effects.CancellationToken))
                        throw new ByteMemoryBuilder.LimitExceededException();
                    await scope.Effects.ReportParameterFatalExpansionAsync(ShellValue.FromBytes(rendered.ToMemory()), detail, scope,
                            ExpansionFailureKind.Arithmetic).ConfigureAwait(false);
                    return;
                }
                await scope.Effects.ReportParameterFatalExpansionAsync(spelling.ToValue(), detail, scope, ExpansionFailureKind.Arithmetic)
                    .ConfigureAwait(false);
            }

            static Task ReportUnclosedOffsetAsync(ShellValue spelling, ScopedEvaluation scope) => scope.Effects.ReportParameterExpansionFailureAsync(
                [ShellValue.FromText("bad substitution")], [ShellValue.FromText("no closing `)' in "), spelling],
                scope, ExpansionFailureKind.WordSyntax);

            bool TryFindSeparator(ShellScanContext boundsScan, out int position)
            {
                position = -1;
                var cursor = new ShellSourceCursor(expression, 0, boundsScan);
                var parentheses = 0;
                var groupStart = 0;
                var conditional = 0;
                while (!cursor.IsAtEnd)
                {
                    if (cursor.TryConsumeQuoteOrEscape())
                        continue;
                    var start = cursor.Position;
                    if (cursor.SkipNestedExpansion(BracedParameterRecognition.All) is ShellNestedExpansionScan.Complete)
                    {
                        if (parentheses == 0 && ArithmeticExpansionScanner.HasMissingCaptureCloser(expression, start,
                                cursor.Position, cursor.IsDoubleQuoted, boundsScan.SyntaxMemory))
                            return false;
                        continue;
                    }
                    if (!cursor.IsQuoted)
                    {
                        var current = cursor.Current;
                        if (current == '(')
                        {
                            if (parentheses == 0)
                                groupStart = cursor.Position + 1;
                            parentheses++;
                        }
                        else if (current == ')' && parentheses > 0)
                        {
                            parentheses--;
                            if (parentheses == 0 && ArithmeticExpansionScanner.HasMissingCloserInOperandQuotes(
                                    expression[groupStart..cursor.Position], skipLegacyCaptures: true, boundsScan.SyntaxMemory))
                                return false;
                        }
                        else if (parentheses == 0 && current == '?') conditional++;
                        else if (parentheses == 0 && current == ':' && conditional > 0)
                        {
                            conditional--;
                            cursor.Advance();
                            continue;
                        }
                        if (current == ':' && parentheses == 0)
                        {
                            position = cursor.Position;
                            return true;
                        }
                    }
                    cursor.Advance();
                }
                return parentheses == 0;
            }
        }
    }

    /// <summary>Counts UTF-8 characters, treating each malformed byte as one character.</summary>
    private static bool TryReadStandaloneScalarSlice(Word word, ScopedEvaluation scope, out ShellValue value)
    {
        value = ShellValue.Empty;
        if (word.Parts is not [SourceWordPart { Kind: WordPartKind.Unquoted, EndsAtDecodedNul: false,
                ParameterSubscriptFailure: ParameterSubscriptFailure.None, SpellingCaptures: null } part]
            || !BracedParameterScanner.TryScanPlainExpansion(part.Source, 0, out var end, out var payload)
            || end != part.Source.Length - 1)
            return false;

        var colon = payload.AsSpan().IndexOf((byte)':');
        if (colon < 1 || colon == payload.Length - 1
            || payload[colon + 1] is (byte)'-' or (byte)'+' or (byte)'=' or (byte)'?'
            || !VariableNames.IsValidVariableName(payload.AsSpan(0, colon))
            || ReadLiteralSliceBounds(payload[(colon + 1)..], scope.Effects.CancellationToken)
                is not { Offset: >= 0, Length: null or >= 0 } bounds)
            return false;

        var name = payload[..colon];
        scope.Effects.Memory.Charge(24L + 2L * name.Length);
        if (!scope.Variables.TryReadPlainScalar(name.ToUtf8String(), out var scalar))
            return false;
        var bytes = scalar.Bytes;
        if (bounds.Offset > bytes.Length)
            return true;
        var start = AdvanceParameterCharacters(bytes.Span, (int)bounds.Offset, scope, out var reached);
        if (reached != bounds.Offset)
            return true;
        var selected = bytes[start..];
        if (bounds.Length is { } length)
            selected = selected[..ScalarSliceLength(selected, length, scope)];
        // The general assignment path owns quote removal for slices containing control markers.
        if (CaseQuoting.GetCaseQuoteBytes(selected.Span) != CaseQuoteBytes.None)
            return false;
        value = ShellValue.FromBytes(selected);
        return true;
    }

    private static (long Offset, long? Length)? ReadLiteralSliceBounds(ShellSource expression, CancellationToken cancellationToken)
    {
        var separator = expression.AsSpan().IndexOf((byte)':');
        var offset = separator < 0 ? expression : expression[..separator];
        if (!ArithmeticEvaluation.TryParseIntegerLiteral(offset.TrimBlanks().AsSpan(), cancellationToken, out var first))
            return null;
        if (separator < 0)
            return (first, null);
        return ArithmeticEvaluation.TryParseIntegerLiteral(expression[(separator + 1)..].TrimBlanks().AsSpan(),
            cancellationToken, out var length) ? (first, length) : null;
    }

    private static int ScalarSliceLength(ReadOnlyMemory<byte> selected, long amount, ScopedEvaluation scope) =>
        AdvanceParameterCharacters(selected.Span, (int)Math.Min(amount, selected.Length), scope, out _);

    private static int CountParameterCharacters(ShellValue value, ScopedEvaluation scope)
    {
        AdvanceParameterCharacters(value.Bytes.Span, value.Bytes.Length, scope, out var count);
        return count;
    }

    private static int AdvanceParameterCharacters(ReadOnlySpan<byte> bytes, int limit, ScopedEvaluation scope,
        out int characters)
    {
        var cancellationToken = scope.Effects.CancellationToken;
        var position = 0;
        var count = 0;
        while (count < limit && position < bytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytes[position] >= 0x80)
            {
                position += Utf8Text.FirstCharacterLength(bytes[position..]);
                count++;
                continue;
            }

            var width = Math.Min(ParameterCharacterBlockBytes, Math.Min(limit - count, bytes.Length - position));
            var first = bytes.Slice(position, width).IndexOfAnyExceptInRange((byte)0, (byte)0x7f);
            var ascii = first < 0 ? width : first;
            position += ascii;
            count += ascii;
        }
        characters = count;
        return position;
    }

    private enum BracedParameterOperatorKind
    {
        Invalid,
        IncompleteSubscript,
        None,
        UseDefault,
        UseAlternate,
        AssignDefault,
        ErrorIfUnset,
        RemoveSuffixShortest,
        RemoveSuffixLongest,
        RemovePrefixShortest,
        RemovePrefixLongest,
        NamesAt,
        NamesStar,
        Substring,
        Replace,
        UpperFirst,
        UpperAll,
        LowerFirst,
        LowerAll,
        Transform,
    }

    private enum ParameterModifier { None, Length, Indirect }
    private enum ParameterClosure { Closed, Missing, MissingAfterOperator }

    private enum ParameterReplacementMode { First, All, Prefix, Suffix }

    internal static ShellValue ChangeAssignmentCase(ShellValue value, CaseTransformation conversion, EvaluationMemory? memory) =>
        TransformCase(value, conversion, firstOnly: false, matcher: null, memory?.Workspace,
            memory?.CancellationToken ?? CancellationToken.None);

    private static ShellValue TransformCase(
        ShellValue value, CaseTransformation conversion, bool firstOnly, CasePatternMatcher? matcher,
        MemoryCapacity? scratch, CancellationToken cancellationToken)
    {
        var bytes = value.Bytes.Span;
        var unchangedAscii = firstOnly || matcher != null ? null
            : conversion == CaseTransformation.Uppercase ? UnchangedUpperAscii : UnchangedLowerAscii;
        ByteMemoryBuilder? builder = null;
        Span<byte> encoded = stackalloc byte[4];
        var copiedThrough = 0;
        try
        {
            for (var position = 0; position < bytes.Length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Capitalization handles the first character separately from the lowercase suffix.
                if (unchangedAscii != null && (position != 0 || conversion != CaseTransformation.Capitalize)
                    && unchangedAscii.Contains(bytes[position]))
                {
                    var width = Math.Min(ParameterCharacterBlockBytes, bytes.Length - position);
                    var end = bytes.Slice(position, width).IndexOfAnyExcept(unchangedAscii);
                    position += end < 0 ? width : end;
                    continue;
                }
                var valid = Rune.DecodeFromUtf8(bytes[position..], out var rune, out var length) == OperationStatus.Done;
                if (!valid)
                    length = 1;
                if (valid && (matcher == null || matcher.Matches(rune, bytes.Slice(position, length), cancellationToken)))
                {
                    var upper = conversion == CaseTransformation.Uppercase
                        || conversion == CaseTransformation.Capitalize && position == 0;
                    var changed = upper ? Rune.ToUpperInvariant(rune) : Rune.ToLowerInvariant(rune);
                    if (changed != rune)
                    {
                        builder ??= scratch == null ? ByteMemoryBuilder.CreateUnaccounted(0) : new ByteMemoryBuilder(0, scratch);
                        builder.Append(bytes[copiedThrough..position]);
                        var written = changed.EncodeToUtf8(encoded);
                        builder.Append(encoded[..written]);
                        copiedThrough = position + length;
                    }
                }
                if (firstOnly)
                    break;
                position += length;
            }
            if (builder == null)
                return value;
            builder.Append(bytes[copiedThrough..]);
            return ShellValue.FromBytes(builder.DetachSnapshot());
        }
        finally
        {
            builder?.Dispose();
        }
    }

    private static bool TryReadVerbatimPatternOperand(ShellSource source, out ShellValue value)
    {
        if (source.IsEmpty || source.AsSpan().ContainsAnyExcept(VerbatimPatternOperandBytes))
        {
            value = default;
            return false;
        }

        // These unquoted bytes remain unchanged during expansion. Glob activity stays with the caller.
        value = source.ToValue();
        return true;
    }

    private static ShellValue ProjectPatternRemoval(ShellValue value, ShellPattern pattern,
        BracedParameterOperatorKind kind, MemoryCapacity scratch, CancellationToken cancellationToken)
    {
        var shortest = kind is BracedParameterOperatorKind.RemovePrefixShortest or BracedParameterOperatorKind.RemoveSuffixShortest;
        var bytes = value.Bytes;
        ReadOnlyMemory<byte> slice;
        if (kind is BracedParameterOperatorKind.RemovePrefixShortest or BracedParameterOperatorKind.RemovePrefixLongest)
            slice = pattern.TryMatchPrefix(bytes.Span, shortest, cancellationToken, out var length) ? bytes[length..] : bytes;
        else
            slice = pattern.TryMatchSuffix(bytes.Span, shortest, cancellationToken, out var start) ? bytes[..start] : bytes;
        if (slice.Length == bytes.Length)
            return value;
        if (slice.IsEmpty)
            return ShellValue.Empty;
        // Own the retained result independently of a larger input backing buffer.
        scratch.Grow(MemoryCapacity.ArrayBackingBytes<byte>(slice.Length));
        return ShellValue.FromBytes(slice.ToArray());
    }

    private sealed record ParameterOperand(ShellValue Value, GlobMask? Mask);

    /// <summary>Reuses character matches across the fields of a single expanded pattern.</summary>
    private sealed class CasePatternMatcher(ParameterOperand operand, MemoryCapacity memory)
    {
        private const int EntryCount = 32;
        private readonly ParameterOperand _operand = operand;
        private readonly bool _bytePattern = operand.Mask != null && !System.Text.Unicode.Utf8.IsValid(operand.Value.Bytes.Span);
        private readonly MemoryCapacity _memory = memory;
        private Entries _entries;

        public bool Matches(Rune rune, ReadOnlySpan<byte> character, CancellationToken cancellationToken)
        {
            // Every candidate is a decoded scalar. Zero marks an unused slot and the low bit stores the result.
            var scalar = rune.Value;
            var key = (scalar + 1) << 1;
            ref var entry = ref _entries[(scalar ^ (scalar >> 5)) & (EntryCount - 1)];
            if ((entry & ~1) == key)
                return (entry & 1) != 0;

            var pattern = _operand.Value.Bytes.Span;
            var activity = _operand.Mask;
            var mask = activity == null ? default : activity.AsSpan();
            var matched = activity == null ? pattern.SequenceEqual(character)
                : TextGlobMatcher.MatchUtf8(pattern, in mask, character, requireEnd: true,
                    _bytePattern, ignoreAsciiCase: false, _memory, cancellationToken, out _) == GlobMatchResult.Match;
            entry = key | (matched ? 1 : 0);
            return matched;
        }

        [InlineArray(EntryCount)]
        private struct Entries
        {
            private int _first;
        }
    }

    private readonly record struct ParameterReadSyntax(
        ShellSource Name, SpecialParameterKind Special, VariableReference? Reference);

    private readonly record struct BracedParameterExpression(
        ShellSource Name,
        BracedParameterOperatorKind Kind,
        ShellSource Word,
        bool UsesColon,
        ParameterModifier Modifier);

    private static void AppendParameterFields(
        VariableReferenceKind kind, IEnumerable<ShellValue> fields, ExpandedWordBuilder output,
        bool allowWordSplitting, bool globQuoted, ExpansionQuoteContext quoteContext, PositionalStarSplit starSplit,
        AtFieldSource source, bool preserveQuotedEmpty)
    {
        preserveQuotedEmpty &= quoteContext == ExpansionQuoteContext.DoubleQuoted;
        if (kind == VariableReferenceKind.At)
            output.AppendFields(fields, allowWordSplitting, globQuoted, quoteContext, source);
        else if (kind == VariableReferenceKind.Star)
            output.AppendJoinedFields(fields, allowWordSplitting, globQuoted, starSplit, preserveQuotedEmpty);
        else
            foreach (var field in fields)
                if (preserveQuotedEmpty && field.IsEmpty)
                    output.MarkCurrentWordForEmission();
                else
                    output.AppendExpansion(field, allowWordSplitting, globQuoted);
    }
}
