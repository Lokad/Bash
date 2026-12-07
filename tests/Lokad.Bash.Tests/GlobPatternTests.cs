using System.Collections;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Tree;
using Lokad.Bash.Files;

namespace Lokad.Bash.Tests;

public sealed class GlobPatternTests
{
    [Theory]
    [InlineData("assets/dir")]
    [InlineData("assets/🙂")]
    public void LiteralLeadingQuotesNeedNoPathnameMask(string prefix)
    {
        var word = new ExpandedWord([
            new ExpandedSegment(ShellValue.FromText(prefix), isGlobQuoted: true),
            new ExpandedSegment(ShellValue.FromText("/"), isGlobQuoted: true),
            new ExpandedSegment(ShellValue.Empty, isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromText("[ab]*"), isGlobQuoted: false)]);
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);

        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        Assert.Equal(prefix + "/[ab]*", pattern.Pattern);
        Assert.Empty(pattern.GetMaskMemory(0..pattern.Pattern.Length).ToArray());
        Assert.True(pattern.IsMatch(prefix + "/apple"));
        Assert.False(pattern.IsMatch(prefix + "/cherry"));
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void AsciiPathnameMaskKeepsAlternatingQuoteRuns()
    {
        var word = new ExpandedWord([
            new ExpandedSegment(ShellValue.FromText("dir/"), isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromText("[x]"), isGlobQuoted: true),
            new ExpandedSegment(ShellValue.Empty, isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromText("*/"), isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromText("?"), isGlobQuoted: true),
            new ExpandedSegment(ShellValue.FromText(".txt"), isGlobQuoted: false)]);
        var memory = new EvaluationMemory(new MemoryGovernor(TestMemoryBudget.EvaluationBytes));

        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        Assert.Equal("dir/[x]*/?.txt", pattern.Pattern);
        var active = GlobMask.Active;
        Assert.Equal(
            [active, active, active, active, 0, 0, 0, active, active, 0, active, active, active, active],
            pattern.GetMaskMemory(0..pattern.Pattern.Length).ToArray());
        Assert.True(pattern.IsMatch("dir/[x]more/?.txt"));
        Assert.False(pattern.IsMatch("dir/[x]more/a.txt"));
        memory.Finish(retainVariables: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PathnameMaskUsesTheSegmentThatStartsASplitScalar(bool leadingQuoted)
    {
        var word = new ExpandedWord([
            new ExpandedSegment(ShellValue.FromText("dir/"), isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromBytes(new byte[] { 0xf0, 0x9f }), leadingQuoted),
            new ExpandedSegment(ShellValue.Empty, isGlobQuoted: true),
            new ExpandedSegment(ShellValue.FromBytes(new byte[] { 0x99, 0x82, (byte)'*' }), !leadingQuoted),
            new ExpandedSegment(ShellValue.FromText("?"), isGlobQuoted: true)]);
        var memory = new EvaluationMemory(new MemoryGovernor(TestMemoryBudget.EvaluationBytes));

        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        Assert.Equal("dir/🙂*?", pattern.Pattern);
        var active = GlobMask.Active;
        var scalar = leadingQuoted ? (byte)0 : active;
        var star = leadingQuoted ? active : (byte)0;
        Assert.Equal([active, active, active, active, scalar, scalar, star, 0],
            pattern.GetMaskMemory(0..pattern.Pattern.Length).ToArray());
        Assert.True(pattern.IsMatch("dir/🙂*?"));
        Assert.Equal(leadingQuoted, pattern.IsMatch("dir/🙂tail?"));
        memory.Finish(retainVariables: false);
    }

    [Fact]
    public void PathnameMaskSkipsSegmentsContainingOnlyContinuationBytes()
    {
        var word = new ExpandedWord([
            new ExpandedSegment(ShellValue.FromText("dir/"), isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromByte(0xf0), isGlobQuoted: true),
            new ExpandedSegment(ShellValue.Empty, isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromByte(0x9f), isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromByte(0x99), isGlobQuoted: true),
            new ExpandedSegment(ShellValue.FromBytes(new byte[] { 0x82, (byte)'*' }), isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromText("é?"), isGlobQuoted: true)]);
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        var memory = new EvaluationMemory(governor);

        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        Assert.Equal("dir/🙂*é?", pattern.Pattern);
        var active = GlobMask.Active;
        Assert.Equal([active, active, active, active, 0, 0, active, 0, 0],
            pattern.GetMaskMemory(0..pattern.Pattern.Length).ToArray());
        Assert.True(pattern.IsMatch("dir/🙂tailé?"));
        Assert.False(pattern.IsMatch("dir/🙂tailéx"));
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void TryFromExpandedWordRejectsNonUtf8()
    {
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromBytes(new byte[] { 0xff }), false)]);

        Assert.False(GlobPattern.TryFromExpandedWord(word, new EvaluationMemory(new global::Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.EvaluationBytes)), out var pattern));
        Assert.Null(pattern);
    }

    [Fact]
    public void EmptyQuotedSegmentsPreserveActivePathComponents()
    {
        var word = new ExpandedWord([
            new ExpandedSegment(ShellValue.FromText("dir/"), isGlobQuoted: false),
            new ExpandedSegment(ShellValue.Empty, isGlobQuoted: true),
            new ExpandedSegment(ShellValue.FromText("?/[a]"), isGlobQuoted: false)]);
        var budget = new EvaluationMemory(new global::Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.EvaluationBytes));
        Assert.True(GlobPattern.TryFromExpandedWord(word, budget, out var pattern));

        Assert.True(pattern.IsMatch("dir/é/a"));
        var components = PathComponents(pattern).ToArray();
        Assert.Equal(["dir", "?", "[a]"], components.Select(component => pattern.Pattern[component]));
        Assert.Equal([false, true, true], components.Select(component => IsActive(pattern, component)));
    }

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, false)]
    public void PathnameBracketsRespectQuotedSegmentsAndComponentBoundaries(
        bool openingQuoted, bool separatesComponents, bool closingQuoted, bool expands)
    {
        var ordinary = new string('x', 4096);
        var gap = separatesComponents ? ordinary + "/" + ordinary : ordinary;
        var word = new ExpandedWord([
            new ExpandedSegment(ShellValue.FromText(ordinary + "["), openingQuoted),
            new ExpandedSegment(ShellValue.FromText(gap), isGlobQuoted: true),
            new ExpandedSegment(ShellValue.FromText("]" + ordinary), closingQuoted)]);
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);

        Assert.Equal(expands, GlobPattern.RequiresExpansion(word));
        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        var mask = pattern.GetMask(0..pattern.Pattern.Length);
        Assert.Equal(expands, GlobPattern.RequiresExpansion(pattern.Pattern.AsSpan(), in mask));
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("p", false)]
    [InlineData("p", true)]
    [InlineData("🙂", false)]
    [InlineData("🙂", true)]
    public void PathnameMaskAllowanceFollowsQuotedContent(string scalar, bool quoted)
    {
        var prefix = string.Concat(Enumerable.Repeat(scalar, 512));
        var literal = ShellValue.FromText(prefix + "[x]");
        var word = new ExpandedWord([
            new ExpandedSegment(literal, isGlobQuoted: quoted),
            new ExpandedSegment(ShellValue.Empty, isGlobQuoted: true),
            new ExpandedSegment(ShellValue.FromText("*"), isGlobQuoted: false)]);
        var textAllowance = 8L * (literal.Bytes.Length + 1);
        var maskAllowance = quoted ? 4L * (prefix.Length + "[x]*".Length) : 0;
        var governor = new MemoryGovernor(quoted ? 2 * textAllowance : textAllowance);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);

        Assert.True(GlobPattern.RequiresExpansion(word));
        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        Assert.Equal(prefix + "[x]*", pattern.Pattern);
        Assert.Equal(quoted, pattern.IsMatch(prefix + "[x]tail"));
        Assert.Equal(!quoted, pattern.IsMatch(prefix + "xtail"));
        Assert.Equal(textAllowance + maskAllowance, memory.Workspace.Bytes);

        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task GlobExpansionObservesCancellationAfterListing()
    {
        using var cancellation = new CancellationTokenSource();
        var budget = new EvaluationMemory(new global::Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.EvaluationBytes));
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText("*"), isGlobQuoted: false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, budget, out var parsed));
        using var globMemory = new MemoryCapacity(budget.Budget, 0);
        var glob = new GlobEvaluation(parsed, ShellPath.Root, globMemory, cancellation.Token);
        var listing = new GlobListing(_ =>
        {
            cancellation.Cancel();
            return [new DirectoryEntry("match", FilePathKind.File)];
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => glob.EvaluateAsync(listing));
    }

    [Fact]
    public async Task ExplicitDotGlobDoesNotDuplicateHostSuppliedDotEntries()
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        using var matches = new MemoryCapacity(owner, 0);
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(".*"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        var listing = new GlobListing(_ =>
            [new(".", FilePathKind.Directory), new("..", FilePathKind.Directory), new(".hidden", FilePathKind.File)]);
        var glob = new GlobEvaluation(pattern, ShellPath.Root, matches, CancellationToken.None, ShellOption.None);

        Assert.Equal([".", "..", ".hidden"], await glob.EvaluateAsync(listing));

        matches.Dispose();
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void CaseFoldedCachedBracketsPreserveCaseSensitiveNamedClasses()
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var memory = new MemoryCapacity(governor, 0);
        using (var matcher = new TextGlobMatcher.PathComponentMatcher(
                   "[[:upper:]c-n3456789012]".AsMemory(), default, memory, ignoreAsciiCase: true))
        {
            Assert.True(matcher.Matches("A", CancellationToken.None));
            Assert.False(matcher.Matches("a", CancellationToken.None));
            Assert.True(memory.Bytes > 0);
            Assert.True(matcher.Matches("Z", CancellationToken.None));
            Assert.False(matcher.Matches("z", CancellationToken.None));
            Assert.True(matcher.Matches("n", CancellationToken.None));
        }
        Assert.Equal(0, memory.Bytes);
        memory.ReleaseUnusedCapacity();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void PathComponentMatcherReusesWideMembershipAndRefundsIt()
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var memory = new MemoryCapacity(governor, 0);
        using (var matcher = new TextGlobMatcher.PathComponentMatcher(
                   ("[!" + new string('a', 64) + "[:digit:]🙂]").AsMemory(), default, memory, ignoreAsciiCase: false))
        {
            Assert.False(matcher.Matches("🙂", CancellationToken.None));
            Assert.Equal(0, memory.Bytes);
            Assert.True(matcher.Matches("é", CancellationToken.None));
            var prepared = memory.Bytes;
            Assert.True(prepared > 0);
            Assert.False(matcher.Matches("5", CancellationToken.None));
            Assert.False(matcher.Matches("a", CancellationToken.None));
            Assert.False(matcher.Matches("éé", CancellationToken.None));
            Assert.Equal(prepared, memory.Bytes);
        }
        Assert.Equal(0, memory.Bytes);
        memory.ReleaseUnusedCapacity();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PathnameBracketStateSettlesThroughALinkLookup(bool failLookup)
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        var spelling = "[" + new string('a', 64) + "]*/[" + new string('b', 64) + "]";
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(spelling), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        using var matches = new MemoryCapacity(owner, 0);
        var listing = new PendingGlobLink();
        var operation = new GlobEvaluation(pattern, ShellPath.Root, matches, CancellationToken.None).EvaluateAsync(listing);

        Assert.False(operation.IsCompleted);
        Assert.Equal(["/", "/a-link"], listing.Requests);
        var pendingBytes = matches.Bytes;
        if (failLookup)
        {
            listing.Link.SetException(new InvalidOperationException("synthetic link lookup failure"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
            Assert.True(matches.Bytes < pendingBytes);
            Assert.Equal(["/", "/a-link"], listing.Requests);
        }
        else
        {
            listing.Link.SetResult(true);
            Assert.Equal(["a-link/b", "a-real/b"], await operation);
            Assert.Equal(["/", "/a-link", "/a-real", "/a-link"], listing.Requests);
        }
        matches.Dispose();
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    private sealed class PendingGlobLink : IFileTester
    {
        public List<string> Requests { get; } = [];
        public TaskCompletionSource<bool> Link { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<DirectoryListingResult> ListDirectoryAsync(string path)
        {
            Requests.Add(path);
            IReadOnlyList<DirectoryEntry> entries = path == "/"
                ? [new("a-real", FilePathKind.Directory), new("a-link", FilePathKind.SymbolicLink),
                    new("a-file", FilePathKind.File), new(".a-hidden", FilePathKind.Directory)]
                : [new("a", FilePathKind.File), new("b", FilePathKind.File)];
            return Task.FromResult(DirectoryListingResult.Success(entries));
        }

        public Task<bool> IsDirectoryAsync(string path)
        {
            Requests.Add(path);
            return Link.Task;
        }
    }

    [Theory]
    [InlineData("**/leaf", "a/leaf|a/sub/leaf|leaf")]
    [InlineData("a/**/leaf", "a/leaf|a/link/leaf|a/sub/back/leaf|a/sub/leaf")]
    [InlineData("**//leaf", "a/leaf|a/link/leaf|a/sub/back/leaf|a/sub/leaf|link/leaf")]
    [InlineData("**/", "a/|a/link/|a/sub/|a/sub/back/|link/")]
    [InlineData("**/link/leaf", "a/link/leaf|link/leaf")]
    [InlineData("link/**/leaf", "link/leaf|link/link/leaf|link/sub/back/leaf|link/sub/leaf")]
    public async Task GlobstarListsLinkTargetsOnlyForReachedSuffixes(string spelling, string expected)
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(spelling), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        using (var globMemory = new MemoryCapacity(scope, 0))
        {
            var glob = new GlobEvaluation(pattern, ShellPath.Root, globMemory, CancellationToken.None,
                ShellOptions.Default | ShellOption.Globstar);
            Assert.Equal(expected.Split('|'), await glob.EvaluateAsync(new RecursiveLinkListing()));
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    private sealed class RecursiveLinkListing : IFileTester
    {
        private static readonly IReadOnlyList<DirectoryEntry> Root =
            [new("a", FilePathKind.Directory), new("leaf", FilePathKind.File), new("link", FilePathKind.SymbolicLink)];

        private static readonly IReadOnlyList<DirectoryEntry> Branch =
            [new("sub", FilePathKind.Directory), new("leaf", FilePathKind.File), new("link", FilePathKind.SymbolicLink)];

        private static readonly IReadOnlyList<DirectoryEntry> Subdirectory =
            [new("leaf", FilePathKind.File), new("back", FilePathKind.SymbolicLink)];

        public Task<DirectoryListingResult> ListDirectoryAsync(string path) =>
            Task.FromResult(DirectoryListingResult.Success(path switch
            {
                "/" => Root,
                "/a" or "/link" or "/a/sub/back" or "/link/sub/back" => Branch,
                "/a/sub" or "/a/link" or "/link/sub" or "/link/link" => Subdirectory,
                _ => throw new InvalidOperationException("Unexpected recursive listing: " + path)
            }));

        public Task<bool> IsDirectoryAsync(string path) =>
            Task.FromResult(path is "/link" or "/a/link" or "/a/sub/back");
    }

    [Fact]
    public async Task GlobstarReusesTheLookupPathOfAMatchingDirectory()
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText("root//**/m*/leaf"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));

        var requests = new List<string>();
        var listing = new GlobListing(path =>
        {
            requests.Add(path);
            return path switch
            {
                "/root" => [new DirectoryEntry("match", FilePathKind.Directory)],
                "/root/match" => [new DirectoryEntry("leaf", FilePathKind.File)],
                _ => throw new InvalidOperationException("Unexpected listing: " + path)
            };
        });
        using (var globMemory = new MemoryCapacity(scope, 0))
        {
            var glob = new GlobEvaluation(pattern, ShellPath.Root, globMemory, CancellationToken.None,
                ShellOptions.Default | ShellOption.Globstar);
            Assert.Equal(["root//match/leaf"], await glob.EvaluateAsync(listing));
            Assert.Equal(["/root", "/root/match", "/root/match"], requests);
            Assert.Same(requests[1], requests[2]);
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task GlobstarChargesPendingPathsBeforeListingThem()
    {
        var governor = new MemoryGovernor(16 * 1024);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText("**/leaf"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        var entries = Enumerable.Range(0, 4096)
            .Select(index => new DirectoryEntry($"branch_{index:D4}", FilePathKind.Directory)).ToArray();
        var listing = new GlobListing(path => path == "/" ? entries
            : throw new InvalidOperationException("A pending path was listed before admission."));
        using (var globMemory = new MemoryCapacity(scope, 0))
        {
            var glob = new GlobEvaluation(pattern, ShellPath.Root, globMemory, CancellationToken.None,
                ShellOptions.Default | ShellOption.Globstar);
            await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => glob.EvaluateAsync(listing));
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobstarReturnsCompletedPathAllowanceBeforeALaterListing(bool cancel)
    {
        const int branchCount = 1024;
        var prefix = new string('d', 96);
        var branchPathPrefix = "/" + prefix;
        var entries = new List<DirectoryEntry> { new("tail", FilePathKind.Directory), new("leaf", FilePathKind.File) };
        for (var index = 0; index < branchCount; index++)
            entries.Add(new DirectoryEntry(prefix + index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture),
                FilePathKind.Directory));

        var governor = new MemoryGovernor(2 * 1024 * 1024);
        using var owner = governor.CreateScope();
        var budget = new EvaluationMemory(owner);
        using var paths = new MemoryCapacity(owner, 0);
        using var cancellation = new CancellationTokenSource();
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText("**/leaf"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, budget, out var pattern));

        var firstReserved = 0L;
        var visited = 0;
        var listing = new PendingGlobDirectory("/tail", path =>
        {
            if (path == "/")
                return entries;
            Assert.StartsWith(branchPathPrefix, path, StringComparison.Ordinal);
            if (visited++ == 0)
                firstReserved = governor.ReservedBytes;
            return [];
        });
        var operation = new GlobEvaluation(pattern, ShellPath.Root, paths, cancellation.Token,
            ShellOptions.Default | ShellOption.Globstar).EvaluateAsync(listing);
        var tailReserved = governor.ReservedBytes;
        Assert.False(operation.IsCompleted);
        if (cancel)
        {
            cancellation.Cancel();
            Assert.False(operation.IsCompleted);
            Assert.Equal(tailReserved, governor.ReservedBytes);
        }
        listing.Result.SetResult(DirectoryListingResult.Success([new("leaf", FilePathKind.File)]));
        if (cancel)
        {
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            Assert.Equal(cancellation.Token, failure.CancellationToken);
        }
        else
            Assert.Equal(["leaf", "tail/leaf"], await operation);

        Assert.Equal(branchCount, visited);
        Assert.True(firstReserved - tailReserved >= 256 * 1024,
            $"The frontier reserved {firstReserved:N0} bytes at the first listing and {tailReserved:N0} bytes at the final listing.");
        paths.Dispose();
        budget.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    private sealed class PendingGlobDirectory(string pendingPath, Func<string, IReadOnlyList<DirectoryEntry>> list) : IFileTester
    {
        public TaskCompletionSource<DirectoryListingResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<DirectoryListingResult> ListDirectoryAsync(string path) => path == pendingPath
            ? Result.Task : Task.FromResult(DirectoryListingResult.Success(list(path)));

        public Task<bool> IsDirectoryAsync(string path) => throw new InvalidOperationException("No link targets expected.");
    }

    [Fact]
    public async Task LongLiteralPrefixUsesOneLookupWithinLinearAllowance()
    {
        const int Count = 1024;
        var prefix = string.Concat(Enumerable.Repeat("a//", Count));
        var expectedLookup = string.Concat(Enumerable.Repeat("/a", Count));
        var governor = new MemoryGovernor(128 * 1024);
        using var scope = governor.CreateScope();
        var budget = new EvaluationMemory(scope);
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(prefix + "*"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, budget, out var pattern));
        using var globMemory = new MemoryCapacity(scope, 0);
        var glob = new GlobEvaluation(pattern, ShellPath.Root, globMemory, CancellationToken.None);
        var listed = new List<string>();
        var listing = new GlobListing(path =>
        {
            listed.Add(path);
            return [new DirectoryEntry("hit", FilePathKind.File)];
        });

        Assert.Equal(prefix + "hit", Assert.Single(await glob.EvaluateAsync(listing)));
        Assert.Equal(expectedLookup, Assert.Single(listed));
        globMemory.Dispose();
        budget.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("", "/")]
    [InlineData("😀//./", "/😀/.")]
    [InlineData("//😀///../", "/😀/..")]
    public async Task GlobSortOrdersFullPathsByUtf8WithALiteralPrefix(string prefix, string lookup)
    {
        string[] names = ["a", "aa", "\uE000", "\U00010000", "\U00010001"];
        var entries = names.Reverse().Select(name => new DirectoryEntry(name, FilePathKind.File)).ToArray();
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(prefix + "*"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        using var resultMemory = new MemoryCapacity(owner, 0);
        var listing = new GlobListing(path =>
        {
            Assert.Equal(lookup, path);
            return entries;
        });

        var result = await new GlobEvaluation(pattern, ShellPath.Root, resultMemory, CancellationToken.None).EvaluateAsync(listing);

        Assert.Equal(names.Select(name => prefix + name), result);
        resultMemory.Dispose();
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("*", FilePathKind.File, "")]
    [InlineData("*/", FilePathKind.Directory, "/")]
    public async Task TerminalGlobKeepsOnlyItsOutputSpelling(string spelling, FilePathKind kind, string suffix)
    {
        var directory = new ShellPath("/" + string.Join('/', Enumerable.Repeat(new string('d', 64), 12)));
        var governor = new MemoryGovernor(96 * 1024);
        using var scope = governor.CreateScope();
        var budget = new EvaluationMemory(scope);
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(spelling), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, budget, out var pattern));
        using var globMemory = new MemoryCapacity(scope, 0);
        var glob = new GlobEvaluation(pattern, directory, globMemory, CancellationToken.None);
        var entries = Enumerable.Range(0, 256)
            .Select(index => new DirectoryEntry($"entry_{index:D3}", kind)).ToArray();
        var listings = 0;
        var listing = new GlobListing(path =>
        {
            Assert.Equal(directory.Path, path);
            listings++;
            return entries.Reverse().ToArray();
        });

        Assert.Equal(entries.Select(entry => entry.Name + suffix), await glob.EvaluateAsync(listing));
        Assert.Equal(1, listings);
        globMemory.Dispose();
        budget.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task TerminalGlobResultReservationTracksReturnedPathWidth()
    {
        const int count = 16;
        const int extraChars = 48;
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText("item-*"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        var baseline = governor.ReservedBytes;
        var narrow = await ObserveResultAsync(ShellPath.Root, 0);
        var wide = await ObserveResultAsync(ShellPath.Root, extraChars);
        var deep = new ShellPath("/" + string.Join('/', Enumerable.Repeat(new string('d', 64), 8)));
        var longerLookup = await ObserveResultAsync(deep, 0);

        Assert.Equal(narrow, longerLookup);
        Assert.Equal((long)count * extraChars * sizeof(char), wide - narrow);
        Assert.Equal(baseline, governor.ReservedBytes);
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);

        async Task<long> ObserveResultAsync(ShellPath directory, int padding)
        {
            var suffix = new string('x', padding);
            var expected = Enumerable.Range(0, count).Select(index => $"item-{index:D2}" + suffix).ToArray();
            var entries = expected.Reverse().Select(name => new DirectoryEntry(name, FilePathKind.File)).ToArray();
            var listing = new GlobListing(path =>
            {
                Assert.Equal(directory.Path, path);
                return entries;
            });
            using var resultMemory = new MemoryCapacity(owner, 64);
            var glob = new GlobEvaluation(pattern, directory, resultMemory, CancellationToken.None);
            var before = resultMemory.Bytes;
            Assert.Equal(expected, await glob.EvaluateAsync(listing));
            Assert.Equal(resultMemory.Bytes, governor.ReservedBytes - baseline);
            return resultMemory.Bytes - before;
        }
    }

    [Fact]
    public async Task LiteralPrefixAdmissionRefusalPrecedesListing()
    {
        var governor = new MemoryGovernor(32 * 1024);
        using var scope = governor.CreateScope();
        var budget = new EvaluationMemory(scope);
        var prefix = string.Concat(Enumerable.Repeat("a/", 128));
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(prefix + "*"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, budget, out var pattern));
        using var globMemory = new MemoryCapacity(scope, 0);
        var glob = new GlobEvaluation(pattern, ShellPath.Root, globMemory, CancellationToken.None);
        budget.ReleaseUnusedCapacity();
        var listing = new GlobListing(_ => throw new InvalidOperationException("No listing expected."));
        using (governor.Reserve(governor.LimitBytes - governor.ReservedBytes))
            await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => glob.EvaluateAsync(listing));

        globMemory.Dispose();
        budget.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobIgnoreAdmitsOnlySurvivingTerminalPaths(bool keepMatches)
    {
        var governor = new MemoryGovernor(32 * 1024);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        var prefix = new string('p', 256) + "//";
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(prefix + "*"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
        var entries = Enumerable.Range(0, 4096)
            .Select(index => new DirectoryEntry($"discard_{index:D4}", FilePathKind.File)).ToList();
        string[] survivors = ["z.keep", "a.keep"];
        if (keepMatches)
            entries.AddRange(survivors.Select(name => new DirectoryEntry(name, FilePathKind.File)));

        var listing = new GlobListing(_ => entries);
        using (var resultMemory = new MemoryCapacity(scope, 0))
        using (var ignore = new GlobIgnorePatterns(ShellValue.FromText(prefix + "discard_*"), false, memory))
        {
            var glob = new GlobEvaluation(pattern, ShellPath.Root, resultMemory, CancellationToken.None);
            var result = await glob.EvaluateAsync(listing, ignore);
            if (keepMatches)
                Assert.Equal(survivors.Reverse().Select(name => prefix + name), result);
            else
                Assert.Empty(result);
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(@"dir/a\*", "dir/a*", "dir/ab", false)]
    [InlineData(@"dir/a\?", "dir/a?", "dir/ab", false)]
    [InlineData(@"dir/a\[", "dir/a[", "dir/a", false)]
    [InlineData("dir/Aé", "dir/aé", "dir/aÉ", true)]
    [InlineData("dir/item", "dir/item", "dir/item/", false)]
    [InlineData("dir/item/", "dir/item/", "dir/item", false)]
    public void GlobIgnoreLiteralComparisonsKeepEscapesAndPathSpelling(
        string pattern, string excluded, string retained, bool ignoreAsciiCase)
    {
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        using (var ignore = new GlobIgnorePatterns(ShellValue.FromText(pattern), ignoreAsciiCase, memory))
        {
            Assert.True(ignore.Excludes(excluded, CancellationToken.None));
            Assert.False(ignore.Excludes(retained, CancellationToken.None));
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(@"dir/a\*[xy]\?", "dir/a*x?", "dir/abx?", false)]
    [InlineData(@"dir/a[x]\*", "dir/ax*", "dir/axy", false)]
    [InlineData("DIR/Ä?", "dir/Ä\U0001F642", "dir/ä\U0001F642", true)]
    [InlineData("dir/only-tail*", "dir/only-tail", "dir/only", false)]
    public void ReachedGlobIgnoreWildcardKeepsTheDecodedPrefixAndSuffix(
        string pattern, string excluded, string retained, bool ignoreAsciiCase)
    {
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var scope = governor.CreateScope();
        using var cancellation = new CancellationTokenSource();
        var memory = new EvaluationMemory(scope);
        using (var ignore = new GlobIgnorePatterns(ShellValue.FromText(pattern), ignoreAsciiCase, memory))
        {
            Assert.True(ignore.Excludes(excluded, CancellationToken.None));
            Assert.False(ignore.Excludes(retained, CancellationToken.None));
            cancellation.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => ignore.Excludes(retained, cancellation.Token));
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void GlobIgnorePreservesRuleOrderThroughLiteralIndexAdmission(bool indexFits, bool ignoreAsciiCase)
    {
        var governor = new MemoryGovernor(128 * 1024);
        var counted = new CountingMemoryBudget(governor);
        using var scope = counted.CreateScope();
        var memory = new EvaluationMemory(scope);
        var terms = Enumerable.Range(0, 255).Select(index => $"fixture/term-{index:D3}").ToList();
        terms.AddRange(["fixture/leading", "fixture/[abcdefghijklmnopqrstuvwxyz]*", "fixture/after"]);
        using (var ignore = new GlobIgnorePatterns(ShellValue.FromText(string.Join(':', terms)), ignoreAsciiCase, memory))
        {
            for (var index = 0; index < 64; index++)
                Assert.False(ignore.Excludes("elsewhere/missing", CancellationToken.None));

            var before = governor.ReservedBytes;
            using (var held = indexFits ? null : scope.Reserve(governor.LimitBytes - before))
            {
                var calls = counted.AdmissionCalls;
                Assert.False(ignore.Excludes("elsewhere/missing", CancellationToken.None));
                Assert.True(counted.AdmissionCalls > calls);
                var after = governor.ReservedBytes - (held?.Bytes ?? 0);
                if (indexFits)
                    Assert.InRange(after, before + 1, 2 * before);
                else
                    Assert.Equal(before, after);
                calls = counted.AdmissionCalls;
                Assert.False(ignore.Excludes("elsewhere/second-miss", CancellationToken.None));
                Assert.Equal(calls, counted.AdmissionCalls);
            }

            var beforeWildcard = governor.ReservedBytes;
            for (var index = 0; index < 2; index++)
                Assert.True(ignore.Excludes("fixture/leading", CancellationToken.None));
            Assert.Equal(beforeWildcard, governor.ReservedBytes);
            for (var index = 0; index < 2; index++)
                Assert.True(ignore.Excludes("fixture/after", CancellationToken.None));
            // The authored wildcard precedes the final literal and prepares its bracket on the second visit.
            Assert.True(governor.ReservedBytes > beforeWildcard);
            Assert.Equal(ignoreAsciiCase, ignore.Excludes("fixture/AFTER", CancellationToken.None));
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GlobIgnoreRefundsDecodedDuplicatesWhenPublishingTheLiteralIndex(bool ignoreAsciiCase)
    {
        const string Path = "fixture/[tag]";
        const string Spelling = @"fixture/\[tag\]";
        var shorter = Observe(Spelling);
        var equivalent = ignoreAsciiCase ? "FIXTURE/[TAG]" : Path;
        var longer = Observe(string.Concat(equivalent.Select(character => "\\" + character)));
        Assert.True(longer.Before > shorter.Before);
        Assert.Equal(shorter.After, longer.After);

        (long Before, long After) Observe(string duplicate)
        {
            var governor = new MemoryGovernor(128 * 1024);
            using var scope = governor.CreateScope();
            var memory = new EvaluationMemory(scope);
            var terms = Enumerable.Range(0, 31).Select(index => $"fixture/term-{index:D2}").ToList();
            terms.AddRange([Spelling, duplicate]);
            long before, after;
            using (var ignore = new GlobIgnorePatterns(ShellValue.FromText(string.Join(':', terms)), ignoreAsciiCase, memory))
            {
                for (var index = 0; index < 64; index++)
                    Assert.False(ignore.Excludes("elsewhere/missing", CancellationToken.None));
                before = governor.ReservedBytes;
                Assert.True(ignore.Excludes(Path, CancellationToken.None));
                after = governor.ReservedBytes;
                Assert.False(ignore.Excludes("fixture/tag", CancellationToken.None));
            }
            memory.Finish(retainVariables: false);
            Assert.Equal(0, governor.ReservedBytes);
            return (before, after);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GlobIgnoreRefundsTheIndexWhenCanceledAfterBackingAdmission(bool ignoreAsciiCase)
    {
        var governor = new MemoryGovernor(128 * 1024);
        var counted = new CountingMemoryBudget(governor);
        using var scope = counted.CreateScope();
        using var cancellation = new CancellationTokenSource();
        var memory = new EvaluationMemory(scope);
        var terms = Enumerable.Range(0, 256).Select(index => $"fixture/term-{index:D3}");
        using (var ignore = new GlobIgnorePatterns(ShellValue.FromText(string.Join(':', terms)), ignoreAsciiCase, memory))
        {
            for (var index = 0; index < 64; index++)
                Assert.False(ignore.Excludes("elsewhere/missing", CancellationToken.None));

            var prepared = governor.ReservedBytes;
            counted.ReservationUpdated += CancelAfterBackingAdmission;
            Assert.ThrowsAny<OperationCanceledException>(
                () => ignore.Excludes("elsewhere/missing", cancellation.Token));
            counted.ReservationUpdated -= CancelAfterBackingAdmission;
            Assert.True(governor.ReservedBytes > prepared);

            void CancelAfterBackingAdmission()
            {
                if (governor.ReservedBytes > prepared)
                    cancellation.Cancel();
            }
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void FoldedGlobIgnoreIndexPreservesNonAsciiBytesAcrossHashBlocks()
    {
        var governor = new MemoryGovernor(128 * 1024);
        var counted = new CountingMemoryBudget(governor);
        using var scope = counted.CreateScope();
        using var preparation = new CancellationTokenSource();
        var memory = new EvaluationMemory(scope);
        var authored = "fixture/" + new string('A', 247) + "ÉZ@";
        var subject = "fixture/" + new string('a', 247) + "Éz@";
        var accentsDiffer = subject[..^3] + "éz@";
        var punctuationDiffers = subject[..^1] + "\u0060";
        var terms = Enumerable.Range(0, 31).Select(index => $"fixture/term-{index:D2}").Append(authored);
        using (var ignore = new GlobIgnorePatterns(ShellValue.FromText(string.Join(':', terms)), true, memory))
        {
            for (var index = 0; index < 64; index++)
                Assert.False(ignore.Excludes("elsewhere/missing", preparation.Token));

            var before = counted.AdmissionCalls;
            Assert.False(ignore.Excludes("elsewhere/missing", preparation.Token));
            Assert.True(counted.AdmissionCalls > before);
            preparation.Cancel();

            Assert.True(ignore.Excludes(subject, CancellationToken.None));
            Assert.False(ignore.Excludes(accentsDiffer, CancellationToken.None));
            Assert.False(ignore.Excludes(punctuationDiffers, CancellationToken.None));
            Assert.ThrowsAny<OperationCanceledException>(() => ignore.Excludes(subject, preparation.Token));
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void GlobIgnoreReturnsDecodedBackingForAnIncompleteEntry()
    {
        var basename = "fixture" + new string('x', 320);
        var terminalOnly = Observe(@"abc\", basename + "abc", excluded: false);
        var discarded = Observe(@"\bc\", basename + "bc", excluded: false);
        var complete = Observe(@"\bcd", basename + "bcd", excluded: true);

        Assert.Equal(terminalOnly, discarded);
        Assert.True(complete > discarded);

        long Observe(string suffix, string correspondingPath, bool excluded)
        {
            var governor = new MemoryGovernor(128 * 1024);
            using var scope = governor.CreateScope();
            var memory = new EvaluationMemory(scope);
            long retained;
            try
            {
                using var ignore = new GlobIgnorePatterns(ShellValue.FromText(@"\drop:" + basename + suffix), false, memory);
                Assert.True(ignore.Excludes("drop", CancellationToken.None));
                retained = governor.ReservedBytes;
                Assert.Equal(excluded, ignore.Excludes(correspondingPath, CancellationToken.None));
            }
            finally { memory.Finish(retainVariables: false); }
            Assert.Equal(0, governor.ReservedBytes);
            return retained;
        }
    }

    [Theory]
    [InlineData("a", 256, false)]
    [InlineData("a", 257, true)]
    [InlineData("é", 128, false)]
    [InlineData("é", 129, true)]
    [InlineData("界", 85, false)]
    [InlineData("界", 86, true)]
    [InlineData("𐐷", 64, false)]
    [InlineData("𐐷", 65, true)]
    public void GlobIgnoreChargesTheReusablePathBufferOnlyBeyondTheUtf8Boundary(
        string character, int count, bool usesReusableBuffer)
    {
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        var path = string.Concat(Enumerable.Repeat(character, count));
        using (var ignore = new GlobIgnorePatterns(ShellValue.FromText(path + ":a?"), false, memory))
        {
            Assert.False(ignore.Excludes("miss", CancellationToken.None));
            var prepared = governor.ReservedBytes;
            Assert.True(ignore.Excludes(path, CancellationToken.None));

            var reached = governor.ReservedBytes;
            Assert.Equal(usesReusableBuffer, reached > prepared);
            Assert.False(ignore.Excludes(path[..^character.Length] + "x", CancellationToken.None));
            Assert.True(ignore.Excludes("ab", CancellationToken.None));
            Assert.Equal(reached, governor.ReservedBytes);
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void GlobIgnoreCachedBracketsRespectMemberOrderAtSeparators()
    {
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        using (var ignore = new GlobIgnorePatterns(ShellValue.FromText("a[xxxxxxxxxxxxxxxxxy/]*"), false, memory))
        {
            Assert.True(ignore.Excludes("ax/leaf", CancellationToken.None));
            Assert.False(ignore.Excludes("ay/leaf", CancellationToken.None));
            Assert.False(ignore.Excludes("a/leaf", CancellationToken.None));
            Assert.True(ignore.Excludes("ax/other", CancellationToken.None));
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GlobIgnoreSettlesDeepListGroups(bool fits)
    {
        const int Depth = 4096;
        var governor = new MemoryGovernor(fits ? 64 * 1024 : 1024);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        var spelling = new string('[', Depth) + "keep:middle" + new string(']', Depth) + ":drop";
        using (var filter = new GlobIgnorePatterns(ShellValue.FromText(spelling), false, memory))
        {
            if (fits)
            {
                Assert.True(filter.Excludes("drop", CancellationToken.None));
                Assert.True(governor.PeakBytes - governor.ReservedBytes >= Depth);
            }
            else
            {
                Assert.Throws<MemoryBudgetExceededException>(() => filter.Excludes("drop", CancellationToken.None));
                Assert.True(governor.ReservedBytes < 512);
            }
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void GlobIgnoreReusesBoundariesOnEqualByteAssignments()
    {
        const string Spelling = "\"left:$(case a in a) printf \"left:middle:right\";; esac):right\":drop";
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        var state = new EvaluationState(Syntax.Parser.Parse(":"), ShellPath.Root, inheritedDescriptorTable: null);
        state.SetShellMemory(memory);

        state.RefreshGlobIgnore(ShellValue.FromText(Spelling));
        var ranges = Assert.IsAssignableFrom<IReadOnlyList<Range>>(state.GlobIgnoreRanges);
        var separator = Spelling.LastIndexOf(':');
        Assert.Equal(new[] { 0..separator, (separator + 1)..Spelling.Length }, ranges);
        state.RefreshGlobIgnore(ShellValue.FromText(Spelling));
        Assert.Same(ranges, state.GlobIgnoreRanges);

        state.RefreshGlobIgnore(ShellValue.FromText("drop"));
        Assert.Null(state.GlobIgnoreRanges);
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public void GlobIgnoreKeepsTheSelectedBindingWhenRangePreparationIsRefused()
    {
        var spelling = ShellValue.FromText("\"$( : )\":keep");
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var scope = governor.CreateScope();
        var memory = new EvaluationMemory(scope);
        var state = new EvaluationState(Syntax.Parser.Parse(":"), ShellPath.Root, inheritedDescriptorTable: null);
        state.SetShellMemory(memory);
        var variables = Variables.CreateEmpty();
        variables.RebindShellState(state);

        Assert.True(variables.TrySetScalar(Variables.GlobIgnoreName, ShellValue.FromText("drop")));
        state.SetOption(ShellOption.Dotglob, false);
        using (governor.Reserve(governor.LimitBytes - governor.ReservedBytes - 1024))
            Assert.Throws<MemoryBudgetExceededException>(() => variables.TrySetScalar(Variables.GlobIgnoreName, spelling));

        Assert.True(variables.TryGetExpansionValue(Variables.GlobIgnoreName, out var selected));
        Assert.Equal(spelling, selected);
        Assert.Equal(spelling, state.GlobIgnore);
        Assert.Null(state.GlobIgnoreRanges);
        Assert.True(state.HasOption(ShellOption.Dotglob));

        Assert.True(variables.TrySetScalar(Variables.GlobIgnoreName, spelling));
        Assert.NotNull(state.GlobIgnoreRanges);
        using (var filter = new GlobIgnorePatterns(state.GlobIgnore, false, memory) { PreparedRanges = state.GlobIgnoreRanges })
        {
            Assert.True(filter.Excludes("keep", CancellationToken.None));
            Assert.False(filter.Excludes("drop", CancellationToken.None));
        }
        memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobSortAdmitsItsResultArrayAfterAllCandidates(bool canAdmitResult)
    {
        var governor = new MemoryGovernor(4 * 1024 * 1024);
        using var scope = governor.CreateScope();
        var budget = new EvaluationMemory(scope);
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText("*"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, budget, out var pattern));
        using var globMemory = new MemoryCapacity(scope, 0);
        var glob = new GlobEvaluation(pattern, ShellPath.Root, globMemory, CancellationToken.None);
        var entries = Enumerable.Range(0, 4096)
            .Reverse().Select(index => new DirectoryEntry($"entry_{index:D4}", FilePathKind.File)).ToArray();
        using var held = governor.Reserve(0);
        var observed = new CompletedListing(entries, () =>
        {
            globMemory.ReleaseUnusedCapacity();
            // Leave room for the result and one prepaid growth increment in the success case.
            var allowance = canAdmitResult ? 96 * 1024 : 4096;
            held.Resize(governor.LimitBytes - governor.ReservedBytes - allowance);
        });

        var listing = new GlobListing(_ => observed);
        if (canAdmitResult)
        {
            var paths = await glob.EvaluateAsync(listing);
            Assert.Equal(entries.Reverse().Select(entry => entry.Name), paths);
        }
        else
            await Assert.ThrowsAsync<MemoryBudgetExceededException>(() => glob.EvaluateAsync(listing));
        Assert.True(held.Bytes > 0);
        globMemory.Dispose();
        budget.Finish(retainVariables: false);
        held.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GlobRetiresEachCompletedRootBeforeTheNextLookup(bool recursive)
    {
        const int AdditionalWidth = 192;
        var shortRoot = await ObserveAsync("branch");
        var longRoot = await ObserveAsync("branch" + new string('x', AdditionalWidth));

        // The live root owns both the lookup path and the output spelling.
        const long PathDelta = 4L * AdditionalWidth;
        Assert.Equal((PathDelta, recursive ? PathDelta : 0L, 0L),
            (longRoot.AtRoot - shortRoot.AtRoot, longRoot.AtChild - shortRoot.AtChild,
                longRoot.AtSibling - shortRoot.AtSibling));
        Assert.True(longRoot.ReservedAtSibling - shortRoot.ReservedAtSibling < PathDelta);

        async Task<(long AtRoot, long AtChild, long AtSibling, long ReservedAtSibling)> ObserveAsync(string branch)
        {
            var governor = new MemoryGovernor(128 * 1024);
            using var scope = governor.CreateScope();
            var memory = new EvaluationMemory(scope);
            using var paths = new MemoryCapacity(scope, 0);
            var patternText = recursive ? "fixed/*/**/leaf" : "*/leaf";
            var patternWord = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(patternText), false)]);
            Assert.True(GlobPattern.TryFromExpandedWord(patternWord, memory, out var pattern));
            var glob = new GlobEvaluation(pattern, new ShellPath("/work"), paths, CancellationToken.None,
                ShellOptions.Default | ShellOption.Globstar);
            var firstLookup = recursive ? "/work/fixed" : "/work";
            var rootLookup = firstLookup + "/" + branch;
            var childLookup = rootLookup + "/child";
            var siblingLookup = firstLookup + "/sibling";
            var observed = new List<string>();
            long atRoot = 0, atChild = 0, atSibling = 0, reservedAtSibling = 0;
            var listing = new GlobListing(path =>
            {
                observed.Add(path);
                if (path == firstLookup)
                    return [new DirectoryEntry(branch, FilePathKind.Directory), new DirectoryEntry("sibling", FilePathKind.Directory)];
                if (path == rootLookup)
                {
                    atRoot = paths.Bytes;
                    return recursive ? [new DirectoryEntry("child", FilePathKind.Directory)] : [];
                }
                if (recursive && path == childLookup)
                {
                    atChild = paths.Bytes;
                    return [];
                }
                Assert.Equal(siblingLookup, path);
                atSibling = paths.Bytes;
                reservedAtSibling = governor.ReservedBytes;
                return [new DirectoryEntry("leaf", FilePathKind.File)];
            });

            var result = await glob.EvaluateAsync(listing);

            Assert.Equal(recursive ? "fixed/sibling/leaf" : "sibling/leaf", Assert.Single(result));
            string[] expectedLookups = recursive
                ? [firstLookup, rootLookup, childLookup, siblingLookup]
                : [firstLookup, rootLookup, siblingLookup];
            Assert.Equal(expectedLookups, observed);
            paths.Dispose();
            memory.Finish(retainVariables: false);
            Assert.Equal(0, governor.ReservedBytes);
            return (atRoot, atChild, atSibling, reservedAtSibling);
        }
    }

    [Fact]
    public void AbsoluteGlobSharesLookupAndOutputForEachIntermediatePath()
    {
        const int Count = 128;
        var prefix = "/" + new string('p', 4096);
        var names = Enumerable.Range(0, Count).Select(index => $"d{index:D4}" + new string('x', 4096)).ToArray();
        var children = names.Reverse().Select(name => new DirectoryEntry(name, FilePathKind.Directory)).ToArray();
        DirectoryEntry[] leaf = [new("leaf", FilePathKind.File)];
        var expectedLookups = new[] { prefix }.Concat(names.Reverse().Select(name => prefix + "/" + name)).ToArray();
        var expectedOutput = names.Select(name => prefix + "/" + name + "/leaf").ToArray();
        var lookups = new List<string>(Count + 1);
        var listing = new GlobListing(path =>
        {
            lookups.Add(path);
            return path == prefix ? children : leaf;
        });

        using var patternBudget = new MemoryGovernor(TestMemoryBudget.EvaluationBytes).CreateScope();
        var parserMemory = new EvaluationMemory(patternBudget);
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(prefix + "/d*/leaf"), false)]);
        Assert.True(GlobPattern.TryFromExpandedWord(word, parserMemory, out var pattern));

        Run();
        var allocated = AllocationAssert.MeasureAllocatedBytes(Run, iterations: 1).Median;
        Assert.True(allocated <= 5_200_000, $"Absolute glob candidates allocated {allocated:N0} bytes.");

        void Run()
        {
            lookups.Clear();
            var governor = new MemoryGovernor(16 * 1024 * 1024);
            using var owner = governor.CreateScope();
            using var paths = new MemoryCapacity(owner, 0);
            var glob = new GlobEvaluation(pattern, ShellPath.Root, paths, CancellationToken.None);
            var completion = glob.EvaluateAsync(listing);

            Assert.True(completion.IsCompletedSuccessfully);
            Assert.Equal(expectedOutput, completion.Result);
            Assert.Equal(expectedLookups, lookups);
            paths.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
        }
    }

    [Fact]
    public void DotComponentRunsKeepRawLookupsWithLinearPathAllocation()
    {
        var shortRun = Measure(64);
        var longRun = Measure(256);
        Assert.True(longRun <= 5 * shortRun,
            $"Quadrupling the dot run grew allocation from {shortRun:N0} to {longRun:N0} bytes.");

        static long Measure(int pairs)
        {
            var authored = "assets/*" + string.Concat(Enumerable.Repeat("/.//..", pairs)) + "/leaf";
            var suffix = string.Concat(Enumerable.Repeat("/./..", pairs));
            const string Initial = "/work/assets";
            var terminal = Initial + "/child" + suffix;
            var expected = "assets/child" + suffix + "/leaf";
            DirectoryEntry[] directories = [new("child", FilePathKind.Directory)];
            DirectoryEntry[] files = [new("leaf", FilePathKind.File)];
            var requests = new List<string>(2);
            var listing = new GlobListing(path =>
            {
                requests.Add(path);
                return path == Initial ? directories : files;
            });
            Run();
            return AllocationAssert.MeasureAllocatedBytes(Run, iterations: 1).Median;

            void Run()
            {
                requests.Clear();
                var governor = new MemoryGovernor(4 * 1024 * 1024);
                using var owner = governor.CreateScope();
                var memory = new EvaluationMemory(owner);
                using var paths = new MemoryCapacity(owner, 0);
                var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(authored), false)]);
                Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));
                var glob = new GlobEvaluation(pattern, new ShellPath("/work"), paths, CancellationToken.None);
                var completion = glob.EvaluateAsync(listing);

                Assert.True(completion.IsCompletedSuccessfully);
                Assert.Equal(expected, Assert.Single(completion.Result));
                Assert.Equal([Initial, terminal], requests);
                paths.Dispose();
                memory.Finish(retainVariables: false);
                Assert.Equal(0, governor.ReservedBytes);
            }
        }
    }

    [Theory]
    [InlineData("/work/assets/", false)]
    [InlineData("/work//assets/", false)]
    [InlineData("assets/", false)]
    [InlineData("/work/assets/", true)]
    public async Task DotComponentRunsPreserveLookupAndDisplayOwnership(string prefix, bool terminal)
    {
        const string LookupPrefix = "/work/assets";
        const int ShortRun = 4;
        const int LongRun = 64;
        var shortRun = await Run(ShortRun);
        var longRun = await Run(LongRun);
        var extraSpellingBytes = (LongRun - ShortRun) * 2 * "/./..".Length;
        Assert.Equal(extraSpellingBytes, longRun.ResultBytes - shortRun.ResultBytes);
        if (!terminal)
            Assert.Equal(2 * extraSpellingBytes, longRun.ListingBytes - shortRun.ListingBytes);

        async Task<(long ListingBytes, long ResultBytes)> Run(int pairs)
        {
            var dotRun = string.Concat(Enumerable.Repeat("/./..", pairs));
            var authoredDotRun = string.Concat(Enumerable.Repeat("/.//..", pairs));
            var suffix = terminal ? "/" : "/leaf";
            var output = prefix + "child" + dotRun + suffix;
            var childLookup = LookupPrefix + "/child" + dotRun;
            var governor = new MemoryGovernor(64 * 1024);
            using var owner = governor.CreateScope();
            var memory = new EvaluationMemory(owner);
            using var paths = new MemoryCapacity(owner, 0);
            var word = new ExpandedWord([
                new ExpandedSegment(ShellValue.FromText(prefix + "*"), isGlobQuoted: false),
                new ExpandedSegment(ShellValue.FromText(authoredDotRun + suffix), isGlobQuoted: true)
            ]);
            Assert.True(GlobPattern.TryFromExpandedWord(word, memory, out var pattern));

            DirectoryEntry[] directories = [new("child", FilePathKind.Directory)];
            DirectoryEntry[] files = [new("leaf", FilePathKind.File)];
            var listingBytes = 0L;
            var requests = new List<string>(2);
            var listing = new GlobListing(path =>
            {
                requests.Add(path);
                if (path == LookupPrefix)
                    return directories;
                listingBytes = paths.Bytes;
                return files;
            });
            var glob = new GlobEvaluation(pattern, new ShellPath("/work"), paths, CancellationToken.None);
            Assert.Equal(output, Assert.Single(await glob.EvaluateAsync(listing)));
            Assert.Equal(terminal ? [LookupPrefix] : [LookupPrefix, childLookup], requests);
            var resultBytes = paths.Bytes;

            paths.Dispose();
            memory.Finish(retainVariables: false);
            Assert.Equal(0, governor.ReservedBytes);
            return (listingBytes, resultBytes);
        }
    }

    private sealed class CompletedListing(DirectoryEntry[] entries, Action onCompleted) : IReadOnlyList<DirectoryEntry>
    {
        public int Count => entries.Length;
        public DirectoryEntry this[int index] => entries[index];

        public IEnumerator<DirectoryEntry> GetEnumerator()
        {
            foreach (var entry in entries)
                yield return entry;
            onCompleted();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class GlobListing(Func<string, IReadOnlyList<DirectoryEntry>> list) : IFileTester
    {
        public Task<DirectoryListingResult> ListDirectoryAsync(string path) => Task.FromResult(DirectoryListingResult.Success(list(path)));

        public Task<bool> IsDirectoryAsync(string path) => throw new InvalidOperationException("No link targets expected.");
    }

    [Theory]
    [InlineData("[", false)]
    [InlineData("[abc", false)]
    [InlineData("]/[", false)]
    [InlineData("dir[/file]", false)]
    [InlineData("[a]", true)]
    [InlineData("[[]", true)]
    [InlineData("[*", true)]
    [InlineData("[?", true)]
    [InlineData("dir/*", true)]
    public void RequiresExpansion_RejectsUnclosedBracketComponents(string pattern, bool expected)
    {
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(pattern), isGlobQuoted: false)]);

        Assert.Equal(expected, GlobPattern.RequiresExpansion(word));
        var budget = new EvaluationMemory(new global::Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.EvaluationBytes));
        Assert.True(GlobPattern.TryFromExpandedWord(word, budget, out var parsed));
        Assert.Equal(expected, PathComponents(parsed).Any(component => IsActive(parsed, component)));
    }

    [Theory]
    [InlineData("FF", false)]
    [InlineData("FF5B", false)]
    [InlineData("FF5B615D", true)]
    [InlineData("FF2A", true)]
    [InlineData("FF5B2F5D", false)]
    public void RequiresExpansion_InspectsRawBytes(string hex, bool expected)
    {
        var word = new ExpandedWord(
            [new ExpandedSegment(ShellValue.FromBytes(Convert.FromHexString(hex)), isGlobQuoted: false)]);

        Assert.Equal(expected, GlobPattern.RequiresExpansion(word));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("?")]
    [InlineData("[a]")]
    public void RequiresExpansion_PreservesQuotedMetacharacters(string pattern)
    {
        var word = new ExpandedWord([new ExpandedSegment(ShellValue.FromText(pattern), isGlobQuoted: true)]);

        Assert.False(GlobPattern.RequiresExpansion(word));
        var budget = new EvaluationMemory(new global::Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.EvaluationBytes));
        Assert.True(GlobPattern.TryFromExpandedWord(word, budget, out var parsed));
        Assert.DoesNotContain(PathComponents(parsed), component => IsActive(parsed, component));
    }

    [Theory]
    [InlineData("[", "a", false, "]", true)]
    [InlineData("[", "a", true, "]", true)]
    [InlineData("[", "]", true, "", false)]
    [InlineData("[", "/", true, "]", false)]
    [InlineData("[", "/", false, "]", false)]
    [InlineData("[", "*", true, "", false)]
    public void RequiresExpansion_PreservesBoundariesAcrossSegments(
        string prefix, string middle, bool quoted, string suffix, bool expected)
    {
        var word = new ExpandedWord([
            new ExpandedSegment(ShellValue.FromText(prefix), isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromText(middle), isGlobQuoted: quoted),
            new ExpandedSegment(ShellValue.FromText(suffix), isGlobQuoted: false)]);

        Assert.Equal(expected, GlobPattern.RequiresExpansion(word));
        var budget = new EvaluationMemory(new global::Lokad.Bash.Memory.MemoryGovernor(TestMemoryBudget.EvaluationBytes));
        Assert.True(GlobPattern.TryFromExpandedWord(word, budget, out var parsed));
        Assert.Equal(expected, PathComponents(parsed).Any(component => IsActive(parsed, component)));
    }

    [Theory]
    [InlineData("[", "]", true)]
    [InlineData("[", "", false)]
    [InlineData("[", "/]", false)]
    [InlineData("", "*", true)]
    public void RequiresExpansion_InspectsOperatorsWithoutDecodingLiteralBytes(
        string prefix, string suffix, bool expected)
    {
        var word = new ExpandedWord([
            new ExpandedSegment(ShellValue.FromText(prefix), isGlobQuoted: false),
            new ExpandedSegment(ShellValue.FromBytes(new byte[] { 0xff }), isGlobQuoted: true),
            new ExpandedSegment(ShellValue.FromText(suffix), isGlobQuoted: false)]);

        Assert.Equal(expected, GlobPattern.RequiresExpansion(word));
    }

    private static IEnumerable<Range> PathComponents(GlobPattern pattern)
    {
        var cursor = 0;
        while (pattern.TryReadPathComponent(ref cursor, out var component))
            yield return component;
    }

    private static bool IsActive(GlobPattern pattern, Range component) =>
        GlobPattern.RequiresExpansion(pattern.Pattern.AsSpan(component), pattern.GetMask(component));
}
