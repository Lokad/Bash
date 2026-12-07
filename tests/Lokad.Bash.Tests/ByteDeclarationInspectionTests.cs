using System.Diagnostics.CodeAnalysis;
using Lokad.Bash.Tree;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;

namespace Lokad.Bash.Tests;

public sealed class ByteDeclarationInspectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedExportPublishesTheFinalOperandBeforeItsDiagnosticSettles(bool refuseDiagnostic)
    {
        var state = new Eval(Parser.Parse("arr=(old); export arr[0]=new; printf '<%s>:<%s>:<%s>' \"$?\" \"${arr[0]}\" \"$_\""));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var diagnostic = Assert.IsType<WriteOperation>(await state.GetNextStep(token));
        Assert.Equal(FileDescriptor.StdErr, diagnostic.FileDescriptor);
        Assert.Equal("line 1: export: `arr[0]': not a valid identifier\n"u8.ToArray(), diagnostic.Content.ToArray());
        if (refuseDiagnostic)
        {
            Assert.True(diagnostic.TrySetException(new MemoryBudgetExceededException()));
            var refusal = Assert.IsType<WriteOperation>(await state.GetNextStep(token));
            Assert.Equal(FileDescriptor.StdErr, refusal.FileDescriptor);
            Assert.Equal("export: shared memory budget exhausted\n"u8.ToArray(), refusal.Content.ToArray());
            refusal.SetResult(DescriptorWriteResult.Open);
        }
        else
            diagnostic.SetResult(DescriptorWriteResult.Open);

        var output = Assert.IsType<WriteOperation>(await state.GetNextStep(token));
        Assert.Equal(FileDescriptor.StdOut, output.FileDescriptor);
        Assert.Equal("<1>:<old>:<arr[0]>"u8.ToArray(), output.Content.ToArray());
        output.SetResult(DescriptorWriteResult.Open);
        Assert.Null(await state.GetNextStep(token));
        await state.Completion.WaitAsync(token);
        Assert.Equal(0, state.LastExitCode);
    }

    // Bash 5.2.21/UTF-8; only executable/function/line prefixes are omitted from diagnostics.
    [Theory]
    [InlineData("x=$'\\377\\376\\r\\n'; declare -p x; printf '%s' \"$x\"", "6465636C617265202D2D20783D24275C3337375C3337365C725C6E270AFFFE0D0A", "")]
    [InlineData("a=([1000000000]=$'\\377' [2]=$'\\376'); declare -p a; printf '%s' \"${a[@]}\"", "6465636C617265202D6120613D285B325D3D24275C33373627205B313030303030303030305D3D24275C33373727290AFEFF", "")]
    [InlineData("declare -A a=(['two words']=$'\\377\\r'); declare -p a; printf '%s' \"${a['two words']}\"", "6465636C617265202D4120613D285B2274776F20776F726473225D3D24275C3337375C722720290AFF0D", "")]
    [InlineData("x=$'\\377'; declare -n ref=x; declare -p ref x; printf '%s' \"$ref\"", "6465636C617265202D6E207265663D2278220A6465636C617265202D2D20783D24275C333737270AFF", "")]
    [InlineData("declare x; y=$'\\377'; z=; declare -p x y z; printf '<%s>' \"${x-unset}\" \"$y\" \"$z\"", "6465636C617265202D2D20780A6465636C617265202D2D20793D24275C333737270A6465636C617265202D2D207A3D22220A3C756E7365743E3CFF3E3C3E", "")]
    [InlineData("x=$'\\376'; declare -p x=$'\\377' x; printf '%s:' \"$?\"; printf '%s' \"$x\"", "6465636C617265202D2D20783D24275C333736270A313AFE", "6C696E6520313A206465636C6172653A20783DFF3A206E6F7420666F756E640A")]
    [InlineData("x=$'\\376'; declare -p x+=$'\\377' x; printf '%s:' \"$?\"; printf '%s' \"$x\"", "6465636C617265202D2D20783D24275C333736270A313AFE", "6C696E6520313A206465636C6172653A20782B3DFF3A206E6F7420666F756E640A")]
    [InlineData("x=$'\\376'; declare -p $'\\377' x; printf '%s:' \"$?\"; printf '%s' \"$x\"", "6465636C617265202D2D20783D24275C333736270A313AFE", "6C696E6520313A206465636C6172653A20FF3A206E6F7420666F756E640A")]
    [InlineData("x=$'\\377'; f(){ local x=$'\\376'; local -p x=$'\\375' x; printf '%s:' \"$?\"; printf '%s' \"$x\"; }; f; printf '%s' \"$x\"", "6465636C617265202D2D20783D24275C333736270A313AFEFF", "6C696E6520313A206C6F63616C3A20783DFD3A206E6F7420666F756E640A")]
    [InlineData("probe_x=$'\\377'; probe_x=$'\\376' declare -p probe_x; probe_x=$'\\375' declare -p | fixture-bindings; declare -p probe_x", "6465636C617265202D782070726F62655F783D24275C333736270A6465636C617265202D2D2070726F62655F783D24275C333737270A6465636C617265202D2D2070726F62655F783D24275C333737270A", "")]
    [InlineData("probe_x=$'\\377\\r\\n'; declare | fixture-bindings; printf '%s' \"$probe_x\"", "70726F62655F783D24275C3337375C725C6E270AFF0D0A", "")]
    [InlineData("declare -pa a=($'\\377' $'\\376'); printf '%s' \"${a[@]}\"", "6465636C617265202D6120613D285B305D3D24275C33373727205B315D3D24275C33373627290AFFFE", "")]
    [InlineData("x=$'\\377\\r\\n'; snapshot=$(declare -p x); x=changed; eval \"$snapshot\"; printf '%s' \"$x\"", "FF0D0A", "")]
    public async Task InspectionPreservesValueBytesAndBindingState(
        string script, string outputHex, string errorHex)
    {
        var result = await EndToEndHarness.RunScriptBytesAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), result.StdOut);
        Assert.Equal(Convert.FromHexString(errorHex), result.StdErr);
    }

    [Theory]
    [InlineData("x='", "'; declare -p x; printf '%s' \"$x\"", "6465636C617265202D2D20783D24275C333737270AFF", "")]
    [InlineData("x=ok; declare -p '", "' x; printf '%s' \"$?\"", "6465636C617265202D2D20783D226F6B220A31", "6C696E6520313A206465636C6172653A20FF3A206E6F7420666F756E640A")]
    public async Task InspectionPreservesRawSourceBytes(
        string prefix, string suffix, string outputHex, string errorHex)
    {
        var source = ByteMemoryBuilder.CreateUnaccounted(0);
        source.Append(Utf8Text.Encode(prefix)).Append(0xff).Append(Utf8Text.Encode(suffix));
        var host = EndToEndHarness.WithMemoryBudget(EndToEndHarness.BuildTree([]), new Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.DefaultBytes));
        var result = await EndToEndHarness.RunSourceBytesAsync(source.ToMemory(), host, TimeSpan.FromSeconds(5));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), result.StdOut);
        Assert.Equal(Convert.FromHexString(errorHex), result.StdErr);
    }

    [Fact]
    public void RenderingPreservesBytesWithoutChangingTheBinding()
    {
        var variables = Variables.CreateEmpty();
        var value = ShellValue.FromBytes(new byte[] { 0xff });
        Assert.True(variables.TrySetScalar("x", value));
        variables.SetReadonly("x");
        var expected = Utf8Text.Encode("declare -r x=$'\\377'\n");
        var complete = ByteMemoryBuilder.CreateUnaccounted(0);

        Assert.True(Variables.VariableDeclaration.TrySelect(variables, "x", out var declaration));
        Assert.True(declaration.TryAppend(complete, VariableDisplayStyle.Declaration, named: true));
        Assert.Equal(expected.ToArray(), complete.ToMemory().ToArray());
        Assert.True(variables.TryGetScalar("x", out var retained));
        Assert.Equal(value, retained);
        Assert.True(variables.IsReadonly("x"));
    }

    [Fact]
    public void IndexedRenderingReusesScratchAcrossPositions()
    {
        const int count = 512;
        const int outputCapacity = 16 * 1024;
        var variables = Variables.CreateEmpty();
        var values = Enumerable.Repeat(ShellValue.FromText("value"), count).ToArray();
        Assert.True(variables.TryAssignArray("vector", values, ArrayKind.Indexed));
        using var output = ByteMemoryBuilder.CreateUnaccounted(outputCapacity);

        Render();
        AllocationAssert.SustainedReuse(Render, iterations: 12, maximumBytes: 8192);
        Assert.Equal(outputCapacity, output.Capacity);

        void Render()
        {
            output.Truncate(0);
            var declaration = Variables.VariableDeclaration.SelectForInspection(variables, "vector");
            Assert.True(declaration.TryAppendArrayAssignment(output, CancellationToken.None));
        }
    }

    [Fact]
    public void IndexedRenderingDistinguishesHolesUnassignedAndEmptyPositions()
    {
        var variables = Variables.CreateEmpty();
        Assert.True(variables.TryAssignArray("vector", [], ArrayKind.Indexed));
        var array = variables.IndexedArrays["vector"];
        Assert.True(IndexedArrayIndex.TryCreate(long.MaxValue, out var last));
        Assert.True(IndexedArrayIndex.TryCreate(17, out var unassigned));
        array.Set(last, ShellValue.FromBytes(new byte[] { 0xff }));
        array.Set(unassigned, null);
        array.Set(default, ShellValue.Empty);
        using var output = ByteMemoryBuilder.CreateUnaccounted(0);

        var declaration = Variables.VariableDeclaration.SelectForInspection(variables, "vector");
        Assert.True(declaration.TryAppendArrayAssignment(output, CancellationToken.None));

        Assert.Equal("=([0]=\"\" [17]= [9223372036854775807]=$'\\377')"u8.ToArray(), output.ToMemory().ToArray());
    }

    [Fact]
    public async Task InspectionRefusesUnadmittedOutputWithoutChangingTheBinding()
    {
        const int InputBytes = 128 * 1024;
        const long MemoryBudgetBytes = 1024 * 1024;
        var input = new byte[InputBytes + 1];
        input.AsSpan().Fill(1); // Display expands each control byte to a four-byte escape.
        input[^1] = (byte)'\n';
        var governor = new MemoryGovernor(MemoryBudgetBytes);
        await using var host = new TestHost();
        host.AddFile("/input", input);
        host.MemoryBudget = governor;
        var state = new Eval(Parser.Parse(
            "read -r saved </input; declare -p saved >/dev/null; printf '%s' \"$?\""));

        await new Engine().RunAsync(state, host, CancellationToken.None);

        Assert.Equal(0, state.LastExitCode);
        Assert.Equal("1", host.StandardOutput.TextContent);
        Assert.Equal("declare: shared memory budget exhausted\n", host.StandardError.TextContent);
        Assert.True(state.Variables["saved"].Bytes.Span.SequenceEqual(input.AsSpan(0, InputBytes)));
    }

    [Fact]
    public async Task OperandFreeLocalListingWithClosedStdoutStillRefusesUnadmittedOutput()
    {
        const int inputBytes = 128 * 1024;
        var input = new byte[inputBytes + 1];
        input.AsSpan().Fill(1);
        input[^1] = (byte)'\n';
        var governor = new MemoryGovernor(1024 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/input", input);

        var result = await host.RunAsync(
            "f(){ local saved; read -r saved </input; local -p >&-; printf '%s:%s' \"$?\" \"${#saved}\"; }; f",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"1:{inputBytes}", host.StandardOutput.TextContent);
        Assert.Equal("local: shared memory budget exhausted\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("-a", "i", "4095", "[0]", "[4095]")]
    [InlineData("-A", "key$i", "key4095", "[key0]", "[key4095]")]
    public async Task PrefixedInspectionRendersBorrowedArraysWithinTheOutputAllowance(
        string kind, string selector, string lastIndex, string firstEntry, string lastEntry)
    {
        var governor = new MemoryGovernor(1800 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        var script = $"declare {kind} vector\n"
            + $"for ((i=0;i<4096;i++)); do vector[{selector}]=outer; done\n"
            + "f(){ FLAG=temporary declare -p vector; }; f\n"
            + $"printf '%s:%s:%s:%s' \"$?\" \"${{#vector[@]}}\" \"${{vector[{lastIndex}]}}\" \"${{FLAG-missing}}\"";

        var result = await host.RunAsync(script, CancellationToken.None);

        var output = host.StandardOutput.TextContent;
        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith($"declare {kind} vector=({firstEntry}=\"outer\"", output);
        Assert.Contains($"{lastEntry}=\"outer\"", output, StringComparison.Ordinal);
        Assert.EndsWith(")\n0:4096:outer:missing", output);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task InspectionStopsAfterAnOutputFailureWithoutChangingBindings()
    {
        var state = new Eval(Parser.Parse("x=one; y=two; declare -p x y"));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueAppendResult(DescriptorWriteResult.Failure(new OperationError("Write failed\n")));
        host.EnqueueAppendResult(DescriptorWriteResult.Open);

        await new Engine().RunAsync(state, host, CancellationToken.None);

        Assert.Equal(1, state.LastExitCode);
        Assert.Equal(ShellValue.FromText("one"), state.Variables["x"]);
        Assert.Equal(ShellValue.FromText("two"), state.Variables["y"]);
        Assert.Collection(host.Appends,
            first => Assert.Equal(FileDescriptor.StdOut, first.Descriptor),
            diagnostic =>
            {
                Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor);
                Assert.Equal("line 1: declare: write error: Write failed\n"u8.ToArray(), diagnostic.Content);
            });
        Assert.Empty(host.CloseRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedInspectionRetiresTheRowBeforeItsWriteError(bool function)
    {
        var shortRefund = await ObserveAsync(16);
        var longRefund = await ObserveAsync(8192);
        Assert.True(longRefund - shortRefund >= 8192 - 16,
            $"The short named row returned {shortRefund} bytes and the long row returned {longRefund} bytes before stderr.");

        async Task<long> ObserveAsync(int width)
        {
            var value = new string('x', width);
            var source = function ? $"a(){{ printf '%s' '{value}'; }}; declare -f a missing"
                : $"a='{value}'; declare -p a missing";
            var expected = function ? $"a () \n{{ \n    printf '%s' '{value}'\n}}\n" : $"declare -- a=\"{value}\"\n";
            var state = new Eval(Parser.Parse(source));
            var governor = new MemoryGovernor(128 * 1024);
            using var owner = governor.CreateScope();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            state.Memory.Budget = owner;

            var row = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdOut, row.FileDescriptor);
            Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(row.Content.Span));
            var whileWriting = governor.ReservedBytes;
            row.SetResult(DescriptorWriteResult.WriteFailure);

            var report = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdErr, report.FileDescriptor);
            Assert.True(report.Content.Span.SequenceEqual("line 1: declare: write error: Bad file descriptor\n"u8));
            var whileReporting = governor.ReservedBytes;
            report.SetResult(DescriptorWriteResult.Open);
            Assert.Null(await state.GetNextStep(deadline.Token));
            Assert.Equal(1, state.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return whileWriting - whileReporting;
        }
    }

    [Fact]
    public async Task NamedInspectionDefersTheReachedClosedOutputFailure()
    {
        var state = new Eval(Parser.Parse("x=one; declare -p x missing x 1>&-"));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueAppendResult(DescriptorWriteResult.Failure(new OperationError("Output closed\n")));
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        host.EnqueueAppendResult(DescriptorWriteResult.Open);

        await new Engine().RunAsync(state, host, CancellationToken.None);

        Assert.Equal(1, state.LastExitCode);
        Assert.Collection(host.Appends,
            row =>
            {
                Assert.Equal(FileDescriptor.Closed, row.Descriptor);
                Assert.Equal("declare -- x=\"one\"\n"u8.ToArray(), row.Content);
            },
            missing =>
            {
                Assert.Equal(FileDescriptor.StdErr, missing.Descriptor);
                Assert.Equal("line 1: declare: missing: not found\n"u8.ToArray(), missing.Content);
            },
            failure =>
            {
                Assert.Equal(FileDescriptor.StdErr, failure.Descriptor);
                Assert.Equal("line 1: declare: write error: Output closed\n"u8.ToArray(), failure.Content);
            });
        Assert.Empty(host.CloseRequests);
    }

    [Theory]
    [InlineData("x=one; y=two; declare -p")]
    [InlineData("x(){ :; }; y(){ :; }; declare -F")]
    public async Task OperandFreeInspectionReportsBadDescriptorFromTheHostAsFailure(string script)
    {
        var state = new Eval(Parser.Parse(script));
        var governor = new MemoryGovernor(256 * 1024);
        using var owner = governor.CreateScope();
        var host = new TestOperationVisitor([]) { RecordAppends = true, MemoryBudget = owner };
        host.EnqueueAppendResult(DescriptorWriteResult.WriteFailure);
        host.EnqueueAppendResult(DescriptorWriteResult.Open);

        await new Engine().RunAsync(state, host, CancellationToken.None);

        Assert.Equal(1, state.LastExitCode);
        Assert.Collection(host.Appends,
            attempted => Assert.Equal(FileDescriptor.StdOut, attempted.Descriptor),
            diagnostic =>
            {
                Assert.Equal(FileDescriptor.StdErr, diagnostic.Descriptor);
                Assert.Equal("line 1: declare: write error: Bad file descriptor\n"u8.ToArray(), diagnostic.Content);
            });
        Assert.Empty(host.CloseRequests);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DiagnosticWriteSettlement.Written)]
    [InlineData(DiagnosticWriteSettlement.Refused)]
    [InlineData(DiagnosticWriteSettlement.Canceled)]
    public async Task FunctionListingRetiresTheRowAndNameSnapshotBeforeItsWriteError(DiagnosticWriteSettlement? diagnosticSettlement)
    {
        var narrow = await ObserveAsync(16, 67);
        var wide = await ObserveAsync(8192, 67);
        var moreNames = await ObserveAsync(16, 131);

        Assert.True(wide.OutputBytes > narrow.OutputBytes);
        Assert.Equal(narrow.OutputSnapshotBytes, wide.OutputSnapshotBytes);
        Assert.True(moreNames.OutputSnapshotBytes > narrow.OutputSnapshotBytes);
        Assert.True(narrow.ReportBytes == wide.ReportBytes
            && narrow.ReportSnapshotBytes == 0 && wide.ReportSnapshotBytes == 0 && moreNames.ReportSnapshotBytes == 0,
            $"The report retained {narrow.ReportBytes} and {wide.ReportBytes} bytes for the two row widths. "
            + $"The smaller and larger name snapshots retained {narrow.ReportSnapshotBytes} and {moreNames.ReportSnapshotBytes} bytes.");

        async Task<(long OutputBytes, long OutputSnapshotBytes, long? ReportBytes, long ReportSnapshotBytes)>
            ObserveAsync(int width, int functionCount)
        {
            var body = new string('x', width);
            var declarations = string.Concat(Enumerable.Range(0, functionCount - 1).Select(index => $"g{index:D2}(){{ :; }}; "));
            var state = new Eval(Parser.Parse($"a(){{ printf '%s' '{body}'; }}; {declarations}declare -f; status=$?"));
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var cancellation = new CancellationTokenSource();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var budget = new FunctionSnapshotBudget(owner, MemoryCapacity.ArrayBackingBytes<ShellValue>(functionCount));
            state.Memory.Budget = budget;
            var completion = state.EnsureRunning(cancellation.Token);

            var first = await NextWriteAsync(FileDescriptor.StdOut, $"a () \n{{ \n    printf '%s' '{body}'\n}}\n");
            var snapshot = Assert.IsAssignableFrom<IMemoryReservation>(budget.Snapshot);
            var outputSnapshotBytes = snapshot.Bytes;
            Assert.True(outputSnapshotBytes > 0);
            var outputBytes = governor.ReservedBytes;
            var delivered = diagnosticSettlement is null;
            first.SetResult(delivered ? DescriptorWriteResult.Open : DescriptorWriteResult.WriteFailure);
            long? reportBytes = null;
            var snapshotBytes = 0L;
            if (diagnosticSettlement is { } settlement)
            {
                var report = await NextWriteAsync(FileDescriptor.StdErr, "line 1: declare: write error: Bad file descriptor\n");
                var pendingReportBytes = governor.ReservedBytes;
                reportBytes = pendingReportBytes;
                snapshotBytes = snapshot.Bytes;
                await SteppedDiagnosticWrite.SettleAsync(report, settlement, completion, cancellation,
                    pendingReportBytes, () => governor.ReservedBytes);
                if (settlement == DiagnosticWriteSettlement.Canceled)
                    Assert.False(state.Variables.ContainsKey("status"));
            }
            else
            {
                var second = await NextWriteAsync(FileDescriptor.StdOut, "g00 () \n{ \n    :\n}\n");
                Assert.True(snapshot.Bytes > 0);
                second.SetResult(DescriptorWriteResult.Closed);
            }
            if (diagnosticSettlement != DiagnosticWriteSettlement.Canceled)
            {
                Assert.Null(await state.GetNextStep(deadline.Token));
                await completion;
                Assert.Equal(ShellValue.FromInteger(delivered ? 0 : 1), state.Variables["status"]);
            }
            Assert.Equal(0, snapshot.Bytes);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return (outputBytes, outputSnapshotBytes, reportBytes, snapshotBytes);

            async Task<WriteOperation> NextWriteAsync(FileDescriptor descriptor, string expected)
            {
                var write = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
                Assert.Equal(descriptor, write.FileDescriptor);
                Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(write.Content.Span));
                return write;
            }
        }
    }

    [Fact]
    public async Task VariableListingRetiresTheRowAndNameSnapshotBeforeItsWriteError()
    {
        var shortRow = await ReleasedBytesAsync(16, 67);
        var longRow = await ReleasedBytesAsync(8192, 67);
        var moreNames = await ReleasedBytesAsync(16, 131);
        Assert.True(longRow - shortRow >= 8192,
            $"The short row returned {shortRow} bytes and the long row returned {longRow} bytes.");
        Assert.True(moreNames - shortRow >= 8192,
            $"The smaller name snapshot returned {shortRow} bytes and the larger one returned {moreNames} bytes.");

        static async Task<long> ReleasedBytesAsync(int width, int variableCount)
        {
            var value = new string('x', width);
            var declarations = string.Join(' ', Enumerable.Range(0, variableCount - 1).Select(index => $"n{index:D3}=item"));
            var state = new Eval(Parser.Parse($"f() {{ local a='{value}' {declarations}; local; status=$?; }}; f"));
            var governor = new MemoryGovernor(512 * 1024);
            using var owner = governor.CreateScope();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            state.Memory.Budget = owner;

            var row = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdOut, row.FileDescriptor);
            Assert.Equal($"declare -- a=\"{value}\"\n", System.Text.Encoding.UTF8.GetString(row.Content.Span));
            var whileWriting = governor.ReservedBytes;
            row.SetResult(DescriptorWriteResult.WriteFailure);

            var report = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdErr, report.FileDescriptor);
            Assert.Equal("line 1: local: write error: Bad file descriptor\n", System.Text.Encoding.UTF8.GetString(report.Content.Span));
            var whileReporting = governor.ReservedBytes;
            report.SetResult(DescriptorWriteResult.Open);
            Assert.Null(await state.GetNextStep(deadline.Token));
            Assert.Equal(ShellValue.FromInteger(1), state.Variables["status"]);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return whileWriting - whileReporting;
        }
    }

    private sealed class FunctionSnapshotBudget(IMemoryBudget inner, long snapshotBytes) : IMemoryBudget
    {
        public IMemoryReservation? Snapshot { get; private set; }

        public IMemoryScope CreateScope() => inner.CreateScope();

        public bool TryReserve(long bytes, [NotNullWhen(true)] out IMemoryReservation? reservation)
        {
            if (!inner.TryReserve(bytes, out reservation))
                return false;
            if (bytes == snapshotBytes)
                Snapshot ??= reservation;
            return true;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task DownstreamClosureKeepsTheStatusOfEarlierInspectionOperands(bool functions, bool missing)
    {
        var setup = functions ? "present(){ :; }; later(){ :; }; declare -Fp " : "present=value; later=value; declare -p ";
        var state = new Eval(Parser.Parse(setup + (missing ? "absent present later" : "present later")));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        if (missing)
            host.EnqueueAppendResult(DescriptorWriteResult.Open);
        host.EnqueueAppendResult(DescriptorWriteResult.Closed);

        var result = await new Engine().RunAsync(state, host, CancellationToken.None);

        Assert.Equal(missing ? 1 : 0, result.ExitCode);
        FileDescriptor[] descriptors = missing ? [FileDescriptor.StdErr, FileDescriptor.StdOut] : [FileDescriptor.StdOut];
        Assert.Equal(descriptors, host.Appends.Select(static append => append.Descriptor));
        if (missing)
            Assert.Equal("line 1: declare: absent: not found\n"u8.ToArray(), host.Appends[0].Content);
        var lastRow = functions ? "declare -f present\n" : "declare -- present=\"value\"\n";
        Assert.Equal(Utf8Text.Encode(lastRow).ToArray(), host.Appends[^1].Content);
    }

    [Fact]
    public async Task OperandFreeInspectionKeepsOneSpellingPerSortedName()
    {
        var names = Enumerable.Range(0, 32)
            .Select(index => "probe_" + new string('x', 118) + $"{index:D4}").ToArray();
        var setup = "export " + string.Join(' ', names.Reverse().Select(name => name + "=value"));
        var state = new Eval(Parser.Parse(setup + "\ndeclare -xp"));
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = governor };
        var rows = new List<(string Text, long Workspace)>();
        host.BeforeAppend = (descriptor, content, _) =>
        {
            if (descriptor == FileDescriptor.StdOut && content.Span.StartsWith("declare -x probe_"u8))
                rows.Add((Utf8Text.Decode(content), state.Memory.Workspace.Bytes));
        };

        var result = await new Engine().RunAsync(state, host, owner, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(names.Select(name => $"declare -x {name}=\"value\"\n"), rows.Select(row => row.Text));
        Assert.All(rows, row => Assert.Equal(rows[0].Workspace, row.Workspace));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("declare -axr probe_both=(both); declare -ar probe_readonly=(readonly); declare -ax probe_exported=(exported); declare -a probe_neither=(neither); declare -xr probe_scalar=no; declare -axrp",
        "declare -arx probe_both=([0]=\"both\")\ndeclare -ax probe_exported=([0]=\"exported\")\ndeclare -ar probe_readonly=([0]=\"readonly\")\n")]
    [InlineData("probe_value=target; declare -n probe_ref=probe_value; readonly probe_readonly=word; declare -nrp",
        "declare -r probe_readonly=\"word\"\ndeclare -n probe_ref=\"probe_value\"\n")]
    [InlineData("declare -u probe_upper=upper; readonly probe_readonly=word; declare -u +u -rp",
        "declare -r probe_readonly=\"word\"\ndeclare -u probe_upper=\"UPPER\"\n")]
    [InlineData("declare -u probe_upper=upper; declare -l probe_lower=LOWER; declare -u -lp",
        "declare -l probe_lower=\"lower\"\ndeclare -u probe_upper=\"UPPER\"\n")]
    [InlineData("export probe_outer=original; probe_outer=temporary declare -xp",
        "declare -x probe_outer=\"original\"\n")]
    [InlineData("f(){ local probe_local=original; probe_local=temporary local -rp; }; f",
        "declare -- probe_local=\"original\"\n")]
    public async Task OperandFreeListingFiltersTheVisibleDeclarationSlots(string script, string expected)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected.TrimEnd('\n'),
            string.Join('\n', result.StdOut.Split('\n').Where(static line => line.Contains(" probe_", StringComparison.Ordinal))));
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task OperandFreeListingSelectsNamesBeforeWritingAndRendersReachedValues()
    {
        var state = new Eval(Parser.Parse("export probe_first=one probe_last=before; probe_hidden=hidden; declare -xp"));
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        using var owner = governor.CreateScope();
        var rows = new List<string>();
        host.BeforeAppend = (descriptor, content, _) =>
        {
            if (descriptor != FileDescriptor.StdOut || !content.Span.StartsWith("declare -x probe_"u8))
                return;
            if (rows.Count == 0)
            {
                state.SetExportedVariable("probe_hidden", ShellValue.FromText("hidden"));
                state.SetExportedVariable("probe_last", ShellValue.FromText("after"));
            }
            rows.Add(Utf8Text.Decode(content));
        };

        var result = await new Engine().RunAsync(state, host, owner, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["declare -x probe_first=\"one\"\n", "declare -x probe_last=\"after\"\n"], rows);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task VariableListingReleasesItsNameSnapshotBeforeWritingFunctions()
    {
        var names = Enumerable.Range(0, 128).Select(index => "probe_" + new string('x', 118) + $"{index:D4}");
        var setup = string.Join(' ', names.Select(name => name + "=value"));
        var state = new Eval(Parser.Parse(setup + "\nshow_only(){ :; }\ndeclare"));
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = governor };
        long variableAllowance = 0, functionAllowance = 0;
        var variableWrites = 0;
        host.BeforeAppend = (descriptor, content, _) =>
        {
            if (descriptor != FileDescriptor.StdOut)
                return;
            if (content.Span.StartsWith("probe_"u8))
            {
                variableAllowance = governor.ReservedBytes;
                variableWrites++;
            }
            else if (content.Span.StartsWith("show_only "u8))
                functionAllowance = governor.ReservedBytes;
        };

        var result = await new Engine().RunAsync(state, host, owner, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(128, variableWrites);
        Assert.True(functionAllowance > 0);
        Assert.True(variableAllowance - functionAllowance >= 16 * 1024,
            $"Variable write held {variableAllowance} bytes and function write held {functionAllowance} bytes.");
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("declare -F", true)]
    [InlineData("declare -Frx", false)]
    public async Task PreparedFunctionListingsBorrowNameBytesThroughOutput(string listing, bool includesOrdinary)
    {
        const int Count = 128;
        var names = Enumerable.Range(0, Count)
            .Select(index => "probe_" + new string('x', 118) + $"{index:D4}").ToArray();
        var setup = string.Join('\n', names.Reverse().Select(name => name + "(){ :; }"))
            + $"\nexport -f {names[0]}\nreadonly -f {names[^1]}\n";
        var ordinary = includesOrdinary
            ? string.Concat(names.Skip(1).Take(Count - 2).Select(name => $"declare -f {name}\n"))
            : string.Empty;
        var state = new Eval(Parser.Parse(setup + listing));
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = governor };

        var result = await new Engine().RunAsync(state, host, owner, CancellationToken.None);

        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"declare -fx {names[0]}\n{ordinary}declare -fr {names[^1]}\n", host.StandardOutput.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task FunctionListingAdmitsEachCompleteNameRecord()
    {
        var first = "a" + new string('x', 127);
        var second = "b" + new string('x', 254);
        var state = new Eval(Parser.Parse($"c(){{ :; }}\n{second}(){{ :; }}\n{first}(){{ :; }}\n"
            + $"export -f {first}\nreadonly -f {second}\ndeclare -F"));
        var governor = new MemoryGovernor(64 * 1024);
        var budget = new CountingMemoryBudget(governor);
        using var owner = budget.CreateScope();
        state.Memory.Budget = owner;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var rows = new List<(FileDescriptor Descriptor, string Text, long AdmissionCalls, long OtherBytes)>();

        while (await state.GetNextStep(deadline.Token) is { } step)
        {
            var write = Assert.IsType<WriteOperation>(step);
            rows.Add((write.FileDescriptor, Utf8Text.Decode(write.Content), budget.AdmissionCalls,
                governor.ReservedBytes - write.Content.Length));
            write.SetResult(DescriptorWriteResult.Open);
        }

        Assert.Equal(0, state.LastExitCode);
        Assert.Equal([$"declare -fx {first}\n", $"declare -fr {second}\n", "declare -f c\n"], rows.Select(row => row.Text));
        Assert.All(rows, row => Assert.Equal(FileDescriptor.StdOut, row.Descriptor));
        Assert.Equal(3, rows[1].AdmissionCalls - rows[0].AdmissionCalls);
        Assert.Equal(3, rows[2].AdmissionCalls - rows[1].AdmissionCalls);
        Assert.All(rows, row => Assert.Equal(rows[0].OtherBytes, row.OtherBytes));
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task ExportListingUsesEachSavedPrefixBindingOnce()
    {
        var result = await EndToEndHarness.RunScriptAsync("""
            export probe_z=right probe_a=original
            probe_a=temp probe_missing=new export -p | fixture-bindings
            declare -p probe_a
            """, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("""
            declare -x probe_a="original"
            declare -x probe_z="right"
            declare -x probe_a="original"

            """, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.Host.OpenFileCount);
    }

    [Theory]
    [InlineData("declare -p", "line 1: declare: ", ": not found\n", 56 * 1024)]
    [InlineData("declare -fp", "line 1: declare: ", ": not found\n", 32 * 1024)]
    [InlineData("declare", "line 1: declare: `", "': not a valid identifier\n", 56 * 1024)]
    public async Task DeclarationDiagnosticFitsWithoutAnIntermediateOperandCopy(
        string command, string prefix, string suffix, int allowance)
    {
        var operand = new byte[4096];
        operand.AsSpan().Fill((byte)'x');
        operand[^1] = 0xff;
        byte[] expected = [.. Utf8Text.Encode(prefix).Span, .. operand, .. Utf8Text.Encode(suffix).Span];
        var state = new Eval(Parser.Parse(command + " \"$1\" 2>errors"));
        state.ReplacePositionalParameters([ShellValue.FromBytes(operand)]);
        var governor = new MemoryGovernor(allowance);
        using var owner = governor.CreateScope();
        state.Memory.Budget = owner;

        var descriptor = new FileDescriptor(9);
        var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep());
        open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
        var write = Assert.IsType<WriteOperation>(await state.GetNextStep());
        var writtenDescriptor = write.FileDescriptor;
        var content = write.Content.ToArray();
        write.SetResult(DescriptorWriteResult.Open);
        var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep());
        Assert.Equal(descriptor, close.Descriptor);
        close.SetResult(null);
        Assert.Null(await state.GetNextStep());
        owner.Dispose();

        Assert.Equal(descriptor, writtenDescriptor);
        Assert.Equal(expected, content);
        Assert.Equal(1, state.LastExitCode);
        Assert.Equal(0, governor.ReservedBytes);
    }
}
