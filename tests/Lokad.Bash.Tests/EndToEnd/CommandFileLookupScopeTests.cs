using System.Collections.Concurrent;
using Lokad.Bash.Files;

namespace Lokad.Bash.Tests.EndToEnd;

public sealed class CommandFileLookupScopeTests
{
    [Fact]
    public async Task SharesLookupScopeAcrossArgumentsAndRedirections()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var host = new LookupHost();
        host.AddFile("/tree/a/a.txt", "");
        host.AddFile("/tree/b/b.txt", "");
        host.AddFile("/tree/source.in", "");
        host.AddFile("/tree/result.out", "");

        var result = await host.RunAsync("echo /tree/*/*.txt </tree/*.in >/tree/*.out", deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("/tree/a/a.txt /tree/b/b.txt\n", host.ReadFile("/tree/result.out"));
        var scope = Assert.Single(host.Scopes);
        Assert.Equal(5, scope.Listed.Count);
        Assert.Equal("/tree/source.in", Assert.Single(scope.Resolved));
        Assert.Equal("/tree/result.out", Assert.Single(scope.Opened));
        Assert.Equal(1, scope.AvailabilityChecks);
        Assert.Equal(1, scope.DisposeCount);
    }

    [Theory]
    [InlineData("sh -c")]
    [InlineData("eval")]
    public async Task NextNestedCommandSeesFileAddedAfterFirstCommand(string reader)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var host = new LookupHost { AddFileOnFirstScopeClose = true };
        host.AddFile("/tree/first.txt", "");

        var result = await host.RunAsync($"{reader} 'echo /tree/*.txt; echo /tree/*.txt'", deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("/tree/first.txt\n/tree/first.txt /tree/second.txt\n", host.StandardOutput.TextContent);
        Assert.Equal(2, host.Scopes.Count);
        Assert.All(host.Scopes, scope =>
        {
            Assert.Single(scope.Listed);
            Assert.Equal(1, scope.AvailabilityChecks);
            Assert.Equal(1, scope.DisposeCount);
        });
    }

    [Fact]
    public async Task FileSubstitutionRestoresEnclosingCommandScope()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var host = new LookupHost();
        host.AddFile("/tree/first.txt", "");
        host.AddFile("/tree/content.in", "value\n");

        var result = await host.RunAsync("echo /tree/*.txt \"$(</tree/content.in)\" /tree/*.txt", deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("/tree/first.txt value /tree/first.txt\n", host.StandardOutput.TextContent);
        Assert.Collection(host.Scopes,
            outer =>
            {
                Assert.Equal(2, outer.Listed.Count);
                Assert.Empty(outer.Resolved);
                Assert.Equal(1, outer.DisposeCount);
            },
            inner =>
            {
                Assert.Empty(inner.Listed);
                Assert.Equal("/tree/content.in", Assert.Single(inner.Resolved));
                Assert.Equal(1, inner.DisposeCount);
            });
    }

    [Theory]
    [InlineData("")]
    [InlineData("shopt -s lastpipe; ")]
    public async Task ConcurrentPipelineStagesUseDistinctLiveScopes(string setup)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var bothEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        await using var host = new LookupHost
        {
            BeforeList = async token =>
            {
                if (Interlocked.Increment(ref entered) == 2)
                    bothEntered.SetResult();
                await release.Task.WaitAsync(token);
            }
        };
        host.AddFile("/left/first.txt", "");
        host.AddFile("/right/second.txt", "");
        var run = host.RunAsync(setup + ": /left/*.txt | echo /right/*.txt", deadline.Token);
        try
        {
            await bothEntered.Task.WaitAsync(deadline.Token);
            var live = host.Scopes.ToArray();
            Assert.All(live, scope => Assert.Equal(0, scope.DisposeCount));
            Assert.Equal(["/left", "/right"], live.Select(scope => Assert.Single(scope.Listed)).Order(StringComparer.Ordinal));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(0, (await run).ExitCode);
        Assert.Equal("/right/second.txt\n", host.StandardOutput.TextContent);
        Assert.All(host.Scopes, scope =>
        {
            Assert.Single(scope.Listed);
            Assert.Equal(1, scope.DisposeCount);
        });
    }

    [Fact]
    public async Task ADeclinedScopeIsCachedForTheReachedCommand()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var host = new LookupHost { DeclineScopes = true };
        host.AddFile("/tree/first.txt", "");

        var result = await host.RunAsync("echo /tree/*.txt /tree/*.txt; echo /tree/*.txt", deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("/tree/first.txt /tree/first.txt\n/tree/first.txt\n", host.StandardOutput.TextContent);
        Assert.Equal(2, host.BeginCount);
        Assert.Empty(host.Scopes);
    }

    [Fact]
    public async Task CancellationWaitsForLookupAndScopeCleanup()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var lookupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new LookupHost
        {
            BeforeList = async token =>
            {
                lookupEntered.SetResult();
                await releaseLookup.Task.WaitAsync(deadline.Token);
                token.ThrowIfCancellationRequested();
            },
            OnClose = () =>
            {
                closeEntered.SetResult();
                return releaseClose.Task.WaitAsync(deadline.Token);
            }
        };
        host.AddFile("/tree/first.txt", "");
        var run = host.RunAsync("echo /tree/*.txt", caller.Token);
        try
        {
            await lookupEntered.Task.WaitAsync(deadline.Token);
            caller.Cancel();
            Assert.False(closeEntered.Task.IsCompleted);
            releaseLookup.SetResult();
            await closeEntered.Task.WaitAsync(deadline.Token);
            Assert.False(run.IsCompleted);
        }
        finally
        {
            releaseLookup.TrySetResult();
            releaseClose.TrySetResult();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(1, Assert.Single(host.Scopes).DisposeCount);
    }

    [Theory]
    [InlineData(false, "close failed")]
    [InlineData(true, "lookup failed")]
    public async Task CleanupFailurePreservesEarlierLookupFailure(bool failLookup, string expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var host = new LookupHost
        {
            BeforeList = _ => failLookup ? throw new InvalidOperationException("lookup failed") : Task.CompletedTask,
            OnClose = () => throw new InvalidOperationException("close failed")
        };
        host.AddFile("/tree/first.txt", "");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => host.RunAsync("echo /tree/*.txt", deadline.Token));

        Assert.Equal(expected, failure.Message);
        Assert.Equal(1, Assert.Single(host.Scopes).DisposeCount);
    }

    private sealed class LookupHost : TestHost, IBashHost
    {
        private int _closed;
        private int _started;
        public ConcurrentQueue<LookupScope> Scopes { get; } = new();
        public int BeginCount => Volatile.Read(ref _started);
        public bool DeclineScopes { get; init; }
        public bool AddFileOnFirstScopeClose { get; init; }
        public Func<CancellationToken, Task>? BeforeList { get; init; }
        public Func<Task>? OnClose { get; init; }

        public ICommandFileLookupScope? BeginCommandFileLookups()
        {
            Interlocked.Increment(ref _started);
            if (DeclineScopes)
                return null;
            var scope = new LookupScope(this);
            Scopes.Enqueue(scope);
            return scope;
        }

        public sealed class LookupScope(LookupHost host) : ICommandFileLookupScope
        {
            public List<string> Listed { get; } = [];
            public List<string> Resolved { get; } = [];
            public List<string> Opened { get; } = [];
            public int AvailabilityChecks { get; private set; }
            public int DisposeCount { get; private set; }

            public async Task<IReadOnlyList<DirectoryListingResult>> ListDirectoriesAsync(
                IReadOnlyList<FilePathLookup> paths, DirectoryMetadataRequest metadata, DirectorySnapshotRequest snapshots,
                DirectoryAccessPattern accessPattern, CancellationToken token)
            {
                if (Listed.Count == 0)
                    AvailabilityChecks++;
                Listed.AddRange(paths.Select(path => path.Path));
                if (host.BeforeList is { } before)
                    await before(token);
                return await host.ListDirectoriesAsync(paths, metadata, snapshots, accessPattern, token);
            }

            public Task<IReadOnlyList<FilePathResolutionResult>> ResolvePathsAsync(
                IReadOnlyList<FilePathLookup> paths, FilePathInfoRequest request, FileSnapshotRequest snapshots, CancellationToken token)
            {
                Resolved.AddRange(paths.Select(path => path.Path));
                return host.ResolvePathsAsync(paths, request, snapshots, token);
            }

            public Task<FileOpenResult> OpenWritableFileAsync(
                FilePathLookup path, WritableFileOpenMode mode, FileCreationMode creationMode, FileWriteRetention retention,
                CancellationToken token)
            {
                Opened.Add(path.Path);
                return host.OpenWritableFileAsync(path, mode, creationMode, retention, token);
            }

            public async ValueTask DisposeAsync()
            {
                DisposeCount++;
                if (host.AddFileOnFirstScopeClose && Interlocked.Increment(ref host._closed) == 1)
                    host.AddFile("/tree/second.txt", "");
                if (host.OnClose is { } close)
                    await close();
            }
        }
    }
}
