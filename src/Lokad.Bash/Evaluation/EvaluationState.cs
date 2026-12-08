using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Threading;
using Lokad.Bash.Commands;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

/// <summary>Classifies expansion failures by their unwind and recovery behavior.</summary>
internal enum ExpansionFailureKind
{
    Arithmetic,
    /// <summary>A generated word fails substitution parsing and discards its command unit.</summary>
    WordSyntax,
    /// <summary>A pathname pattern selected by failglob has no matches.</summary>
    PathnameNoMatch,
    /// <summary>A reached parenthesized substitution has invalid rendered syntax.</summary>
    CommandSubstitutionSyntax,
    /// <summary>A reached substitution ends in a bare pipeline prefix with errexit disabled.</summary>
    BarePipelinePrefixSyntax,
    /// <summary>Rereading rendered capture or array syntax terminates the current reader.</summary>
    ReaderSyntax,
    Parameter,
    /// <summary>An invalid parameter target discards the current command unit.</summary>
    ParameterTarget,
    /// <summary>A reached error-if-unset parameter expansion.</summary>
    RequiredParameter,
    /// <summary>A reached read of an unbound parameter with nounset active.</summary>
    UnboundParameter,
    /// <summary>An absent array length discards the current unit in a continuing reader.</summary>
    UnboundArrayLength,
    /// <summary>A present value reached an invalid parameter transformation.</summary>
    InvalidParameterTransform,
    /// <summary>An errexit-enabled file substitution could not open its input.</summary>
    InputSubstitution,
    Assignment,
    /// <summary>An integer binding's operand failed arithmetic evaluation.</summary>
    IntegerAssignment,
    /// <summary>Arithmetic selection of an indexed array element failed.</summary>
    ArrayIndex,
    /// <summary>A read rejected an array subscript while the reader had errexit active.</summary>
    ArrayRead,
    /// <summary>A compound initializer rejected an array selector with errexit active.</summary>
    CompoundArrayIndex,
    /// <summary>A reached parameter-default write failed after its operand expanded.</summary>
    ParameterDefaultAssignment,
    /// <summary>A parameter-default assignment rejected an unset nameref target (status 2).</summary>
    NamerefDefault,
    /// <summary>A direct write failed; eval/source can return control to their caller.</summary>
    AssignmentTarget,
    /// <summary>An invalid command in a GLOBIGNORE pattern terminates an errexit-enabled shell.</summary>
    GlobIgnoreSyntax,
    /// <summary>A trace prompt terminates evaluation before the traced effect.</summary>
    TracePrefix,
    /// <summary>Arithmetic in a trace operand rejects a tested reader unit.</summary>
    TraceOperandArithmetic
}

internal readonly record struct ExpansionFailure(ExpansionFailureKind Kind, int ExitCode)
{
    internal ExpansionFailure(ExpansionFailureKind kind)
        : this(kind, kind == ExpansionFailureKind.NamerefDefault ? 2 : 1) { }

    internal bool IsTerminalParameterFailure =>
        Kind is ExpansionFailureKind.RequiredParameter or ExpansionFailureKind.UnboundParameter
            or ExpansionFailureKind.InvalidParameterTransform;

    internal bool InTraceOperand { get; init; }

    // A local option scope may be restored before the loaded script reader handles the failure.
    internal bool CanResumeUntestedUnit { get; init; }

    // Argument expansion in a direct pipeline stage precedes the child boundary that resets EXIT.
    internal bool UseInheritedPipelineExitAction { get; init; }

    // A terminal parameter failure with errexit off exits through the active loaded readers.
    internal bool UnwindsLoadedReader { get; init; }

    // Carries the command-string exit status through loaded-reader cleanup.
    internal bool ExitsCommandString { get; init; }
}

internal enum ExpansionErrorKind
{
    General,
    HereDocumentSyntax,
    HereDocumentReaderSyntax,
    HereDocumentArithmeticHeader,
    HereDocumentNestedSyntax,
    HereDocumentWordSyntax,
    HereDocumentMissingBrace,
    HereDocumentParameter
}

[Flags]
internal enum FunctionAttributes
{
    None = 0, Readonly = 1, Exported = 2,
    Capitalize = (int)Variables.BindingAttributes.Capitalize,
    Lowercase = (int)Variables.BindingAttributes.Lowercase,
    Uppercase = (int)Variables.BindingAttributes.Uppercase
}

internal enum FunctionDisplayStyle { Name, Attributes, Definition, DefinitionWithAttributes }

/// <summary>Immutable runtime binding; child evaluations may share it until an attribute or definition changes.</summary>
internal sealed record FunctionBinding
{
    public FunctionDefinition Definition { get; }
    public SourceMemory? SourceMemory { get; }
    internal CommandCoordinates Coordinates { get; init; }
    public FunctionAttributes Attributes { get; init; }

    // Attribute copies and child evaluations share this cell, including before its first publication.
    private readonly ExportCache _exportCache;

    public FunctionBinding(FunctionDefinition definition, FunctionAttributes attributes, SourceMemory? sourceMemory,
        EvaluationMemory memory)
    {
        Definition = definition;
        SourceMemory = sourceMemory;
        Attributes = attributes;
        _exportCache = new ExportCache(memory);
    }

    /// <summary>Acquires namespace or command ownership while another owner is live, or for a new binding.</summary>
    public void Retain()
    {
        SourceMemory?.Retain();
        _exportCache.Retain();
    }

    public void Release()
    {
        _exportCache.Release();
        SourceMemory?.Release();
    }

    /// <summary>Retains the selected binding through preparation, execution and cleanup.</summary>
    public readonly struct Borrow : IDisposable
    {
        private readonly FunctionBinding? _binding;
        public Borrow(FunctionBinding? binding)
        {
            _binding = binding;
            binding?.Retain();
        }
        public void Dispose() => _binding?.Release();
    }

    /// <summary>Retains a bounded serialization under its creator's owner, shared by attribute copies.</summary>
    /// <remarks>The caller holds namespace or borrow ownership through consumption of the returned bytes.</remarks>
    internal bool TryGetExport(int maximumBytes, out ExportedFunction export, out bool hasDecodedNulCapture)
    {
        export = default;
        hasDecodedNulCapture = false;
        var cached = Volatile.Read(ref _exportCache.Value);
        if (cached == null)
        {
            var memory = _exportCache.Memory.Budget.CreateScope();
            var published = false;
            try
            {
                _ = memory.Reserve(192); // Cache/scope/result metadata and backing-array headers.
                using var output = new BoundedByteMemoryBuilder(0, Math.Min(maximumBytes, Parser.MaximumScriptBytes), memory);
                if (!SyntaxRenderer.TryAppendExport(Definition, output, out var damagedCapture)) return false;
                var rendered = new CachedExport(new ExportedFunction(output.ToMemory()), damagedCapture, memory);
                // Concurrent first readers may render independently; no evaluator waits for another one.
                cached = Interlocked.CompareExchange(ref _exportCache.Value, rendered, null);
                if (cached == null)
                {
                    _ = output.DetachSnapshot();
                    cached = rendered;
                    published = true;
                }
            }
            finally { if (!published) memory.Dispose(); }
        }
        if (cached.Export.Source.Length > maximumBytes) return false;
        export = cached.Export;
        hasDecodedNulCapture = cached.HasDecodedNulCapture;
        return true;
    }

    private sealed class ExportCache(EvaluationMemory memory)
    {
        // Resolve Budget at publication: Engine installs it after host-provided definitions are imported.
        public EvaluationMemory Memory => memory;
        public CachedExport? Value;
        private int _references;
        public void Retain() => Interlocked.Increment(ref _references);
        public void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0)
                Interlocked.Exchange(ref Value, null)?.Memory.Dispose();
        }
    }

    private sealed record CachedExport(ExportedFunction Export, bool HasDecodedNulCapture, IMemoryScope Memory);

    /// <remarks>False leaves partial output; callers must discard it.</remarks>
    public bool TryAppend(ByteMemoryBuilder output, FunctionDisplayStyle style)
    {
        if (style is FunctionDisplayStyle.Definition or FunctionDisplayStyle.DefinitionWithAttributes)
        {
            if (!SyntaxRenderer.TryAppend(Definition, output)) return false;
            if (style == FunctionDisplayStyle.Definition || Attributes == FunctionAttributes.None) return true;
        }
        var declaration = "declare -f"u8;
        Span<byte> prefix = stackalloc byte[declaration.Length + 6]; // Five flags and a space.
        var prefixLength = 0;
        if (style != FunctionDisplayStyle.Name)
        {
            declaration.CopyTo(prefix);
            prefixLength = declaration.Length;
            if (Attributes.HasFlag(FunctionAttributes.Readonly)) prefix[prefixLength++] = (byte)'r';
            if (Attributes.HasFlag(FunctionAttributes.Exported)) prefix[prefixLength++] = (byte)'x';
            if (Attributes.HasFlag(FunctionAttributes.Capitalize)) prefix[prefixLength++] = (byte)'c';
            if (Attributes.HasFlag(FunctionAttributes.Lowercase)) prefix[prefixLength++] = (byte)'l';
            if (Attributes.HasFlag(FunctionAttributes.Uppercase)) prefix[prefixLength++] = (byte)'u';
            prefix[prefixLength++] = (byte)' ';
        }

        var name = Definition.Name.Value.Bytes.Span;
        var length = (long)prefixLength + name.Length + 1;
        if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes || !output.CanAppend((int)length))
            return false;

        var row = output.AppendSpan((int)length, exactCapacity: true);
        prefix[..prefixLength].CopyTo(row);
        name.CopyTo(row[prefixLength..]);
        row[^1] = (byte)'\n';
        return true;
    }
}

/// <summary>
/// Holds mutable evaluation state that is independent of operation execution.
/// </summary>
internal sealed partial class EvaluationState
{
    /// <summary>
    /// Stores the pending expansion exit code and its origin until preparation handles the failure.
    /// </summary>
    private (int ExitCode, ExpansionErrorKind Kind)? _pendingExpansionError;

    /// <summary>Stops preparation before later operands or command effects after an expansion failure.</summary>
    public bool HasPendingExpansionError => _pendingExpansionError.HasValue;

    /// <summary>A rejected here-document capture left temporary command prefixes out of ordinary builtin lookup.</summary>
    internal bool SuppressTemporaryLookup { get; set; }

    /// <summary>Fatal noninteractive expansion failures cannot be consumed by an OR-list or negation.</summary>
    public ExpansionFailure? FatalExpansion { get; set; }

    /// <summary>An exec invocation ended the shell; cleanup has run or been discarded, and enclosing timers cannot print.</summary>
    public bool ExitedThroughExec { get; set; }

    /// <summary>The active command label before a simple command publishes its own name.</summary>
    internal ShellValue PreparationDiagnosticName { get; set; }

    /// <summary>Borrows an invocation's name through execution and clears the label when it completes.</summary>
    internal readonly struct CommandDiagnosticScope : IDisposable
    {
        private readonly EvaluationState _state;

        internal CommandDiagnosticScope(EvaluationState state, ShellValue name)
        {
            _state = state;
            state.PreparationDiagnosticName = name;
        }

        public void Dispose() => _state.PreparationDiagnosticName = default;
    }

    // Embedded and kept private so mutable scope state cannot escape as a value copy.
    private RedirectionState _redirections;

    /// <summary>
    /// Stores entries in reverse logical order, with the current directory at the end.
    /// </summary>
    private readonly List<DirectoryStackEntry> _directoryStack;
    private long _ownedDirectoryPathBytes;
    private const int ResolvedPathValueOverheadBytes = 64;
    private EvaluationMemory? _shellMemory;
    private DirectoryStackListing? _directoryListing;
    // Forks can carry an identity without retaining a parent's listing backing.
    private object? _directoryListingVersion;
    private int _directoryListingChangedFrom = int.MaxValue;
    private HashSet<int>? _directoryListingChangedSlots;

    private sealed record ResolvedDirectoryPath(ShellPath Path, ShellValue Value);

    /// <summary>Retained listing order with immutable path bytes and shared versioned nodes.</summary>
    internal sealed record DirectoryStackListing(ImmutableList<ShellValue> Values, long PathBytes, object Version)
    {
        internal long EstimatedMemoryBytes => EstimateNodes(Values.Count) + PathBytes;
        internal static long EstimateNodes(int count) => 64L + 64L * count;

        internal IEnumerable<KeyValuePair<long, ShellValue?>> Entries
        {
            get
            {
                var position = 0L;
                foreach (var value in Values)
                    yield return KeyValuePair.Create(position++, (ShellValue?)value);
            }
        }
    }

    internal readonly struct DirectoryStackEntry
    {
        // Both forms use a path reference and an ownership estimate.
        private readonly object _path;

        private DirectoryStackEntry(object path, long ownedBytes)
        {
            _path = path;
            OwnedBytes = ownedBytes;
        }

        internal ShellPath? Path => (_path as ResolvedDirectoryPath)?.Path;
        internal ShellValue Value => _path is ResolvedDirectoryPath resolved ? resolved.Value : DeferredPath;
        internal ShellValue DeferredPath => ShellValue.FromBytes((byte[])_path);
        internal long OwnedBytes { get; }

        internal static DirectoryStackEntry Resolved(ShellPath path)
        {
            var value = ShellValue.FromText(path.Path);
            return new(new ResolvedDirectoryPath(path, value),
                48L + 2L * path.Path.Length + ResolvedPathValueOverheadBytes + value.Bytes.Length);
        }

        internal object PathIdentity => _path;
        internal static DirectoryStackEntry Deferred(byte[] path, long ownedBytes) => new(path, ownedBytes);
        internal DirectoryStackEntry Borrow() => new(_path, 0);
    }

    /// <summary>One function namespace for invocation, attributes and inspection; independent of variables.</summary>
    private readonly Dictionary<ShellValue, int> _functions = [];
    // A bit stays set until the namespace is retired. Alias collisions and unsets still use live lookup.
    private ulong _possibleBuiltinShadows;
    private readonly List<FunctionSlot> _functionSlots = [];
    private const int FunctionSlotsPerBlock = 64;
    private const uint InitialFunctionBucketCount = 512;
    private uint _functionBucketCount = InitialFunctionBucketCount;
    private long _functionInsertionSequence;
    private bool _oddFunctionRehash;
    private readonly List<FunctionSlotMasks> _functionSlotMasks = [];
    // A single block is cheap to scan. Index larger namespaces so forks skip empty blocks.
    private SortedSet<int>? _occupiedFunctionBlocks;
    private readonly SortedSet<int> _exportedFunctionBlocks = [];
    private int _freeFunctionSlot = -1;
    private int _functionCapacity;
    private int _exportedFunctionCount;
    private FunctionBinding[]? _exportedFunctions;
    private IMemoryReservation? _exportedFunctionsMemory;

    private readonly struct FunctionSlot
    {
        private readonly int _exportIndexOrNextFreeSlot;

        private FunctionSlot(FunctionBinding? binding, int index, long insertionRank)
        {
            Binding = binding;
            _exportIndexOrNextFreeSlot = index;
            InsertionRank = insertionRank;
        }

        public FunctionBinding? Binding { get; }
        public long InsertionRank { get; }

        public static FunctionSlot Occupied(FunctionBinding binding, long insertionRank) =>
            new(binding, -1, insertionRank);

        public static FunctionSlot Vacant(int nextFreeSlot) => new(null, nextFreeSlot, 0);

        public FunctionBinding GetBinding() => Binding ?? throw new InvalidOperationException("The function slot is empty.");

        public int ExportIndex
        {
            get
            {
                Debug.Assert(Binding != null && _exportIndexOrNextFreeSlot >= 0);
                return _exportIndexOrNextFreeSlot;
            }
        }

        public int NextFreeSlot
        {
            get
            {
                Debug.Assert(Binding == null);
                return _exportIndexOrNextFreeSlot;
            }
        }

        public FunctionSlot WithBinding(FunctionBinding binding)
        {
            Debug.Assert(Binding != null);
            return new FunctionSlot(binding, _exportIndexOrNextFreeSlot, InsertionRank);
        }

        public FunctionSlot WithExportIndex(int exportIndex)
        {
            Debug.Assert(Binding != null);
            return new FunctionSlot(Binding, exportIndex, InsertionRank);
        }
    }

    private readonly record struct FunctionSlotMasks(ulong Occupied, ulong Exported);

    // The capacity estimate covers the name map, slots, and membership indexes.
    // The live-binding estimate covers binding and cache-cell metadata.
    private const long FunctionCapacityBytesPerSlot = 136;
    private const long FunctionBindingBytes = 128;
    internal const long FunctionPublicationBytes = FunctionCapacityBytesPerSlot + FunctionBindingBytes;

    internal long EstimatedFunctionMemoryBytes => EstimateFunctionMemoryBytes(_functionCapacity, _functions.Count);

    private static long _lastShellIdentity;

    // A fork keeps the original identity for $$ and receives its own BASHPID.
    internal long ShellIdentity { get; private set; }
    internal long CurrentShellIdentity { get; private set; }

    internal void InheritReplacementShellIdentity(long identity) => ShellIdentity = CurrentShellIdentity = identity;

    private static long EstimateFunctionMemoryBytes(int capacity, int count) =>
        FunctionCapacityBytesPerSlot * capacity + FunctionBindingBytes * count;

    public EvaluationState(
        ParsedScript script,
        ShellPath currentDirectory,
        DescriptorTable? inheritedDescriptorTable)
        : this(script, new RedirectionState(inheritedDescriptorTable), new List<DirectoryStackEntry>(1) { DirectoryStackEntry.Resolved(currentDirectory) })
    {
        _ownedDirectoryPathBytes = _directoryStack[^1].OwnedBytes;
    }

    private EvaluationState(ParsedScript script, RedirectionState redirections, List<DirectoryStackEntry> directoryStack)
    {
        Script = script;
        _redirections = redirections;
        _directoryStack = directoryStack;
        InheritReplacementShellIdentity(Interlocked.Increment(ref _lastShellIdentity));
    }

    /// <summary> Stores the parsed script for the lifetime of the evaluation. </summary>
    public ParsedScript Script { get; }

    /// <summary>
    /// Last shell-visible status, including completed substitutions used by later expansions; null before execution.
    /// </summary>
    public int? LastExitCode { get; set; }
    internal int FunctionBraceLine { get; set; }
    internal long CommandNumber { get; set; }

    /// <summary>The shell's errexit option; tested execution contexts suppress its effect without changing it.</summary>
    internal ShellOption EnabledOptions { get; set; } = ShellOptions.Default;
    internal LogicalDescriptor? TraceDescriptor { get; set; }
    internal ShellValue? PendingTraceDescriptor { get; set; }
    public bool ErrexitEnabled
    {
        get => HasOption(ShellOption.Errexit);
        set => SetOption(ShellOption.Errexit, value);
    }
    internal bool InheritErrexit
    {
        get => HasOption(ShellOption.InheritErrexit);
        set => SetOption(ShellOption.InheritErrexit, value);
    }
    internal bool LocalVariableInheritance => HasOption(ShellOption.LocalVariableInheritance);
    internal bool NoExecEnabled => (EnabledOptions & ShellOption.NoExec) != 0;

    private bool _borrowedPrefixDotglob;
    internal ShellOption ExpansionOptions => HasOption(ShellOption.Dotglob)
        ? EnabledOptions | ShellOption.Dotglob : EnabledOptions;

    internal bool HasOption(ShellOption option) => (EnabledOptions & option) != 0
        || (option & ShellOption.Dotglob) != 0 && (_borrowedPrefixDotglob || ExpandingGlobIgnore is { Dotglob: true });

    internal void SetOption(ShellOption option, bool enabled)
    {
        if (option == ShellOption.Dotglob)
            _borrowedPrefixDotglob = false;
        EnabledOptions = enabled ? EnabledOptions | option : EnabledOptions & ~option;
    }

    private readonly record struct BashOptionProjection(ShellOption Flags, ShellValue Value, long OwnedBytes);
    private BashOptionProjection _bashOptionProjection;
    private ShellOption _publishedBashOptions = ShellOptions.DefaultBashFlags;

    // Named shopt updates capture the effective dotglob setting before a temporary filter retires.
    internal void PublishBashOptions() => _publishedBashOptions = ShellOptions.SelectBashFlags(ExpansionOptions);

    /// <summary>Formats the last published shopt options on demand.</summary>
    internal ShellValue ReadBashOptions()
    {
        var flags = _publishedBashOptions;
        if (_bashOptionProjection.Flags != flags)
        {
            var value = ShellOptions.FormatBashBinding(flags, _shellMemory, out var ownedBytes);
            _bashOptionProjection = new(flags, value, ownedBytes);
        }
        return _bashOptionProjection.Value;
    }

    private ShellValue _globIgnore;
    // Frozen when published. A fork can borrow the ranges with their source value.
    private List<Range>? _globIgnoreRanges;
    // Prefix expansion borrows from the current command while variable lookup still uses its own scope.
    private GlobIgnorePrefix? ExpandingGlobIgnore =>
        _shellMemory?.ActiveCommand is { ExpandingGlobIgnorePrefix: true } command ? command.PreparedGlobIgnorePrefix : null;
    internal ShellValue GlobIgnore => ExpandingGlobIgnore?.Value ?? _globIgnore;
    private List<Range>? SelectedGlobIgnoreRanges => ExpandingGlobIgnore is { } prefix ? prefix.Ranges : _globIgnoreRanges;
    internal IReadOnlyList<Range>? GlobIgnoreRanges => SelectedGlobIgnoreRanges;

    private long RetainedGlobIgnoreBytes => Variables.EstimateValueBytes(_globIgnore)
        + (_globIgnoreRanges == null ? 0 : 32 + MemoryCapacity.ArrayBackingBytes<Range>(_globIgnoreRanges.Capacity));

    internal readonly record struct GlobIgnorePrefix(ShellValue Value, List<Range>? Ranges, bool Dotglob);

    internal void PrepareGlobIgnorePrefix(ShellValue value, EvaluationMemory memory)
    {
        if (memory.ActiveCommand is not { } command)
            return;
        if (ExpandingGlobIgnore is { } previous && SameGlobIgnoreValue(previous.Value, value))
            return;
        var ranges = command.PreparedGlobIgnorePrefix == null && SameGlobIgnoreValue(_globIgnore, value) && _globIgnoreRanges != null
            ? _globIgnoreRanges : GlobIgnorePatterns.PrepareQuotedCommandRanges(value, memory);
        command.PreparedGlobIgnorePrefix = new(value, ranges, !value.IsEmpty || HasOption(ShellOption.Dotglob));
        command.ExpandingGlobIgnorePrefix = true;
    }

    internal void FinishGlobIgnorePrefixExpansion()
    {
        if (_shellMemory?.ActiveCommand is { } command)
            command.ExpandingGlobIgnorePrefix = false;
    }

    internal void RestoreUnusedGlobIgnorePrefix(Variables caller)
    {
        if (_shellMemory?.ActiveCommand is not { PreparedGlobIgnorePrefix: { } prefix } command)
            return;
        command.PreparedGlobIgnorePrefix = null;
        ApplyGlobIgnore(caller.TryGetExpansionValue(Variables.GlobIgnoreName, out var value) ? value : null, prefix);
    }

    internal void RefreshGlobIgnore(ShellValue? selected, bool activatePrefix = false)
    {
        GlobIgnorePrefix? prefix = null;
        if (_shellMemory?.ActiveCommand is { } command && (activatePrefix || command.ExpandingGlobIgnorePrefix))
        {
            // A reached write replaces the temporary selection, including a write of the caller's old value.
            prefix = command.PreparedGlobIgnorePrefix;
            command.PreparedGlobIgnorePrefix = null;
            command.ExpandingGlobIgnorePrefix = false;
        }
        ApplyGlobIgnore(selected, prefix);
    }

    private void ApplyGlobIgnore(ShellValue? selected, GlobIgnorePrefix? previous)
    {
        var value = selected.GetValueOrDefault();
        if (!SameGlobIgnoreValue(_globIgnore, value))
        {
            if (!value.IsEmpty)
            {
                var bytes = Variables.EstimateValueBytes(value);
                if (value.TryGetCompactArrayCapacity(out _))
                    _shellMemory?.PrepareRetainedStorage(Math.Max(0, bytes - Variables.EstimateValueBytes(_globIgnore)));
                else
                {
                    _shellMemory?.PrepareRetainedStorage(bytes);
                    value = ShellValue.FromBytes(value.Bytes.ToArray());
                }
            }
            // The binding has already been changed. Publish its spelling before preparing derived ranges.
            _globIgnore = value;
            _globIgnoreRanges = null;
        }
        if (!selected.HasValue || !value.IsEmpty)
            SetOption(ShellOption.Dotglob, !value.IsEmpty);
        else if (previous is { Dotglob: true })
            SetOption(ShellOption.Dotglob, true);
        if (previous is { } prepared && SameGlobIgnoreValue(prepared.Value, value))
            _globIgnoreRanges = prepared.Ranges;
        else if ((_globIgnoreRanges == null || previous.HasValue) && _shellMemory is { } memory)
            _globIgnoreRanges = GlobIgnorePatterns.PrepareQuotedCommandRanges(_globIgnore, memory);
    }

    private static bool SameGlobIgnoreValue(ShellValue left, ShellValue right) =>
        left.Bytes.Equals(right.Bytes) || left.Bytes.Span.SequenceEqual(right.Bytes.Span);

    internal bool UsesCommandStringExpansionExit { get; set; }
    internal LaunchEnvironment CommandLaunchEnvironment { get; private set; }
    internal enum LaunchEnvironment { Ordinary, Pipeline, Parenthesized }
    internal ShellForkKind? ForkKind { get; private init; }
    internal bool KeepsLocalsOnErrexit => ForkKind is ShellForkKind.Subshell or ShellForkKind.PipelineSimpleCommand;

    /// <summary>
    /// Assignment status from the last substitution in the current simple command; null means none ran.
    /// Reset at command entry and do not copy into nested evaluation state.
    /// </summary>
    public int? LastCommandSubstitutionExitCode { get; set; }

    /// <summary>
    /// Stores the current working directory; initialized to "/" and updated by directory-changing builtins.
    /// </summary>
    public ShellPath CurrentDirectory => _directoryStack[^1].Path
        ?? throw new InvalidOperationException("The working directory must be resolved.");

    internal int DirectoryStackCount => _directoryStack.Count;
    internal DirectoryStackEntry GetDirectoryStackEntry(int index) => _directoryStack[DirectoryStackSlot(index)];
    internal long RetainedDirectoryStackBytes => checked(EstimateDirectoryStackBytes(_directoryStack.Capacity)
        + _ownedDirectoryPathBytes + (_directoryListing?.EstimatedMemoryBytes ?? 0)
        + 24L * (_directoryListingChangedSlots?.EnsureCapacity(0) ?? 0));
    internal long RetainedShellStorageBytes =>
        checked(RetainedDirectoryStackBytes + RetainedGlobIgnoreBytes + _bashOptionProjection.OwnedBytes + _bashCommand.OwnedBytes);

    private static long EstimateDirectoryStackBytes(int capacity) => 32L + 16L * capacity;
    private int DirectoryStackSlot(int index) => _directoryStack.Count - 1 - index;

    internal void SetShellMemory(EvaluationMemory memory) => _shellMemory = memory;

    internal void PrepareVariableValueStorage(long bytes) => _shellMemory?.PrepareRetainedStorage(bytes);

    /// <summary>Refreshes only the changed slots of the listing projection.</summary>
    internal DirectoryStackListing ReadDirectoryStackListing(DirectoryStackListing? previousRead)
    {
        if (_directoryListing is { } previous && _directoryListingChangedFrom == int.MaxValue
            && _directoryListingChangedSlots is not { Count: > 0 })
        {
            Admit(previous, stateIncrease: 0);
            _directoryListingVersion = previous.Version;
            return previous;
        }

        var count = _directoryStack.Count;
        var shared = _directoryListing == null ? 0
            : Math.Min(_directoryListingChangedFrom, Math.Min(count, _directoryListing.Values.Count));
        var inherited = _directoryListing == null && previousRead is { } saved
            && ReferenceEquals(saved.Version, _directoryListingVersion) ? saved : null;
        ImmutableList<ShellValue> values;
        if (inherited != null)
        {
            _shellMemory?.CancellationToken.ThrowIfCancellationRequested();
            values = inherited.Values;
        }
        else if (shared == 0 || _directoryListing == null)
        {
            _shellMemory?.Charge(128L + 96L * count);
            values = ImmutableList.CreateRange(ValuesFromTop(0));
        }
        else
        {
            var old = _directoryListing.Values;
            var dirty = _directoryListingChangedSlots?.Count ?? 0;
            var tailChanged = shared < count || shared < old.Count;
            var depth = BitOperations.Log2((uint)Math.Max(count, old.Count)) + 1;
            var paths = (long)depth * (dirty + (tailChanged ? 2L : 0L)) * 3;
            _shellMemory?.Charge(128L + 96L * (count - shared)
                + 64L * Math.Min(paths, (long)count + old.Count));
            var builder = old.ToBuilder();
            if (_directoryListingChangedSlots is { Count: > 0 } slots)
                foreach (var slot in slots)
                {
                    _shellMemory?.CancellationToken.ThrowIfCancellationRequested();
                    if (slot < shared)
                        builder[old.Count - 1 - slot] = _directoryStack[slot].Value;
                }
            if (tailChanged)
            {
                if (shared < old.Count)
                    builder.RemoveRange(0, old.Count - shared);
                builder.InsertRange(0, ValuesFromTop(shared));
            }
            values = builder.ToImmutable();
        }
        var listing = new DirectoryStackListing(values, _ownedDirectoryPathBytes, inherited?.Version ?? new object());
        Admit(listing, listing.EstimatedMemoryBytes - (_directoryListing?.EstimatedMemoryBytes ?? 0));
        _directoryListing = listing;
        _directoryListingVersion = listing.Version;
        _directoryListingChangedFrom = int.MaxValue;
        if (_directoryListingChangedSlots is { } changed && changed.EnsureCapacity(0) <= 4L * count)
            changed.Clear();
        else
            _directoryListingChangedSlots = null;
        return listing;

        void Admit(DirectoryStackListing next, long stateIncrease)
        {
            var bindingIncrease = next.EstimatedMemoryBytes - (previousRead?.EstimatedMemoryBytes ?? 0);
            var additional = Math.Max(0, stateIncrease) + Math.Max(0, bindingIncrease);
            if (additional != 0)
                _shellMemory?.PrepareRetainedStorage(additional);
        }

        IEnumerable<ShellValue> ValuesFromTop(int firstSharedSlot)
        {
            for (var slot = _directoryStack.Count - 1; slot >= firstSharedSlot; slot--)
            {
                _shellMemory?.CancellationToken.ThrowIfCancellationRequested();
                yield return _directoryStack[slot].Value;
            }
        }
    }

    internal void ClearDirectoryListingTracking()
    {
        _directoryListing = null;
        _directoryListingVersion = null;
        _directoryListingChangedFrom = int.MaxValue;
        _directoryListingChangedSlots = null;
    }

    private void MarkDirectoryListingRange(int slot)
    {
        _directoryListingVersion = null;
        if (_directoryListing != null)
            _directoryListingChangedFrom = Math.Min(_directoryListingChangedFrom, slot);
    }

    private void MarkDirectoryListingSlot(int slot)
    {
        _directoryListingVersion = null;
        if (_directoryListing == null || slot >= _directoryListingChangedFrom)
            return;
        _directoryListingChangedSlots ??= [];
        _shellMemory?.Workspace.PrepareSetCapacity(_directoryListingChangedSlots, slot, bytesPerEntry: 24);
        _directoryListingChangedSlots.Add(slot);
    }

    internal int FunctionCount => _functions.Count;
    internal bool HasExportedFunctions => _exportedFunctionCount != 0;

    // An inherited local can reuse the flattened export until a binding changes the environment.
    internal long ExportEnvironmentRevision { get; private set; }
    internal void InvalidateExportEnvironment() => ExportEnvironmentRevision++;

    internal bool MightShadowBuiltin(BuiltinKind kind) => (_possibleBuiltinShadows & (1UL << (int)kind)) != 0;

    internal bool TryGetFunction(ShellValue name, [NotNullWhen(true)] out FunctionBinding? binding)
    {
        var found = _functions.TryGetValue(name, out var slot);
        binding = found ? GetFunctionBinding(slot) : null;
        return found;
    }

    internal IEnumerable<KeyValuePair<ShellValue, FunctionBinding>> EnumerateFunctions()
    {
        foreach (var (name, slot) in _functions)
            yield return new KeyValuePair<ShellValue, FunctionBinding>(name, GetFunctionBinding(slot));
    }

    private FunctionBinding GetFunctionBinding(int slot) => _functionSlots[slot].GetBinding();

    internal void SortFunctionImports(BashCommandInheritance.ImportEntry[] entries, EvaluationMemory memory)
    {
        const int StackKeyLimit = 32;
        // Keep the existing transient admission before constructing and sorting the keys.
        using var scratch = memory.Budget.Reserve(MemoryCapacity.ArrayBackingBytes<(uint, long)>(entries.Length));
        Span<(uint Bucket, long Chain)> order = entries.Length <= StackKeyLimit
            ? stackalloc (uint, long)[entries.Length] : new (uint, long)[entries.Length];
        var index = 0;
        // The export payload was built in this same slot order.
        if (_exportedFunctionBlocks.Count == 1)
            FillOrder(_exportedFunctionBlocks.Min, order);
        else
            foreach (var block in _exportedFunctionBlocks)
                FillOrder(block, order);
        order.Sort(entries.AsSpan());

        void FillOrder(int block, Span<(uint Bucket, long Chain)> keys)
        {
            var first = block * FunctionSlotsPerBlock;
            var mask = _functionSlotMasks[block].Exported;
            while (TryTakeFunctionSlot(first, ref mask, out var slot))
            {
                // Bash's function table uses FNV-1 with signed bytes on the pinned builds.
                var hash = 2166136261u;
                foreach (var value in GetFunctionBinding(slot).Definition.Name.Value.Bytes.Span)
                    hash = unchecked((hash * 16777619u) ^ (uint)(sbyte)value);

                var rank = _functionSlots[slot].InsertionRank;
                keys[index++] = (hash & (_functionBucketCount - 1), _oddFunctionRehash ? rank : -rank);
            }
        }
    }

    /// <summary>Borrows the current export selection in function namespace order.</summary>
    internal ReadOnlySpan<FunctionBinding> GetExportedFunctions(EvaluationMemory memory)
    {
        var count = _exportedFunctionCount;
        if (count == 0)
            return [];
        if (_exportedFunctions is { } cached)
            return cached;

        var reservation = memory.Budget.Reserve(MemoryCapacity.ArrayBackingBytes<FunctionBinding>(count));
        try
        {
            var selected = new FunctionBinding[count];
            var index = 0;
            foreach (var slot in EnumerateExportedFunctionSlots())
            {
                var occupied = _functionSlots[slot];
                var binding = occupied.GetBinding();
                _functionSlots[slot] = occupied.WithExportIndex(index);
                selected[index++] = binding;
            }
            _exportedFunctionsMemory = reservation;
            _exportedFunctions = selected;
            return selected;
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    private IEnumerable<int> EnumerateExportedFunctionSlots() =>
        EnumerateFunctionSlots(_exportedFunctionBlocks, exported: true);

    private IEnumerable<int> EnumerateFunctionSlots(SortedSet<int> blocks, bool exported)
    {
        foreach (var block in blocks)
        {
            var first = block * FunctionSlotsPerBlock;
            var membership = _functionSlotMasks[block];
            var mask = exported ? membership.Exported : membership.Occupied;
            while (TryTakeFunctionSlot(first, ref mask, out var slot))
                yield return slot;
        }
    }

    private static bool TryTakeFunctionSlot(int first, ref ulong mask, out int slot)
    {
        if (mask == 0)
        {
            slot = 0;
            return false;
        }
        slot = first + BitOperations.TrailingZeroCount(mask);
        mask &= mask - 1;
        return true;
    }

    /// <summary>Clears the exported subset while an in-process replacement is in flight.</summary>
    internal FunctionExportClear? BeginClearFunctionExports(EvaluationMemory memory, CancellationToken cancellationToken)
    {
        var count = _exportedFunctionCount;
        if (count == 0)
            return null;

        // Both versions can still be held after a nested edit.
        const int bindingPairBytes = 96;
        var staging = memory.Budget.Reserve(checked(64L
            + MemoryCapacity.ArrayBackingBytes<(FunctionBinding, FunctionBinding)>(count)
            + (long)bindingPairBytes * count));
        FunctionExportClear? clear = null;
        try
        {
            var changes = new (FunctionBinding Original, FunctionBinding Cleared)[count];
            var index = 0;
            if (_exportedFunctions is { } cached)
            {
                foreach (var binding in cached)
                    AddClearedBinding(binding);
            }
            else
            {
                foreach (var slot in EnumerateExportedFunctionSlots())
                    AddClearedBinding(GetFunctionBinding(slot));
            }

            cancellationToken.ThrowIfCancellationRequested();
            clear = new FunctionExportClear(this, changes, staging);
            clear.Apply();
            return clear;

            void AddClearedBinding(FunctionBinding binding)
            {
                cancellationToken.ThrowIfCancellationRequested();
                changes[index++] = (binding, binding with { Attributes = binding.Attributes & ~FunctionAttributes.Exported });
            }
        }
        catch
        {
            if (clear == null)
                staging.Dispose();
            else
                clear.Dispose();
            throw;
        }
    }

    /// <summary>Owns both binding versions until the replacement completes or unwinds.</summary>
    internal sealed class FunctionExportClear(EvaluationState owner,
        (FunctionBinding Original, FunctionBinding Cleared)[] changes, IMemoryReservation staging) : IDisposable
    {
        private int _applied;
        private bool _committed;

        internal void Apply()
        {
            for (; _applied < changes.Length; _applied++)
            {
                var (original, cleared) = changes[_applied];
                original.Retain();
                try { owner.SetFunctionBinding(cleared); }
                catch { original.Release(); throw; }
            }
        }

        internal void Commit() => _committed = true;

        public void Dispose()
        {
            try
            {
                while (_applied > 0)
                {
                    var (original, cleared) = changes[--_applied];
                    try
                    {
                        // Earlier commands in an eval can publish edits before a later refusal.
                        var name = original.Definition.Name.Value;
                        if (!_committed && owner.TryGetFunction(name, out var current) && ReferenceEquals(current, cleared))
                            owner.SetFunctionBinding(original);
                    }
                    finally { original.Release(); }
                }
            }
            finally { staging.Dispose(); }
        }
    }

    internal void ReleaseExportedFunctionSelection()
    {
        _exportedFunctions = null;
        _exportedFunctionsMemory?.Dispose();
        _exportedFunctionsMemory = null;
    }

    public ShellTraps? Traps { get; private set; }

    public void SetTrap(TrapCondition condition, ShellValue action, EvaluationMemory memory)
    {
        var traps = Traps ?? new ShellTraps();
        traps.Set(condition, action, memory);
        Traps = traps;
    }

    public void RetireEmptyTraps()
    {
        if (Traps?.CanRetire == true)
            Traps = null;
    }

    public DescriptorTable? CurrentRedirectionTable => _redirections.CurrentTable;

    internal int RedirectionDepth => _redirections.Depth;

    internal RedirectionState.PipelineExitRedirections? CapturePipelineExitRedirections(int depth, bool useInherited,
        EvaluationMemory memory) =>
        _redirections.CaptureForPipelineExit(depth, useInherited, memory);

    internal RedirectionState.InheritedExitBindings? CaptureInheritedExitBindings(int depth, EvaluationMemory memory) =>
        _redirections.CaptureInheritedExitBindings(depth, memory);

    internal void RestorePipelineExitRedirections(RedirectionState.PipelineExitRedirections redirections, EvaluationMemory memory) =>
        _redirections.RestoreForPipelineExit(redirections, memory);

    internal DescriptorTable? CaptureLoadedExitTable(LoadedExitUnwind unwind, EvaluationMemory memory) =>
        _redirections.CaptureLoadedExitTable(unwind, memory);

    internal long RetainedDescriptorMemoryBytes => _redirections.OwnedMemoryBytes;

    public IReadOnlyCollection<FileDescriptor> CurrentRedirectionOpenedDescriptors => _redirections.OpenedDescriptors;

    /// <summary>
    /// Creates an isolated shell-state copy for subshell evaluation.
    /// </summary>
    public EvaluationState CloneForSubshell(EvaluationMemory memory, RedirectionState.InheritedExitBindings? inheritedExitBindings)
    {
        // Keep the parent's saved handlers admitted through restoration if the child clears them.
        memory.Charge(checked(EstimateForkBytes() + (Traps?.EstimatedMemoryBytes ?? 0)));
        var clone = CloneShellState(Script, _redirections.ForkForSubshell(inheritedExitBindings), ShellForkKind.Subshell);
        clone.CommandLaunchEnvironment = LaunchEnvironment.Parenthesized;
        clone._pendingExpansionError = _pendingExpansionError;
        clone.FatalExpansion = FatalExpansion;
        return clone;
    }

    /// <summary>
    /// Forks shell-visible state for a substitution or pipeline stage, with independent descriptor mappings.
    /// </summary>
    public EvaluationState CloneForNestedEvaluation(
        ParsedScript script,
        EvaluationDescriptorSetup descriptors,
        ShellForkKind kind,
        EvaluationMemory memory,
        RedirectionState.InheritedExitBindings? inheritedExitBindings)
    {
        memory.Charge(EstimateForkBytes());
        var clone = CloneShellState(script, _redirections.ForkForNestedEvaluation(descriptors.Bindings, inheritedExitBindings), kind);
        // Pipeline forks mark the environment. A capture keeps that flag, and explicit parentheses clear it.
        clone.CommandLaunchEnvironment = kind is ShellForkKind.CommandSubstitution or ShellForkKind.ProcessSubstitution
            ? CommandLaunchEnvironment : LaunchEnvironment.Pipeline;
        return clone;
    }

    private long EstimateForkBytes() => checked(EstimateFunctionMemoryBytes(_functions.Count, _functions.Count)
        + EstimateDirectoryStackBytes(_directoryStack.Count) + (Traps?.EstimateForkBackingBytes() ?? 0));

    private EvaluationState CloneShellState(ParsedScript script, RedirectionState redirections, ShellForkKind kind)
    {
        var options = EnabledOptions;
        if (kind == ShellForkKind.CommandSubstitution)
        {
            options &= ~ShellOption.Verbose;
            if (!InheritErrexit)
                options &= ~ShellOption.Errexit;
        }
        // The parent outlives the child, so its path text remains admitted to the parent.
        var childStack = new List<DirectoryStackEntry>(_directoryStack.Count);
        foreach (var entry in _directoryStack)
            childStack.Add(entry.Borrow());
        var clone = new EvaluationState(script, redirections, childStack)
        {
            LastExitCode = LastExitCode,
            ShellIdentity = ShellIdentity,
            // The parent command remains alive through the child's execution and cleanup.
            PreparationDiagnosticName = PreparationDiagnosticName,
            FunctionBraceLine = FunctionBraceLine,
            CommandNumber = CommandNumber,
            EnabledOptions = options,
            TraceDescriptor = TraceDescriptor,
            // The parent remains live until the fork settles.
            _bashCommand = _bashCommand.BorrowForFork(),
            ExportEnvironmentRevision = ExportEnvironmentRevision,
            // The enclosing evaluation retains the immutable value through this fork.
            _bashOptionProjection = _bashOptionProjection with { OwnedBytes = 0 },
            _publishedBashOptions = _publishedBashOptions,
            _directoryListingVersion = _directoryListingVersion,
            _globIgnore = GlobIgnore,
            _globIgnoreRanges = SelectedGlobIgnoreRanges,
            // The inherited filter can enable dotglob without updating the BASHOPTS binding.
            _borrowedPrefixDotglob = _borrowedPrefixDotglob || ExpandingGlobIgnore is { Dotglob: true },
            UsesCommandStringExpansionExit = kind == ShellForkKind.PipelineSimpleCommand && UsesCommandStringExpansionExit,
            SuppressTemporaryLookup = kind != ShellForkKind.CommandSubstitution && SuppressTemporaryLookup,
            ForkKind = kind,
            Traps = Traps?.Fork(kind),
            _possibleBuiltinShadows = _possibleBuiltinShadows,
            _functionBucketCount = _functionBucketCount,
            _functionInsertionSequence = _functionInsertionSequence,
            _oddFunctionRehash = _oddFunctionRehash
        };

        var functionCount = _functions.Count;
        if (functionCount == 0)
            return clone;

        clone._functions.EnsureCapacity(functionCount);
        clone._functionSlots.EnsureCapacity(functionCount);
        clone._functionSlotMasks.EnsureCapacity((functionCount - 1) / FunctionSlotsPerBlock + 1);
        if (_occupiedFunctionBlocks is { } occupiedBlocks)
        {
            foreach (var position in EnumerateFunctionSlots(occupiedBlocks, exported: false))
            {
                var slot = _functionSlots[position];
                clone.SetFunctionBinding(slot.GetBinding(), FunctionSelection.KnownNew, slot.InsertionRank, recordBuiltinShadow: false);
            }
        }
        else
        {
            foreach (var slot in _functionSlots)
                if (slot.Binding is { } binding)
                    clone.SetFunctionBinding(binding, FunctionSelection.KnownNew, slot.InsertionRank, recordBuiltinShadow: false);
        }

        return clone;
    }

    /// <summary>Borrows redirection handles in scope order; the consumer selects ownership and deduplication.</summary>
    public IEnumerable<FileDescriptor> EnumerateRedirectionHandles() => _redirections.EnumerateHandles();

    public void PushRedirectionTable(
        DescriptorTable table,
        DescriptorHandleOwner openedDescriptors,
        IReadOnlySet<LogicalDescriptor> changedDescriptors,
        EvaluationMemory? memory) =>
        _redirections.Push(table, openedDescriptors, changedDescriptors, memory);

    public IReadOnlyCollection<FileDescriptor> PopRedirectionTable() => _redirections.Pop();

    /// <summary>Commits the current scope's changed bindings through their temporary restoration boundaries.</summary>
    public IReadOnlyCollection<FileDescriptor> PreserveRedirectionTable(
        EvaluationMemory? memory, OrderedDescriptorSet pending, IReadOnlySet<FileDescriptor>? borrowed)
    {
        var preserved = _redirections.Preserve(memory, pending, borrowed);
        if (TraceDescriptor is { } selected && CurrentRedirectionTable?.Resolve(selected).IsClosed == true)
            TraceDescriptor = null;
        return preserved;
    }

    /// <summary>Persists a binding through enclosing scopes up to its temporary restoration boundary.</summary>
    public void SetPersistentDescriptor(LogicalDescriptor descriptor, DescriptorBinding binding, EvaluationMemory? memory, bool acquired) =>
        _redirections.SetPersistentDescriptor(descriptor, binding, memory, acquired);

    /// <summary>Transfers handles to their longest-lived referencing scope; returns unreferenced handles in reverse order.</summary>
    public IReadOnlyCollection<FileDescriptor> TransferRedirectionDescriptors(
        IReadOnlyCollection<FileDescriptor> descriptors, EvaluationMemory? memory, OrderedDescriptorSet closing) =>
        _redirections.TransferHandles(descriptors, memory, closing);

    public bool ReferencesDescriptor(FileDescriptor descriptor) => _redirections.References(descriptor);

    public bool TryTakeRedirectionDescriptor(FileDescriptor descriptor, EvaluationMemory? memory) => _redirections.TryTakeHandle(descriptor, memory);

    internal void RetireDescriptorHandles() => _redirections.RetireHandles();

    public FileDescriptor? GetStdInOverride() => CurrentRedirectionTable?.StdIn;

    public FileDescriptor? GetStdOutOverride() => CurrentRedirectionTable?.StdOut;

    public FileDescriptor? GetStdErrOverride() => CurrentRedirectionTable?.StdErr;

    /// <summary>Consumes a pending expansion error, without clearing a fatal exit.</summary>
    public bool TryConsumeExpansionError(out int exitCode) => TryConsumeExpansionError(out exitCode, out _);

    internal bool TryConsumeExpansionError(out int exitCode, out ExpansionErrorKind kind)
    {
        if (_pendingExpansionError is { } error)
        {
            (exitCode, kind) = error;
            _pendingExpansionError = null;
            return true;
        }

        exitCode = 0;
        kind = default;
        return false;
    }

    public void SetExpansionError(int exitCode, ExpansionErrorKind kind = ExpansionErrorKind.General) =>
        _pendingExpansionError = (exitCode, kind);

    /// <summary>Redefinition retains attributes and fails without changing a readonly function.</summary>
    public bool TryRegisterFunction(FunctionDefinition functionDefinition, Evaluation.EvaluationContext context, EvaluationMemory memory)
    {
        var previous = SelectFunction(functionDefinition.Name.Value);
        var attributes = previous.Binding?.Attributes ?? FunctionAttributes.None;
        if (attributes.HasFlag(FunctionAttributes.Readonly))
            return false;
        if (HasOption(ShellOption.Allexport))
            attributes |= FunctionAttributes.Exported;
        memory.Charge(FunctionPublicationBytes);
        var coordinates = context.Coordinates;
        var bodyLine = coordinates.Locations?.TryGet(functionDefinition.Body, out var body) == true
            ? coordinates.Offset + body.StartLine : coordinates.Line;
        RegisterFunctionDefinition(new FunctionBinding(functionDefinition, attributes, context.SourceMemory, memory)
        {
            Coordinates = coordinates with
            {
                FunctionBodyLine = bodyLine,
                CompoundOpenLine = coordinates.RedirectionOpenLine,
                EnclosingExecutionLine = null,
                UnitReadLine = 0
            }
        }, previous);
        return true;
    }

    internal readonly record struct FunctionImport(FunctionBinding Binding, int ExportIndex, long InsertionRank);

    internal void PublishFunctionImports(List<FunctionImport> imports, bool inBucketOrder)
    {
        if (inBucketOrder)
        {
            // Preserve the native insertion history for future exports while retaining
            // the original order of slots observed by the host.
            var count = _functions.Count;
            for (var i = 0; i < imports.Count; i++)
                imports[i] = imports[i] with { InsertionRank = NextFunctionInsertionRank(++count) };
            imports.Sort(static (left, right) => left.ExportIndex.CompareTo(right.ExportIndex));
        }

        foreach (var import in imports)
            SetFunctionBinding(import.Binding, import.InsertionRank);
    }

    public void SetFunctionBinding(FunctionBinding function) => SetFunctionBinding(function, inheritedRank: 0);

    internal void RegisterFunctionDefinition(FunctionBinding function) =>
        RegisterFunctionDefinition(function, SelectFunction(function.Definition.Name.Value));

    private void RegisterFunctionDefinition(FunctionBinding function, FunctionSelection previous)
    {
        SetFunctionBinding(function, previous, inheritedRank: 0, recordBuiltinShadow: true);
        if (function.Attributes.HasFlag(FunctionAttributes.Exported))
            InvalidateExportEnvironment();
    }

    private readonly record struct FunctionSelection(int Position, FunctionBinding? Binding)
    {
        public static FunctionSelection KnownNew => default;
    }

    private FunctionSelection SelectFunction(ShellValue name) =>
        _functions.TryGetValue(name, out var position) ? new(position, GetFunctionBinding(position)) : FunctionSelection.KnownNew;

    private void SetFunctionBinding(FunctionBinding function, long inheritedRank) =>
        SetFunctionBinding(function, SelectFunction(function.Definition.Name.Value), inheritedRank, recordBuiltinShadow: true);

    private void SetFunctionBinding(FunctionBinding function, FunctionSelection selection, long inheritedRank, bool recordBuiltinShadow)
    {
        var name = function.Definition.Name.Value;
        var (position, previous) = selection;
        var wasExported = previous?.Attributes.HasFlag(FunctionAttributes.Exported) == true;
        var isExported = function.Attributes.HasFlag(FunctionAttributes.Exported);
        if (previous == null)
        {
            position = AllocateSlot();
            SetOccupiedMembership(position, occupied: true);
            if (recordBuiltinShadow && BuiltinClassification.TryResolve(name.Bytes.Span, out var builtin))
                _possibleBuiltinShadows |= 1UL << (int)builtin;
        }
        // Replacing a dictionary value preserves its original key. Keep source-backed
        // name storage with the new definition's owner, rather than the retired source.
        else if (!previous.Definition.Name.Value.Bytes.Equals(name.Bytes))
            _functions.Remove(name);
        _functions[name] = position;
        _functionCapacity = Math.Max(_functionCapacity, _functions.Count);
        // Acquire before retiring the old binding: attribute copies can share this owner.
        function.Retain();
        var slot = _functionSlots[position];
        if (previous == null)
        {
            var rank = inheritedRank != 0 ? inheritedRank : NextFunctionInsertionRank(_functions.Count);
            _functionSlots[position] = FunctionSlot.Occupied(function, rank);
        }
        else
            _functionSlots[position] = slot.WithBinding(function);
        if (wasExported != isExported)
            SetExportMembership(position, isExported);
        else if (isExported && _exportedFunctions is { } selected)
            selected[slot.ExportIndex] = function;
        previous?.Release();

        int AllocateSlot()
        {
            // Match namespace enumeration: reuse the most recently vacated slot first.
            if (_freeFunctionSlot >= 0)
            {
                var free = _freeFunctionSlot;
                _freeFunctionSlot = _functionSlots[free].NextFreeSlot;
                return free;
            }
            var next = _functionSlots.Count;
            if (next == FunctionSlotsPerBlock && _occupiedFunctionBlocks is null)
                _occupiedFunctionBlocks = [0];
            if (next % FunctionSlotsPerBlock == 0)
                _functionSlotMasks.Add(default);
            _functionSlots.Add(default);
            return next;
        }
    }

    private long NextFunctionInsertionRank(int count)
    {
        // A new name starts at the head of its bucket. Each later growth reverses
        // the chain for names still sharing that bucket. Rank sign records insertion parity.
        if (count > 2L * _functionBucketCount)
        {
            _functionBucketCount *= 4;
            _oddFunctionRehash = !_oddFunctionRehash;
        }
        var sequence = ++_functionInsertionSequence;
        return _oddFunctionRehash ? -sequence : sequence;
    }

    private void SetOccupiedMembership(int position, bool occupied)
    {
        var block = position / FunctionSlotsPerBlock;
        var bit = 1UL << (position % FunctionSlotsPerBlock);
        var membership = _functionSlotMasks[block];
        var next = occupied ? membership.Occupied | bit : membership.Occupied & ~bit;
        if (_occupiedFunctionBlocks is { } blocks)
            UpdateFunctionBlock(blocks, block, membership.Occupied, next);
        _functionSlotMasks[block] = membership with { Occupied = next };
    }

    /// <summary>Updates the export index for a slot whose membership changed.</summary>
    private void SetExportMembership(int position, bool exported)
    {
        var block = position / FunctionSlotsPerBlock;
        var bit = 1UL << (position % FunctionSlotsPerBlock);
        var membership = _functionSlotMasks[block];
        var next = exported ? membership.Exported | bit : membership.Exported & ~bit;
        UpdateFunctionBlock(_exportedFunctionBlocks, block, membership.Exported, next);
        _functionSlotMasks[block] = membership with { Exported = next };
        _exportedFunctionCount += exported ? 1 : -1;
        ReleaseExportedFunctionSelection();
    }

    private static void UpdateFunctionBlock(SortedSet<int> blocks, int block, ulong previous, ulong next)
    {
        if (previous == 0)
            blocks.Add(block);
        else if (next == 0)
            blocks.Remove(block);
    }

    /// <summary>Removes the current binding, not a definition already being invoked.</summary>
    public bool TryUnsetFunction(ShellValue name)
    {
        if (!_functions.TryGetValue(name, out var position))
            return true;
        var function = GetFunctionBinding(position);
        if (function.Attributes.HasFlag(FunctionAttributes.Readonly))
            return false;

        _functions.Remove(name);
        _functionSlots[position] = FunctionSlot.Vacant(_freeFunctionSlot);
        _freeFunctionSlot = position;
        SetOccupiedMembership(position, occupied: false);
        if (function.Attributes.HasFlag(FunctionAttributes.Exported))
        {
            SetExportMembership(position, exported: false);
            InvalidateExportEnvironment();
        }
        function.Release();
        return true;
    }

    /// <summary>Retires a temporary namespace only after its execution and cleanup have settled.</summary>
    public void ReleaseFunctions()
    {
        ReleaseExportedFunctionSelection();
        if (_occupiedFunctionBlocks is { } occupiedBlocks)
        {
            if (occupiedBlocks.Count != 0)
                foreach (var slot in EnumerateFunctionSlots(occupiedBlocks, exported: false))
                    GetFunctionBinding(slot).Release();
            occupiedBlocks.Clear();
        }
        else
        {
            foreach (var slot in _functionSlots)
                slot.Binding?.Release();
        }
        _exportedFunctionBlocks.Clear();
        _functionSlotMasks.Clear();
        _exportedFunctionCount = 0;
        _freeFunctionSlot = -1;
        _functionBucketCount = InitialFunctionBucketCount;
        _functionInsertionSequence = 0;
        _oddFunctionRehash = false;
        _functionSlots.Clear();
        _functions.Clear();
        _possibleBuiltinShadows = 0;
    }

    public void ResetDirectoryStack()
    {
        if (_directoryStack.Count > 1)
            MarkDirectoryListingRange(0);
        _directoryStack.RemoveRange(0, _directoryStack.Count - 1);
        _ownedDirectoryPathBytes = _directoryStack[0].OwnedBytes;
    }

    public void PushDeferredDirectory(ShellValue operand, EvaluationMemory memory)
    {
        var bytes = checked(48L + operand.Bytes.Length);
        memory.Charge(bytes);
        PushStackEntry(DirectoryStackEntry.Deferred(operand.Bytes.ToArray(), bytes), memory);
    }

    /// <summary>Replaces one saved path without resolving it or changing the working directory.</summary>
    internal void SetSavedDirectory(IndexedArrayIndex index, ShellValue value, EvaluationMemory? memory)
    {
        if (!ContainsSavedDirectory(index.Value))
            return;
        var bytes = checked(48L + value.Bytes.Length);
        memory?.Charge(bytes);
        memory?.CancellationToken.ThrowIfCancellationRequested();
        ReplaceDirectoryStackEntry((int)index.Value, CopyDeferredDirectory(value));
    }

    internal bool ContainsSavedDirectory(long index) => index > 0 && index < DirectoryStackCount;

    /// <summary>Admits all replacement paths before publishing an already-read batch.</summary>
    internal void SetSavedDirectories(uint origin, IReadOnlyList<ShellValue> values,
        EvaluationMemory? memory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A record before the saved range first reaches position 1, possibly after wrapping past 0.
        var firstOffset = ContainsSavedDirectory(origin) ? 0u : unchecked(1u - origin);
        var firstPosition = unchecked((int)(origin + firstOffset));
        var firstSlot = DirectoryStackSlot(firstPosition);
        var inputCount = values.Count;
        var count = firstOffset < inputCount
            ? Math.Min(inputCount - (int)firstOffset, firstSlot + 1)
            : 0;

        long bytes = 0;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bytes = checked(bytes + 48L + values[(int)firstOffset + index].Bytes.Length);
            MarkDirectoryListingSlot(firstSlot - index);
        }
        memory?.Charge(bytes);
        cancellationToken.ThrowIfCancellationRequested();
        for (var index = 0; index < count; index++)
            ReplaceDirectoryStackEntryAtSlot(firstSlot - index, CopyDeferredDirectory(values[(int)firstOffset + index]));
    }

    /// <summary>Restores unpublished input writes while preserving stack edits made by callbacks.</summary>
    internal void RestoreSavedDirectoryWrites(Dictionary<object, DirectoryStackEntry> writes)
    {
        for (var slot = _directoryStack.Count - 2; slot >= 0; slot--)
        {
            var entry = _directoryStack[slot];
            if (!writes.TryGetValue(entry.PathIdentity, out var previous))
                continue;
            while (writes.TryGetValue(previous.PathIdentity, out var earlier))
                previous = earlier;
            // A range mark preserves the unaffected prefix without admitting sparse scratch during rollback.
            ReplaceDirectoryStackEntryAtSlot(slot, previous);
            MarkDirectoryListingRange(slot);
        }
    }

    private static DirectoryStackEntry CopyDeferredDirectory(ShellValue value)
    {
        var path = new byte[value.Bytes.Length];
        value.Bytes.Span.CopyTo(path);
        return DirectoryStackEntry.Deferred(path, 48L + path.Length);
    }

    private void ReplaceDirectoryStackEntry(int index, DirectoryStackEntry entry)
    {
        var slot = DirectoryStackSlot(index);
        MarkDirectoryListingSlot(slot);
        ReplaceDirectoryStackEntryAtSlot(slot, entry);
    }

    private void ReplaceDirectoryStackEntryAtSlot(int slot, DirectoryStackEntry entry)
    {
        _ownedDirectoryPathBytes = checked(_ownedDirectoryPathBytes + entry.OwnedBytes - _directoryStack[slot].OwnedBytes);
        _directoryStack[slot] = entry;
    }

    public void RemoveSavedDirectory(int index)
    {
        var slot = DirectoryStackSlot(index);
        MarkDirectoryListingRange(slot);
        _ownedDirectoryPathBytes -= _directoryStack[slot].OwnedBytes;
        _directoryStack.RemoveAt(slot);
    }

    /// <summary>Rotates saved entries while the active directory remains in place until lookup succeeds.</summary>
    public DirectoryStackEntry RotateSavedDirectories(int index, EvaluationMemory memory)
    {
        var current = _directoryStack[^1];
        if (index == 0)
            return current;

        var selected = GetDirectoryStackEntry(index);
        memory.Charge(Math.Max(0, current.OwnedBytes - selected.OwnedBytes));
        MarkDirectoryListingRange(0);
        // Logical left rotation is right rotation in the backing list.
        var split = _directoryStack.Count - index;
        _directoryStack.Reverse(0, split);
        _directoryStack.Reverse(split, index);
        _directoryStack.Reverse();
        _directoryStack[^1] = current;
        _ownedDirectoryPathBytes = checked(_ownedDirectoryPathBytes + current.OwnedBytes - selected.OwnedBytes);
        return selected;
    }

    /// <summary>Applies a settled lookup, including Bash's partial stack change after a rejected swap.</summary>
    public DirectoryStackEntry ApplyDirectoryLookup(DirectoryChangeKind kind, ShellPath target, bool succeeded, EvaluationMemory memory)
    {
        var previous = _directoryStack[^1];
        var fromStack = kind is DirectoryChangeKind.PopDirectory or DirectoryChangeKind.SwapDirectories;
        var stored = fromStack ? _directoryStack[^2] : previous;
        var destination = stored;
        if (succeeded && !ReferenceEquals(stored.Path, target))
        {
            memory.Charge(ResolvedPathValueOverheadBytes + 3L * target.Path.Length);
            destination = DirectoryStackEntry.Resolved(target);
        }
        if (succeeded)
            MarkDirectoryListingSlot(DirectoryStackSlot(0));
        if (kind == DirectoryChangeKind.SwapDirectories)
        {
            if (!succeeded)
                memory.Charge(Math.Max(0, previous.OwnedBytes - stored.OwnedBytes));
            ReplaceDirectoryStackEntry(1, previous);
        }
        // A successful lookup publishes the head before variable assignments. A pop can
        // leave two occurrences of the same path if those assignments reject the change.
        if (succeeded)
        {
            if (kind == DirectoryChangeKind.PopDirectory)
                memory.Charge(Math.Max(0, stored.OwnedBytes - previous.OwnedBytes));
            ReplaceDirectoryStackEntry(0, destination);
        }
        return previous;
    }

    /// <summary>Completes stack publication only after directory-variable bookkeeping succeeds.</summary>
    public void CompleteDirectoryChange(DirectoryChangeKind kind, DirectoryStackEntry previous, EvaluationMemory memory)
    {
        switch (kind)
        {
            case DirectoryChangeKind.PushDirectory:
                PushStackEntry(previous, memory);
                break;
            case DirectoryChangeKind.ChangeDirectory:
            case DirectoryChangeKind.SwapDirectories:
            case DirectoryChangeKind.RotateDirectories:
                break;
            case DirectoryChangeKind.PopDirectory:
                RemoveSavedDirectory(1);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private void PushStackEntry(DirectoryStackEntry entry, EvaluationMemory memory)
    {
        if (_directoryStack.Count == _directoryStack.Capacity)
        {
            var capacity = (int)Math.Min(Array.MaxLength, Math.Max(4L, 2L * _directoryStack.Capacity));
            if (capacity <= _directoryStack.Count)
                throw new ByteMemoryBuilder.LimitExceededException();
            // Replacement and the old backing overlap during List's copy.
            memory.Charge(EstimateDirectoryStackBytes(capacity));
            _directoryStack.Capacity = capacity;
        }
        MarkDirectoryListingRange(_directoryStack.Count - 1);
        _directoryStack.Insert(_directoryStack.Count - 1, entry);
        _ownedDirectoryPathBytes = checked(_ownedDirectoryPathBytes + entry.OwnedBytes);
    }

    public ReadOnlyMemory<byte> FormatDirectoryStack(int? selected, DirectoryStackLayout layout, ShellValue home,
        EvaluationMemory memory, CancellationToken cancellationToken)
    {
        var start = selected ?? 0;
        var end = selected.HasValue ? start + 1 : _directoryStack.Count;
        var homeBytes = home.BeforeFirstNul().Bytes.Span;
        var numbered = layout == DirectoryStackLayout.Numbered;
        long bytes = end - start;
        if (numbered)
        {
            // Two index columns and two spaces are always present. Each crossed
            // decimal boundary adds one column to the entries at or above it.
            bytes += 4L * (end - start);
            for (long boundary = 100; boundary < end; boundary *= 10)
                bytes += end - Math.Max(start, boundary);
        }
        var abbreviations = 0;
        for (var index = start; index < end; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = GetDirectoryStackEntry(index).Value.Bytes.Span;
            bytes += path.Length;
            if (PathResolution.MatchingHomePrefixLength(path, homeBytes) != 0)
                abbreviations++;
        }
        bytes -= (long)abbreviations * (homeBytes.Length - 1);
        if (bytes >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();

        memory.Charge(MemoryCapacity.ArrayBackingBytes<byte>((int)bytes));
        var output = new byte[(int)bytes];
        var offset = 0;
        var mixedAbbreviations = abbreviations != 0 && abbreviations != end - start;
        var uniformPrefixLength = abbreviations == 0 ? 0 : homeBytes.Length;
        for (var index = start; index < end; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (numbered)
            {
                if (index < 10)
                    output[offset++] = (byte)' ';
                if (!Utf8Formatter.TryFormat(index, output.AsSpan(offset), out var written))
                    throw new InvalidOperationException("The directory stack index exceeds the output buffer.");
                offset += written;
                output[offset++] = (byte)' ';
                output[offset++] = (byte)' ';
            }
            var path = GetDirectoryStackEntry(index).Value.Bytes.Span;
            var homeLength = mixedAbbreviations ? PathResolution.MatchingHomePrefixLength(path, homeBytes) : uniformPrefixLength;
            if (homeLength != 0)
            {
                output[offset++] = (byte)'~';
                path = path[homeLength..];
            }
            path.CopyTo(output.AsSpan(offset));
            offset += path.Length;
            output[offset++] = layout == DirectoryStackLayout.Compact && index + 1 < end ? (byte)' ' : (byte)'\n';
        }
        return output;

    }
}
