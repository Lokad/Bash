using System.Globalization;
using System.Text;
using BenchmarkDotNet.Environments;

namespace Lokad.Bash.Benchmarks;

internal sealed record NativeResource(long MaximumResidentKiB, long MaximumResidentBytes, int ReportedExitCode);

/// <summary>Separate Linux GNU-time high-water observation; never observes the CLR parent or WSL launcher.</summary>
internal static class NativeMemory
{
    private enum CollectionPhase
    {
        IdentifyHarness, StageCatalog, StageNativeReport, QualifyNativeReport, StageReferenceImage, IdentifyReference, IdentifyCollector,
        IdentifyPlatform, IdentifySource, StageInvocation, RunProcess, ObserveFiles, VerifyOutcome, ReadResource, ParseResource
    }

    public static async Task RunAsync(string[] args)
    {
        if (args.Length is not (5 or 6))
        {
            BenchmarkCommandLine.InvalidArguments(args[0]);
            return;
        }
        var distribution = args.Length == 6 ? args[5] : null;
        if (!OperatingSystem.IsLinux() && distribution == null)
            throw new InvalidOperationException("Native RSS collection uses Linux GNU time; Windows qualification requires an explicit WSL distribution.");
        var directory = Path.GetFullPath(args[1]);
        var catalogPath = Path.Combine(directory, "catalog.json");
        var catalogBytes = File.ReadAllBytes(catalogPath);
        var catalog = new WorkloadCatalogSnapshot(catalogBytes);
        var workload = catalog.Cases.Single(row => row.Id == args[2]);
        var pin = ReferenceCatalog.Read(CheckoutPaths.FindReferenceCatalog()).Require("gnu-linux");
        var exclusion = workload.NativeExclusion(pin.Id);
        if (exclusion.Length > 0) throw new InvalidDataException(exclusion);
        var transport = distribution == null ? VerificationTransport.NativeDirect : VerificationTransport.WslCorrectness;
        var root = Path.Combine(directory, "memory", $"Native-net{Environment.Version.Major}-" + Guid.NewGuid().ToString("N"));
        EvidenceFiles.CreateDirectory(root);
        var nativeReport = VerificationReport.NativePath(root, pin.Id);
        var child = Path.Combine(root, "child");
        var receipt = Path.Combine(root, "result.json");
        string? harnessSha256 = null;
        ExecutableIdentity? identity = null;
        string? platform = null;
        MeasurementDispatch.SourceIdentity? source = null;
        string? environment = null;
        ProcessOutput? output = null;
        NativeResource? resource = null;
        Blob? raw = null;
        IReadOnlyDictionary<string, ContentDigest>? files = null;
        var phase = CollectionPhase.IdentifyHarness;
        Exception? failure = null;
        try
        {
            harnessSha256 = Blob.HashFile(typeof(NativeMemory).Assembly.Location);
            phase = CollectionPhase.StageCatalog;
            EvidenceFiles.WriteBytes(Path.Combine(root, "catalog.json"), catalogBytes);
            phase = CollectionPhase.StageNativeReport;
            File.Copy(VerificationReport.NativePath(directory, pin.Id), nativeReport);
            phase = CollectionPhase.QualifyNativeReport;
            var assemblies = new VerificationAssemblyIdentity(harnessSha256, Blob.HashFile(typeof(BashScript).Assembly.Location));
            VerificationGate.Read(nativeReport, catalog, transport, probeExecutable: null, assemblies, expectedReference: pin);

            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            phase = CollectionPhase.StageReferenceImage;
            var native = distribution == null ? Path.GetFullPath(args[3]) : args[3];
            native = NativeInvocation.PrepareReferenceImage(native, distribution, Path.Combine(root, "native"));
            phase = CollectionPhase.IdentifyReference;
            await NativeInvocation.VerifyReferenceAsync(native, distribution, pin, deadline.Token);
            phase = CollectionPhase.IdentifyCollector;
            var collector = distribution == null ? Path.GetFullPath(args[4]) : args[4];
            identity = await NativeInvocation.IdentifyExecutableAsync(collector, distribution, deadline.Token);
            if (!identity.Version.StartsWith("time (GNU Time)", StringComparison.Ordinal))
                throw new InvalidDataException("RSS collection requires GNU time, identified by its reported version and binary hash.");
            phase = CollectionPhase.IdentifyPlatform;
            platform = (await NativeInvocation.ReadCommandAsync("/usr/bin/uname", ["-srm"], distribution, deadline.Token)).TrimEnd();
            if (!platform.StartsWith("Linux ", StringComparison.Ordinal)) throw new InvalidDataException("Native RSS units require a Linux kernel.");
            phase = CollectionPhase.IdentifySource;
            source = MeasurementDispatch.IdentifySource();
            environment = HostEnvironmentInfo.GetInformation();

            phase = CollectionPhase.StageInvocation;
            var invocation = new NativeInvocation(workload, native, distribution, child, collector);
            phase = CollectionPhase.RunProcess;
            output = await invocation.RunAsync(deadline.Token);
            phase = CollectionPhase.ObserveFiles;
            files = invocation.ObserveFiles();
            phase = CollectionPhase.VerifyOutcome;
            new WorkloadOutcome(workload).Verify(output.ExitCode, output.Stdout, output.Stderr, files);
            phase = CollectionPhase.ReadResource;
            var path = Path.Combine(child, "native-resource.txt");
            if (new FileInfo(path).Length > 128) throw new InvalidDataException("Unexpected native resource output size.");
            raw = Blob.FromBytes(File.ReadAllBytes(path));
            phase = CollectionPhase.ParseResource;
            resource = Parse(raw.Bytes.Span, output.ExitCode);
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try { Write(); }
            catch (Exception receiptError) when (failure != null)
            {
                if (!failure.Data.IsReadOnly)
                    failure.Data["NativeMemoryReceiptFailure"] = receiptError;
            }
        }
        Console.WriteLine("Linux native RSS/status/output invocation verified. No throughput timings collected. Evidence: " + receipt);

        void Write() => EvidenceFiles.WriteJson(receipt, new
        {
            schemaVersion = 1, complete = failure == null, throughputTimingsCollected = false, singleColdInvocation = true,
            recordedAt = DateTimeOffset.UtcNow, source, environment, nativePlatform = platform,
            transport, reference = pin, collector = identity, resourceFormat = "%M\\n%x",
            resourceRecordValidated = resource != null,
            workload.Id, workload.Locale, workload.Variant, workload.Rounds,
            catalogSha256 = catalog.Sha256,
            harnessSha256,
            output, files, raw, resource,
            failure = failure == null ? null : new { phase, diagnostic = failure.Message },
            scope = "Linux GNU time %M high-water RSS in KiB, including startup/script parsing. It is not summed simultaneous process-tree residency. This separate instrumented invocation verifies exact shell status/output/effects. No parent CLR or Windows/WSL launcher memory is observed. Compare neither this metric nor cooperative live admission with cumulative managed allocation bytes."
        });
    }

    internal static NativeResource Parse(ReadOnlySpan<byte> bytes, int expectedExit)
    {
        if (bytes.Length > 128) throw new InvalidDataException("Unexpected native resource output size.");
        var lines = Encoding.ASCII.GetString(bytes).Split('\n');
        if (lines.Length != 3 || lines[2].Length != 0
            || !long.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var rss) || rss <= 0 || rss > long.MaxValue / 1024
            || !int.TryParse(lines[1], NumberStyles.None, CultureInfo.InvariantCulture, out var exit) || exit != expectedExit || exit is < 0 or > 255)
            throw new InvalidDataException("Native resource output is missing, malformed, unmeasured or reports a different status.");
        return new(rss, rss * 1024, exit);
    }
}
