using BenchmarkDotNet.Attributes;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Benchmarks;

/// <summary>Synchronous parsing alone; the returned AST is consumed by BenchmarkDotNet.</summary>
[MemoryDiagnoser]
public class ParseBenchmarks
{
    private string _source = "";
    [ParamsSource(nameof(Cases))] public string CaseId { get; set; } = "";
    public IEnumerable<string> Cases => MeasurementDispatch.DiscoveryCaseIds ?? MeasurementContext.LoadMetadata().CaseIds;
    [GlobalSetup] public void Setup()
    {
        Prepare(MeasurementContext.LoadCase(CaseId).Workload);
    }
    internal void Prepare(Workload workload) => _source = workload.DecodeScript();
    [Benchmark] public ParsedScript Parse() => Parser.Parse(_source);
}

/// <summary>Each iteration owns fresh bindings/host state. Async allocation is measured separately.</summary>
public abstract class ScriptBenchmarks
{
    private Workload? _workload;
    private WorkloadOutcome? _expected;
    private string _source = "";
    private ParsedScript? _prepared;
    private ManagedInvocation? _invocation;
    private ObservedResult? _observed;
    private CancellationTokenSource? _deadline;
    protected abstract bool Prepared { get; }
    [ParamsSource(nameof(Cases))] public string CaseId { get; set; } = "";
    public IEnumerable<string> Cases => MeasurementDispatch.DiscoveryCaseIds ?? MeasurementContext.LoadMetadata().CaseIds;
    [GlobalSetup] public Task Setup() => PrepareAsync(MeasurementContext.LoadCase(CaseId).Workload);
    internal async Task PrepareAsync(Workload workload)
    {
        var source = workload.DecodeScript();
        _workload = workload;
        var expected = _expected = new WorkloadOutcome(workload);
        _prepared = Prepared ? Parser.Parse(source) : null;
        _source = _prepared == null ? source : "";
        // Populate source-owned metadata outside measurement, and validate this exact setup.
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var warm = new ManagedInvocation(workload, _source, _prepared);
        await warm.RunAndDisposeAsync(async () =>
        {
            var observed = await warm.RunAsync(deadline.Token).ConfigureAwait(false);
            expected.Verify(observed);
            return observed;
        }).ConfigureAwait(false);
    }
    [IterationSetup] public void BeforeInvocation() => StartInvocation();

    internal ManagedInvocation StartInvocation()
    {
        _invocation = new ManagedInvocation(_workload ?? throw new InvalidOperationException("Setup did not run."), _source, _prepared);
        _observed = null;
        _deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        return _invocation;
    }

    [Benchmark] public async Task<int> Execute()
    {
        var invocation = _invocation ?? throw new InvalidOperationException("Invocation setup did not run.");
        var deadline = _deadline ?? throw new InvalidOperationException("Missing deadline.");
        try
        {
            _observed = await invocation.RunAsync(deadline.Token).ConfigureAwait(false);
            return _observed.ExitCode;
        }
        catch (Exception failure)
        {
            await FinishInvocationAsync(failure).ConfigureAwait(false);
            throw;
        }
    }
    // BenchmarkDotNet iteration cleanup is an Action; unlike global setup it does
    // not adapt Task-returning methods. Drain asynchronous disposal explicitly.
    [IterationCleanup] public void AfterInvocation()
    {
        CleanupAsync().GetAwaiter().GetResult();

        async Task CleanupAsync()
        {
            Exception? earlierFailure = null;
            try
            {
                if (_observed != null)
                    (_expected ?? throw new InvalidOperationException("Missing expected outcome.")).Verify(_observed);
            }
            catch (Exception failure)
            {
                earlierFailure = failure;
                throw;
            }
            finally { await FinishInvocationAsync(earlierFailure).ConfigureAwait(false); }
        }
    }

    private async ValueTask FinishInvocationAsync(Exception? earlierFailure)
    {
        var invocation = _invocation;
        var deadline = _deadline;
        _invocation = null;
        _deadline = null;
        _observed = null;
        try
        {
            if (invocation != null) await invocation.DisposeAsync(earlierFailure).ConfigureAwait(false);
        }
        finally { deadline?.Dispose(); }
    }
}
public class PreparedBenchmarks : ScriptBenchmarks { protected override bool Prepared => true; }
public class PublicBenchmarks : ScriptBenchmarks { protected override bool Prepared => false; }

/// <summary>Fresh managed apphost and direct GNU processes share the same parent byte collector.</summary>
public class ProcessBenchmarks
{
    private MeasurementContext? _context;
    private Workload? _workload;
    private WorkloadOutcome? _expected;
    private ProbeInvocation? _probe;
    private NativeInvocation? _native;
    private ProcessOutput? _output;
    private CancellationTokenSource? _deadline;
    private string? _invocationRoot;
    [ParamsSource(nameof(Cases))] public string CaseId { get; set; } = "";
    public IEnumerable<string> Cases => MeasurementDispatch.DiscoveryCaseIds ?? MeasurementContext.LoadMetadata().CaseIds;
    [GlobalSetup] public void Setup()
    {
        var (context, workload) = MeasurementContext.LoadCase(CaseId);
        Prepare(context, workload);
    }
    internal void Prepare(MeasurementContext context, Workload workload)
    {
        _context = context;
        _workload = workload;
        _expected = new WorkloadOutcome(workload);
    }
    [IterationSetup] public void BeforeInvocation()
    {
        var context = _context ?? throw new InvalidOperationException("Setup did not run.");
        var workload = _workload ?? throw new InvalidOperationException("Missing workload.");
        var root = Path.Combine(context.OutputDirectory, "invocations", workload.Id, Guid.NewGuid().ToString("N"));
        EvidenceFiles.CreateDirectory(root);
        _invocationRoot = root;
        try
        {
            var child = Path.Combine(root, "child");
            if (context.Lane == MeasurementLane.ManagedProcess)
                _probe = new ProbeInvocation(workload, ProbeMode.Public, false,
                    context.ProbeExecutable ?? throw new InvalidOperationException("Missing frozen managed process probe."), child,
                    captureStderr: false);
            else
                _native = new NativeInvocation(workload, context.NativeExecutable
                    ?? throw new InvalidOperationException("Missing native executable."), null, child, null);
            _deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        }
        catch (Exception failure)
        {
            FinishInvocation(failure);
            throw;
        }
    }
    [Benchmark] public async Task<int> InvokeProcess()
    {
        try
        {
            var token = (_deadline ?? throw new InvalidOperationException("Missing deadline.")).Token;
            _output = _probe != null ? await _probe.RunAsync(token)
                : await (_native ?? throw new InvalidOperationException("Missing native invocation.")).RunAsync(token);
            return _output.ExitCode;
        }
        catch (Exception failure)
        {
            FinishInvocation(failure);
            throw;
        }
    }
    [IterationCleanup] public void AfterInvocation()
    {
        Exception? failure = null;
        try
        {
            // BenchmarkDotNet also calls iteration cleanup for its empty overhead action.
            if (_output == null) return;
            var output = _output;
            var files = _probe != null ? _probe.ObserveResult(output).Files
                : (_native ?? throw new InvalidOperationException("Missing native invocation.")).ObserveFiles();
            (_expected ?? throw new InvalidOperationException("Missing expected outcome.")).Verify(output.ExitCode, output.Stdout, output.Stderr, files);
        }
        catch (Exception error) { failure = error; throw; }
        finally { FinishInvocation(failure); }
    }

    private void FinishInvocation(Exception? failure)
    {
        var root = _invocationRoot;
        var output = _output;
        _invocationRoot = null;
        _output = null;
        _deadline?.Dispose();
        _deadline = null;
        _probe = null;
        _native = null;
        if (root == null)
            return;

        try
        {
            if (failure != null)
            {
                var message = failure.Message;
                EvidenceFiles.WriteJson(root + ".failure.json", new
                {
                    caseId = _workload?.Id,
                    failureType = failure.GetType().Name,
                    diagnostic = message[..Math.Min(message.Length, 2048)],
                    output
                });
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Evidence writing must preserve the invocation failure.
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception error) when (failure != null && error is IOException or UnauthorizedAccessException)
            {
                // Scratch retirement must preserve the invocation failure.
            }
        }
    }
}
