using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Tests;

public sealed class ArithmeticBindingTests
{
    [Fact]
    public void ZeroIsAValidSelectedValue()
    {
        var binding = new ArithmeticBinding<int>(0, 0);

        Assert.True(binding.TryGetSelection(out var selection, out var error));
        Assert.Equal(0, selection.Target);
        Assert.Equal(0, selection.Value);
        Assert.Null(error);
        Assert.Throws<ArgumentNullException>(() => new ArithmeticBinding<string?>(null, 0));
    }

    [Theory]
    [InlineData(true, "left")]
    [InlineData(true, "right")]
    [InlineData(false, "left")]
    [InlineData(false, "right")]
    public async Task UninitializedBindingCannotSupplyAnAssignmentTargetOrOperand(bool prepared, string uninitialized)
    {
        var source = ShellSource.FromText("left+=right");
        var operand = ArithmeticOperand.FromValue(source.ToValue());
        if (prepared)
        {
            var syntax = new ArithmeticEvaluation.LexicalSyntax(source, null);
            Assert.IsType<ArithmeticEvaluation.NameAssignment.Atomic>(syntax.Prepared.BindingOperation);
            operand = ArithmeticOperand.FromSyntax(source, syntax);
        }
        var operations = new List<string>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => ArithmeticEvaluation.EvaluateAsync<string>(operand, Bind, Write).AsTask());

        Assert.Equal(uninitialized == "left" ? new[] { "left" } : ["left", "right"], operations);

        ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            Assert.Equal(ArithmeticReferenceUse.Read, use);
            var name = reference.Syntax.Name.ToValue().ToUtf8String();
            operations.Add(name);
            return new(name == uninitialized ? default(ArithmeticBinding<string>) : new ArithmeticBinding<string>(name, 0));
        }

        ValueTask<ArithmeticError?> Write(ArithmeticReference reference, string target, long value)
        {
            operations.Add("write");
            return new((ArithmeticError?)null);
        }
    }

    [Theory]
    [InlineData(" value \t", 7, false)]
    [InlineData(" value \t", 7, true)]
    [InlineData("value < 10", 1, false)]
    [InlineData("10 < value", 0, false)]
    [InlineData("value == 7", 1, true)]
    [InlineData("value & 2", 2, false)]
    [InlineData("3 - value", -4, false)]
    public async Task PreparedReadAwaitsOneBindingAndObservesCancellation(string expression, long expected, bool cancel)
    {
        var source = ShellSource.FromText(expression);
        var syntax = new ArithmeticEvaluation.LexicalSyntax(source, null);
        Assert.NotNull(syntax.Prepared.SingleName ?? (syntax.Prepared.BindingOperation as ArithmeticEvaluation.NameBinary)?.Name);
        using var cancellation = new CancellationTokenSource();
        var selected = new TaskCompletionSource<ArithmeticBinding<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;

        var pending = ArithmeticEvaluation.EvaluateAsync<string>(ArithmeticOperand.FromSyntax(source, syntax),
            (reference, use) =>
            {
                Assert.Equal("value", reference.Syntax.Name.ToValue().ToUtf8String());
                Assert.Equal(ArithmeticReferenceUse.Read, use);
                reads++;
                return new ValueTask<ArithmeticBinding<string>>(selected.Task);
            }, static (_, _, _) => throw new InvalidOperationException("Unexpected write"), null, cancellation.Token).AsTask();

        Assert.False(pending.IsCompleted);
        if (cancel)
            cancellation.Cancel();
        selected.SetResult(new ArithmeticBinding<string>("value", 7));

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else
            Assert.Equal(new ArithmeticResult(expected, null), await pending);
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData("value++", 7, 8, false)]
    [InlineData("++value", 8, 8, false)]
    [InlineData("value--", 7, 6, false)]
    [InlineData("--value", 6, 6, false)]
    [InlineData("value++", 7, 8, true)]
    public async Task PreparedUpdateAwaitsTheSelectedWrite(string expression, long expected, long assigned, bool cancel)
    {
        var source = ShellSource.FromText(expression);
        var syntax = new ArithmeticEvaluation.LexicalSyntax(source, null);
        Assert.IsType<ArithmeticEvaluation.NameUpdate>(syntax.Prepared.BindingOperation);
        using var cancellation = new CancellationTokenSource();
        var written = new TaskCompletionSource<ArithmeticError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;

        var pending = ArithmeticEvaluation.EvaluateAsync<string>(ArithmeticOperand.FromSyntax(source, syntax),
            (reference, use) =>
            {
                Assert.Equal("value", reference.Syntax.Name.ToValue().ToUtf8String());
                Assert.Equal(ArithmeticReferenceUse.Read, use);
                return ValueTask.FromResult(new ArithmeticBinding<string>("selected", 7));
            }, (_, target, value) =>
            {
                Assert.Equal("selected", target);
                Assert.Equal(assigned, value);
                writes++;
                return new ValueTask<ArithmeticError?>(written.Task);
            }, null, cancellation.Token).AsTask();

        Assert.False(pending.IsCompleted);
        if (cancel)
            cancellation.Cancel();
        written.SetResult(null);

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else
            Assert.Equal(new ArithmeticResult(expected, null), await pending);
        Assert.Equal(1, writes);
    }

    [Fact]
    public async Task FrameAdmissionRefusesGroupedWorkBeforeSelectingTheBinding()
    {
        var governor = new MemoryGovernor(8192);
        using var owner = governor.CreateScope();
        using var workspace = new MemoryCapacity(owner, 0);
        using var retained = owner.Reserve(4096);
        var flat = FrameOperand(grouped: false);
        var grouped = FrameOperand(grouped: true);
        Assert.Equal(flat.Value.Bytes.Length, grouped.Value.Bytes.Length);

        var binds = 0;
        await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => EvaluateAsync(grouped));
        Assert.Equal(0, binds);
        Assert.Equal(4096, governor.ReservedBytes);

        Assert.Equal(new ArithmeticResult(7, null), await EvaluateAsync(flat));
        Assert.Equal(1, binds);
        Assert.Equal(4096, governor.ReservedBytes);

        Task<ArithmeticResult> EvaluateAsync(ArithmeticOperand operand) => ArithmeticEvaluation.EvaluateAsync<string>(
            operand, (_, _) =>
            {
                binds++;
                return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>("value", 7));
            }, static (_, _, _) => throw new InvalidOperationException("Unexpected write"), workspace, CancellationToken.None).AsTask();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FramesRemainAdmittedUntilBindingSettles(bool cancel)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        using var workspace = new MemoryCapacity(owner, 0);
        using var retained = owner.Reserve(4096);
        using var cancellation = new CancellationTokenSource();
        var selected = new TaskCompletionSource<ArithmeticBinding<string>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = ArithmeticEvaluation.EvaluateAsync<string>(FrameOperand(grouped: true),
            (_, _) => new ValueTask<ArithmeticBinding<string>>(selected.Task),
            static (_, _, _) => throw new InvalidOperationException("Unexpected write"), workspace, cancellation.Token).AsTask();
        var charged = governor.ReservedBytes;
        if (cancel)
            cancellation.Cancel();
        var held = governor.ReservedBytes;
        selected.SetResult(new ArithmeticBinding<string>("value", 7));

        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else
            Assert.Equal(new ArithmeticResult(7, null), await pending);
        Assert.True(charged > 4096);
        Assert.Equal(charged, held);
        Assert.Equal(4096, governor.ReservedBytes);
    }

    private static ArithmeticOperand FrameOperand(bool grouped)
    {
        const int width = 64;
        var text = grouped ? new string('(', width) + "value" + new string(')', width)
            : string.Concat(Enumerable.Repeat("0+", width)) + "value";
        var source = ShellSource.FromText(text);
        return ArithmeticOperand.FromSyntax(source, new ArithmeticEvaluation.LexicalSyntax(source, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Binding_ResumesAtMaximumNestingDepth(bool prepared)
    {
        var depth = ShellSourceCursor.MaximumNestedExpansionDepth;
        var expression = new string('(', depth) + "value" + new string(')', depth);
        var selected = new TaskCompletionSource<ArithmeticBinding<string>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var source = ShellSource.FromText(expression);
        var operand = prepared ? ArithmeticOperand.FromSyntax(source, new ArithmeticEvaluation.LexicalSyntax(source, null))
            : ArithmeticOperand.FromValue(source.ToValue());
        var pending = ArithmeticEvaluation.EvaluateAsync<string>(
            operand, Bind,
            (_, _, _) => throw new InvalidOperationException("Unexpected write")).AsTask();

        Assert.False(pending.IsCompleted);
        selected.SetResult(new ArithmeticBinding<string>("value", 7));
        Assert.Equal(new ArithmeticResult(7, null), await pending.WaitAsync(TimeSpan.FromSeconds(5)));

        ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            Assert.Equal("value", reference.Syntax.Name.ToValue().ToUtf8String());
            Assert.Equal(ArithmeticReferenceUse.Read, use);
            return new ValueTask<ArithmeticBinding<string>>(selected.Task);
        }
    }

    [Fact]
    public async Task Assignment_SelectsTargetAfterRightHandEffects()
    {
        var operations = new List<string>();

        var result = await ArithmeticEvaluation.EvaluateAsync<string>(
            ArithmeticOperand.FromValue(ShellValue.FromText("left=(right=1,7)")), Bind, Write);

        Assert.Equal(new ArithmeticResult(7, null), result);
        Assert.Equal(["bind:right:Assign", "write:right:1", "bind:left:Assign", "write:left:7"], operations);

        ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            operations.Add($"bind:{reference.Syntax.Name.ToValue().ToUtf8String()}:{use}");
            return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>(reference.Syntax.Name.ToValue().ToUtf8String(), 0));
        }

        ValueTask<ArithmeticError?> Write(ArithmeticReference reference, string target, long value)
        {
            operations.Add($"write:{target}:{value}");
            return ValueTask.FromResult<ArithmeticError?>(null);
        }
    }

    [Fact]
    public async Task CompoundAssignment_AwaitsReadAndRetainsItsSelectedTarget()
    {
        var selected = new TaskCompletionSource<ArithmeticBinding<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = new List<KeyValuePair<string, long>>();
        var leftBindings = 0;
        var pending = ArithmeticEvaluation.EvaluateAsync<string>(
            ArithmeticOperand.FromValue(ShellValue.FromText("left+=(right=1,7)")), Bind, Write).AsTask();

        Assert.False(pending.IsCompleted);
        Assert.Empty(writes);
        selected.SetResult(new ArithmeticBinding<string>("selected-left", 10));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new ArithmeticResult(17, null), result);
        Assert.Equal(1, leftBindings);
        Assert.Equal([KeyValuePair.Create("right", 1L), KeyValuePair.Create("selected-left", 17L)], writes);

        ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            if (reference.Syntax.Name.ToValue().ToUtf8String() == "left")
            {
                Assert.Equal(ArithmeticReferenceUse.Read, use);
                leftBindings++;
                return new ValueTask<ArithmeticBinding<string>>(selected.Task);
            }
            Assert.Equal(ArithmeticReferenceUse.Assign, use);
            return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>(reference.Syntax.Name.ToValue().ToUtf8String(), 0));
        }

        ValueTask<ArithmeticError?> Write(ArithmeticReference reference, string target, long value)
        {
            writes.Add(KeyValuePair.Create(target, value));
            return ValueTask.FromResult<ArithmeticError?>(null);
        }
    }

    [Fact]
    public async Task Assignment_AwaitsPublicationBeforeReadingAgain()
    {
        var published = new TaskCompletionSource<ArithmeticError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var stored = 0L;
        var pending = ArithmeticEvaluation.EvaluateAsync<string>(
            ArithmeticOperand.FromValue(ShellValue.FromText("value=2,value+1")), Bind, Write).AsTask();

        Assert.False(pending.IsCompleted);
        Assert.Equal(0, reads);
        stored = 2;
        published.SetResult(null);
        Assert.Equal(new ArithmeticResult(3, null), await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, reads);

        ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            if (use == ArithmeticReferenceUse.Read)
                reads++;
            return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>(reference.Syntax.Name.ToValue().ToUtf8String(), stored));
        }

        ValueTask<ArithmeticError?> Write(ArithmeticReference reference, string target, long value)
        {
            Assert.Equal("value", target);
            Assert.Equal(2, value);
            return new ValueTask<ArithmeticError?>(published.Task);
        }
    }

    [Fact]
    public async Task PostfixFrameWaitsForPublicationBeforeReusingItsReadState()
    {
        var published = new TaskCompletionSource<ArithmeticError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new List<string>();
        var stored = 7L;
        var operand = ArithmeticOperand.FromValue(ShellValue.FromText("value++,value+other++"));
        var pending = ArithmeticEvaluation.EvaluateAsync<string>(operand, Bind, Write).AsTask();

        Assert.False(pending.IsCompleted);
        Assert.Equal(["read:value", "write:value:8"], operations);
        stored = 8;
        published.SetResult(null);

        Assert.Equal(new ArithmeticResult(11, null), await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["read:value", "write:value:8", "read:value", "read:other", "write:other:4"], operations);

        ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            Assert.Equal(ArithmeticReferenceUse.Read, use);
            var name = reference.Syntax.Name.ToValue().ToUtf8String();
            operations.Add($"read:{name}");
            return ValueTask.FromResult<ArithmeticBinding<string>>(
                new ArithmeticBinding<string>(name, name == "value" ? stored : 3));
        }

        ValueTask<ArithmeticError?> Write(ArithmeticReference reference, string target, long value)
        {
            Assert.Equal(reference.Syntax.Name.ToValue().ToUtf8String(), target);
            operations.Add($"write:{target}:{value}");
            return target == "value" ? new ValueTask<ArithmeticError?>(published.Task) : ValueTask.FromResult<ArithmeticError?>(null);
        }
    }

    [Fact]
    public async Task BindingFailure_StopsBeforeRightHandEffects()
    {
        var failure = new ArithmeticError(ArithmeticErrorKind.InvalidTarget, ShellValue.FromText("left"));
        var result = await ArithmeticEvaluation.EvaluateAsync<string>(
            ArithmeticOperand.FromValue(ShellValue.FromText("left+=(right=1)")), Bind,
            (_, _, _) => throw new InvalidOperationException("Unexpected write"));

        Assert.Equal(new ArithmeticResult(0, failure), result);

        ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            Assert.Equal("left", reference.Syntax.Name.ToValue().ToUtf8String());
            return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>(failure));
        }
    }

    [Fact]
    public async Task UnselectedOperand_DoesNotBindOrWrite()
    {
        var result = await ArithmeticEvaluation.EvaluateAsync<string>(
            ArithmeticOperand.FromValue(ShellValue.FromText("1 || left++")),
            (_, _) => throw new InvalidOperationException("Unselected binding"),
            (_, _, _) => throw new InvalidOperationException("Unselected write"));

        Assert.Equal(new ArithmeticResult(1, null), result);
    }

    [Fact]
    public async Task AssignmentFailure_AwaitsPublicationAndSkipsLaterBindings()
    {
        var published = new TaskCompletionSource<ArithmeticError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new ArithmeticError(ArithmeticErrorKind.ReadonlyVariable, ShellValue.FromText("target"));
        var pending = ArithmeticEvaluation.EvaluateAsync<string>(
            ArithmeticOperand.FromValue(ShellValue.FromText("target=1,later")), Bind,
            (_, _, _) => new ValueTask<ArithmeticError?>(published.Task)).AsTask();

        Assert.False(pending.IsCompleted);
        published.SetResult(failure);

        Assert.Equal(new ArithmeticResult(0, failure), await pending.WaitAsync(TimeSpan.FromSeconds(5)));

        ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            Assert.Equal("target", reference.Syntax.Name.ToValue().ToUtf8String());
            Assert.Equal(ArithmeticReferenceUse.Assign, use);
            return ValueTask.FromResult<ArithmeticBinding<string>>(
                new ArithmeticBinding<string>(reference.Syntax.Name.ToValue().ToUtf8String(), 0));
        }
    }
}
