using System.Text;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class EvaluationTraceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraceObservesExpansionsAndWrappersOnceBeforeCommandRedirections(bool prepared)
    {
        const string script = """
            set -x
            v="$(printf step >>count; printf 'two words')" command printf '[%s]' "" $'\377' >out 2>local
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("step", host.ReadFile("/count"));
        Assert.Empty(host.ReadFile("/local"));
        Assert.Equal<byte>([.. "[]["u8, 0xff, (byte)']'], host.ReadFileBytes("/out"));
        Assert.Equal("++ printf step\n++ printf 'two words'\n"
            + "+ v='two words'\n+ command printf '[%s]' '' $'\\377'\n+ set +x\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task PlainDeclarationTraceWritesDirectlyIntoTheRecord()
    {
        const int Count = 8;
        var value = new string('x', 32_768);
        var operands = string.Join(' ', Enumerable.Range(0, Count).Select(index => "item" + index + "=" + value));
        var script = Parser.Parse("set -x\ndeclare " + operands + "\n");
        var expected = "+ declare " + operands + "\n";
        _ = await MeasureAsync();
        var allocated = await MeasureAsync();
        Assert.True(allocated <= 1_180_000, $"Plain declaration trace allocated {allocated:N0} bytes.");

        async Task<long> MeasureAsync()
        {
            var evaluation = new Eval(script);
            var governor = new MemoryGovernor(8 * 1024 * 1024);
            using var owner = governor.CreateScope();
            evaluation.Memory.Budget = owner;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var pending = evaluation.GetNextStep();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.True(pending.IsCompletedSuccessfully);
            var write = Assert.IsType<WriteOperation>(await pending);
            Assert.Equal(FileDescriptor.StdErr, write.FileDescriptor);
            Assert.Equal(expected, Encoding.ASCII.GetString(write.Content.Span));
            write.SetResult(DescriptorWriteResult.Open);
            Assert.Null(await evaluation.GetNextStep());
            Assert.Equal(0, evaluation.LastExitCode);
            Assert.Equal(value, evaluation.Variables["item0"].ToUtf8String());
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return bytes;
        }
    }

    [Theory]
    [BothExecutionModes("declare")]
    [BothExecutionModes("local")]
    [BothExecutionModes("export")]
    [BothExecutionModes("readonly")]
    public async Task DeclarationTraceQuotesTildeInAssignmentPositions(bool prepared, string command)
    {
        const string setup = "generated='dynamic=left=~tail'\n";
        var body = "set -x\n" + command + " a='~first' b+='left:~tail' c='mid~tail'\n"
            + command + " \"$generated\" d='mid~/path' e='#value' f='earlier~:~later'\nset +x\n";
        var script = setup + (command == "local" ? "f() {\n" + body + "}\nf\n" : body);
        await using var host = new TestHost();

        Assert.Equal(0, await RunAsync(script, host, prepared));
        var commandTraces = host.StandardError.TextContent.Split('\n')
            .Where(line => line.StartsWith($"+ {command} ", StringComparison.Ordinal));
        Assert.Equal(
            [
                $"+ {command} 'a=~first' 'b+=left:~tail' c=mid~tail",
                $"+ {command} 'dynamic=left=~tail' d=mid~/path e=#value 'f=earlier~:~later'",
            ],
            commandTraces);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConditionalTraceKeepsOnlyTheNegationAuthoredOnItsPredicate(bool prepared)
    {
        const string script = """
            items=(value)
            i=0
            set -x
            [[ ! ( -v items[i++] ) ]]
            printf '<%s><%s>' "$?" "$i"
            [[ ! ( ! word ) ]]
            printf '<%s>' "$?"
            [[ ! word ]]
            printf '<%s>' "$?"
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("<1><1><0><1>", host.StandardOutput.TextContent);
        Assert.Equal("+ [[ -v items[i++] ]]\n+ printf '<%s><%s>' 1 1\n"
            + "+ [[ ! -n word ]]\n+ printf '<%s>' 0\n+ [[ ! -n word ]]\n+ printf '<%s>' 1\n",
            host.StandardError.TextContent);
    }

    [Theory]
    [BothExecutionModes("", "\"$@\"", "''", false)]
    [BothExecutionModes("''", "\"$@\"", "''", false)]
    [BothExecutionModes("'' ''", "\"$@\"", " ", true)]
    [BothExecutionModes("", "'prefix'\"$unset_name\"' suffix'", "prefix suffix", true)]
    public async Task ConditionalStringStatusMatchesTracedJoinedBytes(
        bool prepared, string positional, string operand, string spelling, bool nonempty)
    {
        foreach (var traced in new[] { false, true })
        {
            var script = $$"""
                set -- {{positional}}
                {{(traced ? "set -x" : "")}}
                [[ {{operand}} ]]
                printf '<%s>' "$?"
                [[ -n {{operand}} ]]
                printf '<%s>' "$?"
                [[ -z {{operand}} ]]
                printf '<%s>' "$?"
                """;
            await using var host = new TestHost();
            Assert.Equal(0, await RunAsync(script, host, prepared));
            var nonemptyStatus = nonempty ? 0 : 1;
            var emptyStatus = nonempty ? 1 : 0;
            Assert.Equal($"<{nonemptyStatus}><{nonemptyStatus}><{emptyStatus}>", host.StandardOutput.TextContent);
            Assert.Equal(traced
                ? $"+ [[ -n {spelling} ]]\n+ printf '<%s>' {nonemptyStatus}\n"
                    + $"+ [[ -n {spelling} ]]\n+ printf '<%s>' {nonemptyStatus}\n"
                    + $"+ [[ -z {spelling} ]]\n+ printf '<%s>' {emptyStatus}\n"
                : "", host.StandardError.TextContent);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegexTraceQuotesPunctuationAcrossExpansionAndBracketBoundaries(bool prepared)
    {
        const string script = """
            dot=.
            set -x
            [[ "$(printf once >>marks; printf 'a.b')" =~ ^a"$dot"b$ ]]
            printf '<%s>' "$?"
            [[ "+" =~ [a"+"] ]]
            printf '<%s>' "$?"
            [[ 7 =~ ['[:digit:]'] ]]
            printf '<%s>' "$?"
            [[ "a." =~ [[:alpha:]]"." ]]
            printf '<%s>' "$?"
            [[ "a" =~ [a"+" ]]
            printf '<%s>' "$?"
            [[ "a" =~ [[[[:alpha:]"+" ]]
            printf '<%s>' "$?"
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("once", host.ReadFile("/marks"));
        Assert.Equal("<0><0><0><0><2><2>", host.StandardOutput.TextContent);
        Assert.Equal("++ printf once\n++ printf a.b\n+ [[ a.b =~ ^a\\.b$ ]]\n+ printf '<%s>' 0\n"
            + "+ [[ + =~ [a+] ]]\n+ printf '<%s>' 0\n"
            + "+ [[ 7 =~ [[:digit:]] ]]\n+ printf '<%s>' 0\n"
            + "+ [[ a. =~ [[:alpha:]]\\. ]]\n+ printf '<%s>' 0\n"
            + "+ [[ a =~ [a\\+ ]]\n+ printf '<%s>' 2\n"
            + "+ [[ a =~ [[[[:alpha:]\\+ ]]\n+ printf '<%s>' 2\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegexTracePrefixFailurePreservesThePreviousCaptures(bool prepared)
    {
        const string script = """
            [[ first =~ (fir)(st) ]]
            dot=.
            PS4='${missing:?required} '
            trap 'printf "exit:%s:<%s><%s>\n" "$?" "${BASH_REMATCH[0]}" "${BASH_REMATCH[1]}"' EXIT
            set -ex
            [[ a.b =~ ^(a"$dot"b)$ ]]
            printf later
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(1, await RunAsync(script, host, prepared));
        Assert.Equal("exit:1:<first><fir>\n", host.StandardOutput.TextContent);
        Assert.Equal("line 6: missing: required\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedAttributeAssignmentsTraceOnceInsideBuiltinRedirections(bool prepared)
    {
        const string script = """
            readonly locked=kept
            set -x
            export name="$(printf once >>marks; printf 'two words')" 2>trace
            readonly name+=' extra'
            export locked=lost
            printf '<%s><%s><%s>' "$?" "$name" "$locked"
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("once", host.ReadFile("/marks"));
        Assert.Equal("+ name='two words'\n", host.ReadFile("/trace"));
        Assert.Equal("<1><two words extra><kept>", host.StandardOutput.TextContent);
        Assert.Equal("++ printf once\n++ printf 'two words'\n+ export 'name=two words'\n"
            + "+ readonly 'name+= extra'\n+ name+=' extra'\n+ export locked=lost\n+ locked=lost\n"
            + "line 5: locked: readonly variable\n+ printf '<%s><%s><%s>' 1 'two words extra' kept\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalAssignmentTraceLeavesTheExportValueUnchanged(bool prepared)
    {
        const string script = """
            count=0
            steps=(initial ready)
            value=old
            PS4='$((count+=1)) ${steps[count]:?finished} '
            trap 'printf "exit:<%s><%s>" "$value" "$count"' EXIT
            set -ex
            export value=new
            printf unreached
            """;

        await using var host = new TestHost();
        Assert.Equal(1, await RunAsync(script, host, prepared));
        Assert.Equal("exit:<old><2>", host.StandardOutput.TextContent);
        Assert.Equal("1 ready export value=new\nline 7: steps[count]: finished\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompoundDeclarationTracesExpandedOperandsBeforeApplyingThem(bool prepared)
    {
        const string script = """
            items=(old)
            i=0
            PS4='[${items[0]}:$i] '
            set -x
            declare -ai items=([i++]="$(printf once >>marks; printf '2+3')") 2>trace
            printf '<%s><%s>' "${items[0]}" "$i"
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("once", host.ReadFile("/marks"));
        Assert.Empty(host.ReadFile("/trace"));
        Assert.Equal("<5><1>", host.StandardOutput.TextContent);
        Assert.Equal("[[old:0] printf once\n[[old:0] printf 2+3\n[old:0] items=(['i++']='2+3')\n"
            + "[5:1] declare -ai items\n[5:1] printf '<%s><%s>' 5 1\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompoundTraceDistinguishesOmittedAndSuppliedAssociativeValues(bool prepared)
    {
        const string script = """
            set -x
            declare -A omitted=(key)
            declare -A supplied=(key '')
            printf '<%s><%s>' "${omitted[key]-missing}" "${supplied[key]-missing}"
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("<><>", host.StandardOutput.TextContent);
        Assert.Equal("+ omitted=('key')\n+ declare -A omitted\n+ supplied=('key' '')\n"
            + "+ declare -A supplied\n+ printf '<%s><%s>' '' ''\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompoundTraceKeepsRejectedAssociativeWordWithoutExpandingIt(bool prepared)
    {
        const string script = """
            set -x
            declare -A a=([key]=one "$(printf once >>seen; printf bare)" [end]=two)
            printf '<%s>' "${a[end]}"
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("<two>", host.StandardOutput.TextContent);
        Assert.False(await EndToEndHarness.FileExistsAsync(host, "/seen"));
        Assert.Equal("+ a=(['key']='one' '\"$(printf once >> seen; printf bare)\"' ['end']='two')\n"
            + "line 2: a: '\"$(printf once >> seen; printf bare)\"': must use subscript when assigning associative array\n"
            + "+ declare -A a\n+ printf '<%s>' two\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalCompoundTraceStopsBeforePublishingItems(bool prepared)
    {
        const string script = """
            count=0
            rows=(ready)
            a=(old)
            PS4='${rows[count++]:?stop} '
            trap 'printf "exit:<%s><%s>" "${a[0]}" "$count"' EXIT
            set -x
            set -e; declare -a a=(new); printf unreached
            """;

        await using var host = new TestHost();
        Assert.Equal(1, await RunAsync(script, host, prepared));
        Assert.Equal("exit:<old><2>", host.StandardOutput.TextContent);
        Assert.Equal("ready set -e\nline 7: rows[count++]: stop\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalCompoundTraceLeavesTheGlobalAssociativeBindingIntact(bool prepared)
    {
        const string script = """
            declare -A a=([key]=old)
            count=0
            rows=(ready)
            PS4='${rows[count++]:?stop} '
            trap 'declare -p a' EXIT
            f() {
                set -e
                set -x
                : before
                declare -g a=(new)
            }
            f
            """;

        await using var host = new TestHost();
        Assert.Equal(1, await RunAsync(script, host, prepared));
        Assert.Equal("declare -A a=([key]=\"old\" )\n", host.StandardOutput.TextContent);
        Assert.Equal("ready : before\nline 10: rows[count++]: stop\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePrefixUsesPriorStatusAndExpandsWithClosedStderr(bool prepared)
    {
        const string script = """
            f() { : child; }
            PS4='[$?]$(printf tick >>count; false) '
            set -x
            false
            printf '%s' "$?"
            { f; } 2>&-
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("1", host.StandardOutput.TextContent);
        Assert.Equal("tickticktickticktick", host.ReadFile("/count"));
        Assert.Equal("[0] false\n[1] printf %s 1\n[0] set +x\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraceDescriptorValidationAndUnsetRetainOtherHandles(bool prepared)
    {
        const string script = """
            exec 9>trace 8>&9
            BASH_XTRACEFD=9
            set -x
            : before 9>temporary
            BASH_XTRACEFD=6
            unset BASH_XTRACEFD
            printf alias >&8
            set +x
            : >&9
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(1, await RunAsync(script, host, prepared));
        Assert.Empty(host.ReadFile("/temporary"));
        Assert.Equal("+ : before\n+ BASH_XTRACEFD=6\n+ unset BASH_XTRACEFD\nalias", host.ReadFile("/trace"));
        Assert.Equal("line 5: BASH_XTRACEFD: 6: invalid value for trace file descriptor\n"
            + "+ printf alias\n+ set +x\nline 9: 9: Bad file descriptor\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadOnlyTraceSelectionKeepsThePreviousOutputHandle(bool prepared)
    {
        const string script = """
            exec 8>trace 9<input
            BASH_XTRACEFD=8
            set -x
            BASH_XTRACEFD=9
            : after
            set +x
            """;

        await using var host = new TestHost();
        host.AddFile("/input", "input");
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("line 4: BASH_XTRACEFD: 9: cannot open as FILE\n", host.StandardError.TextContent);
        Assert.Equal("+ BASH_XTRACEFD=9\n+ : after\n+ set +x\n", host.ReadFile("/trace"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraceRemapAndUnsetCloseOnlyUnreferencedHandlesInOrder(bool keepAlias)
    {
        var source = $$"""
            exec 8>/first 9</input
            BASH_XTRACEFD=8
            set -x
            : before
            exec 8>/trace{{(keepAlias ? " 7>&8" : "")}}
            : rebound
            BASH_XTRACEFD=9
            : rejected
            unset BASH_XTRACEFD
            : fallback
            set +x
            {{(keepAlias ? "printf alias >&7; exec 7>&-" : "")}}
            exec 9<&-
            """;
        var state = new Eval(Parser.Parse(source));
        using var owner = new MemoryGovernor(256 * 1024).CreateScope();
        state.Memory.Budget = owner;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = new FileDescriptor(81);
        var input = new FileDescriptor(91);
        var trace = new FileDescriptor(82);

        await OpenAsync("/first", FileOpenMode.WriteTruncate, first);
        await OpenAsync("/input", FileOpenMode.Read, input);
        await WriteAsync(first, "+ : before\n");
        await WriteAsync(first, "+ exec\n");
        await OpenAsync("/trace", FileOpenMode.WriteTruncate, trace);
        await CloseAsync(first);
        await WriteAsync(trace, "+ : rebound\n");
        await WriteAsync(trace, "+ BASH_XTRACEFD=9\n");
        await WriteAsync(FileDescriptor.StdErr, "line 7: BASH_XTRACEFD: 9: cannot open as FILE\n");
        await WriteAsync(trace, "+ : rejected\n");
        await WriteAsync(trace, "+ unset BASH_XTRACEFD\n");
        if (!keepAlias) await CloseAsync(trace);
        await WriteAsync(FileDescriptor.StdErr, "+ : fallback\n");
        await WriteAsync(FileDescriptor.StdErr, "+ set +x\n");
        if (keepAlias)
        {
            await WriteAsync(trace, "alias");
            await CloseAsync(trace);
        }
        await CloseAsync(input);
        Assert.Null(await state.GetNextStep(deadline.Token));
        Assert.Equal(0, state.LastExitCode);
        Assert.Empty(state.GetDescriptorsForCleanup());

        async Task OpenAsync(string path, FileOpenMode mode, FileDescriptor descriptor)
        {
            var open = Assert.IsType<OpenFileOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(path, open.Path.Path);
            Assert.Equal(mode, open.Mode);
            open.SetResult(FileOpenResult.Opened(descriptor, readSize: null));
        }

        async Task WriteAsync(FileDescriptor descriptor, string expected)
        {
            var write = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(descriptor, write.FileDescriptor);
            Assert.Equal(Encoding.UTF8.GetBytes(expected), write.Content.ToArray());
            write.SetResult(DescriptorWriteResult.Open);
        }

        async Task CloseAsync(FileDescriptor descriptor)
        {
            var close = Assert.IsType<CloseDescriptorOperation>(await state.GetNextStep(deadline.Token));
            Assert.Equal(descriptor, close.Descriptor);
            close.SetResult(null);
        }
    }

    [Theory]
    [BothExecutionModes("8 ", false)]
    [BothExecutionModes("8\t", false)]
    [BothExecutionModes(" 8 ", false)]
    [BothExecutionModes("8 ", true)]
    [BothExecutionModes("8\t", true)]
    [BothExecutionModes(" 8 ", true)]
    public async Task TraceDescriptorSelectionRequiresTheDecimalToEndAtTheLastByte(bool prepared, string value, bool prefix)
    {
        var script = "exec 9>&1 8>&2\nBASH_XTRACEFD=9\nset -x\nBASH_XTRACEFD='" + value + "'"
            + (prefix ? " " : "\n") + ": reached\n: after\nset +x\n";

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("+ BASH_XTRACEFD='" + value + "'\n+ : reached\n+ : after\n+ set +x\n", host.StandardOutput.TextContent);
        Assert.Equal("line 4: BASH_XTRACEFD: " + value + ": invalid value for trace file descriptor\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes]
    public async Task TraceDescriptorPrefixRetiresInALaterCaptureAndAfterTheCall(bool prepared)
    {
        const string script = """
            exec 9>&1 8>&2
            BASH_XTRACEFD=9
            PS4='+[${BASH_XTRACEFD-unset}] '
            f() { : inside; }
            set -x
            BASH_XTRACEFD=8 value=$(: first; : second; printf argument) f
            : after
            set +x
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("++[9] : second\n++[9] printf argument\n+[9] : after\n+[9] set +x\n",
            host.StandardOutput.TextContent);
        Assert.Equal("+[8] BASH_XTRACEFD=8\n++[8] : first\n+[8] value=argument\n+[9] f\n+[8] : inside\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes]
    public async Task EmptyCallerTraceBindingClosesThePrefixMappingButKeepsItsAlias(bool prepared)
    {
        const string script = """
            exec 8>trace 7>&8
            BASH_XTRACEFD=
            f() { : inside; return 3; }
            set -x
            BASH_XTRACEFD=8 f
            status=$?
            set +x
            if { : >&8; } 2>/dev/null; then printf open; else printf closed; fi
            printf alias >&7
            printf '<%s>' "$status"
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("closed<3>", host.StandardOutput.TextContent);
        Assert.Equal("+ status=3\n+ set +x\n", host.StandardError.TextContent);
        Assert.Equal("+ BASH_XTRACEFD=8\n+ f\n+ : inside\n+ return 3\nalias", host.ReadFile("/trace"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes]
    public async Task FailedRedirectionRestoresTheCallerTraceDestination(bool prepared)
    {
        const string script = """
            exec 9>&1 8>&2
            BASH_XTRACEFD=9
            f() { : forbidden; }
            set -x
            BASH_XTRACEFD=8 f 8>&6
            status=$?
            set +x
            printf '<%s>' "$status"
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("+ status=1\n+ set +x\n<1>", host.StandardOutput.TextContent);
        Assert.Equal("+ BASH_XTRACEFD=8\n+ f\nline 5: 6: Bad file descriptor\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("unset BASH_XTRACEFD", 2, "6", "open")]
    [BothExecutionModes("unset alias", 1, "6", "open")]
    [BothExecutionModes("unset BASH_XTRACEFD BASH_XTRACEFD", 2, "unset", "closed")]
    public async Task UnsetReportsTheExposedTraceBindingBeforeTheNextOperandOrCommand(
        bool prepared, string unset, int diagnostics, string binding, string descriptor)
    {
        var script = """
            exec 9>&1 8>&2
            BASH_XTRACEFD=9
            BASH_XTRACEFD=6
            declare -n alias=BASH_XTRACEFD
            g() {
              unset token
              action
              : inside
            }
            f() { g; }
            set -x
            token=temporary BASH_XTRACEFD=8 f
            : after
            set +x
            printf '<%s>' "${BASH_XTRACEFD-unset}"
            if { : >&8; } 2>/dev/null; then printf open; else printf closed; fi
            """.Replace("action", unset, StringComparison.Ordinal);

        const string warning = "BASH_XTRACEFD: 6: invalid value for trace file descriptor\n";
        var restoredWarning = "main: line 7: " + warning;
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("+ token=temporary\n<" + binding + ">" + descriptor, host.StandardOutput.TextContent);
        Assert.Equal("line 3: " + warning + "+ BASH_XTRACEFD=8\n+ f\n+ g\n+ unset token\n+ " + unset + "\n"
            + restoredWarning + (diagnostics == 2 ? restoredWarning : "") + "+ : inside\n+ : after\n+ set +x\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes]
    public async Task UnsetWritesBothTraceSelectionDiagnosticsToTheNamedFunctionsRedirect(bool prepared)
    {
        const string script = """
            exec 9>&1 8>&2
            BASH_XTRACEFD=9
            BASH_XTRACEFD=6
            source ./body
            set -x
            BASH_XTRACEFD=8 f
            : after
            set +x
            """;
        const string body = "f() {\n  unset BASH_XTRACEFD 2>diagnostics\n  : inside\n}\n";
        const string warning = "BASH_XTRACEFD: 6: invalid value for trace file descriptor\n";
        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        host.AddFile("/body", body);
        Assert.Equal(0, await RunAsync(script, host, prepared));
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal("line 3: " + warning + "+ BASH_XTRACEFD=8\n+ f\n+ unset BASH_XTRACEFD\n+ : inside\n+ : after\n+ set +x\n",
            host.StandardError.TextContent);
        Assert.Equal("./body: line 2: " + warning + "./body: line 2: " + warning, host.ReadFile("/diagnostics"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes(":", 0, "BASH_XTRACEFD: 6: invalid value for trace file descriptor")]
    [BothExecutionModes("readonly BASH_XTRACEFD", 1, "unset: BASH_XTRACEFD: cannot unset: readonly variable")]
    public async Task UnsetNamerefOnlyChecksTheScalarTraceBindingWithoutRemovingIt(
        bool prepared, string setup, int status, string diagnostic)
    {
        var script = """
            exec 9>&1
            BASH_XTRACEFD=9
            BASH_XTRACEFD=6
            setup
            set -x
            unset -n BASH_XTRACEFD
            status=$?
            : after
            set +x
            printf '<%s:%s>' "$status" "$BASH_XTRACEFD"
            """.Replace("setup", setup, StringComparison.Ordinal);

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal($"+ unset -n BASH_XTRACEFD\n+ status={status}\n+ : after\n+ set +x\n<{status}:6>",
            host.StandardOutput.TextContent);
        Assert.Equal("line 3: BASH_XTRACEFD: 6: invalid value for trace file descriptor\nline 6: " + diagnostic + "\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TraceRecordsReachedStructuredOperandsInOrder(bool prepared)
    {
        const string script = """
            set -x
            list=("$(printf x)" "two words")
            for item in "${list[@]}"; do
                case "$item" in
                    x) ((n=1));;
                    *) [[ "$item" == "two "* || -n "$(printf skipped >unreached)" ]];;
                esac
            done
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.False(host.FileExists("/unreached"));
        Assert.Equal("+ list=(\"$(printf x)\" \"two words\")\n++ printf x\n"
            + "+ for item in \"${list[@]}\"\n+ case \"$item\" in\n+ (( n=1 ))\n"
            + "+ for item in \"${list[@]}\"\n+ case \"$item\" in\n+ [[ two words == \\t\\w\\o\\ * ]]\n+ set +x\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForTraceKeepsAuthoredItemsAndReevaluatesThePrefix(bool prepared)
    {
        const string script = """
            PS4='+$((n+=1)) '
            n=0
            set -x
            for item in "two words" $(printf c) before''; do
                : "$item"
            done
            set +x
            printf '%s' "$n"
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("7", host.StandardOutput.TextContent);
        Assert.Equal("++1 printf c\n"
            + "+1 for item in \"two words\" $(printf c) before''\n+2 : 'two words'\n"
            + "+3 for item in \"two words\" $(printf c) before''\n+4 : c\n"
            + "+5 for item in \"two words\" $(printf c) before''\n+6 : before\n+7 set +x\n",
            host.StandardError.TextContent);
    }

    [Theory]
    [BothExecutionModes]
    public async Task DirectAssignmentTracesBeforePublishingOrRejectingTheValue(bool prepared)
    {
        const string script = """
            value=old
            readonly fixed=kept
            PS4='[$value] '
            set -x
            value=new
            fixed=discard
            : reached
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("[old] value=new\n[new] fixed=discard\nline 6: fixed: readonly variable\n"
            + "[new] : reached\n[new] set +x\n", host.StandardError.TextContent);
    }

    [Theory]
    [BothExecutionModes]
    public async Task ReopeningAClosedTraceDescriptorLeavesTracingOnStderr(bool prepared)
    {
        const string script = """
            exec 9>first
            BASH_XTRACEFD=9
            set -x
            exec 9>&-
            exec 9>next
            : reached
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("+ exec\n", host.ReadFile("/first"));
        Assert.Empty(host.ReadFile("/next"));
        Assert.Equal("+ exec\n+ : reached\n+ set +x\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePromptDecodesOctalBeforeExpandingAndKeepsAuthoredQuotes(bool prepared)
    {
        const string script = """
            value=seen
            PS4='"\044value"|\134$value|\000\001\177|\777\400|\1 \07 \08 \x41 '
            set -x
            : values
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal<byte>(
            [.. "\"seen\"|$value|"u8, 1, 127, (byte)'|', 255, .. "|\\1 \\07 \\08 \\x41 : values\n"u8],
            host.StandardError.Content.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePromptDecodesShortOctalAtThePrefixEnd(bool prepared)
    {
        const string script = """
            PS4='short\12'
            set -x
            : decoded
            set +x
            shopt -u promptvars
            PS4='\0'
            set -x
            : empty
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("short\n: decoded\nshort\nset +x\n: empty\n", host.StandardError.TextContent);
        Assert.Empty(host.StandardOutput.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePromptExpandsAnAuthoredParameterBeforeItsFirstEscape(bool prepared)
    {
        var head = new string('a', 513);
        var middle = new string('b', 513);
        var script = $$"""
            value=seen
            PS4='{{head}}$value:{{middle}}\101\[\] '
            set -x
            : enabled
            shopt -u promptvars
            : disabled
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        var expanded = $"{head}seen:{middle}A ";
        Assert.Equal(expanded + ": enabled\n" + expanded + "shopt -u promptvars\n"
            + $"{head}$value:{middle}A : disabled\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePromptNumbersFileReaderUnitsAndSharesTheNumberWithNestedReaders(bool prepared)
    {
        const string script = """
            # This line has no command.
            PS4='[\#] '
            set -x

            : first; : second
            f() { : function; eval ': loaded'; }
            f
            value=$(: captured; printf data)
            bash -c 'PS4="[\#] "; set -x; : command
            : second-command'
            : after
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("[3] : first\n[3] : second\n[5] f\n[5] : function\n[5] eval ': loaded'\n[[5] : loaded\n"
            + "[[6] : captured\n[[6] printf data\n[6] value=data\n"
            + "[7] bash -c 'PS4=\"[\\#] \"; set -x; : command\n: second-command'\n"
            + "[0] : command\n[0] : second-command\n[8] : after\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePromptRendersHostedNamesAndDirectoriesAsLiteralBytes(bool prepared)
    {
        const string script = """
            bash ./child
            bash -c 'PS4="\s "; set -x; : command' 'path/$display'
            """;
        const string child = """
            HOME=/virtual
            PWD='/virtual/$value'
            value=expanded
            PS4='[\s:\w:\W] '
            set -x
            : file
            BASH_ARGV0=$'prefix/new\001'
            : renamed
            """;

        await using var host = new TestHost();
        host.AddFile("/child", child);
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("[bash:~/$value:$value] : file\n[bash:~/$value:$value] BASH_ARGV0=$'prefix/new\\001'\n"
            + "[new^A:~/$value:$value] : renamed\n$display : command\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePromptUsesTheEvaluationTimestampAndProtectsDateLiterals(bool prepared)
    {
        const string script = """
            value=expanded
            PS4='[\d|\t|\T|\@|\A|\D{%Y/%m/%d %z $value}|\D{}] '
            set -x
            : time
            """;
        var options = EvaluationOptions.Default with
        {
            Timestamp = new DateTimeOffset(2024, 2, 29, 16, 5, 6, TimeSpan.FromMinutes(90))
        };
        await using var host = new TestHost();
        using var memory = host.MemoryBudget.CreateScope();
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(script), options: options), host, memory, CancellationToken.None)
            : await BashScript.RunAsync(host, script, options, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("[Thu Feb 29|16:05:06|04:05:06|04:05 PM|16:05|2024/02/29 +0130 $value|16:05:06] : time\n",
            host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PromptDatePreservesQuotedBytesAtTheRenderingLimit(bool prepared, bool promptVariables)
    {
        var dollars = new string('$', 127);
        var atLimit = "\\D{" + dollars + "}";
        var overLimit = "\\D{" + dollars + "$}";
        var setting = promptVariables ? "" : "shopt -u promptvars\n";
        var script = setting + $$"""
            value=expanded
            p='[{{atLimit}}|{{overLimit}}|\D{%n%t`"\$value'$'\377''}|$value]'
            printf '%s\n' "${p@P}"
            PS4="$p "
            set -x
            : reached
            """;
        var expectedValue = promptVariables ? "expanded" : "$value";
        var expected = $"[{dollars}||\n\t`\"\\$value\u00ff|{expectedValue}]";
        var memory = new MemoryGovernor(1024 * 1024);
        await using var host = new TestHost { MemoryBudget = memory };

        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal(Encoding.Latin1.GetBytes(expected + "\n"), host.StandardOutput.Content.ToArray());
        Assert.Equal(Encoding.Latin1.GetBytes(expected + " : reached\n"), host.StandardError.Content.ToArray());
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes]
    public async Task TracePromptTrimsDirectoriesAfterHomeAbbreviation(bool prepared)
    {
        const string script = """
            PWD=/grand/parent/a/b
            HOME=/grand
            PROMPT_DIRTRIM=1
            PS4='[\w:\W] '
            set -x
            : abbreviated
            HOME=/elsewhere
            : absolute
            PROMPT_DIRTRIM=2
            : two
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("[~/.../b:b] : abbreviated\n[~/.../b:b] HOME=/elsewhere\n"
            + "[.../b:b] : absolute\n[.../b:b] PROMPT_DIRTRIM=2\n[.../a/b:b] : two\n",
            host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PromptDirectoryPreservesLongLiteralTextAndExpansionBoundaries(bool prepared, bool promptVariables)
    {
        var directory = "/virtual/" + new string('a', 4096);
        const string suffix = "/$value/`/\"/\\last";
        var setting = promptVariables ? "" : "shopt -u promptvars\n";
        var script = setting + $$"""
            value=expanded
            HOME=/elsewhere
            PWD='{{directory}}'
            p='[\w:$value]'
            printf '%s\n' "${p@P}"
            PWD='{{directory}}{{suffix}}'
            PS4='[\w:$value] '
            set -x
            : reached
            """;
        var expectedValue = promptVariables ? "expanded" : "$value";
        var memory = new MemoryGovernor(1024 * 1024);
        await using var host = new TestHost { MemoryBudget = memory };

        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal($"[{directory}:{expectedValue}]\n", host.StandardOutput.TextContent);
        Assert.Equal($"[{directory}{suffix}:{expectedValue}] : reached\n", host.StandardError.TextContent);
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PromptDirectoryResumesAfterSpecialBytesUntilTheMetaTerminator(bool prepared, bool promptVariables)
    {
        var setting = promptVariables ? "" : "shopt -u promptvars\n";
        var script = setting + """
            value=expanded
            HOME=/elsewhere
            PWD=$'/virtual/ab\034$value\001cd\t\t\177ef\200unreached'
            p='[\w:$value]'
            printf '%s' "${p@P}"
            """;
        var memory = new MemoryGovernor(1024 * 1024);
        await using var host = new TestHost { MemoryBudget = memory };

        Assert.Equal(0, await RunAsync(script, host, prepared));
        var expectedValue = promptVariables ? "expanded" : "$value";
        Assert.Equal($"[/virtual/ab^\\$value^Acd\t\t^?efM-:{expectedValue}]", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, memory.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes(false, "[$value|$$value|$$] ")]
    [BothExecutionModes(true, "[$value|$expanded|$$] ")]
    public async Task TraceDecodesTheDollarIndicator(bool prepared, bool promptVariables, string prefix)
    {
        var setting = promptVariables ? "" : "shopt -u promptvars\n";
        var script = setting + """
            value=expanded
            PS4='[\$value|\$$value|\$\$] '
            set -x
            : reached
            set +x
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal(prefix + ": reached\n" + prefix + "set +x\n", host.StandardError.TextContent);
        Assert.Empty(host.StandardOutput.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromptVariablesToggleKeepsEscapeDecodingAndSkipsExpansionEffects(bool prepared)
    {
        const string script = """
            value=seen
            shopt -p promptvars
            ( shopt -u promptvars; shopt -p promptvars )
            shopt -p promptvars
            f() { local -; shopt -u promptvars; }
            f
            shopt -p promptvars
            case :$BASHOPTS: in *:promptvars:*) printf 'unexpected\n';; *) printf 'disabled\n';; esac
            shopt -s promptvars
            case :$BASHOPTS: in *:promptvars:*) printf 'enabled\n';; esac
            PS4='[\134$val:\101:$value:$(printf tick >>marks; printf captured):$((1+2))] '
            set -x
            shopt -u promptvars
            : disabled
            shopt -s promptvars
            : enabled
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("shopt -s promptvars\nshopt -u promptvars\nshopt -s promptvars\nshopt -u promptvars\n"
            + "disabled\nenabled\n", host.StandardOutput.TextContent);
        const string decoded = "[\\$val:A:$value:$(printf tick >>marks; printf captured):$((1+2))] ";
        Assert.Equal("[$val:A:seen:captured:3] shopt -u promptvars\n" + decoded + ": disabled\n"
            + decoded + "shopt -s promptvars\n[$val:A:seen:captured:3] : enabled\n", host.StandardError.TextContent);
        Assert.Equal("ticktick", host.ReadFile("/marks"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedPromptVariablesOptionControlsExpansion(bool prepared)
    {
        const string script = """
            bash +O promptvars -c 'value=seen; PS4="[\101:\$value] "; set -x; : disabled'
            bash -O promptvars -c 'value=seen; PS4="[\101:\$value] "; set -x; : enabled'
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("[A:$value] : disabled\n[A:seen] : enabled\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePromptProtectsBackslashesFromCaretRendering(bool prepared)
    {
        const string script = """
            value=expanded
            BASH_ARGV0=$'prefix/name\034$value'
            PWD=$'/path/place\034'
            PS4='[\s|\w$value|\W$value] '
            set -x
            : reached
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("[name^\\$value|/path/place^\\expanded|place^\\expanded] : reached\n",
            host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePromptArithmeticFailureKeepsDecodedBytesAndEarlierEffects(bool prepared)
    {
        const string script = """
            BASH_ARGV0='path/$display'
            PS4='[\101:\s:$(printf once >>marks; printf before):$((1 / 0)):$(printf late >unreached)] '
            set -ex
            printf reached
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("reached", host.StandardOutput.TextContent);
        Assert.Equal("line 4: 1 / 0: division by 0 (error token is \"0\")\n"
            + "[A:\\$display:$(printf once >>marks; printf before):$((1 / 0)):$(printf late >unreached)] printf reached\n",
            host.StandardError.TextContent);
        Assert.Equal("once", host.ReadFile("/marks"));
        Assert.False(host.FileExists("/unreached"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePromptReportsUnclosedParameterAgainstTheDecodedPrefix(bool prepared)
    {
        const string script = """
            value=seen
            PS4='[\101:$value:${missing:-fallback'
            set -x
            : reached
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("line 4: [A:$value:${missing:-fallback: bad substitution\n[A:$value:${missing:-fallback: reached\n",
            host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracePromptNounsetFailurePreservesTheCommandAndItsStatus(bool prepared)
    {
        const string script = """
            PS4='[$missing] '
            set -ux
            false
            printf '%s\n' "$?"
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("1\n", host.StandardOutput.TextContent);
        Assert.Equal("line 3: missing: unbound variable\n[$missing] false\n"
            + "line 4: missing: unbound variable\n[$missing] printf '%s\\n' 1\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false, "$((9 / 0))", "-x", "7/7 0")]
    [InlineData(true, "$((9 / 0))", "-x", "7/7 0")]
    [InlineData(false, "${missing:?required}", "-x", "7/1")]
    [InlineData(true, "${missing:?required}", "-x", "7/1")]
    [InlineData(false, "$missing", "-ux", "7/1")]
    [InlineData(true, "$missing", "-ux", "7/1")]
    [InlineData(false, "${#missing[@]}", "-ux", "7/1")]
    [InlineData(true, "${#missing[@]}", "-ux", "7/1")]
    [InlineData(false, "${missing:-fallback", "-x", "7/1")]
    [InlineData(true, "${missing:-fallback", "-x", "7/1")]
    [InlineData(false, "${value@Z}", "-x", "7/1")]
    [InlineData(true, "${value@Z}", "-x", "7/1")]
    public async Task CaseSubjectReadsThePipelineStatusLeftByTracePrefixExpansion(
        bool prepared, string prefix, string flags, string expected)
    {
        var script = $$"""
            value=present
            PS4='[{{prefix}}] '
            set {{flags}}
            (exit 7) | :
            case "$?/${PIPESTATUS[*]}" in
                '7/7 0') printf '7/7 0';;
                '7/1') printf '7/1';;
                *) printf unexpected;;
            esac
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, "$((9 / 0))", "0 0")]
    [InlineData(true, "$((9 / 0))", "0 0")]
    [InlineData(false, "${missing:?required}", "1")]
    [InlineData(true, "${missing:?required}", "1")]
    public async Task ConditionalRightOperandReadsTracePipelineStatusWithStderrClosed(
        bool prepared, string prefix, string expected)
    {
        var script = $$"""
            PS4='[{{prefix}}] '
            exec 2>&-
            set -x
            : | :
            if [[ -n left && "${PIPESTATUS[*]}/$?" == '{{expected}}/0' ]]; then
                printf reached
            fi
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("reached", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData(false, ": >unreached")]
    [InlineData(true, ": >unreached")]
    [InlineData(false, "item=command")]
    [InlineData(true, "item=command")]
    [InlineData(false, "items=(command \"$(printf later >unreached)\")")]
    [InlineData(true, "items=(command \"$(printf later >unreached)\")")]
    [InlineData(false, "first=first second=$(printf later >unreached) :")]
    [InlineData(true, "first=first second=$(printf later >unreached) :")]
    [InlineData(false, "(( item=7 ))")]
    [InlineData(true, "(( item=7 ))")]
    [InlineData(false, "case \"$(printf subject >unreached; printf item)\" in item) printf command;; esac")]
    [InlineData(true, "case \"$(printf subject >unreached; printf item)\" in item) printf command;; esac")]
    [InlineData(false, "for item in one; do printf command; done")]
    [InlineData(true, "for item in one; do printf command; done")]
    [InlineData(false, "[[ -n first && -n \"$(printf later >unreached; printf yes)\" ]] || printf alternative")]
    [InlineData(true, "[[ -n first && -n \"$(printf later >unreached; printf yes)\" ]] || printf alternative")]
    public async Task TerminalTracePrefixStopsTheReachedCommandBeforeItsNextEffect(bool prepared, string command)
    {
        var script = $$"""
            trap 'printf "exit:%s:%s:%s\n" "$?" "${item-unset}" "${items[0]-unset}"' EXIT
            PS4='[${missing:?required}] '
            set -ex
            {{command}}
            printf later
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(1, await RunAsync(script, host, prepared));
        Assert.Equal("exit:1:unset:unset\n", host.StandardOutput.TextContent);
        Assert.Equal("line 4: missing: required\n", host.StandardError.TextContent);
        Assert.False(host.FileExists("/unreached"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, "${value:=set}", "-x", 2, "value: readonly variable")]
    [InlineData(true, "${value:=set}", "-x", 2, "value: readonly variable")]
    [InlineData(false, "$missing", "-eux", 1, "missing: unbound variable")]
    [InlineData(true, "$missing", "-eux", 1, "missing: unbound variable")]
    [InlineData(false, "$((missing))", "-ux", 1, "missing: unbound variable")]
    [InlineData(true, "$((missing))", "-ux", 1, "missing: unbound variable")]
    [InlineData(false, "$((${missing:?required}+1))", "-x", 1, "missing: required")]
    [InlineData(true, "$((${missing:?required}+1))", "-x", 1, "missing: required")]
    public async Task TerminalTracePrefixChoosesTheExpansionStatus(
        bool prepared, string prefix, string flags, int status, string diagnostic)
    {
        var script = $$"""
            readonly value=
            PS4='[{{prefix}}] '
            set {{flags}}
            : || printf alternative
            printf later
            """;

        await using var host = new TestHost();
        Assert.Equal(status, await RunAsync(script, host, prepared));
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal($"line 4: {diagnostic}\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArithmeticFailureInsideATestedTraceOperandDiscardsTheUnit(bool prepared)
    {
        const string script = """
            PS4='[${missing:-$((1/0))}] '
            set -ex
            : || printf alternative; printf same
            printf 'later:%s/%s' "$?" "${PIPESTATUS[*]}"
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("later:1/1", host.StandardOutput.TextContent);
        Assert.Equal("line 3: 1/0: division by 0 (error token is \"0\")\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalTracePrefixRunsExitWithActiveBindingsAndDescriptors(bool prepared)
    {
        const string script = """
            TIMEFORMAT=timed
            trap 'printf "exit:%s:%s\n" "$?" "$inside"; PS4="safe "; set -x; printf resumed; exit 7' EXIT
            f() { local -; local inside=body; PS4='[${missing:?required}] '; set -ex; : abort; }
            time f >out 2>diagnostic
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(7, await RunAsync(script, host, prepared));
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal("exit:1:body\nresumed", host.ReadFile("/out"));
        Assert.Equal("line 3: missing: required\nssafe printf resumed\nssafe exit 7\n", host.ReadFile("/diagnostic"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, "\\n", true)]
    [InlineData(true, "\\n", true)]
    [InlineData(false, "; ", false)]
    [InlineData(true, "; ", false)]
    public async Task RecoveredTraceCaptureExecutesOnlyEarlierCompleteUnits(bool prepared, string separator, bool completedUnit)
    {
        var script = $$"""
            PS4='[$(printf once >>marks; printf body{{separator}}if)] '
            set -x
            : reached
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        var line = completedUnit ? "if)] " : "printf once >>marks; printf body; if)] ";
        var first = completedUnit ? 5 : 4;
        Assert.Equal($"command substitution: line {first}: syntax error near unexpected token `)'\n"
            + $"command substitution: line {first}: `{line}'\n"
            + $"command substitution: line {first - 1}: syntax error near unexpected token `)'\n"
            + $"command substitution: line {first - 1}: `{line[..^1]}'\n"
            + (completedUnit ? "[body: reached\n" : "[: reached\n"), host.StandardError.TextContent);
        if (completedUnit)
            Assert.Equal("once", host.ReadFile("/marks"));
        else
            Assert.False(host.FileExists("/marks"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, "printf once >unreached\\nif", "-ex", "")]
    [InlineData(true, "printf once >unreached\\nif", "-ex", "")]
    [InlineData(false, "printf $(if)", "-x", "command substitution: line 5: `printf $(if))] '\n")]
    [InlineData(true, "printf $(if)", "-x", "command substitution: line 5: `printf $(if))] '\n")]
    public async Task FatalTraceCaptureSyntaxRunsExitWithoutExecutingItsPayload(
        bool prepared, string payload, string flags, string detail)
    {
        var script = $$"""
            trap 'printf "exit:%s\n" "$?"' EXIT
            PS4='[$({{payload}})] '
            set {{flags}}
            : || printf alternative
            """;

        await using var host = new TestHost();
        Assert.Equal(2, await RunAsync(script, host, prepared));
        Assert.Equal("exit:2\n", host.StandardOutput.TextContent);
        Assert.Equal($"command substitution: line {(detail.Length == 0 ? 6 : 5)}: syntax error near unexpected token `)'\n"
            + detail, host.StandardError.TextContent);
        Assert.False(host.FileExists("/unreached"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedTraceCaptureInParameterOperandKeepsDecodedPrefix(bool prepared)
    {
        const string script = """
            PS4='[${missing:-$(if)}] '
            set -x
            : reached
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("command substitution: line 4: syntax error near unexpected token `)'\n"
            + "command substitution: line 4: `if)}] '\n"
            + "line 3: [${missing:-$(if)}] : bad substitution\n"
            + "[${missing:-$(if)}] : reached\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false, "printf data", "-x", "command substitution: line 5: unexpected EOF while looking for matching `)'\n[dat: reached\n")]
    [InlineData(true, "printf data", "-x", "command substitution: line 5: unexpected EOF while looking for matching `)'\n[dat: reached\n")]
    [InlineData(false, "", "-ex", "[: reached\n")]
    [InlineData(true, "", "-ex", "[: reached\n")]
    public async Task EndOfInputInTraceCaptureUsesReachedSpelling(bool prepared, string payload, string flags, string trace)
    {
        var script = $$"""
            PS4='[$({{payload}}'
            set {{flags}}
            : reached
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal(trace, host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false, "`", "")]
    [InlineData(true, "`", "")]
    [InlineData(false, "\\140", "")]
    [InlineData(true, "\\140", "")]
    [InlineData(false, "`printf body``", "body")]
    [InlineData(true, "`printf body``", "body")]
    public async Task FinalTraceBacktickIsLiteralAfterDecoding(bool prepared, string suffix, string captured)
    {
        var script = $$"""
            value=seen
            PS4='$value:[{{suffix}}'
            set -ex
            : reached
            """;

        await using var host = new TestHost();
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal($"seen:[{captured}`: reached\n", host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalTraceBacktickRetainsEarlierCaptureEffects(bool prepared)
    {
        const string script = """
            PS4='[$(printf once >>marks; printf body)`'
            set -x
            : reached
            """;

        var governor = new MemoryGovernor(256 * 1024);
        await using var host = new TestHost { MemoryBudget = governor };
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal("[body`: reached\n", host.StandardError.TextContent);
        Assert.Equal("once", host.ReadFile("/marks"));
        Assert.Equal(0, host.OpenFileCount);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false, "$value:[$((4+2", 0, "seen:[: reached\n")]
    [InlineData(true, "$value:[$((4+2", 0, "seen:[: reached\n")]
    [InlineData(false, "$value:[$[4+2", 0, "seen:[$value:[$[4+2: reached\n")]
    [InlineData(true, "$value:[$[4+2", 0, "seen:[$value:[$[4+2: reached\n")]
    [InlineData(false, "[${missing:-$((4+2}", 1, "line 4: [${missing:-$((4+2}: bad substitution\n")]
    [InlineData(true, "[${missing:-$((4+2}", 1, "line 4: [${missing:-$((4+2}: bad substitution\n")]
    public async Task UnclosedTraceArithmeticUsesTheReachedPromptForm(bool prepared, string prefix, int status, string trace)
    {
        var script = $$"""
            value=seen
            PS4='{{prefix}}'
            set -ex
            : reached
            """;

        await using var host = new TestHost();
        Assert.Equal(status, await RunAsync(script, host, prepared));
        Assert.Equal(trace, host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(false, "", 5)]
    [InlineData(true, "", 5)]
    [InlineData(false, ":\\n", 6)]
    [InlineData(true, ":\\n", 6)]
    public async Task RecoveredTraceCaptureReadsItsTerminalInput(bool prepared, string earlierUnit, int line)
    {
        var script = $$"""
            PS4='[$({{earlierUnit}}<input '
            set -x
            : reached
            """;

        await using var host = new TestHost();
        host.AddFile("/input", "data\n");
        Assert.Equal(0, await RunAsync(script, host, prepared));
        Assert.Equal($"command substitution: line {line}: unexpected EOF while looking for matching `)'\n[data: reached\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedRecoveredInputCaptureStopsDuringCallerLookahead(bool prepared)
    {
        const string script = """
            PS4='[$(<input\nif)] '
            set -x
            : reached
            """;

        await using var host = new TestHost();
        host.AddFile("/input", "data\n");
        Assert.Equal(1, await RunAsync(script, host, prepared));
        Assert.Equal("command substitution: line 5: syntax error near unexpected token `)'\n"
            + "command substitution: line 5: `if)] '\n"
            + "command substitution: line 5: syntax error near unexpected token `)'\n"
            + "command substitution: line 5: `if)]'\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    private static async Task<int> RunAsync(string script, TestHost host, bool prepared)
    {
        if (!prepared)
            return (await host.RunAsync(script, CancellationToken.None)).ExitCode;
        using var memory = host.MemoryBudget.CreateScope();
        return (await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, memory, CancellationToken.None)).ExitCode;
    }
}
