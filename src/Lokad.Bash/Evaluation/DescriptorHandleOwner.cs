using System;
using System.Collections.Generic;
using System.Linq;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>One redirection lifetime's handle index, with admitted detachment after a borrow.</summary>
/// <remarks>One evaluator mutates this owner. Forks capture storage and never mutate their source.</remarks>
internal sealed class DescriptorHandleOwner
{
    private IReadOnlyCollection<FileDescriptor> _handles;
    private OrderedDescriptorSet? _owned;
    private HashSet<FileDescriptor>? _unsettled;
    private bool _shared;

    public DescriptorHandleOwner() : this(Array.Empty<FileDescriptor>()) { }

    public DescriptorHandleOwner(IReadOnlyCollection<FileDescriptor> borrowed) => _handles = borrowed;

    public IReadOnlyCollection<FileDescriptor> Handles => _handles;
    public long OwnedMemoryBytes => checked((_owned?.EstimatedMemoryBytes ?? 0)
        + PendingMemoryBytes(_unsettled?.EnsureCapacity(0) ?? 0));

    private static long PendingMemoryBytes(int capacity) => capacity == 0 ? 0 : 128L + 16L * capacity;

    public bool Contains(FileDescriptor descriptor) => _handles is OrderedDescriptorSet indexed
        ? indexed.Contains(descriptor) : _handles.Contains(descriptor);

    public DescriptorHandleOwner Capture()
    {
        if (_unsettled?.Count > 0)
            throw new InvalidOperationException("Unsettled descriptor ownership cannot be borrowed.");
        _shared = true;
        return new DescriptorHandleOwner(_handles);
    }

    /// <summary>Prepares publication/removal before changing a persistent mapping.</summary>
    public void PrepareAdditional(int additional, MemoryCapacity? memory)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(additional);
        if (_owned != null && !_shared)
        {
            _owned.PrepareAdditional(additional, memory);
            return;
        }
        if (additional > int.MaxValue - _handles.Count)
            throw new ByteMemoryBuilder.LimitExceededException();
        var count = _handles.Count + additional;
        if (count == 0)
            return;
        var replacement = new OrderedDescriptorSet();
        replacement.PrepareAdditional(count, memory);
        foreach (var descriptor in _handles)
            replacement.AddPrepared(descriptor);
        _owned = replacement;
        _handles = replacement;
        _shared = false;
    }

    public void AddPrepared(FileDescriptor descriptor)
    {
        if (_owned is { } owned && !_shared)
            owned.AddPrepared(descriptor);
        else if (!Contains(descriptor))
            throw new InvalidOperationException("Descriptor ownership was not prepared.");
    }

    /// <summary>Admits membership and ordering metadata before a persistent binding is published.</summary>
    public void PreparePublication(MemoryCapacity? memory)
    {
        PrepareAdditional(1, memory);
        var pending = _unsettled ??= new HashSet<FileDescriptor>();
        var capacity = pending.EnsureCapacity(0);
        if (pending.Count < capacity)
            return;
        var (target, peak) = MemoryCapacity.DescriptorIndexGrowth(capacity, checked(pending.Count + 1));
        memory?.Grow(peak);
        pending.EnsureCapacity(target);
    }

    /// <summary>Publishes a new owner after membership was checked and publication was admitted.</summary>
    public void PublishNewPrepared(FileDescriptor descriptor)
    {
        if (_unsettled == null || _unsettled.Count >= _unsettled.EnsureCapacity(0))
            throw new InvalidOperationException("Descriptor publication was not prepared.");
        if (_owned == null || _shared)
            throw new InvalidOperationException("Descriptor ownership was not prepared.");
        _owned.AddNewPrepared(descriptor);
        _unsettled.Add(descriptor);
    }

    /// <summary>Settles a pending handle or discards it, returning the bytes of any retired pending index.</summary>
    public long SettlePublication(FileDescriptor descriptor, bool discard)
    {
        if (_unsettled is not { Count: > 0 } pending)
            return 0;
        if (_owned is not { } owned || _shared)
            throw new InvalidOperationException("Descriptor settlement was not prepared.");
        if (!pending.Remove(descriptor))
            return 0;
        var changed = discard ? owned.Remove(descriptor) : owned.MoveToLast(descriptor);
        if (!changed)
            throw new InvalidOperationException("A pending descriptor has no owner.");
        if (pending.Count != 0)
            return 0;

        // Reuse a small marker index; a completed wide batch no longer owns its large scratch.
        var capacity = pending.EnsureCapacity(0);
        if (capacity <= 64)
            return 0;
        _unsettled = null;
        return PendingMemoryBytes(capacity);
    }

    public bool RemovePrepared(FileDescriptor descriptor)
    {
        if (!Contains(descriptor))
            return false;
        if (_owned == null || _shared)
            throw new InvalidOperationException("Descriptor ownership removal was not prepared.");
        return _owned.Remove(descriptor);
    }

    /// <summary>Drops this owner's storage after all handle users and close attempts have settled.</summary>
    public void Retire()
    {
        _handles = Array.Empty<FileDescriptor>();
        _owned = null;
        _unsettled = null;
        _shared = false;
    }
}
