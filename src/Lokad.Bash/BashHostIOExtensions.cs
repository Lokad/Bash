using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Exceptions;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Tree;
namespace Lokad.Bash;

/// <summary> Extension helpers specific to <see cref="IBashHost"/>. </summary>
/// <remarks>
/// Whole-descriptor and whole-file reads that return bytes or text charge the result to the destination budget.
/// Overloads without a destination budget use <see cref="IBashHost.MemoryBudget"/> for these reads.
/// For a result with a bounded lifetime, supply a caller-owned <see cref="IMemoryScope"/> and dispose it
/// after every consumer finishes with the result.
/// </remarks>
public static class BashHostIOExtensions
{
    /// <summary>
    /// Writes UTF-8 text followed by LF, replacing invalid UTF-16 with the replacement character.
    /// </summary>
    /// <param name="host">The shell host.</param>
    /// <param name="descriptor">The descriptor to write to.</param>
    /// <param name="line">The line of text to write.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The write result, preserving downstream closure separately from failure.</returns>
    /// <exception cref="MemoryBudgetExceededException">The host budget refused the encoded buffer.</exception>
    public static async ValueTask<DescriptorWriteResult> WriteLineAsync(
        this IBashHost host,
        FileDescriptor descriptor,
        string line,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(line);
        return await WriteTextAsync(host, descriptor, line.AsSpan(), Encoding.UTF8, appendLf: true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Inspects one preserved lookup with explicit information detail and final-link policy.</summary>
    /// <exception cref="ShellPathInfoException">The host reported an expected lookup failure.</exception>
    public static async Task<FilePathInfo> GetPathInfoAsync(
        this IBashHost host, FilePathLookup path, FilePathInfoRequest request, CancellationToken cancellationToken)
    {
        var results = await host.ResolvePathsAsync([path], request, FileSnapshotRequest.None, cancellationToken).ConfigureAwait(false);
        var result = HostResults.Single(results, "path lookup");
        if (result.Error is { } error)
            throw new ShellPathInfoException(path, error);
        return result.Info;
    }

    /// <summary>Gets existence and kind without requesting metadata or reading file contents.</summary>
    /// <exception cref="ShellPathInfoException">The host reported an expected lookup failure.</exception>
    public static async Task<FilePathKind> GetPathKindAsync(
        this IBashHost host, FilePathLookup path, CancellationToken cancellationToken) =>
        (await host.GetPathInfoAsync(path,
            FilePathInfoRequest.KindOnly, cancellationToken).ConfigureAwait(false)).Kind;

    /// <summary>Lists one directory without requesting metadata, snapshots or recursive read-ahead.</summary>
    public static Task<DirectoryListingResult> ListDirectoryAsync(
        this IBashHost host, FilePathLookup path, CancellationToken cancellationToken) =>
        host.ListDirectoryAsync(path, scope: null, cancellationToken);

    internal static Task<DirectoryListingResult> ListDirectoryAsync(
        this IBashHost host, FilePathLookup path, ICommandFileLookupScope? scope, CancellationToken cancellationToken) =>
        ListDirectoryAsync(host, path, DirectoryMetadataRequest.None, DirectorySnapshotRequest.None,
            DirectoryAccessPattern.SingleDirectory, scope, cancellationToken);

    /// <summary>Lists one directory with explicit metadata, snapshot and read-ahead requests.</summary>
    public static Task<DirectoryListingResult> ListDirectoryAsync(
        this IBashHost host, FilePathLookup path, DirectoryMetadataRequest metadata, DirectorySnapshotRequest snapshots,
        DirectoryAccessPattern accessPattern, CancellationToken cancellationToken) =>
        ListDirectoryAsync(host, path, metadata, snapshots, accessPattern, scope: null, cancellationToken);

    private static async Task<DirectoryListingResult> ListDirectoryAsync(
        IBashHost host, FilePathLookup path, DirectoryMetadataRequest metadata, DirectorySnapshotRequest snapshots,
        DirectoryAccessPattern accessPattern, ICommandFileLookupScope? scope, CancellationToken cancellationToken)
    {
        var paths = new[] { path };
        var results = scope != null
            ? scope.ListDirectoriesAsync(paths, metadata, snapshots, accessPattern, cancellationToken)
            : host.ListDirectoriesAsync(paths, metadata, snapshots, accessPattern, cancellationToken);
        return HostResults.Single(await results.ConfigureAwait(false), "directory listing");
    }

    /// <summary>Captures one content version and retains its path information through the host's batched operation.</summary>
    public static Task<FilePathResolutionResult> ResolveFileAsync(
        this IBashHost host, FilePathLookup path, CancellationToken cancellationToken) =>
        ResolveFileAsync(host, path, scope: null, cancellationToken);

    private static async Task<FilePathResolutionResult> ResolveFileAsync(
        IBashHost host, FilePathLookup path, ICommandFileLookupScope? scope, CancellationToken cancellationToken)
    {
        var paths = new[] { path };
        var results = scope != null
            ? scope.ResolvePathsAsync(paths, FilePathInfoRequest.KindOnly, FileSnapshotRequest.Capture, cancellationToken)
            : host.ResolvePathsAsync(paths, FilePathInfoRequest.KindOnly, FileSnapshotRequest.Capture, cancellationToken);
        var result = HostResults.Single(await results.ConfigureAwait(false), "path lookup");
        if (result.File == null)
            throw new InvalidOperationException("The host did not return the requested snapshot result.");
        return result;
    }

    /// <summary>Opens an owned reader for a live pipe path or the current file version.</summary>
    /// <remarks>
    /// Live pipe paths come from <see cref="IReadablePipeHost"/>. File retrieval may be deferred
    /// until the first read. Callers scheduling file retrieval separately
    /// can prepare snapshots themselves and open them with FileReadOpenMode.Immediate.
    /// The caller closes every successful descriptor through CloseDescriptorAsync.
    /// </remarks>
    public static Task<FileOpenResult> OpenFileAsync(
        this IBashHost host, FilePathLookup path, CancellationToken cancellationToken) =>
        host.OpenFileAsync(path, captured: null, cancellationToken);

    /// <summary>Opens a discovery result, resolving the path only when no result was supplied.</summary>
    /// <remarks>Capture and open failures are reported without retrying the path against a different version.</remarks>
    public static Task<FileOpenResult> OpenFileAsync(
        this IBashHost host, FilePathLookup path, FileSnapshotResult? captured, CancellationToken cancellationToken) =>
        host.OpenFileAsync(path, captured, scope: null, cancellationToken);

    internal static async Task<FileOpenResult> OpenFileAsync(
        this IBashHost host, FilePathLookup path, FileSnapshotResult? captured, ICommandFileLookupScope? scope,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (captured == null && host is IReadablePipeHost pipes
                && await pipes.TryOpenReadablePipeAsync(path, cancellationToken).ConfigureAwait(false) is { } pipe)
                return pipe;
            captured ??= (await ResolveFileAsync(host, path, scope, cancellationToken).ConfigureAwait(false)).File;
            cancellationToken.ThrowIfCancellationRequested();
            return captured?.Snapshot is { } snapshot
                ? await host.OpenReadAsync(snapshot, FileReadOpenMode.Deferred, cancellationToken).ConfigureAwait(false)
                : FileOpenResult.Failed(captured?.Error ?? new OperationError("Cannot open file\n"));
        }
        catch (Exception exception) when (exception is PermissionDeniedException or MissingPathException or IOException)
        {
            return FileOpenResult.Failed(OperationError.FromException(exception));
        }
    }

    /// <summary>Reads complete raw input through bounded byte requests, never through line batches.</summary>
    /// <remarks>
    /// Borrows the descriptor without closing it. Only successful EOF publishes bytes; failures,
    /// cancellation and size rejection discard partial output. A full buffer needs at most one
    /// additional byte to distinguish EOF from excess input, consuming at most one byte beyond the limit.
    /// The host must honor the supplied buffer. Cancellation, thrown I/O failures and accounting exceptions propagate.
    /// </remarks>
    /// <param name="host">The descriptor owner.</param>
    /// <param name="descriptor">The borrowed input descriptor.</param>
    /// <param name="maximumBytes">
    /// The largest accepted input, below the CLR array length limit; scratch storage is separate.
    /// </param>
    /// <param name="chargeRead">
    /// Accounts for each nonfailed read before accumulation, including zero-byte EOF and the overflow probe;
    /// may reject further work by throwing.
    /// </param>
    /// <param name="destinationBudget">A caller-owned scope that stays alive through consumption of the completed bytes.</param>
    /// <param name="cancellationToken">Cancellation for every read and publication of the completed result.</param>
    /// <returns>Complete bytes after EOF, the original descriptor failure, or a size rejection without partial output.</returns>
    public static ValueTask<BoundedReadResult> TryReadAllBytesAsync(
        this IBashHost host,
        FileDescriptor descriptor,
        int maximumBytes,
        Action<int> chargeRead,
        IMemoryBudget destinationBudget,
        CancellationToken cancellationToken) =>
        ReadAllBytesCoreAsync(host, descriptor, maximumBytes, chargeRead, destinationBudget, cancellationToken);

    internal static ValueTask<BoundedReadResult> TryReadAllBytesAsync(
        this IBashHost host,
        FileDescriptor descriptor,
        int maximumBytes,
        IMemoryBudget destinationBudget,
        CancellationToken cancellationToken) =>
        ReadAllBytesCoreAsync(host, descriptor, maximumBytes, chargeRead: null, destinationBudget, cancellationToken);

    private static async ValueTask<BoundedReadResult> ReadAllBytesCoreAsync(
        IBashHost host,
        FileDescriptor descriptor,
        int maximumBytes,
        Action<int>? chargeRead,
        IMemoryBudget destinationBudget,
        CancellationToken cancellationToken)
    {
        const int ReadBufferBytes = 8192;
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumBytes is < 0 or >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));

        IMemoryReservation? scratch = destinationBudget.Reserve(Math.Min(ReadBufferBytes, maximumBytes + 1));
        ByteMemoryBuilder? output = null;
        try
        {
            var buffer = new byte[(int)scratch.Bytes];
            var buffered = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = maximumBytes - (output?.Length ?? 0) - buffered;
                var length = Math.Min(buffer.Length - buffered, remaining + 1);
                var read = await host.ReadBytesAsync(descriptor, buffer.AsMemory(buffered, length), cancellationToken)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (read.IsError)
                    return new BoundedReadResult.Failed(read);

                chargeRead?.Invoke(read.BytesRead);
                cancellationToken.ThrowIfCancellationRequested();
                if (read.BytesRead > remaining)
                    return new BoundedReadResult.TooLarge();
                // Coalesce partial reads in the admitted scratch before allocating or growing the result.
                buffered += read.BytesRead;
                if (read.ReachedEoF && output == null && buffered == buffer.Length)
                {
                    // This buffer now belongs to the result. Its admission stays with the destination owner.
                    cancellationToken.ThrowIfCancellationRequested();
                    var completed = new BoundedReadResult.Complete(buffer);
                    scratch = null;
                    return completed;
                }
                if (buffered != 0 && (buffered == buffer.Length || read.ReachedEoF))
                {
                    output ??= new ByteMemoryBuilder(buffered, destinationBudget);
                    output.Append(buffer.AsSpan(0, buffered), exactCapacity: read.ReachedEoF);
                    buffered = 0;
                }
                if (read.ReachedEoF)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return new BoundedReadResult.Complete(output?.DetachSnapshot() ?? ReadOnlyMemory<byte>.Empty);
                }
            }
        }
        finally
        {
            output?.Dispose();
            scratch?.Dispose();
        }
    }

    /// <summary>
    /// Closes an owned descriptor and awaits terminal cleanup.
    /// </summary>
    /// <remarks>Runs without cancellation. The caller retains ownership tracking and any earlier failure.</remarks>
    /// <param name="host">The host that owns the handle.</param>
    /// <param name="descriptor">An owned handle to close, never a borrowed handle.</param>
    /// <param name="operationFailed">True when the caller already has a failed status or exception; suppresses cleanup failures.</param>
    /// <returns>The expected cleanup failure, unless an earlier failure takes precedence.</returns>
    public static async Task<OperationError?> CloseOwnedDescriptorAsync(
        this IBashHost host,
        FileDescriptor descriptor,
        bool operationFailed)
    {
        var result = await ShellDescriptorCleanup.TryCloseOwnedAsync(host, descriptor).ConfigureAwait(false);
        if (operationFailed)
            return null;
        result.Exception?.Throw();
        return result.Error;
    }

    /// <summary>Copies a bounded byte read into caller-owned storage.</summary>
    public static ValueTask<ByteReadResult> ReadBytesAsync(this IBashHost host,
        FileDescriptor descriptor, Memory<byte> buffer, CancellationToken cancellationToken) =>
        DescriptorReader.CopyAsync((host, descriptor),
            static (state, request, token) => state.host.ReadAsync(state.descriptor, request, token), buffer, cancellationToken);

    /// <summary>Frames retained LF-delimited batches above the host's byte-read contract.</summary>
    public static ValueTask<ReadResult> ReadLinesAsync(this IBashHost host,
        FileDescriptor descriptor, int limit, CancellationToken cancellationToken) =>
        ReadLinesAsync(host, descriptor, limit, destinationBudget: null, retainImmutable: false, cancellationToken);

    /// <summary>Copies LF-delimited batches into the supplied owner, including their line offsets.
    /// All consumers of the returned bytes must finish before that owner is disposed.</summary>
    public static ValueTask<ReadResult> ReadLinesAsync(this IBashHost host,
        FileDescriptor descriptor, int limit, IMemoryBudget destinationBudget, CancellationToken cancellationToken) =>
        ReadLinesAsync(host, descriptor, limit, destinationBudget, retainImmutable: false, cancellationToken);

    internal static ValueTask<ReadResult> ReadLinesAsync(this IBashHost host, FileDescriptor descriptor, int limit,
        IMemoryBudget? destinationBudget, bool retainImmutable, CancellationToken cancellationToken) =>
        DescriptorReader.ReadLinesAsync((host, descriptor),
            static (state, request, token) => state.host.ReadAsync(state.descriptor, request, token),
            limit, destinationBudget, retainImmutable, cancellationToken);

    /// <summary>
    /// Reads a single line from a descriptor, preserving the previous single-line behavior.
    /// </summary>
    public static ValueTask<ReadResult> ReadLineAsync(
        this IBashHost host,
        FileDescriptor fileDescriptor,
        CancellationToken cancellationToken) =>
        host.ReadLinesAsync(fileDescriptor, 1, cancellationToken);

    /// <summary>Writes UTF-8 text to a descriptor with strict encoding.</summary>
    /// <exception cref="MemoryBudgetExceededException">The host budget refused the encoded buffer.</exception>
    public static ValueTask<DescriptorWriteResult> WriteAsync(
        this IBashHost host,
        FileDescriptor fileDescriptor,
        string content,
        CancellationToken cancellationToken) =>
        WriteTextAsync(host, fileDescriptor, content.AsSpan(), Utf8Text.StrictUtf8, appendLf: false, cancellationToken);

    private static ValueTask<DescriptorWriteResult> WriteTextAsync(IBashHost host, FileDescriptor descriptor,
        ReadOnlySpan<char> text, Encoding encoding, bool appendLf, CancellationToken cancellationToken)
    {
        var length = (long)encoding.GetByteCount(text) + (appendLf ? 1 : 0);
        if (length > ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();

        // Short records, including pre-evaluation refusal diagnostics, use headroom.
        var reservation = length > ByteMemoryBuilder.DefaultCapacity ? host.MemoryBudget.Reserve(length) : null;
        try
        {
            var bytes = length == 0 ? Array.Empty<byte>() : new byte[(int)length];
            encoding.GetBytes(text, bytes);
            if (appendLf)
                bytes[^1] = (byte)'\n';
            var write = host.WriteAsync(descriptor, bytes, cancellationToken);
            return reservation is null ? write : CompleteWriteAsync(write, reservation);
        }
        catch
        {
            reservation?.Dispose();
            throw;
        }

        static async ValueTask<DescriptorWriteResult> CompleteWriteAsync(ValueTask<DescriptorWriteResult> write,
            IMemoryReservation reservation)
        {
            using var memory = reservation;
            return await write.ConfigureAwait(false);
        }
    }

    /// <summary>Reads the remaining descriptor bytes using the shared memory allowance.</summary>
    /// <remarks>
    /// The caller retains descriptor ownership. Failures discard partial output.
    /// Completed bytes stay charged to <see cref="IBashHost.MemoryBudget"/> for the lifetime of its owning scope.
    /// To refund each result after consumption, pass a caller-owned scope to
    /// <see cref="ReadToEndAsync(IBashHost, FileDescriptor, IMemoryBudget, CancellationToken)"/>.
    /// </remarks>
    public static ValueTask<ReadOnlyMemory<byte>> ReadToEndAsync(
        this IBashHost host,
        FileDescriptor descriptor,
        CancellationToken cancellationToken) =>
        host.ReadToEndAsync(descriptor, host.MemoryBudget, cancellationToken);

    /// <summary>Reads remaining bytes into the supplied owner; consumers must finish before it is disposed.</summary>
    public static async ValueTask<ReadOnlyMemory<byte>> ReadToEndAsync(
        this IBashHost host,
        FileDescriptor descriptor,
        IMemoryBudget destinationBudget,
        CancellationToken cancellationToken)
    {
        var result = await host.TryReadAllBytesAsync(descriptor,
            ByteMemoryBuilder.MaxMemoryBuilderBytes - 1, destinationBudget, cancellationToken).ConfigureAwait(false);
        return result.GetContentOrThrow();
    }

    /// <summary>
    /// Reads the full text contents of a file from the host.
    /// Throws when the file cannot be opened.
    /// </summary>
    /// <remarks>
    /// Decodes UTF-8 with replacement fallback. The returned text stays charged to
    /// <see cref="IBashHost.MemoryBudget"/> for the lifetime of its owning scope.
    /// To refund each result after consumption, pass a caller-owned scope to
    /// <see cref="ReadFileAsync(IBashHost, FilePathLookup, IMemoryBudget, CancellationToken)"/>.
    /// </remarks>
    public static Task<string> ReadFileAsync(
        this IBashHost host,
        FilePathLookup path,
        CancellationToken cancel) =>
        host.ReadFileAsync(path, host.MemoryBudget, cancel);

    /// <summary>Reads decoded text into the supplied owner; consumers must finish before it is disposed.</summary>
    public static async Task<string> ReadFileAsync(
        this IBashHost host,
        FilePathLookup path,
        IMemoryBudget destinationBudget,
        CancellationToken cancel)
    {
        var result = await host.TryReadFileAsync(path, destinationBudget, cancel).ConfigureAwait(false);
        return RequireTextFileContent(result, path);
    }

    /// <summary>Reads a captured resolution using the host's memory allowance.</summary>
    /// <remarks>
    /// The returned text stays charged to <see cref="IBashHost.MemoryBudget"/> for the lifetime of its owning scope.
    /// For an independently refundable result, pass a caller-owned scope to
    /// <see cref="ReadFileAsync(IBashHost, FilePathLookup, FilePathResolutionResult, IMemoryBudget, CancellationToken)"/>.
    /// </remarks>
    public static Task<string> ReadFileAsync(
        this IBashHost host, FilePathLookup path, FilePathResolutionResult resolved, CancellationToken cancel) =>
        host.ReadFileAsync(path, resolved, host.MemoryBudget, cancel);

    /// <summary>Reads a captured version into the supplied owner, without resolving its path again.</summary>
    public static async Task<string> ReadFileAsync(
        this IBashHost host, FilePathLookup path, FilePathResolutionResult resolved,
        IMemoryBudget destinationBudget, CancellationToken cancel)
    {
        var result = await host.TryReadFileAsync(path, resolved, destinationBudget, cancel).ConfigureAwait(false);
        return RequireTextFileContent(result, path);
    }

    private static string RequireTextFileContent(TextFileReadResult result, FilePathLookup path)
    {
        result.ThrowIfReadFailed();
        return result.Content ?? throw new ArgumentException($"Cannot open file '{path.Path}'", nameof(path));
    }

    /// <summary>Reads a complete text file, returning null only for a known absent or non-file path.</summary>
    /// <remarks>
    /// Open, read, size, cancellation and cleanup failures propagate.
    /// The returned text stays charged to <see cref="IBashHost.MemoryBudget"/> for the lifetime of its owning scope.
    /// For optional reads with a caller-owned result scope, use
    /// <see cref="TryReadFileAsync(IBashHost, FilePathLookup, IMemoryBudget, CancellationToken)"/> and inspect
    /// <see cref="TextFileReadResult.Outcome"/> to distinguish <see cref="TextFileReadOutcome.NotFile"/> from failure.
    /// </remarks>
    public static async Task<string?> ReadFileIfExistsAsync(
        this IBashHost host,
        FilePathLookup path,
        CancellationToken cancel)
    {
        var result = await host.TryReadFileAsync(path, cancel).ConfigureAwait(false);
        result.ThrowIfReadFailed();
        if (result.Outcome == TextFileReadOutcome.OpenFailed)
            throw new IOException(result.Error?.Message);
        return result.Content;
    }

    /// <summary>Reads a complete text file without throwing for returned open/descriptor failures or size rejection.</summary>
    /// <remarks>
    /// Decodes UTF-8 with replacement fallback. Partial text is discarded.
    /// Completed text stays charged to <see cref="IBashHost.MemoryBudget"/> for the lifetime of its owning scope.
    /// To refund each result after consumption, pass a caller-owned scope to
    /// <see cref="TryReadFileAsync(IBashHost, FilePathLookup, IMemoryBudget, CancellationToken)"/>.
    /// Provider exceptions and cancellation propagate.
    /// Cleanup failures propagate only when there is no earlier read or size failure.
    /// Descriptor cleanup runs to completion without cancellation after the read settles.
    /// </remarks>
    public static Task<TextFileReadResult> TryReadFileAsync(
        this IBashHost host,
        FilePathLookup path,
        CancellationToken cancel) =>
        host.TryReadFileAsync(path, host.MemoryBudget, cancel);

    /// <summary>Reads decoded text under an explicit owner, preserving read and cleanup failures.</summary>
    /// <remarks>Keep the destination scope alive until all consumers of the returned text finish.</remarks>
    public static async Task<TextFileReadResult> TryReadFileAsync(
        this IBashHost host,
        FilePathLookup path,
        IMemoryBudget destinationBudget,
        CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var resolved = await host.ResolveFileAsync(path, cancel).ConfigureAwait(false);
        return await host.TryReadFileAsync(path, resolved, destinationBudget, cancel).ConfigureAwait(false);
    }

    /// <summary>Reads a captured resolution without retrying its path, with the same limits and cleanup as the path overload.</summary>
    /// <remarks>
    /// Completed text stays charged to <see cref="IBashHost.MemoryBudget"/> for the lifetime of its owning scope.
    /// For an independently refundable result, pass a caller-owned scope to
    /// <see cref="TryReadFileAsync(IBashHost, FilePathLookup, FilePathResolutionResult, IMemoryBudget, CancellationToken)"/>.
    /// </remarks>
    public static Task<TextFileReadResult> TryReadFileAsync(
        this IBashHost host, FilePathLookup path, FilePathResolutionResult resolved, CancellationToken cancel) =>
        host.TryReadFileAsync(path, resolved, host.MemoryBudget, cancel);

    /// <summary>Reads a captured version into the supplied owner, without resolving its path again.</summary>
    /// <remarks>Keep the destination scope alive until all consumers of the returned text finish.</remarks>
    public static async Task<TextFileReadResult> TryReadFileAsync(
        this IBashHost host, FilePathLookup path, FilePathResolutionResult resolved,
        IMemoryBudget destinationBudget, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (resolved.File == null)
            throw new ArgumentException("The resolution must include a snapshot result.", nameof(resolved));
        if (resolved.File?.Snapshot is not { } snapshot)
        {
            if (resolved.File?.Outcome == FileSnapshotOutcome.NotFile)
                return TextFileReadResult.NotFile;
            return TextFileReadResult.OpenFailed(resolved.File?.Error ?? resolved.Error
                ?? new OperationError($"Cannot open file '{path.Path}'\n"));
        }
        var opened = await host.OpenReadAsync(snapshot, FileReadOpenMode.Deferred, cancel).ConfigureAwait(false);
        if (opened.FileDescriptor is not { } descriptor)
        {
            cancel.ThrowIfCancellationRequested();
            return TextFileReadResult.OpenFailed(opened.Error.GetValueOrDefault());
        }

        var readFailed = false;
        Exception? failure = null;
        TextFileReadResult text;
        OperationError? closeError = null;
        IMemoryReservation? decodedMemory = null;
        try
        {
            using var inputMemory = destinationBudget.CreateScope();
            var result = await host.TryReadAllBytesAsync(descriptor,
                ByteMemoryBuilder.MaxMemoryBuilderBytes - 1, inputMemory, cancel).ConfigureAwait(false);
            readFailed = result is not BoundedReadResult.Complete;
            text = result switch
            {
                BoundedReadResult.Complete complete => TextFileReadResult.Completed(
                    ScopedMemory.DecodeUtf8(complete.Content, destinationBudget, 0, out decodedMemory)),
                BoundedReadResult.Failed failed => TextFileReadResult.ReadFailed(
                    ReadResult.Failure(failed.Failure.Error ?? OperationError.BadFileDescriptor)),
                BoundedReadResult.TooLarge => TextFileReadResult.TooLarge,
                _ => throw new InvalidOperationException("Unexpected whole-input read outcome.")
            };
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            var cleanup = await ShellDescriptorCleanup.TryCloseOwnedAsync(host, descriptor).ConfigureAwait(false);
            if (failure == null && !readFailed)
            {
                if (cleanup.Exception != null || cleanup.Error != null)
                    decodedMemory?.Dispose();
                cleanup.Exception?.Throw();
                closeError = cleanup.Error;
            }
        }
        return closeError is { } closeFailure ? TextFileReadResult.ReadFailed(ReadResult.Failure(closeFailure)) : text;
    }

    /// <summary>
    /// Writes the full text contents of a file through the host.
    /// The file is truncated or created if the host supports it.
    /// </summary>
    public static async Task<bool> WriteFileAsync(
        this IBashHost host,
        FilePathLookup path,
        string content,
        CancellationToken cancel)
    {
        var descriptor = (await host.OpenWritableFileAsync(path, WritableFileOpenMode.WriteTruncate, FileCreationMode.OpenOrCreate, FileWriteRetention.AllowInMemory, cancel).ConfigureAwait(false)).FileDescriptor;
        if (descriptor is not { } openedDescriptor)
            return false;

        var completed = false;
        try
        {
            completed = (await host.WriteAsync(openedDescriptor, content, cancel).ConfigureAwait(false)).CanAcceptMore;
        }
        finally
        {
            var error = await host.CloseOwnedDescriptorAsync(openedDescriptor, operationFailed: !completed).ConfigureAwait(false);
            completed &= error == null;
        }
        return completed;
    }

    /// <summary>Opens a file under the creation policy, truncates it, and writes the remaining contents of a stream.</summary>
    /// <remarks>
    /// Uses IBashHost.OpenWritableFileAsync to validate traversal and creation policy before reading input.
    /// Selects FileWriteRetention.ReleaseOnClose so completed outputs do not accumulate in host file buffers.
    /// Borrows the input and awaits output cleanup. The input's
    /// <see cref="Stream.CopyToAsync(Stream, CancellationToken)"/> implementation controls transfer buffer sizes.
    /// Input may read from the same host. Failure can leave a partial file. Input, storage and cancellation
    /// exceptions propagate, and cleanup preserves an earlier failure.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The creation mode is unsupported.</exception>
    /// <returns>
    /// Null on success, or an expected destination-open, cleanup, or publication failure.
    /// Open failures are classified as for IBashHost.OpenWritableFileAsync.
    /// Supply diagnostic detail without command or operand prefixes; callers format the original path.
    /// </returns>
    public static async Task<OperationError?> WriteFileAsync(
        this IBashHost host,
        FilePathLookup path, Stream content, FileCreationMode mode, CancellationToken cancel)
    {
        var opened = await host.OpenWritableFileAsync(path, WritableFileOpenMode.WriteTruncate, mode,
            FileWriteRetention.ReleaseOnClose, cancel).ConfigureAwait(false);
        if (opened.FileDescriptor is not { } descriptor)
            return opened.Error.GetValueOrDefault();

        Exception? failure = null;
        OperationError? closeError = null;
        try
        {
            using var output = host.CreateDescriptorWriteStream(descriptor, cancel);
            await content.CopyToAsync(output, cancel).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            closeError = await host.CloseOwnedDescriptorAsync(descriptor, operationFailed: failure != null).ConfigureAwait(false);
        }
        return closeError;
    }

    /// <summary>
    ///     Creates a write-only stream that pushes bytes into the given host descriptor.
    /// </summary>
    /// <remarks>
    ///     Writes throw <see cref="ClosedPipeException"/> when the downstream reader closes,
    ///     or <see cref="IOException"/> when the descriptor rejects the write.
    ///     Synchronous span writes charge copies above the short-buffer allowance to the host
    ///     until the write settles. Refused admission throws <see cref="MemoryBudgetExceededException"/>.
    ///     Disposing the stream retires the adapter. The caller owns the descriptor.
    /// </remarks>
    public static Stream CreateDescriptorWriteStream(this IBashHost host, int descriptor, CancellationToken cancel) =>
        new HostDescriptorWriteStream((content, token) => host.WriteAsync(descriptor, content, token), descriptor, cancel, host);

    /// <summary>Wraps a descriptor writer in a write-only stream without taking descriptor ownership.</summary>
    public static Stream CreateDescriptorWriteStream(
        FileDescriptor descriptor,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<DescriptorWriteResult>> write,
        CancellationToken cancel) => new HostDescriptorWriteStream(write, descriptor, cancel, host: null);

    /// <summary>
    ///     Provides a write-only stream that forwards bytes into an <see cref="IBashHost"/>'s descriptor.
    /// </summary>
    private sealed class HostDescriptorWriteStream : Stream
    {
        private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<DescriptorWriteResult>> _write;
        private readonly FileDescriptor _descriptor;
        private readonly CancellationToken _cancel;
        private readonly IBashHost? _host;
        private DescriptorWriteResult _result = DescriptorWriteResult.Open;
        private bool _disposed;

        public HostDescriptorWriteStream(
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<DescriptorWriteResult>> write,
            FileDescriptor descriptor, CancellationToken cancel, IBashHost? host)
        {
            _write = write;
            _descriptor = descriptor;
            _cancel = cancel;
            _host = host;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => !Volatile.Read(ref _disposed);
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => ObjectDisposedException.ThrowIf(!CanWrite, this);

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            Flush();
            return Task.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Volatile.Write(ref _disposed, true);
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            if (cancellationToken.IsCancellationRequested)
            {
                ObjectDisposedException.ThrowIf(!CanWrite, this);
                return Task.FromCanceled(cancellationToken);
            }
            return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(!CanWrite, this);
            if (buffer.IsEmpty)
                return;

            _cancel.ThrowIfCancellationRequested();
            ThrowIfWriteStopped();
            using var memory = buffer.Length > ByteMemoryBuilder.DefaultCapacity
                ? _host?.MemoryBudget.Reserve(buffer.Length) : null;
            var copy = buffer.ToArray();
            Write(copy, 0, copy.Length);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(!CanWrite, this);
            if (buffer.Length == 0)
                return;

            using var cancellation = CancellationTokenScope.Combine(_cancel, cancellationToken);
            cancellation.Token.ThrowIfCancellationRequested();
            if (_result.CanAcceptMore)
                _result = await _write(buffer, cancellation.Token).ConfigureAwait(false);
            ThrowIfWriteStopped();
        }

        private void ThrowIfWriteStopped()
        {
            if (_result.Error is { } error)
                throw new ShellDescriptorWriteException(_descriptor, error);
            if (!_result.CanAcceptMore)
                throw new ClosedPipeException();
        }
    }
}
