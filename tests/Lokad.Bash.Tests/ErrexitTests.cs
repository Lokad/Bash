using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class ErrexitTests
{
    private const string ReportOption = "flag(){ if [[ -o errexit ]]; then printf on; else printf off; fi; }; ";
    private const string SetUsage = "set: usage: set [-aefkntuvxB|+aefkntuvxB] [-o name|+o name] [-|+|--] [arg ...]\n";
    private const string DefaultSetInspection = "allexport\toff\nbraceexpand\ton\nerrexit\toff\nkeyword\toff\nnoexec\toff\nnoglob\toff\nnounset\toff\nonecmd\toff\nverbose\toff\nxtrace\toff\n";
    private const string SetClosedOutput = "set: write error: Bad file descriptor\n";
    private const string TopLevelSetClosedOutput = "line 1: " + SetClosedOutput;

    [Theory]
    [InlineData("-e", "+e")]
    [InlineData("-e", "+o errexit")]
    [InlineData("-o errexit", "+e")]
    [InlineData("-o errexit", "+o errexit")]
    public async Task OptionSpellingsEnableAndDisableTheSameState(string enable, string disable)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync($"set {enable}; printf '%s' \"$-\"; set {disable}; false; printf ':continued:%s' \"${{-}}\"",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("eB:continued:B", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public async Task InspectionReportsSupportedStateWithoutReplacingPositionals()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "set -- keep; set -o; set -e; set +o; set +e; set -o; printf '%s' \"$1\"", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(DefaultSetInspection + "set +o allexport\nset -o braceexpand\nset -o errexit\nset +o keyword\nset +o noexec\nset +o noglob\nset +o nounset\nset +o onecmd\nset +o verbose\nset +o xtrace\n" + DefaultSetInspection + "keep",
            host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public void SetOptionProjectionsReuseTheReachedStateAcrossConcurrentReads()
    {
        var order = new[] { ShellOption.Allexport, ShellOption.Errexit, ShellOption.Noglob, ShellOption.Keyword, ShellOption.NoExec, ShellOption.OneCommand, ShellOption.Nounset, ShellOption.Verbose, ShellOption.Xtrace, ShellOption.BraceExpand };
        var names = new[] { "allexport", "errexit", "noglob", "keyword", "noexec", "onecmd", "nounset", "verbose", "xtrace", "braceexpand" };

        Parallel.For(0, 1024, pass =>
        {
            var active = Enumerable.Range(0, order.Length).Where(i => (pass & (1 << i)) != 0).ToArray();
            var enabled = active.Aggregate(ShellOption.Pipefail | ShellOption.PatsubReplacement,
                (flags, i) => flags | order[i]);
            var flagsValue = ShellOptions.Flags(enabled);
            var binding = ShellOptions.SetBinding(enabled);
            Assert.Equal(new string(active.Select(i => "aefkntuvxB"[i]).ToArray()), flagsValue.ToUtf8String());
            Assert.Equal(string.Join(':', active.Select(i => names[i]).Append("pipefail").Order(StringComparer.Ordinal)),
                binding.ToUtf8String());
            var ordered = Enumerable.Range(0, order.Length).OrderBy(i => names[i], StringComparer.Ordinal);
            foreach (var listing in new[] { false, true })
            {
                var expected = string.Concat(ordered.Select(i => (listing, active.Contains(i)) switch
                {
                    (true, true) => $"{names[i]}\ton\n",
                    (true, false) => $"{names[i]}\toff\n",
                    (false, true) => $"set -o {names[i]}\n",
                    _ => $"set +o {names[i]}\n"
                }));
                var projection = ShellOptions.InspectSetOptions(enabled, listing);
                Assert.Equal(expected, projection.ToUtf8String());
                Assert.True(projection.Bytes.Equals(ShellOptions.InspectSetOptions(enabled & ~ShellOption.PatsubReplacement, listing).Bytes));
            }
            Assert.True(flagsValue.Bytes.Equals(ShellOptions.Flags(enabled & ~ShellOption.PatsubReplacement).Bytes));
            Assert.True(binding.Bytes.Equals(ShellOptions.SetBinding(enabled & ~ShellOption.PatsubReplacement).Bytes));
        });
    }

    [Fact]
    public async Task ShoptReportsReachedStateAndProcessesLaterNamesAfterAnError()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            shopt -s localvar_inherit invalid_test_option inherit_errexit
            printf 'set:%s\n' "$?"
            shopt -p localvar_inherit invalid_test_option inherit_errexit 2>&1
            printf 'query:%s\n' "$?"
            shopt -u localvar_inherit
            shopt -pq localvar_inherit
            printf 'quiet:%s\n' "$?"
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("set:1\nshopt -s localvar_inherit\n"
            + "line 3: shopt: invalid_test_option: invalid shell option name\n"
            + "shopt -s inherit_errexit\nquery:1\nquiet:1\n", host.StandardOutput.TextContent);
        Assert.Equal("line 1: shopt: invalid_test_option: invalid shell option name\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData("", "synthetic output failure")]
    [InlineData(" 1>&-", "Bad file descriptor")]
    public async Task ShoptReportsInvalidNamesBeforeItsWriteFailure(string redirection, string cause)
    {
        var state = new Eval(Parser.Parse("shopt -p sourcepath missing_first nullglob missing_last" + redirection));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var writes = new List<(FileDescriptor Descriptor, ShellValue Content)>();
        while (await state.GetNextStep(deadline.Token) is { } step)
        {
            var write = Assert.IsType<WriteOperation>(step);
            writes.Add((write.FileDescriptor, ShellValue.FromBytes(write.Content.ToArray())));
            write.SetResult(write.FileDescriptor == FileDescriptor.StdErr ? DescriptorWriteResult.Open
                : DescriptorWriteResult.Failure(new OperationError(cause + "\n")));
        }

        var expected = new List<(FileDescriptor, ShellValue)>();
        if (redirection.Length == 0)
            expected.Add((FileDescriptor.StdOut, ShellValue.FromText("shopt -s sourcepath\n")));
        expected.Add((FileDescriptor.StdErr, ShellValue.FromText("line 1: shopt: missing_first: invalid shell option name\n")));
        expected.Add((FileDescriptor.StdErr, ShellValue.FromText("line 1: shopt: missing_last: invalid shell option name\n")));
        expected.Add((FileDescriptor.StdErr, ShellValue.FromText($"line 1: shopt: write error: {cause}\n")));
        Assert.Equal(expected, writes);
        Assert.Equal(1, state.LastExitCode);
    }

    [Theory]
    [InlineData("shopt -q nullglob", 1)]
    [InlineData("shopt -pq", 0)]
    [InlineData("shopt -s nullglob", 0)]
    [InlineData("shopt -oup braceexpand", 0)]
    public async Task ShoptWithoutRowsSkipsOutputReservation(string command, int status)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        var admissions = new CountingMemoryBudget(governor);
        using var owner = admissions.CreateScope();
        var state = new Eval(Parser.Parse(command));
        state.Memory.Budget = owner;

        Assert.Null(await state.GetNextStep());
        Assert.Equal(status, state.LastExitCode);
        Assert.Equal(0, admissions.EmptyReservationCalls);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task ShoptListingRetainsItsBytesWhenBatchAdmissionIsRefused()
    {
        var entries = ShellOptions.Names(setOptions: false);
        var expected = string.Concat(entries.Select(static entry =>
        {
            var flag = (ShellOptions.Default & entry.Option) == 0 ? "-u" : "-s";
            return $"shopt {flag} {entry.Name.ToUtf8String()}\n";
        }));
        var expectedBytes = ShellValue.FromText(expected).Bytes.ToArray();
        var batch = await ReadListingAsync(1024 * 1024);
        Assert.Equal(expectedBytes, Assert.Single(batch.Writes));

        // Leave room for an individual row and its buffer growth below the listing's full size.
        var limited = await ReadListingAsync(batch.FirstWriteBytes - expectedBytes.Length + 96);
        Assert.Equal(entries.Count, limited.Writes.Count);
        Assert.Equal(expectedBytes, limited.Writes.SelectMany(static bytes => bytes).ToArray());

        static async Task<(List<byte[]> Writes, long FirstWriteBytes)> ReadListingAsync(long limit)
        {
            var governor = new MemoryGovernor(limit);
            using var owner = governor.CreateScope();
            var state = new Eval(Parser.Parse("shopt -p"));
            state.Memory.Budget = owner;
            var writes = new List<byte[]>();
            var firstWriteBytes = 0L;
            while (await state.GetNextStep() is { } step)
            {
                var write = Assert.IsType<WriteOperation>(step);
                Assert.Equal(FileDescriptor.StdOut, write.FileDescriptor);
                if (writes.Count == 0)
                    firstWriteBytes = governor.ReservedBytes;
                writes.Add(write.Content.ToArray());
                write.SetResult(DescriptorWriteResult.Open);
            }
            Assert.Equal(0, state.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return (writes, firstWriteBytes);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShoptListingSettlesTheBorrowBeforeReportingItsWriteResult(bool fails)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        var state = new Eval(Parser.Parse("shopt -sp"));
        state.Memory.Budget = owner;
        var output = Assert.IsType<WriteOperation>(await state.GetNextStep());
        var bytes = output.Content.Length;
        var pending = governor.ReservedBytes;
        Assert.Equal(FileDescriptor.StdOut, output.FileDescriptor);
        Assert.Equal("shopt -s extquote\nshopt -s globskipdots\nshopt -s patsub_replacement\nshopt -s promptvars\nshopt -s sourcepath\n"u8.ToArray(),
            output.Content.ToArray());
        output.SetResult(fails ? DescriptorWriteResult.Failure(new OperationError("synthetic output failure\n"))
            : DescriptorWriteResult.Closed);

        if (fails)
        {
            var diagnostic = Assert.IsType<WriteOperation>(await state.GetNextStep());
            Assert.Equal(FileDescriptor.StdErr, diagnostic.FileDescriptor);
            Assert.Equal("line 1: shopt: write error: synthetic output failure\n"u8.ToArray(), diagnostic.Content.ToArray());
            Assert.True(pending - governor.ReservedBytes >= bytes);
            diagnostic.SetResult(DescriptorWriteResult.Open);
        }
        Assert.Null(await state.GetNextStep());
        Assert.Equal(fails ? 1 : 0, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("printf 'capture:%s\\n' \"$(printf before; false; printf after)\"", 0, "capture:before\nouter\n")]
    [InlineData("row=$(false; printf after)", 1, "")]
    [InlineData("if row=$(false; printf after); then printf 'value:%s\\n' \"$row\"; fi", 0, "value:after\nouter\n")]
    public async Task InheritErrexitRespectsTheCapturesReachedStatusContext(string capture, int status, string output)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("set -e\nshopt -s inherit_errexit\n" + capture + "\nprintf 'outer\\n'\n",
            CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task LocalDashRestoresTheFirstErrexitInheritanceSetting()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            shopt -s inherit_errexit
            f() {
                local -
                shopt -u inherit_errexit
                local -
                shopt -s localvar_inherit
                shopt -p inherit_errexit
            }
            f
            shopt -p inherit_errexit localvar_inherit
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("shopt -u inherit_errexit\nshopt -s inherit_errexit\nshopt -s localvar_inherit\n",
            host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public async Task OptionBindingsFollowTheReachedCaptureAndParentState()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            set -e
            shopt -s localvar_inherit
            printf 'capture:%s\n' "$(printf '%s/%s' "$BASHOPTS" "$SHELLOPTS")"
            shopt -s inherit_errexit
            printf 'capture:%s\n' "$(shopt -u localvar_inherit; printf '%s/%s' "$BASHOPTS" "$SHELLOPTS")"
            printf 'parent:%s/%s\n' "$BASHOPTS" "$SHELLOPTS"
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("capture:extquote:globskipdots:localvar_inherit:patsub_replacement:promptvars:sourcepath/braceexpand:pipefail\n"
            + "capture:extquote:globskipdots:inherit_errexit:patsub_replacement:promptvars:sourcepath/braceexpand:errexit:pipefail\n"
            + "parent:extquote:globskipdots:inherit_errexit:localvar_inherit:patsub_replacement:promptvars:sourcepath/braceexpand:errexit:pipefail\n",
            host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public void DefaultBashOptionsReuseSharedBytesWhenRestored()
    {
        var state = new EvaluationState(Parser.Parse(":"), ShellPath.Root, inheritedDescriptorTable: null);
        var baseline = state.RetainedShellStorageBytes;
        var initial = state.ReadBashOptions();
        Assert.True(ShellOptions.DefaultBashBinding.Bytes.Equals(initial.Bytes));
        Assert.Equal("extquote:globskipdots:patsub_replacement:promptvars:sourcepath"u8.ToArray(), initial.Bytes.ToArray());
        Assert.Equal(baseline, state.RetainedShellStorageBytes);

        state.SetOption(ShellOption.SourcePath, false);
        Assert.True(initial.Bytes.Equals(state.ReadBashOptions().Bytes));
        state.PublishBashOptions();
        Assert.Equal("extquote:globskipdots:patsub_replacement:promptvars"u8.ToArray(), state.ReadBashOptions().Bytes.ToArray());
        state.SetOption(ShellOption.SourcePath, true);
        state.PublishBashOptions();
        Assert.True(initial.Bytes.Equals(state.ReadBashOptions().Bytes));
        Assert.Equal(baseline, state.RetainedShellStorageBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BashOptionsProjectionReusesReadsAndDoesNotBorrowAChangedChildValue(bool inlineSubshell)
    {
        var script = Parser.Parse(":");
        var parent = new EvaluationState(script, ShellPath.Root, inheritedDescriptorTable: null);
        var memory = new EvaluationMemory(new MemoryGovernor(16 * 1024));
        var parentBaseline = parent.RetainedShellStorageBytes;

        parent.SetOption(ShellOption.Dotglob, true);
        parent.PublishBashOptions();
        Assert.Equal(parentBaseline, parent.RetainedShellStorageBytes);
        var initial = parent.ReadBashOptions();
        var owned = MemoryCapacity.ArrayBackingBytes<byte>(initial.Bytes.Length);
        Assert.Equal("dotglob:extquote:globskipdots:patsub_replacement:promptvars:sourcepath"u8.ToArray(), initial.Bytes.ToArray());
        Assert.Equal(owned, parent.RetainedShellStorageBytes - parentBaseline);

        var child = inlineSubshell ? parent.CloneForSubshell(memory, inheritedExitBindings: null)
            : parent.CloneForNestedEvaluation(script, EvaluationDescriptorSetup.Standard, ShellForkKind.CommandSubstitution,
                memory, inheritedExitBindings: null);
        var childBaseline = child.RetainedShellStorageBytes;
        Assert.True(initial.Bytes.Equals(child.ReadBashOptions().Bytes));
        Assert.Equal(childBaseline, child.RetainedShellStorageBytes);

        child.SetOption(ShellOption.Nullglob, true);
        child.PublishBashOptions();
        var changed = child.ReadBashOptions();
        child.SetOption(ShellOption.Errexit, true);
        Assert.True(changed.Bytes.Equals(child.ReadBashOptions().Bytes));
        Assert.Equal("dotglob:extquote:globskipdots:nullglob:patsub_replacement:promptvars:sourcepath"u8.ToArray(), changed.Bytes.ToArray());
        Assert.Equal(MemoryCapacity.ArrayBackingBytes<byte>(changed.Bytes.Length), child.RetainedShellStorageBytes - childBaseline);
        Assert.True(initial.Bytes.Equals(parent.ReadBashOptions().Bytes));
        Assert.Equal(owned, parent.RetainedShellStorageBytes - parentBaseline);
        memory.Finish(retainVariables: false);
    }

    [Theory]
    [InlineData("inherit_errexit")]
    [InlineData("shift_verbose")]
    [InlineData("sourcepath")]
    public async Task LocalOptionRestoreKeepsThePublishedBashOption(string option)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            shopt -u {{option}}
            change() { local -; shopt -s {{option}}; }
            change
            shopt -q {{option}}; printf 'live:%s\n' "$?"
            case :$BASHOPTS: in *:{{option}}:*) printf 'published\n' ;; esac
            shopt -u dotglob
            case :$BASHOPTS: in *:{{option}}:*) printf 'listed\n' ;; *) printf 'refreshed\n' ;; esac
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("live:1\npublished\nrefreshed\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task ExportedBashOptionsKeepTheBytesCapturedBeforeLaterOptionChanges()
    {
        var evaluation = new Eval(Parser.Parse("""
            shopt -s dotglob
            export BASHOPTS
            inspect
            shopt -u dotglob
            shopt -s failglob
            inspect
            shopt -s nullglob
            """));

        var first = Assert.IsType<RunCommand>(await evaluation.GetNextStep());
        var firstOptions = Assert.Single(first.Command.Environment, entry => entry.Name == "BASHOPTS").Value;
        first.SetResult(new CommandExecutionResult.Completed(0));

        var second = Assert.IsType<RunCommand>(await evaluation.GetNextStep());
        var secondOptions = Assert.Single(second.Command.Environment, entry => entry.Name == "BASHOPTS").Value;
        second.SetResult(new CommandExecutionResult.Completed(0));

        Assert.Null(await evaluation.GetNextStep());
        var lastOptions = evaluation.Variables["BASHOPTS"];
        Assert.Equal("dotglob:extquote:globskipdots:patsub_replacement:promptvars:sourcepath", firstOptions.ToUtf8String());
        Assert.Equal("extquote:failglob:globskipdots:patsub_replacement:promptvars:sourcepath", secondOptions.ToUtf8String());
        Assert.Equal("extquote:failglob:globskipdots:nullglob:patsub_replacement:promptvars:sourcepath", lastOptions.ToUtf8String());
        Assert.True(lastOptions.Bytes.Equals(evaluation.Variables["BASHOPTS"].Bytes));
    }

    [Theory]
    [InlineData("set", "BASHOPTS=dotglob:extquote:globskipdots:patsub_replacement:promptvars:sourcepath", "SHELLOPTS=braceexpand:pipefail")]
    [InlineData("declare -p", "declare -r BASHOPTS=\"dotglob:extquote:globskipdots:patsub_replacement:promptvars:sourcepath\"", "declare -r SHELLOPTS=\"braceexpand:pipefail\"")]
    public async Task OperandFreeVariableListingsIncludeTheLiveOptions(string command, string bashOptions, string setOptions)
    {
        var result = await EvaluationTestHelper.RunAsync("shopt -s dotglob\n" + command);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.StdErr);
        var lines = result.StdOut.Split('\n');
        Assert.Contains(bashOptions, lines);
        Assert.Contains(setOptions, lines);
    }

    [Theory]
    [InlineData("BASHOPTS")]
    [InlineData("SHELLOPTS")]
    public async Task OptionBindingsRetainReadonlyProtectionAcrossAssignmentAndUnsetModes(string name)
    {
        var result = await EvaluationTestHelper.RunAsync(name + "=ignored\n"
            + "printf 'assignment:%s\\n' \"$?\"\n"
            + "unset -n " + name + "\n"
            + "printf 'unset:%s:%s\\n' \"$?\" \"${" + name + "@a}\"");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("assignment:1\nunset:1:r\n", result.StdOut);
        Assert.Equal($"line 1: {name}: readonly variable\nline 3: unset: {name}: cannot unset: readonly variable\n", result.StdErr);
    }

    [Theory]
    [InlineData('-', "+e", DefaultSetInspection, "allexport\toff\nbraceexpand\ton\nerrexit\ton\nkeyword\toff\nnoexec\toff\nnoglob\toff\nnounset\toff\nonecmd\toff\nverbose\toff\nxtrace\toff\n", "eB")]
    [InlineData('+', "-e", "set +o allexport\nset -o braceexpand\nset -o errexit\nset +o keyword\nset +o noexec\nset +o noglob\nset +o nounset\nset +o onecmd\nset +o verbose\nset +o xtrace\n", "set +o allexport\nset -o braceexpand\nset +o errexit\nset +o keyword\nset +o noexec\nset +o noglob\nset +o nounset\nset +o onecmd\nset +o verbose\nset +o xtrace\n", "B")]
    public async Task GroupedSetInspectionsObserveFlagRunsAndReuseStableOutput(
        char sign, string initial, string before, string after, string flags)
    {
        var run = new string('e', 128);
        var evaluation = new Eval(Parser.Parse($"set {initial}; set {sign}o{run}o{run}o -- tail; flags=$-"));

        var first = await ReadInspectionAsync();
        var second = await ReadInspectionAsync();
        var third = await ReadInspectionAsync();
        Assert.Null(await evaluation.GetNextStep());

        Assert.All(new[] { first, second, third }, write => Assert.Equal(FileDescriptor.StdOut, write.FileDescriptor));
        Assert.Equal(ShellValue.FromText(before).Bytes.ToArray(), first.Bytes);
        Assert.Equal(ShellValue.FromText(after).Bytes.ToArray(), second.Bytes);
        Assert.Equal(ShellValue.FromText(after).Bytes.ToArray(), third.Bytes);
        Assert.True(second.Content.Equals(third.Content));
        Assert.Equal(0, evaluation.LastExitCode);
        Assert.Equal(ShellValue.FromText(flags), evaluation.Variables["flags"]);
        Assert.Equal(ShellValue.FromText("tail"), Assert.Single(evaluation.PositionalParameters));

        async Task<(FileDescriptor FileDescriptor, ReadOnlyMemory<byte> Content, byte[] Bytes)> ReadInspectionAsync()
        {
            var write = Assert.IsType<WriteOperation>(await evaluation.GetNextStep());
            var inspection = (write.FileDescriptor, write.Content, write.Content.ToArray());
            write.SetResult(DescriptorWriteResult.Open);
            return inspection;
        }
    }

    [Theory]
    [InlineData("-o -o -e -o")]
    [InlineData("-ooe +o")]
    public async Task SetContinuesApplyingOptionsAndPositionalsAfterInspectionCloses(string options)
    {
        var evaluation = new Eval(Parser.Parse($"set {options} -- tail; status=$?; flags=$-"));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueAppendResult(DescriptorWriteResult.Closed);

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(ShellValue.FromText("0"), evaluation.Variables["status"]);
        Assert.Equal(ShellValue.FromText("eB"), evaluation.Variables["flags"]);
        Assert.Equal(ShellValue.FromText("tail"), Assert.Single(evaluation.PositionalParameters));
        var inspection = Assert.Single(host.Appends);
        Assert.Equal(FileDescriptor.StdOut, inspection.Descriptor);
        Assert.Equal(ShellValue.FromText(DefaultSetInspection).Bytes.ToArray(), inspection.Content);
    }

    [Theory]
    [InlineData("-o invalid", 2, false, "line 1: set: invalid: invalid option name\n")]
    [InlineData("-o invalid", 2, true, "")]
    [InlineData("-oz", 1, true, "")]
    public async Task SetValidatesLaterOptionsAfterInspectionCloses(
        string invalid, int status, bool merged, string diagnostic)
    {
        var evaluation = new Eval(Parser.Parse("set -- keep; "
            + $"if set -o -e -o {invalid} -- tail {(merged ? "2>&1" : "")}; then status=0; else status=$?; fi; flags=$-"));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueAppendResult(DescriptorWriteResult.Closed);
        if (!merged)
            host.EnqueueAppendResult(DescriptorWriteResult.Open);

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(ShellValue.FromText(status.ToString()), evaluation.Variables["status"]);
        Assert.Equal(ShellValue.FromText("eB"), evaluation.Variables["flags"]);
        Assert.Equal(ShellValue.FromText("keep"), Assert.Single(evaluation.PositionalParameters));
        FileDescriptor[] expected = merged ? [FileDescriptor.StdOut] : [FileDescriptor.StdOut, FileDescriptor.StdErr];
        Assert.Equal(expected, host.Appends.Select(static write => write.Descriptor));
        Assert.Equal(ShellValue.FromText(DefaultSetInspection).Bytes.ToArray(), host.Appends[0].Content);
        if (!merged)
            Assert.Equal(ShellValue.FromText(diagnostic).Bytes.ToArray(), host.Appends[1].Content);
    }

    [Fact]
    public async Task SetKeepsAnEarlierInspectionFailureAfterDownstreamClosure()
    {
        var evaluation = new Eval(Parser.Parse(
            "if set -o -o -e -o -- tail; then status=0; else status=$?; fi; flags=$-"));
        var host = new TestOperationVisitor([]) { RecordAppends = true };
        host.EnqueueAppendResult(DescriptorWriteResult.Failure(new OperationError("Synthetic write failure\n")));
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        host.EnqueueAppendResult(DescriptorWriteResult.Closed);

        var result = await new Engine().RunAsync(evaluation, host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(ShellValue.FromText("1"), evaluation.Variables["status"]);
        Assert.Equal(ShellValue.FromText("eB"), evaluation.Variables["flags"]);
        Assert.Equal(ShellValue.FromText("tail"), Assert.Single(evaluation.PositionalParameters));
        Assert.Equal(new[] { FileDescriptor.StdOut, FileDescriptor.StdErr, FileDescriptor.StdOut },
            host.Appends.Select(static write => write.Descriptor));
        Assert.Equal(ShellValue.FromText(DefaultSetInspection).Bytes.ToArray(), host.Appends[0].Content);
        Assert.Equal("line 1: set: write error: Synthetic write failure\n"u8.ToArray(), host.Appends[1].Content);
        Assert.Equal(ShellValue.FromText(DefaultSetInspection).Bytes.ToArray(), host.Appends[2].Content);
    }

    [Theory]
    [InlineData("-o", "<1><1><keep>off", TopLevelSetClosedOutput)]
    [InlineData("-o -o", "<1><1><keep>off", TopLevelSetClosedOutput)]
    [InlineData("-o +oo", "<1><1><keep>off", TopLevelSetClosedOutput + TopLevelSetClosedOutput)]
    [InlineData("-o -o --", "<0><0><>off", "")]
    [InlineData("-o -e -- tail", "<0><1><tail>on", "")]
    [InlineData("-o -o invalid -- tail", "<2><1><keep>off", "line 1: set: invalid: invalid option name\n")]
    [InlineData("-o ''", "<0><1><>off", "")]
    public async Task SetChecksShellClosedOutputForInspectionsWithoutAFollowingArgument(
        string options, string output, string diagnostic)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(ReportOption
            + $"set -- keep; if set {options} 1>&- 2>diagnostic; then status=0; else status=$?; fi; "
            + "printf '<%s><%s><%s>' \"$status\" \"$#\" \"$1\"; flag", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal(diagnostic, host.ReadFile("/diagnostic"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("+e", "-e --help changed", "off")]
    [InlineData("-e", "+o errexit --help changed", "on")]
    [InlineData("+e", "-o --help", "off")]
    [InlineData("+e", "-o invalid --help", "off")]
    public async Task SetHelpKeepsEarlierOptionChangesAndPositionalsUnpublished(
        string initial, string options, string expectedMode)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(ReportOption
            + $"set -- keep; set {initial}; if set {options}; then status=0; else status=$?; fi; "
            + "printf '<%s><%s>' \"$status\" \"$1\"; flag", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("set: set [-aefkntuvxB|+aefkntuvxB]", host.StandardOutput.TextContent);
        Assert.EndsWith("<2><keep>" + expectedMode, host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Theory]
    [InlineData("-e -z", "off", "line 1: set: -z: invalid option\n" + SetUsage)]
    [InlineData("-e -o invalid", "on", "line 1: set: invalid: invalid option name\n")]
    public async Task SetSeparatesShortFlagValidationFromApplyingNamedOptions(
        string options, string expectedMode, string expectedDiagnostic)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(ReportOption
            + $"if set {options}; then status=0; else status=$?; fi; "
            + "printf '<%s>' \"$status\"; flag", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<2>" + expectedMode, host.StandardOutput.TextContent);
        Assert.Equal(expectedDiagnostic, host.StandardError.TextContent);
    }

    [Theory]
    [InlineData("set -e -Q", 2, "off", "set: -Q: invalid option\n" + SetUsage)]
    [InlineData("set -e -o bogus", 2, "on", "set: bogus: invalid option name\n")]
    [InlineData("set + -e -Q", 1, "on", "set: -Q: invalid option\n" + SetUsage)]
    [InlineData("set +o >&-", 1, "off", SetClosedOutput)]
    public async Task SetErrorsIncludeTheSourcedLineAndKeepReachedEffects(
        string invocation, int status, string mode, string diagnostic)
    {
        await using var host = new TestHost();
        host.AddFile("/body", $"# Leading line\nif {invocation}; then status=0; else status=$?; fi\n");
        var result = await host.RunAsync(ReportOption + "set -- keep\nsource ./body\nprintf '<%s><%s>' \"$status\" \"$1\"; flag",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<{status}><keep>{mode}", host.StandardOutput.TextContent);
        Assert.Equal("./body: line 2: " + diagnostic, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task RedirectedSetErrorUsesTheContinuedFlagLineInRetainedSource()
    {
        const string script = "source ./body\nf; printf '<%s>' \"$?\"";
        await using var host = new TestHost();
        host.AddFile("/body", "# Leading line\nf(){\nset \\\n-Q \\\n2>diagnostic\n}\n");
        var result = await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<2>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal("./body: line 4: set: -Q: invalid option\n" + SetUsage, host.ReadFile("/diagnostic"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("-e + --help ignored", "--", "on")]
    [InlineData("-e + +ezq ignored", "+z", "off")]
    [InlineData("-oz errexit", "-z", "on")]
    [InlineData("-oeezq errexit", "-z", "on")]
    public async Task InvalidFlagReachedDuringSetApplicationKeepsEarlierChanges(
        string options, string flagSpelling, string expectedMode)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(ReportOption
            + $"set -- keep; if set {options}; then status=0; else status=$?; fi; "
            + "printf '<%s><%s>' \"$status\" \"$1\"; flag", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1><keep>" + expectedMode, host.StandardOutput.TextContent);
        Assert.Equal($"line 1: set: {flagSpelling}: invalid option\n" + SetUsage, host.StandardError.TextContent);
    }

    [Theory]
    [InlineData("$'-e\\377z'", "<2>off", (byte)'-', (byte)0xff)]
    [InlineData("-e + $'+e\\376z'", "<1>off", (byte)'+', (byte)0xfe)]
    public async Task SetInvalidFlagReportsTheSignAndTheFirstInvalidByte(
        string options, string expected, byte sign, byte flag)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(ReportOption
            + $"if set {options}; then status=0; else status=$?; fi; "
            + "printf '<%s>' \"$status\"; flag", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        byte[] diagnostic = [.. "line 1: set: "u8, sign, flag, .. ": invalid option\n"u8, .. System.Text.Encoding.ASCII.GetBytes(SetUsage)];
        Assert.Equal(diagnostic, host.StandardError.Content.ToArray());
    }

    [Theory]
    [InlineData("2>&1", "line 1: set: --: invalid option\n" + SetUsage)]
    [InlineData("2>&-", "")]
    public async Task SetInvalidFlagUsesTheReachedDiagnosticDescriptor(string redirection, string diagnostic)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(ReportOption
            + $"if set -e + --help {redirection}; then status=0; else status=$?; fi; "
            + "printf '<%s>' \"$status\"; flag", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(diagnostic + "<1>on", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Fact]
    public async Task SetHelpOnClosedStdoutLeavesErrexitEnabled()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("set -e; set +e --help >&-; printf unreachable", CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        Assert.True(host.StandardOutput.Content.IsEmpty);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Fact]
    public async Task SetInspectionLeavesTheOptionTerminatorForPositionalReplacement()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("set -- old; set -eo -- new; printf '<%s><%s>' \"$1\" \"$-\"",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("allexport\toff\nbraceexpand\ton\nerrexit\ton\nkeyword\toff\nnoexec\toff\nnoglob\toff\nnounset\toff\nonecmd\toff\nverbose\toff\nxtrace\toff\n<new><eB>", host.StandardOutput.TextContent);
        Assert.True(host.StandardError.Content.IsEmpty);
    }

    [Theory]
    [InlineData("+", "|1|<old>off")]
    [InlineData("+ +e", "|1|<old>off")]
    [InlineData("+ --", "|0|<>off")]
    [InlineData("+ + -- a", "|1|<a>off")]
    [InlineData("+ - -- a", "|2|<--><a>off")]
    [InlineData("-- + -e", "|2|<+><-e>off")]
    [InlineData("+ -e '' x", "|2|<><x>on")]
    public async Task BarePlusContinuesScanningSetOperands(string operands, string expected)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(ReportOption + "set -- old; set " + operands
            + "; printf '|%s|' \"$#\"; printf '<%s>' \"$@\"; flag", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData("+C")]
    [InlineData("-o unknown")]
    [InlineData("+o pipefail")]
    public async Task UnsupportedOptionsReturnAnErrorAndDiagnostic(string option)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("set " + option, CancellationToken.None);

        Assert.Equal(2, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.StartsWith("line 1: set: ", host.StandardError.TextContent);
        Assert.Contains("option", host.StandardError.TextContent);
    }

    [Fact]
    public async Task EnablingFixedPipefailSucceedsLikeBash()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("set -o pipefail; printf '<%s>' \"$?\"", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<0>", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData("set +e; f(){ local -; set -e; flag; }; f; flag", 0, "onoff")]
    [InlineData("set -e; f(){ local -; set +o errexit; flag; }; f; flag; false; printf unreached", 1, "offon")]
    [InlineData("set +e; f(){ set -e; local -; set +e; flag; }; f; flag", 0, "offon")]
    [InlineData("set +e; f(){ local -; set -e; local -; flag; }; f; flag", 0, "onoff")]
    [InlineData("set +e; g(){ local -; set +e; flag; }; f(){ local -; set -e; g; flag; }; f; flag", 0, "offonoff")]
    [InlineData("""set +e; f(){ local -; set -e; false; flag; return 7; }; if f; then printf taken; else printf '%s:' "$?"; fi; flag""", 0, "on7:off")]
    [InlineData("""set +e; f(){ local -; set -e; flag; return 7; }; ! f; printf '%s:' "$?"; flag""", 0, "on0:off")]
    [InlineData("set +e; f(){ prefix=yes eval 'local -; set -e'; flag; }; f; flag", 0, "onoff")]
    [InlineData("set +e; f(){ (local -; set -e; flag); set -e; }; f; flag", 0, "onon")]
    [InlineData("""set +e; f(){ x=$(local -; set -e; flag); printf '<%s>' "$x"; set -e; }; f; flag""", 0, "<on>on")]
    [InlineData("set +e; f(){ local -; set -e; g(){ local -; set +e; flag; }; g | cat; flag; }; f; flag", 0, "offonoff")]
    [InlineData("""set +e; f(){ set -- -; command local "$@"; set -e; flag; }; f; flag""", 0, "onoff")]
    [InlineData("""set +e; f(){ builtin local -- "-" value=kept; set -e; printf '<%s>' "$value"; }; f; flag""", 0, "<kept>off")]
    [InlineData("set +e; f(){ local -f -; set -e; flag; }; f; flag", 0, "onoff")]
    public async Task LocalDashRestoresSavedOptionsAtTheOwningFunctionBoundary(string script, int status, string output)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(ReportOption + script, CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task LocalDashReachedThroughPrefixedSourceOutlivesTheSourceReturn()
    {
        await using var host = new TestHost();
        host.AddFile("/unit", "local -; set -e; return 0\n");
        var result = await host.RunAsync(ReportOption
            + "set +e; f(){ prefix=yes source ./unit; flag; }; f; flag", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("onoff", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("set -e; exit 7", 7, "7:on")]
    [InlineData("set -e; false", 1, "1:on")]
    [InlineData("set -e; return 0", 0, "0:off")]
    public async Task ExitTrapObservesTheOptionStateAtShellTermination(string body, int status, string output)
    {
        var memory = new MemoryGovernor(128 * 1024);
        await using var host = new TestHost { MemoryBudget = memory };
        var result = await host.RunAsync(
            ReportOption + """set +e; trap 'printf '%s:' "$?"; flag' EXIT; f(){ local -; """ + body + "; }; f",
            CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Fact]
    public async Task LocalDashInspectionFollowsFunctionAndChildScope()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(ReportOption + """
            set +e
            g(){ local -p -; printf 'g=%s;' "$?"; declare -p -; }
            f(){ local value=kept -; local; g; (local -p -); set -e; }
            f
            flag
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("local -\ndeclare -- value=\"kept\"\ng=1;declare -- -\ndeclare -- -\noff", host.StandardOutput.TextContent);
        Assert.Equal("line 2: local: -: not found\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task DeclareNamedInspectionCanSeeTheSnapshotWithoutListingIt()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            f() {
                local -
                declare -p | while IFS= read -r line; do
                    if [[ $line == 'declare -- -' ]]; then printf unexpected; fi
                done
                declare -p -
            }
            f
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("declare -- -\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("f(){ local x=inner; false; }; f callee", 1, "1:callee:outer")]
    [InlineData("g(){ local x=deep; false; }; f(){ local x=inner; g nested; }; f callee", 1, "1:nested:outer")]
    [InlineData("f(){ false; }; x=prefix f callee", 1, "1:callee:outer")]
    [InlineData("f(){ local x=inner; eval 'false'; }; f callee", 1, "1:callee:outer")]
    [InlineData("f(){ local x=inner; source ./unit sourced; }; f callee", 1, "1:sourced:outer")]
    [InlineData("f(){ local x=inner; return 7; }; f callee", 7, "7:caller:outer")]
    [InlineData("f(){ local x=inner; false; }; f callee || printf handled", 0, "handled0:caller:outer")]
    public async Task ErrexitExitTrapUsesTheReachedArgumentsAfterLocalRestoration(string body, int exitCode, string output)
    {
        await using var host = new TestHost();
        host.AddFile("/unit", "false\n");
        var result = await host.RunAsync(
            """set -- caller; x=outer; set -e; trap 'printf "%s:%s:%s" "$?" "$1" "$x"' EXIT; """
            + body, CancellationToken.None);

        Assert.Equal(exitCode, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ErrexitUnwindsOnlyTheNearestActiveSimpleCallRedirection()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            set -- caller
            x=outer
            set -e
            trap 'printf "%s:%s:%s" "$?" "$1" "$x"' EXIT
            g(){ local x=deep; false >direct; }
            f(){ local x=inner; g nested >inner; }
            f callee >outer
            """, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Empty(host.ReadFileBytes("/direct"));
        Assert.Empty(host.ReadFileBytes("/inner"));
        Assert.Equal("1:callee:outer", host.ReadFile("/outer"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("((0))")]
    [InlineData("false | true")]
    [InlineData("(false)")]
    public async Task CompoundErrexitRunsTheExitActionInsideTheCallRedirection(string failure)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            """set -- caller; x=outer; set -e; trap 'printf "%s:%s:%s" "$?" "$1" "$x"' EXIT; """
            + "f(){ local x=inner; " + failure + "; }; f callee >out", CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("1:callee:outer", host.ReadFile("/out"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ErrexitReportsActiveTimingBeforeTheExitAction()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            set -- caller
            set -e
            TIMEFORMAT=timed
            trap 'printf "trap:%s:%s" "$?" "$1" >&2' EXIT
            f(){ time { false; } 2>err; }
            f callee
            """, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("timed\ntrap:1:callee", host.ReadFile("/err"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("-e", "callee:inner")]
    [InlineData("+e", "caller:outer")]
    public async Task RequiredParameterExitKeepsItsOwnScopePolicy(string option, string output)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "set -- caller; x=outer; set " + option
            + """; trap 'printf "%s:%s" "$1" "$x"' EXIT; f(){ local x=inner; : ${missing?required}; }; f callee""",
            CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal("line 1: missing: required\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData("unset v; : \"${v:?required}\"", "v: required", 127)]
    [InlineData("set -e; unset v; : \"${v:?required}\"", "v: required", 1)]
    [InlineData("v=x; : \"${v@X}\"", "${v@X}: bad substitution", 127)]
    public async Task CommandStringExpansionExitKeepsTheFailedExpansionPipelineStatus(string command, string diagnostic, int status)
    {
        await using var host = new TestHost();
        var script = """trap 'printf "[%s:%s]" "$?" "${PIPESTATUS[*]}"' EXIT; """ + command;
        var invocation = new CommandInvocation("bash", [ShellValue.FromText("-c"), ShellValue.FromText(script), ShellValue.FromText("label")],
            ShellPath.Root, [], null, null, null);

        var result = await host.RunCommandAsync(invocation, CommandLaunchFailureReporting.Host, CancellationToken.None);

        Assert.Equal(status, result.ShellExitCode);
        Assert.Equal($"[{status}:1]", host.StandardOutput.TextContent);
        Assert.Equal("label: line 1: " + diagnostic + "\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task TestedSourceUnwindsTheFunctionAndItsRedirectionsBeforeCommandStringExit()
    {
        await using var host = EndToEndHarness.BuildTree([("/reader", ": \"${v:?required}\"\n")]);
        const string script = """
            unset v; set -e; tag=outer
            trap 'printf "[%s:%s:%s]" "$?" "${PIPESTATUS[*]}" "$tag" >&2' EXIT
            f(){ local tag=inner; if source ./reader 2>errors; then :; fi; }
            f
            """;
        var invocation = new CommandInvocation("bash", [ShellValue.FromText("-c"), ShellValue.FromText(script), ShellValue.FromText("label")],
            ShellPath.Root, [], null, null, null);

        var result = await host.RunCommandAsync(invocation, CommandLaunchFailureReporting.Host, CancellationToken.None);

        Assert.Equal(127, result.ShellExitCode);
        Assert.Equal("[127:1:outer]", host.StandardError.TextContent);
        Assert.Equal("./reader: line 1: v: required\n", host.ReadFile("/errors"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(": \"${v:?required}\"", "[127:1][127:0 127]", 127)]
    [InlineData(": <\"${v:?required}\"", "[127:0 127]", 127)]
    [InlineData("eval ': \"${v:?required}\"'", "[1:0 1]", 1)]
    [InlineData("{ : \"${v:?required}\"; }", "[1:0 1]", 1)]
    public async Task CommandStringPipelineUsesTheReachedExitBoundary(string stage, string output, int status)
    {
        await using var host = new TestHost();
        var script = """unset v; trap 'printf "[%s:%s]" "$?" "${PIPESTATUS[*]}"' EXIT; : | """ + stage;
        var invocation = new CommandInvocation("bash", [ShellValue.FromText("-c"), ShellValue.FromText(script), ShellValue.FromText("label")],
            ShellPath.Root, [], null, null, null);

        var result = await host.RunCommandAsync(invocation, CommandLaunchFailureReporting.Host, CancellationToken.None);

        Assert.Equal(status, result.ShellExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal("label: line 1: v: required\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("false", "callee:inner")]
    [InlineData("eval 'false'", "callee:outer")]
    [InlineData("source ./unit sourced", "sourced:outer")]
    public async Task SubshellErrexitUsesTheReachedExecutionBoundary(string failure, string output)
    {
        await using var host = new TestHost();
        host.AddFile("/unit", "false\n");
        var result = await host.RunAsync(
            """set -- caller; x=outer; set -e; (trap 'printf "%s:%s" "$1" "$x"' EXIT; f(){ local x=inner; """
            + failure + "; }; f callee)", CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ErrexitExitActionRetainsTheReturnTarget()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("""
            set -e
            trap 'printf "%s:%s" "$?" "$1"; return 9; printf wrong' EXIT
            f(){ false; }
            f callee
            """, CancellationToken.None);

        Assert.Equal(9, result.ExitCode);
        Assert.Equal("1:callee", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public async Task ErrexitKeepsTheCompoundDescriptorThroughTheActionAndAwaitsItsClose()
    {
        var memory = new MemoryGovernor(128 * 1024);
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new TestOperationVisitor([])
        {
            MemoryBudget = memory,
            RecordAppends = true,
            BeforeDescriptorClose = _ => closeEntered.TrySetResult()
        };
        host.EnqueueOpenFileDescriptor(9);
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        host.EnqueueCloseDescriptorTask(releaseClose.Task);
        var running = BashScript.RunAsync(host,
            """set -e; set -- caller; trap 'printf "%s:%s" "$?" "$1"' EXIT; f(){ { false; } >out; }; f callee""",
            EvaluationOptions.Default, CancellationToken.None);
        try
        {
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(running.IsCompleted);
            Assert.True(memory.ReservedBytes > 0);
            var output = Assert.Single(host.Appends);
            Assert.Equal(new FileDescriptor(9), output.Descriptor);
            Assert.Equal("1:callee"u8.ToArray(), output.Content);
        }
        finally
        {
            releaseClose.TrySetResult();
        }

        Assert.Equal(1, (await running.WaitAsync(TimeSpan.FromSeconds(5))).ExitCode);
        Assert.Equal(new FileDescriptor(9), Assert.Single(host.CloseRequests));
        Assert.Single(host.Appends);
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Fact]
    public async Task ErrexitWaitsForDescriptorCleanupAndRunsExitTrapOnce()
    {
        var memory = new MemoryGovernor(64 * 1024);
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new TestOperationVisitor([])
        {
            MemoryBudget = memory,
            RecordAppends = true,
            BeforeDescriptorClose = _ => closeEntered.SetResult()
        };
        host.EnqueueOpenFileDescriptor(9);
        host.EnqueueAppendResult(DescriptorWriteResult.Open);
        host.EnqueueCloseDescriptorTask(closeComplete.Task);
        var running = BashScript.RunAsync(host,
            "set -e; exec 3>/out; trap 'printf trap:%s \"$?\"' EXIT; false; printf wrong",
            EvaluationOptions.Default, CancellationToken.None);
        try
        {
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(running.IsCompleted);
            Assert.True(memory.ReservedBytes > 0);
            var output = Assert.Single(host.Appends);
            Assert.Equal(FileDescriptor.StdOut, output.Descriptor);
            Assert.Equal("trap:1"u8.ToArray(), output.Content);
        }
        finally
        {
            closeComplete.TrySetResult();
        }

        Assert.Equal(1, (await running.WaitAsync(TimeSpan.FromSeconds(5))).ExitCode);
        Assert.Equal(new FileDescriptor(9), Assert.Single(host.CloseRequests));
        Assert.Single(host.Appends);
        Assert.Equal(0, memory.ReservedBytes);
    }
}
