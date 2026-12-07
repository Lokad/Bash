using System.Runtime.InteropServices;

namespace Lokad.Bash.Benchmarks;

/// <summary>Requires complete, current, exactly covered evidence and rechecks the recorded outcomes.</summary>
internal static class VerificationGate
{
    public static VerificationReport Read(string path, WorkloadCatalogSnapshot catalog, VerificationTransport transport,
        string? probeExecutable, VerificationAssemblyIdentity? assemblies = null, ReferencePin? expectedReference = null)
    {
        var report = VerificationReport.Read(path);
        Validate(report, catalog, transport, probeExecutable, expectedReference, assemblies);
        return report;
    }

    public static void Validate(VerificationReport report, WorkloadCatalogSnapshot catalog, VerificationTransport transport,
        string? probeExecutable, ReferencePin? expectedReference, VerificationAssemblyIdentity? assemblies = null)
    {
        var identity = ValidateIdentity(report, catalog.Sha256, transport, assemblies);
        ProbeIdentity? expectedProbe = null;
        if (transport == VerificationTransport.ManagedProcess)
        {
            Require(report.Reference == null, "Verified process probe changed.");
            expectedProbe = ProbeInvocation.Identify(probeExecutable ?? ProbeInvocation.FindExecutable(), identity.InterpreterSha256);
        }
        ValidateQualification(report, catalog, transport, expectedProbe, expectedReference);
    }

    internal static void ReadWithFrozenProbe(string path, WorkloadCatalogSnapshot catalog, ProbeIdentity probe,
        VerificationAssemblyIdentity assemblies) =>
        ValidateWithFrozenProbe(VerificationReport.Read(path), catalog, probe, assemblies);

    internal static void ValidateWithFrozenProbe(VerificationReport report, WorkloadCatalogSnapshot catalog, ProbeIdentity probe,
        VerificationAssemblyIdentity assemblies)
    {
        const VerificationTransport transport = VerificationTransport.ManagedProcess;
        var identity = ValidateIdentity(report, catalog.Sha256, transport, assemblies);
        Require(report.Reference == null, "Verified process probe changed.");
        ProbeInvocation.RequireMatchingInterpreter(probe.InterpreterSha256, identity.InterpreterSha256);
        ValidateQualification(report, catalog, transport, probe, expectedReference: null);
    }

    internal static void ValidateArchived(VerificationReport report, WorkloadCatalogSnapshot catalog, VerificationTransport transport,
        ProbeIdentity? expectedProbe = null, ReferencePin? expectedReference = null)
    {
        ValidateCatalogIdentity(report, catalog.Sha256);
        Require(report.Transport == transport, "Verification covers another transport.");
        ValidateQualification(report, catalog, transport, expectedProbe, expectedReference, archived: true);
    }

    private static void ValidateQualification(VerificationReport report, WorkloadCatalogSnapshot catalog,
        VerificationTransport transport, ProbeIdentity? expectedProbe, ReferencePin? expectedReference, bool archived = false)
    {
        if (transport == VerificationTransport.MicroCore) throw new InvalidDataException("Micro evidence requires its own exact-coverage gate.");
        if (transport == VerificationTransport.InProcess)
            Require(report.HostChecksPassed && report.Reference == null && report.Probe == null, "Managed host ownership checks are missing.");
        else if (transport == VerificationTransport.ManagedProcess)
            Require(report.Reference == null && expectedProbe != null && report.Probe == expectedProbe, "Verified process probe changed.");
        else
        {
            var reference = report.Reference ?? throw new InvalidDataException("Native reference identity is missing.");
            Require(report.Probe == null, "Native evidence contains a managed probe identity.");
            Require(reference == expectedReference, "Native correctness evidence covers another reference pin.");
        }
        var expected = new Dictionary<(string Id, VerificationLane Lane), (Workload Workload, WorkloadOutcome? Outcome)>();
        if (transport == VerificationTransport.InProcess)
        {
            foreach (var (workload, outcome) in catalog.Expectations)
            {
                if (workload.SkipReason.Length > 0)
                    expected.Add((workload.Id, VerificationLane.ManagedExclusion), (workload, outcome));
                else
                {
                    expected.Add((workload.Id, VerificationLane.ManagedPublic), (workload, outcome));
                    expected.Add((workload.Id, VerificationLane.ManagedPrepared), (workload, outcome));
                }
            }
        }
        else
        {
            var lane = transport == VerificationTransport.ManagedProcess
                ? VerificationLane.ManagedProcess : VerificationLane.GnuCorrectness;
            foreach (var (workload, outcome) in catalog.Expectations)
                expected.Add((workload.Id, lane), (workload, outcome));
        }
        Require(report.Results.Count == expected.Count, "Verification coverage has missing or extra rows.");
        foreach (var row in report.Results)
        {
            if (!expected.Remove((row.Id, row.Lane), out var selected))
                throw new InvalidDataException("Verification contains a duplicate or unknown row.");
            var (workload, outcome) = selected;
            var exclusion = transport is VerificationTransport.NativeDirect or VerificationTransport.WslCorrectness
                ? workload.NativeExclusion((report.Reference ?? throw new InvalidDataException("Missing reference.")).Id) : workload.SkipReason;
            if (exclusion.Length > 0)
            {
                Require(row.Status == VerificationStatus.Skipped && row.Reason == exclusion && row.Observation == null,
                    "Excluded rows need their declared reason and no invented observation.");
                continue;
            }
            Require(row.Status == VerificationStatus.Passed && row.Reason.Length == 0 && row.Observation != null,
                "Runnable rows cannot fail, skip or omit their observed result.");
            if (outcome == null) throw new InvalidDataException("Runnable workload is missing its expected outcome.");
            switch (transport, row.Observation)
            {
                case (VerificationTransport.InProcess, ObservedResult observed):
                    outcome.Verify(observed);
                    break;
                case (VerificationTransport.ManagedProcess, ManagedProcessObservation { Output: { } output, Probe: { } probe }):
                    Require(probe.MatchesRuntime(report.RuntimeMajor, report.Runtime, report.Architecture)
                        && probe.MatchesExecution(ProbeMode.Public, allocationCounters: false),
                        "Process correctness used another runtime, execution or instrumentation lane.");
                    outcome.Verify(output.ExitCode, output.Stdout, output.Stderr, probe.Files, probe.Host);
                    break;
                case (VerificationTransport.NativeDirect or VerificationTransport.WslCorrectness,
                    NativeProcessObservation { Output: { } output, Files: { } files }):
                    Require(archived || report.BashOptions != null, "Native verification is missing the launched Bash options.");
                    outcome.Verify(output.ExitCode, output.Stdout, output.Stderr, files);
                    break;
                default:
                    throw new InvalidDataException("Verification observation is incomplete or does not match its lane.");
            }
        }
        Require(expected.Count == 0, "Verification is incomplete.");
    }

    internal static VerificationAssemblyIdentity ValidateIdentity(VerificationReport report, string catalogSha256,
        VerificationTransport transport, VerificationAssemblyIdentity? assemblies = null)
    {
        ValidateCatalogIdentity(report, catalogSha256);
        var identity = assemblies ?? VerificationAssemblyIdentity.Capture();
        Require(report.HarnessSha256 == identity.HarnessSha256
            && report.InterpreterSha256 == identity.InterpreterSha256, "Verified binaries changed.");
        Require(report.RuntimeMajor == Environment.Version.Major && report.Runtime == RuntimeInformation.FrameworkDescription
            && report.OS == RuntimeInformation.OSDescription && report.Architecture == RuntimeInformation.ProcessArchitecture.ToString()
            && report.ServerGC == System.Runtime.GCSettings.IsServerGC && report.ProcessorCount == Environment.ProcessorCount,
            "Verification belongs to another runtime/environment.");
        Require(report.Transport == transport && Enum.IsDefined(transport), "Verification covers another transport.");
        return identity;
    }

    private static void ValidateCatalogIdentity(VerificationReport report, string catalogSha256)
    {
        Require(report.SchemaVersion == 2 && report.Complete, "Verification is partial or uses an unsupported schema.");
        Require(report.CatalogSha256 == catalogSha256, "Catalog changed after verification.");
        if (report.BashOptions != null)
            Require(report.Transport is VerificationTransport.NativeDirect or VerificationTransport.WslCorrectness
                && report.BashOptions.SequenceEqual(WorkloadCatalog.RequiredBashOptions),
                "Verification Bash options differ from the benchmark profile.");
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}
