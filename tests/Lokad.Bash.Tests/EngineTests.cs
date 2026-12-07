using Lokad.Bash.Tests.EndToEnd;
using Lokad.Bash.Helpers;
using Lokad.Bash.Tree;
using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Eval = Lokad.Bash.Evaluation.Evaluation;
using Lokad.Bash.Syntax;
using Lokad.Bash.Files;

namespace Lokad.Bash.Tests;

public class EngineTests
{
    [Fact]
    public async Task SteppedCompletionRemainsAvailableToLaterWaits()
    {
        var state = new Eval(Parser.Parse(":"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Assert.Null(await state.GetNextStep(deadline.Token));
        Assert.Null(await state.GetNextStep(deadline.Token));
        Assert.Equal(0, state.LastExitCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecondStepWaitCannotCollectOrReplaceThePendingOperation(bool cancelWait)
    {
        var state = new Eval(Parser.Parse("echo first; echo second"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var first = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
        Assert.Equal("first\n"u8.ToArray(), first.Content.ToArray());

        var next = state.GetNextStep(waitCancellation.Token);
        Assert.False(next.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => state.GetNextStep(deadline.Token)).WaitAsync(deadline.Token);

        if (cancelWait)
        {
            await waitCancellation.CancelAsync();
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
            Assert.Equal(waitCancellation.Token, failure.CancellationToken);
            next = state.GetNextStep(deadline.Token);
        }

        first.SetResult(DescriptorWriteResult.Open);
        var second = Assert.IsType<WriteOperation>(await next);
        Assert.Equal("second\n"u8.ToArray(), second.Content.ToArray());
        second.SetResult(DescriptorWriteResult.Open);
        Assert.Null(await state.GetNextStep(deadline.Token));
        Assert.Equal(0, state.LastExitCode);
    }

    [Fact]
    public async Task UnsupportedPreparedCommandReportsItsKind()
    {
        await using var host = new TestHost();
        var state = new Eval(new ParsedScript([new UnsupportedCommand()]));

        var failure = await Assert.ThrowsAsync<NotSupportedException>(() => new Engine().RunAsync(state, host));

        Assert.Contains(nameof(UnsupportedCommand), failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectExecPreservesTypedFailureAndStopsOnDownstreamClosure(bool stderrClosedAfterFirstRecord)
    {
        var state = new Eval(Parser.Parse("exec ./file/child"));
        var launchFailure = new CommandExecutionResult.NotExecutable(
            new OperationError("Not a directory\n") { Kind = OperationErrorKind.NotDirectory });
        var visitor = new TestOperationVisitor([])
        {
            RecordAppends = true,
            RunCommandOverride = () => Task.FromResult<CommandExecutionResult>(launchFailure)
        };
        visitor.EnqueueAppendResult(stderrClosedAfterFirstRecord ? DescriptorWriteResult.Closed : DescriptorWriteResult.Open);
        if (!stderrClosedAfterFirstRecord)
            visitor.EnqueueAppendResult(DescriptorWriteResult.Open);

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(126, result.ExitCode);
        Assert.Equal(["./file/child"], visitor.CommandNames);
        Assert.Equal(stderrClosedAfterFirstRecord ? 1 : 2, visitor.Appends.Count);
        Assert.All(visitor.Appends, append => Assert.Equal(FileDescriptor.StdErr, append.Descriptor));
        Assert.Equal("line 1: /file/child: Not a directory\n"u8.ToArray(), visitor.Appends[0].Content);
        if (!stderrClosedAfterFirstRecord)
            Assert.Equal("line 1: exec: /file/child: cannot execute: Not a directory\n"u8.ToArray(), visitor.Appends[1].Content);
    }

    [Fact]
    public async Task NamedExecDirectoryFailureReportsWithoutTurningTheNameIntoAPath()
    {
        var state = new Eval(Parser.Parse("exec folder"));
        var launchFailure = new CommandExecutionResult.NotExecutable(
            new OperationError("Is a directory\n") { Kind = OperationErrorKind.IsDirectory });
        var visitor = new TestOperationVisitor([])
        {
            RecordAppends = true,
            RunCommandOverride = () => Task.FromResult<CommandExecutionResult>(launchFailure)
        };
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(126, result.ExitCode);
        Assert.Equal("line 1: exec: folder: cannot execute: Is a directory\n"u8.ToArray(), Assert.Single(visitor.Appends).Content);
    }

    [Fact]
    public async Task PipelineStagesOwnTheirAdjacentEndpointsInSourceOrder()
    {
        var state = new Eval(Parser.Parse("first |& second | third |& fourth"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (var index = 0; index < 3; index++)
        {
            var pipe = Assert.IsType<CreatePipeOperation>(await state.GetNextStep(deadline.Token));
            pipe.SetResult(PipeCreationResult.Created(new PipeDescriptors(10 + 2 * index, 11 + 2 * index)));
        }

        var pipeline = Assert.IsType<RunPipelineEvaluations>(await state.GetNextStep(deadline.Token));
        Assert.Collection(pipeline.Stages,
            first => Assert.Equal(new FileDescriptor(11), Assert.Single(first.DescriptorsToClose)),
            second => Assert.Equal([new FileDescriptor(10), new FileDescriptor(13)], second.DescriptorsToClose),
            third => Assert.Equal([new FileDescriptor(12), new FileDescriptor(15)], third.DescriptorsToClose),
            fourth => Assert.Equal(new FileDescriptor(14), Assert.Single(fourth.DescriptorsToClose)));

        pipeline.SetResult([0, 0, 0, 0]);
        Assert.Null(await state.GetNextStep(deadline.Token));
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData(3, 16, false, false, true)]
    [InlineData(3, 4096, false, false, true)]
    [InlineData(3, 4096, true, false, false)]
    [InlineData(3, 4096, true, true, false)]
    [InlineData(33, 16, false, false, true)]
    [InlineData(33, 4096, true, false, true)]
    public async Task PipeFailureAdmitsItsDiagnosticBeforeClosingEarlierEndpoints(
        int stageCount, int detailLength, bool exhaustBudget, bool negate, bool expectFullDetail)
    {
        var pipeline = string.Join(" | ", Enumerable.Repeat(":", stageCount));
        if (negate)
            pipeline = "! " + pipeline;
        var state = new Eval(Parser.Parse("{ " + pipeline + "; } 2>errors"));
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;
        var stderr = new FileDescriptor(17);
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        open.SetResult(FileOpenResult.Opened(stderr, readSize: null));
        var first = Assert.IsType<CreatePipeOperation>(await state.GetNextStep());
        first.SetResult(PipeCreationResult.Created(new PipeDescriptors(21, 22)));
        var second = Assert.IsType<CreatePipeOperation>(await state.GetNextStep());
        using var other = exhaustBudget ? governor.Reserve(governor.LimitBytes - governor.ReservedBytes) : null;
        var before = governor.ReservedBytes;
        var detail = new string('x', detailLength) + "é\r\n\n";
        second.SetResult(PipeCreationResult.Failed(new OperationError(detail)));

        var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(stderr, write.FileDescriptor);
        var actual = write.Content.ToArray();
        var pending = governor.ReservedBytes;
        write.SetResult(DescriptorWriteResult.Open);

        var writer = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(new FileDescriptor(22), writer.Descriptor);
        var afterWrite = governor.ReservedBytes;
        writer.SetResult(new OperationError("secondary close failure\n"));
        var reader = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(new FileDescriptor(21), reader.Descriptor);
        reader.SetResult(null);
        var errorFile = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(stderr, errorFile.Descriptor);
        errorFile.SetResult(null);
        Assert.Null(await state.GetNextStep());

        var expected = Utf8Text.Encode(expectFullDetail ? "shell: " + detail : "shell: shared memory budget exhausted\n");
        Assert.Equal(negate ? 0 : 1, state.LastExitCode);
        Assert.Equal(detailLength == 4096 && expectFullDetail ? expected.Length : 0, pending - afterWrite);
        Assert.Equal(expected.ToArray(), actual);
        Assert.True(before - afterWrite >= 256L * stageCount,
            $"The failed setup returned {before - afterWrite} bytes before closing the earlier endpoints.");
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData(": 2>errors <operand", "", false, false, 2048)]
    [InlineData(": 2>errors >operand", "operand: ", false, false, 2048)]
    [InlineData("{ :; } 2>errors >operand", "operand: ", false, true, 2048)]
    [InlineData("{ :; } 2>errors >operand", "operand: ", false, true, 8)]
    [InlineData("source operand 2>errors", "shell: operand: ", true, false, 2048)]
    [InlineData("source operand 2>errors", "shell: operand: ", true, true, 2048)]
    public async Task ReachedHostDiagnosticAdmitsEncodedPathAndDetail(
        string script, string prefix, bool source, bool exhaustBudget, int detailCharacters)
    {
        var state = new Eval(Parser.Parse(script));
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        using var other = exhaustBudget ? governor.CreateScope() : null;
        state.Memory.Budget = owner;
        var stderr = new FileDescriptor(17);
        var openError = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        openError.SetResult(FileOpenResult.Opened(stderr, readSize: null));
        var openOperand = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        var error = new OperationError(new string('é', detailCharacters) + "\r\n");
        long before;
        if (source)
        {
            var input = new FileDescriptor(18);
            openOperand.SetResult(FileOpenResult.Opened(input, readSize: null));
            var read = Assert.IsType<ReadLineOperation>(await state.GetNextStep());
            read.SetResult(ReadResult.EndOfFile);
            var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
            Assert.Equal(input, close.Descriptor);
            before = PrepareAllowance();
            close.SetResult(error);
        }
        else
        {
            before = PrepareAllowance();
            openOperand.SetResult(FileOpenResult.Failed(error));
        }

        var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(stderr, write.FileDescriptor);
        var actual = write.Content.ToArray();
        var pending = governor.ReservedBytes;
        write.SetResult(DescriptorWriteResult.Open);
        var closeError = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(stderr, closeError.Descriptor);
        var afterWrite = governor.ReservedBytes;
        closeError.SetResult(null);
        Assert.Null(await state.GetNextStep());

        var expectsReservation = detailCharacters == 2048 && !exhaustBudget;
        var refused = detailCharacters == 2048 && exhaustBudget;
        var expected = Utf8Text.Encode(refused ? "shell: shared memory budget exhausted\n" : prefix + error.Message);
        Assert.Equal(1, state.LastExitCode);
        Assert.Equal(expectsReservation ? expected.Length : 0, pending - before);
        if (expectsReservation)
            Assert.True(afterWrite < pending);
        Assert.Equal(expected.ToArray(), actual);

        long PrepareAllowance()
        {
            if (other != null)
                other.Reserve(governor.LimitBytes - governor.ReservedBytes);
            return governor.ReservedBytes;
        }
    }

    [Fact]
    public async Task FinalCloseDiagnosticRefusalCompletesWithTheCloseFailureStatus()
    {
        var state = new Eval(Parser.Parse("exec 9>out"));
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;
        var descriptor = new FileDescriptor(17);
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, close.Descriptor);
        close.SetResult(new OperationError(new string('x', 128 * 1024) + "\n"));
        var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(FileDescriptor.StdErr, write.FileDescriptor);
        var diagnostic = Utf8Text.Decode(write.Content);
        write.SetResult(DescriptorWriteResult.Open);

        Assert.Null(await state.GetNextStep());
        Assert.Equal(1, state.LastExitCode);
        Assert.Equal("shell: shared memory budget exhausted\n", diagnostic);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData("first | second | third", 1, false)]
    [InlineData("! first | second | third", 0, false)]
    [InlineData("first | second | third || recover", 0, true)]
    [InlineData("first | second | third && unexpected", 1, false)]
    public async Task PipeCreationFailureClosesEarlierEndpointsAndParticipatesInControlFlow(
        string script, int exitCode, bool recovered)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([0]) { RecordAppends = true };
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueuePipeResult(PipeCreationResult.Failed(new OperationError("pipe quota reached\n")));
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueCloseDescriptorResult(new OperationError("secondary close failure\n"));
        visitor.EnqueueCloseDescriptorException(new IOException("secondary close exception"));

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(recovered ? ["recover"] : Array.Empty<string>(), visitor.CommandNames);
        var diagnostic = Assert.Single(visitor.Appends);
        Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor);
        Assert.Equal("shell: pipe quota reached\n"u8.ToArray(), diagnostic.Content);
        Assert.Equal([new FileDescriptor(11), new FileDescriptor(10)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task CommandSubstitutionPipeFailureReportsFailedStatusWithoutRunningTheProducer()
    {
        var state = new Eval(Parser.Parse("{ value=$(unexpected); } >/out"));
        var visitor = new TestOperationVisitor([]) { RecordAppends = true };
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueuePipeResult(PipeCreationResult.Failed(new OperationError("capture pipe unavailable\n")));
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueCloseDescriptorException(new IOException("secondary close failure"));

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(visitor.CommandNames);
        var diagnostic = Assert.Single(visitor.Appends);
        Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor);
        Assert.Equal("shell: capture pipe unavailable\n"u8.ToArray(), diagnostic.Content);
        Assert.Equal([new FileDescriptor(9)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData("$()")]
    [InlineData("$(# ignored\n)")]
    [InlineData("` \t `")]
    public async Task BlankCommandSubstitutionCompletesWithNoPipeAvailable(string substitution)
    {
        var state = new Eval(Parser.Parse("value=" + substitution));
        var visitor = new TestOperationVisitor([]) { RecordAppends = true };
        visitor.EnqueuePipeResult(PipeCreationResult.Failed(new OperationError("capture pipe unavailable\n")));
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(0, result.ExitCode);
        Assert.True(state.Variables["value"].IsEmpty);
        Assert.Empty(visitor.Appends);
        Assert.Empty(visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData("unexpected 2>/err 3<<<first <<<second")]
    [InlineData("unexpected 2>/err 3<<FIRST <<SECOND\nfirst\nFIRST\nsecond\nSECOND\n")]
    public async Task HereInputPipeFailureUsesRedirectedErrorAndClosesEarlierAcquisitions(string script)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([]) { RecordAppends = true };
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueuePipeResult(PipeCreationResult.Failed(new OperationError("input pipe unavailable\n")));
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueCloseDescriptorResult(new OperationError("secondary close failure\n"));
        visitor.EnqueueCloseDescriptorException(new IOException("secondary close exception"));

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(visitor.CommandNames);
        Assert.Equal(2, visitor.Appends.Count);
        Assert.Equal(new FileDescriptor(9), visitor.Appends[1].Descriptor);
        Assert.Equal("input pipe unavailable\n"u8.ToArray(), visitor.Appends[1].Content);
        Assert.Equal(3, visitor.CloseRequests.Count);
        Assert.Equal([new FileDescriptor(9), new FileDescriptor(10), new FileDescriptor(11)],
            visitor.CloseRequests.OrderBy(descriptor => descriptor.Id));
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task CommandSubstitution_PreservesProducerFailureWithProviderLinkedReadCancellation()
    {
        var state = new Eval(Parser.Parse("value=$(external)"));
        var failure = new IOException("producer failed");
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visitor = new TestOperationVisitor([])
        {
            RunCommandOverride = async () =>
            {
                await readStarted.Task;
                throw failure;
            },
            ReadOverride = async token =>
            {
                using var providerCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                readStarted.SetResult();
                await Task.Delay(Timeout.Infinite, providerCancellation.Token);
                return DescriptorReadBuffer.EndOfFile;
            }
        };
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueCloseDescriptor();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Assert.Same(failure, await Record.ExceptionAsync(() => new Engine().RunAsync(state, visitor, timeout.Token)));

        Assert.False(state.Variables.ContainsKey("value"));
        Assert.Equal([new FileDescriptor(11), new FileDescriptor(10)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task RunCapturedEvaluation_PreservesCallerCancellationAfterEndOfFile()
    {
        var stage = new Eval(Parser.Parse("external"), new FileDescriptor(11));
        var completion = new TaskCompletionSource<CapturedEvaluationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new RunCapturedEvaluation(completion,
            new PipelineEvaluationStage(stage, [new FileDescriptor(11)]), new FileDescriptor(10), 1024,
            new Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.DefaultBytes));
        var readToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var producerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visitor = new TestOperationVisitor([])
        {
            RunCommandOverride = async () =>
            {
                var token = await readToken.Task;
                producerStarted.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return new CommandExecutionResult.Completed(0);
            },
            ReadOverride = token =>
            {
                readToken.SetResult(token);
                return ValueTask.FromResult(DescriptorReadBuffer.EndOfFile);
            }
        };
        visitor.EnqueueCloseDescriptor();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // The synchronous read has returned EOF before dispatch yields to the caller.
        var dispatch = ShellOperationDispatcher.DispatchAsync(operation, visitor, cancellation.Token);
        await producerStarted.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch.WaitAsync(TimeSpan.FromSeconds(10)));
        var delivered = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.Task);

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(cancellation.Token, delivered.CancellationToken);
        Assert.True(stage.Completion.IsCompleted);
        Assert.Equal([new FileDescriptor(11)], visitor.CloseRequests);
        Assert.Empty(stage.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task RunCapturedEvaluation_SettlesTheProducerWhenCancellationCallbacksThrow(
        bool producerFails, bool readThrows)
    {
        var descriptor = new FileDescriptor(11);
        var stage = new Eval(Parser.Parse("external"), descriptor);
        var governor = new MemoryGovernor(TestMemoryBudget.DefaultBytes);
        using var owner = governor.CreateScope();
        stage.Memory.Budget = owner;
        var result = new TaskCompletionSource<CapturedEvaluationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new RunCapturedEvaluation(result, new PipelineEvaluationStage(stage, [descriptor]),
            new FileDescriptor(10), 1024, owner);
        var original = new IOException(producerFails ? "producer failed" : "reader failed");
        var rejected = ByteReadResult.Failure(0, OperationError.BadFileDescriptor, reachedEoF: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producer = new TaskCompletionSource<CommandExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new TaskCompletionSource<DescriptorReadBuffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationTokenRegistration registration = default;

        var visitor = new TestOperationVisitor([])
        {
            RunCommandOverride = () =>
            {
                started.SetResult();
                return producer.Task;
            },
            ReadOverride = async token =>
            {
                registration = token.Register(() =>
                {
                    reader.TrySetCanceled(token);
                    callback.SetResult();
                    throw new InvalidOperationException("host cancellation callback failed");
                });
                readStarted.SetResult();
                if (producerFails)
                    return await reader.Task;
                await started.Task;
                if (readThrows)
                    throw original;
                return DescriptorReadBuffer.Failure(rejected);
            },
            BeforeDescriptorClose = _ => closing.SetResult(),
        };
        visitor.EnqueueCloseDescriptorTask(close.Task);
        var dispatched = ShellOperationDispatcher.DispatchAsync(operation, visitor, CancellationToken.None);
        try
        {
            bool completedBeforeClose;
            try
            {
                await Task.WhenAll(started.Task, readStarted.Task).WaitAsync(deadline.Token);
                if (producerFails)
                    producer.SetException(original);
                else
                {
                    await callback.Task.WaitAsync(deadline.Token);
                    producer.SetResult(new CommandExecutionResult.Completed(0));
                }
                await closing.Task.WaitAsync(deadline.Token);
                completedBeforeClose = dispatched.IsCompleted || result.Task.IsCompleted;
            }
            finally
            {
                producer.TrySetResult(new CommandExecutionResult.Completed(0));
                close.TrySetResult();
            }

            var failure = await Record.ExceptionAsync(() => dispatched.WaitAsync(deadline.Token));
            if (producerFails || readThrows)
            {
                Assert.Same(original, failure);
                Assert.Same(original, await Record.ExceptionAsync(() => result.Task));
            }
            else
            {
                Assert.Null(failure);
                var captured = await result.Task;
                Assert.Equal(rejected, Assert.IsType<BoundedReadResult.Failed>(captured.Output).Failure);
                Assert.Equal(1, captured.ExitCode);
            }
            Assert.False(completedBeforeClose);
            Assert.True(callback.Task.IsCompletedSuccessfully);
        }
        finally { registration.Dispose(); }

        Assert.True(stage.Completion.IsCompleted);
        Assert.Equal(descriptor, Assert.Single(visitor.CloseRequests));
        Assert.Empty(stage.GetDescriptorsForCleanup());
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("{ echo \"$(:)\"; } >/out")]
    [InlineData("{ value=$(:); } >/out")]
    [InlineData("exec 9> /out; value=$(:)")]
    [InlineData("(exec 9> /out; value=$(:))")]
    public async Task CommandSubstitution_PreservesReadFailureThroughEnclosingCleanup(string script)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([]);
        var cause = new OperationError("original read failure\n");
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueReadResult(ReadResult.Failure(cause));
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueCloseDescriptorException(new IOException("scope close failed"));
        visitor.EnqueueCloseDescriptorException(new IOException("capture close failed"));
        var engine = new Engine();

        var failure = await Assert.ThrowsAsync<ShellDescriptorReadException>(() => engine.RunAsync(state, visitor));

        Assert.Equal(cause, failure.Error);
        Assert.Same(failure, await Record.ExceptionAsync(() => state.Completion));
        Assert.False(state.Variables.ContainsKey("value"));
        Assert.Empty(visitor.CommandNames);
        Assert.Equal([new FileDescriptor(11), new FileDescriptor(9), new FileDescriptor(10)],
            visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData("{ value=$(:); } >/out", false)]
    [InlineData("{ value=$(:); } >/out", true)]
    [InlineData(": {fd}>/out; value=$(:)", false)]
    [InlineData(": {fd}>/out; value=$(:)", true)]
    [InlineData(": {fd}>/out >$(:)", false)]
    [InlineData(": {fd}>/out >$(:)", true)]
    public async Task EnclosingCleanup_PreservesThrownReadFailureOrCancellation(string script, bool canceled)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Exception primary = canceled ? new OperationCanceledException(cancellation.Token) : new IOException("read threw");
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueReadTask(Task.FromException<ReadResult>(primary));
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueCloseDescriptorException(new IOException("scope close failed"));
        visitor.EnqueueCloseDescriptor();

        var failure = await Record.ExceptionAsync(() => new Engine().RunAsync(state, visitor));
        var evaluationFailure = await Record.ExceptionAsync(() => state.Completion);

        Assert.Same(primary, failure);
        if (canceled)
            Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(evaluationFailure).CancellationToken);
        else
            Assert.Same(primary, evaluationFailure);
        Assert.Empty(state.GetDescriptorsForCleanup());
        Assert.Contains(new FileDescriptor(9), visitor.CloseRequests);
        Assert.Contains(new FileDescriptor(10), visitor.CloseRequests);
    }

    [Fact]
    public async Task HostedWriteKeepsTheOriginalFailureThroughRedirectionCleanup()
    {
        var state = new Eval(Parser.Parse("printf '%s' output >/out"));
        var primary = new IOException("write failed");
        var visitor = new TestOperationVisitor([]) { BeforeAppend = (_, _) => throw primary };
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueueCloseDescriptorException(new IOException("close failed"));

        var failure = await Assert.ThrowsAsync<IOException>(() => new Engine().RunAsync(state, visitor));

        Assert.Same(primary, failure);
        Assert.Equal([new FileDescriptor(9)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData(": >/out")]
    [InlineData("{ :; } >/out")]
    [InlineData("exec 9> /out")]
    [InlineData("(exec 9> /out)")]
    [InlineData("{ exec 10>&-; : {fd}>/out; } 10>/dev/null")]
    public async Task EnclosingCleanup_ReportsCloseFailureWithoutEarlierFailure(string script)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([]);
        var primary = new IOException("scope close failed");
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueueCloseDescriptorException(primary);

        var failure = await Record.ExceptionAsync(() => new Engine().RunAsync(state, visitor));

        Assert.Same(primary, failure);
        Assert.Equal([new FileDescriptor(9)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData(": >/out")]
    [InlineData("{ :; } >/out")]
    [InlineData("exec 9> /out")]
    public async Task ExpectedScopeCloseFailureReturnsFailedStatus(string script)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([]) { RecordAppends = true };
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueueCloseDescriptorResult(new OperationError("publication failed\n"));
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(1, result.ExitCode);
        var diagnostic = Assert.Single(visitor.Appends);
        Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor);
        Assert.Equal("shell: publication failed\n"u8.ToArray(), diagnostic.Content.ToArray());
        Assert.Equal([new FileDescriptor(9)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData(": >/out || recover")]
    [InlineData("{ :; } >/out || recover")]
    [InlineData("{ :; } >/out; recover")]
    [InlineData("value=ok >/out || recover")]
    [InlineData("(exec 3>/out) || recover")]
    [InlineData("exec 3>/out; exec 3>&- || recover")]
    [InlineData("! : >/out && recover")]
    [InlineData("! { :; } >/out && recover")]
    [InlineData("f() { return 0; }; f >/out || recover")]
    public async Task ExpectedScopeCloseFailureParticipatesInShellControlFlow(string script)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([0]) { RecordAppends = true };
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueueCloseDescriptorResult(new OperationError("publication failed\n"));
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["recover"], visitor.CommandNames);
        var diagnostic = Assert.Single(visitor.Appends);
        Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor);
        Assert.Equal("shell: publication failed\n"u8.ToArray(), diagnostic.Content);
        Assert.Equal([new FileDescriptor(9)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData(": <<<text || recover")]
    [InlineData(": <<EOF || recover\ntext\nEOF\n")]
    public async Task ExpectedHereInputCloseFailureAllowsRecovery(string script)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([0]) { RecordAppends = true };
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueCloseDescriptorResult(new OperationError("pipe close failed\n"));
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueCloseDescriptor();

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["recover"], visitor.CommandNames);
        Assert.Equal([new FileDescriptor(11), new FileDescriptor(10)], visitor.CloseRequests);
        Assert.Equal("pipe close failed\n"u8.ToArray(), visitor.Appends[^1].Content);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task ExpectedCaptureCloseFailureAllowsRecovery()
    {
        var state = new Eval(Parser.Parse("value=$(:) || recover"));
        var visitor = new TestOperationVisitor([0]) { RecordAppends = true };
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueReadResult(ReadResult.EndOfFile);
        visitor.EnqueueCloseDescriptorResult(new OperationError("capture close failed\n"));
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["recover"], visitor.CommandNames);
        Assert.Equal([new FileDescriptor(11), new FileDescriptor(10)], visitor.CloseRequests);
        Assert.Equal("shell: capture close failed\n"u8.ToArray(), Assert.Single(visitor.Appends).Content);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData("")]
    [InlineData("from_source=unexpected")]
    public async Task ExpectedSourceCloseFailureAllowsRecoveryWithoutExecutingTheBody(string source)
    {
        var state = new Eval(Parser.Parse("source /input || recover"));
        var visitor = new TestOperationVisitor([0]) { RecordAppends = true };
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueueReadResult(source.Length == 0
            ? ReadResult.EndOfFile
            : ReadResult.Success(Utf8Text.Encode(source), [], reachedEoF: true));
        visitor.EnqueueCloseDescriptorResult(new OperationError("source close failed\n"));
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["recover"], visitor.CommandNames);
        Assert.False(state.Variables.ContainsKey("from_source"));
        Assert.Equal("shell: /input: source close failed\n"u8.ToArray(), Assert.Single(visitor.Appends).Content);
        Assert.Equal([new FileDescriptor(9)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task ExpectedFinalCloseFailurePreservesEarlierFailedStatus()
    {
        var state = new Eval(Parser.Parse("false"));
        state.TrackOwnedDescriptor(new FileDescriptor(9));
        var visitor = new TestOperationVisitor([]) { RecordAppends = true };
        visitor.EnqueueCloseDescriptorResult(new OperationError("cleanup failed\n"));

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(visitor.Appends);
        Assert.Equal([new FileDescriptor(9)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData("value=$(:)", false)]
    [InlineData("value=$(:)", true)]
    [InlineData("value=$(:) >/out", false)]
    [InlineData("value=$(:) >/out", true)]
    [InlineData("echo \"$(:)\" >/out", false)]
    [InlineData("echo \"$(:)\" >/out", true)]
    public async Task CommandSubstitution_PreservesReadFailureThroughCaptureCleanup(string script, bool closeThrows)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([]);
        var cause = new OperationError("original read failure\n");
        // No open is queued: assignment or operand expansion must fail before the command's redirections.
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueReadResult(ReadResult.Success("partial"u8.ToArray(), [], reachedEoF: false));
        visitor.EnqueueReadResult(ReadResult.Failure(cause));
        if (closeThrows)
            visitor.EnqueueCloseDescriptorException(new IOException("secondary close failure"));
        else
            visitor.EnqueueCloseDescriptor();
        var engine = new Engine();

        var failure = await Assert.ThrowsAsync<ShellDescriptorReadException>(() => engine.RunAsync(state, visitor));

        Assert.Equal(cause, failure.Error);
        Assert.False(state.Variables.ContainsKey("value"));
        Assert.Equal([new FileDescriptor(11), new FileDescriptor(10)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task CommandSubstitution_StillReportsCleanupFailureAfterSuccessfulRead()
    {
        var state = new Eval(Parser.Parse("value=$(:)"));
        var visitor = new TestOperationVisitor([]);
        var closeFailure = new IOException("close failed");
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueReadResult(ReadResult.EndOfFile);
        visitor.EnqueueCloseDescriptorException(closeFailure);

        var failure = await Record.ExceptionAsync(() => new Engine().RunAsync(state, visitor));

        Assert.Same(closeFailure, failure);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task Engine_RunAsync_ClosesPipesCreatedBeforeSetupFailure()
    {
        var state = new Eval(Parser.Parse("first | second | third"));
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueCloseDescriptor();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new Engine().RunAsync(state, visitor));

        Assert.Equal("No pipe descriptors are available for this operation.", exception.Message);
        Assert.Equal(
            [new FileDescriptor(11), new FileDescriptor(10)],
            visitor.CloseRequests);
    }

    [Fact]
    public async Task Engine_RunAsync_VisitsCommandsInOrder()
    {
        var script = Parser.Parse("first; second");
        var state = new Eval(script);
        var visitor = new TestOperationVisitor([0, 0]);
        var engine = new Engine();

        await engine.RunAsync(state, visitor);

        Assert.Collection(
            visitor.CommandNames,
            name => Assert.Equal("first", name),
            name => Assert.Equal("second", name));
    }

    [Fact]
    public async Task Engine_RunAsync_PreservesSetupFailureWhenPipeCleanupFails()
    {
        var state = new Eval(Parser.Parse("first | second | third"));
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueCloseDescriptorException(new IOException("close failed"));
        visitor.EnqueueCloseDescriptor();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new Engine().RunAsync(state, visitor));

        Assert.Equal("No pipe descriptors are available for this operation.", exception.Message);
        Assert.Equal(
            [new FileDescriptor(11), new FileDescriptor(10)],
            visitor.CloseRequests);
    }

    [Theory]
    [InlineData("echo value >/out 3>/fails", null)]
    [InlineData(": {fd}>/out 3>/fails", "10")]
    [InlineData("fd=outer; (:) {fd}>/out 3>/fails", "outer")]
    public async Task Engine_RunAsync_PreservesRedirectionSetupFailureWhenCleanupFails(string script, string? expectedFd)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([]);
        var setupFailure = new IOException("host open failed");
        visitor.EnqueueOpenFileDescriptor(10);
        visitor.EnqueueFileOpenTask(Task.FromException<FileOpenResult>(setupFailure));
        visitor.EnqueueCloseDescriptorException(new IOException("later cleanup failed"));

        var exception = await Assert.ThrowsAsync<IOException>(
            () => new Engine().RunAsync(state, visitor));

        Assert.Same(setupFailure, exception);
        Assert.Equal([new FileDescriptor(10)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
        Assert.Equal(expectedFd, state.Variables.TryGetValue("fd", out var fd) ? fd.ToUtf8String() : null);
    }

    [Fact]
    public async Task Engine_RunAsync_RedirectionScopeClosesAfterFunctionReturnFlow()
    {
        var state = new Eval(Parser.Parse("f() { { return 7; } >/out; }; f"));
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueueOpenFileDescriptor(10);
        visitor.EnqueueCloseDescriptor();

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(7, state.LastExitCode);
        Assert.Equal(new RunResult(7, ShellPath.Root), result);
        Assert.Equal([new FileDescriptor(10)], visitor.CloseRequests);
    }

    [Fact]
    public async Task Engine_RunAsync_RedirectionScopeClosesAfterHostFailure()
    {
        var state = new Eval(Parser.Parse("external >/out"));
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueueOpenFileDescriptor(10);
        visitor.EnqueueCloseDescriptor();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => new Engine().RunAsync(state, visitor));

        Assert.Equal("No command outcomes are available for this operation.", exception.Message);
        Assert.Equal([new FileDescriptor(10)], visitor.CloseRequests);
    }

    [Fact]
    public async Task Engine_RunAsync_OuterRedirectionScopeClosesAfterNestedEvaluatorFailure()
    {
        var state = new Eval(Parser.Parse("{ : 3>/fails; } >/out"));
        var visitor = new TestOperationVisitor([]);
        var setupFailure = new IOException("nested host open failed");
        visitor.EnqueueOpenFileDescriptor(10);
        visitor.EnqueueFileOpenTask(Task.FromException<FileOpenResult>(setupFailure));
        visitor.EnqueueCloseDescriptor();

        var exception = await Assert.ThrowsAsync<IOException>(
            () => new Engine().RunAsync(state, visitor));

        Assert.Same(setupFailure, exception);
        Assert.Equal([new FileDescriptor(10)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task InvalidDescriptorWordKeepsItsShellFailureWhenCleanupThrows()
    {
        var state = new Eval(Parser.Parse(": 3>/out 2>&word; recover"));
        var visitor = new TestOperationVisitor([0]) { RecordAppends = true };
        visitor.EnqueueOpenFileDescriptor(10);
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueCloseDescriptorException(new IOException("secondary close failure"));

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["recover"], visitor.CommandNames);
        Assert.Equal("line 1: word: ambiguous redirect\n"u8.ToArray(), Assert.Single(visitor.Appends).Content);
        Assert.Equal([new FileDescriptor(10)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task Engine_RunAsync_PreservedExecRedirectionClosesExactlyOnceAtEvaluationEnd()
    {
        var state = new Eval(Parser.Parse("exec >/out"));
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueueOpenFileDescriptor(10);
        visitor.EnqueueCloseDescriptor();

        var result = await new Engine().RunAsync(state, visitor);

        Assert.Equal(0, state.LastExitCode);
        Assert.Equal(new RunResult(0, ShellPath.Root), result);
        Assert.Equal([new FileDescriptor(10)], visitor.CloseRequests);
    }

    [Fact]
    public async Task Engine_RunAsync_ClosesPersistentDescriptorWhenExecClosesItsLogicalDescriptor()
    {
        var state = new Eval(Parser.Parse(": {fd}> /out; exec 10>&-; next"));
        var visitor = new TestOperationVisitor([0]);
        visitor.EnqueueOpenFileDescriptor(3);
        visitor.EnqueueCloseDescriptor();

        await new Engine().RunAsync(state, visitor);

        Assert.Equal([new FileDescriptor(3)], visitor.CloseRequests);
        Assert.Equal(["next"], visitor.CommandNames);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(1000000)]
    public async Task Engine_RunAsync_AllocatedNumbersRouteAndCloseUnrelatedHostHandles(int handle)
    {
        var state = new Eval(Parser.Parse(
            "exec 10>/first; : {fd}>/second; echo first >&10; echo second >&$fd; exec 10>&-; echo kept >&$fd; exec 11>&-; next"));
        var visitor = new TestOperationVisitor([0]) { RecordAppends = true };
        visitor.BeforeAppend = (_, content) =>
        {
            if (content.Span.SequenceEqual("kept\n"u8))
                Assert.Equal([new FileDescriptor(700)], visitor.CloseRequests);
        };
        visitor.EnqueueOpenFileDescriptor(700);
        visitor.EnqueueOpenFileDescriptor(handle);
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueCloseDescriptor();

        await new Engine().RunAsync(state, visitor);

        Assert.Equal(0, state.LastExitCode);
        Assert.Equal(new FileDescriptor[] { new(700), new(handle), new(handle) },
            visitor.Appends.Select(append => append.Descriptor));
        Assert.Equal(new FileDescriptor[] { new(700), new(handle) }, visitor.CloseRequests);
        Assert.Equal(["next"], visitor.CommandNames);
    }

    [Theory]
    [InlineData("{fd}>/out")]
    [InlineData("{fd}</input")]
    public async Task Engine_RunAsync_ReadonlyDescriptorVariableDoesNotBindOrLeakTheOpenedHandle(string redirection)
    {
        var state = new Eval(Parser.Parse("fd=old; readonly fd; : " + redirection));
        var visitor = new TestOperationVisitor([]) { RecordAppends = true };
        visitor.EnqueueOpenFileDescriptor(900);
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueCloseDescriptor();

        await new Engine().RunAsync(state, visitor);

        Assert.Equal(1, state.LastExitCode);
        Assert.Equal("old", state.Variables["fd"].ToUtf8String());
        Assert.Equal(2, visitor.Appends.Count);
        Assert.All(visitor.Appends, diagnostic => Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor));
        Assert.Equal("line 1: fd: readonly variable\n"u8.ToArray(), visitor.Appends[0].Content);
        Assert.Equal("line 1: fd: cannot assign fd to variable\n"u8.ToArray(), visitor.Appends[1].Content);
        Assert.Equal([new FileDescriptor(900)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task Engine_RunAsync_ReadonlyDescriptorDiagnosticFailureStillClosesOpenedHandle()
    {
        var state = new Eval(Parser.Parse("readonly fd=old; : {fd}>/out"));
        var failure = new IOException("Diagnostic failed.");
        var visitor = new TestOperationVisitor([]) { BeforeAppend = (_, _) => throw failure };
        visitor.EnqueueOpenFileDescriptor(900);
        visitor.EnqueueCloseDescriptor();

        Assert.Same(failure, await Record.ExceptionAsync(() => new Engine().RunAsync(state, visitor)));

        Assert.Equal("old", state.Variables["fd"].ToUtf8String());
        Assert.Equal([new FileDescriptor(900)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Engine_RunAsync_ClosesScopedAllocationUnlessAnAliasEscapes(bool escapeAlias)
    {
        var state = new Eval(Parser.Parse(
            "{ exec 10>&-; : {fd}>/inner; " + (escapeAlias ? "exec 4>&$fd; " : "")
            + "} 10>/temporary; echo after" + (escapeAlias ? "; echo kept >&4; exec 4>&-" : "")));
        var visitor = new TestOperationVisitor([]) { RecordAppends = true };
        visitor.BeforeAppend = (_, content) =>
        {
            if (content.Span.SequenceEqual("after\n"u8))
            {
                Assert.Equal(escapeAlias
                    ? new FileDescriptor[] { new(700) }
                    : new FileDescriptor[] { new(700), new(900) }, visitor.CloseRequests);
            }
        };
        visitor.EnqueueOpenFileDescriptor(700);
        visitor.EnqueueOpenFileDescriptor(900);
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        if (escapeAlias)
            visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueCloseDescriptor();

        await new Engine().RunAsync(state, visitor);

        Assert.Equal(0, state.LastExitCode);
        Assert.Equal(new FileDescriptor[] { new(700), new(900) }, visitor.CloseRequests);
        if (escapeAlias)
            Assert.Equal(new FileDescriptor(900), visitor.Appends.Single(append => append.Content.AsSpan().SequenceEqual("kept\n"u8)).Descriptor);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task Evaluation_WaitTokenDoesNotReplaceRunningEvaluationToken()
    {
        var state = new Eval(Parser.Parse("external"));
        using var cancellation = new CancellationTokenSource();

        var operation = Assert.IsType<RunCommand>(await state.GetNextStep(cancellation.Token));
        var completion = state.GetNextStep(CancellationToken.None);

        Assert.Equal(cancellation.Token, state.CancellationToken);
        operation.SetResult(new CommandExecutionResult.Completed(0));
        Assert.Null(await completion);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunPipelineEvaluations_PreservesStageFailureWhenCleanupFails(bool closeThrows)
    {
        var stage = new Eval(Parser.Parse("echo value"), new FileDescriptor(10));
        var operation = new RunPipelineEvaluations(
            new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously),
            [
                new PipelineEvaluationStage(stage, [new FileDescriptor(10)]),
                new PipelineEvaluationStage(new Eval(Parser.Parse("true")), [])
            ]);
        var visitor = new TestOperationVisitor([]);
        var stageFailure = new InvalidOperationException("Synthetic stage write failure.");
        visitor.EnqueueAppendTask(Task.FromException<DescriptorWriteResult>(stageFailure));
        if (closeThrows)
            visitor.EnqueueCloseDescriptorException(new IOException("Synthetic endpoint close failure."));
        else
            visitor.EnqueueCloseDescriptorResult(new OperationError("Synthetic endpoint close error.\n"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ShellOperationDispatcher.DispatchAsync(operation, visitor, CancellationToken.None));

        Assert.Same(stageFailure, exception);
        Assert.Equal([new FileDescriptor(10)], visitor.CloseRequests);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(7, 7)]
    public async Task RunPipelineEvaluations_ProjectsCloseDiagnosticsOnlyAfterSuccessfulExecution(int stageStatus, int expected)
    {
        var descriptor = new FileDescriptor(10);
        var stage = new Eval(Parser.Parse($"exit {stageStatus}"), descriptor);
        var completion = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new RunPipelineEvaluations(completion,
        [
            new PipelineEvaluationStage(stage, [descriptor]),
            new PipelineEvaluationStage(new Eval(Parser.Parse(":")), [])
        ]);
        var visitor = new TestOperationVisitor([]) { RecordAppends = true };
        visitor.EnqueueCloseDescriptorResult(new OperationError("Synthetic close error.\n"));
        if (stageStatus == 0)
            visitor.EnqueueAppendResult(DescriptorWriteResult.Open);

        await ShellOperationDispatcher.DispatchAsync(operation, visitor, CancellationToken.None);

        Assert.Equal([expected, 0], await completion.Task);
        Assert.Equal(descriptor, Assert.Single(visitor.CloseRequests));
        if (stageStatus == 0)
        {
            var diagnostic = Assert.Single(visitor.Appends);
            Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor);
            Assert.Equal("shell: Synthetic close error.\n"u8.ToArray(), diagnostic.Content);
        }
        else
            Assert.Empty(visitor.Appends);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EngineReportsTimingBoundaryFailureExactlyOnce(bool failOnDispose)
    {
        var failure = new InvalidOperationException("Synthetic timing scope failure.");
        var visitor = new TestOperationVisitor([]) { Timing = new FailingTiming(failure, failOnDispose) };
        var notifications = new List<Exception>();
        var state = new Eval(Parser.Parse(":"));
        var result = Engine.RunCoreAsync(state, visitor, visitor.MemoryBudget, CancellationToken.None, notifications.Add);

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => result));
        Assert.Same(failure, Assert.Single(notifications));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EngineKeepsFirstFailureThroughDescriptorAndScopeCleanup(bool writeFails)
    {
        var writeFailure = new IOException("Synthetic descriptor write failure.");
        var monitorFailure = new IOException("Synthetic monitor disposal failure.");
        var timingFailure = new InvalidOperationException("Synthetic timing disposal failure.");
        var events = new List<string>();
        var notifications = new List<Exception>();
        var visitor = new TestOperationVisitor([])
        {
            Timing = new FailingTiming(timingFailure, failOnDispose: true, onDispose: () => events.Add("timing")),
            Execution = new ShellExecutionContext(new CleanupMonitor(() =>
            {
                events.Add("monitor");
                throw monitorFailure;
            }), _ => null),
            BeforeDescriptorClose = _ => events.Add("descriptor")
        };
        visitor.EnqueueOpenFileDescriptor(700);
        visitor.EnqueueCloseDescriptor();
        if (writeFails)
            visitor.EnqueueAppendTask(Task.FromException<DescriptorWriteResult>(writeFailure));
        else
            visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        var state = new Eval(Parser.Parse("printf '%s' value >out"));

        var failure = await Assert.ThrowsAsync<IOException>(() => Engine.RunCoreAsync(
            state, visitor, visitor.MemoryBudget, CancellationToken.None, notifications.Add));

        Assert.Same(writeFails ? writeFailure : monitorFailure, failure);
        Assert.Same(failure, Assert.Single(notifications));
        Assert.Equal(["descriptor", "monitor", "timing"], events);
        Assert.Equal([new FileDescriptor(700)], visitor.CloseRequests);
    }

    [Fact]
    public void ExecutionScopeKeepsFirstDisposalFailureAndAttemptsEveryScope()
    {
        var failure = new IOException("Synthetic stderr writer disposal failure.");
        var events = new List<string>();
        var output = new CleanupPipeMonitor(() => Close("stdout", new InvalidOperationException()));
        var error = new CleanupPipeMonitor(() => Close("stderr", failure));
        var context = new ShellExecutionContext(new CleanupMonitor(() => Close("monitor", new InvalidOperationException())),
            descriptor => descriptor == FileDescriptor.StdOut ? output : error);
        var scope = context.BeginEvaluation(FileDescriptor.StdOut, FileDescriptor.StdErr);

        Assert.Same(failure, Assert.Throws<IOException>(scope.Dispose));
        Assert.Equal(["stderr", "stdout", "monitor"], events);

        void Close(string name, Exception disposalFailure)
        {
            events.Add(name);
            throw disposalFailure;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseDispatchDeliversSynchronousFailureThroughTheRequest(bool canceled)
    {
        var descriptor = new FileDescriptor(10);
        var completion = new TaskCompletionSource<OperationError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = new CancellationToken(canceled: true);
        Exception failure = canceled ? new OperationCanceledException(token) : new IOException("Synthetic close failure.");
        var visitor = new TestOperationVisitor([]) { BeforeDescriptorClose = _ => throw failure };

        await ShellOperationDispatcher.DispatchAsync(new CloseDescriptorOperation(completion, descriptor), visitor, token);

        Assert.Equal([descriptor], visitor.CloseRequests);
        if (canceled)
        {
            var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.Task);
            Assert.Equal(token, actual.CancellationToken);
        }
        else
            Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => completion.Task));
    }

    private sealed class FailingTiming(Exception failure, bool failOnDispose, Action? onDispose = null) : IShellTiming
    {
        public IDisposable BeginEvaluation() => failOnDispose ? new CleanupScope(() =>
        {
            onDispose?.Invoke();
            throw failure;
        }) : throw failure;

        public ShellTimingSnapshot Read() => default;
    }

    private sealed class CleanupMonitor(Action dispose) : IShellExecutionMonitor
    {
        public IShellCommandMonitor? CurrentCommand => null;
        public IDisposable BeginEvaluation() => new CleanupScope(dispose);
        public IShellPipeMonitor? CreatePipe() => null;
        public IDisposable BeginCommand(CommandInvocation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class CleanupPipeMonitor(Action dispose) : IShellPipeMonitor
    {
        public IDisposable BeginWrite() => new CleanupScope(dispose);
        public IDisposable? BeginRead(ShellPipeWaitKind kind) => throw new NotSupportedException();
    }

    private sealed class CleanupScope(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    [Fact]
    public async Task RunPipelineEvaluations_PublishesOrderedStatusesAfterEndpointCleanup()
    {
        var input = new FileDescriptor(10);
        var output = new FileDescriptor(11);
        var result = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new RunPipelineEvaluations(result,
            [
                new PipelineEvaluationStage(new Eval(Parser.Parse("exit 7")), [input, output]),
                new PipelineEvaluationStage(new Eval(Parser.Parse("exit 3")), []),
                new PipelineEvaluationStage(new Eval(Parser.Parse(":")), [])
            ]);
        var inputClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visitor = new TestOperationVisitor([]);
        visitor.BeforeDescriptorClose = descriptor =>
        {
            if (descriptor == output)
                outputReached.TrySetResult();
        };
        visitor.EnqueueCloseDescriptorTask(inputClose.Task);
        visitor.EnqueueCloseDescriptorTask(outputClose.Task);

        var dispatch = ShellOperationDispatcher.DispatchAsync(operation, visitor, CancellationToken.None);
        try
        {
            Assert.Equal([input], visitor.CloseRequests);
            Assert.False(result.Task.IsCompleted);

            inputClose.SetResult();
            await outputReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal([input, output], visitor.CloseRequests);
            Assert.False(dispatch.IsCompleted);
            Assert.False(result.Task.IsCompleted);
        }
        finally
        {
            inputClose.TrySetResult();
            outputClose.TrySetResult();
        }
        await dispatch;
        Assert.Equal([7, 3, 0], await result.Task);
    }

    [Theory]
    [InlineData(false, 124, false, false)]
    [InlineData(true, 125, false, false)]
    [InlineData(false, 8192, false, false)]
    [InlineData(true, 8192, false, false)]
    [InlineData(false, 8192, true, false)]
    [InlineData(true, 8192, true, false)]
    [InlineData(true, 8192, false, true)]
    public async Task TerminalCloseDiagnosticOwnsItsBufferUntilTheWriteSettles(
        bool pipeline, int detailCharacters, bool exhaustBudget, bool cancelWrite)
    {
        var descriptor = new FileDescriptor(10);
        var detail = new OperationError(new string('λ', detailCharacters) + "\n");
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        using var other = exhaustBudget ? governor.CreateScope() : null;
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var written = new TaskCompletionSource<(FileDescriptor Descriptor, byte[] Bytes, long Reserved)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var visitor = new TestOperationVisitor([]) { MemoryBudget = owner };
        visitor.BeforeDescriptorClose = _ =>
        {
            if (other != null)
                other.Reserve(governor.LimitBytes - governor.ReservedBytes);
        };
        visitor.BeforeAppend = (destination, bytes) =>
            written.TrySetResult((destination, bytes.ToArray(), governor.ReservedBytes));
        visitor.EnqueueCloseDescriptorResult(detail);
        visitor.EnqueueAppendTask(completion.Task);
        var state = new Eval(Parser.Parse(":"));
        state.Memory.Budget = owner;

        var run = pipeline ? RunStageAsync() : RunEngineAsync();
        (FileDescriptor Descriptor, byte[] Bytes, long Reserved) pending;
        try
        {
            var next = await Task.WhenAny(written.Task, run).WaitAsync(deadline.Token);
            if (next == run)
                Assert.Fail($"Evaluation completed with status {await run} before writing the diagnostic.");
            pending = await written.Task;
            Assert.False(run.IsCompleted);
            Assert.Equal(descriptor, Assert.Single(visitor.CloseRequests));
        }
        finally
        {
            if (cancelWrite)
            {
                cancellation.Cancel();
                completion.TrySetCanceled(cancellation.Token);
            }
            else
                completion.TrySetResult(DescriptorWriteResult.Open);
        }

        if (cancelWrite)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else
            Assert.Equal(1, await run);
        var expected = Utf8Text.Encode(exhaustBudget ? "shell: shared memory budget exhausted\n" : "shell: " + detail.Message);
        Assert.Equal(FileDescriptor.StdErr, pending.Descriptor);
        Assert.Equal(expected.ToArray(), pending.Bytes);
        Assert.Equal(expected.Length > ByteMemoryBuilder.DefaultCapacity ? expected.Length : 0,
            pending.Reserved - governor.ReservedBytes);
        Assert.Empty(state.GetDescriptorsForCleanup());
        other?.Dispose();
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);

        async Task<int> RunStageAsync()
        {
            var result = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var operation = new RunPipelineEvaluations(result,
            [
                new PipelineEvaluationStage(state, [descriptor]),
                new PipelineEvaluationStage(new Eval(Parser.Parse("exit 7")), [])
            ]);
            await ShellOperationDispatcher.DispatchAsync(operation, visitor, cancellation.Token);
            var statuses = await result.Task;
            Assert.Equal(7, statuses[1]);
            return statuses[0];
        }

        async Task<int> RunEngineAsync()
        {
            state.TrackOwnedDescriptor(descriptor);
            var result = await new Engine().RunAsync(state, visitor, cancellation.Token);
            return result.ExitCode;
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public async Task PipelineFailureStopsSiblingAndPreservesItsCause(bool prepared, bool failDuringClose, bool lastpipe)
    {
        var failure = new InvalidOperationException("Synthetic stage failure.");
        var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var close = new TaskCompletionSource<OperationError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var memory = new MemoryGovernor(64 * 1024);
        using var owner = memory.CreateScope();
        using var emergency = new CancellationTokenSource();
        var host = new TestOperationVisitor([])
        {
            MemoryBudget = owner,
            ReadOverride = async token =>
            {
                readEntered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException)
                {
                    readCanceled.TrySetResult();
                    await releaseRead.Task;
                    throw new IOException("Synthetic sibling failure during cancellation.");
                }
                throw new InvalidOperationException("The fixture read should wait for cancellation.");
            },
            RunCommandOverride = async () =>
            {
                await readEntered.Task;
                throw failure;
            }
        };
        var pipe = new PipeDescriptors(new FileDescriptor(10), new FileDescriptor(11));
        var redirected = new FileDescriptor(9);
        host.EnqueuePipeDescriptors(pipe);
        if (!failDuringClose)
            host.EnqueueOpenFileDescriptor(redirected.Id);
        host.EnqueueCloseDescriptorTask(close.Task);
        host.EnqueueCloseDescriptor();
        if (!failDuringClose)
            host.EnqueueCloseDescriptor();
        var readsLast = lastpipe && !failDuringClose;
        var script = failDuringClose ? "read -n1 value | :"
            : readsLast ? "fault 2>diagnostic | read -n1 value" : "read -n1 value | fault 2>diagnostic";
        if (lastpipe) script = "shopt -s lastpipe\n" + script;
        var running = prepared
            ? new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, emergency.Token)
            : BashScript.RunAsync(host, script, EvaluationOptions.Default, emergency.Token);
        try
        {
            await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (failDuringClose)
                close.SetException(failure);
            await readCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(running.IsCompleted);
            Assert.True(memory.ReservedBytes > 0);
            Assert.DoesNotContain(readsLast ? pipe.Read : pipe.Write, host.CloseRequests);
        }
        finally
        {
            if (!readCanceled.Task.IsCompleted)
                await emergency.CancelAsync();
            releaseRead.TrySetResult();
            close.TrySetResult(null);
            try { await running.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception) when (running.IsCompleted) { }
        }

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => running));
        Assert.Equal(failDuringClose ? 2 : 3, host.CloseRequests.Count);
        Assert.Contains(pipe.Read, host.CloseRequests);
        Assert.Contains(pipe.Write, host.CloseRequests);
        if (!failDuringClose)
            Assert.Contains(redirected, host.CloseRequests);
        owner.Dispose();
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Theory]
    [InlineData(": | read -n1 value")]
    [InlineData("shopt -s lastpipe; : | read -n1 value")]
    public async Task PipelinePreservesCallerCancellationTokenAfterTheStagesSettle(string script)
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new TestOperationVisitor([])
        {
            ReadOverride = async token =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return DescriptorReadBuffer.EndOfFile;
            }
        };
        var pipe = new PipeDescriptors(new FileDescriptor(10), new FileDescriptor(11));
        host.EnqueuePipeDescriptors(pipe);
        host.EnqueueCloseDescriptor();
        host.EnqueueCloseDescriptor();
        var running = BashScript.RunAsync(host, script, EvaluationOptions.Default, cancellation.Token);
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { await cancellation.CancelAsync(); }

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.Equal(2, host.CloseRequests.Count);
        Assert.Contains(pipe.Read, host.CloseRequests);
        Assert.Contains(pipe.Write, host.CloseRequests);
    }

    [Fact]
    public async Task CallerPipelineStageClosesUnusedInputWhileTheProducerIsPending()
    {
        var pipe = new PipeDescriptors(new FileDescriptor(10), new FileDescriptor(11));
        var write = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        var host = new TestOperationVisitor([])
        {
            MemoryBudget = owner,
            BeforeAppend = (descriptor, _) =>
            {
                if (descriptor == pipe.Write) writeEntered.TrySetResult();
            },
            BeforeDescriptorClose = descriptor =>
            {
                if (descriptor == pipe.Read) inputClose.TrySetResult();
            }
        };
        host.EnqueuePipeDescriptors(pipe);
        host.EnqueueAppendTask(write.Task);
        host.EnqueueCloseDescriptor();
        host.EnqueueCloseDescriptor();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var running = BashScript.RunAsync(host, "shopt -s lastpipe; printf value | :", EvaluationOptions.Default, deadline.Token);
        try
        {
            await writeEntered.Task.WaitAsync(deadline.Token);
            await inputClose.Task.WaitAsync(deadline.Token);
            Assert.Equal([pipe.Read], host.CloseRequests);
            Assert.False(running.IsCompleted);
        }
        finally { write.TrySetResult(DescriptorWriteResult.Open); }

        Assert.Equal(0, (await running).ExitCode);
        Assert.Equal([pipe.Read, pipe.Write], host.CloseRequests);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task Engine_RunAsync_DoesNotWrapLoggingHostTwice()
    {
        var options = new EvaluationOptions(1, ShellPath.Root);
        var state = new Eval(Parser.Parse("echo value"), options: options);
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        var output = new StringWriter();
        var previousOutput = Console.Out;

        try
        {
            Console.SetOut(output);
            await new Engine().RunAsync(state, new LoggingBashHost(visitor));
        }
        finally
        {
            Console.SetOut(previousOutput);
        }

        var starts = output.ToString().Split("IBashHost.WriteAsync start").Length - 1;
        Assert.Equal(1, starts);
    }

    [Fact]
    public void RunPipelineEvaluations_RejectsEmptyAndSingleStageShapes()
    {
        var stage = new PipelineEvaluationStage(new Eval(Parser.Parse("true")), []);
        var completion = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);

        Assert.Throws<ArgumentException>(() => new RunPipelineEvaluations(completion, []));
        Assert.Throws<ArgumentException>(() => new RunPipelineEvaluations(completion, [stage]));
    }

    [Fact]
    public void RunPipelineEvaluations_RejectsIncompleteStatusVector()
    {
        var completion = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new RunPipelineEvaluations(completion,
            [
                new PipelineEvaluationStage(new Eval(Parser.Parse("true")), []),
                new PipelineEvaluationStage(new Eval(Parser.Parse("false")), [])
            ]);

        Assert.Throws<ArgumentException>(() => operation.SetResult([0]));
        Assert.False(completion.Task.IsCompleted);
    }

    [Fact]
    public async Task RunPipelineEvaluations_RetainsExactStatusVectorAfterRejectedLengths()
    {
        var stages = new List<PipelineEvaluationStage>
        {
            new(new Eval(Parser.Parse("true")), []),
            new(new Eval(Parser.Parse("false")), [])
        };
        var completion = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new RunPipelineEvaluations(completion, stages);

        Assert.Throws<ArgumentException>(() => operation.SetResult([]));
        Assert.Throws<ArgumentException>(() => operation.SetResult([0, 1, 0]));
        Assert.False(completion.Task.IsCompleted);
        IReadOnlyList<int> statuses = new List<int> { 0, 1 };
        operation.SetResult(statuses);

        Assert.Same(stages, operation.Stages);
        Assert.Same(statuses, await completion.Task);
    }

    [Fact]
    public void Evaluation_RejectsPublishingSameOperationTwice()
    {
        var state = new Eval(Parser.Parse(":"));
        var completion = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new WriteOperation(completion, FileDescriptor.StdOut, ReadOnlyMemory<byte>.Empty);

        state.PublishOperation(operation);
        var exception = Assert.Throws<InvalidOperationException>(() => state.PublishOperation(operation));

        Assert.Equal("The same evaluation operation cannot be published twice.", exception.Message);
    }

    [Fact]
    public async Task Evaluation_RejectedPublicationPreservesPendingOperation()
    {
        var state = new Eval(Parser.Parse(":"));
        var first = new WriteOperation(new(TaskCreationOptions.RunContinuationsAsynchronously),
            FileDescriptor.StdOut, ReadOnlyMemory<byte>.Empty);
        var second = new WriteOperation(new(TaskCreationOptions.RunContinuationsAsynchronously),
            FileDescriptor.StdOut, ReadOnlyMemory<byte>.Empty);
        state.PublishOperation(first);

        var exception = Assert.Throws<InvalidOperationException>(() => state.PublishOperation(second));
        Assert.Equal("Another operation is already pending.", exception.Message);
        Assert.Same(first, await state.WaitForNextStepAsync(CancellationToken.None));

        state.PublishOperation(second);
        Assert.Same(second, await state.WaitForNextStepAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Evaluation_ForwardedPublicationUsesRootPendingIdentity()
    {
        var root = new Eval(Parser.Parse(":"));
        var child = new Eval(Parser.Parse(":"), publishNextStep: root.PublishOperation);
        var operation = new WriteOperation(new(TaskCreationOptions.RunContinuationsAsynchronously),
            FileDescriptor.StdOut, ReadOnlyMemory<byte>.Empty);
        child.PublishOperation(operation);

        var exception = Assert.Throws<InvalidOperationException>(() => child.PublishOperation(operation));
        Assert.Equal("The same evaluation operation cannot be published twice.", exception.Message);
        Assert.Same(operation, await root.WaitForNextStepAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CancellationWaitsForInProgressCloseWithoutRetrying()
    {
        var state = new Eval(Parser.Parse(": >/out"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new TestOperationVisitor([]) { BeforeDescriptorClose = _ => entered.SetResult() };
        host.EnqueueOpenFileDescriptor(9);
        host.EnqueueCloseDescriptorTask(completion.Task);
        using var cancellation = new CancellationTokenSource();
        var running = new Engine().RunAsync(state, host, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            Assert.False(running.IsCompleted);
            Assert.False(state.Completion.IsCompleted);
        }
        finally
        {
            completion.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new FileDescriptor(9), Assert.Single(host.CloseRequests));
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task Engine_ReportsTerminalCleanupFailureWithoutRetainingTheHandle()
    {
        var state = new Eval(Parser.Parse("exec 3> /out"));
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueueOpenFileDescriptor(9);
        var failure = new IOException("close failed");
        visitor.EnqueueCloseDescriptorException(failure);

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => new Engine().RunAsync(state, visitor)));

        Assert.Equal([new FileDescriptor(9)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData("exec 3> /out; fail")]
    [InlineData(": {fd}>/out; fail")]
    public async Task Engine_RunAsync_RetiresDescriptorsAfterCommandAndCleanupFailure(string script)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueueCommandException(new InvalidOperationException("Command failure."));
        visitor.EnqueueCloseDescriptorException(new IOException("Transient close failure."));
        visitor.EnqueueCloseDescriptor();
        var engine = new Engine();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunAsync(state, visitor));

        Assert.Equal("Command failure.", exception.Message);
        Assert.Equal([new FileDescriptor(9)], visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData(": | :", new[] { 10, 11 })]
    [InlineData("exec 3> /out | :", new[] { 9, 10, 11 })]
    public async Task Engine_FailedPipelineCleanupRetiresEachOwnedHandle(string script, int[] expectedDescriptors)
    {
        var state = new Eval(Parser.Parse(script));
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueOpenFileDescriptor(9);
        foreach (var descriptor in expectedDescriptors)
            visitor.EnqueueCloseDescriptorException(new IOException("close failed"));

        await Assert.ThrowsAsync<IOException>(() => new Engine().RunAsync(state, visitor));

        Assert.Equal(expectedDescriptors, visitor.CloseRequests.Select(descriptor => descriptor.Id).Order());
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task Evaluation_PipelineWaitsForStageSettlementBeforeTransferringCleanup()
    {
        using var cancellation = new CancellationTokenSource();
        var state = new Eval(Parser.Parse(": | :"));
        var pipe = Assert.IsType<CreatePipeOperation>(await state.GetNextStep(cancellation.Token));
        pipe.SetResult(PipeCreationResult.Created(new PipeDescriptors(10, 11)));
        var pipeline = Assert.IsType<RunPipelineEvaluations>(await state.GetNextStep(cancellation.Token));

        await cancellation.CancelAsync();
        Assert.False(state.Completion.IsCompleted);
        var descriptor = new FileDescriptor(11);
        pipeline.Stages[0].Evaluation.TrackOwnedDescriptor(descriptor);
        pipeline.SetResult([0, 0]);
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            state.Completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, failure.CancellationToken);

        Assert.Equal(descriptor, Assert.Single(state.GetDescriptorsForCleanup()));
        Assert.Empty(pipeline.Stages[0].Evaluation.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task Engine_RunAsync_ClosesNestedCommandSubstitutionDescriptorsOnce()
    {
        var state = new Eval(Parser.Parse("echo \"$(exec 3> /out)\""));
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        visitor.EnqueueOpenFileDescriptor(9);
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueReadResult(ReadResult.EndOfFile);
        visitor.EnqueueCloseDescriptor();
        visitor.EnqueueAppendResult(DescriptorWriteResult.Open);
        visitor.EnqueueCloseDescriptor();

        await new Engine().RunAsync(state, visitor);

        Assert.Equal(
            [
                new FileDescriptor(9),
                new FileDescriptor(11),
                new FileDescriptor(10)
            ],
            visitor.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    private sealed record UnsupportedCommand : ICommand;
}
