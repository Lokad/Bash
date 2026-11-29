using Lokad.Bash.Helpers;

namespace Lokad.Bash.Evaluation;

internal sealed partial class DescriptorTable
{
    /// <summary>Stable logical bindings that borrow their referenced host handles.</summary>
    /// <remarks>Additional mappings are immutable; writing tables share untouched paths.</remarks>
    internal readonly struct Snapshot
    {
        public DescriptorBindings.Snapshot Bindings { get; }
        public FileDescriptor StdIn => Bindings.StdIn;
        public FileDescriptor StdOut => Bindings.StdOut;
        public FileDescriptor StdErr => Bindings.StdErr;
        private readonly int _nextAllocationNumber;
        private readonly int _occupiedAllocationEnd;

        public static Snapshot Standard { get; } =
            FromInheritedBindings(DescriptorBindings.Snapshot.Standard);

        internal Snapshot(DescriptorTable table)
            : this(table._bindings.Capture(), table._nextAllocationNumber, table._occupiedAllocationEnd)
        {
        }

        private Snapshot(DescriptorBindings.Snapshot bindings, int nextAllocationNumber, int occupiedAllocationEnd)
        {
            Bindings = bindings;
            _nextAllocationNumber = nextAllocationNumber;
            _occupiedAllocationEnd = occupiedAllocationEnd;
        }

        /// <summary>Starts Bash allocation from 10; inherited occupied numbers are skipped when allocating.</summary>
        public static Snapshot FromInheritedBindings(DescriptorBindings.Snapshot bindings) =>
            new(bindings, FirstAllocatedDescriptorNumber, occupiedAllocationEnd: 0);

        public Snapshot WithStandardStreams(FileDescriptor stdIn, FileDescriptor stdOut, FileDescriptor stdErr) =>
            WithStandardStreams(new DescriptorBinding(stdIn), new DescriptorBinding(stdOut), new DescriptorBinding(stdErr));

        internal Snapshot WithStandardStreams(DescriptorBinding stdIn, DescriptorBinding stdOut, DescriptorBinding stdErr) =>
            new(Bindings.WithStandardStreams(stdIn, stdOut, stdErr), _nextAllocationNumber, _occupiedAllocationEnd);

        /// <summary>Creates an independent mutable owner without copying the captured mappings.</summary>
        public DescriptorTable Fork() => new(Bindings.Fork(), _nextAllocationNumber, _occupiedAllocationEnd);

        public FileDescriptor Resolve(LogicalDescriptor descriptor) =>
            Bindings.Resolve(descriptor);

        internal DescriptorBinding ResolveBinding(LogicalDescriptor descriptor) => Bindings.ResolveBinding(descriptor);

        public bool HasMapping(LogicalDescriptor descriptor) => Bindings.HasMapping(descriptor);

        /// <summary>Adds distinct referenced handles to caller-owned storage without acquiring closing responsibility.</summary>
        public void AddReferencedHandlesTo(ref DescriptorHandleCollector handles) =>
            Bindings.AddReferencedHandlesTo(ref handles);
    }
}
