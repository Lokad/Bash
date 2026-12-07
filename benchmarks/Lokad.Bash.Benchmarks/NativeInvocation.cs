using System.Diagnostics;

namespace Lokad.Bash.Benchmarks;

internal sealed record ExecutableIdentity(string Version, string Sha256);

/// <summary>GNU process startup, script-file parsing and byte transport are one declared boundary.</summary>
internal sealed class NativeInvocation
{
    private readonly ProcessStartInfo _start;
    private readonly string _fixtures;
    private readonly ReadOnlyMemory<byte> _input;
    private readonly ChildTransport _transport;
    public NativeInvocation(Workload workload, string executable, string? distribution, string root, string? resourceCollector)
    {
        EvidenceFiles.CreateDirectory(root);
        _fixtures = Path.Combine(root, "fixtures");
        Directory.CreateDirectory(_fixtures);
        EvidenceFiles.WriteBytes(Path.Combine(root, "script.bash"), workload.Script.Bytes.Span);
        foreach (var file in workload.Files)
        {
            var path = Path.Combine(_fixtures, file.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? _fixtures);
            EvidenceFiles.WriteBytes(path, file.Value.Bytes.Span);
        }
        _input = workload.Input.Bytes;
        _transport = distribution == null ? ChildTransport.Direct : ChildTransport.WslTimeout;
        _start = Start(distribution != null ? "/usr/bin/timeout" : resourceCollector ?? executable, distribution, workload.Locale);
        if (distribution != null)
        {
            var deadline = workload.Variant == WorkloadVariant.StartupAmortized ? "170s" : "55s";
            foreach (var argument in new[] { "--kill-after=2s", deadline, resourceCollector ?? executable }) _start.ArgumentList.Add(argument);
        }
        if (resourceCollector != null)
            foreach (var argument in new[] { "--quiet", "--format=%M\\n%x", "--output=../native-resource.txt", executable }) _start.ArgumentList.Add(argument);
        _start.WorkingDirectory = _fixtures;
        // A file avoids Windows argv and Linux per-argument limits for adverse source literals.
        foreach (var option in WorkloadCatalog.RequiredBashOptions)
            _start.ArgumentList.Add(option);
        _start.ArgumentList.Add("../script.bash");
    }

    internal string[] ReadBashOptions()
    {
        var arguments = _start.ArgumentList;
        var optionCount = WorkloadCatalog.RequiredBashOptions.Count;
        var firstOption = arguments.Count - optionCount - 1; // The final argument is the script path.
        return arguments.Skip(firstOption).Take(optionCount).ToArray();
    }

    public Task<ProcessOutput> RunAsync(CancellationToken token, byte[]? stderrPrefix = null) =>
        ProcessTransport.RunAsync(_start, _input, _transport, stderrPrefix, token);

    public IReadOnlyDictionary<string, ContentDigest> ObserveFiles() =>
        Directory.EnumerateFiles(_fixtures, "*", SearchOption.AllDirectories).ToDictionary(
            file => Path.GetRelativePath(_fixtures, file).Replace('\\', '/'),
            file =>
            {
                using var stream = File.OpenRead(file);
                return new ContentDigest(stream.Length, Blob.Hash(stream));
            }, StringComparer.Ordinal);

    public static async Task<ReferencePin> VerifyReferenceAsync(string executable, string? distribution, ReferencePin pin, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var hash = await HashExecutableAsync(executable, distribution, token).ConfigureAwait(false);
        if (hash != pin.Sha256) throw new InvalidDataException("GNU Bash hash differs from the pinned reference.");
        await VerifyReferenceVersionAsync(executable, distribution, pin, token).ConfigureAwait(false);
        return pin;
    }

    internal static async Task VerifyReferenceVersionAsync(string executable, string? distribution, ReferencePin pin, CancellationToken token)
    {
        if (await ReadVersionAsync(executable, distribution, token).ConfigureAwait(false) != pin.Version)
            throw new InvalidDataException("GNU Bash version differs from the pinned reference.");
    }

    internal static string PrepareReferenceImage(string executable, string? distribution, string directory)
    {
        if (!OperatingSystem.IsLinux() || distribution != null)
            return executable;

        Directory.CreateDirectory(directory);
        var image = Path.Combine(directory, "bash");
        CopyReferenceImage(executable, image);
        return image;
    }

    internal static void CopyReferenceImage(string executable, string image)
    {
        File.Copy(executable, image);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(image, File.GetUnixFileMode(executable));
    }

    internal static string ReferenceId(string? distribution) =>
        distribution != null || !OperatingSystem.IsWindows() ? "gnu-linux" : "gnu-msys";

    public static async Task<ExecutableIdentity> IdentifyExecutableAsync(string executable, string? distribution, CancellationToken token)
        => new(await ReadVersionAsync(executable, distribution, token).ConfigureAwait(false),
            await HashExecutableAsync(executable, distribution, token).ConfigureAwait(false));

    private static async Task<string> ReadVersionAsync(string executable, string? distribution, CancellationToken token) =>
        (await ReadCommandAsync(executable, ["--version"], distribution, token).ConfigureAwait(false)).Split('\n')[0].TrimEnd('\r');

    private static async Task<string> HashExecutableAsync(string executable, string? distribution, CancellationToken token) =>
        distribution == null ? Blob.HashFile(executable)
            : (await ReadCommandAsync("/usr/bin/sha256sum", ["--", executable], distribution, token).ConfigureAwait(false)).Split(' ')[0];
    public static async Task<string> ReadCommandAsync(string executable, IReadOnlyList<string> arguments, string? distribution, CancellationToken token)
    {
        var identity = Start(distribution == null ? executable : "/usr/bin/timeout", distribution, "C");
        if (distribution != null)
            foreach (var argument in new[] { "--kill-after=2s", "10s", executable }) identity.ArgumentList.Add(argument);
        foreach (var argument in arguments) identity.ArgumentList.Add(argument);
        var transport = distribution == null ? ChildTransport.Direct : ChildTransport.WslTimeout;
        var (status, output, error) = await ProcessTransport.CaptureAsync(identity, ReadOnlyMemory<byte>.Empty, transport,
            static (reader, cancellation) => reader.ReadToEndAsync(cancellation),
            static (reader, cancellation) => reader.ReadToEndAsync(cancellation), token).ConfigureAwait(false);
        if (status != 0 || error.Length != 0)
            throw new InvalidDataException("Reference identification failed or timed out.");
        return output;
    }

    private static ProcessStartInfo Start(string executable, string? distribution, string locale)
    {
        var start = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (distribution != null)
        {
            start.FileName = Path.Combine(Environment.SystemDirectory, "wsl.exe");
            foreach (var argument in new[] { "--distribution", distribution, "--exec", "/usr/bin/env", "-i",
                    "LC_ALL=" + locale, "LANG=" + locale, "PATH=/usr/bin:/bin", executable })
                start.ArgumentList.Add(argument);
        }
        else
        {
            start.FileName = executable;
            start.Environment["LC_ALL"] = locale;
            start.Environment["LANG"] = locale;
            start.Environment["PATH"] = OperatingSystem.IsWindows() ? @"C:\Program Files\Git\usr\bin;C:\Windows\System32" : "/usr/bin:/bin";
        }
        return start;
    }
}
