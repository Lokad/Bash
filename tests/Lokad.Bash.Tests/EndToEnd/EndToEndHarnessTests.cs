using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests.EndToEnd;

public sealed class EndToEndHarnessTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PipeRejectsWrongEndWithoutChangingBufferedBytes(bool wrongEndWrite)
    {
        await using var host = new TestHost();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (reader, writer) = Assert.IsType<PipeDescriptors>(
            (await host.CreatePipeAsync(CancellationToken.None, deadline.Token)).Descriptors);
        var legalBytes = new byte[] { 0xff, (byte)'\n' };
        var request = DescriptorReadRequest.UpTo(16);
        Assert.Equal(DescriptorWriteResult.Open, await host.WriteAsync(writer, legalBytes, deadline.Token));

        if (wrongEndWrite)
        {
            Assert.Equal(DescriptorWriteResult.WriteFailure,
                await host.WriteAsync(reader, "extra"u8.ToArray(), deadline.Token));
        }
        else
        {
            using var rejected = await host.ReadAsync(writer, request, deadline.Token);
            Assert.Equal(ByteReadResult.ReadFailure, rejected.Result);
            Assert.True(rejected.Content.IsEmpty);
        }

        Assert.Null(await host.CloseDescriptorAsync(writer));
        using (var read = await host.ReadAsync(reader, request, deadline.Token))
        {
            Assert.Equal(legalBytes, read.Content.ToArray());
            Assert.Equal(ByteReadResult.Success(legalBytes.Length, reachedEoF: true), read.Result);
            read.Consume(read.Content.Length);
        }
        using (var eof = await host.ReadAsync(reader, request, deadline.Token))
        {
            Assert.True(eof.Content.IsEmpty);
            Assert.Equal(ByteReadResult.EndOfFile, eof.Result);
        }
        Assert.Null(await host.CloseDescriptorAsync(reader));
        Assert.Equal(0, host.OpenPipeCount);
    }

    [Fact]
    public async Task PreparedRunRetiresExportsAndKeepsItsByteSnapshotAcrossHostReuse()
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var budget = new RunRetirementBudget(governor);
        await using var host = new ExportTestHost { MemoryBudget = budget };
        host.BeforeCommand = command =>
            Assert.True(Assert.Single(command.Functions).Source.Span.StartsWith("emit ()"u8));
        var first = await EndToEndHarness.RunScriptBytesAsync(
            """
            emit() { IFS= read -r value; printf '%s' "$value"; printf '\376' >&2; printf '%s' "$value" >saved; }
            export -f emit
            /usr/bin/true
            emit
            """,
            host, new byte[] { 0xff, (byte)'\n' });
        var second = await EndToEndHarness.RunScriptAsync("printf next; printf changed >&2", host);

        Assert.Equal(1, host.Calls);
        Assert.Equal(0, first.ExitCode);
        Assert.Equal(new byte[] { 0xff }, first.StdOut);
        Assert.Equal(new byte[] { 0xfe }, first.StdErr);
        Assert.Equal(0, second.ExitCode);
        Assert.Equal("next", second.StdOut);
        Assert.Equal("changed", second.StdErr);
        Assert.Equal(new byte[] { 0xff }, host.ReadFileBytes("/saved"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal([0, 0], budget.LiveChildrenAtRetirement);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusedPreparedHostReleasesEachRunAndKeepsItsEffects(bool defineFunction)
    {
        var budget = new MemoryGovernor(1024 * 1024);
        await using var host = new TestHost { MemoryBudget = budget };
        for (var run = 0; run < 3; run++)
        {
            if (defineFunction)
            {
                var input = $"value-{run}";
                host.SetStandardInput(input + "\n");
                var result = await EndToEndHarness.RunWithConfiguredInputAsync(
                    "read -r value; f(){ printf '%s' \"$value\"; }; export -f f; f; f >output", host);

                Assert.Equal(0, result.ExitCode);
                Assert.Equal(input, host.StandardOutput.TextContent);
                ByteCaptureAssert.Empty(host.StandardError.Content);
                Assert.Equal(input, host.ReadFile("/output"));
            }
            else
            {
                Assert.Equal(0, (await EndToEndHarness.RunScriptAsync(":", host)).ExitCode);
            }
            Assert.Equal(0, host.OpenFileCount);
            Assert.Equal(0, budget.ReservedBytes);
        }
    }

    [Fact]
    public async Task CallerOwnedPreparedEvaluationRetainsItsStateUntilOwnerRetires()
    {
        var budget = new MemoryGovernor(1024 * 1024);
        await using var host = new TestHost { MemoryBudget = budget };
        using (var caller = budget.CreateScope())
        {
            var evaluation = new Eval(Parser.Parse("f(){ printf retained; }; export -f f; f"));
            var result = await new Engine().RunAsync(evaluation, host, caller, CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("retained", host.StandardOutput.TextContent);
            Assert.True(budget.ReservedBytes > 0);
        }
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal("retained", host.StandardOutput.TextContent);
    }

    [Theory]
    [InlineData("cat", 0, "", "")]
    [InlineData("cat <&-", 1, "", "cat: Bad file descriptor\n")]
    [InlineData("cat input", 0, "body", "")]
    [InlineData("cat input >&-", 1, "", "cat: Bad file descriptor\n")]
    [InlineData("printf body | cat; printf '<%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"", 0, "body<0:0 0>", "")]
    [InlineData("printf body | cat >&-; printf '<%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"", 0, "<1:0 1>", "cat: Bad file descriptor\n")]
    public async Task SyntheticCatPublishesDescriptorOutcomeAndSettlesOwnership(
        string script, int status, string stdout, string stderr)
    {
        await using var host = EndToEndHarness.BuildTree([("/input", "body")]);
        var result = await EndToEndHarness.RunScriptAsync(script, host);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(stdout, result.StdOut);
        Assert.Equal(stderr, result.StdErr);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, host.OpenPipeCount);
    }

    [Fact]
    public async Task SyntheticCatStopsAfterNormalDownstreamClosure()
    {
        await using var host = new TerminalOutputHost(DescriptorWriteResult.Closed);
        host.AddFile("/first", "body");
        var result = await EndToEndHarness.RunScriptAsync("cat first missing", host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("body"u8.ToArray(), Assert.Single(host.WriteAttempts));
        Assert.Empty(result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, host.OpenPipeCount);
    }

    [Theory]
    [InlineData("fixture-bindings", "", 1, "", "")]
    [InlineData("fixture-bindings", "other=value\n", 1, "", "")]
    [InlineData("fixture-bindings", "other=value\nprobe_a=value\n", 0, "probe_a=value\n", "")]
    [InlineData("fixture-bindings <&-", "probe_a=value\n", 1, "", "fixture-bindings: Bad file descriptor\n")]
    [InlineData("fixture-bindings >&-", "probe_a=value\n", 1, "", "fixture-bindings: Bad file descriptor\n")]
    public async Task BindingProjectionReportsTheReachedDescriptorOutcome(
        string script, string input, int status, string stdout, string stderr)
    {
        var budget = new MemoryGovernor(1024 * 1024);
        await using var host = new TestHost { MemoryBudget = budget };
        var result = await EndToEndHarness.RunScriptAsync(script, host, Encoding.UTF8.GetBytes(input));

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(stdout, result.StdOut);
        Assert.Equal(stderr, result.StdErr);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, host.OpenPipeCount);
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task BindingProjectionPreservesAnUnterminatedByteRecord()
    {
        await using var host = new TestHost();
        byte[] record = [.."declare -x probe_a="u8, 0xff, (byte)'\r'];
        var result = await EndToEndHarness.RunScriptBytesAsync("fixture-bindings", host, record);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([..record, (byte)'\n'], result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task BindingProjectionKeepsInputFailureDistinctAfterReadingBytes()
    {
        var budget = new MemoryGovernor(1024 * 1024);
        await using var host = new FailingBindingInputHost { MemoryBudget = budget };
        var input = "probe_a=value\n" + new string('x', 16 * 1024);
        var result = await EndToEndHarness.RunScriptAsync(
            "fixture-bindings 2>diagnostics", host, Encoding.UTF8.GetBytes(input));

        Assert.Equal(2, host.ReadCount);
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal("fixture-bindings: Fixture input failed\n", host.ReadFile("/diagnostics"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, host.OpenPipeCount);
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Theory]
    [InlineData(false, 0, "")]
    [InlineData(true, 1, "fixture-bindings: Fixture output failed\n")]
    public async Task BindingProjectionStopsAfterItsFirstTerminalWrite(bool failure, int status, string stderr)
    {
        var outcome = failure ? DescriptorWriteResult.Failure(new OperationError("Fixture output failed\n"))
            : DescriptorWriteResult.Closed;
        var budget = new MemoryGovernor(1024 * 1024);
        await using var host = new TerminalOutputHost(outcome) { MemoryBudget = budget };
        var result = await EndToEndHarness.RunScriptAsync(
            "printf 'probe_a=value\\nprobe_b=another\\n' | fixture-bindings", host);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal("probe_a=value\n"u8.ToArray(), Assert.Single(host.WriteAttempts));
        Assert.Empty(result.StdOut);
        Assert.Equal(stderr, result.StdErr);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, host.OpenPipeCount);
        Assert.Equal(0, budget.ReservedBytes);
    }

    private sealed class RunRetirementBudget(IMemoryBudget inner) : IMemoryBudget
    {
        public ConcurrentQueue<int> LiveChildrenAtRetirement { get; } = new();

        public IMemoryScope CreateScope() => new RunScope(inner.CreateScope(), LiveChildrenAtRetirement);

        public bool TryReserve(long bytes, [NotNullWhen(true)] out IMemoryReservation? reservation) =>
            inner.TryReserve(bytes, out reservation);

        private sealed class RunScope(IMemoryScope owner, ConcurrentQueue<int> liveChildrenAtRetirement) : IMemoryScope
        {
            private readonly ConcurrentBag<IMemoryScope> _children = new();

            public IMemoryScope CreateScope()
            {
                var child = owner.CreateScope();
                _children.Add(child);
                return child;
            }

            public bool TryReserve(long bytes, [NotNullWhen(true)] out IMemoryReservation? reservation) =>
                owner.TryReserve(bytes, out reservation);

            public void Dispose()
            {
                var liveChildren = 0;
                foreach (var child in _children)
                {
                    // A zero-size admission observes whether the child is still live without charging it.
                    try
                    {
                        if (!child.TryReserve(0, out var probe)) continue;
                        probe.Dispose();
                        liveChildren++;
                    }
                    catch (ObjectDisposedException) { }
                }
                liveChildrenAtRetirement.Enqueue(liveChildren);
                owner.Dispose();
            }
        }
    }

    private sealed class FailingBindingInputHost : TestHost
    {
        public int ReadCount { get; private set; }

        public override ValueTask<DescriptorReadBuffer> ReadAsync(
            FileDescriptor descriptor, DescriptorReadRequest request, CancellationToken cancel)
        {
            if (descriptor == FileDescriptor.StdIn && ++ReadCount > 1)
            {
                var failure = ByteReadResult.Failure(0, new OperationError("Fixture input failed\n"), reachedEoF: false);
                return ValueTask.FromResult(DescriptorReadBuffer.Failure(failure));
            }
            return base.ReadAsync(descriptor, request, cancel);
        }
    }

    private sealed class TerminalOutputHost(DescriptorWriteResult outcome) : TestHost
    {
        public List<byte[]> WriteAttempts { get; } = [];

        public override ValueTask<DescriptorWriteResult> WriteAsync(
            FileDescriptor descriptor, ReadOnlyMemory<byte> content, CancellationToken cancel)
        {
            if (descriptor != FileDescriptor.StdOut) return base.WriteAsync(descriptor, content, cancel);
            WriteAttempts.Add(content.ToArray());
            return ValueTask.FromResult(outcome);
        }
    }
}
