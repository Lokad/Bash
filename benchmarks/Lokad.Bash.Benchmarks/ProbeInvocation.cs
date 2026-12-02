using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Lokad.Bash.Benchmarks;

internal sealed record ProbeIdentity(string ExecutableSha256, string AssemblySha256, string RuntimeConfigSha256,
    string DependenciesSha256, string InterpreterSha256);

/// <summary>Prepares files outside the measured fresh-process boundary.</summary>
internal sealed class ProbeInvocation
{
    private const int StderrPrefixBytes = 4096;
    private readonly ProcessStartInfo _start;
    private readonly string _resultPath;
    private readonly byte[]? _stderrPrefix;

    public ProbeInvocation(Workload workload, ProbeMode mode, bool allocationCounters, string executable, string root,
        bool captureStderr)
    {
        _stderrPrefix = captureStderr ? new byte[StderrPrefixBytes] : null;
        EvidenceFiles.CreateDirectory(root);
        var fixtures = Path.Combine(root, "fixtures");
        Directory.CreateDirectory(fixtures);
        EvidenceFiles.WriteBytes(Path.Combine(root, "script.bash"), workload.Script.Bytes);
        EvidenceFiles.WriteBytes(Path.Combine(root, "stdin.bin"), workload.Input.Bytes);
        foreach (var file in workload.Files)
        {
            var path = Path.Combine(fixtures, file.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? fixtures);
            EvidenceFiles.WriteBytes(path, file.Value.Bytes);
        }
        var request = new ProbeRequest(mode, checked((int)workload.Script.Length), checked((int)workload.Input.Length),
            workload.Files.ToDictionary(pair => pair.Key, pair => checked((int)pair.Value.Length), StringComparer.Ordinal), allocationCounters);
        EvidenceFiles.WriteJson(Path.Combine(root, "request.json"), request);
        _resultPath = Path.Combine(root, "result.json");
        _start = new ProcessStartInfo(Path.GetFullPath(executable)) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = fixtures };
        _start.Environment.Clear();
        if (OperatingSystem.IsWindows()) _start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { } dotnet) _start.Environment["DOTNET_ROOT"] = dotnet;
        _start.Environment["LC_ALL"] = workload.Locale;
        _start.Environment["LANG"] = workload.Locale;
        foreach (var argument in new[] { "../script.bash", "../request.json", "../result.json" }) _start.ArgumentList.Add(argument);
        if (OperatingSystem.IsLinux() && Environment.Version.Major >= 11)
            _start.ArgumentList.Add(ProbeRequest.OwnOutputPipeArgument);
    }

    public Task<ProcessOutput> RunAsync(CancellationToken token) =>
        ProcessTransport.RunAsync(_start, ReadOnlyMemory<byte>.Empty, waitForWslTimeout: false, _stderrPrefix, token);

    public ReadOnlyMemory<byte> CapturedStderr(ProcessOutput output)
    {
        if (_stderrPrefix == null || output.Stderr.Bytes > _stderrPrefix.Length)
            throw new InvalidDataException("The complete child stderr was not captured.");
        return _stderrPrefix.AsMemory(0, checked((int)output.Stderr.Bytes));
    }

    public ProbeResult ObserveResult(ProcessOutput output)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(_resultPath); }
        catch (FileNotFoundException error)
        {
            var message = $"Managed probe exited with status {output.ExitCode} without writing its result. "
                + $"Stderr contains {output.Stderr.Bytes} bytes (SHA-256 {output.Stderr.Sha256}).";
            var count = (int)Math.Min(output.Stderr.Bytes, _stderrPrefix?.Length ?? 0);
            if (_stderrPrefix != null && count > 0)
            {
                message += "\n" + Encoding.UTF8.GetString(_stderrPrefix.AsSpan(0, count));
                if (count < output.Stderr.Bytes)
                    message += $"\n[stderr preview limited to {count} bytes]";
            }
            throw new InvalidDataException(message, error);
        }

        var result = JsonSerializer.Deserialize<ProbeResult>(bytes, WorkloadCatalog.Json)
            ?? throw new InvalidDataException("Probe did not report completion.");
        if (result.RuntimeMajor != Environment.Version.Major || result.Runtime != System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription
            || result.Architecture != System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString())
            throw new InvalidDataException("Probe ran on a different runtime or architecture.");
        return result;
    }

    public static string FindExecutable() =>
        Path.Combine(VerificationGate.FindCheckout(), "benchmarks", "Lokad.Bash.Probe", "bin", "Release",
            $"net{Environment.Version.Major}.0", OperatingSystem.IsWindows() ? "Lokad.Bash.Probe.exe" : "Lokad.Bash.Probe");

    public static (string Executable, ProbeIdentity Identity) Freeze(string destination)
    {
        var executable = FindExecutable();
        var identity = Identify(executable);
        var source = Path.GetDirectoryName(executable) ?? throw new InvalidDataException("Probe has no directory.");
        var appHost = Path.GetFileName(executable);
        EvidenceFiles.CreateDirectory(destination);
        foreach (var name in new[] { appHost, "Lokad.Bash.Probe.dll", "Lokad.Bash.Probe.runtimeconfig.json",
            "Lokad.Bash.Probe.deps.json", "Lokad.Bash.dll" })
            File.Copy(Path.Combine(source, name), Path.Combine(destination, name));
        var frozen = Path.Combine(destination, appHost);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(frozen, File.GetUnixFileMode(executable));
        if (Identify(frozen) != identity)
            throw new InvalidDataException("Probe build changed while freezing its binaries.");
        return (frozen, identity);
    }

    public static ProbeIdentity Identify(string executable)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(executable)) ?? throw new ArgumentException("Probe has no directory.");
        var dependencyFile = Path.Combine(directory, "Lokad.Bash.Probe.deps.json");
        var dependencies = File.ReadAllBytes(dependencyFile);
        using (var deps = JsonDocument.Parse(dependencies))
            if (deps.RootElement.GetProperty("libraries").EnumerateObject().Any(library => library.Name.StartsWith("BenchmarkDotNet", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The minimal process probe must not depend on BenchmarkDotNet.");
        var interpreter = Blob.HashFile(Path.Combine(directory, "Lokad.Bash.dll"));
        if (interpreter != Blob.HashFile(typeof(BashScript).Assembly.Location))
            throw new InvalidDataException("Probe and driver load different interpreter assemblies.");
        return new(Blob.HashFile(executable),
            Blob.HashFile(Path.Combine(directory, "Lokad.Bash.Probe.dll")),
            Blob.HashFile(Path.Combine(directory, "Lokad.Bash.Probe.runtimeconfig.json")),
            Blob.Hash(dependencies), interpreter);
    }
}
