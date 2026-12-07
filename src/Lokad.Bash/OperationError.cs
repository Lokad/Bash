using System;
using Lokad.Bash.Tree;

namespace Lokad.Bash;

/// <summary>
/// Carries an LF-terminated filesystem or descriptor diagnostic, ready to write without another terminator.
/// </summary>
public readonly record struct OperationError
{
    private readonly string? _message;

    public OperationError(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!message.EndsWith('\n'))
            throw new ArgumentException("Operation diagnostics must end with LF.", nameof(message));

        _message = message;
    }

    /// <summary>The LF-terminated diagnostic. A default value describes an unknown operation failure.</summary>
    public string Message => _message ?? "Operation failed\n";

    /// <summary>The established cause; Unknown when only a diagnostic is available.</summary>
    /// <remarks>Classify from operation facts, never from diagnostic text.</remarks>
    public OperationErrorKind Kind { get; init; }

    /// <summary>Removes only the framing LF for consumers with an unframed text contract.</summary>
    public string MessageWithoutTerminator => Message[..^1];

    public bool Equals(OperationError other) => Kind == other.Kind && Message == other.Message;
    public override int GetHashCode() => HashCode.Combine(Kind, Message);

    /// <summary>Returns LF-terminated detail and the established cause of an expected exception.</summary>
    public static OperationError FromException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        switch (exception)
        {
            case ShellDescriptorReadException read: return read.Error;
            case ShellDescriptorWriteException write: return write.Error;
            case ShellPathInfoException path: return path.Error;
        }

        var message = exception is FileContentUnavailableException
            ? "selected version unavailable\n" : exception.Message;
        return new OperationError(message.EndsWith('\n') ? message : message + "\n")
        {
            // A missing provider resource need not mean the requested filesystem path is absent.
            Kind = exception is PermissionDeniedException or UnauthorizedAccessException
                ? OperationErrorKind.PermissionDenied : OperationErrorKind.Unknown
        };
    }

    /// <summary>The descriptor is missing, closed, or lacks the requested access.</summary>
    public static OperationError BadFileDescriptor => new("Bad file descriptor\n");
}
