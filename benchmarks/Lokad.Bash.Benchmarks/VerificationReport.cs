using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lokad.Bash.Benchmarks;

internal enum VerificationStatus { Passed, Skipped, Failed }
internal enum VerificationLane { ManagedPublic, ManagedPrepared, ManagedExclusion, GnuCorrectness, ManagedProcess, MicroCore }
internal enum VerificationTransport { InProcess, NativeDirect, WslCorrectness, ManagedProcess, MicroCore }
internal interface IVerificationObservation { }

internal sealed record ManagedProcessObservation(ProcessOutput? Output, ProbeResult? Probe) : IVerificationObservation;
internal sealed record NativeProcessObservation(ProcessOutput? Output, IReadOnlyDictionary<string, ContentDigest>? Files)
    : IVerificationObservation;

[JsonConverter(typeof(VerificationRowJsonConverter))]
internal sealed record VerificationRow(string Id, VerificationLane Lane, VerificationStatus Status, string Reason,
    IVerificationObservation? Observation);

internal sealed class VerificationRowJsonConverter : JsonConverter<VerificationRow>
{
    // Schema 2 uses the existing lane to identify the payload and has no separate type tag.
    private sealed record WireRow<T>(string Id, VerificationLane Lane, VerificationStatus Status, string Reason, T Observation);

    public override bool HandleNull => true;

    public override VerificationRow Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var wire = JsonSerializer.Deserialize<WireRow<JsonElement>>(ref reader, options)
            ?? throw new JsonException("Missing verification row.");
        if (wire.Reason == null || wire.Observation.ValueKind == JsonValueKind.Undefined)
            throw new JsonException("A verification row needs a reason and an explicit observation or null.");
        IVerificationObservation? observation = wire.Observation.ValueKind == JsonValueKind.Null ? null : wire.Lane switch
        {
            VerificationLane.ManagedPublic or VerificationLane.ManagedPrepared => wire.Observation.Deserialize<ObservedResult>(options),
            VerificationLane.ManagedProcess => wire.Observation.Deserialize<ManagedProcessObservation>(options),
            VerificationLane.GnuCorrectness => wire.Observation.Deserialize<NativeProcessObservation>(options),
            VerificationLane.MicroCore => wire.Observation.Deserialize<MicroRepeat>(options),
            _ => throw new JsonException("The verification row lane does not accept an observation.")
        };
        return new(wire.Id, wire.Lane, wire.Status, wire.Reason, observation);
    }

    public override void Write(Utf8JsonWriter writer, VerificationRow value, JsonSerializerOptions options) =>
        // The wire adapter emits the concrete payload's properties without adding a type tag.
        JsonSerializer.Serialize(writer, new WireRow<object?>(value.Id, value.Lane, value.Status, value.Reason, value.Observation), options);
}

internal readonly record struct VerificationAssemblyIdentity(string HarnessSha256, string InterpreterSha256)
{
    internal static VerificationAssemblyIdentity Capture() => new(
        Blob.HashFile(typeof(VerificationReport).Assembly.Location),
        Blob.HashFile(typeof(BashScript).Assembly.Location));
}

internal sealed record VerificationReport(int SchemaVersion, string CatalogSha256, string HarnessSha256,
    string InterpreterSha256, string Runtime, int RuntimeMajor, string OS, string Architecture,
    int ProcessorCount, bool ServerGC, DateTimeOffset RecordedAt, ReferencePin? Reference, ProbeIdentity? Probe,
    VerificationTransport Transport,
    bool HostChecksPassed, bool Complete, IReadOnlyList<VerificationRow> Results)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? BashOptions { get; init; }

    public static VerificationReport Read(string path) => Read(File.ReadAllBytes(path));

    internal static VerificationReport Read(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<VerificationReport>(bytes, WorkloadCatalog.Json)
                ?? throw new InvalidDataException("Missing verification evidence.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid verification report JSON.", error);
        }
    }

    public static string ManagedPath(string directory, int? runtimeMajor = null) => ReportPath(directory, "managed", runtimeMajor);
    public static string ProcessPath(string directory, int? runtimeMajor = null) => ReportPath(directory, "process", runtimeMajor);
    public static string NativePath(string directory, string referenceId, int? runtimeMajor = null) => ReportPath(directory, referenceId, runtimeMajor);
    public static string MicroPath(string directory) => ReportPath(directory, "micro");

    private static string ReportPath(string directory, string lane, int? runtimeMajor = null) =>
        Path.Combine(directory, $"{lane}-net{runtimeMajor ?? Environment.Version.Major}-verification.json");

    public static VerificationReport Begin(ReadOnlySpan<byte> catalog, VerificationTransport transport)
    {
        var assemblies = VerificationAssemblyIdentity.Capture();
        return new(2, Blob.Hash(catalog), assemblies.HarnessSha256, assemblies.InterpreterSha256,
            RuntimeInformation.FrameworkDescription, Environment.Version.Major, RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(), Environment.ProcessorCount,
            System.Runtime.GCSettings.IsServerGC, DateTimeOffset.UtcNow, null, null, transport, false, false, []);
    }
}
