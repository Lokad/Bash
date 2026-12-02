using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Files;

namespace Lokad.Bash;

/// <summary>Filesystem operations associated with one simple command.</summary>
/// <remarks>
/// A host may share lookup work across these calls while honoring the filesystem contracts of
/// <see cref="IBashHost"/>. Results must remain valid for their normal lifetimes after disposal.
/// Successful opens transfer descriptor ownership as usual. DisposeAsync settles and releases
/// command-local resources without cancellation. Account for retained data under the host budget.
/// Other commands can have concurrent, independent scopes, including inside this command.
/// </remarks>
public interface ICommandFileLookupScope : IAsyncDisposable
{
    /// <inheritdoc cref="IBashHost.ResolvePathsAsync"/>
    Task<IReadOnlyList<FilePathResolutionResult>> ResolvePathsAsync(
        IReadOnlyList<FilePathLookup> paths, FilePathInfoRequest request, FileSnapshotRequest snapshots,
        CancellationToken cancellationToken);

    /// <inheritdoc cref="IBashHost.ListDirectoriesAsync"/>
    Task<IReadOnlyList<DirectoryListingResult>> ListDirectoriesAsync(
        IReadOnlyList<FilePathLookup> paths, DirectoryMetadataRequest metadata, DirectorySnapshotRequest snapshots,
        DirectoryAccessPattern accessPattern, CancellationToken cancellationToken);

    /// <inheritdoc cref="IBashHost.OpenWritableFileAsync"/>
    Task<FileOpenResult> OpenWritableFileAsync(
        FilePathLookup path, WritableFileOpenMode mode, FileCreationMode creationMode, FileWriteRetention retention,
        CancellationToken cancellationToken);
}
