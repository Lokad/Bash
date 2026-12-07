using System.Text;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Exceptions;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests;

public sealed class HostTextWriteTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextWriteKeepsEncodedBytesChargedThroughHostFailure(bool withLf)
    {
        var text = new string('é', 4096);
        var expected = Encoding.UTF8.GetBytes(withLf ? text + "\n" : text);
        var memory = new MemoryGovernor(expected.Length);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory };
        var started = new TaskCompletionSource<(FileDescriptor Descriptor, ReadOnlyMemory<byte> Bytes)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var settle = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.BeforeAppend = (descriptor, bytes) => started.SetResult((descriptor, bytes));
        host.EnqueueAppendTask(settle.Task);
        var descriptor = new FileDescriptor(71);
        var failure = DescriptorWriteResult.Failure(new OperationError("sample write failure\n"));

        var write = (withLf
            ? host.WriteLineAsync(descriptor, text, CancellationToken.None)
            : host.WriteAsync(descriptor, text, CancellationToken.None)).AsTask();
        DescriptorWriteResult result;
        try
        {
            var append = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(descriptor, append.Descriptor);
            Assert.False(write.IsCompleted);
            Assert.True(append.Bytes.Span.SequenceEqual(expected));
            Assert.Equal(expected.Length, memory.ReservedBytes);
        }
        finally
        {
            settle.SetResult(failure);
            result = await write;
        }

        Assert.Equal(failure, result);
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedTextWriteLeavesShortPreEvaluationDiagnosticAvailable(bool withLf)
    {
        var memory = new MemoryGovernor(0);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory, RecordAppends = true };
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        var text = new string('é', 128) + (withLf ? "" : "x");

        await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => (withLf
            ? host.WriteLineAsync(FileDescriptor.StdErr, text, CancellationToken.None)
            : host.WriteAsync(FileDescriptor.StdErr, text, CancellationToken.None)).AsTask());
        Assert.Empty(host.Appends);

        var result = await BashScript.RunAsync(host, "true", EvaluationOptions.Default, CancellationToken.None);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("shell: shared memory budget exhausted\n"u8.ToArray(), Assert.Single(host.Appends).Content);
        Assert.Equal(0, memory.PeakBytes);
    }

    [Fact]
    public async Task CancellationRefundsOnlyAfterHostWriteSettles()
    {
        using var cancellation = new CancellationTokenSource();
        var memory = new MemoryGovernor(4096);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settle = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.BeforeAppend = (_, _) => started.SetResult();
        host.EnqueueAppendTask(settle.Task);
        var write = host.WriteAsync(FileDescriptor.StdErr, new string('x', 4096), cancellation.Token).AsTask();

        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            Assert.False(write.IsCompleted);
            Assert.Equal(4096, memory.ReservedBytes);
        }
        finally
        {
            settle.SetCanceled(cancellation.Token);
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }

        Assert.Equal(0, memory.ReservedBytes);
    }

    [Fact]
    public async Task LineWriteKeepsReplacementEncodingAndAppendsLf()
    {
        var memory = new MemoryGovernor(0);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory, RecordAppends = true };
        host.EnqueueAppendResult(DescriptorWriteResult.Closed);
        const string text = "x\uD800\r\n";

        await Assert.ThrowsAsync<EncoderFallbackException>(() => host.WriteAsync(FileDescriptor.StdErr, text, CancellationToken.None).AsTask());
        Assert.Empty(host.Appends);
        Assert.Equal(DescriptorWriteResult.Closed, await host.WriteLineAsync(FileDescriptor.StdErr, text, CancellationToken.None));
        Assert.Equal("x�\r\n\n"u8.ToArray(), Assert.Single(host.Appends).Content);
        Assert.Equal(0, memory.PeakBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DescriptorSpanWriteKeepsCopiedBytesChargedThroughSettlement(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var payload = Enumerable.Range(0, 8192).Select(index => (byte)(index % 256)).ToArray();
        var memory = new MemoryGovernor(payload.Length);
        var host = new TestOperationVisitor([]);
        var descriptor = new FileDescriptor(71);
        using var stream = host.CreateDescriptorWriteStream(descriptor, cancellation.Token);
        host.MemoryBudget = memory;
        var started = new TaskCompletionSource<(FileDescriptor Descriptor, ReadOnlyMemory<byte> Bytes)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var settle = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.BeforeAppend = (selected, bytes) => started.SetResult((selected, bytes));
        host.EnqueueAppendTask(settle.Task);
        var failure = new OperationError("sample write failure\n");
        var write = Task.Run(() => stream.Write(payload.AsSpan()));
        try
        {
            var pending = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(descriptor, pending.Descriptor);
            Assert.True(pending.Bytes.Span.SequenceEqual(payload));
            if (cancel)
                cancellation.Cancel();
            Assert.False(write.IsCompleted);
            Assert.Equal(payload.Length, memory.ReservedBytes);
        }
        finally
        {
            if (cancel)
            {
                settle.SetCanceled(cancellation.Token);
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
                Assert.Equal(cancellation.Token, error.CancellationToken);
            }
            else
            {
                settle.SetResult(DescriptorWriteResult.Failure(failure));
                var error = await Assert.ThrowsAsync<ShellDescriptorWriteException>(() => write);
                Assert.Equal(failure, error.Error);
            }
        }
        Assert.Equal(0, memory.ReservedBytes);
        Assert.Empty(host.CloseRequests);
    }

    [Fact]
    public void RefusedDescriptorSpanCopyLeavesTheWriteAvailableForRetry()
    {
        var payload = new byte[257];
        payload[^1] = 0xff;
        var memory = new MemoryGovernor(payload.Length);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory, RecordAppends = true };
        using var stream = host.CreateDescriptorWriteStream(FileDescriptor.StdOut, CancellationToken.None);
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        using (memory.Reserve(payload.Length))
        {
            Assert.Throws<MemoryBudgetExceededException>(() => stream.Write(payload.AsSpan()));
            Assert.Empty(host.Appends);
        }

        stream.Write(payload.AsSpan());

        Assert.Equal(payload, Assert.Single(host.Appends).Content);
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Fact]
    public async Task DescriptorStreamUsesHeadroomAndBorrowsArrayAndMemoryInputs()
    {
        var memory = new MemoryGovernor(0);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory, RecordAppends = true };
        var payload = Enumerable.Range(0, 1024).Select(index => (byte)(index % 256)).ToArray();
        using var stream = host.CreateDescriptorWriteStream(FileDescriptor.StdOut, CancellationToken.None);
        for (var index = 0; index < 3; index++)
            host.EnqueueAppendResult(DescriptorWriteResult.Open);

        stream.Write(payload.AsSpan(3, 256));
        stream.Write(payload, 5, 600);
        await stream.WriteAsync(payload.AsMemory(7, 700), CancellationToken.None);

        Assert.Equal(3, host.Appends.Count);
        Assert.Equal(payload.AsSpan(3, 256).ToArray(), host.Appends[0].Content);
        Assert.Equal(payload.AsSpan(5, 600).ToArray(), host.Appends[1].Content);
        Assert.Equal(payload.AsSpan(7, 700).ToArray(), host.Appends[2].Content);
        Assert.Equal(0, memory.PeakBytes);
    }

    [Fact]
    public async Task DescriptorArrayWriteForwardsItsSliceAndPendingCancellation()
    {
        using var request = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource<(ReadOnlyMemory<byte> Bytes, CancellationToken Token)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var stream = BashHostIOExtensions.CreateDescriptorWriteStream(new FileDescriptor(71), WriteAsync, CancellationToken.None);
        byte[] bytes = [0x00, 0xff, 0xfe, 0x7f];

        var pending = stream.WriteAsync(bytes, 1, 2, request.Token);
        try
        {
            var observed = await entered.Task.WaitAsync(deadline.Token);
            Assert.True(observed.Bytes.Equals(bytes.AsMemory(1, 2)));
            Assert.Equal(request.Token, observed.Token);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            request.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(deadline.Token));
            Assert.Equal(request.Token, error.CancellationToken);
        }

        async ValueTask<DescriptorWriteResult> WriteAsync(ReadOnlyMemory<byte> content, CancellationToken token)
        {
            entered.SetResult((content, token));
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return DescriptorWriteResult.Open;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DescriptorStreamDisposalRetiresWritesWithoutClosingTheHandle(bool useDelegate)
    {
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        var descriptor = new FileDescriptor(71);
        using var stream = useDelegate
            ? BashHostIOExtensions.CreateDescriptorWriteStream(descriptor,
                (bytes, token) => host.WriteAsync(descriptor, bytes, token), CancellationToken.None)
            : host.CreateDescriptorWriteStream(descriptor, CancellationToken.None);
        byte[] payload = [0xff];
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        Assert.True(stream.CanWrite);
        stream.Write(payload.AsSpan());

        if (useDelegate)
            await stream.DisposeAsync();
        else
            stream.Dispose();

        Assert.False(stream.CanWrite);
        Assert.Throws<ObjectDisposedException>(() => stream.Write(payload, 0, payload.Length));
        Assert.Throws<ObjectDisposedException>(() => stream.Write(ReadOnlySpan<byte>.Empty));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.WriteAsync(payload, 0, 0, CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.WriteAsync(payload.AsMemory(), CancellationToken.None).AsTask());
        Assert.Throws<ObjectDisposedException>(stream.Flush);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.FlushAsync(CancellationToken.None));
        Assert.Equal(descriptor, Assert.Single(host.Appends).Descriptor);
        Assert.Empty(host.CloseRequests);
    }

    [Fact]
    public void ClosedDescriptorStreamKeepsItsOutcomeWithNoAvailableAllowance()
    {
        var memory = new MemoryGovernor(0);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory, RecordAppends = true };
        using var stream = host.CreateDescriptorWriteStream(FileDescriptor.StdOut, CancellationToken.None);
        host.EnqueueAppendResult(DescriptorWriteResult.Closed);
        var payload = new byte[1024];

        Assert.Throws<ClosedPipeException>(() => stream.Write(payload.AsSpan(0, 1)));
        Assert.Throws<ClosedPipeException>(() => stream.Write(payload.AsSpan()));
        stream.Write(ReadOnlySpan<byte>.Empty);

        Assert.Single(host.Appends);
        Assert.Equal(0, memory.PeakBytes);
    }
}
