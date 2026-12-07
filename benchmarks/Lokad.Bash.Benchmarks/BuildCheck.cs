using System.Text;
using BenchmarkDotNet.Characteristics;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.Results;

namespace Lokad.Bash.Benchmarks;

/// <summary>Generates and compiles each wrapper shape without an executor or timing runner.</summary>
internal static class BuildCheck
{
    public static void Run(string[] args)
    {
        if (args.Length != 2 || Environment.Version.Major is not (10 or 11))
        {
            BenchmarkCommandLine.InvalidArguments(args[0], "Wrapper build checks require a directory and .NET 10 or .NET 11.");
            return;
        }
        var directory = Path.GetFullPath(args[1]);
        var root = Path.Combine(directory, "builds", $"net{Environment.Version.Major}-" + Guid.NewGuid().ToString("N"));
        var catalogPath = Path.Combine(root, "catalog.json");
        var microCatalogPath = Path.Combine(root, "micro-catalog.json");
        var oldMacro = Environment.GetEnvironmentVariable(MeasurementContext.EnvironmentKey);
        var oldMicro = Environment.GetEnvironmentVariable(MicroContext.EnvironmentKey);
        var runs = new List<BenchmarkRunInfo>();
        var infos = new List<BenchmarkBuildInfo>();
        var rejectedSetupContexts = new Dictionary<string, string>(StringComparer.Ordinal);
        GenerateResult? generated = null;
        BuildResult? built = null;
        BenchmarkToolchain? toolchain = null;
        Exception? failure = null;
        IReadOnlyList<BenchmarkAsset> assets = [];
        var complete = false;
        var setupGuardsChecked = false;
        var phase = "identify binaries";
        VerificationAssemblyIdentity? assemblies = null;
        string? catalogSha256 = null;
        string? microCatalogSha256 = null;
        MeasurementDispatch.SourceIdentity? source = null;
        EvidenceFiles.CreateDirectory(root);
        try
        {
            assemblies = VerificationAssemblyIdentity.Capture();
            phase = "stage macro catalog";
            File.Copy(Path.Combine(directory, "catalog.json"), catalogPath);
            var catalogBytes = File.ReadAllBytes(catalogPath);
            catalogSha256 = Blob.Hash(catalogBytes);
            phase = "stage micro catalog";
            File.Copy(Path.Combine(directory, "micro-catalog.json"), microCatalogPath);
            var microCatalogBytes = File.ReadAllBytes(microCatalogPath);
            microCatalogSha256 = Blob.Hash(microCatalogBytes);

            phase = "validate macro catalog";
            var catalog = WorkloadCatalog.Read(catalogBytes);
            var macro = catalog.Cases.First(row => row.SkipReason.Length == 0 && row.Domain == WorkloadDomain.Language);
            phase = "validate micro catalog";
            var micro = MicroCatalog.Read(microCatalogBytes).Cases[0];
            phase = "identify source";
            source = MeasurementDispatch.IdentifySource();

            Console.WriteLine($"Compiling five benchmark wrapper types on .NET {Environment.Version.Major}; no timing job or executor will start.");
            phase = "discover wrappers";
            var wrappers = new (Type Type, MeasurementLane? Lane, Action Setup)[]
            {
                (typeof(ParseBenchmarks), MeasurementLane.Parse, () => new ParseBenchmarks { CaseId = macro.Id }.Setup()),
                (typeof(PreparedBenchmarks), MeasurementLane.Prepared,
                    () => new PreparedBenchmarks { CaseId = macro.Id }.Setup().GetAwaiter().GetResult()),
                (typeof(PublicBenchmarks), MeasurementLane.Public,
                    () => new PublicBenchmarks { CaseId = macro.Id }.Setup().GetAwaiter().GetResult()),
                (typeof(ProcessBenchmarks), MeasurementLane.ManagedProcess, () => new ProcessBenchmarks { CaseId = macro.Id }.Setup()),
                (typeof(CoreBenchmarks), null, () => new CoreBenchmarks { CaseId = micro.Id }.Setup())
            };
            var setupGuards = new List<(Type Type, string Key, string ContextPath, Action Setup)>(wrappers.Length);
            toolchain = new BenchmarkToolchain($"net{Environment.Version.Major}.0", root);
            foreach (var wrapper in wrappers)
            {
                var type = wrapper.Type;
                var typeRoot = Path.Combine(root, type.Name);
                EvidenceFiles.CreateDirectory(typeRoot);
                var path = Path.Combine(typeRoot, "context.json");
                var key = wrapper.Lane.HasValue ? MeasurementContext.EnvironmentKey : MicroContext.EnvironmentKey;
                if (wrapper.Lane is { } lane)
                    new MeasurementContext(root, root, lane, [macro.Id], null, null, null).Write(path);
                else
                    EvidenceFiles.WriteJson(path, new MicroContext(root, [micro.Id], null));
                setupGuards.Add((type, key, path, wrapper.Setup));
                Environment.SetEnvironmentVariable(key, path);
                var config = MeasurementDispatch.Configure(typeRoot, key, path, toolchain);
                if (!config.Options.HasFlag(ConfigOptions.DisableParallelBuild))
                    throw new InvalidOperationException("Future-runtime build scheduling must remain explicit.");
                var run = BenchmarkConverter.TypeToBenchmarks(type, config);
                runs.Add(run);
                _ = MeasurementDispatch.ValidateDiscovery(run, 1, typeRoot);
                infos.Add(new BenchmarkBuildInfo(run.BenchmarksCases.Single(), run.Config, infos.Count));
            }
            var partition = new BuildPartition(infos.ToArray(), new CompositeResolver(EnvironmentResolver.Instance, InfrastructureResolver.Instance));
            phase = "validate toolchain";
            var toolchainErrors = infos.SelectMany(info => toolchain.Validate(info.BenchmarkCase, partition.Resolver)).ToArray();
            if (toolchainErrors.Any(item => item.IsCritical))
                throw new InvalidDataException("Toolchain validation failed: " + string.Join("; ", toolchainErrors.Select(item => item.Message)));
            phase = "generate wrapper";
            using var writer = new StreamWriter(EvidenceFiles.Create(Path.Combine(root, "build.log")), new UTF8Encoding(false));
            var logger = new StreamLogger(writer);
            generated = toolchain.Generator.GenerateProject(partition, logger, root);
            if (!generated.IsGenerateSuccess) throw new InvalidOperationException("Generated benchmark project failed.", generated.GenerateException);
            assets = BenchmarkToolchain.ReadAssets(generated.ArtifactsPaths.BuildArtifactsDirectoryPath);
            phase = "compile wrapper";
            built = toolchain.Builder.Build(generated, partition, logger);
            if (!built.IsBuildSuccess) throw new InvalidOperationException("Generated benchmark build failed: " + built.ErrorMessage);
            phase = "check setup guards";
            // Metadata discovery is permitted here. Execution still requires the VM declaration.
            foreach (var guard in setupGuards)
            {
                Environment.SetEnvironmentVariable(guard.Key, guard.ContextPath);
                try { guard.Setup(); }
                catch (InvalidDataException exception) when (exception.Message.Contains("quiet dedicated VM", StringComparison.Ordinal))
                {
                    rejectedSetupContexts.Add(guard.Type.Name, Path.GetRelativePath(root, guard.ContextPath).Replace(Path.DirectorySeparatorChar, '/'));
                    continue;
                }
                throw new InvalidOperationException($"{guard.Type.Name} allowed benchmark setup without the VM declaration.");
            }
            setupGuardsChecked = true;
            complete = true;
            phase = "complete";
        }
        catch (Exception exception) { failure = exception; throw; }
        finally
        {
            try
            {
                try { toolchain?.DisposeAfter(failure); }
                finally
                {
                    foreach (var run in runs) run.Dispose();
                    Environment.SetEnvironmentVariable(MeasurementContext.EnvironmentKey, oldMacro);
                    Environment.SetEnvironmentVariable(MicroContext.EnvironmentKey, oldMicro);
                }
            }
            catch (Exception cleanupFailure) when (failure != null)
            {
                Console.Error.WriteLine("Could not retire wrapper build resources: " + cleanupFailure.Message);
            }
            catch (Exception cleanupFailure)
            {
                complete = false;
                phase = "retire wrapper build resources";
                failure = cleanupFailure;
                throw;
            }
            finally
            {
                try { WriteManifest(); }
                catch (Exception receiptFailure) when (failure != null)
                {
                    Console.Error.WriteLine("Could not write the wrapper build receipt: " + receiptFailure.Message);
                }
            }
        }
        Console.WriteLine($"Compiled five wrapper types; {assets.Count} copied assemblies match their qualified hashes. Evidence: {Path.Combine(root, "manifest.json")}");

        void WriteManifest()
        {
            // The qualified builder returns success only after it verifies the copied assets.
            var qualifiedBuildSucceeded = built?.IsBuildSuccess == true;
            var paths = generated?.ArtifactsPaths;
            var retainedDirectory = paths?.BuildArtifactsDirectoryPath is { } working ? toolchain?.GetRetainedDirectory(working) : null;
            var wrapperInputs = new
            {
                project = RetainedInput(paths?.ProjectFilePath),
                generatedCode = RetainedInput(paths?.ProgramCodePath),
                qualifiedAssets = RetainedInput(BenchmarkToolchain.AssetManifestName)
            };
            EvidenceFiles.WriteJson(Path.Combine(root, "manifest.json"), new
            {
                schemaVersion = 1, complete, phase, timingsCollected = false, executorInvoked = false,
                recordedAt = DateTimeOffset.UtcNow, source, runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                sdk = HostEnvironmentInfo.GetCurrent().DotNetSdkVersion.Value, buildScheduling = "Sequential",
                framework = $"net{Environment.Version.Major}.0", wrapperTypes = infos.Select(info => info.BenchmarkCase.Descriptor.Type.FullName),
                generated = generated?.IsGenerateSuccess == true, built = qualifiedBuildSucceeded,
                copiedAssetsVerified = qualifiedBuildSucceeded, setupGuardsChecked, rejectedSetupContexts, wrapperInputs, assets,
                error = failure?.ToString() ?? "",
                catalogSha256, microCatalogSha256,
                harnessSha256 = assemblies?.HarnessSha256, interpreterSha256 = assemblies?.InterpreterSha256
            });

            string? RetainedInput(string? file)
            {
                if (retainedDirectory == null || file == null)
                    return null;
                var canonical = Path.Combine(retainedDirectory, Path.GetFileName(file));
                return File.Exists(canonical) ? Path.GetRelativePath(root, canonical).Replace(Path.DirectorySeparatorChar, '/') : null;
            }
        }
    }
}
