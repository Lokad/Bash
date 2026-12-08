using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Commands;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary> A request to write bytes to a file descriptor. </summary>
public sealed class WriteOperation(
    TaskCompletionSource<DescriptorWriteResult> tcs,
    FileDescriptor fileDescriptor,
    ReadOnlyMemory<byte> content) : EvaluationOperation<DescriptorWriteResult>(tcs)
{
    public FileDescriptor FileDescriptor { get; } = fileDescriptor;

    public ReadOnlyMemory<byte> Content { get; } = content;

    public static Task<DescriptorWriteResult> AsTask(
        Action<EvaluationOperation> use,
        FileDescriptor fileDescriptor,
        ReadOnlyMemory<byte> content)
    {
        var tcs = new TaskCompletionSource<DescriptorWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new WriteOperation(tcs, fileDescriptor, content));
        return tcs.Task;
    }
}

/// <summary> A request to close a file descriptor. </summary>
public sealed class CloseDescriptorOperation(
    TaskCompletionSource<OperationError?> tcs,
    FileDescriptor descriptor) : EvaluationOperation<OperationError?>(tcs)
{
    public FileDescriptor Descriptor { get; } = descriptor;

    /// <summary>When present, closing the reader also settles its independently owned producer.</summary>
    internal PipeInputWriter? PipeInput { get; init; }

    public static Task<OperationError?> AsTask(Action<EvaluationOperation> use, FileDescriptor descriptor)
    {
        var tcs = new TaskCompletionSource<OperationError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new CloseDescriptorOperation(tcs, descriptor));
        return tcs.Task;
    }
}

/// <summary> A request to create a pipe for pipeline execution. </summary>
public sealed class CreatePipeOperation(
    TaskCompletionSource<PipeCreationResult> tcs) : EvaluationOperation<PipeCreationResult>(tcs)
{
    public static Task<PipeCreationResult> AsTask(Action<EvaluationOperation> use)
    {
        var tcs = new TaskCompletionSource<PipeCreationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new CreatePipeOperation(tcs));
        return tcs.Task;
    }
}

/// <summary>A batch of terminal-status queries over borrowed host descriptors.</summary>
public sealed class TerminalStatusesOperation(
    TaskCompletionSource<IReadOnlyList<bool>> tcs,
    IReadOnlyList<FileDescriptor> descriptors)
    : EvaluationOperation<IReadOnlyList<bool>>(tcs)
{
    public IReadOnlyList<FileDescriptor> Descriptors { get; } = descriptors;

    /// <inheritdoc />
    public override void SetResult(IReadOnlyList<bool> result) =>
        base.SetResult(HostResults.RequireCount(result, Descriptors.Count, "terminal status"));

    public static Task<IReadOnlyList<bool>> AsTask(
        Action<EvaluationOperation> use,
        IReadOnlyList<FileDescriptor> descriptors)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new TerminalStatusesOperation(tcs, descriptors));
        return tcs.Task;
    }
}

/// <summary>A batch of path lookups for shell predicates and directory changes.</summary>
public sealed class PathInfosOperation(
    TaskCompletionSource<IReadOnlyList<FilePathResolutionResult>> tcs,
    IReadOnlyList<FilePathLookup> paths,
    FilePathInfoRequest request)
    : EvaluationOperation<IReadOnlyList<FilePathResolutionResult>>(tcs)
{
    public IReadOnlyList<FilePathLookup> Paths { get; } = paths;
    public FilePathInfoRequest Request { get; } = request;
    internal CommandFileLookupFrame? FileLookups { get; private init; }

    /// <inheritdoc />
    public override void SetResult(IReadOnlyList<FilePathResolutionResult> result) =>
        base.SetResult(HostResults.RequireCount(result, Paths.Count, "path lookup"));

    public static Task<IReadOnlyList<FilePathResolutionResult>> AsTask(
        Action<EvaluationOperation> use,
        IReadOnlyList<FilePathLookup> paths,
        FilePathInfoRequest request) => AsTask(use, paths, request, fileLookups: null);

    internal static Task<IReadOnlyList<FilePathResolutionResult>> AsTask(
        Action<EvaluationOperation> use, IReadOnlyList<FilePathLookup> paths, FilePathInfoRequest request,
        CommandFileLookupFrame? fileLookups)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<FilePathResolutionResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new PathInfosOperation(tcs, paths, request) { FileLookups = fileLookups });
        return tcs.Task;
    }
}

/// <summary> A request to list directory entries for globbing. </summary>
public sealed class ListDirectoryOperation(
    TaskCompletionSource<DirectoryListingResult> tcs,
    FilePathLookup path) : EvaluationOperation<DirectoryListingResult>(tcs)
{
    public FilePathLookup Path { get; } = path;
    internal CommandFileLookupFrame? FileLookups { get; private init; }

    public static Task<DirectoryListingResult> AsTask(
        Action<EvaluationOperation> use,
        FilePathLookup path) => AsTask(use, path, fileLookups: null);

    internal static Task<DirectoryListingResult> AsTask(
        Action<EvaluationOperation> use, FilePathLookup path, CommandFileLookupFrame? fileLookups)
    {
        var tcs = new TaskCompletionSource<DirectoryListingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new ListDirectoryOperation(tcs, path) { FileLookups = fileLookups });
        return tcs.Task;
    }
}

/// <summary> A request to open a file for redirection. </summary>
public sealed class OpenFileOperation(
    TaskCompletionSource<FileOpenResult> tcs,
    FilePathLookup path,
    FileOpenMode mode) : EvaluationOperation<FileOpenResult>(tcs)
{
    /// <summary>The preserved traversal and final-link policy for the open.</summary>
    public FilePathLookup Path { get; } = path;

    public FileOpenMode Mode { get; } = mode;
    internal CommandFileLookupFrame? FileLookups { get; private init; }

    public static Task<FileOpenResult> AsTask(
        Action<EvaluationOperation> use,
        FilePathLookup path,
        FileOpenMode mode) => AsTask(use, path, mode, fileLookups: null);

    internal static Task<FileOpenResult> AsTask(
        Action<EvaluationOperation> use, FilePathLookup path, FileOpenMode mode, CommandFileLookupFrame? fileLookups)
    {
        var tcs = new TaskCompletionSource<FileOpenResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new OpenFileOperation(tcs, path, mode) { FileLookups = fileLookups });
        return tcs.Task;
    }
}

/// <summary> A request to read up to a caller-specified number of lines from a file descriptor. </summary>
/// <exception cref="ArgumentOutOfRangeException">The requested line limit is not positive.</exception>
/// <param name="destinationBudget">Owns the copied batch when supplied; otherwise the
/// descriptor's owner retains it. Keep this owner alive through dispatch and consumption.</param>
/// <param name="fileDescriptor">The host descriptor to read.</param>
/// <param name="limit">The positive maximum number of records to return.</param>
/// <param name="tcs">The completion channel for this request.</param>
public sealed class ReadLineOperation(
    TaskCompletionSource<ReadResult> tcs,
    FileDescriptor fileDescriptor,
    int limit,
    IMemoryBudget? destinationBudget) : EvaluationOperation<ReadResult>(tcs)
{
    private readonly SourceCompletion? _sourceCompletion = tcs as SourceCompletion;

    public FileDescriptor FileDescriptor { get; } = fileDescriptor;

    /// <summary>The positive maximum number of records requested from the host.</summary>
    public int Limit { get; } = limit > 0 ? limit : throw new ArgumentOutOfRangeException(nameof(limit));

    /// <summary>Optional owner of copied input; otherwise the descriptor retains the result.</summary>
    public IMemoryBudget? DestinationBudget { get; } = destinationBudget;

    /// <summary>Optional single-line storage, borrowed until its next dispatch or disposal.</summary>
    internal ByteMemoryBuilder? ReusableLine { get; private init; }

    /// <summary>Optional source buffer, owned by the evaluator through completion of the read.</summary>
    internal SourceReadDestination? SourceDestination => _sourceCompletion?.Destination;

    /// <summary>Allows a short-lived batch to reuse immutable host storage.</summary>
    internal bool RetainImmutable { get; private init; }

    public static Task<ReadResult> AsTask(
        Action<EvaluationOperation> use,
        FileDescriptor fileDescriptor,
        int limit,
        IMemoryBudget? destinationBudget,
        ByteMemoryBuilder? reusableLine)
    {
        if (reusableLine == null)
            return ReadBatchAsync(use, fileDescriptor, limit, destinationBudget, retainImmutable: false);
        if (limit != 1 || destinationBudget != null)
            throw new ArgumentException("Reusable line storage requires one record and no copied-batch owner.");
        return ReadReusableLineAsync(use, fileDescriptor, reusableLine);
    }

    internal static Task<ReadResult> ReadBatchAsync(Action<EvaluationOperation> use, FileDescriptor descriptor, int limit,
        IMemoryBudget? destinationBudget, bool retainImmutable) =>
        Publish(use, descriptor, limit, destinationBudget, reusableLine: null, retainImmutable);

    internal static Task<ReadResult> ReadReusableLineAsync(Action<EvaluationOperation> use, FileDescriptor descriptor,
        ByteMemoryBuilder destination) =>
        Publish(use, descriptor, 1, destinationBudget: null, reusableLine: destination, retainImmutable: false);

    internal static async ValueTask<SourceReadCompletion> ReadSourceAsync(Action<EvaluationOperation> use, FileDescriptor descriptor, int limit,
        SourceReadDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination.Buffer);
        ArgumentNullException.ThrowIfNull(destination.StagingBudget);
        ArgumentOutOfRangeException.ThrowIfNegative(destination.MaximumBytes);
        var completion = new SourceCompletion(destination);
        use(new ReadLineOperation(completion, descriptor, limit, destination.StagingBudget));
        await completion.Task.ConfigureAwait(false);
        return completion.Reply;
    }

    private static Task<ReadResult> Publish(Action<EvaluationOperation> use, FileDescriptor fileDescriptor, int limit,
        IMemoryBudget? destinationBudget, ByteMemoryBuilder? reusableLine, bool retainImmutable)
    {
        var tcs = new TaskCompletionSource<ReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new ReadLineOperation(tcs, fileDescriptor, limit, destinationBudget)
        {
            ReusableLine = reusableLine,
            RetainImmutable = retainImmutable
        });
        return tcs.Task;
    }

    /// <summary>Rejects batches above the requested line limit before completing the operation.</summary>
    public override void SetResult(ReadResult result)
    {
        var lineCount = result.Content.IsEmpty ? 0 : result.LineStartOffsets.Count + 1;
        if (lineCount > Limit)
            throw new InvalidOperationException($"The read result contains {lineCount} logical lines for a limit of {Limit}.");

        if (_sourceCompletion is { } source)
            source.Publish(SourceReadCompletion.FromSteppedReply(result));
        else
            base.SetResult(result);
    }

    internal void SetSourceOutcome(ByteReadResult outcome)
    {
        var source = _sourceCompletion ?? throw new InvalidOperationException("The read has no staged source destination.");
        source.Publish(SourceReadCompletion.FromStagedOutcome(outcome));
    }

    // Keep the public line operation and its single cancellation/fault channel for stepped readers.
    // Source code awaits the same signal, then reads the typed reply instead of a line batch.
    private sealed class SourceCompletion(SourceReadDestination destination)
        : TaskCompletionSource<ReadResult>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        private int _publishing;

        internal SourceReadDestination Destination { get; } = destination;
        internal SourceReadCompletion Reply { get; private set; }

        internal void Publish(SourceReadCompletion reply)
        {
            if (Interlocked.Exchange(ref _publishing, 1) != 0)
                throw new InvalidOperationException("The source read has already been completed.");
            Reply = reply;
            SetResult(default);
        }
    }
}

internal enum SourceReadKind { EndOfFile, FilledDestination, SteppedBatch, Failed, TooLarge }

/// <summary>Completion of a source read, including a stepped batch that remains to be appended.</summary>
internal readonly record struct SourceReadCompletion
{
    private SourceReadCompletion(SourceReadKind kind, ByteReadResult outcome, ReadOnlyMemory<byte> pendingLineBytes)
    {
        Kind = kind;
        Outcome = outcome;
        PendingLineBytes = pendingLineBytes;
    }

    internal SourceReadKind Kind { get; }
    internal ByteReadResult Outcome { get; }
    internal ReadOnlyMemory<byte> PendingLineBytes { get; }

    internal static SourceReadCompletion FromStagedOutcome(ByteReadResult outcome) =>
        new(SelectKind(outcome, SourceReadKind.FilledDestination), outcome, default);

    internal static SourceReadCompletion FromSteppedReply(ReadResult reply) =>
        new(SelectKind(reply.Outcome, reply.Content.IsEmpty ? SourceReadKind.EndOfFile : SourceReadKind.SteppedBatch),
            reply.Outcome, reply.Content);

    private static SourceReadKind SelectKind(ByteReadResult outcome, SourceReadKind success) =>
        outcome.IsError ? SourceReadKind.Failed : outcome.IsTooLarge ? SourceReadKind.TooLarge : success;
}

/// <summary> A request to resolve command names through the shell host. </summary>
public sealed class ResolveCommandsOperation(
    TaskCompletionSource<IReadOnlyList<CommandLookupResult>> tcs,
    IReadOnlyList<string> commandNames,
    ShellPath currentDirectory,
    IReadOnlyList<EnvironmentVariable> environment) : EvaluationOperation<IReadOnlyList<CommandLookupResult>>(tcs)
{
    /// <summary> Gets the command names to resolve. </summary>
    public IReadOnlyList<string> CommandNames { get; } = commandNames;

    /// <summary>Gets the working directory for relative command paths, independently of PWD.</summary>
    public ShellPath CurrentDirectory { get; } = currentDirectory;

    /// <summary> Gets the environment to use for command lookup. </summary>
    public IReadOnlyList<EnvironmentVariable> Environment { get; } = environment;

    /// <inheritdoc />
    public override void SetResult(IReadOnlyList<CommandLookupResult> result) =>
        base.SetResult(HostResults.RequireCount(result, CommandNames.Count, "command lookup"));

    /// <summary>
    /// Creates a command-resolution operation and returns a task that completes with its results.
    /// </summary>
    public static Task<IReadOnlyList<CommandLookupResult>> AsTask(
        Action<EvaluationOperation> use,
        IReadOnlyList<string> commandNames,
        ShellPath currentDirectory,
        IReadOnlyList<EnvironmentVariable> environment)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<CommandLookupResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        use(new ResolveCommandsOperation(tcs, commandNames, currentDirectory, environment));
        return tcs.Task;
    }
}

/// <summary>Requests the host command names matching a byte prefix.</summary>
public sealed class ListCommandNamesOperation : EvaluationOperation<IReadOnlyList<ShellValue>>
{
    private ListCommandNamesOperation(TaskCompletionSource<IReadOnlyList<ShellValue>> completion,
        ShellValue prefix, ShellPath currentDirectory, IReadOnlyList<EnvironmentVariable> environment,
        IMemoryBudget resultBudget) : base(completion)
    {
        Prefix = prefix;
        CurrentDirectory = currentDirectory;
        Environment = environment;
        ResultBudget = resultBudget;
    }

    /// <summary>The required prefix, empty when all names are requested.</summary>
    public ShellValue Prefix { get; }
    /// <summary>The working directory for command lookup.</summary>
    public ShellPath CurrentDirectory { get; }
    /// <summary>The environment used for command lookup.</summary>
    public IReadOnlyList<EnvironmentVariable> Environment { get; }
    /// <summary>The caller-owned allowance for materialized results.</summary>
    public IMemoryBudget ResultBudget { get; }

    internal static Task<IReadOnlyList<ShellValue>> AsTask(Action<EvaluationOperation> use,
        ShellValue prefix, ShellPath currentDirectory, IReadOnlyList<EnvironmentVariable> environment,
        IMemoryBudget resultBudget)
    {
        var completion = new TaskCompletionSource<IReadOnlyList<ShellValue>>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new ListCommandNamesOperation(completion, prefix, currentDirectory, environment, resultBudget));
        return completion.Task;
    }
}

/// <summary>Requests execution of one command with resolved arguments.</summary>
public sealed class RunCommand(
    TaskCompletionSource<CommandExecutionResult> tcs,
    CommandInvocation command) : EvaluationOperation<CommandExecutionResult>(tcs)
{
    /// <summary>Gets the command invocation to execute.</summary>
    public CommandInvocation Command { get; } = command;

    private bool CanReportLaunchFailure { get; init; }

    // Set by the dispatcher before invoking the host. Custom operation consumers
    // can still handle the original public request and its launch diagnostics.
    internal bool CallerReportsLaunchFailure { get; private set; }

    internal CommandLaunchFailureReporting SelectLaunchFailureReporting()
    {
        CallerReportsLaunchFailure = CanReportLaunchFailure;
        return CallerReportsLaunchFailure ? CommandLaunchFailureReporting.Caller : CommandLaunchFailureReporting.Host;
    }

    /// <summary>
    /// Creates a <see cref="RunCommand"/> operation and returns a task for its execution result.
    /// </summary>
    public static Task<CommandExecutionResult> AsTask(
        Action<EvaluationOperation> use,
        CommandInvocation command) =>
        AsTask(use, command, canReportLaunchFailure: false, out _);

    internal static Task<CommandExecutionResult> AsTask(Action<EvaluationOperation> use, CommandInvocation command,
        bool canReportLaunchFailure, out RunCommand request)
    {
        var tcs = new TaskCompletionSource<CommandExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        request = new RunCommand(tcs, command) { CanReportLaunchFailure = canReportLaunchFailure };
        use(request);
        return tcs.Task;
    }
}

/// <summary>One independently driven stage participating in a streaming pipeline.</summary>
public sealed record PipelineEvaluationStage(
    Evaluation Evaluation,
    IReadOnlyList<FileDescriptor> DescriptorsToClose);

/// <summary>Requests concurrent execution of at least two pipeline stages.</summary>
public sealed class RunPipelineEvaluations(
    TaskCompletionSource<IReadOnlyList<int>> tcs,
    IReadOnlyList<PipelineEvaluationStage> stages) : EvaluationOperation<IReadOnlyList<int>>(tcs)
{
    public IReadOnlyList<PipelineEvaluationStage> Stages { get; } = stages.Count >= 2
        ? stages
        : throw new ArgumentException("A pipeline requires at least two stages.", nameof(stages));

    public static Task<IReadOnlyList<int>> AsTask(
        Action<EvaluationOperation> use,
        IReadOnlyList<PipelineEvaluationStage> stages)
    {
        var tcs = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new RunPipelineEvaluations(tcs, stages));
        return tcs.Task;
    }

    /// <summary>Completes with exactly one status per stage, in source order.</summary>
    public override void SetResult(IReadOnlyList<int> exitCodes)
    {
        if (exitCodes.Count != Stages.Count)
        {
            throw new ArgumentException(
                $"A {Stages.Count}-stage pipeline requires exactly {Stages.Count} statuses.",
                nameof(exitCodes));
        }

        base.SetResult(exitCodes);
    }
}

/// <summary>Reads a substitution's expanded input redirection through EOF.</summary>
internal sealed class ReadSubstitutionInputOperation(
    TaskCompletionSource<BoundedReadResult> completion,
    FileDescriptor descriptor,
    IMemoryBudget destinationBudget) : EvaluationOperation<BoundedReadResult>(completion)
{
    public FileDescriptor Descriptor { get; } = descriptor;
    public IMemoryBudget DestinationBudget { get; } = destinationBudget;
}

/// <summary>Streams a reached file substitution through the child shell's output descriptor.</summary>
internal sealed class CopySubstitutionInputOperation(
    TaskCompletionSource<SubstitutionInputCopyResult> completion,
    FileDescriptor input,
    FileDescriptor output) : EvaluationOperation<SubstitutionInputCopyResult>(completion)
{
    public FileDescriptor Input { get; } = input;
    public FileDescriptor Output { get; } = output;
}

internal enum SubstitutionInputCopyOutcome { DownstreamClosed, ReachedEof, ReadFailed, WriteFailed }

/// <summary>Reports why a substitution input transfer stopped.</summary>
internal readonly record struct SubstitutionInputCopyResult
{
    private SubstitutionInputCopyResult(SubstitutionInputCopyOutcome outcome, OperationError? error)
    {
        Outcome = outcome;
        Error = error;
    }

    internal SubstitutionInputCopyOutcome Outcome { get; }
    internal OperationError? Error { get; }

    internal static SubstitutionInputCopyResult DownstreamClosed => default;
    internal static SubstitutionInputCopyResult ReachedEof => new(SubstitutionInputCopyOutcome.ReachedEof, null);
    internal static SubstitutionInputCopyResult ReadFailed(OperationError error) => new(SubstitutionInputCopyOutcome.ReadFailed, error);
    internal static SubstitutionInputCopyResult WriteFailed(OperationError error) => new(SubstitutionInputCopyOutcome.WriteFailed, error);
}

/// <summary>Captured output and the producer's command status.</summary>
public sealed record CapturedEvaluationResult(BoundedReadResult Output, int ExitCode);

/// <summary>Runs an isolated evaluator while draining its output with a consumer-owned byte limit.</summary>
/// <remarks>Hosting settles both activities and stage cleanup before completing this operation.</remarks>
public sealed class RunCapturedEvaluation(
    TaskCompletionSource<CapturedEvaluationResult> tcs,
    PipelineEvaluationStage stage,
    FileDescriptor input,
    int maximumBytes,
    IMemoryBudget memoryBudget) : EvaluationOperation<CapturedEvaluationResult>(tcs)
{
    public PipelineEvaluationStage Stage { get; } = stage;
    public FileDescriptor Input { get; } = input;
    public int MaximumBytes { get; } = maximumBytes;
    public IMemoryBudget MemoryBudget { get; } = memoryBudget;

    public static Task<CapturedEvaluationResult> AsTask(
        Action<EvaluationOperation> use, PipelineEvaluationStage stage, FileDescriptor input, int maximumBytes,
        IMemoryBudget memoryBudget)
    {
        var tcs = new TaskCompletionSource<CapturedEvaluationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new RunCapturedEvaluation(tcs, stage, input, maximumBytes, memoryBudget));
        return tcs.Task;
    }
}
