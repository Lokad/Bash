using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests.EndToEnd;

public sealed class CompgenTestsEndToEnd
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListsAllFourCommandSources(bool prepared)
    {
        await using var host = new CompletionHost();
        using var owner = host.MemoryBudget.CreateScope();
        var result = await ManagedReplay.RunAsync("orchard_count() { :; }; compgen -c", prepared, host, owner,
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var lines = host.StandardOutput.TextContent.Split('\n');
        Assert.Contains("if", lines);
        Assert.Contains("printf", lines);
        Assert.Contains("orchard_count", lines);
        Assert.Contains("orchard_tool", lines);
        Assert.Equal("", lines[^1]);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Theory]
    [InlineData("compgen -c orchard_", "orchard_count\norchard_tool\n", 0)]
    [InlineData("compgen -cc -- orchard_", "orchard_count\norchard_tool\n", 0)]
    [InlineData("builtin compgen -c orchard_tool", "orchard_tool\n", 0)]
    [InlineData("command compgen -c orchard_count", "orchard_count\n", 0)]
    [InlineData("compgen -c orchard_absent", "", 1)]
    [InlineData("compgen -c 'orchard_*'", "", 1)]
    [InlineData("compgen -c ORCHARD_", "", 1)]
    [InlineData("unset -f orchard_count; compgen -c orchard_count", "", 1)]
    public async Task FiltersLiteralPrefixesAndReachedFunctions(string command, string output, int status)
    {
        await using var host = new CompletionHost();
        var result = await host.RunAsync("orchard_count() { :; }; " + command, CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    [Fact]
    public async Task SendsEffectiveDirectoryAndEnvironmentToHostThroughLoggingWrapper()
    {
        await using var host = new CompletionHost();
        host.AddDirectory("/garden");
        var result = await BashScript.RunAsync(new LoggingBashHost(host),
            "cd /garden; ORCHARD=picked compgen -c orchard_tool", EvaluationOptions.Default, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("orchard_tool\n", host.StandardOutput.TextContent);
        Assert.True(host.SawPrefix);
        Assert.True(host.SawDirectory);
        Assert.True(host.SawEnvironment);
    }

    [Fact]
    public async Task HostWithoutEnumerationStillListsShellNames()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync("compgen -c the", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("then\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
    }

    private sealed class CompletionHost : TestHost, IBashHost
    {
        private static readonly IReadOnlyList<ShellValue> Names =
            Array.AsReadOnly<ShellValue>([ShellValue.FromText("orchard_tool"), ShellValue.FromText("garden_tool")]);

        internal bool SawPrefix { get; private set; }
        internal bool SawDirectory { get; private set; }
        internal bool SawEnvironment { get; private set; }

        public Task<IReadOnlyList<ShellValue>> ListCommandNamesAsync(ShellValue prefix, ShellPath currentDirectory,
            IReadOnlyList<EnvironmentVariable> environment, IMemoryBudget resultBudget, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SawPrefix = prefix.Bytes.Span.SequenceEqual("orchard_tool"u8);
            SawDirectory = currentDirectory.Path == "/garden";
            SawEnvironment = environment.Any(value => value.Name == "ORCHARD" && value.Value.Bytes.Span.SequenceEqual("picked"u8));
            return Task.FromResult(Names);
        }

        protected override CommandLookupResult ResolveFixtureCommand(string name) =>
            name is "orchard_tool" or "garden_tool"
                ? new CommandLookupResult.Found("/tools/" + name)
                : base.ResolveFixtureCommand(name);
    }
}
