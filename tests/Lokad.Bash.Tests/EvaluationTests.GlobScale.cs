using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Eval = Lokad.Bash.Evaluation.Evaluation;
using Lokad.Bash.Tree;

namespace Lokad.Bash.Tests;

public partial class EvaluationTests
{
    [Theory]
    [InlineData(": \"$value\"")]
    [InlineData(": $value")]
    public void ExpandedLiteralOperandsSkipIgnoreFilterAllocation(string command)
    {
        const int Count = 128;
        var script = "\nvalue=sample-file\n" + string.Concat(Enumerable.Repeat(command + "\n", Count));
        var inactive = Parser.Parse("OTHER_NAME=drop" + script);
        var active = Parser.Parse("GLOBIGNORE=drop" + script);
        Run(inactive);
        Run(active);

        var withoutFilter = AllocationAssert.MeasureAllocatedBytes(() => Run(inactive), iterations: 1).Median;
        var withFilter = AllocationAssert.MeasureAllocatedBytes(() => Run(active), iterations: 1).Median;
        Assert.True(withFilter - withoutFilter <= 1024,
            $"Activating GLOBIGNORE added {withFilter - withoutFilter:N0} bytes for {Count} literal operands.");

        static void Run(ParsedScript syntax)
        {
            var budget = new MemoryGovernor(4 * 1024 * 1024);
            using var owner = budget.CreateScope();
            var state = new Eval(syntax);
            state.Memory.Budget = owner;
            Assert.True(state.EnsureRunning(CancellationToken.None).IsCompletedSuccessfully);
            Assert.Equal(0, state.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, budget.ReservedBytes);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobIgnoreRetainsPreparedRulesUntilTheNextFieldSettles(bool cancel)
    {
        var basename = "item" + new string('x', 320);
        var emptyLookup = await ObserveNextLookupAsync([]);
        var ignoredEntry = await ObserveNextLookupAsync([new DirectoryEntry(basename + "*", FilePathKind.File)]);

        Assert.True(ignoredEntry.BetweenFields > emptyLookup.BetweenFields);
        Assert.Equal(ignoredEntry.Settled, emptyLookup.Settled);

        async Task<(long BetweenFields, long Settled)> ObserveNextLookupAsync(DirectoryEntry[] entries)
        {
            var script = $"GLOBIGNORE='{basename}\\*'\n"
                + "shopt -s nullglob\nset -- plain 'item*' 'keep*'\ncmd $@";
            var state = new Eval(Parser.Parse(script));
            var budget = new MemoryGovernor(128 * 1024);
            using var owner = budget.CreateScope();
            using var cancellation = new CancellationTokenSource();
            state.Memory.Budget = owner;
            var running = state.EnsureRunning(cancellation.Token);

            var first = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
            Assert.Equal("/", first.Path.Path);
            first.SetResult(DirectoryListingResult.Success(entries));
            var second = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
            Assert.Equal("/", second.Path.Path);
            var betweenFields = budget.ReservedBytes;
            if (cancel)
                cancellation.Cancel();
            var completedWhilePending = running.IsCompleted;
            var whilePending = budget.ReservedBytes;
            second.SetResult(DirectoryListingResult.Success([new DirectoryEntry("keep-item", FilePathKind.File)]));

            Assert.False(completedWhilePending);
            Assert.Equal(betweenFields, whilePending);
            long settled;
            if (cancel)
            {
                var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
                Assert.Equal(cancellation.Token, canceled.CancellationToken);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NextStepAsync(state));
                settled = budget.ReservedBytes;
            }
            else
            {
                var command = await NextCommandAsync(state, "cmd");
                Assert.Equal(["plain", "keep-item"], command.Command.Arguments.Select(argument => argument.ToUtf8String()));
                settled = budget.ReservedBytes;
                command.SetResult(new CommandExecutionResult.Completed(0));
                Assert.Null(await NextStepAsync(state));
                Assert.Equal(0, state.LastExitCode);
            }
            owner.Dispose();
            Assert.Equal(0, budget.ReservedBytes);
            return (betweenFields, settled);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task GlobRetiresPatternStorageBetweenOperands(bool matched, bool nullglob)
    {
        var stars = new string('*', 2048);
        var raw = "q" + stars;
        var script = (nullglob ? "shopt -s nullglob\n" : "") + $"cmd \"q\"{stars} \"q\"{stars}";
        var state = new Eval(Parser.Parse(script));
        var budget = new MemoryGovernor(128 * 1024);
        using var owner = budget.CreateScope();
        state.Memory.Budget = owner;
        var listingResult = DirectoryListingResult.Success(matched
            ? [new DirectoryEntry("queen", FilePathKind.File)] : []);

        var first = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
        var firstWorkspace = state.Memory.Workspace.Bytes;
        first.SetResult(listingResult);
        var second = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
        var growth = state.Memory.Workspace.Bytes - firstWorkspace;
        second.SetResult(listingResult);

        var command = await NextCommandAsync(state, "cmd");
        var want = matched ? new[] { "queen", "queen" } : nullglob ? [] : new[] { raw, raw };
        Assert.Equal(want, command.Command.Arguments.Select(argument => argument.ToUtf8String()));
        command.SetResult(new CommandExecutionResult.Completed(0));
        Assert.Null(await NextStepAsync(state));
        Assert.Equal(0, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, budget.ReservedBytes);

        var joinedBytes = 4L * raw.Length;
        var keptBytes = matched || nullglob ? 0 : joinedBytes;
        Assert.InRange(growth, keptBytes, keptBytes + joinedBytes - 1);
    }

    [Fact]
    public async Task FailglobKeepsTheOriginalBytesThroughTheDiagnostic()
    {
        var stars = new string('*', 2048);
        var raw = "q" + stars;
        var state = new Eval(Parser.Parse($"shopt -s failglob\ncmd \"q\"{stars}"));
        var budget = new MemoryGovernor(128 * 1024);
        using var owner = budget.CreateScope();
        state.Memory.Budget = owner;

        var listing = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
        var atLookup = budget.ReservedBytes;
        var lookupWorkspace = state.Memory.Workspace.Bytes;
        listing.SetResult(DirectoryListingResult.Success([]));
        var diagnostic = Assert.IsType<WriteOperation>(await NextStepAsync(state));
        var atDiagnostic = budget.ReservedBytes;
        var diagnosticWorkspace = state.Memory.Workspace.Bytes;
        Assert.Equal(FileDescriptor.StdErr, diagnostic.FileDescriptor);
        Assert.Equal($"line 2: no match: {raw}\n", ShellValue.FromBytes(diagnostic.Content).ToUtf8String());
        diagnostic.SetResult(DescriptorWriteResult.Open);

        Assert.Null(await NextStepAsync(state));
        Assert.Equal(1, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
        var joinedBytes = 4L * raw.Length;
        Assert.InRange(diagnosticWorkspace - lookupWorkspace, 0, joinedBytes - 1);
        Assert.True(atLookup - atDiagnostic >= joinedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobIgnoreCacheRetiresBeforeTerminalExpansionDiagnostic(bool invalidPattern)
    {
        var basename = "item" + new string('x', 320);
        var assignment = $"GLOBIGNORE='{basename}\\*'\n";
        var script = assignment + (invalidPattern
            ? "set -- 'item*' $'\\377*'\ncmd $@"
            : "shopt -s failglob\ncmd item*");
        var expected = invalidPattern
            ? "shell: pathname pattern must be valid UTF-8\n"
            : "line 3: no match: item*\n";

        var emptyLookup = await ObserveDiagnosticAsync([]);
        var ignoredEntry = await ObserveDiagnosticAsync([new DirectoryEntry(basename + "*", FilePathKind.File)]);

        Assert.Equal(emptyLookup, ignoredEntry);

        async Task<long> ObserveDiagnosticAsync(DirectoryEntry[] entries)
        {
            var state = new Eval(Parser.Parse(script));
            var budget = new MemoryGovernor(128 * 1024);
            using var owner = budget.CreateScope();
            state.Memory.Budget = owner;

            var listing = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
            listing.SetResult(DirectoryListingResult.Success(entries));
            var diagnostic = Assert.IsType<WriteOperation>(await NextStepAsync(state));
            Assert.Equal(FileDescriptor.StdErr, diagnostic.FileDescriptor);
            Assert.Equal(expected, ShellValue.FromBytes(diagnostic.Content).ToUtf8String());
            var reserved = budget.ReservedBytes;
            diagnostic.SetResult(DescriptorWriteResult.Open);

            Assert.Null(await NextStepAsync(state));
            Assert.Equal(1, state.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, budget.ReservedBytes);
            return reserved;
        }
    }

    [Fact]
    public async Task UnmatchedLiteralNullglobRedirectListsTheDirectoryOnce()
    {
        var state = new Eval(Parser.Parse("shopt -s nullglob\n: >*.missing"));

        var listing = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
        Assert.Equal("/", listing.Path.Path);
        listing.SetResult(DirectoryListingResult.Success([]));

        var diagnostic = Assert.IsType<WriteOperation>(await NextStepAsync(state));
        Assert.Equal(FileDescriptor.StdErr, diagnostic.FileDescriptor);
        Assert.Equal("line 2: *.missing: ambiguous redirect\n", ShellValue.FromBytes(diagnostic.Content).ToUtf8String());
        diagnostic.SetResult(DescriptorWriteResult.Open);
        Assert.Null(await NextStepAsync(state));
        Assert.Equal(1, state.LastExitCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobRetainsItsAllowanceUntilACancelledLookupSettles(bool linkCheck)
    {
        var state = new Eval(Parser.Parse(linkCheck ? "cmd */" : "cmd */leaf"));
        var budget = new MemoryGovernor(128 * 1024);
        using var owner = budget.CreateScope();
        using var cancellation = new CancellationTokenSource();
        state.Memory.Budget = owner;
        var running = state.EnsureRunning(cancellation.Token);
        var initial = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
        initial.SetResult(DirectoryListingResult.Success(
            [new DirectoryEntry("candidate", linkCheck ? FilePathKind.SymbolicLink : FilePathKind.Directory)]));
        var lookup = await NextStepAsync(state);
        var reserved = budget.ReservedBytes;
        cancellation.Cancel();
        var completedEarly = await Task.WhenAny(running, Task.Delay(TimeSpan.FromMilliseconds(100))) == running;
        var reservedWhilePending = budget.ReservedBytes;
        if (linkCheck)
            Assert.IsType<PathInfosOperation>(lookup).SetResult([PathKindResult(FilePathKind.Directory)]);
        else
            Assert.IsType<ListDirectoryOperation>(lookup).SetResult(DirectoryListingResult.Success([]));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.False(completedEarly);
        Assert.True(reserved > 0);
        Assert.Equal(reserved, reservedWhilePending);
        owner.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task GlobRefundsRejectedDirectoryCandidatesBeforeCheckingTheNextOne()
    {
        const int Count = 512;
        var entries = Enumerable.Range(0, Count)
            .Select(index => new DirectoryEntry($"candidate_{index:D4}", FilePathKind.SymbolicLink))
            .ToArray();
        var state = new Eval(Parser.Parse("cmd */"));
        var budget = new MemoryGovernor(96 * 1024);
        using var owner = budget.CreateScope();
        state.Memory.Budget = owner;
        var listing = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
        Assert.Equal("/", listing.Path.Path);
        listing.SetResult(DirectoryListingResult.Success(entries));

        var checkedLinks = 0;
        var step = await NextStepAsync(state);
        while (step is PathInfosOperation path)
        {
            Assert.Equal(FilePathInfoRequest.KindOnly, path.Request);
            Assert.Equal("/" + entries[checkedLinks++].Name, Assert.Single(path.Paths).Path);
            path.SetResult([PathKindResult(FilePathKind.File)]);
            step = await NextStepAsync(state);
        }
        if (step is WriteOperation diagnostic)
        {
            diagnostic.SetResult(DescriptorWriteResult.Open);
            Assert.Null(await NextStepAsync(state));
        }

        Assert.Equal(Count, checkedLinks);
        var command = Assert.IsType<RunCommand>(step);
        Assert.Equal("*/", Assert.Single(command.Command.Arguments).ToUtf8String());
        command.SetResult(new CommandExecutionResult.Completed(0));
        Assert.Null(await NextStepAsync(state));
        Assert.Equal(0, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task GlobReleasesTerminalLookupPathsForAcceptedLinks()
    {
        var cwd = new ShellPath("/" + string.Join('/', Enumerable.Repeat(new string('d', 64), 12)));
        var entries = Enumerable.Range(0, 256).Reverse()
            .Select(index => new DirectoryEntry($"link_{index:D3}", FilePathKind.SymbolicLink)).ToArray();
        var state = new Eval(Parser.Parse("cmd */"), options: EvaluationOptions.Default with { CurrentDirectory = cwd });
        var budget = new MemoryGovernor(256 * 1024);
        using var owner = budget.CreateScope();
        state.Memory.Budget = owner;
        var listing = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
        Assert.Equal(cwd.Path, listing.Path.Path);
        listing.SetResult(DirectoryListingResult.Success(entries));

        foreach (var entry in entries)
        {
            var lookup = await NextPathKindsAsync(state);
            Assert.Equal(new FilePathLookup(RawShellPath.Parse(entry.Name), cwd, FileLinkFollowing.Follow),
                Assert.Single(lookup.Paths));
            lookup.SetResult([PathKindResult(FilePathKind.Directory)]);
        }

        var command = await NextCommandAsync(state, "cmd");
        Assert.Equal(entries.Reverse().Select(entry => entry.Name + "/"),
            command.Command.Arguments.Select(argument => argument.ToUtf8String()));
        command.SetResult(new CommandExecutionResult.Completed(0));
        Assert.Null(await NextStepAsync(state));
        Assert.Equal(0, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task GlobReusesCandidateAllowanceAcrossComponents()
    {
        const int Width = 64;
        const int Depth = 8;
        var entries = Enumerable.Range(0, Width)
            .Select(index => new DirectoryEntry($"branch_{index:D4}", FilePathKind.Directory)).ToArray();
        var component = DirectoryListingResult.Success([new DirectoryEntry("step", FilePathKind.Directory)]);
        var leaf = DirectoryListingResult.Success([new DirectoryEntry("leaf", FilePathKind.File)]);
        var state = new Eval(Parser.Parse("cmd */" + string.Concat(Enumerable.Repeat("step/", Depth)) + "leaf"));
        var budget = new MemoryGovernor(160 * 1024);
        using var owner = budget.CreateScope();
        state.Memory.Budget = owner;
        var initial = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
        Assert.Equal("/", initial.Path.Path);
        initial.SetResult(DirectoryListingResult.Success(entries.Reverse().ToArray()));

        var listings = 0;
        var step = await NextStepAsync(state);
        while (step is ListDirectoryOperation listing)
        {
            var depth = listings / Width;
            var branch = entries[Width - 1 - listings % Width].Name;
            Assert.Equal("/" + branch + string.Concat(Enumerable.Repeat("/step", depth)), listing.Path.Path);
            listing.SetResult(depth == Depth ? leaf : component);
            listings++;
            step = await NextStepAsync(state);
        }
        if (step is WriteOperation diagnostic)
        {
            diagnostic.SetResult(DescriptorWriteResult.Open);
            Assert.Null(await NextStepAsync(state));
        }

        Assert.Equal(Width * (Depth + 1), listings);
        var command = Assert.IsType<RunCommand>(step);
        var suffix = string.Concat(Enumerable.Repeat("/step", Depth)) + "/leaf";
        Assert.Equal(entries.Select(entry => entry.Name + suffix),
            command.Command.Arguments.Select(argument => argument.ToUtf8String()));
        command.SetResult(new CommandExecutionResult.Completed(0));
        Assert.Null(await NextStepAsync(state));
        Assert.Equal(0, state.LastExitCode);
        owner.Dispose();
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public async Task BroadGlobExpansionReturnsEveryDirectMatchInOrdinalOrder()
    {
        const int Count = 10_000;
        var entries = Enumerable.Range(0, Count)
            .Select(index => new DirectoryEntry($"value_{index:D5}", FilePathKind.File))
            .ToArray();
        var state = new Eval(Parser.Parse("cmd *"));
        var listing = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
        Assert.Equal("/", listing.Path.Path);
        // Reverse host order so the consumer must actually sort, without constructing a FileTree.
        listing.SetResult(DirectoryListingResult.Success(entries.Reverse().ToArray()));

        var command = await NextCommandAsync(state, "cmd");
        var matches = command.Command.Arguments;
        Assert.Equal(Count, matches.Count);
        Assert.Equal("value_00000", matches[0].ToUtf8String());
        Assert.Equal("value_09999", matches[^1].ToUtf8String());
        Assert.Equal(entries.Select(entry => entry.Name), matches.Select(argument => argument.ToUtf8String()));
        command.SetResult(new CommandExecutionResult.Completed(0));

        Assert.Null(await NextStepAsync(state));
        Assert.Equal(0, state.LastExitCode);
    }

    [Fact]
    public async Task GlobExpansionOrdersMixedWidthPathsByTheirUtf8Bytes()
    {
        var prefix = new string('p', 96);
        string[] suffixes = [
            "\U0010FFFD", "\U00010400", "\uE000", "\U00010001", "\uFFFD",
            "\U00010000z", "\U00010000", "\U00010000\uE000", "\U00010000\U00010000", "a", ""
        ];
        var entries = suffixes.Select(suffix => new DirectoryEntry(prefix + suffix, FilePathKind.File)).ToArray();
        var expected = entries.Select(entry => ShellValue.FromText(entry.Name))
            .OrderBy(value => value, ShellValue.ByteOrder);
        var state = new Eval(Parser.Parse("cmd *"));
        var listing = Assert.IsType<ListDirectoryOperation>(await NextStepAsync(state));
        listing.SetResult(DirectoryListingResult.Success(entries));

        var command = await NextCommandAsync(state, "cmd");
        Assert.Equal(expected.Select(value => Convert.ToHexString(value.Bytes.Span)),
            command.Command.Arguments.Select(value => Convert.ToHexString(value.Bytes.Span)));
        command.SetResult(new CommandExecutionResult.Completed(0));

        Assert.Null(await NextStepAsync(state));
        Assert.Equal(0, state.LastExitCode);
    }
}
