using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml.Linq;
using BenchmarkDotNet.Characteristics;
using BenchmarkDotNet.Environments;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains;
using BenchmarkDotNet.Toolchains.CsProj;
using BenchmarkDotNet.Toolchains.DotNetCli;
using BenchmarkDotNet.Toolchains.Results;
using BenchmarkDotNet.Validators;

namespace Lokad.Bash.Benchmarks;

internal sealed record BenchmarkAsset(string FileName, string Sha256);

/// <summary>Builds the timing wrapper against the exact binaries that supplied correctness evidence.</summary>
internal sealed class BenchmarkToolchain : IToolchain, IDisposable
{
    internal const string AssetManifestName = "qualified-assets.json";

    private readonly IToolchain _standard;
    private readonly WrapperWorkspace _workspace = new();

    public BenchmarkToolchain(string framework, string runDirectory)
    {
        _standard = CsProjCoreToolchain.From(new NetCoreAppSettings(framework, null, framework));
        Generator = new CompiledGenerator(framework, runDirectory, _workspace);
        Builder = new QualifiedBuilder(_standard.Builder);
    }

    public string Name => "Qualified binaries " + _standard.Name;
    public IGenerator Generator { get; }
    public IBuilder Builder { get; }
    public IExecutor Executor => _standard.Executor;
    public bool IsInProcess => _standard.IsInProcess;

    internal string GetRetainedDirectory(string buildDirectory) => _workspace.GetRetainedDirectory(buildDirectory);

    public IEnumerable<ValidationError> Validate(BenchmarkCase benchmarkCase, IResolver resolver)
    {
        var runtime = benchmarkCase.GetRuntime();
        if (runtime.RuntimeMoniker != RuntimeMoniker.NotRecognized)
            return _standard.Validate(benchmarkCase, resolver);
        // CreateForNewVersion retains honest .NET 11 identity, but this BDN
        // version's SDK enum lookup throws for it. Validate the actual SDK/TFM.
        var sdk = HostEnvironmentInfo.GetCurrent().DotNetSdkVersion.Value.Split('-')[0];
        if (runtime is not CoreRuntime || runtime.MsBuildMoniker != "net11.0" || Environment.Version.Major != 11
            || !Version.TryParse(sdk, out var version) || version.Major != 11)
            return [new ValidationError(true, "The .NET 11 job requires the pinned SDK 11 and matching driver runtime.", benchmarkCase)];
        return new Toolchain(Name, Generator, Builder, Executor).Validate(benchmarkCase, resolver);
    }

    public void Dispose() => _workspace.Dispose();

    internal void DisposeAfter(Exception? earlierFailure)
    {
        try { Dispose(); }
        catch (Exception failure) when (earlierFailure != null && failure is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Wrapper scratch cleanup failed: " + failure.Message);
        }
    }

    private sealed class QualifiedBuilder(IBuilder builder) : IBuilder
    {
        public BuildResult Build(GenerateResult generated, BuildPartition partition, ILogger logger)
        {
            var built = builder.Build(generated, partition, logger);
            if (!built.IsBuildSuccess) return built;
            var paths = generated.ArtifactsPaths;
            var assets = ReadAssets(paths.BuildArtifactsDirectoryPath);
            foreach (var asset in assets)
            {
                var frozen = Path.Combine(paths.BuildArtifactsDirectoryPath, "qualified-binaries", asset.FileName);
                var output = Path.Combine(paths.BinariesDirectoryPath, asset.FileName);
                if (Blob.HashFile(frozen) != asset.Sha256 || Blob.HashFile(output) != asset.Sha256)
                    throw new InvalidDataException("Generated wrapper changed a qualified binary: " + asset.FileName);
            }
            return built;
        }
    }

    internal static IReadOnlyList<BenchmarkAsset> ReadAssets(string directory) =>
        JsonSerializer.Deserialize<BenchmarkAsset[]>(File.ReadAllBytes(Path.Combine(directory, AssetManifestName)), WorkloadCatalog.Json)
        ?? throw new InvalidDataException("Missing qualified binary assets.");

    private sealed class CompiledGenerator(string framework, string runDirectory, WrapperWorkspace workspace)
        : CsProjGenerator(framework, "", "", "", true), IGenerator
    {
        GenerateResult IGenerator.GenerateProject(BuildPartition partition, ILogger logger, string rootArtifactsFolderPath)
        {
            var generated = base.GenerateProject(partition, logger, rootArtifactsFolderPath);
            try { workspace.Publish(generated.ArtifactsPaths); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                if (generated.IsGenerateSuccess)
                    return GenerateResult.Failure(generated.ArtifactsPaths, generated.ArtifactsToCleanup, failure);
                logger.WriteLineError("Could not preserve generated wrapper evidence: " + failure.Message);
            }
            return generated;
        }

        protected override string GetBuildArtifactsDirectoryPath(BuildPartition partition, string programName)
        {
            var evidence = Path.Combine(runDirectory, "wrapper-builds", programName);
            var directory = workspace.Create(evidence, programName, partition.BuildConfiguration, TargetFrameworkMoniker);
            var checkout = CheckoutPaths.FindRoot();
            File.Copy(Path.Combine(checkout, "global.json"), Path.Combine(directory, "global.json"));
            if (directory != evidence)
                File.Copy(Path.Combine(checkout, "NuGet.Config"), Path.Combine(directory, "NuGet.Config"));
            return directory;
        }

        protected override FileInfo GetProjectFilePath(Type benchmarkTarget, ILogger logger)
        {
            var name = benchmarkTarget.Assembly.GetName().Name ?? throw new InvalidDataException("Missing benchmark assembly name.");
            var project = new FileInfo(Path.Combine(CheckoutPaths.FindRoot(), "benchmarks", name, name + ".csproj"));
            return project.Exists ? project : throw new InvalidDataException("Cannot locate the live benchmark project: " + project.FullName);
        }

        protected override void GenerateProject(BuildPartition partition, ArtifactsPaths paths, ILogger logger)
        {
            base.GenerateProject(partition, paths, logger);
            var project = XDocument.Load(paths.ProjectFilePath);
            var root = project.Root ?? throw new InvalidDataException("Generated project has no root.");
            var ns = root.Name.Namespace;
            // Rebuilding project references changes PE/PDB identity under BDN's output paths.
            // Reference the qualified assemblies instead; execution still uses the full evidence gate.
            root.Descendants(ns + "ProjectReference").Remove();
            var references = new XElement(ns + "ItemGroup");
            var assets = new List<BenchmarkAsset>();
            var directory = Path.GetDirectoryName(partition.AssemblyLocation) ?? throw new InvalidDataException("Missing benchmark binary directory.");
            var frozenRoot = Path.Combine(paths.BuildArtifactsDirectoryPath, "qualified-binaries");
            EvidenceFiles.CreateDirectory(frozenRoot);
            foreach (var path in Directory.EnumerateFiles(directory, "*.dll").Order(StringComparer.Ordinal))
            {
                var bytes = File.ReadAllBytes(path);
                using var stream = new MemoryStream(bytes, writable: false);
                using var pe = new PEReader(stream);
                if (!pe.HasMetadata) continue;
                var name = Path.GetFileName(path);
                var frozen = Path.Combine(frozenRoot, name);
                EvidenceFiles.WriteBytes(frozen, bytes);
                references.Add(new XElement(ns + "Reference", new XAttribute("Include", Path.GetFileNameWithoutExtension(path)),
                    new XElement(ns + "HintPath", Path.GetRelativePath(paths.BuildArtifactsDirectoryPath, frozen)),
                    new XElement(ns + "Private", "true")));
                assets.Add(new(name, Blob.Hash(bytes)));
            }
            root.Add(references);
            project.Save(paths.ProjectFilePath);
            EvidenceFiles.WriteJson(Path.Combine(paths.BuildArtifactsDirectoryPath, AssetManifestName), assets);
        }
    }

    private sealed class WrapperWorkspace : IDisposable
    {
        private readonly Dictionary<string, string> _evidence = new(StringComparer.Ordinal);
        private DirectoryInfo? _scratch;

        internal string GetRetainedDirectory(string working) => _evidence.GetValueOrDefault(working, working);

        internal string Create(string evidence, string programName, string configuration, string framework)
        {
            EvidenceFiles.CreateDirectory(evidence);
            if (!OperatingSystem.IsWindows() || FitsWindowsBuild(evidence, programName, configuration, framework))
                return evidence;

            var scratch = _scratch ??= Directory.CreateTempSubdirectory("lokad-bash-wrapper-");
            var working = Path.Combine(scratch.FullName, programName);
            if (!FitsWindowsBuild(working, programName, configuration, framework))
                throw new IOException("Windows wrapper build needs a shorter temporary directory: " + scratch.FullName);
            EvidenceFiles.CreateDirectory(working);
            _evidence.Add(working, evidence);
            return working;
        }

        internal void Publish(ArtifactsPaths paths)
        {
            if (paths.BuildArtifactsDirectoryPath is not { } working || !_evidence.TryGetValue(working, out var evidence))
                return;
            // These inputs can be inspected or rebuilt together. The generated BDN
            // script embeds the working path, and bin and obj are temporary.
            CopyIfPresent(Path.Combine(working, "global.json"));
            CopyIfPresent(Path.Combine(working, "NuGet.Config"));
            CopyIfPresent(paths.ProjectFilePath);
            CopyIfPresent(paths.ProgramCodePath);
            CopyIfPresent(Path.Combine(working, AssetManifestName));
            var frozen = Path.Combine(working, "qualified-binaries");
            if (Directory.Exists(frozen))
            {
                var target = Path.Combine(evidence, "qualified-binaries");
                EvidenceFiles.CreateDirectory(target);
                foreach (var file in Directory.EnumerateFiles(frozen))
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }

            void CopyIfPresent(string file)
            {
                if (File.Exists(file))
                    File.Copy(file, Path.Combine(evidence, Path.GetFileName(file)));
            }
        }

        public void Dispose()
        {
            if (_scratch is not { } scratch) return;
            scratch.Delete(recursive: true);
            _scratch = null;
        }

        private static bool FitsWindowsBuild(string directory, string programName, string configuration, string framework)
        {
            const int pathLimit = 260;
            var appHost = Path.Combine(directory, "bin", configuration, framework, programName + ".exe");
            var assemblyInfo = Path.Combine(directory, "obj", "BenchmarkDotNet.Autogenerated",
                configuration.ToLowerInvariant() + "_" + framework, "BenchmarkDotNet.Autogenerated.AssemblyInfo.cs");
            // Allow room for other generated intermediate and dependency names.
            const int headroom = 24;
            return Math.Max(appHost.Length, assemblyInfo.Length) + headroom < pathLimit;
        }
    }
}
