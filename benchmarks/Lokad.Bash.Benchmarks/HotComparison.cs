using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Lokad.Bash.Benchmarks;

/// <summary>Compares repeated timed batches in resident shells after discarding warmup batches.</summary>
internal static class HotComparison
{
    internal const int MaximumTranscriptBytes = 4096;
    private const string TimerPrefix = "lokad-hot ";

    public static async Task RunAsync(string[] args)
    {
        var measure = args[0] == "measure-hot";
#if DEBUG
        if (measure) throw new InvalidOperationException("Measurement requires Release.");
#endif
        var required = measure ? 5 : 4;
        if (args.Length < required || args.Length > required + (measure ? 2 : 1))
        {
            BenchmarkCommandLine.InvalidArguments(args[0]);
            return;
        }
        if (!OperatingSystem.IsLinux() || Environment.Version.Major != 11)
            throw new InvalidOperationException("Hot comparisons require direct Linux Bash and .NET 11.");
        var repetitions = 1;
        if (args.Length > required && (!int.TryParse(args[required], NumberStyles.None, CultureInfo.InvariantCulture, out repetitions)
            || repetitions is < 1 or > HotTimingReceipt.MaximumRepetitions))
        {
            BenchmarkCommandLine.InvalidArguments(args[0], $"Repetitions must be in [1, {HotTimingReceipt.MaximumRepetitions}].");
            return;
        }
        var warmups = measure ? HotTimingReceipt.MinimumWarmups : 1;
        if (args.Length > required + 1)
        {
            if (!int.TryParse(args[required + 1], NumberStyles.None, CultureInfo.InvariantCulture, out warmups)
                || warmups is < HotTimingReceipt.MinimumWarmups or > HotTimingReceipt.MaximumWarmups)
            {
                BenchmarkCommandLine.InvalidArguments(args[0],
                    $"Warmup batches must be in [{HotTimingReceipt.MinimumWarmups}, {HotTimingReceipt.MaximumWarmups}].");
                return;
            }
        }

        var source = measure ? MeasurementDispatch.IdentifySource() : null;
        var vm = measure ? JsonSerializer.Deserialize<VmDeclaration>(File.ReadAllBytes(args[4]), WorkloadCatalog.Json) : null;
        if (source != null)
        {
            VmDeclaration.RequireQuiet(vm);
            source.RequireMatchingBuild();
        }

        var catalogDirectory = Path.GetFullPath(args[1]);
        var nativeExecutable = Path.GetFullPath(args[2]);
        var caseId = args[3];
        var (window, workload, measuredSource) = HotEvidenceWindow.Open(catalogDirectory, CheckoutPaths.FindReferenceCatalog(),
            ProbeInvocation.FindExecutable(), caseId, Qualify, nativeExecutable);
        var image = window.NativeImage ?? throw new InvalidDataException("Missing owned GNU Bash image.");
        var nativeImage = image.Path;
        using var campaignDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        await NativeInvocation.VerifyReferenceVersionAsync(nativeImage, null, image.Pin, campaignDeadline.Token);
        var root = Path.Combine(catalogDirectory, "hot", Guid.NewGuid().ToString("N"));
        EvidenceFiles.CreateDirectory(root);

        var samples = measure ? HotTimingReceipt.SampleCount : 1;
        var sampleCount = warmups + samples;
        var driver = workload with { Script = TimedScript(workload, sampleCount, repetitions) };
        (Workload Workload, WorkloadOutcome Expected)? setup = null;
        if (measure)
        {
            var empty = Blob.FromText("");
            var control = workload with { Script = Blob.FromText(":"), Expected = new(0, empty, empty, new Dictionary<string, Blob>()) };
            setup = (control, new WorkloadOutcome(control));
        }
        var expectedOutput = ExpectedOutput(workload, sampleCount, repetitions);
        var runs = new List<HotLaunch>();
        for (var index = 0; index < (measure ? HotTimingReceipt.LaunchCount : 1); index++)
        {
            var launchRoot = Path.Combine(root, $"launch-{index + 1}");
            var nativeFirst = index % 2 == 0;
            var first = await RunLaneAsync(launchRoot, nativeFirst);
            var second = await RunLaneAsync(launchRoot, !nativeFirst);
            runs.Add(nativeFirst ? new(second, first) : new(first, second));
        }

        if (vm != null)
        {
            var measuredBuild = measuredSource ?? throw new InvalidOperationException("Missing hot measurement build identity.");
            var receipt = new HotTimingReceipt(measuredBuild, vm, image.Pin, window.ProbeIdentity, window.Catalog.Sha256,
                window.ManifestSha256, RuntimeInformation.FrameworkDescription, RuntimeInformation.OSDescription,
                RuntimeInformation.ProcessArchitecture.ToString(), Environment.ProcessorCount, System.Runtime.GCSettings.IsServerGC,
                workload.Id, workload.Locale, workload.WorkUnit, checked(workload.WorkUnits * repetitions), repetitions, warmups,
                samples, driver.Script.Sha256, expectedOutput, runs.ToArray()) { SchemaVersion = HotTimingReceipt.CurrentSchema };
            var summary = receipt.Summarize();
            HotEvidenceWindow.RetainCaseDriver(root, driver.Script);
            EvidenceFiles.WriteJson(Path.Combine(root, summary.FileName), receipt.WithSummary(summary));
            Console.WriteLine(summary switch
            {
                HotTimingReceipt.Summary.Bound bound =>
                    FormattableString.Invariant($"{workload.Id}: conservative ratio upper bound {bound.UpperBound:F4}×. {root}"),
                HotTimingReceipt.Summary.Measured measured =>
                    FormattableString.Invariant($"{workload.Id}: {measured.ManagedMedian:F3} ms / {measured.NativeMedian:F3} ms = {measured.Ratio:F3}×. {root}"),
                _ => throw new InvalidOperationException("Unknown hot timing summary.")
            });
        }
        else Console.WriteLine($"Verified the timed driver for {workload.Id}. No timing result recorded. {root}");

        MeasurementDispatch.SourceIdentity? Qualify(HotEvidenceWindow evidence, Workload selected)
        {
            var build = source?.WithProbe(evidence.Probe);
            build?.RequireMatchingBuild(requireProbe: true);
            var verification = new MeasurementContext(evidence.Root, evidence.Root, MeasurementLane.NativeProcess,
                [selected.Id], evidence.NativeImage?.Path, evidence.Probe, vm);
            verification.ValidateHotWindow(timing: measure, evidence);
            return build;
        }

        async Task<HotLaneRun> RunLaneAsync(string launchRoot, bool native)
        {
            var laneRoot = Path.Combine(launchRoot, native ? "native" : "managed");
            using var laneDeadline = CancellationTokenSource.CreateLinkedTokenSource(campaignDeadline.Token);
            laneDeadline.CancelAfter(TimeSpan.FromMinutes(3));
            var token = laneDeadline.Token;
            double? setupMs = null;
            if (setup is { } control)
            {
                if (native)
                {
                    var invocation = new NativeInvocation(control.Workload, nativeImage, null, Path.Combine(laneRoot, "setup"), null);
                    var start = Stopwatch.GetTimestamp();
                    var output = await invocation.RunAsync(token);
                    setupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    control.Expected.Verify(output.ExitCode, output.Stdout, output.Stderr, invocation.ObserveFiles());
                }
                else
                {
                    var invocation = new ProbeInvocation(control.Workload, ProbeMode.HotPrepared, false, window.Probe, Path.Combine(laneRoot, "setup"), false);
                    var start = Stopwatch.GetTimestamp();
                    var output = await invocation.RunAsync(token);
                    setupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    VerifyManagedSetup(invocation, output, control.Expected);
                }
            }

            ProcessOutput timed;
            ReadOnlyMemory<byte> stderr;
            IReadOnlyDictionary<string, ContentDigest> files;
            bool? serverGC = null;
            var samplesDirectory = Path.Combine(laneRoot, "samples");
            if (native)
            {
                var prefix = new byte[MaximumTranscriptBytes];
                var invocation = new NativeInvocation(driver, nativeImage, null, samplesDirectory, null);
                HotEvidenceWindow.VerifyStagedDriver(samplesDirectory, driver.Script.Sha256);
                timed = await invocation.RunAsync(token, prefix);
                if (timed.Stderr.Bytes > prefix.Length) throw new InvalidDataException("GNU timing transcript exceeded its bound.");
                stderr = prefix.AsMemory(0, checked((int)timed.Stderr.Bytes));
                files = invocation.ObserveFiles();
            }
            else
            {
                var invocation = new ProbeInvocation(driver, ProbeMode.HotPrepared, false, window.Probe,
                    samplesDirectory, stderrCaptureBytes: MaximumTranscriptBytes, attestSource: true);
                HotEvidenceWindow.VerifyStagedDriver(samplesDirectory, driver.Script.Sha256);
                timed = await invocation.RunAsync(token);
                var result = invocation.ObserveResult(timed);
                stderr = invocation.CapturedStderr(timed);
                files = result.Files;
                serverGC = result.ServerGC;
            }

            if (timed.ExitCode != 0 || timed.Stdout != expectedOutput || files.Count != 0)
                throw new InvalidDataException($"{workload.Id}: {laneRoot} did not complete with the expected stdout, status and file effects.");
            var milliseconds = ReadSamples(stderr.Span, sampleCount);
            var hot = milliseconds[warmups..];
            if (measure)
            {
                if (native && hot.Min() < HotTimingReceipt.MinimumSampleMs)
                    throw HotTimingReceipt.ShortBatch(workload.Id);
                EvidenceFiles.WriteBytes(Path.Combine(samplesDirectory, "timing.txt"), stderr.Span);
            }
            return new HotLaneRun(setupMs, milliseconds[..warmups], hot) { ServerGC = serverGC };
        }
    }

    internal static Workload SelectWorkload(WorkloadCatalogSnapshot catalog, string caseId)
    {
        var selected = catalog.Cases.FirstOrDefault(row => row.Id == caseId);
        if (selected == null || selected.SkipReason.Length != 0 || selected.Variant != WorkloadVariant.StartupAmortized
            || selected.ProcessComparisonExclusion.Length != 0 || selected.NativeExclusion("gnu-linux").Length != 0
            || selected.Input.Length != 0 || selected.Files.Count != 0 || selected.RequiredExpected.Files.Count != 0
            || selected.RequiredExpected.Stderr.Length != 0 || selected.RequiredExpected.ExitCode != 0)
            throw new InvalidDataException("Hot comparisons require a catalog workload with stdout only and no file effects.");
        return selected;
    }

    internal static ContentDigest ExpectedOutput(Workload workload, int samples, int repetitions)
    {
        using var expected = new Digest();
        for (var index = 0; index < samples * repetitions; index++) expected.Append(workload.RequiredExpected.Stdout.Bytes.Span);
        return expected.Snapshot();
    }

    internal static void VerifyManagedSetup(ProbeInvocation invocation, ProcessOutput output, WorkloadOutcome expected) =>
        expected.Verify(output.ExitCode, output.Stdout, output.Stderr, invocation.ObserveResult(output).Files);

    internal static Blob TimedScript(Workload workload, int samples, int repetitions) =>
        Blob.FromText(FormattableString.Invariant($$"""
            __lokad_hot_body() {
            {{workload.DecodeScript()}}
            }
            TIMEFORMAT='{{TimerPrefix}}%3R'
            for ((__lokad_hot_sample=0; __lokad_hot_sample<{{samples}}; __lokad_hot_sample++)); do
                time {
                    for ((__lokad_hot_round=0; __lokad_hot_round<{{repetitions}}; __lokad_hot_round++)); do
                        __lokad_hot_body
                        if (( $? != 0 )); then exit 1; fi
                    done
                }
            done
            """).ReplaceLineEndings("\n") + "\n");

    internal static double[] ReadSamples(ReadOnlySpan<byte> transcript, int expectedCount)
    {
        var lines = Encoding.ASCII.GetString(transcript).Split('\n');
        if (lines.Length != expectedCount + 1 || lines[^1].Length != 0)
            throw new InvalidDataException("The timing transcript has a missing or unexpected line.");
        var samples = new double[expectedCount];
        for (var index = 0; index < samples.Length; index++)
        {
            var line = lines[index];
            if (!line.StartsWith(TimerPrefix, StringComparison.Ordinal)
                || !double.TryParse(line.AsSpan(TimerPrefix.Length), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
                || !double.IsFinite(seconds) || seconds < 0)
                throw new InvalidDataException("The timing transcript contains a malformed sample or unexpected diagnostic.");
            samples[index] = seconds * 1000;
        }
        return samples;
    }
}
