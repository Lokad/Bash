using System;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>Owns mutable logical bindings; redirection scopes separately own host-handle lifetimes.</summary>
/// <remarks>
/// Shared bindings keep standard streams inline and copy only changed paths in additional mappings.
/// This table adds Bash's allocation cursor; redirection scopes retain closing responsibility.
/// A table has one evaluator owner; captured snapshots may be read concurrently by child evaluations.
/// </remarks>
internal sealed partial class DescriptorTable
{
    private const int FirstAllocatedDescriptorNumber = 10;
    private DescriptorBindings _bindings;
    private uint _bindingRevision;
    private int _nextAllocationNumber;
    // Slots strictly between the cursor and this exclusive end remain occupied after a lower close.
    // Zero means the cursor has no known occupied range above it.
    private int _occupiedAllocationEnd;

    internal long OwnedMemoryBytes => _bindings.OwnedMemoryBytes;

    public FileDescriptor StdIn => _bindings.StdIn;
    public FileDescriptor StdOut => _bindings.StdOut;
    public FileDescriptor StdErr => _bindings.StdErr;

    public DescriptorTable()
        : this(FileDescriptor.StdIn, FileDescriptor.StdOut, FileDescriptor.StdErr)
    {
    }

    public DescriptorTable(FileDescriptor stdIn, FileDescriptor stdOut, FileDescriptor stdErr)
        : this(new DescriptorBindings(stdIn, stdOut, stdErr), nextAllocationNumber: FirstAllocatedDescriptorNumber,
            occupiedAllocationEnd: 0)
    {
    }

    private DescriptorTable(DescriptorBindings bindings, int nextAllocationNumber, int occupiedAllocationEnd)
    {
        _bindings = bindings;
        _nextAllocationNumber = nextAllocationNumber;
        _occupiedAllocationEnd = occupiedAllocationEnd;
    }

    /// <summary>Captures stable bindings without copying mappings or transferring handle ownership.</summary>
    public Snapshot Capture() => new(this);

    /// <summary>Forks independent mutable bindings, sharing captured mappings until a write.</summary>
    public DescriptorTable Clone() => Capture().Fork();

    public FileDescriptor Resolve(LogicalDescriptor descriptor) =>
        _bindings.Resolve(descriptor);

    internal DescriptorBinding ResolveBinding(LogicalDescriptor descriptor) => _bindings.ResolveBinding(descriptor);

    public void Set(LogicalDescriptor descriptor, FileDescriptor handle) =>
        Set(descriptor, new DescriptorBinding(handle));

    internal void Set(LogicalDescriptor descriptor, DescriptorBinding binding) =>
        Set(descriptor, binding, memory: null);

    internal void Set(LogicalDescriptor descriptor, DescriptorBinding binding, EvaluationMemory? memory)
    {
        if (_bindings.Set(descriptor, binding, memory?.Workspace))
            RecordBindingChange(descriptor, binding);
    }

    private void RecordBindingChange(LogicalDescriptor descriptor, DescriptorBinding binding)
    {
        _bindingRevision = unchecked(_bindingRevision + 1);
        if (descriptor.Number < FirstAllocatedDescriptorNumber)
            return;

        var number = descriptor.Number;
        if (binding.Handle.IsClosed)
        {
            if (number < _nextAllocationNumber)
            {
                _occupiedAllocationEnd = _nextAllocationNumber;
                _nextAllocationNumber = number;
            }
            else if (number < _occupiedAllocationEnd)
                _occupiedAllocationEnd = number;
        }
        else if (number == _nextAllocationNumber && number < int.MaxValue)
        {
            _nextAllocationNumber = Math.Max(number + 1, _occupiedAllocationEnd);
            _occupiedAllocationEnd = 0;
            TryFindAvailableDescriptor(out _);
        }
    }

    internal readonly record struct PreparedWrite(DescriptorBindings.PreparedWrite Binding, uint Revision);

    /// <summary>Admits backing and saves the observed slot for the current persistent publication.</summary>
    internal PreparedWrite PrepareSet(LogicalDescriptor descriptor, DescriptorBinding binding, MemoryCapacity? memory) =>
        new(_bindings.PrepareSet(descriptor, binding, memory), _bindingRevision);

    internal void PublishSet(LogicalDescriptor descriptor, DescriptorBinding binding, PreparedWrite prepared)
    {
        // All receivers in this batch get the same descriptor and binding. A
        // table shared by two frames can already have received the change.
        if (prepared.Revision == _bindingRevision && _bindings.PublishSet(descriptor, binding, prepared.Binding))
            RecordBindingChange(descriptor, binding);
    }

    /// <summary>Finds the first free script descriptor from 10; host handle numbers do not participate.</summary>
    public bool TryFindAvailableDescriptor(out LogicalDescriptor descriptor)
    {
        while (true)
        {
            descriptor = new LogicalDescriptor(_nextAllocationNumber);
            if (Resolve(descriptor).IsClosed)
                return true;
            if (_nextAllocationNumber == int.MaxValue)
                return false;
            _nextAllocationNumber++;
        }
    }

    public bool HasMapping(LogicalDescriptor descriptor) => _bindings.HasMapping(descriptor);

    public bool References(FileDescriptor handle) =>
        _bindings.References(handle);
}
