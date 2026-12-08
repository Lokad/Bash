using System.Collections.Concurrent;
using System.Text.Json.Serialization;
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
    private Dictionary<string, ReadablePipeInput>? _readablePaths;
    private readonly DigestOutput _stdout;
    private readonly DigestOutput _stderr;
    private readonly BenchmarkFixture? _fixture;
    private readonly Dictionary<string, DirectoryListingResult>? _listings;
    private static readonly CommandLookupResult FoundFixture = new CommandLookupResult.Found(BenchmarkFixture.CommandName);
    private static readonly CommandExecutionResult FixtureCompleted = new CommandExecutionResult.Completed(0);
    private int _nextDescriptor = 9;
    private long _writes, _reads, _pipes, _opens, _closes, _lookups, _listingsRead, _commands, _blockedPipeWrites;
    public IMemoryBudget MemoryBudget => _memory;
    public IShellTiming Timing { get; }
    public ShellExecutionContext? Execution => null;

    public BenchmarkHost(IMemoryBudget memory, ReadOnlyMemory<byte> input,
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> files, Stream? stdout, Stream? stderr, IShellTiming? timing = null,
        BenchmarkFixture? fixture = null, (int Stdout, int Stderr)? boundedOutput = null)
    {
        Timing = timing ?? new UntimedClock();
        _memory = memory.CreateScope();
        // Input and file bytes retain their caller's longer-lived admission.
        var fixtureBytes = fixture is { Kind: BenchmarkFixtureKind.DirectoryTree } tree ? 256L * tree.Size : 0;
        if (!_memory.TryReserve(16 * 1024L + fixtureBytes + (boundedOutput is { } output ? (long)output.Stdout + output.Stderr : 0), out _))
        {
            _memory.Dispose();
            throw new MemoryBudgetExceededException();
        }
        _fixture = fixture;
        _listings = fixture is { Kind: BenchmarkFixtureKind.DirectoryTree } directories ? BuildListings(directories.Size) : null;
        _stdout = new DigestOutput(stdout, boundedOutput?.Stdout);
        _stderr = new DigestOutput(stderr, boundedOutput?.Stderr);
        _handles[0] = new MemoryInput(input, _memory);
        _handles[1] = _stdout;
        _handles[2] = _stderr;
        foreach (var file in files) _files.Add("/" + file.Key, new FileContent(file.Value));
    }

    public ContentDigest Stdout => _stdout.Snapshot();
    public ContentDigest Stderr => _stderr.Snapshot();
    public HostCounts Counts => new(_writes, _reads, _pipes, _opens, _closes, _lookups)
    { DirectoryListings = _listingsRead, CommandLaunches = _commands, BlockedPipeWrites = _blockedPipeWrites };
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
        if (handle is ReadablePipeInput reader)
        {
            lock (_fileGate)
            {
                if (!_handles.TryRemove(descriptor.Id, out _)) return null;
                if (descriptor == reader.OriginalReader && reader.Path is { } path)
                    _readablePaths?.Remove(path.Path);
                if (--reader.Handles != 0) return null;
            }
            return await reader.CloseAsync().ConfigureAwait(false);
        }
        try { return await handle.CloseAsync().ConfigureAwait(false); }
        finally { _handles.TryRemove(new KeyValuePair<int, BenchDescriptor>(descriptor.Id, handle)); }
    }

    public async Task<PipeCreationResult> CreatePipeAsync(CancellationToken lifetime, CancellationToken token) =>
        PipeCreationResult.Created((await AllocatePipeAsync(lifetime, token, publishPath: false).ConfigureAwait(false)).Pipe);

    public async Task<ReadablePipeCreationResult> CreateReadablePipeAsync(CancellationToken lifetimeToken, CancellationToken cancellationToken)
    {
        var (pipe, path) = await AllocatePipeAsync(lifetimeToken, cancellationToken, publishPath: true).ConfigureAwait(false);
        return ReadablePipeCreationResult.Created(pipe, path ?? throw new InvalidOperationException("The pipe path was not published."));
    }

    public ValueTask<FileOpenResult?> TryOpenReadablePipeAsync(FilePathLookup path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var paths = Volatile.Read(ref _readablePaths);
        if (paths == null)
            return default;
        lock (_fileGate)
        {
            if (!paths.TryGetValue(path.Path, out var reader))
                return default;
            var handle = Add(reader);
            reader.Handles++;
            Interlocked.Increment(ref _opens);
            return ValueTask.FromResult<FileOpenResult?>(FileOpenResult.Opened(handle, readSize: null));
        }
    }

    private async ValueTask<(PipeDescriptors Pipe, ShellPath? Path)> AllocatePipeAsync(
        CancellationToken lifetime, CancellationToken token, bool publishPath)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _pipes);
        var pipe = new BoundedBytePipe(_memory, lifetime, _fixture?.Kind == BenchmarkFixtureKind.BackpressuredPipe
            ? () => Interlocked.Increment(ref _blockedPipeWrites) : null);
        PipeInput? input = null;
        FileDescriptor? read = null, write = null;
        try
        {
            input = publishPath ? new ReadablePipeInput(pipe, _memory) : new PipeInput(pipe, _memory);
            read = Add(input);
            write = Add(new PipeOutput(pipe));
            if (input is ReadablePipeInput reader)
            {
                lock (_fileGate)
                {
                    var name = "/.lokad-process-input-" + read.Value.Id;
                    while (_files.ContainsKey(name) || _listings?.ContainsKey(name) == true)
                        name += "-";
                    reader.Path = new ShellPath(name);
                    reader.OriginalReader = read.Value;
                    (_readablePaths ??= new(StringComparer.Ordinal)).Add(name, reader);
                }
            }
            return (new PipeDescriptors(read.Value, write.Value), (input as ReadablePipeInput)?.Path);
        }
        catch
        {
            try
            {
                if (read is { } acquired) await CloseDescriptorAsync(acquired).ConfigureAwait(false);
                else if (input != null) await input.CloseAsync().ConfigureAwait(false);
                else await pipe.RetireReaderAsync().ConfigureAwait(false);
            }
            finally
            {
                if (write is { } acquired) await CloseDescriptorAsync(acquired).ConfigureAwait(false);
                else pipe.CloseWriter();
            }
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
                var kind = file != null ? FilePathKind.File
                    : path == "/" || _listings?.ContainsKey(path) == true ? FilePathKind.Directory : FilePathKind.Missing;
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
            if (_readablePaths?.ContainsKey(path) == true)
                return Task.FromResult(FileOpenResult.Failed(new OperationError("Cannot write to a readable pipe path\n")));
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

    internal FileDescriptor Add(BenchDescriptor descriptor)
    {
        var id = Interlocked.Increment(ref _nextDescriptor);
        if (!_handles.TryAdd(id, descriptor)) throw new InvalidOperationException("Repeated descriptor.");
        return new FileDescriptor(id);
    }
    private string Resolve(FilePathLookup lookup)
    {
        var (path, directories) = lookup.ResolveWithoutSymbolicLinks();
        if (_listings == null && directories.Any(directory => directory.ToString() != "/"))
            throw new InvalidOperationException("Benchmark fixtures are flat and have no symbolic links.");
        return path.ToString();
    }
    public Task<IReadOnlyList<CommandLookupResult>> ResolveCommandsAsync(IReadOnlyList<string> names, ShellPath directory,
        IReadOnlyList<EnvironmentVariable> environment, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<CommandLookupResult>>(names.Select(name =>
            _fixture?.Kind == BenchmarkFixtureKind.CommandDispatch && name == BenchmarkFixture.CommandName
                ? FoundFixture : new CommandLookupResult.Missing()).ToArray());
    }

    public Task<CommandExecutionResult> RunCommandAsync(CommandInvocation command, CommandLaunchFailureReporting reporting, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_fixture is not { Kind: BenchmarkFixtureKind.CommandDispatch } fixture || command.CommandName != BenchmarkFixture.CommandName)
            throw new InvalidOperationException("Workload unexpectedly invoked an external utility: " + command.CommandName);
        if (command.Arguments is not [var first, var second] || !first.Bytes.Span.SequenceEqual("alpha beta"u8)
            || !second.Bytes.Span.SequenceEqual("tail"u8) || command.Environment.Count < fixture.Size)
            throw new InvalidDataException("Synthetic command received unexpected arguments or export bindings.");
        Interlocked.Increment(ref _commands);
        return Task.FromResult(FixtureCompleted);
    }
    public Task<IReadOnlyList<bool>> GetTerminalStatusesAsync(IReadOnlyList<FileDescriptor> descriptors, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<bool>>(descriptors.Select(_ => false).ToArray());
    public Task<IReadOnlyList<DirectoryListingResult>> ListDirectoriesAsync(IReadOnlyList<FilePathLookup> paths,
        DirectoryMetadataRequest metadata, DirectorySnapshotRequest snapshots, DirectoryAccessPattern access, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var listings = _listings ?? throw new InvalidOperationException("The workload has no directory fixture.");
        var results = new DirectoryListingResult[paths.Count];
        for (var index = 0; index < results.Length; index++)
            results[index] = listings.TryGetValue(Resolve(paths[index]), out var listing)
                ? listing : DirectoryListingResult.Failure(new OperationError("No such file or directory\n"));
        Interlocked.Add(ref _listingsRead, paths.Count);
        return Task.FromResult<IReadOnlyList<DirectoryListingResult>>(results);
    }

    private static Dictionary<string, DirectoryListingResult> BuildListings(int width)
    {
        var result = new Dictionary<string, DirectoryListingResult>(width + 2, StringComparer.Ordinal)
        {
            ["/"] = DirectoryListingResult.Success([new("tree", FilePathKind.Directory)])
        };
        var children = new DirectoryEntry[width];
        var files = DirectoryListingResult.Success([new("z.txt", FilePathKind.File), new("ignored.bin", FilePathKind.File),
            new("a.txt", FilePathKind.File)]);
        for (var index = 0; index < width; index++)
        {
            var name = BenchmarkFixture.DirectoryName(index);
            children[width - index - 1] = new DirectoryEntry(name, FilePathKind.Directory);
            result.Add("/tree/" + name, files);
        }
        result.Add("/tree", DirectoryListingResult.Success(children));
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        // Close both pipe ends concurrently so a pending producer cannot block reader retirement.
        try
        {
            await Task.WhenAll(_handles.Keys.Select(id => CloseDescriptorAsync(new FileDescriptor(id)))).ConfigureAwait(false);
        }
        finally
        {
            _stdout.Dispose();
            _stderr.Dispose();
            _files.Clear();
            _capturedVersions.Clear();
            _memory.Dispose();
        }
    }

    // The host's file gate protects path publication and ownership of the shared read endpoint.
    private sealed class ReadablePipeInput(BoundedBytePipe pipe, IMemoryBudget memory) : PipeInput(pipe, memory)
    {
        public FileDescriptor OriginalReader { get; set; }
        public ShellPath? Path { get; set; }
        public int Handles { get; set; } = 1;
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
            var reservation = memory.Reserve(64L + capacity);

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

internal sealed record HostCounts(long Writes, long Reads, long Pipes, long Opens, long Closes, long PathLookups)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long DirectoryListings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long CommandLaunches { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long BlockedPipeWrites { get; init; }
}
