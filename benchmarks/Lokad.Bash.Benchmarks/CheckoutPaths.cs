namespace Lokad.Bash.Benchmarks;

internal static class CheckoutPaths
{
    internal static string FindReferenceCatalog() =>
        Path.Combine(FindRoot(), "tests/Lokad.Bash.Tests/Conformance/cases.json");

    internal static string FindRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Lokad.Bash.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Cannot locate the benchmark checkout.");
    }
}
