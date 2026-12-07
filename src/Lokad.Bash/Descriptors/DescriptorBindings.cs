using Lokad.Bash.Memory;

namespace Lokad.Bash;

/// <summary>Maps interpreter-local descriptor numbers to host handles without owning their lifetimes.</summary>
/// <remarks>
/// Keep one mutable value per owner; share additional mappings through captured snapshots, not value copies.
/// Standard streams stay inline. Additional bindings share immutable indexed slots across captures.
/// </remarks>
public partial struct DescriptorBindings
{
    private DescriptorMap? _additional;
    private DescriptorMap.Builder? _writer;
    private DescriptorBinding _stdIn;
    private DescriptorBinding _stdOut;
    private DescriptorBinding _stdErr;

    internal readonly long AdditionalMemoryBytes => _writer != null ? DescriptorMap.EstimateMemoryBytes(_writer.SlotCount)
        : _additional == null ? 0 : DescriptorMap.EstimateMemoryBytes(_additional.SlotCount);

    internal readonly long OwnedMemoryBytes => _writer != null ? AdditionalMemoryBytes : 0;

    public readonly FileDescriptor StdIn => _stdIn.Handle;
    public readonly FileDescriptor StdOut => _stdOut.Handle;
    public readonly FileDescriptor StdErr => _stdErr.Handle;

    public DescriptorBindings(FileDescriptor stdIn, FileDescriptor stdOut, FileDescriptor stdErr)
        : this(new DescriptorBinding(stdIn), new DescriptorBinding(stdOut), new DescriptorBinding(stdErr), additional: null)
    {
    }

    private DescriptorBindings(DescriptorBinding stdIn, DescriptorBinding stdOut, DescriptorBinding stdErr,
        DescriptorMap? additional)
    {
        _additional = additional;
        _writer = null;
        _stdIn = stdIn;
        _stdOut = stdOut;
        _stdErr = stdErr;
    }

    public readonly FileDescriptor Resolve(LogicalDescriptor descriptor) => ResolveBinding(descriptor).Handle;

    internal readonly DescriptorBinding ResolveBinding(LogicalDescriptor descriptor) => descriptor.Number <= 2
        ? ResolveBinding(descriptor, _stdIn, _stdOut, _stdErr, null)
        : TryGetAdditionalValue(descriptor, out var binding) ? binding : DescriptorBinding.Closed;

    /// <summary>Updates a binding without closing handles; returns whether its value changed.</summary>
    public bool Set(LogicalDescriptor descriptor, FileDescriptor handle) =>
        Set(descriptor, new DescriptorBinding(handle));

    internal bool Set(LogicalDescriptor descriptor, DescriptorBinding binding) =>
        Set(descriptor, binding, memory: null);

    internal bool Set(LogicalDescriptor descriptor, DescriptorBinding binding, MemoryCapacity? memory) =>
        PublishSet(descriptor, binding, PrepareSet(descriptor, binding, memory));

    internal readonly record struct PreparedWrite(FileDescriptor Previous, int Position, bool Changes);

    internal bool PublishSet(LogicalDescriptor descriptor, DescriptorBinding binding, PreparedWrite prepared)
    {
        if (!prepared.Changes)
            return false;
        switch (descriptor.Number)
        {
            case 0:
                _stdIn = binding;
                return true;
            case 1:
                _stdOut = binding;
                return true;
            case 2:
                _stdErr = binding;
                return true;
        }

        var writer = _writer ?? new DescriptorMap.Builder(_additional ?? DescriptorMap.Empty);
        writer.Set(descriptor, binding, prepared.Position, prepared.Previous);
        _writer = writer;
        _additional = null;
        return true;
    }

    /// <summary>Reads the previous binding and admits backing for a change without publishing it.</summary>
    internal readonly PreparedWrite PrepareSet(LogicalDescriptor descriptor, DescriptorBinding binding, MemoryCapacity? memory)
    {
        if (descriptor.Number <= 2)
        {
            var standard = ResolveBinding(descriptor);
            return new PreparedWrite(standard.Handle, -1, !IsUnchanged(standard, binding));
        }
        var position = GetAdditionalSlot(descriptor, out var previous);
        var present = position >= 0;
        if (present && IsUnchanged(previous, binding))
            return new PreparedWrite(previous.Handle, position, Changes: false);
        if (memory != null)
        {
            // Admit transitive backing and replacement headroom before the tree is changed.
            var requiredSlots = _writer?.RequiredSlots(present) ?? _additional?.RequiredSlots(present) ?? 1;
            var required = DescriptorMap.EstimateMemoryBytes(requiredSlots);
            var owned = OwnedMemoryBytes;
            if (required > owned)
                memory.Grow(required - owned);
        }
        return new PreparedWrite(previous.Handle, position, Changes: true);
    }

    // A caller supplying only the same handle leaves its established access mode in place.
    private static bool IsUnchanged(DescriptorBinding current, DescriptorBinding proposed) =>
        current.Handle == proposed.Handle && (current.IsWriteOnly || !proposed.IsWriteOnly);

    /// <summary>Removes an additional binding, or marks a standard stream closed, without closing its handle.</summary>
    public bool Remove(LogicalDescriptor descriptor)
    {
        if (descriptor.Number <= 2)
            return Set(descriptor, FileDescriptor.Closed);
        if (!HasMapping(descriptor))
            return false;

        var writer = _writer ?? new DescriptorMap.Builder(_additional ?? DescriptorMap.Empty);
        writer.Remove(descriptor);
        _writer = writer;
        _additional = null;
        return true;
    }

    private readonly bool TryGetAdditionalValue(LogicalDescriptor descriptor, out DescriptorBinding binding) =>
        GetAdditionalSlot(descriptor, out binding) >= 0;

    private readonly int GetAdditionalSlot(LogicalDescriptor descriptor, out DescriptorBinding binding)
    {
        if (_writer != null) return _writer.GetSlot(descriptor, out binding);
        if (_additional != null) return _additional.GetSlot(descriptor, out binding);
        binding = DescriptorBinding.Closed;
        return -1;
    }

    public readonly bool HasMapping(LogicalDescriptor descriptor) => descriptor.Number <= 2
        || (_writer?.ContainsKey(descriptor) ?? _additional?.ContainsKey(descriptor) ?? false);

    public readonly bool References(FileDescriptor handle) =>
        StdIn == handle || StdOut == handle || StdErr == handle
            || (_writer?.ContainsValue(handle) ?? _additional?.ContainsValue(handle) ?? false);

    /// <summary>Freezes standard streams and additional mappings without copying or acquiring handle ownership.</summary>
    public Snapshot Capture() => new(ref this);

    private static bool HasMapping(LogicalDescriptor descriptor,
        DescriptorMap? additional) =>
        descriptor.Number <= 2 || additional?.ContainsKey(descriptor) == true;

    private static DescriptorBinding ResolveBinding(LogicalDescriptor descriptor,
        DescriptorBinding stdIn, DescriptorBinding stdOut, DescriptorBinding stdErr,
        DescriptorMap? additional) => descriptor.Number switch
    {
        0 => stdIn,
        1 => stdOut,
        2 => stdErr,
        _ => additional != null && additional.TryGetValue(descriptor, out var binding) ? binding : DescriptorBinding.Closed
    };
}
