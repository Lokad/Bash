using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests;

public sealed class PathPruningTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeepsFirstEquivalentCandidateAndPreservesEncounterOrder(bool pruneDescendants)
    {
        var host = new TestOperationVisitor([]);
        var leaf = Candidate("/a/leaf/");
        var sibling = Candidate("/ab/leaf");
        var parent = Candidate("/a");
        var other = Candidate("/z");
        for (var index = 0; index < (pruneDescendants ? 3 : 2); index++)
            host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));

        var result = await PathResolution.PruneCreatePathsAsync(host,
            [leaf, sibling, leaf, Candidate("/a//./leaf"), other, parent, Candidate("/z/.")],
            pruneDescendants, CancellationToken.None);

        ResolvedPath[] expected = pruneDescendants ? [sibling, other, parent] : [leaf, sibling, other, parent];
        Assert.Equal(expected, result);
        Assert.Equal(pruneDescendants ? ["/a//./leaf", "/z/.", "/a/leaf/"] : new[] { "/a//./leaf", "/z/." },
            host.PathInfoRequests.Select(path => path.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedNoncanonicalLookupIsValidatedAtEachOccurrence(bool pruneDescendants)
    {
        var host = new TestOperationVisitor([]);
        var first = Candidate("/a");
        var second = Candidate("/b");
        var alias = Candidate("/a/.");
        var interleaved = Candidate("/b//.");
        for (var index = 0; index < 3; index++)
            host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));

        var selected = await PathResolution.PruneCreatePathsAsync(host,
            [first, first, second, alias, interleaved, first, alias, second],
            pruneDescendants, CancellationToken.None);

        Assert.Equal([first, second], selected);
        Assert.Equal([alias.Lookup, interleaved.Lookup, alias.Lookup], host.PathInfoRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedLookupCanFailAfterAnEarlierSuccess(bool providerFailure)
    {
        var host = new TestOperationVisitor([]);
        var alias = Candidate("/a/.");
        var other = Candidate("/b/.");
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));
        var denied = new OperationError("lookup denied\n") { Kind = OperationErrorKind.PermissionDenied };
        if (providerFailure)
            host.EnqueuePathInfoError(denied);
        else
            host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Missing));

        var error = await Assert.ThrowsAsync<ShellPathInfoException>(() => PathResolution.PruneCreatePathsAsync(
            host, [Candidate("/a"), Candidate("/b"), alias, other, alias, Candidate("/b//.")],
            pruneDescendants: true, CancellationToken.None));

        Assert.Equal(alias.Lookup, error.Path);
        Assert.Equal(providerFailure ? OperationErrorKind.PermissionDenied : OperationErrorKind.NotFound, error.Error.Kind);
        if (providerFailure)
            Assert.Equal(denied, error.Error);
        Assert.Equal([alias.Lookup, other.Lookup, alias.Lookup], host.PathInfoRequests);
    }

    [Fact]
    public async Task CancellationBetweenIdenticalLookupsStopsBeforeRevalidation()
    {
        using var cancellation = new CancellationTokenSource();
        await using var host = new MockFileSystem
        {
            AfterGetPathInfo = (_, _) =>
            {
                cancellation.Cancel();
                return Task.CompletedTask;
            }
        };
        host.AddDirectory("/a");
        var alias = Candidate("/a/.");

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PathResolution.PruneCreatePathsAsync(
            host, [Candidate("/a"), alias, alias], pruneDescendants: true, cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(alias.Lookup, Assert.Single(Assert.Single(host.PathInfoBatches).Paths));
    }

    [Fact]
    public async Task RootCoversOrdinaryDescendantsButCannotCrossDotDot()
    {
        var host = new TestOperationVisitor([]);
        var root = Candidate("/");
        var crossesLink = Candidate("/a/../outside");
        var boundary = Candidate("/a/..");
        var equivalent = Candidate("/a//./../outside/");
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));

        var result = await PathResolution.PruneCreatePathsAsync(host,
            [Candidate("/ordinary/leaf"), crossesLink, Candidate("/outside"), equivalent, root, boundary],
            pruneDescendants: true, CancellationToken.None);

        Assert.Equal(new[] { root, boundary }, result);
        Assert.Equal(new[] { "/a//./../outside/", "/a/../outside" }, host.PathInfoRequests.Select(path => path.Path));

        host.PathInfoRequests.Clear();
        result = await PathResolution.PruneCreatePathsAsync(host,
            [Candidate("/ordinary/leaf"), crossesLink, Candidate("/outside"), root],
            pruneDescendants: true, CancellationToken.None);
        Assert.Equal(new[] { crossesLink, root }, result);
        Assert.Empty(host.PathInfoRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingDiscardedTraversalKeepsItsOwnLookup(bool equivalent)
    {
        var host = new TestOperationVisitor([]);
        var parent = Candidate("/a");
        var discarded = equivalent ? Candidate("/a/.") : Candidate("/a/leaf/");
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Missing));

        var error = await Assert.ThrowsAsync<ShellPathInfoException>(() => PathResolution.PruneCreatePathsAsync(
            host, [parent, discarded], pruneDescendants: !equivalent, CancellationToken.None));

        Assert.Equal(OperationErrorKind.NotFound, error.Error.Kind);
        Assert.Equal(discarded.Lookup, Assert.Single(host.PathInfoRequests));
    }

    [Fact]
    public async Task DeepTraversalRecognizesParentsOnlyAfterTheLastDotDot()
    {
        var host = new TestOperationVisitor([]);
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));
        var stem = string.Concat(Enumerable.Repeat("/component", 20));
        var ordinaryParent = Candidate(stem);
        var crossesLink = Candidate(stem + "/../leaf");
        var twoSteps = Candidate(stem + "/../../leaf");
        var suffixParent = Candidate(stem + "/../../kept");
        var similarSibling = Candidate(stem + "Suffix/leaf");
        var independent = Enumerable.Range(0, 12).Select(index => Candidate(stem + $"Sibling{index}/other/leaf")).ToArray();
        var result = await PathResolution.PruneCreatePathsAsync(host,
            [.. independent, Candidate(stem + "/leaf"), twoSteps, Candidate(stem + "/../../kept/child/"),
                similarSibling, ordinaryParent, crossesLink, suffixParent],
            pruneDescendants: true, CancellationToken.None);

        Assert.Equal([.. independent, twoSteps, similarSibling, ordinaryParent, crossesLink, suffixParent], result);
        Assert.Equal(stem + "/../../kept/child/", Assert.Single(host.PathInfoRequests).Path);
    }

    [Fact]
    public async Task DeepPruningRequiresAnExactOrdinalAncestor()
    {
        var host = new TestOperationVisitor([]);
        var stem = string.Concat(Enumerable.Repeat("/component", 20));
        var independent = Enumerable.Range(0, 12).Select(index => Candidate(stem + $"Sibling{index}/other/leaf"));
        // Because the index is only a filter, the equal fingerprints of "Aa" and "BB" do not imply ancestry.
        ResolvedPath[] candidates = [.. independent, Candidate(stem + "/Aa"), Candidate(stem + "/BB/branch/leaf")];

        var result = await PathResolution.PruneCreatePathsAsync(host, candidates, pruneDescendants: true,
            CancellationToken.None);

        Assert.Equal(candidates, result);
        Assert.Empty(host.PathInfoRequests);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeepPruningPreservesInterleavedValidationOrder(bool reject, bool providerFailure)
    {
        var allowance = new MemoryGovernor(0);
        var host = new TestOperationVisitor([]) { MemoryBudget = allowance };
        var stem = string.Concat(Enumerable.Repeat("/component", 20));
        var parent = Candidate(stem);
        var other = Candidate("/other");
        var accepted = Candidate(stem + "/branch/inner/leaf/");
        var selected = Candidate(stem + "/branch/inner/second/.");
        var later = Candidate(stem + "/branch/inner/third/");
        var independent = Enumerable.Range(0, 12).Select(index => Candidate(stem + $"Sibling{index}/other/leaf")).ToArray();
        ResolvedPath[] candidates = [.. independent, accepted, parent, selected, other, Candidate(stem + "/."),
            later, Candidate("/other//.")];
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));
        host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));
        var error = new OperationError("lookup denied\n") { Kind = OperationErrorKind.PermissionDenied };
        if (providerFailure)
            host.EnqueuePathInfoError(error);
        else
            host.EnqueuePathInfo(FilePathInfo.FromKind(reject ? FilePathKind.Missing : FilePathKind.Directory));
        if (!reject)
            host.EnqueuePathInfo(FilePathInfo.FromKind(FilePathKind.Directory));

        var selection = PathResolution.PruneCreatePathsAsync(host, candidates, pruneDescendants: true, CancellationToken.None);

        if (reject)
        {
            var failure = await Assert.ThrowsAsync<ShellPathInfoException>(() => selection);
            Assert.Equal(selected.Lookup, failure.Path);
            if (providerFailure)
                Assert.Equal(error, failure.Error);
            else
                Assert.Equal(OperationErrorKind.NotFound, failure.Error.Kind);
        }
        else
            Assert.Equal([.. independent, parent, other], await selection);

        Assert.Equal(reject ? [stem + "/.", "/other//.", accepted.Lookup.Path, selected.Lookup.Path]
            : new[] { stem + "/.", "/other//.", accepted.Lookup.Path, selected.Lookup.Path, later.Lookup.Path },
            host.PathInfoRequests.Select(path => path.Path));
        Assert.All(host.PathInfoBatches, batch => Assert.Single(batch));
        Assert.Equal(0, allowance.PeakBytes);
    }

    [Fact]
    public async Task CancellationPreventsValidationAndSelection()
    {
        var host = new TestOperationVisitor([]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PathResolution.PruneCreatePathsAsync(
            host, [Candidate("/a/"), Candidate("/")], pruneDescendants: true, cancellation.Token));
        Assert.Empty(host.PathInfoRequests);
    }

    private static ResolvedPath Candidate(string spelling) => PathResolution.ResolveArgument(spelling, ShellPath.Root);
}
