using System.Runtime.InteropServices;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class ExecutionLifetimeTests
{
    [Theory]
    [InlineData("echo", "\n")]
    [InlineData("printf '%s'", "")]
    public Task CancelledWriteStaysChargedUntilTheHostSettles(string command, string suffix)
    {
        var payload = new string('x', 4096);
        return VerifyPendingWriteAsync($"{command} '{payload}' >out; after=1", payload + suffix);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(257)]
    public async Task CallerKeepsOneExactRowUntilItsWriteSettles(int nameLength)
    {
        var name = new string('f', nameLength);
        var state = new Eval(Parser.Parse($"{name}() {{ caller >out; }}; {name}"));
        var expected = $"0 {name}\n";
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;
        var descriptor = new FileDescriptor(9);

        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
        var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, write.FileDescriptor);
        Assert.Equal(expected, Utf8Text.Decode(write.Content));
        Assert.True(MemoryMarshal.TryGetArray(write.Content, out var backing));
        Assert.NotNull(backing.Array);
        Assert.Equal(expected.Length, backing.Array.Length);
        var pending = governor.ReservedBytes;
        write.SetResult(DescriptorWriteResult.Open);

        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, close.Descriptor);
        Assert.Equal(pending - expected.Length, governor.ReservedBytes);
        close.SetResult(null);
        Assert.Null(await state.GetNextStep());
        Assert.Equal(0, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task CallerOmitsTheRowWhenTheShellHasClosedStdout()
    {
        var name = new string('f', 257);
        var state = new Eval(Parser.Parse($"{name}() {{ caller 1>&-; }}; {name}"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Assert.Null(await state.GetNextStep(deadline.Token));
        Assert.Equal(0, state.LastExitCode);
    }

    [Fact]
    public Task CancelledExpansionDiagnosticStaysChargedUntilTheHostSettles()
    {
        var subject = "${" + new string('x', 4096) + " name}";
        return VerifyPendingWriteAsync("{ : \"" + subject + "\"; } 2>out; after=1", "line 1: " + subject + ": bad substitution\n");
    }

    [Fact]
    public async Task RewrittenBraceDiagnosticKeepsOnlyTheSpellingItUses()
    {
        var field = new string('p', 8192);
        const string prefix = "\"${present:-`printf '%s' '";
        const string suffix = "'; : '$((1 # note))'` }\"";
        var authored = await ObserveAsync("", line: 1);
        var rewritten = await ObserveAsync("\\\n", line: 2);

        Assert.Equal(authored, rewritten);

        async Task<long> ObserveAsync(string continuation, int line)
        {
            var state = new Eval(Parser.Parse(": " + prefix + "part" + continuation + field + suffix));
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            state.Memory.Budget = owner;
            var write = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            var content = Utf8Text.Decode(write.Content);
            var reserved = governor.ReservedBytes;
            write.SetResult(DescriptorWriteResult.Open);
            Assert.Null(await state.GetNextStep(deadline.Token));
            Assert.Equal(1, state.LastExitCode);
            Assert.Equal($"line {line}: bad substitution: no closing `)' in " + prefix + "part" + field + suffix + "\n", content);
            var settled = governor.ReservedBytes;
            Assert.True(settled < reserved);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return reserved - settled;
        }
    }

    [Fact]
    public async Task PlainAmbiguousRedirectionAdmitsTheExactSpellingRecord()
    {
        var pattern = new string('p', 4096) + "*";
        var script = $"shopt -s nullglob; : 2>err >{pattern}";
        var state = new Eval(Parser.Parse(script));
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;
        var descriptor = new FileDescriptor(9);

        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        Assert.Equal("/err", open.Path.Path);
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
        var listing = Assert.IsType<ListDirectoryOperation>(await state.GetNextStep());
        Assert.Equal("/", listing.Path.Path);
        listing.SetResult(DirectoryListingResult.Success([]));

        var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, write.FileDescriptor);
        Assert.Equal($"line 1: {pattern}: ambiguous redirect\n", Utf8Text.Decode(write.Content));
        Assert.True(MemoryMarshal.TryGetArray(write.Content, out var backing));
        Assert.NotNull(backing.Array);
        var length = write.Content.Length;
        Assert.True(length == backing.Array.Length,
            $"Expected exact diagnostic backing of {length:N0} bytes but observed {backing.Array.Length:N0}.");
        var pending = governor.ReservedBytes;
        write.SetResult(DescriptorWriteResult.Open);

        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, close.Descriptor);
        Assert.True(governor.ReservedBytes <= pending - length);
        close.SetResult(null);
        Assert.Null(await state.GetNextStep());
        Assert.Equal(1, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(99)]
    [InlineData(100)]
    public async Task AmbiguousRedirectionWritesOneExactBufferToReachedDescriptor(int line)
    {
        var operand = new byte[4096];
        operand.AsSpan().Fill((byte)'x');
        operand[^1] = 0xff;
        var prefix = System.Text.Encoding.ASCII.GetBytes($"line {line}: ");
        byte[] expected = [.. prefix, .. operand, .. ": ambiguous redirect\n"u8];
        var script = new string('\n', line - 1) + "a=('two fields' \"$1\"); i=0; : 2>out >${a[i++]} >later";
        var state = new Eval(Parser.Parse(script));
        state.ReplacePositionalParameters([ShellValue.FromBytes(operand)]);
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;
        var descriptor = new FileDescriptor(9);

        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
        var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, write.FileDescriptor);
        Assert.Equal(expected, write.Content.ToArray());
        Assert.True(MemoryMarshal.TryGetArray(write.Content, out var backing));
        Assert.NotNull(backing.Array);
        Assert.Equal(expected.Length, backing.Array.Length);
        var pending = governor.ReservedBytes;
        write.SetResult(DescriptorWriteResult.Open);

        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, close.Descriptor);
        Assert.True(governor.ReservedBytes <= pending - expected.Length);
        close.SetResult(null);
        Assert.Null(await state.GetNextStep());
        Assert.Equal(1, state.LastExitCode);
        Assert.Equal(ShellValue.FromText("2"), state.Variables["i"]);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public Task CancelledPreparedTerminalDiagnosticStaysChargedUntilTheHostSettles()
    {
        var target = new string('x', 4096);
        return VerifyPendingWriteAsync($"builtin '{target}' 2>out; after=1", $"line 1: builtin: {target}: not a shell builtin\n");
    }

    [Fact]
    public Task CancelledTrapListingStaysChargedUntilTheHostSettles()
    {
        var action = new string('x', 4096);
        return VerifyPendingWriteAsync($"trap '{action}' INT; trap -p INT >out; after=1", $"trap -- '{action}' SIGINT\n");
    }

    [Fact]
    public Task CancelledHashTargetDiagnosticStaysChargedUntilTheHostSettles()
    {
        var name = new string('x', 4096);
        return VerifyPendingWriteAsync($"hash -t '{name}' 2>out; after=1", $"line 1: hash: {name}: not found\n");
    }

    [Fact]
    public Task CancelledPrintfDiagnosticStaysChargedUntilTheHostSettles()
    {
        var number = new string('x', 4096);
        return VerifyPendingWriteAsync($"printf '%d' '{number}' 2>out; after=1", $"line 1: printf: {number}: invalid number\n");
    }

    [Fact]
    public async Task ClosedPrintfStderrDoesNotReserveDiscardedConversionDiagnostics()
    {
        var operand = new string('x', 4095);
        var state = new Eval(Parser.Parse("printf 'ab%n%d%d%n' before \"$1\" \"$2\" after 2>&-"));
        state.ReplacePositionalParameters([ShellValue.FromText("1" + operand), ShellValue.FromText("2" + operand)]);
        var governor = new MemoryGovernor(44 * 1024);
        using var owner = governor.CreateScope();
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueAppendResult(DescriptorWriteResult.Open);

        await new Engine().RunAsync(state, host, owner, CancellationToken.None);

        var write = Assert.Single(host.Appends);
        Assert.Equal(FileDescriptor.StdOut, write.Descriptor);
        Assert.Equal("ab12"u8.ToArray(), write.Content);
        Assert.Equal(ShellValue.FromText("2"), state.Variables["before"]);
        Assert.Equal(ShellValue.FromText("4"), state.Variables["after"]);
        Assert.Equal(1, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("written")]
    [InlineData("failure")]
    [InlineData("refused")]
    [InlineData("cancelled")]
    public async Task PrintfReturnsFormattedOutputAllowanceBeforeWriteFailureDiagnostic(string settlement)
    {
        var narrow = await MeasureAsync(1024);
        var wide = await MeasureAsync(8192);

        Assert.True(wide.Output > narrow.Output);
        Assert.True(wide.Diagnostic == narrow.Diagnostic,
            $"The pending diagnostic held {narrow.Diagnostic} bytes after narrow output and "
            + $"{wide.Diagnostic} after wide output.");
        Assert.Equal(narrow.Settled, wide.Settled);

        async Task<(long Output, long? Diagnostic, long Settled)> MeasureAsync(int width)
        {
            var state = new Eval(Parser.Parse("printf '%*s%n' \"$1\" z count; status=$?"));
            var expectedCount = ShellValue.FromInteger(width);
            state.ReplacePositionalParameters([expectedCount]);
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var cancellation = new CancellationTokenSource();
            state.Memory.Budget = owner;
            var completion = state.EnsureRunning(cancellation.Token);

            var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
            Assert.Equal(FileDescriptor.StdOut, write.FileDescriptor);
            Assert.Equal(width, write.Content.Length);
            Assert.True(write.Content.Span[..^1].IndexOfAnyExcept((byte)' ') < 0);
            Assert.Equal((byte)'z', write.Content.Span[^1]);
            Assert.Equal(expectedCount, state.Variables["count"]);
            var outputBytes = governor.ReservedBytes;

            var failed = settlement != "written";
            write.SetResult(failed ? DescriptorWriteResult.WriteFailure : DescriptorWriteResult.Open);
            long? diagnosticBytes = null;
            if (failed)
            {
                var diagnostic = Assert.IsType<WriteOperation>(await state.GetNextStep());
                Assert.Equal(FileDescriptor.StdErr, diagnostic.FileDescriptor);
                Assert.True(diagnostic.Content.Span.SequenceEqual("line 1: printf: write error: Bad file descriptor\n"u8));
                Assert.Equal(expectedCount, state.Variables["count"]);
                diagnosticBytes = governor.ReservedBytes;

                if (settlement == "cancelled")
                {
                    cancellation.Cancel();
                    var endedEarly = await Task.WhenAny(completion, Task.Delay(50)) == completion;
                    var pending = governor.ReservedBytes;
                    diagnostic.SetResult(DescriptorWriteResult.Open);
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
                    Assert.False(endedEarly);
                    Assert.Equal(diagnosticBytes.Value, pending);
                    Assert.False(state.Variables.ContainsKey("status"));
                }
                else
                    diagnostic.SetResult(settlement == "refused" ? DescriptorWriteResult.WriteFailure : DescriptorWriteResult.Open);
            }

            if (settlement != "cancelled")
            {
                Assert.Null(await state.GetNextStep());
                await completion;
                Assert.Equal(ShellValue.FromInteger(failed ? 1 : 0), state.Variables["status"]);
            }
            var settledBytes = governor.ReservedBytes;
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return (outputBytes, diagnosticBytes, settledBytes);
        }
    }

    [Fact]
    public async Task PrintfReleasesEachDiagnosticBeforeTheNextConversion()
    {
        var firstOperand = MakeOperand((byte)'1', 0xff);
        var secondOperand = MakeOperand((byte)'2', 0xfe);
        var state = new Eval(Parser.Parse("printf -- 'ab%n%d%d%n' before \"$1\" \"$2\" after 2>out"));
        state.ReplacePositionalParameters([ShellValue.FromBytes(firstOperand), ShellValue.FromBytes(secondOperand)]);
        var governor = new MemoryGovernor(512 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;
        var descriptor = new FileDescriptor(9);

        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
        var first = await ReceiveDiagnosticAsync(firstOperand);
        var second = await ReceiveDiagnosticAsync(secondOperand);
        var output = Assert.IsType<WriteOperation>(await state.GetNextStep());
        Assert.Equal(FileDescriptor.StdOut, output.FileDescriptor);
        Assert.Equal("ab12"u8.ToArray(), output.Content.ToArray());
        output.SetResult(DescriptorWriteResult.Open);
        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, close.Descriptor);
        close.SetResult(null);

        Assert.Null(await state.GetNextStep());
        Assert.Equal(1, state.LastExitCode);
        Assert.Equal(ShellValue.FromText("4"), state.Variables["after"]);
        Assert.Equal(first, second);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);

        async Task<long> ReceiveDiagnosticAsync(byte[] operand)
        {
            var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
            Assert.Equal(descriptor, write.FileDescriptor);
            byte[] expected = [.. "line 1: printf: "u8, .. operand, .. ": invalid number\n"u8];
            Assert.Equal(expected, write.Content.ToArray());
            Assert.Equal(ShellValue.FromText("2"), state.Variables["before"]);
            Assert.False(state.Variables.ContainsKey("after"));
            var reserved = governor.ReservedBytes;
            write.SetResult(DescriptorWriteResult.Open);
            return reserved;
        }

        static byte[] MakeOperand(byte first, byte last)
        {
            var bytes = new byte[4096];
            bytes.AsSpan().Fill((byte)'x');
            bytes[0] = first;
            bytes[^1] = last;
            return bytes;
        }
    }

    [Theory]
    [InlineData("cd \"-$1\"", "line 1: cd: -", ": invalid option\ncd: usage: cd [-Le] [--] [dir]\n", 2, 56 * 1024, 1)]
    [InlineData("trap -p \"$1\"", "line 1: trap: ", ": invalid signal specification\n", 1, 32 * 1024, 4096)]
    public async Task RejectedOperandFitsWithOneDiagnosticBuffer(
        string command, string prefix, string suffix, int status, int allowance, int reportedBytes)
    {
        var operand = new byte[4096];
        operand.AsSpan().Fill((byte)'x');
        operand[0] = 0xff;
        operand[^1] = 0xfe;
        byte[] expected = [.. System.Text.Encoding.ASCII.GetBytes(prefix), .. operand.AsSpan(0, reportedBytes),
            .. System.Text.Encoding.ASCII.GetBytes(suffix)];
        var state = new Eval(Parser.Parse(command + " 2>out"));
        state.ReplacePositionalParameters([ShellValue.FromBytes(operand)]);
        var governor = new MemoryGovernor(allowance);
        using var owner = governor.CreateScope();
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueOpenFileDescriptor(9);
        host.EnqueueAppendResult(DescriptorWriteResult.Open);

        await new Engine().RunAsync(state, host, owner, CancellationToken.None);

        var write = Assert.Single(host.Appends);
        Assert.Equal(new FileDescriptor(9), write.Descriptor);
        Assert.Equal(expected, write.Content);
        Assert.Equal(new FileDescriptor(9), Assert.Single(host.CloseRequests));
        Assert.Equal(status, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    private static async Task VerifyPendingWriteAsync(string script, string expected)
    {
        var state = new Eval(Parser.Parse(script));
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;
        using var cancellation = new CancellationTokenSource();
        var completion = state.EnsureRunning(cancellation.Token);
        var descriptor = new FileDescriptor(9);
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep(CancellationToken.None));
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
        var write = Assert.IsType<WriteOperation>(await state.GetNextStep(CancellationToken.None));
        Assert.Equal(descriptor, write.FileDescriptor);

        var before = governor.ReservedBytes;
        cancellation.Cancel();
        var next = state.GetNextStep(CancellationToken.None);
        var publishedEarly = await Task.WhenAny(next, Task.Delay(TimeSpan.FromMilliseconds(100))) == next;
        var pending = governor.ReservedBytes;
        var content = System.Text.Encoding.UTF8.GetString(write.Content.Span);
        write.SetResult(DescriptorWriteResult.Open);

        var close = Assert.IsType<CloseDescriptorOperation>(await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(descriptor, close.Descriptor);
        close.SetResult(null);
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(expected, content);
        Assert.False(publishedEarly, $"Close was published while the write was pending. Allowance: {before} before cancellation and {pending} while pending.");
        Assert.Equal(before, pending);
        Assert.True(governor.ReservedBytes < pending);
        Assert.False(state.Variables.ContainsKey("after"));
    }

    [Theory]
    [InlineData("first | second | third", true)]
    [InlineData("value=$(printf nested)", false)]
    [InlineData("read value <<<'value'", false)]
    public async Task CancelledPipeAcquisitionClosesEveryLateEndpoint(string command, bool earlierPipe)
    {
        var state = new Eval(Parser.Parse(command + "; after=1"));
        var governor = new MemoryGovernor(128 * 1024);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;
        using var cancellation = new CancellationTokenSource();
        var completion = state.EnsureRunning(cancellation.Token);
        var creation = Assert.IsType<CreatePipeOperation>(await state.GetNextStep(CancellationToken.None));
        if (earlierPipe)
        {
            creation.SetResult(PipeCreationResult.Created(new PipeDescriptors(30, 31)));
            creation = Assert.IsType<CreatePipeOperation>(await state.GetNextStep(CancellationToken.None));
        }

        var before = governor.ReservedBytes;
        cancellation.Cancel();
        var next = state.GetNextStep(CancellationToken.None);
        var publishedEarly = await Task.WhenAny(next, Task.Delay(TimeSpan.FromMilliseconds(100))) == next;
        var pending = governor.ReservedBytes;
        creation.SetResult(PipeCreationResult.Created(new PipeDescriptors(32, 33)));

        var closed = new List<FileDescriptor>();
        while (true)
        {
            EvaluationOperation? operation;
            try { operation = await next.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException e) when (e.CancellationToken == cancellation.Token) { break; }
            var close = Assert.IsType<CloseDescriptorOperation>(operation);
            closed.Add(close.Descriptor);
            close.SetResult(closed.Count == 1 ? new OperationError("Synthetic close failure\n") : null);
            next = state.GetNextStep(CancellationToken.None);
        }
        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(earlierPipe
            ? [new FileDescriptor(33), new FileDescriptor(32), new FileDescriptor(31), new FileDescriptor(30)]
            : new[] { new FileDescriptor(33), new FileDescriptor(32) }, closed);
        Assert.False(publishedEarly);
        Assert.Equal(before, pending);
        Assert.False(state.Variables.ContainsKey("after"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepresentationOverflowReportsOnceBeforeAllocatingTheExpansion(bool redirected)
    {
        await using var host = new TestHost();
        // Bash's sequence count limit is higher than the CLR backing-array limit.
        var command = $"printf '%s' {{0..{Array.MaxLength - 1}}}";
        var script = redirected ? "{ " + command + "; } 2>/errors" : command + " >/out";
        var result = await host.RunAsync(script, CancellationToken.None);
        var diagnostic = redirected ? host.ReadFile("/errors") : host.StandardError.TextContent;

        Assert.Equal(2, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Contains("CLR array length limit", diagnostic);
        Assert.Single(diagnostic.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        if (redirected)
            ByteCaptureAssert.Empty(host.StandardError.Content);
        else
            Assert.False(await EndToEndHarness.FileExistsAsync(host, "/out"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(20000)]
    public async Task CompletedIterationsReuseLiveMemory(int iterations)
    {
        var governor = new MemoryGovernor(128 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        var result = await host.RunAsync(
            $"for ((i=0; i<{iterations}; i++)); do :; done; printf 'done:%s' \"$i\"",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"done:{iterations}", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, governor.ReservedBytes);
        Assert.InRange(governor.PeakBytes, 1, governor.LimitBytes);
    }

    [Fact]
    public async Task CpuOnlyExpansionObservesCancellationAndRefundsItsOwner()
    {
        using var cancellation = new CancellationTokenSource();
        var governor = new MemoryGovernor(64 * 1024 * 1024);
        var memory = new CountingMemoryBudget(governor);
        var admissions = 0;
        memory.ReservationUpdated += () =>
        {
            if (++admissions == 16)
                cancellation.Cancel();
        };
        await using var host = new TestHost { MemoryBudget = memory };

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.RunAsync("x=a; while :; do x=$x$x; done; printf unexpected", cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.True(admissions >= 16);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task ArithmeticObservesCancellationDuringSustainedBinding()
    {
        using var cancellation = new CancellationTokenSource();
        var reads = 0;
        var expression = ArithmeticOperand.FromValue(ShellValue.FromText(
            string.Join('+', Enumerable.Repeat("value", 10000))));

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await ArithmeticEvaluation.EvaluateAsync<string>(expression, Bind,
                (_, _, _) => throw new InvalidOperationException("Unexpected assignment"), null, cancellation.Token));

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(500, reads);

        ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            if (++reads == 500)
                cancellation.Cancel();
            return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>("value", 1));
        }
    }

    [Theory]
    [InlineData("echo borrowed >/out", "borrowed\n")]
    [InlineData("a=$'borrowed\\r\\377'; echo -e -nnE \"$a\" >\"/out$((a=8))\"", "borrowed\rÿ")]
    [InlineData("a=$'borrowed\\r\\377'; echo -nne \"$a\" >\"/out$((a=8))\"", "borrowed\rÿ")]
    [InlineData("echo borrowed >/out\n)\n", "borrowed\n")]
    [InlineData("trap 'echo borrowed >/out' EXIT; exit 7", "borrowed\n")]
    [InlineData("trap $'trap - EXIT\\necho borrowed >/out\\n' EXIT; exit 7", "borrowed\n")]
    [InlineData("a=borrowed; f(){ local -n a=a; echo \"$a\" >/out; }; f 2>/dev/null", "borrowed\n")]
    [InlineData("declare -n a=a 2>/out", "line 1: declare: a: nameref variable self references not allowed\n")]
    [InlineData("printf '%d' $'\\377' 2>/out", "line 1: printf: ÿ: invalid number\n")]
    [InlineData("if false; then printf wrong; elif false; then printf wrong; elif printf borrowed >/out; then printf wrong; fi", "borrowed")]
    public async Task CancellationRetainsBorrowedOutputUntilWriteAndCloseSettle(string source, string expected)
    {
        using var cancellation = new CancellationTokenSource();
        var governor = new MemoryGovernor(64 * 1024);
        var writeEntered = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeComplete = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new TestOperationVisitor([])
        {
            MemoryBudget = governor,
            BeforeAppend = (_, content) => writeEntered.SetResult(content),
            BeforeDescriptorClose = _ => closeEntered.SetResult()
        };
        host.EnqueueOpenFileDescriptor(9);
        host.EnqueueAppendTask(writeComplete.Task);
        host.EnqueueCloseDescriptorTask(closeComplete.Task);
        var running = BashScript.RunAsync(host, source, EvaluationOptions.Default, cancellation.Token);
        try
        {
            var borrowed = await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            Assert.False(running.IsCompleted);
            Assert.True(governor.ReservedBytes > 0);
            // Latin1 names each expected byte directly, including malformed UTF-8 diagnostics.
            Assert.Equal(System.Text.Encoding.Latin1.GetBytes(expected), borrowed.ToArray());

            writeComplete.SetResult(DescriptorWriteResult.Open);
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(running.IsCompleted);
            Assert.True(governor.ReservedBytes > 0);
        }
        finally
        {
            writeComplete.TrySetResult(DescriptorWriteResult.Open);
            closeComplete.TrySetResult();
        }

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(new FileDescriptor(9), Assert.Single(host.CloseRequests));
        Assert.Equal(0, governor.ReservedBytes);
    }
}
