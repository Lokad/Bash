using System.Text;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed class BashScriptTests
{
    [Fact]
    public async Task ReturnsStatusAndFinalDirectoryThroughThePublicEntryPoint()
    {
        var host = EndToEndHarness.BuildTree(["/work"], []);
        var result = await BashScript.RunAsync(host, "printf ready; cd /work", EvaluationOptions.Default, CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(new ShellPath("/work"), result.CurrentDirectory);
        Assert.Equal("ready", host.GetOutput(FileDescriptor.StdOut));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ReportsSyntaxFailureBeforeExecutingTheInvalidUnit()
    {
        var host = EndToEndHarness.BuildTree([]);
        var result = await BashScript.RunAsync(host, "printf unexpected; if", EvaluationOptions.Default, CancellationToken.None);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(ShellPath.Root, result.CurrentDirectory);
        Assert.Empty(host.GetOutput(FileDescriptor.StdOut));
        Assert.NotEmpty(host.GetOutput(FileDescriptor.StdErr));
    }

    [Fact]
    public async Task ExistingCancellationTakesPrecedenceOverTheSourceLimit()
    {
        await using var host = new WriteTrackingHost();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var source = "\uD800" + new string('#', Parser.MaximumScriptBytes);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BashScript.RunAsync(host, source, EvaluationOptions.Default, cancellation.Token));
        Assert.Equal(0, host.WriteAttempts);

        var result = await BashScript.RunAsync(host, source, EvaluationOptions.Default, CancellationToken.None);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal(1, host.WriteAttempts);
        Assert.Equal(new SyntaxError(Parser.ScriptSizeLimitMessage, 0).ToDiagnosticMessage() + "\n",
            host.GetOutput(FileDescriptor.StdErr));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(64)]
    public async Task MalformedTextFailsAfterPreCancellationAndBeforeSourceAdmission(int limit)
    {
        var budget = new MemoryGovernor(limit);
        await using var host = new WriteTrackingHost { MemoryBudget = budget };
        const string invalid = ": '\uD800'";
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BashScript.RunAsync(host, invalid, EvaluationOptions.Default, cancellation.Token));
        await Assert.ThrowsAsync<EncoderFallbackException>(() =>
            BashScript.RunAsync(host, invalid, EvaluationOptions.Default, CancellationToken.None));

        Assert.Equal(0, host.WriteAttempts);
        Assert.Equal(0, budget.PeakBytes);
    }

    [Fact]
    public async Task SourceRefusalReturnsFailureWhenDiagnosticStorageIsAlsoRefused()
    {
        var budget = new MemoryGovernor(0);
        await using var host = new WriteTrackingHost { MemoryBudget = budget, RefuseWrites = true };

        var result = await BashScript.RunAsync(host, "true", EvaluationOptions.Default, CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(1, host.WriteAttempts);
        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void RuntimeReferencesOnlyFrameworkAssemblies()
    {
        Assert.All(typeof(BashScript).Assembly.GetReferencedAssemblies(), reference =>
            Assert.True(reference.Name is "netstandard" or "mscorlib" || reference.Name?.StartsWith("System.", StringComparison.Ordinal) == true,
                $"Unexpected runtime dependency: {reference.Name}"));
    }

    private sealed class WriteTrackingHost : TestHost
    {
        public int WriteAttempts { get; private set; }
        public bool RefuseWrites { get; init; }

        public override ValueTask<DescriptorWriteResult> WriteAsync(FileDescriptor descriptor, ReadOnlyMemory<byte> content,
            CancellationToken cancel)
        {
            WriteAttempts++;
            if (RefuseWrites)
                throw new MemoryBudgetExceededException();
            return base.WriteAsync(descriptor, content, cancel);
        }
    }
}
