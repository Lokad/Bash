using System.Text.Json;

namespace Lokad.Bash.Benchmarks;

internal static class EvidenceFiles
{
    public static void CopyBenchmarkEvidence(string source, string destination, MeasurementLane lane)
    {
        foreach (var (name, path) in MeasurementInputs(source, lane))
            File.Copy(path, Path.Combine(destination, name));
    }

    internal static IEnumerable<(string Name, string Path)> MeasurementInputs(string source, MeasurementLane lane)
    {
        var reports = new List<string> { VerificationReport.ManagedPath(source) };
        if (MeasurementContext.IsProcessLane(lane))
            reports.Add(VerificationReport.ProcessPath(source));
        foreach (var id in MeasurementContext.NativeReferenceIds(lane))
            reports.Add(VerificationReport.NativePath(source, id));
        return BenchmarkInputs(source, CheckoutPaths.FindReferenceCatalog(), reports.Where(File.Exists));
    }

    internal static IEnumerable<(string Name, string Path)> BenchmarkInputs(string directory, string referenceCatalog,
        IEnumerable<string>? reports = null)
    {
        yield return ("catalog.json", Path.Combine(directory, "catalog.json"));
        yield return ("reference-catalog.json", referenceCatalog);
        foreach (var report in reports ?? Directory.EnumerateFiles(directory, "*verification.json").Order(StringComparer.Ordinal))
            yield return (Path.GetFileName(report), report);
    }

    public static void CreateDirectory(string path)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.GetDirectoryName(fullPath) ?? throw new IOException("An evidence directory needs a parent.");
        Directory.CreateDirectory(parent);
        // CreateDirectory accepts existing directories. Reserve this name while
        // checking and creating it so concurrent producers cannot share a packet.
        using var claim = new FileStream(fullPath + ".creating", FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 1, FileOptions.DeleteOnClose);
        if (Path.Exists(fullPath))
            throw new IOException("Evidence directory already exists: " + fullPath);
        Directory.CreateDirectory(fullPath);
    }

    public static FileStream Create(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);

    public static void WriteBytes(string path, ReadOnlySpan<byte> bytes)
    {
        using var stream = Create(path);
        stream.Write(bytes);
    }

    public static void WriteJson<T>(string path, T value)
    {
        using var stream = Create(path);
        WriteJson(stream, value);
    }

    public static void WriteJson<T>(Stream stream, T value) => JsonSerializer.Serialize(stream, value, WorkloadCatalog.Json);
}
