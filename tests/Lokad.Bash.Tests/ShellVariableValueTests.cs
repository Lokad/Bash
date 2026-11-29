using System;
using System.Globalization;
using System.Linq;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Tests;

[Collection(CollectionName)]
public sealed class ShellVariableValueTests
{
    private const string CollectionName = "Shell variable value regressions";

    [Fact]
    public void IndexedArrayIndex_ValidatesNonNegativeDecimalPositions()
    {
        Assert.False(IndexedArrayIndex.TryCreate(-1, out _));
        Assert.True(IndexedArrayIndex.TryParse(ShellValue.FromText(long.MaxValue.ToString(CultureInfo.InvariantCulture)).Bytes.Span, out var maximum));
        Assert.Equal(long.MaxValue, maximum.Value);
        Assert.False(IndexedArrayIndex.TryParse("+1"u8, out _));
        Assert.False(IndexedArrayIndex.TryParse(" 1"u8, out _));
    }

    [Fact]
    public void AssociativeArrayKey_RejectsEmptyKeys()
    {
        Assert.False(AssociativeArrayKey.TryCreate(ShellValue.Empty, out _));
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("key"), out var key));
        Assert.Equal(ShellValue.FromText("key"), key.Value);
    }

    [Fact]
    public void CompatibilityViews_AreDenseAndOrdinal()
    {
        Assert.True(IndexedArrayIndex.TryCreate(10, out var ten));
        Assert.True(IndexedArrayIndex.TryCreate(2, out var two));
        var indexed = new IndexedArray(isInitialized: false);
        indexed.Set(ten, ShellValue.FromText("ten"));
        indexed.Set(two, ShellValue.FromText("two"));

        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("z"), out var z));
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("a"), out var a));
        var associative = new AssociativeArray(isInitialized: false);
        associative.Set(z, ShellValue.FromText("last"));
        associative.Set(a, ShellValue.FromText("first"));

        var dense = indexed.CaptureDenseValues();
        var map = associative.CaptureValues();
        Assert.Equal(11, dense.Count);
        Assert.Equal(ShellValue.FromText("two"), dense[2]);
        Assert.Equal(ShellValue.FromText("ten"), dense[10]);
        Assert.Equal([ShellValue.FromText("a"), ShellValue.FromText("z")], map.Keys);
        Assert.Equal([ShellValue.FromText("first"), ShellValue.FromText("last")], map.Values);
    }

    [Fact]
    public void ProjectedIndexedSnapshotUsesItsKnownSizeAndIsDetached()
    {
        var backing = Enumerable.Range(1, 65).Select(static value => ShellValue.FromInteger(value)).ToArray();
        var array = new IndexedArray(backing);

        var snapshot = array.CaptureDenseValues();

        Assert.Equal(backing, snapshot);
        Assert.Equal(backing.Length, snapshot.Capacity);
        snapshot.Clear();
        Assert.Equal(backing, array.CaptureDenseValues());
    }

    [Fact]
    public void PublicIndexedSnapshotPreservesHolesAndByteValuesAcrossEdits()
    {
        var variables = Variables.CreateEmpty();
        var value = ShellValue.FromByte(0xff);
        var position = ShellValue.FromText("4095");
        Assert.True(variables.TrySetArrayElement("items", position, value, ArrayKind.Indexed));

        Assert.True(variables.TryGetArray("items", out var array));
        var snapshot = Assert.IsType<List<ShellValue>>(array.Indexed);
        Assert.Equal(4096, snapshot.Count);
        Assert.All(snapshot.Take(4095), item => Assert.Equal(ShellValue.Empty, item));
        Assert.Equal(value, snapshot[4095]);

        snapshot[0] = ShellValue.FromText("changed");
        Assert.True(variables.TrySetArrayElement("items", position, ShellValue.FromText("next"), ArrayKind.Indexed));
        Assert.True(variables.TryGetArray("items", out var next));
        var current = Assert.IsType<List<ShellValue>>(next.Indexed);
        Assert.Equal(ShellValue.Empty, current[0]);
        Assert.Equal(ShellValue.FromText("next"), current[4095]);
        Assert.Equal(value, snapshot[4095]);
    }

    [Fact]
    public void IndexedNullEntriesPreservePresenceAcrossCloningAndReplacement()
    {
        Assert.True(IndexedArrayIndex.TryCreate(7, out var seven));
        Assert.True(IndexedArrayIndex.TryCreate(12, out var twelve));
        var array = new IndexedArray(isInitialized: false);
        array.Set(seven, null);
        array.Set(twelve, ShellValue.FromText("kept"));
        var clone = array.Clone();

        Assert.Equal(2, clone.Count);
        Assert.Equal(12, clone.MaxIndex);
        Assert.Equal(new[] { ShellValue.FromText("7"), ShellValue.FromText("12") }, clone.PresentKeys);
        Assert.Equal(new ShellValue?[] { null, ShellValue.FromText("kept") }, clone.Entries.Select(entry => entry.Value));
        Assert.False(clone.TryGet(seven, out _));
        Assert.Equal(ShellValue.Empty, clone.CaptureDenseValues()[7]);
        var retained = clone.EstimatedMemoryBytes;
        clone.Set(seven, ShellValue.Empty);
        Assert.True(clone.TryGet(seven, out var assigned));
        Assert.Equal(ShellValue.Empty, assigned);
        Assert.Equal(retained, clone.EstimatedMemoryBytes);
        Assert.False(array.TryGet(seven, out _));
        clone.Remove(twelve);
        Assert.Equal(7, clone.MaxIndex);
        clone.Remove(seven);
        Assert.Empty(clone.PresentKeys);
        Assert.Null(clone.MaxIndex);
        Assert.Equal(2, array.Count);
    }

    [Fact]
    public void AssociativeNullEntriesPreservePresenceAcrossCloningAndReplacement()
    {
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("key"), out var key));
        var array = new AssociativeArray(isInitialized: false);
        array.Set(key, null);
        var clone = array.Clone();

        Assert.Equal(1, clone.Count);
        Assert.Equal(new[] { key.Value }, clone.PresentKeys);
        Assert.Null(Assert.Single(clone.Entries).Value);
        Assert.False(clone.TryGet(key, out _));
        Assert.Equal(ShellValue.Empty, clone.CaptureValues()[key.Value]);
        var retained = clone.EstimatedMemoryBytes;
        clone.Set(key, ShellValue.Empty);
        Assert.True(clone.TryGet(key, out var assigned));
        Assert.Equal(ShellValue.Empty, assigned);
        Assert.Equal(retained, clone.EstimatedMemoryBytes);
        Assert.False(array.TryGet(key, out _));
        clone.Remove(key);
        Assert.Equal(0, clone.Count);
        Assert.Empty(clone.Entries);
        Assert.Equal(1, array.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AssociativeRangesFollowByteOrderThroughUpdatesAndRemovals(bool reverse)
    {
        var array = new AssociativeArray(isInitialized: false);
        var expected = new SortedDictionary<ShellValue, ShellValue?>(ShellValue.ByteOrder);
        var keys = Enumerable.Range(1, 192).Select(index =>
        {
            Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromBytes(new[] { (byte)index }), out var key));
            return key;
        }).ToArray();
        if (reverse)
            Array.Reverse(keys);

        foreach (var key in keys)
            Set(key, key.Value);
        var clone = array.Clone();
        var cloneEntries = expected.ToArray();
        var random = new Random(112);
        for (var step = 0; step < 1200; step++)
        {
            var key = keys[random.Next(keys.Length)];
            if (step % 4 == 0)
                Set(key, null);
            else if (step % 4 == 1)
                Set(key, ShellValue.Empty);
            else if (step % 4 == 2)
                Set(key, ShellValue.FromText("replacement"));
            else
            {
                array.Remove(key);
                expected.Remove(key.Value);
            }

            var first = random.Next(expected.Count + 1);
            var count = random.Next(6);
            Assert.Equal(expected.Values.Skip(first).Take(count).Select(value => value.GetValueOrDefault()),
                array.ValuesFrom(first, count));
            Assert.Equal(expected.Count, array.Count);
            var assigned = expected.TryGetValue(key.Value, out var stored) && stored.HasValue;
            Assert.Equal(assigned, array.TryGet(key, out var actual));
            Assert.Equal(stored.GetValueOrDefault(), actual);
        }

        Assert.Equal(expected.ToArray(), array.Entries);
        Assert.Equal(cloneEntries, clone.Entries);
        foreach (var key in keys)
            array.Remove(key);
        Assert.True(array.IsInitialized);
        Assert.Equal(0, array.EstimatedMemoryBytes);
        Assert.Empty(array.ValuesFrom(0, int.MaxValue));

        void Set(AssociativeArrayKey key, ShellValue? value)
        {
            array.Set(key, value);
            expected[key.Value] = value;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void SingleEntryAssociativeRangeSeeksWhenEnumerated(int count)
    {
        var array = new AssociativeArray(isInitialized: false);
        foreach (var text in new[] { "c", "a", "d", "b" })
        {
            var value = ShellValue.FromText(text);
            Assert.True(AssociativeArrayKey.TryCreate(value, out var key));
            array.Set(key, value);
        }
        var range = array.ValuesFrom(2, count);
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("a"), out var removed));
        array.Remove(removed);

        Assert.Equal(ShellValue.FromText("d"), Assert.Single(range));
        Assert.Empty(array.ValuesFrom(3, count));
    }

    [Fact]
    public void AssociativeRefusedInsertionAndReplacementKeepExistingEntries()
    {
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("a"), out var a));
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("b"), out var b));
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("c"), out var c));
        var array = new AssociativeArray(isInitialized: false);
        array.Set(a, a.Value);
        array.Set(c, c.Value);
        var before = array.EstimatedMemoryBytes;
        var budget = new MemoryGovernor(0);
        using var owner = budget.CreateScope();
        var memory = new EvaluationMemory(owner);

        Assert.Throws<MemoryBudgetExceededException>(() => array.Set(b, b.Value, memory));
        Assert.Throws<MemoryBudgetExceededException>(() => array.Set(a, ShellValue.FromText("longer"), memory));

        Assert.Equal(new[] { a.Value, c.Value }, array.ValuesFrom(0, 2));
        Assert.Equal(before, array.EstimatedMemoryBytes);
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void RefusedIndexedRecreationKeepsThePreviousBinding()
    {
        var variables = Variables.CreateEmpty();
        BindingName name = "destination";
        var previous = IndexedArray.FromSequential([ShellValue.FromText("before"), ShellValue.FromText("retain")]);
        Assert.True(variables.TryAssignResolvedIndexedArray(name, previous));
        var budget = new MemoryGovernor(512);
        var replacement = ShellValue.FromText(new string('x', 1024));
        using (var owner = budget.CreateScope())
        {
            var memory = new EvaluationMemory(owner);
            Assert.Throws<MemoryBudgetExceededException>(() =>
                variables.TryRecreateResolvedIndexedElement(name, default, replacement, memory));
            Assert.Same(previous, variables.IndexedArrays[name]);
        }
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void Clone_PreservesSparseArrayOwnership()
    {
        Assert.True(IndexedArrayIndex.TryCreate(2, out var index));
        Assert.True(AssociativeArrayKey.TryCreate(ShellValue.FromText("key"), out var key));
        var indexed = new IndexedArray(isInitialized: false);
        var associative = new AssociativeArray(isInitialized: false);
        indexed.Set(index, ShellValue.FromText("before"));
        associative.Set(key, ShellValue.FromText("before"));

        var indexedClone = indexed.Clone();
        var associativeClone = associative.Clone();
        indexedClone.Set(index, ShellValue.FromText("after"));
        associativeClone.Set(key, ShellValue.FromText("after"));

        Assert.True(indexed.TryGet(index, out var indexedValue));
        Assert.True(associative.TryGet(key, out var associativeValue));
        Assert.Equal(ShellValue.FromText("before"), indexedValue);
        Assert.Equal(ShellValue.FromText("before"), associativeValue);
    }

    [Fact]
    public void SparseMaximumIndexCloneDoesNotMaterializeHoles()
    {
        Assert.True(IndexedArrayIndex.TryCreate(long.MaxValue, out var index));
        var array = new IndexedArray(isInitialized: false);
        array.Set(index, ShellValue.FromText("edge"));

        _ = array.Clone();
        var allocated = MeasureAllocation(() =>
        {
            var clone = array.Clone();
            Assert.Equal(long.MaxValue, clone.MaxIndex);
            Assert.True(IndexedArrayIndex.TryCreate(0, out var zero));
            Assert.False(clone.TryGet(zero, out _));
            Assert.True(clone.TryGet(index, out var value));
            Assert.Equal(ShellValue.FromText("edge"), value);
        });

        Assert.True(
            allocated < 256 * 1024,
            $"Cloning one high-index element allocated {allocated:N0} bytes; holes must remain absent.");
    }

    [Fact]
    public void SequentialIndexedArrayUsesLinearStorage()
    {
        const int Count = 20_000;
        var values = Enumerable.Repeat(ShellValue.FromText("value"), Count).ToArray();

        _ = IndexedArray.FromSequential(values);
        var allocated = MeasureAllocation(() =>
        {
            var array = IndexedArray.FromSequential(values);
            Assert.Equal(Count, array.CaptureDenseValues().Count);
        });

        Assert.True(
            allocated < 8 * 1024 * 1024,
            $"Storing {Count:N0} sequential elements allocated {allocated:N0} bytes.");
    }

    [Fact]
    public void Variables_HighIndexedElementUsesSparseStorage()
    {
        var variables = Variables.CreateEmpty();
        var indexText = long.MaxValue.ToString(CultureInfo.InvariantCulture);
        _ = variables.TrySetArrayElement("warmup", ShellValue.FromText("1"), ShellValue.FromText("value"), ArrayKind.Indexed);

        var allocated = MeasureAllocation(() =>
        {
            Assert.True(variables.TrySetArrayElement("sparse", ShellValue.FromText(indexText), ShellValue.FromText("edge"), ArrayKind.Indexed));
            var clone = variables.Clone();
            var array = clone.IndexedArrays["sparse"];
            Assert.Single(array.PresentValues);
            Assert.Equal(long.MaxValue, array.MaxIndex);
            Assert.True(IndexedArrayIndex.TryParse(ShellValue.FromText(indexText).Bytes.Span, out var index));
            Assert.True(IndexedArrayIndex.TryCreate(0, out var zero));
            Assert.False(array.TryGet(zero, out _));
            Assert.True(array.TryGet(index, out var value));
            Assert.Equal(ShellValue.FromText("edge"), value);
        });

        Assert.True(
            allocated < 256 * 1024,
            $"Setting and cloning one high-index variable allocated {allocated:N0} bytes.");
    }

    [Theory]
    [InlineData("source", false)]
    [InlineData("middle", true)]
    [InlineData("target", false)]
    public void WholeArrayWriteChecksReadonlyAtTheSourceAndResolvedBinding(string readonlyName, bool writable)
    {
        var variables = Variables.CreateEmpty();
        var original = ShellValue.FromText("original");
        var replacement = ShellValue.FromText("replacement");
        Assert.True(variables.TryAssignArray("target", [original], ArrayKind.Indexed));
        Assert.True(variables.TrySetNameref("middle", ShellValue.FromText("target")));
        Assert.True(variables.TrySetNameref("source", ShellValue.FromText("middle")));
        variables.SetReadonlyBinding(readonlyName);

        Assert.Equal(writable, variables.TryAssignArray("source", [replacement], ArrayKind.Indexed));
        Assert.True(variables.IndexedArrays["target"].TryGet(default, out var stored));
        Assert.Equal(writable ? replacement : original, stored);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScalarWriteChecksReadonlyOnTheReachedLiteralSelectorName(bool readOnly)
    {
        var variables = Variables.CreateEmpty();
        var spelling = ShellValue.FromBytes(new byte[] { (byte)'a', (byte)'[', 0xff, (byte)']' });
        var literal = BindingName.FromValue(spelling);
        var original = ShellValue.FromText("original");
        var replacement = ShellValue.FromBytes(new byte[] { 0xfe, (byte)'v' });
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            Assert.True(variables.TrySetResolvedScalar(literal, original, memory));
            Assert.True(variables.TrySetNameref("source", spelling));
            if (readOnly)
                variables.SetReadonlyBinding(literal);

            Assert.Equal(!readOnly, variables.TrySetScalar("source", replacement));
            Assert.True(variables.TryGetScalar(literal, out var stored));
            Assert.Equal(readOnly ? original : replacement, stored);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WritableNameResolutionDistinguishesAnUnsetNamerefFromAnAliasToIt(bool readOnly)
    {
        var variables = Variables.CreateEmpty();
        var replacement = ShellValue.FromText("target");
        Assert.True(variables.TrySetNameref("unset", ShellValue.Empty));
        Assert.True(variables.TrySetNameref("alias", ShellValue.FromText("unset")));
        if (readOnly)
            variables.SetReadonlyBinding("unset");

        Assert.False(variables.TrySetScalar("alias", replacement));
        Assert.Equal(!readOnly, variables.TrySetScalar("unset", replacement));
        Assert.True(variables.TryGetNameref("unset", out var target));
        Assert.Equal(readOnly ? ShellValue.Empty : replacement, target);
    }

    [Fact]
    public void AutomaticArrayKeyPromotesAScalarUsingTheParsedPosition()
    {
        var variables = Variables.CreateEmpty();
        var original = ShellValue.FromText("original");
        var replacement = ShellValue.FromText("replacement");
        Assert.True(variables.TrySetScalar("target", original));
        Assert.True(variables.TrySetNameref("alias", ShellValue.FromText("target")));
        var reference = VariableReference.ForElement("alias", ShellSource.FromText("0007"));

        Assert.True(variables.TryApplyAssignment(reference, replacement, memory: null));
        var array = variables.IndexedArrays["target"];
        Assert.True(array.TryGet(default, out var zero));
        Assert.Equal(original, zero);
        Assert.True(array.TryGet(IndexedArrayIndex.FromUnsigned(7), out var stored));
        Assert.Equal(replacement, stored);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed, false)]
    [InlineData(ArrayKind.Associative, true)]
    public void AutomaticArrayKeyKeepsTheExistingKindForNonDecimalBytes(ArrayKind kind, bool accepted)
    {
        var variables = Variables.CreateEmpty();
        var original = ShellValue.FromText("original");
        var key = ShellValue.FromBytes(new byte[] { 0xff });
        var replacement = ShellValue.FromBytes(new byte[] { 0xfe });
        var sentinel = ShellValue.FromText("0");
        Assert.True(variables.TrySetArrayElement("target", sentinel, original, kind));
        var reference = VariableReference.ForElement("target", ShellSource.FromBytes(key.Bytes));

        Assert.Equal(accepted, variables.TryApplyAssignment(reference, replacement, memory: null));
        Assert.Equal(kind, variables.GetArrayMetadata("target")?.Kind);
        Assert.True(variables.TryGetExpansionValue("target", out var stored));
        Assert.Equal(original, stored);
        if (accepted)
        {
            Assert.True(AssociativeArrayKey.TryCreate(key, out var byteKey));
            Assert.True(variables.AssociativeArrays["target"].TryGet(byteKey, out var bytes));
            Assert.Equal(replacement, bytes);
        }
    }

    [Fact]
    public void EmptyAutomaticArrayKeyLeavesAnExistingScalarInPlace()
    {
        var variables = Variables.CreateEmpty();
        var original = ShellValue.FromText("original");
        Assert.True(variables.TrySetScalar("target", original));

        var reference = VariableReference.ForElement("target", ShellSource.Empty);
        Assert.False(variables.TryApplyAssignment(reference, ShellValue.FromText("replacement"), memory: null));
        Assert.Null(variables.GetArrayMetadata("target"));
        Assert.True(variables.TryGetScalar("target", out var stored));
        Assert.Equal(original, stored);
    }

    [Theory]
    [InlineData(ArrayKind.Indexed)]
    [InlineData(ArrayKind.Associative)]
    public void NamedOutputThroughANamerefUpdatesOnlyElementZero(ArrayKind kind)
    {
        var variables = Variables.CreateEmpty();
        var zero = ShellValue.FromText("0");
        var other = ShellValue.FromText("7");
        var original = ShellValue.FromText("original");
        var replacement = ShellValue.FromText("replacement");
        Assert.True(variables.TrySetArrayElement("target", zero, original, kind));
        Assert.True(variables.TrySetArrayElement("target", other, original, kind));
        Assert.True(variables.TrySetNameref("middle", ShellValue.FromText("target")));
        Assert.True(variables.TrySetNameref("source", ShellValue.FromText("middle")));
        variables.SetReadonlyBinding("middle");
        var reference = VariableReference.ForName("source");

        Assert.True(variables.TryApplyAssignment(reference, replacement, memory: null));
        variables.SetReadonlyBinding("target");
        Assert.False(variables.TryApplyAssignment(reference, original, memory: null));
        Assert.Equal(kind, variables.GetArrayMetadata("target")?.Kind);
        Assert.True(variables.TryGetExpansionValue("target", out var stored));
        Assert.Equal(replacement, stored);
        if (kind == ArrayKind.Indexed)
        {
            Assert.True(variables.IndexedArrays["target"].TryGet(IndexedArrayIndex.FromUnsigned(7), out var preserved));
            Assert.Equal(original, preserved);
        }
        else
        {
            Assert.True(AssociativeArrayKey.TryCreate(other, out var key));
            Assert.True(variables.AssociativeArrays["target"].TryGet(key, out var preserved));
            Assert.Equal(original, preserved);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NamedOutputAcceptsASelectedByteValuedLiteralName(bool readOnly)
    {
        var variables = Variables.CreateEmpty();
        var spelling = ShellValue.FromBytes(new byte[] { (byte)'a', (byte)'[', 0xff, (byte)']' });
        var literal = BindingName.FromValue(spelling);
        var original = ShellValue.FromText("original");
        var replacement = ShellValue.FromBytes(new byte[] { 0xfe, (byte)'v' });
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            Assert.True(variables.TrySetResolvedScalar(literal, original, memory));
            if (readOnly)
                variables.SetReadonlyBinding(literal);

            Assert.Equal(!readOnly, variables.TryApplyAssignment(VariableReference.ForName(literal), replacement, memory));
            Assert.True(variables.TryGetScalar(literal, out var stored));
            Assert.Equal(readOnly ? original : replacement, stored);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("target", true)]
    [InlineData("", false)]
    [InlineData("bad name", false)]
    public void NamedOutputInitializesOnlyTheDirectUnsetNameref(string text, bool accepted)
    {
        var variables = Variables.CreateEmpty();
        var value = ShellValue.FromText(text);
        Assert.True(variables.TrySetNameref("unset", ShellValue.Empty));
        Assert.True(variables.TrySetNameref("alias", ShellValue.FromText("unset")));
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            Assert.False(variables.TryApplyAssignment(VariableReference.ForName("alias"), ShellValue.FromText("target"), memory));
            Assert.Equal(0, governor.ReservedBytes);
            Assert.Equal(accepted, variables.TryApplyAssignment(VariableReference.ForName("unset"), value, memory));
            Assert.True(variables.TryGetNameref("unset", out var stored));
            Assert.Equal(accepted ? value : ShellValue.Empty, stored);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void NamedOutputRetainsAnInvalidNamerefSpelling()
    {
        var variables = Variables.CreateEmpty();
        var spelling = ShellValue.FromText("bad name");
        var governor = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(governor);
        try
        {
            variables.PublishNamerefPrefix("source", spelling, memory);
            Assert.True(variables.TryGetInvalidNameref("source", out var invalid));
            Assert.Equal(spelling, invalid);
            Assert.False(variables.TryApplyAssignment(VariableReference.ForName("source"), ShellValue.FromText("target"), memory));
            Assert.True(variables.TryGetInvalidNameref("source", out var stored));
            Assert.Equal(spelling, stored);
        }
        finally { memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);
    }

    private static long MeasureAllocation(Action action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}

[CollectionDefinition("Shell variable value regressions", DisableParallelization = true)]
public sealed class ShellVariableValueTestCollection;
