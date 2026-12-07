using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class DescriptorMemoryTests
{
    [Fact]
    public void TouchedDescriptorsRetainOnlyTheCurrentIndexBacking()
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        var descriptors = new HashSet<LogicalDescriptor>();
        const long OtherWorkspace = 128;
        memory.Charge(OtherWorkspace);

        for (var index = 0; index < 64; index++)
        {
            var descriptor = new LogicalDescriptor(10 + index);
            RedirectionEvaluation.AddDescriptorToSet(descriptors, descriptor, memory);
            var retained = OtherWorkspace + 64L + 32L * descriptors.EnsureCapacity(0);
            Assert.Equal(retained, memory.Workspace.Bytes);

            RedirectionEvaluation.AddDescriptorToSet(descriptors, descriptor, memory);
            Assert.Equal(index + 1, descriptors.Count);
            Assert.Equal(retained, memory.Workspace.Bytes);
        }

        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void RefusedTouchedDescriptorGrowthPreservesMembershipForRetry()
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        var descriptors = new HashSet<LogicalDescriptor>();
        RedirectionEvaluation.AddDescriptorToSet(descriptors, new LogicalDescriptor(10), memory);
        var limit = descriptors.EnsureCapacity(0);
        for (var index = 1; index < limit; index++)
            RedirectionEvaluation.AddDescriptorToSet(descriptors, new LogicalDescriptor(10 + index), memory);
        memory.ReleaseUnusedCapacity();
        var retained = memory.Workspace.Bytes;
        var next = new LogicalDescriptor(10 + limit);

        using (owner.Reserve(governor.LimitBytes - governor.ReservedBytes))
        {
            RedirectionEvaluation.AddDescriptorToSet(descriptors, new LogicalDescriptor(10), memory);
            Assert.Throws<MemoryBudgetExceededException>(() => RedirectionEvaluation.AddDescriptorToSet(descriptors, next, memory));
            Assert.Equal(retained, memory.Workspace.Bytes);
            Assert.Equal(limit, descriptors.EnsureCapacity(0));
            Assert.True(descriptors.SetEquals(Enumerable.Range(10, limit).Select(static number => new LogicalDescriptor(number))));
        }

        RedirectionEvaluation.AddDescriptorToSet(descriptors, next, memory);
        Assert.Contains(next, descriptors);
        Assert.Equal(limit + 1, descriptors.Count);
        Assert.True(descriptors.EnsureCapacity(0) > limit);
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void SparseBorrowedMapsAdmitCompactedBackingBeforeTheWrite()
    {
        var bindings = Bindings(256);
        for (var number = 10; number < 266; number++)
            Assert.True(bindings.Remove(new LogicalDescriptor(number)));
        var inherited = bindings.Capture();
        var child = DescriptorTable.Snapshot.FromInheritedBindings(inherited).Fork();
        var governor = new MemoryGovernor(2048);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);

        child.Set(new LogicalDescriptor(300), new DescriptorBinding(FileDescriptor.DevNull), memory);
        Assert.Equal(FileDescriptor.DevNull, child.Resolve(new LogicalDescriptor(300)));
        Assert.False(inherited.HasMapping(new LogicalDescriptor(300)));
        Assert.True(child.OwnedMemoryBytes <= governor.ReservedBytes);
        Assert.InRange(child.OwnedMemoryBytes, 1, 2048);
    }

    [Fact]
    public void UncapturedWriterReusesVacantSlotWithinItsAdmittedCapacity()
    {
        var released = new LogicalDescriptor(10);
        var remaining = new LogicalDescriptor(11);
        var added = new LogicalDescriptor(12);
        var binding = new DescriptorBinding(new FileDescriptor(101));
        var replacement = new DescriptorBinding(new FileDescriptor(102));
        var required = DescriptorMap.EstimateMemoryBytes(2);
        var governor = new MemoryGovernor(required);
        using var owner = governor.CreateScope();
        using var memory = new MemoryCapacity(owner, required);
        memory.Resize(0);
        var bindings = DescriptorBindings.Snapshot.Standard.Fork();

        Assert.True(bindings.Set(released, binding, memory));
        Assert.True(bindings.Set(remaining, binding, memory));
        Assert.True(bindings.Remove(released));
        Assert.True(bindings.Set(added, replacement, memory));

        Assert.Equal(required, memory.Bytes);
        Assert.Equal(required, bindings.OwnedMemoryBytes);
        Assert.False(bindings.HasMapping(released));
        var handles = new List<FileDescriptor>();
        bindings.Capture().AddReferencedHandlesTo(handles);
        Assert.Equal(
            new[] { FileDescriptor.StdIn, FileDescriptor.StdOut, FileDescriptor.StdErr, replacement.Handle, binding.Handle },
            handles);
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 2)]
    public void SparseForkDistinguishesAnExplicitlyClosedSlotFromAnAbsentOne(bool replacesClosed, int expectedSlots)
    {
        var closed = new LogicalDescriptor(16);
        var absent = new LogicalDescriptor(15);
        var other = new LogicalDescriptor(17);
        var target = replacesClosed ? closed : absent;
        var parent = Bindings(8);
        for (var number = 10; number < 16; number++)
            Assert.True(parent.Remove(new LogicalDescriptor(number)));
        parent.Set(closed, FileDescriptor.Closed);
        var inherited = parent.Capture();
        var child = inherited.Fork();
        var required = DescriptorMap.EstimateMemoryBytes(expectedSlots);
        var governor = new MemoryGovernor(required);
        using var owner = governor.CreateScope();
        using var memory = new MemoryCapacity(owner, 0);
        var replacement = new DescriptorBinding(new FileDescriptor(1000), IsWriteOnly: true);

        using (owner.Reserve(1))
        {
            Assert.Throws<MemoryBudgetExceededException>(() => child.Set(target, replacement, memory));
            Assert.Equal(0, memory.Bytes);
            Assert.Equal(0, child.OwnedMemoryBytes);
            Assert.Equal(replacesClosed, child.HasMapping(target));
            Assert.Equal(DescriptorBinding.Closed, child.ResolveBinding(target));
        }

        Assert.True(child.Set(target, replacement, memory));
        Assert.Equal(required, memory.Bytes);
        Assert.Equal(required, child.OwnedMemoryBytes);
        Assert.Equal(replacement, child.ResolveBinding(target));
        Assert.Equal(FileDescriptor.StdOut, child.Resolve(other));
        Assert.Equal(DescriptorBinding.Closed, inherited.ResolveBinding(closed));
        Assert.True(inherited.HasMapping(closed));
        Assert.False(inherited.HasMapping(absent));
    }

    [Fact]
    public void AdmissionPreparationDoesNotAcquireOrPublishBorrowedBacking()
    {
        var inherited = Bindings(128).Capture();
        var table = DescriptorTable.Snapshot.FromInheritedBindings(inherited).Fork();
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        var number = new LogicalDescriptor(10);

        var replacement = new DescriptorBinding(FileDescriptor.DevNull);
        Assert.Equal(FileDescriptor.StdOut, table.PrepareSet(number, replacement, memory.Workspace).Binding.Previous);
        Assert.True(governor.ReservedBytes > 0);
        Assert.Equal(0, table.OwnedMemoryBytes);
        Assert.Equal(FileDescriptor.StdOut, table.Resolve(number));
        Assert.Equal(FileDescriptor.StdOut, inherited.Resolve(number));

        // Refusal at a later receiver leaves no newly allocated tree to retain.
        memory.Workspace.Resize(0);
        memory.ReleaseUnusedCapacity();
        Assert.Equal(0, governor.ReservedBytes);
        using var blocker = owner.Reserve(governor.LimitBytes);
        Assert.Throws<MemoryBudgetExceededException>(() =>
            table.PrepareSet(number, replacement, memory.Workspace));
        Assert.Equal(0, table.OwnedMemoryBytes);
        Assert.Equal(FileDescriptor.StdOut, table.Resolve(number));
    }

    [Fact]
    public void PersistentMapRefusalAtTheSecondTableKeepsBothBindingsUntilRetry()
    {
        var descriptor = new LogicalDescriptor(14);
        var outerBinding = new DescriptorBinding(new FileDescriptor(40), IsWriteOnly: true);
        var innerBinding = new DescriptorBinding(new FileDescriptor(41));
        var replacement = new DescriptorBinding(new FileDescriptor(42), IsWriteOnly: true);
        var rootSnapshot = Snapshot(outerBinding);
        var reachedSnapshot = Snapshot(innerBinding);
        var root = rootSnapshot.Fork();
        var reached = reachedSnapshot.Fork();
        var state = new RedirectionState(root);
        state.Push(reached, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>(), memory: null);
        var singleReceiver = DescriptorMap.EstimateMemoryBytes(1);
        var governor = new MemoryGovernor(2 * singleReceiver);
        var memory = new EvaluationMemory(governor);

        using (governor.Reserve(1))
        {
            Assert.Throws<MemoryBudgetExceededException>(() =>
                state.SetPersistentDescriptor(descriptor, replacement, memory, acquired: false));
            Assert.Equal(singleReceiver, memory.Workspace.Bytes);
            Assert.Equal(outerBinding, root.ResolveBinding(descriptor));
            Assert.Equal(innerBinding, reached.ResolveBinding(descriptor));
            Assert.Equal(0, root.OwnedMemoryBytes);
            Assert.Equal(0, reached.OwnedMemoryBytes);
        }

        memory.Workspace.Resize(0);
        memory.ReleaseUnusedCapacity();
        state.SetPersistentDescriptor(descriptor, replacement, memory, acquired: false);

        Assert.Equal(2 * singleReceiver, memory.Workspace.Bytes);
        Assert.Equal(replacement, root.ResolveBinding(descriptor));
        Assert.Equal(replacement, reached.ResolveBinding(descriptor));
        Assert.Equal(outerBinding, rootSnapshot.ResolveBinding(descriptor));
        Assert.Equal(innerBinding, reachedSnapshot.ResolveBinding(descriptor));
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);

        DescriptorTable.Snapshot Snapshot(DescriptorBinding binding)
        {
            var table = new DescriptorTable();
            table.Set(descriptor, binding);
            return table.Capture();
        }
    }

    [Fact]
    public void AdmittedChangedPathsReuseTheirOwnersReplacementHeadroom()
    {
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        var parent = new DescriptorTable();
        for (var index = 0; index < 128; index++)
            parent.Set(new LogicalDescriptor(10 + index), new DescriptorBinding(new FileDescriptor(1000 + index)), memory);
        var inherited = parent.Capture();
        var child = inherited.Fork();
        var number = new LogicalDescriptor(10);
        child.Set(number, new DescriptorBinding(new FileDescriptor(2000)), memory);
        var retained = parent.OwnedMemoryBytes + child.OwnedMemoryBytes;
        memory.Workspace.Resize(retained);
        Assert.True(governor.ReservedBytes >= retained);
        using var blocker = owner.Reserve(governor.LimitBytes - governor.ReservedBytes);

        var failure = Record.Exception(() =>
        {
            for (var index = 0; index < 1024; index++)
            {
                // Only this operation's old/new paths overlap; discarded snapshots
                // have no pending user. Parent backing has its separate live owner.
                _ = child.Capture();
                child.Set(number, new DescriptorBinding(new FileDescriptor(3000 + index)), memory);
            }
        });
        Assert.Null(failure);
        Assert.Equal(retained, parent.OwnedMemoryBytes + child.OwnedMemoryBytes);
        Assert.Equal(new FileDescriptor(1000), inherited.Resolve(number));
        Assert.Equal(new FileDescriptor(4023), child.Resolve(number));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DistinctPersistentMapsConsumeAdmissionWhileBoundedBindingsReuseIt(bool prepared)
    {
        // Measure a short bounded run so startup bindings and parser overhead do not set the cutoff.
        // The longer run has the same descriptor shape and a small allowance for its command values.
        var boundedPeak = await RunAsync(dense: false, iterations: 16, limit: 128 * 1024);
        foreach (var dense in new[] { false, true })
            await RunAsync(dense, iterations: 1024, limit: boundedPeak + 1024);

        async Task<long> RunAsync(bool dense, int iterations, long limit)
        {
            var script = $"set -e; for ((i=0;i<{iterations};i++)); do eval \"exec $((10+i*"
                + (dense ? "1" : "0") + "))>&1\"; done; printf ready";
            var governor = new MemoryGovernor(limit);
            using var owner = governor.CreateScope();
            await using var host = new TestHost { MemoryBudget = owner };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = prepared
                ? await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, deadline.Token)
                : await BashScript.RunAsync(host, script, EvaluationOptions.Default, deadline.Token);

            Assert.Equal(dense ? 1 : 0, result.ExitCode);
            Assert.Equal(dense ? "" : "ready", host.StandardOutput.TextContent);
            Assert.Equal(dense, host.StandardError.TextContent.Contains("shared memory budget exhausted", StringComparison.Ordinal));
            Assert.Equal(0, host.OpenFileCount);
            if (!prepared)
                Assert.Equal(0, governor.ReservedBytes);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return governor.PeakBytes;
        }
    }

    [Fact]
    public void BorrowedMappingsAndUnchangedWritesDoNotAcquireTheirParentsStorage()
    {
        var bindings = Bindings(4096);
        var snapshot = bindings.Capture();
        var child = DescriptorTable.Snapshot.FromInheritedBindings(snapshot).Fork();
        var governor = new MemoryGovernor(0);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);

        var standardOutput = new DescriptorBinding(FileDescriptor.StdOut);
        child.Set(new LogicalDescriptor(10), standardOutput, memory);
        child.Set(LogicalDescriptor.StdOut, new DescriptorBinding(FileDescriptor.DevNull), memory);
        Assert.Equal(0, child.OwnedMemoryBytes);
        Assert.Equal(0, governor.ReservedBytes);
        Assert.Throws<MemoryBudgetExceededException>(() => child.Set(new LogicalDescriptor(9), standardOutput, memory));
        Assert.False(child.HasMapping(new LogicalDescriptor(9)));
        Assert.Equal(FileDescriptor.StdOut, snapshot.StdOut);
        Assert.Equal(FileDescriptor.StdOut, snapshot.Resolve(new LogicalDescriptor(10)));
    }

    [Fact]
    public void BudgetedWritesPreserveAccessModeAndAllocationCursorAcrossRefusal()
    {
        var first = new LogicalDescriptor(10);
        var next = new LogicalDescriptor(11);
        var binding = new DescriptorBinding(new FileDescriptor(1000));
        var writeOnly = binding with { IsWriteOnly = true };
        var parent = new DescriptorTable();
        parent.Set(first, binding);
        var snapshot = parent.Capture();
        var child = snapshot.Fork();
        var governor = new MemoryGovernor(4096);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);

        using (owner.Reserve(governor.LimitBytes))
        {
            child.Set(first, binding, memory);
            Assert.Throws<MemoryBudgetExceededException>(() => child.Set(first, writeOnly, memory));
            Assert.Throws<MemoryBudgetExceededException>(() => child.Set(next, DescriptorBinding.Closed, memory));
            Assert.Equal(0, child.OwnedMemoryBytes);
            Assert.Equal(binding, child.ResolveBinding(first));
            Assert.False(child.HasMapping(next));
            Assert.True(child.TryFindAvailableDescriptor(out var available));
            Assert.Equal(next, available);
        }

        child.Set(first, writeOnly, memory);
        child.Set(first, binding, memory);
        Assert.Equal(writeOnly, child.ResolveBinding(first));
        child.Set(next, DescriptorBinding.Closed, memory);
        Assert.True(child.HasMapping(next));
        Assert.Equal(DescriptorBinding.Closed, child.ResolveBinding(next));
        child.Set(first, DescriptorBinding.Closed, memory);
        Assert.True(child.TryFindAvailableDescriptor(out var reused));
        Assert.Equal(first, reused);
        Assert.Equal(binding, snapshot.ResolveBinding(first));
        Assert.False(snapshot.HasMapping(next));
        Assert.True(governor.ReservedBytes >= child.OwnedMemoryBytes);
    }

    [Fact]
    public void RefusedCapacityGrowthLeavesThePublishedBindingsIntact()
    {
        var governor = new MemoryGovernor(4096);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        var table = new DescriptorTable();
        var accepted = new List<LogicalDescriptor>();
        var refused = false;
        var binding = new DescriptorBinding(FileDescriptor.StdOut);
        for (var number = 10; number < 1000; number++)
        {
            var descriptor = new LogicalDescriptor(number);
            try { table.Set(descriptor, binding, memory); }
            catch (MemoryBudgetExceededException)
            {
                Assert.False(table.HasMapping(descriptor));
                refused = true;
                break;
            }
            accepted.Add(descriptor);
        }

        Assert.True(refused);
        Assert.NotEmpty(accepted);
        Assert.All(accepted, descriptor => Assert.Equal(FileDescriptor.StdOut, table.Resolve(descriptor)));
        Assert.True(governor.ReservedBytes >= table.OwnedMemoryBytes);
        memory.Workspace.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void PersistentRefusalPreparesAllReceiversBeforePublishingAnyAlias()
    {
        var root = DescriptorTable.Snapshot.FromInheritedBindings(Bindings(4096).Capture()).Fork();
        var middle = new DescriptorTable();
        var current = new DescriptorTable();
        var number = new LogicalDescriptor(10);
        middle.Set(number, FileDescriptor.StdOut);
        current.Set(number, FileDescriptor.StdOut);
        _ = middle.Capture();
        _ = current.Capture();
        var state = new RedirectionState(root);
        state.Push(middle, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>(), null);
        state.Push(current, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>(), null);
        var governor = new MemoryGovernor(4096);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);

        var metadata = state.OwnedMemoryBytes - root.OwnedMemoryBytes - middle.OwnedMemoryBytes - current.OwnedMemoryBytes;
        var replacement = new DescriptorBinding(new FileDescriptor(4000), IsWriteOnly: true);
        Assert.Throws<MemoryBudgetExceededException>(() => state.SetPersistentDescriptor(number, replacement, memory, acquired: false));

        Assert.Equal(FileDescriptor.StdOut, root.Resolve(number));
        Assert.Equal(FileDescriptor.StdOut, middle.Resolve(number));
        Assert.Equal(FileDescriptor.StdOut, current.Resolve(number));
        Assert.False(root.ResolveBinding(number).CannotRead);
        Assert.False(middle.ResolveBinding(number).CannotRead);
        Assert.False(current.ResolveBinding(number).CannotRead);
        Assert.Equal(metadata + root.OwnedMemoryBytes + middle.OwnedMemoryBytes + current.OwnedMemoryBytes, state.OwnedMemoryBytes);
    }

    [Fact]
    public void InheritedExitRefusalLeavesTheStageBindingsInPlace()
    {
        var descriptor = new LogicalDescriptor(10);
        var root = new DescriptorTable();
        root.Set(descriptor, FileDescriptor.StdOut);
        var parent = new RedirectionState(root);
        var redirected = root.Clone();
        redirected.Set(LogicalDescriptor.StdErr, FileDescriptor.DevNull);
        redirected.Set(descriptor, FileDescriptor.DevNull);
        parent.Push(redirected, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>
        {
            LogicalDescriptor.StdErr, descriptor
        }, memory: null);

        using var owner = new MemoryGovernor(64 * 1024).CreateScope();
        var memory = new EvaluationMemory(owner);
        var stage = parent.ForkForSubshell(parent.CaptureInheritedExitBindings(0, memory));
        var entry = stage.CurrentTable;
        var restoration = Assert.IsType<RedirectionState.PipelineExitRedirections>(
            stage.CaptureForPipelineExit(0, useInherited: true, memory));
        using var refusedOwner = new MemoryGovernor(0).CreateScope();

        Assert.Throws<MemoryBudgetExceededException>(() => stage.RestoreForPipelineExit(restoration, new EvaluationMemory(refusedOwner)));
        Assert.Same(entry, stage.CurrentTable);
        Assert.Equal(FileDescriptor.DevNull, stage.CurrentTable?.StdErr);
        Assert.Equal(FileDescriptor.DevNull, stage.CurrentTable?.Resolve(descriptor));

        stage.RestoreForPipelineExit(restoration, memory);
        Assert.Equal(FileDescriptor.StdErr, stage.CurrentTable?.StdErr);
        Assert.Equal(FileDescriptor.StdOut, stage.CurrentTable?.Resolve(descriptor));
        Assert.Equal(FileDescriptor.DevNull, redirected.StdErr);
        Assert.Equal(FileDescriptor.DevNull, redirected.Resolve(descriptor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InheritedExitCaptureAdmitsOnlyChangedFrames(bool includeStandardError)
    {
        var descriptor = new LogicalDescriptor(10);
        var outside = new LogicalDescriptor(15);
        var root = new DescriptorTable();
        root.Set(descriptor, FileDescriptor.StdOut);
        var state = new RedirectionState(root);
        var boundary = root.Clone();
        boundary.Set(outside, FileDescriptor.DevNull);
        state.Push(boundary, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor> { outside }, memory: null);

        for (var index = 0; index < 256; index++)
            state.Push(boundary.Clone(), new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>(), memory: null);
        var reached = boundary.Clone();
        reached.Set(descriptor, FileDescriptor.DevNull);
        state.Push(reached, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor> { descriptor }, memory: null);
        if (includeStandardError)
        {
            reached = reached.Clone();
            reached.Set(LogicalDescriptor.StdErr, FileDescriptor.DevNull);
            state.Push(reached, new DescriptorHandleOwner(), new HashSet<LogicalDescriptor> { LogicalDescriptor.StdErr }, memory: null);
        }

        var expected = MemoryCapacity.ArrayBackingBytes<IReadOnlySet<LogicalDescriptor>>(includeStandardError ? 2 : 1);
        var governor = new MemoryGovernor(expected);
        var captureMemory = new EvaluationMemory(governor);
        var inherited = Assert.IsType<RedirectionState.InheritedExitBindings>(state.CaptureInheritedExitBindings(1, captureMemory));
        Assert.Equal(expected, governor.ReservedBytes);

        var child = state.ForkForSubshell(inherited);
        var childMemory = new EvaluationMemory(new MemoryGovernor(64 * 1024));
        var restoration = Assert.IsType<RedirectionState.PipelineExitRedirections>(
            child.CaptureForPipelineExit(0, useInherited: true, childMemory));
        child.RestoreForPipelineExit(restoration, childMemory);

        Assert.Equal(FileDescriptor.StdOut, child.CurrentTable?.Resolve(descriptor));
        Assert.Equal(FileDescriptor.StdErr, child.CurrentTable?.StdErr);
        Assert.Equal(FileDescriptor.DevNull, child.CurrentTable?.Resolve(outside));
        Assert.Equal(FileDescriptor.DevNull, reached.Resolve(descriptor));
        childMemory.Finish(retainVariables: false);
        captureMemory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void InheritedExitCaptureOfUntouchedFramesUsesNoAllowance()
    {
        var table = new DescriptorTable();
        var state = new RedirectionState(table);
        for (var index = 0; index < 128; index++)
            state.Push(table.Clone(), new DescriptorHandleOwner(), new HashSet<LogicalDescriptor>(), memory: null);
        var governor = new MemoryGovernor(0);
        var memory = new EvaluationMemory(governor);

        Assert.Null(state.CaptureInheritedExitBindings(0, memory));
        Assert.Equal(0, governor.PeakBytes);
        memory.Finish(retainVariables: false);
    }

    [Fact]
    public void PreserveRefusalLeavesTheScopeActiveForOrdinaryRestoration()
    {
        var root = DescriptorTable.Snapshot.FromInheritedBindings(Bindings(4096).Capture()).Fork();
        var child = new DescriptorTable();
        var number = new LogicalDescriptor(10);
        child.Set(number, FileDescriptor.DevNull);
        var opened = new[] { new FileDescriptor(123) };
        var state = new RedirectionState(root);
        state.Push(child, new DescriptorHandleOwner(opened), new HashSet<LogicalDescriptor> { number }, null);
        using var owner = new MemoryGovernor(0).CreateScope();

        var pending = new OrderedDescriptorSet();
        pending.PrepareAdditional(1, null);
        pending.AddPrepared(opened[0]);
        var before = state.OwnedMemoryBytes;
        Assert.Throws<MemoryBudgetExceededException>(() => state.Preserve(new EvaluationMemory(owner), pending, null));
        Assert.Equal(before, state.OwnedMemoryBytes);
        Assert.Same(child, state.CurrentTable);
        Assert.Equal(FileDescriptor.StdOut, root.Resolve(number));
        Assert.Same(opened, state.Pop());
        Assert.Same(root, state.CurrentTable);
        Assert.True(state.OwnedMemoryBytes > root.OwnedMemoryBytes); // The retained stack buffer still belongs to this state.
    }

    [Fact]
    public void PartialPreservationTransfersEarlierHandlesAndClosesOnlyUnreferencedOnes()
    {
        var root = DescriptorTable.Snapshot.FromInheritedBindings(Bindings(100).Capture()).Fork();
        var child = new DescriptorTable();
        var numbers = Enumerable.Range(1000, 256).Select(number => new LogicalDescriptor(number)).ToArray();
        var opened = numbers.Select(number => new FileDescriptor(number.Number)).ToArray();
        for (var index = 0; index < numbers.Length; index++)
            child.Set(numbers[index], opened[index]);
        var state = new RedirectionState(root);
        state.Push(child, new DescriptorHandleOwner(opened), numbers.ToHashSet(), null);
        using var owner = new MemoryGovernor(64 * 1024).CreateScope();

        var pending = new OrderedDescriptorSet();
        pending.PrepareAdditional(opened.Length, null);
        foreach (var handle in opened)
            pending.AddPrepared(handle);

        var metadata = state.OwnedMemoryBytes - root.OwnedMemoryBytes - child.OwnedMemoryBytes;
        Assert.Throws<MemoryBudgetExceededException>(() => state.Preserve(new EvaluationMemory(owner), pending, null));
        Assert.Same(child, state.CurrentTable);
        var beforePop = state.OwnedMemoryBytes;
        var retained = opened.Where((_, index) => !root.Resolve(numbers[index]).IsClosed).ToArray();
        Assert.NotEmpty(retained);
        Assert.True(retained.Length < opened.Length);
        Assert.Same(opened, state.Pop());
        var owned = typeof(RedirectionState).GetField("_openedDescriptors",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(state);
        var rootOwner = Assert.IsType<DescriptorHandleOwner>(owned);
        Assert.Equal(metadata + root.OwnedMemoryBytes + child.OwnedMemoryBytes + rootOwner.OwnedMemoryBytes, beforePop);
        var batch = new OrderedDescriptorSet();
        batch.PrepareAdditional(opened.Length, null);
        var transfer = opened.Concat(opened.Where((_, index) => index % 2 == 0)).ToArray();
        var closing = state.TransferHandles(transfer, null, batch);

        Assert.Equal(retained, state.OpenedDescriptors);
        Assert.Equal(opened.Except(retained).Reverse(), closing);
        Assert.DoesNotContain(closing, descriptor => root.References(descriptor));
    }

    [Fact]
    public async Task MapCopyRefusalDiagnosesBeforeEarlierRedirectionsClose()
    {
        const string Script = ": 2>error 9>effect; printf '|%s|tail' \"$?\"";
        var bindings = Bindings(4096);
        var snapshot = bindings.Capture();
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        host.AddFile("/effect", "prior");
        var opens = new List<string>();
        host.BeforeWritableOpen = path => opens.Add(path.Path);
        var evaluation = new Eval(Parser.Parse(Script),
            new EvaluationDescriptorSetup(DescriptorTable.Snapshot.FromInheritedBindings(snapshot), []),
            null, null, EvaluationOptions.Default, owner, null);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var result = await new Engine().RunAsync(evaluation, host, owner, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("|1|tail", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(new[] { "/error", "/effect" }, opens);
        Assert.Empty(host.ReadFile("/effect")); // The reached open/truncation remains an earlier effect.
        Assert.Contains("shared memory budget exhausted", host.ReadFile("/error"));
        Assert.False(snapshot.HasMapping(new LogicalDescriptor(9)));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubshellsKeepSavedParentMapsAdmittedThroughPendingHostQueries(bool cancel)
    {
        var script = string.Join(";", Enumerable.Range(10, 128).Select(number => "exec " + number + ">&1"))
            + "; [[ -e /outer ]]; ( [[ -e /inner ]] ); printf ready";
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        var evaluation = new Eval(Parser.Parse(script));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long parent = 0;
        long child = 0;
        host.BeforeGetPathInfo = path =>
        {
            if (path.Path == "/outer") parent = evaluation.RetainedDescriptorMemoryBytes;
        };
        host.AfterGetPathInfo = async (path, _) =>
        {
            if (path.Path != "/inner") return;
            child = evaluation.RetainedDescriptorMemoryBytes;
            entered.TrySetResult();
            await release.Task;
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = new Engine().RunAsync(evaluation, host, owner, deadline.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(parent > 0);
            Assert.Equal(parent, child);
            Assert.True(governor.ReservedBytes >= parent);
            if (cancel) deadline.Cancel();
            Assert.False(running.IsCompleted);
            Assert.True(governor.ReservedBytes >= parent);
        }
        finally { release.TrySetResult(); }

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        else
        {
            Assert.Equal(0, (await running).ExitCode);
            Assert.Equal("ready", host.StandardOutput.TextContent);
        }
        Assert.Equal(parent, evaluation.RetainedDescriptorMemoryBytes);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task RefusalAfterAPersistentAllocationKeepsItsHandleThroughPendingCleanup()
    {
        const string Script = ": 2>error {first}>one {second}>$(printf two); printf '|%s|' \"$?\"; printf kept >&$first; printf tail";
        var governor = new MemoryGovernor(8 * 1024 * 1024);
        using var owner = governor.CreateScope();
        var evaluation = new Eval(Parser.Parse(Script),
            new EvaluationDescriptorSetup(DescriptorTable.Snapshot.FromInheritedBindings(Bindings(4096).Capture()), []),
            null, null, EvaluationOptions.Default, owner, null);
        await using var host = new RefusingOpenHost(governor, evaluation.Memory) { MemoryBudget = owner };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var running = new Engine().RunAsync(evaluation, host, owner, deadline.Token);
        try
        {
            await host.Closing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(running.IsCompleted);
            Assert.True(evaluation.RetainedDescriptorMemoryBytes > 0);
            Assert.True(governor.ReservedBytes >= evaluation.RetainedDescriptorMemoryBytes);
        }
        finally
        {
            host.Release.TrySetResult();
            await running;
        }

        Assert.Equal(0, (await running).ExitCode);
        Assert.Equal("|1|tail", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("kept", host.ReadFile("/one"));
        Assert.Empty(host.ReadFile("/two"));
        Assert.Contains("shared memory budget exhausted", host.ReadFile("/error"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task RefusalAfterAMoveRetainsTheSourceCloseAndRetiresItsHandle()
    {
        // The open of "two" exhausts the remaining allowance before the here-string is built.
        const string script = """
            exec 3>one
            : 2>error 4>&3- 3500>two 5<<<text
            printf '|%s|' "$?"
            printf after >&3
            printf ':%s:' "$?"
            """;
        var governor = new MemoryGovernor(8 * 1024 * 1024);
        using var owner = governor.CreateScope();
        var evaluation = new Eval(Parser.Parse(script),
            new EvaluationDescriptorSetup(DescriptorTable.Snapshot.FromInheritedBindings(Bindings(4096).Capture()), []),
            null, null, EvaluationOptions.Default, owner, null);
        await using var host = new RefusingOpenHost(governor, evaluation.Memory) { MemoryBudget = owner };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = new Engine().RunAsync(evaluation, host, owner, deadline.Token);
        try
        {
            await host.Closing.Task.WaitAsync(deadline.Token);
            Assert.False(running.IsCompleted);
        }
        finally
        {
            host.Release.TrySetResult();
        }

        Assert.Equal(0, (await running.WaitAsync(deadline.Token)).ExitCode);
        Assert.Equal("|1|:1:", host.StandardOutput.TextContent);
        Assert.Equal("line 4: 3: Bad file descriptor\n", host.StandardError.TextContent);
        Assert.Empty(host.ReadFile("/one"));
        Assert.Empty(host.ReadFile("/two"));
        Assert.Contains("shared memory budget exhausted", host.ReadFile("/error"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task RefusalInAnIsolatedCommandlessRedirectionRestoresBindingsAndSettlesHandles()
    {
        const string script = """
            exec 3>one
            2>error 4>&3- {fd}>temporary 3500>two 5<<<text
            printf '|%s:%s|' "$?" "${fd-unset}"
            printf kept >&3
            printf ':%s:' "$?"
            """;
        var governor = new MemoryGovernor(8 * 1024 * 1024);
        using var owner = governor.CreateScope();
        var evaluation = new Eval(Parser.Parse(script),
            new EvaluationDescriptorSetup(DescriptorTable.Snapshot.FromInheritedBindings(Bindings(4096).Capture()), []),
            null, null, EvaluationOptions.Default, owner, null);
        await using var host = new RefusingOpenHost(governor, evaluation.Memory) { MemoryBudget = owner };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = new Engine().RunAsync(evaluation, host, owner, deadline.Token);
        try
        {
            await host.Closing.Task.WaitAsync(deadline.Token);
            Assert.False(running.IsCompleted);
        }
        finally
        {
            host.Release.TrySetResult();
        }

        Assert.Equal(0, (await running.WaitAsync(deadline.Token)).ExitCode);
        Assert.Equal("|1:unset|:0:", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("kept", host.ReadFile("/one"));
        Assert.Empty(host.ReadFile("/temporary"));
        Assert.Empty(host.ReadFile("/two"));
        Assert.Contains("shared memory budget exhausted", host.ReadFile("/error"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    private sealed class RefusingOpenHost : TestHost
    {
        private IMemoryReservation? _blocking;
        public TaskCompletionSource Closing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RefusingOpenHost(MemoryGovernor governor, EvaluationMemory memory)
        {
            BeforeWritableOpen = path =>
            {
                if (path.Path == "/two")
                {
                    memory.ReleaseUnusedCapacity();
                    _blocking = governor.Reserve(governor.LimitBytes - governor.ReservedBytes);
                }
            };
        }

        public override async Task<OperationError?> CloseDescriptorAsync(FileDescriptor descriptor)
        {
            if (_blocking != null)
            {
                _blocking.Dispose();
                _blocking = null;
                Closing.TrySetResult();
                await Release.Task;
            }
            return await base.CloseDescriptorAsync(descriptor);
        }

        public override async ValueTask DisposeAsync()
        {
            Release.TrySetResult();
            _blocking?.Dispose();
            _blocking = null;
            await base.DisposeAsync();
        }
    }

    private static DescriptorBindings Bindings(int count)
    {
        var bindings = DescriptorBindings.Snapshot.Standard.Fork();
        for (var number = 10; number < 10 + count; number++)
            bindings.Set(new LogicalDescriptor(number), FileDescriptor.StdOut);
        return bindings;
    }
}
