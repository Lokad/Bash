using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Lokad.Bash.Benchmarks;

/// <summary>Compares repeated timed batches in resident shells after discarding warmup batches.</summary>
internal static class HotComparison
{
    private const int DefaultWarmups = 6;
    private const int Samples = 7;
    private const int Launches = 3;
    private const double MinimumSampleMs = 50;
    private const string TimerPrefix = "lokad-hot ";

    public static async Task RunAsync(string[] args)
    {
        var measure = args[0] == "measure-hot";
#if DEBUG
        if (measure) throw new InvalidOperationException("Measurement requires Release.");
#endif
        var required = measure ? 5 : 4;
        if (args.Length < required || args.Length > required + (measure ? 2 : 1))
            throw new ArgumentException("measure-hot DIRECTORY BASH_PATH CASE_ID VM_JSON [REPETITIONS [WARMUP_BATCHES]]; hot-check DIRECTORY BASH_PATH CASE_ID [REPETITIONS]");
        if (!OperatingSystem.IsLinux() || Environment.Version.Major != 11)
            throw new InvalidOperationException("Hot comparisons require direct Linux Bash and .NET 11.");
        var repetitions = args.Length > required ? int.Parse(args[required], NumberStyles.None, CultureInfo.InvariantCulture) : 1;
        if (repetitions is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(args), "Repetitions must be in [1, 4096].");
        var warmups = measure ? DefaultWarmups : 1;
        if (args.Length > required + 1)
        {
            warmups = int.Parse(args[required + 1], NumberStyles.None, CultureInfo.InvariantCulture);
            if (warmups is < DefaultWarmups or > 64)
                throw new ArgumentOutOfRangeException(nameof(args), $"Warmup batches must be in [{DefaultWarmups}, 64].");
        }

        var source = MeasurementDispatch.IdentifySource();
        var vm = measure ? JsonSerializer.Deserialize<VmDeclaration>(File.ReadAllBytes(args[4]), WorkloadCatalog.Json) : null;
        if (measure)
        {
            VmDeclaration.RequireQuiet(vm);
            if (source.Dirty) throw new InvalidDataException("Hot measurements require a clean source checkout.");
        }

        var catalogDirectory = Path.GetFullPath(args[1]);
        var root = Path.Combine(catalogDirectory, "hot", Guid.NewGuid().ToString("N"));
        EvidenceFiles.CreateDirectory(root);
        var catalog = EvidenceFiles.CopyBenchmarkEvidence(catalogDirectory, root);
        var workload = catalog.Cases.Single(row => row.Id == args[3]);
        if (workload.SkipReason.Length != 0 || workload.Variant != WorkloadVariant.StartupAmortized
            || workload.ProcessComparisonExclusion.Length != 0 || workload.NativeExclusion("gnu-linux").Length != 0
            || workload.Input.Length != 0 || workload.Files.Count != 0 || workload.RequiredExpected.Files.Count != 0
            || workload.RequiredExpected.Stderr.Length != 0 || workload.RequiredExpected.ExitCode != 0)
            throw new InvalidDataException("Hot comparisons require a repeatable matched workload with stdout only and no file effects.");

        var nativeExecutable = Path.GetFullPath(args[2]);
        var referencePath = Path.Combine(root, "reference-catalog.json");
        using var campaignDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(30));
        var reference = await NativeInvocation.VerifyReferenceAsync(nativeExecutable, null, referencePath, campaignDeadline.Token);
        var (probe, probeIdentity) = ProbeInvocation.Freeze(Path.Combine(root, "probe"));
        var verification = new MeasurementContext(root, root, MeasurementLane.NativeProcess,
            [workload.Id], nativeExecutable, probe, vm);
        verification.Validate(timing: measure, catalog);

        var samples = measure ? Samples : 1;
        var sampleCount = warmups + samples;
        var driver = TimedDriver(workload, sampleCount, repetitions);
        var setup = workload with { Script = Blob.FromText(":"), Expected = new(0, Blob.FromText(""), Blob.FromText(""), new Dictionary<string, Blob>()) };
        using var expected = new Digest();
        for (var index = 0; index < sampleCount * repetitions; index++) expected.Append(workload.RequiredExpected.Stdout.Bytes);
        var expectedOutput = expected.Snapshot();

        var runs = new List<Launch>();
        for (var index = 0; index < (measure ? Launches : 1); index++)
        {
            var launchRoot = Path.Combine(root, $"launch-{index + 1}");
            var nativeFirst = index % 2 == 0;
            var first = await RunLaneAsync(launchRoot, nativeFirst);
            var second = await RunLaneAsync(launchRoot, !nativeFirst);
            runs.Add(nativeFirst ? new(second, first) : new(first, second));
        }

        if (measure)
        {
            var managedSamples = runs.SelectMany(row => row.Managed.HotMs).ToArray();
            if (managedSamples.Min() < MinimumSampleMs)
            {
                var managedMaximum = managedSamples.Max();
                if (managedMaximum >= MinimumSampleMs)
                    throw ShortBatch(workload.Id);

                var nativeMinimum = runs.SelectMany(row => row.Native.HotMs).Min();
                var upperBound = MinimumSampleMs / nativeMinimum;
                EvidenceFiles.WriteJson(Path.Combine(root, "timing-bound.json"), new
                {
                    source, vm, reference, probeIdentity, catalogSha256 = catalog.Sha256,
                    runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
                    architecture = RuntimeInformation.ProcessArchitecture, processorCount = Environment.ProcessorCount,
                    serverGC = System.Runtime.GCSettings.IsServerGC, workload.Id, workload.Locale,
                    workload.WorkUnit, workPerSample = checked(workload.WorkUnits * repetitions), repetitions, warmups, samples,
                    timedScriptSha256 = driver.Script.Sha256, expectedOutput,
                    timingFloorMs = MinimumSampleMs, managedMaximum, nativeMinimum, upperBound, runs
                });
                Console.WriteLine(FormattableString.Invariant(
                    $"{workload.Id}: conservative ratio upper bound {upperBound:F4}×. {root}"));
                return;
            }

            var managedMedian = Median(runs.Select(row => Median(row.Managed.HotMs)));
            var nativeMedian = Median(runs.Select(row => Median(row.Native.HotMs)));
            EvidenceFiles.WriteJson(Path.Combine(root, "measurements.json"), new
            {
                source, vm, reference, probeIdentity, catalogSha256 = catalog.Sha256,
                runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture, processorCount = Environment.ProcessorCount,
                serverGC = System.Runtime.GCSettings.IsServerGC, workload.Id, workload.Locale,
                workload.WorkUnit, workPerSample = checked(workload.WorkUnits * repetitions), repetitions, warmups, samples,
                timedScriptSha256 = driver.Script.Sha256, expectedOutput,
                boundary = "Identical timed shell batches after in-process warmup, with live output and a common parent byte collector. Setup control is a separate fresh-process empty command.",
                managedMedian, nativeMedian, ratio = managedMedian / nativeMedian,
                launchRatios = runs.Select(row => Median(row.Managed.HotMs) / Median(row.Native.HotMs)),
                runs
            });
            Console.WriteLine(FormattableString.Invariant($"{workload.Id}: {managedMedian:F3} ms / {nativeMedian:F3} ms = {managedMedian / nativeMedian:F3}×. {root}"));
        }
        else Console.WriteLine($"Verified the timed driver for {workload.Id}. No timing result recorded. {root}");

        async Task<LaneRun> RunLaneAsync(string launchRoot, bool native)
        {
            var laneRoot = Path.Combine(launchRoot, native ? "native" : "managed");
            using var laneDeadline = CancellationTokenSource.CreateLinkedTokenSource(campaignDeadline.Token);
            laneDeadline.CancelAfter(TimeSpan.FromMinutes(3));
            var token = laneDeadline.Token;
            double? setupMs = null;
            if (measure)
            {
                if (native)
                {
                    var invocation = new NativeInvocation(setup, nativeExecutable, null, Path.Combine(laneRoot, "setup"), null);
                    var start = Stopwatch.GetTimestamp();
                    var output = await invocation.RunAsync(token);
                    setupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    ManagedInvocation.Verify(setup, output.ExitCode, output.Stdout, output.Stderr, invocation.ObserveFiles());
                }
                else
                {
                    var invocation = new ProbeInvocation(setup, ProbeMode.HotPrepared, false, probe, Path.Combine(laneRoot, "setup"), false);
                    var start = Stopwatch.GetTimestamp();
                    var output = await invocation.RunAsync(token);
                    setupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    ManagedInvocation.Verify(setup, output.ExitCode, output.Stdout, output.Stderr, invocation.ObserveResult(output).Files);
                }
            }

            ProcessOutput timed;
            ReadOnlyMemory<byte> stderr;
            IReadOnlyDictionary<string, ContentDigest> files;
            if (native)
            {
                var prefix = new byte[4096];
                var invocation = new NativeInvocation(driver, nativeExecutable, null, Path.Combine(laneRoot, "samples"), null);
                timed = await invocation.RunAsync(token, prefix);
                if (timed.Stderr.Bytes > prefix.Length) throw new InvalidDataException("GNU timing transcript exceeded its bound.");
                stderr = prefix.AsMemory(0, checked((int)timed.Stderr.Bytes));
                files = invocation.ObserveFiles();
            }
            else
            {
                var invocation = new ProbeInvocation(driver, ProbeMode.HotPrepared, false, probe, Path.Combine(laneRoot, "samples"), true);
                timed = await invocation.RunAsync(token);
                var result = invocation.ObserveResult(timed);
                if (result.Mode != ProbeMode.HotPrepared || result.Allocations != null)
                    throw new InvalidDataException("Managed hot probe used a different mode.");
                stderr = invocation.CapturedStderr(timed);
                files = result.Files;
            }

            if (timed.ExitCode != 0 || timed.Stdout != expectedOutput || files.Count != 0)
                throw new InvalidDataException($"{workload.Id}: {laneRoot} did not complete with the expected stdout, status and file effects.");
            var milliseconds = ReadSamples(stderr.Span, sampleCount);
            var hot = milliseconds[warmups..];
            if (measure && native && hot.Min() < MinimumSampleMs)
                throw ShortBatch(workload.Id);
            return new(setupMs, milliseconds[..warmups], hot);
        }
    }

    private static InvalidDataException ShortBatch(string id) =>
        new($"{id}: a timed batch ran under {MinimumSampleMs} ms. Increase REPETITIONS for both engines.");

    private static Workload TimedDriver(Workload workload, int samples, int repetitions) => workload with
    {
        Script = Blob.FromText(FormattableString.Invariant($$"""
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
            """).ReplaceLineEndings("\n") + "\n")
    };

    private static double[] ReadSamples(ReadOnlySpan<byte> transcript, int expectedCount)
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

    private static double Median(IEnumerable<double> observations)
    {
        var ordered = observations.Order().ToArray();
        return ordered[ordered.Length / 2];
    }

    private sealed record LaneRun(double? SetupMs, double[] WarmupMs, double[] HotMs);
    private sealed record Launch(LaneRun Managed, LaneRun Native);
}
