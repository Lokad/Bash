using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace Lokad.Bash.Benchmarks;

internal enum WorkloadDomain { Language, ByteIo, FileWorkflow, Managed, Syntax }
internal enum WorkloadVariant { WholeInvocation, StartupAmortized }
internal enum BenchmarkFixtureKind { DirectoryTree, CommandDispatch, BackpressuredPipe }

internal sealed record BenchmarkFixture(BenchmarkFixtureKind Kind, int Size)
{
    internal const string CommandName = "fixture-command";
    internal const int CommandCalls = 32;
    internal static string DirectoryName(int index) => FormattableString.Invariant($"d{index:D3}");

    internal void Validate()
    {
        var valid = Kind switch
        {
            BenchmarkFixtureKind.DirectoryTree or BenchmarkFixtureKind.CommandDispatch => Size is 16 or 64 or 256,
            BenchmarkFixtureKind.BackpressuredPipe => Size == 128 * 1024,
            _ => false
        };
        if (!valid)
            throw new InvalidDataException("Invalid synthetic benchmark fixture.");
    }
}

internal sealed record Blob
{
    public ReadOnlyMemory<byte> Bytes { get; }
    public string Sha256 { get; }
    public long Length => Bytes.Length;

    [JsonConstructor]
    public Blob(ReadOnlyMemory<byte> bytes, string sha256) : this(bytes.ToArray(), sha256) { }

    private Blob(byte[] ownedBytes, string? sha256)
    {
        Bytes = ownedBytes;
        Sha256 = sha256 ?? Hash(ownedBytes);
    }

    public static Blob FromBytes(ReadOnlySpan<byte> bytes) => new(bytes.ToArray(), sha256: null);
    public static Blob FromText(string text) => new(Encoding.UTF8.GetBytes(text), sha256: null);
    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string Hash(Stream stream) => Convert.ToHexStringLower(SHA256.HashData(stream));

    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Hash(stream);
    }

    public void Validate()
    {
        if (Sha256 != Hash(Bytes.Span)) throw new InvalidDataException("Workload blob hash mismatch.");
    }
}

internal sealed record ExpectedResult(int ExitCode, Blob Stdout, Blob Stderr, IReadOnlyDictionary<string, Blob> Files);

internal sealed record Workload(
    string Id, string Family, WorkloadDomain Domain, int Scale, int Seed,
    long WorkUnits, string WorkUnit, Blob Script, Blob Input,
    IReadOnlyDictionary<string, Blob> Files, ExpectedResult? Expected,
    string AmortizationExclusion, string SkipReason)
{
    internal const string AmortizedSuffix = "-amortized";

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly long? _catalogFixtureBytes;
    private readonly bool? _catalogCanAmortize;
    private readonly string? _catalogProcessComparisonExclusion;

    public string DecodeScript() => StrictUtf8.GetString(Script.Bytes.Span);

    public WorkloadVariant Variant { get; init; } = WorkloadVariant.WholeInvocation;
    public int Rounds { get; init; } = 1;
    public long FixtureBytes
    {
        get => Files.Values.Sum(file => file.Length);
        init => _catalogFixtureBytes = value;
    }
    public string Locale { get; init; } = "C";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BenchmarkFixture? Fixture { get; init; }
    [JsonIgnore]
    internal bool ManagedTimingOnly => Domain is WorkloadDomain.Managed or WorkloadDomain.Syntax;
    public IReadOnlyDictionary<string, string> ReferenceExclusions { get; init; } = new Dictionary<string, string>();
    public string NativeExclusion(string reference) => SkipReason.Length > 0 ? SkipReason
        : Fixture != null ? "The synthetic host fixture is verified by managed observation."
        : ReferenceExclusions.TryGetValue(reference, out var reason) ? reason : "";
    public bool CanAmortize
    {
        get => AmortizationExclusion.Length == 0;
        init => _catalogCanAmortize = value;
    }
    public string ProcessComparisonExclusion
    {
        get => Domain == WorkloadDomain.Language || Family is "format-output" or "raw-output"
            ? ""
            : ManagedTimingOnly ? "Separate warmed interpreter coverage."
            : "Managed input/pipe/file workflows use the declared in-memory host; native OS input/pipes/files have a different boundary. Qualify separately without a parity ratio.";
        init => _catalogProcessComparisonExclusion = value;
    }
    [JsonIgnore]
    public ExpectedResult RequiredExpected => Expected ?? throw new InvalidOperationException("An excluded workload has no expected execution result.");

    internal void Validate(bool replayArchive = false)
    {
        if (string.IsNullOrEmpty(Id) || Id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))
            || Scale <= 0 || WorkUnits < 0 || WorkUnit.Length == 0 || !Enum.IsDefined(Domain)
            || !Enum.IsDefined(Variant) || Rounds < 1 || Variant == WorkloadVariant.WholeInvocation && Rounds != 1
            || Locale is not ("C" or "C.utf8"))
            throw new InvalidDataException("Invalid workload identity or counts.");
        if (ReferenceExclusions.Any(pair => pair.Key is not ("gnu-linux" or "gnu-msys") || string.IsNullOrEmpty(pair.Value)))
            throw new InvalidDataException($"Invalid reference exclusion for workload '{Id}'.");
        if ((SkipReason.Length == 0) != (Expected != null))
            throw new InvalidDataException("Runnable workloads need expectations; excluded workloads must not invent them.");
        if (Fixture != null && (Domain != WorkloadDomain.Managed || Scale != Fixture.Size))
            throw new InvalidDataException("The synthetic fixture requires a matching managed workload.");
        Fixture?.Validate();

        Script.Validate(); Input.Validate();
        Expected?.Stdout.Validate(); Expected?.Stderr.Validate();
        foreach (var file in Files.Concat(Expected?.Files ?? new Dictionary<string, Blob>()))
        {
            var path = file.Key;
            if (file.Value is null)
                throw new InvalidDataException($"Workload '{Id}' has a fixture with no content: {path}.");
            if (replayArchive)
            {
                if (path.Contains('\\') || path.Split('/').Any(part => part is "" or "." or ".."))
                    throw new InvalidDataException("Fixture paths must remain relative to their workload.");
            }
            else if (path is "" or "." or ".." || path.AsSpan().ContainsAny('/', '\\', '\0'))
                throw new InvalidDataException("Benchmark fixtures require a flat file name: " + path);
            file.Value.Validate();
        }
        if (_catalogFixtureBytes is { } fixtureBytes && fixtureBytes != FixtureBytes
            || _catalogCanAmortize is { } canAmortize && canAmortize != CanAmortize
            || _catalogProcessComparisonExclusion is { } exclusion && exclusion != ProcessComparisonExclusion)
            throw new InvalidDataException($"Derived catalog fields disagree with workload '{Id}'.");
        var source = Script.Bytes.Span;
        if (source.Contains((byte)'\r')) throw new InvalidDataException("Workload source must use LF only.");
        if (!Utf8.IsValid(source)) throw new InvalidDataException("Workload source must be valid UTF-8.");
    }
}

internal sealed record WorkloadCatalog(int SchemaVersion, int Seed, IReadOnlyDictionary<string, int> AmortizationRounds,
    IReadOnlyList<string> BashOptions, IReadOnlyList<Workload> Cases)
{
    internal const int CurrentSchema = 4;
    internal const int LegacySchema = 3;

    internal static IReadOnlyList<string> RequiredBashOptions { get; } =
        Array.AsReadOnly(new[] { "--noprofile", "--norc", "-o", "pipefail" });

    public static JsonSerializerOptions Json { get; } = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public void Validate() => Validate(replayArchive: false);

    private void Validate(bool replayArchive)
    {
        if (SchemaVersion is not (CurrentSchema or LegacySchema)
            || AmortizationRounds.Count == 0 || AmortizationRounds.Values.Any(rounds => rounds < 2)
            || !BashOptions.SequenceEqual(RequiredBashOptions))
            throw new InvalidDataException("Unsupported workload schema or options.");
        var workloads = new Dictionary<string, Workload>(StringComparer.Ordinal);
        foreach (var workload in Cases)
        {
            if (workload is null)
                throw new InvalidDataException("The workload catalog contains a null row.");
            workload.Validate(replayArchive);
            if (!workloads.TryAdd(workload.Id, workload)) throw new InvalidDataException("Repeated workload identifier.");
        }

        // Earlier receipts include authored cases that override or omit the family default.
        if (replayArchive && SchemaVersion == LegacySchema)
            return;

        foreach (var workload in Cases)
        {
            if (workload.Variant != WorkloadVariant.StartupAmortized)
                continue;
            if (!AmortizationRounds.TryGetValue(workload.Family, out var rounds) || workload.Rounds != rounds)
                throw new InvalidDataException($"Amortized rounds disagree with the family declaration for '{workload.Id}'.");
            if (workload.Expected != null && workload.Id.EndsWith(Workload.AmortizedSuffix, StringComparison.Ordinal)
                && workloads.TryGetValue(workload.Id[..^Workload.AmortizedSuffix.Length], out var original)
                && original.Variant == WorkloadVariant.WholeInvocation
                && (original.Family != workload.Family || original.WorkUnits > long.MaxValue / rounds
                    || workload.WorkUnits != original.WorkUnits * rounds))
                throw new InvalidDataException($"Amortized work units disagree with the base workload for '{workload.Id}'.");
        }
    }

    public static WorkloadCatalog Read(string path) => Read(File.ReadAllBytes(path));

    public static WorkloadCatalog Read(ReadOnlySpan<byte> bytes) => Read(bytes, replayArchive: false);
    internal static WorkloadCatalog ReadArchive(ReadOnlySpan<byte> bytes) => Read(bytes, replayArchive: true);

    private static WorkloadCatalog Read(ReadOnlySpan<byte> bytes, bool replayArchive)
    {
        var catalog = JsonSerializer.Deserialize<WorkloadCatalog>(bytes, Json)
            ?? throw new InvalidDataException("Missing workload catalog.");
        catalog.Validate(replayArchive);
        return catalog;
    }
}
