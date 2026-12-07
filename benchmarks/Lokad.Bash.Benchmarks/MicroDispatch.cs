using System.Text.Json;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Running;

namespace Lokad.Bash.Benchmarks;

internal static class MicroDispatch
{
    public static void Run(string[] args)
    {
        var validArguments = args.FirstOrDefault() switch
        {
            "micro-prepare" or "micro-verify" => args.Length == 2,
            "micro-smoke" => args.Length == 3,
            "micro-plan" => args.Length is 2 or 3,
            "micro-measure" => args.Length is 3 or 4,
            _ => false
        };
        if (!validArguments)
        {
            BenchmarkCommandLine.InvalidArguments(args[0]);
            return;
        }
        var directory = Path.GetFullPath(args[1]);
        var catalogPath = Path.Combine(directory, "micro-catalog.json");
        if (args[0] == "micro-prepare")
        {
            EvidenceFiles.CreateDirectory(directory);
            MicroCatalog.Create().Write(catalogPath);
            Console.WriteLine("Prepared 36 core micro workloads. No timings collected.");
            return;
        }
        if (args[0] == "micro-verify")
        {
            var path = VerificationReport.MicroPath(directory);
            var catalogBytes = File.ReadAllBytes(catalogPath);
            var report = VerificationReport.Begin(catalogBytes, VerificationTransport.MicroCore);
            using var outputFile = EvidenceFiles.Create(path);
            var results = new List<VerificationRow>();
            var complete = false;
            try
            {
                var catalog = MicroCatalog.Read(catalogBytes);
                foreach (var row in catalog.Cases)
                {
                    MicroRepeat? observation = null;
                    try
                    {
                        var invocation = new MicroInvocation(row);
                        Exception? verificationFailure = null;
                        try
                        {
                            var first = invocation.Observe(); MicroInvocation.Verify(row, first);
                            var repeated = invocation.Observe(); MicroInvocation.Verify(row, repeated);
                            observation = new MicroRepeat(first, repeated);
                        }
                        catch (Exception error)
                        {
                            verificationFailure = error;
                            throw;
                        }
                        finally
                        {
                            try { invocation.Dispose(); }
                            catch (Exception cleanupFailure) when (verificationFailure != null)
                            {
                                Console.Error.WriteLine("Micro fixture cleanup failed for " + row.Id + ": " + cleanupFailure.Message);
                            }
                        }
                    }
                    catch (Exception error) { results.Add(new(row.Id, VerificationLane.MicroCore, VerificationStatus.Failed, error.Message, observation)); throw; }
                    results.Add(new(row.Id, VerificationLane.MicroCore, VerificationStatus.Passed, "", observation));
                }
                var result = report with { Complete = true, Results = results };
                MicroGate.Validate(result, catalog, report.CatalogSha256);
                MicroGate.CheckRejections(result, catalog, report.CatalogSha256);
                complete = true;
            }
            finally
            {
                EvidenceFiles.WriteJson(outputFile, report with
                {
                    RecordedAt = DateTimeOffset.UtcNow, Complete = complete, Results = results
                });
            }
            Console.WriteLine("Verified all 36 core cases twice, exact values/restored state, admission refund and evidence rejection controls. No timings collected.");
            return;
        }
        if (args[0] == "micro-smoke")
        {
            var row = MicroGate.ReadVerifiedCatalog(directory).Cases.Single(row => row.Id == args[2]);
            var path = Path.Combine(directory, $"micro-smoke-net{Environment.Version.Major}-{row.Id}.json");
            using var outputFile = EvidenceFiles.Create(path);
            using var invocation = new MicroInvocation(row);
            var observed = invocation.Observe(); MicroInvocation.Verify(row, observed);
            EvidenceFiles.WriteJson(outputFile, new { row.Id, observed, timingsCollected = false });
            Console.WriteLine("Core single invocation verified. No timings collected.");
            return;
        }
        var timing = args[0] == "micro-measure";
#if DEBUG
        if (timing) throw new InvalidOperationException("Measurement requires Release.");
#endif
        var prefixIndex = timing ? 3 : 2;
        var prefix = args.Length > prefixIndex ? args[prefixIndex] : "";
        VmDeclaration? vm = timing ? JsonSerializer.Deserialize<VmDeclaration>(File.ReadAllBytes(args[2]), WorkloadCatalog.Json) : null;
        var source = MeasurementDispatch.IdentifySource();
        if (timing) source.RequireMatchingBuild();
        var root = Path.Combine(directory, "measurements", "Micro-" + Guid.NewGuid().ToString("N"));
        var manifestPath = Path.Combine(root, "manifest.json");
        var completeTiming = false;
        var lifecycleChecked = false;
        var count = 0;
        var phase = "identify binaries";
        VerificationAssemblyIdentity? assemblies = null;
        string? catalogSha256 = null;
        string? verificationSha256 = null;
        IReadOnlyList<MicroWorkload> selected = [];
        string? environment = null;
        BenchmarkToolchain? toolchain = null;
        Exception? failure = null;
        var old = Environment.GetEnvironmentVariable(MicroContext.EnvironmentKey);
        EvidenceFiles.CreateDirectory(root);
        try
        {
            assemblies = VerificationAssemblyIdentity.Capture();
            phase = "stage micro catalog";
            var catalogCopy = Path.Combine(root, "micro-catalog.json");
            File.Copy(catalogPath, catalogCopy);
            var catalogBytes = File.ReadAllBytes(catalogCopy);
            catalogSha256 = Blob.Hash(catalogBytes);
            phase = "stage micro verification report";
            var verificationCopy = VerificationReport.MicroPath(root);
            File.Copy(VerificationReport.MicroPath(directory), verificationCopy);
            verificationSha256 = Blob.HashFile(verificationCopy);
            phase = "validate micro catalog";
            var runCatalog = MicroCatalog.Read(catalogBytes);
            selected = runCatalog.Cases.Where(row => row.Id.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            var context = new MicroContext(root, selected.Select(row => row.Id).ToArray(), vm);
            phase = "validate micro context";
            context.Validate(timing, runCatalog, catalogSha256);
            phase = "write micro context";
            var contextPath = Path.Combine(root, "context.json");
            EvidenceFiles.WriteJson(contextPath, context);
            phase = "identify environment";
            environment = HostEnvironmentInfo.GetInformation();
            phase = "discover wrappers";
            toolchain = new BenchmarkToolchain($"net{Environment.Version.Major}.0", root);
            Environment.SetEnvironmentVariable(MicroContext.EnvironmentKey, contextPath);
            var config = MeasurementDispatch.Configure(root, MicroContext.EnvironmentKey, contextPath, toolchain);
            using var run = MeasurementDispatch.Discover(typeof(CoreBenchmarks), config, context.CaseIds);
            count = MeasurementDispatch.ValidateDiscovery(run, selected.Count, root);
            if (timing)
            {
                phase = "measure wrappers";
                var summary = BenchmarkRunner.Run(run);
                if (summary.Reports.Length != count || summary.Reports.Any(report => !report.Success))
                    throw new InvalidDataException("Micro measurements are partial or failed; do not score this run.");
                completeTiming = true;
            }
            else
            {
                phase = "check wrapper lifecycle";
                var benchmark = new CoreBenchmarks { CaseId = selected[0].Id };
                try { benchmark.Prepare(selected[0]); benchmark.Run(); }
                finally { benchmark.Cleanup(); }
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
                finally { Environment.SetEnvironmentVariable(MicroContext.EnvironmentKey, old); }
            }
            catch (Exception cleanupFailure) when (failure != null)
            {
                Console.Error.WriteLine("Could not retire micro measurement resources: " + cleanupFailure.Message);
            }
            catch (Exception cleanupFailure)
            {
                phase = "retire micro measurement resources";
                failure = cleanupFailure;
                throw;
            }
            finally
            {
                try { WriteManifest(); }
                catch (Exception receiptFailure) when (failure != null)
                {
                    Console.Error.WriteLine("Could not write the micro measurement receipt: " + receiptFailure.Message);
                }
            }
        }
        if (!timing)
            Console.WriteLine($"Planned {count} verified micro cases with lifecycle/configuration checks. No timing job started. Manifest: {manifestPath}");

        void WriteManifest()
        {
            EvidenceFiles.WriteJson(manifestPath, new
            {
                schemaVersion = 1, complete = failure == null, phase = failure == null ? "complete" : phase,
                timingsRequested = timing,
                timingsComplete = completeTiming, lifecycleChecked,
                recordedAt = DateTimeOffset.UtcNow, source, environment, vm, benchmarkCount = count,
                runtimeRole = Environment.Version.Major == 11 ? "primary" : "compatibility-control",
                catalogSha256, verificationSha256,
                harnessSha256 = assemblies?.HarnessSha256, interpreterSha256 = assemblies?.InterpreterSha256,
                error = failure?.ToString() ?? "",
                independentLaunches = 3, warmup = "BenchmarkDotNet automatic", iterations = "BenchmarkDotNet automatic",
                allocationInstrumentation = "Caller-thread MemoryDiagnoser; kernels assert completed callbacks and cannot suspend. Fixture construction, exact verification and serialization excluded.",
                selected = selected.Select(row => new { row.Id, row.Kind, row.Scale, row.Operations, row.WorkUnit, row.Boundary }),
                wrapper = "One kind dispatch, checksum consumption and declared loop/adapter work are included. Immutable fixtures and reusable state are prepared outside. No host effects or GNU parity ratio."
            });
        }
    }
}
