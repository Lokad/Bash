using System.Runtime.InteropServices;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class CommandSubstitutionCaptureTests
{
    [Theory]
    [InlineData(false, "accept", nameof(SubstitutionInputCopyOutcome.ReachedEof))]
    [InlineData(true, "accept", nameof(SubstitutionInputCopyOutcome.ReadFailed))]
    [InlineData(false, "fail", nameof(SubstitutionInputCopyOutcome.WriteFailed))]
    [InlineData(true, "fail", nameof(SubstitutionInputCopyOutcome.WriteFailed))]
    [InlineData(false, "close", nameof(SubstitutionInputCopyOutcome.DownstreamClosed))]
    [InlineData(false, "already-closed", nameof(SubstitutionInputCopyOutcome.DownstreamClosed))]
    public async Task SubstitutionInputCopySettlesTheBorrowAtTheReachedTransferOutcome(
        bool readFails, string outputBehavior, string expectedOutcome)
    {
        var readError = new OperationError("copy input failed\n") { Kind = OperationErrorKind.PermissionDenied };
        var writeError = new OperationError("copy output failed\n");
        var input = new FileDescriptor(71);
        var output = outputBehavior == "already-closed" ? FileDescriptor.Closed : new FileDescriptor(72);
        var bytes = "prefix\r\n"u8.ToArray();
        var commits = new List<int>();
        var memory = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        var owner = new DescriptorReadBufferOwner(commits.Add, memory);
        var read = readFails ? ByteReadResult.Failure(bytes.Length, readError, reachedEoF: false)
            : ByteReadResult.Success(bytes.Length, reachedEoF: true);
        var host = new TestOperationVisitor([])
        {
            RecordAppends = true,
            MemoryBudget = memory,
            ReadOverride = _ => ValueTask.FromResult(owner.Borrow(bytes, read, canRetain: false))
        };
        if (!output.IsClosed)
            host.EnqueueAppendResult(outputBehavior switch
            {
                "accept" => DescriptorWriteResult.Open,
                "fail" => DescriptorWriteResult.Failure(writeError),
                "close" => DescriptorWriteResult.Closed,
                _ => throw new InvalidOperationException("Unknown output behavior.")
            });
        var completion = new TaskCompletionSource<SubstitutionInputCopyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new CopySubstitutionInputOperation(completion, input, output);

        await ShellOperationDispatcher.DispatchAsync(request, host, CancellationToken.None);
        var result = await completion.Task;

        Assert.Equal(expectedOutcome, result.Outcome.ToString());
        Assert.Equal(result.Outcome switch
        {
            SubstitutionInputCopyOutcome.ReadFailed => readError,
            SubstitutionInputCopyOutcome.WriteFailed => writeError,
            _ => (OperationError?)null
        }, result.Error);
        Assert.Equal(output.IsClosed ? 0 : bytes.Length, Assert.Single(commits));
        if (output.IsClosed)
            Assert.Empty(host.Appends);
        else
        {
            var write = Assert.Single(host.Appends);
            Assert.Equal(output, write.Descriptor);
            Assert.Equal(bytes, write.Content);
        }
    }

    [Theory]
    [BothExecutionModes("$()", "<7:x7>")]
    [BothExecutionModes("$( \t\n )", "<7:x7>")]
    [BothExecutionModes("$(\\\n\t)", "<7:x7>")]
    [BothExecutionModes("$(# ignored\n)", "<7:x7>")]
    [BothExecutionModes("``", "<7:x7>")]
    [BothExecutionModes("`\\\n\t`", "<7:x7>")]
    [BothExecutionModes("`# ignored`", "<0:x0>")]
    [BothExecutionModes("$(:)", "<0:x0>")]
    public async Task BlankCommandSubstitutionPreservesThePreviousCaptureStatus(
        bool prepared, string substitution, string expected)
    {
        await using var host = new TestHost();
        var script = "value=\"$(printf x; exit 7)" + substitution + "$?\"\n"
            + "printf '<%s:%s>' \"$?\" \"$value\"";
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("$()", "x7")]
    [BothExecutionModes("$(# ignored\n)", "x0")]
    public async Task HereDocumentUsesTheAuthoredSubstitutionBodyForBlankDetection(
        bool prepared, string substitution, string expected)
    {
        await using var host = new TestHost();
        var script = "read value <<END\n$(printf x; exit 7)" + substitution
            + "$?\nEND\nprintf '%s' \"$value\"";
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task CancelingAnAssignmentCaptureSettlesTheTemporaryCommandAndRefundsItsStorage()
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var host = new TestHost { MemoryBudget = governor };
        var writes = 0;
        host.BeforeAppend = (_, _, _) =>
        {
            writes++;
            cancellation.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.RunAsync("""
            value=caller
            value=temporary result=$(printf '%s' "$value" >selected; printf second) eval 'printf "%s" "$result"'
            """, cancellation.Token));

        Assert.Equal(1, writes);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CaptureWithOnlyTrailingBytesWarnsOnlyForNuls(bool pipe, bool hasNuls)
    {
        var state = new Eval(Parser.Parse(pipe ? "value=$(cmd)" : "value=$(<input)"));
        var content = hasNuls ? "\n\0\n\0\n"u8.ToArray() : "\n\n"u8.ToArray();
        var host = QueueCapture(content, pipe, Task.CompletedTask);
        if (hasNuls)
            host.EnqueueAppendResult(DescriptorWriteResult.Open);
        var governor = new MemoryGovernor(128 * 1024);
        using var budget = governor.CreateScope();

        await new Engine().RunAsync(state, host, budget, CancellationToken.None);

        Assert.Equal(pipe ? 7 : 0, state.LastExitCode);
        Assert.True(state.Variables["value"].IsEmpty);
        if (hasNuls)
        {
            var warning = Assert.Single(host.Appends);
            Assert.Equal(FileDescriptor.StdErr, warning.Descriptor);
            Assert.Equal("line 1: warning: command substitution: ignored null byte in input\n"u8.ToArray(), warning.Content);
        }
        else
            Assert.Empty(host.Appends);
        Assert.Equal(pipe ? [new FileDescriptor(11), new FileDescriptor(10)] : new[] { new FileDescriptor(10) },
            host.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
        budget.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrailingLfsAreTrimmedBeforeCaptureTransfer(bool pipe)
    {
        var content = new byte[65536];
        content.AsSpan().Fill((byte)'\n');
        content[0] = 0xff;
        var state = new Eval(Parser.Parse(pipe ? "value=$(cmd)" : "value=$(<input)"));
        var host = QueueCapture(content, pipe, Task.CompletedTask);
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        var governor = new MemoryGovernor(192 * 1024);
        using var budget = governor.CreateScope();

        await new Engine().RunAsync(state, host, budget, CancellationToken.None);

        Assert.Equal(pipe ? 7 : 0, state.LastExitCode);
        Assert.Equal(new byte[] { 0xff }, state.Variables["value"].Bytes.ToArray());
        Assert.Empty(host.Appends);
        Assert.Equal(pipe ? [new FileDescriptor(11), new FileDescriptor(10)] : new[] { new FileDescriptor(10) },
            host.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
        budget.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 513)]
    [InlineData(true, 1)]
    [InlineData(true, 513)]
    public async Task InteriorNulCaptureOwnsExactlyTheNormalizedBytes(bool pipe, int nulCount)
    {
        var content = new byte[4096];
        content.AsSpan().Fill((byte)'a');
        content[0] = 0xff;
        content.AsSpan(128, nulCount).Clear();
        "\r\0\n\n"u8.CopyTo(content.AsSpan(content.Length - 4));
        var state = new Eval(Parser.Parse(pipe ? "value=$(cmd)" : "value=$(<input)"));
        var host = QueueCapture(content, pipe, Task.CompletedTask);
        var governor = new MemoryGovernor(2 * 1024 * 1024);
        using var budget = governor.CreateScope();
        var started = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settle = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.BeforeAppend = (_, _) => started.SetResult(governor.ReservedBytes);
        host.EnqueueAppendTask(settle.Task);

        var execution = new Engine().RunAsync(state, host, budget, CancellationToken.None);
        try
        {
            var reserved = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(execution.IsCompleted);
            Assert.Equal(pipe ? [new FileDescriptor(11), new FileDescriptor(10)] : new[] { new FileDescriptor(10) },
                host.CloseRequests);
            Assert.False(state.Variables.ContainsKey("value"));
            Assert.True(reserved >= 4093 - nulCount);
            Assert.Equal(reserved, governor.ReservedBytes);
        }
        finally
        {
            settle.SetResult(DescriptorWriteResult.Open);
            await execution;
        }

        var expected = Enumerable.Repeat((byte)'a', 4092 - nulCount).Append((byte)'\r').ToArray();
        expected[0] = 0xff;
        var result = state.Variables["value"].Bytes;
        Assert.Equal(expected, result.ToArray());
        Assert.True(MemoryMarshal.TryGetArray(result, out var stored));
        Assert.Equal(expected.Length, Assert.IsType<byte[]>(stored.Array).Length);
        Assert.Equal(pipe ? 7 : 0, state.LastExitCode);
        Assert.Empty(state.GetDescriptorsForCleanup());
        var warning = Assert.Single(host.Appends);
        Assert.Equal(FileDescriptor.StdErr, warning.Descriptor);
        Assert.Equal("line 1: warning: command substitution: ignored null byte in input\n"u8.ToArray(), warning.Content);
        budget.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureRefundsUnneededBackingBeforeTheFinalClose(bool pipe)
    {
        var wide = new byte[16 * 1024];
        wide.AsSpan().Fill((byte)'\n');
        wide[0] = 0xff;

        var compact = await ObservePendingCloseAsync([0xff]);
        var trimmed = await ObservePendingCloseAsync(wide);

        Assert.Equal(compact, trimmed);

        async Task<long> ObservePendingCloseAsync(byte[] content)
        {
            var state = new Eval(Parser.Parse(pipe ? "value=$(cmd)" : "value=$(<input)"));
            var governor = new MemoryGovernor(128 * 1024);
            using var budget = governor.CreateScope();
            var closing = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var settle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = QueueCapture(content, pipe, settle.Task);
            host.BeforeDescriptorClose = descriptor =>
            {
                if (descriptor == new FileDescriptor(10))
                    closing.SetResult(governor.ReservedBytes);
            };

            var execution = new Engine().RunAsync(state, host, budget, CancellationToken.None);
            long reserved;
            try
            {
                reserved = await closing.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(execution.IsCompleted);
                Assert.False(state.Variables.ContainsKey("value"));
            }
            finally
            {
                settle.SetResult();
                await execution;
            }

            Assert.Equal(pipe ? 7 : 0, state.LastExitCode);
            Assert.Equal(new byte[] { 0xff }, state.Variables["value"].Bytes.ToArray());
            Assert.Equal(pipe ? [new FileDescriptor(11), new FileDescriptor(10)] : new[] { new FileDescriptor(10) },
                host.CloseRequests);
            Assert.Empty(state.GetDescriptorsForCleanup());
            budget.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return reserved;
        }
    }

    [Fact]
    public async Task DeferredCaptureRetiresItsSyntaxBeforeClosingTheReader()
    {
        var compact = await ObservePendingCloseAsync(1);
        var wide = await ObservePendingCloseAsync(64);
        Assert.Equal(compact, wide);

        static async Task<long> ObservePendingCloseAsync(int repetitions)
        {
            var governor = new MemoryGovernor(512 * 1024);
            using var budget = governor.CreateScope();
            var savedSource = new SourceMemory(budget.CreateScope());
            try
            {
                var scanner = new ShellScanContext { SyntaxMemory = savedSource.SyntaxMemory };
                var saved = Parser.Parse("saved() { kept=outer; }"u8.ToArray(), scanner);
                var later = Parser.Parse("capture_status=$?\nsaved"u8.ToArray(), scanner);
                var retainedSourceBytes = savedSource.SyntaxMemory.Bytes;
                var captureBody = "inner() { printf '%s' sample; }; inner; "
                    + string.Concat(Enumerable.Repeat(":; ", repetitions)) + "exit 7";
                var deferred = new Word([WordPart.FromText(WordPartKind.CommandSubstitutionQuoted, captureBody)]);
                var assignment = new SimpleCommand(
                    [new AssignmentWord(ShellSource.FromText("captured"), deferred, AssignmentOperator.Replace)],
                    [], [], SimpleCommand.NoDeclarationAssignments);
                var script = new ParsedScript([.. saved.Commands, assignment, .. later.Commands]);
                var state = new Eval(script, EvaluationDescriptorSetup.Standard, publishNextStep: null, onComplete: null,
                    EvaluationOptions.Default, budget, savedSource);
                try
                {
                    var closing = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var settle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var host = QueueCapture("sample\n"u8.ToArray(), pipe: true, settle.Task);
                    host.EnqueueAppendResult(DescriptorWriteResult.Open);
                    host.BeforeDescriptorClose = descriptor =>
                    {
                        if (descriptor == new FileDescriptor(10))
                            closing.SetResult(governor.ReservedBytes);
                    };

                    var execution = new Engine().RunAsync(state, host, budget, CancellationToken.None);
                    long pending;
                    try
                    {
                        pending = await closing.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        Assert.False(execution.IsCompleted);
                        Assert.False(state.Variables.ContainsKey("captured"));
                        Assert.Equal(retainedSourceBytes, savedSource.SyntaxMemory.Bytes);
                    }
                    finally
                    {
                        settle.SetResult();
                        await execution;
                    }

                    var childWrite = Assert.Single(host.Appends);
                    Assert.Equal(new FileDescriptor(11), childWrite.Descriptor);
                    Assert.Equal("sample"u8.ToArray(), childWrite.Content);
                    Assert.Equal(ShellValue.FromText("sample"), state.Variables["captured"]);
                    Assert.Equal(ShellValue.FromText("7"), state.Variables["capture_status"]);
                    Assert.Equal(ShellValue.FromText("outer"), state.Variables["kept"]);
                    Assert.Equal(0, state.LastExitCode);
                    Assert.Equal([new FileDescriptor(11), new FileDescriptor(10)], host.CloseRequests);
                    Assert.Empty(state.GetDescriptorsForCleanup());
                    return pending;
                }
                finally { state.ReleaseFunctions(); }
            }
            finally
            {
                savedSource.Release();
                budget.Dispose();
                Assert.Equal(0, governor.ReservedBytes);
            }
        }
    }

    private static TestOperationVisitor QueueCapture(byte[] content, bool pipe, Task finalClose)
    {
        var host = new TestOperationVisitor(pipe ? [7] : []) { RecordAppends = true };
        if (pipe)
        {
            host.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
            host.EnqueueCloseDescriptor();
            var starts = Enumerable.Range(1, content.Length - 1)
                .Where(start => content[start - 1] == (byte)'\n').ToArray();
            host.EnqueueReadResult(ReadResult.Success(content, starts, reachedEoF: true));
        }
        else
        {
            host.EnqueueOpenFileDescriptor(10);
            host.EnqueueByteReadResult(content, ByteReadResult.Success(content.Length, reachedEoF: true));
        }
        host.EnqueueCloseDescriptorTask(finalClose);
        return host;
    }

    [Fact]
    public async Task FinalCaptureBytesNeedNoExtraReadAndKeepCommandStatus()
    {
        var state = new Eval(Parser.Parse("value=$(cmd)"));
        var host = new TestOperationVisitor([7]);
        host.EnqueuePipeDescriptors(new PipeDescriptors(10, 11));
        host.EnqueueCloseDescriptor();
        host.EnqueueCloseDescriptor();
        host.EnqueueReadResult(ReadResult.Success(new byte[] { 0xff, 13, 10 }, [], reachedEoF: true));

        await new Engine().RunAsync(state, host);

        Assert.Equal(7, state.LastExitCode);
        Assert.Equal(ShellValue.FromBytes(new byte[] { 0xff, 13 }), state.Variables["value"]);
        Assert.Equal([new FileDescriptor(11), new FileDescriptor(10)], host.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task InputShorthandReadsRawBytesAndClosesOnlyTheOpenedFile()
    {
        var state = new Eval(Parser.Parse("value=$(<input)"));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueOpenFileDescriptor(10);
        host.EnqueueCloseDescriptor();
        byte[] content = [0xff, (byte)'a', 0, 13, 10, 10];
        host.EnqueueByteReadResult(content, ByteReadResult.Success(content.Length, reachedEoF: true));
        host.EnqueueAppendResult(DescriptorWriteResult.Open);

        await new Engine().RunAsync(state, host);

        Assert.Equal(0, state.LastExitCode);
        Assert.Equal(new byte[] { 0xff, (byte)'a', 13 }, state.Variables["value"].Bytes.ToArray());
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
        var warning = Assert.Single(host.Appends);
        Assert.Equal(FileDescriptor.StdErr, warning.Descriptor);
        Assert.Equal("line 1: warning: command substitution: ignored null byte in input\n"u8.ToArray(), warning.Content);
    }

    [Theory]
    [InlineData("$(<input)", "one\ntwo")]
    [InlineData("$(0<input;)", "one\ntwo")]
    [InlineData("$( ! <input )", "one\ntwo")]
    [InlineData("`< input`", "one\ntwo")]
    [InlineData("$(<input <input)", "")]
    [InlineData("$(x=y <input)", "")]
    [InlineData("$($unset <input)", "")]
    [InlineData("$(3<input)", "")]
    [InlineData("$(<<<data)", "")]
    [InlineData("$({ <input; })", "")]
    [InlineData("$(<input; printf tail)", "tail")]
    public async Task OnlyInputFileSubstitutionSyntaxReadsContents(string substitution, string expected)
    {
        var host = EndToEndHarness.BuildTree([("/input", "one\ntwo\n\n")]);
        var result = await EndToEndHarness.RunScriptAsync($"x={substitution}; printf '<%s>' \"$x\"", host);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<{expected}>", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("$(<missing\nprintf skip\n<\"$((i+=1))\")", "<0:input:1>", "")]
    [BothExecutionModes("$(0<missing\n<\"$((i+=1))\")", "<0:input:1>", "")]
    [BothExecutionModes("$(printf prefix\n<\"$((i+=1))\")", "<0:prefixinput:0>", "")]
    [BothExecutionModes("$(printf prefix; <1)", "<0:prefix:0>", "")]
    [BothExecutionModes("$(printf prefix\n! <missing)", "<1:prefix:0>", "line 4: missing: No such file or directory\n")]
    [BothExecutionModes("$(! <\"$((i+=1))\")", "<0:input:0>", "")]
    [BothExecutionModes("`0<\"$((i+=1))\"`", "<0:input:0>", "")]
    [BothExecutionModes("`printf prefix\n<1 # inline\n`", "<0:prefixinput:0>", "")]
    [BothExecutionModes("`printf prefix\n<1\n# after\n`", "<0:prefix:0>", "")]
    [BothExecutionModes("$(exec >&-\n<1)", "<1::0>", "")]
    [BothExecutionModes("$(exec >&-\n</dev/null)", "<0::0>", "")]
    public async Task FinalInputFileUsesTheReachedReaderAndBindings(bool prepared, string substitution, string stdout, string stderr)
    {
        var script = $"i=0\nv={substitution}\nprintf '<%s:%s:%s>' \"$?\" \"$v\" \"$i\"\n";
        await using var host = EndToEndHarness.BuildTree([("/1", "input\n")]);
        var exitCode = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, exitCode);
        Assert.Equal(stdout, host.StandardOutput.TextContent);
        Assert.Equal(stderr, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedPreparedInputKeepsCallerSelectionAcrossQuoteModeChanges(bool prepared)
    {
        const string script = """
            shopt -u extquote
            f() {
                v=$(<unreached
            printf unreached
            <"$((i+=1))")
                printf '<%s:%s:%s>' "$?" "$v" "$i"
            }
            i=0
            shopt -s extquote
            f
            f
            """;
        await using var host = EndToEndHarness.BuildTree([("/1", "first\n"), ("/2", "second\n")]);
        var exitCode = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, exitCode);
        Assert.Equal("<0:first:1><0:second:2>", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public void PreparedTerminalInputAndMarkerChecksObserveCancellationWhenReachedAgain()
    {
        var source = ShellSource.FromText("$(<path)");
        var scan = new ShellScanContext { ExtendedQuotesDisabled = true };
        Assert.Equal(ShellScanStatus.Complete, CommandSubstitutionScanner.ScanParsed(scan, source, 0,
            doubleQuoted: false, out _, out var syntax, out _));
        var capture = Assert.IsType<CommandSubstitutionSyntax.Parsed>(syntax);
        var (terminal, readInCaller) = capture.SelectPreparedInput(CancellationToken.None);
        Assert.Same(Assert.Single(capture.Script.Commands), terminal);
        Assert.True(readInCaller);
        Assert.False(capture.MayNeedExtendedQuoteReread(CancellationToken.None));
        var clone = capture with { Source = ShellSource.FromText("<$'path'") };
        Assert.True(clone.MayNeedExtendedQuoteReread(CancellationToken.None));
        Assert.Same(terminal, clone.SelectPreparedInput(CancellationToken.None).Input);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Equal(cancellation.Token, Assert.Throws<OperationCanceledException>(
            () => capture.SelectPreparedInput(cancellation.Token)).CancellationToken);
        Assert.Equal(cancellation.Token, Assert.Throws<OperationCanceledException>(
            () => capture.MayNeedExtendedQuoteReread(cancellation.Token)).CancellationToken);
    }

    [Fact]
    public async Task FinalInputFileStreamsRawBytesBeforeTheChildExitAction()
    {
        const string script = "v=$(trap 'printf end' EXIT; printf prefix\n<input)\nprintf '%s' \"$v\"";
        byte[] payload = [.. Enumerable.Repeat((byte)'x', 20000), 0xFF, 13, 10, 10];
        await using var host = new TestHost();
        host.AddFile("/input", payload);
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal<byte>([.. "prefix"u8, .. payload, .. "end"u8], host.StandardOutput.Content.ToArray());
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task CancelingAReachedFileCopySettlesBothDescriptors()
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/input", new string('x', 20000));
        var writes = 0;
        host.BeforeAppend = (_, _, _) =>
        {
            writes++;
            cancellation.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.RunAsync("v=$(exec >selected\n<input)", cancellation.Token));

        Assert.Equal(1, writes);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(null, 1)]
    public async Task FileCopyCancellationPreservesAcceptedWindows(int? lateRead, int acceptedWindows)
    {
        const int windowLength = 3;
        var governor = new MemoryGovernor(1024 * 1024);
        using var cancellation = new CancellationTokenSource();
        await using var host = new PendingFileCopyHost(lateRead) { MemoryBudget = governor, MaximumReadWindowBytes = windowLength };
        byte[] payload = [0xff, 13, 0, (byte)'a', (byte)'b', (byte)'c'];
        host.AddFile("/input", payload);
        var execution = host.RunAsync("value=$(exec >selected\n<input)", cancellation.Token);
        int releasesWhilePending;
        int openFilesWhilePending;
        bool finishedWhilePending;
        try
        {
            await host.Pending.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            releasesWhilePending = host.Releases;
            openFilesWhilePending = host.OpenFileCount;
            finishedWhilePending = execution.IsCompleted;
        }
        finally
        {
            host.Settle.SetResult();
        }

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.False(finishedWhilePending);
        Assert.Equal(2, openFilesWhilePending);
        Assert.Equal((lateRead ?? 1) - 1, releasesWhilePending);
        Assert.Equal(lateRead ?? 1, host.Reads);
        Assert.Equal(acceptedWindows, host.Writes);
        Assert.Equal(lateRead ?? 1, host.Releases);
        var acceptedBytes = acceptedWindows * windowLength;
        Assert.Equal(acceptedBytes, host.ReadBytesConsumed);
        Assert.Equal(payload[..acceptedBytes], host.ReadFileBytes("/selected"));
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(2, host.PipeCloses);
        Assert.Equal(0, governor.ReservedBytes);
    }

    private sealed class PendingFileCopyHost(int? lateRead) : TestHost
    {
        private PipeDescriptors _capture;
        private int _pipeCloses;

        public TaskCompletionSource Pending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Settle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public int Releases { get; private set; }
        public int PipeCloses => Volatile.Read(ref _pipeCloses);

        public override async Task<PipeCreationResult> CreatePipeAsync(CancellationToken lifetimeToken, CancellationToken cancellationToken)
        {
            var result = await base.CreatePipeAsync(lifetimeToken, cancellationToken);
            _capture = Assert.IsType<PipeDescriptors>(result.Descriptors);
            return result;
        }

        public override async ValueTask<DescriptorReadBuffer> ReadAsync(FileDescriptor descriptor, DescriptorReadRequest request,
            CancellationToken cancellationToken)
        {
            var window = await base.ReadAsync(descriptor, request, cancellationToken);
            if (descriptor == _capture.Read)
                return window;

            window.ReleaseWith(() => Releases++);
            if (++Reads == lateRead)
            {
                Pending.SetResult();
                await Settle.Task;
            }
            return window;
        }

        public override async ValueTask<DescriptorWriteResult> WriteAsync(FileDescriptor descriptor, ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken)
        {
            Writes++;
            if (lateRead is null)
            {
                Pending.SetResult();
                await Settle.Task;
            }
            // Model a provider that finishes a write after cancellation.
            return await base.WriteAsync(descriptor, content, CancellationToken.None);
        }

        public override async Task<OperationError?> CloseDescriptorAsync(FileDescriptor descriptor)
        {
            var result = await base.CloseDescriptorAsync(descriptor);
            if (descriptor == _capture.Read || descriptor == _capture.Write)
                Interlocked.Increment(ref _pipeCloses);
            return result;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileTargetExpansionRunsOnceInItsCallerAndPreservesBorrowedInput(bool prepared)
    {
        const string script = """
            exec 3<input
            part=1
            { x=$(<"$(printf hit >>effects)$((part=2))"); read -r line; } <&3
            modern=$part
            part=1
            y=`<"$((part=2))"`
            printf '<%s><%s><%s><%s><%s>' "$modern" "$part" "$x" "$y" "$line"
            """;
        var host = EndToEndHarness.BuildTree([("/2", "file\n"), ("/input", "borrowed\n")]);
        var exitCode = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, exitCode);
        Assert.Equal("<2><2><file><file><borrowed>", host.StandardOutput.TextContent);
        Assert.Equal("hit", host.ReadFile("/effects"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task FailedReadDiscardsPartialInputAndPreservesReadDiagnostic()
    {
        var state = new Eval(Parser.Parse("value=$(<input)"));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueOpenFileDescriptor(10);
        host.EnqueueByteReadResult("prefix"u8.ToArray(), ByteReadResult.Success(6, reachedEoF: false));
        host.EnqueueByteReadResult(ReadOnlyMemory<byte>.Empty,
            ByteReadResult.Failure(0, new OperationError("read failed\n"), reachedEoF: false));
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        host.EnqueueCloseDescriptorResult(new OperationError("close failed\n"));

        await new Engine().RunAsync(state, host);

        Assert.Equal(1, state.LastExitCode);
        Assert.Equal(ShellValue.Empty, state.Variables["value"]);
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
        var diagnostic = Assert.Single(host.Appends);
        Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor);
        Assert.Equal("shell: read failed\n"u8.ToArray(), diagnostic.Content);
    }

    [Fact]
    public async Task FileCloseFailureKeepsTheCompletedCapture()
    {
        var state = new Eval(Parser.Parse("value=$(<input)"));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueOpenFileDescriptor(10);
        var bytes = "payload\n"u8.ToArray();
        host.EnqueueByteReadResult(bytes, ByteReadResult.Success(bytes.Length, reachedEoF: true));
        host.EnqueueCloseDescriptorResult(new OperationError("close failed\n"));
        host.EnqueueAppendResult(DescriptorWriteResult.Open);

        var result = await new Engine().RunAsync(state, host);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(ShellValue.FromText("payload"), state.Variables["value"]);
        var diagnostic = Assert.Single(host.Appends);
        Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor);
        Assert.Equal("shell: close failed\n"u8.ToArray(), diagnostic.Content);
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Theory]
    [InlineData("set -e; if value=$(<missing); then printf wrong; fi; printf after", 1, "")]
    [InlineData("set -e; printf '<%s>' \"$(<missing)\"; printf after", 1, "")]
    [InlineData("printf '<%s><%s>' \"$(<missing)\" \"$?\"; printf after", 0, "<><1>after")]
    public async Task FileOpenFailureKeepsTheCallerStatusPolicy(string script, int exitCode, string output)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Equal("line 1: missing: No such file or directory\n", result.StdErr);
        Assert.Equal(0, result.Host.OpenFileCount);
    }

    [Theory]
    [InlineData("unset path; printf '<%s>' \"$(<\"${path:?required}\")\"; printf after", 1, "", "line 1: path: required\n")]
    [InlineData("set -e; path=; printf '<%s>' \"$(<$path)\"; printf after", 0, "<>after", "line 1: $path: ambiguous redirect\n")]
    public async Task FileTargetExpansionRetainsTheErrorOrigin(string script, int status, string stdout, string stderr)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(stdout, result.StdOut);
        Assert.Equal(stderr, result.StdErr);
        Assert.Equal(0, result.Host.OpenFileCount);
    }

    [Fact]
    public async Task CancellationSettlesTheBorrowBeforeClosingTheFile()
    {
        var state = new Eval(Parser.Parse("value=$(<input)"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = false;
        var host = new TestOperationVisitor([])
        {
            ReadOverride = async token =>
            {
                started.SetResult();
                await settle.Task;
                settled = true;
                token.ThrowIfCancellationRequested();
                return DescriptorReadBuffer.EndOfFile;
            },
            BeforeDescriptorClose = _ => Assert.True(settled)
        };
        host.EnqueueOpenFileDescriptor(10);
        host.EnqueueCloseDescriptor();
        using var cancellation = new CancellationTokenSource();
        var evaluation = new Engine().RunAsync(state, host, cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
        }
        finally
        {
            settle.SetResult();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluation);
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task FileOpenedDuringCancellationIsClosedBeforeTheEvaluationSettles()
    {
        var state = new Eval(Parser.Parse("value=$(<input)"));
        using var cancellation = new CancellationTokenSource();
        var evaluation = state.EnsureRunning(cancellation.Token);
        var descriptor = new FileDescriptor(10);
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());

        cancellation.Cancel();
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));

        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(descriptor, close.Descriptor);
        close.SetResult(null);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => evaluation);
        Assert.Empty(state.GetDescriptorsForCleanup());
    }

    [Fact]
    public async Task CaptureAdmissionRefusalClosesTheFileWithoutPublishingItsValue()
    {
        var state = new Eval(Parser.Parse("value=old; value=$(<input)"));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueOpenFileDescriptor(10);
        var bytes = new byte[64 * 1024];
        host.EnqueueByteReadResult(bytes, ByteReadResult.Success(bytes.Length, reachedEoF: true));
        host.EnqueueCloseDescriptor();
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        var governor = new MemoryGovernor(48 * 1024);

        using (var budget = governor.CreateScope())
        {
            await new Engine().RunAsync(state, host, budget, CancellationToken.None);
            Assert.Equal(1, state.LastExitCode);
            Assert.Equal(ShellValue.FromText("old"), state.Variables["value"]);
        }

        Assert.Equal(0, governor.ReservedBytes);
        Assert.Equal([new FileDescriptor(10)], host.CloseRequests);
        Assert.Equal(FileDescriptor.StdErr, Assert.Single(host.Appends).Descriptor);
    }
}
