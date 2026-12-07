using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests.EndToEnd;

public sealed class EvaluationHelpTestsEndToEnd
{
    private const string TypeDocumentation = "type: type [-aftpP] [--] [name ...]\n"
        + "    Describe how names resolve. -a lists all matching shell definitions and the host result."
        + " -t prints the kind. -p prints the path of an external command."
        + " -P forces host lookup. -f skips shell functions.\n";

    [Theory]
    [InlineData("type --help")]
    [InlineData("command type -ftP --help -z")]
    public async Task TypeHelpPrintsTheSynopsisAtTheReachedOption(string source)
    {
        var result = await EvaluationTestHelper.RunAsync(source);

        Assert.Equal(TypeDocumentation, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(2, result.ExitCode);
    }

    [Theory]
    [InlineData(">documentation")]
    [InlineData("1>&-")]
    public async Task TypeHelpPreservesOperandEffectsAndTheSelectedOutput(string redirection)
    {
        await using var host = new TestHost();
        var result = await host.RunAsync($"""
            builtin type $omitted --help "$(printf reached >effect; printf missing)" {redirection}
            printf '<%s:%s>' "$?" "$_"
            """, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<2:missing>", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal("reached", host.ReadFile("/effect"));
        if (redirection == ">documentation")
            Assert.Equal(TypeDocumentation, host.ReadFile("/documentation"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("help true", "true: true\n    Return success.\n")]
    [InlineData("help -d true tru", "true - Return success.\ntrue - Return success.\n")]
    [InlineData("help -d read", "read - Read one record. With no destination, assign the whole record to REPLY.\n")]
    [InlineData("help -s '['", "[: [ expression ]\n")]
    [InlineData("help -s 'tr?e'", "true: true\n")]
    [InlineData("help -s typ type", "type: type [-aftpP] [--] [name ...]\n"
        + "typeset: typeset [-aAcfFgiIlnprux] [name[=value] ...]\ntype: type [-aftpP] [--] [name ...]\n")]
    [InlineData("help -s 't\\ype' 'tr[ua]e' '['", "type: type [-aftpP] [--] [name ...]\ntrue: true\n[: [ expression ]\n")]
    [InlineData("help -s 'typ*' 'typ*' missing missing true 'typ*'", "type: type [-aftpP] [--] [name ...]\n"
        + "typeset: typeset [-aAcfFgiIlnprux] [name[=value] ...]\ntype: type [-aftpP] [--] [name ...]\n"
        + "typeset: typeset [-aAcfFgiIlnprux] [name[=value] ...]\ntrue: true\ntype: type [-aftpP] [--] [name ...]\n"
        + "typeset: typeset [-aAcfFgiIlnprux] [name[=value] ...]\n")]
    [InlineData("help -s 'tr?e' '[f]alse' 'tr?e' '[f]alse' missing 'tr?e'",
        "true: true\nfalse: false\ntrue: true\nfalse: false\ntrue: true\n")]
    [InlineData("help -s apply_patch true", "true: true\n")]
    [InlineData("help -m true", "NAME\n    true - Return success.\n\nSYNOPSIS\n    true\n\nDESCRIPTION\n    Return success.\n\n")]
    [InlineData("help -m '['", "NAME\n    [ - Evaluate string, integer and file predicates; return 0 for true, 1 for false, or 2 for invalid syntax.\n\n"
        + "SYNOPSIS\n    [ expression ]\n\nDESCRIPTION\n    Evaluate string, integer and file predicates; return 0 for true, 1 for false, or 2 for invalid syntax.\n\n")]
    public async Task HelpKeepsTopicOrderAndExactRecordBytes(string source, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(source);

        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [BothExecutionModes("'t\\ru' 't\\rue'", "true: true\n")]
    [BothExecutionModes("'\\[' '[t]rue'", "[: [ expression ]\ntrue: true\n")]
    [BothExecutionModes("'appl\\y_patch' 't\\rue'", "true: true\n")]
    public async Task HelpLooksUpEscapedLiteralNamesWithoutExpandingTheirPrefixes(
        bool prepared, string topics, string expected)
    {
        var script = "help -s " + topics;
        await using var host = new TestHost();
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("'[abcdefghijklmnopqrstuvwxyz]rue' '[[:alpha:]]ype*' '*['",
        "true: true\ntype: type [-aftpP] [--] [name ...]\n"
        + "typeset: typeset [-aAcfFgiIlnprux] [name[=value] ...]\n[: [ expression ]\n")]
    [BothExecutionModes("$'[a-\\377]rue' '[😀t]rue' '[t][y][p][e][s][e][t]'",
        "true: true\ntrue: true\ntypeset: typeset [-aAcfFgiIlnprux] [name[=value] ...]\n")]
    public async Task HelpMatchesSharedBracketPatternsWithExactBytesAndOrdering(bool prepared, string topics, string expected)
    {
        var source = "help -s " + topics;
        await using var host = new TestHost();
        var status = prepared ? (await EndToEndHarness.RunScriptAsync(source, host)).ExitCode
            : (await host.RunAsync(source, CancellationToken.None)).ExitCode;
        Assert.Equal(0, status);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
    }

    [Theory]
    [InlineData("help -m mapfile", 0)]
    [InlineData("readarray --help", 2)]
    public async Task ArrayInputHelpDescribesTheInputDescriptorAndSkippedRecords(string source, int status)
    {
        var result = await EvaluationTestHelper.RunAsync(source);

        Assert.Equal(status, result.ExitCode);
        Assert.Empty(result.StdErr);
        Assert.Contains("Read standard input unless -u selects a descriptor.", result.StdOut);
        Assert.Contains("The -n limit applies to records after the skip.", result.StdOut);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HelpReportsOnlyTheLastTopicWhenEveryTopicMisses(bool merged)
    {
        const string diagnostic =
            "line 1: help: no help topics match `last missing'.  Try `help help' or `man -k last missing' or `info last missing'.\n";
        const string source = "help -s 'f\\irst_missing' 'last missing' 'f\\irst_missing' 'last missing'";
        var result = await EvaluationTestHelper.RunAsync(source + (merged ? " 2>&1" : ""));

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(merged ? diagnostic : "", result.StdOut);
        Assert.Equal(merged ? "" : diagnostic, result.StdErr);
    }

    [Fact]
    public async Task HelpWithAnyMatchingTopicKeepsTheSuccessfulRecords()
    {
        var result = await EvaluationTestHelper.RunAsync("help -s first_missing true last_missing false");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("true: true\nfalse: false\n", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Fact]
    public async Task HelpPreservesTheBytesOfAnUnmatchedTopic()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("help -s $'\\377'", CancellationToken.None);
        byte[] expected = [.. "line 1: help: no help topics match `"u8, 0xff,
            .. "'.  Try `help help' or `man -k "u8, 0xff, .. "' or `info "u8, 0xff, .. "'.\n"u8];

        Assert.Equal(1, result.ExitCode);
        Assert.True(host.StandardOutput.Content.IsEmpty);
        Assert.Equal(expected, host.StandardError.Content.ToArray());
    }

    [Fact]
    public async Task HelpReleasesAnUnfinishedPatternBeforeWritingItsDiagnostic()
    {
        var literalWorkspace = await GetPendingWorkspaceAsync("missxyz");
        var escapedWorkspace = await GetPendingWorkspaceAsync("m\\issx\\");

        Assert.Equal(literalWorkspace, escapedWorkspace);

        static async Task<long> GetPendingWorkspaceAsync(string topic)
        {
            var governor = new MemoryGovernor(1024 * 1024);
            using var owner = governor.CreateScope();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var state = new Eval(Parser.Parse($"help '{topic}'"));
            state.Memory.Budget = owner;

            var write = Assert.IsType<WriteOperation>(await state.GetNextStep(deadline.Token));
            var workspace = state.Memory.Workspace.Bytes;
            var diagnostic = System.Text.Encoding.UTF8.GetString(write.Content.Span);
            write.SetResult(DescriptorWriteResult.Open);

            Assert.Null(await state.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdErr, write.FileDescriptor);
            Assert.Equal($"line 1: help: no help topics match `{topic}'.  Try `help help' or `man -k {topic}' or `info {topic}'.\n",
                diagnostic);
            Assert.Equal(1, state.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return workspace;
        }
    }

    [Fact]
    public async Task HelpPreservesTheByteOfAnInvalidOption()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("help $'-s\\376' --help", CancellationToken.None);
        byte[] expected = [.. "line 1: help: -"u8, 0xfe, .. ": invalid option\nhelp: usage: help [-dms] [pattern ...]\n"u8];

        Assert.Equal(2, result.ExitCode);
        Assert.True(host.StandardOutput.Content.IsEmpty);
        Assert.Equal(expected, host.StandardError.Content.ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 1>&-")]
    public async Task SourcedHelpMissKeepsTopicBytesAndIncludesTheSourceLine(string redirection)
    {
        await using var host = new TestHost();
        host.AddFile("/body", $"# Leading line\nhelp first_missing $'\\377'{redirection}\n");
        var result = await host.RunAsync("source ./body", CancellationToken.None);
        byte[] expected = [.. "./body: line 2: help: no help topics match `"u8, 0xff,
            .. "'.  Try `help help' or `man -k "u8, 0xff, .. "' or `info "u8, 0xff, .. "'.\n"u8];

        Assert.Equal(1, result.ExitCode);
        Assert.True(host.StandardOutput.Content.IsEmpty);
        Assert.Equal(expected, host.StandardError.Content.ToArray());
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("help", false)]
    [InlineData("help >&-", true)]
    public async Task HelpCatalogKeepsItsStatusWhenStdoutCannotAcceptIt(string source, bool closed)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var evaluation = new Eval(Parser.Parse(source));

        var step = await evaluation.GetNextStep(deadline.Token);
        if (closed)
            Assert.Null(step);
        else
        {
            var write = Assert.IsType<WriteOperation>(step);
            try
            {
                Assert.Equal(FileDescriptor.StdOut, write.FileDescriptor);
                Assert.True(write.Content.Span.StartsWith("Supported shell builtins"u8));
            }
            finally { write.SetResult(DescriptorWriteResult.WriteFailure); }
            Assert.Null(await evaluation.GetNextStep(deadline.Token));
        }

        Assert.Equal(0, evaluation.LastExitCode);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("[abcdefghijklmnopqrstuvwxyz]rue")]
    public async Task MatchedHelpWithClosedStdoutPublishesOnlyTheDiagnostic(string topic)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var evaluation = new Eval(Parser.Parse($"help -m missing '{topic}' 1>&-"));

        var write = Assert.IsType<WriteOperation>(await evaluation.GetNextStep(deadline.Token));
        try
        {
            Assert.Equal(FileDescriptor.StdErr, write.FileDescriptor);
            Assert.Equal("line 1: help: write error: Bad file descriptor\n"u8.ToArray(), write.Content.ToArray());
        }
        finally { write.SetResult(DescriptorWriteResult.Open); }

        Assert.Null(await evaluation.GetNextStep(deadline.Token));
        Assert.Equal(1, evaluation.LastExitCode);
    }

    [Theory]
    [InlineData("help \\\n-Q", 2, 3, "help: -Q: invalid option\nhelp: usage: help [-dms] [pattern ...]\n")]
    [InlineData("help -s : >&-", 1, 2, "help: write error: Bad file descriptor\n")]
    public async Task SourcedHelpErrorsUseTheReachedLineAndDescriptor(string invocation,
        int status, int line, string diagnostic)
    {
        await using var host = new TestHost();
        host.AddFile("/body", $"# Leading line\n{invocation} \\\n2>diagnostic\n");
        var result = await new Engine().RunAsync(new Eval(Parser.Parse("source ./body")), host, CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        Assert.True(host.StandardOutput.Content.IsEmpty);
        Assert.True(host.StandardError.Content.IsEmpty);
        Assert.Equal($"./body: line {line}: " + diagnostic, host.ReadFile("/diagnostic"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("local --help -q", "local: local [option] name[=value] ...\n")]
    [InlineData("command typeset --help", "typeset: typeset [-aAfFgiIlnrtux] name[=value] ... or typeset -p [-aAfFilnrtux] [name ...]\n")]
    [InlineData("f(){ local -x --help; }; f", "local: local [option] name[=value] ...\n")]
    public async Task DeclarationHelpUsesTheReachedOptionAndCommandName(string source, string synopsis)
    {
        var result = await EvaluationTestHelper.RunAsync(source);

        Assert.StartsWith(synopsis + "    ", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(2, result.ExitCode);
    }

    [Theory]
    [InlineData("local -q", "line 1: local: can only be used in a function\n", 1)]
    [InlineData("readonly -fq --help", "line 1: readonly: -q: invalid option\nreadonly: usage: readonly [-aAf] [name[=value] ...] or readonly -p\n", 2)]
    [InlineData("readonly --unknown", "line 1: readonly: --: invalid option\nreadonly: usage: readonly [-aAf] [name[=value] ...] or readonly -p\n", 2)]
    [InlineData("readonly -- --help", "line 1: readonly: `--help': not a valid identifier\n", 1)]
    [InlineData("readonly --help >&-", "", 2)]
    public async Task DeclarationOptionFailuresPreserveTheirStatusAndDescriptor(string source, string error, int status)
    {
        var result = await EvaluationTestHelper.RunAsync(source);

        Assert.Empty(result.StdOut);
        Assert.Equal(error, result.StdErr);
        Assert.Equal(status, result.ExitCode);
    }

    [Fact]
    public async Task DeclarationHelpRetainsCompoundAssignmentEffectsAndUsesRedirectedStdout()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "i=0; readonly --help a=($((++i))) >documentation; printf '[%s:%s][%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\" \"${a[0]}\"",
            CancellationToken.None);

        Assert.Equal("[2:2][1:1]", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.StartsWith("readonly: readonly [-aAf] [name[=value] ...] or readonly -p\n", host.ReadFile("/documentation"));
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("true", "true")]
    [InlineData("'t\\rue'", "'t\\rue'")]
    [InlineData("'t\\rue'", "'tr\\ue'")]
    public async Task HelpKeepsTheAdmittedOutputUntilTheWriteSettles(string firstTopic, string secondTopic)
    {
        const int topics = 512;
        var source = "help -d" + string.Concat(Enumerable.Repeat($" {firstTopic} {secondTopic}", topics / 2));
        var record = "true - Return success.\n"u8.ToArray();
        const int allowance = 72 * 1024;
        var governor = new MemoryGovernor(allowance);
        using var owner = governor.CreateScope();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var evaluation = new Eval(Parser.Parse(source));
        evaluation.Memory.Budget = owner;

        var write = Assert.IsType<WriteOperation>(await evaluation.GetNextStep(deadline.Token));
        var pending = governor.ReservedBytes;
        try
        {
            Assert.True(write.FileDescriptor == FileDescriptor.StdOut, "Expected pending help output on stdout.");
            Assert.Equal(topics * record.Length, write.Content.Length);
            for (var offset = 0; offset < write.Content.Length; offset += record.Length)
                Assert.True(write.Content.Span.Slice(offset, record.Length).SequenceEqual(record));
            Assert.False(evaluation.Completion.IsCompleted);
            Assert.InRange(pending, write.Content.Length, allowance);
        }
        finally
        {
            write.SetResult(DescriptorWriteResult.Open);
            await evaluation.Completion.WaitAsync(deadline.Token);
        }

        Assert.Null(await evaluation.GetNextStep(deadline.Token));
        Assert.Equal(0, evaluation.LastExitCode);
        Assert.True(governor.ReservedBytes < pending);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HelpRetiresTheTopicOutputBeforeItsWriteError(bool refuseDiagnostic)
    {
        const int ShortCount = 8;
        const int LongCount = 512;
        const string Record = "true - Return success.\n";
        var shortRefund = await ObserveAsync(ShortCount);
        var longRefund = await ObserveAsync(LongCount);
        Assert.True(longRefund - shortRefund >= (LongCount - ShortCount) * Record.Length,
            $"The short help output returned {shortRefund} bytes and the long output returned {longRefund} bytes before stderr.");

        async Task<long> ObserveAsync(int count)
        {
            var source = "help -d" + string.Concat(Enumerable.Repeat(" true", count));
            var evaluation = new Eval(Parser.Parse(source));
            var governor = new MemoryGovernor(128 * 1024);
            using var owner = governor.CreateScope();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            evaluation.Memory.Budget = owner;

            var output = Assert.IsType<WriteOperation>(await evaluation.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdOut, output.FileDescriptor);
            Assert.Equal(string.Concat(Enumerable.Repeat(Record, count)), System.Text.Encoding.UTF8.GetString(output.Content.Span));
            var whileWriting = governor.ReservedBytes;
            output.SetResult(DescriptorWriteResult.WriteFailure);

            var report = Assert.IsType<WriteOperation>(await evaluation.GetNextStep(deadline.Token));
            Assert.Equal(FileDescriptor.StdErr, report.FileDescriptor);
            Assert.True(report.Content.Span.SequenceEqual("line 1: help: write error: Bad file descriptor\n"u8));
            var whileReporting = governor.ReservedBytes;
            report.SetResult(refuseDiagnostic ? DescriptorWriteResult.WriteFailure : DescriptorWriteResult.Open);
            Assert.Null(await evaluation.GetNextStep(deadline.Token));
            Assert.Equal(1, evaluation.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return whileWriting - whileReporting;
        }
    }
}
