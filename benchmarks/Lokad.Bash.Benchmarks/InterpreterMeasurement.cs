using System.Diagnostics;
using System.Runtime.InteropServices;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Benchmarks;

/// <summary>Measures warmed interpreter work with deterministic in-memory effects.</summary>
internal static class InterpreterMeasurement
{
    private const int Warmups = 8;
    private const int Timings = 7;
    private const int AllocationRuns = 3;

    public static async Task RunAsync(string[] args)
    {
        if (args.Length is not (3 or 4) || args[2] is not ("parse" or "prepared"))
        {
            BenchmarkCommandLine.InvalidArguments(args[0]);
            return;
        }
#if DEBUG
        if (args[0] == "measure-interpreter")
            throw new InvalidOperationException("Interpreter measurement requires Release.");
#endif
        if (Environment.Version.Major != 11)
            throw new InvalidOperationException("Interpreter measurement requires .NET 11.");

        var directory = Path.GetFullPath(args[1]);
        var parse = args[2] == "parse";
        var catalog = new WorkloadCatalogSnapshot(File.ReadAllBytes(Path.Combine(directory, "catalog.json")));
        var assemblies = VerificationAssemblyIdentity.Capture();
        VerificationGate.Read(VerificationReport.ManagedPath(directory), catalog, VerificationTransport.InProcess,
            probeExecutable: null, assemblies);
        var selected = InterpreterCases.Select(catalog, parse, args.Length == 4 ? args[3] : "");
        if (selected.Count == 0)
            throw new InvalidDataException("No interpreter cases matched the selection.");
        if (selected.Any(workload => workload.WorkUnits == 0))
            throw new InvalidDataException("Interpreter timing requires a positive declared work count.");

        var source = MeasurementDispatch.IdentifySource();
        var results = new List<Measurement>();
        var path = Path.Combine(directory, "interpreter-" + args[2] + "-" + Guid.NewGuid().ToString("N") + ".json");
        Exception? failure = null;
        try
        {
            foreach (var workload in selected)
            {
                var result = parse ? MeasureParse(workload) : await MeasurePreparedAsync(workload).ConfigureAwait(false);
                results.Add(result);
                Console.WriteLine(FormattableString.Invariant(
                    $"{workload.Id}  {result.NanosecondsPerWorkUnit:F1} ns/unit  {result.AllocatedBytesPerWorkUnit:F1} B/unit  ({workload.WorkUnit})"));
            }
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try
            {
                EvidenceFiles.WriteJson(path, new
                {
                    schemaVersion = 1, complete = failure == null, failure = failure?.Message, lane = args[2],
                    source, catalogSha256 = catalog.Sha256, assemblies,
                    runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
                    architecture = RuntimeInformation.ProcessArchitecture.ToString(), Environment.ProcessorCount,
                    serverGC = System.Runtime.GCSettings.IsServerGC,
                    warmups = Warmups, timings = Timings, allocationRuns = AllocationRuns,
                    boundary = parse ? "Warmed Parser.Parse over prepared source text."
                        : "Warmed prepared evaluation and cleanup. Fixtures and capture buffers are prepared first. Output copying is included. Digests, verification and final host disposal follow.",
                    allocationBoundary = parse ? "Caller-thread allocations in a separate pass."
                        : "Process-wide managed allocations during the awaited benchmark interval, sampled in a separate pass.",
                    results
                });
            }
            catch (Exception error) when (failure != null)
            {
                Console.Error.WriteLine("Could not write interpreter measurement evidence: " + error.Message);
            }
        }
        Console.WriteLine("Warmed interpreter measurements saved to " + path);
    }

    private static Measurement MeasureParse(Workload workload)
    {
        var source = workload.DecodeScript();
        for (var index = 0; index < Warmups; index++)
            Check(Parser.Parse(source));

        var times = new double[Timings];
        for (var index = 0; index < times.Length; index++)
        {
            var start = Stopwatch.GetTimestamp();
            var parsed = Parser.Parse(source);
            times[index] = Stopwatch.GetElapsedTime(start).TotalNanoseconds;
            Check(parsed);
        }
        var allocations = new long[AllocationRuns];
        for (var index = 0; index < allocations.Length; index++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            var parsed = Parser.Parse(source);
            allocations[index] = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(parsed);
        }
        return new(workload, times, allocations, null, null);

        void Check(ParsedScript parsed)
        {
            if (parsed.Commands.Count == 0
                || workload.Domain == WorkloadDomain.Syntax && parsed.Reader?.UnitEnds.Count != workload.WorkUnits)
                throw new InvalidDataException(workload.Id + ": parsed command count did not match the fixture.");
        }
    }

    private static async Task<Measurement> MeasurePreparedAsync(Workload workload)
    {
        var prepared = Parser.Parse(workload.DecodeScript());
        var expected = new WorkloadOutcome(workload);
        for (var index = 0; index < Warmups; index++)
            await RunAsync(SampleKind.Warmup).ConfigureAwait(false);

        var times = new double[Timings];
        var peakBytes = new long[Timings];
        HostCounts? host = null;
        for (var index = 0; index < times.Length; index++)
        {
            var sample = await RunAsync(SampleKind.Timing).ConfigureAwait(false);
            times[index] = sample.Nanoseconds;
            peakBytes[index] = sample.Observed.EstimatedPeakBytes;
            host = sample.Observed.Host;
        }
        var allocations = new long[AllocationRuns];
        for (var index = 0; index < allocations.Length; index++)
            allocations[index] = (await RunAsync(SampleKind.Allocations).ConfigureAwait(false)).AllocatedBytes;
        return new(workload, times, allocations, peakBytes, host);

        Task<Sample> RunAsync(SampleKind kind)
        {
            var invocation = new ManagedInvocation(workload, "", prepared, captureOutput: true);
            return invocation.RunAndDisposeAsync(async () =>
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var before = kind == SampleKind.Allocations ? GC.GetTotalAllocatedBytes(precise: true) : 0;
                var started = kind == SampleKind.Timing ? Stopwatch.GetTimestamp() : 0;
                var run = await invocation.ExecuteAsync(deadline.Token).ConfigureAwait(false);
                var nanoseconds = kind == SampleKind.Timing ? Stopwatch.GetElapsedTime(started).TotalNanoseconds : 0;
                var bytes = kind == SampleKind.Allocations ? GC.GetTotalAllocatedBytes(precise: true) - before : 0;
                var observed = invocation.Observe(run);
                expected.Verify(observed);
                return new Sample(nanoseconds, bytes, observed);
            });
        }
    }

    private enum SampleKind { Warmup, Timing, Allocations }
    private sealed record Sample(double Nanoseconds, long AllocatedBytes, ObservedResult Observed);

    private sealed class Measurement(Workload workload, double[] times, long[] allocations, long[]? peakBytes, HostCounts? host)
    {
        public string Id => workload.Id;
        public int Scale => workload.Scale;
        public long SourceBytes => workload.Script.Length;
        public long InputBytes => workload.Input.Length;
        public string ScriptSha256 => workload.Script.Sha256;
        public string InputSha256 => workload.Input.Sha256;
        public BenchmarkFixture? Fixture => workload.Fixture;
        public long WorkUnits => workload.WorkUnits;
        public string WorkUnit => workload.WorkUnit;
        public double[] ElapsedNanoseconds => times;
        public long[] ManagedAllocatedBytes => allocations;
        public long[]? EstimatedPeakBytes => peakBytes;
        public HostCounts? Host => host;
        public double NanosecondsPerWorkUnit => times.Order().ElementAt(times.Length / 2) / WorkUnits;
        public double AllocatedBytesPerWorkUnit => (double)allocations.Order().ElementAt(allocations.Length / 2) / WorkUnits;
    }
}
