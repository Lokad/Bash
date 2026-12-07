using Lokad.Bash.Files;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class SourceReadCompletionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EngineSourceCompletionReportsItsFilledDestination(bool finalBytesHaveEof)
    {
        var host = new TestOperationVisitor([]);
        var descriptor = new FileDescriptor(10);
        using var owner = host.MemoryBudget.CreateScope();
        using var output = new ByteMemoryBuilder(0, owner);
        ReadLineOperation? request = null;
        var completion = ReadLineOperation.ReadSourceAsync(operation => request = Assert.IsType<ReadLineOperation>(operation),
            descriptor, limit: 2, new SourceReadDestination(output, MaximumBytes: 64, StagingBudget: owner));
        Assert.NotNull(request);

        var bytes = "ordinary source bytes\n"u8.ToArray();
        host.EnqueueByteReadResult(bytes, ByteReadResult.Success(bytes.Length, finalBytesHaveEof));
        if (!finalBytesHaveEof)
            host.EnqueueByteReadResult(ReadOnlyMemory<byte>.Empty, ByteReadResult.EndOfFile);

        await ShellOperationDispatcher.DispatchAsync(request, host, CancellationToken.None);
        var reply = await completion;
        Assert.Equal(SourceReadKind.FilledDestination, reply.Kind);
        Assert.True(reply.Outcome.ReachedEoF);
        Assert.True(reply.PendingLineBytes.IsEmpty);
        Assert.Equal(bytes, output.ToMemory().ToArray());
        Assert.Throws<InvalidOperationException>(() => request.SetResult(ReadResult.EndOfFile));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SteppedSourceCompletionSeparatesBareEofFromTheLastBatch(bool hasBatch)
    {
        using var owner = new MemoryGovernor(1024).CreateScope();
        using var output = new ByteMemoryBuilder(0, owner);
        ReadLineOperation? request = null;
        var completion = ReadLineOperation.ReadSourceAsync(operation => request = Assert.IsType<ReadLineOperation>(operation),
            new FileDescriptor(10), limit: 2, new SourceReadDestination(output, MaximumBytes: 64, StagingBudget: owner));
        Assert.NotNull(request);
        ReadOnlyMemory<byte> bytes = hasBatch ? "selected=stepped\n"u8.ToArray() : ReadOnlyMemory<byte>.Empty;

        request.SetResult(hasBatch ? ReadResult.Success(bytes, [], reachedEoF: true) : ReadResult.EndOfFile);
        var reply = await completion;
        Assert.Equal(hasBatch ? SourceReadKind.SteppedBatch : SourceReadKind.EndOfFile, reply.Kind);
        Assert.True(reply.Outcome.ReachedEoF);
        Assert.Equal(bytes, reply.PendingLineBytes);
        Assert.True(output.ToMemory().IsEmpty);
    }

    [Fact]
    public async Task NonterminalStagedFillContinuesAtTheSameDestination()
    {
        var state = new Eval(Parser.Parse("source ./item"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var descriptor = new FileDescriptor(10);
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep(token));
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));

        var staged = Assert.IsType<ReadLineOperation>(await state.GetNextStep(token));
        var destination = Assert.IsType<SourceReadDestination>(staged.SourceDestination);
        destination.Buffer.Append("sel"u8);
        staged.SetSourceOutcome(ByteReadResult.Success(3, reachedEoF: false));

        var stepped = Assert.IsType<ReadLineOperation>(await state.GetNextStep(token));
        Assert.Equal(descriptor, stepped.FileDescriptor);
        Assert.Same(destination.Buffer, Assert.IsType<SourceReadDestination>(stepped.SourceDestination).Buffer);
        stepped.SetResult(ReadResult.Success("ected=joined"u8.ToArray(), [], reachedEoF: true));
        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep(token));
        Assert.Equal(descriptor, close.Descriptor);
        Assert.False(state.Variables.ContainsKey("selected"));
        close.SetResult(null);

        Assert.Null(await state.GetNextStep(token));
        Assert.Equal(ShellValue.FromText("joined"), state.Variables["selected"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SteppedSourceReleasesEachBatchAndClosesBeforeEvaluating(bool finalBytesHaveEof)
    {
        var state = new Eval(Parser.Parse("source ./item"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var descriptor = new FileDescriptor(10);
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep(token));
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));

        var first = Assert.IsType<ReadLineOperation>(await state.GetNextStep(token));
        Assert.Equal(descriptor, first.FileDescriptor);
        var firstBudget = Assert.IsAssignableFrom<IMemoryBudget>(first.DestinationBudget);
        using var firstBacking = firstBudget.Reserve(16);
        first.SetResult(ReadResult.Success("selected=first\n"u8.ToArray(), [], reachedEoF: false));

        var second = Assert.IsType<ReadLineOperation>(await state.GetNextStep(token));
        Assert.Equal(descriptor, second.FileDescriptor);
        Assert.Equal(0, firstBacking.Bytes);
        var secondBudget = Assert.IsAssignableFrom<IMemoryBudget>(second.DestinationBudget);
        using var secondBacking = secondBudget.Reserve(16);
        second.SetResult(ReadResult.Success("selected+=-second"u8.ToArray(), [], reachedEoF: finalBytesHaveEof));

        if (!finalBytesHaveEof)
        {
            var eof = Assert.IsType<ReadLineOperation>(await state.GetNextStep(token));
            Assert.Equal(descriptor, eof.FileDescriptor);
            Assert.Equal(0, secondBacking.Bytes);
            eof.SetResult(ReadResult.EndOfFile);
        }

        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep(token));
        Assert.Equal(descriptor, close.Descriptor);
        Assert.Equal(0, secondBacking.Bytes);
        Assert.False(state.Variables.ContainsKey("selected"));
        close.SetResult(null);

        Assert.Null(await state.GetNextStep(token));
        Assert.Equal(ShellValue.FromText("first-second"), state.Variables["selected"]);
        Assert.Equal(0, state.LastExitCode);
    }

    [Fact]
    public async Task SourceSearchSkipsUnavailableCandidatesAndClosesTheSelectedFile()
    {
        var state = new Eval(Parser.Parse("PATH=first::second; source item argument"));
        var first = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        Assert.Equal("/first/item", first.Path.Path);
        first.SetResult(FileOpenResult.Failed(new OperationError("Permission denied\n")
            { Kind = OperationErrorKind.PermissionDenied }));
        var current = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        Assert.Equal("/item", current.Path.Path);
        current.SetResult(FileOpenResult.Failed(new OperationError("No such file or directory\n")
            { Kind = OperationErrorKind.NotFound }));
        var second = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        Assert.Equal("/second/item", second.Path.Path);
        var descriptor = new FileDescriptor(10);
        second.SetResult(FileOpenResult.Opened(descriptor, readSize: null));

        var read = Assert.IsType<ReadLineOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, read.FileDescriptor);
        Assert.Equal(128, read.Limit);
        var oversizedBatch = ReadResult.Success(Utf8Text.Encode(new string('\n', read.Limit + 1)),
            Enumerable.Range(1, read.Limit).ToArray(), reachedEoF: false);
        Assert.Throws<InvalidOperationException>(() => read.SetResult(oversizedBatch));
        read.SetResult(ReadResult.Success("selected=$1"u8.ToArray(), [], reachedEoF: true));
        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, close.Descriptor);
        Assert.False(state.Variables.ContainsKey("selected"));
        close.SetResult(null);

        Assert.Null(await state.GetNextStep());
        Assert.Equal(ShellValue.FromText("argument"), state.Variables["selected"]);
        Assert.Equal(0, state.LastExitCode);
    }

    [Fact]
    public async Task SourceSearchReusesCandidateStorageAndTheCurrentDirectoryMiss()
    {
        var directories = Enumerable.Range(0, 32).Select(index => $"dir{index:00}").ToArray();
        var state = new Eval(Parser.Parse("PATH=:" + string.Join(':', directories) + ": source item"));
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;
        var missing = FileOpenResult.Failed(new OperationError("No such file or directory\n")
            { Kind = OperationErrorKind.NotFound });

        var current = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        Assert.Equal("/item", current.Path.Path);
        current.SetResult(missing);
        long? admitted = null;
        foreach (var directory in directories)
        {
            var candidate = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
            Assert.Equal($"/{directory}/item", candidate.Path.Path);
            admitted ??= governor.ReservedBytes;
            Assert.Equal(admitted.Value, governor.ReservedBytes);
            candidate.SetResult(missing);
        }

        var diagnostic = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal("line 1: item: No such file or directory\n"u8.ToArray(), diagnostic.Content.ToArray());
        diagnostic.SetResult(DescriptorWriteResult.Open);
        Assert.Null(await state.GetNextStep());
        Assert.Equal(1, state.LastExitCode);
    }

    [Fact]
    public async Task SourceSearchReleasesSpareCandidateCapacityBeforeReadingTheSelectedFile()
    {
        var wide = "/" + new string('p', 2048);
        const string Narrow = "/no";
        const string Selected = "/hit/item";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var visitedWide = await ObserveAsync(wide, Narrow);
        var visitedNarrow = await ObserveAsync(Narrow, wide);

        Assert.True(visitedWide.Open > visitedNarrow.Open, "The pending open must retain the reused candidate capacity.");
        Assert.Equal(visitedNarrow.Read, visitedWide.Read);
        Assert.Equal(visitedNarrow.Close, visitedWide.Close);

        async Task<(long Open, long Read, long Close)> ObserveAsync(string missing, string unused)
        {
            var state = new Eval(Parser.Parse($"PATH={missing}:/hit:{unused} source item"));
            var governor = new MemoryGovernor(128 * 1024);
            using var owner = governor.CreateScope();
            state.Memory.Budget = owner;
            var token = deadline.Token;
            var attempted = Assert.IsType<OpenFileOperation>(await state.GetNextStep(token));
            Assert.Equal(missing + "/item", attempted.Path.Path);
            attempted.SetResult(FileOpenResult.Failed(new OperationError("No such file or directory\n")
                { Kind = OperationErrorKind.NotFound }));

            var selected = Assert.IsType<OpenFileOperation>(await state.GetNextStep(token));
            Assert.Equal(Selected, selected.Path.Path);
            var pendingOpen = governor.ReservedBytes;
            var descriptor = new FileDescriptor(10);
            selected.SetResult(FileOpenResult.Opened(descriptor, readSize: null));

            var read = Assert.IsType<ReadLineOperation>(await state.GetNextStep(token));
            Assert.Equal(descriptor, read.FileDescriptor);
            var pendingRead = governor.ReservedBytes;
            read.SetResult(ReadResult.Success("selected=${BASH_SOURCE[0]}"u8.ToArray(), [], reachedEoF: true));

            var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep(token));
            Assert.Equal(descriptor, close.Descriptor);
            Assert.False(state.Variables.ContainsKey("selected"));
            var pendingClose = governor.ReservedBytes;
            close.SetResult(null);

            Assert.Null(await state.GetNextStep(token));
            Assert.Equal(0, state.LastExitCode);
            Assert.Equal(ShellValue.FromText(Selected), state.Variables["selected"]);
            return (pendingOpen, pendingRead, pendingClose);
        }
    }

    [Fact]
    public async Task DisabledSourcePathOnlyOpensTheSuppliedFilename()
    {
        var state = new Eval(Parser.Parse("PATH=first::second; shopt -u sourcepath; source item; after=$?"));
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        Assert.Equal("/item", open.Path.Path);
        Assert.Equal(FileOpenMode.Read, open.Mode);
        open.SetResult(FileOpenResult.Failed(new OperationError("No such file or directory\n")
            { Kind = OperationErrorKind.NotFound }));

        var diagnostic = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(FileDescriptor.StdErr, diagnostic.FileDescriptor);
        Assert.Equal("line 1: item: No such file or directory\n"u8.ToArray(), diagnostic.Content.ToArray());
        diagnostic.SetResult(DescriptorWriteResult.Open);

        Assert.Null(await state.GetNextStep());
        Assert.Equal(ShellValue.FromText("1"), state.Variables["after"]);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task SourceOpenFailureReportsTheHostCauseBeforeContinuing()
    {
        var state = new Eval(Parser.Parse("source ./target temporary; after=$?"));
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        Assert.Equal(FileOpenMode.Read, open.Mode);
        open.SetResult(FileOpenResult.Failed(new OperationError("input policy refused\n")
            { Kind = OperationErrorKind.PermissionDenied }));

        var diagnostic = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(FileDescriptor.StdErr, diagnostic.FileDescriptor);
        Assert.Equal("line 1: ./target: input policy refused\n"u8.ToArray(), diagnostic.Content.ToArray());
        Assert.False(state.Variables.ContainsKey("after"));
        diagnostic.SetResult(DescriptorWriteResult.Open);

        Assert.Null(await state.GetNextStep());
        Assert.Equal(ShellValue.FromText("1"), state.Variables["after"]);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task CancelledSourceReadKeepsTheBatchBudgetAndDescriptorUntilTheHostSettles()
    {
        var state = new Eval(Parser.Parse("source file; after=1"));
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var completion = state.EnsureRunning(cancellation.Token);
        var descriptor = new FileDescriptor(10);
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep(deadline.Token));
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
        var read = Assert.IsType<ReadLineOperation>(await state.GetNextStep(deadline.Token));
        Assert.Equal(descriptor, read.FileDescriptor);
        var destination = Assert.IsAssignableFrom<IMemoryBudget>(read.DestinationBudget);
        using var batch = destination.Reserve(4096);

        var cancelledWait = state.GetNextStep(cancellation.Token);
        try
        {
            cancellation.Cancel();
            // Cancelling the step wait must not settle the host's outstanding read.
            var waitFailure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait.WaitAsync(deadline.Token));
            Assert.Equal(cancellation.Token, waitFailure.CancellationToken);
            Assert.False(completion.IsCompleted);
            Assert.Equal(4096, batch.Bytes);
        }
        finally
        {
            read.SetResult(ReadResult.Success("sourced=changed\n"u8.ToArray(), [], reachedEoF: true));
        }

        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep(deadline.Token));
        try
        {
            Assert.Equal(descriptor, close.Descriptor);
            Assert.Equal(0, batch.Bytes);
        }
        finally
        {
            close.SetResult(null);
        }
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(deadline.Token));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.False(state.Variables.ContainsKey("sourced"));
        Assert.False(state.Variables.ContainsKey("after"));
    }

    [Theory]
    [InlineData(0, TestMemoryBudget.EvaluationBytes, false)]
    [InlineData(1, TestMemoryBudget.EvaluationBytes, false)]
    [InlineData(1, 128 * 1024L, false)]
    [InlineData(1, 128 * 1024L, true)]
    public async Task SourceEnforcesTheParserByteLimitBeforeExecuting(int extraBytes, long allowance, bool closeThrows)
    {
        var first = "value=changed\n"u8.ToArray();
        var tail = new byte[Parser.MaximumScriptBytes - first.Length + extraBytes];
        Array.Fill(tail, (byte)' ');
        tail[0] = (byte)'#';
        var state = new Eval(Parser.Parse("source file"));
        var memory = new MemoryGovernor(allowance);
        using var owner = memory.CreateScope();
        var host = new TestOperationVisitor([]) { MemoryBudget = memory, RecordAppends = true };
        var descriptor = new FileDescriptor(10);
        host.EnqueueFileOpenResult(FileOpenResult.Opened(descriptor, first.Length + tail.Length));
        host.EnqueueReadResult(ReadResult.Success(first, [], reachedEoF: false));
        host.EnqueueReadResult(ReadResult.Success(tail, [], reachedEoF: true));
        if (closeThrows)
            host.EnqueueCloseDescriptorException(new IOException("Close failed."));
        host.EnqueueCloseDescriptor();
        if (extraBytes > 0)
        {
            host.EnqueueAppendResult(DescriptorWriteResult.Open);
            host.BeforeAppend = (_, _) => Assert.Equal([descriptor], host.CloseRequests);
        }

        await new Engine().RunAsync(state, host, owner, CancellationToken.None);

        Assert.Equal(extraBytes == 0 ? 0 : 2, state.LastExitCode);
        Assert.Equal(extraBytes == 0, state.Variables.ContainsKey("value"));
        Assert.Equal([descriptor], host.CloseRequests);
        if (extraBytes == 0)
            Assert.Empty(host.Appends);
        else
        {
            var diagnostic = Assert.Single(host.Appends);
            var expected = new SyntaxError(Parser.ScriptSizeLimitMessage, 0);
            Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor);
            Assert.Equal(Utf8Text.EncodeLine(expected.ToDiagnosticMessage()).ToArray(), diagnostic.Content);
        }
        owner.Dispose();
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Fact]
    public async Task SourceKeepsLookaheadForAnIncompleteRecordAndDrainsFollowingDenseWindows()
    {
        var memory = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        await using var host = new TestHost { MemoryBudget = memory };
        var longRecord = "#" + new string('x', DescriptorReader.BufferSize + 512) + "\n";
        var otherRecords = string.Concat(Enumerable.Repeat("#abc   \n", (DescriptorReader.BufferSize + 512) / 8));
        host.AddFile("/input", longRecord + otherRecords + "value=$'\\377\\r'");

        var result = await host.RunAsync("source /input; printf '%s' \"$value\"", CancellationToken.None);

        Assert.True(result.ExitCode == 0, host.StandardError.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(new byte[] { 0xff, 13 }, host.StandardOutput.Content.ToArray());
        Assert.Equal(4, host.ReadCallCount);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Fact]
    public async Task SourceGrowsTheParserBufferAfterReleasingBorrowedReadStorage()
    {
        const int WindowBytes = 16 * 1024;
        const int TracePrefixBytes = 42;
        var memory = new MemoryGovernor(2 * WindowBytes + TracePrefixBytes
            + TestMemoryBudget.BashVersionBindingBytes + TestMemoryBudget.BashVersionInfoBindingBytes
            + TestMemoryBudget.BashCommandBindingBytes + TestMemoryBudget.BashPidBindingBytes);
        using var evaluationMemory = memory.CreateScope();
        using var readMemory = memory.CreateScope();
        var first = Record("value=prefix", 8 * 1024);
        var last = Record("value+=-tail; value+=$'\\377\\r'", 4 * 1024);
        var consumed = new List<int>();
        var buffer = new DescriptorReadBufferOwner(consumed.Add, readMemory);
        var released = false;
        var host = new TestOperationVisitor([])
        {
            MemoryBudget = memory,
            RecordAppends = true,
            ReadOverride = Read
        };
        var descriptor = new FileDescriptor(10);
        host.EnqueueFileOpenResult(FileOpenResult.Opened(descriptor, first.Length + last.Length));
        host.EnqueueCloseDescriptor();
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        var state = new Eval(Parser.Parse("source /input"));

        await new Engine().RunAsync(state, host, evaluationMemory, CancellationToken.None);

        Assert.True(state.LastExitCode == 0, string.Concat(host.Appends.Select(append => Utf8Text.Decode(append.Content))));
        Assert.True(released);
        Assert.Equal([first.Length, last.Length], consumed);
        Assert.Equal([descriptor], host.CloseRequests);
        Assert.Empty(host.Appends);
        Assert.Equal<byte>([.. "prefix-tail"u8, 0xff, 13], state.Variables["value"].Bytes.ToArray());
        evaluationMemory.Dispose();
        Assert.Equal(0, memory.ReservedBytes);

        ValueTask<DescriptorReadBuffer> Read(CancellationToken _)
        {
            if (consumed.Count == 0)
                return ValueTask.FromResult(buffer.Borrow(first, ByteReadResult.Success(first.Length, reachedEoF: false), canRetain: true));

            Assert.Single(consumed);
            // This window can coexist with staging, and the parser can grow after its refund.
            var reservation = readMemory.Reserve(WindowBytes);
            var scratch = new byte[WindowBytes];
            last.CopyTo(scratch);
            var borrow = buffer.Borrow(scratch.AsMemory(0, last.Length), ByteReadResult.Success(last.Length, reachedEoF: true), canRetain: false);
            borrow.ReleaseWith(() =>
            {
                Array.Clear(scratch);
                reservation.Dispose();
                released = true;
            });
            return ValueTask.FromResult(borrow);
        }

        static ReadOnlyMemory<byte> Record(string text, int length) =>
            Utf8Text.Encode((text + " #").PadRight(length - 1, 'x') + "\n");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceReadsAllBatchesBeforeExecutingAndClosesOnlyItsFile(bool finalData)
    {
        var state = new Eval(Parser.Parse("source file"));
        var host = new TestOperationVisitor([]);
        host.EnqueueOpenFileDescriptor(10);
        host.EnqueueReadResult(ReadResult.Success(Convert.FromHexString("66697273743D27FF0D270A"), [], reachedEoF: false));
        host.EnqueueReadResult(ReadResult.Success("last=done"u8.ToArray(), [], reachedEoF: finalData));
        if (!finalData)
            host.EnqueueReadResult(ReadResult.EndOfFile);
        host.EnqueueCloseDescriptor();

        await new Engine().RunAsync(state, host);

        Assert.Equal(0, state.LastExitCode);
        Assert.Equal(ShellValue.FromBytes(new byte[] { 0xff, 13 }), state.Variables["first"]);
        Assert.Equal(ShellValue.FromText("done"), state.Variables["last"]);
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
    }

    [Fact]
    public async Task SourceEmptyEofClosesTheFileAndSucceeds()
    {
        var state = new Eval(Parser.Parse("source file"));
        var host = new TestOperationVisitor([]);
        host.EnqueueOpenFileDescriptor(10);
        host.EnqueueReadResult(ReadResult.EndOfFile);
        host.EnqueueCloseDescriptor();

        await new Engine().RunAsync(state, host);

        Assert.Equal(0, state.LastExitCode);
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(65536)]
    public async Task SourceReadFailureDiscardsEarlierInputAndRestoresPrefixState(int? readSize)
    {
        var state = new Eval(Parser.Parse("value=outer; value=prefix source file"));
        var host = new TestOperationVisitor([]) { MemoryBudget = new MemoryGovernor(16 * 1024), RecordAppends = true };
        host.EnqueueFileOpenResult(FileOpenResult.Opened(new FileDescriptor(10), readSize));
        host.EnqueueReadResult(ReadResult.Success("value=changed; external\n"u8.ToArray(), [], reachedEoF: false));
        host.EnqueueReadResult(ReadResult.Failure(error: new OperationError("read error\n")));
        host.EnqueueCloseDescriptor();

        await new Engine().RunAsync(state, host);

        Assert.Equal(1, state.LastExitCode);
        Assert.Equal(ShellValue.FromText("outer"), state.Variables["value"]);
        Assert.Empty(host.CommandNames);
        Assert.Empty(host.Appends);
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
    }

    [Fact]
    public async Task SourceReadCancellationStillClosesItsFileWithoutExecutingPartialInput()
    {
        var state = new Eval(Parser.Parse("source file"));
        var host = new TestOperationVisitor([]);
        host.EnqueueOpenFileDescriptor(10);
        host.EnqueueReadResult(ReadResult.Success("value=changed\n"u8.ToArray(), [], reachedEoF: false));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        host.EnqueueReadTask(Task.FromCanceled<ReadResult>(cancellation.Token));
        host.EnqueueCloseDescriptor();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new Engine().RunAsync(state, host));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.False(state.Variables.ContainsKey("value"));
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceReadExceptionStillClosesItsFile(bool closeThrows)
    {
        var state = new Eval(Parser.Parse("source file"));
        var host = new TestOperationVisitor([]);
        host.EnqueueOpenFileDescriptor(10);
        var failure = new IOException("Read failed.");
        host.EnqueueReadTask(Task.FromException<ReadResult>(failure));
        if (closeThrows)
            host.EnqueueCloseDescriptorException(new IOException("Close failed."));
        host.EnqueueCloseDescriptor();

        var error = await Assert.ThrowsAsync<IOException>(() => new Engine().RunAsync(state, host));

        Assert.Same(failure, error);
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(65536, false)]
    [InlineData(65536, true)]
    public async Task SourceReadFailureSurvivesTerminalCloseFailure(int? readSize, bool closeThrows)
    {
        var state = new Eval(Parser.Parse("source file"));
        var host = new TestOperationVisitor([]) { MemoryBudget = new MemoryGovernor(16 * 1024), RecordAppends = true };
        host.EnqueueFileOpenResult(FileOpenResult.Opened(new FileDescriptor(10), readSize));
        host.EnqueueReadResult(ReadResult.Failure(new OperationError("read error\n")));
        if (closeThrows)
            host.EnqueueCloseDescriptorException(new IOException("close failed"));
        else
            host.EnqueueCloseDescriptorResult(new OperationError("close failed\n"));
        host.EnqueueCloseDescriptor();

        await new Engine().RunAsync(state, host);

        Assert.Equal(1, state.LastExitCode);
        Assert.Empty(host.Appends);
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
    }

    [Fact]
    public async Task SuccessfulSourceReadPropagatesTheOriginalCloseExceptionBeforeExecuting()
    {
        var state = new Eval(Parser.Parse("source file"));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        var descriptor = new FileDescriptor(10);
        var failure = new IOException("close failed");
        host.EnqueueFileOpenResult(FileOpenResult.Opened(descriptor, readSize: null));
        host.EnqueueReadResult(ReadResult.Success("selected=source\n"u8.ToArray(), [], reachedEoF: true));
        host.EnqueueCloseDescriptorException(failure);

        var thrown = await Assert.ThrowsAsync<IOException>(() => new Engine().RunAsync(state, host));

        Assert.Same(failure, thrown);
        Assert.False(state.Variables.ContainsKey("selected"));
        Assert.Empty(host.Appends);
        Assert.Equal([descriptor], host.CloseRequests);
    }

    [Theory]
    [InlineData("source")]
    [InlineData(".")]
    public async Task SourceAliasesExecuteEveryLine(string builtin)
    {
        var tree = EndToEndHarness.BuildTree([("/script", "printf first\nprintf second\n")]);
        var result = await EndToEndHarness.RunScriptAsync($"{builtin} /script", tree);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("firstsecond", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task SourceReloadsPrintedByteValuedFunctionDefinitions()
    {
        var result = await EndToEndHarness.RunScriptBytesAsync(
            "probe_f(){ printf '%s' $'\\377'; }; declare -f probe_f > /script; unset -f probe_f; source /script; probe_f",
            EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new byte[] { 0xff }, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task SourceSpansSeveralBatchesAndKeepsFinalUnterminatedLine()
    {
        var script = "count=0\n" + string.Concat(Enumerable.Repeat("count=$((count+1))\n", 260)) + "printf '%s' \"$count\"";
        var result = await EndToEndHarness.RunScriptAsync("source /script", EndToEndHarness.BuildTree([("/script", script)]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("260", result.StdOut);
        Assert.Empty(result.StdErr);
    }
}
