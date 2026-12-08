using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash;

/// <summary>Parses and executes scripts through application-supplied effects.</summary>
public static class BashScript
{
    /// <summary>Runs a new script with the supplied host's descriptors and live-memory owner.</summary>
    /// <exception cref="EncoderFallbackException">The source has malformed UTF-16 and its length does not already exceed the source limit.</exception>
    public static async Task<RunResult> RunAsync(
        IBashHost host, string source, EvaluationOptions options, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!Parser.TryMeasureTextSource(source, out var byteCount))
        {
            var error = new SyntaxError(Parser.ScriptSizeLimitMessage, 0);
            await host.WriteLineAsync(FileDescriptor.StdErr, error.ToDiagnosticMessage(), cancel).ConfigureAwait(false);
            return new RunResult(2, options.CurrentDirectory);
        }

        cancel.ThrowIfCancellationRequested();
        using var memory = host.MemoryBudget.CreateScope();
        var sourceMemory = new SourceMemory(memory.CreateScope());
        try
        {
            if (!sourceMemory.Budget.TryReserve(byteCount, out _))
            {
                try
                {
                    await host.WriteAsync(FileDescriptor.StdErr, ShellDiagnostic.MemoryRefusal, cancel).ConfigureAwait(false);
                }
                catch (MemoryBudgetExceededException) { /* Reporting cannot replace the original refusal. */ }
                return new RunResult(1, options.CurrentDirectory);
            }
            var script = new ParsedScript([new ScriptCommand(ShellSource.FromMeasuredText(source, byteCount))]);
            var evaluation = ShellEvaluationStartup.CreateForNewHost(script, options, memory, sourceMemory);
            try
            {
                return await Engine.RunCoreAsync(evaluation, host, evaluationMemory: null, cancel, reportFailure: null)
                    .ConfigureAwait(false);
            }
            finally { evaluation.ReleaseFunctions(); }
        }
        finally { sourceMemory.Release(); }
    }
}
