using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class PrefixScopeOwnershipTests
{
    [Theory]
    [InlineData("LINENO")]
    [InlineData("BASH_SUBSHELL")]
    public void DynamicScalarReadsDetachBorrowedCachesAndObserveLaterOwnedValues(string name)
    {
        var caller = Variables.CreateEmpty();
        caller.InitializeLineNumber();
        caller.InitializeSubshellLevel();
        Assert.True(caller.TrySetScalar(name, ShellValue.FromInteger(123)));
        Assert.True(caller.TrySetNameref("reference", ShellValue.FromText(name)));
        Assert.True(caller.TryGetScalar(name, out var first));
        Assert.Equal(ShellValue.FromInteger(123), first);

        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var middle = Variables.CreateCommandScope(caller, memory, cancellation.Token);
            var child = Variables.CreateCommandScope(middle, memory, CancellationToken.None);
            var workspace = memory.Workspace.Bytes;
            Assert.True(child.TryGetExpansionValue("reference", out var inherited));
            Assert.Equal(first, inherited);
            Assert.False(middle.IsBorrowedBinding(name));
            Assert.False(child.IsBorrowedBinding(name));
            Assert.True(memory.Workspace.Bytes > workspace);

            Assert.True(child.TrySetScalar(name, ShellValue.FromInteger(456)));
            Assert.True(child.TryGetScalar("reference", out var changed));
            Assert.Equal(ShellValue.FromInteger(456), changed);
            Assert.True(middle.TryReadResolvedExpansionValue(name, out var retained));
            Assert.Equal(first, retained);
            Assert.True(caller.TryGetScalar(name, out var original));
            Assert.Equal(first, original);

            var untouched = Variables.CreateCommandScope(caller, memory, cancellation.Token);
            workspace = memory.Workspace.Bytes;
            cancellation.Cancel();
            var error = Assert.Throws<OperationCanceledException>(() => untouched.TryReadResolvedExpansionValue(name, out _));
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Assert.True(untouched.IsBorrowedBinding(name));
            Assert.Equal(workspace, memory.Workspace.Bytes);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void IndirectBindingClassificationKeepsBorrowedValuesAndLocalMasks()
    {
        var caller = Variables.CreateEmpty();
        Assert.True(caller.TrySetScalar("scalar", ShellValue.FromText("value")));
        caller.SetExported("attributes", true);
        Assert.True(caller.TryAssignArray("indexed", [ShellValue.FromText("one")], ArrayKind.Indexed));
        Assert.True(caller.TryAssignArray("map", [ShellValue.FromText("one")], ArrayKind.Associative));
        Assert.True(caller.TrySetScalar("masked", ShellValue.FromText("caller")));
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var middle = Variables.CreateCommandScope(caller, memory, cancellation.Token);
            Assert.True(middle.TryUnset("masked"));
            var child = Variables.CreateCommandScope(middle, memory, CancellationToken.None);
            var workspace = memory.Workspace.Bytes;

            Assert.Equal((true, false), child.ClassifyExpansionBinding("scalar"));
            Assert.Equal((true, true), child.ClassifyExpansionBinding("indexed"));
            Assert.Equal((true, true), child.ClassifyExpansionBinding("map"));
            Assert.Equal((false, false), child.ClassifyExpansionBinding("attributes"));
            Assert.Equal((false, false), child.ClassifyExpansionBinding("missing"));
            Assert.Equal((false, false), child.ClassifyExpansionBinding("masked"));
            Assert.Equal(workspace, memory.Workspace.Bytes);
            Assert.True(middle.IsBorrowedBinding("indexed"));
            Assert.True(child.IsBorrowedBinding("map"));

            cancellation.Cancel();
            var error = Assert.Throws<OperationCanceledException>(() => child.ClassifyExpansionBinding("scalar"));
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Assert.Equal((false, false), child.ClassifyExpansionBinding("masked"));
            Assert.Equal(workspace, memory.Workspace.Bytes);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void TypedEnumerationProjectsOwnedRowsAndStillDetachesReachedBorrowedRows()
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromByte(0xff);
        Assert.True(caller.TryAssignArray("owned", [value], ArrayKind.Indexed));
        Assert.True(caller.TrySetScalar("scalar", value));
        Assert.True(caller.TryAssignArray("borrowed", [value], ArrayKind.Indexed));
        var ownerRows = caller.IndexedArrays.ToArray();
        Assert.Equal([(BindingName)"owned", (BindingName)"borrowed"], ownerRows.Select(row => row.Key));
        Assert.Same(caller.IndexedArrays["owned"], ownerRows[0].Value);
        Assert.Same(caller.IndexedArrays["borrowed"], ownerRows[1].Value);

        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var child = Variables.CreateCommandScope(caller, memory, cancellation.Token);
            Assert.True(child.TryAssignArray("local", [value], ArrayKind.Indexed));
            Assert.True(child.TryUnset("owned"));
            using var pending = child.IndexedArrays.GetEnumerator();
            Assert.True(pending.MoveNext());
            Assert.Equal((BindingName)"local", pending.Current.Key);
            var workspace = memory.Workspace.Bytes;
            cancellation.Cancel();
            var error = Assert.Throws<OperationCanceledException>(() => pending.MoveNext());
            Assert.Equal(cancellation.Token, error.CancellationToken);
            Assert.True(child.IsBorrowedBinding("borrowed"));
            Assert.Equal(workspace, memory.Workspace.Bytes);

            var active = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            workspace = memory.Workspace.Bytes;
            using var live = active.IndexedArrays.GetEnumerator();
            Assert.True(live.MoveNext());
            Assert.Equal((BindingName)"owned", live.Current.Key);
            Assert.NotSame(ownerRows[0].Value, live.Current.Value);
            Assert.False(active.IsBorrowedBinding("owned"));
            Assert.True(active.IsBorrowedBinding("borrowed"));
            Assert.True(memory.Workspace.Bytes > workspace);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WrongKindArrayLookupKeepsTheScalarBorrowed(bool exhaustBudget)
    {
        var caller = Variables.CreateEmpty();
        Assert.True(caller.TrySetScalar("item", ShellValue.FromText("original")));
        Assert.False(caller.TryGetArray("item", out _));
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var parent = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            var child = Variables.CreateCommandScope(parent, memory, CancellationToken.None);
            memory.ReleaseUnusedCapacity();
            using var fill = exhaustBudget ? governor.Reserve(governor.LimitBytes - governor.ReservedBytes) : null;
            var workspace = memory.Workspace.Bytes;
            var reserved = governor.ReservedBytes;

            Assert.False(child.TryGetArray("item", out _));
            Assert.Equal(workspace, memory.Workspace.Bytes);
            Assert.Equal(reserved, governor.ReservedBytes);
            Assert.True(parent.IsBorrowedBinding("item"));
            Assert.True(child.IsBorrowedBinding("item"));

            var replacement = ShellValue.FromByte(0xff);
            Assert.True(caller.TrySetScalar("item", replacement));
            Assert.True(child.TryReadPlainScalar("item", out var observed));
            Assert.Equal(replacement, observed);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public void MatchingTypedArrayLookupDetachesAnIsolatedCopy(ArrayKind kind)
    {
        var caller = Variables.CreateEmpty();
        var initial = ShellValue.FromByte(0xff);
        var replacement = ShellValue.FromText("child");
        ShellValue[] entries = kind == ArrayKind.Indexed ? [initial] : [ShellValue.FromText("0"), initial];
        Assert.True(caller.TryAssignArray("item", entries, kind));
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var child = Variables.CreateRedirectionScope(caller, memory, CancellationToken.None);
            var workspace = memory.Workspace.Bytes;
            if (kind == ArrayKind.Indexed)
            {
                var copy = child.IndexedArrays["item"];
                Assert.NotSame(caller.IndexedArrays["item"], copy);
                copy.Set(default, replacement);
            }
            else
            {
                var copy = child.AssociativeArrays["item"];
                Assert.NotSame(caller.AssociativeArrays["item"], copy);
                copy.Set(AssociativeArrayKey.Zero, replacement);
            }

            Assert.False(child.IsBorrowedBinding("item"));
            Assert.True(memory.Workspace.Bytes > workspace);
            Assert.True(child.TryGetExpansionValue("item", out var childValue));
            Assert.Equal(replacement, childValue);
            Assert.True(caller.TryGetExpansionValue("item", out var callerValue));
            Assert.Equal(initial, callerValue);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void TypedLookupPreservesTheIsolatedDirectoryStackCapture()
    {
        var caller = Variables.CreateEmpty();
        var state = new EvaluationState(Parser.Parse(":"), ShellPath.Root, inheritedDescriptorTable: null);
        caller.InitializeDirectoryStack(state);
        var initial = ShellValue.FromText("saved");
        var replacement = ShellValue.FromText("updated");
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            state.PushDeferredDirectory(initial, memory);
            var child = Variables.CreateRedirectionScope(caller, memory, CancellationToken.None);
            var workspace = memory.Workspace.Bytes;
            var saved = IndexedArrayIndex.FromUnsigned(1);

            Assert.False(child.Scalars.TryGetValue("DIRSTACK", out _));
            Assert.True(child.IsBorrowedBinding("DIRSTACK"));
            Assert.Equal(workspace, memory.Workspace.Bytes);
            var copy = child.IndexedArrays["DIRSTACK"];
            Assert.Null(copy.DirectoryStack);
            copy.Set(saved, replacement);
            Assert.False(child.IsBorrowedBinding("DIRSTACK"));
            Assert.True(copy.TryGet(saved, out var childValue));
            Assert.Equal(replacement, childValue);
            Assert.Equal(initial, state.GetDirectoryStackEntry(1).Value);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void WrongKindTypedLookupObservesBorrowCancellationButRespectsAMask()
    {
        var caller = Variables.CreateEmpty();
        Assert.True(caller.TrySetScalar("item", ShellValue.FromText("value")));
        Assert.True(caller.TryAssignArray("masked", [ShellValue.FromText("value")], ArrayKind.Indexed));
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        using var parentCancellation = new CancellationTokenSource();
        using var childCancellation = new CancellationTokenSource();
        try
        {
            var parent = Variables.CreateCommandScope(caller, memory, parentCancellation.Token);
            Assert.True(parent.TryUnset("masked"));
            var child = Variables.CreateCommandScope(parent, memory, childCancellation.Token);
            var workspace = memory.Workspace.Bytes;
            parentCancellation.Cancel();
            childCancellation.Cancel();

            var error = Assert.Throws<OperationCanceledException>(() => child.IndexedArrays.TryGetValue("item", out _));
            Assert.Equal(parentCancellation.Token, error.CancellationToken);
            Assert.True(parent.IsBorrowedBinding("item"));
            Assert.True(child.IsBorrowedBinding("item"));
            Assert.False(child.IndexedArrays.TryGetValue("masked", out _));
            Assert.Equal(workspace, memory.Workspace.Bytes);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void CallerArrayCopiesKeepSeparateBorrowedOwnersAndNameVisibility()
    {
        var caller = Variables.CreateEmpty();
        caller.InitializeCallerArrays();
        var first = ShellValue.FromText("first");
        var last = ShellValue.FromByte(0xff);
        caller.PositionalParameters = [first, last];
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var arguments = Variables.CreateRedirectionScope(caller, memory, CancellationToken.None);
            arguments.InitializeCallerArgumentSnapshot("BASH_ARGV", memory);
            Assert.Equal(0, caller.GetCallerArrayCount(CallerArrayKind.ArgumentValues));
            Assert.True(caller.TryShiftPositionalParameters(2));
            var middle = Variables.CreateCommandScope(arguments, memory, CancellationToken.None);
            var child = Variables.CreateCommandScope(middle, memory, CancellationToken.None);
            using var file = caller.EnterCaller(first, 9, CallerFrameKind.File, default, memory);
            var names = child.IndexedArrays["FUNCNAME"];
            Assert.Empty(names.CaptureDenseValues());

            using (caller.EnterCaller(last, 12, CallerFrameKind.Function, last, memory))
            {
                Assert.Equal([last, first], child.IndexedArrays["BASH_SOURCE"].CaptureDenseValues());
                Assert.Equal([ShellValue.FromText("12"), ShellValue.FromText("9")],
                    child.IndexedArrays["BASH_LINENO"].CaptureDenseValues());
                Assert.Equal([ShellValue.FromText("2")], child.IndexedArrays["BASH_ARGC"].CaptureDenseValues());
                Assert.Equal([last, first], child.IndexedArrays["BASH_ARGV"].CaptureDenseValues());
                Assert.Equal([last, ShellValue.FromText("main")], names.CaptureDenseValues());

                names.RemoveFunctionName(default, memory);
                Assert.Equal([ShellValue.Empty, ShellValue.FromText("main")], names.CaptureDenseValues());
                Assert.Equal([last, ShellValue.FromText("main")], caller.IndexedArrays["FUNCNAME"].CaptureDenseValues());
            }

            Assert.Empty(names.CaptureDenseValues());
            Assert.Equal([last, first], child.IndexedArrays["BASH_ARGV"].CaptureDenseValues());
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void LazyCallerArrayReadsCanFollowTheOwnerBetweenEntries()
    {
        var caller = Variables.CreateEmpty();
        caller.InitializeCallerArrays();
        var first = ShellValue.FromText("first");
        var second = ShellValue.FromByte(0xff);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var child = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            using var file = caller.EnterCaller(first, 1, CallerFrameKind.File, default, memory);
            using var source = caller.EnterCaller(second, 2, CallerFrameKind.Source, default, memory);
            var sources = child.IndexedArrays["BASH_SOURCE"];
            using var values = sources.ValuesFrom(default, 2).GetEnumerator();
            using var entries = sources.EntriesByPosition.GetEnumerator();
            Assert.True(values.MoveNext());
            Assert.True(entries.MoveNext());
            Assert.Equal(second, values.Current);
            Assert.Equal(second, entries.Current.Value);

            using var nested = child.EnterCaller(ShellValue.FromText("nested"), 3, CallerFrameKind.Source, default, memory);
            Assert.True(values.MoveNext());
            Assert.True(entries.MoveNext());
            Assert.Equal(second, values.Current);
            Assert.Equal(KeyValuePair.Create(1L, (ShellValue?)second), entries.Current);
            Assert.False(values.MoveNext());
            Assert.False(entries.MoveNext());
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void CallerFrameAndArgumentSnapshotsSelectTheirOwnBorrowedOwners()
    {
        var caller = Variables.CreateEmpty();
        caller.InitializeCallerArrays();
        caller.PositionalParameters = [ShellValue.FromText("first"), ShellValue.FromByte(0xff)];
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var prefix = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            var borrowed = Variables.CreateCommandScope(prefix, memory, CancellationToken.None);
            borrowed.InitializeCallerArgumentSnapshot("BASH_ARGV", memory);

            var name = ShellValue.FromText("function");
            Variables clone;
            using (prefix.EnterCaller(ShellValue.FromText("source"), 12, CallerFrameKind.Function, name, memory))
            {
                Assert.Equal(0, caller.CallerCount);
                Assert.Equal(name, borrowed.GetCallerEntry(0, CallerArrayKind.FunctionName));
                clone = borrowed.Clone();
                prefix.RetainCallerNameVisibilityOnDiscard();
            }

            using (caller.EnterCaller(ShellValue.FromText("caller"), 34, CallerFrameKind.File, default, memory))
            {
                Assert.Equal(1, caller.CallerCount);
                Assert.Equal(0, borrowed.CallerCount);
                Assert.True(borrowed.CallerNamesVisible);
                Assert.Equal(ShellValue.FromText("12"), clone.GetCallerEntry(0, CallerArrayKind.Line));
            }

            Assert.True(caller.TryShiftPositionalParameters(2));
            Assert.Equal(2, borrowed.GetCallerArrayCount(CallerArrayKind.ArgumentValues));
            Assert.Equal(ShellValue.FromByte(0xff), clone.GetCallerEntry(0, CallerArrayKind.ArgumentValues));
            Assert.Equal(ShellValue.FromText("first"), clone.GetCallerEntry(1, CallerArrayKind.ArgumentValues));
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public void ArrayNamerefDiagnosticReadsSpellingWithoutDetachingTheVisibleSlot(ArrayKind kind)
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromText("value");
        ShellValue[] entries = kind == ArrayKind.Indexed ? [value, value] : [ShellValue.FromText("key"), value];
        Assert.True(caller.TryAssignArray("array", entries, kind));
        caller.UpdateBindingAttributes("array", Variables.BindingAttributes.ArrayNameref, Variables.BindingAttributes.None);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var view = Variables.CreateRedirectionScope(caller, memory, CancellationToken.None);
            var binding = new VariableBinding(VariableReference.ForName("array"), view);
            var workspace = memory.Workspace.Bytes;
            var expected = kind == ArrayKind.Indexed ? ShellValue.FromByte(1) : ShellValue.FromText("array");

            Assert.Equal(expected, WordExpansion.GetArrayNamerefDiagnosticSubject(binding));
            Assert.True(view.IsBorrowedBinding("array"));
            Assert.Equal(workspace, memory.Workspace.Bytes);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void CapturePrefixAdmissionRefusalPreservesSavedAndVisibleBindings()
    {
        BindingName a = "first", b = "second";
        var callerValue = ShellValue.FromText("caller");
        var temporary = ShellValue.FromText("temporary");
        var caller = Variables.CreateInitial(new Dictionary<BindingName, ShellValue> { [a] = callerValue, [b] = callerValue }, []);
        var child = Variables.CreateInitial(new Dictionary<BindingName, ShellValue> { [a] = temporary, [b] = temporary }, []);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            using var bindings = new Variables.CommandBindings(child, caller, new HashSet<BindingName> { a },
                memory, CancellationToken.None);
            var additions = new HashSet<BindingName> { b };
            memory.ReleaseUnusedCapacity();
            using (governor.Reserve(governor.LimitBytes - governor.ReservedBytes))
            {
                Assert.Throws<MemoryBudgetExceededException>(() =>
                    bindings.AddCapturedBindings(caller, additions, memory, CancellationToken.None));
                Assert.True(bindings.Contains(a));
                Assert.False(bindings.Contains(b));
                Assert.Equal(temporary, child.Scalars[b]);
            }
            bindings.AddCapturedBindings(caller, additions, memory, CancellationToken.None);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(callerValue, child.Scalars[a]);
        Assert.Equal(callerValue, child.Scalars[b]);
        Assert.Equal(callerValue, caller.Scalars[b]);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task RefusedWidePrefixPreparationLeavesTheRedirectionUnopened()
    {
        var prefixes = string.Join(' ', Enumerable.Range(0, 256).Select(index => $"v{index:D4}=value"));
        var state = new Eval(Parser.Parse("marker=0\nfirst=$((marker=7)) " + prefixes + " : >out\n"));
        var governor = new MemoryGovernor(32 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;

        var refusal = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(FileDescriptor.StdErr, refusal.FileDescriptor);
        Assert.Contains("shared memory budget exhausted", ShellValue.FromBytes(refusal.Content).ToUtf8String());
        refusal.SetResult(DescriptorWriteResult.Open);

        Assert.Null(await state.GetNextStep());
        Assert.Equal(1, state.LastExitCode);
        Assert.Equal(ShellValue.FromText("7"), state.Variables["marker"]);
        Assert.DoesNotContain((BindingName)"first", state.Variables.Keys);
        Assert.DoesNotContain((BindingName)"v0000", state.Variables.Keys);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefusedPrefixIndexGrowthPreservesExistingEntries(bool export)
    {
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        using var collections = new MemoryCapacity(governor, 0);
        var value = ShellValue.FromText("value");
        try
        {
            var caller = Variables.CreateEmpty();
            var command = Variables.CreateCommandScope(caller, memory, CancellationToken.None, collections);
            foreach (BindingName name in new BindingName[] { "first", "second", "third" })
            {
                Assert.True(command.TrySetScalar(name, value));
                command.SetExported(name, true);
            }
            if (export)
                Assert.True(command.TrySetScalar("fourth", value));

            collections.ReleaseUnusedCapacity();
            memory.ReleaseUnusedCapacity();
            using (governor.Reserve(governor.LimitBytes - governor.ReservedBytes))
            {
                Assert.Throws<MemoryBudgetExceededException>(() => AddFourth());
                Assert.Equal(export, command.HasBinding("fourth"));
                Assert.False(command.IsExported("fourth"));
                Assert.Equal(3, command.ExportedNames.Count);
                command.SetExported("first", true);
            }

            AddFourth();
            Assert.Equal(value, command.Scalars["fourth"]);
            Assert.Equal(export, command.IsExported("fourth"));
            Assert.Empty(caller.Scalars);

            void AddFourth()
            {
                if (export)
                    command.SetExported("fourth", true);
                else
                    Assert.True(command.TrySetScalar("fourth", value));
            }
        }
        finally { memory.Finish(retainVariables: false); }
        collections.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task ConvertedPrefixAppendBytesStayAdmittedThroughRedirection()
    {
        const int length = 4096;
        var syntax = Parser.Parse("declare -u value=q; value+=$1 eval 'echo -n \"$value\"' >out");
        var expected = new byte[length + 1];
        expected.AsSpan().Fill((byte)'A');
        expected[0] = (byte)'Q';
        expected[^1] = 0xff;
        var unchanged = expected[1..];
        var changed = (byte[])unchanged.Clone();
        changed.AsSpan(..^1).Fill((byte)'a');

        var unchangedBytes = await ObservePrefixAsync(unchanged);
        var convertedBytes = await ObservePrefixAsync(changed);
        Assert.True(convertedBytes >= unchangedBytes + length,
            $"The converted operand needs its own backing. Observed {convertedBytes} bytes with conversion and {unchangedBytes} without it.");

        async Task<long> ObservePrefixAsync(byte[] input)
        {
            var state = new Eval(syntax);
            state.ReplacePositionalParameters([ShellValue.FromBytes(input)]);
            var governor = new MemoryGovernor(1024 * 1024);
            using var owner = governor.CreateScope();
            state.Memory.Budget = owner;
            var descriptor = new FileDescriptor(9);

            var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
            var bytes = state.Memory.Workspace.Bytes;
            open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
            var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
            Assert.Equal(descriptor, write.FileDescriptor);
            Assert.Equal(expected, write.Content.ToArray());
            write.SetResult(DescriptorWriteResult.Open);
            var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
            Assert.Equal(descriptor, close.Descriptor);
            close.SetResult(null);
            Assert.Null(await state.GetNextStep());
            Assert.Equal(0, state.LastExitCode);
            Assert.Equal(ShellValue.FromText("Q"), state.Variables["value"]);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return bytes;
        }
    }

    [Fact]
    public void ReachedBindingsDetachArraysAttributesAndHiddenNames()
    {
        var caller = Variables.CreateEmpty();
        Assert.True(caller.TrySetScalar("scalar", ShellValue.FromText("outer")));
        Assert.True(caller.TrySetScalar("hidden", ShellValue.FromText("present")));
        Assert.True(caller.TryAssignArray("indexed", [ShellValue.FromText("zero"), ShellValue.FromText("one")], ArrayKind.Indexed));
        var keyBytes = ShellValue.FromBytes(new byte[] { 0xff });
        Assert.True(AssociativeArrayKey.TryCreate(keyBytes, out var key));
        Assert.True(caller.TrySetArrayElement("map", key, ShellValue.FromText("outer")));
        Assert.True(caller.TrySetNameref("reference", ShellValue.FromText("scalar")));
        caller.SetExported("scalar", true);
        var governor = new MemoryGovernor(1024 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var command = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            Assert.True(command.TrySetScalar("reference", ShellValue.FromText("inner")));
            command.SetReadonlyBinding("scalar");
            command.SetExported("scalar", false);
            Assert.True(command.TrySetArrayElement("indexed", default(IndexedArrayIndex), ShellValue.FromText("changed")));
            Assert.True(command.TrySetArrayElement("map", key, ShellValue.FromText("inner")));
            Assert.True(command.TryUnset("hidden"));
            Assert.False(command.HasBinding("hidden"));
            Assert.DoesNotContain((BindingName)"hidden",
                command.EnumerateDeclarationNames(DeclarationListingAttributes.None, Variables.BindingAttributes.None,
                    VariableDisplayStyle.Declaration));
            Assert.True(command.TryGetScalar("scalar", out var scalar));
            Assert.Equal("inner", scalar.ToUtf8String());

            Assert.True(caller.TryGetScalar("scalar", out var original));
            Assert.Equal("outer", original.ToUtf8String());
            Assert.False(caller.IsReadonly("scalar"));
            Assert.Contains((BindingName)"scalar", caller.ExportedNames);
            Assert.DoesNotContain((BindingName)"scalar", command.ExportedNames);
            Assert.True(caller.HasBinding("hidden"));
            Assert.True(caller.IndexedArrays["indexed"].TryGet(default, out var zero));
            Assert.Equal("zero", zero.ToUtf8String());
            Assert.True(caller.AssociativeArrays["map"].TryGet(key, out var mapValue));
            Assert.Equal("outer", mapValue.ToUtf8String());
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void ExportSnapshotReadsThroughMultipleOverlaysWithoutDetaching()
    {
        var caller = Variables.CreateEmpty();
        var original = ShellValue.FromBytes(new byte[] { 0xff, 0x20 });
        Assert.True(caller.TrySetScalar("value", original));
        caller.SetExported("value", true);
        Assert.True(caller.TryAssignArray("array", [original], ArrayKind.Indexed));
        caller.SetExported("array", true);
        Assert.True(caller.TrySetScalar("hidden", original));
        caller.SetExported("hidden", true);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var middle = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            Assert.True(middle.TryUnset("hidden"));
            var inner = Variables.CreateCommandScope(middle, memory, CancellationToken.None);
            memory.ReleaseUnusedCapacity();
            var workspace = memory.Workspace.Bytes;
            using var hold = governor.Reserve(governor.LimitBytes - governor.ReservedBytes);

            var snapshot = inner.BuildExportedEnvironment();
            Assert.Equal(new EnvironmentVariable("value", original), Assert.Single(snapshot));
            Assert.Equal(workspace, memory.Workspace.Bytes);

            var replacement = ShellValue.FromText("later");
            Assert.True(caller.TrySetScalar("value", replacement));
            Assert.Equal(original, snapshot[0].Value);
            Assert.Equal(replacement, Assert.Single(inner.BuildExportedEnvironment()).Value);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void BashCommandExportTicketIgnoresAReplacedBorrowedSlot()
    {
        var caller = Variables.CreateEmpty();
        caller.InitializeBashCommand();
        Assert.True(caller.TrySetScalar("BASH_COMMAND", ShellValue.FromText("first")));
        caller.SetExported("BASH_COMMAND", true);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var middle = Variables.CreateCommandScope(caller, memory, cancellation.Token);
            var inner = Variables.CreateCommandScope(middle, memory, CancellationToken.None);
            var workspace = memory.Workspace.Bytes;

            Assert.True(inner.HasPendingBashCommandExport);
            var first = inner.StageBashCommandExport();
            Assert.True(first.IsPending);
            Assert.True(inner.IsBorrowedBinding("BASH_COMMAND"));
            Assert.True(middle.IsBorrowedBinding("BASH_COMMAND"));
            Assert.Equal(workspace, memory.Workspace.Bytes);

            caller.InitializeBashCommand();
            var replacement = ShellValue.FromText("replacement");
            Assert.True(caller.TrySetScalar("BASH_COMMAND", replacement));
            caller.SetExported("BASH_COMMAND", true);
            first.Publish();
            Assert.True(inner.HasPendingBashCommandExport);
            Assert.Equal(replacement, Assert.Single(inner.BuildExportedEnvironment()).Value);

            inner.StageBashCommandExport().Publish();
            Assert.False(inner.HasPendingBashCommandExport);
            Assert.Equal(replacement, Assert.Single(caller.BuildExportedEnvironment()).Value);

            cancellation.Cancel();
            var error = Assert.Throws<OperationCanceledException>(() => _ = inner.HasPendingBashCommandExport);
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void LineNumberExportTicketPublishesOnlyIntoItsSelectedRevision()
    {
        var state = new EvaluationState(Parser.Parse(":"), ShellPath.Root, inheritedDescriptorTable: null);
        var caller = Variables.CreateEmpty();
        caller.RebindShellState(state);
        caller.InitializeLineNumber();
        caller.SetExported("LINENO", true);

        Assert.Equal("4", Select(4, out var first));
        Assert.True(first.IsPending);
        state.InvalidateExportEnvironment();
        first.Publish();
        Assert.True(caller.HasPendingLineNumberExport);

        Assert.Equal("9", Select(9, out var second));
        second.Publish();
        Assert.False(caller.HasPendingLineNumberExport);
        Assert.Equal("9", Select(11, out var current));
        Assert.False(current.IsPending);

        string Select(int line, out Variables.EnvironmentPublication publication) =>
            Assert.Single(Variables.BuildExportedEnvironment(caller.ExportedBindings, resultOwner: null,
                selectionMemory: null, CancellationToken.None, replacement: null,
                state.ExportEnvironmentRevision, line, out publication)).Value.ToUtf8String();
    }

    [Fact]
    public void BorrowedExportProjectionObservesCancellation()
    {
        var caller = Variables.CreateEmpty();
        Assert.True(caller.TrySetScalar("value", ShellValue.FromText("caller")));
        caller.SetExported("value", true);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var overlay = Variables.CreateCommandScope(caller, memory, cancellation.Token);
            cancellation.Cancel();

            var failure = Assert.Throws<OperationCanceledException>(() => overlay.BuildExportedEnvironment());
            Assert.Equal(cancellation.Token, failure.CancellationToken);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void BorrowedExportReadPreservesTokenOrderAndReplacementBypass()
    {
        var caller = Variables.CreateEmpty();
        Assert.True(caller.TrySetScalar("value", ShellValue.FromText("caller")));
        caller.SetExported("value", true);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        using var parentCancellation = new CancellationTokenSource();
        using var childCancellation = new CancellationTokenSource();
        try
        {
            var parent = Variables.CreateCommandScope(caller, memory, parentCancellation.Token);
            var child = Variables.CreateCommandScope(parent, memory, childCancellation.Token);
            Assert.True(child.TrySetScalar("local", ShellValue.FromText("prefix")));
            child.SetExported("local", true);
            parentCancellation.Cancel();
            childCancellation.Cancel();

            BindingName[] names = ["local", "value"];
            Assert.Equal(names, child.ExportedNames);
            var failure = Assert.Throws<OperationCanceledException>(() => child.BuildExportedEnvironment());
            Assert.Equal(parentCancellation.Token, failure.CancellationToken);

            var overrideValue = new EnvironmentVariable("value", ShellValue.FromText("adjusted"));
            var exports = Variables.BuildExportedEnvironment(child.ExportedBindings, resultOwner: null,
                selectionMemory: null, CancellationToken.None, overrideValue, exportRevision: null, line: 0, out _);
            Assert.Equal([new EnvironmentVariable("local", ShellValue.FromText("prefix")), overrideValue], exports);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public void ArrayReadsBorrowAcrossOverlaysUntilAnElementIsWritten(ArrayKind kind)
    {
        var caller = Variables.CreateEmpty();
        var original = ShellValue.FromBytes(new byte[] { 0xff, 0x20 });
        var replacement = ShellValue.FromText("changed");
        var zero = ShellValue.FromText("0");
        var entries = kind == ArrayKind.Indexed ? new[] { original } : new[] { zero, original };
        Assert.True(caller.TryAssignArray("array", entries, kind));
        WordExpansion.ResolvedVariableReference element = kind == ArrayKind.Indexed
            ? new WordExpansion.ResolvedVariableReference.Indexed("array", default)
            : new WordExpansion.ResolvedVariableReference.Associative("array", AssociativeArrayKey.Zero);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var middle = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            var inner = Variables.CreateCommandScope(middle, memory, CancellationToken.None);
            memory.ReleaseUnusedCapacity();
            var workspace = memory.Workspace.Bytes;
            using (governor.Reserve(governor.LimitBytes - governor.ReservedBytes))
            {
                Assert.True(element.TryRead(inner, out var selected));
                Assert.Equal(original, selected);
                Assert.True(inner.TryGetExpansionValue("array", out var bareValue));
                Assert.Equal(original, bareValue);
                Assert.False(inner.TryGetScalar("array", out _));
                Assert.Equal(new Variables.ArrayMetadata(kind, 1, true, kind == ArrayKind.Indexed ? 0L : null),
                    inner.GetArrayMetadata("array"));
                Assert.Equal(workspace, memory.Workspace.Bytes);
            }

            Assert.True(inner.TrySetArrayElement("array", zero, replacement, kind));
            Assert.True(element.TryRead(inner, out var changed));
            Assert.Equal(replacement, changed);
            Assert.True(element.TryRead(middle, out var retained));
            Assert.Equal(original, retained);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public void WholeArrayReplacementBorrowsAttributesAcrossOverlays(ArrayKind kind)
    {
        var caller = Variables.CreateEmpty();
        var original = ShellValue.FromBytes(new byte[] { 0xff });
        var replacement = ShellValue.FromText("changed");
        var zero = ShellValue.FromText("0");
        var one = ShellValue.FromText("1");
        var originalEntries = kind == ArrayKind.Indexed ? new[] { original, original } : new[] { zero, original, one, original };
        var replacementEntries = kind == ArrayKind.Indexed ? new[] { replacement } : new[] { zero, replacement };
        Assert.True(caller.TryAssignArray("array", originalEntries, kind));
        caller.SetExported("array", true);
        Assert.True(caller.TrySetNameref("reference", ShellValue.FromText("array")));
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var middle = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            var inner = Variables.CreateCommandScope(middle, memory, CancellationToken.None);
            var workspace = memory.Workspace.Bytes;

            Assert.True(inner.TryAssignArray("reference", replacementEntries, kind));

            Assert.Equal(workspace, memory.Workspace.Bytes);
            Assert.True(middle.IsBorrowedBinding("array"));
            Assert.False(inner.IsBorrowedBinding("array"));
            Assert.Contains((BindingName)"array", inner.ExportedNames);
            Assert.Equal(1, inner.GetArrayMetadata("array")?.Count);
            Assert.True(inner.TryGetExpansionValue("array", out var changed));
            Assert.Equal(replacement, changed);
            Assert.Equal(2, caller.GetArrayMetadata("array")?.Count);
            Assert.True(caller.TryGetExpansionValue("array", out var retained));
            Assert.Equal(original, retained);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void BindingSizeEstimateLeavesTheArrayBorrowed()
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromText("original");
        Assert.True(caller.TryAssignArray("x", Enumerable.Repeat(value, 32).ToArray(), ArrayKind.Indexed));
        var expected = caller.EstimateBindingBytes("x");
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var source = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            var workspace = memory.Workspace.Bytes;

            Assert.Equal(expected, source.EstimateBindingBytes("x"));
            Assert.Equal(workspace, memory.Workspace.Bytes);
            Assert.True(source.IsBorrowedBinding("x"));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BindingCopyOwnsAnIndependentArrayWhileLeavingTheSourceBorrowed(bool nested)
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromBytes(new byte[] { 0xff, 0x20 });
        Assert.True(caller.TryAssignArray("x", Enumerable.Repeat(value, 32).ToArray(), ArrayKind.Indexed));
        caller.SetExported("x", true);
        var destination = Variables.CreateEmpty();
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        var intermediateMemory = new EvaluationMemory(governor);
        try
        {
            var parent = nested ? Variables.CreateCommandScope(caller, intermediateMemory, CancellationToken.None) : caller;
            var source = Variables.CreateCommandScope(parent, memory, CancellationToken.None);
            var intermediate = intermediateMemory.Workspace.Bytes;
            var workspace = memory.Workspace.Bytes;

            destination.CopyBindingFrom(source, "x");

            Assert.True(source.IsBorrowedBinding("x"));
            Assert.Equal(intermediate, intermediateMemory.Workspace.Bytes);
            Assert.Equal(workspace + caller.EstimateBindingBytes("x"), memory.Workspace.Bytes);
            Assert.Contains((BindingName)"x", destination.ExportedNames);
            Assert.Equal(32, destination.GetArrayMetadata("x")?.Count);
            Assert.True(destination.TryGetExpansionValue("x", out var copied));
            Assert.Equal(value, copied);
            var changed = ShellValue.FromText("changed");
            Assert.True(destination.TrySetArrayElement("x", default(IndexedArrayIndex), changed));
            Assert.True(source.TryGetExpansionValue("x", out var retained));
            Assert.Equal(value, retained);
        }
        finally
        {
            memory.Finish(retainVariables: false);
            intermediateMemory.Finish(retainVariables: false);
        }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed, true)]
    [InlineData(ArrayKind.Indexed, false)]
    [InlineData(ArrayKind.Associative, true)]
    [InlineData(ArrayKind.Associative, false)]
    public void ArrayDeclarationUsesTheSelectedScalarAndItsPromotionPolicy(ArrayKind kind, bool preserve)
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromBytes(new byte[] { 0xff, (byte)'x' });
        Assert.True(caller.TrySetScalar("item", value));
        caller.SetExported("item", true);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var command = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            var workspace = memory.Workspace.Bytes;
            var promotion = preserve ? ScalarArrayPromotion.RetainValue : ScalarArrayPromotion.DiscardValue;

            Assert.True(command.TryDeclareResolvedArray("item", kind, promotion));

            Assert.Equal(workspace + (preserve ? caller.EstimateBindingBytes("item") : 0), memory.Workspace.Bytes);
            Assert.False(command.IsBorrowedBinding("item"));
            Assert.Contains((BindingName)"item", command.ExportedNames);
            Assert.Equal(preserve ? 1 : 0, command.GetArrayMetadata("item")?.Count);
            if (preserve)
            {
                Assert.True(command.TryGetExpansionValue("item", out var promoted));
                Assert.Equal(value, promoted);
            }
            Assert.True(caller.TryGetScalar("item", out var original));
            Assert.Equal(value, original);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public async Task RejectedIntegerAssignmentLeavesTheArrayBorrowed(ArrayKind kind)
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromText("7");
        var entries = kind == ArrayKind.Indexed ? new[] { value } : new[] { ShellValue.FromText("0"), value };
        Assert.True(caller.TryAssignArray("x", entries, kind));
        caller.SetIntegerBinding("x", true);
        caller.SetReadonlyBinding("x");
        WordExpansion.ResolvedVariableReference target = kind == ArrayKind.Indexed
            ? new WordExpansion.ResolvedVariableReference.Indexed("x", default)
            : new WordExpansion.ResolvedVariableReference.Associative("x", AssociativeArrayKey.Zero);
        var governor = new MemoryGovernor(64 * 1024);
        var evaluation = new Eval(Parser.Parse(""), EvaluationDescriptorSetup.Standard,
            publishNextStep: null, onComplete: null, EvaluationOptions.Default, governor, sourceMemory: null);
        try
        {
            var command = Variables.CreateCommandScope(caller, evaluation.Memory, CancellationToken.None);
            var scope = new ScopedEvaluation(evaluation, command, default);
            var workspace = evaluation.Memory.Workspace.Bytes;

            var result = await target.AssignValueAsync(scope, "x", ShellValue.FromText("42"), AssignmentOperator.Replace);

            Assert.Null(result);
            Assert.Equal(workspace, evaluation.Memory.Workspace.Bytes);
            Assert.True(command.IsBorrowedBinding("x"));
            Assert.True(command.TryGetExpansionValue("x", out var retained));
            Assert.Equal(value, retained);
        }
        finally { evaluation.Memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed, false)]
    [InlineData(ArrayKind.Associative, false)]
    [InlineData(ArrayKind.Indexed, true)]
    public void LocalPublicationReusesOnlyBackingAlreadyOwnedByItsDestination(ArrayKind kind, bool inherited)
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromBytes(new byte[] { 0xff, 0x20 });
        var entries = kind == ArrayKind.Indexed ? new[] { value } : new[] { ShellValue.FromText("0"), value };
        Assert.True(caller.TryAssignArray("x", entries, kind));
        caller.SetExported("x", true);
        var original = ReadArray(caller);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var owner = inherited ? Variables.CreateCommandScope(caller, memory, CancellationToken.None) : caller;
            var command = Variables.CreateCommandScope(owner, memory, CancellationToken.None);
            var locals = new Variables.LocalBindings(owner, parent: null, prefixes: null);
            var workspace = memory.Workspace.Bytes;

            locals.Publish("x", command);

            Assert.Equal(workspace + (inherited ? caller.EstimateBindingBytes("x") : 0), memory.Workspace.Bytes);
            Assert.True(command.IsBorrowedBinding("x"));
            Assert.False(owner.IsBorrowedBinding("x"));
            Assert.Contains((BindingName)"x", owner.ExportedNames);
            Assert.True(owner.TryGetExpansionValue("x", out var published));
            Assert.Equal(value, published);
            var backing = ReadArray(owner);
            if (inherited)
                Assert.NotSame(original, backing);
            else
                Assert.Same(original, backing);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);

        object ReadArray(Variables variables) =>
            kind == ArrayKind.Indexed ? variables.IndexedArrays["x"] : variables.AssociativeArrays["x"];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalPublicationOfBorrowedOptindTransfersTheCursorUnlessCanceled(bool canceled)
    {
        var owner = Variables.CreateEmpty();
        Assert.True(owner.TrySetScalar("OPTIND", ShellValue.FromText("1")));
        var original = new GetoptsCursor(1, 1, 1);
        var advanced = new GetoptsCursor(1, 1, 2);
        owner.GetoptsPosition = original;
        using var cancellation = new CancellationTokenSource();
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var command = Variables.CreateCommandScope(owner, memory, cancellation.Token);
            var locals = new Variables.LocalBindings(owner, parent: null, prefixes: null);
            command.GetoptsPosition = advanced;

            if (canceled)
            {
                cancellation.Cancel();
                var error = Assert.Throws<OperationCanceledException>(() => locals.Publish("OPTIND", command));
                Assert.Equal(cancellation.Token, error.CancellationToken);
            }
            else
                locals.Publish("OPTIND", command);

            Assert.True(command.IsBorrowedBinding("OPTIND"));
            Assert.Equal(canceled ? original : advanced, owner.GetoptsPosition);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalPublicationAppliesAnOwnedCommandChange(bool hidden)
    {
        var owner = Variables.CreateEmpty();
        var value = ShellValue.FromText("original");
        Assert.True(owner.TrySetScalar("x", value));
        owner.SetExported("x", true);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var command = Variables.CreateCommandScope(owner, memory, CancellationToken.None);
            var locals = new Variables.LocalBindings(owner, parent: null, prefixes: null);
            if (hidden)
                Assert.True(command.TryUnset("x"));
            else
                command.SetReadonlyBinding("x");

            locals.Publish("x", command);

            Assert.Equal(!hidden, owner.HasBinding("x"));
            Assert.Equal(!hidden, owner.IsReadonly("x"));
            Assert.Equal(!hidden, owner.ExportedNames.Contains((BindingName)"x"));
            if (!hidden)
            {
                Assert.True(owner.TryGetScalar("x", out var published));
                Assert.Equal(value, published);
            }
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public Task AggregateAlternateUsesBorrowedArrayBeforeExpandingItsWord(ArrayKind kind) =>
        AssertBorrowedAggregateExpansionAsync(kind, "${array[@]:+chosen}", ShellValue.FromText("chosen"));

    [Theory]
    [InlineData(ArrayKind.Indexed, " -1:1")]
    [InlineData(ArrayKind.Associative, " -1:1")]
    [InlineData(ArrayKind.Indexed, "0x0:2#1")]
    [InlineData(ArrayKind.Associative, "0x0:0")]
    public Task LiteralArraySliceUsesBorrowedBacking(ArrayKind kind, string bounds) =>
        AssertBorrowedAggregateExpansionAsync(kind, "${array[@]:" + bounds + "}",
            ShellValue.FromBytes(new byte[] { 0xff }));

    [Theory]
    [InlineData(ArrayKind.Indexed, " -((2-1)):8>>3")]
    [InlineData(ArrayKind.Associative, "0+0:1?2#1:2")]
    public Task ComputedArraySliceBorrowsAcrossReferenceFreeBounds(ArrayKind kind, string bounds) =>
        AssertBorrowedAggregateExpansionAsync(kind, "${array[@]:" + bounds + "}",
            ShellValue.FromBytes(new byte[] { 0xff }));

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public Task OutOfRangeArraySliceSkipsLengthAndItsDetachment(ArrayKind kind) =>
        AssertBorrowedAggregateExpansionAsync(kind, "${array[@]:2048+1:$((side=1))}", expected: null);

    [Theory]
    [InlineData(ArrayKind.Indexed, "^^")]
    [InlineData(ArrayKind.Associative, ",,[xX]")]
    [InlineData(ArrayKind.Indexed, "##x")]
    [InlineData(ArrayKind.Associative, "%x")]
    [InlineData(ArrayKind.Indexed, "//x/y")]
    [InlineData(ArrayKind.Associative, "/%x/y")]
    public Task LiteralArrayPatternsUseBorrowedBacking(ArrayKind kind, string operation) =>
        AssertBorrowedAggregateExpansionAsync(kind, "${array[*]" + operation + "}",
            ShellValue.FromBytes(Enumerable.Repeat((byte)0xff, 1024).ToArray()));

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public Task ComputedSliceLengthWritesToItsSelectedCommandArray(ArrayKind kind) =>
        AssertSelectedCommandArrayWriteAsync(kind, "${array[@]:0+0:$((array[0]=23,1))}", "23");

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public Task ComputedSliceAppliesOffsetEffectsBeforeSelectingTheOriginAndLength(ArrayKind kind) =>
        AssertSelectedCommandArrayWriteAsync(kind, "${array[@]: $((array[2]=23,-1)):$((array[2]+=5,1))}", "28");

    [Theory]
    [InlineData(ArrayKind.Indexed, "#$((array[0]=72,7))", "2")]
    [InlineData(ArrayKind.Associative, "^^$((array[0]=72,7))", "72")]
    [InlineData(ArrayKind.Indexed, "/7/$((array[0]=72,3))", "32")]
    [InlineData(ArrayKind.Associative, "/7/$((array[0]=72,3))", "32")]
    public Task DynamicArrayOperandsWriteToTheirSelectedCommandArray(ArrayKind kind, string operation, string expected) =>
        AssertSelectedCommandArrayWriteAsync(kind, "${array[@]" + operation + "}", expected);

    private static async Task AssertSelectedCommandArrayWriteAsync(ArrayKind kind, string expression, string expected)
    {
        var caller = Variables.CreateEmpty();
        var initial = ShellValue.FromText("1");
        ShellValue[] entries = kind == ArrayKind.Indexed ? [initial] : [ShellValue.FromText("0"), initial];
        Assert.True(caller.TryAssignArray("array", entries, kind));
        var governor = new MemoryGovernor(64 * 1024);
        var evaluation = new Eval(Parser.Parse(""), EvaluationDescriptorSetup.Standard,
            publishNextStep: null, onComplete: null, EvaluationOptions.Default, governor, sourceMemory: null);
        try
        {
            var command = Variables.CreateCommandScope(caller, evaluation.Memory, CancellationToken.None);
            var scope = new ScopedEvaluation(evaluation, command, default);
            var word = new Word([WordPart.FromText(WordPartKind.DoubleQuoted, expression)]);

            var fields = await WordExpansion.ExpandToWordsAsync(word, scope);

            Assert.Equal(ShellValue.FromText(expected), Assert.Single(fields).ToValue(evaluation.Memory));
            Assert.True(caller.TryGetExpansionValue("array", out var retained));
            Assert.Equal(initial, retained);
            Assert.Equal(1, caller.GetArrayMetadata("array")?.Count);
        }
        finally { evaluation.Memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    private static async Task AssertBorrowedAggregateExpansionAsync(ArrayKind kind, string expression, ShellValue? expected)
    {
        const int Count = 1024;
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromBytes(new byte[] { 0xff });
        var entries = kind == ArrayKind.Indexed ? Enumerable.Repeat(value, Count).ToArray()
            : Enumerable.Range(0, Count).SelectMany(index => new[] { ShellValue.FromInteger(index), value }).ToArray();
        Assert.True(caller.TryAssignArray("array", entries, kind));
        Assert.True(caller.TrySetScalar("IFS", ShellValue.Empty));

        var governor = new MemoryGovernor(64 * 1024);
        var evaluation = new Eval(Parser.Parse(""), EvaluationDescriptorSetup.Standard,
            publishNextStep: null, onComplete: null, EvaluationOptions.Default, governor, sourceMemory: null);
        try
        {
            var variables = Variables.CreateCommandScope(caller, evaluation.Memory, CancellationToken.None);
            var scope = new ScopedEvaluation(evaluation, variables, default);
            var word = new Word([WordPart.FromText(WordPartKind.DoubleQuoted, expression)]);

            var fields = await WordExpansion.ExpandToWordsAsync(word, scope);

            if (expected is { } valueExpected)
                Assert.Equal(valueExpected, Assert.Single(fields).ToValue(evaluation.Memory));
            else
                Assert.Empty(fields);
            Assert.False(variables.HasBinding("side"));
            Assert.Equal(Count, caller.GetArrayMetadata("array")?.Count);
        }
        finally { evaluation.Memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void FullChildCloneDetachesMergedBindingsAndPositionalEntries()
    {
        var caller = Variables.CreateEmpty();
        caller.PositionalParameters = [ShellValue.FromText("first"), ShellValue.FromText("second")];
        Assert.True(caller.TrySetScalar("borrowed", ShellValue.FromText("outer")));
        Assert.True(caller.TrySetScalar("hidden", ShellValue.FromText("present")));
        Assert.True(caller.TryAssignArray("indexed", [ShellValue.FromText("zero")], ArrayKind.Indexed));
        var governor = new MemoryGovernor(1024 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var command = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            Assert.True(command.TrySetScalar("prepared", ShellValue.FromText("prefix")));
            Assert.True(command.TryUnset("hidden"));
            var context = default(Eval.EvaluationContext);
            var (child, _) = context.Fork(command, directoryStack: null, memory, CancellationToken.None, insideLoadedReader: false);
            Assert.False(child.HasBinding("hidden"));
            Assert.True(child.TryGetScalar("prepared", out var prepared));
            Assert.Equal("prefix", prepared.ToUtf8String());
            Assert.True(child.TrySetScalar("borrowed", ShellValue.FromText("child")));
            Assert.True(child.TrySetArrayElement("indexed", default(IndexedArrayIndex), ShellValue.FromText("changed")));
            Assert.True(child.TryShiftPositionalParameters(1));

            Assert.True(command.TryGetScalar("borrowed", out var outer));
            Assert.Equal("outer", outer.ToUtf8String());
            Assert.True(command.IndexedArrays["indexed"].TryGet(default, out var zero));
            Assert.Equal("zero", zero.ToUtf8String());
            Assert.Equal(2, caller.PositionalParameters.Count);
            Assert.Equal(2, command.PositionalParameters.Count);
            Assert.Equal("second", Assert.Single(child.PositionalParameters).ToUtf8String());
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void UnrelatedLargeStateNeedsNoAdditionalCopyAdmission()
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromText("value");
        for (var index = 0; index < 4096; index++)
        {
            Assert.True(caller.TrySetScalar($"retained_{index}", value));
            Assert.True(IndexedArrayIndex.TryCreate(index, out var position));
            Assert.True(caller.TrySetArrayElement("unrelated_array", position, value));
        }
        caller.PositionalParameters = Enumerable.Repeat(value, 4096).ToArray();
        var governor = new MemoryGovernor(caller.EstimatedMemoryBytes + 64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            memory.Charge(caller.EstimatedMemoryBytes);
            var command = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            Assert.True(command.TrySetScalar("temporary", value));
            Assert.True(command.TryGetScalar("retained_4095", out var retained));
            Assert.Equal(value, retained);
            Assert.Equal(4098, command.EnumerateDeclarationNames(
                DeclarationListingAttributes.None, Variables.BindingAttributes.None, VariableDisplayStyle.Declaration).Count());
            Assert.Equal((BindingName)"unrelated_array", Assert.Single(command.IndexedArrays.Keys));
            Assert.Equal(4096, command.PositionalParameters.Count);
            Assert.InRange(governor.PeakBytes, 1, governor.LimitBytes);

            // A real child snapshot owns its whole store and must still be admitted.
            var context = default(Eval.EvaluationContext);
            Assert.Throws<MemoryBudgetExceededException>(() =>
                context.Fork(command, directoryStack: null, memory, CancellationToken.None, insideLoadedReader: false));
            Assert.Equal(4096, caller.IndexedArrays["unrelated_array"].Count);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("function-prefix")]
    [InlineData("script-prefix")]
    public void FullChildForkAdmitsHiddenArraysAndKeepsThemIndependent(string owner)
    {
        var caller = Variables.CreateEmpty();
        var original = ShellValue.FromText("outer");
        var visible = ShellValue.FromText("visible");
        Assert.True(caller.TryAssignArray("x", Enumerable.Repeat(original, 512).ToArray(), ArrayKind.Indexed));
        var prepared = Variables.CreateEmpty();
        Assert.True(prepared.TrySetScalar("x", visible));
        using var setup = new MemoryGovernor(TestMemoryBudget.EvaluationBytes).CreateScope();
        var installation = new EvaluationMemory(setup);
        using var bindings = owner == "local" ? null
            : new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "x" },
                suppressTemporaryLookup: false, installation, CancellationToken.None);
        var locals = new Variables.LocalBindings(caller, parent: null, bindings);
        if (owner == "local")
        {
            var staging = new EvaluationMemory(new MemoryGovernor(1024 * 1024));
            try
            {
                Assert.Equal(LocalDeclarationResult.Declared, locals.TryDeclare(caller, caller,
                    new VariableOperand(VariableOperandKind.Assignment, VariableReference.ForName("x"), visible),
                    prefixes: null, ArrayAssignmentKind.Auto, isNameref: false, inherit: false, caseChange: default,
                    elementAttributes: default, staging, enclosingFunction: null));
            }
            finally { staging.Finish(retainVariables: false); }
        }
        var function = new Eval.FunctionContext(ShellValue.FromText("f"), locals, enclosing: null)
            { PrefixBindings = bindings };
        var context = owner == "script-prefix" && bindings != null
            ? new Eval.EvaluationContext(0, null, Eval.ReturnTargetKind.Source)
                { GlobalPrefixes = new Eval.GlobalPrefixBindings(bindings, 0, null, RetiresAfterCommand: false) }
            : new Eval.EvaluationContext(0, function, Eval.ReturnTargetKind.Function);

        var saved = context.GetGlobalBindingOwner("x", caller);
        var savedArray = saved.IndexedArrays["x"];
        Assert.True(caller.TryGetScalar("x", out var callerValue));
        Assert.Equal(visible, callerValue);
        Assert.Empty(caller.IndexedArrays);

        var tightBudget = new MemoryGovernor(caller.EstimatedMemoryBytes + 4096);
        var tightMemory = new EvaluationMemory(tightBudget);
        try
        {
            Assert.Throws<MemoryBudgetExceededException>(() =>
                context.Fork(caller, directoryStack: null, tightMemory, CancellationToken.None, insideLoadedReader: false));
            Assert.Same(savedArray, context.GetGlobalBindingOwner("x", caller).IndexedArrays["x"]);
            Assert.Equal(0, tightBudget.ReservedBytes);
        }
        finally { tightMemory.Finish(retainVariables: false); }

        var budget = new MemoryGovernor(1024 * 1024);
        var memory = new EvaluationMemory(budget);
        try
        {
            var (child, childContext) = context.Fork(caller, directoryStack: null, memory, CancellationToken.None, insideLoadedReader: false);
            var childSaved = childContext.GetGlobalBindingOwner("x", child);
            Assert.NotSame(savedArray, childSaved.IndexedArrays["x"]);
            Assert.True(budget.ReservedBytes >= child.EstimatedMemoryBytes + childSaved.EstimatedMemoryBytes);
            Assert.True(childSaved.TrySetArrayElement("x", default(IndexedArrayIndex), ShellValue.FromText("changed")));
            Assert.True(savedArray.TryGet(default, out var item));
            Assert.Equal(original, item);
            Assert.Equal(visible, Assert.Single(child.Scalars).Value);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void RefusedReachedArrayCopyLeavesTheCallerIntact()
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromText("outer");
        for (var index = 0; index < 4096; index++)
        {
            Assert.True(IndexedArrayIndex.TryCreate(index, out var position));
            Assert.True(caller.TrySetArrayElement("array", position, value));
        }
        var governor = new MemoryGovernor(caller.EstimatedMemoryBytes + 64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            memory.Charge(caller.EstimatedMemoryBytes);
            var command = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            Assert.Throws<MemoryBudgetExceededException>(() =>
                command.TrySetArrayElement("array", default(IndexedArrayIndex), ShellValue.FromText("changed")));
            Assert.True(caller.IndexedArrays["array"].TryGet(default, out var retained));
            Assert.Equal(value, retained);
            Assert.Equal(4096, caller.IndexedArrays["array"].Count);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(":")]
    [InlineData("f")]
    [InlineData("eval :")]
    [InlineData("source ./unit.sh")]
    [InlineData("cat </empty >\"$sink\"")]
    [InlineData("cat </empty >\"${scratch:=/sink}\"")]
    public async Task RepeatedPrefixesFitBesideRetainedVariablesAndArrays(string command)
    {
        var governor = new MemoryGovernor(2 * 1024 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/unit.sh", ":\n");
        host.AddFile("/empty", "");
        var script = "x=outer; sink=/sink; f(){ :; };\n"
            + "for ((i=0;i<2048;i++)); do printf -v \"retained_$i\" '%s' value; done\n"
            + "for ((i=0;i<4096;i++)); do a[i]=value; done\n"
            + "for ((i=0;i<100;i++)); do x=temporary " + command + "; done\n"
            + "printf '%s:%s:%s:%s' \"${#a[@]}\" \"$retained_2047\" \"$x\" \"${scratch-unset}\"";
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("4096:value:outer:unset", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, governor.ReservedBytes);
        Assert.InRange(governor.PeakBytes, 1, governor.LimitBytes);
    }

    [Theory]
    [InlineData("local", "-a", "i", "4095")]
    [InlineData("declare", "-A", "key$i", "key4095")]
    public async Task PrefixedLocalShadowNeedsRoomForOneSavedArray(
        string declaration, string arrayFlag, string index, string lastIndex)
    {
        var governor = new MemoryGovernor(2600 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        var script = $"declare {arrayFlag} vector\n"
            + $"for ((i=0;i<4096;i++)); do vector[{index}]=outer; done\n"
            + $"f(){{ FLAG=temporary {declaration} vector=inner; printf '%s:%s/' \"$?\" \"$vector\"; }}; f\n"
            + $"printf '%s:%s:%s' \"${{#vector[@]}}\" \"${{vector[{lastIndex}]}}\" \"${{FLAG-missing}}\"";

        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0:inner/4096:outer:missing", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void CancellationDuringReachedCopyAdmissionLeavesTheCallerIntact()
    {
        using var cancellation = new CancellationTokenSource();
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromText("outer");
        Assert.True(caller.TryAssignArray("array", Enumerable.Repeat(value, 512).ToArray(), ArrayKind.Indexed));
        var governor = new MemoryGovernor(1024 * 1024);
        var admissions = new CountingMemoryBudget(governor);
        var memory = new EvaluationMemory(admissions);
        try
        {
            var command = Variables.CreateCommandScope(caller, memory, cancellation.Token);
            admissions.ReservationUpdated += cancellation.Cancel;
            var failure = Assert.ThrowsAny<OperationCanceledException>(() =>
                command.TrySetArrayElement("array", default(IndexedArrayIndex), ShellValue.FromText("changed")));
            Assert.Equal(cancellation.Token, failure.CancellationToken);
            Assert.True(caller.IndexedArrays["array"].TryGet(default, out var retained));
            Assert.Equal(value, retained);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrefixInstallationMovesTheOriginalAndPreparedArrays(bool borrowed)
    {
        var ancestor = Variables.CreateEmpty();
        var value = ShellValue.FromText("original");
        Assert.True(ancestor.TryAssignArray("x", Enumerable.Repeat(value, 512).ToArray(), ArrayKind.Indexed));
        var original = ancestor.IndexedArrays["x"];
        var governor = new MemoryGovernor(1024 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            var caller = borrowed ? Variables.CreateCommandScope(ancestor, memory, CancellationToken.None) : ancestor;
            var prepared = Variables.CreateCommandScope(caller, memory, CancellationToken.None);
            Assert.True(prepared.TryAssignArray("x", [ShellValue.FromText("temporary")], ArrayKind.Indexed));
            var temporary = prepared.IndexedArrays["x"];
            Assert.NotSame(original, temporary);
            Assert.Equal(borrowed, caller.IsBorrowedBinding("x"));
            var baseBytes = memory.Workspace.Bytes;
            IndexedArray saved;
            using (var bindings = new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "x" },
                suppressTemporaryLookup: false, memory, CancellationToken.None))
            {
                saved = bindings.SavedVariables.IndexedArrays["x"];
                if (borrowed)
                {
                    Assert.NotSame(original, saved);
                    Assert.Same(original, ancestor.IndexedArrays["x"]);
                }
                else
                    Assert.Same(original, saved);
                Assert.Same(temporary, caller.IndexedArrays["x"]);
                Assert.False(prepared.HasBinding("x"));
                Assert.True(caller.IsTemporaryBinding("x"));
                Assert.True(memory.Workspace.Bytes - baseBytes >= bindings.SavedVariables.EstimatedMemoryBytes);
            }
            Assert.Same(saved, caller.IndexedArrays["x"]);
            Assert.Equal(512, caller.GetArrayMetadata("x")?.Count);
            Assert.False(caller.IsTemporaryBinding("x"));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrefixInstallationAdmitsTheEntireSavedSetBeforePublishing(bool cancelAtAdmission)
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromText("original");
        Assert.True(caller.TryAssignArray("x", Enumerable.Repeat(value, 512).ToArray(), ArrayKind.Indexed));
        Assert.True(caller.TrySetScalar("first", value));
        var original = caller.IndexedArrays["x"];
        var prepared = Variables.CreateEmpty();
        var replacement = ShellValue.FromText("replacement");
        Assert.True(prepared.TrySetScalar("x", replacement));
        Assert.True(prepared.TrySetScalar("first", replacement));
        var names = new HashSet<BindingName> { "first", "x" };
        using var cancellation = new CancellationTokenSource();
        var governor = new MemoryGovernor(cancelAtAdmission ? 1024 * 1024 : 4096);
        var counted = new CountingMemoryBudget(governor);
        var memory = new EvaluationMemory(counted);
        try
        {
            if (cancelAtAdmission)
            {
                counted.ReservationUpdated += cancellation.Cancel;
                var error = Assert.ThrowsAny<OperationCanceledException>(() =>
                    new Variables.CommandBindings(caller, prepared, names,
                        suppressTemporaryLookup: false, memory, cancellation.Token));
                Assert.Equal(cancellation.Token, error.CancellationToken);
            }
            else
            {
                Assert.Throws<MemoryBudgetExceededException>(() =>
                    new Variables.CommandBindings(caller, prepared, names,
                        suppressTemporaryLookup: false, memory, cancellation.Token));
            }
            Assert.Same(original, caller.IndexedArrays["x"]);
            Assert.Equal(value, caller.Scalars["first"]);
            Assert.Equal(replacement, prepared.Scalars["first"]);
            Assert.Equal(replacement, prepared.Scalars["x"]);
            Assert.False(caller.IsTemporaryBinding("first"));
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("output")]
    [InlineData("selector")]
    [InlineData("promotion")]
    [InlineData("resolved promotion")]
    public void RefusingAnOutputCopyKeepsTheSavedArraySelected(string route)
    {
        var caller = Variables.CreateEmpty();
        var element = ShellValue.FromText("saved");
        Assert.True(caller.TryAssignArray("x", Enumerable.Repeat(element, 512).ToArray(), ArrayKind.Indexed));
        Assert.True(caller.TrySetNameref("link", ShellValue.FromText("x")));
        var array = caller.IndexedArrays["x"];
        var prepared = Variables.CreateEmpty();
        var replacement = ShellValue.FromText("active");
        Assert.True(prepared.TrySetScalar("x", replacement));
        var budget = new MemoryGovernor(1024 * 1024);
        var memory = new EvaluationMemory(budget);
        try
        {
            using var bindings = new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "x" },
                suppressTemporaryLookup: false, memory, CancellationToken.None);
            memory.ReleaseUnusedCapacity();
            using var hold = budget.Reserve(budget.LimitBytes - budget.ReservedBytes);
            Assert.Throws<MemoryBudgetExceededException>(() =>
            {
                switch (route)
                {
                    case "output": bindings.SelectOutputVariables("x", memory, CancellationToken.None); break;
                    case "selector": bindings.RetainSelectorBinding("x", memory, CancellationToken.None); break;
                    case "promotion": bindings.RetainBinding("x", memory, CancellationToken.None); break;
                    case "resolved promotion": bindings.Retain("link", memory, CancellationToken.None); break;
                    default: throw new ArgumentOutOfRangeException(nameof(route));
                }
            });
            Assert.Same(array, bindings.SavedVariables.IndexedArrays["x"]);
            Assert.Equal(replacement, caller.Scalars["x"]);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Same(array, caller.IndexedArrays["x"]);
        Assert.True(array.TryGet(default, out var restored));
        Assert.Equal(element, restored);
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void CancellingRetainedStagingAtAdmissionLeavesTheSavedBindingAvailable()
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromText("saved");
        Assert.True(caller.TryAssignArray("x", Enumerable.Repeat(value, 512).ToArray(), ArrayKind.Indexed));
        var original = caller.IndexedArrays["x"];
        var prepared = Variables.CreateEmpty();
        var replacement = ShellValue.FromText("prefix");
        Assert.True(prepared.TrySetScalar("x", replacement));
        var governor = new MemoryGovernor(1024 * 1024);
        var budget = new CountingMemoryBudget(governor);
        var memory = new EvaluationMemory(budget);
        using var cancellation = new CancellationTokenSource();
        try
        {
            using var bindings = new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "x" },
                suppressTemporaryLookup: false, memory, CancellationToken.None);
            memory.ReleaseUnusedCapacity();
            budget.ReservationUpdated += cancellation.Cancel;
            var error = Assert.ThrowsAny<OperationCanceledException>(() =>
                bindings.SelectOutputVariables("x", memory, cancellation.Token));
            Assert.Equal(cancellation.Token, error.CancellationToken);
            budget.ReservationUpdated -= cancellation.Cancel;

            Assert.Same(original, bindings.SavedVariables.IndexedArrays["x"]);
            Assert.Equal(replacement, caller.Scalars["x"]);
            var retained = Assert.IsType<Variables>(bindings.SelectOutputVariables("x", memory, CancellationToken.None));
            Assert.NotSame(original, retained.IndexedArrays["x"]);
            Assert.True(retained.IndexedArrays["x"].TryGet(default, out var restored));
            Assert.Equal(value, restored);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Same(original, caller.IndexedArrays["x"]);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedScalarOutputPublishesOnlyAfterAdmissionAndRestoration(bool cancelAtAdmission)
    {
        var caller = Variables.CreateEmpty();
        var saved = ShellValue.FromText("saved");
        Assert.True(caller.TrySetScalar("x", saved));
        caller.SetExported("x", true);
        var prepared = Variables.CreateEmpty();
        var prefix = ShellValue.FromText("prefix");
        Assert.True(prepared.TrySetScalar("x", prefix));
        var output = ShellValue.FromByte(0xff);
        var governor = new MemoryGovernor(64 * 1024);
        var budget = new CountingMemoryBudget(governor);
        var memory = new EvaluationMemory(budget);
        using var cancellation = new CancellationTokenSource();
        try
        {
            using var bindings = new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "x" },
                suppressTemporaryLookup: false, memory, CancellationToken.None);
            memory.ReleaseUnusedCapacity();
            if (cancelAtAdmission)
            {
                budget.ReservationUpdated += cancellation.Cancel;
                var error = Assert.ThrowsAny<OperationCanceledException>(() =>
                    bindings.TryReplaceOwnedScalarOutput(caller, "x", output, memory, cancellation.Token, export: false));
                Assert.Equal(cancellation.Token, error.CancellationToken);
                budget.ReservationUpdated -= cancellation.Cancel;
            }
            else
            {
                using var hold = governor.Reserve(governor.LimitBytes - governor.ReservedBytes);
                Assert.Throws<MemoryBudgetExceededException>(() =>
                    bindings.TryReplaceOwnedScalarOutput(caller, "x", output, memory, CancellationToken.None, export: false));
            }
            Assert.False(bindings.RetainsBinding("x"));
            Assert.Equal(saved, bindings.SavedVariables.Scalars["x"]);
            Assert.Equal(prefix, caller.Scalars["x"]);

            Assert.True(bindings.TryReplaceOwnedScalarOutput(caller, "x", output, memory, CancellationToken.None, export: false));
            Assert.True(bindings.RetainsBinding("x"));
            Assert.Equal(saved, bindings.SavedVariables.Scalars["x"]);
            Assert.Equal(prefix, caller.Scalars["x"]);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(output, caller.Scalars["x"]);
        Assert.True(caller.IsExported("x"));
        Assert.False(caller.IsTemporaryBinding("x"));
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StagedScalarOutputCanBeUpdatedThroughTheVariableViewOrDiscardedOnExposure(bool expose)
    {
        var caller = Variables.CreateEmpty();
        var saved = ShellValue.FromText("saved");
        Assert.True(caller.TrySetScalar("x", saved));
        caller.UpdateBindingAttributes("x", Variables.BindingAttributes.Temporary, Variables.BindingAttributes.None);
        var prepared = Variables.CreateEmpty();
        var prefix = ShellValue.FromText("prefix");
        Assert.True(prepared.TrySetScalar("x", prefix));
        var first = ShellValue.FromText("first");
        var second = ShellValue.FromText("second");
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            using var bindings = new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "x" },
                suppressTemporaryLookup: false, memory, CancellationToken.None);
            Assert.True(bindings.TryReplaceOwnedScalarOutput(caller, "x", first, memory, CancellationToken.None, export: false));
            if (expose)
            {
                bindings.ExposeBinding("x", bindings.SavedVariables);
                Assert.False(bindings.RetainsBinding("x"));
                Assert.Equal(saved, caller.Scalars["x"]);
            }
            else
            {
                var destination = bindings.SelectOutputVariables("x", memory, CancellationToken.None);
                Assert.Equal(first, destination.Scalars["x"]);
                Assert.True(bindings.TryReplaceOwnedScalarOutput(caller, "x", second, memory, CancellationToken.None, export: true));
                Assert.Equal(second, destination.Scalars["x"]);
                Assert.Equal(prefix, caller.Scalars["x"]);
                Assert.Equal(saved, bindings.SavedVariables.Scalars["x"]);
            }
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(expose ? saved : second, caller.Scalars["x"]);
        Assert.Equal(!expose, caller.IsExported("x"));
        Assert.True(caller.IsTemporaryBinding("x"));
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void RefusedIndexedDirectoryWriteLeavesTheSavedAssociativeBinding()
    {
        var caller = Variables.CreateEmpty();
        var value = ShellValue.FromText("saved");
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("key"), out var key));
        Assert.True(caller.TrySetArrayElement("x", key, value));
        var original = caller.AssociativeArrays["x"];
        var prepared = Variables.CreateEmpty();
        Assert.True(prepared.TrySetScalar("x", ShellValue.FromText("prefix")));
        var budget = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(budget);
        try
        {
            using var bindings = new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "x" },
                suppressTemporaryLookup: false, memory, CancellationToken.None);
            var location = new WordExpansion.ResolvedVariableReference.Indexed("x", default) { ReplaceAssociative = true };
            memory.ReleaseUnusedCapacity();
            using var hold = budget.Reserve(budget.LimitBytes - budget.ReservedBytes);
            Assert.Throws<MemoryBudgetExceededException>(() => location.TryAssignUnassigned(bindings.SavedVariables, memory));
            Assert.Same(original, bindings.SavedVariables.AssociativeArrays["x"]);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Same(original, caller.AssociativeArrays["x"]);
        Assert.True(original.TryGet(key, out var restored));
        Assert.Equal(value, restored);
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void UnrelatedAttributeResultDoesNotReservePrefixCopyStorage()
    {
        var caller = Variables.CreateEmpty();
        var saved = ShellValue.FromText("saved");
        Assert.True(caller.TrySetScalar("prefix", saved));
        var prepared = Variables.CreateEmpty();
        Assert.True(prepared.TrySetScalar("prefix", ShellValue.FromText("temporary")));
        var name = new string('v', 1024);
        Assert.True(caller.TrySetScalar(name, ShellValue.FromText("unrelated")));
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            using var bindings = new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "prefix" },
                suppressTemporaryLookup: false, memory, CancellationToken.None);
            memory.ReleaseUnusedCapacity();
            var workspace = memory.Workspace.Bytes;
            using var hold = governor.Reserve(governor.LimitBytes - governor.ReservedBytes);
            bindings.Retain(name, memory, CancellationToken.None);
            Assert.Equal(workspace, memory.Workspace.Bytes);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(saved, caller.Scalars["prefix"]);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedPrefixExpansionTargetRetainsOnlyDirectPrefixWrites(bool element)
    {
        var caller = Variables.CreateEmpty();
        var saved = ShellValue.FromText("saved");
        var written = ShellValue.FromBytes(new byte[] { 0xff, 0x61 });
        Assert.True(caller.TrySetScalar("prefix", saved));
        Assert.True(caller.TrySetNameref("alias", ShellValue.FromText("prefix")));
        var prepared = Variables.CreateEmpty();
        Assert.True(prepared.TrySetScalar("prefix", ShellValue.FromText("temporary")));
        var governor = new MemoryGovernor(64 * 1024);
        var evaluation = new Eval(Parser.Parse(""), EvaluationDescriptorSetup.Standard,
            publishNextStep: null, onComplete: null, EvaluationOptions.Default, governor, sourceMemory: null);
        try
        {
            using (var bindings = new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "prefix" },
                       suppressTemporaryLookup: false, evaluation.Memory, CancellationToken.None))
            {
                var scope = new ScopedEvaluation(evaluation, caller, default)
                {
                    ExpansionWriteTarget = ScopedEvaluation.ExpansionBindings.ForSavedPrefixes(bindings)
                };
                scope.SetExpansionValueIgnoringReadonly("alias", ShellValue.FromText("indirect"), exportArray: false);
                Assert.Equal(saved, bindings.SavedVariables.Scalars["prefix"]);

                var owned = bindings.SavedVariables.EstimatedMemoryBytes;
                if (element)
                    Assert.True(new WordExpansion.ResolvedVariableReference.Indexed("unrelated", default)
                        .TryPublishValue(scope, "unrelated", written));
                else
                    scope.SetExpansionValueIgnoringReadonly("unrelated", written, exportArray: false);

                Assert.Equal(owned, bindings.SavedVariables.EstimatedMemoryBytes);
                Assert.False(bindings.SavedVariables.HasBinding("unrelated"));
                scope.SetExpansionValueIgnoringReadonly("prefix", written, exportArray: false);
            }
            Assert.Equal(written, caller.Scalars["prefix"]);
            Assert.True(caller.TryGetExpansionValue("unrelated", out var unrelated));
            Assert.Equal(written, unrelated);
        }
        finally { evaluation.Memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForwardedIndexedPositionsUseCanonicalDecimalKeysForAssociativeReceivers(bool retainOutput)
    {
        BindingName name = "marks";
        var caller = Variables.CreateEmpty();
        var command = Variables.CreateEmpty();
        var saved = ShellValue.FromText("saved");
        var written = ShellValue.FromBytes(new byte[] { 0xff, 0x61 });
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("007"), out var padded));
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("7"), out var canonical));
        Assert.True(caller.TrySetArrayElement(name, padded, saved));
        command.SetTemporaryScalar(name, ShellValue.FromText("temporary"));
        var prefixes = new HashSet<BindingName> { name };
        var governor = new MemoryGovernor(64 * 1024);
        var evaluation = new Eval(Parser.Parse(":"), EvaluationDescriptorSetup.Standard,
            publishNextStep: null, onComplete: null, EvaluationOptions.Default, governor, sourceMemory: null);
        try
        {
            using (var bindings = retainOutput
                ? new Variables.CommandBindings(caller, command, prefixes,
                    suppressTemporaryLookup: false, evaluation.Memory, CancellationToken.None)
                : null)
            {
                var scope = bindings is not null
                    ? new ScopedEvaluation(evaluation, caller, default) { SelectorBindings = bindings }
                    : new ScopedEvaluation(evaluation, command, default)
                    {
                        ExpansionWriteTarget = new ScopedEvaluation.ExpansionBindings(caller, prefixes)
                    };
                var location = new WordExpansion.ResolvedVariableReference.Indexed(name, IndexedArrayIndex.FromUnsigned(7));
                Assert.True(location.TryPublishValue(scope, name, written));
                Assert.Equal(!retainOutput, location.TryRead(scope.Variables, out var visible));
                if (!retainOutput)
                    Assert.Equal(written, visible);
            }

            var map = caller.AssociativeArrays[name];
            Assert.True(map.TryGet(padded, out var untouched));
            Assert.Equal(saved, untouched);
            Assert.True(map.TryGet(canonical, out var forwarded));
            Assert.Equal(written, forwarded);
        }
        finally { evaluation.Memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public void ForwardedAssociativeKeysUseTheReceivingArrayKind(ArrayKind kind)
    {
        BindingName name = "marks";
        var caller = Variables.CreateEmpty();
        var command = Variables.CreateEmpty();
        var original = ShellValue.FromText("original");
        var replacement = ShellValue.FromBytes(new byte[] { 0xfe, 0x61 });
        var canonical = ShellValue.FromText("7");
        Assert.True(caller.TrySetArrayElement(name, canonical, original, kind));
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("0007"), out var padded));
        var governor = new MemoryGovernor(64 * 1024);
        var evaluation = new Eval(Parser.Parse(":"), EvaluationDescriptorSetup.Standard,
            publishNextStep: null, onComplete: null, EvaluationOptions.Default, governor, sourceMemory: null);
        try
        {
            var scope = new ScopedEvaluation(evaluation, command, default)
            {
                ExpansionWriteTarget = new ScopedEvaluation.ExpansionBindings(caller, new HashSet<BindingName> { name })
            };
            var location = new WordExpansion.ResolvedVariableReference.Associative(name, padded);
            Assert.True(location.TryPublishValue(scope, name, replacement));
            if (kind == ArrayKind.Indexed)
            {
                Assert.True(caller.IndexedArrays[name].TryGet(IndexedArrayIndex.FromUnsigned(7), out var stored));
                Assert.Equal(replacement, stored);
            }
            else
            {
                Assert.True(location.TryRead(caller, out var stored));
                Assert.Equal(replacement, stored);
                Assert.True(AssociativeArrayKey.TryCreate(canonical, out var canonicalKey));
                Assert.True(caller.TryReadArrayElement(name, canonicalKey, out var untouched));
                Assert.Equal(original, untouched);
            }
        }
        finally { evaluation.Memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task RejectedForwardedDeclarationKeepsThePrimaryIndexedDeclaration()
    {
        var caller = Variables.CreateEmpty();
        var primary = Variables.CreateEmpty();
        var original = ShellValue.FromByte(0xff);
        Assert.True(caller.TrySetArrayElement("items", ShellValue.FromText("kept"), original, ArrayKind.Associative));
        var forwarded = caller.AssociativeArrays["items"];
        Assert.True(primary.TrySetScalar("hidden", original));
        Assert.True(primary.TrySetNameref("items", ShellValue.FromText("hidden")));
        Assert.True(primary.TrySetNameref("reference", ShellValue.FromText("items[i++]")));
        Assert.True(primary.TrySetScalar("i", ShellValue.FromInteger(7)));

        var governor = new MemoryGovernor(64 * 1024);
        var diagnostics = new List<(string Text, bool IsNameref, ArrayKind? Kind)>();
        var evaluation = new Eval(Parser.Parse(":"), EvaluationDescriptorSetup.Standard,
            publishNextStep: operation =>
            {
                var write = Assert.IsType<WriteOperation>(operation);
                try
                {
                    Assert.Equal(FileDescriptor.StdErr, write.FileDescriptor);
                    diagnostics.Add((Utf8Text.Decode(write.Content), primary.TryGetNameref("items", out _),
                        primary.GetArrayMetadata("items")?.Kind));
                }
                finally { write.SetResult(DescriptorWriteResult.Open); }
            },
            onComplete: null, EvaluationOptions.Default, governor, sourceMemory: null);
        try
        {
            var scope = new ScopedEvaluation(evaluation, primary, default)
            {
                ExpansionWriteTarget = new ScopedEvaluation.ExpansionBindings(caller, new HashSet<BindingName> { "reference" })
            };
            Assert.Same(caller, scope.GetExpansionWriteTarget("reference"));

            var resolved = await WordExpansion.ResolveDeclarationReferenceAsync(
                VariableReference.ForName("reference"), scope, primary, primary);

            Assert.Null(resolved);
            Assert.Equal(
                [("warning: items: removing nameref attribute\n", true, null),
                    ("items: readonly variable\n", false, ArrayKind.Indexed)],
                diagnostics);
            Assert.True(primary.IndexedArrays.TryGetValue("items", out var declared));
            Assert.False(declared.IsInitialized);
            Assert.Equal(0, declared.Count);
            Assert.True(primary.TryGetScalar("hidden", out var hidden));
            Assert.Equal(original, hidden);
            Assert.True(primary.TryGetScalar("i", out var selector));
            Assert.Equal(ShellValue.FromInteger(7), selector);

            Assert.Same(forwarded, caller.AssociativeArrays["items"]);
            Assert.Equal(1, forwarded.Count);
            Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("kept"), out var key));
            Assert.True(forwarded.TryGet(key, out var saved));
            Assert.Equal(original, saved);
        }
        finally { evaluation.Memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("alias")]
    [InlineData("marks")]
    public void ForwardedIndexedPositionsHonorReadonlyAndAttributesOfAReceivingNameref(string? readonlyName)
    {
        var caller = Variables.CreateEmpty();
        var command = Variables.CreateEmpty();
        var saved = ShellValue.FromText("saved");
        var written = ShellValue.FromText("new");
        var position = IndexedArrayIndex.FromUnsigned(7);
        Assert.True(caller.TrySetArrayElement("marks", position, saved));
        caller.SetCaseAttributes("marks", default(Variables.CaseAttributeChange)
            .Include(Variables.BindingAttributes.Uppercase, remove: false));
        Assert.True(caller.TrySetNameref("alias", ShellValue.FromText("marks")));
        if (readonlyName != null)
            caller.SetReadonlyBinding(readonlyName);
        command.SetTemporaryScalar("alias", ShellValue.FromText("temporary"));
        var governor = new MemoryGovernor(64 * 1024);
        var evaluation = new Eval(Parser.Parse(":"), EvaluationDescriptorSetup.Standard,
            publishNextStep: null, onComplete: null, EvaluationOptions.Default, governor, sourceMemory: null);
        try
        {
            var scope = new ScopedEvaluation(evaluation, command, default)
            {
                ExpansionWriteTarget = new ScopedEvaluation.ExpansionBindings(caller, new HashSet<BindingName> { "alias" })
            };
            var location = new WordExpansion.ResolvedVariableReference.Indexed("alias", position);
            Assert.Equal(readonlyName == null, location.TryPublishValue(scope, "alias", written));
            Assert.True(location.TryRead(command, out var visible));
            Assert.Equal(written, visible);
            Assert.True(caller.IndexedArrays["marks"].TryGet(position, out var forwarded));
            Assert.Equal(readonlyName == null ? ShellValue.FromText("NEW") : saved, forwarded);
        }
        finally { evaluation.Memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("raw selector", true)]
    [InlineData("literal referent", true)]
    [InlineData("element referent", false)]
    [InlineData("uninitialized referent", false)]
    [InlineData("circular referent", false)]
    public void RetentionSelectsTheWholePrefixWithoutEvaluatingSelectors(string route, bool retained)
    {
        var caller = Variables.CreateEmpty();
        var saved = ShellValue.FromText("saved");
        var tail = ShellValue.FromText("tail");
        Assert.True(caller.TryAssignArray("x", [saved, tail], ArrayKind.Indexed));
        var prepared = Variables.CreateEmpty();
        var replacement = ShellValue.FromText("temporary");
        Assert.True(prepared.TrySetScalar("x", replacement));
        var spelling = ShellValue.FromBytes(new byte[] { (byte)'x', (byte)'[', 0xff, (byte)']' });
        var literal = BindingName.FromValue(spelling);
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            if (route == "literal referent")
                Assert.True(caller.TrySetResolvedScalar(literal, ShellValue.FromText("opaque"), memory));
            if (route == "circular referent")
                Assert.True(caller.TrySetNameref("next", ShellValue.FromText("link")));
            if (route != "raw selector")
                Assert.True(caller.TrySetNameref("link", route switch
                {
                    "uninitialized referent" => ShellValue.Empty,
                    "circular referent" => ShellValue.FromText("next"),
                    _ => spelling
                }));

            using var bindings = new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "x" },
                suppressTemporaryLookup: false, memory, CancellationToken.None);
            bindings.Retain(route == "raw selector" ? literal : (BindingName)"link", memory, CancellationToken.None);
        }
        finally { memory.Finish(retainVariables: false); }

        var array = caller.IndexedArrays["x"];
        Assert.True(array.TryGet(default, out var first));
        Assert.Equal(retained ? replacement : saved, first);
        Assert.True(array.TryGet(IndexedArrayIndex.FromUnsigned(1), out var second));
        Assert.Equal(tail, second);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void RestagingAnUncommittedOutputReusesAdmission()
    {
        var caller = Variables.CreateEmpty();
        var original = ShellValue.FromText("original");
        Assert.True(caller.TryAssignArray("x", Enumerable.Repeat(original, 512).ToArray(), ArrayKind.Indexed));
        var prepared = Variables.CreateEmpty();
        Assert.True(prepared.TrySetScalar("x", ShellValue.FromText("temporary")));
        var budget = new MemoryGovernor(1024 * 1024);
        var memory = new EvaluationMemory(budget);
        try
        {
            using var bindings = new Variables.CommandBindings(caller, prepared, new HashSet<BindingName> { "x" },
                suppressTemporaryLookup: false, memory, CancellationToken.None);
            var baseline = memory.Workspace.Bytes;
            var selected = bindings.SelectOutputVariables("x", memory, CancellationToken.None);
            Assert.True(memory.Workspace.Bytes - baseline >= selected.EstimatedMemoryBytes);
            Assert.True(selected.TrySetArrayElement("x", default(IndexedArrayIndex), ShellValue.FromText("different")));
            _ = bindings.SelectOutputVariables("x", memory, CancellationToken.None);
            var capacity = memory.Workspace.Bytes;
            for (var i = 0; i < 8; i++)
                Assert.Same(selected, bindings.SelectOutputVariables("x", memory, CancellationToken.None));
            Assert.Equal(capacity, memory.Workspace.Bytes);
            Assert.True(selected.IndexedArrays["x"].TryGet(default, out var restored));
            Assert.Equal(original, restored);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, budget.ReservedBytes);
    }
}
