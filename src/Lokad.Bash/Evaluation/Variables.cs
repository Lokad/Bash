using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Lokad.Bash.Commands;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

/// <summary>Whether a kind-only local declaration discards an existing scalar value.</summary>
internal enum ScalarArrayPromotion { RetainValue, DiscardValue }
internal enum LocalDeclarationResult { Declared, Invalid, Readonly, IncompatibleArrayKind }
internal enum NamerefAssignmentFailure { None, InvalidTarget, IndirectUnsetTarget }
internal enum ForAssignmentResult { Assigned, NeedsIntegerEvaluation, InvalidTarget, EmptyTarget, Readonly, IncompatibleAttributes }
internal enum BindingResolution { Referent, LastNameref, LastExpansionNameref }
internal readonly record struct VariableBinding(VariableReference Reference, Variables Owner)
{
    public BindingName Name => Reference.Name;
    public bool IsUnsetNameref => Reference.Kind == VariableReferenceKind.Name
        && Owner.IsUnsetNameref(Name);
    internal bool IsArrayNameref => Reference.Kind == VariableReferenceKind.Name && Owner.IsArrayNameref(Name);

    internal bool TryGetInvalidNameref(out ShellValue target)
    {
        target = ShellValue.Empty;
        return Reference.Kind == VariableReferenceKind.Name && Owner.TryGetInvalidNameref(Name, out target);
    }
}
internal readonly record struct VariableUnsetTarget(BindingName Name, bool RequiresSelector, BindingName ReadonlyName);

/// <summary>Declarations include attributes/unset names; assignment listings include assigned values only.</summary>
internal enum VariableDisplayStyle { Declaration, LocalDeclaration, DeclarationWithoutScalarValues, Assignment }

/// <summary>
/// Encapsulates shell variable state (scalars, arrays, namerefs, export/readonly flags, and positional parameters).
/// </summary>
public sealed partial class Variables
{
    private const int ValueHeaderBytes = 32;
    private const int ValueCapacityMultiplier = 2;
    private const int BindingOverheadBytes = 128;
    internal const int BindingNameSetEntryBytes = 40;
    // Four backing positions per selected name cover hash-table growth and replacement overlap.
    internal const int BindingNameSelectionBytes = 4 * BindingNameSetEntryBytes;
    private const int PositionalEntryBytes = 32;
    internal static readonly BindingName LastArgumentName = "_";
    internal static readonly BindingName GlobIgnoreName = "GLOBIGNORE";
    internal static readonly BindingName TraceDescriptorName = "BASH_XTRACEFD";
    private static readonly BindingName LineNumberName = "LINENO";
    private LineNumberSlot? _ownedLineNumber;
    internal static readonly BindingName BashCommandName = "BASH_COMMAND";
    private static readonly BindingName ArgumentZeroName = "BASH_ARGV0";
    private static readonly BindingName CurrentShellIdentityName = "BASHPID";
    private static readonly BindingName DirectoryStackName = "DIRSTACK";
    private IndexedArray? _directoryStack;
    private static readonly BindingName SubshellLevelName = "BASH_SUBSHELL";
    private static readonly ShellValue DefaultShellName = ShellValue.FromText("bash");

    /// <summary>Retains an assigned spelling even when it does not parse as a reference.</summary>
    private readonly record struct NamerefTarget(ShellValue? AssignedValue, VariableReference? Reference, BindingName? LiteralName)
    {
        public ShellValue Value => AssignedValue.GetValueOrDefault();
        public bool IsUnset => !AssignedValue.HasValue;
        public bool IsInvalid => AssignedValue.HasValue && !Reference.HasValue;
    }
    /// <summary>
    /// Holds the shell name used for $0 expansion.
    /// </summary>
    private ShellValue? _argumentZero;
    // A file reader's $0 names the script. The prompt keeps the shell invocation name.
    private ShellValue? _shellInvocationName;
    private long _ownedInvocationBytes;
    private int _bindingCapacity;
    private long _bindingBytes;
    private LocalBindings? _savedLocalBindings;
    private EvaluationState? _shellState;
    private bool _suppressGlobIgnoreRefresh;
    private EvaluationState? VisibleShellState => _shellState ?? _commandSource?.Variables.VisibleShellState;
    private bool AllexportEnabled => VisibleShellState?.HasOption(ShellOption.Allexport) == true;

    // Account bindings as a coarse owner. Shared values can be counted twice; no object identities
    // are registered. Callers keep saved bindings charged through restoration.
    internal static long EstimateValueBytes(ShellValue value) => EstimateValueBytes(value.Bytes.Length);

    internal static long EstimateValueBytes(int length) => length == 0 ? 0
        : ValueHeaderBytes + (long)ValueCapacityMultiplier * length;

    private static long EstimateBashCommandValues(ShellValue? stored, ShellValue? cachedExport) =>
        EstimateValueBytes(stored.GetValueOrDefault())
        + (cachedExport is { } cached && !cached.Bytes.Equals(stored.GetValueOrDefault().Bytes) ? EstimateValueBytes(cached) : 0);

    internal long EstimatedMemoryBytes
    {
        get
        {
            // The command source already owns borrowed positional/name/IFS bytes. Include it
            // for full child-snapshot admission, without charging that borrowed frame twice.
            var source = _commandSource?.Variables;
            var inherited = source == null
                ? checked(PositionalMemoryBytes + _ownedInvocationBytes)
                : checked(source.EstimatedMemoryBytes + EstimateInvocationMemory(source));
            var separators = source != null && ReferenceEquals(CachedFieldSeparators, source.CachedFieldSeparators)
                    ? 0 : CachedFieldSeparators.EstimatedMemoryBytes;
            return checked(_bindingBytes + inherited + separators + OwnedCallerMemoryBytes + _callerArgumentBytes
                + (long)BindingOverheadBytes * (_bindingCapacity - _bindings.Count));
        }
    }

    private long EstimateInvocationMemory(Variables? source)
    {
        var argumentZero = ArgumentZero;
        var bytes = source == null || !argumentZero.Bytes.Equals(source.ArgumentZero.Bytes)
            ? EstimateValueBytes(argumentZero) : 0;
        if (_shellInvocationName is { } shellName && !shellName.Bytes.Equals(DefaultShellName.Bytes)
            && !shellName.Bytes.Equals(argumentZero.Bytes)
            && (source == null || !shellName.Bytes.Equals(source.ShellName.Bytes)))
            bytes = checked(bytes + EstimateValueBytes(shellName));
        return bytes;
    }

    // Storage replacements and in-place value mutations each update the affected binding once.
    // Command boundaries read a constant-time total; arrays already cache their element estimates.
    internal BindingMemoryChange TrackBindingMemory(BindingName name) => new(this, name);

    internal long EstimateBindingBytes(BindingName name)
    {
        return TryGetBinding(name, detachBorrowed: false, out var slot) ? EstimateSlotBytes(name, slot) : 0;
    }

    private long EstimateOwnedBindingBytes(BindingName name) =>
        _bindings.TryGetValue(name, out var slot) ? EstimateSlotBytes(name, slot) : 0;

    private static long EstimateSlotBytes(BindingName name, VariableSlot slot)
    {
        var overhead = BindingOverheadBytes + (long)ValueCapacityMultiplier * name.ByteLength;
        return overhead + (slot switch
        {
            LineNumberSlot or SubshellLevelSlot => EstimateValueBytes(11),
            CurrentShellIdentitySlot or UnassignedSlot { RestoresShellIdentity: true } => EstimateValueBytes(19),
            ArgumentZeroSlot argumentZero => EstimateValueBytes(argumentZero.StoredListingValue.GetValueOrDefault()),
            ShellOptionsSlot => 0, // Borrow bytes outside the binding.
            IBashCommandSlot command => EstimateBashCommandValues(command.StoredValue, command.RetainedExport),
            ScalarSlot scalar => EstimateValueBytes(scalar.Value),
            IndexedSlot indexed => indexed.EstimatedStorageBytes,
            AssociativeSlot associative => associative.Value.EstimatedMemoryBytes,
            NamerefSlot reference => EstimateValueBytes(reference.Value.Value),
            _ => 0
        });
    }

    internal void InitializeLineNumber() => StoreBinding(LineNumberName, new LineNumberSlot(1));
    internal void InitializeBashCommand() => StoreBinding(BashCommandName, new BashCommandSlot(this, storedValue: null));

    internal void InitializeArgumentZero() => StoreBinding(ArgumentZeroName, new ArgumentZeroSlot(this));

    internal void InitializeCurrentShellIdentity() =>
        StoreBinding(CurrentShellIdentityName, new CurrentShellIdentitySlot(this), BindingAttributes.Integer);

    internal void InitializeSubshellLevel() => StoreBinding(SubshellLevelName, new SubshellLevelSlot(this));

    internal void InitializeShellOptions()
    {
        StoreBinding(ShellOptions.BashOptionsName, new ShellOptionsSlot(this, setOptions: false), BindingAttributes.Readonly);
        StoreBinding(ShellOptions.SetOptionsName, new ShellOptionsSlot(this, setOptions: true), BindingAttributes.Readonly);
    }

    internal void InitializeDirectoryStack(EvaluationState stack)
    {
        _directoryStack = new IndexedArray(stack);
        StoreBinding(DirectoryStackName, new IndexedSlot(_directoryStack));
    }

    internal void RebindShellState(EvaluationState state)
    {
        _shellState = state;
        _directoryStack?.RebindDirectoryStack(state);
    }

    /// <summary>Loads the exported value through startup without activating pathname filtering.</summary>
    internal void ImportGlobIgnore(ShellValue value)
    {
        var attributes = GetAssignmentAttributes(GlobIgnoreName) & ~BindingAttributes.ArrayNameref;
        StoreBinding(GlobIgnoreName, new ScalarSlot(value), attributes);
    }

    private void RefreshShellBinding(BindingName name, bool activatePrefix = false)
    {
        // Prepared prefixes and saved slots are detached from the shell's effective filter.
        if (name == GlobIgnoreName && !_suppressGlobIgnoreRefresh && _shellState is { } state)
            state.RefreshGlobIgnore(TryGetExpansionValue(name, out var value) ? value : null, activatePrefix);
        else if (name == TraceDescriptorName && _shellState is { } traceState)
            traceState.PendingTraceDescriptor = TryGetExpansionValue(name, out var descriptor) ? descriptor : ShellValue.Empty;
        else if (name == GetoptsDiagnosticsName)
            RefreshGetoptsDiagnostics();
    }

    /// <summary>Allows a storage-only update without publishing a special-variable assignment.</summary>
    internal GlobIgnoreRefreshScope SuppressGlobIgnoreRefresh(BindingName name)
    {
        if (name != GlobIgnoreName || _suppressGlobIgnoreRefresh)
            return default;
        _suppressGlobIgnoreRefresh = true;
        return new(this);
    }

    internal readonly struct GlobIgnoreRefreshScope(Variables owner) : IDisposable
    {
        private readonly Variables? _owner = owner;

        public void Dispose()
        {
            if (_owner != null)
                _owner._suppressGlobIgnoreRefresh = false;
        }
    }

    internal bool IsShellOptionBinding(BindingName name) =>
        (name == ShellOptions.BashOptionsName || name == ShellOptions.SetOptionsName)
        && TryGetBinding(name, detachBorrowed: false, out var slot) && slot is ShellOptionsSlot;

    internal bool IsDirectoryStackBinding(BindingName name) =>
        TryGetBinding(name, detachBorrowed: false, out var slot) && slot is IndexedSlot { Value.DirectoryStack: not null };

    internal bool UsesDirectShellStateAssignment(BindingName name) => IsShellStateName(name)
        && TryGetBinding(name, detachBorrowed: false, out var slot) && UsesDirectShellStateAssignment(slot);

    private static bool UsesDirectShellStateAssignment(VariableSlot? slot) =>
        slot is ShellStateSlot and not BashCommandSlot or UnassignedSlot { RestoresShellIdentity: true };

    private static bool IsShellStateName(BindingName name) => name == ArgumentZeroName || name == SubshellLevelName
        || name == BashCommandName || name == CurrentShellIdentityName;

    internal bool IsDynamicArgumentZero(BindingName name) => name == ArgumentZeroName
        && TryGetBinding(name, detachBorrowed: false, out var slot) && slot is ArgumentZeroSlot;

    internal LineNumberScope EnterLineNumber(int line)
    {
        if (FindLineNumber(detachBorrowed: true) is { } dynamic)
        {
            var previous = dynamic.Line;
            dynamic.Line = line;
            return new LineNumberScope(this, previous);
        }
        return default;
    }

    /// <summary>Regenerates the stored exported line before a child inherits the active shell environment.</summary>
    internal void RefreshExportedLineNumber(int line)
    {
        if (VisibleShellState is { } state && FindExportedLineNumber() is { } slot)
            slot.RefreshExport(state.ExportEnvironmentRevision, line == 0 ? slot.Line : line);
    }

    internal bool HasPendingLineNumberExport => VisibleShellState is { } state
        && FindExportedLineNumber() is { } slot && !slot.IsExportCurrent(state.ExportEnvironmentRevision);

    private LineNumberSlot? FindLineNumber(bool detachBorrowed)
    {
        if (_commandSource == null)
            return _ownedLineNumber;
        return TryGetBinding(LineNumberName, detachBorrowed, out var slot) ? slot as LineNumberSlot : null;
    }

    private LineNumberSlot? FindExportedLineNumber() =>
        FindLineNumber(detachBorrowed: false) is { } slot && (slot.Attributes & BindingAttributes.Exported) != 0
            ? slot : null;

    internal readonly struct LineNumberScope(Variables? owner, int previous) : IDisposable
    {
        public void Dispose()
        {
            if (owner?.FindLineNumber(detachBorrowed: true) is { } dynamic)
                dynamic.Line = previous;
        }
    }

    internal readonly struct BindingMemoryChange(Variables owner, BindingName name) : IDisposable
    {
        private readonly long _before = owner.EstimateOwnedBindingBytes(name);
        public void Dispose() => owner.UpdateBindingMemory(_before, owner.EstimateOwnedBindingBytes(name));
    }

    private void UpdateBindingMemory(long previous, long current)
    {
        _bindingBytes = checked(_bindingBytes + current - previous);
        _savedLocalBindings?.RefreshSavedMemory();
    }

    // Temporary binding stores often need only direct lookups and transfers.
    private BindingView<ScalarSlot, ShellValue>? _scalarView;
    private BindingView<IndexedSlot, IndexedArray>? _indexedView;
    private BindingView<AssociativeSlot, AssociativeArray>? _associativeView;
    private BindingView<NamerefSlot, NamerefTarget>? _namerefView;
    private ExportedNameView? _exportedView;
    private AttributeView? _readonlyView;

    internal IReadOnlyDictionary<BindingName, ShellValue> Scalars => _scalarView ??=
        new(this, static (owner, slot) => owner.ReadScalarValue(slot), detachBorrowedValues: true);
    internal IReadOnlyDictionary<BindingName, IndexedArray> IndexedArrays => _indexedView ??=
        new(this, static (_, slot) => slot.Value, detachBorrowedValues: true);
    internal IReadOnlyDictionary<BindingName, AssociativeArray> AssociativeArrays => _associativeView ??=
        new(this, static (_, slot) => slot.Value, detachBorrowedValues: true);
    private IReadOnlyDictionary<BindingName, NamerefTarget> NamerefTargets => _namerefView ??=
        new(this, static (_, slot) => slot.Value, detachBorrowedValues: false);
    internal IReadOnlyDictionary<BindingName, ShellValue> Namerefs =>
        NamerefTargets.ToDictionary(entry => entry.Key, entry => entry.Value.Value);
    internal IEnumerable<BindingName> AssignedNames
    {
        get
        {
            foreach (var (name, slot) in EnumerateBindings())
                if (IsAssigned(slot))
                    yield return name;
        }
    }

    internal bool HasBinding(BindingName name) =>
        TryGetBinding(name, detachBorrowed: false, out var slot) && slot is not AttributeSlot;

    /// <summary>Classifies a visible value without reading it or detaching its storage.</summary>
    internal (bool Exists, bool IsArray) ClassifyExpansionBinding(BindingName name) =>
        TryGetBinding(name, detachBorrowed: false, out var slot) && slot is not AttributeSlot
            ? (true, slot is IndexedSlot or AssociativeSlot)
            : default;

    /// <summary>Checks for a visible declaration or value without detaching borrowed storage.</summary>
    internal bool HasBindingOrAttributes(BindingName name) => TryGetBinding(name, detachBorrowed: false, out _);

    internal bool IsUnassignedScalar(BindingName name) =>
        TryGetBinding(name, out var slot) && slot is UnassignedSlot;

    /// <summary>Checks the binding's own attribute, without following a nameref.</summary>
    internal bool IsReadonlyBinding(BindingName name) => HasAttribute(name, BindingAttributes.Readonly);

    internal bool IsIntegerBinding(BindingName name) => HasAttribute(name, BindingAttributes.Integer);

    internal void SetIntegerBinding(BindingName name, bool enabled) =>
        SetAttribute(name, BindingAttributes.Integer, enabled);

    internal bool TryDeclareName(BindingName name)
    {
        if (!name.IsIdentifier)
            return false;
        RefreshBashCommandBinding(name);
        RefreshListingScalar(name);
        DeclareUnassigned(name, AllexportEnabled ? BindingAttributes.Exported : BindingAttributes.None);
        return true;
    }

    internal IReadOnlyCollection<BindingName> ExportedNames => _exportedView ??= new(this);
    internal IReadOnlyCollection<BindingName> ReadonlyNames => _readonlyView ??= new(this, BindingAttributes.Readonly);
    internal ShellValue ArgumentZero
    {
        get => _argumentZero ?? ShellValue.Empty;
        set
        {
            _argumentZero = value;
            _shellInvocationName = value;
            _ownedInvocationBytes = EstimateValueBytes(value);
            _savedLocalBindings?.RefreshSavedMemory();
        }
    }

    // Diagnostics can distinguish an unnamed reader from an explicitly empty $0.
    internal ShellValue? AssignedArgumentZero => _argumentZero;

    internal ShellValue ShellName => _shellInvocationName ?? DefaultShellName;

    internal void SetShellInvocationName(string name)
    {
        _shellInvocationName = name == "bash" ? null : ShellValue.FromText(name);
        _ownedInvocationBytes = EstimateInvocationMemory(source: null);
    }

    internal int SubshellLevel { get; set; }

    internal void EnterSubshell() => SubshellLevel = unchecked(SubshellLevel + 1);

    /// <summary>Immutable snapshot of the last resolved IFS; completed membership belongs to this variable owner.</summary>
    private FieldSeparators _fieldSeparators = FieldSeparators.Default;
    private bool _deferFieldSeparators;
    private (FieldSeparators? SplittingOverride, ShellValue First)? _indexedIfs;

    internal FieldSeparators? DeferredFieldSeparators => _deferFieldSeparators ? _fieldSeparators : null;
    internal FieldSeparators? IndexedFieldSplittingOverride => _indexedIfs?.SplittingOverride;

    internal void UseVisibleFieldSeparators()
    {
        _deferFieldSeparators = false;
        RefreshIndexedFieldSeparators();
    }

    private void UpdateFieldSeparatorBinding(BindingName name)
    {
        if (name == FieldSeparators.Name)
            UseVisibleFieldSeparators();
    }

    internal void RefreshIndexedFieldSeparators()
    {
        _indexedIfs = GetFieldSeparatorSlot(out _, out _) is IndexedSlot indexed
            ? (null, FieldSeparators.ProjectIndex(indexed.Value.MaxIndex ?? -1, firstOnly: true))
            : null;
    }

    internal bool TryGetFieldSeparatorValue(out ShellValue value, out long? indexedMaximum)
    {
        value = ShellValue.Empty;
        indexedMaximum = null;
        switch (GetFieldSeparatorSlot(out var name, out var borrow))
        {
            case ScalarSlot scalar:
                return TryReadScalarSlot(name, scalar, borrow != null, out value);
            case IndexedSlot indexed:
                indexedMaximum = indexed.Value.MaxIndex ?? -1;
                return true;
            default:
                return false;
        }
    }

    private VariableSlot? GetFieldSeparatorSlot(out BindingName name, out CommandSource? borrow)
    {
        borrow = null;
        return TryResolveWholeName(FieldSeparators.Name, out name) && !name.IsEmpty
            && TryGetBinding(name, detachBorrowed: false, out var slot, out borrow) ? slot : null;
    }

    internal ShellValue FirstFieldJoin(FieldSeparators separators)
    {
        if (separators.UsesIndexedBinding && _indexedIfs is { } indexed)
            return indexed.First;
        return separators.IsEmpty ? ShellValue.Empty : separators.First;
    }

    private void ReplaceIndexedPreservingFieldJoin(BindingName name, IndexedArray array)
    {
        var selected = _indexedIfs;
        if (name == FieldSeparators.Name && selected == null)
        {
            // The write retains default splitting when there was no IFS binding to replace.
            var splitting = GetFieldSeparatorSlot(out _, out _) == null ? FieldSeparators.Default : FieldSeparators.SuppressedIndexed;
            var separators = FieldSeparators.FromVariables(this);
            selected = (splitting, separators.IsEmpty ? ShellValue.Empty : separators.CompactFirst);
        }
        ReplaceValue(name, new IndexedSlot(array));
        if (name == FieldSeparators.Name)
            _indexedIfs = selected;
    }

    internal FieldSeparators CachedFieldSeparators
    {
        get => _fieldSeparators;
        set
        {
            _fieldSeparators = value;
            _savedLocalBindings?.RefreshSavedMemory();
        }
    }

    private Variables()
    {
        _positionalView = new PositionalParametersView(this);
    }

    /// <summary>Creates empty variable state.</summary>
    public static Variables CreateEmpty() => new();

    /// <summary>Copies initial bindings and positional values into owned state.</summary>
    public static Variables CreateInitial(
        IReadOnlyDictionary<BindingName, ShellValue> scalars,
        IReadOnlyList<ShellValue> positionalParameters)
    {
        var variables = new Variables();
        foreach (var entry in scalars)
            variables.StoreBinding(entry.Key, new ScalarSlot(entry.Value));
        variables.RefreshGetoptsDiagnostics();
        variables.ReplacePositionalParameters(positionalParameters);
        return variables;
    }

    /// <summary>
    /// Copies bindings and collection ownership, sharing immutable value bytes.
    /// Use a clone when evaluation must observe or perform writes that should not affect the caller scope.
    /// Used for child evaluation and explicit snapshots. Prefix preparation detaches reached bindings instead.
    /// Caller-side expansion effects are handled by ScopedEvaluation, not inferred from clone differences.
    /// </summary>
    public Variables Clone() => Clone(shellOwner: null);

    private Variables Clone(Variables? shellOwner) => Clone(shellOwner, directoryStack: null);

    internal Variables CloneForShell(EvaluationState directoryStack) => Clone(shellOwner: null, directoryStack);

    private Variables Clone(Variables? shellOwner, EvaluationState? directoryStack)
    {
        var callerFrameOwner = FindCallerFrameOwner();
        var callerArgumentOwner = FindCallerArgumentOwner();
        var clone = new Variables
        {
            _shellState = VisibleShellState,
            _directoryStack = directoryStack == null ? null : new IndexedArray(directoryStack),
            _callerFrames = callerFrameOwner?._callerFrames is { Count: > 0 } frames ? new List<CallerEntry>(frames) : null,
            _callerLineBytes = callerFrameOwner?._callerLineBytes ?? 0,
            _callerFunctionDepth = callerFrameOwner?._callerFunctionDepth ?? 0,
            _keepCallerNamesVisible = callerFrameOwner?._keepCallerNamesVisible ?? false,
            _callerArguments = callerArgumentOwner?._callerArguments,
            _callerArgumentBytes = callerArgumentOwner?._callerArgumentBytes ?? 0,
            UsesBashCallerOutput = UsesBashCallerOutput
        };
        clone.CachedFieldSeparators = CachedFieldSeparators;
        foreach (var entry in EnumerateBindings())
            clone.StoreBinding(entry.Key, entry.Value.Clone(shellOwner ?? clone));
        clone._indexedIfs = _indexedIfs;
        clone._deferFieldSeparators = _deferFieldSeparators;
        clone._positional = _positional.CopyActiveValues();
        clone._argumentZero = _argumentZero;
        clone._shellInvocationName = _shellInvocationName;
        clone._ownedInvocationBytes = _ownedInvocationBytes;
        clone.SubshellLevel = SubshellLevel;
        clone._getoptsCursor = _getoptsCursor;
        clone._getoptsDiagnosticsEnabled = _getoptsDiagnosticsEnabled;

        return clone;
    }

    /// <summary>
    /// Installs prepared prefixes for an in-process command, restoring only those bindings on exit.
    /// Other writes go directly to the caller; no whole-store snapshot or value comparison is needed.
    /// </summary>
    internal sealed class CommandBindings : IDisposable
    {
        private static readonly HashSet<BindingName> EmptyPrefixes = [];

        private readonly Variables _owner;
        private readonly PreparedPrefixNames? _preparedPrefixes;
        private HashSet<BindingName> _prefixes;
        private bool _ownsPrefixNames;
        private readonly Variables _saved;
        private Variables? _retained;
        private (BindingName Name, ScalarSlot? Slot) _retainedScalar;
        private HashSet<BindingName>? _retainedNames;
        private (BindingName Name, GetoptsCursor Entry)? _functionGetoptsPrefix;
        private long _retainedCopyCapacity;

        /// <remarks>The prepared prefix names remain stable until this invocation finishes.</remarks>
        public CommandBindings(Variables owner, Variables prepared, HashSet<BindingName> prefixes,
            bool suppressTemporaryLookup, EvaluationMemory memory, CancellationToken cancellationToken)
        {
            // The originals remain live when subsequent commands account only for the
            // visible store. Admit the saved store and space for a later membership copy.
            var bytes = checked(384 + (long)BindingOverheadBytes * prefixes.Count
                + (prefixes.Count > 1 ? PrefixSetBytes(prefixes) : 0));
            foreach (var name in prefixes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The saved store receives owned slots. Detach before any prefix is installed.
                owner.RefreshDirectoryStackListing(name);
                if (owner.TryGetBinding(name, out var slot))
                    bytes = checked(bytes + EstimateSlotBytes(name, slot));
            }
            memory.Charge(bytes);
            cancellationToken.ThrowIfCancellationRequested();

            _owner = owner;
            _preparedPrefixes = prefixes as PreparedPrefixNames;
            _prefixes = prefixes;
            _saved = new Variables();
            var deferFieldSeparators = suppressTemporaryLookup && prefixes.Contains(FieldSeparators.Name);
            var indexedIfs = owner._indexedIfs;
            if (deferFieldSeparators)
                _ = FieldSeparators.FromVisibleBinding(owner);
            foreach (var name in prefixes)
                InstallPreparedBinding(prepared, name, saveOriginal: true);
            if (deferFieldSeparators)
            {
                owner._deferFieldSeparators = true;
                owner._indexedIfs = indexedIfs;
            }
        }

        private CommandBindings(Variables owner, CommandBindings source)
        {
            _owner = owner;
            _prefixes = new HashSet<BindingName>(source._prefixes);
            _ownsPrefixNames = true;
            _saved = source._saved.Clone(shellOwner: owner);
            _functionGetoptsPrefix = source._functionGetoptsPrefix;
        }

        /// <summary>Saves the caller slots behind the cloned assignment-prefix view.</summary>
        internal CommandBindings(Variables owner, Variables caller, IReadOnlySet<BindingName> names,
            EvaluationMemory memory, CancellationToken cancellationToken)
        {
            memory.Charge(384);
            _owner = owner;
            _prefixes = [];
            _ownsPrefixNames = true;
            _saved = new Variables();
            AddCapturedBindings(caller, names, memory, cancellationToken);
        }

        /// <summary>Combines inherited and newly prepared prefixes in one child environment.</summary>
        internal void AddCapturedBindings(Variables caller, IReadOnlySet<BindingName> names,
            EvaluationMemory memory, CancellationToken cancellationToken)
        {
            foreach (var name in names)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (AdmitCaptureBinding(caller, name, memory))
                    _saved.CopyBindingFrom(caller, name, borrowedCopyAdmitted: true, shellOwner: _owner);
                _owner.SetAttribute(name, BindingAttributes.Temporary, true);
            }
        }

        internal void InstallCaptureCommandBindings(Variables prepared, IReadOnlySet<BindingName> names,
            EvaluationMemory memory, CancellationToken cancellationToken)
        {
            foreach (var name in names)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_prefixes.Contains(name))
                    _owner.RefreshDirectoryStackListing(name);
                var saveOriginal = AdmitCaptureBinding(_owner, name, memory);
                InstallPreparedBinding(prepared, name, saveOriginal);
            }
        }

        private bool AdmitCaptureBinding(Variables source, BindingName name, EvaluationMemory memory)
        {
            if (_prefixes.Contains(name))
                return false;
            memory.Charge(checked(BindingOverheadBytes + source.EstimateBindingBytes(name)));
            memory.Workspace.PrepareSetCapacity(_prefixes, name, BindingNameSetEntryBytes);
            _prefixes.Add(name);
            return true;
        }

        private void InstallPreparedBinding(Variables prepared, BindingName name, bool saveOriginal)
        {
            var savedCursor = _owner._getoptsCursor;
            if (saveOriginal)
                _saved.TransferBindingFrom(_owner, name);
            // These metadata bindings refresh in a specific order during installation.
            var markOnTransfer = name != FieldSeparators.Name && name != GetoptsDiagnosticsName;
            var transferred = _owner.TransferBindingFrom(prepared, name,
                markOnTransfer ? BindingAttributes.Temporary : BindingAttributes.None);
            if (name.CachedText == "OPTIND")
            {
                if (saveOriginal)
                    _saved._getoptsCursor = savedCursor;
                _owner._getoptsCursor = prepared._getoptsCursor;
            }
            else if (name == GetoptsDiagnosticsName)
                _owner.RefreshGetoptsDiagnostics();
            if (!markOnTransfer || !transferred)
                _owner.SetAttribute(name, BindingAttributes.Temporary, true);
        }

        public bool Contains(BindingName name) => _prefixes.Contains(name);
        internal void ActivateGlobIgnorePrefix()
        {
            if (Contains(GlobIgnoreName))
                _owner.RefreshShellBinding(GlobIgnoreName, activatePrefix: true);
        }
        internal bool RetainsBinding(BindingName name) =>
            GetRetainedScalar(name) != null || _retainedNames?.Contains(name) == true;

        private ScalarSlot? GetRetainedScalar(BindingName name) =>
            _retainedScalar.Slot is { } scalar && _retainedScalar.Name == name ? scalar : null;

        private Variables Retained
        {
            get
            {
                var retained = _retained ??= new();
                if (_retainedScalar.Slot is { } scalar)
                {
                    // A later operation needs a mutable variable view. The staged slot already has admission.
                    var name = _retainedScalar.Name;
                    retained.ReplaceValue(name, scalar, previous: null);
                    MarkRetainedBinding(name);
                    _retainedScalar = default;
                }
                return retained;
            }
        }
        private void MarkRetainedBinding(BindingName name) => (_retainedNames ??= new()).Add(name);
        internal Variables SavedVariables => _saved;
        internal IReadOnlySet<BindingName> PrefixNames => _prefixes;
        internal Variables SelectCallerOwner(BindingName name) => Contains(name) ? _saved : _owner;

        internal bool TryResolveSavedArrayNameref(BindingName name, out VariableBinding binding)
        {
            binding = default;
            return Contains(name) && _saved.TryResolveBinding(name, SelectCallerOwner, out binding) && binding.IsArrayNameref;
        }

        internal long ForkMemoryBytes => checked(384 + _saved.EstimatedMemoryBytes + PrefixSetBytes(_prefixes));
        internal CommandBindings Fork(Variables owner) => new(owner, this);

        internal void CaptureFunctionEntryGetoptsCursor(GetoptsCursor cursor)
        {
            BindingName index = "OPTIND";
            if (_prefixes.Contains(index)
                || (_owner.HasNamerefAttribute(index)
                    && _owner.TryResolveWholeName(index, out index) && _prefixes.Contains(index)))
                _functionGetoptsPrefix = (index, cursor);
        }

        private static long PrefixSetBytes(HashSet<BindingName> names) => names.Count == 0 ? 0
            : 64L + (long)BindingNameSetEntryBytes * names.EnsureCapacity(0);

        /// <summary>Exposes a selected binding and ends this prefix's restoration responsibility.</summary>
        internal void ExposeBinding(BindingName name, Variables visible)
        {
            if (!_prefixes.Contains(name))
                return;
            if (!_ownsPrefixNames && _prefixes.Count > 1)
            {
                _prefixes = new HashSet<BindingName>(_prefixes);
                _ownsPrefixNames = true;
            }
            if (ReferenceEquals(visible, _saved))
                _owner.TransferBindingFrom(_saved, name);
            else
            {
                if (!ReferenceEquals(_owner, visible))
                    _owner.CopyBindingFrom(visible, name);
                _saved.ClearBinding(name);
            }
            _owner.RefreshShellBinding(name);
            if (name == TraceDescriptorName && _preparedPrefixes is { } prepared)
                prepared.TraceDescriptorExposed = true;
            if (_ownsPrefixNames)
                _prefixes.Remove(name);
            else
                _prefixes = EmptyPrefixes;
            if (GetRetainedScalar(name) != null)
                _retainedScalar = default;
            _retained?.ClearBinding(name);
            _retainedNames?.Remove(name);
        }

        /// <summary>Publishes an arithmetic output to its selected binding across command prefixes.</summary>
        public bool TryApplyOutputAssignment(
            VariableReference reference, BindingName authoredName, ShellValue value, EvaluationMemory memory, CancellationToken cancellationToken)
        {
            var element = reference.Kind != VariableReferenceKind.Name
                || _owner.GetArrayMetadata(reference.Name) is { Kind: ArrayKind.Indexed };
            var destination = SelectOutputVariables(reference.Name, memory, cancellationToken, element);
            if (!destination.TryApplyArithmeticAssignment(reference, value, memory))
                return false;
            if (!element && _owner.AllexportEnabled && destination.GetArrayMetadata(reference.Name) == null)
                destination.ExportAssignedBinding(reference.Name);
            if (ReferenceEquals(destination, _owner))
                return true;

            // An authored scalar prefix observes its own output in later arithmetic operands.
            if (!element && authoredName == reference.Name && !_owner.TryApplyArithmeticAssignment(reference, value, memory))
                return false;

            MarkRetainedBinding(reference.Name);
            return true;
        }

        internal bool CanRetainOutput(BindingName name) => _prefixes.Contains(name) && !_saved.NamerefTargets.ContainsKey(name);

        /// <summary>Updates an ordinary whole-name output at its existing assignment owner.</summary>
        internal bool TryReplaceOwnedScalarOutput(Variables owner, BindingName name, ShellValue value,
            EvaluationMemory memory, CancellationToken cancellationToken, bool export)
        {
            if (!ReferenceEquals(owner, _owner))
                return false;
            if (!Contains(name))
                return owner.TryReplaceOwnedScalar(name, value, memory, export);

            // Both the active spelling and its saved binding must resolve directly to writable scalars.
            if (owner.SelectOwnedWritableScalar(name) == null || _saved.SelectOwnedWritableScalar(name) is not { } saved)
                return false;
            if (RetainsBinding(name))
                return Retained.TryReplaceOwnedScalar(name, value, memory, export);

            cancellationToken.ThrowIfCancellationRequested();
            // OPTIND stages its assignment together with the saved getopts cursor.
            var retained = _retained == null && _retainedScalar.Slot == null && name.CachedText != "OPTIND"
                ? null : Retained;
            AdmitRetainedBindingCopy(retained, name, saved, memory, cancellationToken);
            value = ConvertAssignmentCase(saved.Attributes, value, memory);
            var written = new ScalarSlot(value)
            {
                Attributes = saved.Attributes | (export ? BindingAttributes.Exported : BindingAttributes.None)
            };
            if (retained == null)
            {
                _retainedScalar = (name, written);
                return true;
            }
            if (name.CachedText == "OPTIND")
                retained._getoptsCursor = _saved._getoptsCursor;
            retained.ReplaceValue(name, written, previous: null);
            MarkRetainedBinding(name);
            return true;
        }

        /// <summary>Direct outputs select the caller's saved kind; indirect outputs keep the active binding.</summary>
        internal Variables SelectOutputVariables(BindingName name, EvaluationMemory memory, CancellationToken cancellationToken) =>
            SelectOutputVariables(name, memory, cancellationToken, element: false);

        internal Variables SelectOutputVariables(BindingName name, EvaluationMemory memory, CancellationToken cancellationToken,
            bool element)
        {
            if (!CanRetainOutput(name))
                return _owner;
            if (!RetainsBinding(name))
            {
                if (element && !_saved.HasBindingOrAttributes(name))
                    return _owner;
                StageSavedBinding(name, memory, cancellationToken);
            }
            return Retained;
        }

        internal void CompleteOutput(BindingName name, Variables destination)
        {
            if (ReferenceEquals(destination, _retained))
                MarkRetainedBinding(name);
        }

        /// <summary>Selects storage for one selector write, preserving prior outputs and untouched caller elements.</summary>
        internal Variables? RetainSelectorBinding(BindingName name, EvaluationMemory memory, CancellationToken cancellationToken)
        {
            if (!_prefixes.Contains(name))
                return null;
            if (!RetainsBinding(name))
            {
                StageSavedBinding(name, memory, cancellationToken);
                MarkRetainedBinding(name);
            }
            return Retained;
        }

        /// <summary>Retains an explicit builtin write even when its target was a temporary prefix.</summary>
        public void Retain(BindingName name, EvaluationMemory memory, CancellationToken cancellationToken)
        {
            if (!TrySelectName(name, out var source) || !_owner.TryResolveWholeName(source, out var resolved))
                return;

            // An ordinary binding keeps its already selected identity.
            if (resolved == source || TrySelectName(resolved, out resolved))
                RetainBinding(resolved, memory, cancellationToken);

            bool TrySelectName(BindingName spelling, out BindingName selected)
            {
                selected = spelling;
                if (spelling.IsIdentifier)
                    return true;
                if (spelling.IsEmpty)
                    return false;

                // Literal local names can include a selector. Keep the byte parser for that spelling.
                memory.Charge(checked(4L * spelling.ByteLength));
                if (!VariableReference.TryParse(ShellSource.FromBytes(spelling.ToValue().Bytes), memory, out var reference))
                    return false;
                selected = reference.Name;
                return true;
            }
        }

        /// <summary>Captures a promoted binding before function-local restoration can replace it.</summary>
        public void RetainBinding(BindingName name, EvaluationMemory memory, CancellationToken cancellationToken) =>
            RetainBinding(name, memory, cancellationToken, BindingAttributes.None);

        public void RetainBinding(BindingName name, EvaluationMemory memory, CancellationToken cancellationToken,
            BindingAttributes assignmentAttributes)
        {
            if (!_prefixes.Contains(name))
                return;

            // The value lookup detaches a reached borrowed slot before either retention route.
            var selected = _owner.TryGetBinding(name, out var slot) ? slot : null;
            if (selected is ScalarSlot scalar)
                RetainScalarBinding(name, _owner.ReadScalarValue(scalar), memory, cancellationToken, assignmentAttributes);
            else
            {
                StageRetainedBinding(_owner, name, selected, memory, cancellationToken);
                MarkRetainedBinding(name);
            }
        }

        /// <summary>Stages a prepared value for an already selected scalar prefix, preserving a saved array's kind.</summary>
        internal void RetainScalarBinding(BindingName name, ShellValue value, EvaluationMemory memory,
            CancellationToken cancellationToken, BindingAttributes assignmentAttributes)
        {
            var retained = Retained;
            var previousCursor = retained._getoptsCursor;
            retained.TryGetBinding(name, out var previous);
            StageSavedBinding(name, memory, cancellationToken);
            try
            {
                retained.UpdateBindingAttributes(name, assignmentAttributes, BindingAttributes.None);
                retained.SetResolvedValuePreservingArray(name, value, memory);
            }
            catch (MemoryBudgetExceededException)
            {
                // The staged replacement was never selected. Preserve an earlier output.
                if (previous != null)
                    retained.StoreBinding(name, previous);
                else
                    retained.ClearBinding(name);
                retained._getoptsCursor = previousCursor;
                throw;
            }
            retained.SetAttribute(name, BindingAttributes.Readonly, _owner.IsReadonlyBinding(name));
            retained.SetExported(name, _owner.IsExported(name));
            MarkRetainedBinding(name);
        }

        private void StageSavedBinding(BindingName name, EvaluationMemory memory, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var selected = _saved.TryGetBinding(name, detachBorrowed: false, out var slot) ? slot : null;
            StageRetainedBinding(_saved, name, selected, memory, cancellationToken);
        }

        private void StageRetainedBinding(Variables source, BindingName name, VariableSlot? slot,
            EvaluationMemory memory, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var retained = Retained;
            AdmitRetainedBindingCopy(retained, name, slot, memory, cancellationToken);
            retained.CopySelectedBindingFrom(source, name, slot, borrow: null, borrowedCopyAdmitted: true, shellOwner: null);
        }

        private void AdmitRetainedBindingCopy(Variables? retained, BindingName name, VariableSlot? slot,
            EvaluationMemory memory, CancellationToken cancellationToken)
        {
            // The surrounding command owns this store and the overlapping replacement.
            // Reuse admitted capacity when a later write stages a binding of the same size.
            var copyBytes = slot == null ? 0 : EstimateSlotBytes(name, slot);
            var currentBytes = retained?.EstimatedMemoryBytes ?? FieldSeparators.Default.EstimatedMemoryBytes;
            var required = checked(currentBytes + copyBytes + BindingNameSetEntryBytes);
            if (required > _retainedCopyCapacity)
            {
                memory.Charge(required - _retainedCopyCapacity);
                _retainedCopyCapacity = required;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        public void Dispose()
        {
            var refreshGlobIgnore = Contains(GlobIgnoreName);
            var refreshGetoptsDiagnostics = Contains(GetoptsDiagnosticsName);
            foreach (var name in _prefixes)
            {
                var cursor = _owner._getoptsCursor;
                // Pending users have settled. The selected store can give its slot back to the caller.
                if (GetRetainedScalar(name) is { } scalar)
                {
                    var attributes = _saved.IsTemporaryBinding(name) ? scalar.Attributes | BindingAttributes.Temporary
                        : scalar.Attributes & ~BindingAttributes.Temporary;
                    _owner.StoreBinding(name, scalar, attributes);
                    _saved.ClearBinding(name);
                }
                else
                {
                    var retained = _retainedNames?.Contains(name) == true ? Retained : null;
                    retained?.SetAttribute(name, BindingAttributes.Temporary, _saved.IsTemporaryBinding(name));
                    _owner.TransferBindingFrom(retained ?? _saved, name);
                    (retained == null ? _retained : _saved)?.ClearBinding(name);
                }
                // Functions restore their entry cursor. Simple commands keep the reached bundle
                // and reselect its index from the restored binding.
                if (_functionGetoptsPrefix is { } getopts && name == getopts.Name)
                    _owner._getoptsCursor = getopts.Entry;
                else if (name.CachedText == "OPTIND")
                    _owner._getoptsCursor = cursor.InvalidateIndex();
            }
            _prefixes = EmptyPrefixes;
            _retainedScalar = default;
            _retainedNames?.Clear();
            if (refreshGlobIgnore)
                _owner.RefreshShellBinding(GlobIgnoreName);
            if (refreshGetoptsDiagnostics)
                _owner.RefreshGetoptsDiagnostics();
        }
    }

    /// <summary>
    /// Tracks local declaration identity and the function or temporary command scope that owns it.
    /// </summary>
    internal sealed class LocalBindings
    {
        private readonly Variables _owner;
        private readonly LocalBindings? _parent;
        // Borrow live prefix ownership so an exposed caller no longer supplies prefix exports.
        private readonly CommandBindings? _prefixes;
        private readonly GetoptsCursor _entryGetoptsCursor;
        private readonly HashSet<BindingName> _names = new();
        private Variables? _saved;
        private readonly HashSet<BindingName> _unsetNames = new();
        private readonly HashSet<BindingName> _declaredPrefixes = new();
        private readonly HashSet<BindingName> _promotedPrefixes = new();
        private long _trackedSavedBytes;

        public LocalBindings(Variables owner, LocalBindings? parent, CommandBindings? prefixes)
            : this(owner, parent, prefixes, parent == null ? owner.GetoptsPosition : default)
        {
            if (parent == null)
                prefixes?.CaptureFunctionEntryGetoptsCursor(_entryGetoptsCursor);
        }

        private LocalBindings(Variables owner, LocalBindings? parent, CommandBindings? prefixes,
            GetoptsCursor entryGetoptsCursor)
        {
            _owner = owner;
            _parent = parent;
            _prefixes = prefixes;
            _entryGetoptsCursor = entryGetoptsCursor;
        }

        internal EvaluationMemory.SavedLocalMemory? SavedMemoryTracker { get; private set; }

        private Variables Saved => _saved ??= new Variables
        {
            _savedLocalBindings = SavedMemoryTracker == null ? null : this
        };

        internal void TrackSavedMemory(EvaluationMemory.SavedLocalMemory tracker)
        {
            SavedMemoryTracker = tracker;
            if (_saved is { } saved)
                saved._savedLocalBindings = this;
            RefreshSavedMemory();
        }

        internal void RefreshSavedMemory()
        {
            if (SavedMemoryTracker is not { } tracker)
                return;
            var currentBytes = SavedMemoryBytes;
            tracker.Bytes = checked(tracker.Bytes + (currentBytes - _trackedSavedBytes));
            _trackedSavedBytes = currentBytes;
        }

        internal void RetireSavedMemory()
        {
            if (SavedMemoryTracker is not { } tracker)
                return;
            tracker.Bytes -= _trackedSavedBytes;
            _trackedSavedBytes = 0;
            if (_saved is { } saved)
                saved._savedLocalBindings = null;
            SavedMemoryTracker = null;
        }

        internal long SavedMemoryBytes => _saved?.EstimatedMemoryBytes ?? FieldSeparators.Default.EstimatedMemoryBytes;
        internal long ForkMemoryBytes => checked(256 + SavedMemoryBytes + (long)BindingNameSetEntryBytes
            * (_names.EnsureCapacity(0) + (long)_unsetNames.EnsureCapacity(0)
                + _declaredPrefixes.EnsureCapacity(0) + _promotedPrefixes.EnsureCapacity(0)));

        public bool Owns(BindingName name) => _parent == null && _names.Contains(name);

        internal bool OwnsDeclaration(BindingName name) => _names.Contains(name)
            && (_parent == null || _declaredPrefixes.Contains(name) && IsScriptPrefix(name));

        /// <summary>A local nameref can shadow an unset global reference with an ordinary local value.</summary>
        internal void ShadowNamerefTarget(BindingName name, Variables active, EvaluationMemory memory)
        {
            var owner = DeclarationOwner(name);
            owner.RememberDeclaration(name, active, memory);
            active.ClearBinding(name);
            if (owner.IsScriptPrefix(name)) owner._declaredPrefixes.Add(name);
        }

        internal Variables? SavedBindings => _parent == null ? _saved : null;
        internal Variables? NonEmptySavedBindings => SavedBindings is { _bindings.Count: > 0 } saved ? saved : null;
        internal bool IsTemporaryPrefixScope => _parent != null;
        internal IReadOnlySet<BindingName> SavedNames => _names;
        internal IReadOnlySet<BindingName> PromotedPrefixes => _promotedPrefixes;

        internal Variables? SavedOwner(BindingName name) => Owns(name) ? _saved : null;

        internal void Publish(BindingName name, Variables command)
        {
            if (!ReferenceEquals(_owner, command))
                _owner.CopyBindingFrom(command, name);
        }

        /// <summary>Publishes the array declaration reached before an initializer fails on a readonly local.</summary>
        internal void PrepareReadonlyArrayDeclaration(Variables command, BindingName name, ArrayKind kind)
        {
            if (command.TryGetBinding(name, detachBorrowed: false, out var slot)
                && slot is ScalarSlot or UnassignedSlot
                && command.TryDeclareResolvedArray(name, kind, ScalarArrayPromotion.DiscardValue))
                Publish(name, command);
        }

        internal void PrepareNamerefArray(Variables command, BindingName name, ArrayKind kind, bool initialized, bool retainNameref,
            (BindingAttributes Set, BindingAttributes Clear) attributes, EvaluationMemory memory)
        {
            memory.Charge(BindingOverheadBytes);
            VariableSlot array = kind == ArrayKind.Indexed
                ? new IndexedSlot(new IndexedArray(isInitialized: initialized))
                : new AssociativeSlot(new AssociativeArray(isInitialized: initialized));
            if (retainNameref)
                array.Attributes = BindingAttributes.ArrayNameref;
            command.ReplaceValue(name, array);
            command.UpdateBindingAttributes(name, attributes.Set, attributes.Clear);
            Publish(name, command);
        }

        public bool Declares(BindingName name) => DeclarationOwner(name).OwnsDeclaration(name);

        public bool IsDeclaredPrefix(BindingName name)
        {
            var owner = DeclarationOwner(name);
            return owner._prefixes?.Contains(name) == true && owner.OwnsDeclaration(name);
        }

        /// <summary>Records unset locals and prefixes so redeclaration does not revive their caller promotion.</summary>
        public void RecordUnset(BindingName name)
        {
            var owner = DeclarationOwner(name);
            owner._promotedPrefixes.Remove(name);
            if (owner._names.Contains(name) || owner._prefixes?.Contains(name) == true)
                owner._unsetNames.Add(name);
        }

        public bool BlocksPromotion(BindingName name)
        {
            var owner = DeclarationOwner(name);
            return owner._names.Contains(name) && owner._unsetNames.Contains(name);
        }

        /// <summary>A fresh attribute can promote a recreated temporary binding, but not a recreated local.</summary>
        public void RecordAttributePromotion(BindingName name)
        {
            var owner = DeclarationOwner(name);
            if (!owner.OwnsDeclaration(name))
                owner._unsetNames.Remove(name);
        }

        /// <summary>A nested command's promoted prefix replaces the enclosing binding's canceled lifetime.</summary>
        public void RecordPrefixPromotion(BindingName name)
        {
            var owner = DeclarationOwner(name);
            owner._unsetNames.Remove(name);
            owner._promotedPrefixes.Add(name);
        }

        internal LocalBindings DeclarationOwner(BindingName name)
        {
            var owner = this;
            while (owner._parent is { } parent && !owner.IsScriptPrefix(name))
                owner = parent;
            return owner;
        }

        private bool IsScriptPrefix(BindingName name) => _parent != null && _prefixes?.Contains(name) == true;

        public LocalDeclarationResult TryDeclare(
            Variables active,
            Variables command,
            VariableOperand operand,
            IReadOnlySet<BindingName>? prefixes,
            ArrayAssignmentKind arrayKind,
            bool isNameref,
            bool inherit,
            CaseAttributeChange caseChange,
            (BindingAttributes Set, BindingAttributes Clear) elementAttributes,
            EvaluationMemory memory,
            Evaluation.FunctionContext? enclosingFunction)
        {
            var hasAssignment = operand.Kind == VariableOperandKind.Assignment;
            var allexport = active.AllexportEnabled;
            var reference = operand.Reference;
            if (hasAssignment && reference.IsAggregate)
                return LocalDeclarationResult.Invalid;

            var name = reference.Name;
            // Adding -n without an initializer changes only the temporary prefix binding.
            if (isNameref && !hasAssignment && prefixes != null && prefixes.Contains(name))
                return TryUpdateBinding(command);

            // A new local shadows an outer nameref. Redeclaring a local nameref
            // instead declares its referent in this frame, preserving caller bindings.
            var declarationOwner = DeclarationOwner(name);
            if (!isNameref && declarationOwner._names.Contains(name) && command.NamerefTargets.ContainsKey(name))
            {
                if (!command.TryResolveBinding(name, selectOwner: null, out var binding))
                    return LocalDeclarationResult.Invalid;
                var resolved = binding.Name;
                if (binding.IsUnsetNameref)
                {
                    if (arrayKind != ArrayAssignmentKind.Auto)
                    {
                        // Unlike Bash 5.2's invalid nameref/array hybrid, conversion removes the reference.
                        if (!command.TryRemoveNamerefAttribute(name))
                            return LocalDeclarationResult.Readonly;
                    }
                    else
                    {
                        // An unset nameref has no referent to localize: initialize the reference itself.
                        if (hasAssignment && operand.Value.IsEmpty)
                            return LocalDeclarationResult.Invalid;
                        isNameref = true;
                    }
                }
                else
                {
                    if (binding.Reference.Kind != VariableReferenceKind.Name)
                        resolved = BindingNameExpansion.FromValue(binding.Reference.ToValue(memory), memory);
                    // A declaration localizes the complete target spelling (even "a[1]"),
                    // not an element of the array "a". Only the operand supplies a selector.
                    name = resolved;
                    // A function-local nameref can target a surrounding eval/source prefix.
                    declarationOwner = DeclarationOwner(name);
                }
            }

            var inheritPrefixExport = !command.HasBinding(name) && !declarationOwner.OwnsDeclaration(name)
                && declarationOwner._prefixes?.Contains(name) == true;
            var savedBinding = active;
            List<CommandBindings>? unsetPrefixes = null;
            // The first local after an unset eval/source prefix belongs to its enclosing scope.
            while (declarationOwner.IsScriptPrefix(name)
                && declarationOwner._unsetNames.Contains(name) && !declarationOwner._declaredPrefixes.Contains(name)
                && declarationOwner._parent is { } enclosing && declarationOwner._prefixes is { } scriptPrefixes)
            {
                (unsetPrefixes ??= new()).Add(scriptPrefixes);
                savedBinding = scriptPrefixes.SavedVariables;
                declarationOwner = enclosing.DeclarationOwner(name);
            }

            var visibleBinding = prefixes?.Contains(name) == true ? command : savedBinding;
            visibleBinding.RefreshBashCommandBinding(name);
            // The declaration observes this binding before saving it or rejecting the shadow.
            visibleBinding.RefreshDirectoryStackListing(name);
            if (name == LineNumberName)
                visibleBinding.RefreshListingScalar(name);
            var updated = command;
            ShellStateSlot? shellStateAssignment = null;
            if (declarationOwner._names.Contains(name))
            {
                // A helper can unset this local without ending its namespace. An explicit
                // redeclaration starts a fresh local lifetime rather than reviving its promotion.
                if (!command.HasBinding(name) || command.IsUnassignedScalar(name))
                    declarationOwner._promotedPrefixes.Remove(name);
                if (unsetPrefixes != null)
                {
                    updated = new Variables();
                    updated.CopyBindingFrom(prefixes?.Contains(name) == true ? command : savedBinding, name);
                }
                var result = TryUpdateBinding(updated);
                if (result != LocalDeclarationResult.Declared)
                    return result;
            }
            else
            {
                // A new function local may shadow a readonly local in an enclosing invocation.
                if ((command.IsReadonlyBinding(name) || unsetPrefixes != null && savedBinding.IsReadonlyBinding(name))
                    && enclosingFunction?.IsLocal(name) != true)
                    return LocalDeclarationResult.Readonly;

                var local = new Variables();
                var temporary = prefixes?.Contains(name) == true || command.IsTemporaryBinding(name);
                var inherited = temporary ? command : inherit ? savedBinding : null;
                if (inherited != null)
                {
                    if (inherit && name != LineNumberName)
                        inherited.RefreshListingScalar(name);
                    if (!ReferenceEquals(inherited, visibleBinding))
                        inherited.RefreshDirectoryStackListing(name);
                    memory.Charge(inherited.EstimateBindingBytes(name));
                    local.CopyBindingFrom(inherited, name, borrowedCopyAdmitted: true, shellOwner: null);
                    if (inherit)
                        local.ResetGetoptsPosition(name);
                    if ((inherit || command.IsTemporaryBinding(name))
                        && local.NamerefTargets.TryGetValue(name, out var inheritedReference))
                    {
                        if (inherit && name == BashCommandName && local.TryGetBinding(name, out var inheritedSlot)
                            && inheritedSlot is BashCommandNamerefSlot inheritedCommand)
                            local.ReplaceValue(name, inheritedCommand.ToScalar());
                        else if (inherit && inheritedReference.IsUnset)
                            local.ReplaceValue(name, new UnassignedSlot());
                        else
                            local.SetResolvedScalar(name, inheritedReference.Value);
                    }
                    if (prefixes?.Contains(name) == true)
                        local.SetAttribute(name, BindingAttributes.Temporary, false);
                    if (inherit && !temporary && name == BashCommandName && local.TryGetBinding(name, out var copiedSlot)
                        && copiedSlot is BashCommandSlot inheritedScalar)
                        inheritedScalar.InheritExportUntilRebuild();
                }
                else if (savedBinding.HasAttribute(name, BindingAttributes.Exported))
                    local.SetAttribute(name, BindingAttributes.Exported, true);
                var result = TryUpdateBinding(local);
                if (result != LocalDeclarationResult.Declared)
                    return result;

                declarationOwner.RememberDeclaration(name, savedBinding, memory);
                updated = local;
            }

            // A first declaration inherits the prefix export; an unset local retains its own export state.
            if (inheritPrefixExport)
                updated.SetExported(name, true);

            // Element selectors run after declaration, including when the write fails.
            updated.UpdateBindingAttributes(name, elementAttributes.Set, elementAttributes.Clear);

            if (!ReferenceEquals(updated, command))
            {
                var stagedCursor = updated._getoptsCursor;
                var isOptind = name.CachedText == "OPTIND";
                var isOptindReference = isOptind && updated.HasNamerefAttribute(name);
                if (command.TransferBindingFrom(updated, name) && isOptind)
                {
                    // A local reference reselects the index while retaining the active bundle position.
                    if (isOptindReference)
                        command._getoptsCursor = command.SelectGetoptsIndex();
                    else
                        command._getoptsCursor = stagedCursor;
                }
            }
            if (unsetPrefixes != null)
                foreach (var prefix in unsetPrefixes)
                    prefix.ExposeBinding(name, command);

            // A prefix on local/declare itself does not contain the declaration.
            // eval/source prefix lifetimes are represented by WithTemporaryPrefixes instead.
            if (!ReferenceEquals(active, command))
                active.CopyBindingFrom(command, name);
            if (!operand.HasDeferredInitializer && (!ReferenceEquals(active, command) || !ReferenceEquals(updated, command)))
                active.RefreshShellBinding(name);
            if (declarationOwner.IsScriptPrefix(name))
                declarationOwner._declaredPrefixes.Add(name);
            // An inherited dynamic local can write shell state after its binding is published.
            if (shellStateAssignment != null)
                shellStateAssignment.Value = operand.Value;
            return LocalDeclarationResult.Declared;

            LocalDeclarationResult TryUpdateBinding(Variables variables)
            {
                if (isNameref)
                {
                    if (reference.Kind != VariableReferenceKind.Name
                        || arrayKind != ArrayAssignmentKind.Auto)
                        return LocalDeclarationResult.Invalid;

                    if (!hasAssignment && variables.NamerefTargets.ContainsKey(name))
                        return LocalDeclarationResult.Declared;
                    if (variables.IndexedArrays.ContainsKey(name) || variables.AssociativeArrays.ContainsKey(name))
                        return LocalDeclarationResult.Invalid;

                    var target = hasAssignment ? operand.Value
                        : variables.Scalars.GetValueOrDefault(name, ShellValue.Empty);
                    memory.Charge(checked(4L * target.Bytes.Length));
                    variables.SetCaseAttributes(name, caseChange);
                    return variables.TrySetNameref(name, target, memory, allexport && hasAssignment)
                        ? LocalDeclarationResult.Declared : LocalDeclarationResult.Invalid;
                }

                if (!variables.TryResolveWholeName(name, out var resolved) || resolved.IsEmpty)
                    return LocalDeclarationResult.Invalid;

                var existingKind = variables.IndexedArrays.ContainsKey(resolved)
                    ? ArrayAssignmentKind.Indexed
                    : variables.AssociativeArrays.ContainsKey(resolved)
                        ? ArrayAssignmentKind.Associative
                        : ArrayAssignmentKind.Auto;
                if (arrayKind != ArrayAssignmentKind.Auto
                    && existingKind != ArrayAssignmentKind.Auto && arrayKind != existingKind)
                    return LocalDeclarationResult.IncompatibleArrayKind;

                var kind = arrayKind == ArrayAssignmentKind.Auto ? existingKind : arrayKind;
                if (kind == ArrayAssignmentKind.Auto && reference.Kind != VariableReferenceKind.Name)
                    kind = ArrayAssignmentKind.Indexed;
                if (!hasAssignment && (kind == ArrayAssignmentKind.Auto || kind == existingKind))
                {
                    variables.DeclareUnassigned(resolved);
                    return LocalDeclarationResult.Declared;
                }

                if (hasAssignment && variables.IsReadonly(name))
                    return LocalDeclarationResult.Readonly;

                variables.SetCaseAttributes(resolved, caseChange);
                var index = reference.Kind == VariableReferenceKind.Element ? reference.Subscript.ToValue() : ShellValue.FromText("0");
                if (kind == ArrayAssignmentKind.Auto)
                {
                    if (IsShellStateName(resolved) && variables.TryGetBinding(resolved, out var slot)
                        && slot is ShellStateSlot dynamic && UsesDirectShellStateAssignment(dynamic))
                        shellStateAssignment = dynamic;
                    else
                        variables.SetAssignedScalar(resolved, operand.Value, memory, prefixOperator: null, export: allexport);
                    return LocalDeclarationResult.Declared;
                }
                // Without an initializer, a selector declares the array type but is not evaluated.
                if (hasAssignment && (kind == ArrayAssignmentKind.Indexed
                        ? !IndexedArrayIndex.TryParse(index.Bytes.Span, out _)
                        : !AssociativeArrayKey.TryCreate(index, out _)))
                    return LocalDeclarationResult.Invalid;

                if (existingKind == ArrayAssignmentKind.Auto
                    && !variables.TryDeclareResolvedArray(resolved,
                        kind == ArrayAssignmentKind.Indexed ? ArrayKind.Indexed : ArrayKind.Associative,
                        ScalarArrayPromotion.DiscardValue))
                    return LocalDeclarationResult.Invalid;

                return !hasAssignment || variables.TrySetResolvedArrayElement(resolved, index, operand.Value,
                    kind == ArrayAssignmentKind.Indexed ? ArrayKind.Indexed : ArrayKind.Associative, memory)
                    ? LocalDeclarationResult.Declared : LocalDeclarationResult.Invalid;
            }
        }

        private void RememberDeclaration(BindingName name, Variables active, EvaluationMemory memory)
        {
            if (_names.Contains(name))
                return;
            memory.Charge(active.EstimateBindingBytes(name));
            Saved.CopyBindingFrom(active, name, borrowedCopyAdmitted: true, shellOwner: null);
            _names.Add(name);
        }

        /// <summary>Scopes declaration identity for eval/source; their values already share the caller's store.</summary>
        public LocalBindings WithTemporaryPrefixes(CommandBindings prefixes)
        {
            var bindings = new LocalBindings(_owner, this, prefixes);
            // Existing prefix bindings can be redeclared, but must not become function locals.
            bindings._names.UnionWith(prefixes.PrefixNames);
            return bindings;
        }

        /// <summary>Copies local state, reconnecting borrowed script scopes to their cloned owner and prefixes.</summary>
        public LocalBindings Fork(Variables variables, LocalBindings? enclosing, CommandBindings? prefixes)
        {
            var child = new LocalBindings(variables, _parent == null ? null : enclosing, prefixes, _entryGetoptsCursor);
            child._names.EnsureCapacity(_names.Count);
            child._unsetNames.EnsureCapacity(_unsetNames.Count);
            child._declaredPrefixes.EnsureCapacity(_declaredPrefixes.Count);
            child._promotedPrefixes.EnsureCapacity(_promotedPrefixes.Count);
            child._names.UnionWith(_names);
            child._unsetNames.UnionWith(_unsetNames);
            child._declaredPrefixes.UnionWith(_declaredPrefixes);
            child._promotedPrefixes.UnionWith(_promotedPrefixes);
            if (_saved is { } saved)
                foreach (var name in _names)
                    child.Saved.CopyBindingFrom(saved, name, borrowedCopyAdmitted: false, shellOwner: variables);
            return child;
        }

        /// <summary>Called only when the owning function returns, never on a discarded child fork.</summary>
        public void Restore()
        {
            foreach (var name in _names)
            {
                var saved = Saved;
                if (!_promotedPrefixes.Contains(name) || !_owner.HasBinding(name))
                {
                    var isOptind = name.CachedText == "OPTIND";
                    var isOptindReference = isOptind && _owner.HasNamerefAttribute(name);
                    _owner.TransferBindingFrom(saved, name);
                    _owner.RefreshShellBinding(name);
                    if (isOptindReference)
                        _owner._getoptsCursor = _owner.SelectGetoptsIndex();
                    else if (isOptind)
                        _owner._getoptsCursor = _entryGetoptsCursor;
                }
                else
                    saved.ClearBinding(name);
            }
            _names.Clear();
            _owner.RefreshIndexedFieldSeparators();
        }
    }

    /// <summary>
    /// Attempts to get a scalar value, resolving namerefs when present.
    /// </summary>
    public bool TryGetScalar(BindingName name, out ShellValue value)
    {
        if (name.IsEmpty)
        {
            value = ShellValue.Empty;
            return false;
        }

        if (TryResolveReadBinding(name, out var binding) && binding.Reference.Kind == VariableReferenceKind.Name
            && binding.Owner.TryGetBinding(binding.Name, detachBorrowed: false, out var slot, out var borrow)
            && slot is ScalarSlot scalar)
            return binding.Owner.TryReadScalarSlot(binding.Name, scalar, borrow != null, out value);

        value = ShellValue.Empty;
        return false;
    }

    /// <summary>Reads an ordinary visible scalar slot with no special value projection.</summary>
    internal bool TryReadPlainScalar(BindingName name, out ShellValue value)
    {
        if (TryGetBinding(name, detachBorrowed: false, out var slot)
            && slot is ScalarSlot { IsArrayNameref: false } scalar && scalar.GetType() == typeof(ScalarSlot))
        {
            value = scalar.Value;
            return true;
        }

        value = ShellValue.Empty;
        return false;
    }

    /// <summary>Reads a scalar or array element zero for expansion, after nameref resolution.</summary>
    internal bool TryGetExpansionValue(BindingName name, out ShellValue value)
    {
        if (TryResolveReadBinding(name, out var binding) && binding.Reference.Kind == VariableReferenceKind.Name)
            return binding.Owner.TryReadResolvedExpansionValue(binding.Name, out value);
        value = ShellValue.Empty;
        return false;
    }

    internal bool TryReadResolvedExpansionValue(BindingName name, out ShellValue value)
    {
        RefreshDirectoryStackListing(name);
        if (!name.IsEmpty && TryGetBinding(name, detachBorrowed: false, out var slot, out var borrow) && !slot.IsArrayNameref)
        {
            switch (slot)
            {
                case ScalarSlot scalar: return TryReadScalarSlot(name, scalar, borrow != null, out value);
                case IndexedSlot indexed: return indexed.Value.TryGet(default, out value);
                case AssociativeSlot map: return map.Value.TryGet(AssociativeArrayKey.Zero, out value);
            }
        }
        value = ShellValue.Empty;
        return false;
    }

    private bool TryReadScalarSlot(BindingName name, ScalarSlot scalar, bool borrowed, out ShellValue value)
    {
        // Integer-valued dynamic getters cache formatted bytes in their slots.
        if (borrowed && scalar is (LineNumberSlot or SubshellLevelSlot))
        {
            if (!TryGetBinding<ScalarSlot>(name, detachBorrowed: true, out var detached, out _)
                || detached is not ScalarSlot owned)
            {
                value = ShellValue.Empty;
                return false;
            }
            scalar = owned;
        }
        value = ReadScalarValue(scalar);
        return true;
    }

    private ShellValue ReadScalarValue(ScalarSlot scalar)
    {
        var value = scalar.Value;
        if (scalar is BashCommandSlot command
            && (command.StoredValue is not { } previous || !previous.Bytes.Equals(value.Bytes)))
        {
            // A projection can outlive its source selection once it becomes the stored operand.
            using (BindingOwner(BashCommandName).TrackBindingMemory(BashCommandName))
                command.RefreshStoredValue(value);
        }
        else if (scalar is ArgumentZeroSlot zero
            && (zero.StoredListingValue is not { } stored || !stored.Bytes.Equals(value.Bytes)))
        {
            var growth = EstimateValueBytes(value) - EstimateValueBytes(zero.StoredListingValue.GetValueOrDefault());
            if (growth > 0)
                zero.Shell.VisibleShellState?.PrepareVariableValueStorage(growth);
            using (BindingOwner(ArgumentZeroName).TrackBindingMemory(ArgumentZeroName))
                zero.RememberValue(value);
        }
        return value;
    }

    internal void RefreshListingScalar(BindingName name)
    {
        if ((name == LineNumberName || name == ArgumentZeroName || name == CurrentShellIdentityName || name == SubshellLevelName)
            && TryGetBinding(name, detachBorrowed: false, out var slot)
            && slot is LineNumberSlot or ArgumentZeroSlot or CurrentShellIdentitySlot or SubshellLevelSlot)
            ReadScalarValue((ScalarSlot)slot);
    }

    internal bool TryReadStoredBashCommand(BindingName name, out ShellValue value)
    {
        if (name == BashCommandName && TryGetBinding(name, detachBorrowed: false, out var slot)
            && slot is BashCommandSlot { StoredValue: { } stored })
        {
            value = stored;
            return true;
        }
        value = ShellValue.Empty;
        return false;
    }

    internal void RefreshBashCommandBinding(BindingName name)
    {
        if (name != BashCommandName || !TryGetBinding(name, detachBorrowed: false, out var slot))
            return;
        if (slot is BashCommandSlot command)
            ReadScalarValue(command);
        else if (slot is BashCommandNamerefSlot reference)
            ReadBashCommandNameref(reference);
    }

    private Variables BindingOwner(BindingName name)
    {
        var owner = this;
        while (owner._commandSource is { } source && !owner._bindings.ContainsKey(name))
            owner = source.Variables;
        return owner;
    }

    private NamerefTarget ReadBashCommandNameref(BashCommandNamerefSlot command)
    {
        var state = command.Shell.VisibleShellState;
        var value = state?.ReadBashCommand() ?? ShellValue.Empty;
        if (command.Value.AssignedValue is { } stored && stored.Bytes.Equals(value.Bytes))
            return command.Value;

        var memory = state?.BashCommandMemory;
        var reference = VariableReference.TryParseNamerefTarget(value, memory, out var parsed)
            ? parsed : (VariableReference?)null;
        var target = CreateNamerefTarget(value, reference, memory);
        var growth = EstimateBashCommandValues(value, command.CachedExport)
            - EstimateBashCommandValues(command.StoredValue, command.CachedExport);
        if (growth > 0)
            state?.PrepareVariableValueStorage(growth);
        using (BindingOwner(BashCommandName).TrackBindingMemory(BashCommandName))
            command.RefreshTarget(target);
        return target;
    }

    /// <summary>Expansion assignments update element zero without replacing an existing array.</summary>
    /// <remarks>The expansion caller checks readonly status before applying or forwarding the write.</remarks>
    internal ShellValue SetExpansionValueIgnoringReadonly(BindingName name, ShellValue value, EvaluationMemory memory) =>
        SetExpansionValueIgnoringReadonly(name, value, memory, exportArray: false);

    internal ShellValue SetExpansionValueIgnoringReadonly(BindingName name, ShellValue value, EvaluationMemory memory, bool exportArray)
    {
        if (!TryResolveWholeName(name, out var resolved))
            return value;

        if (resolved.IsEmpty)
        {
            _ = TrySetScalar(name, value, memory);
            return value;
        }
        return SetResolvedValuePreservingArray(resolved, value, memory, exportArray);
    }

    /// <summary>Writes a resolved scalar or array element zero; callers own readonly checks.</summary>
    internal ShellValue SetResolvedValuePreservingArray(BindingName resolved, ShellValue value, EvaluationMemory? memory) =>
        SetResolvedValuePreservingArray(resolved, value, memory, exportArray: false);

    internal ShellValue SetResolvedValuePreservingArray(BindingName resolved, ShellValue value, EvaluationMemory? memory, bool exportArray)
    {
        TryGetBinding(resolved, detachBorrowed: false, out var slot);
        return SetResolvedValuePreservingArray(resolved, value, memory, slot, exportArray);
    }

    private ShellValue SetResolvedValuePreservingArray(
        BindingName resolved, ShellValue value, EvaluationMemory? memory, VariableSlot? slot, bool exportArray)
    {
        if (slot is not (IndexedSlot or AssociativeSlot))
            return SetAssignedScalar(resolved, value, memory, prefixOperator: null);
        var written = slot is IndexedSlot
            ? TrySetResolvedArrayElement(resolved, default(IndexedArrayIndex), value, memory)
            : TrySetResolvedArrayElement(resolved, AssociativeArrayKey.Zero, value, memory);
        if (written && exportArray)
            ExportAssignedBinding(resolved);
        return HasAttribute(resolved, BindingAttributes.Case) && TryGetExpansionValue(resolved, out var stored)
            ? stored : value;
    }

    /// <summary>
    /// Attempts to set a scalar value, resolving namerefs and enforcing readonly constraints.
    /// </summary>
    public bool TrySetScalar(BindingName name, ShellValue value) => TrySetScalar(name, value, memory: null);

    internal bool TrySetScalar(BindingName name, ShellValue value, EvaluationMemory? memory) =>
        TrySetScalar(name, value, memory, prefixOperator: null);

    internal bool TrySetScalar(BindingName name, ShellValue value, EvaluationMemory? memory, AssignmentOperator? prefixOperator)
    {
        if (!TryResolveWritableName(name, out var resolved))
            return false;

        if (resolved.IsEmpty)
            return IsUnsetNameref(name) && TryInitializeUnsetNameref(name, value, memory, memory != null && AllexportEnabled);
        SetAssignedScalar(resolved, value, memory, prefixOperator);
        return true;
    }

    private bool TryInitializeUnsetNameref(BindingName name, ShellValue value, EvaluationMemory? memory, bool export)
    {
        if (value.IsEmpty)
            return false;
        memory?.Charge(checked(4L * value.Bytes.Length));
        return TrySetNameref(name, value, memory, export);
    }

    /// <summary>
    /// Sets a resolved scalar value while bypassing readonly checks.
    /// </summary>
    internal void SetScalarIgnoringReadonly(BindingName name, ShellValue value)
    {
        if (name.IsEmpty)
            return;

        if (!TryResolveWholeName(name, out var resolved) || resolved.IsEmpty)
            return;

        SetResolvedScalar(resolved, value);
    }

    /// <summary>Replaces an already owned ordinary scalar using the regular value setter.</summary>
    internal bool TryReplaceOwnedScalar(BindingName name, ShellValue value, EvaluationMemory memory, bool export)
    {
        if (!OwnedScalar.TrySelect(this, name, out var scalar))
            return false;

        scalar.Replace(value, memory, export);
        return true;
    }

    private ScalarSlot? SelectOwnedWritableScalar(BindingName name) =>
        _commandSource == null && _bindings.TryGetValue(name, out var slot)
        && slot is ScalarSlot scalar && scalar.GetType() == typeof(ScalarSlot)
        && (scalar.Attributes & (BindingAttributes.Readonly | BindingAttributes.Integer | BindingAttributes.ArrayNameref)) == 0
            ? scalar : null;

    /// <summary>One synchronous read and write of an owned ordinary scalar without resolving its name again.</summary>
    internal readonly struct OwnedScalar
    {
        private readonly Variables _owner;
        private readonly BindingName _name;
        private readonly ScalarSlot _slot;

        private OwnedScalar(Variables owner, BindingName name, ScalarSlot slot) =>
            (_owner, _name, _slot) = (owner, name, slot);

        internal static bool TrySelect(Variables owner, BindingName name, out OwnedScalar selected)
        {
            selected = default;
            if (owner.SelectOwnedWritableScalar(name) is not { } scalar)
                return false;
            selected = new OwnedScalar(owner, name, scalar);
            return true;
        }

        internal ShellValue Value => _slot.Value;

        internal void Replace(ShellValue value, EvaluationMemory memory, bool export) =>
            _owner.SetAssignedScalar(_name, value, memory, prefixOperator: null, export, _slot);
    }

    internal bool TrySetResolvedScalar(BindingName name, ShellValue value, EvaluationMemory memory) =>
        TrySetResolvedScalar(name, value, memory, initializeReadonly: false);

    internal bool TrySetResolvedScalar(BindingName name, ShellValue value, EvaluationMemory memory, bool initializeReadonly) =>
        TrySetResolvedScalar(name, value, memory, initializeReadonly, AllexportEnabled);

    internal bool TrySetResolvedScalar(BindingName name, ShellValue value, EvaluationMemory memory, bool initializeReadonly,
        bool export)
    {
        if (name.IsEmpty || !initializeReadonly && IsReadonly(name))
            return false;
        if (NamerefTargets.TryGetValue(name, out var target))
        {
            if (target.IsInvalid)
                return false;
            if (target.IsUnset)
                return TryInitializeUnsetNameref(name, value, memory, export);
        }
        SetAssignedScalar(name, value, memory, prefixOperator: null, export);
        return true;
    }

    /// <summary>Keeps an already owned ordinary last argument when its bytes are unchanged.</summary>
    internal bool HasOwnedLastArgument(ShellValue value) =>
        _bindings.TryGetValue(LastArgumentName, out var slot)
        && slot is ScalarSlot { Attributes: BindingAttributes.None } scalar
        && scalar.GetType() == typeof(ScalarSlot)
        && scalar.Value.Equals(value);

    /// <summary>Records a completed command's argument for ordinary scalar bindings.</summary>
    internal bool TrySetLastArgumentScalar(ShellValue value)
    {
        if (TryGetBinding(LastArgumentName, out var slot)
            && (slot is IndexedSlot or AssociativeSlot or NamerefSlot
                || (slot.Attributes & (BindingAttributes.Integer | BindingAttributes.Readonly)) != 0))
            return false;
        SetResolvedScalar(LastArgumentName, value);
        if ((slot?.Attributes & BindingAttributes.Exported) == BindingAttributes.Exported)
            SetExported(LastArgumentName, false);
        return true;
    }

    /// <summary>Publishes an unassigned scalar while retaining its declaration attributes and unset alias.</summary>
    internal bool TrySetResolvedUnassigned(BindingName name)
    {
        if (name.IsEmpty || IsReadonly(name))
            return false;
        if (!HasNamerefAttribute(name))
            ReplaceValue(name, new UnassignedSlot());
        return true;
    }

    /// <summary>Shadows a command-prefix name after its selected destination passed readonly validation.</summary>
    internal void SetTemporaryScalar(BindingName name, ShellValue value)
    {
        ClearBinding(name);
        SetResolvedScalar(name, value);
    }

    /// <summary>Sets a temporary prefix in an already selected literal local.</summary>
    internal bool TrySetResolvedPrefixScalar(BindingName name, ShellValue value, EvaluationMemory memory, AssignmentOperator operation)
    {
        if (IsReadonlyBinding(name))
            return false;
        SetAssignedScalar(name, value, memory, operation);
        return true;
    }

    /// <summary>Replaces a resolved binding; callers own name and readonly validation.</summary>
    private void SetResolvedScalar(BindingName resolved, ShellValue value)
    {
        TryGetBinding(resolved, out var slot);
        SetResolvedScalar(resolved, slot, value, export: false);
    }

    private ShellValue SetAssignedScalar(BindingName resolved, ShellValue value, EvaluationMemory? memory,
        AssignmentOperator? prefixOperator) =>
        SetAssignedScalar(resolved, value, memory, prefixOperator, memory != null && AllexportEnabled);

    private ShellValue SetAssignedScalar(BindingName resolved, ShellValue value, EvaluationMemory? memory,
        AssignmentOperator? prefixOperator, bool export)
    {
        TryGetBinding(resolved, out var slot);
        return SetAssignedScalar(resolved, value, memory, prefixOperator, export, slot);
    }

    private ShellValue SetAssignedScalar(BindingName resolved, ShellValue value, EvaluationMemory? memory,
        AssignmentOperator? prefixOperator, bool export, VariableSlot? slot)
    {
        if (prefixOperator.HasValue && slot is LineNumberSlot or ShellStateSlot or UnassignedSlot { RestoresShellIdentity: true })
        {
            ReplaceValue(resolved, new ScalarSlot(value));
            return value;
        }
        if (!prefixOperator.HasValue && slot is IndexedSlot { Value.DirectoryStack: not null })
            return value;
        if (prefixOperator != AssignmentOperator.Replace && slot is not ShellStateSlot)
            value = ConvertAssignmentCase(slot?.Attributes ?? BindingAttributes.None, value, memory);
        // A prefix shadows the recovered array in its command scope.
        if (prefixOperator.HasValue && slot is IndexedSlot { Value.IsRecoveryPipelineStatus: true })
            StoreBinding(resolved, new ScalarSlot(value), slot.Attributes & ~BindingAttributes.ArrayNameref);
        else
            SetResolvedScalar(resolved, slot, value, export);
        return value;
    }

    private void SetResolvedScalar(BindingName resolved, VariableSlot? slot, ShellValue value, bool export)
    {
        if (slot?.IsArrayNameref == true)
            return;
        if (slot is LineNumberSlot || UsesDirectShellStateAssignment(slot))
            export = false; // These slots assign their own value without the ordinary export step.
        else if (export || (slot?.Attributes & BindingAttributes.Exported) == BindingAttributes.Exported)
            VisibleShellState?.InvalidateExportEnvironment();
        if (slot is UnassignedSlot { RestoresShellIdentity: true })
            StoreBinding(resolved, new CurrentShellIdentitySlot(this), slot.Attributes | (export ? BindingAttributes.Exported : 0));
        else if (slot is ScalarSlot scalar)
        {
            if (export && (scalar.Attributes & BindingAttributes.Exported) == 0)
                StoreBinding(resolved, scalar, scalar.Attributes | BindingAttributes.Exported);
            if (scalar.GetType() == typeof(ScalarSlot))
            {
                // The plain scalar setter keeps the selected slot and name in place.
                var previous = EstimateValueBytes(scalar.Value);
                scalar.Value = value;
                UpdateBindingMemory(previous, EstimateValueBytes(value));
            }
            else
            {
                using (TrackBindingMemory(resolved))
                    scalar.Value = value;
            }
            ResetGetoptsPosition(resolved);
            UpdateFieldSeparatorBinding(resolved);
            RefreshShellBinding(resolved);
        }
        else
            ReplaceValue(resolved, new ScalarSlot(value) { Attributes = export ? BindingAttributes.Exported : BindingAttributes.None });
    }

    internal void PublishDynamicScalarDeclaration(BindingName name, bool export)
    {
        if ((name == LineNumberName || IsShellStateName(name))
            && TryGetBinding(name, detachBorrowed: false, out var slot)
            && (slot is LineNumberSlot || UsesDirectShellStateAssignment(slot)))
        {
            if (export)
                SetExported(name, true);
            else if ((slot.Attributes & BindingAttributes.Exported) != 0)
                VisibleShellState?.InvalidateExportEnvironment();
        }
    }

    /// <summary>
    /// Attempts to unset a name, removing scalar/array/nameref as dictated by flags.
    /// </summary>
    public bool TryUnset(BindingName name) => TryUnset(name, UnsetFlags.None);

    public bool TryUnset(BindingName name, UnsetFlags flags)
    {
        if (name.IsEmpty)
            return false;

        VariableBinding? referent = flags != UnsetFlags.NamerefOnly
            && TryResolveReadBinding(name, out var binding) ? binding : null;
        return TryUnsetSelected(SelectUnsetTarget(name, referent, checkUninitializedTerminal: true), flags);
    }

    internal VariableUnsetTarget SelectUnsetTarget(BindingName name, VariableBinding? referent, bool checkUninitializedTerminal)
    {
        // An absent resolution (including a cycle) or an unset nameref keeps the operand's name.
        if (referent is not { } binding)
            return new(name, false, ReadonlyName(name));
        if (binding.TryGetInvalidNameref(out var rawTarget))
            return rawTarget.IsEmpty ? new(name, false, ReadonlyName(name)) : new(BindingName.Empty, false, BindingName.Empty);
        var requiresSelector = binding.Reference.Kind != VariableReferenceKind.Name;
        if (!requiresSelector && !binding.IsUnsetNameref)
            return new(binding.Name, false, ReadonlyName(binding.Name));
        var readonlyName = ReadonlyName(name);
        if (readonlyName.IsEmpty && (requiresSelector || checkUninitializedTerminal))
            readonlyName = ReadonlyName(binding.Name);
        return new(name, requiresSelector, readonlyName);

        BindingName ReadonlyName(BindingName selected) => IsReadonlyBinding(selected) ? selected : BindingName.Empty;
    }

    internal bool TryUnsetSelected(VariableUnsetTarget target, UnsetFlags flags) =>
        TryUnsetSelected(target, flags, removeArrayNameref: false, keepLocalDeclaration: false);

    internal bool TryUnsetSelected(VariableUnsetTarget target, UnsetFlags flags, bool removeArrayNameref, bool keepLocalDeclaration)
    {
        if (target.RequiresSelector || !target.ReadonlyName.IsEmpty)
            return false;
        if (target.Name.IsEmpty)
            return true;

        var name = target.Name;
        if (IsProtectedCallerArray(name))
            return false;
        if (IsExported(name, detachBorrowed: false))
            VisibleShellState?.InvalidateExportEnvironment();
        if (!removeArrayNameref && IsArrayNameref(name))
        {
            if (flags == UnsetFlags.NamerefOnly)
                ClearBinding(name);
            return true;
        }
        if (flags == UnsetFlags.NamerefOnly)
        {
            if (RemoveValue<NamerefSlot>(name))
            {
                SetAttribute(name, BindingAttributes.Exported, false);
                RefreshShellBinding(name);
            }
            return true;
        }

        if (flags == UnsetFlags.None)
            RemoveVariable();
        else
        {
            SetAttribute(name, BindingAttributes.Exported, false);
            if (TryGetBinding(name, out var slot) && (slot switch
                {
                    ScalarSlot or UnassignedSlot => flags.HasFlag(UnsetFlags.ScalarOnly),
                    IndexedSlot or AssociativeSlot => flags.HasFlag(UnsetFlags.ArrayOnly),
                    NamerefSlot => flags.HasFlag(UnsetFlags.NamerefOnly),
                    _ => false
                }))
                RemoveVariable();
        }

        return true;

        void RemoveVariable()
        {
            if (keepLocalDeclaration && name == CurrentShellIdentityName
                && TryGetBinding(name, detachBorrowed: false, out var local)
                && local is CurrentShellIdentitySlot or UnassignedSlot { RestoresShellIdentity: true })
            {
                StoreBinding(name, new UnassignedSlot(restoresShellIdentity: true), local.Attributes & ~BindingAttributes.Exported);
                return;
            }
            if (name == DirectoryStackName && TryGetBinding(name, detachBorrowed: false, out var entry, out var borrow)
                && borrow == null && entry is IndexedSlot { Value.DirectoryStack: { } stack })
                stack.ClearDirectoryListingTracking();
            ClearBinding(name);
            RefreshShellBinding(name);
        }
    }

    /// <summary>
    /// Gets a detached legacy array view after resolving namerefs. An indexed
    /// array beyond the dense view's range returns false without materializing holes.
    /// </summary>
    /// <remarks>Indexed views allocate through the maximum present index, not just present elements.</remarks>
    public bool TryGetArray(BindingName name, out ArrayValue value)
    {
        value = default;
        if (name.IsEmpty)
            return false;

        if (!TryResolveWholeName(name, out var resolved) || resolved.IsEmpty)
            return false;

        if (IndexedArrays.TryGetValue(resolved, out var indexed))
        {
            if (indexed.MaxIndex >= int.MaxValue)
                return false;

            value = new ArrayValue(ArrayKind.Indexed, indexed.CaptureDenseValues(), null);
            return true;
        }

        if (AssociativeArrays.TryGetValue(resolved, out var associative))
        {
            value = new ArrayValue(
                ArrayKind.Associative,
                null,
                associative.CaptureValues());
            return true;
        }

        return false;
    }

    /// <summary>
    /// Captures the legacy dense shape used by the public evaluation inspection API.
    /// </summary>
    internal Dictionary<BindingName, List<ShellValue>> CaptureDenseIndexedArrays()
    {
        var result = new Dictionary<BindingName, List<ShellValue>>();
        foreach (var entry in IndexedArrays)
            result.Add(entry.Key, entry.Value.CaptureDenseValues());

        return result;
    }

    /// <summary>
    /// Captures detached associative arrays; mutating the dictionaries does not change stored bindings.
    /// </summary>
    internal Dictionary<BindingName, Dictionary<ShellValue, ShellValue>> CaptureAssociativeArrays()
    {
        var result = new Dictionary<BindingName, Dictionary<ShellValue, ShellValue>>();
        foreach (var entry in AssociativeArrays)
            result.Add(entry.Key, entry.Value.CaptureValues());

        return result;
    }

    /// <summary>
    /// Attempts to set an element by byte key or non-negative decimal indexed position.
    /// </summary>
    public bool TrySetArrayElement(BindingName name, ShellValue index, ShellValue value, ArrayKind kind) =>
        TrySetArrayElement(name, index, value, kind, memory: null);

    private bool TrySetArrayElement(BindingName name, ShellValue index, ShellValue value, ArrayKind kind, EvaluationMemory? memory)
    {
        return TryResolveWritableName(name, out var resolved)
            && TrySetResolvedArrayElement(resolved, index, value, kind, memory);
    }

    private bool TrySetResolvedArrayElement(BindingName resolved, ShellValue index, ShellValue value, ArrayKind kind, EvaluationMemory? memory) =>
        kind == ArrayKind.Indexed
            ? IndexedArrayIndex.TryParse(index.Bytes.Span, out var position)
                && TrySetResolvedArrayElement(resolved, position, value, memory)
            : AssociativeArrayKey.TryCreate(index, out var key) && TrySetResolvedArrayElement(resolved, key, value, memory);

    /// <summary>
    /// Attempts to assign an entire array from a sequence of values.
    /// </summary>
    public bool TryAssignArray(BindingName name, IReadOnlyList<ShellValue> values, ArrayKind kind)
    {
        if (!TryResolveWritableName(name, out var resolved))
            return false;

        return TryAssignResolvedArray(resolved, values, kind, initializeReadonly: false);
    }

    /// <summary>Replaces an already selected array binding without following its nameref again.</summary>
    /// <remarks>The declaring initializer can populate a binding it just marked readonly.</remarks>
    internal bool TryAssignResolvedArray(BindingName resolved, IReadOnlyList<ShellValue> values, ArrayKind kind,
        bool initializeReadonly) =>
        TryAssignResolvedArray(resolved, values, kind, initializeReadonly, retainArrayNameref: false);

    internal bool TryAssignResolvedArray(BindingName resolved, IReadOnlyList<ShellValue> values, ArrayKind kind,
        bool initializeReadonly, bool retainArrayNameref)
    {
        if (resolved.IsEmpty || !initializeReadonly && IsReadonly(resolved))
            return false;

        if (kind == ArrayKind.Indexed)
        {
            if (IsDirectoryStackBinding(resolved))
                ClearDirectoryStackListing(resolved);
            else
                ReplaceValue(resolved, new IndexedSlot(IndexedArray.FromSequential(values)), retainArrayNameref);
            return true;
        }

        var array = new AssociativeArray(isInitialized: true);
        for (var index = 0; index < values.Count; index += 2)
        {
            if (!AssociativeArrayKey.TryCreate(values[index], out var key))
                return false;

            var value = index + 1 < values.Count ? values[index + 1] : ShellValue.Empty;
            array.Set(key, value);
        }

        ReplaceValue(resolved, new AssociativeSlot(array), retainArrayNameref);
        return true;
    }

    /// <summary>Publishes an already admitted indexed array without copying its storage.</summary>
    internal bool TryAssignResolvedIndexedArray(BindingName resolved, IndexedArray array) =>
        TryAssignResolvedIndexedArray(resolved, array, recreate: false);

    internal bool TryAssignResolvedIndexedArray(BindingName resolved, IndexedArray array, bool recreate)
    {
        if (resolved.IsEmpty || IsReadonlyBinding(resolved))
            return false;
        if (recreate)
            StoreRecreatedIndexedArray(resolved, array);
        else
            ReplaceIndexedPreservingFieldJoin(resolved, array);
        return true;
    }

    private void StoreRecreatedIndexedArray(BindingName name, IndexedArray array)
    {
        StoreBinding(name, new IndexedSlot(array));
        ResetGetoptsPosition(name);
        RefreshShellBinding(name);
    }

    /// <summary>Stages an independently admitted element before replacing a hidden binding.</summary>
    internal bool TryRecreateResolvedIndexedElement(BindingName name, IndexedArrayIndex index, ShellValue value, EvaluationMemory memory)
    {
        if (IsReadonlyBinding(name))
            return false;
        memory.Charge(BindingOverheadBytes);
        var array = new IndexedArray(isInitialized: false);
        array.Set(index, value, memory);
        memory.CancellationToken.ThrowIfCancellationRequested();
        return TryAssignResolvedIndexedArray(name, array, recreate: true);
    }

    /// <summary>Admits the binding and empty storage for an associative replacement before staging items.</summary>
    internal AssociativeArray CreateAssociativeReplacement(BindingName name, EvaluationMemory memory)
    {
        memory.Charge(checked(BindingOverheadBytes + (long)ValueCapacityMultiplier * name.ByteLength));
        return new AssociativeArray(isInitialized: true);
    }

    /// <summary>Publishes an admitted associative replacement without copying its entries.</summary>
    internal bool TryAssignResolvedAssociativeArray(BindingName resolved, AssociativeArray array, bool initializeReadonly,
        bool retainArrayNameref)
    {
        if (resolved.IsEmpty || !initializeReadonly && IsReadonly(resolved))
            return false;
        ReplaceValue(resolved, new AssociativeSlot(array), retainArrayNameref);
        return true;
    }

    /// <summary>Applies admitted records to the selected sparse array after input has settled.</summary>
    internal bool TryUpdateResolvedIndexedArray(
        BindingName resolved, uint origin, IReadOnlyList<ShellValue> values,
        ShellValue? namerefValue, EvaluationMemory memory, CancellationToken cancellationToken, long prepaidEntryBytes)
    {
        if (resolved.IsEmpty || IsReadonlyBinding(resolved) || AssociativeArrays.ContainsKey(resolved))
            return false;
        if (IndexedArrays.TryGetValue(resolved, out var array))
        {
            using (TrackBindingMemory(resolved))
                array.SetSequential(origin, values, memory, cancellationToken, prepaidEntryBytes);
            RefreshShellBinding(resolved);
        }
        else
        {
            var count = values.Count;
            var preservesZero = count == 0 || (origin != 0 && count <= (long)uint.MaxValue + 1 - origin);
            ShellValue? initial = null;
            if (preservesZero)
                initial = namerefValue ?? (Scalars.TryGetValue(resolved, out var scalar) ? (ShellValue?)scalar : null);

            var entries = checked(count + (initial.HasValue ? 1 : 0));
            var required = (long)entries * IndexedArray.ElementMemoryBytes;
            if (required > prepaidEntryBytes)
                memory.Charge(required - prepaidEntryBytes);
            cancellationToken.ThrowIfCancellationRequested();
            var promoted = new IndexedArray(isInitialized: false, capacity: entries);
            if (initial is { } zero)
                promoted.Set(default, zero);
            promoted.SetSequential(origin, values, memory: null, CancellationToken.None);
            ReplaceIndexedPreservingFieldJoin(resolved, promoted);
        }
        return true;
    }

    /// <summary>
    /// Applies a parsed operand or an already selected literal binding used by builtin output.
    /// </summary>
    internal bool TryApplyAssignment(VariableReference reference, ShellValue value, EvaluationMemory? memory) =>
        TryApplyAssignment(reference, value, memory, checkSourceReadonly: true);

    internal bool TryApplyArithmeticAssignment(VariableReference reference, ShellValue value, EvaluationMemory? memory) =>
        TryApplyAssignment(reference, value, memory, checkSourceReadonly: false);

    private bool TryApplyAssignment(VariableReference reference, ShellValue value, EvaluationMemory? memory, bool checkSourceReadonly)
    {
        if (reference.Kind != VariableReferenceKind.Name)
            return TryAssignArrayElement(reference.Name, reference.Subscript.ToValue(), value, memory);

        if (!TryResolveBinding(reference.Name, selectOwner: null, out var binding)
            || binding.Reference.Kind != VariableReferenceKind.Name || binding.TryGetInvalidNameref(out _)
            || (checkSourceReadonly ? IsResolvedBindingReadonly(reference.Name, binding) : binding.Owner.IsReadonlyBinding(binding.Name)))
            return false;
        if (binding.IsUnsetNameref)
            return binding.Name == reference.Name && reference.Name.IsIdentifier
                && TryInitializeUnsetNameref(reference.Name, value, memory, memory != null && AllexportEnabled);
        binding.Owner.SetResolvedValuePreservingArray(binding.Name, value, memory);
        return true;
    }

    /// <summary>Assigns a byte-valued key according to the receiver's array kind.</summary>
    internal bool TryAssignArrayElement(BindingName name, ShellValue index, ShellValue value, EvaluationMemory? memory)
    {
        if (!TryResolveWritableName(name, out var resolved) || resolved.IsEmpty)
            return false;
        TryGetBinding(resolved, detachBorrowed: false, out var slot);
        if (slot is not AssociativeSlot && IndexedArrayIndex.TryParse(index.Bytes.Span, out var position))
            return TrySetResolvedArrayElement(resolved, position, value, memory);
        return slot is not IndexedSlot && TrySetResolvedArrayElement(resolved, index, value, ArrayKind.Associative, memory);
    }

    /// <summary>Publishes an indexed position using the receiving binding's array kind.</summary>
    internal bool TryAssignArrayElement(BindingName name, IndexedArrayIndex index, ShellValue value, EvaluationMemory? memory)
    {
        if (!TryResolveWritableName(name, out var resolved))
            return false;
        return AssociativeArrays.ContainsKey(resolved)
            ? TrySetResolvedArrayElement(resolved, ShellValue.FromInteger(index.Value), value, ArrayKind.Associative, memory)
            : TrySetResolvedArrayElement(resolved, index, value, memory);
    }

    /// <summary>Writes a validated indexed position, retaining a promoted scalar at position zero.</summary>
    internal bool TrySetArrayElement(BindingName name, IndexedArrayIndex index, ShellValue value)
    {
        return TryResolveWritableName(name, out var resolved) && TrySetResolvedArrayElement(resolved, index, value, memory: null);
    }

    /// <summary>Replaces an element of an owned ordinary array using the shared indexed setter.</summary>
    internal bool TryReplaceOwnedIndexedElement(BindingName name, IndexedArrayIndex index, ShellValue value,
        EvaluationMemory memory)
    {
        if (_commandSource != null || name == DirectoryStackName || name == FieldSeparators.Name
            || !_bindings.TryGetValue(name, out var slot)
            || slot is not IndexedSlot { Attributes: BindingAttributes.None } indexed
            || indexed.Value.IsCallerArray || indexed.Value.IsRecoveryPipelineStatus)
            return false;

        SetExistingIndexedElement(name, index, value, memory, prepaidBytes: 0, indexed);
        return true;
    }

    internal bool TrySetResolvedArrayElement(BindingName resolved, IndexedArrayIndex index, ShellValue? value, EvaluationMemory? memory)
        => TrySetResolvedArrayElement(resolved, index, value, memory, prepaidBytes: 0);

    internal bool TrySetResolvedArrayElement(
        BindingName resolved, IndexedArrayIndex index, ShellValue? value, EvaluationMemory? memory, long prepaidBytes) =>
        TrySetResolvedArrayElement(resolved, index, value, memory, prepaidBytes, savedInputBytes: null,
            replaceAssociative: false, initializesArrayNameref: false);

    internal bool TrySetResolvedArrayElement(
        BindingName resolved, IndexedArrayIndex index, ShellValue? value, EvaluationMemory? memory, bool replaceAssociative,
        bool initializesArrayNameref) =>
        TrySetResolvedArrayElement(resolved, index, value, memory, prepaidBytes: 0, savedInputBytes: null, replaceAssociative,
            initializesArrayNameref);

    private bool TrySetResolvedArrayElement(
        BindingName resolved, IndexedArrayIndex index, ShellValue? value, EvaluationMemory? memory, long prepaidBytes,
        long? savedInputBytes, bool replaceAssociative, bool initializesArrayNameref)
    {
        if (resolved.IsEmpty)
            return false;

        TryGetBinding(resolved, out var slot);
        if (slot is AssociativeSlot && !replaceAssociative
            || slot?.IsArrayNameref == true && !(initializesArrayNameref && slot is IndexedSlot))
            return false;
        if (value is { } assigned)
        {
            var converted = ConvertAssignmentCase(slot?.Attributes ?? BindingAttributes.None, assigned, memory);
            if (savedInputBytes is { } saved)
            {
                if (converted.IsEmpty)
                    converted = ShellValue.Empty;
                else
                {
                    prepaidBytes = EstimateValueBytes(converted);
                    memory?.PrepareRetainedStorage(checked(saved + prepaidBytes));
                    // A changed value already has its own backing from the converter.
                    if (converted.Bytes.Equals(assigned.Bytes))
                        converted = ShellValue.FromBytes(assigned.Bytes.ToArray());
                }
                memory?.CancellationToken.ThrowIfCancellationRequested();
            }
            value = converted;
        }
        if (slot is IndexedSlot indexed)
        {
            SetExistingIndexedElement(resolved, index, value, memory, prepaidBytes, indexed);
            return true;
        }

        memory?.Charge(BindingOverheadBytes);
        var array = CreatePromotedIndexedArray(slot, memory);
        if (index.Value != 0 && slot is AssociativeSlot previous
            && previous.Value.TryGet(AssociativeArrayKey.Zero, out var element))
            array.Set(default, element, memory);
        array.Set(index, value, memory, prepaidBytes);
        ReplaceIndexedPreservingFieldJoin(resolved, array);
        if (index.Value == 0)
            ResetGetoptsPosition(resolved);
        return true;
    }

    private void SetExistingIndexedElement(BindingName name, IndexedArrayIndex index, ShellValue? value,
        EvaluationMemory? memory, long prepaidBytes, IndexedSlot indexed)
    {
        var previous = indexed.EstimatedStorageBytes;
        try
        {
            indexed.Value.Set(index, value, memory, prepaidBytes);
        }
        finally { UpdateBindingMemory(previous, indexed.EstimatedStorageBytes); }
        RefreshShellBinding(name);
        if (index.Value == 0)
            ResetGetoptsPosition(name);
    }

    private IndexedArray CreatePromotedIndexedArray(VariableSlot? previous, EvaluationMemory? memory)
    {
        var array = new IndexedArray(isInitialized: false);
        if (previous is ScalarSlot scalar)
            array.Set(default, ReadScalarValue(scalar), memory);
        return array;
    }

    /// <summary>Writes a validated associative key without changing an existing array's kind.</summary>
    internal bool TrySetArrayElement(BindingName name, AssociativeArrayKey key, ShellValue value)
    {
        return TryResolveWritableName(name, out var resolved) && TrySetResolvedArrayElement(resolved, key, value, memory: null);
    }

    internal bool TrySetResolvedArrayElement(BindingName resolved, AssociativeArrayKey key, ShellValue? value, EvaluationMemory? memory) =>
        TrySetResolvedArrayElement(resolved, key, value, memory, initializesArrayNameref: false);

    internal bool TrySetResolvedArrayElement(BindingName resolved, AssociativeArrayKey key, ShellValue? value, EvaluationMemory? memory,
        bool initializesArrayNameref)
    {
        if (resolved.IsEmpty)
            return false;

        TryGetBinding(resolved, out var slot);
        if (slot is IndexedSlot || slot?.IsArrayNameref == true && !initializesArrayNameref)
            return false;
        if (value is { } assigned)
            value = ConvertAssignmentCase(slot?.Attributes ?? BindingAttributes.None, assigned, memory);
        if (slot is AssociativeSlot associative)
        {
            using (TrackBindingMemory(resolved))
                associative.Value.Set(key, value, memory);
            RefreshShellBinding(resolved);
        }
        else
        {
            memory?.Charge(BindingOverheadBytes);
            var array = new AssociativeArray(isInitialized: false);
            array.Set(key, value, memory);
            ReplaceValue(resolved, new AssociativeSlot(array));
        }
        if (resolved.CachedText == "OPTIND" && key.Value.Bytes.Span.SequenceEqual("0"u8))
            ResetGetoptsPosition(resolved);
        return true;
    }

    private bool TryResolveWritableName(BindingName name, out BindingName resolved)
    {
        resolved = BindingName.Empty;
        return name.IsIdentifier && TryResolveWholeName(name, out resolved, out var binding)
            && !IsResolvedBindingReadonly(name, binding);
    }

    private bool IsResolvedBindingReadonly(BindingName source, VariableBinding binding) =>
        IsReadonlyBinding(source) || IsReadonlyReferent(source, binding);

    private static bool IsReadonlyReferent(BindingName source, VariableBinding binding) =>
        binding.Name != source && binding.Owner.IsReadonlyBinding(binding.Name);

    /// <summary>
    /// Resolves whole bindings; returns empty for cycles, unset references or elements requiring scoped selection.
    /// </summary>
    internal BindingName ResolveNamerefName(BindingName name)
    {
        if (name.IsEmpty)
            return BindingName.Empty;

        return TryResolveWholeName(name, out var resolved) ? resolved : BindingName.Empty;
    }

    internal bool ResolvesAssociativeArray(BindingName name) =>
        TryResolveBinding(name, selectOwner: null, out var binding) && binding.Reference.Kind == VariableReferenceKind.Name
        && binding.Owner.AssociativeArrays.ContainsKey(binding.Name);

    /// <summary>Borrows a reached declaration for synchronous rendering before the next host write.</summary>
    internal readonly ref struct VariableDeclaration
    {
        private readonly Variables _variables;
        private readonly BindingName _name;
        private readonly VariableSlot? _slot;
        private readonly bool _borrowed;

        private VariableDeclaration(Variables variables, BindingName name, VariableSlot? slot, bool borrowed)
        {
            _variables = variables;
            _name = name;
            _slot = slot;
            _borrowed = borrowed;
        }

        internal static VariableDeclaration SelectForInspection(Variables variables, BindingName name)
        {
            var found = variables.TryGetBinding(name, detachBorrowed: false, out var slot, out var borrow);
            return new VariableDeclaration(variables, name, found ? slot : null, borrow != null);
        }

        internal static bool TrySelect(Variables variables, BindingName name, out VariableDeclaration declaration)
        {
            declaration = SelectForInspection(variables, name);
            if (declaration._slot is not null and not AttributeSlot)
                return true;

            declaration = default;
            return false;
        }

        internal ShellValue GetAttributes()
        {
            if (_slot == null)
                return ShellValue.Empty;
            Span<byte> flags = stackalloc byte[8];
            var count = WriteDeclarationAttributes(_slot, flags);
            return count switch
            {
                0 => ShellValue.Empty,
                1 => ShellValue.FromByte(flags[0]),
                _ => ShellValue.FromBytes(flags[..count].ToArray())
            };
        }

        internal bool TryAppendArrayAssignment(ByteMemoryBuilder output, CancellationToken cancellationToken)
        {
            var slot = _slot;
            if (_borrowed || _name == DirectoryStackName)
            {
                // Refresh the directory listing and observe borrowed cancellation at the value read.
                _variables.RefreshDirectoryStackListing(_name);
                _variables.TryGetBinding(_name, detachBorrowed: false, out slot);
            }
            return Variables.TryAppendArrayAssignment(slot, output, cancellationToken);
        }

        /// <summary>Renders the raw binding without following namerefs or changing attributes.</summary>
        /// <remarks>False leaves an incomplete row; the caller must discard it.</remarks>
        internal bool TryAppend(ByteMemoryBuilder output, VariableDisplayStyle style, bool named)
        {
            if (_slot is not { } slot)
                return false;
            if (style == VariableDisplayStyle.Assignment && !IsAssigned(slot))
                return true;
            if (style != VariableDisplayStyle.Assignment)
            {
                Span<byte> flags = stackalloc byte[8];
                var count = style == VariableDisplayStyle.LocalDeclaration && slot is UnassignedSlot { RestoresShellIdentity: true }
                    ? 0 : WriteDeclarationAttributes(slot, flags);
                if (!output.TryAppend("declare -"u8)
                    || !output.TryAppend(count == 0 ? "-"u8 : flags[..count])
                    || !output.TryAppend((byte)' '))
                    return false;
            }
            if (!output.CanAppend(_name.ByteLength)
                || !output.TryAppend(_name.ToValue().Bytes.Span))
                return false;

            var appendScalarValue = style != VariableDisplayStyle.DeclarationWithoutScalarValues;
            var valueStyle = style == VariableDisplayStyle.Assignment ? ShellQuoteStyle.AssignmentValue : ShellQuoteStyle.DoubleQuoted;
            var appended = slot switch
            {
                ScalarSlot scalar => !appendScalarValue || AppendValue(named ? _variables.ReadScalarValue(scalar) : scalar.StoredListingValue),
                BashCommandNamerefSlot command when named => !appendScalarValue || AppendValue(_variables.ReadBashCommandNameref(command).Value),
                NamerefSlot reference when !reference.Value.IsUnset => !appendScalarValue || AppendValue(reference.Value.Value),
                _ => Variables.TryAppendArrayAssignment(slot, output, CancellationToken.None)
            };
            return appended && output.TryAppend((byte)'\n');

            bool AppendValue(ShellValue? value) => !value.HasValue || output.TryAppend((byte)'=')
                && ShellArgumentEscaping.TryAppendQuoted(output, value.Value.Bytes.Span, valueStyle);
        }
    }

    private static int WriteDeclarationAttributes(VariableSlot? slot, Span<byte> flags)
    {
        var length = 0;
        var kind = slot switch
        {
            IndexedSlot => (byte)'a',
            AssociativeSlot => (byte)'A',
            _ => (byte)0
        };
        var attributes = slot?.Attributes ?? BindingAttributes.None;
        if (kind != 0)
            flags[length++] = kind;
        if ((attributes & BindingAttributes.Integer) != 0)
            flags[length++] = (byte)'i';
        if (slot?.HasNamerefAttribute == true)
            flags[length++] = (byte)'n';
        if ((attributes & BindingAttributes.Readonly) != 0)
            flags[length++] = (byte)'r';
        if ((attributes & BindingAttributes.Exported) != 0)
            flags[length++] = (byte)'x';
        if ((attributes & BindingAttributes.Capitalize) != 0)
            flags[length++] = (byte)'c';
        if ((attributes & BindingAttributes.Lowercase) != 0)
            flags[length++] = (byte)'l';
        if ((attributes & BindingAttributes.Uppercase) != 0)
            flags[length++] = (byte)'u';
        return length;
    }

    private static bool TryAppendArrayAssignment(
        VariableSlot? slot, ByteMemoryBuilder output, CancellationToken cancellationToken)
    {
        return slot switch
        {
            IndexedSlot { Value.DirectoryStack: not null } stack =>
                AppendIndexed(stack.DirectoryListing?.Entries ?? [], stack.RemovedDirectoryListingIndex),
            IndexedSlot { Value.IsInitialized: true } indexed => AppendIndexed(indexed.Value.EntriesByPosition, removed: null),
            AssociativeSlot { Value.IsInitialized: true } associative => AppendAssociative(associative.Value),
            _ => true
        };

        bool AppendIndexed(IEnumerable<KeyValuePair<long, ShellValue?>> entries, long? removed)
        {
            if (!output.TryAppend("=("u8))
                return false;
            Span<byte> digits = stackalloc byte[NumberFormatting.MaximumNumberLength];
            var first = true;
            foreach (var (position, value) in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (position == removed)
                    continue;
                if ((!first && !output.TryAppend((byte)' '))
                    || !output.TryAppend((byte)'[')
                    || !output.TryAppend(NumberFormatting.FormatNumber(position, digits))
                    || !AppendArrayValue(value))
                    return false;
                first = false;
            }
            return output.TryAppend((byte)')');
        }

        bool AppendAssociative(AssociativeArray array)
        {
            if (!output.TryAppend("=("u8))
                return false;
            foreach (var (key, value) in array.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!output.TryAppend((byte)'[')
                    || !ShellArgumentEscaping.TryAppendQuoted(output, key.Bytes.Span, ShellQuoteStyle.AssociativeKey)
                    || !AppendArrayValue(value)
                    || !output.TryAppend((byte)' '))
                    return false;
            }
            return output.TryAppend((byte)')');
        }

        bool AppendArrayValue(ShellValue? value) => output.TryAppend((byte)']') && output.TryAppend((byte)'=')
            && (value is not { } assigned
                || ShellArgumentEscaping.TryAppendQuoted(output, assigned.Bytes.Span, ShellQuoteStyle.DoubleQuoted));
    }

    /// <summary>Publishes a complete binding, reusing a slot already owned by the destination.</summary>
    internal void CopyBindingFrom(Variables source, BindingName name) =>
        CopyBindingFrom(source, name, borrowedCopyAdmitted: false, shellOwner: null);

    private void CopyBindingFrom(Variables source, BindingName name, bool borrowedCopyAdmitted, Variables? shellOwner)
    {
        var selected = source.TryGetBinding(name, detachBorrowed: false, out var slot, out var borrow) ? slot : null;
        CopySelectedBindingFrom(source, name, selected, borrow, borrowedCopyAdmitted, shellOwner);
    }

    private void CopySelectedBindingFrom(Variables source, BindingName name, VariableSlot? slot, CommandSource? borrow,
        bool borrowedCopyAdmitted, Variables? shellOwner)
    {
        if (slot == null)
            ClearBinding(name);
        else if (!_bindings.TryGetValue(name, out var owned) || !ReferenceEquals(owned, slot))
        {
            if (borrow != null && !borrowedCopyAdmitted)
            {
                borrow.Memory.Charge(EstimateSlotBytes(name, slot));
                borrow.CancellationToken.ThrowIfCancellationRequested();
            }
            var copy = slot.Clone(shellOwner);
            borrow?.CancellationToken.ThrowIfCancellationRequested();
            StoreBinding(name, copy);
        }
        if (name.CachedText == "OPTIND")
            _getoptsCursor = source._getoptsCursor;
    }

    /// <summary>Moves a private store's slot, or clears the destination if the slot is absent.</summary>
    private bool TransferBindingFrom(Variables source, BindingName name, BindingAttributes additionalAttributes = BindingAttributes.None)
    {
        if (!source._bindings.TryGetValue(name, out var slot) || slot is MissingSlot)
        {
            ClearBinding(name);
            return false;
        }
        StoreBinding(name, slot, slot.Attributes | additionalAttributes);
        source.ClearBinding(name);
        return true;
    }

    /// <summary>
    /// Stores an unset or syntactically valid target without evaluating its selector.
    /// </summary>
    public bool TrySetNameref(BindingName name, ShellValue target) => TrySetNameref(name, target, memory: null);

    internal bool TrySetNameref(BindingName name, ShellValue target, EvaluationMemory? memory) =>
        TrySetNameref(name, target, memory, memory != null && AllexportEnabled);

    internal bool TrySetNameref(BindingName name, ShellValue target, EvaluationMemory? memory, bool export)
    {
        if (!name.IsIdentifier)
            return false;

        // Rebinding changes the reference, not its previous target.
        if (HasAttribute(name, BindingAttributes.Readonly) || IndexedArrays.ContainsKey(name) || AssociativeArrays.ContainsKey(name))
            return false;

        target = ConvertAssignmentCase(name, target, memory);
        VariableReference? reference = null;
        if (!target.IsEmpty)
        {
            if (!VariableReference.TryParseNamerefTarget(target, memory, out var parsed))
                return false;
            reference = parsed;
        }

        SetNamerefTarget(name, target.IsEmpty ? null : target, reference, memory, export);
        return true;
    }

    /// <summary>Publishes a deferred prefix to the selected unset reference, including an invalid spelling.</summary>
    internal void PublishNamerefPrefix(BindingName name, ShellValue value, EvaluationMemory memory)
    {
        memory.Charge(checked(4L * value.Bytes.Length));
        value = ConvertAssignmentCase(name, value, memory);
        var reference = VariableReference.TryParseNamerefTarget(value, memory, out var parsed)
            ? parsed : (VariableReference?)null;
        SetNamerefTarget(name, value, reference, memory, AllexportEnabled);
    }

    internal ForAssignmentResult AssignForIteration(
        BindingName name, ShellValue item, EvaluationMemory memory, bool integerEvaluated)
    {
        TryGetBinding(name, detachBorrowed: false, out var slot);
        var attributes = slot?.Attributes ?? BindingAttributes.None;
        if (slot is NamerefSlot reference)
        {
            if (reference.Value is { IsInvalid: true, Value.IsEmpty: true })
                return ForAssignmentResult.EmptyTarget;
            // A loop selects a new referent. Validate it before checking the reference's readonly attribute.
            if (!VariableReference.TryParseNamerefTarget(item, memory, out var target))
                return ForAssignmentResult.InvalidTarget;
            if ((attributes & BindingAttributes.Readonly) != 0)
                return ForAssignmentResult.Readonly;
            if ((attributes & BindingAttributes.Integer) != 0)
                return ForAssignmentResult.IncompatibleAttributes;
            SetNamerefTarget(name, item, target, memory, AllexportEnabled);
        }
        else
        {
            if ((attributes & BindingAttributes.Readonly) != 0)
                return ForAssignmentResult.Readonly;
            if (!integerEvaluated && (attributes & BindingAttributes.Integer) != 0 && !UsesDirectShellStateAssignment(slot))
                return ForAssignmentResult.NeedsIntegerEvaluation;
            if (slot is ScalarSlot && _commandSource == null)
                SetAssignedScalar(name, item, memory, prefixOperator: null, export: AllexportEnabled, slot);
            else
                SetResolvedValuePreservingArray(name, item, memory, slot, exportArray: AllexportEnabled);
        }

        return ForAssignmentResult.Assigned;
    }

    private void SetNamerefTarget(BindingName name, ShellValue? target, VariableReference? reference, EvaluationMemory? memory,
        bool export)
    {
        var value = CreateNamerefTarget(target, reference, memory);
        var shell = name == BashCommandName && TryGetBinding(name, detachBorrowed: false, out var previous) ? previous switch
        {
            BashCommandSlot command => command.Shell,
            BashCommandNamerefSlot command => command.Shell,
            _ => null
        } : null;
        var slot = shell == null ? new NamerefSlot(value) : new BashCommandNamerefSlot(shell, value);
        if (export)
            slot.Attributes = BindingAttributes.Exported;
        ReplaceValue(name, slot);
        if (IsIntegerBinding(name))
            SetIntegerBinding(name, false);
        // The cursor selects the referent at declaration. Later writes to the target name
        // can change the visible index without restarting the scan.
        ReselectGetoptsIndex(name);
    }

    private static NamerefTarget CreateNamerefTarget(ShellValue? target, VariableReference? reference, EvaluationMemory? memory)
    {
        BindingName? literalName = null;
        if (target is { } spelling && reference is { Kind: not VariableReferenceKind.Name })
        {
            // Local declarations can create a binding whose literal name includes the selector.
            memory?.Charge(checked(4L * spelling.Bytes.Length));
            literalName = BindingName.FromValue(spelling);
        }

        return new NamerefTarget(target, reference, literalName);
    }

    internal bool IsArrayNameref(BindingName name) => HasAttribute(name, BindingAttributes.ArrayNameref);

    internal bool HasNamerefAttribute(BindingName name) => TryGetBinding(name, detachBorrowed: false, out var slot)
        && slot.HasNamerefAttribute;

    internal bool IsBashCommandNameref(BindingName name) => name == BashCommandName
        && TryGetBinding(name, detachBorrowed: false, out var slot) && slot is BashCommandNamerefSlot;

    internal bool IsUnsetNameref(BindingName name) => NamerefTargets.TryGetValue(name, out var target) && target.IsUnset;

    internal bool TryGetInvalidNameref(BindingName name, out ShellValue spelling)
    {
        if (NamerefTargets.TryGetValue(name, out var target) && target.IsInvalid)
        {
            spelling = target.Value;
            return true;
        }
        spelling = ShellValue.Empty;
        return false;
    }

    internal bool IsNamerefSet(BindingName name) => TryGetBinding(name, detachBorrowed: false, out var slot)
        && (slot is NamerefSlot reference ? !reference.Value.IsUnset
            : slot.IsArrayNameref && IsAssigned(slot));

    internal bool TryRemoveNamerefAttribute(BindingName name)
    {
        if (HasAttribute(name, BindingAttributes.Readonly))
            return false;
        if (name == BashCommandName && TryGetBinding(name, detachBorrowed: false, out var slot)
            && slot is BashCommandNamerefSlot command)
        {
            ReplaceValue(name, command.ToScalar());
            return true;
        }
        if (!IsArrayNameref(name))
            return RemoveValue<NamerefSlot>(name);
        SetAttribute(name, BindingAttributes.ArrayNameref, false);
        return true;
    }

    /// <summary>Replaces a nameref with an unassigned scalar while preserving its declaration attributes.</summary>
    internal void DetachNamerefToUnassigned(BindingName name) => ReplaceValue(name, new UnassignedSlot());

    internal void SetReadonlyBinding(BindingName name) => SetAttribute(name, BindingAttributes.Readonly, true);

    internal bool TryResolveBinding(BindingName name, Func<BindingName, Variables>? selectOwner, out VariableBinding binding)
        => TryResolveBinding(name, selectOwner, BindingResolution.Referent, out binding);

    internal bool TryResolveBinding(BindingName name, Func<BindingName, Variables>? selectOwner,
        BindingResolution resolution, out VariableBinding binding) =>
        TryResolveBinding(name, selectOwner, resolution, namerefScope: null, out binding);

    internal bool TryResolveBinding(BindingName name, Func<BindingName, Variables>? selectOwner,
        BindingResolution resolution, LocalBindings? namerefScope, out VariableBinding binding) =>
        TryResolveBinding(name, selectOwner, resolution, namerefScope, refreshBashCommand: false, out binding, out _);

    internal bool TryResolveReadBinding(BindingName name, out VariableBinding binding) =>
        TryResolveReadBinding(name, BindingResolution.Referent, out binding);

    internal bool TryResolveReadBinding(BindingName name, BindingResolution resolution, out VariableBinding binding) =>
        TryResolveBinding(name, selectOwner: null, resolution, namerefScope: null, refreshBashCommand: true, out binding, out _);

    private bool TryReadNamerefTarget(BindingName name, bool refreshBashCommand, out NamerefTarget target)
    {
        if (TryGetBinding(name, detachBorrowed: false, out var slot) && slot is NamerefSlot reference)
        {
            target = refreshBashCommand && name == BashCommandName && reference is BashCommandNamerefSlot command
                ? ReadBashCommandNameref(command) : reference.Value;
            return true;
        }
        target = default;
        return false;
    }

    private bool TryResolveBinding(BindingName name, Func<BindingName, Variables>? selectOwner,
        BindingResolution resolution, LocalBindings? namerefScope, bool refreshBashCommand,
        out VariableBinding binding, out bool terminalNamerefWithoutReference)
    {
        binding = new VariableBinding(VariableReference.ForName(name), this);
        terminalNamerefWithoutReference = false;
        if (name.IsEmpty)
            return false;
        if (namerefScope?.Declares(name) == false || !TryReadNamerefTarget(name, refreshBashCommand, out var target))
            return true;
        if (target.Reference is not { } reference)
        {
            terminalNamerefWithoutReference = true;
            return true;
        }
        return TryFollowReferences(target, reference, selectOwner, resolution, namerefScope, refreshBashCommand,
            ref binding, ref terminalNamerefWithoutReference);

        static bool TryFollowReferences(NamerefTarget target, VariableReference reference,
            Func<BindingName, Variables>? selectOwner, BindingResolution resolution, LocalBindings? namerefScope,
            bool refreshBashCommand, ref VariableBinding binding, ref bool terminalNamerefWithoutReference)
        {
            var origin = binding;
            var initialTarget = target;
            var checkpoint = origin;
            long blockLength = 1;
            long distance = 0;
            while (true)
            {
                var selected = SelectReference(reference, target.LiteralName);
                var isNameref = selected.Reference.Kind == VariableReferenceKind.Name
                    && selected.Owner.TryReadNamerefTarget(selected.Name, refreshBashCommand, out target);
                if (resolution != BindingResolution.Referent && !isNameref
                    && !(resolution == BindingResolution.LastExpansionNameref && selected.IsArrayNameref))
                    return true;

                binding = selected;
                if (!isNameref)
                    return true;
                if (target.Reference is not { } following)
                {
                    terminalNamerefWithoutReference = true;
                    return true;
                }
                if (namerefScope?.Declares(binding.Name) == false)
                    return true;

                if (SameBinding(binding, origin))
                    return false;
                // Brent's cycle detection compares against checkpoints at doubling distances.
                // Acyclic paths visit each reference once and retain no path collection.
                distance++;
                if (SameBinding(binding, checkpoint))
                {
                    // At the first checkpoint, only the already checked origin precedes it.
                    if (blockLength > 2)
                        binding = FirstRepeatedBinding(distance);
                    return false;
                }
                if (distance == blockLength)
                {
                    checkpoint = binding;
                    blockLength *= 2;
                    distance = 0;
                }
                reference = following;
            }

            VariableBinding SelectReference(VariableReference next, BindingName? literal)
            {
                var owner = selectOwner?.Invoke(next.Name) ?? origin.Owner;
                if (literal is { } name)
                {
                    var literalOwner = selectOwner?.Invoke(name) ?? origin.Owner;
                    if (literalOwner.HasBinding(name))
                        return new VariableBinding(VariableReference.ForName(name), literalOwner);
                }
                return new VariableBinding(next, owner);
            }

            VariableBinding FirstRepeatedBinding(long period)
            {
                // Both cursors first meet at the cycle entry when one starts a period ahead.
                var leading = origin;
                var leadTarget = initialTarget;
                for (long step = 0; step < period; step++)
                    leading = Advance(ref leadTarget);
                var trailing = origin;
                var trailTarget = initialTarget;
                while (!SameBinding(leading, trailing))
                {
                    leading = Advance(ref leadTarget);
                    trailing = Advance(ref trailTarget);
                }
                return trailing;
            }

            VariableBinding Advance(ref NamerefTarget edge)
            {
                // The serialized binding lookup and its owner selector are stable during the walk.
                var next = edge.Reference ?? throw new InvalidOperationException("Nameref changed during cycle lookup.");
                var selected = SelectReference(next, edge.LiteralName);
                edge = selected.Owner.NamerefTargets[selected.Name];
                return selected;
            }

            static bool SameBinding(VariableBinding left, VariableBinding right) =>
                ReferenceEquals(left.Owner, right.Owner) && left.Name == right.Name;
        }
    }

    internal NamerefAssignmentFailure GetNamerefAssignmentFailure(
        BindingName sourceName, BindingName selectedName, ShellValue value, EvaluationMemory memory) =>
        TryResolveBinding(selectedName, selectOwner: null, out var binding)
            ? GetNamerefAssignmentFailure(sourceName, binding, value, memory)
            : NamerefAssignmentFailure.None;

    internal static NamerefAssignmentFailure GetNamerefAssignmentFailure(
        BindingName sourceName, VariableBinding binding, ShellValue value, EvaluationMemory memory)
    {
        if (!binding.IsUnsetNameref)
            return NamerefAssignmentFailure.None;
        if (binding.Name != sourceName)
            return NamerefAssignmentFailure.IndirectUnsetTarget;
        // Plain names need only byte validation; selectors also require structural parsing.
        var valid = !value.Bytes.Span.Contains((byte)'[')
            ? VariableNames.IsValidVariableName(value.Bytes.Span)
            : VariableReference.TryParseNamerefTarget(value, memory, out _);
        return valid
            ? NamerefAssignmentFailure.None : NamerefAssignmentFailure.InvalidTarget;
    }

    /// <summary>An explicit array kind replaces the original reference when its chain ends in an unset nameref.</summary>
    internal VariableBinding SelectArrayDeclarationBinding(BindingName name, VariableBinding resolved) =>
        resolved.IsUnsetNameref
            ? new VariableBinding(VariableReference.ForName(name), this) : resolved;

    /// <summary>Changes a declaration's kind without replacing an incompatible array.</summary>
    internal bool TryDeclareArray(BindingName name, ArrayKind kind, ScalarArrayPromotion promotion)
    {
        if (!TryResolveBinding(name, selectOwner: null, out var binding))
            return false;
        var resolved = SelectArrayDeclarationBinding(name, binding).Name;
        if (NamerefTargets.ContainsKey(resolved))
            ClearBinding(resolved);
        var declared = TryDeclareResolvedArray(resolved, kind, promotion);
        if (declared && resolved == FieldSeparators.Name && kind == ArrayKind.Indexed)
            RefreshIndexedFieldSeparators();
        return declared;
    }

    /// <summary>Changes the selected binding's array kind, removing its nameref attribute.</summary>
    internal bool TryDeclareResolvedArray(BindingName resolved, ArrayKind kind, ScalarArrayPromotion promotion)
    {
        if (resolved.IsEmpty)
            return false;
        TryGetBinding(resolved, detachBorrowed: false, out var slot, out var borrow);
        if (kind == ArrayKind.Indexed ? slot is AssociativeSlot : slot is IndexedSlot)
            return false;
        if (slot is NamerefSlot)
        {
            if (!TryRemoveNamerefAttribute(resolved))
                return false;
            TryGetBinding(resolved, detachBorrowed: false, out slot, out borrow);
        }

        if (kind == ArrayKind.Associative && slot is AssociativeSlot)
            return true;
        var discardScalar = promotion == ScalarArrayPromotion.DiscardValue && slot is ScalarSlot;
        if (!discardScalar && borrow != null)
            TryGetBinding(resolved, out slot);

        if (kind == ArrayKind.Indexed)
        {
            if (slot is not IndexedSlot)
            {
                var array = discardScalar ? new IndexedArray(isInitialized: true) : CreatePromotedIndexedArray(slot, memory: null);
                ReplaceValue(resolved, new IndexedSlot(array), slot);
            }
        }
        else
        {
            var array = new AssociativeArray(isInitialized: discardScalar);
            if (!discardScalar && slot is ScalarSlot scalar)
                array.Set(AssociativeArrayKey.Zero, ReadScalarValue(scalar));
            ReplaceValue(resolved, new AssociativeSlot(array), slot);
        }
        return true;
    }

    /// <summary>Replaces a reference and its attributes when a declaration explicitly creates an array.</summary>
    internal void RecreateDeclarationArray(BindingName name, ArrayKind kind) =>
        RecreateDeclarationArray(name, kind, initialize: false);

    internal void RecreateDeclarationArray(BindingName name, ArrayKind kind, bool initialize)
    {
        ClearBinding(name);
        if (initialize)
            _ = TryAssignResolvedArray(name, [], kind, initializeReadonly: false);
        else
            _ = TryDeclareResolvedArray(name, kind, ScalarArrayPromotion.DiscardValue);
    }

    /// <summary>Prepares the selected binding for a nonlocal +a declaration with an element operand.</summary>
    /// <returns>Whether the declaration created an indexed array binding.</returns>
    internal bool PrepareIndexedAttributeRemoval(BindingName name, bool hasInitializer)
    {
        // A missing binding first receives the indexed kind. An assigned scalar stays
        // scalar with an empty value, even when its declaration carries readonly.
        if (!TryGetBinding(name, detachBorrowed: false, out var slot)
            || slot is AttributeSlot or NamerefSlot { Value.IsUnset: true })
        {
            ReplaceValue(name, new IndexedSlot(new IndexedArray(isInitialized: hasInitializer)));
            return true;
        }
        if (slot is ScalarSlot)
            SetResolvedScalar(name, ShellValue.Empty);
        return false;
    }

    /// <summary>Clears a selected scalar's value and optionally assigns an empty value to an unassigned scalar.</summary>
    internal void ClearScalarForArrayAttributeRemoval(BindingName name, bool assignsEmptyValue)
    {
        if (assignsEmptyValue || TryGetBinding(name, detachBorrowed: false, out var slot) && slot is ScalarSlot)
            SetResolvedScalar(name, ShellValue.Empty);
    }

    /// <summary>
    /// Attempts to get a nameref mapping.
    /// </summary>
    public bool TryGetNameref(BindingName name, out ShellValue target)
    {
        if (name.IsEmpty)
        {
            target = ShellValue.Empty;
            return false;
        }

        if (NamerefTargets.TryGetValue(name, out var stored))
        {
            target = stored.Value;
            return true;
        }

        target = ShellValue.Empty;
        return false;
    }

    /// <summary>
    /// Builds the exported environment list.
    /// </summary>
    public IReadOnlyList<EnvironmentVariable> BuildExportedEnvironment() =>
        BuildExportedEnvironment(ExportedBindings, resultOwner: null, selectionMemory: null, CancellationToken.None,
            replacement: null, exportRevision: null, line: 0, out _);

    /// <summary>The projected value remains borrowed until a host launch selects it for retention.</summary>
    internal readonly struct BashCommandExport(Variables owner, IBashCommandSlot slot, ShellValue value)
    {
        private readonly Variables? _owner = owner;
        private readonly IBashCommandSlot? _slot = slot;

        internal bool IsPending => _slot != null;

        internal void RetainAcrossRedirections(EvaluationMemory memory)
        {
            if (IsPending)
                memory.Charge(EstimateValueBytes(value));
        }

        internal void Prepare(EvaluationMemory memory)
        {
            if (_slot is { CachedExport: null } command && !value.Bytes.Equals(command.StoredValue.GetValueOrDefault().Bytes))
                memory.PrepareRetainedStorage(EstimateValueBytes(value));
        }

        internal void Publish()
        {
            if (_owner != null && _owner._bindings.TryGetValue(BashCommandName, out var current)
                && ReferenceEquals(current, _slot) && _slot is { CachedExport: null } command)
            {
                using (_owner.TrackBindingMemory(BashCommandName))
                    command.CachedExport = value;
            }
        }
    }

    internal bool HasPendingBashCommandExport => FindPendingBashCommandExport(out _) != null;

    internal BashCommandExport StageBashCommandExport() =>
        FindPendingBashCommandExport(out var value) is { } slot
            ? new BashCommandExport(BindingOwner(BashCommandName), slot, value) : default;

    private IBashCommandSlot? FindPendingBashCommandExport(out ShellValue value)
    {
        if (TryGetBinding(BashCommandName, detachBorrowed: false, out var slot)
            && (slot.Attributes & BindingAttributes.Exported) != 0
            && slot is IBashCommandSlot { StoredValue: { } raw, CachedExport: null } pending)
        {
            value = raw;
            return pending;
        }
        value = default;
        return null;
    }

    internal readonly struct LineNumberExport(Variables owner, ILineNumberExportSlot slot, long revision, int line, ShellValue value)
    {
        private readonly Variables? _owner = owner;
        private readonly ILineNumberExportSlot? _slot = slot;

        internal bool IsPending => _slot != null;

        internal void Publish()
        {
            if (_slot is { } selected && _owner is { } owner
                && owner.VisibleShellState?.ExportEnvironmentRevision == revision
                && ReferenceEquals(owner.FindExportedLineNumber(), selected) && !selected.IsExportCurrent(revision))
                selected.StoreExport(revision, line, value);
        }
    }

    /// <summary>Publishes dynamic values selected by the reached launch.</summary>
    internal readonly record struct EnvironmentPublication(BashCommandExport BashCommand, LineNumberExport LineNumber)
    {
        internal bool IsPending => BashCommand.IsPending || LineNumber.IsPending;
        internal void RetainAcrossRedirections(EvaluationMemory memory) => BashCommand.RetainAcrossRedirections(memory);
        internal void Prepare(EvaluationMemory memory) => BashCommand.Prepare(memory);

        internal void Publish()
        {
            BashCommand.Publish();
            LineNumber.Publish();
        }
    }

    /// <summary>Projects a unique name sequence or selects the first assigned export from overlapping scopes.</summary>
    /// <remarks>Overlapping scopes supply an owner for the name selection backing.</remarks>
    internal static List<EnvironmentVariable> BuildExportedEnvironment(
        IEnumerable<ExportedBinding> bindings, (EvaluationMemory Memory, MemoryCapacity Capacity)? resultOwner,
        MemoryCapacity? selectionMemory,
        CancellationToken cancellationToken, EnvironmentVariable? replacement, long? exportRevision, int line,
        out EnvironmentPublication publication)
    {
        var bashCommandExport = default(BashCommandExport);
        var lineNumberExport = default(LineNumberExport);
        var results = new List<EnvironmentVariable>();
        var selected = selectionMemory == null ? null : new HashSet<BindingName>();
        foreach (var binding in bindings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = binding.Name;
            var scope = binding.Owner;
            if (replacement is { } entry && entry.Name == name)
            {
                Select(name);
                AppendEnvironmentExport(results, entry, resultOwner);
                replacement = null;
                continue;
            }
            if (selected?.Contains(name) == true || !scope.TryGetBinding(name, detachBorrowed: false, out var slot)) continue;
            if (!ReferenceEquals(binding.View, scope))
                CheckBorrowedExportRead(binding.View, scope);
            ShellValue value;
            switch (slot)
            {
                case IBashCommandSlot command:
                    if ((command.CachedExport ?? command.StoredValue) is not { } raw)
                        continue;
                    value = raw;
                    if (command.CachedExport == null)
                        bashCommandExport = new BashCommandExport(scope, command, raw);
                    break;
                case LineNumberSlot lineNumber when exportRevision is { } revision:
                    if (lineNumber.IsExportCurrent(revision))
                    {
                        value = lineNumber.CachedExport;
                        break;
                    }
                    var reachedLine = line == 0 ? lineNumber.Line : line;
                    value = lineNumber.ProjectLine(reachedLine);
                    lineNumberExport = new LineNumberExport(scope, lineNumber, revision, reachedLine, value);
                    break;
                case ScalarSlot scalar:
                    value = scalar.Value;
                    break;
                case NamerefSlot reference when !reference.Value.IsUnset:
                    value = reference.Value.Value;
                    break;
                case IndexedSlot or AssociativeSlot:
                    // Assigned arrays shadow outer exports, but cannot themselves enter the environment.
                    if (selected != null && IsAssigned(slot)) Select(name);
                    continue;
                default:
                    continue;
            }
            Select(name);
            AppendEnvironmentExport(results, new EnvironmentVariable(name, value), resultOwner);
        }

        if (replacement is { } extra)
            AppendEnvironmentExport(results, extra, resultOwner);
        publication = new EnvironmentPublication(bashCommandExport, lineNumberExport);
        return results;

        static void CheckBorrowedExportRead(Variables view, Variables owner)
        {
            // Validate the same command borrows in the order of a read through the view.
            if (!ReferenceEquals(view, owner) && view._commandSource is { } source)
            {
                CheckBorrowedExportRead(source.Variables, owner);
                source.CancellationToken.ThrowIfCancellationRequested();
            }
        }

        void Select(BindingName name)
        {
            if (selected == null) return;
            selectionMemory?.Grow(BindingNameSelectionBytes);
            selected.Add(name);
        }
    }

    /// <summary>Replaces an export after the lookup has finished borrowing the unpublished snapshot.</summary>
    internal static void SetEnvironmentExport(List<EnvironmentVariable> exports, EnvironmentVariable entry,
        EvaluationMemory memory, MemoryCapacity capacity, CancellationToken cancellationToken)
    {
        for (var i = 0; i < exports.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (exports[i].Name != entry.Name)
                continue;
            exports[i] = entry;
            return;
        }
        AppendEnvironmentExport(exports, entry, (memory, capacity));
    }

    private static void AppendEnvironmentExport(List<EnvironmentVariable> exports, EnvironmentVariable entry,
        (EvaluationMemory Memory, MemoryCapacity Capacity)? resultOwner)
    {
        if (resultOwner is { } owner && exports.Count == exports.Capacity)
        {
            var previous = exports.Capacity;
            var capacity = previous == 0 ? 4 : checked(2 * previous);
            owner.Memory.Charge(owner.Capacity, MemoryCapacity.ArrayBackingBytes<EnvironmentVariable>(capacity));
            exports.Capacity = capacity;
            if (previous != 0)
                owner.Capacity.Resize(owner.Capacity.Bytes - MemoryCapacity.ArrayBackingBytes<EnvironmentVariable>(previous));
        }
        exports.Add(entry);
    }

    /// <summary>
    /// Returns true when a name is readonly (after nameref resolution).
    /// </summary>
    public bool IsReadonly(BindingName name) => !name.IsEmpty
        && (IsReadonlyBinding(name) || TryResolveBinding(name, selectOwner: null, out var binding) && IsReadonlyReferent(name, binding));

    /// <summary>Checks the reached write binding while a nameref keeps its own attributes.</summary>
    internal bool IsReadonlyWriteTarget(BindingName name, out VariableBinding? binding)
    {
        if (!TryResolveBinding(name, selectOwner: null, out var reached))
        {
            binding = null;
            return IsReadonlyBinding(name);
        }
        binding = reached;
        return reached.Owner.IsReadonlyBinding(reached.Name);
    }

    /// <summary>
    /// Marks the selected whole binding as readonly, including an uninitialized nameref.
    /// </summary>
    /// <remarks>A circular reference or an element reference selects the original name.</remarks>
    public void SetReadonly(BindingName name)
    {
        if (name.IsEmpty)
            return;

        var target = TryResolveBinding(name, selectOwner: null, out var binding)
            && binding.Reference.Kind == VariableReferenceKind.Name ? binding.Name : name;
        SetReadonlyBinding(target);
    }

    /// <summary>
    /// Returns true when a name is exported.
    /// </summary>
    public bool IsExported(BindingName name) => IsExported(name, detachBorrowed: true);

    internal bool IsExported(BindingName name, bool detachBorrowed) =>
        !name.IsEmpty && TryGetBinding(name, detachBorrowed, out var slot) && (slot.Attributes & BindingAttributes.Exported) != 0;

    /// <summary>
    /// Marks or unmarks a name as exported.
    /// </summary>
    public void SetExported(BindingName name, bool exported)
    {
        if (name.IsEmpty)
            return;

        SetAttribute(name, BindingAttributes.Exported, exported);
    }

    internal void ExportAssignedBinding(BindingName name) =>
        UpdateBindingAttributes(name, BindingAttributes.Exported, BindingAttributes.None);

    /// <summary>
    /// Resolves whole bindings, leaving element selection to the scoped evaluator.
    /// </summary>
    /// <remarks>An uninitialized nameref resolves successfully with an empty scalar or array destination.</remarks>
    private bool TryResolveWholeName(BindingName name, out BindingName resolved) =>
        TryResolveWholeName(name, out resolved, out _);

    private bool TryResolveWholeName(BindingName name, out BindingName resolved, out VariableBinding binding)
    {
        resolved = name;
        if (!TryResolveBinding(name, selectOwner: null, BindingResolution.Referent, namerefScope: null,
            refreshBashCommand: false, out binding, out var terminalNamerefWithoutReference))
            return false;
        if (binding.Reference.Kind != VariableReferenceKind.Name)
            return false;
        resolved = terminalNamerefWithoutReference ? BindingName.Empty : binding.Name;
        return true;
    }
}

/// <summary>
/// Describes the kind of array stored.
/// </summary>
public enum ArrayKind
{
    Indexed,
    Associative
}

/// <summary>
/// Holds an array value (indexed or associative).
/// </summary>
public readonly record struct ArrayValue(
    ArrayKind Kind,
    IReadOnlyList<ShellValue>? Indexed,
    IReadOnlyDictionary<ShellValue, ShellValue>? Associative);

/// <summary>
/// Flags controlling unset behavior.
/// </summary>
[Flags]
public enum UnsetFlags
{
    None = 0,
    ScalarOnly = 1,
    ArrayOnly = 2,
    NamerefOnly = 4
}
