using System.Collections.Concurrent;
using Lokad.Bash.Commands;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Benchmarks;

/// <summary>Synthetic byte host that retains captured file versions until the run ends.</summary>
internal sealed class BenchmarkHost : IBashHost, IAsyncDisposable
{
    private readonly IMemoryScope _memory;
    private readonly ConcurrentDictionary<int, BenchDescriptor> _handles = new();
    private readonly Dictionary<string, FileContent> _files = new(StringComparer.Ordinal);
    private readonly List<ReadOnlyMemory<byte>> _capturedVersions = [];
    private readonly Lock _fileGate = new();
    private readonly DigestOutput _stdout;
    private readonly DigestOutput _stderr;
    private int _nextDescriptor = 9;
    private long _writes, _reads, _pipes, _opens, _closes, _lookups;
    public IMemoryBudget MemoryBudget => _memory;
    public IShellTiming Timing { get; }
    public ShellExecutionContext? Execution => null;

    public BenchmarkHost(IMemoryBudget memory, ReadOnlyMemory<byte> input,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> files, Stream? stdout, Stream? stderr, IShellTiming? timing = null)
    {
        Timing = timing ?? new UntimedClock();
        _memory = memory.CreateScope();
        // Input and fixtures retain their caller's longer-lived admission.
        if (!_memory.TryReserve(16 * 1024, out _))
        {
            _memory.Dispose();
            throw new MemoryBudgetExceededException();
        }
        _stdout = new DigestOutput(stdout);
        _stderr = new DigestOutput(stderr);
        _handles[0] = new MemoryInput(input, _memory);
        _handles[1] = _stdout;
        _handles[2] = _stderr;
        foreach (var file in files) _files.Add("/" + file.Key, new FileContent(file.Value));
    }

    public ContentDigest Stdout => _stdout.Snapshot();
    public ContentDigest Stderr => _stderr.Snapshot();
    public HostCounts Counts => new(_writes, _reads, _pipes, _opens, _closes, _lookups);
    public IReadOnlyDictionary<string, ContentDigest> FileDigests
    {
        get
        {
            lock (_fileGate)
                return _files.ToDictionary(pair => pair.Key[1..], pair =>
                {
                    var content = pair.Value.Content;
                    return new ContentDigest(content.Length, Blob.Hash(content.Span));
                }, StringComparer.Ordinal);
        }
    }

    public ValueTask<DescriptorWriteResult> WriteAsync(FileDescriptor descriptor, ReadOnlyMemory<byte> content, CancellationToken token)
    {
        Interlocked.Increment(ref _writes);
        return _handles.TryGetValue(descriptor.Id, out var handle) ? handle.WriteAsync(content, token)
            : ValueTask.FromResult(DescriptorWriteResult.WriteFailure);
    }
    public ValueTask<DescriptorReadBuffer> ReadAsync(FileDescriptor descriptor, DescriptorReadRequest request, CancellationToken token)
    {
        Interlocked.Increment(ref _reads);
        return _handles.TryGetValue(descriptor.Id, out var handle) ? handle.ReadAsync(request, token)
            : ValueTask.FromResult(DescriptorReadBuffer.Failure(ByteReadResult.ReadFailure));
    }
    public async Task<OperationError?> CloseDescriptorAsync(FileDescriptor descriptor)
    {
        Interlocked.Increment(ref _closes);
        if (!_handles.TryGetValue(descriptor.Id, out var handle)) return null;
        try { return await handle.CloseAsync().ConfigureAwait(false); }
        finally { _handles.TryRemove(new KeyValuePair<int, BenchDescriptor>(descriptor.Id, handle)); }
    }
    public async Task<PipeCreationResult> CreatePipeAsync(CancellationToken lifetime, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _pipes);
        var pipe = new BoundedBytePipe(_memory, lifetime);
        PipeInput? input = null;
        FileDescriptor? read = null;
        try
        {
            input = new PipeInput(pipe, _memory);
            read = Add(input);
            var write = Add(new PipeOutput(pipe));
            return PipeCreationResult.Created(new PipeDescriptors(read.Value, write));
        }
        catch
        {
            if (read is { } acquired) await CloseDescriptorAsync(acquired).ConfigureAwait(false);
            else if (input != null) await input.CloseAsync().ConfigureAwait(false);
            else await pipe.CloseReaderAsync().ConfigureAwait(false);
            pipe.CloseWriter();
            throw;
        }
    }

    public Task<IReadOnlyList<FilePathResolutionResult>> ResolvePathsAsync(IReadOnlyList<FilePathLookup> paths,
        FilePathInfoRequest request, FileSnapshotRequest snapshots, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Add(ref _lookups, paths.Count);
        var results = new FilePathResolutionResult[paths.Count];
        lock (_fileGate)
        {
            for (var index = 0; index < paths.Count; index++)
            {
                var path = Resolve(paths[index]);
                var file = _files.GetValueOrDefault(path);
                var kind = file != null ? FilePathKind.File : path == "/" ? FilePathKind.Directory : FilePathKind.Missing;
                var info = request == FilePathInfoRequest.KindOnly || kind == FilePathKind.Missing
                    ? FilePathInfo.FromKind(kind) : new FilePathInfo(kind, new FileMetadata(file?.Content.Length ?? 0,
                        DateTimeOffset.UnixEpoch, FileAccessRights.Read | FileAccessRights.Write | FileAccessRights.Execute,
                        null, null, null, null, null));
                results[index] = FilePathResolutionResult.Success(info) with
                {
                    File = snapshots == FileSnapshotRequest.Capture
                        ? file != null ? FileSnapshotResult.Success(new Snapshot(this, file.Capture(_capturedVersions)))
                            : FileSnapshotResult.NotFile(kind)
                        : null
                };
            }
        }
        return Task.FromResult<IReadOnlyList<FilePathResolutionResult>>(results);
    }
    public Task<FileOpenResult> OpenReadAsync(FileSnapshot file, FileReadOpenMode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _opens);
        if (file is not Snapshot snapshot || !ReferenceEquals(snapshot.Owner, this))
            throw new ArgumentException("Snapshot belongs to another host.", nameof(file));
        return Task.FromResult(FileOpenResult.Opened(Add(new MemoryInput(snapshot.Content, _memory)), snapshot.Content.Length));
    }
    public Task<FileOpenResult> OpenWritableFileAsync(FilePathLookup lookup, WritableFileOpenMode mode,
        FileCreationMode creation, FileWriteRetention retention, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (mode is not (WritableFileOpenMode.WriteTruncate or WritableFileOpenMode.WriteAppend))
            throw new ArgumentOutOfRangeException(nameof(mode), "Benchmark files expose truncate and append only.");
        var path = Resolve(lookup);
        if (path == "/")
            return Task.FromResult(FileOpenResult.Failed(new OperationError("Is a directory\n") { Kind = OperationErrorKind.IsDirectory }));
        Interlocked.Increment(ref _opens);
        FileContent? file;
        lock (_fileGate)
        {
            file = _files.GetValueOrDefault(path);
            if (creation == FileCreationMode.CreateNew && file != null)
                return Task.FromResult(FileOpenResult.Failed(new OperationError("File exists\n") { Kind = OperationErrorKind.AlreadyExists }));
            if (creation == FileCreationMode.OpenExisting && file == null)
                return Task.FromResult(FileOpenResult.Failed(new OperationError("No such file or directory\n") { Kind = OperationErrorKind.NotFound }));
            if (file == null)
            {
                file = new FileContent(ReadOnlyMemory<byte>.Empty);
                _files.Add(path, file);
            }
            else if (mode == WritableFileOpenMode.WriteTruncate)
                file.Truncate();
        }
        return Task.FromResult(FileOpenResult.Opened(Add(new FileOutput(this, file, mode == WritableFileOpenMode.WriteAppend)), null));
    }

    private FileDescriptor Add(BenchDescriptor descriptor)
    {
        var id = Interlocked.Increment(ref _nextDescriptor);
        if (!_handles.TryAdd(id, descriptor)) throw new InvalidOperationException("Repeated descriptor.");
        return new FileDescriptor(id);
    }
    private static string Resolve(FilePathLookup lookup)
    {
        var (path, directories) = lookup.ResolveWithoutSymbolicLinks();
        if (directories.Any(directory => directory.ToString() != "/"))
            throw new InvalidOperationException("Benchmark fixtures are flat and have no symbolic links.");
        return path.ToString();
    }
    public Task<IReadOnlyList<CommandLookupResult>> ResolveCommandsAsync(IReadOnlyList<string> names, ShellPath directory,
        IReadOnlyList<EnvironmentVariable> environment, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<CommandLookupResult>>(names.Select(_ => (CommandLookupResult)new CommandLookupResult.Missing()).ToArray());
    public Task<CommandExecutionResult> RunCommandAsync(CommandInvocation command, CommandLaunchFailureReporting reporting, CancellationToken token) =>
        throw new InvalidOperationException("Workload unexpectedly invoked an external utility: " + command.CommandName);
    public Task<IReadOnlyList<bool>> GetTerminalStatusesAsync(IReadOnlyList<FileDescriptor> descriptors, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<bool>>(descriptors.Select(_ => false).ToArray());
    public Task<IReadOnlyList<DirectoryListingResult>> ListDirectoriesAsync(IReadOnlyList<FilePathLookup> paths,
        DirectoryMetadataRequest metadata, DirectorySnapshotRequest snapshots, DirectoryAccessPattern access, CancellationToken token) =>
        throw new InvalidOperationException("Pathname enumeration is outside the current benchmark host capabilities.");

    public async ValueTask DisposeAsync()
    {
        // Close both pipe ends concurrently so a pending producer cannot block reader retirement.
        await Task.WhenAll(_handles.Keys.Select(id => CloseDescriptorAsync(new FileDescriptor(id)))).ConfigureAwait(false);
        _stdout.Dispose(); _stderr.Dispose();
        _files.Clear(); _capturedVersions.Clear();
        _memory.Dispose();
    }

    private sealed class Snapshot(BenchmarkHost owner, ReadOnlyMemory<byte> bytes) : FileSnapshot(bytes.Length, true)
    {
        public BenchmarkHost Owner => owner;
        public ReadOnlyMemory<byte> Content => bytes;
        public override bool TryGetKnownMd5(Span<byte> destination) => false;
    }

    // The host serializes these operations with its file gate.
    private sealed class FileContent(ReadOnlyMemory<byte> content)
    {
        private byte[]? _writable;
        private IMemoryReservation? _reservation;

        public ReadOnlyMemory<byte> Content { get; private set; } = content;

        public ReadOnlyMemory<byte> Capture(List<ReadOnlyMemory<byte>> capturedVersions)
        {
            if (_writable != null)
            {
                capturedVersions.Add(Content);
                // The host scope keeps the charge for this backing through disposal.
                _writable = null;
                _reservation = null;
            }
            return Content;
        }

        public void Truncate()
        {
            Content = ReadOnlyMemory<byte>.Empty;
            _writable = null;
            _reservation?.Dispose();
            _reservation = null;
        }

        public int Write(int position, ReadOnlySpan<byte> bytes, IMemoryBudget memory)
        {
            var end = checked(position + bytes.Length);
            var length = Math.Max(Content.Length, end);
            if (bytes.IsEmpty && end <= Content.Length)
                return end;
            if (_writable is { } buffer && length <= buffer.Length)
            {
                bytes.CopyTo(buffer.AsSpan(position));
                Content = buffer.AsMemory(0, length);
                return end;
            }

            var capacity = (int)Math.Max(length, Math.Min(Array.MaxLength, 2L * (_writable?.Length ?? 0)));
            if (!memory.TryReserve(64L + capacity, out var reservation))
            {
                if (capacity == length)
                    throw new MemoryBudgetExceededException();
                capacity = length;
                reservation = memory.Reserve(64L + capacity);
            }

            byte[] replacement;
            try
            {
                replacement = new byte[capacity];
                Content.Span.CopyTo(replacement);
                bytes.CopyTo(replacement.AsSpan(position));
            }
            catch
            {
                reservation.Dispose();
                throw;
            }

            var previous = _reservation;
            Content = replacement.AsMemory(0, length);
            _writable = replacement;
            _reservation = reservation;
            previous?.Dispose();
            return end;
        }
    }

    private sealed class FileOutput(BenchmarkHost owner, FileContent file, bool append) : BenchDescriptor
    {
        private int _position;
        protected override ValueTask<DescriptorWriteResult> WriteCoreAsync(ReadOnlyMemory<byte> content, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (owner._fileGate)
                _position = file.Write(append ? file.Content.Length : _position, content.Span, owner._memory);
            return ValueTask.FromResult(DescriptorWriteResult.Open);
        }
    }
    private sealed class UntimedClock : IShellTiming, IDisposable
    {
        public IDisposable BeginEvaluation() => this;
        public ShellTimingSnapshot Read() => throw new InvalidOperationException("Shell time is excluded; harness clocks measure the declared boundary.");
        public void Dispose() { }
    }
}

internal sealed record HostCounts(long Writes, long Reads, long Pipes, long Opens, long Closes, long PathLookups);
