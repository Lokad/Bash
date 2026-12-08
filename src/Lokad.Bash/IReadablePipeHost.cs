using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Files;

namespace Lokad.Bash;

/// <summary>Optional hosting support for Bash readable process substitution.</summary>
public interface IReadablePipeHost : IBashHost
{
    /// <summary>Creates a pipe and publishes its read endpoint at a fresh absolute path.</summary>
    /// <remarks>
    /// Use the same streaming and admission rules as <see cref="IBashHost.CreatePipeAsync"/>.
    /// Choose a path distinct from host files and other live pipes. The caller owns both
    /// endpoints. Closing the original read descriptor retires the path and the original reader.
    /// A failed or canceled acquisition leaves no path or handles behind.
    /// </remarks>
    Task<ReadablePipeCreationResult> CreateReadablePipeAsync(
        CancellationToken lifetimeToken, CancellationToken cancellationToken);

    /// <summary>Opens a live pipe path as an owned reader or returns null for an ordinary path.</summary>
    /// <remarks>
    /// Opening a pipe allocates a handle for the existing stream immediately, regardless of
    /// producer progress. Bytes stay unread until a read operation. Readers share the stream,
    /// and each returned handle can be closed independently.
    /// A recognized path that cannot be opened returns a failure. The caller closes successful opens
    /// through <see cref="IBashHost.CloseDescriptorAsync"/>. Use this operation for live pipe paths.
    /// </remarks>
    ValueTask<FileOpenResult?> TryOpenReadablePipeAsync(FilePathLookup path, CancellationToken cancellationToken);
}
