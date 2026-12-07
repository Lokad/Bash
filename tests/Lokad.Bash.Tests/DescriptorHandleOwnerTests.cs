using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests;

public sealed class DescriptorHandleOwnerTests
{
    [Fact]
    public void EmptyOwnersShareTheirViewUntilAnAdmittedAcquisition()
    {
        var parent = new DescriptorHandleOwner();
        var child = parent.Capture();
        var empty = new DescriptorHandleOwner().Handles;
        Assert.Empty(empty);
        Assert.Same(empty, parent.Handles);
        Assert.Same(empty, child.Handles);

        var governor = new MemoryGovernor(1024);
        using var owner = governor.CreateScope();
        using var capacity = new MemoryCapacity(owner, 0);
        parent.PrepareAdditional(0, capacity);
        Assert.Equal(0, governor.ReservedBytes);
        using (governor.Reserve(governor.LimitBytes))
            Assert.Throws<MemoryBudgetExceededException>(() => parent.PrepareAdditional(1, capacity));
        Assert.Same(empty, parent.Handles);

        parent.PrepareAdditional(1, capacity);
        var descriptor = new FileDescriptor(40);
        parent.AddPrepared(descriptor);

        Assert.Equal(descriptor, Assert.Single(parent.Handles));
        Assert.Same(empty, child.Handles);
        Assert.Empty(child.Handles);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(128)]
    public void PublicationSettlementKeepsTransferOrderWithoutNewAdmission(int count)
    {
        var governor = new MemoryGovernor(4 * 1024 * 1024);
        var counted = new CountingMemoryBudget(governor);
        using var owner = counted.CreateScope();
        using var memory = new MemoryCapacity(owner, 0);
        var handles = new DescriptorHandleOwner();
        handles.PrepareAdditional(1, memory);
        handles.AddPrepared(new FileDescriptor(40));
        for (var index = count - 1; index >= 0; index--)
        {
            handles.PreparePublication(memory);
            handles.PublishNewPrepared(new FileDescriptor(100 + index));
        }
        var retained = handles.OwnedMemoryBytes;
        var calls = counted.AdmissionCalls;
        using var blocking = governor.Reserve(governor.LimitBytes - governor.ReservedBytes);
        Assert.Equal(0, handles.SettlePublication(new FileDescriptor(40), discard: false));
        long retired = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < count; index++)
            retired += handles.SettlePublication(new FileDescriptor(100 + index), discard: false);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(calls, counted.AdmissionCalls);
        Assert.True(allocated <= 1024, $"Settlement allocated {allocated} bytes.");
        Assert.Equal(new[] { new FileDescriptor(40) }.Concat(Enumerable.Range(100, count).Select(i => new FileDescriptor(i))), handles.Handles);
        Assert.Equal(retained - handles.OwnedMemoryBytes, retired);
        if (count == 128) Assert.True(retired > 0);
        else Assert.Equal(0, retired);
        Assert.Same(handles.Handles, handles.Capture().Handles);
    }

    [Fact]
    public void PublicationRequiresBothOrderAndPendingAdmission()
    {
        var handles = new DescriptorHandleOwner();
        var existing = new FileDescriptor(40);
        var added = new FileDescriptor(41);
        handles.PrepareAdditional(2, memory: null);
        handles.AddPrepared(existing);

        Assert.Throws<InvalidOperationException>(() => handles.PublishNewPrepared(added));
        Assert.Equal(existing, Assert.Single(handles.Handles));

        handles.PreparePublication(memory: null);
        handles.PublishNewPrepared(added);
        Assert.Throws<InvalidOperationException>(() => handles.Capture());
        Assert.Equal(0, handles.SettlePublication(added, discard: false));
        Assert.Equal([existing, added], handles.Capture().Handles);
    }

    [Fact]
    public void RefusedDetachmentLeavesTheBorrowedHandlesUnchanged()
    {
        var borrowed = Enumerable.Range(0, 1024).Select(i => new FileDescriptor(100 + i)).ToArray();
        var handles = new DescriptorHandleOwner(borrowed);
        using var owner = new MemoryGovernor(0).CreateScope();
        using var capacity = new MemoryCapacity(owner, 0);

        Assert.Throws<MemoryBudgetExceededException>(() => handles.PrepareAdditional(1, capacity));

        Assert.Same(borrowed, handles.Handles);
        Assert.Equal(0, handles.OwnedMemoryBytes);
        Assert.Equal(borrowed, handles.Handles);
    }

    [Fact]
    public void ForksBorrowCompletedStorageUntilTheirOwnAdmittedWrite()
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var counted = new CountingMemoryBudget(governor);
        using var owner = counted.CreateScope();
        using var capacity = new MemoryCapacity(owner, 0);
        var parent = new DescriptorHandleOwner();
        parent.PrepareAdditional(2, capacity);
        parent.AddPrepared(new FileDescriptor(40));
        parent.AddPrepared(new FileDescriptor(41));
        var calls = counted.AdmissionCalls;
        var child = parent.Capture();
        Assert.Same(parent.Handles, child.Handles);
        Assert.Equal(0, child.OwnedMemoryBytes);
        child.AddPrepared(new FileDescriptor(40)); // Existing entries do not mutate shared storage.
        Assert.Equal(calls, counted.AdmissionCalls);

        child.PrepareAdditional(1, capacity);
        child.AddPrepared(new FileDescriptor(42));
        parent.PrepareAdditional(0, capacity);
        Assert.True(parent.RemovePrepared(new FileDescriptor(40)));

        Assert.Equal(new[] { new FileDescriptor(41) }, parent.Handles);
        Assert.Equal(new[] { new FileDescriptor(40), new FileDescriptor(41), new FileDescriptor(42) }, child.Handles);
        Assert.NotSame(parent.Handles, child.Handles);
        Assert.True(parent.OwnedMemoryBytes > 0 && child.OwnedMemoryBytes > 0);
    }

    [Fact]
    public void RefusedParentWriteDoesNotAlterAnExistingFork()
    {
        var parent = new DescriptorHandleOwner();
        parent.PrepareAdditional(1, null);
        parent.AddPrepared(new FileDescriptor(40));
        var child = parent.Capture();
        var retained = parent.OwnedMemoryBytes;
        using var owner = new MemoryGovernor(0).CreateScope();
        using var capacity = new MemoryCapacity(owner, 0);

        Assert.Throws<MemoryBudgetExceededException>(() => parent.PrepareAdditional(1, capacity));

        Assert.Same(parent.Handles, child.Handles);
        Assert.Equal(retained, parent.OwnedMemoryBytes);
        Assert.Equal(new[] { new FileDescriptor(40) }, child.Handles);
    }
}
