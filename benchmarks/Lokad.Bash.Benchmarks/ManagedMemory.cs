using System.Runtime.InteropServices;

namespace Lokad.Bash.Benchmarks;

/// <summary>One fresh child measures all managed threads, independently of timing jobs.</summary>
internal static class ManagedMemory
{
    private enum CollectionPhase
    {
        IdentifyHarness, StageCatalog, StageManagedReport, StageProcessReport, QualifyManagedReport,
        FreezeProbe, QualifyProcessReport, IdentifySource, StageInvocation, RunProcess, ObserveResult, VerifyOutcome
    }

    public static async Task RunAsync(string[] args)
    {
        if (args.Length != 4)
        {
            BenchmarkCommandLine.InvalidArguments(args[0]);
            return;
        }
        var parsedMode = args[3] switch
        {
            var name when name.Equals("public", StringComparison.OrdinalIgnoreCase) => ProbeMode.Public,
            var name when name.Equals("prepared", StringComparison.OrdinalIgnoreCase) => ProbeMode.Prepared,
            _ => (ProbeMode?)null
        };
        if (parsedMode is not { } mode)
        {
            BenchmarkCommandLine.InvalidArguments(args[0], "Unknown managed memory lane.");
            return;
        }
        var directory = Path.GetFullPath(args[1]);
        var catalogPath = Path.Combine(directory, "catalog.json");
        var catalogBytes = File.ReadAllBytes(catalogPath);
        var catalog = new WorkloadCatalogSnapshot(catalogBytes);
        var workload = catalog.Cases.Single(row => row.Id == args[2]);
        if (workload.SkipReason.Length > 0) throw new InvalidDataException(workload.SkipReason);
        var root = Path.Combine(directory, "memory", $"net{Environment.Version.Major}-" + Guid.NewGuid().ToString("N"));
        EvidenceFiles.CreateDirectory(root);
        var managedReport = VerificationReport.ManagedPath(root);
        var processReport = VerificationReport.ProcessPath(root);
        var path = Path.Combine(root, "result.json");
        string? harnessSha256 = null;
        MeasurementDispatch.SourceIdentity? source = null;
        ProbeIdentity? identity = null;
        ProcessOutput? output = null;
        ProbeResult? probe = null;
        var phase = CollectionPhase.IdentifyHarness;
        Exception? failure = null;
        try
        {
            harnessSha256 = Blob.HashFile(typeof(ManagedMemory).Assembly.Location);
            phase = CollectionPhase.StageCatalog;
            EvidenceFiles.WriteBytes(Path.Combine(root, "catalog.json"), catalogBytes);
            phase = CollectionPhase.StageManagedReport;
            File.Copy(VerificationReport.ManagedPath(directory), managedReport);
            phase = CollectionPhase.StageProcessReport;
            File.Copy(VerificationReport.ProcessPath(directory), processReport);
            phase = CollectionPhase.QualifyManagedReport;
            var assemblies = new VerificationAssemblyIdentity(harnessSha256, Blob.HashFile(typeof(BashScript).Assembly.Location));
            VerificationGate.Read(managedReport, catalog, VerificationTransport.InProcess, probeExecutable: null, assemblies);
            phase = CollectionPhase.FreezeProbe;
            var (executable, frozenIdentity) = ProbeInvocation.Freeze(Path.Combine(root, "probe"), assemblies.InterpreterSha256);
            identity = frozenIdentity;
            phase = CollectionPhase.QualifyProcessReport;
            VerificationGate.ReadWithFrozenProbe(processReport, catalog, frozenIdentity, assemblies);
            phase = CollectionPhase.IdentifySource;
            source = MeasurementDispatch.IdentifySource();
            source = source.WithProbe(executable);

            phase = CollectionPhase.StageInvocation;
            var invocation = new ProbeInvocation(workload, mode, true, executable, Path.Combine(root, "child"),
                captureStderr: true);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(190));
            phase = CollectionPhase.RunProcess;
            output = await invocation.RunAsync(deadline.Token);
            phase = CollectionPhase.ObserveResult;
            invocation.ObserveResult(output, out probe);
            phase = CollectionPhase.VerifyOutcome;
            new WorkloadOutcome(workload).Verify(output.ExitCode, output.Stdout, output.Stderr, probe.Files, probe.Host);
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try { Write(); }
            catch (Exception receiptError) when (failure != null)
            {
                if (!failure.Data.IsReadOnly)
                    failure.Data["ManagedMemoryReceiptFailure"] = receiptError;
            }
        }
        Console.WriteLine("Isolated allocation/GC invocation verified. No timings collected. Evidence: " + path);

        void Write() => EvidenceFiles.WriteJson(path, new
        {
            schemaVersion = 1, complete = failure == null, timingsCollected = false, singleColdInvocation = true,
            recordedAt = DateTimeOffset.UtcNow, workload.Id, mode, source, probeIdentity = identity,
            runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            catalogSha256 = catalog.Sha256,
            harnessSha256, output, probe, failure = failure?.Message, failurePhase = failure == null ? null : (CollectionPhase?)phase,
            allocationScope = "GC.GetTotalAllocatedBytes(precise: true) across all child managed threads during awaited execution and evaluation cleanup. Source/input/host setup, prepared parsing/evaluator construction, result serialization and final host disposal are excluded. Public invocation includes its own parsing/evaluator construction. Cold single invocation; no steady-state claim.",
            memoryScope = "Estimated peak cooperative live admission includes child source/input/host/evaluation owners. Separate from allocation bytes and process RSS. Parent wrapper allocations are not observed."
        });
    }
}
