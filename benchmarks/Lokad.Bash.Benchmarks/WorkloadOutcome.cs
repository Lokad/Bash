namespace Lokad.Bash.Benchmarks;

/// <summary>The validated workloads and the identity of the exact bytes from which they were read.</summary>
internal sealed class WorkloadCatalogSnapshot
{
    private (Workload Workload, WorkloadOutcome? Outcome)[]? _expectations;

    public WorkloadCatalogSnapshot(ReadOnlySpan<byte> bytes) : this(WorkloadCatalog.Read(bytes), Blob.Hash(bytes)) { }

    private WorkloadCatalogSnapshot(WorkloadCatalog catalog, string sha256)
    {
        Cases = catalog.Cases;
        Sha256 = sha256;
    }

    internal static WorkloadCatalogSnapshot ReadArchive(ReadOnlySpan<byte> bytes) =>
        new(WorkloadCatalog.ReadArchive(bytes), Blob.Hash(bytes));

    internal static WorkloadCatalogSnapshot ReadVerifiedArchive(ReadOnlySpan<byte> bytes, string verifiedSha256) =>
        new(WorkloadCatalog.ReadArchive(bytes), verifiedSha256);

    internal static WorkloadCatalogSnapshot ReadVerified(ReadOnlySpan<byte> bytes, string verifiedSha256) =>
        new(WorkloadCatalog.Read(bytes), verifiedSha256);

    public IReadOnlyList<Workload> Cases { get; }
    public string Sha256 { get; }

    // Managed, process and native reports use the same expected outcomes from this snapshot.
    internal IReadOnlyList<(Workload Workload, WorkloadOutcome? Outcome)> Expectations =>
        _expectations ?? LazyInitializer.EnsureInitialized(ref _expectations,
            () => Cases.Select(static workload =>
                (workload, workload.Expected == null ? null : new WorkloadOutcome(workload))).ToArray());
}

/// <summary>Expected status, stream digests, and file-content inventory for repeated workload checks.</summary>
internal sealed class WorkloadOutcome
{
    private readonly string _id;
    private readonly int _exitCode;
    private readonly ContentDigest _stdout;
    private readonly ContentDigest _stderr;
    private readonly Dictionary<string, ContentDigest> _files;
    private readonly BenchmarkFixture? _fixture;

    internal WorkloadOutcome(Workload workload)
    {
        var expected = workload.RequiredExpected;
        _id = workload.Id;
        _fixture = workload.Fixture;
        _exitCode = expected.ExitCode;
        _stdout = ContentDigest.Of(expected.Stdout);
        _stderr = ContentDigest.Of(expected.Stderr);
        _files = workload.Files.ToDictionary(pair => pair.Key, pair => ContentDigest.Of(pair.Value), StringComparer.Ordinal);
        foreach (var file in expected.Files)
            _files[file.Key] = ContentDigest.Of(file.Value);
    }

    public void Verify(ObservedResult observed) => Verify(observed.ExitCode, observed.Stdout, observed.Stderr, observed.Files, observed.Host);

    public void Verify(int exitCode, ContentDigest stdout, ContentDigest stderr, IReadOnlyDictionary<string, ContentDigest> files,
        HostCounts? host = null)
    {
        if (exitCode != _exitCode || stdout != _stdout || stderr != _stderr)
            throw new InvalidDataException($"{_id}: output/status mismatch. Expected {_exitCode}/{_stdout}/{_stderr}, got {exitCode}/{stdout}/{stderr}.");
        if (files.Count != _files.Count || _files.Any(pair => !files.TryGetValue(pair.Key, out var actual) || actual != pair.Value))
            throw new InvalidDataException(_id + ": file effects mismatch.");
        var fixtureReached = _fixture switch
        {
            { Kind: BenchmarkFixtureKind.DirectoryTree, Size: var width } => host?.DirectoryListings == width + 1,
            { Kind: BenchmarkFixtureKind.CommandDispatch } => host?.CommandLaunches == BenchmarkFixture.CommandCalls,
            { Kind: BenchmarkFixtureKind.BackpressuredPipe } => host is { Pipes: 1, BlockedPipeWrites: 1 },
            _ => true
        };
        if (!fixtureReached)
            throw new InvalidDataException(_id + ": synthetic host operations did not match the fixture.");
    }
}
