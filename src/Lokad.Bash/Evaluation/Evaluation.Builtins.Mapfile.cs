using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Threading.Tasks;
using Lokad.Bash.Commands;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using BindingAttributes = Lokad.Bash.Evaluation.Variables.BindingAttributes;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    /// <summary>Collects bounded byte records and evaluates reached mapfile/readarray callbacks.</summary>
    private async Task<EvaluationResult> EvaluateBuiltinMapfileAsync(
        IReadOnlyList<ShellValue> arguments, ScopedEvaluation scope, Variables.CommandBindings? callbackPrefixes, bool negated)
    {
        const int ReadBatchRecords = 128;
        using var diagnostics = BeginBuiltinDiagnostics();
        InputDescriptorSelection? selectedInput = null;
        var delimiter = (byte)'\n';
        var trimDelimiter = false;
        uint count = 0;
        uint skip = 0;
        uint? origin = null;
        ShellValue? callback = null;
        uint quantum = 5000;
        EvaluationResult? pendingLoopControl = null;
        var options = new ShortOptionCursor(arguments);
        while (options.TryReadFlag(out var flag))
        {
            var option = flag.Span[0];
            if (option == (byte)'t')
            {
                trimDelimiter = true;
                continue;
            }
            if (option is not ((byte)'C' or (byte)'c' or (byte)'d' or (byte)'n' or (byte)'O' or (byte)'s' or (byte)'u'))
                return await InvalidArgumentsAsync(flag, ": invalid option").ConfigureAwait(false);
            if (!options.TryReadOperand(out var operand))
                return await InvalidArgumentsAsync(flag, ": option requires an argument").ConfigureAwait(false);

            if (option == (byte)'C')
                callback = operand;
            else if (option == (byte)'d')
                delimiter = operand.Bytes.IsEmpty ? (byte)0 : operand.Bytes.Span[0];
            else if (option == (byte)'u')
            {
                selectedInput = await SelectExplicitInputDescriptorAsync(arguments[0], operand, scope.Context).ConfigureAwait(false);
                if (selectedInput == null)
                    return Finish(1);
            }
            else
            {
                if (!Integers.TryParseBuiltinNumber(operand.Bytes.Span, out var number)
                    || number < (option == (byte)'c' ? 1 : 0) || number > uint.MaxValue)
                    return await InvalidNumberAsync(operand.Bytes, option).ConfigureAwait(false);
                if (option == (byte)'n')
                    count = (uint)number;
                else if (option == (byte)'s')
                    skip = (uint)number;
                else if (option == (byte)'O')
                    origin = (uint)number;
                else
                    quantum = (uint)number;
            }
        }
        if (options.RequestedHelp)
        {
            var name = arguments[0].Bytes.Span.SequenceEqual("readarray"u8) ? "readarray" : "mapfile";
            return await WriteBuiltinHelpUnlessStdoutClosedAsync(arguments[0], BuiltinKind.Mapfile, name, negated)
                .ConfigureAwait(false);
        }

        var targetValue = options.ArgumentIndex < arguments.Count ? arguments[options.ArgumentIndex] : ShellValue.FromText("MAPFILE");
        if (targetValue.IsEmpty)
        {
            await WriteDiagnosticUnlessStderrClosedAsync([arguments[0]], [ShellValue.FromText("empty array variable name")],
                diagnostics, GetBuiltinDiagnosticPrefix(scope.Context)).ConfigureAwait(false);
            return Finish(2);
        }
        var input = selectedInput?.Binding ?? ResolveDescriptorBinding(LogicalDescriptor.StdIn);
        var selection = await SelectIndexedInputTargetAsync(arguments[0], targetValue, scope, warnOnUnresolvedNameref: true)
            .ConfigureAwait(false);
        if (selection.Target is not { } target)
            return Finish(selection.Outcome == IndexedInputSelectionOutcome.Rejected ? 1 : 0);
        var resolved = target.Name;
        var variables = target.Owner;

        var attributes = target.AssignmentAttributes;
        var integer = (attributes & BindingAttributes.Integer) != 0;
        var convertCase = (attributes & BindingAttributes.Case) != 0;
        var callbackScratch = callback.HasValue ? Memory.CaptureScratchBytes(scope) : (long?)null;
        // Arithmetic consumes borrowed records after input settles. Ordinary records can
        // outlive their batch independently after publication.
        using var integerInputMemory = integer && callback == null ? Memory.Budget.CreateScope() : null;
        var values = callback.HasValue ? null : new List<ShellValue>();
        using var inputMemory = values != null ? new MemoryCapacity(Memory.Budget, 0) : null;
        List<(int LastOffset, IMemoryScope Owner)>? borrowedBatches = null;
        long stagedBytes = 0;
        var lastBorrowedOffset = -1;
        Variables.IndexedInputAssignment? callbackAssignment = null;
        var toCallback = quantum;
        uint written = 0;
        bool assigned;
        try
        {
            // A closed default input or a known write-only binding supplies an empty record sequence.
            var reachedEof = input.CannotRead;
            while (!reachedEof && (count == 0 || CollectedCount() < count))
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var skipping = skip != 0;
                var remaining = count == 0 ? ReadBatchRecords : count - CollectedCount();
                // A callback may read the next record from the same descriptor.
                if (callback.HasValue && pendingLoopControl == null)
                    remaining = Math.Min(remaining, toCallback);
                var limit = (int)Math.Min(ReadBatchRecords, skipping ? skip : remaining);
                // A skipped batch never reaches arithmetic or array publication.
                var retainedInput = skipping ? null : integerInputMemory;
                var retainImmutable = skipping || (!integer && !callback.HasValue);
                var readMemory = (retainedInput ?? Memory.Budget).CreateScope();
                lastBorrowedOffset = -1;
                try
                {
                    ReadOnlyMemory<byte> content;
                    IReadOnlyList<int> recordStarts;
                    if (delimiter == (byte)'\n')
                    {
                        var batch = await ExecuteReadBatchAsync(input.Handle, limit, readMemory, retainImmutable).ConfigureAwait(false);
                        batch.ThrowIfError();
                        content = batch.Content;
                        recordStarts = batch.LineStartOffsets;
                        reachedEof = batch.ReachedEoF;
                    }
                    else
                    {
                        var completion = new TaskCompletionSource<DescriptorRecordBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
                        PublishOperation(new ReadRecordBatchOperation(completion, input.Handle, delimiter, limit, readMemory, retainImmutable));
                        var batch = await completion.Task.ConfigureAwait(false);
                        CheckCancellation();
                        batch.Result.ThrowIfError();
                        content = batch.Content;
                        recordStarts = batch.RecordStartOffsets;
                        reachedEof = batch.Result.ReachedEoF;
                    }
                    if (await AcceptBatchAsync(content, recordStarts).ConfigureAwait(false) is { } stop)
                        return stop;
                    if (lastBorrowedOffset >= 0)
                    {
                        borrowedBatches ??= [];
                        if (borrowedBatches.Count == borrowedBatches.Capacity)
                        {
                            var storage = inputMemory ?? throw new InvalidOperationException("Bulk records require a reservation.");
                            storage.PrepareListCapacity(borrowedBatches, 1);
                            storage.ReleaseUnusedCapacity();
                        }
                        borrowedBatches.Add((lastBorrowedOffset, readMemory));
                    }
                }
                finally
                {
                    // The integer input owner retains borrowed batches until conversion or unwind.
                    if (lastBorrowedOffset < 0)
                        readMemory.Dispose();
                }
            }
            if (values == null)
            {
                StartCallbackAssignment().Commit();
                return Finish(0);
            }
            if (integer)
            {
                var converted = await AssignIntegerIndexedInputAsync(target, values, borrowedBatches, origin, scope, arguments[0])
                    .ConfigureAwait(false);
                values = null;
                borrowedBatches = null;
                integerInputMemory?.Dispose();
                inputMemory?.Dispose();
                return Finish(converted ? 0 : 1);
            }

            // Admit fresh storage before preparing a replacement binding. An ordinary origin
            // update admits its entries at the destination, where occupied positions are known.
            long prepaidEntryBytes = 0;
            var usesDirectoryStack = !target.ReplacesArrayNameref && variables.IsDirectoryStackBinding(resolved);
            if (!usesDirectoryStack && (origin == null || target.Kind != IndexedInputTargetKind.ExistingOrNew))
            {
                prepaidEntryBytes = (long)values.Count * IndexedArray.ElementMemoryBytes;
                if (!target.ReplacesArrayNameref && origin.HasValue && (target.NamerefValue.HasValue || variables.Scalars.ContainsKey(resolved)))
                    prepaidEntryBytes += IndexedArray.ElementMemoryBytes;
                Memory.Charge(prepaidEntryBytes);
                stagedBytes += prepaidEntryBytes;
            }

            _cancellationToken.ThrowIfCancellationRequested();
            // Publish only after the requested records have been read and admitted.
            if ((usesDirectoryStack || origin.HasValue) && !target.ReplacesArrayNameref)
            {
                using var suppressGlobIgnore = variables.SuppressGlobIgnoreRefresh(resolved);
                target.PrepareForPublication();
                assigned = variables.TryUpdateResolvedIndexedArray(resolved, origin.GetValueOrDefault(), values, target.NamerefValue,
                    Memory, _cancellationToken, prepaidEntryBytes);
            }
            else if (origin is { } recreatedOrigin)
            {
                var array = new IndexedArray(isInitialized: true, capacity: values.Count);
                array.SetSequential(recreatedOrigin, values, memory: null, _cancellationToken);
                assigned = target.TryPublish(array);
            }
            else
                assigned = target.TryPublish(IndexedArray.FromSequential(values));
        }
        catch (ShellDescriptorReadException)
        {
            return Finish(1);
        }
        catch (Exception error) when (error is ByteMemoryBuilder.LimitExceededException or MemoryBudgetExceededException)
        {
            callbackAssignment?.Dispose();
            callbackAssignment = null;
            if (values != null)
            {
                values.Clear();
                values.Capacity = 0;
            }
            borrowedBatches = null;
            inputMemory?.Dispose();
            integerInputMemory?.Dispose();
            if (callbackScratch is { } scratch)
                Memory.ReleaseAbandonedWorkspace(scope, scratch);
            else
            {
                Memory.Workspace.Resize(Memory.Workspace.Bytes - stagedBytes);
                Memory.ReleaseUnusedCapacity();
            }
            return await RejectInputAsync().ConfigureAwait(false);
        }
        finally { callbackAssignment?.Dispose(); }
        return Finish(assigned ? 0 : 1);

        uint CollectedCount() => values != null ? (uint)values.Count : written;

        Variables.IndexedInputAssignment StartCallbackAssignment() =>
            callbackAssignment ??= new Variables.IndexedInputAssignment(variables, resolved, origin.HasValue && !target.ReplacesArrayNameref,
                resetAttributes: target.ReplacesArrayNameref || target.Kind == IndexedInputTargetKind.CircularNameref, target.NamerefValue, Memory);

        async ValueTask<EvaluationResult?> AcceptBatchAsync(ReadOnlyMemory<byte> content, IReadOnlyList<int> recordStarts)
        {
            if (skip != 0)
            {
                if (!content.IsEmpty)
                    skip = checked(skip - (uint)recordStarts.Count - 1);
                return null;
            }

            var start = 0;
            for (var index = 0; start < content.Length; index++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var end = index < recordStarts.Count ? recordStarts[index] : content.Length;
                var record = content[start..end];
                start = end;
                if (trimDelimiter && record.Span[^1] == delimiter)
                    record = record[..^1];
                var value = ShellValue.FromBytes(record).BeforeFirstNul();
                if (values == null)
                {
                    if (await AssignCallbackRecordAsync(callback.GetValueOrDefault(), value).ConfigureAwait(false) is { } stop)
                        return stop;
                    continue;
                }

                // Admit geometric list growth, including replacement overlap, before allocation.
                if (values.Count == values.Capacity)
                {
                    var storage = inputMemory ?? throw new InvalidOperationException("Bulk records require a reservation.");
                    storage.PrepareListCapacity(values, 1);
                    storage.ReleaseUnusedCapacity();
                }
                if (value.IsEmpty)
                    value = ShellValue.Empty;
                else if (integer)
                    lastBorrowedOffset = values.Count;
                else
                {
                    if (convertCase)
                    {
                        var beforeConversion = Memory.Workspace.Bytes;
                        try
                        {
                            var converted = global::Lokad.Bash.Evaluation.Variables.ConvertAssignmentCase(attributes, value, Memory);
                            if (!converted.Bytes.Equals(value.Bytes))
                            {
                                values.Add(converted);
                                continue;
                            }
                        }
                        finally
                        {
                            stagedBytes += Memory.Workspace.Bytes - beforeConversion;
                        }
                    }
                    var bytes = global::Lokad.Bash.Evaluation.Variables.EstimateValueBytes(value);
                    Memory.Charge(bytes);
                    stagedBytes += bytes;
                    value = ShellValue.FromBytes(value.Bytes.ToArray());
                }
                values.Add(value);
            }
            return null;
        }

        async ValueTask<EvaluationResult?> AssignCallbackRecordAsync(ShellValue action, ShellValue value)
        {
            var assignment = StartCallbackAssignment();
            var position = unchecked(origin.GetValueOrDefault() + written);
            if (pendingLoopControl == null && --toCallback == 0)
            {
                toCallback = quantum;
                var result = await RunMapfileCallbackAsync(action, unchecked((int)position), value, scope, callbackPrefixes)
                    .ConfigureAwait(false);
                // The reader completes the requested input before applying loop control.
                if (result.Flow is FlowControlKind.Break or FlowControlKind.Continue)
                    pendingLoopControl = result;
                else if (result.Flow != FlowControlKind.None)
                {
                    assignment.Commit();
                    return result;
                }
                CheckCancellation();
            }

            var index = IndexedArrayIndex.FromUnsigned(position);
            bool stored;
            var writesInteger = (variables.GetAssignmentAttributes(resolved)
                & global::Lokad.Bash.Evaluation.Variables.BindingAttributes.Integer) != 0;
            if (writesInteger)
            {
                // A signed decimal result uses at most 20 bytes.
                Memory.PrepareRetainedStorage(assignment.SavedBytes
                    + global::Lokad.Bash.Evaluation.Variables.EstimateValueBytes(20));
                var coerced = await WordExpansion.EvaluateIntegerAssignmentAsync(value, null, scope, arguments[0])
                    .ConfigureAwait(false);
                if (!coerced.HasValue)
                {
                    assignment.Commit();
                    return Finish(1);
                }
                CheckCancellation();
                var prepaidBytes = global::Lokad.Bash.Evaluation.Variables.EstimateValueBytes(coerced.Value);
                stored = assignment.TryStoreConvertedRecord(index, coerced.Value, Memory, prepaidBytes);
            }
            else
                stored = assignment.TryStoreBorrowedRecord(index, value, Memory);
            if (!stored)
                return Finish(1);
            written++;
            return null;
        }

        EvaluationResult Finish(int status)
        {
            var exitCode = diagnostics.Result.IsError ? 1 : status;
            return FinalizeResult(pendingLoopControl?.WithExitCode(exitCode)
                ?? EvaluationResult.FromExitCode(exitCode), negated);
        }

        async Task<EvaluationResult> RejectInputAsync()
        {
            await ReportExpansionDiagnosticAsync(arguments[0], ShellValue.FromText("shared memory budget exhausted"))
                .ConfigureAwait(false);
            return Finish(2);
        }

        async Task<EvaluationResult> InvalidArgumentsAsync(ReadOnlyMemory<byte> option, string detail)
        {
            var commandName = arguments[0];
            var result = await WriteDiagnosticUnlessStderrClosedAsync([commandName],
                [ShellValue.FromText("-"), ShellValue.FromBytes(option), ShellValue.FromText(detail + "\n"),
                    commandName, ShellValue.FromText(": usage: "), commandName,
                    ShellValue.FromText(" " + BuiltinDocumentation.For(BuiltinKind.Mapfile).Arguments)], scope: null,
                GetBuiltinDiagnosticPrefix(scope.Context)).ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(result.IsError ? 1 : 2), negated);
        }

        async Task<EvaluationResult> InvalidNumberAsync(ReadOnlyMemory<byte> operand, byte option)
        {
            var detail = option switch
            {
                (byte)'c' => ": invalid callback quantum",
                (byte)'O' => ": invalid array origin",
                _ => ": invalid line count"
            };
            await ReportBuiltinDiagnosticAsync([arguments[0]], [ShellValue.FromBytes(operand),
                ShellValue.FromText(detail)], scope.Context).ConfigureAwait(false);
            return Finish(1);
        }
    }

    private async Task<EvaluationResult> RunMapfileCallbackAsync(
        ShellValue action, int index, ShellValue record, ScopedEvaluation scope, Variables.CommandBindings? callbackPrefixes)
    {
        Span<byte> indexText = stackalloc byte[11];
        if (!Utf8Formatter.TryFormat(index, indexText, out var digits))
            throw new InvalidOperationException("The callback index did not fit.");
        var quotedLength = ShellArgumentEscaping.GetLiteralSingleQuotedLength(record.Bytes.Span);
        var length = action.Bytes.Length + 2L + digits + quotedLength;
        if (length > ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();

        var sourceMemory = SourceMemory.CreateIndependentReader(Memory.Budget, scope.Context.SourceMemory);
        try
        {
            using var invokingCommand = _state.SaveBashCommand();
            using var builder = new ByteMemoryBuilder((int)length, sourceMemory.Budget);
            builder.Append(action.Bytes).Append((byte)' ').Append(indexText[..digits]).Append((byte)' ');
            if (!ShellArgumentEscaping.TryAppendLiteralSingleQuoted(builder, record.Bytes.Span, quotedLength))
                throw new ByteMemoryBuilder.LimitExceededException();
            // A tested array reader leaves callback errexit active. A tested eval or source
            // suppresses it through the reader's nested commands.
            var context = scope.Context with
            {
                SourceMemory = sourceMemory,
                ErrexitIgnored = scope.Context.ErrexitIgnored && scope.LoadedReaderIgnoresErrexit
            };
            // The builtin wrapper leaves its environment for the first reached callback command.
            if (callbackPrefixes is { PrefixNames.Count: > 0 })
                context = context with
                {
                    GlobalPrefixes = new GlobalPrefixBindings(callbackPrefixes, context.FunctionContext?.Depth ?? 0,
                        context.GlobalPrefixes, RetiresAfterCommand: true) { RetiresAfterInvocation = true }
                };
            return await EvaluateCommandUnitsAsync(ShellSource.FromBytes(builder.DetachSnapshot()),
                scope with { Context = context, InArrayReaderCallback = true }, ScriptExecutionKind.ArrayReaderCallback)
                .ConfigureAwait(false);
        }
        finally { sourceMemory.Release(); }
    }

    private async Task<bool> AssignIntegerIndexedInputAsync(
        IndexedInputTarget target, List<ShellValue> values, IReadOnlyList<(int LastOffset, IMemoryScope Owner)>? borrowedBatches,
        uint? origin, ScopedEvaluation scope, ShellValue command)
    {
        // The longest rendered signed decimal uses 20 bytes. Include each value's backing
        // along with sparse storage while the input records and saved binding remain live.
        const int RecordMemoryBytes = IndexedArray.ElementMemoryBytes + 96;
        var prepaidBytes = checked((long)values.Count * RecordMemoryBytes);
        long stagedBytes = 0;
        var committed = false;
        try
        {
            Memory.Charge(prepaidBytes);
            stagedBytes = prepaidBytes;
            CheckCancellation();
            using var assignment = new Variables.IndexedInputAssignment(target.Owner, target.Name, origin.HasValue,
                resetAttributes: false, target.NamerefValue, Memory);
            stagedBytes += assignment.SetupBytes;
            var first = origin.GetValueOrDefault();
            var batchIndex = 0;
            for (var offset = 0; offset < values.Count; offset++)
            {
                CheckCancellation();
                var integer = await WordExpansion.EvaluateIntegerAssignmentAsync(values[offset], null, scope, command)
                    .ConfigureAwait(false);
                if (borrowedBatches != null && batchIndex < borrowedBatches.Count)
                {
                    values[offset] = ShellValue.Empty;
                    var batch = borrowedBatches[batchIndex];
                    if (offset == batch.LastOffset)
                    {
                        batch.Owner.Dispose();
                        batchIndex++;
                    }
                }
                if (!integer.HasValue)
                {
                    // A shell arithmetic error leaves preceding writes visible to EXIT.
                    assignment.Commit();
                    committed = true;
                    return false;
                }
                // Like ordinary mapfile input, the destination wraps at the unsigned 32-bit boundary.
                var position = IndexedArrayIndex.FromUnsigned(unchecked(first + (uint)offset));
                var beforeWrite = Memory.Workspace.Bytes;
                try
                {
                    if (!assignment.TryStoreConvertedRecord(position, integer.Value, Memory, prepaidBytes))
                        return false;
                }
                finally { stagedBytes += Memory.Workspace.Bytes - beforeWrite; }
                // Keep consumed credit with the written positions and decimal values.
                prepaidBytes -= RecordMemoryBytes;
            }
            CheckCancellation();
            assignment.Commit();
            committed = true;
            return true;
        }
        finally
        {
            // The assignment restores its previous binding before releasing its unpublished
            // credit. Arithmetic evaluation can leave independent writes in other bindings.
            if (!committed)
            {
                if (stagedBytes != 0)
                    Memory.Workspace.Resize(Memory.Workspace.Bytes - stagedBytes);
                Memory.ReleaseUnusedCapacity();
            }
        }
    }

    private enum IndexedInputTargetKind { ExistingOrNew, CircularNameref, UnassignedNameref, ReplaceArrayNameref }

    private readonly record struct IndexedInputTarget(
        BindingName Name, Variables Owner, IndexedInputTargetKind Kind, ShellValue? NamerefValue)
    {
        public bool ReplacesArrayNameref => Kind == IndexedInputTargetKind.ReplaceArrayNameref;

        public BindingAttributes AssignmentAttributes => ReplacesArrayNameref ? BindingAttributes.None : Owner.GetAssignmentAttributes(Name);

        public bool TryPublish(IndexedArray array)
        {
            using var suppressGlobIgnore = Owner.SuppressGlobIgnoreRefresh(Name);
            PrepareForPublication();
            return Owner.TryAssignResolvedIndexedArray(Name, array, ReplacesArrayNameref);
        }

        public void PrepareForPublication()
        {
            if (Kind == IndexedInputTargetKind.CircularNameref)
                Owner.RecreateDeclarationArray(Name, ArrayKind.Indexed);
            else if (Kind == IndexedInputTargetKind.UnassignedNameref)
                Owner.TryDeclareArray(Name, ArrayKind.Indexed, ScalarArrayPromotion.DiscardValue);
        }
    }

    private enum IndexedInputSelectionOutcome { Stopped, Rejected, Selected }

    private readonly struct IndexedInputSelection
    {
        private IndexedInputSelection(IndexedInputSelectionOutcome outcome, IndexedInputTarget? target)
        {
            Outcome = outcome;
            Target = target;
        }

        public IndexedInputSelectionOutcome Outcome { get; }
        public IndexedInputTarget? Target { get; }
        public static IndexedInputSelection Stopped => default;
        public static IndexedInputSelection Rejected => new(IndexedInputSelectionOutcome.Rejected, null);
        public static IndexedInputSelection Selected(IndexedInputTarget target) => new(IndexedInputSelectionOutcome.Selected, target);
    }

    /// <summary>Selects a whole indexed-array destination, removing an uninitialized array nameref when reached.</summary>
    private async Task<IndexedInputSelection> SelectIndexedInputTargetAsync(
        ShellValue command, ShellValue operand, ScopedEvaluation scope, bool warnOnUnresolvedNameref)
    {
        if (!VariableReference.TryParse(ShellSource.FromBytes(operand.Bytes), Memory, out var reference)
            || reference.Kind != VariableReferenceKind.Name)
            return await InvalidTargetAsync(operand).ConfigureAwait(false);

        var target = reference.Name;
        var resolvedBinding = scope.Variables.TryResolveBinding(target, selectOwner: null, out var binding);
        var projected = resolvedBinding && binding.IsArrayNameref;
        if (projected && !WordExpansion.TryFollowArrayNamerefProjections(ref binding, scope, BindingResolution.Referent,
                WordExpansion.MissingProjectedLiteral.RetainNameref))
            return await InvalidTargetAsync(target.ToValue()).ConfigureAwait(false);
        if (projected && binding.IsArrayNameref)
        {
            var array = binding.Owner.GetArrayMetadata(binding.Name);
            if (array is { IsInitialized: false })
            {
                await ReportRemovingNamerefAsync(target, GetCommandDiagnosticPrefix(scope)).ConfigureAwait(false);
                if (!scope.CanExpand || !BuiltinDiagnosticsOpen)
                    return IndexedInputSelection.Stopped;
                binding.Owner.UpdateBindingAttributes(binding.Name, BindingAttributes.None, BindingAttributes.ArrayNameref);
            }
            else
            {
                var spelling = array is { Kind: ArrayKind.Indexed } indexed
                    ? WordExpansion.GetIndexedArrayNamerefSpelling(indexed.MaxIndex) : binding.Name.ToValue();
                if (array is not { Kind: ArrayKind.Indexed, MaxIndex: not null } || !spelling.IsEmpty)
                    return await InvalidTargetAsync(spelling).ConfigureAwait(false);
                var owner = scope.Context.GetGlobalBindingOwner(target, scope.Variables);
                if (owner.IsReadonlyBinding(target))
                {
                    await ReportBuiltinDiagnosticAsync(operand, "readonly variable", scope.Context).ConfigureAwait(false);
                    return IndexedInputSelection.Rejected;
                }
                return IndexedInputSelection.Selected(new IndexedInputTarget(target, owner, IndexedInputTargetKind.ReplaceArrayNameref, null));
            }
        }
        var resolved = resolvedBinding ? binding.Name : target;
        var rawTarget = ShellValue.Empty;
        var invalidNameref = resolvedBinding && binding.TryGetInvalidNameref(out rawTarget);
        if (invalidNameref && !rawTarget.IsEmpty)
            return await InvalidTargetAsync(rawTarget).ConfigureAwait(false);
        if (resolvedBinding && binding.Reference.Kind != VariableReferenceKind.Name)
            return await InvalidTargetAsync(binding.Reference.ToValue(Memory)).ConfigureAwait(false);
        if (!resolved.IsIdentifier && !(projected && binding.Owner.HasBinding(resolved)))
            return await InvalidTargetAsync(resolved.ToValue()).ConfigureAwait(false);

        // A local cycle retries the authored name in the global store without following its nameref.
        var variables = resolvedBinding ? binding.Owner : scope.Context.GetGlobalBindingOwner(target, scope.Variables);
        var recreatesCycle = !resolvedBinding && ReferenceEquals(variables, scope.Variables);
        var kind = recreatesCycle ? IndexedInputTargetKind.CircularNameref
            : resolvedBinding && (binding.IsUnsetNameref || invalidNameref)
                ? IndexedInputTargetKind.UnassignedNameref
                : IndexedInputTargetKind.ExistingOrNew;
        ShellValue? namerefValue = !resolvedBinding && !recreatesCycle
            && variables.TryGetNameref(resolved, out var raw) && !raw.IsEmpty ? raw : null;
        if (warnOnUnresolvedNameref)
        {
            if (!resolvedBinding)
                await ReportCircularNameReferenceAsync(target, scope).ConfigureAwait(false);
            else if (kind == IndexedInputTargetKind.UnassignedNameref && !invalidNameref)
                await ReportRemovingNamerefAsync(target).ConfigureAwait(false);
        }
        if (!BuiltinDiagnosticsOpen)
            return IndexedInputSelection.Stopped;

        variables.RefreshDirectoryStackListing(resolved);
        // A cycle recreates the binding; otherwise readonly belongs to the selected array.
        if (!recreatesCycle && variables.IsReadonlyBinding(resolved))
        {
            await ReportBuiltinDiagnosticAsync(operand, "readonly variable", scope.Context).ConfigureAwait(false);
            return IndexedInputSelection.Rejected;
        }
        if (variables.AssociativeArrays.ContainsKey(resolved))
        {
            await ReportBuiltinDiagnosticAsync([command],
                [operand, ShellValue.FromText(": not an indexed array")], scope.Context).ConfigureAwait(false);
            return IndexedInputSelection.Rejected;
        }

        return IndexedInputSelection.Selected(new IndexedInputTarget(resolved, variables, kind, namerefValue));

        async Task<IndexedInputSelection> InvalidTargetAsync(ShellValue name)
        {
            await WriteInvalidIdentifierDiagnosticAsync(command, name, _builtinDiagnostics,
                ClosedStderrHandling.AttemptWrite, GetBuiltinDiagnosticPrefix(scope.Context)).ConfigureAwait(false);
            return IndexedInputSelection.Rejected;
        }
    }
}
