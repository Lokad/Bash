using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Benchmarks;

internal sealed record ObservedResult(int ExitCode, ContentDigest Stdout, ContentDigest Stderr,
    IReadOnlyDictionary<string, ContentDigest> Files, HostCounts Host, long EstimatedPeakBytes) : IVerificationObservation;

/// <summary>Setup owns fixtures and fresh state. RunAsync covers awaited execution and evaluation cleanup.</summary>
internal sealed class ManagedInvocation : IAsyncDisposable
{
    private readonly MemoryGovernor _memory = new(256 * 1024 * 1024);
    private readonly IMemoryScope _inputMemory;
    private readonly BenchmarkHost _host;
    private readonly (Evaluation.Evaluation State, IMemoryScope Owner)? _prepared;
    private readonly string _source = "";

    internal BenchmarkHost Host => _host;
    internal long ReservedBytes => _memory.ReservedBytes;

    public ManagedInvocation(Workload workload, string source, ParsedScript? prepared, bool captureOutput = false)
    {
        _inputMemory = _memory.CreateScope();
        try
        {
            _inputMemory.Reserve(checked(workload.Input.Length + workload.FixtureBytes));
            _host = new BenchmarkHost(_memory, workload.Input.Bytes,
                workload.Files.ToDictionary(pair => pair.Key, pair => pair.Value.Bytes, StringComparer.Ordinal), null, null,
                fixture: workload.Fixture, boundedOutput: captureOutput
                    ? (checked((int)workload.RequiredExpected.Stdout.Length), checked((int)workload.RequiredExpected.Stderr.Length))
                    : null);
        }
        catch { _inputMemory.Dispose(); throw; }
        if (prepared != null) _prepared = (new Evaluation.Evaluation(prepared), _memory.CreateScope());
        else _source = source;
    }

    public async Task<ObservedResult> RunAsync(CancellationToken token) =>
        Observe(await ExecuteAsync(token).ConfigureAwait(false));

    internal async Task<RunResult> ExecuteAsync(CancellationToken token)
    {
        try
        {
            return _prepared is { } prepared
                ? await new Engine().RunAsync(prepared.State, _host, prepared.Owner, token).ConfigureAwait(false)
                : await BashScript.RunAsync(_host, _source, EvaluationOptions.Default, token).ConfigureAwait(false);
        }
        finally { _prepared?.Owner.Dispose(); }
    }

    internal ObservedResult Observe(RunResult run) =>
        new(run.ExitCode, _host.Stdout, _host.Stderr, _host.FileDigests, _host.Counts, _memory.PeakBytes);
    public async Task<T> RunAndDisposeAsync<T>(Func<Task<T>> run)
    {
        Exception? earlierFailure = null;
        try { return await run().ConfigureAwait(false); }
        catch (Exception failure)
        {
            earlierFailure = failure;
            throw;
        }
        finally { await DisposeAsync(earlierFailure).ConfigureAwait(false); }
    }

    public ValueTask DisposeAsync() => DisposeAsync(earlierFailure: null);

    internal async ValueTask DisposeAsync(Exception? earlierFailure)
    {
        _prepared?.Owner.Dispose();
        try { await _host.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) when (earlierFailure != null) { }
        finally { _inputMemory.Dispose(); }
        if (earlierFailure == null && ReservedBytes != 0)
            throw new InvalidOperationException("Benchmark invocation retained admitted storage after cleanup.");
    }
}
