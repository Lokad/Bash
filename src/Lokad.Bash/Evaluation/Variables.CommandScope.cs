using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

public sealed partial class Variables
{
    /// <summary>Shares early trace retirement with the command that staged the prefix.</summary>
    internal sealed class PreparedPrefixNames : HashSet<BindingName>
    {
        internal bool TraceDescriptorExposed { get; set; }
    }

    private CommandSource? _commandSource;
    private bool _isolatedRedirections;
    internal bool BorrowsBindings => _commandSource != null;

    /// <summary>The surrounding command owns this borrow and all reached-binding copies.</summary>
    private sealed record CommandSource(Variables Variables, EvaluationMemory Memory, CancellationToken CancellationToken)
    {
        internal MemoryCapacity? PrefixCollectionMemory { get; set; }
    }

    /// <summary>An absent command binding hides the caller's binding without changing the caller.</summary>
    private sealed class MissingSlot : VariableSlot
    {
        protected override VariableSlot CloneValue() => new MissingSlot();
    }

    /// <summary>
    /// Borrows caller state for prefix preparation or isolated redirection expansion. An owned
    /// binding is admitted on first detachment. Positional values stay borrowed; this scope must not
    /// escape the surrounding command. A full Clone still creates independent child state.
    /// </summary>
    internal static Variables CreateCommandScope(Variables caller, EvaluationMemory memory, CancellationToken cancellationToken) =>
        CreateCommandScope(caller, memory, cancellationToken, prefixCollectionMemory: null);

    internal static Variables CreateRedirectionScope(Variables caller, EvaluationMemory memory, CancellationToken cancellationToken)
    {
        var variables = CreateCommandScope(caller, memory, cancellationToken);
        variables._isolatedRedirections = true;
        return variables;
    }

    /// <summary>Admits temporary binding and export-index growth during prefix preparation.</summary>
    internal static Variables CreateCommandScope(Variables caller, EvaluationMemory memory, CancellationToken cancellationToken,
        MemoryCapacity? prefixCollectionMemory)
    {
        cancellationToken.ThrowIfCancellationRequested();
        memory.Charge(1024);
        cancellationToken.ThrowIfCancellationRequested();
        return new Variables
        {
            _commandSource = new CommandSource(caller, memory, cancellationToken)
                { PrefixCollectionMemory = prefixCollectionMemory },
            _positional = caller._positional,
            _argumentZero = caller._argumentZero,
            _shellInvocationName = caller._shellInvocationName,
            _ownedInvocationBytes = caller._ownedInvocationBytes,
            SubshellLevel = caller.SubshellLevel,
            _getoptsCursor = caller._getoptsCursor,
            _getoptsDiagnosticsEnabled = caller._getoptsDiagnosticsEnabled,
            _deferFieldSeparators = caller._deferFieldSeparators,
            _indexedIfs = caller._indexedIfs,
            UsesBashCallerOutput = caller.UsesBashCallerOutput,
            CachedFieldSeparators = caller.CachedFieldSeparators
        };
    }

    /// <summary>Ends prefix preparation while the caller retains its collection allowance.</summary>
    internal void CompletePrefixPreparation()
    {
        if (_commandSource is { } source)
            source.PrefixCollectionMemory = null;
    }

    private bool TryGetBinding(BindingName name, [NotNullWhen(true)] out VariableSlot? slot) =>
        TryGetBinding(name, detachBorrowed: true, out slot);

    /// <summary>Checks whether an existing visible binding is supplied by the caller's store.</summary>
    internal bool IsBorrowedBinding(BindingName name) => _commandSource != null && !_bindings.ContainsKey(name);

    // A read-only projection can follow the visible owner without taking a mutable copy.
    private bool TryGetBinding(BindingName name, bool detachBorrowed, [NotNullWhen(true)] out VariableSlot? slot) =>
        TryGetBinding(name, detachBorrowed, out slot, out _);

    private bool TryGetBinding(BindingName name, bool detachBorrowed, [NotNullWhen(true)] out VariableSlot? slot,
        out CommandSource? borrow) =>
        TryGetBinding<VariableSlot>(name, detachBorrowed, out slot, out borrow);

    private bool TryGetBinding<TSlot>(BindingName name, bool detachBorrowed, [NotNullWhen(true)] out VariableSlot? slot,
        out CommandSource? borrow)
        where TSlot : VariableSlot
    {
        borrow = null;
        if (_bindings.TryGetValue(name, out slot))
            return slot is not MissingSlot;
        if (_commandSource is not { } source
            || !source.Variables.TryGetBinding<TSlot>(name, detachBorrowed, out slot, out _))
        {
            slot = null;
            return false;
        }
        source.CancellationToken.ThrowIfCancellationRequested();
        // A wrong-kind slot is still visible for cancellation and masks deeper bindings.
        if (!detachBorrowed || slot is not TSlot)
        {
            borrow = source;
            return true;
        }
        source.Memory.Charge(EstimateSlotBytes(name, slot));
        source.CancellationToken.ThrowIfCancellationRequested();
        slot = _isolatedRedirections && slot is IndexedSlot { Value.DirectoryStack: not null } indexed
            ? new IndexedSlot(indexed.Value.CaptureDirectoryStack(source.Memory, source.CancellationToken))
                { Attributes = slot.Attributes }
            : slot.Clone(this);
        source.CancellationToken.ThrowIfCancellationRequested();
        var deferFieldSeparators = _deferFieldSeparators;
        var indexedIfs = _indexedIfs;
        StoreBinding(name, slot);
        _deferFieldSeparators = deferFieldSeparators;
        _indexedIfs = indexedIfs;
        return true;
    }

    /// <summary>Enumerates visible slots without copying unrelated containers merely to list names.</summary>
    private IEnumerable<KeyValuePair<BindingName, VariableSlot>> EnumerateBindings()
    {
        foreach (var entry in _bindings)
            if (entry.Value is not MissingSlot)
                yield return entry;
        if (_commandSource is not { } source)
            yield break;
        foreach (var entry in source.Variables.EnumerateBindings())
            if (!_bindings.ContainsKey(entry.Key))
                yield return entry;
    }

    internal readonly record struct ExportedBinding(BindingName Name, Variables View, Variables Owner);

    internal IEnumerable<ExportedBinding> ExportedBindings => EnumerateExportedBindings(this);

    private IEnumerable<ExportedBinding> EnumerateExportedBindings(Variables view)
    {
        foreach (var name in _exportedIndex)
            yield return new ExportedBinding(name, view, this);
        if (_commandSource is not { } source)
            yield break;
        foreach (var binding in source.Variables.EnumerateExportedBindings(view))
            if (!_bindings.ContainsKey(binding.Name))
                yield return binding;
    }

    /// <summary>Visits exported names only, including borrowed names not hidden by command bindings.</summary>
    private sealed class ExportedNameView(Variables owner) : IReadOnlyCollection<BindingName>
    {
        public int Count => owner._commandSource == null ? owner._exportedIndex.Count : owner.ExportedBindings.Count();

        public IEnumerator<BindingName> GetEnumerator() => EnumerateNames().GetEnumerator();

        private IEnumerable<BindingName> EnumerateNames()
        {
            if (owner._commandSource == null)
            {
                foreach (var name in owner._exportedIndex)
                    yield return name;
                yield break;
            }
            foreach (var binding in owner.ExportedBindings)
                yield return binding.Name;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
