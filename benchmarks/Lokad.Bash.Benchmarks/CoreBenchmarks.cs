using System.Text.Json;
using BenchmarkDotNet.Attributes;

namespace Lokad.Bash.Benchmarks;

internal sealed record MicroContext(string Directory, IReadOnlyList<string> CaseIds, VmDeclaration? Vm)
{
    public const string EnvironmentKey = "LOKAD_BASH_MICRO_CONTEXT";
    private string CatalogPath => Path.Combine(Directory, "micro-catalog.json");

    public static MicroWorkload LoadCase(string caseId)
    {
        var context = ReadContext();
        RequireSupportedRuntime();
        var bytes = File.ReadAllBytes(context.CatalogPath);
        var catalog = MicroCatalog.Read(bytes);
        context.ValidateSelection(catalog);
        VmDeclaration.RequireQuiet(context.Vm);
        MicroGate.Verify(context.Directory, catalog, Blob.Hash(bytes));
        return catalog.Cases.Single(row => row.Id == caseId);
    }

    public static MicroContext LoadMetadata()
    {
        var context = ReadContext();
        RequireSupportedRuntime();
        context.ValidateSelection(MicroCatalog.Read(context.CatalogPath));
        return context;
    }

    private static MicroContext ReadContext()
    {
        var path = Environment.GetEnvironmentVariable(EnvironmentKey) ?? throw new InvalidOperationException("Missing micro context.");
        return JsonSerializer.Deserialize<MicroContext>(File.ReadAllBytes(path), WorkloadCatalog.Json)
            ?? throw new InvalidDataException("Missing micro context.");
    }

    public void Validate(bool timing, MicroCatalog catalog, string catalogSha256)
    {
        RequireSupportedRuntime();
        if (timing) VmDeclaration.RequireQuiet(Vm);
        MicroGate.Verify(Directory, catalog, catalogSha256);
        ValidateSelection(catalog);
    }

    private static void RequireSupportedRuntime()
    {
        if (Environment.Version.Major is not (10 or 11)) throw new InvalidDataException("Unsupported micro runtime.");
    }

    private void ValidateSelection(MicroCatalog catalog)
    {
        var selected = catalog.Cases.Count(row => CaseIds.Contains(row.Id));
        if (selected == 0 || selected != CaseIds.Count || CaseIds.Distinct().Count() != CaseIds.Count)
            throw new InvalidDataException("Micro selection is empty, duplicated or unknown.");
    }
}

/// <summary>Only synchronous kernels with completed callbacks; no asynchronous allocation claim.</summary>
[MemoryDiagnoser]
public class CoreBenchmarks
{
    private MicroInvocation? _invocation;
    [ParamsSource(nameof(Cases))] public string CaseId { get; set; } = "";
    public IEnumerable<string> Cases => MeasurementDispatch.DiscoveryCaseIds ?? MicroContext.LoadMetadata().CaseIds;
    [GlobalSetup] public void Setup() => Prepare(MicroContext.LoadCase(CaseId));
    internal void Prepare(MicroWorkload row)
    {
        _invocation = new MicroInvocation(row);
        MicroInvocation.Verify(row, _invocation.Observe());
    }
    [Benchmark] public long Run() => (_invocation ?? throw new InvalidOperationException("Micro setup did not run.")).Run();
    [GlobalCleanup] public void Cleanup() { _invocation?.Dispose(); _invocation = null; }
}
