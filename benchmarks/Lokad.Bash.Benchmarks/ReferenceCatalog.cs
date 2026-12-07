using System.Text.Json;

namespace Lokad.Bash.Benchmarks;

internal sealed record ReferencePin(string Id, string Version, string Sha256);

/// <summary>Reads pins from the schema 1 conformance catalog used by execution and replay.</summary>
internal sealed class ReferenceCatalog
{
    private readonly Dictionary<string, ReferencePin> _pins = new(StringComparer.Ordinal);

    private ReferenceCatalog() { }

    public static ReferenceCatalog Read(string path) => Read(File.ReadAllBytes(path));

    internal static ReferenceCatalog Read(ReadOnlySpan<byte> bytes)
    {
        Document document;
        try
        {
            document = JsonSerializer.Deserialize<Document>(bytes, WorkloadCatalog.Json)
                ?? throw new InvalidDataException("Missing GNU Bash reference catalog.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Malformed GNU Bash reference catalog.", error);
        }
        if (document.SchemaVersion != 1)
            throw new InvalidDataException("Unsupported GNU Bash reference catalog schema.");
        if (document.References.Length == 0)
            throw new InvalidDataException("The GNU Bash reference catalog has no pins.");
        var catalog = new ReferenceCatalog();
        foreach (var pin in document.References)
        {
            if (pin == null || string.IsNullOrWhiteSpace(pin.Id) || string.IsNullOrWhiteSpace(pin.Version)
                || pin.Sha256.Length != 64 || !pin.Sha256.All(char.IsAsciiHexDigitLower))
                throw new InvalidDataException("Invalid GNU Bash reference pin.");
            if (!catalog._pins.TryAdd(pin.Id, pin))
                throw new InvalidDataException($"Duplicate GNU Bash reference ID '{pin.Id}'.");
        }
        return catalog;
    }

    public ReferencePin Require(string id) => _pins.TryGetValue(id, out var pin)
        ? pin : throw new InvalidDataException($"GNU Bash reference ID '{id}' is not pinned.");

    private sealed record Document(int SchemaVersion, ReferencePin?[] References);
}
