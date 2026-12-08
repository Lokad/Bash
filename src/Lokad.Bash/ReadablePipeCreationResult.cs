using System;
using Lokad.Bash.Files;

namespace Lokad.Bash;

/// <summary>An owned readable pipe and its temporary path, or a failure without resources.</summary>
public readonly record struct ReadablePipeCreationResult
{
    private readonly PipeCreationResult _pipe;
    internal static ReadablePipeCreationResult Unsupported { get; } =
        Failed(new OperationError("Readable process substitution is not supported\n"));

    private ReadablePipeCreationResult(PipeCreationResult pipe, ShellPath? path)
    {
        _pipe = pipe;
        Path = path;
    }

    /// <summary>The absolute host path available while the original reader is open.</summary>
    public ShellPath? Path { get; }
    /// <summary>The acquired pair, or null when creation failed.</summary>
    public PipeDescriptors? Descriptors => _pipe.Descriptors;
    /// <summary>The failure when no path or descriptors were acquired.</summary>
    public OperationError? Error => _pipe.Error;

    /// <summary>Transfers both endpoints and publishes the path through the read endpoint's lifetime.</summary>
    public static ReadablePipeCreationResult Created(PipeDescriptors descriptors, ShellPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return new(PipeCreationResult.Created(descriptors), path);
    }

    /// <summary>Reports a failure without transferring a path or endpoints.</summary>
    public static ReadablePipeCreationResult Failed(OperationError error) =>
        new(PipeCreationResult.Failed(error), path: null);
}
