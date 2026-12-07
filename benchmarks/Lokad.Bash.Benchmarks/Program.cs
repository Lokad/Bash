using System.Text.Json;
using Lokad.Bash.Benchmarks;
using Lokad.Bash.Syntax;

if (BenchmarkCommandLine.HandleDiscovery(args))
    return;

if (args[0] == "build-check")
{
    BuildCheck.Run(args);
    return;
}
if (args[0].StartsWith("micro-", StringComparison.Ordinal))
{
    MicroDispatch.Run(args);
    return;
}
if (args[0] is "plan" or "measure")
{
    await MeasurementDispatch.RunAsync(args);
    return;
}
if (args[0] == "measure-interpreter")
{
    await InterpreterMeasurement.RunAsync(args);
    return;
}
if (args[0] is "hot-check" or "measure-hot")
{
    await HotComparison.RunAsync(args);
    return;
}
if (args[0] == "verify-hot-evidence")
{
    if (args.Length < 2)
    {
        BenchmarkCommandLine.InvalidArguments(args[0]);
        return;
    }
    var failed = false;
    foreach (var result in HotEvidenceWindow.VerifyCases(args.Skip(1)))
    {
        if (result.Error is { } error)
        {
            Console.WriteLine($"Failed to verify {result.CaseDirectory}: {error}");
            failed = true;
        }
        else
            WriteHotReplay(result.CaseDirectory, result.ReplayedTranscripts);
    }
    Environment.ExitCode = failed ? 1 : 0;
    return;

    static void WriteHotReplay(string caseDirectory, bool replayed)
    {
        var scope = replayed ? "drivers, timing transcripts and summary" : "drivers and timing summary from the legacy receipt";
        Console.WriteLine($"Verified frozen correctness reports, {scope} for {caseDirectory}.");
    }
}
if (args[0] == "memory-managed")
{
    await ManagedMemory.RunAsync(args);
    return;
}
if (args[0] == "memory-native")
{
    await NativeMemory.RunAsync(args);
    return;
}
var validArguments = args[0] switch
{
    "prepare" or "verify-managed" or "verify-process" => args.Length == 2,
    "verify-gates" => args.Length == 2 || args.Length == 3 && args[2] == "--require-process",
    "verify-native" => args.Length is 3 or 4,
    "smoke" => args.Length == 4,
    _ => false
};
if (!validArguments)
{
    BenchmarkCommandLine.InvalidArguments(args[0]);
    return;
}
var directory = Path.GetFullPath(args[1]);
var catalogPath = Path.Combine(directory, "catalog.json");
if (args[0] == "verify-gates")
{
    GateChecks.Run(directory, requireProcess: args.Length == 3);
    return;
}
if (args[0] == "verify-process")
{
    var path = VerificationReport.ProcessPath(directory);
    var catalogBytes = File.ReadAllBytes(catalogPath);
    var report = VerificationReport.Begin(catalogBytes, VerificationTransport.ManagedProcess);
    using var outputFile = EvidenceFiles.Create(path);
    ProbeIdentity? identity = null;
    var rows = new List<VerificationRow>();
    var complete = false;
    var root = Path.Combine(directory, "process", Guid.NewGuid().ToString("N"));
    try
    {
        var processCatalog = WorkloadCatalog.Read(catalogBytes);
        EvidenceFiles.CreateDirectory(root);
        var (executable, frozenIdentity) = ProbeInvocation.Freeze(Path.Combine(root, "probe"));
        identity = frozenIdentity;
        foreach (var workload in processCatalog.Cases)
        {
            if (workload.SkipReason.Length != 0)
            {
                rows.Add(new(workload.Id, VerificationLane.ManagedProcess, VerificationStatus.Skipped, workload.SkipReason, null));
                continue;
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(190));
            ProcessOutput? output = null;
            ProbeResult? probe = null;
            try
            {
                var invocation = new ProbeInvocation(workload, ProbeMode.Public, false, executable, Path.Combine(root, workload.Id),
                    captureStderr: true);
                output = await invocation.RunAsync(deadline.Token);
                invocation.ObserveResult(output, out probe);
                new WorkloadOutcome(workload).Verify(output.ExitCode, output.Stdout, output.Stderr, probe.Files, probe.Host);
            }
            catch (Exception error) { rows.Add(new(workload.Id, VerificationLane.ManagedProcess, VerificationStatus.Failed, error.Message, new ManagedProcessObservation(output, probe))); throw; }
            rows.Add(new(workload.Id, VerificationLane.ManagedProcess, VerificationStatus.Passed, "", new ManagedProcessObservation(output, probe)));
        }
        complete = true;
    }
    finally
    {
        EvidenceFiles.WriteJson(outputFile, report with
        {
            RecordedAt = DateTimeOffset.UtcNow, Probe = identity, Complete = complete, Results = rows
        });
    }
    Console.WriteLine($"Verified {rows.Count(row => row.Status == VerificationStatus.Passed)} fresh managed processes with {rows.Count(row => row.Status == VerificationStatus.Skipped)} labelled exclusions. No timings collected.");
    return;
}
if (args[0] == "smoke")
{
    if (args[3] is not ("parse" or "prepared" or "public"))
    {
        BenchmarkCommandLine.InvalidArguments(args[0], "Unknown smoke lane.");
        return;
    }
    var catalogBytes = File.ReadAllBytes(catalogPath);
    var workload = WorkloadCatalog.Read(catalogBytes).Cases.Single(row => row.Id == args[2]);
    if (workload.SkipReason.Length != 0)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { workload.Id, skipped = workload.SkipReason }, WorkloadCatalog.Json));
        return;
    }
    var source = workload.DecodeScript();
    object result;
    if (args[3] == "parse")
    {
        var script = Parser.Parse(source);
        result = new { parsed = true, commands = script.Commands.Count };
    }
    else
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var script = args[3] == "prepared" ? Parser.Parse(source) : null;
        var invocation = new ManagedInvocation(workload, source, script);
        result = await invocation.RunAndDisposeAsync(async () =>
        {
            var gen0 = GC.CollectionCount(0); var gen1 = GC.CollectionCount(1); var gen2 = GC.CollectionCount(2);
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var observed = await invocation.RunAsync(deadline.Token);
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            var collections = new[] { GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2 };
            new WorkloadOutcome(workload).Verify(observed);
            return new { observed, managedAllocatedBytes = allocated,
                gcCollections = collections,
                allocationScope = "All managed threads in the benchmark harness process during awaited execution and evaluation cleanup, including harness result and digest work. Excludes harness setup and final host disposal. Cold single invocation." };
        });
    }
    var report = new { workload.Id, lane = args[3], singleInvocation = true, timingsCollected = false,
        catalogSha256 = Blob.Hash(catalogBytes), runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        result };
    var path = Path.Combine(directory, "smoke-" + workload.Id + "-" + Guid.NewGuid().ToString("N") + ".json");
    EvidenceFiles.WriteJson(path, report);
    Console.WriteLine("Single invocation verified. No timings collected. Evidence: " + path);
    return;
}
if (args[0] == "verify-native")
{
    var distribution = args.Length == 4 ? args[3] : null;
    var native = distribution == null ? Path.GetFullPath(args[2]) : args[2];
    var referenceId = NativeInvocation.ReferenceId(distribution);
    var reportPath = VerificationReport.NativePath(directory, referenceId);
    var transport = distribution == null ? VerificationTransport.NativeDirect : VerificationTransport.WslCorrectness;
    var catalogBytes = File.ReadAllBytes(catalogPath);
    var report = VerificationReport.Begin(catalogBytes, transport);
    using var outputFile = EvidenceFiles.Create(reportPath);
    ReferencePin? pin = null;
    IReadOnlyList<string>? bashOptions = null;
    var results = new List<VerificationRow>();
    var root = Path.Combine(directory, "native-" + referenceId, Guid.NewGuid().ToString("N"));
    var complete = false;
    try
    {
        var prepared = WorkloadCatalog.Read(catalogBytes);
        using var identification = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        EvidenceFiles.CreateDirectory(root);
        native = NativeInvocation.PrepareReferenceImage(native, distribution, Path.Combine(root, "native"));
        pin = await NativeInvocation.VerifyReferenceAsync(native, distribution,
            ReferenceCatalog.Read(CheckoutPaths.FindReferenceCatalog()).Require(referenceId), identification.Token);
        foreach (var workload in prepared.Cases)
        {
            if (workload.NativeExclusion(pin.Id) is { Length: > 0 } exclusion)
            {
                results.Add(new(workload.Id, VerificationLane.GnuCorrectness, VerificationStatus.Skipped, exclusion, null));
                continue;
            }
            using var deadline = new CancellationTokenSource(workload.Variant == WorkloadVariant.StartupAmortized
                ? TimeSpan.FromMinutes(3) : TimeSpan.FromMinutes(1));
            ProcessOutput? output = null;
            IReadOnlyDictionary<string, ContentDigest>? files = null;
            try
            {
                var invocation = new NativeInvocation(workload, native, distribution, Path.Combine(root, workload.Id), null);
                output = await invocation.RunAsync(deadline.Token);
                bashOptions ??= invocation.ReadBashOptions();
                files = invocation.ObserveFiles();
                new WorkloadOutcome(workload).Verify(output.ExitCode, output.Stdout, output.Stderr, files);
            }
            catch (Exception error)
            {
                results.Add(new(workload.Id, VerificationLane.GnuCorrectness, VerificationStatus.Failed, error.Message, new NativeProcessObservation(output, files)));
                throw;
            }
            results.Add(new(workload.Id, VerificationLane.GnuCorrectness, VerificationStatus.Passed, "", new NativeProcessObservation(output, files)));
        }
        complete = true;
    }
    finally
    {
        EvidenceFiles.WriteJson(outputFile, report with
        {
            RecordedAt = DateTimeOffset.UtcNow, Reference = pin, BashOptions = bashOptions, Complete = complete, Results = results
        });
    }
    Console.WriteLine($"Verified {results.Count(row => row.Status == VerificationStatus.Passed)} GNU workload expectations with {results.Count(row => row.Status == VerificationStatus.Skipped)} labelled exclusions ({referenceId}). No timings collected.");
    return;
}
if (args[0] == "verify-managed")
{
    var reportPath = VerificationReport.ManagedPath(directory);
    var catalogBytes = File.ReadAllBytes(catalogPath);
    var report = VerificationReport.Begin(catalogBytes, VerificationTransport.InProcess);
    using var outputFile = EvidenceFiles.Create(reportPath);
    var results = new List<VerificationRow>();
    var complete = false;
    var hostChecks = false;
    try
    {
        await HostChecks.RunAsync();
        hostChecks = true;
        var prepared = WorkloadCatalog.Read(catalogBytes);
        VerificationLane[] lanes = [VerificationLane.ManagedPublic, VerificationLane.ManagedPrepared];
        foreach (var workload in prepared.Cases)
        {
            if (workload.SkipReason.Length != 0)
            {
                results.Add(new(workload.Id, VerificationLane.ManagedExclusion, VerificationStatus.Skipped, workload.SkipReason, null));
                continue;
            }
            string? source = null;
            WorkloadOutcome? expected = null;
            foreach (var lane in lanes)
            {
                using var deadline = new CancellationTokenSource(workload.Variant == WorkloadVariant.StartupAmortized
                    ? TimeSpan.FromMinutes(3) : TimeSpan.FromMinutes(1));
                ObservedResult? observed = null;
                try
                {
                    source ??= workload.DecodeScript();
                    expected ??= new WorkloadOutcome(workload);
                    var syntax = lane == VerificationLane.ManagedPrepared ? Parser.Parse(source) : null;
                    var invocation = new ManagedInvocation(workload, source, syntax);
                    await invocation.RunAndDisposeAsync(async () =>
                    {
                        observed = await invocation.RunAsync(deadline.Token);
                        expected.Verify(observed);
                        return observed;
                    });
                }
                catch (Exception error) { results.Add(new(workload.Id, lane, VerificationStatus.Failed, error.Message, observed)); throw; }
                results.Add(new(workload.Id, lane, VerificationStatus.Passed, "", observed));
            }
        }
        complete = true;
    }
    finally
    {
        EvidenceFiles.WriteJson(outputFile, report with
        {
            RecordedAt = DateTimeOffset.UtcNow, HostChecksPassed = hostChecks, Complete = complete, Results = results
        });
    }
    Console.WriteLine($"Verified {results.Count} managed observations, including labelled exclusions. Host ownership/backpressure controls passed. No timings collected.");
    return;
}
EvidenceFiles.CreateDirectory(directory);
var catalog = CatalogBuilder.Create();
MicroCatalog.Create().Write(Path.Combine(directory, "micro-catalog.json"));
EvidenceFiles.WriteJson(catalogPath, catalog);
Console.WriteLine($"Prepared {catalog.Cases.Count} workload rows in {directory}.");
