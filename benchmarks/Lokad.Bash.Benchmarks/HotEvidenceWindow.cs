using System.Text.Json;

namespace Lokad.Bash.Benchmarks;

/// <summary>Freezes the inputs that every hot comparison in a prepared catalog shares.</summary>
internal sealed record HotEvidenceWindow(string Root, string ManifestSha256, WorkloadCatalogSnapshot Catalog,
    ReferenceCatalog References, string Probe, ProbeIdentity ProbeIdentity)
{
    private const string DirectoryName = "evidence";
    private const string ManifestName = "window.json";
    private const string CatalogName = "catalog.json";
    private const string ReferenceCatalogName = "reference-catalog.json";
    private const string NativeAssetName = "native/bash";
    private const string DriverName = "script.bash";
    private const string ProbeDependenciesName = "Lokad.Bash.Probe.deps.json";
    private const int ArchiveRuntimeMajor = 11;
    private const string ArchiveEnvironmentMismatch = "Archived verification reports disagree with the timing environment or frozen interpreter.";
    private static readonly string ArchivedManagedReport = VerificationReport.ManagedPath("", ArchiveRuntimeMajor);
    private static readonly string ArchivedProcessReport = VerificationReport.ProcessPath("", ArchiveRuntimeMajor);
    private static readonly string ArchivedNativeReport = VerificationReport.NativePath("", "gnu-linux", ArchiveRuntimeMajor);
    internal sealed record OwnedBashImage(string Path, ReferencePin Pin);
    internal OwnedBashImage? NativeImage { get; private init; }

    internal static (HotEvidenceWindow Window, Workload Workload, T Qualification) Open<T>(
        string catalogDirectory, string referenceCatalog, string probe, string caseId,
        Func<HotEvidenceWindow, Workload, T> qualify,
        string? nativeExecutable = null)
    {
        var catalogBytes = File.ReadAllBytes(Path.Combine(catalogDirectory, CatalogName));
        var catalog = new WorkloadCatalogSnapshot(catalogBytes);
        var workload = HotComparison.SelectWorkload(catalog, caseId);
        var hot = Path.Combine(catalogDirectory, "hot");
        var root = Path.Combine(hot, DirectoryName);
        var appHost = Path.GetFileName(probe);
        var candidateFiles = Inputs(catalogDirectory, referenceCatalog, probe, nativeExecutable,
            [VerificationReport.ManagedPath(catalogDirectory), VerificationReport.ProcessPath(catalogDirectory),
                VerificationReport.NativePath(catalogDirectory, "gnu-linux")]).ToArray();
        var expected = HashFiles(candidateFiles, capturedCatalog: new ContentDigest(catalogBytes.LongLength, catalog.Sha256));

        if (Directory.Exists(root))
            return OpenExisting();

        // Publish the full, qualified snapshot with one directory rename. Concurrent
        // cases can stage independently but must agree with the snapshot that wins.
        var staging = Path.Combine(hot, "evidence-" + Guid.NewGuid().ToString("N"));
        EvidenceFiles.CreateDirectory(staging);
        try
        {
            Directory.CreateDirectory(Path.Combine(staging, "probe"));
            if (nativeExecutable != null)
                Directory.CreateDirectory(Path.Combine(staging, "native"));
            foreach (var (name, path) in candidateFiles)
            {
                var destination = Path.Combine(staging, name);
                if (name == CatalogName)
                    EvidenceFiles.WriteBytes(destination, catalogBytes);
                else if (name == NativeAssetName)
                    NativeInvocation.CopyReferenceImage(path, destination);
                else
                    File.Copy(path, destination);
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(staging, "probe", appHost), File.GetUnixFileMode(probe));
            EvidenceFiles.WriteJson(Path.Combine(staging, ManifestName), new Manifest(nativeExecutable == null ? 1 : 2, appHost, expected));
            var staged = Read(staging, appHost, expected, validatedCatalog: catalog);
            var qualification = qualify(staged, workload);
            try { Directory.Move(staging, root); }
            catch (IOException) when (Directory.Exists(root)) { return OpenExisting(); }
            return (staged with
            {
                Root = root, Probe = Path.Combine(root, "probe", appHost),
                NativeImage = staged.NativeImage is { } image ? image with { Path = Path.Combine(root, NativeAssetName) } : null
            }, workload, qualification);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }

        (HotEvidenceWindow Window, Workload Workload, T Qualification) OpenExisting()
        {
            var window = Read(root, appHost, expected, validatedCatalog: catalog);
            return (window, workload, qualify(window, workload));
        }
    }

    internal static bool VerifyCase(string caseDirectory)
        => VerifyCase(caseDirectory, ReadArchive(ArchiveRoot(caseDirectory)));

    internal static void RetainCaseDriver(string caseDirectory, Blob script)
    {
        var drivers = Enumerable.Range(1, HotTimingReceipt.LaunchCount)
            .SelectMany(launch => new[] { TimedDriver(caseDirectory, launch, "native"), TimedDriver(caseDirectory, launch, "managed") })
            .ToArray();
        foreach (var driver in drivers)
            VerifyDriver(driver, script.Sha256);

        EvidenceFiles.WriteBytes(Path.Combine(caseDirectory, DriverName), script.Bytes.Span);
        foreach (var driver in drivers)
            File.Delete(driver);
    }

    private static string SamplesDirectory(string caseDirectory, int launch, string lane) =>
        Path.Combine(caseDirectory, $"launch-{launch}", lane, "samples");

    private static string TimedDriver(string caseDirectory, int launch, string lane) =>
        Path.Combine(SamplesDirectory(caseDirectory, launch, lane), DriverName);

    internal static void VerifyStagedDriver(string samplesDirectory, string scriptHash) =>
        VerifyDriver(Path.Combine(samplesDirectory, DriverName), scriptHash);

    private static void VerifyDriver(string path, string scriptHash)
    {
        if (!File.Exists(path))
            throw new InvalidDataException("A saved hot driver is missing: " + path);
        if (Blob.HashFile(path) != scriptHash)
            throw new InvalidDataException("A saved hot driver does not match its timing receipt: " + path);
    }

    internal static IEnumerable<(string CaseDirectory, bool ReplayedTranscripts, string? Error)> VerifyCases(IEnumerable<string> caseDirectories)
    {
        var windows = new Dictionary<string, Lazy<ArchiveWindow>>(StringComparer.Ordinal);
        foreach (var caseDirectory in caseDirectories)
        {
            bool replayedTranscripts = false;
            string? error = null;
            try
            {
                var root = ArchiveRoot(caseDirectory);
                if (!windows.TryGetValue(root, out var archive))
                {
                    // Failures opening or qualifying a window are shared only by its own cases.
                    archive = new Lazy<ArchiveWindow>(() => ReadArchive(root));
                    windows.Add(root, archive);
                }
                replayedTranscripts = VerifyCase(caseDirectory, archive.Value);
            }
            catch (Exception failure) when (failure is InvalidDataException or IOException or UnauthorizedAccessException
                or JsonException or ArgumentException or BadImageFormatException or OverflowException)
            {
                error = failure.Message;
            }
            yield return (caseDirectory, replayedTranscripts, error);
        }
    }

    private static string ArchiveRoot(string caseDirectory)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(caseDirectory)))
            ?? throw new ArgumentException("Expected a case directory beside its window evidence.", nameof(caseDirectory));
        return Path.Combine(parent, DirectoryName);
    }

    private static ArchiveWindow ReadArchive(string root)
    {
        var archiveJson = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var window = Read(root, expectedAppHost: null, expectedFiles: null, archiveJson);
        return new ArchiveWindow(window, new Lazy<ArchiveEnvironment>(() => VerifyQualification(window, archiveJson)),
            new Lazy<ProbeBuildRevisions>(() => BuildProvenance.ReadProbeRevisions(BuildProvenance.ProbeDirectory(window.Probe))));
    }

    private static bool VerifyCase(string caseDirectory, ArchiveWindow archive)
    {
        var window = archive.Window;
        var receipts = new[] { HotTimingReceipt.MeasurementsFile, HotTimingReceipt.TimingBoundFile }
            .Select(name => Path.Combine(caseDirectory, name)).Where(File.Exists).ToArray();
        if (receipts.Length != 1)
            throw new InvalidDataException("Expected exactly one hot timing receipt.");
        var receipt = JsonSerializer.Deserialize<HotTimingReceipt>(File.ReadAllBytes(receipts[0]), WorkloadCatalog.Json)
            ?? throw new InvalidDataException("Missing hot timing receipt.");
        receipt.ValidateVersion();
        VmDeclaration.RequireQuiet(receipt.Vm);
        if (receipt.WindowSha256 != window.ManifestSha256 || receipt.CatalogSha256 != window.Catalog.Sha256
            || receipt.ProbeIdentity != window.ProbeIdentity)
            throw new InvalidDataException("Hot timing receipt does not match its window evidence.");
        if (receipt.Reference != window.References.Require("gnu-linux"))
            throw new InvalidDataException("Hot timing receipt has a different reference pin.");
        if (receipt.HasReadInputIdentity && window.NativeImage == null)
            throw new InvalidDataException("Hot timing receipt requires an owned native reference image.");
        var replayTranscripts = receipt.HasTranscripts;
        if (replayTranscripts)
        {
            receipt.Source.RequireMatchingBuild(requireProbe: true);
            var revisions = archive.ProbeRevisions.Value;
            var recorded = receipt.Source.Binaries;
            if (revisions.Probe != recorded?.Probe || revisions.Interpreter != recorded?.ProbeInterpreter)
                throw new InvalidDataException("The saved probe's build revisions disagree with the receipt.");
        }
        receipt.VerifySummary(Path.GetFileName(receipts[0]));
        var workload = HotComparison.SelectWorkload(window.Catalog, receipt.Id);
        var totalSamples = receipt.Warmups + receipt.Samples;
        var scriptHash = HotComparison.TimedScript(workload, totalSamples, receipt.Repetitions).Sha256;
        if (receipt.Locale != workload.Locale || receipt.WorkUnit != workload.WorkUnit
            || receipt.WorkPerSample != checked(workload.WorkUnits * receipt.Repetitions)
            || receipt.TimedScriptSha256 != scriptHash
            || receipt.ExpectedOutput != HotComparison.ExpectedOutput(workload, totalSamples, receipt.Repetitions))
            throw new InvalidDataException("Hot timing receipt does not match its catalog workload and driver.");
        var environment = archive.Environment.Value;
        if (environment.Runtime != receipt.Runtime || environment.OS != receipt.Os || environment.Architecture != receipt.Architecture
            || environment.ProcessorCount != receipt.ProcessorCount || environment.ServerGC != receipt.ServerGC)
            throw new InvalidDataException(ArchiveEnvironmentMismatch);

        if (receipt.HasCaseDriver)
            VerifyDriver(Path.Combine(caseDirectory, DriverName), scriptHash);

        for (var index = 0; index < receipt.Runs.Length; index++)
        {
            VerifyLane("native", receipt.Runs[index].Native);
            VerifyLane("managed", receipt.Runs[index].Managed);

            void VerifyLane(string name, HotLaneRun lane)
            {
                var samples = SamplesDirectory(caseDirectory, index + 1, name);
                var driver = Path.Combine(samples, DriverName);
                if (!receipt.HasCaseDriver)
                    VerifyDriver(driver, scriptHash);
                else if (File.Exists(driver))
                    throw new InvalidDataException("A case-driver receipt contains a per-launch hot driver: " + driver);
                if (!replayTranscripts)
                    return;

                var transcript = Path.Combine(samples, "timing.txt");
                using var input = File.OpenRead(transcript);
                if (input.Length > HotComparison.MaximumTranscriptBytes)
                    throw new InvalidDataException("A saved timing transcript exceeds its bound.");
                var bytes = new byte[checked((int)input.Length)];
                input.ReadExactly(bytes);
                var observed = HotComparison.ReadSamples(bytes, totalSamples);
                if (!observed.AsSpan(0, receipt.Warmups).SequenceEqual(lane.WarmupMs)
                    || !observed.AsSpan(receipt.Warmups).SequenceEqual(lane.HotMs))
                    throw new InvalidDataException("A saved timing transcript disagrees with the receipt samples.");
                if (name == "managed")
                {
                    var probeResult = JsonSerializer.Deserialize<ProbeResult>(
                        File.ReadAllBytes(Path.Combine(samples, "result.json")), WorkloadCatalog.Json);
                    if (probeResult == null || !probeResult.MatchesRuntime(ArchiveRuntimeMajor, receipt.Runtime, receipt.Architecture)
                        || !probeResult.MatchesExecution(ProbeMode.HotPrepared, allocationCounters: false)
                        || probeResult.ServerGC != lane.ServerGC || probeResult.Files.Count != 0)
                        throw new InvalidDataException("The saved managed hot probe observation disagrees with the receipt.");
                    if ((receipt.HasReadInputIdentity || probeResult.SourceSha256 != null) && probeResult.SourceSha256 != scriptHash)
                        throw new InvalidDataException("The managed probe did not observe the saved timed driver bytes.");
                }
            }
        }
        return replayTranscripts;
    }

    private static ArchiveEnvironment VerifyQualification(HotEvidenceWindow window, Dictionary<string, byte[]> archiveJson)
    {
        var managed = ReadReport(ArchivedManagedReport);
        var process = ReadReport(ArchivedProcessReport);
        var native = ReadReport(ArchivedNativeReport);
        // The archive freezes the interpreter and probe. The report digests attest
        // agreement on the historical harness, whose binary is not in this window.
        if (managed.HarnessSha256.Length != 64 || !managed.HarnessSha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Archived verification reports have no valid harness digest.");
        foreach (var report in new[] { managed, process, native })
        {
            if (report.InterpreterSha256 != window.ProbeIdentity.InterpreterSha256 || report.HarnessSha256 != managed.HarnessSha256
                || report.RuntimeMajor != ArchiveRuntimeMajor || report.Runtime != managed.Runtime || report.OS != managed.OS
                || report.Architecture != managed.Architecture || report.ProcessorCount != managed.ProcessorCount
                || report.ServerGC != managed.ServerGC)
                throw new InvalidDataException(ArchiveEnvironmentMismatch);
        }
        VerificationGate.ValidateArchived(managed, window.Catalog, VerificationTransport.InProcess);
        VerificationGate.ValidateArchived(process, window.Catalog, VerificationTransport.ManagedProcess, expectedProbe: window.ProbeIdentity);
        VerificationGate.ValidateArchived(native, window.Catalog, VerificationTransport.NativeDirect,
            expectedReference: window.References.Require("gnu-linux"));
        return new ArchiveEnvironment(managed.Runtime, managed.OS, managed.Architecture, managed.ProcessorCount, managed.ServerGC);

        VerificationReport ReadReport(string name)
        {
            if (!archiveJson.Remove(name, out var bytes))
                throw new InvalidDataException("Missing frozen correctness report: " + name);
            return VerificationReport.Read(bytes);
        }
    }

    private static HotEvidenceWindow Read(string root, string? expectedAppHost, Dictionary<string, ContentDigest>? expectedFiles,
        Dictionary<string, byte[]>? archiveJson = null, WorkloadCatalogSnapshot? validatedCatalog = null)
    {
        var manifestBytes = File.ReadAllBytes(Path.Combine(root, ManifestName));
        var manifest = JsonSerializer.Deserialize<Manifest>(manifestBytes, WorkloadCatalog.Json)
            ?? throw new InvalidDataException("Missing hot evidence manifest.");
        if (manifest.SchemaVersion is not (1 or 2) || manifest.AppHost is not ("Lokad.Bash.Probe" or "Lokad.Bash.Probe.exe")
            || manifest.Files.ContainsKey(NativeAssetName) != (manifest.SchemaVersion == 2))
            throw new InvalidDataException("Unsupported hot evidence manifest.");
        if (expectedFiles != null && (manifest.AppHost != expectedAppHost || !SameFiles(manifest.Files, expectedFiles)))
            throw new InvalidDataException("Hot window inputs changed. Prepare and qualify a new catalog directory.");
        var probe = Path.Combine(root, "probe", manifest.AppHost);
        var native = manifest.SchemaVersion == 2 ? Path.Combine(root, NativeAssetName) : null;
        var referencePath = Path.Combine(root, ReferenceCatalogName);
        var replayArchive = archiveJson != null;
        var json = archiveJson ?? new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var files = HashFiles(Inputs(root, referencePath, probe, native), json, replayArchive);
        if (!SameFiles(files, manifest.Files))
            throw new InvalidDataException("Frozen hot evidence does not match its manifest.");
        var catalogSha256 = files[CatalogName].Sha256;
        // Live qualification already parsed the catalog. The manifest checks bind that
        // exact snapshot to the contents of the staged or existing window.
        var catalog = validatedCatalog ?? WorkloadCatalogSnapshot.ReadVerifiedArchive(json[CatalogName], catalogSha256);
        var references = ReferenceCatalog.Read(json[ReferenceCatalogName]);
        OwnedBashImage? image = null;
        if (native != null)
        {
            var pin = references.Require("gnu-linux");
            if (files[NativeAssetName].Sha256 != pin.Sha256)
                throw new InvalidDataException("Owned native image differs from the pinned GNU Bash reference.");
            image = new OwnedBashImage(native, pin);
        }
        json.Remove(CatalogName);
        json.Remove(ReferenceCatalogName);
        if (!replayArchive)
            ProbeInvocation.RequireMinimalDependencies(json["probe/" + ProbeDependenciesName]);
        var identity = new ProbeIdentity(ProbeHash(manifest.AppHost), ProbeHash("Lokad.Bash.Probe.dll"),
            ProbeHash("Lokad.Bash.Probe.runtimeconfig.json"), ProbeHash(ProbeDependenciesName), ProbeHash("Lokad.Bash.dll"));
        return new HotEvidenceWindow(root, Blob.Hash(manifestBytes), catalog, references, probe, identity) { NativeImage = image };

        string ProbeHash(string name) => files["probe/" + name].Sha256;
    }

    private static IEnumerable<(string Name, string Path)> Inputs(string directory, string referenceCatalog, string probe, string? native,
        IEnumerable<string>? reports = null)
    {
        foreach (var input in EvidenceFiles.BenchmarkInputs(directory, referenceCatalog, reports))
            yield return input;
        var probeDirectory = Path.GetDirectoryName(probe) ?? throw new ArgumentException("Expected a probe path.", nameof(probe));
        foreach (var asset in ProbeInvocation.AssetNames(Path.GetFileName(probe)))
            yield return ("probe/" + asset, Path.Combine(probeDirectory, asset));
        if (native != null)
            yield return (NativeAssetName, native);
    }

    private static Dictionary<string, ContentDigest> HashFiles(IEnumerable<(string Name, string Path)> paths,
        Dictionary<string, byte[]>? json = null, bool replayArchive = false, ContentDigest? capturedCatalog = null)
    {
        var files = new Dictionary<string, ContentDigest>(StringComparer.Ordinal);
        foreach (var (name, path) in paths)
        {
            if (name == CatalogName && capturedCatalog is { } catalogDigest)
            {
                files.Add(name, catalogDigest);
                continue;
            }
            if (json != null && (name == ReferenceCatalogName
                || (replayArchive
                    ? name == CatalogName || name == ArchivedManagedReport || name == ArchivedProcessReport || name == ArchivedNativeReport
                    : name == "probe/" + ProbeDependenciesName)))
            {
                var bytes = File.ReadAllBytes(path);
                json.Add(name, bytes);
                files.Add(name, new ContentDigest(bytes.LongLength, Blob.Hash(bytes)));
                continue;
            }
            using var stream = File.OpenRead(path);
            files.Add(name, new ContentDigest(stream.Length, Blob.Hash(stream)));
        }
        return files;
    }

    private static bool SameFiles(Dictionary<string, ContentDigest> left, Dictionary<string, ContentDigest> right) =>
        left.Count == right.Count && left.All(file => right.TryGetValue(file.Key, out var digest) && digest == file.Value);

    private sealed record Manifest(int SchemaVersion, string AppHost, Dictionary<string, ContentDigest> Files);
    private sealed record ArchiveWindow(HotEvidenceWindow Window, Lazy<ArchiveEnvironment> Environment, Lazy<ProbeBuildRevisions> ProbeRevisions);
    private sealed record ArchiveEnvironment(string Runtime, string OS, string Architecture, int ProcessorCount, bool ServerGC);
}
