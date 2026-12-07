using System.Text.Json;
using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

/// <summary>Executes synthetic export consumers without retaining borrowed command payloads.</summary>
internal class ExportTestHost : TestHost
{
    internal readonly record struct ExpectedOutcome(int ExitCode, string StdoutHex, string StderrHex, string FilesJson);

    internal static async Task AssertOutcomeAsync(string source, bool prepared, ExpectedOutcome expectation)
    {
        var governor = new MemoryGovernor(4 * 1024 * 1024);
        using (var owner = governor.CreateScope())
        {
            await using var host = new ExportTestHost { MemoryBudget = owner };
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = prepared
                ? await new Engine().RunAsync(new Eval(Parser.Parse(source)), host, owner, cancellation.Token)
                : await BashScript.RunAsync(host, source, EvaluationOptions.Default, cancellation.Token);

            Assert.Equal(expectation.ExitCode, result.ExitCode);
            Assert.Equal(Convert.FromHexString(expectation.StdoutHex), host.StandardOutput.Content.ToArray());
            Assert.Equal(Convert.FromHexString(expectation.StderrHex), host.StandardError.Content.ToArray());
            var expected = JsonSerializer.Deserialize<Dictionary<string, string>>(expectation.FilesJson)
                ?? throw new InvalidDataException("Missing synthetic expected tree.");
            var actual = host.CaptureEntries().ToDictionary(entry => entry.Key.TrimStart('/'),
                entry => entry.Value.Kind + ":" + entry.Value.ContentHex);
            Assert.Equal(expected.OrderBy(entry => entry.Key), actual.OrderBy(entry => entry.Key));
            Assert.Equal(0, host.OpenFileCount);
        }
        Assert.Equal(0, governor.ReservedBytes);
    }

    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public Action<CommandInvocation>? BeforeCommand { get; set; }
    public Func<CommandInvocation, CancellationToken, Task>? DuringCommand { get; set; }

    protected override CommandLookupResult ResolveFixtureCommand(string name) =>
        name is "true" or "/usr/bin/true" or "/usr/bin/bash"
            ? new CommandLookupResult.Found(name)
            : base.ResolveFixtureCommand(name);

    protected override Task<CommandExecutionResult>? RunCustomFixtureCommandAsync(CommandInvocation command, CancellationToken cancel) =>
        command.CommandName is "true" or "/usr/bin/true" or "bash" or "/usr/bin/bash"
            ? RunExportCommandAsync(command, cancel)
            : base.RunCustomFixtureCommandAsync(command, cancel);

    private async Task<CommandExecutionResult> RunExportCommandAsync(CommandInvocation command, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        BeforeCommand?.Invoke(command);
        if (DuringCommand is { } during)
            await during(command, cancel);
        cancel.ThrowIfCancellationRequested();
        if (command.CommandName is "true" or "/usr/bin/true")
        {
            Interlocked.Increment(ref _calls);
            return new CommandExecutionResult.Completed(0);
        }

        return await RunFixtureShellAsync(command, cancel).ConfigureAwait(false);
    }
}
