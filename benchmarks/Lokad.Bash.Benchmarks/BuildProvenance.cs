using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Lokad.Bash.Benchmarks;

internal sealed record BuildRevisions(string? Harness, string? Interpreter, string? Probe = null, string? ProbeInterpreter = null);
internal readonly record struct ProbeBuildRevisions(string? Probe, string? Interpreter);

internal static class BuildProvenance
{
    internal static string? ReadRevision(Assembly assembly) =>
        ParseRevision(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static string ProbeDirectory(string executable) => Path.GetDirectoryName(Path.GetFullPath(executable))
        ?? throw new InvalidDataException("A probe requires a directory for its build metadata.");

    internal static ProbeBuildRevisions ReadProbeRevisions(string directory) => new(
        ReadRevision(Path.Combine(directory, "Lokad.Bash.Probe.dll")),
        ReadRevision(Path.Combine(directory, "Lokad.Bash.dll")));

    // The frozen probe can target another runtime. Read its build stamp without loading it.
    internal static string? ReadRevision(string assemblyPath)
    {
        using var pe = new PEReader(File.OpenRead(assemblyPath));
        var metadata = pe.GetMetadataReader();
        foreach (var attributeHandle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(attributeHandle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference)
                continue;
            var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference)
                continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (!metadata.StringComparer.Equals(type.Namespace, "System.Reflection")
                || !metadata.StringComparer.Equals(type.Name, nameof(AssemblyInformationalVersionAttribute)))
                continue;
            var value = metadata.GetBlobReader(attribute.Value);
            return value.ReadUInt16() == 1 ? ParseRevision(value.ReadSerializedString()) : null;
        }
        return null;
    }

    internal static bool IsRevision(string value) =>
        value.Length is 40 or 64 && value.All(char.IsAsciiHexDigitLower);

    private static string? ParseRevision(string? informationalVersion)
    {
        var separator = informationalVersion?.LastIndexOf('+') ?? -1;
        if (informationalVersion == null || separator < 0)
            return null;
        var revision = informationalVersion[(separator + 1)..];
        return IsRevision(revision) ? revision : null;
    }
}
