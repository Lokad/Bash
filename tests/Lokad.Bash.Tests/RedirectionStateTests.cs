using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests;

public sealed class RedirectionStateTests
{
    [Fact]
    public void ReplacementTrackingStartsWithTheSharedEmptyView()
    {
        var tracked = new RedirectionEvaluation([], new DescriptorTable(), RedirectionOrigin.Command,
            trackReplacedHandles: true, reportMoveRestorationFailure: false);
        var temporary = new RedirectionEvaluation([], new DescriptorTable(), RedirectionOrigin.Command,
            trackReplacedHandles: false, reportMoveRestorationFailure: false);

        Assert.Empty(tracked.ReplacedHandles);
        Assert.Same(temporary.ReplacedHandles, tracked.ReplacedHandles);
    }

    [Fact]
    public void PersistentPublicationUsesTheBoundaryFoundDuringAdmission()
    {
        var descriptor = LogicalDescriptor.StdOut;
        var root = new DescriptorTable();
        var older = new DescriptorTable();
        var boundary = new DescriptorTable();
        var reached = new DescriptorTable();
        var olderChanges = new ObservedChangeSet();
        var boundaryChanges = new ObservedChangeSet { descriptor };
        var reachedChanges = new ObservedChangeSet();
        var state = new RedirectionState(root);
        state.Push(older, new DescriptorHandleOwner(), olderChanges, memory: null);
        state.Push(boundary, new DescriptorHandleOwner(), boundaryChanges, memory: null);
        state.Push(reached, new DescriptorHandleOwner(), reachedChanges, memory: null);
        var replacement = new FileDescriptor(42);

        state.SetPersistentDescriptor(descriptor, new DescriptorBinding(replacement), memory: null, acquired: false);

        Assert.Equal(replacement, reached.StdOut);
        Assert.Equal(replacement, boundary.StdOut);
        Assert.Equal(FileDescriptor.StdOut, older.StdOut);
        Assert.Equal(FileDescriptor.StdOut, root.StdOut);
        Assert.Equal(1, reachedChanges.Checks);
        Assert.Equal(1, boundaryChanges.Checks);
        Assert.Equal(0, olderChanges.Checks);
    }

    [Fact]
    public void PersistentPublicationInsertsAnAliasedTablesSlotOnce()
    {
        var descriptor = new LogicalDescriptor(10);
        var binding = new DescriptorBinding(new FileDescriptor(42));
        var shared = new DescriptorTable();
        var middle = new DescriptorTable();
        var state = new RedirectionState(shared);
        state.Push(middle, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>(), memory: null);
        state.Push(shared, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>(), memory: null);

        state.SetPersistentDescriptor(descriptor, binding, memory: null, acquired: false);

        Assert.Equal(binding, shared.ResolveBinding(descriptor));
        Assert.Equal(binding, middle.ResolveBinding(descriptor));
        Assert.True(shared.TryFindAvailableDescriptor(out var next));
        Assert.Equal(new LogicalDescriptor(11), next);
    }

    [Fact]
    public void DeepPersistentPublicationAdmitsAndRefundsStagedSlots()
    {
        var descriptor = new LogicalDescriptor(14);
        var previous = new DescriptorBinding(new FileDescriptor(40));
        var replacement = new DescriptorBinding(new FileDescriptor(42));
        var tables = Enumerable.Range(0, 17).Select(_ => new DescriptorTable()).ToArray();
        foreach (var table in tables)
            table.Set(descriptor, previous);
        var state = new RedirectionState(tables[0]);
        foreach (var table in tables.Skip(1))
            state.Push(table, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>(), memory: null);

        var refusing = new MemoryGovernor(64);
        var limited = new EvaluationMemory(refusing);
        state.SetPersistentDescriptor(descriptor, previous, limited, acquired: false);
        Assert.Equal(0, refusing.PeakBytes);
        Assert.Throws<MemoryBudgetExceededException>(() => state.SetPersistentDescriptor(descriptor, replacement, limited, acquired: false));
        Assert.All(tables, table => Assert.Equal(previous, table.ResolveBinding(descriptor)));
        Assert.Equal(0, refusing.ReservedBytes);
        limited.Finish(retainVariables: false);

        var governor = new MemoryGovernor(4096);
        var memory = new EvaluationMemory(governor);
        state.SetPersistentDescriptor(descriptor, replacement, memory, acquired: false);
        Assert.All(tables, table => Assert.Equal(replacement, table.ResolveBinding(descriptor)));
        Assert.True(governor.PeakBytes > 0);
        Assert.Equal(0, governor.ReservedBytes);
        memory.Finish(retainVariables: false);
    }

    private sealed class ObservedChangeSet : HashSet<LogicalDescriptor>, IReadOnlySet<LogicalDescriptor>
    {
        public int Checks { get; private set; }

        bool IReadOnlySet<LogicalDescriptor>.Contains(LogicalDescriptor descriptor)
        {
            Checks++;
            return Contains(descriptor);
        }
    }

    [Fact]
    public void ReferenceQueriesTraverseSavedMappingsWithoutAllocating()
    {
        var olderHandle = new FileDescriptor(40);
        var newerHandle = new FileDescriptor(41);
        var missingHandle = new FileDescriptor(42);
        var nearestHandle = new FileDescriptor(43);
        var older = new DescriptorTable();
        older.Set(LogicalDescriptor.StdOut, olderHandle);
        var newer = new DescriptorTable();
        newer.Set(LogicalDescriptor.StdOut, newerHandle);
        var nearest = new DescriptorTable();
        nearest.Set(LogicalDescriptor.StdOut, nearestHandle);
        var state = new RedirectionState(older);
        state.Push(nearest, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>(), memory: null);
        state.Push(newer, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>(), memory: null);
        var olderReferenced = false;
        var allExpected = false;

        AllocationAssert.SustainedReuse(CheckReferences, iterations: 256, maximumBytes: 0);
        Assert.True(olderReferenced);
        Assert.True(allExpected);

        void CheckReferences()
        {
            olderReferenced = state.References(olderHandle);
            allExpected = state.References(newerHandle)
                && state.References(nearestHandle)
                && !state.References(missingHandle);
        }
    }

    [Fact]
    public void ReceivingOwnershipRefusalPrecedesPersistentMapPublication()
    {
        var original = new FileDescriptor(40);
        var acquired = new FileDescriptor(41);
        var root = new DescriptorTable();
        root.Set(LogicalDescriptor.StdOut, original);
        var child = new DescriptorTable();
        child.Set(LogicalDescriptor.StdOut, acquired);
        var handles = new[] { acquired };
        var state = new RedirectionState(root);
        state.Push(child, new DescriptorHandleOwner(handles), new HashSet<LogicalDescriptor> { LogicalDescriptor.StdOut }, null);
        var counted = new CountingMemoryBudget(new MemoryGovernor(0));
        using var owner = counted.CreateScope();
        var memory = new EvaluationMemory(owner);

        var pending = new OrderedDescriptorSet();
        pending.PrepareAdditional(1, null);
        pending.AddPrepared(acquired);

        Assert.Throws<MemoryBudgetExceededException>(() => state.Preserve(memory, pending, null));

        Assert.Equal(original, root.StdOut);
        Assert.Same(child, state.CurrentTable);
        Assert.Equal(acquired, child.StdOut);
        Assert.Same(handles, state.Pop());
        var calls = counted.AdmissionCalls;
        var batch = new OrderedDescriptorSet();
        batch.PrepareAdditional(handles.Length, null); // Caller-owned manual cleanup storage.
        Assert.Equal(handles, state.TransferHandles(handles, memory, batch));
        Assert.Equal(calls, counted.AdmissionCalls); // Failed setup cleanup acquires no receiving storage.
        Assert.Empty(state.OpenedDescriptors);
    }

    [Fact]
    public void SharedRemovalStorageIsPreparedBeforeClosingTheMapping()
    {
        var handle = new FileDescriptor(40);
        var root = new DescriptorTable();
        root.Set(LogicalDescriptor.StdOut, handle);
        var original = new[] { handle };
        var state = new RedirectionState(inheritedTable: null);
        state.Push(root, new DescriptorHandleOwner(original), new HashSet<LogicalDescriptor>(), null);
        using var refused = new MemoryGovernor(0).CreateScope();
        Assert.Throws<MemoryBudgetExceededException>(() => state.SetPersistentDescriptor(
            LogicalDescriptor.StdOut, DescriptorBinding.Closed, new EvaluationMemory(refused), acquired: false));
        Assert.Equal(handle, root.StdOut);
        Assert.Same(original, state.OpenedDescriptors);

        var governor = new MemoryGovernor(1024 * 1024);
        var counted = new CountingMemoryBudget(governor);
        using var owner = counted.CreateScope();
        var memory = new EvaluationMemory(owner);
        state.SetPersistentDescriptor(LogicalDescriptor.StdOut, DescriptorBinding.Closed, memory, acquired: false);
        var calls = counted.AdmissionCalls;
        using var blocking = governor.Reserve(governor.LimitBytes - governor.ReservedBytes);

        Assert.True(state.TryTakeHandle(handle, memory));

        Assert.Equal(calls, counted.AdmissionCalls);
        Assert.Empty(state.OpenedDescriptors);
        Assert.Equal(new[] { handle }, original);
        Assert.True(governor.ReservedBytes > 0);
    }

    [Fact]
    public void HandleTraversalPreservesScopeOrderAndRepeatedAliases()
    {
        var state = new RedirectionState(inheritedTable: null);
        var borrowed = new FileDescriptor(7);
        var excluded = new FileDescriptor(9);
        var outer = new FileDescriptor(20);
        var inner = new FileDescriptor(21);
        var shared = new FileDescriptor(22);
        var last = new FileDescriptor(23);
        state.Push(new DescriptorTable(), new DescriptorHandleOwner([outer, shared, borrowed, excluded, last]),
            new HashSet<LogicalDescriptor>(), null);
        state.Push(new DescriptorTable(), new DescriptorHandleOwner([inner, shared, excluded]),
            new HashSet<LogicalDescriptor>(), null);
        var handles = state.EnumerateHandles().ToArray();

        Assert.Equal(new[] { inner, shared, excluded, outer, shared, borrowed, excluded, last }, handles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForksKeepIndependentMappingsAndDiscardParentRestorationFrames(bool nestedEvaluation)
    {
        var number = new LogicalDescriptor(10);
        var inherited = new FileDescriptor(20);
        var temporary = new FileDescriptor(21);
        var replacement = new FileDescriptor(22);
        var root = new DescriptorTable();
        root.Set(number, inherited);
        var state = new RedirectionState(root);
        var redirected = root.Clone();
        redirected.Set(number, temporary);
        var opened = new List<FileDescriptor> { temporary };
        state.Push(redirected, new DescriptorHandleOwner(opened), new HashSet<LogicalDescriptor> { number }, null);

        var child = nestedEvaluation
            ? state.ForkForNestedEvaluation(redirected.Capture().WithStandardStreams(
                FileDescriptor.StdIn, FileDescriptor.DevNull, FileDescriptor.StdErr), inheritedExitBindings: null)
            : state.ForkForSubshell(inheritedExitBindings: null);
        var childTable = Assert.IsType<DescriptorTable>(child.CurrentTable);

        Assert.Equal(temporary, childTable.Resolve(number));
        Assert.Equal(nestedEvaluation ? FileDescriptor.DevNull : FileDescriptor.StdOut, childTable.StdOut);
        Assert.Equal(FileDescriptor.StdOut, redirected.StdOut);
        Assert.Same(opened, child.OpenedDescriptors);

        child.SetPersistentDescriptor(number, new DescriptorBinding(replacement), null, acquired: false);
        Assert.Equal(replacement, childTable.Resolve(number));
        Assert.Equal(temporary, redirected.Resolve(number));
        Assert.Equal(inherited, root.Resolve(number));

        Assert.True(child.TryTakeHandle(temporary, null));
        Assert.Empty(child.OpenedDescriptors);
        Assert.Same(opened, state.OpenedDescriptors);
        Assert.Equal(new[] { temporary }, opened);
        Assert.Empty(child.Pop());
        Assert.Null(child.CurrentTable);

        Assert.Same(opened, state.Pop());
        Assert.Same(root, state.CurrentTable);
        Assert.Equal(inherited, root.Resolve(number));
    }

    [Fact]
    public void InheritedExitRestoresOverlappingBindingsFromNearestToOldest()
    {
        var number = new LogicalDescriptor(10);
        var outerBinding = new DescriptorBinding(new FileDescriptor(40), IsWriteOnly: true);
        var innerBinding = new DescriptorBinding(new FileDescriptor(41));
        var reachedBinding = new DescriptorBinding(new FileDescriptor(42));
        var root = new DescriptorTable();
        root.Set(number, outerBinding);
        var outer = new RedirectionState(root);
        var innerEntry = root.Clone();
        innerEntry.Set(number, innerBinding);
        var changed = new HashSet<LogicalDescriptor> { number };
        outer.Push(innerEntry, new DescriptorHandleOwner(), changed, memory: null);
        using var owner = new MemoryGovernor(64 * 1024).CreateScope();
        var memory = new EvaluationMemory(owner);
        var inner = outer.ForkForSubshell(outer.CaptureInheritedExitBindings(0, memory));
        var reached = innerEntry.Clone();
        reached.Set(number, reachedBinding);
        inner.Push(reached, new DescriptorHandleOwner(), changed, memory: null);
        var stage = inner.ForkForSubshell(inner.CaptureInheritedExitBindings(0, memory));
        var restoration = Assert.IsType<RedirectionState.PipelineExitRedirections>(
            stage.CaptureForPipelineExit(0, useInherited: true, memory));

        stage.RestoreForPipelineExit(restoration, memory);

        Assert.Equal(outerBinding, stage.CurrentTable?.ResolveBinding(number));
        Assert.Equal(reachedBinding, reached.ResolveBinding(number));
        Assert.Equal(innerBinding, innerEntry.ResolveBinding(number));
    }
}
