using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Lokad.Bash.Memory;

/// <summary>Prepays capacity for one serialized owner's estimates and reusable scratch space.</summary>
/// <remarks>
/// Logical usage can shrink without returning prepaid capacity to the governor. That capacity
/// remains charged until trimmed, disposed or published, so repeated records spend local credit rather than
/// admitting each item separately. Publication leaves logical usage charged to the enclosing scope.
/// Refused admission fails the operation, including requests for spare capacity.
/// Owners must stop all users before disposing this allowance or its enclosing memory scope.
/// Capacity adjustments require a live owner, including adjustments that leave usage unchanged.
/// </remarks>
public sealed class MemoryCapacity : IDisposable
{
    private const long CapacityIncrementBytes = 64 * 1024;
    private const long MinimumGrowthBytes = 256;
    private const long DisposedBaseline = -1;
    private const long IndexHeaderBytes = 64;
    private readonly IMemoryBudget _budget;
    private IMemoryReservation? _reservation;
    private long _retainedBaseline;
    private long _growthCeiling;

    private bool IsDisposed => _retainedBaseline == DisposedBaseline;

    internal IMemoryBudget Budget => _budget;

    public MemoryCapacity(IMemoryBudget budget, long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        _budget = budget;
        if (bytes != 0)
            _reservation = budget.Reserve(bytes);
        Bytes = bytes;
    }

    /// <summary>Reuses an admitted reservation when adapting a non-throwing host contract.</summary>
    private MemoryCapacity(IMemoryBudget budget, IMemoryReservation reservation)
    {
        _budget = budget;
        _reservation = reservation;
        Bytes = reservation.Bytes;
    }

    /// <summary>Admits an initial estimate exactly, then amortizes resizing through reusable capacity.</summary>
    public static bool TryReserve(IMemoryBudget budget, long bytes, [NotNullWhen(true)] out IMemoryReservation? reservation)
    {
        if (!budget.TryReserve(bytes, out var admitted))
        {
            reservation = null;
            return false;
        }
        reservation = new CapacityReservation(admitted, new MemoryCapacity(budget, admitted));
        return true;
    }

    // External runtimes serialize each reservation. Keep logical usage separate
    // from prepaid capacity, refunding large releases with hysteresis.
    private sealed class CapacityReservation(IMemoryReservation reservation, MemoryCapacity capacity) : IMemoryReservation
    {
        public long Bytes => reservation.Bytes == 0 ? 0 : capacity.Bytes;

        public bool TryResize(long bytes)
        {
            var previous = capacity.Bytes;
            if (!capacity.TryResize(bytes))
                return false;
            if (bytes < previous)
                capacity.TrimExcess();
            return true;
        }

        public void Dispose() => capacity.Dispose();
    }

    /// <summary>The last logical usage recorded by this helper, excluding unused prepaid capacity.</summary>
    /// <remarks>Disposing or detaching this helper clears the estimate. The enclosing scope controls the live charge.</remarks>
    public long Bytes { get; private set; }

    public bool TryResize(long bytes) => TryResize(bytes, _retainedBaseline);

    /// <summary>Admits logical usage and updates the retained share used for workspace growth.</summary>
    internal void ResizeWithRetainedBaseline(long bytes, long retainedBaseline)
    {
        if (!TryResize(bytes, retainedBaseline))
            throw new MemoryBudgetExceededException();
        _retainedBaseline = retainedBaseline;
    }

    private bool TryResize(long bytes, long retainedBaseline)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        return TryResizeValidated(bytes, retainedBaseline, _reservation?.Bytes ?? 0);
    }

    private bool TryResizeValidated(long bytes, long retainedBaseline, long previous)
    {
        if (bytes > previous)
        {
            var ceiling = _growthCeiling;
            // A grow past the previous capacity uses its earlier rounding basis.
            var growthBase = bytes > ceiling && ceiling > previous ? ceiling : previous;
            var capacity = GrowthCapacity(growthBase, bytes);
            if (retainedBaseline != 0)
            {
                var retained = Math.Min(bytes, retainedBaseline);
                var requiredWorkspace = bytes - retained;
                var workspace = growthBase <= retained || requiredWorkspace > CapacityIncrementBytes
                    ? GrowthCapacity(Math.Max(0, growthBase - retained), requiredWorkspace)
                    : Math.Max(MinimumGrowthBytes, BitOperations.RoundUpToPowerOf2((uint)requiredWorkspace));
                // Excluding retained bytes must not move a request above its original
                // total-capacity rounding boundary.
                capacity = retained + Math.Min(workspace, capacity - retained);
            }
            if (bytes <= ceiling)
                capacity = Math.Min(capacity, ceiling);
            var admitted = _reservation is { } reservation
                ? reservation.TryResize(capacity)
                : _budget.TryReserve(capacity, out _reservation);
            if (!admitted)
                return false;
            if (ceiling != 0 && capacity >= ceiling)
                _growthCeiling = 0;
        }
        else if (previous == 0)
        {
            CheckEmptyCapacityLifetime();
        }
        Bytes = bytes;
        return true;
    }

    private static long GrowthCapacity(long previous, long required) =>
        previous == 0 ? required : required <= CapacityIncrementBytes
            ? Math.Max(required, Math.Min(CapacityIncrementBytes, Math.Max(MinimumGrowthBytes, previous * 2)))
            : required > long.MaxValue - (CapacityIncrementBytes - 1)
                ? required : (required + CapacityIncrementBytes - 1) / CapacityIncrementBytes * CapacityIncrementBytes;

    public void Resize(long bytes)
    {
        if (!TryResize(bytes))
            throw new MemoryBudgetExceededException();
    }

    public void Grow(long bytes)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (!TryResizeValidated(checked(Bytes + bytes), _retainedBaseline, _reservation?.Bytes ?? 0))
            throw new MemoryBudgetExceededException();
    }

    /// <summary>Settles logical usage and trims excess credit after a command.</summary>
    internal void ResizeAndTrim(long bytes)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        var prepaid = _reservation?.Bytes ?? 0;
        if (!TryResizeValidated(bytes, _retainedBaseline, prepaid))
            throw new MemoryBudgetExceededException();
        if (bytes > prepaid)
            prepaid = _reservation?.Bytes ?? 0;
        if (!TryTrimExcess(CapacityIncrementBytes, prepaid))
            throw new MemoryBudgetExceededException();
    }

    internal static long ArrayBackingBytes<T>(int capacity) =>
        capacity == 0 ? 0 : 32L + (long)Unsafe.SizeOf<T>() * capacity;

    /// <summary>Admits a list's replacement array and releases the previous array after growth.</summary>
    internal void PrepareListCapacity<T>(List<T> list, int additional)
    {
        var previous = list.Capacity;
        var required = checked(list.Count + additional);
        if (required <= previous)
            return;

        var capacity = (int)Math.Max(required, Math.Min(Array.MaxLength, Math.Max(4L, 2L * previous)));
        Grow(ArrayBackingBytes<T>(capacity));
        list.Capacity = capacity;
        Resize(Bytes - ArrayBackingBytes<T>(previous));
    }

    /// <summary>Admits room for one dictionary entry and any overlapping backing arrays.</summary>
    internal void PrepareDictionaryCapacity<TKey, TValue>(Dictionary<TKey, TValue> dictionary, long bytesPerEntry)
        where TKey : notnull
    {
        if (!TryPrepareDictionaryCapacity(dictionary, bytesPerEntry))
            throw new MemoryBudgetExceededException();
    }

    internal bool TryPrepareDictionaryCapacity<TKey, TValue>(Dictionary<TKey, TValue> dictionary, long bytesPerEntry)
        where TKey : notnull =>
        TryPrepareDictionaryCapacity(dictionary, bytesPerEntry, minimumCapacity: 3);

    /// <summary>Admits the next replacement, with a caller-provided minimum when growth is needed.</summary>
    internal bool TryPrepareDictionaryCapacity<TKey, TValue>(Dictionary<TKey, TValue> dictionary, long bytesPerEntry,
        int minimumCapacity)
        where TKey : notnull
    {
        var previous = dictionary.EnsureCapacity(0);
        if (dictionary.Count < previous)
            return true;

        var (target, replacement) = IndexGrowth(previous, bytesPerEntry, minimumCapacity);
        if (!TryResize(checked(Bytes + replacement)))
            return false;
        var capacity = dictionary.EnsureCapacity(target);
        FinishIndexGrowth(previous, capacity, replacement, bytesPerEntry);
        return true;
    }

    /// <summary>Admits replacement backing before adding a missing item to a full set.</summary>
    internal void PrepareSetCapacity<T>(HashSet<T> set, T item, long bytesPerEntry) =>
        PrepareSetCapacity(set, item, bytesPerEntry, minimumCapacity: 3);

    internal void PrepareSetCapacity<T>(HashSet<T> set, T item, long bytesPerEntry, int minimumCapacity)
    {
        var previous = set.EnsureCapacity(0);
        if (set.Count < previous || set.Contains(item))
            return;

        var (target, replacement) = IndexGrowth(previous, bytesPerEntry, minimumCapacity);
        Grow(replacement);
        var capacity = set.EnsureCapacity(target);
        FinishIndexGrowth(previous, capacity, replacement, bytesPerEntry);
    }

    /// <summary>Estimates descriptor membership-index growth before its replacement is allocated.</summary>
    internal static (int Target, long Replacement) DescriptorIndexGrowth(int previous, int required) =>
        IndexGrowth(previous, bytesPerEntry: 32, Math.Max(4, required), headerBytes: 128);

    private static (int Target, long Replacement) IndexGrowth(int previous, long bytesPerEntry, int minimumCapacity,
        long headerBytes = IndexHeaderBytes)
    {
        var target = (int)Math.Min(int.MaxValue, Math.Max(minimumCapacity, 2L * previous));
        // Account for prime rounding and the previous index until EnsureCapacity returns.
        var replacement = checked(headerBytes + bytesPerEntry * (2L * target + 1));
        return (target, replacement);
    }

    private void FinishIndexGrowth(int previous, int capacity, long replacement, long bytesPerEntry) =>
        Resize(Bytes - replacement - IndexBackingBytes(previous, bytesPerEntry) + IndexBackingBytes(capacity, bytesPerEntry));

    private static long IndexBackingBytes(long count, long bytesPerEntry) =>
        count == 0 ? 0 : checked(IndexHeaderBytes + bytesPerEntry * count);

    /// <summary>Returns large amounts of unused credit after a batch has relinquished its storage.</summary>
    public void TrimExcess()
    {
        if (!TryTrimExcess(CapacityIncrementBytes))
            throw new MemoryBudgetExceededException();
    }

    /// <summary>Returns surplus before an external operation, with a small allowance for reuse.</summary>
    internal void TrimExcessAtHandoff() => _ = TryTrimExcess(MinimumGrowthBytes);

    /// <summary>Refunds abandoned scratch and keeps the previous capacity as a growth bound.</summary>
    internal void TrimAbandonedScratchAtHandoff(long priorUsage, bool priorHandoff)
    {
        var prepaid = _reservation?.Bytes ?? 0;
        var priorCapacity = TrimmedCapacity(Math.Max(prepaid, _growthCeiling), priorUsage,
            priorHandoff ? MinimumGrowthBytes : CapacityIncrementBytes);
        if (TryTrimExcess(MinimumGrowthBytes))
            _growthCeiling = priorCapacity > (_reservation?.Bytes ?? 0) ? priorCapacity : 0;
    }

    private bool TryTrimExcess(long retainedCredit)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return TryTrimExcess(retainedCredit, _reservation?.Bytes ?? 0);
    }

    private bool TryTrimExcess(long retainedCredit, long prepaid)
    {
        if (prepaid == 0)
        {
            CheckEmptyCapacityLifetime();
            return true;
        }
        var capacity = TrimmedCapacity(prepaid, Bytes, retainedCredit);
        if (capacity < prepaid && _reservation is { } reservation && !reservation.TryResize(capacity))
            return false;
        if (_growthCeiling != 0)
        {
            var ceiling = TrimmedCapacity(_growthCeiling, Bytes, retainedCredit);
            _growthCeiling = ceiling > capacity ? ceiling : 0;
        }
        return true;
    }

    // Keep one increment of slack after trimming, and another before the next trim.
    // Otherwise a descending record loop would resize the reservation on every release.
    private static long TrimmedCapacity(long prepaid, long bytes, long retainedCredit) =>
        prepaid - bytes > 2 * retainedCredit ? checked(bytes + retainedCredit) : prepaid;

    /// <summary>Returns spare credit so a refused operation does not starve later work.</summary>
    public void ReleaseUnusedCapacity()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_reservation is { } reservation)
            reservation.Resize(Bytes);
        else
            CheckEmptyCapacityLifetime();
        _growthCeiling = 0;
    }

    /// <summary>Returns spare credit before publication when the live reservation accepts shrinking.</summary>
    internal void ReleaseUnusedCapacityOnPublication()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_reservation is not { } reservation || reservation.Bytes <= Bytes || reservation.TryResize(Bytes))
            _growthCeiling = 0;
    }

    /// <summary>Leaves logical usage charged to the enclosing scope and returns unused credit.</summary>
    /// <remarks>This ends the capacity owner's lifetime; retained data must stay within that scope.</remarks>
    public void DetachReservation()
    {
        ReleaseUnusedCapacity();
        _reservation = null;
        Bytes = 0;
        _retainedBaseline = DisposedBaseline;
    }

    private void CheckEmptyCapacityLifetime()
    {
        // A zero reading can also mean that the reservation's enclosing scope ended.
        if (_reservation is { } reservation)
        {
            _ = reservation.TryResize(0);
            return;
        }

        // Unused scratch owns no reservation. A host budget can check its lifetime
        // through the empty-scope operation, which requests no admission.
        if (!MemoryGovernor.TryCheckLifetime(_budget))
            _budget.CreateScope().Dispose();
    }

    public void Dispose()
    {
        if (IsDisposed)
            return;
        _retainedBaseline = DisposedBaseline;
        Bytes = 0;
        _reservation?.Dispose();
    }
}
