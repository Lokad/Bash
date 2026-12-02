using Lokad.Bash.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class ArithmeticWorkQueueTests
{
    [Fact]
    public async Task SynchronousRootsReuseThePumpWithoutAllocating()
    {
        var work = new ArithmeticWorkQueue();
        Func<ValueTask<long?>> evaluate = static () => ValueTask.FromResult<long?>(17);

        Assert.Equal(17, await work.RunAsync(evaluate));
        AllocationAssert.SustainedReuse(() => work.RunAsync(evaluate).GetAwaiter().GetResult(),
            iterations: 64, maximumBytes: 0);
    }

    [Fact]
    public async Task ResumedRootCanQueueItsFirstNestedOperand()
    {
        var work = new ArithmeticWorkQueue();
        var releaseRoot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = work.RunAsync(async () =>
        {
            await releaseRoot.Task;
            return await work.Enqueue(() => ValueTask.FromResult<long?>(17));
        }).AsTask();

        Assert.False(pending.IsCompleted);
        releaseRoot.SetResult();

        Assert.Equal(17, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedEvaluation_PropagatesDeferredFailureAndAllowsTheNextOperand(bool canceled)
    {
        var work = new ArithmeticWorkQueue();
        var selected = new TaskCompletionSource<long?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = work.RunAsync(() => work.Enqueue(() => new ValueTask<long?>(selected.Task))).AsTask();
        Assert.False(pending.IsCompleted);

        if (canceled)
        {
            selected.SetCanceled();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            var failure = new InvalidOperationException("Selected reference failed");
            selected.SetException(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
                () => pending.WaitAsync(TimeSpan.FromSeconds(5))));
        }

        Assert.Equal(9, await work.RunAsync(() => ValueTask.FromResult<long?>(9)).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
