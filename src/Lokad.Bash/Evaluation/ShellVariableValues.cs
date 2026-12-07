using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Lokad.Bash.Evaluation;

/// <summary>A validated, immutable, non-negative indexed-array position.</summary>
internal readonly record struct IndexedArrayIndex
{
    private IndexedArrayIndex(long value)
    {
        Value = value;
    }

    /// <summary>Gets the non-negative numeric position.</summary>
    public long Value { get; }

    internal static IndexedArrayIndex FromUnsigned(uint value) => new(value);

    /// <summary>Creates an index when <paramref name="value"/> is non-negative.</summary>
    public static bool TryCreate(long value, out IndexedArrayIndex index)
    {
        if (value < 0)
        {
            index = default;
            return false;
        }

        index = new IndexedArrayIndex(value);
        return true;
    }

    /// <summary>Parses a non-negative decimal indexed-array position.</summary>
    public static bool TryParse(ReadOnlySpan<byte> text, out IndexedArrayIndex index)
    {
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            index = default;
            return false;
        }

        return TryCreate(value, out index);
    }
}

/// <summary>A validated, immutable, non-empty associative-array key.</summary>
internal sealed record AssociativeArrayKey
{
    internal static AssociativeArrayKey Zero { get; } = new(ShellValue.FromText("0"));

    private AssociativeArrayKey(ShellValue value)
    {
        Value = value;
    }

    /// <summary>Gets the non-empty key bytes, which need not form valid UTF-8.</summary>
    public ShellValue Value { get; }

    /// <summary>Creates a key unless <paramref name="value"/> is empty.</summary>
    public static bool TryCreate(
        ShellValue value,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AssociativeArrayKey? key)
    {
        if (value.IsEmpty)
        {
            key = null;
            return false;
        }

        key = new AssociativeArrayKey(value);
        return true;
    }
}

/// <summary>Stores only present indexed-array positions in ascending order.</summary>
internal sealed class IndexedArray
{
    // Dictionary capacity and resize overlap, sorted-set nodes, and collection headers.
    internal const int ElementMemoryBytes = 192;
    private const long DictionarySlotBytes = 48;
    private const long PositionNodeBytes = 64;
    // Recovery creates an assigned empty array with immutable contents. Each binding owns its attributes.
    internal static IndexedArray EmptyRecoveryPipelineStatus { get; } = new(isInitialized: true);
    private IndexedStorage _elements;
    // Consecutive positions starting at zero already have an implicit order.
    // The precharged tree is built when a write or removal first creates a gap.
    private SortedSet<long>? _positions;
    // A live directory view uses the stack's dense positions and retained value bytes.
    internal EvaluationState? DirectoryStack { get; private set; }
    private readonly IReadOnlyList<ShellValue>? _fixedValues;
    private readonly Variables? _callerOwner;
    private readonly CallerArrayKind _callerKind;
    private bool _editedCallerNames;
    private long _positionOffset;
    internal bool IsCallerArray => _callerOwner != null;
    internal bool IsFunctionNames => _callerOwner != null && _callerKind == CallerArrayKind.FunctionName;
    internal bool UsesSparseCallerNames => !IsCallerArray || _editedCallerNames;
    private bool NamesAreVisible => !IsFunctionNames || _callerOwner?.CallerNamesVisible == true;
    private int? DenseCount => _fixedValues?.Count ?? DirectoryStack?.DirectoryStackCount
        ?? (!NamesAreVisible ? 0 : _editedCallerNames ? null : _callerOwner?.GetCallerArrayCount(_callerKind));
    private long? _maximumIndex;
    private long _valueBytes;
    private int _entryCapacity;

    internal long EstimatedMemoryBytes => (long)_entryCapacity * ElementMemoryBytes + _valueBytes;

    /// <summary>Creates an empty array, retaining whether it has received an assignment.</summary>
    public IndexedArray(bool isInitialized) : this(isInitialized, capacity: 0) { }

    /// <summary>Creates an empty array with capacity for already admitted entries.</summary>
    internal IndexedArray(bool isInitialized, int capacity)
    {
        _elements = new(capacity);
        IsInitialized = isInitialized;
    }

    internal IndexedArray(EvaluationState directoryStack)
    {
        DirectoryStack = directoryStack;
        // Projected operations never modify the shared empty sparse storage.
        _elements = EmptyRecoveryPipelineStatus._elements;
        IsInitialized = true;
    }

    /// <summary>Borrows process-wide immutable values for a fixed shell-profile array.</summary>
    internal IndexedArray(IReadOnlyList<ShellValue> fixedValues)
    {
        _fixedValues = fixedValues;
        _elements = EmptyRecoveryPipelineStatus._elements;
        IsInitialized = true;
    }

    internal IndexedArray(Variables callerOwner, CallerArrayKind kind)
    {
        _callerOwner = callerOwner;
        _callerKind = kind;
        _elements = EmptyRecoveryPipelineStatus._elements;
        IsInitialized = true;
    }

    internal IndexedArray ForCallerOwner(Variables owner)
    {
        var view = new IndexedArray(owner, _callerKind);
        if (_editedCallerNames)
        {
            view._elements = _elements.Clone();
            view._positions = _positions == null ? null : new SortedSet<long>(_positions);
            view._maximumIndex = _maximumIndex;
            view._positionOffset = _positionOffset;
            view._valueBytes = _valueBytes;
            view._entryCapacity = _elements.Count;
            view._editedCallerNames = true;
        }
        return view;
    }

    internal void RebindDirectoryStack(EvaluationState directoryStack) => DirectoryStack = directoryStack;

    private IndexedArray(
        IndexedStorage elements,
        SortedSet<long>? positions,
        long? maximumIndex,
        bool isInitialized)
    {
        _elements = elements;
        _positions = positions;
        _maximumIndex = maximumIndex;
        IsInitialized = isInitialized;
    }

    /// <summary>Distinguishes a declaration-only array from an assigned array, including an empty one.</summary>
    private bool _initialized;
    public bool IsInitialized
    {
        get => IsFunctionNames ? NamesAreVisible && CallerNameCount != 0 : _initialized;
        private set => _initialized = value;
    }
    internal bool IsRecoveryPipelineStatus => ReferenceEquals(this, EmptyRecoveryPipelineStatus);
    private bool HasFixedStorage => _fixedValues != null || IsRecoveryPipelineStatus;
    internal int CallerNameCount => IsFunctionNames && !_editedCallerNames ? _callerOwner?.CallerCount ?? 0 : _elements.Count;

    internal bool TryReadCallerName(IndexedArrayIndex index, out ShellValue value)
    {
        if (!IsFunctionNames)
            return TryGet(index, out value);
        if (!_editedCallerNames && index.Value < CallerNameCount)
        {
            value = ReadDense((int)index.Value);
            return true;
        }
        return TryGetSparse(index.Value, out value);
    }

    /// <summary>Records an assignment even when a compound append has no elements.</summary>
    public void MarkInitialized()
    {
        if (!IsInitialized)
            IsInitialized = true;
    }

    /// <summary>Hides retained entries until the next assignment.</summary>
    public void HideEntries()
    {
        if (!DenseCount.HasValue)
            IsInitialized = false;
    }

    /// <summary>Gets the greatest stored position for arithmetic indexing, including hidden metadata.</summary>
    public long? MaxIndex => DenseCount is { } count ? count > 0 ? count - 1L : null : _maximumIndex + _positionOffset;

    /// <summary>Enumerates present values by index without copying; consume before mutating.</summary>
    public IEnumerable<ShellValue> PresentValues =>
        DenseCount.HasValue ? ValuesFrom(default, int.MaxValue)
            : IsInitialized ? OrderedPositions().Select(position => _elements[position].GetValueOrDefault()) : [];

    /// <summary>Enumerates sparse positions and values together, including unassigned positions.</summary>
    internal IEnumerable<KeyValuePair<ShellValue, ShellValue?>> Entries => DenseCount.HasValue
        ? EntriesByPosition.Select(static entry => KeyValuePair.Create(ShellValue.FromInteger(entry.Key), entry.Value))
        : IsInitialized ? OrderedPositions().Select(
            position => KeyValuePair.Create(ShellValue.FromInteger(position + _positionOffset), _elements[position])) : [];

    /// <summary>Enumerates stored entries by numeric position, including unassigned entries.</summary>
    internal IEnumerable<KeyValuePair<long, ShellValue?>> EntriesByPosition => DenseCount is { } count
        ? Enumerable.Range(0, count).Select(
            position => KeyValuePair.Create((long)position, (ShellValue?)ReadDense(position)))
        : IsInitialized ? OrderedPositions().Select(position => KeyValuePair.Create(position + _positionOffset, _elements[position])) : [];

    private IEnumerable<long> OrderedPositions() => (IEnumerable<long>?)_positions
        ?? Enumerable.Range(0, _elements.Count).Select(static position => (long)position);

    /// <summary>Gets the number of visible entries, excluding holes.</summary>
    public int Count => DenseCount ?? (IsInitialized ? _elements.Count : 0);

    private ShellValue ReadDense(int position) => _fixedValues is { } values ? values[position]
        : DirectoryStack is { } stack ? stack.GetDirectoryStackEntry(position).Value
        : (_callerOwner ?? throw new InvalidOperationException("Expected a dense array owner.")).GetCallerEntry(position, _callerKind);

    /// <summary>Enumerates at most count present entries starting at an index, without materializing holes.</summary>
    public IEnumerable<ShellValue> ValuesFrom(IndexedArrayIndex first, int count) => count switch
    {
        <= 0 => [],
        1 => FirstValueFrom(first),
        _ => RangeValuesFrom(first, count),
    };

    private IEnumerable<ShellValue> FirstValueFrom(IndexedArrayIndex first)
    {
        if (TryReadFirstFrom(first, out var value))
            yield return value;
    }

    internal bool TryReadFirstFrom(IndexedArrayIndex first, out ShellValue value)
    {
        if (DenseCount is { } total)
        {
            if (first.Value < total)
            {
                value = ReadDense((int)first.Value);
                return true;
            }
        }
        else if (SparseRangeFrom(first) is { } range)
        {
            if (!_elements.TryGetValue(range.Start, out var stored))
            {
                // Only the known maximum can follow a gap one slot before it.
                var position = range.Start + 1 == range.End ? range.End : PositionsInRange(range).Min;
                stored = _elements[position];
            }
            value = stored.GetValueOrDefault();
            return true;
        }
        value = ShellValue.Empty;
        return false;
    }

    private IEnumerable<ShellValue> RangeValuesFrom(IndexedArrayIndex first, int count)
    {
        int position;
        int end;
        if (DenseCount is { } total)
        {
            if (first.Value < total)
            {
                position = (int)first.Value;
                end = position + Math.Min(count, total - position);
                for (; position < end; position++)
                    yield return ReadDense(position);
            }
            yield break;
        }
        if (SparseRangeFrom(first) is not { } range)
            yield break;

        // Non-negative positions with a maximum of count - 1 cannot have holes.
        if (_positionOffset == 0 && range.End == _elements.Count - 1L)
        {
            position = (int)range.Start;
            end = position + Math.Min(count, _elements.Count - position);
            for (; position < end; position++)
                yield return _elements[position].GetValueOrDefault();
            yield break;
        }

        if (range.Start == range.End)
        {
            yield return _elements[range.End].GetValueOrDefault();
            yield break;
        }

        var onlyMaximum = range.Start + 1 == range.End && range.Start != -_positionOffset
            && !_elements.ContainsKey(range.Start);
        using var positions = (onlyMaximum ? SparsePositions : PositionsInRange(range)).GetEnumerator();
        if (onlyMaximum)
        {
            yield return _elements[range.End].GetValueOrDefault();
            // Keep the ordered enumerator's mutation check on resumption.
            _ = positions.MoveNext();
            yield break;
        }

        while (positions.MoveNext())
        {
            yield return _elements[positions.Current].GetValueOrDefault();
            if (--count == 0)
                yield break;
        }
    }

    private (long Start, long End)? SparseRangeFrom(IndexedArrayIndex first) =>
        IsInitialized && _maximumIndex is { } maximum && first.Value <= maximum + _positionOffset
            ? (first.Value - _positionOffset, maximum) : null;

    // Both singleton and range selection seek into the existing tree without counting the subset.
    private SortedSet<long> PositionsInRange((long Start, long End) range) =>
        range.Start == -_positionOffset ? SparsePositions : SparsePositions.GetViewBetween(range.Start, range.End);

    private SortedSet<long> SparsePositions => _positions
        ?? throw new InvalidOperationException("A sparse indexed array needs an ordered position index.");

    /// <summary>Enumerates index bytes in numeric order without a dense view.</summary>
    public IEnumerable<ShellValue> PresentKeys => DenseCount is { } count
        ? Enumerable.Range(0, count).Select(position => ShellValue.FromInteger(position))
        : IsInitialized ? OrderedPositions().Select(position => ShellValue.FromInteger(position + _positionOffset)) : [];

    /// <summary>Gets one present position without allocating.</summary>
    public bool TryGet(
        IndexedArrayIndex index,
        out ShellValue value)
    {
        if (DenseCount is { } count)
        {
            var exists = index.Value < count;
            value = exists ? ReadDense((int)index.Value) : ShellValue.Empty;
            return exists;
        }
        if (IsInitialized)
            return TryGetSparse(index.Value, out value);
        value = ShellValue.Empty;
        return false;
    }

    private bool TryGetSparse(long index, out ShellValue value)
    {
        if (_maximumIndex is { } maximum && index <= maximum + _positionOffset
            && _elements.TryGetValue(index - _positionOffset, out var assigned) && assigned is { } stored)
        {
            value = stored;
            return true;
        }
        value = ShellValue.Empty;
        return false;
    }

    /// <summary>Adds or replaces one validated position.</summary>
    public void Set(IndexedArrayIndex index, ShellValue? value) => Set(index, value, memory: null);

    internal void Set(IndexedArrayIndex index, ShellValue? value, EvaluationMemory? memory) =>
        Set(index, value, memory, prepaidBytes: 0);

    internal void Set(IndexedArrayIndex index, ShellValue? value, EvaluationMemory? memory, long prepaidBytes,
        CancellationToken cancellationToken = default)
    {
        if (DirectoryStack is { } stack)
        {
            if (value is { } assigned)
                stack.SetSavedDirectory(index, assigned, memory);
            return;
        }
        if (!IsCallerArray)
            Set(index.Value - _positionOffset, value, memory, prepaidBytes, cancellationToken);
    }

    private void Set(long position, ShellValue? value, EvaluationMemory? memory, long prepaidBytes,
        CancellationToken cancellationToken = default)
    {
        if (HasFixedStorage || DirectoryStack != null)
            return;
        var present = _elements.TryGetValue(position, out var previous);
        var valueDelta = Variables.EstimateValueBytes(value.GetValueOrDefault())
            - Variables.EstimateValueBytes(previous.GetValueOrDefault());
        var valueBytes = checked(_valueBytes + valueDelta);
        var growthBytes = checked(Math.Max(0, valueDelta) + (present ? 0 : ElementMemoryBytes));
        var (replacementCapacity, overlap) = (0, 0L);
        if (memory != null && !present)
        {
            var capacity = _elements.EnsureCapacity(0);
            // Prepaid input already covers the first table when there is no old backing.
            if (capacity != 0 || prepaidBytes == 0)
                (replacementCapacity, overlap) = EstimateDictionaryGrowth(
                    capacity, checked(_elements.Count + 1), Math.Max(0, prepaidBytes - growthBytes));
        }
        memory?.Charge(checked(Math.Max(0, growthBytes - prepaidBytes) + overlap));
        if (!present && _positions == null && position != _elements.Count)
            EnableSparsePositions(memory?.CancellationToken ?? cancellationToken);
        if (replacementCapacity != 0)
            _elements.EnsureCapacity(replacementCapacity);
        _elements[position] = value;
        if (!present)
            _positions?.Add(position);
        _valueBytes = valueBytes;
        _entryCapacity = Math.Max(_entryCapacity, _elements.Count);
        MarkInitialized();
        if (!_maximumIndex.HasValue || position > _maximumIndex.Value)
            _maximumIndex = position;
        if (overlap != 0 && memory != null)
            memory.Workspace.Resize(memory.Workspace.Bytes - overlap);
    }

    /// <summary>Removes one position, updating the maximum only when its entry was removed.</summary>
    public void Remove(IndexedArrayIndex index, CancellationToken cancellationToken = default)
    {
        if (HasFixedStorage || DirectoryStack != null || IsCallerArray)
            return;
        RemovePosition(index.Value - _positionOffset, cancellationToken);
    }

    internal void RemoveFunctionName(IndexedArrayIndex index, EvaluationMemory memory)
    {
        if (!_editedCallerNames)
        {
            if (_callerOwner is not { } owner)
                throw new InvalidOperationException("Expected a caller name array.");
            var names = owner.ReadCallerArray(CallerArrayKind.FunctionName);
            var count = names.Count;
            if (!names.NamesVisible || index.Value >= count)
                return;
            memory.Charge((long)count * ElementMemoryBytes);
            var snapshot = new IndexedArray(isInitialized: true, capacity: count);
            for (var position = 0; position < count; position++)
            {
                memory.CancellationToken.ThrowIfCancellationRequested();
                snapshot.Set(position, names[position], memory, prepaidBytes: ElementMemoryBytes);
            }
            snapshot.RemovePosition(index.Value - _positionOffset, memory.CancellationToken);
            _elements = snapshot._elements;
            _positions = snapshot._positions;
            _valueBytes = snapshot._valueBytes;
            _entryCapacity = snapshot._entryCapacity;
            _maximumIndex = snapshot._maximumIndex;
            _editedCallerNames = true;
            return;
        }
        RemovePosition(index.Value - _positionOffset, memory.CancellationToken);
    }

    internal void PushCallerName(ShellValue name, EvaluationMemory memory)
    {
        // The existing elements move right by one logical position. Only the new head needs storage.
        var offset = _positionOffset + 1;
        Set(-offset, name, memory, prepaidBytes: 0);
        _positionOffset = offset;
    }

    internal void PopCallerName()
    {
        if (_elements.Count == 0)
            return;
        RemovePosition(_positions?.Min ?? 0, CancellationToken.None);
        _positionOffset = _elements.Count == 0 ? 0 : _positionOffset - 1;
    }

    private void RemovePosition(long position, CancellationToken cancellationToken)
    {
        if (_positions == null && position >= 0 && position < _elements.Count - 1L)
            EnableSparsePositions(cancellationToken);
        if (!_elements.Remove(position, out var previous))
            return;
        _valueBytes -= Variables.EstimateValueBytes(previous.GetValueOrDefault());
        _positions?.Remove(position);
        if (_maximumIndex == position)
            _maximumIndex = _elements.Count == 0 ? null : _positions?.Max ?? _elements.Count - 1L;
    }

    private void EnableSparsePositions(CancellationToken cancellationToken)
    {
        // Existing entries retain admission for their position nodes. Publish only a complete index.
        var positions = new SortedSet<long>();
        var count = _elements.Count;
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            positions.Add(index);
        }
        _positions = positions;
    }

    /// <summary>Creates an owned array at contiguous positions starting from zero.</summary>
    public static IndexedArray FromSequential(IReadOnlyList<ShellValue> values)
    {
        var array = new IndexedArray(isInitialized: true);
        array.SetSequential(0, values, memory: null, CancellationToken.None);
        return array;
    }

    /// <summary>Checks for the same initialized singleton and backing as a fresh status array.</summary>
    internal bool HasCompactStatus(int status) =>
        IsInitialized && !IsCallerArray && _entryCapacity == 1 && _positionOffset == 0 && _maximumIndex == 0
        && _elements.MatchesStatus(status);

    /// <summary>Replaces foreground status values using the caller's admitted result backing.</summary>
    internal static IndexedArray FromForegroundStatuses(
        Variables.ForegroundStatuses statuses, IndexedArray? previous, CancellationToken cancellationToken)
    {
        var count = statuses.Count;
        // When the old array fits, Bash updates its existing elements in index order before
        // appending at ordinal positions. A shorter status list rebuilds from position zero.
        var preserved = previous != null && previous._elements.Count <= count && previous._maximumIndex >= previous._elements.Count
            ? previous : null;
        if (preserved == null && statuses.SingleStatus is >= 0 and <= 9 and var digit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new IndexedArray(new IndexedStorage((byte)digit), positions: null, maximumIndex: 0,
                isInitialized: previous?.IsInitialized ?? true)
            {
                _entryCapacity = 1,
                _valueBytes = Variables.EstimateValueBytes(ShellValue.FromInteger(digit))
            };
        }

        var capacity = count;
        if (preserved != null)
        {
            // An appended ordinal can overwrite a preserved position. Only the final entry needs a slot.
            var firstAppend = preserved._elements.Count;
            capacity -= preserved.CountPresentPositions(firstAppend, count - firstAppend, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        var array = new IndexedArray(isInitialized: true, capacity: capacity <= 1 ? 0 : capacity);
        var index = 0;
        if (preserved != null)
            foreach (var position in preserved.OrderedPositions())
                array.Set(position + preserved._positionOffset, FormatStatusAt(index++), memory: null, prepaidBytes: 0);
        for (; index < count; index++)
            array.Set(index, FormatStatusAt(index), memory: null, prepaidBytes: 0);
        array.IsInitialized = previous?.IsInitialized ?? true;
        return array;

        ShellValue FormatStatusAt(int offset)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ShellValue.FromInteger(statuses[offset]);
        }
    }

    /// <summary>Publishes admitted records after checking dictionary growth for the whole batch.</summary>
    internal void SetSequential(
        uint origin, IReadOnlyList<ShellValue> values, EvaluationMemory? memory, CancellationToken cancellationToken) =>
        SetSequential(origin, values, memory, cancellationToken, (long)values.Count * ElementMemoryBytes);

    /// <summary>Admits uncovered entry storage and dictionary growth before changing any record.</summary>
    internal void SetSequential(uint origin, IReadOnlyList<ShellValue> values, EvaluationMemory? memory,
        CancellationToken cancellationToken, long prepaidEntryBytes)
    {
        if (DirectoryStack is { } stack)
        {
            stack.SetSavedDirectories(origin, values, memory, cancellationToken);
            return;
        }
        if (HasFixedStorage || IsCallerArray)
            return;
        var count = values.Count;
        var capacity = _elements.EnsureCapacity(0);
        var mayGrow = capacity != 0 && count > capacity - _elements.Count;
        if (memory != null && (mayGrow || prepaidEntryBytes < (long)count * ElementMemoryBytes))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var added = CountNewPositions();
            var newEntryBytes = (long)added * ElementMemoryBytes;
            // New position nodes must still fit alongside the replacement dictionary.
            var dictionaryCredit = Math.Max(prepaidEntryBytes, newEntryBytes) - added * PositionNodeBytes;
            var (replacement, overlap) = mayGrow
                ? EstimateDictionaryGrowth(capacity, checked(_elements.Count + added), dictionaryCredit)
                : (capacity == 0 && count > 1 ? count : 0, 0L);
            var charge = Math.Max(0, newEntryBytes - prepaidEntryBytes) + overlap;
            if (charge > 0)
                memory.Charge(charge);
            var release = charge;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (replacement != 0)
                    _elements.EnsureCapacity(replacement);
                release = overlap;
            }
            finally
            {
                if (release != 0)
                    memory.Workspace.Resize(memory.Workspace.Bytes - release);
            }
        }
        else if (capacity == 0 && count > 1)
        {
            _elements.EnsureCapacity(count);
        }

        for (var index = 0; index < count; index++)
            Set(IndexedArrayIndex.FromUnsigned(unchecked(origin + (uint)index)), values[index],
                memory: null, prepaidBytes: 0, cancellationToken);
        MarkInitialized();

        int CountNewPositions()
        {
            var beforeWrap = (int)Math.Min(count, (long)uint.MaxValue + 1 - origin);
            return count - CountPresentPositions(origin, beforeWrap, cancellationToken)
                - CountPresentPositions(0, count - beforeWrap, cancellationToken);
        }
    }

    private int CountPresentPositions(long first, int length, CancellationToken cancellationToken)
    {
        var firstPosition = first - _positionOffset;
        if (length == 0 || _maximumIndex is not { } maximum || firstPosition > maximum)
            return 0;
        var minimum = _positions?.Min ?? 0;
        var start = Math.Max(minimum, firstPosition);
        var last = Math.Min(maximum, firstPosition + length - 1);
        if (start > last)
            return 0;
        if (maximum - minimum == _elements.Count - 1L)
            return (int)(last - start + 1);
        if (start == last)
            return _elements.ContainsKey(start) ? 1 : 0;

        var positions = start == minimum && last == maximum ? SparsePositions : SparsePositions.GetViewBetween(start, last);
        var existing = 0;
        foreach (var _ in positions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            existing++;
        }
        return existing;
    }

    private (int Capacity, long Overlap) EstimateDictionaryGrowth(int capacity, int required, long prepaidBytes)
    {
        if (required <= capacity)
            return (0, 0);

        var replacementCapacity = (int)Math.Min(int.MaxValue, Math.Max(required, Math.Max(3L, 2L * capacity)));
        // Reuse the part of the retained estimate above the live table and nodes.
        var liveStorage = 128 + DictionarySlotBytes * capacity + PositionNodeBytes * _elements.Count;
        var headroom = Math.Max(0, (long)_entryCapacity * ElementMemoryBytes - liveStorage);
        var replacement = 128 + DictionarySlotBytes * (2L * replacementCapacity + 1);
        return (replacementCapacity, Math.Max(0, replacement - headroom - prepaidBytes));
    }

    /// <summary>
    /// Captures the legacy public inspection view in which holes are empty values.
    /// </summary>
    /// <remarks>
    /// Allocation grows with the maximum index, not the number of present elements.
    /// Use sparse lookup or cloning when a dense compatibility view is not required.
    /// </remarks>
    public List<ShellValue> CaptureDenseValues()
    {
        var callerOwner = _editedCallerNames ? null : _callerOwner;
        var caller = callerOwner == null ? default : callerOwner.ReadCallerArray(_callerKind);
        var denseCount = callerOwner == null ? DenseCount : IsFunctionNames && !caller.NamesVisible ? 0 : caller.Count;
        int count;
        if (denseCount is { } length)
            count = length;
        else
        {
            if (!IsInitialized || MaxIndex is not { } maximum)
                return [];
            if (maximum >= int.MaxValue)
                throw new InvalidOperationException("A sparse indexed array is too large for the legacy dense view.");
            count = checked((int)maximum + 1);
        }

        var values = new List<ShellValue>(count);
        // The new backing array already contains ShellValue.Empty in each slot.
        CollectionsMarshal.SetCount(values, count);
        var destination = CollectionsMarshal.AsSpan(values);
        if (callerOwner != null)
        {
            for (var index = 0; index < destination.Length; index++)
                destination[index] = caller[index];
        }
        else if (denseCount.HasValue)
        {
            for (var index = 0; index < destination.Length; index++)
                destination[index] = ReadDense(index);
        }
        else
            _elements.CopyTo(destination, _positionOffset);
        return values;
    }

    /// <summary>Copies sparse storage. A directory view keeps its shell owner until rebind at a fork.</summary>
    public IndexedArray Clone()
    {
        if (_callerOwner != null)
            return _editedCallerNames ? ForCallerOwner(_callerOwner) : this;
        if (HasFixedStorage || DirectoryStack != null)
            return this;
        return new IndexedArray(_elements.Clone(),
            _positions == null ? null : new SortedSet<long>(_positions), _maximumIndex, IsInitialized)
        {
            _valueBytes = _valueBytes,
            _entryCapacity = _elements.Count,
            _positionOffset = _positionOffset
        };
    }

    /// <summary>Copies a reached directory view for a detached variable scope.</summary>
    internal IndexedArray CaptureDirectoryStack(EvaluationMemory? memory, CancellationToken cancellationToken)
    {
        var count = Count;
        memory?.Charge((long)count * ElementMemoryBytes);
        var snapshot = new IndexedArray(isInitialized: true, capacity: count);
        for (var position = 0; position < count; position++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryGet(IndexedArrayIndex.FromUnsigned((uint)position), out var value))
                snapshot.Set(IndexedArrayIndex.FromUnsigned((uint)position), value, memory, prepaidBytes: ElementMemoryBytes);
        }
        return snapshot;
    }

    /// <summary>Keeps an admitted single-digit foreground status inline until a write needs its table.</summary>
    private struct IndexedStorage
    {
        private Dictionary<long, ShellValue?>? _entries;
        private readonly byte _status;

        internal IndexedStorage(int capacity) => _entries = new(capacity);
        internal IndexedStorage(byte status) => _status = status;
        private IndexedStorage(Dictionary<long, ShellValue?> entries) => _entries = entries;

        internal readonly int Count => _entries?.Count ?? 1;
        private readonly ShellValue StatusValue => ShellValue.FromInteger(_status);

        internal readonly bool MatchesStatus(int status) => _entries == null ? _status == status
            : _entries.TryGetValue(0, out var value) && value is { } previous
                && previous.Bytes.Equals(ShellValue.FromInteger(status).Bytes);

        internal ShellValue? this[long position]
        {
            readonly get => _entries is { } entries ? entries[position]
                : position == 0 ? StatusValue : throw new KeyNotFoundException();
            set => GetMutableEntries()[position] = value;
        }

        internal readonly bool TryGetValue(long position, out ShellValue? value)
        {
            if (_entries is { } entries)
                return entries.TryGetValue(position, out value);
            value = position == 0 ? StatusValue : null;
            return value.HasValue;
        }

        internal readonly bool ContainsKey(long position) => _entries?.ContainsKey(position) ?? position == 0;
        internal int EnsureCapacity(int capacity) => GetMutableEntries().EnsureCapacity(capacity);
        internal bool Remove(long position, out ShellValue? value) => GetMutableEntries().Remove(position, out value);

        internal readonly IndexedStorage Clone() => _entries is { } entries
            ? new IndexedStorage(new Dictionary<long, ShellValue?>(entries)) : this;

        internal readonly void CopyTo(Span<ShellValue> destination, long positionOffset)
        {
            if (_entries is { } entries)
            {
                foreach (var entry in entries)
                    destination[checked((int)(entry.Key + positionOffset))] = entry.Value.GetValueOrDefault();
            }
            else
                destination[checked((int)positionOffset)] = StatusValue;
        }

        private Dictionary<long, ShellValue?> GetMutableEntries() =>
            _entries ??= new Dictionary<long, ShellValue?>(1) { [0] = StatusValue };
    }
}

/// <summary>Stores associative-array entries in deterministic byte order, not Bash hash-table order.</summary>
internal sealed class AssociativeArray
{
    // Subtree sizes let slices seek by ordinal without walking the preceding keys.
    private Entry? _root;
    private long _valueBytes;
    internal long EstimatedMemoryBytes => (long)(_root?.Count ?? 0) * IndexedArray.ElementMemoryBytes + _valueBytes;

    /// <summary>Creates an empty array, retaining whether it has received an assignment.</summary>
    public AssociativeArray(bool isInitialized)
    {
        IsInitialized = isInitialized;
    }

    /// <summary>Distinguishes a declaration-only array from an assigned array, including an empty one.</summary>
    public bool IsInitialized { get; private set; }

    /// <summary>Records an assignment even when a compound append has no elements.</summary>
    public void MarkInitialized() => IsInitialized = true;

    /// <summary>Hides retained entries until the next assignment.</summary>
    public void HideEntries() => IsInitialized = false;

    /// <summary>Gets one validated key without allocating.</summary>
    public bool TryGet(
        AssociativeArrayKey key,
        out ShellValue value)
    {
        for (var entry = IsInitialized ? _root : null; entry != null;)
        {
            var order = ShellValue.ByteOrder.Compare(key.Value, entry.Key);
            if (order == 0)
            {
                value = entry.Value.GetValueOrDefault();
                return entry.Value.HasValue;
            }
            entry = order < 0 ? entry.Left : entry.Right;
        }
        value = ShellValue.Empty;
        return false;
    }

    /// <summary>Adds or replaces one validated non-empty key.</summary>
    public void Set(AssociativeArrayKey key, ShellValue? value) => Set(key, value, memory: null);

    internal void Set(AssociativeArrayKey key, ShellValue? value, EvaluationMemory? memory)
    {
        _root = Insert(_root);
        MarkInitialized();

        Entry Insert(Entry? entry)
        {
            if (entry == null)
            {
                var added = checked(Variables.EstimateValueBytes(key.Value) + Variables.EstimateValueBytes(value.GetValueOrDefault()));
                var nextBytes = checked(_valueBytes + added);
                memory?.Charge(checked(IndexedArray.ElementMemoryBytes + added));
                var inserted = new Entry(key.Value, value);
                _valueBytes = nextBytes;
                return inserted;
            }

            var order = ShellValue.ByteOrder.Compare(key.Value, entry.Key);
            if (order == 0)
            {
                var delta = Variables.EstimateValueBytes(value.GetValueOrDefault())
                    - Variables.EstimateValueBytes(entry.Value.GetValueOrDefault());
                var nextBytes = checked(_valueBytes + delta);
                memory?.Charge(Math.Max(0, delta));
                entry.Value = value;
                _valueBytes = nextBytes;
                return entry;
            }

            if (order < 0)
                entry.Left = Insert(entry.Left);
            else
                entry.Right = Insert(entry.Right);
            return Balance(entry);
        }
    }

    /// <summary>Removes one key without changing the array's declaration or initialization state.</summary>
    public void Remove(AssociativeArrayKey key)
    {
        _root = Delete(_root);

        Entry? Delete(Entry? entry)
        {
            if (entry == null)
                return null;
            var order = ShellValue.ByteOrder.Compare(key.Value, entry.Key);
            if (order < 0)
                entry.Left = Delete(entry.Left);
            else if (order > 0)
                entry.Right = Delete(entry.Right);
            else
            {
                _valueBytes -= Variables.EstimateValueBytes(entry.Key) + Variables.EstimateValueBytes(entry.Value.GetValueOrDefault());
                if (entry.Left == null)
                    return entry.Right;
                if (entry.Right == null)
                    return entry.Left;
                var right = DetachFirst(entry.Right, out var successor);
                successor.Left = entry.Left;
                successor.Right = right;
                return Balance(successor);
            }
            return Balance(entry);
        }

        static Entry? DetachFirst(Entry entry, out Entry first)
        {
            if (entry.Left == null)
            {
                first = entry;
                return entry.Right;
            }
            entry.Left = DetachFirst(entry.Left, out first);
            return Balance(entry);
        }
    }

    /// <summary>Enumerates values by byte-ordered key without copying; consume before mutating.</summary>
    public IEnumerable<ShellValue> PresentValues => ValuesFrom(0, int.MaxValue);

    /// <summary>Seeks to a zero-based ordinal and yields a bounded byte-ordered range without copying.</summary>
    internal IEnumerable<ShellValue> ValuesFrom(int first, int count) =>
        Enumerate(first, count).Select(static entry => entry.Value.GetValueOrDefault());

    /// <summary>Enumerates keys and values together in byte order, including unassigned keys.</summary>
    internal IEnumerable<KeyValuePair<ShellValue, ShellValue?>> Entries =>
        Enumerate(0, int.MaxValue).Select(static entry => KeyValuePair.Create(entry.Key, entry.Value));

    /// <summary>Gets the number of present entries.</summary>
    public int Count => IsInitialized ? _root?.Count ?? 0 : 0;

    /// <summary>Enumerates keys in the same deterministic order as their values.</summary>
    public IEnumerable<ShellValue> PresentKeys => Enumerate(0, int.MaxValue).Select(static entry => entry.Key);

    /// <summary>Captures a detached dictionary whose enumeration follows byte key order.</summary>
    public Dictionary<ShellValue, ShellValue> CaptureValues()
    {
        var values = new Dictionary<ShellValue, ShellValue>(Count);
        foreach (var entry in Enumerate(0, int.MaxValue))
            values.Add(entry.Key, entry.Value.GetValueOrDefault());
        return values;
    }

    /// <summary>Creates an independent associative array with the same entries.</summary>
    public AssociativeArray Clone() => new(IsInitialized) { _root = _root?.Clone(), _valueBytes = _valueBytes };

    private IEnumerable<Entry> Enumerate(int first, int count)
    {
        if (!IsInitialized || _root is not { } root || count <= 0 || first >= root.Count)
            yield break;

        first = Math.Max(0, first);
        var pending = Math.Min(count, root.Count - first) == 1 ? null : new Stack<Entry>(root.Height);
        Entry? selected = root;
        while (selected != null)
        {
            var leftCount = selected.Left?.Count ?? 0;
            if (first == leftCount)
                break;
            if (first > leftCount)
            {
                first -= leftCount + 1;
                selected = selected.Right;
            }
            else
            {
                pending?.Push(selected);
                selected = selected.Left;
            }
        }

        if (pending == null)
        {
            if (selected != null)
                yield return selected;
            yield break;
        }
        if (selected != null)
            pending.Push(selected);

        while (pending.TryPop(out var next))
        {
            yield return next;
            if (--count == 0)
                yield break;
            for (var entry = next.Right; entry != null; entry = entry.Left)
                pending.Push(entry);
        }
    }

    private static Entry Balance(Entry entry)
    {
        entry.Refresh();
        var difference = Height(entry.Left) - Height(entry.Right);
        if (difference > 1 && entry.Left is { } left)
        {
            if (left.Right is { } inner && inner.Height > Height(left.Left))
                left = RotateLeft(left, inner);
            return RotateRight(entry, left);
        }
        if (difference < -1 && entry.Right is { } right)
        {
            if (right.Left is { } inner && inner.Height > Height(right.Right))
                right = RotateRight(right, inner);
            return RotateLeft(entry, right);
        }
        return entry;

        static Entry RotateLeft(Entry entry, Entry right)
        {
            entry.Right = right.Left;
            right.Left = entry;
            entry.Refresh();
            right.Refresh();
            return right;
        }

        static Entry RotateRight(Entry entry, Entry left)
        {
            entry.Left = left.Right;
            left.Right = entry;
            entry.Refresh();
            left.Refresh();
            return left;
        }
    }

    private static int Height(Entry? entry) => entry?.Height ?? 0;

    private sealed class Entry(ShellValue key, ShellValue? value)
    {
        public ShellValue Key { get; } = key;
        public ShellValue? Value { get; set; } = value;
        public Entry? Left { get; set; }
        public Entry? Right { get; set; }
        public int Height { get; private set; } = 1;
        public int Count { get; private set; } = 1;

        public void Refresh()
        {
            Height = 1 + Math.Max(AssociativeArray.Height(Left), AssociativeArray.Height(Right));
            Count = 1 + (Left?.Count ?? 0) + (Right?.Count ?? 0);
        }

        public Entry Clone() => new(Key, Value) { Left = Left?.Clone(), Right = Right?.Clone(), Height = Height, Count = Count };
    }
}
