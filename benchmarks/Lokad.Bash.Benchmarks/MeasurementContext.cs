using System.Text.Json;

namespace Lokad.Bash.Benchmarks;

internal enum MeasurementLane { Parse, Prepared, Public, ManagedProcess, NativeProcess }
internal sealed record VmDeclaration(bool QuietDedicated, string MachineLabel, string Isolation, string BackgroundLoad, string PowerPolicy)
{
    public static void RequireQuiet(VmDeclaration? declaration)
    {
        if (declaration is not { QuietDedicated: true } vm || string.IsNullOrWhiteSpace(vm.MachineLabel)
            || string.IsNullOrWhiteSpace(vm.Isolation) || string.IsNullOrWhiteSpace(vm.BackgroundLoad) || string.IsNullOrWhiteSpace(vm.PowerPolicy))
            throw new InvalidDataException("Comparative timing requires the supplied quiet dedicated VM and its isolation/load/power declaration.");
    }
}

internal sealed record MeasurementContext(string CatalogDirectory, string OutputDirectory, MeasurementLane Lane,
    IReadOnlyList<string> CaseIds, string? NativeExecutable, string? ProbeExecutable, VmDeclaration? Vm)
{
    public const string EnvironmentKey = "LOKAD_BASH_BENCH_CONTEXT";
    public string CatalogPath => Path.Combine(CatalogDirectory, "catalog.json");

    public static (MeasurementContext Context, Workload Workload) LoadCase(string id)
    {
        var context = ReadContext();
        var selected = context.Validate(timing: true, snapshot: null);
        return (context, selected.Single(row => row.Id == id));
    }
    public static MeasurementContext LoadMetadata()
    {
        var context = ReadContext();
        _ = context.SelectedCases(WorkloadCatalog.Read(context.CatalogPath).Cases);
        return context;
    }

    private static MeasurementContext ReadContext()
    {
        var path = Environment.GetEnvironmentVariable(EnvironmentKey) ?? throw new InvalidOperationException("Missing measurement context.");
        return JsonSerializer.Deserialize<MeasurementContext>(File.ReadAllBytes(path), WorkloadCatalog.Json)
            ?? throw new InvalidDataException("Missing measurement context.");
    }
    public IReadOnlyList<Workload> Validate(bool timing, WorkloadCatalogSnapshot? snapshot, ReferenceCatalog? referenceCatalog = null)
        => Validate(timing, snapshot, referenceCatalog, hotWindow: null).Workloads;

    internal IReadOnlyList<Workload> ValidateHotWindow(bool timing, HotEvidenceWindow window) =>
        Validate(timing, window.Catalog, window.References, window).Workloads;

    internal (IReadOnlyList<Workload> Workloads, ReferenceCatalog? References) QualifyPacket(
        bool timing, WorkloadCatalogSnapshot snapshot) =>
        Validate(timing, snapshot, referenceCatalog: null, hotWindow: null);

    private (IReadOnlyList<Workload> Workloads, ReferenceCatalog? References) Validate(bool timing, WorkloadCatalogSnapshot? snapshot,
        ReferenceCatalog? referenceCatalog, HotEvidenceWindow? hotWindow)
    {
        if (timing) VmDeclaration.RequireQuiet(Vm);
        var catalog = snapshot ?? new WorkloadCatalogSnapshot(File.ReadAllBytes(CatalogPath));
        var selected = SelectedCases(catalog.Cases);
        var assemblies = VerificationAssemblyIdentity.Capture();
        VerificationGate.Read(VerificationReport.ManagedPath(CatalogDirectory),
            catalog, VerificationTransport.InProcess, probeExecutable: null, assemblies);
        var nativeReports = new List<VerificationReport>();
        var processLane = IsProcessLane(Lane);
        foreach (var id in NativeReferenceIds(Lane))
        {
            var path = VerificationReport.NativePath(CatalogDirectory, id);
            if (!File.Exists(path)) continue;
            var report = VerificationReport.Read(path);
            if (processLane && report.Transport == VerificationTransport.WslCorrectness)
                continue;
            if (report.Transport is not (VerificationTransport.NativeDirect or VerificationTransport.WslCorrectness))
                throw new InvalidDataException("Wrong native evidence transport.");
            referenceCatalog ??= ReferenceCatalog.Read(Path.Combine(CatalogDirectory, "reference-catalog.json"));
            VerificationGate.Validate(report, catalog, report.Transport, probeExecutable: null,
                referenceCatalog.Require(id), assemblies);
            nativeReports.Add(report);
        }
        if (processLane)
        {
            var executable = ProbeExecutable ?? throw new InvalidDataException("Missing frozen managed process probe.");
            var reportPath = VerificationReport.ProcessPath(CatalogDirectory);
            if (hotWindow == null)
                VerificationGate.Read(reportPath, catalog, VerificationTransport.ManagedProcess, executable, assemblies);
            else
                VerificationGate.ReadWithFrozenProbe(reportPath, catalog, hotWindow.ProbeIdentity, assemblies);
            if (nativeReports.Count == 0)
                throw new InvalidDataException("Whole-process comparison needs direct native qualification; WSL startup is excluded.");
        }
        if (Lane == MeasurementLane.NativeProcess)
        {
            if (NativeExecutable == null) throw new InvalidDataException("Missing native executable.");
            var hash = hotWindow switch
            {
                null => Blob.HashFile(NativeExecutable),
                { NativeImage: { } image } when image.Path == NativeExecutable => image.Pin.Sha256,
                _ => throw new InvalidDataException("The selected native executable is outside its qualified hot window.")
            };
            nativeReports.RemoveAll(report => report.Reference?.Sha256 != hash);
            if (nativeReports.Count == 0)
                throw new InvalidDataException("Measured native executable differs from the pinned verified binary.");
        }
        if (selected.Any(workload => !workload.ManagedTimingOnly && !nativeReports.Any(report => workload.NativeExclusion(
                (report.Reference ?? throw new InvalidDataException("Missing reference.")).Id).Length == 0)))
            throw new InvalidDataException("Selected cases lack native equivalence evidence for their locale/reference; UTF-8 rows need pinned GNU Linux C.utf8.");
        return (selected, referenceCatalog);
    }

    internal static bool IsProcessLane(MeasurementLane lane) =>
        lane is MeasurementLane.ManagedProcess or MeasurementLane.NativeProcess;

    internal static string[] NativeReferenceIds(MeasurementLane lane) =>
        IsProcessLane(lane) ? [NativeInvocation.ReferenceId(distribution: null)] : ["gnu-msys", "gnu-linux"];

    internal IReadOnlyList<Workload> SelectedCases(IReadOnlyList<Workload> cases)
    {
        if (Environment.Version.Major is not (10 or 11) || !Enum.IsDefined(Lane)) throw new InvalidDataException("Unsupported benchmark runtime or lane.");
        var ids = CaseIds.ToHashSet(StringComparer.Ordinal);
        var selected = cases.Where(workload => ids.Contains(workload.Id)).ToArray();
        if (selected.Length != ids.Count || ids.Count == 0 || ids.Count != CaseIds.Count
            || selected.Any(workload => workload.SkipReason.Length > 0
                || IsProcessLane(Lane) && workload.ProcessComparisonExclusion.Length > 0))
            throw new InvalidDataException("Measurement selection contains missing, repeated or excluded cases.");
        return selected;
    }

    public void Write(string path) => EvidenceFiles.WriteJson(path, this);
}
