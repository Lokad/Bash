using System.Diagnostics;
using System.Text.Json;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Validators;

namespace Lokad.Bash.Benchmarks;

internal static class MeasurementDispatch
{
    [ThreadStatic] private static IReadOnlyList<string>? _discoveryCaseIds;
    internal static IReadOnlyList<string>? DiscoveryCaseIds => _discoveryCaseIds;

    private sealed record ExcludedWorkload(string Id, string Reason);

    internal sealed record SourceIdentity(string Commit, bool Dirty)
    {
        public BuildRevisions? Binaries { get; init; }

        internal SourceIdentity WithProbe(string executable)
        {
            var directory = BuildProvenance.ProbeDirectory(executable);
            var build = Binaries ?? throw new InvalidDataException("Benchmark binary revisions are missing.");
            var probe = BuildProvenance.ReadProbeRevisions(directory);
            return this with
            {
                Binaries = build with
                {
                    Probe = probe.Probe,
                    ProbeInterpreter = probe.Interpreter
                }
            };
        }

        internal void RequireMatchingBuild(bool requireProbe = false)
        {
            if (Dirty)
                throw new InvalidDataException("Dedicated-VM measurements require a clean source checkout.");
            if (!BuildProvenance.IsRevision(Commit) || Binaries is not { } build
                || build.Harness != Commit || build.Interpreter != Commit
                || requireProbe && (build.Probe != Commit || build.ProbeInterpreter != Commit))
                throw new InvalidDataException("Measured binary revisions do not match the clean checkout. Rebuild and requalify the benchmark.");
        }
    }
    public static async Task RunAsync(string[] args)
    {
        var timing = args[0] == "measure";
        var required = timing ? 4 : 3;
        if (args.Length < required || args.Length > required + 2)
        {
            BenchmarkCommandLine.InvalidArguments(args[0]);
            return;
        }
#if DEBUG
        if (timing) throw new InvalidOperationException("Measurement requires Release.");
#endif
        var parsedLane = args[2].ToLowerInvariant() switch
        {
            "parse" => MeasurementLane.Parse,
            "prepared" => MeasurementLane.Prepared,
            "public" => MeasurementLane.Public,
            "managed-process" or "managedprocess" => MeasurementLane.ManagedProcess,
            "native-process" or "nativeprocess" => MeasurementLane.NativeProcess,
            _ => (MeasurementLane?)null
        };
        if (parsedLane is not { } lane)
        {
            BenchmarkCommandLine.InvalidArguments(args[0], "Unknown measurement lane.");
            return;
        }
        var directory = Path.GetFullPath(args[1]);
        var prefix = args.Length > required ? args[required] : "";
        var native = args.Length > required + 1 ? Path.GetFullPath(args[required + 1]) : null;
        VmDeclaration? vm = timing ? JsonSerializer.Deserialize<VmDeclaration>(File.ReadAllBytes(args[3]), WorkloadCatalog.Json) : null;
        var source = IdentifySource();
        if (timing) source.RequireMatchingBuild();
        var root = Path.Combine(directory, "measurements", lane + "-" + Guid.NewGuid().ToString("N"));
        var processLane = MeasurementContext.IsProcessLane(lane);
        var nativeReferenceId = NativeInvocation.ReferenceId(distribution: null);
        var manifestPath = Path.Combine(root, "manifest.json");
        var completed = false;
        var benchmarkCount = 0;
        var lifecycleChecked = false;
        var phase = "identify binaries";
        VerificationAssemblyIdentity? assemblies = null;
        var stagedInputSha256 = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<Workload> selected = [];
        var exclusions = new List<ExcludedWorkload>();
        string? environment = null;
        BenchmarkToolchain? toolchain = null;
        Exception? failure = null;
        var oldContext = Environment.GetEnvironmentVariable(MeasurementContext.EnvironmentKey);
        EvidenceFiles.CreateDirectory(root);
        try
        {
            assemblies = VerificationAssemblyIdentity.Capture();
            phase = "locate macro inputs";
            byte[] catalogBytes = [];
            foreach (var (name, path) in EvidenceFiles.MeasurementInputs(directory, lane))
            {
                phase = "stage " + name;
                var copy = Path.Combine(root, name);
                File.Copy(path, copy);
                if (name == "catalog.json")
                {
                    catalogBytes = File.ReadAllBytes(copy);
                    stagedInputSha256.Add(name, Blob.Hash(catalogBytes));
                }
                else
                    stagedInputSha256.Add(name, Blob.HashFile(copy));
            }

            phase = "validate macro catalog";
            var catalog = WorkloadCatalogSnapshot.ReadVerified(catalogBytes, stagedInputSha256["catalog.json"]);
            var caseIds = new List<string>();
            foreach (var workload in catalog.Cases)
            {
                if (!workload.Id.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                var reason = ExclusionReason(workload);
                if (reason == null)
                    caseIds.Add(workload.Id);
                else
                    exclusions.Add(new(workload.Id, reason));
            }
            string? probe = null;
            if (processLane)
            {
                phase = "freeze managed probe";
                probe = ProbeInvocation.Freeze(Path.Combine(root, "probe")).Executable;
                source = source.WithProbe(probe);
                if (timing) source.RequireMatchingBuild(requireProbe: true);
            }
            phase = "validate macro context";
            var context = new MeasurementContext(root, root, lane, caseIds, native, probe, vm);
            var qualification = context.QualifyPacket(timing, catalog);
            selected = qualification.Workloads;
            if (lane == MeasurementLane.NativeProcess && OperatingSystem.IsLinux() && native != null)
            {
                phase = "freeze native reference";
                var references = qualification.References ?? throw new InvalidOperationException("Native-process qualification did not retain reference pins.");
                var pin = references.Require(nativeReferenceId);
                var executable = NativeInvocation.PrepareReferenceImage(native, distribution: null, Path.Combine(root, "native"));
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await NativeInvocation.VerifyReferenceAsync(executable, distribution: null, pin, deadline.Token).ConfigureAwait(false);
                stagedInputSha256.Add("native/bash", pin.Sha256);
                context = context with { NativeExecutable = executable };
            }
            phase = "write macro context";
            var contextPath = Path.Combine(root, "context.json");
            context.Write(contextPath);
            phase = "identify environment";
            environment = HostEnvironmentInfo.GetInformation();
            phase = "discover wrappers";
            toolchain = new BenchmarkToolchain($"net{Environment.Version.Major}.0", root);
            Environment.SetEnvironmentVariable(MeasurementContext.EnvironmentKey, contextPath);
            var config = Configure(root, MeasurementContext.EnvironmentKey, contextPath, toolchain);
            var type = lane switch
            {
                MeasurementLane.Parse => typeof(ParseBenchmarks),
                MeasurementLane.Prepared => typeof(PreparedBenchmarks),
                MeasurementLane.Public => typeof(PublicBenchmarks),
                _ => typeof(ProcessBenchmarks)
            };
            using var run = Discover(type, config, context.CaseIds);
            benchmarkCount = ValidateDiscovery(run, selected.Count, root);
            if (timing)
            {
                phase = "measure wrappers";
                var summary = BenchmarkRunner.Run(run);
                if (summary.Reports.Length != benchmarkCount || summary.Reports.Any(report => !report.Success))
                    throw new InvalidDataException("A benchmark failed or produced partial results; do not score this run.");
                completed = true;
            }
            else
            {
                phase = "check wrapper lifecycle";
                await CheckLifecycleAsync(context, selected[0]);
                lifecycleChecked = true;
            }
            phase = "retire wrapper discovery";
        }
        catch (Exception exception) { failure = exception; throw; }
        finally
        {
            try
            {
                try { toolchain?.DisposeAfter(failure); }
                finally { Environment.SetEnvironmentVariable(MeasurementContext.EnvironmentKey, oldContext); }
            }
            catch (Exception cleanupFailure) when (failure != null)
            {
                Console.Error.WriteLine("Could not retire macro measurement resources: " + cleanupFailure.Message);
            }
            catch (Exception cleanupFailure)
            {
                phase = "retire macro measurement resources";
                failure = cleanupFailure;
                throw;
            }
            finally
            {
                try { WriteManifest(); }
                catch (Exception receiptFailure) when (failure != null)
                {
                    Console.Error.WriteLine("Could not write the macro measurement receipt: " + receiptFailure.Message);
                }
            }
        }
        if (!timing)
            Console.WriteLine($"Planned {benchmarkCount} verified {lane} benchmark cases and checked one iteration lifecycle. No timing job started. Manifest: {manifestPath}");

        void WriteManifest()
        {
            var document = new
            {
                schemaVersion = 1, complete = failure == null, phase = failure == null ? "complete" : phase,
                timingsRequested = timing, timingsComplete = completed, lifecycleChecked,
                recordedAt = DateTimeOffset.UtcNow, source, environment, vm, lane, prefix, benchmarkCount,
                runtimeRole = Environment.Version.Major == 11 ? "primary" : "compatibility-control",
                catalogSha256 = stagedInputSha256.GetValueOrDefault("catalog.json"),
                referenceCatalogSha256 = stagedInputSha256.GetValueOrDefault("reference-catalog.json"),
                stagedInputSha256,
                harnessSha256 = assemblies?.HarnessSha256, interpreterSha256 = assemblies?.InterpreterSha256,
                error = failure?.ToString() ?? "",
                independentLaunches = 3, warmup = "BenchmarkDotNet automatic", iterations = "BenchmarkDotNet automatic",
                allocationInstrumentation = lane == MeasurementLane.Parse ? "Synchronous caller-thread MemoryDiagnoser" : "Separate isolated probe pass; asynchronous methods have no caller-thread memory diagnoser",
                selected = selected.Select(workload => new { workload.Id, workload.Family, workload.Domain, workload.Variant, workload.Scale,
                    workload.Rounds, workload.WorkUnits, workload.WorkUnit, scriptSha256 = workload.Script.Sha256, workload.Locale }),
                exclusions,
                boundaries = new
                {
                    parse = "Parser.Parse only; source and environment setup excluded; AST consumed",
                    prepared = "Fresh evaluator over warmed immutable parsed syntax; awaited execution, digest/result observation and evaluation cleanup included; host setup/final disposal excluded",
                    @public = "Complete BashScript.RunAsync source invocation, awaited effects, digest/result observation and evaluation cleanup; host setup/final disposal excluded",
                    managedProcess = "Fresh minimal apphost through exit/output drain, including runtime startup, source/request/input loading, host setup/teardown and result metadata transport; parent uses the same digest collector as GNU",
                    nativeProcess = "Direct GNU process through exit/output drain, including startup and script-file parsing; parent file verification follows outside timing",
                    amortized = "One process/evaluation executes the declared function wrapper and rounds; startup remains included and no empty-process subtraction is used"
                }
            };
            EvidenceFiles.WriteJson(manifestPath, document);
        }

        string? ExclusionReason(Workload workload)
        {
            if (workload.SkipReason.Length != 0)
                return workload.SkipReason;
            if (workload.Domain == WorkloadDomain.Syntax && lane != MeasurementLane.Parse)
                return "This case isolates whole-source parsing.";
            if (processLane)
            {
                if (workload.ProcessComparisonExclusion.Length != 0)
                    return workload.ProcessComparisonExclusion;
                var referenceExclusion = workload.NativeExclusion(nativeReferenceId);
                if (referenceExclusion.Length != 0)
                    return referenceExclusion;
            }
            return lane == MeasurementLane.Parse && workload.Variant != WorkloadVariant.WholeInvocation
                ? "The parse lane measures whole invocations."
                : null;
        }

        async Task CheckLifecycleAsync(MeasurementContext context, Workload workload)
        {
            if (lane == MeasurementLane.Parse)
            {
                var benchmark = new ParseBenchmarks { CaseId = workload.Id };
                benchmark.Prepare(workload);
                if (benchmark.Parse().Commands.Count == 0) throw new InvalidDataException("The parse result was empty.");
            }
            else if (lane is MeasurementLane.Public or MeasurementLane.Prepared)
            {
                ScriptBenchmarks benchmark = lane == MeasurementLane.Public ? new PublicBenchmarks() : new PreparedBenchmarks();
                benchmark.CaseId = workload.Id;
                await benchmark.PrepareAsync(workload);
                benchmark.BeforeInvocation();
                benchmark.AfterInvocation(); // The empty overhead iteration also owns setup/cleanup.
                benchmark.BeforeInvocation();
                try { await benchmark.Execute(); }
                finally { benchmark.AfterInvocation(); }
            }
            else
            {
                var benchmark = new ProcessBenchmarks { CaseId = workload.Id };
                benchmark.Prepare(context, workload);
                benchmark.BeforeInvocation();
                benchmark.AfterInvocation();
                benchmark.BeforeInvocation();
                try { await benchmark.InvokeProcess(); }
                finally { benchmark.AfterInvocation(); }
            }
        }
    }

    internal static ManualConfig Configure(string root, string contextKey, string contextPath, BenchmarkToolchain toolchain)
    {
        var role = Environment.Version.Major == 11 ? "primary" : "compatibility-control";
        var job = Job.Default.WithId($"net{Environment.Version.Major}-{role}")
            .WithRuntime(Environment.Version.Major == 10 ? CoreRuntime.Core10_0 : CoreRuntime.CreateForNewVersion("net11.0", ".NET 11"))
            .WithToolchain(toolchain)
            .WithLaunchCount(3).WithGcServer(System.Runtime.GCSettings.IsServerGC)
            .WithEnvironmentVariable(contextKey, contextPath);
        // BDN 0.15.8's automatic build scheduling looks up a version enum that
        // predates .NET 11. One explicit sequential build avoids that lookup.
        return ManualConfig.Create(DefaultConfig.Instance)
            .WithOptions(ConfigOptions.DisableParallelBuild | ConfigOptions.KeepBenchmarkFiles)
            .AddJob(job).AddValidator(CompilationValidator.FailOnError)
            .AddExporter(JsonExporter.Full).WithArtifactsPath(Path.Combine(root, "bdn"));
    }

    internal static BenchmarkRunInfo Discover(Type wrapper, IConfig config, IReadOnlyList<string> caseIds)
    {
        // BenchmarkDotNet reads ParamsSource during synchronous parent conversion.
        // Child setup still reads the context and qualifies its catalog and reports.
        var previous = _discoveryCaseIds;
        _discoveryCaseIds = caseIds;
        try { return BenchmarkConverter.TypeToBenchmarks(wrapper, config); }
        finally { _discoveryCaseIds = previous; }
    }

    internal static int ValidateDiscovery(BenchmarkRunInfo run, int expectedCount, string root)
    {
        var count = run.BenchmarksCases.Length;
        if (count == 0 || count != expectedCount)
            throw new InvalidDataException("Benchmark discovery did not cover the selected cases exactly once.");
        var validation = run.Config.GetCompositeValidator().Validate(new ValidationParameters(run.BenchmarksCases, run.Config)).ToArray();
        EvidenceFiles.WriteJson(Path.Combine(root, "validation.json"),
            validation.Select(error => new { error.IsCritical, error.Message }));
        if (validation.Any(error => error.IsCritical))
            throw new InvalidDataException("BenchmarkDotNet configuration validation failed: " + string.Join("; ", validation.Select(error => error.Message)));
        return count;
    }

    internal static SourceIdentity IdentifySource()
    {
        var directory = CheckoutPaths.FindRoot();
        return new(Git("rev-parse", "HEAD").Trim(), Git("status", "--porcelain").Length > 0)
        {
            Binaries = new(BuildProvenance.ReadRevision(typeof(MeasurementDispatch).Assembly),
                BuildProvenance.ReadRevision(typeof(BashScript).Assembly))
        };

        string Git(params string[] arguments)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Git did not start.");
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidOperationException(error);
            return output;
        }
    }
}
