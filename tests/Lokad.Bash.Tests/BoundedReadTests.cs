using System.Runtime.InteropServices;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests;

public sealed class BoundedReadTests
{
    [Fact]
    public void TrustedLineFactoryRetainsTheProducersContentAndOffsets()
    {
        ReadOnlyMemory<byte> content = "x\r\ny\n"u8.ToArray();
        int[] offsets = [3];

        var trusted = ReadResult.FromValidatedLines(content: content, lineStartOffsets: offsets, reachedEoF: true);

        Assert.Equal(ReadResult.Success(content, offsets, reachedEoF: true), trusted);
        Assert.Same(offsets, trusted.LineStartOffsets);
        Assert.Equal(content, trusted.Content);
    }

    [Fact]
    public void OnlyTheValidatingLineFactoryScansTheContentForOffsets()
    {
        ReadOnlyMemory<byte> content = "first\nsecond"u8.ToArray();
        int[] incompleteOffsets = [];

        Assert.Throws<ArgumentException>("lineStartOffsets", () => ReadResult.Success(content, incompleteOffsets, reachedEoF: false));
        Assert.Same(incompleteOffsets, ReadResult.FromValidatedLines(content, incompleteOffsets, reachedEoF: false).LineStartOffsets);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public void ReusableLineRequestRejectsConflictingBatchArguments(int limit, bool batchOwner)
    {
        using var owner = new MemoryGovernor(1024).CreateScope();
        using var buffer = new ByteMemoryBuilder(0, owner);

        Assert.Throws<ArgumentException>(() =>
        {
            _ = ReadLineOperation.AsTask(static _ => throw new InvalidOperationException("Request was published."),
                FileDescriptor.StdIn, limit, batchOwner ? owner : null, buffer);
        });
    }

    [Fact]
    public async Task HostedTextReadReplacesMalformedUtf8AndPreservesCarriageReturn()
    {
        await using var host = new MockFileSystem();
        host.AddFile("/file", new byte[] { 0xff, 13, 10 });
        var path = new FilePathLookup(new ShellPath("/file"), FileLinkFollowing.Follow);

        var result = await host.TryReadFileAsync(path, CancellationToken.None);

        Assert.Equal(TextFileReadOutcome.Completed, result.Outcome);
        Assert.Equal("\ufffd\r\n", result.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextReadProjectsTheFirstDescriptorDiagnosticWithoutPartialContent(bool readFails)
    {
        var path = new FilePathLookup(new ShellPath("/file"), FileLinkFollowing.Follow);
        var descriptor = new FileDescriptor(71);
        var readError = new OperationError("Sample read error\r\n") { Kind = OperationErrorKind.PermissionDenied };
        var closeError = new OperationError("Sample close error\n");
        var host = new TestOperationVisitor([]);
        byte[] bytes = [0xce, 0xbb];
        host.EnqueueOpenFileDescriptor(descriptor);
        host.EnqueueByteReadResult(bytes, readFails ? ByteReadResult.Failure(bytes.Length, readError, reachedEoF: false)
            : ByteReadResult.Success(bytes.Length, reachedEoF: true));
        host.EnqueueCloseDescriptorResult(closeError);

        var result = await host.TryReadFileAsync(path, CancellationToken.None);

        Assert.Equal(TextFileReadOutcome.ReadFailed, result.Outcome);
        Assert.Null(result.Content);
        var expected = readFails ? readError : closeError;
        Assert.Equal(expected, result.Error);
        Assert.Equal(expected, result.ReadFailure.Error);
        Assert.True(result.ReadFailure.Content.IsEmpty);
        Assert.Equal(descriptor, Assert.Single(host.CloseRequests));
    }

    [Fact]
    public async Task TextReadDistinguishesUnsupportedCaptureFromAccessFailureForTheSameKind()
    {
        var path = new FilePathLookup(new ShellPath("/pipe"), FileLinkFollowing.Follow);
        var inspected = FilePathResolutionResult.Success(FilePathInfo.FromKind(FilePathKind.Fifo));
        var denied = new OperationError("Sample access failure\n") { Kind = OperationErrorKind.PermissionDenied };
        var host = new TestOperationVisitor([]);

        var nonFile = await host.TryReadFileAsync(path, inspected with { File = FileSnapshotResult.NotFile(FilePathKind.Fifo) },
            CancellationToken.None);
        var failed = await host.TryReadFileAsync(path, inspected with { File = FileSnapshotResult.Failure(denied) },
            CancellationToken.None);

        Assert.Equal(TextFileReadOutcome.NotFile, nonFile.Outcome);
        Assert.Equal(TextFileReadOutcome.OpenFailed, failed.Outcome);
        Assert.Equal(denied, failed.Error);
        Assert.Empty(host.ResolutionBatches);
        Assert.Empty(host.CloseRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextReadPreservesDescriptorOpenDiagnostic(bool explicitError)
    {
        var host = new TestOperationVisitor([]);
        var path = new FilePathLookup(new ShellPath("/file"), FileLinkFollowing.Follow);
        var error = explicitError
            ? new OperationError("Sample open error\r\n") { Kind = OperationErrorKind.PermissionDenied }
            : new OperationError("Cannot open file\n");
        host.EnqueueFileOpenResult(explicitError ? FileOpenResult.Failed(error) : default);

        var result = await host.TryReadFileAsync(path, CancellationToken.None);

        Assert.Equal(TextFileReadOutcome.OpenFailed, result.Outcome);
        Assert.Equal(error, result.Error);
        Assert.Null(result.Content);
        Assert.Empty(host.CloseRequests);
    }

    [Theory]
    [InlineData("/directory")]
    [InlineData("/missing")]
    public async Task MandatoryTextReadOverloadsReportTheSameNonFileOutcome(string name)
    {
        await using var host = new MockFileSystem();
        host.AddDirectory("/directory");
        var path = new FilePathLookup(new ShellPath(name), FileLinkFollowing.Follow);
        var resolved = await host.ResolveFileAsync(path, CancellationToken.None);

        var byPath = await Assert.ThrowsAsync<ArgumentException>(() => host.ReadFileAsync(path, CancellationToken.None));
        var bySnapshot = await Assert.ThrowsAsync<ArgumentException>(() => host.ReadFileAsync(path, resolved, CancellationToken.None));

        Assert.Equal("path", byPath.ParamName);
        Assert.Equal(byPath.Message, bySnapshot.Message);
        Assert.Null(await host.ReadFileIfExistsAsync(path, CancellationToken.None));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SuccessiveWholeInputReadsChargeTheSelectedOwner(bool textFile, bool callerOwned)
    {
        var governor = new MemoryGovernor(32 * 1024);
        const string sample = "sample\r\n";
        using (var hostBudget = governor.CreateScope())
        {
            await using var host = new MockFileSystem { MemoryBudget = hostBudget };
            host.AddFile("/file", sample);
            var path = new FilePathLookup(new ShellPath("/file"), FileLinkFollowing.Follow);
            long retained = 0;
            for (var read = 0; read < 2; read++)
            {
                using (var resultBudget = governor.CreateScope())
                {
                    if (textFile)
                    {
                        var result = callerOwned ? await host.TryReadFileAsync(path, resultBudget, CancellationToken.None)
                            : await host.TryReadFileAsync(path, CancellationToken.None);
                        Assert.Equal(TextFileReadOutcome.Completed, result.Outcome);
                        Assert.Equal(sample, result.Content);
                        Assert.Equal(0, host.OpenFileCount);
                    }
                    else
                    {
                        host.SetStandardInputBytes("sample\r\n"u8.ToArray());
                        var result = callerOwned ? await host.ReadToEndAsync(FileDescriptor.StdIn, resultBudget, CancellationToken.None)
                            : await host.ReadToEndAsync(FileDescriptor.StdIn, CancellationToken.None);
                        Assert.True(result.Span.SequenceEqual("sample\r\n"u8));
                    }

                    Assert.True(governor.ReservedBytes > retained);
                    if (!callerOwned)
                        retained = governor.ReservedBytes;
                }
                Assert.Equal(retained, governor.ReservedBytes);
            }
        }
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void PrivateBufferReturnsReplacedBackingAndPublishesTheCompactCopy()
    {
        var governor = new MemoryGovernor(256);
        using var owner = governor.CreateScope();
        using var memory = new MemoryCapacity(owner, 0);
        using var output = ByteMemoryBuilder.CreateForPublication(0, memory).Append("word bytes"u8);
        var oldBytes = MemoryCapacity.ArrayBackingBytes<byte>(output.Capacity);

        using (owner.Reserve(1))
        {
            Assert.False(output.TryEnsureCapacity(32));
            Assert.Equal(oldBytes, memory.Bytes);
            Assert.Equal("word bytes"u8.ToArray(), output.WrittenSpan.ToArray());
        }
        Assert.True(output.TryEnsureCapacity(32));
        Assert.Equal(MemoryCapacity.ArrayBackingBytes<byte>(32), memory.Bytes);

        var compact = output.TakeCompactMemory();

        Assert.Equal("word bytes"u8.ToArray(), compact.ToArray());
        Assert.Equal(0, output.Capacity);
        Assert.Equal(MemoryCapacity.ArrayBackingBytes<byte>(compact.Length), memory.Bytes);
        output.Dispose();
        memory.ReleaseUnusedCapacity();
        Assert.Equal(memory.Bytes, governor.ReservedBytes);
        memory.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void PrepaidSnapshotRemainsChargedAcrossOrdinaryBufferGrowth()
    {
        var governor = new MemoryGovernor(1024);
        using var owner = governor.CreateScope();
        using var memory = new MemoryCapacity(owner, 0);
        using var output = new ByteMemoryBuilder(0, memory).Append("earlier"u8);
        var firstCapacity = output.Capacity;
        var snapshot = output.ToMemory();

        Assert.True(output.TryEnsureCapacity(firstCapacity + 1));

        Assert.Equal("earlier"u8.ToArray(), snapshot.ToArray());
        Assert.Equal(firstCapacity + output.Capacity, memory.Bytes);
    }

    [Fact]
    public async Task ReusableLineGrowthReturnsOnlyTheNextRecordAndKeepsTheOverlapAdmitted()
    {
        byte[] first = [0xff, 13, 0, (byte)'a', (byte)'b', (byte)'c', (byte)'d', 10];
        byte[] second = [0, 13, 0xfe, (byte)'a', (byte)'b', (byte)'c', (byte)'d', (byte)'e', 10];
        await using var host = new MockFileSystem();
        host.SetStandardInputBytes([.. first, .. second]);
        var governor = new MemoryGovernor(24);
        using var budget = governor.CreateScope();
        using var output = new ByteMemoryBuilder(8, budget);

        var previous = await DescriptorReader.ReadReusableLineAsync(host, Read, output, CancellationToken.None);
        Assert.False(previous.ReachedEoF);
        Assert.Equal(first, previous.Content.ToArray());
        var current = await DescriptorReader.ReadReusableLineAsync(host, Read, output, CancellationToken.None);

        Assert.True(current.ReachedEoF);
        Assert.Equal(second, current.Content.ToArray());
        Assert.Equal(16, governor.ReservedBytes);
        Assert.Equal(24, governor.PeakBytes);
        output.Dispose();
        Assert.Equal(0, governor.ReservedBytes);

        static ValueTask<DescriptorReadBuffer> Read(MockFileSystem source, DescriptorReadRequest request, CancellationToken token) =>
            source.ReadAsync(FileDescriptor.StdIn, request, token);
    }

    [Fact]
    public void RefusedBufferGrowthPreservesTheWrittenPrefixUntilRetry()
    {
        var governor = new MemoryGovernor(24);
        using var budget = governor.CreateScope();
        using var output = new ByteMemoryBuilder(8, budget);
        output.Append("original"u8);
        var original = output.ToMemory();
        output.Truncate(3);

        using (budget.Reserve(1))
        {
            Assert.False(output.TryEnsureCapacity(9));
            Assert.Equal(8, output.Capacity);
            Assert.Equal("ori"u8.ToArray(), output.ToMemory().ToArray());
            Assert.Equal(9, governor.ReservedBytes);
        }
        Assert.True(output.TryEnsureCapacity(9));
        Assert.Equal("ori"u8.ToArray(), output.ToMemory().ToArray());
        output.Append(original);
        Assert.Equal("orioriginal"u8.ToArray(), output.ToMemory().ToArray());
        Assert.Equal("original"u8.ToArray(), original.ToArray());
        Assert.Equal(16, governor.ReservedBytes);
        Assert.Equal(24, governor.PeakBytes);
    }

    [Theory]
    [InlineData(8, 9L)]
    [InlineData(16, 24L)]
    public void RightAlignsOnlyTheActiveRangeAfterRefusedGrowth(int capacity, long peak)
    {
        var governor = new MemoryGovernor(24);
        using var budget = governor.CreateScope();
        using var output = new ByteMemoryBuilder(8, budget);
        output.Append("p:tail"u8);

        using (budget.Reserve(1))
        {
            Assert.False(output.TryRightAlign(start: 2, minimumCapacity: 9));
            Assert.Equal(8, output.Capacity);
            Assert.Equal("p:tail"u8.ToArray(), output.ToMemory().ToArray());
            Assert.Equal(9, governor.ReservedBytes);
        }

        Assert.True(output.TryRightAlign(start: 2, minimumCapacity: capacity));
        Assert.Equal(capacity, output.Length);
        Assert.Equal("tail"u8.ToArray(), output.ToCompactMemory(capacity - 4, memory: null).ToArray());
        Assert.Equal(capacity, governor.ReservedBytes);
        Assert.Equal(peak, governor.PeakBytes);
        output.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task AlreadyCanceledLineReadSkipsTheHostRequest()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var governor = new MemoryGovernor(0);
        var owner = new DescriptorReadBufferOwner(_ => Assert.Fail("No borrow was needed."), governor);
        var calls = 0;

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DescriptorReader.ReadLinesAsync(owner, Read, 1, null, cancellation.Token).AsTask());

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(0, calls);
        Assert.Equal(0, owner.Position);

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner _, DescriptorReadRequest __, CancellationToken ___)
        {
            calls++;
            return ValueTask.FromResult(DescriptorReadBuffer.EndOfFile);
        }
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("destination")]
    [InlineData("reusable")]
    [InlineData("custom-delimiter")]
    public async Task CanceledPendingLineReadReleasesItsBorrowWithoutConsumingBytes(string route)
    {
        using var cancellation = new CancellationTokenSource();
        var governor = new MemoryGovernor(1024);
        using var providerBudget = governor.CreateScope();
        using var destinationBudget = governor.CreateScope();
        using var output = new ByteMemoryBuilder(1, destinationBudget).Append((byte)'x');
        var pending = new TaskCompletionSource<DescriptorReadBuffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumed = new List<int>();
        var owner = new DescriptorReadBufferOwner(consumed.Add, providerBudget);
        var custom = route == "custom-delimiter";
        var input = custom ? "first|middle|last"u8.ToArray() : "first\nmiddle\nlast"u8.ToArray();
        var released = 0;
        var requests = 0;

        var reading = ReadBatchAsync(cancellation.Token);
        cancellation.Cancel();
        var waitingForBorrow = !reading.IsCompleted;
        pending.SetResult(Borrow());
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);

        Assert.True(waitingForBorrow);
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(1, requests);
        Assert.Equal(1, released);
        Assert.Equal([0], consumed);
        Assert.Equal(0, owner.Position);
        Assert.False(owner.WasRetained);
        Assert.Equal(1, governor.PeakBytes);
        Assert.Equal("x"u8.ToArray(), output.ToMemory().ToArray());

        var (content, offsets, eof) = await ReadBatchAsync(CancellationToken.None);
        var reusable = route == "reusable";
        var expectedLength = reusable ? 6 : 13;
        Assert.Equal(input[..expectedLength], content.ToArray());
        Assert.Equal(reusable ? Array.Empty<int>() : [6], offsets);
        Assert.False(eof);
        Assert.Equal([0, expectedLength], consumed);
        Assert.Equal(expectedLength, owner.Position);
        Assert.Equal(2, released);
        output.Dispose();
        destinationBudget.Dispose();
        providerBudget.Dispose();
        Assert.Equal(0, governor.ReservedBytes);

        async Task<(ReadOnlyMemory<byte> Content, IReadOnlyList<int> Offsets, bool Eof)> ReadBatchAsync(CancellationToken token)
        {
            if (custom)
            {
                var records = await DescriptorReader.ReadRecordBatchAsync(owner, Read, (byte)'|', 2,
                    destinationBudget, retainImmutable: true, token);
                return (records.Content, records.RecordStartOffsets, records.Result.ReachedEoF);
            }

            var lines = route == "reusable"
                ? await DescriptorReader.ReadReusableLineAsync(owner, Read, output, token)
                : await DescriptorReader.ReadLinesAsync(owner, Read, 2, route == "destination" ? destinationBudget : null, token);
            return (lines.Content, lines.LineStartOffsets, lines.ReachedEoF);
        }

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner _, DescriptorReadRequest __, CancellationToken token)
        {
            requests++;
            if (token == CancellationToken.None)
                return ValueTask.FromResult(Borrow());
            Assert.Equal(cancellation.Token, token);
            return new ValueTask<DescriptorReadBuffer>(pending.Task);
        }

        DescriptorReadBuffer Borrow()
        {
            var remaining = input.AsMemory((int)owner.Position);
            var buffer = owner.Borrow(remaining, ByteReadResult.Success(remaining.Length, reachedEoF: true), canRetain: custom);
            buffer.ReleaseWith(() => released++);
            return buffer;
        }
    }

    [Fact]
    public async Task CanceledLineLookaheadReleasesTheRefillAndPreservesThePrefix()
    {
        using var cancellation = new CancellationTokenSource();
        var governor = new MemoryGovernor(0);
        var consumed = new List<int>();
        var owner = new DescriptorReadBufferOwner(consumed.Add, governor);
        var pending = new TaskCompletionSource<DescriptorReadBuffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var released = 0;

        var reading = DescriptorReader.ReadLinesAsync(owner, Read, 1, null, cancellation.Token).AsTask();
        cancellation.Cancel();
        var window = owner.Borrow("first\n"u8.ToArray(), ByteReadResult.Success(6, reachedEoF: true), canRetain: true);
        window.ReleaseWith(() => released++);
        pending.SetResult(window);
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(2, reads);
        Assert.Equal([0, 0], consumed);
        Assert.Equal(0, owner.Position);
        Assert.Equal(1, released);
        Assert.False(owner.WasRetained);
        Assert.Equal(0, governor.PeakBytes);

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner source, DescriptorReadRequest request, CancellationToken _)
        {
            if (reads++ == 0)
                return ValueTask.FromResult(source.Borrow("fir"u8.ToArray(),
                    ByteReadResult.Success(3, reachedEoF: false), canRetain: true));
            Assert.Equal(4, request.MinimumBytes);
            return new ValueTask<DescriptorReadBuffer>(pending.Task);
        }
    }

    [Fact]
    public async Task UncanceledLineReadPreservesTheTypedFailureAndReleasesItsBorrow()
    {
        var governor = new MemoryGovernor(0);
        var consumed = new List<int>();
        var owner = new DescriptorReadBufferOwner(consumed.Add, governor);
        var error = new OperationError("read failed\n");

        var batch = await DescriptorReader.ReadLinesAsync(owner, Read, 2, governor, CancellationToken.None);

        Assert.Equal(error, batch.Error);
        Assert.True(batch.IsError);
        Assert.Empty(batch.Content.ToArray());
        Assert.Empty(batch.LineStartOffsets);
        Assert.Equal([0], consumed);
        Assert.Equal(0, owner.Position);
        Assert.Equal(0, governor.PeakBytes);

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner source, DescriptorReadRequest _, CancellationToken __) =>
            ValueTask.FromResult(source.Borrow("first\n"u8.ToArray(),
                ByteReadResult.Failure(6, error, reachedEoF: false), canRetain: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SizeRejectedSourceBatchSkipsBothCopiesAndPreservesTheBorrowOutcome(bool readFails)
    {
        var memory = new MemoryGovernor(0);
        using var budget = memory.CreateScope();
        using var output = ByteMemoryBuilder.CreateUnaccounted(4).Append("#\n"u8);
        var destination = new SourceReadDestination(output, 6, budget);
        var consumed = new List<int>();
        var owner = new DescriptorReadBufferOwner(consumed.Add, budget);
        var content = "ab\ncd\nef\n"u8.ToArray();
        var error = new OperationError("read failed\n");
        var result = readFails ? ByteReadResult.Failure(content.Length, error, reachedEoF: false)
            : ByteReadResult.Success(content.Length, reachedEoF: true);

        var outcome = await DescriptorReader.ReadSourceAsync(owner, Read, destination, CancellationToken.None);

        Assert.Equal(readFails ? ByteReadResult.Failure(0, error, reachedEoF: false) : ByteReadResult.TooLarge, outcome);
        Assert.Equal([readFails ? 0 : 5], consumed);
        Assert.Equal("#\n"u8.ToArray(), output.ToMemory().ToArray());
        Assert.Equal(0, memory.PeakBytes);

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner source, DescriptorReadRequest _, CancellationToken __) =>
            ValueTask.FromResult(source.Borrow(content, result, canRetain: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceLookaheadRestartsAtTheAliasCursorBeforePublishingNewBytes(bool refuseGrowth)
    {
        var governor = new MemoryGovernor(refuseGrowth ? 2 : 16);
        using var budget = governor.CreateScope();
        using var output = new ByteMemoryBuilder(2, budget);
        var commits = new List<int>();
        var owner = new DescriptorReadBufferOwner(commits.Add, budget);
        byte[] source = [.. "ignored"u8, 0xff, 10, 0, 13, (byte)'x'];
        const int skipped = 7;
        var requests = 0;

        var reading = DescriptorReader.ReadSourceAsync(owner, Read, new SourceReadDestination(output, 64, budget),
            CancellationToken.None);
        if (refuseGrowth)
        {
            await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => reading.AsTask());
            Assert.Equal(new byte[] { 0xff, 10 }, output.ToMemory().ToArray());
            Assert.Equal(2, governor.ReservedBytes);
        }
        else
        {
            Assert.Equal(ByteReadResult.EndOfFile, await reading);
            Assert.Equal(source[skipped..], output.ToMemory().ToArray());
            Assert.Equal(source.Length - skipped, governor.ReservedBytes);
        }

        Assert.Equal(3, requests);
        Assert.Equal([0, skipped, 2, 3], commits);
        Assert.Equal(source.Length, owner.Position);
        Assert.True(owner.WasRetained);
        output.Dispose();
        Assert.Equal(0, governor.ReservedBytes);

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner descriptor, DescriptorReadRequest request,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(DescriptorReader.BufferSize, request.MaximumBytes);
            if (requests++ == 0)
            {
                Assert.Equal(1, request.MinimumBytes);
                return ValueTask.FromResult(descriptor.Borrow(source.AsMemory(0, skipped),
                    ByteReadResult.Success(skipped, reachedEoF: false), canRetain: true));
            }
            if (requests == 2)
            {
                Assert.Equal(skipped + 1, request.MinimumBytes);
                using (var alias = descriptor.Borrow(source.AsMemory(0, skipped),
                    ByteReadResult.Success(skipped, reachedEoF: false), canRetain: true))
                    alias.Consume(skipped);
                Assert.Equal(1, request.MinimumBytes);
                return ValueTask.FromResult(descriptor.Borrow(source.AsMemory(skipped, 3),
                    ByteReadResult.Success(3, reachedEoF: false), canRetain: true));
            }
            Assert.Equal(1, request.MinimumBytes);
            Assert.Equal(skipped + 2, descriptor.Position);
            var tail = source.AsMemory((int)descriptor.Position);
            return ValueTask.FromResult(descriptor.Borrow(tail,
                ByteReadResult.Success(tail.Length, reachedEoF: true), canRetain: true));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SourceGrowthAfterTheBorrowReusesOnlyImmutableHostBytes(bool canRetain)
    {
        byte[] input = [0xff, 13, 10, (byte)'b', 13];
        byte[] expected = [(byte)'#', 10, .. input];
        var memory = new MemoryGovernor(canRetain ? 0 : input.Length);
        using var budget = memory.CreateScope();
        using var output = ByteMemoryBuilder.CreateUnaccounted(2).Append("#\n"u8);
        var owner = new DescriptorReadBufferOwner(consumed => Assert.Equal(input.Length, consumed), budget);

        var result = await DescriptorReader.ReadSourceAsync(owner, Read, new SourceReadDestination(output, 64, budget),
            CancellationToken.None);

        Assert.Equal(ByteReadResult.EndOfFile, result);
        Assert.Equal(canRetain, owner.WasRetained);
        Assert.Equal(expected, output.ToMemory().ToArray());
        Assert.Equal(input.Length, owner.Position);
        Assert.Equal(canRetain ? 0 : input.Length, memory.PeakBytes);
        Assert.Equal(0, memory.ReservedBytes);

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner source, DescriptorReadRequest _, CancellationToken __)
        {
            var buffer = source.Borrow(input, ByteReadResult.Success(input.Length, reachedEoF: true), canRetain);
            if (!canRetain)
                buffer.ReleaseWith(() => Array.Clear(input));
            return ValueTask.FromResult(buffer);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SourceGrowthSettlesTheBorrowBeforeCancellationOrAdmission(bool canRetain, bool releaseFails)
    {
        byte[] input = "echo\n"u8.ToArray();
        var allowance = 2 + (canRetain ? 0 : input.Length);
        var memory = new MemoryGovernor(allowance);
        using var budget = memory.CreateScope();
        using var output = new ByteMemoryBuilder(2, budget).Append("#\n"u8);
        using var cancellation = new CancellationTokenSource();
        var consumed = new List<int>();
        var owner = new DescriptorReadBufferOwner(consumed.Add, budget);
        var releaseCalls = 0;
        var releaseFailure = new IOException("source borrow release failed");

        var read = DescriptorReader.ReadSourceAsync(owner, Read, new SourceReadDestination(output, 64, budget),
            cancellation.Token).AsTask();

        if (releaseFails)
            Assert.Same(releaseFailure, await Assert.ThrowsAsync<IOException>(() => read));
        else
            Assert.Equal(cancellation.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read)).CancellationToken);

        Assert.Equal([input.Length], consumed);
        Assert.Equal(input.Length, owner.Position);
        Assert.Equal(1, releaseCalls);
        Assert.Equal(canRetain, owner.WasRetained);
        Assert.Equal("#\n"u8.ToArray(), output.ToMemory().ToArray());
        Assert.Equal(2, memory.ReservedBytes);
        Assert.Equal(allowance, memory.PeakBytes);

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner source, DescriptorReadRequest _, CancellationToken __)
        {
            var buffer = source.Borrow(input, ByteReadResult.Success(input.Length, reachedEoF: true), canRetain);
            buffer.ReleaseWith(() =>
            {
                releaseCalls++;
                cancellation.Cancel();
                if (releaseFails)
                    throw releaseFailure;
            });
            return ValueTask.FromResult(buffer);
        }
    }

    [Fact]
    public void RetainingAnImmutableReadValidatesTheRangeAndCurrentBorrowBeforePublication()
    {
        byte[] bytes = [0xff, 13, 10];
        var result = ByteReadResult.Success(bytes.Length, reachedEoF: false);
        var owner = new DescriptorReadBufferOwner(_ => { }, new MemoryGovernor(0));
        var stale = owner.Borrow(bytes, result, canRetain: true);
        stale.Dispose();
        using var active = owner.Borrow(bytes, result, canRetain: true);

        Assert.Throws<ObjectDisposedException>(() => stale.Retain(bytes.Length + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => active.Retain(bytes.Length + 1));
        Assert.False(owner.WasRetained);

        var retained = active.Retain(2);
        Assert.True(owner.WasRetained);
        Assert.True(retained.Equals(bytes.AsMemory(0, 2)));
        active.Dispose();
        Assert.Equal(bytes[..2], retained.ToArray());
    }

    [Fact]
    public void ReadBufferConstructionChecksShapeBeforePublishingABorrow()
    {
        byte[] bytes = [0xff];
        var result = ByteReadResult.Success(bytes.Length, reachedEoF: true);
        var owner = new DescriptorReadBufferOwner(_ => { }, new MemoryGovernor(0));

        Assert.Throws<ArgumentException>("owner", () => new DescriptorReadBuffer(null, 0, bytes, result, canRetain: true));
        Assert.Throws<ArgumentException>("result", () => owner.Borrow(bytes, ByteReadResult.EndOfFile, canRetain: true));
        Assert.Throws<ArgumentException>("result", () => new DescriptorReadBuffer(owner, 0, bytes, ByteReadResult.EndOfFile, canRetain: true));

        using var active = owner.Borrow(bytes, result, canRetain: true);
        Assert.True(active.Content.Equals(bytes.AsMemory()));
    }

    [Fact]
    public void EmptyTerminalReadsAllowAnEmptyRetainedPrefix()
    {
        var eof = DescriptorReadBuffer.EndOfFile;
        var failure = DescriptorReadBuffer.Failure(ByteReadResult.ReadFailure);

        Assert.True(eof.Retain(0).IsEmpty);
        Assert.True(failure.Retain(0).IsEmpty);
        Assert.Throws<ArgumentOutOfRangeException>(() => eof.Retain(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => failure.Retain(-1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BorrowReleaseAttemptsEveryCallbackAndKeepsTheFirstException(bool commitFails)
    {
        var commitFailure = new IOException("Synthetic descriptor commit failure.");
        var releaseFailure = new InvalidOperationException("Synthetic release failure.");
        var events = new List<string>();
        var owner = new DescriptorReadBufferOwner(consumed =>
        {
            Assert.Equal(1, consumed);
            events.Add("commit");
            if (commitFails)
                throw commitFailure;
        }, new MemoryGovernor(0));
        var borrow = owner.Borrow(new byte[] { 0xff }, ByteReadResult.Success(1, reachedEoF: true), canRetain: true);
        borrow.Consume(1);
        borrow.ReleaseWith(() =>
        {
            events.Add("first release");
            throw releaseFailure;
        });
        borrow.ReleaseWith(() => events.Add("last release"));

        var failure = Record.Exception(borrow.Dispose);
        borrow.Dispose();

        Assert.Same(commitFails ? commitFailure : (Exception)releaseFailure, failure);
        Assert.Equal(["commit", "first release", "last release"], events);
        Assert.Equal(commitFails ? 0 : 1, owner.Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublicLineReadOwnsItsBatchWhenGivenAnExplicitDestination(bool canRetain)
    {
        const int OffsetBytes = 32 + sizeof(int);
        ReadOnlyMemory<byte> input = new byte[] { 0xff, 13, 10, (byte)'b', 13 };
        var expectedBytes = OffsetBytes + input.Length;
        var memory = new MemoryGovernor(expectedBytes);
        using var budget = memory.CreateScope();
        var owner = new DescriptorReadBufferOwner(consumed => Assert.Equal(input.Length, consumed), budget);

        var batch = await DescriptorReader.ReadLinesAsync(owner, Read, 2, budget, CancellationToken.None);

        Assert.False(owner.WasRetained);
        Assert.False(batch.Content.Equals(input));
        Assert.Equal(input.ToArray(), batch.Content.ToArray());
        Assert.Equal([3], batch.LineStartOffsets);
        Assert.True(batch.ReachedEoF);
        Assert.Equal(input.Length, owner.Position);
        Assert.Equal(expectedBytes, memory.PeakBytes);
        budget.Dispose();
        Assert.Equal(0, memory.ReservedBytes);

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner source, DescriptorReadRequest _, CancellationToken __) =>
            ValueTask.FromResult(source.Borrow(input, ByteReadResult.Success(input.Length, reachedEoF: true), canRetain));
    }

    [Theory]
    [InlineData(1, 2, 1)]
    [InlineData(2, 2, 2)]
    [InlineData(3, 2, 3)]
    [InlineData(3, DescriptorReader.BufferSize, 1)]
    public async Task ExtendedLineWindowKeepsOffsetsAndTheUnreadSuffix(int limit, int tailLength, int expectedRecords)
    {
        var governor = new MemoryGovernor(8 * DescriptorReader.BufferSize);
        await using var host = new MockFileSystem { MemoryBudget = governor };
        var first = new byte[DescriptorReader.BufferSize + 1];
        Array.Fill(first, (byte)'a');
        first[^2] = 13;
        first[^1] = 10;
        byte[] second = [0xff, 10];
        var tail = new byte[tailLength];
        Array.Fill(tail, (byte)'z');
        byte[] input = [.. first, .. second, .. tail];
        host.SetStandardInputBytes(input);
        using var owner = governor.CreateScope();

        var batch = await host.ReadLinesAsync(FileDescriptor.StdIn, limit, owner, CancellationToken.None);

        var expectedLength = expectedRecords switch
        {
            1 => first.Length,
            2 => first.Length + second.Length,
            _ => input.Length
        };
        Assert.Equal(input[..expectedLength], batch.Content.ToArray());
        Assert.Equal(new[] { first.Length, first.Length + second.Length }.Take(expectedRecords - 1), batch.LineStartOffsets);
        Assert.Equal(expectedRecords == 3, batch.ReachedEoF);
        var offsetBytes = expectedRecords == 1 ? 0 : 32 + sizeof(int) * (expectedRecords - 1);
        Assert.Equal(expectedLength + offsetBytes, governor.ReservedBytes);
        Assert.Equal(2, host.ReadCallCount);
        if (!batch.ReachedEoF)
        {
            var remainder = await host.TryReadAllBytesAsync(FileDescriptor.StdIn, input.Length,
                static _ => { }, owner, CancellationToken.None);
            Assert.Equal(input[expectedLength..], Assert.IsType<BoundedReadResult.Complete>(remainder).Content.ToArray());
        }
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task ExtendedLineReadRestartsWhenAnotherAliasConsumesTheExaminedPrefix()
    {
        var governor = new MemoryGovernor(1024);
        using var budget = governor.CreateScope();
        var position = 0;
        var owner = new DescriptorReadBufferOwner(consumed => position += consumed, budget);
        byte[] input = [.. "prefix"u8, (byte)'x', 10, 0xff, 13];
        var reads = 0;

        var batch = await DescriptorReader.ReadLinesAsync(input, Read, 2, budget, CancellationToken.None);

        Assert.Equal(new byte[] { (byte)'x', 10, 0xff, 13 }, batch.Content.ToArray());
        Assert.Equal(new[] { 2 }, batch.LineStartOffsets);
        Assert.True(batch.ReachedEoF);
        Assert.Equal(input.Length, position);
        Assert.Equal(2, reads);
        budget.Dispose();
        Assert.Equal(0, governor.ReservedBytes);

        ValueTask<DescriptorReadBuffer> Read(byte[] data, DescriptorReadRequest request, CancellationToken token)
        {
            var prefix = data.AsMemory(0, "prefix"u8.Length);
            token.ThrowIfCancellationRequested();
            if (reads++ == 0)
                return ValueTask.FromResult(owner.Borrow(prefix, ByteReadResult.Success(prefix.Length, false), canRetain: true));
            using (var alias = owner.Borrow(prefix, ByteReadResult.Success(prefix.Length, false), canRetain: true))
                alias.Consume(prefix.Length);
            Assert.Equal(1, request.MinimumBytes);
            var remaining = data.AsMemory(position);
            return ValueTask.FromResult(owner.Borrow(remaining, ByteReadResult.Success(remaining.Length, true), canRetain: true));
        }
    }

    [Theory]
    [InlineData(2, int.MaxValue, true)]
    [InlineData(1, int.MaxValue, false)]
    [InlineData(2, 4, false)]
    public async Task LineBatchIncludesUnterminatedTailOnlyAtEofWithRoom(int limit, int window, bool includesTail)
    {
        var governor = new MemoryGovernor(1024);
        await using var host = new MockFileSystem { MemoryBudget = governor, MaximumReadWindowBytes = window };
        byte[] first = [(byte)'a', 13, 10];
        byte[] tail = [0xff, 13];
        byte[] input = [.. first, .. tail];
        host.SetStandardInputBytes(input);
        using var owner = governor.CreateScope();

        var batch = await host.ReadLinesAsync(FileDescriptor.StdIn, limit, owner, CancellationToken.None);

        Assert.Equal(includesTail ? input : first, batch.Content.ToArray());
        Assert.Equal(includesTail ? [first.Length] : Array.Empty<int>(), batch.LineStartOffsets);
        Assert.Equal(includesTail, batch.ReachedEoF);
        Assert.Equal(includesTail ? input.Length + 32 + sizeof(int) : first.Length, governor.ReservedBytes);
        Assert.Equal(1, host.ReadCallCount);
        if (!includesTail)
        {
            var remaining = await host.ReadLinesAsync(FileDescriptor.StdIn, limit, owner, CancellationToken.None);
            Assert.Equal(tail, remaining.Content.ToArray());
            Assert.Empty(remaining.LineStartOffsets);
            Assert.True(remaining.ReachedEoF);
            Assert.Equal(2, host.ReadCallCount);
        }
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(4096, false)]
    public async Task TerminalLineBatchGrowsOutputToItsExactLength(int precedingBytes, bool readFirstLine)
    {
        var terminal = new byte[4097];
        terminal[0] = 0xff;
        terminal[2] = 13;
        terminal[3] = 10;
        terminal[^1] = (byte)'z';
        var expected = new byte[precedingBytes + terminal.Length - (readFirstLine ? 4 : 0)];
        terminal.AsSpan(readFirstLine ? 4 : 0).CopyTo(expected.AsSpan(precedingBytes));
        var expectedPeak = precedingBytes + terminal.Length + expected.Length;
        var governor = new MemoryGovernor(expectedPeak);
        using var owner = governor.CreateScope();
        var reads = 0;
        using var reader = AsyncLineReader.CreateStreaming((_, budget, _) =>
        {
            var final = ++reads == (precedingBytes == 0 ? 1 : 2);
            var content = ScopedMemory.Copy(final ? terminal : new byte[precedingBytes], budget);
            return ValueTask.FromResult(ReadResult.Success(content, final ? [4] : [], reachedEoF: final));
        }, CancellationToken.None, 2, owner);

        if (readFirstLine)
        {
            Assert.False(await reader.ReachedEof());
            Assert.Equal(terminal[..4], reader.ReadLine().Raw.ToArray());
        }

        var result = await reader.TryReadToEndAsync(expected.Length);

        var content = Assert.IsType<BoundedReadResult.Complete>(result).Content;
        Assert.Equal(expected, content.ToArray());
        Assert.True(MemoryMarshal.TryGetArray(content, out var segment));
        Assert.Equal(expected.Length, Assert.IsType<byte[]>(segment.Array).Length);
        Assert.Equal(precedingBytes == 0 ? 1 : 2, reads);
        Assert.Equal(expected.Length, governor.ReservedBytes);
        Assert.Equal(expectedPeak, governor.PeakBytes);
        reader.Dispose();
        Assert.Equal(expected.Length, governor.ReservedBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(int.MaxValue, false)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public async Task BorrowedWholeInputAdmitsOnlyTheExactResultAndAlreadyBufferedOffsets(int batchSize, bool readFirstLine)
    {
        const int LineLength = 32;
        var input = new byte[257 * LineLength + 3];
        for (var end = LineLength; end < input.Length; end += LineLength)
        {
            input[end - 2] = 13;
            input[end - 1] = 10;
        }
        input[^3] = 0xff;
        input[^2] = 13;
        var start = readFirstLine ? LineLength : 0;
        var expectedLength = input.Length - start;
        var offsets = readFirstLine ? MemoryCapacity.ArrayBackingBytes<int>(batchSize - 1) : 0;
        var governor = new MemoryGovernor(expectedLength + offsets);
        using var owner = governor.CreateScope();
        using var reader = AsyncLineReader.CreateStreaming(input, CancellationToken.None, batchSize, owner);

        if (readFirstLine)
        {
            Assert.False(await reader.ReachedEof());
            Assert.Equal(input[..LineLength], reader.ReadLine().Raw.ToArray());
            Assert.Equal(offsets, governor.ReservedBytes);
        }

        var result = await reader.TryReadToEndAsync(expectedLength);

        var content = Assert.IsType<BoundedReadResult.Complete>(result).Content;
        Assert.Equal(input[start..], content.ToArray());
        Assert.True(MemoryMarshal.TryGetArray(content, out var segment));
        var backing = Assert.IsType<byte[]>(segment.Array);
        Assert.Equal(expectedLength, backing.Length);
        Assert.NotSame(input, backing);
        Assert.True(await reader.ReachedEof());
        Assert.Equal(expectedLength, governor.ReservedBytes);
        Assert.Equal(expectedLength + offsets, governor.PeakBytes);
        reader.Dispose();
        Assert.Equal(expectedLength, governor.ReservedBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedBorrowedWholeInputRetainsTheFirstRejectedBatch(bool refuseMemory)
    {
        byte[] input = "first\nsecond-continued\nlast\n"u8.ToArray();
        var governor = new MemoryGovernor(refuseMemory ? 20 : 1024);
        using var owner = governor.CreateScope();
        using var reader = AsyncLineReader.CreateStreaming(input, CancellationToken.None, 1, owner);

        if (refuseMemory)
            await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => reader.TryReadToEndAsync(input.Length).AsTask());
        else
            Assert.IsType<BoundedReadResult.TooLarge>(await reader.TryReadToEndAsync(7));

        Assert.Equal(0, governor.ReservedBytes);
        Assert.False(await reader.ReachedEof());
        Assert.Equal("second-continued\n"u8.ToArray(), reader.ReadLine().Raw.ToArray());
        Assert.Equal("last\n"u8.ToArray(), (await reader.ReadToEndAsync()).ToArray());
        Assert.True(await reader.ReachedEof());
    }

    [Fact]
    public async Task CanceledBorrowedWholeInputLeavesBufferedLinesAvailable()
    {
        var governor = new MemoryGovernor(1024);
        using var owner = governor.CreateScope();
        using var cancellation = new CancellationTokenSource();
        using var reader = AsyncLineReader.CreateStreaming("first\nnext\nlast"u8.ToArray(), cancellation.Token, 2, owner);
        Assert.False(await reader.ReachedEof());
        var offsets = governor.ReservedBytes;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.TryReadToEndAsync().AsTask());

        Assert.Equal(offsets, governor.ReservedBytes);
        Assert.Equal("first\n"u8.ToArray(), reader.ReadLine().Raw.ToArray());
        Assert.Equal("next\n"u8.ToArray(), reader.ReadLine().Raw.ToArray());
        reader.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThrownRecordLimitPropagatesWithoutRetainingAReadFailure(bool wholeInput)
    {
        var governor = new MemoryGovernor(1024);
        using var owner = governor.CreateScope();
        var limit = new ByteMemoryBuilder.LimitExceededException();
        var reads = 0;
        using var reader = AsyncLineReader.CreateStreaming((_, budget, _) =>
        {
            var content = ScopedMemory.Copy("last"u8.ToArray(), budget);
            return ++reads == 1
                ? ValueTask.FromException<ReadResult>(limit)
                : ValueTask.FromResult(ReadResult.Success(content, [], reachedEoF: true));
        }, CancellationToken.None, 1, owner);

        var caught = await Assert.ThrowsAsync<ByteMemoryBuilder.LimitExceededException>(() => wholeInput
            ? reader.TryReadToEndAsync().AsTask()
            : reader.ReachedEof().AsTask());
        Assert.Same(limit, caught);
        Assert.Equal(0, governor.ReservedBytes);

        Assert.False(await reader.ReachedEof());
        Assert.Equal("last"u8.ToArray(), reader.ReadLine().Raw.ToArray());
        Assert.True(await reader.ReachedEof());
        Assert.Equal(2, reads);
        reader.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task ReportedLineFailureRemainsTerminalAcrossBothReaderEntries()
    {
        var governor = new MemoryGovernor(1024);
        using var owner = governor.CreateScope();
        var error = new OperationError("line read failed\n");
        var reads = 0;
        using var reader = AsyncLineReader.CreateStreaming((_, budget, _) =>
        {
            if (++reads == 1)
            {
                var content = ScopedMemory.Copy("first\n"u8.ToArray(), budget);
                return ValueTask.FromResult(ReadResult.Success(content, [], reachedEoF: false));
            }
            Assert.Equal(2, reads);
            return ValueTask.FromResult(ReadResult.Failure(error));
        }, CancellationToken.None, 1, owner);

        Assert.False(await reader.ReachedEof());
        Assert.Equal("first\n"u8.ToArray(), reader.ReadLine().Raw.ToArray());
        var lookahead = await Assert.ThrowsAsync<ShellDescriptorReadException>(() => reader.ReachedEof().AsTask());
        Assert.Equal(error, lookahead.Error);

        var whole = Assert.IsType<BoundedReadResult.Failed>(await reader.TryReadToEndAsync());
        Assert.Equal(ByteReadResult.Failure(0, error, reachedEoF: false), whole.Failure);
        var repeated = await Assert.ThrowsAsync<ShellDescriptorReadException>(() => reader.ReachedEof().AsTask());
        Assert.Equal(error, repeated.Error);
        Assert.Equal(2, reads);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WholeLineReadReleasesConsumedBatchesBeforeRefill(bool readFirstLine, bool finalDataIsEof)
    {
        var governor = new MemoryGovernor(16 * 1024);
        using var owner = governor.CreateScope();
        var first = new byte[4096];
        first[0] = 0xff;
        first[^2] = 13;
        first[^1] = 10;
        var second = new byte[4096];
        second[^1] = (byte)'a';
        IMemoryReservation? lastBatch = null;
        var next = 0;
        using var reader = AsyncLineReader.CreateStreaming((_, budget, _) =>
        {
            if (lastBatch is { } consumed)
                Assert.Equal(0, consumed.Bytes);
            if (++next == 3)
                return ValueTask.FromResult(ReadResult.EndOfFile);
            var content = ScopedMemory.Copy(next == 1 ? first : second, budget, out lastBatch);
            return ValueTask.FromResult(ReadResult.Success(content, [], reachedEoF: next == 2 && finalDataIsEof));
        }, CancellationToken.None, 1, owner);

        if (readFirstLine)
        {
            Assert.False(await reader.ReachedEof());
            Assert.Equal(first, reader.ReadLine().Raw.ToArray());
            Assert.Equal(4096, Assert.IsAssignableFrom<IMemoryReservation>(lastBatch).Bytes);
        }

        var result = await reader.TryReadToEndAsync(8192);

        byte[] expected = readFirstLine ? second : [.. first, .. second];
        Assert.Equal(expected, Assert.IsType<BoundedReadResult.Complete>(result).Content.ToArray());
        Assert.Equal(finalDataIsEof ? 2 : 3, next);
        Assert.Equal(0, Assert.IsAssignableFrom<IMemoryReservation>(lastBatch).Bytes);
        Assert.True(await reader.ReachedEof());
        Assert.Equal(expected.Length, governor.ReservedBytes);
        reader.Dispose();
        Assert.Equal(expected.Length, governor.ReservedBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    public async Task SmallResultsRetainOnlyTheirBytes(int byteCount, bool finalRead)
    {
        const int maximumBytes = 8192;
        var memory = new MemoryGovernor(maximumBytes + byteCount);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory };
        byte[] expected = byteCount == 0 ? [] : [0xff];
        if (byteCount > 0)
            host.EnqueueByteReadResult(expected, ByteReadResult.Success(byteCount, finalRead));
        if (byteCount == 0 || !finalRead)
            host.EnqueueByteReadResult(ReadOnlyMemory<byte>.Empty, ByteReadResult.EndOfFile);
        var charges = new List<(int Bytes, long Reserved)>();

        using (var destination = memory.CreateScope())
        {
            var result = await host.TryReadAllBytesAsync(new(71), maximumBytes,
                count => charges.Add((count, memory.ReservedBytes)), destination, CancellationToken.None);
            var content = Assert.IsType<BoundedReadResult.Complete>(result).Content;
            Assert.Equal(expected, content.ToArray());
            Assert.True(MemoryMarshal.TryGetArray(content, out var segment));
            Assert.Equal(byteCount, Assert.IsType<byte[]>(segment.Array).Length);
            Assert.Equal(byteCount, memory.ReservedBytes);
        }

        Assert.Equal(finalRead ? [(byteCount, (long)maximumBytes)] : [(1, maximumBytes), (0, maximumBytes)], charges);
        Assert.Equal(maximumBytes + byteCount, memory.PeakBytes);
        Assert.Equal(0, memory.ReservedBytes);
        Assert.Empty(host.CloseRequests);
    }

    [Fact]
    public async Task FragmentedInputFitsTheSameAllowanceAsATerminalRead()
    {
        const int maximumBytes = 8192;
        const int resultBytes = 4096;
        const int chunkBytes = 64;
        var memory = new MemoryGovernor(maximumBytes + resultBytes);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory };
        var input = new byte[resultBytes];
        for (var offset = 0; offset < input.Length; offset++)
            input[offset] = (byte)offset;
        for (var offset = 0; offset < input.Length; offset += chunkBytes)
            host.EnqueueByteReadResult(input.AsMemory(offset, chunkBytes),
                ByteReadResult.Success(chunkBytes, offset + chunkBytes == input.Length));

        var charges = new List<int>();
        using (var destination = memory.CreateScope())
        {
            var result = await host.TryReadAllBytesAsync(new(71), maximumBytes, charges.Add, destination, CancellationToken.None);
            Assert.Equal(input, Assert.IsType<BoundedReadResult.Complete>(result).Content.ToArray());
            Assert.Equal(resultBytes, memory.ReservedBytes);
        }
        Assert.Equal(Enumerable.Repeat(chunkBytes, resultBytes / chunkBytes), charges);
        Assert.Equal(maximumBytes + resultBytes, memory.PeakBytes);
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Theory]
    [InlineData(8192)]
    [InlineData(1024)]
    public async Task CompletingAFullFirstBufferTransfersItsReservation(int chunkBytes)
    {
        const int length = 8192;
        var input = Enumerable.Range(0, length).Select(index => (byte)(index % 256)).ToArray();
        var memory = new MemoryGovernor(length);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory };
        for (var offset = 0; offset < input.Length; offset += chunkBytes)
            host.EnqueueByteReadResult(input.AsMemory(offset, chunkBytes),
                ByteReadResult.Success(chunkBytes, offset + chunkBytes == input.Length));

        var charges = new List<int>();
        using (var destination = memory.CreateScope())
        {
            var result = await host.TryReadAllBytesAsync(new(71), length, charges.Add, destination, CancellationToken.None);
            var content = Assert.IsType<BoundedReadResult.Complete>(result).Content;
            Assert.Equal(input, content.ToArray());
            Assert.True(MemoryMarshal.TryGetArray(content, out var segment));
            Assert.Equal(length, Assert.IsType<byte[]>(segment.Array).Length);
            Assert.Equal(length, memory.ReservedBytes);
        }

        Assert.Equal(Enumerable.Repeat(chunkBytes, length / chunkBytes), charges);
        Assert.Equal(length, memory.PeakBytes);
        Assert.Equal(0, memory.ReservedBytes);
        Assert.Empty(host.CloseRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalGrowthAdmitsAnExactResult(bool finalDataIsEof)
    {
        const int readBufferBytes = 8192;
        const int tailBytes = 37;
        var input = Enumerable.Range(0, readBufferBytes + tailBytes).Select(index => (byte)(index % 251)).ToArray();
        var memory = new MemoryGovernor(2L * readBufferBytes + input.Length);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory };
        host.EnqueueByteReadResult(input.AsMemory(0, readBufferBytes), ByteReadResult.Success(readBufferBytes, reachedEoF: false));
        host.EnqueueByteReadResult(input.AsMemory(readBufferBytes), ByteReadResult.Success(tailBytes, finalDataIsEof));
        if (!finalDataIsEof)
            host.EnqueueByteReadResult(ReadOnlyMemory<byte>.Empty, ByteReadResult.EndOfFile);

        var charges = new List<int>();
        using (var destination = memory.CreateScope())
        {
            var result = await host.TryReadAllBytesAsync(new(71), input.Length, charges.Add, destination, CancellationToken.None);
            var content = Assert.IsType<BoundedReadResult.Complete>(result).Content;
            Assert.Equal(input, content.ToArray());
            Assert.True(MemoryMarshal.TryGetArray(content, out var segment));
            Assert.Equal(input.Length, Assert.IsType<byte[]>(segment.Array).Length);
            Assert.Equal(input.Length, memory.ReservedBytes);
        }

        Assert.Equal(finalDataIsEof ? new[] { readBufferBytes, tailBytes } : [readBufferBytes, tailBytes, 0], charges);
        Assert.Equal(memory.LimitBytes, memory.PeakBytes);
        Assert.Equal(0, memory.ReservedBytes);
        Assert.Empty(host.CloseRequests);
    }

    [Fact]
    public async Task OutputGrowthRefusalReleasesBothReadBuffers()
    {
        const int readBufferBytes = 8192;
        const int maximumBytes = 2 * readBufferBytes;
        var memory = new MemoryGovernor(3 * readBufferBytes);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory };
        host.EnqueueByteReadResult(new byte[readBufferBytes], ByteReadResult.Success(readBufferBytes, reachedEoF: false));
        host.EnqueueByteReadResult("x"u8.ToArray(), ByteReadResult.Success(1, reachedEoF: true));
        var charges = new List<int>();
        using var destination = memory.CreateScope();

        // Growth needs the scratch, the existing result and the exact replacement at the same time.
        await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => host.TryReadAllBytesAsync(
            new(71), maximumBytes, charges.Add, destination, CancellationToken.None).AsTask());

        Assert.Equal([readBufferBytes, 1], charges);
        Assert.Equal(2 * readBufferBytes, memory.PeakBytes);
        Assert.Equal(0, memory.ReservedBytes);
        Assert.Empty(host.CloseRequests);
    }

    [Fact]
    public async Task CancellationDuringResultAdmissionPreventsPublication()
    {
        const int maximumBytes = 8192;
        var memory = new MemoryGovernor(16 * 1024);
        var budget = new CountingMemoryBudget(memory);
        using var cancellation = new CancellationTokenSource();
        var host = new TestOperationVisitor([]) { MemoryBudget = budget };
        host.EnqueueByteReadResult("x"u8.ToArray(), ByteReadResult.Success(1, reachedEoF: true));
        var readAccounted = false;
        budget.ReservationUpdated += () =>
        {
            if (readAccounted)
                cancellation.Cancel();
        };
        using var destination = budget.CreateScope();

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.TryReadAllBytesAsync(
            new(71), maximumBytes, _ => readAccounted = true, destination, cancellation.Token).AsTask());

        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.True(readAccounted);
        Assert.Equal(maximumBytes + 1, memory.PeakBytes);
        Assert.Equal(0, memory.ReservedBytes);
        Assert.Empty(host.CloseRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteInputPreservesBytesAndFinalData(bool finalDataIsEof)
    {
        var memory = new MemoryGovernor(64);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory };
        host.EnqueueByteReadResult(new byte[] { 0xff, 13, 10 }, ByteReadResult.Success(3, reachedEoF: false));
        host.EnqueueByteReadResult(new byte[] { 0, 0xc3, 0xa9 }, ByteReadResult.Success(3, finalDataIsEof));
        if (!finalDataIsEof)
            host.EnqueueByteReadResult(ReadOnlyMemory<byte>.Empty, ByteReadResult.EndOfFile);
        var charged = new List<int>();

        using (var destination = memory.CreateScope())
        {
            var result = await host.TryReadAllBytesAsync(new(71), 6, charged.Add, destination, CancellationToken.None);
            Assert.Equal(new byte[] { 0xff, 13, 10, 0, 0xc3, 0xa9 }, Assert.IsType<BoundedReadResult.Complete>(result).Content.ToArray());
            Assert.Equal(6, memory.ReservedBytes);
        }
        Assert.Equal(0, memory.ReservedBytes);
        Assert.Equal(finalDataIsEof ? new[] { 3, 3 } : [3, 3, 0], charged);
        Assert.Empty(host.CloseRequests);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(0, true, true)]
    [InlineData(1, false, false)]
    [InlineData(1, false, true)]
    [InlineData(1, true, false)]
    [InlineData(1, true, true)]
    public void FailedWholeReadRejectsSuccessfulOutcomes(int bytesRead, bool reachedEoF, bool replace)
    {
        var outcome = bytesRead == 0 ? ByteReadResult.EndOfFile : ByteReadResult.Success(bytesRead, reachedEoF);
        var original = new BoundedReadResult.Failed(Failure: ByteReadResult.ReadFailure);

        Assert.Throws<ArgumentException>("Failure", () => replace
            ? original with { Failure = outcome }
            : new BoundedReadResult.Failed(Failure: outcome));
        Assert.Equal(ByteReadResult.ReadFailure, original.Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedWholeReadRetainsPartialFailureThroughRecordConstructionAndReplacement(bool reachedEoF)
    {
        var originalError = new OperationError("Sample read error\r\n") { Kind = OperationErrorKind.PermissionDenied };
        var replacementError = new OperationError("Replacement read error\n");
        var partial = ByteReadResult.Failure(3, originalError, reachedEoF);
        var replacement = ByteReadResult.Failure(5, replacementError, !reachedEoF);
        var original = new BoundedReadResult.Failed(Failure: partial);
        var updated = original with { Failure = replacement };

        original.Deconstruct(Failure: out var before);
        updated.Deconstruct(Failure: out var after);
        Assert.Equal(partial, before);
        Assert.Equal(replacement, after);
        Assert.Equal(new BoundedReadResult.Failed(Failure: replacement), updated);
        Assert.Equal(originalError, Assert.Throws<ShellDescriptorReadException>(() => original.GetContentOrThrow()).Error);
        Assert.Equal(replacementError, Assert.Throws<ShellDescriptorReadException>(() => updated.GetContentOrThrow()).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureDiscardsPartialInputAndRetainsReadOutcome(bool includesBytes)
    {
        var host = new TestOperationVisitor([]);
        host.EnqueueByteReadResult("prefix"u8.ToArray(), ByteReadResult.Success(6, reachedEoF: false));
        var failure = ByteReadResult.Failure(includesBytes ? 1 : 0, error: new OperationError("read error\n"), reachedEoF: false);
        host.EnqueueByteReadResult(includesBytes ? "x"u8.ToArray() : [], failure);
        var charged = new List<int>();

        var result = await host.TryReadAllBytesAsync(new(71), 6, charged.Add, host.MemoryBudget, CancellationToken.None);

        Assert.Equal(failure, Assert.IsType<BoundedReadResult.Failed>(result).Failure);
        Assert.Equal([6], charged);
        Assert.Empty(host.CloseRequests);
    }

    [Fact]
    public async Task AlreadyCanceledRawCopySkipsTheHostRequest()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        byte[] destination = [0x55];
        var reads = 0;

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await DescriptorReader.CopyAsync(0, Read, destination, cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(0, reads);
        Assert.Equal(new byte[] { 0x55 }, destination);

        ValueTask<DescriptorReadBuffer> Read(int _, DescriptorReadRequest __, CancellationToken ___)
        {
            reads++;
            return ValueTask.FromResult(DescriptorReadBuffer.EndOfFile);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledRawCopyReleasesTheReturnedBorrowWithoutWriting(bool suspended)
    {
        using var cancellation = new CancellationTokenSource();
        var governor = new MemoryGovernor(0);
        var consumed = new List<int>();
        var owner = new DescriptorReadBufferOwner(consumed.Add, governor);
        var reply = new TaskCompletionSource<DescriptorReadBuffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] input = [0xff, 13, 0, 10];
        byte[] destination = [0x55, 0x55, 0x55, 0x55, 0x55];
        var releases = 0;
        var reads = 0;

        var read = CopyAsync(cancellation.Token);
        var waitedForBorrow = true;
        if (suspended)
        {
            cancellation.Cancel();
            waitedForBorrow = !read.IsCompleted;
            reply.SetResult(Borrow());
        }
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.True(waitedForBorrow);
        Assert.Equal(1, reads);
        Assert.Equal(1, releases);
        Assert.Equal([0], consumed);
        Assert.Equal(0, owner.Position);
        Assert.Equal(Enumerable.Repeat((byte)0x55, 5), destination);

        Assert.Equal(ByteReadResult.Success(4, reachedEoF: true), await CopyAsync(CancellationToken.None));
        Assert.Equal([0, 4], consumed);
        Assert.Equal(2, releases);
        Assert.Equal(4, owner.Position);
        Assert.Equal(new byte[] { 0xff, 13, 0, 10, 0x55 }, destination);
        Assert.Equal(0, governor.PeakBytes);

        async Task<ByteReadResult> CopyAsync(CancellationToken token) =>
            await DescriptorReader.CopyAsync(owner, Read, destination, token);

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner _, DescriptorReadRequest request, CancellationToken token)
        {
            reads++;
            Assert.Equal(destination.Length, request.MaximumBytes);
            if (token == CancellationToken.None)
                return ValueTask.FromResult(Borrow());

            Assert.Equal(cancellation.Token, token);
            if (suspended)
                return new ValueTask<DescriptorReadBuffer>(reply.Task);
            var borrow = Borrow();
            cancellation.Cancel();
            return ValueTask.FromResult(borrow);
        }

        DescriptorReadBuffer Borrow()
        {
            var remaining = input.AsMemory((int)owner.Position);
            var buffer = owner.Borrow(remaining, ByteReadResult.Success(remaining.Length, reachedEoF: true), canRetain: false);
            buffer.ReleaseWith(() => releases++);
            return buffer;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncanceledRawCopyPreservesEofAndFailureWithBytes(bool hasFailure)
    {
        var governor = new MemoryGovernor(0);
        var consumed = new List<int>();
        var owner = new DescriptorReadBufferOwner(consumed.Add, governor);
        byte[] destination = [0x55, 0x55, 0x55];
        var outcome = hasFailure
            ? ByteReadResult.Failure(2, new OperationError("read error\n"), reachedEoF: true)
            : ByteReadResult.EndOfFile;

        var result = await DescriptorReader.CopyAsync(owner, Read, destination, CancellationToken.None);

        Assert.Equal(outcome, result);
        Assert.Equal(hasFailure ? new byte[] { 0xff, 13, 0x55 } : [0x55, 0x55, 0x55], destination);
        Assert.Equal(hasFailure ? new[] { 2 } : Array.Empty<int>(), consumed);
        Assert.Equal(outcome.BytesRead, owner.Position);
        Assert.Equal(0, governor.PeakBytes);

        ValueTask<DescriptorReadBuffer> Read(DescriptorReadBufferOwner source, DescriptorReadRequest _, CancellationToken __) =>
            ValueTask.FromResult(hasFailure
                ? source.Borrow(new byte[] { 0xff, 13 }, outcome, canRetain: false)
                : DescriptorReadBuffer.EndOfFile);
    }

    [Fact]
    public async Task WholeInputCancellationPreservesThePreviouslyCommittedPrefix()
    {
        using var cancellation = new CancellationTokenSource();
        var governor = new MemoryGovernor(1024);
        await using var host = new MockFileSystem { MaximumReadWindowBytes = 3, MemoryBudget = governor };
        host.SetStandardInput("abcdef");
        host.BeforeReadBuffer = _ =>
        {
            if (host.ReadCallCount == 2)
                cancellation.Cancel();
        };
        using var budget = governor.CreateScope();
        var charges = new List<int>();

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.TryReadAllBytesAsync(
            FileDescriptor.StdIn, 6, charges.Add, budget, cancellation.Token).AsTask());

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal([3], charges);
        Assert.Equal(2, host.ReadCallCount);
        Assert.Equal(0, governor.ReservedBytes);

        var remaining = new byte[3];
        Assert.Equal(ByteReadResult.Success(3, reachedEoF: true),
            await host.ReadBytesAsync(FileDescriptor.StdIn, remaining, CancellationToken.None));
        Assert.Equal("def"u8.ToArray(), remaining);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ExcessInputUsesBoundedRequestsAndOneExcessByte()
    {
        var host = new MockFileSystem();
        host.SetStandardInputBytes(new byte[9000]);
        var requests = new List<int>();
        host.BeforeReadBuffer = buffer => requests.Add(buffer);

        var result = await host.TryReadAllBytesAsync(FileDescriptor.StdIn, 8200, host.MemoryBudget, CancellationToken.None);

        Assert.IsType<BoundedReadResult.TooLarge>(result);
        Assert.Equal([8192, 9], requests);
        Assert.Equal(2, host.ReadCallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ZeroLimitDistinguishesEmptyFromNonemptyInput(bool hasInput)
    {
        var host = new MockFileSystem();
        host.SetStandardInput(hasInput ? "x" : "");
        var requests = new List<int>();
        host.BeforeReadBuffer = buffer => requests.Add(buffer);

        var result = await host.TryReadAllBytesAsync(FileDescriptor.StdIn, 0, host.MemoryBudget, CancellationToken.None);

        if (hasInput)
            Assert.IsType<BoundedReadResult.TooLarge>(result);
        else
            Assert.True(Assert.IsType<BoundedReadResult.Complete>(result).Content.IsEmpty);
        Assert.Equal([1], requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationDoesNotPublishOrContinueReading(bool beforeRead)
    {
        using var cancellation = new CancellationTokenSource();
        var host = new MockFileSystem();
        host.SetStandardInput("data");
        if (beforeRead)
            cancellation.Cancel();
        else
            host.BeforeRead = cancellation.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.TryReadAllBytesAsync(FileDescriptor.StdIn, 4, host.MemoryBudget, cancellation.Token).AsTask());

        Assert.Equal(beforeRead ? 0 : 1, host.ReadCallCount);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(8192)]
    public async Task AccountingCancellationPreventsFinalPublication(int width)
    {
        using var cancellation = new CancellationTokenSource();
        var memory = new MemoryGovernor(width + 1);
        var host = new TestOperationVisitor([]) { MemoryBudget = memory };
        host.EnqueueByteReadResult(new byte[width], ByteReadResult.Success(width, reachedEoF: true));
        using var owner = memory.CreateScope();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.TryReadAllBytesAsync(new(71), width, _ => cancellation.Cancel(), owner, cancellation.Token).AsTask());

        Assert.Equal(0, memory.ReservedBytes);
        Assert.Empty(host.CloseRequests);
    }

    [Fact]
    public async Task AccountingRejectionStopsBeforeAnotherRead()
    {
        var host = new MockFileSystem();
        host.SetStandardInputBytes(new byte[9000]);
        var rejection = new InvalidOperationException("budget exhausted");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.TryReadAllBytesAsync(FileDescriptor.StdIn, 9000, _ => throw rejection, host.MemoryBudget, CancellationToken.None).AsTask());

        Assert.Same(rejection, error);
        Assert.Equal(1, host.ReadCallCount);
    }
}
