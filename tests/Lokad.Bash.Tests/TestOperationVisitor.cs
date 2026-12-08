using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests;

public sealed class TestOperationVisitor : IBashHost
{
    public IMemoryBudget MemoryBudget { get; set; } = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
    // Accounting fixtures can supply the owner for descriptor-retained results.
    internal IMemoryBudget? DescriptorReadBudget { get; init; }

    public IShellTiming Timing { get; init; } = TestTiming.Instance;
    public ShellExecutionContext? Execution { get; init; }

    public IReadOnlyList<CommandLookupResult>? CommandLookupResults { get; init; }

    /// <summary> Stores queued completed-tool exit codes or exceptions to return or throw from RunCommandAsync. </summary>
    private readonly Queue<Func<int>> _commandOutcomes;
    /// <summary>Stores queued pipe completions to return for CreatePipeAsync.</summary>
    private readonly Queue<Task<PipeCreationResult>> _pipeDescriptors;
    /// <summary> Stores queued output outcomes, including known causes, shared by both append APIs. </summary>
    private readonly Queue<ValueTask<DescriptorWriteResult>> _appendResults;
    /// <summary>Stores queued descriptor-open completions, including failures.</summary>
    private readonly Queue<Task<FileOpenResult>> _fileOpenResults;
    /// <summary> Stores queued close completions for CloseDescriptorAsync. </summary>
    private readonly Queue<Task<OperationError?>> _closeDescriptorResults;
    private readonly Lock _closeGate = new();
    private readonly List<FileDescriptor> _closeRequests = [];
    /// <summary> Stores queued read completions, including failures and cancellation. </summary>
    private readonly Queue<Task<ReadResult>> _readResults;
    /// <summary> Stores queued byte reads to return for ReadBytesAsync. </summary>
    private readonly Queue<QueuedByteRead> _byteReads;
    /// <summary> Stores queued terminal statuses to return for GetTerminalStatusesAsync. </summary>
    private readonly Queue<bool[]> _terminalStatuses;

    private readonly Queue<FilePathResolutionResult> _pathInfos = [];

    public TestOperationVisitor(IReadOnlyList<int> exitCodes)
    {
        if (exitCodes == null)
        {
            throw new ArgumentNullException(nameof(exitCodes));
        }

        _commandOutcomes = new Queue<Func<int>>();
        foreach (var exitCode in exitCodes)
        {
            _commandOutcomes.Enqueue(() => exitCode);
        }
        _pipeDescriptors = new Queue<Task<PipeCreationResult>>();
        _appendResults = new Queue<ValueTask<DescriptorWriteResult>>();
        _fileOpenResults = new Queue<Task<FileOpenResult>>();
        _closeDescriptorResults = new Queue<Task<OperationError?>>();
        _terminalStatuses = new Queue<bool[]>();
        _readResults = new Queue<Task<ReadResult>>();
        _byteReads = new Queue<QueuedByteRead>();
    }

    public List<string> CommandNames { get; } = [];

    public Func<Task<CommandExecutionResult>>? RunCommandOverride { get; init; }

    public Action<FileDescriptor>? BeforeDescriptorRead { get; set; }

    public Action<FileDescriptor>? BeforeDescriptorClose { get; set; }

    public IReadOnlyList<FileDescriptor> CloseRequests
    {
        get
        {
            lock (_closeGate)
                return _closeRequests.ToArray();
        }
    }

    public List<FilePathLookup> PathInfoRequests { get; } = [];


    public List<IReadOnlyList<FileDescriptor>> TerminalStatusBatches { get; } = [];

    public List<RecordedAppend> Appends { get; } = [];

    public bool RecordAppends { get; set; }

    public Func<CancellationToken, ValueTask<DescriptorReadBuffer>>? ReadOverride { get; init; }

    public Task<IReadOnlyList<bool>> GetTerminalStatusesAsync(IReadOnlyList<FileDescriptor> descriptors, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TerminalStatusBatches.Add(descriptors.ToArray());

        if (_terminalStatuses.Count == 0)
        {
            throw new InvalidOperationException("No terminal statuses are available for this operation.");
        }

        return Task.FromResult<IReadOnlyList<bool>>(_terminalStatuses.Dequeue());
    }

    public Task<PipeCreationResult> CreatePipeAsync(CancellationToken lifetimeToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_pipeDescriptors.Count == 0)
        {
            throw new InvalidOperationException("No pipe descriptors are available for this operation.");
        }

        return _pipeDescriptors.Dequeue();
    }

    public Task<ReadablePipeCreationResult> CreateReadablePipeAsync(
        CancellationToken lifetimeToken, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No readable pipe is available for this operation.");

    public ValueTask<FileOpenResult?> TryOpenReadablePipeAsync(FilePathLookup path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return default;
    }

    public List<IReadOnlyList<FilePathLookup>> PathInfoBatches { get; } = [];

    public Task<IReadOnlyList<FilePathResolutionResult>> ResolvePathsAsync(
        IReadOnlyList<FilePathLookup> paths, FilePathInfoRequest request, FileSnapshotRequest snapshots,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<IReadOnlyList<FilePathResolutionResult>>(cancellationToken);
        if (snapshots == FileSnapshotRequest.Capture)
            ResolutionBatches.Add(paths.ToArray());
        else
            PathInfoBatches.Add(paths.ToArray());
        var results = new FilePathResolutionResult[paths.Count];
        for (var i = 0; i < paths.Count; i++)
        {
            var file = snapshots == FileSnapshotRequest.Capture
                ? FileSnapshotResult.Success(new PreparedRead(this, paths[i])) : null;
            FilePathResolutionResult result;
            if (snapshots == FileSnapshotRequest.None || _pathInfos.Count > 0)
            {
                PathInfoRequests.Add(paths[i]);
                if (!_pathInfos.TryDequeue(out result))
                    return Task.FromException<IReadOnlyList<FilePathResolutionResult>>(
                        new InvalidOperationException("No path information is available for this operation."));
                if (result.Error is null && request == FilePathInfoRequest.KindOnly)
                    result = FilePathResolutionResult.Success(FilePathInfo.FromKind(result.Info.Kind));
            }
            else
                result = FilePathResolutionResult.Success(FilePathInfo.FromKind(FilePathKind.File));
            results[i] = result with { File = file };
        }
        return Task.FromResult<IReadOnlyList<FilePathResolutionResult>>(results);
    }

    public void EnqueuePathInfo(FilePathInfo info) => _pathInfos.Enqueue(FilePathResolutionResult.Success(info));

    public void EnqueuePathInfoError(OperationError error) => _pathInfos.Enqueue(FilePathResolutionResult.Failure(error));

    public Task<IReadOnlyList<CommandLookupResult>> ResolveCommandsAsync(
        IReadOnlyList<string> commandNames,
        ShellPath currentDirectory,
        IReadOnlyList<EnvironmentVariable> environment,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return CommandLookupResults is { } results
            ? Task.FromResult(results)
            : throw new NotSupportedException("TestOperationVisitor does not resolve commands.");
    }

    public Task<CommandExecutionResult> RunCommandAsync(
        CommandInvocation command,
        CommandLaunchFailureReporting failureReporting,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        CommandNames.Add(command.CommandName);

        if (RunCommandOverride is { } run)
            return run();

        if (_commandOutcomes.Count == 0)
        {
            throw new InvalidOperationException("No command outcomes are available for this operation.");
        }

        return Task.FromResult<CommandExecutionResult>(
            new CommandExecutionResult.Completed(_commandOutcomes.Dequeue()()));
    }

    public Action<FileDescriptor, ReadOnlyMemory<byte>>? BeforeAppend { get; set; }

    public ValueTask<DescriptorWriteResult> WriteAsync(
        FileDescriptor fileDescriptor,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (fileDescriptor.IsDevNull)
            return ValueTask.FromResult(fileDescriptor.IsReadOnlyDevNull ? DescriptorWriteResult.WriteFailure : DescriptorWriteResult.Open);
        if (RecordAppends)
            Appends.Add(new RecordedAppend(fileDescriptor, content.ToArray()));

        BeforeAppend?.Invoke(fileDescriptor, content);

        if (_appendResults.Count == 0)
            throw new InvalidOperationException("No append results are available for this operation.");

        return _appendResults.Dequeue();
    }

    public List<(FilePathLookup Path, WritableFileOpenMode Mode, FileCreationMode CreationMode, FileWriteRetention Retention)> WritableOpenRequests { get; } = [];

    public Task<FileOpenResult> OpenWritableFileAsync(
        FilePathLookup path, WritableFileOpenMode mode, FileCreationMode creationMode, FileWriteRetention retention,
        CancellationToken cancellationToken)
    {
        WritableOpenFixture.ValidateModes(mode, creationMode, retention);
        cancellationToken.ThrowIfCancellationRequested();
        WritableOpenRequests.Add((path, mode, creationMode, retention));
        if (path.Path == FileDescriptor.DevNullPath.Path)
            return Task.FromResult(WritableOpenFixture.OpenNullDevice(mode, creationMode));

        return TakeFileOpenResult();
    }

    private Task<FileOpenResult> TakeFileOpenResult()
    {
        if (_fileOpenResults.Count == 0)
        {
            throw new InvalidOperationException("No open file descriptors are available for this operation.");
        }

        return _fileOpenResults.Dequeue();
    }

    public List<IReadOnlyList<FilePathLookup>> ResolutionBatches { get; } = [];

    public Task<FileOpenResult> OpenReadAsync(FileSnapshot file, FileReadOpenMode mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (file is PreparedRead read && read.Owner == this)
            return read.Path.Path == FileDescriptor.DevNullPath.Path
                ? Task.FromResult(FileOpenResult.Opened(FileDescriptor.ForDevNull(FileOpenMode.Read), readSize: 0))
                : TakeFileOpenResult();
        throw new NotSupportedException();
    }

    private sealed class PreparedRead(TestOperationVisitor owner, FilePathLookup path) : FileSnapshot(null, true)
    {
        public TestOperationVisitor Owner { get; } = owner;
        public FilePathLookup Path { get; } = path;
        public override bool TryGetKnownMd5(Span<byte> destination) => false;
    }

    public Task<OperationError?> CloseDescriptorAsync(FileDescriptor descriptor)
    {
        if (descriptor.IsDevNull)
        {
            return Task.FromResult<OperationError?>(null);
        }

        Task<OperationError?>? completion;
        lock (_closeGate)
        {
            _closeRequests.Add(descriptor);
            _closeDescriptorResults.TryDequeue(out completion);
        }
        BeforeDescriptorClose?.Invoke(descriptor);
        return completion ?? throw new InvalidOperationException("No descriptor close outcomes are available for this operation.");
    }

    public Task<IReadOnlyList<DirectoryListingResult>> ListDirectoriesAsync(
        IReadOnlyList<FilePathLookup> paths, DirectoryMetadataRequest metadata, DirectorySnapshotRequest snapshots,
        DirectoryAccessPattern accessPattern, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (paths.Count != 0)
            throw new InvalidOperationException("TestOperationVisitor does not provide directory listings.");
        return Task.FromResult<IReadOnlyList<DirectoryListingResult>>([]);
    }

    private readonly Dictionary<FileDescriptor, PendingRead> _pendingReads = [];

    public ValueTask<DescriptorReadBuffer> ReadAsync(
        FileDescriptor descriptor, DescriptorReadRequest request, CancellationToken cancellationToken)
    {
        BeforeDescriptorRead?.Invoke(descriptor);
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadOverride is { } read)
            return read(cancellationToken);
        if (descriptor.IsDevNull)
            return ValueTask.FromResult(descriptor.IsWriteOnlyDevNull
                ? DescriptorReadBuffer.Failure(ByteReadResult.ReadFailure) : DescriptorReadBuffer.EndOfFile);
        if (!_pendingReads.TryGetValue(descriptor, out var pending))
            _pendingReads.Add(descriptor, pending = new PendingRead(
                DescriptorReadBudget ?? new MemoryGovernor(TestMemoryBudget.DefaultBytes)));
        if (pending.IsBorrowed)
            throw new InvalidOperationException("The preceding read buffer is still borrowed.");
        while (!pending.IsReady(request) && _byteReads.Count > 0)
            pending.Append(_byteReads.Dequeue());
        if (pending.IsReady(request))
            return ValueTask.FromResult(pending.Borrow(request.MaximumBytes));
        if (!pending.HasValue && _readResults.Count == 0)
            throw new InvalidOperationException("No read results are available for this operation.");
        return ReadMoreAsync(this, pending, request);

        static async ValueTask<DescriptorReadBuffer> ReadMoreAsync(TestOperationVisitor host, PendingRead pending, DescriptorReadRequest request)
        {
            while (!pending.IsReady(request))
            {
                if (host._readResults.Count == 0)
                    throw new InvalidOperationException("No read results are available.");
                var result = await host._readResults.Dequeue().ConfigureAwait(false);
                pending.Append(new QueuedByteRead(result.Content, result.Error is { } error
                    ? ByteReadResult.Failure(0, error, result.ReachedEoF)
                    : result.Content.IsEmpty ? ByteReadResult.EndOfFile
                    : ByteReadResult.Success(result.Content.Length, result.ReachedEoF)));
            }
            return pending.Borrow(request.MaximumBytes);
        }
    }

    private sealed class PendingRead
    {
        private QueuedByteRead _pending;
        private readonly DescriptorReadBufferOwner _owner;
        private byte[]? _joinedContent;
        private int _joinedEnd;
        public bool HasValue { get; private set; }
        public bool IsBorrowed { get; private set; }

        public PendingRead(IMemoryBudget budget)
        {
            _owner = new(Commit, budget);

            void Commit(int count)
            {
                IsBorrowed = false;
                if (count == _pending.Content.Length)
                {
                    _pending = default;
                    _joinedContent = null;
                    _joinedEnd = 0;
                    HasValue = false;
                    return;
                }
                var remainder = _pending.Content[count..];
                _pending = WithContent(remainder, _pending.Result);
            }
        }

        public bool IsReady(DescriptorReadRequest request) => HasValue
            && (_pending.Content.Length >= request.MinimumBytes || _pending.Result.ReachedEoF || _pending.Result.IsError);

        public void Append(QueuedByteRead read)
        {
            if (!HasValue || _pending.Content.IsEmpty)
            {
                _pending = read;
                HasValue = true;
                return;
            }
            if (read.Content.IsEmpty)
            {
                _pending = WithContent(_pending.Content, read.Result);
                return;
            }

            var length = checked(_pending.Content.Length + read.Content.Length);
            // Retained slices can outlive a borrow. Append to spare tail space or move the live prefix to fresh storage.
            if (_joinedContent is null || _joinedContent.Length - _joinedEnd < read.Content.Length)
            {
                _joinedContent = new byte[(int)Math.Min(Array.MaxLength, (long)length * 2)];
                _pending.Content.CopyTo(_joinedContent);
                _joinedEnd = _pending.Content.Length;
            }
            read.Content.CopyTo(_joinedContent.AsMemory(_joinedEnd));
            _joinedEnd += read.Content.Length;
            _pending = WithContent(_joinedContent.AsMemory(_joinedEnd - length, length), read.Result);
        }

        public DescriptorReadBuffer Borrow(int maxBytes)
        {
            var length = Math.Min(maxBytes, _pending.Content.Length);
            var final = length == _pending.Content.Length;
            var result = final ? _pending.Result : ByteReadResult.Success(length, reachedEoF: false);
            var buffer = _owner.Borrow(_pending.Content[..length], result, canRetain: true);
            IsBorrowed = true;
            return buffer;
        }

        private static QueuedByteRead WithContent(ReadOnlyMemory<byte> content, ByteReadResult result) =>
            new(content, result.Error is { } error
                ? ByteReadResult.Failure(content.Length, error, result.ReachedEoF)
                : ByteReadResult.Success(content.Length, result.ReachedEoF));
    }

    public void EnqueueCommandException(Exception exception)
    {
        _commandOutcomes.Enqueue(() => throw exception);
    }

    public void EnqueuePipeDescriptors(PipeDescriptors descriptors)
    {
        EnqueuePipeResult(PipeCreationResult.Created(descriptors));
    }

    public void EnqueuePipeResult(PipeCreationResult result) => EnqueuePipeTask(Task.FromResult(result));

    public void EnqueuePipeTask(Task<PipeCreationResult> completion) => _pipeDescriptors.Enqueue(completion);

    public void EnqueueAppendResult(DescriptorWriteResult result) => _appendResults.Enqueue(ValueTask.FromResult(result));

    public void EnqueueAppendTask(Task<DescriptorWriteResult> completion) => _appendResults.Enqueue(new(completion));

    public void EnqueueOpenFileDescriptor(int descriptor)
    {
        EnqueueFileOpenResult(FileOpenResult.Opened(new FileDescriptor(descriptor), readSize: null));
    }

    public void EnqueueFileOpenResult(FileOpenResult result) => EnqueueFileOpenTask(Task.FromResult(result));

    public void EnqueueFileOpenTask(Task<FileOpenResult> completion) => _fileOpenResults.Enqueue(completion);

    public void EnqueueCloseDescriptor() => EnqueueCloseCompletion(Task.FromResult<OperationError?>(null));

    public void EnqueueCloseDescriptorResult(OperationError error) =>
        EnqueueCloseCompletion(Task.FromResult<OperationError?>(error));

    public void EnqueueCloseDescriptorTask(Task closeTask)
    {
        EnqueueCloseCompletion(AwaitCloseAsync());

        async Task<OperationError?> AwaitCloseAsync()
        {
            await closeTask.ConfigureAwait(false);
            return null;
        }
    }

    public void EnqueueCloseDescriptorException(Exception exception) =>
        EnqueueCloseDescriptorTask(Task.FromException(exception));

    private void EnqueueCloseCompletion(Task<OperationError?> completion)
    {
        lock (_closeGate)
            _closeDescriptorResults.Enqueue(completion);
    }

    public void EnqueueReadResult(ReadResult result)
    {
        _readResults.Enqueue(Task.FromResult(result));
    }

    public void EnqueueReadTask(Task<ReadResult> result) =>
        _readResults.Enqueue(result);

    public void EnqueueByteReadResult(
        ReadOnlyMemory<byte> content,
        ByteReadResult result)
    {
        if (content.Length != result.BytesRead)
            throw new ArgumentException("The queued content must match the result byte count.", nameof(content));

        _byteReads.Enqueue(new QueuedByteRead(content, result));
    }

    public void EnqueueTerminalStatuses(bool[] results) => _terminalStatuses.Enqueue(results);

    private readonly record struct QueuedByteRead(
        ReadOnlyMemory<byte> Content,
        ByteReadResult Result);

    public readonly record struct RecordedAppend(
        FileDescriptor Descriptor,
        byte[] Content);
}
