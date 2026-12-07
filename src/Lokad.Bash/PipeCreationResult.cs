using System;
using Lokad.Bash.Files;

namespace Lokad.Bash;

/// <summary>Both owned pipe endpoints or a failure without endpoints. The default is an unknown failure.</summary>
public readonly record struct PipeCreationResult
{
    private readonly OperationError? _error;

    private PipeCreationResult(PipeDescriptors? descriptors, OperationError? error)
    {
        Descriptors = descriptors;
        _error = error;
    }

    /// <summary>The acquired pair, or null when creation failed.</summary>
    public PipeDescriptors? Descriptors { get; }

    /// <summary>The failure diagnostic, or null exactly when both endpoints were acquired.</summary>
    public OperationError? Error => Descriptors.HasValue ? null : _error ?? new OperationError("Cannot create pipe\n");

    /// <summary>Transfers ownership of two distinct, open pipe endpoints to the caller.</summary>
    public static PipeCreationResult Created(PipeDescriptors descriptors)
    {
        var (read, write) = descriptors;
        if (read.IsClosed || write.IsClosed || read.IsDevNull || write.IsDevNull || read == write)
            throw new ArgumentException("A successful pipe creation requires distinct open pipe endpoints.", nameof(descriptors));
        return new(descriptors, null);
    }

    /// <summary>Reports a failure without transferring any endpoints.</summary>
    public static PipeCreationResult Failed(OperationError error) => new(null, error);
}
