using System.Text.Json;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

// Fatal-process regressions run this same test assembly in a disposable child.
internal static class TestProcess
{
    private static async Task<int> Main(string[] arguments)
    {
        if (arguments is not ["--run-shell", var entry, var source, var allowance, var cancellation])
            throw new ArgumentException("Expected a shell containment request.");
        var mode = entry switch
        {
            nameof(TestShellEntry.Public) => TestShellEntry.Public,
            nameof(TestShellEntry.Prepared) => TestShellEntry.Prepared,
            _ => throw new ArgumentException("Unknown shell containment entry point.", nameof(arguments))
        };

        var memory = new MemoryGovernor(long.Parse(allowance));
        var counted = new CountingMemoryBudget(memory);
        await using var host = new TestHost { MemoryBudget = counted };
        host.AddFile("/depth.sh", "if ((n-- > 0)); then source /depth.sh; fi");
        using var cancellationSource = new CancellationTokenSource();
        if (Enum.Parse<TestCancellation>(cancellation) == TestCancellation.Admission)
            counted.ReservationUpdated += () =>
            {
                if (memory.ReservedBytes >= ExecutionDepthTests.CancellationAdmissionBytes)
                    cancellationSource.Cancel();
            };
        int? status = null;
        var canceled = false;
        var prepared = mode == TestShellEntry.Prepared
            ? new Evaluation.Evaluation(Parser.Parse(source)) : null;
        long reservedAtCompletion;
        bool? preparedCommandActive;
        using (var owner = prepared == null ? null : counted.CreateScope())
        {
            try
            {
                var result = prepared != null && owner != null
                    ? await new Engine().RunAsync(prepared, host, owner, cancellationSource.Token)
                    : await host.RunAsync(source, cancellationSource.Token);
                status = result.ExitCode;
            }
            catch (OperationCanceledException) when (cancellationSource.IsCancellationRequested)
            {
                canceled = true;
            }
            reservedAtCompletion = memory.ReservedBytes;
            preparedCommandActive = prepared?.Memory.HasCommand;
        }

        Console.WriteLine(JsonSerializer.Serialize(new TestProcessResult(
            Environment.Version.Major, mode, status, canceled,
            Convert.ToHexString(host.StandardOutput.Content.Span), Convert.ToHexString(host.StandardError.Content.Span),
            host.OpenFileCount, host.OpenPipeCount, reservedAtCompletion, preparedCommandActive,
            memory.ReservedBytes, memory.PeakBytes)));
        return 0;
    }
}

internal sealed record TestProcessResult(
    int RuntimeMajor, TestShellEntry Entry, int? Status, bool Canceled, string OutputHex, string ErrorHex,
    int OpenFileCount, int OpenPipeCount, long ReservedAtCompletion, bool? PreparedCommandActive,
    long ReservedAfterScopeRetirement, long PeakBytes);

internal enum TestShellEntry { Public, Prepared }
internal enum TestCancellation { None, Admission }
