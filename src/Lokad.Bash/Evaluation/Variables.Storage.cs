using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>Positive options select listing attributes even when a later option clears mutation intent.</summary>
[Flags]
internal enum DeclarationListingAttributes
{
    None = 0,
    Readonly = (int)Variables.BindingAttributes.Readonly,
    Exported = (int)Variables.BindingAttributes.Exported,
    Integer = (int)Variables.BindingAttributes.Integer,
    Nameref = (int)Variables.BindingAttributes.ArrayNameref,
    Indexed = 256,
    Associative = 512
}

public sealed partial class Variables
{
    private const int BindingTableEntryBytes = 48;

    // One entry owns both the binding kind and its attributes. Views below never own values.
    private readonly Dictionary<BindingName, VariableSlot> _bindings = new();
    // Command launches enumerate exports, not every shell local. StoreBinding maintains this derived index.
    private readonly HashSet<BindingName> _exportedIndex = new();

    [Flags]
    internal enum BindingAttributes
    {
        None = 0, Readonly = 1, Exported = 2, Temporary = 4, Integer = 8,
        Capitalize = 16, Lowercase = 32, Uppercase = 64,
        Case = Capitalize | Lowercase | Uppercase,
        // Rejected local declarations can retain -n on an array without a reference target.
        ArrayNameref = 128
    }

    internal readonly record struct CaseAttributeChange(BindingAttributes Set, BindingAttributes Clear)
    {
        internal bool IsEmpty => (Set | Clear) == BindingAttributes.None;

        internal CaseAttributeChange Include(BindingAttributes attribute, bool remove) => remove
            ? this with { Clear = Clear | attribute }
            : new(Set | attribute, Clear | (BindingAttributes.Case & ~attribute));
    }

    private abstract class VariableSlot
    {
        public BindingAttributes Attributes { get; set; }
        public bool IsArrayNameref => (Attributes & BindingAttributes.ArrayNameref) != 0;
        public bool HasNamerefAttribute => this is NamerefSlot || IsArrayNameref;

        /// <summary>Copies mutable containers and attributes, sharing only immutable name/value bytes.</summary>
        public VariableSlot Clone(Variables? shellOwner)
        {
            var copy = this switch
            {
                ShellStateSlot dynamic when shellOwner != null => dynamic.CloneForShell(shellOwner),
                BashCommandNamerefSlot command when shellOwner != null => command.CloneForShell(shellOwner),
                IndexedSlot { Value.DirectoryStack: not null } when shellOwner?._directoryStack is { } stack =>
                    new IndexedSlot(stack),
                IndexedSlot { Value.IsCallerArray: true } caller when shellOwner != null =>
                    new IndexedSlot(caller.Value.ForCallerOwner(shellOwner)),
                _ => CloneValue()
            };
            if (this is IndexedSlot previous && copy is IndexedSlot indexed)
            {
                indexed.DirectoryListing = previous.DirectoryListing;
                indexed.RemovedDirectoryListingIndex = previous.RemovedDirectoryListingIndex;
            }
            copy.Attributes = Attributes;
            return copy;
        }

        /// <summary>Returns a new slot of the same kind, with independently owned mutable value storage.</summary>
        protected abstract VariableSlot CloneValue();
    }

    // An export/readonly attribute alone does not declare a scalar.
    private sealed class AttributeSlot : VariableSlot
    {
        protected override VariableSlot CloneValue() => new AttributeSlot();
    }

    private sealed class UnassignedSlot(bool restoresShellIdentity) : VariableSlot
    {
        public UnassignedSlot() : this(false) { }

        public bool RestoresShellIdentity { get; } = restoresShellIdentity;
        protected override VariableSlot CloneValue() => new UnassignedSlot(RestoresShellIdentity);
    }

    private class ScalarSlot(ShellValue value) : VariableSlot
    {
        public virtual ShellValue Value { get; set; } = value;
        public virtual ShellValue? StoredListingValue => Value;
        protected override VariableSlot CloneValue() => new ScalarSlot(Value);
    }

    internal interface ILineNumberExportSlot
    {
        bool IsExportCurrent(long revision);
        void StoreExport(long revision, int line, ShellValue value);
    }

    private sealed class LineNumberSlot(int line) : ScalarSlot(ShellValue.Empty), ILineNumberExportSlot
    {
        private (int Line, ShellValue Value) _cached;
        private long? _exportRevision;
        private int _exportLine;
        public int Line { get; set; } = line;
        public override ShellValue? StoredListingValue => _cached.Value.IsEmpty ? null : _cached.Value;

        public override ShellValue Value
        {
            get => RememberLine(Line);
            set
            {
                Line = Integers.TryParseNumber(Integers.TrimWhitespace(value.Bytes.Span), out var number)
                    ? unchecked((int)number) : 0;
                RememberLine(Line);
            }
        }

        public void RefreshExport(long revision, int line)
        {
            if (!IsExportCurrent(revision))
                StoreExport(revision, line, ProjectLine(line));
        }

        public bool IsExportCurrent(long revision) => _exportRevision == revision;

        public ShellValue ProjectLine(int line) => _cached.Line == line && !_cached.Value.IsEmpty
            ? _cached.Value : ShellValue.FromInteger(line);

        public ShellValue CachedExport => ProjectLine(_exportLine);

        public void StoreExport(long revision, int line, ShellValue value)
        {
            _cached = (line, value);
            _exportLine = line;
            _exportRevision = revision;
        }

        private ShellValue RememberLine(int line)
        {
            var value = ProjectLine(line);
            _cached = (line, value);
            return value;
        }

        protected override VariableSlot CloneValue() => new LineNumberSlot(Line)
            { _cached = _cached, _exportRevision = _exportRevision, _exportLine = _exportLine };
    }

    /// <summary>Projects shell state through a visible or saved binding.</summary>
    private abstract class ShellStateSlot(Variables shell) : ScalarSlot(ShellValue.Empty)
    {
        public Variables Shell { get; } = shell;
        public abstract ShellStateSlot CloneForShell(Variables owner);
        protected override VariableSlot CloneValue() => CloneForShell(Shell);
    }

    private sealed class ArgumentZeroSlot(Variables shell) : ShellStateSlot(shell)
    {
        private ShellValue? _stored;
        public override ShellValue? StoredListingValue => _stored;

        public override ShellValue Value
        {
            get => Shell.ArgumentZero;
            set => Shell.ArgumentZero = value;
        }

        public void RememberValue(ShellValue value) => _stored = value;

        public override ShellStateSlot CloneForShell(Variables owner) => new ArgumentZeroSlot(owner) { _stored = _stored };
    }

    private sealed class CurrentShellIdentitySlot(Variables shell) : ShellStateSlot(shell)
    {
        private (long Identity, ShellValue Value) _cached;
        public override ShellValue? StoredListingValue => _cached.Value.IsEmpty ? null : _cached.Value;

        public override ShellValue Value
        {
            get
            {
                var identity = Shell.VisibleShellState?.CurrentShellIdentity ?? 0;
                if (_cached.Value.IsEmpty || _cached.Identity != identity)
                    _cached = (identity, ShellValue.FromInteger(identity));
                return _cached.Value;
            }
            set { } // The active identity comes from the evaluator fork.
        }

        public override ShellStateSlot CloneForShell(Variables owner) => new CurrentShellIdentitySlot(owner) { _cached = _cached };
    }

    internal interface IBashCommandSlot
    {
        ShellValue? StoredValue { get; }
        ShellValue? CachedExport { get; set; }
        ShellValue? RetainedExport { get; }
    }

    private sealed class BashCommandSlot(Variables shell, ShellValue? storedValue) : ShellStateSlot(shell), IBashCommandSlot
    {
        public ShellValue? StoredValue { get; private set; } = storedValue;
        public override ShellValue? StoredListingValue => StoredValue;
        private ShellValue? _cachedExport;
        private long? _inheritedExportRevision;

        public ShellValue? RetainedExport => _cachedExport;
        public ShellValue? CachedExport
        {
            get => !_inheritedExportRevision.HasValue || _inheritedExportRevision == Shell.VisibleShellState?.ExportEnvironmentRevision
                ? _cachedExport : null;
            set
            {
                _cachedExport = value;
                _inheritedExportRevision = null;
            }
        }

        public void InheritExportUntilRebuild()
        {
            if (CachedExport.HasValue)
                _inheritedExportRevision = Shell.VisibleShellState?.ExportEnvironmentRevision;
        }

        public override ShellValue Value
        {
            get => Shell.VisibleShellState?.ReadBashCommand() ?? ShellValue.Empty;
            set => SetStoredValue(value, keepExport: false);
        }

        public void RefreshStoredValue(ShellValue value) => SetStoredValue(value, keepExport: true);

        private void SetStoredValue(ShellValue value, bool keepExport)
        {
            var cached = keepExport ? CachedExport : null;
            var growth = EstimateBashCommandValues(value, cached) - EstimateBashCommandValues(StoredValue, _cachedExport);
            if (growth > 0)
                Shell.VisibleShellState?.PrepareVariableValueStorage(growth);
            StoredValue = value;
            if (!cached.HasValue)
                CachedExport = null;
        }

        public override ShellStateSlot CloneForShell(Variables owner) => new BashCommandSlot(owner, StoredValue)
            { _cachedExport = _cachedExport, _inheritedExportRevision = _inheritedExportRevision };
    }

    private sealed class SubshellLevelSlot(Variables shell) : ShellStateSlot(shell)
    {
        private (int Level, ShellValue Value) _cached;
        public override ShellValue? StoredListingValue => _cached.Value.IsEmpty ? null : _cached.Value;

        public override ShellValue Value
        {
            get
            {
                var level = Shell.SubshellLevel;
                if (_cached.Value.IsEmpty || _cached.Level != level)
                    _cached = (level, ShellValue.FromInteger(level));
                return _cached.Value;
            }
            set => Shell.SubshellLevel = Integers.TryParseNumber(Integers.TrimWhitespace(value.Bytes.Span), out var level)
                ? unchecked((int)level) : 0;
        }

        public override ShellStateSlot CloneForShell(Variables owner) => new SubshellLevelSlot(owner) { _cached = _cached };
    }

    private sealed class ShellOptionsSlot(Variables shell, bool setOptions) : ShellStateSlot(shell)
    {
        public override ShellValue Value
        {
            get
            {
                var state = Shell.VisibleShellState;
                return setOptions
                    ? ShellOptions.SetBinding(state?.EnabledOptions ?? ShellOptions.Default)
                    : state?.ReadBashOptions() ?? ShellOptions.DefaultBashBinding;
            }
            set { } // Startup interprets imported option lists separately from scalar assignment.
        }

        public override ShellStateSlot CloneForShell(Variables owner) => new ShellOptionsSlot(owner, setOptions);
    }

    private sealed class IndexedSlot(IndexedArray value) : VariableSlot
    {
        public IndexedArray Value { get; } = value;
        public long EstimatedStorageBytes => Value.EstimatedMemoryBytes + (DirectoryListing?.EstimatedMemoryBytes ?? 0);
        public long CallerNameBindingVersion { get; set; }
        public EvaluationState.DirectoryStackListing? DirectoryListing { get; set; }
        public long? RemovedDirectoryListingIndex { get; set; }
        protected override VariableSlot CloneValue() => new IndexedSlot(Value.Clone());
    }

    private sealed class AssociativeSlot(AssociativeArray value) : VariableSlot
    {
        public AssociativeArray Value { get; } = value;
        protected override VariableSlot CloneValue() => new AssociativeSlot(Value.Clone());
    }

    private class NamerefSlot(NamerefTarget value) : VariableSlot
    {
        public NamerefTarget Value { get; protected set; } = value;
        protected override VariableSlot CloneValue() => new NamerefSlot(Value);
    }

    private sealed class BashCommandNamerefSlot(Variables shell, NamerefTarget value) : NamerefSlot(value), IBashCommandSlot
    {
        public Variables Shell { get; } = shell;
        public ShellValue? StoredValue => Value.AssignedValue;
        public ShellValue? CachedExport { get; set; }
        public ShellValue? RetainedExport => CachedExport;
        public BashCommandSlot ToScalar() => new(Shell, StoredValue) { CachedExport = CachedExport };
        public void RefreshTarget(NamerefTarget target) => Value = target;
        public BashCommandNamerefSlot CloneForShell(Variables owner) => new(owner, Value) { CachedExport = CachedExport };
        protected override VariableSlot CloneValue() => CloneForShell(Shell);
    }

    /// <summary>Replaces the value while borrowing its declaration attributes.</summary>
    private void ReplaceValue(BindingName name, VariableSlot replacement) =>
        ReplaceValue(name, replacement, retainArrayNameref: false);

    private void ReplaceValue(BindingName name, VariableSlot replacement, bool retainArrayNameref) =>
        ReplaceValue(name, replacement, TryGetBinding(name, detachBorrowed: false, out var previous) ? previous : null,
            retainArrayNameref);

    private void ReplaceValue(BindingName name, VariableSlot replacement, VariableSlot? previous, bool retainArrayNameref = false)
    {
        if (previous is not (null or MissingSlot))
        {
            if (previous is IndexedSlot indexed && (indexed.Value.IsRecoveryPipelineStatus || indexed.Value.IsCallerArray))
                return;
            if (previous is IndexedSlot oldArray && replacement is IndexedSlot newArray)
                newArray.CallerNameBindingVersion = oldArray.CallerNameBindingVersion;
            replacement.Attributes |= retainArrayNameref
                ? previous.Attributes : previous.Attributes & ~BindingAttributes.ArrayNameref;
        }
        StoreBinding(name, replacement);
        ResetGetoptsPosition(name);
        RefreshShellBinding(name);
    }

    private void StoreBinding(BindingName name, VariableSlot slot) => StoreBinding(name, slot, slot.Attributes);

    private void StoreBinding(BindingName name, VariableSlot slot, BindingAttributes attributes)
    {
        if (slot is AttributeSlot && attributes == BindingAttributes.None)
        {
            ClearBinding(name);
            return;
        }
        var exported = (attributes & BindingAttributes.Exported) != 0;
        PreparePrefixTableEntry(name);
        if (exported && _commandSource?.PrefixCollectionMemory is { } collections)
            collections.PrepareSetCapacity(_exportedIndex, name, BindingNameSetEntryBytes);
        using var memory = TrackBindingMemory(name);
        var sameIfsBinding = name == FieldSeparators.Name
            && TryGetBinding(name, detachBorrowed: false, out var previous) && ReferenceEquals(slot, previous);
        slot.Attributes = attributes;
        _bindings[name] = slot;
        UpdateOwnedMetadataBindings(name, slot);
        _bindingCapacity = Math.Max(_bindingCapacity, _bindings.Count);
        if (exported)
            _exportedIndex.Add(name);
        else
            _exportedIndex.Remove(name);
        if (!sameIfsBinding)
            UpdateFieldSeparatorBinding(name);
        else if (_deferFieldSeparators)
            UseVisibleFieldSeparators();
    }

    private void ClearBinding(BindingName name)
    {
        ClearBindingSlot(name);
        _exportedIndex.Remove(name);
    }

    private void ClearBindingSlot(BindingName name)
    {
        PreparePrefixTableEntry(name);
        using var memory = TrackBindingMemory(name);
        ResetGetoptsPosition(name);
        if (_commandSource == null)
            _bindings.Remove(name);
        else
        {
            _bindings[name] = new MissingSlot();
            _bindingCapacity = Math.Max(_bindingCapacity, _bindings.Count);
        }
        UpdateOwnedMetadataBindings(name, null);
        UpdateFieldSeparatorBinding(name);
    }

    private void UpdateOwnedMetadataBindings(BindingName name, VariableSlot? slot)
    {
        if (name == LineNumberName)
            _ownedLineNumber = slot as LineNumberSlot;
        else if (name == PipelineStatusName)
            _ownedPipelineStatus = slot;
    }

    private void PreparePrefixTableEntry(BindingName name)
    {
        if (_commandSource?.PrefixCollectionMemory is { } collections
            && _bindings.Count == _bindings.EnsureCapacity(0) && !_bindings.ContainsKey(name))
            collections.PrepareDictionaryCapacity(_bindings, BindingTableEntryBytes);
    }

    /// <summary>Clears export attributes while preserving the fork's values and other attributes.</summary>
    internal void ClearExportAttributes(EvaluationMemory memory, CancellationToken cancellationToken)
    {
        VisibleShellState?.InvalidateExportEnvironment();
        if (_commandSource != null)
        {
            // Detaching borrowed bindings changes the export view. Own its keys through mutation.
            using var scratch = new MemoryCapacity(memory.Budget, 0);
            var names = new List<BindingName>();
            foreach (var name in ExportedNames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                memory.PrepareListCapacity(scratch, names, 1);
                names.Add(name);
            }
            foreach (var name in names)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SetExported(name, false);
            }
            return;
        }

        if (_exportedIndex.Count != 0)
            _exportedIndex.RemoveWhere(ClearOwnedExport);

        bool ClearOwnedExport(BindingName name)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var slot = _bindings[name];
            slot.Attributes &= ~BindingAttributes.Exported;
            if (slot is AttributeSlot && slot.Attributes == BindingAttributes.None)
                ClearBindingSlot(name);
            return true;
        }
    }

    /// <summary>Keeps an unassigned slot for a validated binding name, including a literal local.</summary>
    internal void DeclareUnassigned(BindingName name) => DeclareUnassigned(name, BindingAttributes.None);

    private void DeclareUnassigned(BindingName name, BindingAttributes attributes)
    {
        if (!HasBinding(name))
            ReplaceValue(name, new UnassignedSlot { Attributes = attributes });
    }

    private bool HasAttribute(BindingName name, BindingAttributes attribute) =>
        TryGetBinding(name, detachBorrowed: false, out var slot) && (slot.Attributes & attribute) != 0;

    /// <summary>Selects names from visible slots without taking ownership of their values.</summary>
    internal IEnumerable<BindingName> EnumerateDeclarationNames(
        DeclarationListingAttributes filters, BindingAttributes caseFilter, VariableDisplayStyle style)
    {
        const DeclarationListingAttributes arrayFilters =
            DeclarationListingAttributes.Indexed | DeclarationListingAttributes.Associative;
        var attributes = (BindingAttributes)(filters & ~arrayFilters) | caseFilter;
        foreach (var (name, slot) in EnumerateBindings())
        {
            if (slot is not AttributeSlot
                && (style != VariableDisplayStyle.Assignment
                    || slot is ShellOptionsSlot
                    || slot is not (LineNumberSlot { StoredListingValue: null } or ShellStateSlot { StoredListingValue: null }))
                && (!filters.HasFlag(DeclarationListingAttributes.Indexed) || slot is IndexedSlot)
                && (!filters.HasFlag(DeclarationListingAttributes.Associative) || slot is AssociativeSlot)
                && (attributes == BindingAttributes.None || (slot.Attributes & attributes) != 0
                    || (attributes & BindingAttributes.ArrayNameref) != 0 && slot.HasNamerefAttribute))
                yield return name;
        }
    }

    internal readonly record struct ArrayMetadata(ArrayKind Kind, int Count, bool IsInitialized, long? MaxIndex);

    /// <summary>Reads array metadata through the visible slot without retaining its mutable backing.</summary>
    internal ArrayMetadata? GetArrayMetadata(BindingName name)
    {
        RefreshDirectoryStackListing(name);
        return GetStoredArrayMetadata(name);
    }

    /// <summary>Reads the stored slot without refreshing a directory-stack listing or detaching a borrow.</summary>
    internal ArrayMetadata? GetStoredArrayMetadata(BindingName name) =>
        TryGetBinding(name, detachBorrowed: false, out var slot) ? slot switch
        {
            IndexedSlot indexed => new(ArrayKind.Indexed, indexed.Value.Count, indexed.Value.IsInitialized, indexed.Value.MaxIndex),
            AssociativeSlot map => new(ArrayKind.Associative, map.Value.Count, map.Value.IsInitialized, null),
            _ => null
        } : null;

    /// <summary>Selects an array for expansion under the active command scope.</summary>
    /// <remarks>Immediate consumers can enumerate the borrowed source before running another operand.</remarks>
    internal (IndexedArray? Indexed, AssociativeArray? Associative) SelectExpansionArray(BindingName name, bool detachBorrowed)
    {
        RefreshDirectoryStackListing(name);
        return TryGetBinding(name, detachBorrowed, out var slot) ? slot switch
        {
            IndexedSlot indexed => (indexed.Value, null),
            AssociativeSlot map => (null, map.Value),
            _ => default
        } : default;
    }

    internal bool TryReadPlainIndexedArray(BindingName name, [NotNullWhen(true)] out IndexedArray? array)
    {
        if (TryGetBinding(name, detachBorrowed: false, out var slot)
            && slot is IndexedSlot { IsArrayNameref: false, Value: { DirectoryStack: null, IsCallerArray: false } indexed })
        {
            array = indexed;
            return true;
        }
        array = null;
        return false;
    }

    internal bool TryReadArrayElement(BindingName name, IndexedArrayIndex index, out ShellValue value)
    {
        RefreshDirectoryStackListing(name);
        if (TryGetBinding(name, detachBorrowed: false, out var slot) && slot is IndexedSlot indexed)
            return indexed.Value.TryGet(index, out value);
        value = ShellValue.Empty;
        return false;
    }

    // Assignment readback uses the live value without refreshing the listing snapshot.
    internal bool TryReadDirectoryStackValue(BindingName name, IndexedArrayIndex index, out ShellValue value)
    {
        if (name == DirectoryStackName && TryGetBinding(name, detachBorrowed: false, out var slot)
            && slot is IndexedSlot { Value.DirectoryStack: not null } indexed)
            return indexed.Value.TryGet(index, out value);
        value = ShellValue.Empty;
        return false;
    }

    internal void RefreshDirectoryStackListing(BindingName name)
    {
        if (name != DirectoryStackName)
            return;
        if (!_bindings.TryGetValue(name, out var slot))
        {
            if (!_isolatedRedirections)
                _commandSource?.Variables.RefreshDirectoryStackListing(name);
            return;
        }
        if (slot is not IndexedSlot { Value.DirectoryStack: { } stack } indexed)
            return;
        var listing = stack.ReadDirectoryStackListing(indexed.DirectoryListing);
        if (ReferenceEquals(indexed.DirectoryListing, listing))
        {
            indexed.RemovedDirectoryListingIndex = null;
            return;
        }
        using var change = TrackBindingMemory(name);
        indexed.DirectoryListing = listing;
        indexed.RemovedDirectoryListingIndex = null;
    }

    internal void ClearDirectoryStackListing(BindingName name)
    {
        if (name == DirectoryStackName && TryGetBinding(name, out var slot)
            && slot is IndexedSlot { Value.DirectoryStack: not null } indexed)
        {
            using var change = TrackBindingMemory(name);
            indexed.DirectoryListing = null;
            indexed.RemovedDirectoryListingIndex = null;
        }
    }

    internal bool TryRemoveIndexedElement(BindingName name, IndexedArrayIndex index, EvaluationMemory memory)
    {
        if (TryGetBinding(name, out var slot) && slot is IndexedSlot indexed)
        {
            if (indexed.Value.DirectoryStack != null)
                indexed.RemovedDirectoryListingIndex = index.Value;
            else if (indexed.Value.IsFunctionNames)
                indexed.Value.RemoveFunctionName(index, memory);
            else
                indexed.Value.Remove(index, memory.CancellationToken);
            RefreshShellBinding(name);
            return true;
        }
        return false;
    }

    internal bool TryReadArrayElement(BindingName name, AssociativeArrayKey key, out ShellValue value)
    {
        if (TryGetBinding(name, detachBorrowed: false, out var slot) && slot is AssociativeSlot map)
            return map.Value.TryGet(key, out value);
        value = ShellValue.Empty;
        return false;
    }

    internal void HideArrayEntries(BindingName name)
    {
        if (TryGetBinding(name, out var slot))
        {
            if (slot is IndexedSlot { Value.IsRecoveryPipelineStatus: false } indexed)
                indexed.Value.HideEntries();
            else if (slot is AssociativeSlot associative)
                associative.Value.HideEntries();
        }
        if (name == FieldSeparators.Name)
            RefreshIndexedFieldSeparators();
        RefreshShellBinding(name);
    }

    internal BindingAttributes GetAssignmentAttributes(BindingName name) =>
        TryGetBinding(name, detachBorrowed: false, out var slot) ? slot.Attributes : BindingAttributes.None;

    internal void SetCaseAttributes(BindingName name, CaseAttributeChange change) =>
        UpdateBindingAttributes(name, change.Set, change.Clear);

    internal void UpdateBindingAttributes(BindingName name, BindingAttributes set, BindingAttributes clear,
        bool storeUnchanged = false)
    {
        if ((set | clear) == BindingAttributes.None || name.IsEmpty)
            return;
        if (!TryGetBinding(name, out var slot))
        {
            if ((set & ~clear) == 0)
                return;
            slot = new AttributeSlot();
        }
        var attributes = (slot.Attributes | set) & ~clear;
        if (((set | clear) & BindingAttributes.Exported) != 0)
            VisibleShellState?.InvalidateExportEnvironment();
        if (!storeUnchanged && slot.Attributes == attributes)
            return;
        StoreBinding(name, slot, attributes);
    }

    internal ShellValue ConvertAssignmentCase(BindingName name, ShellValue value, EvaluationMemory? memory) =>
        ConvertAssignmentCase(GetAssignmentAttributes(name), value, memory);

    internal static ShellValue ConvertAssignmentCase(BindingAttributes attributes, ShellValue value, EvaluationMemory? memory)
    {
        if ((attributes & BindingAttributes.Case) == 0 || (attributes & BindingAttributes.Integer) != 0)
            return value;
        var conversion = (attributes & BindingAttributes.Capitalize) != 0 ? CaseTransformation.Capitalize
            : (attributes & BindingAttributes.Uppercase) != 0 ? CaseTransformation.Uppercase : CaseTransformation.Lowercase;
        return WordExpansion.ChangeAssignmentCase(value, conversion, memory);
    }

    internal bool IsTemporaryBinding(BindingName name) => HasAttribute(name, BindingAttributes.Temporary);

    private void SetAttribute(BindingName name, BindingAttributes attribute, bool enabled)
    {
        if (!TryGetBinding(name, out var slot))
        {
            if (!enabled) return;
            slot = new AttributeSlot();
        }
        if ((attribute & BindingAttributes.Exported) != 0)
            VisibleShellState?.InvalidateExportEnvironment();
        StoreBinding(name, slot, enabled ? slot.Attributes | attribute : slot.Attributes & ~attribute);
    }

    /// <summary>Removes a value kind, retaining attributes that belong to the name.</summary>
    private bool RemoveValue<TSlot>(BindingName name) where TSlot : VariableSlot
    {
        if (!TryGetBinding(name, out var slot) || slot is not TSlot)
            return false;
        StoreBinding(name, new AttributeSlot { Attributes = slot.Attributes });
        ResetGetoptsPosition(name);
        return true;
    }

    private static bool IsAssigned(VariableSlot slot) => slot switch
    {
        ScalarSlot => true,
        IndexedSlot indexed => indexed.Value.IsInitialized,
        AssociativeSlot associative => associative.Value.IsInitialized,
        NamerefSlot reference => !reference.Value.IsUnset,
        _ => false
    };

    /// <summary>Stages indexed input so callbacks and arithmetic can see the preceding records.</summary>
    internal sealed class IndexedInputAssignment : IDisposable
    {
        private readonly Variables _owner;
        private readonly BindingName _name;
        private readonly VariableSlot? _previous;
        private readonly GetoptsCursor _previousCursor;
        private readonly EvaluationState? _directoryStack;
        private Dictionary<object, EvaluationState.DirectoryStackEntry>? _directoryWrites;
        private MemoryCapacity? _directoryWriteMemory;
        private bool _committed;

        internal long SavedBytes { get; }
        internal long SetupBytes { get; }

        internal IndexedInputAssignment(Variables owner, BindingName name, bool preserve, bool resetAttributes,
            ShellValue? namerefValue, EvaluationMemory memory)
        {
            using var suppressGlobIgnore = owner.SuppressGlobIgnoreRefresh(name);
            _owner = owner;
            _name = name;
            owner.TryGetBinding(name, out _previous);
            _previousCursor = owner._getoptsCursor;
            if (!resetAttributes && _previous is IndexedSlot { Value.DirectoryStack: { } stack })
            {
                _directoryStack = stack;
                return;
            }
            var scalarValue = preserve && _previous is ScalarSlot scalar ? owner.ReadScalarValue(scalar) : (ShellValue?)null;
            if (_previous != null)
            {
                SavedBytes = EstimateSlotBytes(name, _previous);
                memory.Charge(SavedBytes);
                SetupBytes = SavedBytes;
            }
            else
            {
                var before = memory.Workspace.Bytes;
                var bindingBytes = BindingOverheadBytes + (long)ValueCapacityMultiplier * name.ByteLength;
                memory.PrepareRetainedStorage(bindingBytes);
                SetupBytes = Math.Min(bindingBytes, memory.Workspace.Bytes - before);
            }
            var staged = preserve && _previous is IndexedSlot indexed
                ? indexed.Value.Clone() : new IndexedArray(isInitialized: true);
            if (scalarValue is { } previousScalar)
                staged.Set(default, previousScalar);
            else if (preserve && namerefValue is { } raw)
                staged.Set(default, raw);
            staged.MarkInitialized();
            if (resetAttributes)
                owner.StoreRecreatedIndexedArray(name, staged);
            else
                owner.ReplaceValue(name, new IndexedSlot(staged));
        }

        internal void Commit() => _committed = true;

        /// <summary>Promotes a borrowed record without retaining the source batch.</summary>
        internal bool TryStoreBorrowedRecord(IndexedArrayIndex index, ShellValue value, EvaluationMemory memory) =>
            TryStoreRecord(index, value, memory, prepaidBytes: 0, savedInputBytes: SavedBytes);

        internal bool TryStoreConvertedRecord(IndexedArrayIndex index, ShellValue value, EvaluationMemory memory, long prepaidBytes) =>
            TryStoreRecord(index, value, memory, prepaidBytes, savedInputBytes: null);

        private bool TryStoreRecord(IndexedArrayIndex index, ShellValue value, EvaluationMemory memory,
            long prepaidBytes, long? savedInputBytes)
        {
            using var suppressGlobIgnore = _owner.SuppressGlobIgnoreRefresh(_name);
            if (_directoryStack is not { } stack || !_owner.IsDirectoryStackBinding(_name))
                return _owner.TrySetResolvedArrayElement(_name, index, value, memory, prepaidBytes, savedInputBytes,
                    replaceAssociative: false, initializesArrayNameref: false);

            if (!stack.ContainsSavedDirectory(index.Value))
                return true;
            var position = (int)index.Value;
            var previous = stack.GetDirectoryStackEntry(position);
            _directoryWrites ??= new Dictionary<object, EvaluationState.DirectoryStackEntry>(ReferenceEqualityComparer.Instance);
            _directoryWriteMemory ??= new MemoryCapacity(memory.Budget, 0);
            _directoryWriteMemory.PrepareDictionaryCapacity(_directoryWrites, bytesPerEntry: 64);
            memory.Charge(_directoryWriteMemory, previous.OwnedBytes);
            // The directory stack copies these bytes before publishing the entry.
            if (!_owner.TrySetResolvedArrayElement(_name, index, value, memory))
                return false;
            var current = stack.GetDirectoryStackEntry(position);
            _directoryWrites.Add(current.PathIdentity, previous);
            return true;
        }

        public void Dispose()
        {
            try
            {
                if (_committed)
                    return;
                if (_directoryWrites != null)
                    _directoryStack?.RestoreSavedDirectoryWrites(_directoryWrites);
                if (_previous != null)
                    _owner.StoreBinding(_name, _previous);
                else
                    _owner.ClearBinding(_name);
                if (_name.CachedText == "OPTIND")
                    _owner._getoptsCursor = _previousCursor;
            }
            finally { _directoryWriteMemory?.Dispose(); }
        }
    }

    /// <summary>Live typed lookup. Membership is read-only; value access can detach mutable storage.</summary>
    private sealed class BindingView<TSlot, TValue>(
        Variables owner, Func<Variables, TSlot, TValue> select, bool detachBorrowedValues)
        : IReadOnlyDictionary<BindingName, TValue> where TSlot : VariableSlot
    {
        public int Count => owner.EnumerateBindings().Count(entry => entry.Value is TSlot);
        public IEnumerable<BindingName> Keys => owner.EnumerateBindings().Where(entry => entry.Value is TSlot).Select(entry => entry.Key);
        public IEnumerable<TValue> Values => this.Select(entry => entry.Value);
        public TValue this[BindingName key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException();
        public bool ContainsKey(BindingName key) => owner.TryGetBinding(key, detachBorrowed: false, out var slot) && slot is TSlot;

        public bool TryGetValue(BindingName key, [MaybeNullWhen(false)] out TValue value)
        {
            if (owner.TryGetBinding<TSlot>(key, detachBorrowedValues, out var slot, out _) && slot is TSlot typed)
            {
                value = select(owner, typed);
                return true;
            }
            value = default;
            return false;
        }

        public IEnumerator<KeyValuePair<BindingName, TValue>> GetEnumerator()
        {
            if (owner._commandSource == null)
            {
                foreach (var entry in owner._bindings)
                    if (entry.Value is TSlot typed)
                        yield return new(entry.Key, select(owner, typed));
                yield break;
            }

            foreach (var entry in owner.EnumerateBindings())
                if (entry.Value is TSlot && TryGetValue(entry.Key, out var value))
                    yield return new(entry.Key, value);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Live attribute inspection; membership remains owned by each binding.</summary>
    private sealed class AttributeView(Variables owner, BindingAttributes attribute)
        : IReadOnlyCollection<BindingName>
    {
        public int Count => owner.EnumerateBindings().Count(entry => (entry.Value.Attributes & attribute) != 0);

        public IEnumerator<BindingName> GetEnumerator()
        {
            foreach (var entry in owner.EnumerateBindings())
                if ((entry.Value.Attributes & attribute) != 0)
                    yield return entry.Key;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
