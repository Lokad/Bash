using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

internal static partial class WordExpansion
{
    private enum ArithmeticDocumentRead { None, Operand, Delimiters, SelectorParentheses }

    /// <summary>Expands direct selectors before numeric writes, retaining their source and literal result.</summary>
    internal static ValueTask<ArithmeticOperand?> PrepareArithmeticAsync(
        ShellSource source, ScopedEvaluation scope, ExpansionPurpose purpose) =>
        PrepareArithmeticAsync(source, null, scope, purpose, null, ArithmeticDocumentRead.None);

    internal static ValueTask<ArithmeticOperand?> PrepareArithmeticAsync(
        ArithmeticSource syntax, in ScopedEvaluation scope, ExpansionPurpose purpose)
    {
        if (syntax.DirectOperand is { } direct && !scope.Effects.CancellationToken.IsCancellationRequested)
            return ValueTask.FromResult<ArithmeticOperand?>(scope.CanExpand ? direct : null);

        return PrepareArithmeticAsync(syntax.Source, syntax, scope, purpose, null, ArithmeticDocumentRead.None);
    }

    private static async ValueTask<ArithmeticOperand?> PrepareArithmeticAsync(
        ShellSource source, ArithmeticSource? syntax, ScopedEvaluation scope, ExpansionPurpose purpose,
        ShellScanContext? scanContext, ArithmeticDocumentRead documentRead)
    {
        scope.Effects.CancellationToken.ThrowIfCancellationRequested();
        if (!scope.CanExpand)
            return null;
        if (syntax?.DirectOperand is { } direct)
            return direct;
        if (syntax is { IsPositionalCount: true } or { PositionalCountAssignment: not null } or { LengthExpansion: not null }
            && scanContext == null && documentRead == ArithmeticDocumentRead.None
            && scope.ExpansionOrigin != LegacySubstitutionOrigin.HereDocument && source.Bytes.Equals(syntax.Source.Bytes))
        {
            if (syntax.IsPositionalCount)
                return PrepareNumericParameter(source, 0, 2, scope.Variables.PositionalParameters.Count, assignment: null, scope);
            if (syntax.PositionalCountAssignment is { } countAssignment)
                return PrepareNumericParameter(source, countAssignment.Target.OperandStart, countAssignment.Target.OperandStart + 2,
                    scope.Variables.PositionalParameters.Count, countAssignment, scope);
            if (syntax.LengthExpansion is { } length && scope.Variables.TryReadPlainScalar(length.Name, out var value))
                return PrepareNumericParameter(source, length.Start, length.End,
                    CountParameterCharacters(value, scope), length.Assignment, scope);
        }
        if (source.Length == 0)
            return ArithmeticOperand.FromValue(ShellValue.Empty);

        return await ExpandDynamicArithmeticAsync(source, syntax, scope, purpose, scanContext, documentRead).ConfigureAwait(false);
    }

    private static ArithmeticOperand PrepareNumericParameter(
        ShellSource source, int start, int end, int count,
        ArithmeticEvaluation.ParameterAssignment? assignment, ScopedEvaluation scope)
    {
        Span<byte> number = stackalloc byte[24];
        var digits = NumberFormatting.FormatNumber(count, number);
        var size = (long)start + digits.Length + source.Length - end;
        if (size >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();
        scope.Effects.Memory.Charge(MemoryCapacity.ArrayBackingBytes<byte>((int)size));
        var expanded = new byte[(int)size];
        source.AsSpan()[..start].CopyTo(expanded);
        digits.CopyTo(expanded.AsSpan(start));
        source.AsSpan()[end..].CopyTo(expanded.AsSpan(start + digits.Length));
        var expandedValue = ShellValue.FromBytes(expanded);
        return assignment != null
            ? ArithmeticOperand.FromExpandedAssignment(expandedValue, assignment, count)
            : ArithmeticOperand.FromValue(expandedValue);
    }

    private static async ValueTask<ArithmeticOperand?> ExpandDynamicArithmeticAsync(
        ShellSource source, ArithmeticSource? syntax, ScopedEvaluation scope, ExpansionPurpose purpose,
        ShellScanContext? scanContext, ArithmeticDocumentRead documentRead)
    {
        var budget = scope.Effects.Memory;
        // Bash expands the whole arithmetic word if any of these bytes require expansion.
        var expandSubscripts = source.AsSpan().IndexOfAny("$`~\u0001"u8) >= 0;
        var word = scanContext == null && documentRead == ArithmeticDocumentRead.None
            && scope.ExpansionOrigin != LegacySubstitutionOrigin.HereDocument
            && syntax is { ParameterWord: { } prepared } && source.Bytes.Equals(syntax.Source.Bytes)
            ? prepared : ReadOperandWord();
        if (documentRead is ArithmeticDocumentRead.Operand or ArithmeticDocumentRead.SelectorParentheses)
            await EchoScannedCaptureDocumentsAsync(source, GetScanContext(), scope).ConfigureAwait(false);
        if (documentRead is ArithmeticDocumentRead.Delimiters or ArithmeticDocumentRead.SelectorParentheses)
            await EchoArithmeticDelimiterDocumentsAsync(source, GetScanContext(), scope).ConfigureAwait(false);
        using var bytes = new ByteMemoryBuilder(0, budget.Workspace);
        Dictionary<int, ArithmeticOperand.Subscript>? subscripts = null;
        var firstPart = 0;
        for (var partIndex = 0; partIndex < word.Parts.Count && scope.CanExpand; partIndex++)
        {
            if (word.Parts[partIndex] is not SourceWordPart { Kind: WordPartKind.ArithmeticSubscript } selectorPart)
                continue;

            if (firstPart != partIndex)
                AppendFields((await ExpandAsync(word, purpose, firstPart, partIndex).ConfigureAwait(false)).Build());
            if (!scope.CanExpand)
                break;
            firstPart = partIndex + 1;
            var selector = selectorPart.Source;
            var subscript = selector.Slice(1, selector.Length - 2);
            var selectorPurpose = expandSubscripts || IsAssociativeTarget() ? ExpansionPurpose.Scalar : purpose;
            var selectorWord = subscript.Length == 0 ? new Word([])
                : Tokenizer.ReadExpansionWord(subscript, GetOperandSyntax(selectorPurpose), ShellQuoteKind.None, GetScanContext());
            var builder = await ExpandAsync(selectorWord, selectorPurpose, 0, selectorWord.Parts.Count)
                .ConfigureAwait(false);
            if (!scope.CanExpand)
                break;
            var expanded = ExpandedWord.JoinValuesWithSpaces(builder.Build(), budget);
            budget.Charge(256);
            subscripts ??= new Dictionary<int, ArithmeticOperand.Subscript>();
            subscripts.Add(bytes.Length, new ArithmeticOperand.Subscript(subscript,
                new ExpandedArraySubscript(expanded, QuoteForArithmetic: expandSubscripts)));
            bytes.Append((byte)'[').Append(expanded.Bytes).Append((byte)']');
        }
        var tail = scope.CanExpand && firstPart != word.Parts.Count
            ? (await ExpandAsync(word, purpose, firstPart, word.Parts.Count).ConfigureAwait(false)).Build()
            : [];
        if (!scope.CanExpand)
            return null;
        ShellValue value;
        if (subscripts == null && tail is [{ Segments: [var segment] }])
        {
            // The expanded segment already retains its admitted backing.
            value = segment.Content;
            if (value.Bytes.Length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
                throw new ByteMemoryBuilder.LimitExceededException();
        }
        else
        {
            AppendFields(tail);
            value = ShellValue.FromBytes(bytes.DetachSnapshot());
        }
        var lexical = syntax?.Syntax != null && value.Bytes.Span.SequenceEqual(source.AsSpan()) ? syntax.Syntax : null;
        return new ArithmeticOperand(value, subscripts, lexical);

        Word ReadOperandWord()
        {
            var context = GetScanContext();
            if (documentRead != ArithmeticDocumentRead.None)
                context.PreserveDelimiterLookahead = true;
            return Tokenizer.ReadArithmeticWord(source, GetOperandSyntax(purpose), context);
        }

        ShellScanContext GetScanContext()
        {
            if (scanContext == null)
            {
                scanContext = CreateExpansionScanContext(scope, syntax is { ExtendedQuotesDisabled: true });
                if (syntax is { Captures: { } captures } && source.Bytes.Equals(syntax.Source.Bytes)
                    && scanContext.ExtendedQuotesDisabled == syntax.ExtendedQuotesDisabled
                    && scanContext.LegacyOrigin != LegacySubstitutionOrigin.HereDocument && documentRead == ArithmeticDocumentRead.None)
                    scanContext.BorrowCommandSubstitutionLookahead(source, captures);
            }
            return scanContext;
        }

        void AppendFields(IReadOnlyList<ExpandedWord> fields)
        {
            if (fields.Count == 0)
                return;

            var length = ExpandedWord.GetJoinedValueLength(fields);
            if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes || length > int.MaxValue - bytes.Length)
                throw new ByteMemoryBuilder.LimitExceededException();

            ExpandedWord.CopyJoinedValueTo(fields, bytes.AppendSpan((int)length));
        }

        async Task<ExpandedWordBuilder> ExpandAsync(Word operand, ExpansionPurpose operandPurpose, int start, int end)
        {
            var builder = new ExpandedWordBuilder(scope.Variables, budget, operandPurpose, ImplicitEmptyPolicy.Preserve, scope.Effects.CancellationToken);
            await ExpandWordPartsAsync(operand, scope, builder, allowWordSplitting: false, TildeExpansion.None, start, end, echoQuotes: true)
                .ConfigureAwait(false);
            return builder;
        }

        bool IsAssociativeTarget()
        {
            var prefix = bytes.ToMemory();
            var spelling = prefix.Span;
            var start = spelling.Length;
            while (start > 0 && VariableNames.IsNamePart((char)spelling[start - 1]))
                start--;

            var name = prefix[start..];
            // The scan established the name parts. Keep admission before the first-byte check.
            budget.Workspace.Grow(checked(4L * name.Length));
            if (name.IsEmpty || !VariableNames.IsNameStart((char)spelling[start]))
                return false;

            var target = scope.Variables.ResolveNamerefName(Utf8Text.Decode(name));
            return scope.Variables.AssociativeArrays.ContainsKey(target);
        }
    }

    private static async Task EchoArithmeticDelimiterDocumentsAsync(ShellSource source, ShellScanContext scan, ScopedEvaluation scope)
    {
        var delimiters = new SubscriptDelimiterSpans(scan.SyntaxMemory, enabled: true, includeBareCaptures: false);
        try
        {
            var edits = new BracedParameterScanner.ParameterSpellingEdits();
            var cursor = new ShellSourceCursor(source, 0, scan);
            while (!cursor.IsAtEnd)
            {
                scope.Effects.CancellationToken.ThrowIfCancellationRequested();
                if (cursor.TrySkipReadAheadBodies() || cursor.TryConsumeQuoteOrEscape())
                    continue;
                // The bracket reader locates quotes without parsing an unquoted substitution.
                if (cursor.IsDoubleQuoted)
                {
                    var result = cursor.SkipNestedExpansion(BracedParameterRecognition.All, trackRenderedLines: false,
                        resolveLateSubscripts: false, BracedParameterScanner.LexicalQuotes.Preserve, ref edits, ref delimiters);
                    if (result is ShellNestedExpansionScan.Complete)
                        continue;
                }
                else if (cursor.TrySkipCommandSubstitutionLookahead())
                    continue;
                cursor.Advance();
            }
            if (delimiters.Ranges is { } ranges)
                foreach (var range in ranges)
                    await EchoScannedCaptureDocumentsAsync(source[range], scan, scope).ConfigureAwait(false);
        }
        finally { delimiters.Release(); }
    }

    private static ShellValue QuoteExpandedArithmeticIndex(ShellValue value, ScopedEvaluation scope)
    {
        var bytes = value.Bytes.Span;
        var first = bytes.IndexOfAny("[]'~"u8);
        if (first < 0)
            return value;

        var cancellationToken = scope.Effects.CancellationToken;
        long length = bytes.Length;
        foreach (var b in bytes[first..])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NeedsEscape(b))
                length++;
        }
        if (length > ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();

        scope.Effects.Memory.Charge(checked(32L + length));
        var escaped = new byte[(int)length];
        bytes[..first].CopyTo(escaped);
        var position = first;
        foreach (var b in bytes[first..])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (NeedsEscape(b))
                escaped[position++] = (byte)'\\';
            escaped[position++] = b;
        }
        return ShellValue.FromBytes(escaped);

        // These escapes survive the arithmetic quote-removal pass.
        static bool NeedsEscape(byte b) => b is (byte)'[' or (byte)']' or (byte)'\'' or (byte)'~';
    }

    /// <summary>Evaluates through shared reference selection without recursive asynchronous callback stacks.</summary>
    internal static ValueTask<long?> EvaluateArithmeticAsync(
        ArithmeticOperand expression, in ScopedEvaluation scope, ArithmeticFailureMode failureMode) =>
        EvaluateArithmeticAsync(expression, scope, failureMode, null, ShellValue.Empty);

    internal static ValueTask<long?> EvaluateArithmeticAsync(
        ArithmeticOperand expression, in ScopedEvaluation scope, ArithmeticFailureMode failureMode, ShellValue command) =>
        EvaluateArithmeticAsync(expression, scope, failureMode, null, command);

    internal delegate bool ArithmeticOutputAssignment(VariableReference reference, ResolvedVariableReference target,
        ShellValue value, bool usesSavedProjection);

    internal static ValueTask<long?> EvaluateArithmeticAsync(
        ArithmeticOperand expression, in ScopedEvaluation scope, ArithmeticFailureMode failureMode,
        ArithmeticOutputAssignment? assignOutput, ShellValue command)
    {
        if (scope.Arithmetic is { } parent)
            return EnqueueNestedAsync(expression, scope, failureMode, assignOutput, command, parent);

        if (assignOutput == null && expression.Syntax?.Prepared.SingleName is { } name && scope.CanExpand
            && scope.Variables.TryReadPlainScalar(name.Name, out var stored))
        {
            var cancellation = scope.Effects.CancellationToken;
            cancellation.ThrowIfCancellationRequested();
            if (TryReadStoredInteger(stored, cancellation, out var value))
            {
                cancellation.ThrowIfCancellationRequested();
                return ValueTask.FromResult<long?>(value);
            }
        }
        else if (assignOutput == null && TryEvaluatePreparedOperation(expression, scope, out var preparedValue))
            return ValueTask.FromResult<long?>(preparedValue);
        return EvaluateCoreAsync(expression, scope, failureMode, assignOutput, command);

        static ValueTask<long?> EnqueueNestedAsync(ArithmeticOperand expression, ScopedEvaluation scope,
            ArithmeticFailureMode failureMode, ArithmeticOutputAssignment? assignOutput, ShellValue command, ArithmeticContext parent)
        {
            return parent.Work.Enqueue(EvaluateNestedAsync);

            ValueTask<long?> EvaluateNestedAsync()
            {
                var storedExpression = expression.IsStoredValue ? expression : parent.StoredExpression;
                if (parent.Depth >= ShellSourceCursor.MaximumNestedExpansionDepth)
                {
                    // A selector within a stored expression can reach the limit first.
                    var recursiveOperand = parent.IsIntegerPromotion ? expression : storedExpression;
                    var recursionError = recursiveOperand != null
                        ? new ArithmeticError(ArithmeticErrorKind.ExpressionRecursionLimit, recursiveOperand.Value) { Token = recursiveOperand.Value }
                        : new ArithmeticError(ArithmeticErrorKind.NestingLimit, expression.Value);
                    return ReportLimitAsync(recursionError);
                }

                var context = parent.EnterNested(storedExpression);
                return EvaluateCoreAsync(expression, scope with { Arithmetic = context }, failureMode, assignOutput, command);
            }

            async ValueTask<long?> ReportLimitAsync(ArithmeticError error)
            {
                await ReportArithmeticErrorAsync(error, scope, failureMode, command).ConfigureAwait(false);
                return null;
            }
        }

        static ValueTask<long?> EvaluateCoreAsync(ArithmeticOperand expression, ScopedEvaluation scope,
            ArithmeticFailureMode failureMode, ArithmeticOutputAssignment? assignOutput, ShellValue command) =>
            scope.Effects.Memory.ArithmeticParsers.EvaluateAsync(expression, scope, failureMode, assignOutput, command);
    }

    private static bool TryEvaluatePreparedOperation(ArithmeticOperand expression, in ScopedEvaluation scope, out long value)
    {
        value = 0;
        if (!scope.CanExpand)
            return false;
        if (expression.ExpandedAssignment is { } expanded)
            return TryApplyPreparedAtomicAssignment(expanded.Template.Target,
                new ArithmeticEvaluation.AtomicRightOperand(expanded.Value), scope, out value);
        return expression.Syntax?.Prepared.BindingOperation switch
        {
            ArithmeticEvaluation.NameBinary binary => TryEvaluatePreparedBinary(binary, scope, out value),
            ArithmeticEvaluation.NameUpdate update => TryApplyPreparedUpdate(update, scope, out value),
            ArithmeticEvaluation.NameAssignment assignment => TryApplyPreparedAssignment(assignment, scope, out value),
            ArithmeticEvaluation.ConditionalAssignment conditional => TryEvaluateConditionalAssignment(conditional, scope, out value),
            _ => false,
        };
    }

    private static bool TryEvaluateConditionalAssignment(ArithmeticEvaluation.ConditionalAssignment conditional,
        in ScopedEvaluation scope, out long value)
    {
        value = 0;
        if (!TryEvaluatePreparedBinary(conditional.Condition, scope, out var condition))
            return false;

        // A plain scalar read has no effects. If the reached assignment needs the
        // grammar path, it is safe to restart there with the live bindings.
        var operand = 0L;
        var reachesAssignment = conditional.Operator == ArithmeticEvaluation.BinaryOperator.LogicalAnd
            ? condition != 0 : condition == 0;
        if (reachesAssignment && !TryApplyPreparedAssignment(conditional.Assignment, scope, out operand))
            return false;
        return ArithmeticEvaluation.TryApplyIntegerBinary(conditional.Operator, condition, operand, suppressed: false, out value);
    }

    private static bool TryApplyPreparedUpdate(ArithmeticEvaluation.NameUpdate update, in ScopedEvaluation scope, out long value)
    {
        value = 0;
        if (!TrySelectPreparedWrite(update.Name.Name, readCurrent: true, scope, out var target, out var current)
            || !ArithmeticEvaluation.TryApplyIntegerBinary(update.Operator, current, 1, suppressed: false, out var assigned))
            return false;
        value = update.Postfix ? current : assigned;
        PublishPreparedWrite(target, assigned, scope);
        return true;
    }

    private static bool TryApplyPreparedAssignment(ArithmeticEvaluation.NameAssignment assignment, in ScopedEvaluation scope, out long value)
    {
        if (assignment is ArithmeticEvaluation.NameAssignment.Atomic atomic)
            return TryApplyPreparedAtomicAssignment(atomic.Target, atomic.Operand, scope, out value);

        value = 0;
        var binding = assignment.Target;
        if (assignment is not ArithmeticEvaluation.NameAssignment.WithBinaryOperand compound
            || !TrySelectPreparedWrite(binding.Name.Name, readCurrent: true, scope, out var target, out var current)
            || !TryEvaluatePreparedBinary(compound.Binary, scope.Variables, scope.Effects.CancellationToken, out var operand)
            || !ArithmeticEvaluation.TryApplyIntegerAssignment(binding.Operator, current, operand, suppressed: false, out value))
            return false;
        PublishPreparedWrite(target, value, scope);
        return true;
    }

    private static bool TryApplyPreparedAtomicAssignment(ArithmeticEvaluation.AssignmentTarget binding,
        ArithmeticEvaluation.AtomicRightOperand right, in ScopedEvaluation scope, out long value)
    {
        value = 0;
        // A plain assignment selects the destination without evaluating its old value.
        if (!TrySelectPreparedWrite(binding.Name.Name, binding.Operator != ArithmeticEvaluation.AssignmentOperator.Assign,
            scope, out var target, out var current))
            return false;

        var operand = right.Number;
        var cancellation = scope.Effects.CancellationToken;
        if (right.Name is { } operandName)
        {
            if (!TryReadPreparedInteger(scope.Variables, operandName.Name, cancellation, out operand))
                return false;
            cancellation.ThrowIfCancellationRequested();
        }
        if (!ArithmeticEvaluation.TryApplyIntegerAssignment(binding.Operator, current, operand, suppressed: false, out value))
            return false;
        PublishPreparedWrite(target, value, scope);
        return true;
    }

    private static bool TrySelectPreparedWrite(BindingName name, bool readCurrent, in ScopedEvaluation scope,
        out Variables.OwnedScalar target, out long current)
    {
        target = default;
        current = 0;
        // A prepared write can complete here only when it has no separate bindings to publish.
        if (scope.SelectorBindings != null || scope.ExpansionWriteTarget != null
            || scope.AssignsCaptureArithmetic && scope.Context.CaptureEnvironment != null)
            return false;

        var cancellation = scope.Effects.CancellationToken;
        cancellation.ThrowIfCancellationRequested();
        if (!Variables.OwnedScalar.TrySelect(scope.Variables, name, out target)
            || readCurrent && !TryReadStoredInteger(target.Value, cancellation, out current))
            return false;
        cancellation.ThrowIfCancellationRequested();
        return true;
    }

    private static void PublishPreparedWrite(Variables.OwnedScalar target, long value, in ScopedEvaluation scope)
    {
        target.Replace(ShellValue.FromInteger(value), scope.Effects.Memory, scope.Effects.AllexportEnabled);
        scope.Effects.CancellationToken.ThrowIfCancellationRequested();
    }

    private static bool TryEvaluatePreparedBinary(ArithmeticEvaluation.NameBinary binary, in ScopedEvaluation scope, out long value)
    {
        var cancellation = scope.Effects.CancellationToken;
        cancellation.ThrowIfCancellationRequested();
        return TryEvaluatePreparedBinary(binary, scope.Variables, cancellation, out value);
    }

    private static bool TryEvaluatePreparedBinary(ArithmeticEvaluation.NameBinary binary, Variables variables,
        CancellationToken cancellation, out long value)
    {
        value = 0;
        if (!TryReadPreparedInteger(variables, binary.Name.Name, cancellation, out var operand))
            return false;
        cancellation.ThrowIfCancellationRequested();
        var left = binary.ConstantFirst ? binary.Constant : operand;
        var right = binary.ConstantFirst ? operand : binary.Constant;
        return ArithmeticEvaluation.TryApplyIntegerBinary(binary.Operator, left, right, suppressed: false, out value);
    }

    private static bool TryReadPreparedInteger(Variables variables, BindingName name, CancellationToken cancellation, out long number)
    {
        number = 0;
        return variables.TryReadPlainScalar(name, out var stored) && TryReadStoredInteger(stored, cancellation, out number);
    }

    private static bool TryReadStoredInteger(ShellValue value, CancellationToken cancellation, out long number)
    {
        number = 0;
        return value.IsEmpty || ArithmeticEvaluation.TryParseIntegerLiteral(value.Bytes.Span, cancellation, out number);
    }

    /// <summary>Keeps one idle parser per evaluation. Nested or suspended parses own their parser until they settle.</summary>
    internal sealed class ArithmeticParserCache
    {
        private ScopedArithmeticParser? _idle;

        internal async ValueTask<long?> EvaluateAsync(ArithmeticOperand expression, ScopedEvaluation scope,
            ArithmeticFailureMode failureMode, ArithmeticOutputAssignment? assignOutput, ShellValue command)
        {
            var parser = Interlocked.Exchange(ref _idle, null) ?? new ScopedArithmeticParser();
            try
            {
                ArithmeticContext? root = null;
                if (scope.Arithmetic == null)
                {
                    root = parser.BeginRoot(failureMode == ArithmeticFailureMode.Promotion,
                        expression.IsStoredValue ? expression : null);
                    scope = scope with { Arithmetic = root };
                }

                var evaluation = parser.EvaluateOperandAsync(expression, scope, failureMode, assignOutput, command);
                return await (root == null ? evaluation : root.RunAsync(evaluation)).ConfigureAwait(false);
            }
            finally
            {
                parser.Clear();
                Interlocked.CompareExchange(ref _idle, parser, null);
            }
        }
    }

    /// <summary>Keeps binding state with the parser for the lifetime of one arithmetic operand.</summary>
    private sealed class ScopedArithmeticParser : ArithmeticEvaluation.Parser<ArithmeticTarget>
    {
        private ArithmeticContext? _root;
        private ScopedEvaluation _scope;
        private ArithmeticFailureMode _failureMode;
        private ArithmeticOutputAssignment? _assignOutput;
        private ShellValue _command;
        private bool _literalLetSelectors;
        private bool _isStoredValue;
        private bool _referenceFailureReported;

        public ArithmeticContext BeginRoot(bool promotion, ArithmeticOperand? storedExpression)
        {
            if (_root == null)
                return _root = new ArithmeticContext(promotion, storedExpression);
            _root.BeginRoot(promotion, storedExpression);
            return _root;
        }

        public async ValueTask<long?> EvaluateOperandAsync(ArithmeticOperand expression, ScopedEvaluation scope,
            ArithmeticFailureMode failureMode, ArithmeticOutputAssignment? assignOutput, ShellValue command)
        {
            _scope = scope;
            _failureMode = failureMode;
            _assignOutput = assignOutput;
            _command = command;
            _literalLetSelectors = assignOutput != null && scope.Effects.AssocExpandOnceEnabled;
            _isStoredValue = expression.IsStoredValue;
            BeginParse(expression, scope.Effects.Memory.Workspace, scope.Effects.CancellationToken,
                _literalLetSelectors ? scope.Variables : null);
            var result = await EvaluateAsync().ConfigureAwait(false);
            if (!scope.CanExpand)
                return null;
            if (result.Error is not { } error)
                return result.Value;
            if (!_referenceFailureReported)
                await ReportArithmeticErrorAsync(error, scope, failureMode, command).ConfigureAwait(false);
            return null;
        }

        public void Clear()
        {
            ClearParse();
            _root?.ClearRoot();
            _scope = default;
            _failureMode = default;
            _assignOutput = null;
            _command = default;
            _literalLetSelectors = false;
            _isStoredValue = false;
            _referenceFailureReported = false;
        }

        protected override ValueTask<ArithmeticBinding<ArithmeticTarget>> BindReferenceAsync(ArithmeticReference selected, ArithmeticReferenceUse use)
        {
            if (use == ArithmeticReferenceUse.Read && _assignOutput == null
                && selected.PreparedScalar is { } prepared && _scope.CanExpand
                && _scope.Variables.TryReadPlainScalar(prepared.Name, out var stored))
            {
                // The live ordinary slot establishes the prepared reference's kind and owner.
                var target = new ArithmeticTarget(prepared, use, null, false);
                return ReadBindingAsync(stored, target, selected.Syntax.Kind);
            }
            return BindSelectedReferenceAsync(selected, use);
        }

        private async ValueTask<ArithmeticBinding<ArithmeticTarget>> BindSelectedReferenceAsync(
            ArithmeticReference selected, ArithmeticReferenceUse use)
        {
            var savedProjection = use == ArithmeticReferenceUse.Assign ? GetSavedOutputProjection(selected.Syntax) : null;
            var target = await SelectAsync(selected, use, savedProjection).ConfigureAwait(false);
            if (!_scope.CanExpand)
            {
                _referenceFailureReported = true;
                return new ArithmeticBinding<ArithmeticTarget>(
                    new ArithmeticError(ArithmeticErrorKind.InvalidTarget, selected.Syntax.Name.ToValue()));
            }

            // Bad read subscripts diagnose and yield zero. A later write may select a newly created array.
            var stored = ShellValue.Empty;
            if (use == ArithmeticReferenceUse.Read)
            {
                if (target.Fallback is ArithmeticReferenceFallback.Invalid { IsNameref: true } raw)
                    stored = raw.Subject;
                else if (target.Location is { } location
                    && location is not ResolvedVariableReference.Indexed { ReadAsUnset: true }
                    && location.TryRead(_scope.Variables, out var read))
                    stored = read;
                else if (_scope.Effects.NounsetEnabled
                    && (target.Location is not { } selectedLocation || !HasAssignedBase(selectedLocation, _scope.Variables)))
                {
                    var name = (target.Location?.Name ?? selected.Syntax.Name).ToValue();
                    await _scope.Effects.ReportUnboundParameterAsync([name], _scope, hereDocument: false).ConfigureAwait(false);
                    _referenceFailureReported = true;
                    return new ArithmeticBinding<ArithmeticTarget>(new ArithmeticError(ArithmeticErrorKind.InvalidTarget, name));
                }
            }
            return await ReadBindingAsync(stored, target, selected.Syntax.Kind).ConfigureAwait(false);
        }

        private ValueTask<ArithmeticBinding<ArithmeticTarget>> ReadBindingAsync(
            ShellValue stored, ArithmeticTarget target, VariableReferenceKind kind) =>
            TryReadStoredInteger(stored, _scope.Effects.CancellationToken, out var value)
                ? new(new ArithmeticBinding<ArithmeticTarget>(target, value))
                : EvaluateStoredBindingAsync(stored, target, kind);

        private async ValueTask<ArithmeticBinding<ArithmeticTarget>> EvaluateStoredBindingAsync(
            ShellValue stored, ArithmeticTarget target, VariableReferenceKind kind)
        {
            // Values are arithmetic expressions, not fresh shell source. Share the
            // existing numeric pump so recursive reads never grow a callback stack.
            _scope.Effects.Memory.Charge(checked(256L + 4L * stored.Bytes.Length));
            var nestedScope = kind != VariableReferenceKind.Name
                && _scope.Arithmetic is { IsIntegerPromotion: true, ReadThroughElement: false } active
                ? _scope with { Arithmetic = active.ThroughElement() } : _scope;
            var nested = await EvaluateArithmeticAsync(ArithmeticOperand.FromStoredValue(stored),
                nestedScope, _failureMode, _assignOutput, _command).ConfigureAwait(false);
            if (nested is { } number)
                return new ArithmeticBinding<ArithmeticTarget>(target, number);

            _referenceFailureReported = true;
            return new ArithmeticBinding<ArithmeticTarget>(new ArithmeticError(ArithmeticErrorKind.InvalidExpression, stored));
        }

        protected override async ValueTask<ArithmeticError?> AssignTargetAsync(ArithmeticReference selected, ArithmeticTarget binding, long value)
        {
            var reference = selected.Syntax;
            if (_scope.AssignsCaptureArithmetic && reference.Kind == VariableReferenceKind.Name
                && _scope.ExposeCaptureAssignment(reference.Name))
                binding = await SelectAsync(selected, ArithmeticReferenceUse.Assign, savedProjection: null).ConfigureAwait(false);
            ShellValue? formattedValue = null;
            if (_assignOutput == null && binding.Use == ArithmeticReferenceUse.Read
                && selected.PreparedScalar is { } prepared && ReferenceEquals(binding.Location, prepared)
                && _scope.SelectorBindings == null && _scope.ExpansionWriteTarget == null && _scope.CanExpand)
            {
                // A stored expression or RHS can change the binding after the read.
                formattedValue = ShellValue.FromInteger(value);
                if (_scope.Variables.TryReplaceOwnedScalar(reference.Name, formattedValue.Value,
                    _scope.Effects.Memory, _scope.Effects.AllexportEnabled))
                    return null;
            }
            // A reached read can require a new write selection after the RHS runs.
            if (binding.Fallback == null && binding.Use == ArithmeticReferenceUse.Read)
            {
                var savedProjection = GetSavedOutputProjection(reference);
                // let words and stored arithmetic expressions select their associative output at the write.
                var selectsAssociativeOutput = (_assignOutput != null || _isStoredValue)
                    && reference.Kind != VariableReferenceKind.Name
                    && binding.Location is ResolvedVariableReference.Associative;
                if (savedProjection.HasValue || binding.Location == null || selectsAssociativeOutput
                    || reference.Kind == VariableReferenceKind.Name
                    && (!_scope.Variables.TryResolveBinding(reference.Name, selectOwner: null, out var resolved)
                        || resolved.Reference.Kind != VariableReferenceKind.Name || resolved.IsArrayNameref))
                    binding = await SelectAsync(selected, ArithmeticReferenceUse.Assign, savedProjection).ConfigureAwait(false);
            }
            if (!_scope.CanExpand)
            {
                _referenceFailureReported = true;
                return new ArithmeticError(ArithmeticErrorKind.InvalidTarget, reference.Name.ToValue());
            }
            if (binding.Fallback is { } fallback)
            {
                if (fallback is ArithmeticReferenceFallback.Circular circular)
                {
                    var rebound = _scope.Variables.TryResolveBinding(circular.Target.Name, selectOwner: null, out var current)
                        ? current : (VariableBinding?)null;
                    if (rebound == null && current.Name == circular.Target.Name)
                        await ReportCycleAsync(circular.Target.Name, binding.Use == ArithmeticReferenceUse.Read ? 3 : 1).ConfigureAwait(false);
                    if (_scope.CanExpand)
                        return AssignCircular(circular.Target, rebound);
                }
                else if (fallback is ArithmeticReferenceFallback.Invalid invalid && (!invalid.IsNameref || !invalid.Subject.IsEmpty))
                    await _scope.Effects.ReportInvalidAssignmentIdentifierAsync(_command, invalid.Subject, _scope)
                        .ConfigureAwait(false);
                else if (fallback is ArithmeticReferenceFallback.ProjectedElement { Subject: { } subject })
                    await _scope.Effects.ReportInvalidAssignmentIdentifierAsync(_command, subject, _scope)
                        .ConfigureAwait(false);
                return null;
            }
            var target = binding.Location;
            // A diagnosed invalid write still returns its numeric value without changing storage.
            if (target == null)
                return null;
            var formatted = formattedValue ?? ShellValue.FromInteger(value);
            // Builtin output selects its local fallback before checking that destination's readonly state.
            if (_assignOutput != null && _assignOutput(reference, target, formatted, binding.UsesSavedProjection))
            {
                // The authored temporary scalar remains the read source across let operands.
                if (binding.UsesSavedProjection)
                    _scope.Variables.TrySetResolvedScalar(reference.Name, formatted, _scope.Effects.Memory);
                return null;
            }
            if (_assignOutput == null)
                target = target.SelectPrefixElementWrite(reference, _scope);
            var activeVariables = _scope.Variables;
            var targetVariables = target.BindingOwner ?? activeVariables;
            var recreatesBinding = target is ResolvedVariableReference.Indexed { RecreatesBinding: true };
            var sourceReadonly = activeVariables.IsReadonlyWriteTarget(reference.Name, out var sourceBinding);
            var sourceOwnsReadonly = sourceBinding is not { IsArrayNameref: true } marked
                || marked.Name == target.Name && ReferenceEquals(marked.Owner, targetVariables);
            var readOnly = sourceReadonly && sourceOwnsReadonly
                || (target.Name != reference.Name || !ReferenceEquals(targetVariables, activeVariables))
                    && (recreatesBinding ? targetVariables.IsReadonlyBinding(target.Name) : targetVariables.IsReadonly(target.Name))
                || _scope.ExpansionWriteTarget is { PreparingPrefixes: true }
                    && _scope.GetExpansionWriteTarget(reference.Name)?.IsReadonlyWriteTarget(reference.Name, out _) == true;
            if (_assignOutput == null && !readOnly && AssignExpansion(reference, target, sourceBinding, formatted))
            {
                if (reference.Kind == VariableReferenceKind.Name && reference.Name == FieldSeparators.Name
                    && target is ResolvedVariableReference.Indexed { IsWholeBindingRead: true }
                    && target.Name == FieldSeparators.Name)
                    targetVariables.UseVisibleFieldSeparators();
                return null;
            }
            var namerefFailure = _scope.Variables.GetNamerefAssignmentFailure(
                reference.Name, target.Name, formatted, _scope.Effects.Memory);
            var unsetNameref = target.IsWholeBindingRead && sourceBinding is { IsUnsetNameref: true };
            if (namerefFailure != NamerefAssignmentFailure.None && (!readOnly || unsetNameref))
            {
                // A rejected nameref initializer diagnoses without discarding the arithmetic value.
                if (!readOnly || namerefFailure == NamerefAssignmentFailure.InvalidTarget)
                    await _scope.Effects.ReportInvalidAssignmentIdentifierAsync(_command,
                        namerefFailure == NamerefAssignmentFailure.InvalidTarget ? formatted : ShellValue.Empty, _scope)
                        .ConfigureAwait(false);
                return null;
            }
            if (!readOnly)
                return new ArithmeticError(ArithmeticErrorKind.InvalidTarget, reference.Name.ToValue());
            // Spelled subscripts and implicit indexed element zero retain the operand name.
            var diagnosticName = reference.Kind != VariableReferenceKind.Name
                || target is ResolvedVariableReference.Indexed { IsWholeBindingRead: true } ? reference.Name : target.Name;
            return new ArithmeticError(ArithmeticErrorKind.ReadonlyVariable, diagnosticName.ToValue());

            ArithmeticError? AssignCircular(ResolvedVariableReference.Indexed target, VariableBinding? resolved)
            {
                var variables = _scope.Variables;
                var sourceName = target.Name;
                // RHS/index writes may already have broken the cycle. Keep its index, not its old name lookup.
                if (resolved is { } binding)
                    target = new ResolvedVariableReference.Indexed(binding.Name, target.Index);
                var destination = resolved?.Owner ?? _scope.Context.GetGlobalBindingOwner(target.Name, variables);
                var forwarded = ReferenceEquals(destination, variables) ? _scope.GetExpansionWriteTarget(sourceName) : null;
                if (variables.IsReadonly(sourceName) || destination.IsReadonly(target.Name)
                    || forwarded?.IsReadonly(target.Name) == true)
                    return new ArithmeticError(ArithmeticErrorKind.ReadonlyVariable, target.Name.ToValue());

                if (resolved == null)
                {
                    // A cycle falls back to the original name globally, without changing a local alias.
                    if (!ReferenceEquals(destination, variables))
                    {
                        // Hidden nameref text survives at index zero; hidden scalar/array contents do not.
                        var previous = destination.TryGetNameref(target.Name, out var alias) ? alias : (ShellValue?)null;
                        destination.RecreateDeclarationArray(target.Name, ArrayKind.Indexed);
                        if (previous is { } scalar)
                            destination.SetResolvedValuePreservingArray(target.Name, scalar, _scope.Effects.Memory);
                    }
                    else if (!TryDeclareIndexedArrayForReferenceWrite(destination, forwarded, target.Name))
                        return new ArithmeticError(ArithmeticErrorKind.InvalidTarget, target.Name.ToValue());
                }

                var writeScope = ReferenceEquals(destination, variables) ? _scope
                    : _scope with { Variables = destination, ExpansionWriteTarget = null, SelectorBindings = null };
                return target.TryPublishValue(writeScope, sourceName, ShellValue.FromInteger(value))
                    ? null : new ArithmeticError(ArithmeticErrorKind.InvalidTarget, target.Name.ToValue());
            }
        }

        private VariableBinding? GetSavedOutputProjection(VariableReference reference) =>
            _assignOutput != null && reference.Kind == VariableReferenceKind.Name
                && _scope.SelectorBindings?.TryResolveSavedArrayNameref(reference.Name, out var binding) == true ? binding : null;

        private async ValueTask<ArithmeticTarget> SelectAsync(ArithmeticReference selected, ArithmeticReferenceUse use,
            VariableBinding? savedProjection)
        {
            var reference = selected.Syntax;
            var cyclic = false;
            if (reference.Kind != VariableReferenceKind.Name && _scope.Variables.TryGetNameref(reference.Name, out _)
                && !_scope.Variables.TryResolveBinding(reference.Name, selectOwner: null, out var repeated))
            {
                // Lookup precedes selector effects, which may break the cycle themselves.
                cyclic = true;
                if (repeated.Name == reference.Name)
                    await ReportCycleAsync(reference.Name, 2).ConfigureAwait(false);
            }
            var target = await ResolveReferenceAsync(reference,
                use == ArithmeticReferenceUse.Read ? ReferenceUse.ArithmeticRead : ReferenceUse.ArithmeticAssign,
                _scope, ExpansionPurpose.ArithmeticSource, targetVariables: _scope.Variables, indexVariables: _scope.Variables,
                preparedSubscript: selected.ExpandedSubscript, command: _command, savedProjection: savedProjection,
                literalAssociativeSubscript: _literalLetSelectors
                    && (use == ArithmeticReferenceUse.Read || reference.Kind != VariableReferenceKind.Name),
                preparedScalar: _assignOutput == null ? selected.PreparedScalar : null)
                .ConfigureAwait(false);
            ArithmeticReferenceFallback? fallback = null;
            if (target is { Name.IsEmpty: true })
            {
                // Retain the selected index even when a cyclic write must create its own array.
                if (reference.Kind == VariableReferenceKind.Name)
                {
                    if (_scope.Variables.TryResolveBinding(reference.Name, selectOwner: null, out var binding)
                        && binding.TryGetInvalidNameref(out var raw))
                        fallback = new ArithmeticReferenceFallback.Invalid(raw, IsNameref: true);
                }
                else if (cyclic && target is ResolvedVariableReference.Indexed indexed)
                    fallback = new ArithmeticReferenceFallback.Circular(new ResolvedVariableReference.Indexed(reference.Name, indexed.Index));
                else
                {
                    if (_scope.Variables.TryResolveBinding(reference.Name, selectOwner: null, out var binding)
                        && binding.IsArrayNameref && TryFollowArrayNamerefProjections(ref binding, _scope,
                        BindingResolution.Referent, MissingProjectedLiteral.RetainNameref))
                    {
                        var subject = binding.IsArrayNameref ? GetArrayNamerefDiagnosticSubject(binding)
                            : binding.IsUnsetNameref ? ShellValue.Empty : binding.Reference.ToValue(_scope.Effects.Memory);
                        fallback = new ArithmeticReferenceFallback.ProjectedElement(binding.IsArrayNameref && subject.IsEmpty ? null : subject);
                    }
                    else
                        fallback = new ArithmeticReferenceFallback.Invalid(binding.Reference.Kind == VariableReferenceKind.Name
                            ? ShellValue.Empty : binding.Reference.ToValue(_scope.Effects.Memory), IsNameref: false);
                }
                if (fallback != null)
                    target = null;
            }
            return new ArithmeticTarget(target, use, fallback, savedProjection.HasValue);
        }

        private async Task ReportCycleAsync(BindingName name, int count)
        {
            for (var index = 0; index < count && _scope.CanExpand; index++)
                await _scope.Effects.ReportCircularNameReferenceAsync(name, _scope).ConfigureAwait(false);
        }

        private bool AssignExpansion(VariableReference reference, ResolvedVariableReference target,
            VariableBinding? sourceBinding, ShellValue value)
        {
            if (target.BindingOwner is { } owner && !ReferenceEquals(owner, _scope.Variables))
                return target.TryPublishValue(_scope with { Variables = owner, ExpansionWriteTarget = null, SelectorBindings = null },
                    reference.Name, value);
            // Whole-name writes retain scalar-prefix ownership and preserve the caller's array.
            // Element namerefs use their already selected location, without replaying the selector.
            if (reference.Kind == VariableReferenceKind.Name
                && sourceBinding is { Reference.Kind: VariableReferenceKind.Name, IsArrayNameref: false })
                return TrySetWritableVariable(reference.Name, sourceBinding, value, _scope, exportArray: false).HasValue;
            return target.TryPublishValue(_scope, reference.Name, value);
        }
    }

    private static Task ReportArithmeticErrorAsync(ArithmeticError error, ScopedEvaluation scope, ArithmeticFailureMode failureMode, ShellValue command)
    {
        var message = ShellValue.FromText(error.Message);
        var showCommand = !command.IsEmpty && (error.Token.HasValue
            || failureMode == ArithmeticFailureMode.IntegerAssignment && error.Kind != ArithmeticErrorKind.ReadonlyVariable)
            && (error.Kind != ArithmeticErrorKind.ExpressionRecursionLimit || scope.Arithmetic is not { ReadThroughElement: true });
        ReadOnlySpan<ShellValue> subject = showCommand
            ? [command, ShellValue.FromText(": "), error.Subject]
            : [error.Subject];
        ReadOnlySpan<ShellValue> detail = error.Token is { } token
            ? [message, ShellValue.FromText(" (error token is \""), token, ShellValue.FromText("\")")]
            : [message];
        if (failureMode == ArithmeticFailureMode.Diagnostic
            && scope.Context.SourceMemory?.Kind == SourceMemory.ReaderKind.ImportedFunction
            && scope.Context.Coordinates.Line == 0)
            return scope.Effects.ReportCommandDiagnosticAsync(subject, detail, scope);
        if (failureMode is ArithmeticFailureMode.Diagnostic or ArithmeticFailureMode.Promotion)
            return scope.Effects.ReportBuiltinDiagnosticAsync(subject, detail, scope.Context);
        if (failureMode == ArithmeticFailureMode.IntegerAssignment)
            return scope.Effects.ReportIntegerAssignmentFailureAsync(subject, detail, scope);
        var failure = failureMode == ArithmeticFailureMode.ArrayIndex
            ? ExpansionFailureKind.ArrayIndex : ExpansionFailureKind.Arithmetic;
        return scope.Effects.ReportUnitExpansionFailureAsync(subject, detail, scope, failure);
    }

    // Missing read locations are selected again for writing unless selection retained a fallback.
    private readonly record struct ArithmeticTarget(
        ResolvedVariableReference? Location, ArithmeticReferenceUse Use, ArithmeticReferenceFallback? Fallback, bool UsesSavedProjection);

    private abstract record ArithmeticReferenceFallback
    {
        private ArithmeticReferenceFallback() { }

        internal sealed record Circular(ResolvedVariableReference.Indexed Target) : ArithmeticReferenceFallback;
        internal sealed record Invalid(ShellValue Subject, bool IsNameref) : ArithmeticReferenceFallback;
        internal sealed record ProjectedElement(ShellValue? Subject) : ArithmeticReferenceFallback;
    }

    internal enum ArithmeticFailureMode { Diagnostic, Expansion, ArrayIndex, IntegerAssignment, Promotion }
}
