using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private static readonly BindingName TracePrefixName = "PS4";
    private static readonly ShellValue DefaultTracePrefix = ShellValue.FromText("+ ");
    private const uint NonEmptyTraceOperator = (uint)'-' | ((uint)'n' << 8);

    internal bool Tracing => _state.HasOption(ShellOption.Xtrace);
    private bool ReadsNumberedCommandUnits => _state.ForkKind == null && !_state.UsesCommandStringExpansionExit;

    private static ShellValue AppendTraceWord(ByteMemoryBuilder? record, ShellValue word)
    {
        if (record == null)
            return word;
        if (record.Length != 0)
            record.Append((byte)' ');
        if (!ShellArgumentEscaping.TryAppendTraceWord(record, word.Bytes.Span, assignmentValue: false))
            throw new ByteMemoryBuilder.LimitExceededException();
        return word;
    }

    private static void AppendTraceWords(ByteMemoryBuilder? record, IReadOnlyList<ShellValue> words, int start)
    {
        if (record == null)
            return;
        for (var index = start; index < words.Count; index++)
            AppendTraceWord(record, words[index]);
    }

    private void AppendTraceDeclaration(ByteMemoryBuilder record, PreparedDeclarationOperand operand)
    {
        if (operand.Value is not { } value)
        {
            AppendTraceWord(record, operand.Name);
            return;
        }

        var name = operand.Name.Bytes;
        var separator = operand.AssignmentSeparator.Bytes;
        var length = (long)name.Length + separator.Length + value.Bytes.Length;
        if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();
        using var word = new ByteMemoryBuilder(0, Memory.Budget);
        var bytes = word.AppendSpan((int)length, exactCapacity: true);
        name.Span.CopyTo(bytes);
        separator.Span.CopyTo(bytes[name.Length..]);
        value.Bytes.Span.CopyTo(bytes[(name.Length + separator.Length)..]);
        AppendTraceWord(record, ShellValue.FromBytes(word.ToMemory()));
    }

    private async Task TraceAssignmentAsync(AssignmentWord assignment, ShellValue value, ScopedEvaluation scope)
    {
        using var record = new ByteMemoryBuilder(0, Memory.Budget);
        record.Append(assignment.Target.Bytes);
        record.Append(assignment.Operator == AssignmentOperator.Append ? "+="u8 : "="u8);
        if (!ShellArgumentEscaping.TryAppendTraceWord(record, value.Bytes.Span, assignmentValue: true))
            throw new ByteMemoryBuilder.LimitExceededException();
        await WriteTraceAsync(record, scope).ConfigureAwait(false);
    }

    private async Task TraceCompoundAssignmentAsync(AssignmentWord assignment, ScopedEvaluation scope)
    {
        using var record = new ByteMemoryBuilder(0, Memory.Budget);
        if (!FunctionDefinitionFormatter.TryAppendAssignmentSource(assignment, record, Memory.Budget, _cancellationToken))
            throw new ByteMemoryBuilder.LimitExceededException();
        await WriteTraceAsync(record, scope).ConfigureAwait(false);
    }

    private async Task TraceCaseAsync(Word subject, ScopedEvaluation scope)
    {
        using var record = new ByteMemoryBuilder(0, Memory.Budget);
        record.Append("case "u8);
        AppendTraceSourceWord(record, subject);
        record.Append(" in"u8);
        await WriteTraceAsync(record, scope).ConfigureAwait(false);
    }

    private async Task TraceForAsync(ForCommand command, BindingName name, ScopedEvaluation scope)
    {
        using var record = new ByteMemoryBuilder(0, Memory.Budget);
        record.Append("for "u8).Append(name.ToValue().Bytes).Append(" in"u8);
        foreach (var word in command.Items)
        {
            record.Append((byte)' ');
            AppendTraceSourceWord(record, word);
        }
        await WriteTraceAsync(record, scope).ConfigureAwait(false);
    }

    private void AppendTraceSourceWord(ByteMemoryBuilder record, Word word)
    {
        if (!FunctionDefinitionFormatter.TryAppendWordSource(word, record, Memory.Budget, _cancellationToken))
            throw new ByteMemoryBuilder.LimitExceededException();
    }

    private async Task TraceArithmeticAsync(ShellValue expression, ScopedEvaluation scope)
    {
        using var record = new ByteMemoryBuilder(0, Memory.Budget);
        record.Append("(( "u8).Append(expression.Bytes).Append(" ))"u8);
        await WriteTraceAsync(record, scope).ConfigureAwait(false);
    }

    private async Task TraceUnaryConditionAsync(uint operation, ShellValue operand, ScopedEvaluation scope, bool negated)
    {
        using var record = new ByteMemoryBuilder(0, Memory.Budget);
        AppendConditionStart(record, negated);
        AppendConditionOperator(record, operation);
        record.Append((byte)' ');
        AppendConditionValue(record, operand);
        record.Append(" ]]"u8);
        await WriteTraceAsync(record, scope).ConfigureAwait(false);
    }

    private async Task TraceBinaryConditionAsync(ConditionalExpression.Binary binary, ShellValue left,
        IReadOnlyList<ExpandedWord> right, ScopedEvaluation scope, bool negated)
    {
        using var record = new ByteMemoryBuilder(0, Memory.Budget);
        AppendConditionStart(record, negated);
        AppendConditionValue(record, left);
        record.Append((byte)' ');
        AppendConditionOperator(record, binary.TraceOperator);
        record.Append((byte)' ');

        var start = record.Length;
        var quotePattern = binary.Predicate.Operator is ShellPredicates.BinaryPredicateKind.StringEqual
            or ShellPredicates.BinaryPredicateKind.StringNotEqual;
        for (var index = 0; index < right.Count; index++)
        {
            if (index != 0)
                record.Append((byte)' ');
            foreach (var part in right[index].Segments)
                AppendConditionSegment(record, part, quotePattern);
        }
        if (record.Length == start)
            record.Append("''"u8);
        record.Append(" ]]"u8);
        await WriteTraceAsync(record, scope).ConfigureAwait(false);
    }

    internal async Task TraceVariableElementAsync(ShellValue name, ShellValue subscript, ScopedEvaluation scope, bool negated)
    {
        using var record = new ByteMemoryBuilder(0, Memory.Budget);
        AppendConditionStart(record, negated);
        record.Append("-v "u8).Append(name.Bytes).Append((byte)'[').Append(subscript.Bytes).Append("] ]]"u8);
        await WriteTraceAsync(record, scope).ConfigureAwait(false);
    }

    private static void AppendConditionStart(ByteMemoryBuilder record, bool negated) =>
        record.Append(negated ? "[[ ! "u8 : "[[ "u8);

    private static void AppendConditionOperator(ByteMemoryBuilder record, uint operation)
    {
        while (operation != 0)
        {
            record.Append((byte)operation);
            operation >>= 8;
        }
    }

    private static void AppendConditionValue(ByteMemoryBuilder record, ShellValue value) =>
        record.Append(value.IsEmpty ? "''"u8 : value.Bytes.Span);

    private static void AppendConditionSegment(ByteMemoryBuilder record, ExpandedSegment segment, bool quotePattern)
    {
        if (!quotePattern || !segment.IsGlobQuoted)
        {
            record.Append(segment.Content.Bytes);
            return;
        }
        foreach (var value in segment.Content.Bytes.Span)
            record.Append((byte)'\\').Append(value);
    }

    private async Task WriteTraceAsync(ByteMemoryBuilder record, ScopedEvaluation scope)
    {
        var descriptor = _state.TraceDescriptor is { } logical
            ? CaptureDescriptorBindings().Bindings.Resolve(logical) : FileDescriptor.Closed;
        if (descriptor.IsClosed)
            descriptor = GetStdErrDescriptor();
        scope.Variables.TryGetScalar(TracePrefixName, out var prefix);
        var expandVariables = _state.HasOption(ShellOption.PromptVariables);
        var bytes = prefix.Bytes.Span;
        var firstMarker = expandVariables ? bytes.IndexOfAny("$`\\"u8) : bytes.IndexOf((byte)'\\');
        var firstEscape = firstMarker;
        var shouldExpand = expandVariables && firstMarker >= 0 && bytes[firstMarker] != (byte)'\\';
        if (shouldExpand)
        {
            var start = firstMarker + 1;
            var offset = bytes[start..].IndexOf((byte)'\\');
            firstEscape = offset < 0 ? -1 : start + offset;
        }
        // Expansion can borrow a literal slice of decoded input.
        using var decoded = firstEscape >= 0 ? DecodeTracePrefix(bytes, firstEscape, scope, expandVariables) : null;
        if (decoded != null)
        {
            prefix = ShellValue.FromBytes(decoded.ToMemory());
            // Decoding copies the bytes before the first escape unchanged.
            shouldExpand = shouldExpand || expandVariables && prefix.Bytes.Span[firstEscape..].ContainsAny("$`\\"u8);
        }
        if (shouldExpand)
        {
            var lastStatus = _state.LastExitCode;
            var captureStatus = _state.LastCommandSubstitutionExitCode;
            var fatalExpansion = _state.FatalExpansion;
            ExpansionFailure? traceFailure = null;
            var expanded = false;
            _state.SetOption(ShellOption.Xtrace, false);
            try
            {
                var source = ShellSource.FromBytes(prefix.Bytes);
                prefix = await WordExpansion.ExpandTracePrefixAsync(source, scope).ConfigureAwait(false);
                expanded = true;
            }
            finally
            {
                if (_state.TryConsumeExpansionError(out _, out var kind) && expanded)
                    traceFailure = GetTracePrefixFailure(kind);
                _state.FatalExpansion = fatalExpansion;
                _state.LastExitCode = lastStatus;
                _state.LastCommandSubstitutionExitCode = captureStatus;
                if (!traceFailure.HasValue)
                    _state.SetOption(ShellOption.Xtrace, true);
            }
            if (traceFailure is { } failed)
            {
                // EXIT inherits the reached bindings and descriptors with tracing disabled.
                SetFatalExpansionError(failed);
                SuppressPendingTimings(scope.Timing);
                return;
            }
        }

        if (descriptor.IsClosed)
            return;
        record.Append((byte)'\n');
        if (!prefix.IsEmpty)
            PrependPrefix(record, prefix.Bytes.Span, scope.Context.TraceReaderDepth);
        await ExecuteWriteAsync(descriptor, record.ToMemory()).ConfigureAwait(false);

        ExpansionFailure? GetTracePrefixFailure(ExpansionErrorKind kind)
        {
            var failure = _state.FatalExpansion;
            if (failure is { Kind: ExpansionFailureKind.TracePrefix })
                return failure;
            if (failure is { Kind: ExpansionFailureKind.ParameterDefaultAssignment })
                return new ExpansionFailure(ExpansionFailureKind.TracePrefix, _state.ErrexitEnabled ? 1 : 2);
            if (failure is { InTraceOperand: true } operand)
                return new ExpansionFailure(operand.Kind == ExpansionFailureKind.Arithmetic && scope.Context.ErrexitIgnored
                    ? ExpansionFailureKind.TraceOperandArithmetic : ExpansionFailureKind.TracePrefix);
            return _state.ErrexitEnabled
                && (failure is { IsTerminalParameterFailure: true }
                    or { Kind: ExpansionFailureKind.UnboundArrayLength or ExpansionFailureKind.WordSyntax or ExpansionFailureKind.ParameterTarget }
                    || kind is ExpansionErrorKind.HereDocumentWordSyntax or ExpansionErrorKind.HereDocumentMissingBrace)
                ? new ExpansionFailure(ExpansionFailureKind.TracePrefix) : null;
        }

        static void PrependPrefix(ByteMemoryBuilder line, ReadOnlySpan<byte> prefix, int depth)
        {
            var length = (long)prefix.Length + depth;
            if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes || !line.CanAppend((int)length))
                throw new ByteMemoryBuilder.LimitExceededException();
            var leading = line.PrependSpan((int)length);
            leading[..depth].Fill(prefix[0]);
            prefix.CopyTo(leading[depth..]);
        }
    }

    internal async Task<bool> ReportTraceSubstitutionFailureAsync(ParserFailure failure, ShellSource source,
        int payloadStart, ScopedEvaluation scope)
    {
        var errexit = _state.ErrexitEnabled;
        if (failure.UnexpectedToken is { } token)
            await ReportExpandedCaptureTokenAsync(token, source, scope, errexit).ConfigureAwait(false);
        else if (failure.UnclosedDelimiter is { } eof)
        {
            var line = Math.Max(1, HereDocumentExpansionLine(scope)) + 1 + eof.LineAdvance
                + source.AsSpan(payloadStart, eof.ReadPosition - payloadStart).Count((byte)'\n');
            await ReportUnclosedDelimiterAsync(eof, line, scope.Context.DiagnosticName, SyntaxDiagnosticOrigin.CommandSubstitution,
                SyntaxDiagnosticDetail.Complete).ConfigureAwait(false);
        }

        if (!errexit && !failure.IsNestedSubstitution)
            return true;
        SetFatalExpansionError(new ExpansionFailure(ExpansionFailureKind.TracePrefix, 2));
        return false;
    }

    internal async Task ReportRecoveredInputCaptureFailureAsync(ParserFailure failure, ShellSource source, ScopedEvaluation scope)
    {
        if (failure.UnexpectedToken is { } token)
            await ReportExpandedCaptureTokenAsync(token, source, scope, brief: false).ConfigureAwait(false);
        else
            await ReportSyntaxErrorAsync(failure.Error).ConfigureAwait(false);
        SetFatalExpansionError(new ExpansionFailure(ExpansionFailureKind.TracePrefix, 1));
    }

    private async Task ApplyTraceDescriptorAsync(ScopedEvaluation scope)
    {
        if (_state.PendingTraceDescriptor is not { } value)
            return;
        _state.PendingTraceDescriptor = null;
        if (value.IsEmpty)
        {
            if (_state.TraceDescriptor is { } old)
            {
                var handle = CaptureDescriptorBindings().Bindings.Resolve(old);
                BindPersistentDescriptor(old, DescriptorBinding.Closed);
                _state.TraceDescriptor = null;
                if (!handle.IsClosed && OwnsPersistentHandle(handle) && !_state.ReferencesDescriptor(handle)
                    && _state.TryTakeRedirectionDescriptor(handle, Memory))
                    await CloseOwnedDescriptorAsync(handle).ConfigureAwait(false);
            }
            return;
        }

        if (Integers.TryParseBuiltinNumber(value.Bytes.Span, _cancellationToken, out var number) && number is >= 0 and <= int.MaxValue)
        {
            var selected = new LogicalDescriptor((int)number);
            var binding = CaptureDescriptorBindings().Bindings.ResolveBinding(selected);
            if (!binding.Handle.IsClosed)
            {
                if (binding.CannotWrite)
                    await ReportDescriptorAsync(": cannot open as FILE").ConfigureAwait(false);
                else
                    _state.TraceDescriptor = selected;
                return;
            }
        }
        await ReportDescriptorAsync(": invalid value for trace file descriptor").ConfigureAwait(false);

        Task ReportDescriptorAsync(string reason) =>
            ReportCommandDiagnosticAsync([global::Lokad.Bash.Evaluation.Variables.TraceDescriptorName.ToValue()],
                [value, ShellValue.FromText(reason)], scope);
    }

}
