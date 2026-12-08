using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    // Keep small read loops cheap without retaining a large line through later commands.
    private const int ReadScratchRetentionBytes = 64 * 1024;
    private ReadWorkspace? _readWorkspace;

    private readonly record struct CollectedRead(ReadInputCompletion Completion, ReadOnlyMemory<byte> Content,
        ReadBackslashMode FieldBackslashMode)
    {
        public static CollectedRead Rejected => new(ReadInputCompletion.Rejected, default, ReadBackslashMode.Preserve);
        public int ExitCode => Completion == ReadInputCompletion.Complete ? 0 : 1;
    }

    private readonly record struct InputDescriptorSelection(LogicalDescriptor Number, DescriptorBinding Binding);

    private ValueTask<InputDescriptorSelection?> SelectExplicitInputDescriptorAsync(
        ShellValue command, ShellValue operand, EvaluationContext context)
    {
        if (!Integers.TryParseBuiltinNumber(operand.Bytes.Span, out var number) || number is < 0 or > int.MaxValue)
            return RejectInputDescriptorAsync(command, operand, number: null, context);

        var logical = new LogicalDescriptor((int)number);
        var binding = ResolveDescriptorBinding(logical);
        return binding.Handle.IsClosed
            ? RejectInputDescriptorAsync(command, operand, logical, context)
            : ValueTask.FromResult<InputDescriptorSelection?>(new InputDescriptorSelection(logical, binding));
    }

    private async ValueTask<InputDescriptorSelection?> RejectInputDescriptorAsync(ShellValue command, ShellValue operand,
        LogicalDescriptor? number, EvaluationContext context)
    {
        var diagnostic = number is { } logical
            ? ReportBuiltinDiagnosticAsync(command, logical + ": invalid file descriptor: Bad file descriptor", context)
            : ReportBuiltinDiagnosticAsync([command], [operand, ShellValue.FromText(": invalid file descriptor specification")], context);
        await diagnostic.ConfigureAwait(false);
        return null;
    }

    // Each evaluator owns its workspace: pipeline stages and command substitutions may overlap.
    private sealed class ReadWorkspace(IMemoryBudget budget) : IDisposable
    {
        public ByteMemoryBuilder Content { get; } = new(0, budget);
        public ByteMemoryBuilder? PhysicalLine { get; set; }
        public MemoryCapacity ScalarFieldScratch { get; } = new(budget, 0);

        public void Dispose()
        {
            Content.Dispose();
            PhysicalLine?.Dispose();
            ScalarFieldScratch.Dispose();
        }
    }

    private void ReleaseReadWorkspace()
    {
        var memory = _readWorkspace;
        _readWorkspace = null;
        memory?.Dispose();
    }

    /// <summary>Reads one logical record and assigns an array or a list of scalar destinations.</summary>
    private async Task<EvaluationResult> EvaluateBuiltinReadAsync(
        IReadOnlyList<ShellValue> words, ScopedEvaluation scope, Variables.CommandBindings? bindings, bool negated)
    {
        using var diagnostics = BeginBuiltinDiagnostics();
        static string Usage() => "read: usage: " + BuiltinDocumentation.For(BuiltinKind.Read).Synopsis("read");
        var command = words[0];
        var options = new ShortOptionCursor(words);
        var backslashMode = ReadBackslashMode.InterpretEscapes;
        var delimiter = (byte)'\n';
        InputDescriptorSelection? selectedInput = null;
        ShellValue? arrayName = null;
        int? count = null;
        var ignoreDelimiter = false;
        while (options.TryReadFlag(out var option))
        {
            var flag = option.Span[0];
            if (flag == (byte)'r')
            {
                backslashMode = ReadBackslashMode.Preserve;
                continue;
            }
            // The non-interactive stream has no line editing or terminal echo.
            if (flag is (byte)'e' or (byte)'s')
                continue;
            if (flag is not ((byte)'u' or (byte)'d' or (byte)'a' or (byte)'n' or (byte)'N' or (byte)'i' or (byte)'p'))
                return await FailUsageAsync([ShellValue.FromText("-"), ShellValue.FromBytes(option),
                    ShellValue.FromText(": invalid option\n" + Usage())]).ConfigureAwait(false);
            if (!options.TryReadOperand(out var operand))
                return await FailUsageAsync([ShellValue.FromText($"-{(char)flag}: option requires an argument\n" + Usage())])
                    .ConfigureAwait(false);

            // Consume the editor text or prompt without changing the input stream.
            if (flag is (byte)'i' or (byte)'p')
                continue;
            if (flag is (byte)'n' or (byte)'N')
            {
                if (!Integers.TryParseBuiltinNumber(operand.Bytes.Span, out var length) || length is < 0 or > int.MaxValue)
                    return await FinishFailureAsync(WriteDiagnosticUnlessStderrClosedAsync([command],
                        [operand, ShellValue.FromText(InvalidDecimalOperandSuffix(operand))], diagnostics,
                        GetBuiltinDiagnosticPrefix(scope.Context)), 1)
                        .ConfigureAwait(false);
                count = (int)length;
                ignoreDelimiter |= flag == (byte)'N';
                continue;
            }
            if (flag == (byte)'d')
            {
                delimiter = operand.Bytes.IsEmpty ? (byte)0 : operand.Bytes.Span[0];
                continue;
            }
            if (flag == (byte)'a')
            {
                arrayName = operand;
                continue;
            }

            selectedInput = await SelectExplicitInputDescriptorAsync(command, operand, scope.Context).ConfigureAwait(false);
            if (selectedInput == null)
                return Finish(1);
        }
        if (options.RequestedHelp)
            return await WriteBuiltinHelpUnlessStdoutClosedAsync(command, BuiltinKind.Read, "read", negated)
                .ConfigureAwait(false);

        var argumentIndex = options.ArgumentIndex;
        var hasPositionals = argumentIndex < words.Count;
        var implicitReply = arrayName == null && !hasPositionals;
        var fieldCount = arrayName.HasValue ? 0 : words.Count - argumentIndex;
        var firstReference = implicitReply ? VariableReference.ForName("REPLY") : default;
        // A first positional operand is validated even when -a selects the only assignment destination.
        if (hasPositionals && !TryParseTarget(words[argumentIndex], out firstReference))
            return await InvalidTargetAsync(words[argumentIndex]).ConfigureAwait(false);

        var inputSelection = selectedInput ?? new InputDescriptorSelection(LogicalDescriptor.StdIn,
            ResolveDescriptorBinding(LogicalDescriptor.StdIn));
        var inputBinding = inputSelection.Binding;
        var memory = count == 0 ? null : _readWorkspace ??= new ReadWorkspace(Memory.Budget);
        var exitCode = 0;
        try
        {
            // Zero count uses the selected binding's access mode without a record buffer or borrow.
            var input = memory != null ? await CollectInputAsync(memory).ConfigureAwait(false)
                : new CollectedRead(inputBinding.CannotRead ? ReadInputCompletion.Incomplete : ReadInputCompletion.Complete,
                    ReadOnlyMemory<byte>.Empty, ReadBackslashMode.Preserve);
            if (input.Completion == ReadInputCompletion.Rejected)
                return Finish(input.ExitCode);
            exitCode = input.ExitCode;
            if (implicitReply)
            {
                using var scratch = new MemoryCapacity(Memory.Budget, 0);
                var reply = ReadFieldSplitter.DecodeField(input.Content, input.FieldBackslashMode, scratch, _cancellationToken);
                var assignment = await AssignReadFieldAsync(firstReference, reply, input.Content, default).ConfigureAwait(false);
                return Finish(assignment == BuiltinAssignmentResult.Failed ? 1 : exitCode);
            }

            IndexedInputTarget? arrayTarget = null;
            if (arrayName is { } destination)
            {
                // Bash consumes the record before checking an array destination.
                var selection = await SelectIndexedInputTargetAsync(
                    command, destination, scope, warnOnUnresolvedNameref: !GetStdErrDescriptor().IsClosed).ConfigureAwait(false);
                if (selection.Target is not { } target)
                    return Finish(selection.Outcome == IndexedInputSelectionOutcome.Rejected ? 1 : exitCode);
                arrayTarget = target;
            }

            using var fieldMemory = new MemoryCapacity(Memory.Budget, 0);
            // A short scalar read publishes its only field before this command settles.
            // Large records keep their per-command scratch so later commands do not retain it.
            var fieldScratch = arrayTarget == null && fieldCount == 1 && memory != null
                && input.Content.Length <= 256
                ? memory.ScalarFieldScratch : fieldMemory;
            var separators = ignoreDelimiter ? FieldSeparators.Empty : FieldSeparators.FromVariables(scope.Variables);
            var fields = arrayTarget == null && separators.IsEmpty ? null : ReadFieldSplitter.Split(
                input.Content, fieldCount, new ReadBuiltinOptions(separators, input.FieldBackslashMode,
                    arrayTarget.HasValue ? ReadFieldMode.SplitEveryField : ReadFieldMode.SplitWithRemainder),
                fieldScratch, scope.Variables, Memory, _cancellationToken);
            if (fields != null && arrayTarget is { } array)
            {
                var attributes = array.AssignmentAttributes;
                if ((attributes & global::Lokad.Bash.Evaluation.Variables.BindingAttributes.Integer) != 0)
                {
                    var assigned = await AssignIntegerIndexedInputAsync(array, fields, null, null, scope, command)
                        .ConfigureAwait(false);
                    return Finish(assigned ? exitCode : 1);
                }
                var beforePublication = Memory.Workspace.Bytes;
                var published = false;
                try
                {
                    Memory.Charge((long)fields.Count * IndexedArray.ElementMemoryBytes);
                    for (var index = 0; index < fields.Count; index++)
                    {
                        _cancellationToken.ThrowIfCancellationRequested();
                        var field = fields[index];
                        var converted = global::Lokad.Bash.Evaluation.Variables.ConvertAssignmentCase(attributes, field, Memory);
                        fields[index] = converted.Bytes.Equals(field.Bytes) ? RetainField(field, input.Content.Span) : converted;
                    }
                    var replacement = IndexedArray.FromSequential(fields);
                    _cancellationToken.ThrowIfCancellationRequested();
                    published = array.TryPublish(replacement);
                }
                finally
                {
                    if (!published)
                    {
                        fields.Clear();
                        Memory.Workspace.Resize(beforePublication);
                        Memory.ReleaseUnusedCapacity();
                    }
                }
                return Finish(published ? exitCode : 1);
            }

            for (var index = 0; index < fieldCount; index++)
            {
                CheckCancellation();
                var reference = firstReference;
                if (index != 0 && !TryParseTarget(words[argumentIndex + index], out reference))
                {
                    // The diagnostic uses the target operand. No further input fields can be assigned.
                    fields = null;
                    fieldMemory.Dispose();
                    return await InvalidTargetAsync(words[argumentIndex + index]).ConfigureAwait(false);
                }
                var field = fields != null && index < fields.Count ? fields[index] : ShellValue.Empty;
                if (fields == null && index == 0)
                    field = ReadFieldSplitter.DecodeField(input.Content, input.FieldBackslashMode, fieldScratch, _cancellationToken);
                (List<ShellValue> Fields, MemoryCapacity Allowance)? pendingFields =
                    fields != null && index + 1 < fields.Count ? (fields, fieldMemory) : null;
                var assignment = await AssignReadFieldAsync(reference, field, input.Content, pendingFields)
                    .ConfigureAwait(false);
                if (assignment == BuiltinAssignmentResult.Failed)
                {
                    exitCode = 1;
                    break;
                }
            }
        }
        catch (MemoryBudgetExceededException)
        {
            ReleaseReadWorkspace();
            await ReportInputRefusalAsync().ConfigureAwait(false);
            exitCode = 1;
        }
        finally
        {
            if (memory != null && ReferenceEquals(_readWorkspace, memory))
            {
                var scratch = memory.ScalarFieldScratch;
                scratch.Resize(0);
            }
            if (memory != null && (memory.Content.Capacity > ReadScratchRetentionBytes
                || memory.PhysicalLine?.Capacity > ReadScratchRetentionBytes))
                ReleaseReadWorkspace();
        }
        return Finish(exitCode);

        Task<BuiltinAssignmentResult> AssignReadFieldAsync(VariableReference reference, ShellValue value,
            ReadOnlyMemory<byte> record, (List<ShellValue> Fields, MemoryCapacity Allowance)? pendingFields) =>
            AssignBuiltinAsync(reference, RetainField(value, record.Span), scope,
                bindings, BuiltinAssignmentKind.Read, command, expansionWriteTarget: null, pendingFields, pendingValueOwner: null);

        ShellValue RetainField(ShellValue value, ReadOnlySpan<byte> record)
        {
            if (value.IsEmpty)
                return ShellValue.Empty;
            // Command scratch covers publication; the variable estimate keeps accepted values charged.
            Memory.Charge(global::Lokad.Bash.Evaluation.Variables.EstimateValueBytes(value));
            // Reuse compact decoded backing and detach slices of the reusable record.
            if (!value.Bytes.Span.Overlaps(record) && value.TryGetCompactArrayCapacity(out _))
                return value;
            return ShellValue.FromBytes(value.Bytes.ToArray());
        }

        Task ReportInputRefusalAsync() => ReportExpansionDiagnosticAsync(command,
            ShellValue.FromText("shared memory budget exhausted"));

        EvaluationResult Finish(int status) => FinalizeResult(
            EvaluationResult.FromExitCode(diagnostics.Result.IsError ? 1 : status), negated);

        Task<EvaluationResult> FailUsageAsync(ReadOnlySpan<ShellValue> message) =>
            FinishFailureAsync(WriteDiagnosticUnlessStderrClosedAsync([command], message, diagnostics,
                GetBuiltinDiagnosticPrefix(scope.Context)), 2);

        async Task<EvaluationResult> FinishFailureAsync(Task diagnostic, int status)
        {
            await diagnostic.ConfigureAwait(false);
            return Finish(status);
        }

        bool TryParseTarget(ShellValue name, out VariableReference reference) =>
            VariableReference.TryParseBuiltinOperand(ShellSource.FromBytes(name.Bytes), Memory.Workspace,
                AssocExpandOnceEnabled ? scope.Variables : null, out reference);

        Task<EvaluationResult> InvalidTargetAsync(ShellValue name) =>
            FinishFailureAsync(WriteInvalidIdentifierDiagnosticAsync(command, name,
                diagnostics, ClosedStderrHandling.AttemptWrite, GetBuiltinDiagnosticPrefix(scope.Context)), 1);

        async Task<CollectedRead> CollectInputAsync(ReadWorkspace memory)
        {
            var content = memory.Content;
            content.Truncate(0);
            if (count.HasValue || delimiter != (byte)'\n')
            {
                var completion = new TaskCompletionSource<ReadInputResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                PublishOperation(count is { } limit
                    ? ReadInputOperation.Counted(completion, inputBinding.Handle, limit,
                        ignoreDelimiter ? null : delimiter, backslashMode, content)
                    : ReadInputOperation.Delimited(completion, inputBinding.Handle, delimiter, backslashMode, content));
                try
                {
                    var result = await completion.Task.ConfigureAwait(false);
                    CheckCancellation();
                    return result.Error is { } error ? await ReadFailureAsync(error).ConfigureAwait(false)
                        : new CollectedRead(result.Completion, content.ToMemory(), result.FieldBackslashMode);
                }
                catch (ByteMemoryBuilder.LimitExceededException)
                {
                    return await RejectInputAsync().ConfigureAwait(false);
                }
            }

            var normalization = new ReadInputBuffer(content, backslashMode);
            var physicalLine = memory.PhysicalLine ??= new ByteMemoryBuilder(0, Memory.Budget);
            var borrowsPhysicalLine = false;
            try
            {
                var completion = ReadInputCompletion.Complete;
                while (true)
                {
                    ReadResult result;
                    try
                    {
                        result = await ExecuteReusableLineReadAsync(inputBinding.Handle, physicalLine)
                            .ConfigureAwait(false);
                    }
                    catch (ByteMemoryBuilder.LimitExceededException)
                    {
                        // A single physical line can exhaust the descriptor's buffer before it returns.
                        return await RejectInputAsync().ConfigureAwait(false);
                    }
                    if (result.IsError)
                        return result.Error is { } error
                            ? await ReadFailureAsync(error).ConfigureAwait(false)
                            : CollectedRead.Rejected;

                    if (result.Content.IsEmpty)
                    {
                        completion = ReadInputCompletion.Incomplete;
                        break;
                    }

                    var line = result.Content;
                    var hasTerminator = line.Span[^1] == (byte)'\n';
                    if (normalization.AppendLine(hasTerminator ? line[..^1] : line,
                            hasTerminator, out var borrowed, _cancellationToken))
                    {
                        if (result.ReachedEoF)
                        {
                            completion = ReadInputCompletion.Incomplete;
                            break;
                        }
                        continue;
                    }

                    if (result.ReachedEoF && !hasTerminator)
                        completion = ReadInputCompletion.Incomplete;

                    if (borrowed is { } record)
                    {
                        // Holding the line through assignment must fit the allowance the
                        // normalized record would have needed after retiring a large line.
                        if (physicalLine.Capacity <= ReadScratchRetentionBytes
                            || physicalLine.Capacity <= content.CapacityForLength(record.Length) - content.Capacity)
                        {
                            borrowsPhysicalLine = true;
                            return new CollectedRead(completion, record, normalization.FieldBackslashMode);
                        }
                        content.Append(record);
                    }
                    break;
                }

                return new CollectedRead(completion, content.ToMemory(), normalization.FieldBackslashMode);
            }
            catch (MemoryBudgetExceededException)
            {
                return await RejectInputAsync().ConfigureAwait(false);
            }
            finally
            {
                // Large physical lines need not overlap field decoding and publication.
                if (!borrowsPhysicalLine && physicalLine.Capacity > ReadScratchRetentionBytes)
                {
                    physicalLine.Dispose();
                    memory.PhysicalLine = null;
                }
            }

            async Task<CollectedRead> ReadFailureAsync(OperationError error)
            {
                await ReportBuiltinOperationErrorAsync(command, $"read error: {inputSelection.Number}: ", path: null, error,
                        GetBuiltinDiagnosticPrefix(scope.Context))
                    .ConfigureAwait(false);
                return CollectedRead.Rejected;
            }

            async Task<CollectedRead> RejectInputAsync()
            {
                ReleaseReadWorkspace();
                await ReportInputRefusalAsync().ConfigureAwait(false);
                return CollectedRead.Rejected;
            }
        }
    }
}
