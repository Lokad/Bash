using System.Text;

namespace Lokad.Bash.Tests.EndToEnd;

internal static class EvaluationTestHelper
{
    internal const string DeclareUsage =
        "declare: usage: declare [-aAfFgiIlnrtux] [name[=value] ...] or declare -p [-aAfFilnrtux] [name ...]\n";

    private const string DefaultStandardInput = "value\n";

    public static Task<EndToEndHarness.ExecutionResult> RunAsync(string script) => RunAsync(script, DefaultStandardInput, BuildDefaultTree());
    public static Task<EndToEndHarness.ExecutionResult> RunAsync(string script, string? standardInput) => RunAsync(script, standardInput, BuildDefaultTree());
    public static Task<EndToEndHarness.ExecutionResult> RunAsync(string script, TestHost tree) => RunAsync(script, DefaultStandardInput, tree);
    public static Task<EndToEndHarness.ExecutionResult> RunAsync(string script, string? standardInput, TestHost tree) =>
        EndToEndHarness.RunPreparedWithOwnedInputAsync(script, tree, standardInput is null ? [] : Encoding.UTF8.GetBytes(standardInput));

    public static Task<EndToEndHarness.ByteExecutionResult> RunBytesAsync(string script) => RunBytesAsync(script, BuildDefaultTree());
    public static Task<EndToEndHarness.ByteExecutionResult> RunBytesAsync(string script, TestHost tree) =>
        EndToEndHarness.RunPreparedBytesWithOwnedInputAsync(script, tree, Encoding.UTF8.GetBytes(DefaultStandardInput));

    public static async Task AssertTextOutcomeAsync(string script, string expectedOutput, int expectedStatus, string diagnosticSubstring)
    {
        var result = await RunAsync(script);

        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(expectedStatus, result.ExitCode);
        if (diagnosticSubstring.Length == 0)
            Assert.Empty(result.StdErr);
        else
            Assert.Contains(diagnosticSubstring, result.StdErr, StringComparison.Ordinal);
    }

    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunPreparedWithoutFixturesAsync(string script)
    {
        await using var host = new TestHost();
        var result = await EndToEndHarness.RunScriptAsync(script, host);
        return (result.ExitCode, result.StdOut, result.StdErr);
    }

    public static TestHost BuildDefaultTree() => EndToEndHarness.BuildTree(
        ["/target", "/dir", "/src", "/dest", "/docs"],
        [("/file", "content\n"), ("/input", "input\n"), ("/old.txt", "old\n"), ("/source.txt", "source\n"), ("/dir/file.txt", "dir\n")]);
}
