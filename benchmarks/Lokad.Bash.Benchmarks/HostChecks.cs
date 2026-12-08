using Lokad.Bash.Files;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Benchmarks;

internal static class HostChecks
{
    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var memory = new MemoryGovernor(4 * 1024 * 1024);
        var data = Enumerable.Range(0, 2 * 64 * 1024 + 257).Select(i => (byte)(i * 7)).ToArray();

        var pipe = new BoundedBytePipe(memory, deadline.Token);
        var input = new PipeInput(pipe, memory);
        var output = new PipeOutput(pipe);
        var writing = output.WriteAsync(data, deadline.Token).AsTask();
        Task<OperationError?>? closing = null;
        try
        {
            Check(!writing.IsCompleted, "Full transport did not apply backpressure.");
            using var buffer = await input.ReadAsync(new DescriptorReadRequest(data.Length, data.Length), deadline.Token);
            Check(buffer.Content.Span.SequenceEqual(data), "Consumer lookahead beyond pipe capacity lost bytes.");
            Check((await writing).CanAcceptMore, "Producer did not resume once lookahead drained the transport.");
            await output.CloseAsync();
            var allowanceBeforeClose = memory.ReservedBytes;
            closing = input.CloseAsync();
            Check(!closing.IsCompleted, "Close retired storage with a pending borrowed read.");
            Check(allowanceBeforeClose > 0 && ReferenceEquals(buffer.MemoryBudget, memory) &&
                memory.ReservedBytes == allowanceBeforeClose, "Reader close released the admitted backing of its pending borrow.");
            Check(buffer.Content.Span.SequenceEqual(data), "Reader close changed a borrowed byte window.");
            buffer.Consume(buffer.Content.Length);
        }
        finally
        {
            try { await (closing ?? input.CloseAsync()).WaitAsync(deadline.Token); }
            finally { if (closing == null) await output.CloseAsync().WaitAsync(deadline.Token); }
        }
        Check(memory.ReservedBytes == 0, "Borrow/close control retained pipe storage.");

        const int retainedBytes = 17;
        using (var retainedOwner = memory.CreateScope())
        {
            pipe = new BoundedBytePipe(retainedOwner, deadline.Token);
            input = new PipeInput(pipe, retainedOwner);
            output = new PipeOutput(pipe);
            await output.WriteAsync(data.AsMemory(0, 4096), deadline.Token);
            ReadOnlyMemory<byte> retained;
            using (var source = await input.ReadAsync(DescriptorReadRequest.UpTo(4096), deadline.Token))
            {
                retained = source.Retain(retainedBytes);
                source.Consume(source.Content.Length);
            }
            await input.CloseAsync(); await output.CloseAsync();
            Check(retained.Span.SequenceEqual(data.AsSpan(0, retainedBytes)), "Descriptor closure changed the retained bytes.");
            Check(memory.ReservedBytes == retainedBytes, "Only the retained byte copy may remain charged after both endpoints close.");
        }
        Check(memory.ReservedBytes == 0, "Retained bytes were not refunded when their consuming owner ended.");

        pipe = new BoundedBytePipe(memory, deadline.Token);
        input = new PipeInput(pipe, memory);
        output = new PipeOutput(pipe);
        writing = output.WriteAsync(data, deadline.Token).AsTask();
        Check(!writing.IsCompleted, "Early-close control was not blocked on capacity.");
        await input.CloseAsync();
        var write = await writing;
        Check(!write.CanAcceptMore && !write.IsError, "Reader closure was not distinct from a write failure.");
        await output.CloseAsync();
        Check(memory.ReservedBytes == 0, "Early close retained transport storage.");

        pipe = new BoundedBytePipe(memory, deadline.Token);
        input = new PipeInput(pipe, memory);
        output = new PipeOutput(pipe);
        var reading = input.ReadAsync(DescriptorReadRequest.UpTo(4096), CancellationToken.None).AsTask();
        Check(!reading.IsCompleted, "Empty open pipe returned before the reader closed.");
        closing = input.CloseAsync();
        using (var failed = await reading.WaitAsync(deadline.Token))
            Check(failed.Result.IsError, "Reader closure did not wake the pending read.");
        await closing.WaitAsync(deadline.Token);
        await output.CloseAsync();
        Check(memory.ReservedBytes == 0, "Reader wakeup retained transport storage.");

        using var lifetime = new CancellationTokenSource();
        pipe = new BoundedBytePipe(memory, lifetime.Token);
        input = new PipeInput(pipe, memory);
        output = new PipeOutput(pipe);
        reading = input.ReadAsync(DescriptorReadRequest.UpTo(4096), CancellationToken.None).AsTask();
        Check(!reading.IsCompleted, "Empty open pipe returned before data or closure.");
        lifetime.Cancel();
        using (var failed = await reading.WaitAsync(deadline.Token)) Check(failed.Result.IsError, "Lifetime cancellation did not abort a read using another token.");
        Check((await output.WriteAsync(data, CancellationToken.None)).IsError, "Lifetime cancellation did not abort a write using another token.");
        await input.CloseAsync(); await output.CloseAsync();
        Check(memory.ReservedBytes == 0, "Aborted pipe was not released after cleanup.");

        using var bufferedLifetime = new CancellationTokenSource();
        pipe = new BoundedBytePipe(memory, bufferedLifetime.Token);
        input = new PipeInput(pipe, memory);
        output = new PipeOutput(pipe);
        await output.WriteAsync(data.AsMemory(0, 4096), deadline.Token);
        using (var prefix = await input.ReadAsync(DescriptorReadRequest.UpTo(1), deadline.Token)) prefix.Consume(1);
        bufferedLifetime.Cancel();
        using (var failed = await input.ReadAsync(DescriptorReadRequest.UpTo(1), CancellationToken.None))
            Check(failed.Result.IsError, "Lifetime cancellation exposed prefetched bytes as a successful read.");
        await input.CloseAsync(); await output.CloseAsync();
        Check(memory.ReservedBytes == 0, "Buffered abort retained storage after cleanup.");

        pipe = new BoundedBytePipe(memory, deadline.Token);
        input = new PipeInput(pipe, memory);
        output = new PipeOutput(pipe);
        await output.WriteAsync(data.AsMemory(0, 4096), deadline.Token);
        using var cancelledRead = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        reading = input.ReadAsync(new DescriptorReadRequest(8192, 8192), cancelledRead.Token).AsTask();
        Check(!reading.IsCompleted, "Read-minimum control did not retain its partial prefix.");
        cancelledRead.Cancel();
        try { using var unexpected = await reading; throw new InvalidOperationException("Read cancellation did not propagate."); }
        catch (OperationCanceledException) when (cancelledRead.IsCancellationRequested) { }
        using (var retained = await input.ReadAsync(DescriptorReadRequest.UpTo(4096), deadline.Token))
        {
            Check(retained.Content.Span.SequenceEqual(data.AsSpan(0, 4096)), "Cancelled lookahead lost unconsumed bytes.");
            retained.Consume(retained.Content.Length);
        }
        await output.CloseAsync();
        using (var eof = await input.ReadAsync(DescriptorReadRequest.UpTo(4096), deadline.Token))
            Check(eof.Content.IsEmpty && eof.Result.ReachedEoF, "Closed writer did not produce EOF after buffered bytes drained.");
        await input.CloseAsync();
        Check(memory.ReservedBytes == 0, "Cancelled read retained storage after cleanup.");

        var refused = new MemoryGovernor(1);
        try { _ = new BoundedBytePipe(refused, deadline.Token); throw new InvalidOperationException("Pipe admission did not fail."); }
        catch (MemoryBudgetExceededException) { }
        Check(refused.ReservedBytes == 0, "Refused acquisition left storage charged.");

        var partial = new MemoryGovernor(16 * 1024 + 96 * 1024 + 1);
        await using (var host = new BenchmarkHost(partial, ReadOnlyMemory<byte>.Empty,
            new Dictionary<string, ReadOnlyMemory<byte>>(), null, null))
        {
            var baseline = partial.ReservedBytes;
            try { await host.CreatePipeAsync(deadline.Token, deadline.Token); throw new InvalidOperationException("Partial acquisition did not refuse."); }
            catch (MemoryBudgetExceededException) { }
            Check(partial.PeakBytes >= baseline + 96 * 1024 && partial.ReservedBytes == baseline,
                "Partial pipe acquisition failed to refund its already acquired transport.");
        }
        Check(partial.ReservedBytes == 0, "Refused host pipe retained storage after host cleanup.");

        await CheckReadablePipeAsync(memory, deadline.Token);
        await CheckFileWritesAsync(deadline.Token);
        await CheckManagedCleanupAsync(deadline.Token);
    }

    private static async Task CheckReadablePipeAsync(MemoryGovernor memory, CancellationToken token)
    {
        await using var host = new BenchmarkHost(memory, ReadOnlyMemory<byte>.Empty,
            new Dictionary<string, ReadOnlyMemory<byte>>(), null, null);
        var baseline = memory.ReservedBytes;
        var created = await host.CreateReadablePipeAsync(CancellationToken.None, token);
        var pipe = created.Descriptors ?? throw new InvalidOperationException("Readable pipe creation failed.");
        var path = new FilePathLookup(created.Path ?? throw new InvalidOperationException("Readable pipe has no path."),
            FileLinkFollowing.Follow);
        var opened = await host.OpenFileAsync(path, token);
        var reader = opened.FileDescriptor ?? throw new InvalidOperationException("Live pipe path did not open.");
        Check(reader != pipe.Read, "Pipe open reused the original reader.");
        await host.CloseDescriptorAsync(pipe.Read);
        Check(await host.TryOpenReadablePipeAsync(path, token) == null, "Closing the original reader left the pipe path live.");
        var bytes = new byte[] { 0xFF, 0x00 };
        Check((await host.WriteAsync(pipe.Write, bytes, token)).CanAcceptMore, "Path retirement closed an existing reader.");
        await host.CloseDescriptorAsync(pipe.Write);
        using (var owner = memory.CreateScope())
        {
            var read = await host.TryReadAllBytesAsync(reader, bytes.Length, owner, token);
            Check(read.GetContentOrThrow().Span.SequenceEqual(bytes), "Reader lost the pipe bytes after path retirement.");
        }
        await host.CloseDescriptorAsync(reader);
        Check(memory.ReservedBytes == baseline, "Readable pipe retained storage after both ends closed.");
    }

    private static async Task CheckManagedCleanupAsync(CancellationToken token)
    {
        var empty = Blob.FromText("");
        var workload = new Workload("managed-cleanup-check", "check", WorkloadDomain.Language, 1, 0,
            1, "commands", Blob.FromText(":"), empty, new Dictionary<string, Blob> { ["input"] = Blob.FromText("fixture") },
            new ExpectedResult(0, empty, empty, new Dictionary<string, Blob>()), "", "");
        var failure = new IOException("Synthetic descriptor close failed.");
        var benchmark = new PublicBenchmarks();
        await benchmark.PrepareAsync(workload).WaitAsync(token);
        foreach (var mismatch in new[] { false, true })
        {
            var invocation = benchmark.StartInvocation();
            var faulted = new CloseProbe(failure);
            var sibling = new CloseProbe();
            invocation.Host.Add(faulted);
            invocation.Host.Add(sibling);
            if (mismatch)
                await invocation.Host.WriteAsync(FileDescriptor.StdOut, "unexpected"u8.ToArray(), token);

            Check(await benchmark.Execute().WaitAsync(token) == 0, "Managed cleanup control did not execute.");
            Exception? observed = null;
            try { benchmark.AfterInvocation(); }
            catch (Exception error) { observed = error; }
            Check(mismatch
                ? observed is InvalidDataException && observed.Message.Contains("output/status mismatch", StringComparison.Ordinal)
                : ReferenceEquals(observed, failure), "Managed iteration lost its first failure.");
            benchmark.AfterInvocation();
            Check(faulted.Calls == 1 && sibling.Calls == 1, "Managed iteration skipped or repeated a descriptor close.");
            Check(invocation.ReservedBytes == 0 && invocation.Host.FileDigests.Count == 0,
                "Failed managed iteration retained admitted storage or fixtures.");
        }

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var canceled = new ManagedInvocation(workload, workload.DecodeScript(), prepared: null);
        var canceledClose = new CloseProbe(failure);
        canceled.Host.Add(canceledClose);
        try
        {
            await canceled.RunAndDisposeAsync(() => canceled.RunAsync(cancellation.Token)).WaitAsync(token);
            throw new InvalidOperationException("Canceled managed execution completed.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == cancellation.Token) { }
        Check(canceledClose.Calls == 1 && canceled.ReservedBytes == 0,
            "Canceled managed execution retained its invocation.");
    }

    private sealed class CloseProbe(Exception? failure = null) : BenchDescriptor
    {
        public int Calls { get; private set; }

        protected override Task CloseCoreAsync()
        {
            Calls++;
            return failure == null ? Task.CompletedTask : Task.FromException(failure);
        }
    }

    private static async Task CheckFileWritesAsync(CancellationToken token)
    {
        var lookup = new FilePathLookup(new ShellPath("/result"), FileLinkFollowing.Follow);
        const int hostBytes = 16 * 1024;
        var appendMemory = new MemoryGovernor(hostBytes + 8 * 1024);
        await using (var host = new BenchmarkHost(appendMemory, ReadOnlyMemory<byte>.Empty,
            new Dictionary<string, ReadOnlyMemory<byte>>(), null, null))
        {
            var writer = await OpenAsync(host, WritableFileOpenMode.WriteAppend);
            var expected = new byte[4096];
            for (var index = 0; index < expected.Length; index++) expected[index] = (byte)(index ^ (index >> 8));
            for (var offset = 0; offset < expected.Length; offset += 256)
                await WriteAsync(host, writer, expected.AsMemory(offset, 256));
            await host.CloseDescriptorAsync(writer);
            CheckFile(host, expected);
            Check(appendMemory.ReservedBytes == hostBytes + 64 + expected.Length,
                "Append retained superseded private versions after close.");
        }
        Check(appendMemory.ReservedBytes == 0, "Append control retained storage after teardown.");

        var snapshotMemory = new MemoryGovernor(1024 * 1024);
        await using (var host = new BenchmarkHost(snapshotMemory, ReadOnlyMemory<byte>.Empty,
            new Dictionary<string, ReadOnlyMemory<byte>> { ["result"] = "original"u8.ToArray() }, null, null))
        {
            var original = await CaptureAsync(host);
            var writer = await OpenAsync(host, WritableFileOpenMode.WriteTruncate);
            await WriteAsync(host, writer, "ab"u8.ToArray());
            var append = await OpenAsync(host, WritableFileOpenMode.WriteAppend);
            await WriteAsync(host, append, "cdef"u8.ToArray());
            var beforeOverwrite = await CaptureAsync(host);
            await WriteAsync(host, writer, "XY"u8.ToArray());
            CheckFile(host, "abXYef"u8);
            var beforeTruncate = await CaptureAsync(host);

            var truncating = await OpenAsync(host, WritableFileOpenMode.WriteTruncate);
            CheckFile(host, ""u8);
            Check(snapshotMemory.ReservedBytes == hostBytes + 2 * (64 + 6),
                "Truncation released backing still owned by snapshots.");
            await WriteAsync(host, truncating, "!"u8.ToArray());
            await WriteAsync(host, writer, "Q"u8.ToArray());
            CheckFile(host, "!\0\0\0Q"u8);
            await CheckSnapshotAsync(host, original, "original"u8.ToArray());
            await CheckSnapshotAsync(host, beforeOverwrite, "abcdef"u8.ToArray());
            await CheckSnapshotAsync(host, beforeTruncate, "abXYef"u8.ToArray());
            await host.CloseDescriptorAsync(append);
            await host.CloseDescriptorAsync(writer);
            await host.CloseDescriptorAsync(truncating);
        }
        Check(snapshotMemory.ReservedBytes == 0, "Snapshot control retained storage after teardown.");

        var growthMemory = new MemoryGovernor(hostBytes + (64 + 8) + (64 + 16));
        await using (var host = new BenchmarkHost(growthMemory, ReadOnlyMemory<byte>.Empty,
            new Dictionary<string, ReadOnlyMemory<byte>>(), null, null))
        {
            var writer = await OpenAsync(host, WritableFileOpenMode.WriteTruncate);
            await WriteAsync(host, writer, "abcd"u8.ToArray());
            await WriteAsync(host, writer, "efgh"u8.ToArray());
            using (growthMemory.Reserve(16 - 9))
            {
                var before = growthMemory.ReservedBytes;
                try
                {
                    await WriteAsync(host, writer, "j"u8.ToArray());
                    throw new InvalidOperationException("Refused backing growth fell back to an exact allocation.");
                }
                catch (MemoryBudgetExceededException) { }
                CheckFile(host, "abcdefgh"u8);
                Check(growthMemory.ReservedBytes == before, "Refused backing growth changed the retained charge.");
            }

            await WriteAsync(host, writer, "k"u8.ToArray());
            CheckFile(host, "abcdefghk"u8);
            Check(growthMemory.ReservedBytes == hostBytes + 64 + 16, "Growth retained the replaced backing.");
            var truncate = await OpenAsync(host, WritableFileOpenMode.WriteTruncate);
            Check(growthMemory.ReservedBytes == hostBytes, "Truncation retained unpublished backing.");
            await host.CloseDescriptorAsync(truncate);
            await host.CloseDescriptorAsync(writer);
        }
        Check(growthMemory.ReservedBytes == 0, "Growth control retained storage after teardown.");

        async Task<FileDescriptor> OpenAsync(BenchmarkHost host, WritableFileOpenMode mode) =>
            (await host.OpenWritableFileAsync(lookup, mode, FileCreationMode.OpenOrCreate,
                FileWriteRetention.AllowInMemory, token)).FileDescriptor
                ?? throw new InvalidOperationException("Could not open the file control.");

        async Task WriteAsync(BenchmarkHost host, FileDescriptor descriptor, ReadOnlyMemory<byte> bytes) =>
            Check((await host.WriteAsync(descriptor, bytes, token)).CanAcceptMore, "File control rejected a write.");

        async Task<FileSnapshot> CaptureAsync(BenchmarkHost host)
        {
            var results = await host.ResolvePathsAsync([lookup], FilePathInfoRequest.KindOnly, FileSnapshotRequest.Capture, token);
            return results[0].File?.Snapshot ?? throw new InvalidOperationException("Could not capture the file control.");
        }

        async Task CheckSnapshotAsync(BenchmarkHost host, FileSnapshot snapshot, ReadOnlyMemory<byte> expected)
        {
            var reader = (await host.OpenReadAsync(snapshot, FileReadOpenMode.Immediate, token)).FileDescriptor
                ?? throw new InvalidOperationException("Could not open the captured file control.");
            try
            {
                using var buffer = await host.ReadAsync(reader, DescriptorReadRequest.UpTo(32), token);
                Check(buffer.Result == ByteReadResult.Success(expected.Length, reachedEoF: true),
                    "A captured file did not complete successfully at EOF.");
                Check(buffer.Content.Span.SequenceEqual(expected.Span), "A captured file version changed.");
                buffer.Consume(buffer.Content.Length);
            }
            finally { await host.CloseDescriptorAsync(reader); }
        }

        static void CheckFile(BenchmarkHost host, ReadOnlySpan<byte> expected) =>
            Check(host.FileDigests["result"] == new ContentDigest(expected.Length, Blob.Hash(expected)),
                "File output changed its bytes.");
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
