using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Lokad.Bash;
using Lokad.Bash.Benchmarks;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Microsoft.Win32.SafeHandles;

var ownsOutputPipe = args.Length == 4 && args[3] == ProbeRequest.OwnOutputPipeArgument
    && OperatingSystem.IsLinux() && Environment.Version.Major >= 11;
if (args.Length != 3 && !ownsOutputPipe) throw new ArgumentException("Probe requires source, request and result paths.");
var request = JsonSerializer.Deserialize<ProbeRequest>(File.ReadAllBytes(args[1]), WorkloadCatalog.Json)
    ?? throw new InvalidDataException("Missing probe request.");
request.Validate();
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var memory = new MemoryGovernor(256 * 1024 * 1024);
int exitCode;
using (var inputOwner = memory.CreateScope())
{
    inputOwner.Reserve(checked(16 * 1024L + 4L * request.SourceBytes));
    var sourceBytes = ReadBounded(args[0], request.SourceBytes, inputOwner);
    var sourceSha256 = request.SourceSha256 == null ? null : Blob.Hash(sourceBytes);
    if (sourceSha256 != request.SourceSha256)
        throw new InvalidDataException("Probe source bytes differ from the timed driver digest.");
    var source = new UTF8Encoding(false, true).GetString(sourceBytes);
    var input = ReadBounded("../stdin.bin", request.InputBytes, inputOwner);
    var files = request.Files.ToDictionary(pair => pair.Key,
        pair => (ReadOnlyMemory<byte>)ReadBounded(pair.Key, pair.Value, inputOwner), StringComparer.Ordinal);
    // The launcher gives the probe sole ownership of the child's redirected write end.
    using Stream stdout = ownsOutputPipe
        ? new AnonymousPipeClientStream(PipeDirection.Out, new SafePipeHandle(1, ownsHandle: true))
        : Console.OpenStandardOutput();
    using var stderr = Console.OpenStandardError();
    var timing = request.Mode == ProbeMode.HotPrepared ? new WallClock() : null;
    await using var host = new BenchmarkHost(memory, input, files, stdout, stderr, timing, request.Fixture);
    (Evaluation State, IMemoryScope Owner)? prepared = request.Mode == ProbeMode.Public
        ? null : (new Evaluation(Parser.Parse(source)), memory.CreateScope());
    using var evaluationOwner = prepared?.Owner;
    var before = request.AllocationCounters
        ? (Gen0: GC.CollectionCount(0), Gen1: GC.CollectionCount(1), Gen2: GC.CollectionCount(2),
            Bytes: GC.GetTotalAllocatedBytes(precise: true))
        : default;
    var result = prepared is { } execution
        ? await new Engine().RunAsync(execution.State, host, execution.Owner, deadline.Token)
        : await BashScript.RunAsync(host, source, EvaluationOptions.Default, deadline.Token);
    evaluationOwner?.Dispose();
    var allocations = request.AllocationCounters ? new ProbeAllocations(GC.GetTotalAllocatedBytes(precise: true) - before.Bytes,
        GC.CollectionCount(0) - before.Gen0, GC.CollectionCount(1) - before.Gen1, GC.CollectionCount(2) - before.Gen2) : null;
    var observed = new ProbeResult(Environment.Version.Major, System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(), System.Runtime.GCSettings.IsServerGC,
        request.Mode, host.FileDigests, host.Counts, memory.PeakBytes, allocations) { SourceSha256 = sourceSha256 };
    using var outputFile = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    JsonSerializer.Serialize(outputFile, observed, WorkloadCatalog.Json);
    exitCode = result.ExitCode;
}
if (memory.ReservedBytes != 0) throw new InvalidOperationException("Probe teardown retained admitted storage.");
return exitCode;

static byte[] ReadBounded(string path, int length, IMemoryBudget owner)
{
    using var stream = File.OpenRead(path);
    if (stream.Length != length) throw new InvalidDataException("Probe input length changed after preparation.");
    var bytes = ScopedMemory.Allocate(length, owner);
    stream.ReadExactly(bytes);
    return bytes;
}

sealed class WallClock : IShellTiming, IDisposable
{
    private readonly long _start = Stopwatch.GetTimestamp();
    public IDisposable BeginEvaluation() => this;
    public ShellTimingSnapshot Read() => new(Stopwatch.GetElapsedTime(_start), TimeSpan.Zero, TimeSpan.Zero);
    public void Dispose() { }
}
