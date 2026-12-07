using System.Threading.Tasks;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>Normalizes input through the count or delimiter into the evaluator's reusable buffer.</summary>
internal sealed class ReadInputOperation : EvaluationOperation<ReadInputResult>
{
    private readonly int? _count;

    private ReadInputOperation(TaskCompletionSource<ReadInputResult> completion, FileDescriptor descriptor,
        byte? delimiter, int? count, ReadBackslashMode backslashMode, ByteMemoryBuilder content)
        : base(completion)
    {
        Descriptor = descriptor;
        Delimiter = delimiter;
        _count = count;
        BackslashMode = backslashMode;
        Content = content;
    }

    internal static ReadInputOperation Counted(TaskCompletionSource<ReadInputResult> completion, FileDescriptor descriptor,
        int count, byte? delimiter, ReadBackslashMode backslashMode, ByteMemoryBuilder content)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        return new ReadInputOperation(completion, descriptor, delimiter, count, backslashMode, content);
    }

    internal static ReadInputOperation Delimited(TaskCompletionSource<ReadInputResult> completion, FileDescriptor descriptor,
        byte delimiter, ReadBackslashMode backslashMode, ByteMemoryBuilder content) =>
        new(completion, descriptor, delimiter, count: null, backslashMode, content);

    internal FileDescriptor Descriptor { get; }
    internal byte? Delimiter { get; }
    internal int NormalizedByteLimit => _count ?? int.MaxValue;
    // Delimiter-only input also bounds the source bytes skipped by normalization.
    internal int? SourceByteLimit => _count.HasValue ? null : ByteMemoryBuilder.MaxMemoryBuilderBytes;
    internal byte? FailedRecordDelimiter => _count.HasValue ? null : Delimiter;
    internal ReadBackslashMode BackslashMode { get; }
    internal ByteMemoryBuilder Content { get; }
}

internal enum ReadInputCompletion { Incomplete, Complete, Rejected }

internal readonly struct ReadInputResult
{
    private ReadInputResult(ReadInputCompletion completion, ReadBackslashMode fieldBackslashMode, OperationError? error)
    {
        Completion = completion;
        FieldBackslashMode = fieldBackslashMode;
        Error = error;
    }

    public ReadInputCompletion Completion { get; }
    public ReadBackslashMode FieldBackslashMode { get; }
    public OperationError? Error { get; }

    public static ReadInputResult Complete(ReadBackslashMode mode) => new(ReadInputCompletion.Complete, mode, null);
    public static ReadInputResult Incomplete(ReadBackslashMode mode) => new(ReadInputCompletion.Incomplete, mode, null);
    public static ReadInputResult Failure(OperationError error) => new(ReadInputCompletion.Rejected, default, error);
}

/// <summary>Reads a bounded batch of raw records for the caller.</summary>
internal sealed class ReadRecordBatchOperation(
    TaskCompletionSource<DescriptorRecordBatch> completion,
    FileDescriptor descriptor,
    byte delimiter,
    int limit,
    IMemoryBudget destinationBudget,
    bool retainImmutable) : EvaluationOperation<DescriptorRecordBatch>(completion)
{
    public FileDescriptor Descriptor { get; } = descriptor;
    public byte Delimiter { get; } = delimiter;
    public int Limit { get; } = limit;
    public IMemoryBudget DestinationBudget { get; } = destinationBudget;
    public bool RetainImmutable { get; } = retainImmutable;
}
