using System;
using System.Collections;
using System.Collections.Generic;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Helpers;

/// <summary>Indexes live handles in encounter order, reusing removed slots without moving their neighbors.</summary>
/// <remarks>One serialized owner mutates the set. Enumeration borrows it and must finish before mutation.</remarks>
internal sealed class OrderedDescriptorSet : IReadOnlyCollection<FileDescriptor>
{
    private Dictionary<FileDescriptor, int>? _positions;
    private List<Entry>? _entries;
    private int _first = -1;
    private int _last = -1;
    private int _free = -1;

    public int Count => _positions?.Count ?? 0;
    public long EstimatedMemoryBytes => _entries is { Capacity: > 0 } entries
        ? checked(256L + 16L * entries.Capacity + 32L * (_positions?.EnsureCapacity(0) ?? 0)) : 0;

    public bool Contains(FileDescriptor descriptor) => _positions?.ContainsKey(descriptor) == true;

    /// <summary>Admits replacement overlap before growing either backing container.</summary>
    public void PrepareAdditional(int additional, MemoryCapacity? memory)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(additional);
        if (additional > int.MaxValue - Count)
            throw new ByteMemoryBuilder.LimitExceededException();
        var required = Count + additional;
        var indexCapacity = _positions?.EnsureCapacity(0) ?? 0;
        var entryCapacity = _entries?.Capacity ?? 0;
        if (required <= indexCapacity && required <= entryCapacity)
            return;
        var indexTarget = required <= indexCapacity ? indexCapacity : Grow(indexCapacity, required);
        var entryTarget = required <= entryCapacity ? entryCapacity : Grow(entryCapacity, required);
        var estimate = checked(256L + (indexTarget == indexCapacity ? 0 : 32L * (2L * indexTarget + 1))
            + (entryTarget == entryCapacity ? 0 : 16L * entryTarget));
        memory?.Grow(estimate);
        if (indexTarget != indexCapacity)
            (_positions ??= new()).EnsureCapacity(indexTarget);
        if (entryTarget != entryCapacity)
            (_entries ??= new()).Capacity = entryTarget;

        static int Grow(int capacity, int required) =>
            (int)Math.Min(int.MaxValue, Math.Max(required, Math.Max(4L, 2L * capacity)));
    }

    /// <summary>Publishes a handle using previously prepared capacity; existing handles keep their order.</summary>
    public bool AddPrepared(FileDescriptor descriptor)
    {
        if (Contains(descriptor))
            return false;
        AddNewPrepared(descriptor);
        return true;
    }

    /// <summary>Publishes a handle whose absence and capacity were established by the caller.</summary>
    public void AddNewPrepared(FileDescriptor descriptor) => AddNewPrepared(descriptor, atFront: false);

    /// <summary>Prepends a newly encountered handle, preserving the position of an existing handle.</summary>
    public bool AddFirstPrepared(FileDescriptor descriptor)
    {
        if (Contains(descriptor))
            return false;
        AddNewPrepared(descriptor, atFront: true);
        return true;
    }

    private void AddNewPrepared(FileDescriptor descriptor, bool atFront)
    {
        var positions = _positions;
        var entries = _entries;
        if (positions == null || entries == null || positions.Count >= positions.EnsureCapacity(0)
            || positions.Count >= entries.Capacity)
            throw new InvalidOperationException("Descriptor tracking capacity was not prepared.");
        var index = _free >= 0 ? _free : entries.Count;
        positions.Add(descriptor, index);
        var entry = atFront ? new Entry(descriptor, -1, _first) : new Entry(descriptor, _last, -1);
        if (_free >= 0)
        {
            _free = entries[index].Next;
            entries[index] = entry;
        }
        else
            entries.Add(entry);
        Link(entries, index, entry);
    }

    public bool Remove(FileDescriptor descriptor)
    {
        if (_entries is not { } entries || _positions is not { } positions || !positions.Remove(descriptor, out var index))
            return false;
        Unlink(entries, entries[index]);
        entries[index] = new Entry(default, -1, _free);
        _free = index;
        return true;
    }

    /// <summary>Moves an existing handle to the end without changing its backing slot or membership.</summary>
    public bool MoveToLast(FileDescriptor descriptor)
    {
        if (_entries is not { } entries || _positions is not { } positions || !positions.TryGetValue(descriptor, out var index))
            return false;
        if (index == _last)
            return true;

        Unlink(entries, entries[index]);
        var entry = new Entry(descriptor, _last, -1);
        entries[index] = entry;
        Link(entries, index, entry);
        return true;
    }

    private void Link(List<Entry> entries, int index, Entry entry)
    {
        if (entry.Previous >= 0)
        {
            var previous = entries[entry.Previous];
            previous.Next = index;
            entries[entry.Previous] = previous;
        }
        else
            _first = index;
        if (entry.Next >= 0)
        {
            var next = entries[entry.Next];
            next.Previous = index;
            entries[entry.Next] = next;
        }
        else
            _last = index;
    }

    private void Unlink(List<Entry> entries, Entry entry)
    {
        if (entry.Previous >= 0)
        {
            var previous = entries[entry.Previous];
            previous.Next = entry.Next;
            entries[entry.Previous] = previous;
        }
        else
            _first = entry.Next;
        if (entry.Next >= 0)
        {
            var next = entries[entry.Next];
            next.Previous = entry.Previous;
            entries[entry.Next] = next;
        }
        else
            _last = entry.Previous;
    }

    public bool TryPeekFirst(out FileDescriptor descriptor)
    {
        if (_first >= 0 && _entries is { } entries)
        {
            descriptor = entries[_first].Descriptor;
            return true;
        }
        descriptor = default;
        return false;
    }

    /// <summary>Ends a consumed batch while retaining its admitted backing storage.</summary>
    public void Clear()
    {
        // Dictionary.Clear touches every bucket at the retained high-water width.
        // Bounded batches must visit only their live entries after an earlier wide batch.
        while (TryPeekFirst(out var descriptor))
            Remove(descriptor);
    }

    /// <summary>Discards empty backing storage only after its final consumer has settled.</summary>
    public void ReleaseStorage()
    {
        if (Count != 0)
            throw new InvalidOperationException("Live descriptors still require cleanup.");
        _positions = null;
        _entries = null;
        _first = _last = _free = -1;
    }

    public IEnumerator<FileDescriptor> GetEnumerator()
    {
        if (_entries is { } entries)
            for (var index = _first; index >= 0; index = entries[index].Next)
                yield return entries[index].Descriptor;
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private struct Entry(FileDescriptor descriptor, int previous, int next)
    {
        public FileDescriptor Descriptor = descriptor;
        public int Previous = previous;
        public int Next = next;
    }
}
