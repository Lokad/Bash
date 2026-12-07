using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Xunit.Abstractions;

namespace Lokad.Bash.Tests;

public sealed class DescriptorFixtureReadTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("stdin", true)]
    [InlineData("file", true)]
    [InlineData("stepped", true)]
    [InlineData("stdin", false)]
    [InlineData("stepped", false)]
    public async Task LineOffsetsUseTheSelectedDescriptorOwnerBudget(string source, bool shareBudget)
    {
        const int offsetBytes = 32 + sizeof(int);
        var governor = new MemoryGovernor(offsetBytes);
        using var owner = governor.CreateScope();
        await using var mock = source == "stepped" ? null : new MockFileSystem
        {
            MemoryBudget = owner,
            DescriptorReadBudget = shareBudget ? owner : null
        };
        var descriptor = FileDescriptor.StdIn;
        var input = new byte[] { 0xff, 13, 10, 0, 10 };
        IBashHost host;
        if (mock is null)
        {
            var stepped = new TestOperationVisitor([])
            {
                MemoryBudget = owner,
                DescriptorReadBudget = shareBudget ? owner : null
            };
            stepped.EnqueueByteReadResult(input, ByteReadResult.Success(input.Length, reachedEoF: true));
            host = stepped;
        }
        else
        {
            host = mock;
            if (source == "file")
            {
                mock.AddFile("/input", input);
                var opened = await host.OpenFileAsync(new FilePathLookup(new ShellPath("/input"), FileLinkFollowing.Follow),
                    CancellationToken.None);
                descriptor = Assert.IsType<FileDescriptor>(opened.FileDescriptor);
            }
            else
                mock.SetStandardInputBytes(input);
        }
        try
        {
            if (shareBudget)
            {
                using var occupied = governor.Reserve(1);
                await Assert.ThrowsAsync<MemoryBudgetExceededException>(() =>
                    host.ReadLinesAsync(descriptor, 2, CancellationToken.None).AsTask());
                Assert.Equal(1, governor.ReservedBytes);
            }

            var batch = await host.ReadLinesAsync(descriptor, 2, CancellationToken.None);
            Assert.Equal(input, batch.Content.ToArray());
            Assert.Equal([3], batch.LineStartOffsets);
            Assert.True(batch.ReachedEoF);
            Assert.Equal(shareBudget ? offsetBytes : 0, governor.ReservedBytes);
        }
        finally
        {
            if (source == "file")
                Assert.Null(await host.CloseDescriptorAsync(descriptor));
        }
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(256)]
    [InlineData(1024)]
    public async Task QueuedFragmentsAssembleWithBoundedAllocations(int fragments)
    {
        const int fragmentBytes = 8;
        var input = new byte[fragments * fragmentBytes];
        for (var index = 0; index < input.Length; index++)
            input[index] = (byte)(index ^ (index >> 8));
        var host = new TestOperationVisitor([]);
        for (var index = 0; index < fragments; index++)
            host.EnqueueByteReadResult(input.AsMemory(index * fragmentBytes, fragmentBytes),
                ByteReadResult.Success(fragmentBytes, reachedEoF: index == fragments - 1));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var reading = host.ReadAsync(FileDescriptor.StdIn, new DescriptorReadRequest(input.Length, input.Length),
            CancellationToken.None);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(reading.IsCompletedSuccessfully);
        using var read = await reading;
        output.WriteLine($"{fragments} fragments, {input.Length} input bytes, {allocated} allocated bytes");

        Assert.InRange(allocated, 0, 8L * input.Length + 4096);
        Assert.Equal(input, read.Content.ToArray());
        Assert.True(read.Result.ReachedEoF);
        read.Consume(input.Length);
    }

    [Fact]
    public async Task RetainedFragmentPrefixesSurviveAppendAndStorageRotation()
    {
        var host = new TestOperationVisitor([]);
        host.EnqueueByteReadResult(new byte[] { 0xff, 0 }, ByteReadResult.Success(2, reachedEoF: false));
        host.EnqueueByteReadResult(new byte[] { 13, 10 }, ByteReadResult.Success(2, reachedEoF: false));
        host.EnqueueByteReadResult(new byte[] { 1, 2 }, ByteReadResult.Success(2, reachedEoF: false));
        host.EnqueueByteReadResult("3456789"u8.ToArray(), ByteReadResult.Success(7, reachedEoF: true));

        ReadOnlyMemory<byte> retainedFirst;
        using (var first = await ReadAsync(4))
        {
            retainedFirst = first.Retain(4);
            Assert.Equal(0, first.Position.Offset);
            Assert.Throws<InvalidOperationException>(() => { _ = ReadAsync(5); });
            Assert.Equal(new byte[] { 0xff, 0, 13, 10 }, first.Content.ToArray());
            first.Consume(2);
        }

        ReadOnlyMemory<byte> retainedSecond;
        using (var second = await ReadAsync(4))
        {
            retainedSecond = second.Retain(4);
            Assert.Equal(2, second.Position.Offset);
            Assert.Equal(new byte[] { 13, 10, 1, 2 }, retainedSecond.ToArray());
            Assert.False(second.Result.ReachedEoF);
            second.Consume(1);
        }

        using (var last = await ReadAsync(10))
        {
            Assert.Equal(3, last.Position.Offset);
            Assert.Equal<byte>([10, 1, 2, .. "3456789"u8], last.Content.ToArray());
            Assert.True(last.Result.ReachedEoF);
            last.Consume(last.Content.Length);
        }
        Assert.Equal(new byte[] { 0xff, 0, 13, 10 }, retainedFirst.ToArray());
        Assert.Equal(new byte[] { 13, 10, 1, 2 }, retainedSecond.ToArray());

        ValueTask<DescriptorReadBuffer> ReadAsync(int bytes) =>
            host.ReadAsync(FileDescriptor.StdIn, new DescriptorReadRequest(bytes, bytes), CancellationToken.None);
    }
}
