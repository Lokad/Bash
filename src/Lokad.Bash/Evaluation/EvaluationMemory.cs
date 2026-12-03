using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

/// <summary>One evaluator's prepaid scratch space and retained variable/handler estimate.</summary>
/// <remarks>
/// Pending commands keep their scratch while nested commands run. Completed siblings reuse
/// capacity; only current bindings survive the outer command. Saved bindings are charged by their caller.
/// This follows lexical execution without tracking object identities, aliases or GC reachability.
/// Array estimates are cached.
/// </remarks>
internal sealed class EvaluationMemory
{
    private const int SettledCommandCapacity = 4;
    private MemoryCapacity _memory;
    private IMemoryBudget _budget;
    private Command? _command;
    private SettledCommands _settledCommands;
    private int _settledCommandCount;
    private WordExpansion.ArithmeticParserCache? _arithmeticParsers;
    private long _retainedBytes;
    private long? _initialRetainedBytes;
    private bool _refused;

    internal bool HasCommand => _command != null;
    internal MemoryCapacity Workspace => _memory;
    internal CancellationToken CancellationToken => _command?.CancellationToken ?? CancellationToken.None;
    internal Command? ActiveCommand => _command;
    internal WordExpansion.ArithmeticParserCache ArithmeticParsers => _arithmeticParsers ??= new();

    public EvaluationMemory(IMemoryBudget budget)
    {
        _budget = budget;
        _memory = new MemoryCapacity(budget, 0);
    }

    /// <summary>The shared allowance owning this evaluator's live storage.</summary>
    public IMemoryBudget Budget
    {
        get => _budget;
        set
        {
            // Engine installs the owner before execution, including prepared evaluations.
            _memory.Dispose();
            _budget = value;
            _memory = new MemoryCapacity(value, 0);
            _retainedBytes = 0;
            _initialRetainedBytes = null;
        }
    }

    internal Command BeginCommand(in ScopedEvaluation scope)
    {
        if (_command == null)
        {
            var retained = RetainedBytes(scope);
            _memory.ResizeWithRetainedBaseline(retained, GrowthBaseline(retained));
            _initialRetainedBytes ??= retained;
            _retainedBytes = retained;
        }
        Command command;
        if (_settledCommandCount == 0)
            command = new Command(this);
        else
        {
            var index = --_settledCommandCount;
            command = _settledCommands[index] ?? throw new InvalidOperationException("Missing settled command frame.");
            _settledCommands[index] = null;
        }
        command.Begin(scope, _command, _memory.Bytes - _retainedBytes);
        _command = command;
        return command;
    }

    public void Charge(long bytes) => Charge(_memory, bytes);

    internal void Charge(MemoryCapacity owner, long bytes)
    {
        try { owner.Grow(bytes); }
        catch (MemoryBudgetExceededException) { _refused = true; throw; }
    }

    internal void PrepareListCapacity<T>(List<T> list, int additional) => PrepareListCapacity(_memory, list, additional);

    internal void PrepareListCapacity<T>(MemoryCapacity owner, List<T> list, int additional)
    {
        try { owner.PrepareListCapacity(list, additional); }
        catch (MemoryBudgetExceededException) { _refused = true; throw; }
    }

    internal void PrepareSetCapacity<T>(HashSet<T> set, T item, long bytesPerEntry, int minimumCapacity)
    {
        try { _memory.PrepareSetCapacity(set, item, bytesPerEntry, minimumCapacity); }
        catch (MemoryBudgetExceededException) { _refused = true; throw; }
    }

    public void ReleaseUnusedCapacity() => _memory.ReleaseUnusedCapacity();

    /// <summary>Captures the live scratch to keep when an operation abandons its staged result.</summary>
    internal long CaptureScratchBytes(ScopedEvaluation scope) =>
        Math.Max(0, _memory.Bytes - RetainedBytes(scope));

    /// <summary>Refunds abandoned scratch after the operation has restored its live bindings.</summary>
    internal void ReleaseAbandonedWorkspace(ScopedEvaluation scope, long scratchBytes)
    {
        var retained = RetainedBytes(scope);
        var required = checked(retained + scratchBytes);
        if (required <= _memory.Bytes)
            ResizeWorkspace(retained, required);
        ReleaseUnusedCapacity();
    }

    /// <summary>Admits retained storage using scratch capacity released at command completion.</summary>
    internal void PrepareRetainedStorage(long bytes)
    {
        if (_command is { } command)
            command.PrepareRetainedStorage(bytes);
        else
            Charge(bytes);
    }

    public void Finish(bool retainVariables)
    {
        _settledCommands = default;
        _settledCommandCount = 0;
        _arithmeticParsers = null;
        if (retainVariables)
            _memory.DetachReservation();
        else
            _memory.Dispose();
    }

    // Preserve prepaid growth as new bindings settle. Rebase only at increasing
    // size classes beyond the retained storage observed at evaluator entry.
    private long GrowthBaseline(long retained)
    {
        var initial = _initialRetainedBytes ?? retained;
        return retained <= initial
            ? retained
            : initial + (1L << BitOperations.Log2((ulong)(retained - initial)));
    }

    private void ResizeWorkspace(long retained, long bytes, bool trimExcess = false)
    {
        if (retained == _retainedBytes)
        {
            if (trimExcess)
                _memory.ResizeAndTrim(bytes);
            else
                _memory.Resize(bytes);
            return;
        }
        _memory.ResizeWithRetainedBaseline(bytes, GrowthBaseline(retained));
        _retainedBytes = retained;
        if (trimExcess)
            _memory.TrimExcess();
    }

    private static long RetainedBytes(in ScopedEvaluation scope) =>
        RetainedBytes(scope.Effects, scope.Variables, scope.Context.FunctionContext?.Locals);

    private static long RetainedBytes(Evaluation effects, Variables variables, Variables.LocalBindings? locals)
    {
        var savedBytes = locals?.SavedMemoryTracker?.Bytes ?? 0;
        return checked(variables.EstimatedMemoryBytes + effects.RetainedTrapMemoryBytes
            + effects.RetainedFunctionMemoryBytes + effects.RetainedDescriptorMemoryBytes
            + effects.RetainedShellStateBytes + savedBytes);
    }

    // Active scopes read this total at command boundaries. Frames enter and leave in stack order,
    // while detached child contexts build their own total.
    internal sealed class SavedLocalMemory
    {
        public long Bytes { get; set; }
    }

    [InlineArray(SettledCommandCapacity)]
    private struct SettledCommands
    {
        private Command? _first;
    }

    internal sealed class Command(EvaluationMemory owner) : IDisposable
    {
        private readonly record struct RetainedBindings(
            Evaluation Effects, Variables Variables, Variables.LocalBindings? Locals);

        private RetainedBindings _bindings;
        private (SourceMemory? Reader, int Line, bool InFunction) _diagnosticLocation;
        private Command? _parent;
        private long _baseline;
        private CaptureDocumentReads? _documentReads;
        internal CancellationToken CancellationToken => _bindings.Effects.CancellationToken;
        internal Variables Variables => _bindings.Variables;
        internal EvaluationState.GlobIgnorePrefix? PreparedGlobIgnorePrefix { get; set; }
        internal bool ExpandingGlobIgnorePrefix { get; set; }
        internal List<ShellValue>? ExpandingForItemList { get; set; }
        internal long ExpandingForItemValueBytes { get; set; }
        internal CaptureDocumentReads DocumentReads => _documentReads ??= new CaptureDocumentReads(owner.Budget);

        internal void Begin(in ScopedEvaluation scope, Command? parent, long baseline)
        {
            _bindings = new(scope.Effects, scope.Variables, scope.Context.FunctionContext?.Locals);
            // The active command already borrows this reader for its syntax and coordinates.
            _diagnosticLocation = (scope.Context.SourceMemory, scope.Context.Coordinates.Line,
                scope.Context.ReturnTarget == Evaluation.ReturnTargetKind.Function);
            _parent = parent;
            _baseline = baseline;
        }

        internal void RecordGlobIgnoreDiagnostic(ShellSource source, ParserFailure failure) =>
            _bindings.Effects.RecordGlobIgnoreDiagnostic(source, failure, _diagnosticLocation.Line,
                _diagnosticLocation.Reader?.GetDiagnosticName(_diagnosticLocation.InFunction));

        internal void PrepareRetainedStorage(long bytes)
        {
            var staged = ExpandingForItemList is { } items
                ? MemoryCapacity.ArrayBackingBytes<ShellValue>(items.Capacity) + ExpandingForItemValueBytes : 0;
            var required = checked(_baseline + GetRetainedBytes() + staged + bytes);
            if (required > owner._memory.Bytes)
                owner.Charge(required - owner._memory.Bytes);
        }

        /// <summary>Returns the completed loop's private scratch while preserving its enclosing frame.</summary>
        internal bool TryReleaseAbandonedForItems(ref List<ShellValue>? items, long scratchBytes, long stagedValueBytes)
        {
            if (!ReferenceEquals(owner._command, this))
                return false;
            var required = checked(GetRetainedBytes() + Math.Max(_baseline, scratchBytes));
            var knownRetirement = MemoryCapacity.ArrayBackingBytes<ShellValue>(items?.Capacity ?? 0) + stagedValueBytes;
            var priorUsage = owner._memory.Bytes - knownRetirement;
            if (required >= priorUsage)
                return false;

            items = null;
            RetireDocumentReads();
            owner._memory.Resize(required);
            owner._memory.TrimAbandonedScratchAtHandoff(priorUsage, priorHandoff: stagedValueBytes != 0);
            return true;
        }

        /// <summary>Reuses the active frame after its temporary results have been consumed.</summary>
        /// <remarks>Nested frames must have finished before resetting their caller.</remarks>
        internal void ResetWorkspace() => ResetWorkspace(0);

        /// <summary>Retires scratch while preserving the charge for a result still owned by this frame.</summary>
        internal void ResetWorkspace(long liveWorkspaceBytes)
        {
            RetireDocumentReads();
            var retained = GetRetainedBytes();
            owner.ResizeWorkspace(retained, checked(_baseline + retained + liveWorkspaceBytes), trimExcess: !owner._refused);
            if (owner._refused)
            {
                owner._memory.ReleaseUnusedCapacity();
                owner._refused = false;
            }
        }

        private long GetRetainedBytes() => RetainedBytes(_bindings.Effects, _bindings.Variables, _bindings.Locals);

        private void RetireDocumentReads()
        {
            _documentReads?.Dispose();
            _documentReads = null;
        }

        public void Dispose()
        {
            try { ResetWorkspace(); }
            finally { owner._command = _parent; }

            if (owner._settledCommandCount == SettledCommandCapacity)
                return;

            // A sibling can reuse the administrative record after its workspace has settled.
            _bindings = default;
            _diagnosticLocation = default;
            _parent = null;
            PreparedGlobIgnorePrefix = null;
            ExpandingGlobIgnorePrefix = false;
            ExpandingForItemList = null;
            ExpandingForItemValueBytes = 0;
            owner._settledCommands[owner._settledCommandCount++] = this;
        }
    }
}
