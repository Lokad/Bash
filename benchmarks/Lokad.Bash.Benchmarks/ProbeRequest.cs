using System.Text.Json.Serialization;

namespace Lokad.Bash.Benchmarks;

internal enum ProbeMode { Public, Prepared, HotPrepared }
internal sealed record ProbeRequest(ProbeMode Mode, int SourceBytes, int InputBytes,
    IReadOnlyDictionary<string, int> Files, bool AllocationCounters)
{
    internal const string OwnOutputPipeArgument = "--own-stdout-pipe";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceSha256 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BenchmarkFixture? Fixture { get; init; }

    public void Validate()
    {
        if (!Enum.IsDefined(Mode) || SourceBytes < 0 || SourceBytes > Syntax.Parser.MaximumScriptBytes || InputBytes < 0)
            throw new InvalidDataException("Invalid probe input bounds.");
        if (SourceSha256 is { } hash && (Mode != ProbeMode.HotPrepared || hash.Length != 64 || !hash.All(char.IsAsciiHexDigitLower)))
            throw new InvalidDataException("Invalid probe source digest.");
        if (Fixture != null && Mode == ProbeMode.HotPrepared)
            throw new InvalidDataException("Synthetic fixtures belong to the managed probe lanes.");
        Fixture?.Validate();
        foreach (var file in Files)
        {
            if (file.Value < 0 || Path.IsPathRooted(file.Key) || file.Key.Contains('\\')
                || file.Key.Split('/').Any(part => part is "" or "." or ".."))
                throw new InvalidDataException("Invalid probe fixture.");
        }
    }
}
internal sealed record ProbeAllocations(long ManagedBytes, int Gen0, int Gen1, int Gen2);
internal sealed record ProbeResult(int RuntimeMajor, string Runtime, string Architecture, bool ServerGC,
    ProbeMode Mode, IReadOnlyDictionary<string, ContentDigest> Files,
    HostCounts Host, long EstimatedPeakBytes, ProbeAllocations? Allocations)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceSha256 { get; init; }
    internal bool MatchesRuntime(int major, string runtime, string architecture) =>
        RuntimeMajor == major && Runtime == runtime && Architecture == architecture;

    internal bool MatchesExecution(ProbeMode mode, bool allocationCounters) => Mode == mode && (allocationCounters
        ? Allocations is { ManagedBytes: >= 0, Gen0: >= 0, Gen1: >= 0, Gen2: >= 0 }
        : Allocations == null);
}
