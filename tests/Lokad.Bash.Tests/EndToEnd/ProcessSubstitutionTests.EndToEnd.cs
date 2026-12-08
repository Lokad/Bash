using System.Collections.Concurrent;
using Lokad.Bash.Commands;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests.EndToEnd;

public sealed class ProcessSubstitutionTestsEndToEnd
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false, "blue", 1, "1c1\n< red\n---\n> blue\n")]
    [InlineData(true, "blue", 1, "1c1\n< red\n---\n> blue\n")]
    [InlineData(false, "red", 0, "")]
    [InlineData(true, "red", 0, "")]
    public async Task HostedDiffOpensIndependentInputs(bool prepared, string other, int status, string output)
    {
        await using var host = new ReadablePipeHost();
        using var owner = host.MemoryBudget.CreateScope();
        using var deadline = new CancellationTokenSource(Deadline);
        var result = await ManagedReplay.RunAsync($"diff <(printf 'red\\n') <(printf '{other}\\n')",
            prepared, host, owner, deadline.Token);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(2, host.OpenedPaths.Count);
        Assert.Equal(2, host.OpenedPaths.Distinct().Count());
        Assert.Equal(0, host.LiveReadablePipeCount);
        Assert.Equal(0, host.OpenPipeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RedirectReadsInCallerAndKeepsProducerBindingsPrivate(bool prepared)
    {
        await using var host = new ReadablePipeHost();
        using var owner = host.MemoryBudget.CreateScope();
        using var deadline = new CancellationTokenSource(Deadline);
        var result = await ManagedReplay.RunAsync(
            "color=red; IFS= read -r value < <(printf '%s\\n' \"$color\"; color=blue; exit 7); printf '%s:%s:%s' \"$?\" \"$value\" \"$color\"",
            prepared, host, owner, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("0:red:red", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.LiveReadablePipeCount);
        Assert.Equal(0, host.OpenPipeCount);
    }

    [Fact]
    public async Task ForegroundReaderStartsWhileProducerIsWaitingOnBackpressure()
    {
        await using var host = new ReadablePipeHost { WaitForWriter = true };
        using var deadline = new CancellationTokenSource(Deadline);
        var result = await host.RunAsync("IFS=/; cat <(produce)", deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.True(host.WriterWasBlocked);
        Assert.Equal(ReadablePipeHost.Payload, host.StandardOutput.Content.ToArray());
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.LiveReadablePipeCount);
        Assert.Equal(0, host.OpenPipeCount);
    }

    [Fact]
    public async Task ReadingOneByteSettlesTheRestOfABlockedProducer()
    {
        await using var host = new ReadablePipeHost { WaitForWriter = true };
        using var deadline = new CancellationTokenSource(Deadline);
        var result = await host.RunAsync("IFS= read -n 1 -r value < <(produce); printf '%s' \"$value\"", deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.True(host.WriterWasBlocked);
        Assert.Equal("p", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.LiveReadablePipeCount);
        Assert.Equal(0, host.OpenPipeCount);
    }

    [Fact]
    public async Task StreamsBinaryBytesAndLeavesQuotedSpellingLiteral()
    {
        await using var host = new ReadablePipeHost();
        using var deadline = new CancellationTokenSource(Deadline);
        var result = await host.RunAsync("cat <(printf '\\377\\000\\r\\n'); printf '%s' '<(printf literal)'", deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new byte[] { 0xff, 0, 13, 10 }.Concat("<(printf literal)"u8.ToArray()),
            host.StandardOutput.Content.ToArray());
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Single(host.OpenedPaths);
        Assert.Equal(0, host.OpenPipeCount);
    }

    [Fact]
    public async Task NestedProducerInAFunctionReadsAHereDocument()
    {
        await using var host = new ReadablePipeHost();
        using var deadline = new CancellationTokenSource(Deadline);
        const string script = """
            show() { cat <(cat <(cat <<EOF
            red
            EOF
            )); }
            show
            """;
        var result = await host.RunAsync(script, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("red\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(2, host.OpenedPaths.Count);
        Assert.Equal(0, host.LiveReadablePipeCount);
        Assert.Equal(0, host.OpenPipeCount);
    }

    [Fact]
    public async Task SecondAcquisitionFailureSettlesTheFirstProducerBeforeReturning()
    {
        var budget = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        await using var host = new ReadablePipeHost { MemoryBudget = budget, RejectSecondPipe = true };
        using var deadline = new CancellationTokenSource(Deadline);
        var result = await host.RunAsync("diff <(wait-for-cancel) <(printf data)", deadline.Token);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal("shell: Second pipe refused\n", host.StandardError.TextContent);
        Assert.True(host.ProducerSettled);
        Assert.Empty(host.OpenedPaths);
        Assert.Equal(0, host.LiveReadablePipeCount);
        Assert.Equal(0, host.OpenPipeCount);
        await host.DisposeAsync();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task CancellationSettlesProducerAndRetiresAllHandles()
    {
        await using var host = new ReadablePipeHost();
        using var deadline = new CancellationTokenSource(Deadline);
        var execution = host.RunAsync("cat <(wait-for-cancel)", deadline.Token);
        await host.Parked.Task.WaitAsync(Deadline);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(Deadline));

        Assert.True(host.ProducerSettled);
        Assert.Equal(0, host.LiveReadablePipeCount);
        Assert.Equal(0, host.OpenPipeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingOriginalReaderRetiresPathAndKeepsOpenedReader(bool logging)
    {
        await using var implementation = new TestHost();
        IBashHost host = logging ? new LoggingBashHost(implementation) : implementation;
        using var deadline = new CancellationTokenSource(Deadline);
        var token = deadline.Token;
        var created = await host.CreateReadablePipeAsync(CancellationToken.None, token);
        var pipe = Assert.IsType<PipeDescriptors>(created.Descriptors);
        var path = new FilePathLookup(Assert.IsType<ShellPath>(created.Path), FileLinkFollowing.Follow);
        var first = Assert.IsType<FileDescriptor>((await host.OpenFileAsync(path, token)).FileDescriptor);
        Assert.NotEqual(pipe.Read, first);
        Assert.Null(await host.CloseDescriptorAsync(first));

        var reader = Assert.IsType<FileDescriptor>((await host.OpenFileAsync(path, token)).FileDescriptor);
        Assert.NotEqual(first, reader);
        Assert.NotEqual(pipe.Read, reader);
        Assert.Null(await host.CloseDescriptorAsync(pipe.Read));
        Assert.Null(await host.TryOpenReadablePipeAsync(path, token));

        var bytes = new byte[] { 0xFF, 0x00, 0x0D, 0x0A };
        Assert.True((await host.WriteAsync(pipe.Write, bytes, token)).CanAcceptMore);
        Assert.Null(await host.CloseDescriptorAsync(pipe.Write));
        using var owner = host.MemoryBudget.CreateScope();
        var read = await host.TryReadAllBytesAsync(reader, bytes.Length, owner, token);
        Assert.Equal(bytes, read.GetContentOrThrow().ToArray());
        Assert.Null(await host.CloseDescriptorAsync(reader));
        Assert.Equal(0, implementation.LiveReadablePipeCount);
        Assert.Equal(0, implementation.OpenPipeCount);
    }

    private sealed class ReadablePipeHost : TestHost
    {
        private readonly TaskCompletionSource _writerPending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _acquisitions;
        private FileDescriptor? _producerReader;
        internal static readonly byte[] Payload = Enumerable.Repeat((byte)'p', 128 * 1024).ToArray();
        internal TaskCompletionSource Parked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<string> OpenedPaths { get; } = new();
        internal bool WaitForWriter { get; init; }
        internal bool RejectSecondPipe { get; init; }
        internal bool WriterWasBlocked { get; private set; }
        internal bool ProducerSettled { get; private set; }

        public override async Task<ReadablePipeCreationResult> CreateReadablePipeAsync(CancellationToken lifetimeToken,
            CancellationToken cancellationToken)
        {
            if (RejectSecondPipe && Interlocked.Increment(ref _acquisitions) == 2)
            {
                await Parked.Task.WaitAsync(cancellationToken);
                return ReadablePipeCreationResult.Failed(new OperationError("Second pipe refused\n"));
            }
            return await base.CreateReadablePipeAsync(lifetimeToken, cancellationToken);
        }

        public override async ValueTask<FileOpenResult?> TryOpenReadablePipeAsync(FilePathLookup path, CancellationToken cancellationToken)
        {
            var result = await base.TryOpenReadablePipeAsync(path, cancellationToken);
            if (result?.FileDescriptor is { } reader)
            {
                if (WaitForWriter)
                    _producerReader = reader;
                OpenedPaths.Enqueue(path.Path);
            }
            return result;
        }

        public override async ValueTask<DescriptorReadBuffer> ReadAsync(
            FileDescriptor descriptor, DescriptorReadRequest request, CancellationToken cancellationToken)
        {
            if (descriptor == _producerReader)
                await _writerPending.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(descriptor, request, cancellationToken);
        }

        protected override Task<CommandExecutionResult>? RunCustomFixtureCommandAsync(CommandInvocation command, CancellationToken cancel) =>
            command.CommandName switch
            {
                "diff" => CompareAsync(command, cancel),
                "produce" => ProduceAsync(command, cancel),
                "wait-for-cancel" => WaitAsync(cancel),
                _ => null
            };

        private async Task<CommandExecutionResult> CompareAsync(CommandInvocation command, CancellationToken cancel)
        {
            Assert.Equal(2, command.Arguments.Count);
            using var memory = MemoryBudget.CreateScope();
            var left = await ReadInputAsync(command.Arguments[0]);
            var right = await ReadInputAsync(command.Arguments[1]);
            Assert.True(left.Span.SequenceEqual("red\n"u8));
            if (left.Span.SequenceEqual(right.Span))
                return new CommandExecutionResult.Completed(0);
            Assert.True(right.Span.SequenceEqual("blue\n"u8));
            await WriteAsync(command.StdOut, "1c1\n< red\n---\n> blue\n"u8.ToArray(), cancel);
            return new CommandExecutionResult.Completed(1);

            async Task<ReadOnlyMemory<byte>> ReadInputAsync(ShellValue value)
            {
                var path = new FilePathLookup(new ShellPath(value.ToUtf8String()), FileLinkFollowing.Follow);
                var opened = await this.OpenFileAsync(path, cancel);
                var descriptor = opened.FileDescriptor ?? throw new InvalidOperationException("The diff input did not open.");
                try { return (await this.TryReadAllBytesAsync(descriptor, 32, memory, cancel)).GetContentOrThrow(); }
                finally { await CloseDescriptorAsync(descriptor); }
            }
        }

        private async Task<CommandExecutionResult> ProduceAsync(CommandInvocation command, CancellationToken cancel)
        {
            var write = WriteAsync(command.StdOut, Payload, cancel);
            WriterWasBlocked = !write.IsCompleted;
            _writerPending.SetResult();
            await write;
            return new CommandExecutionResult.Completed(0);
        }

        private async Task<CommandExecutionResult> WaitAsync(CancellationToken cancel)
        {
            Parked.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancel); }
            finally { ProducerSettled = true; }
            return new CommandExecutionResult.Completed(0);
        }

    }
}
