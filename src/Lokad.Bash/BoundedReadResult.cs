using System;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;

namespace Lokad.Bash;

/// <summary>Complete borrowed-descriptor input, a read failure, or an exceeded byte limit.</summary>
public abstract record BoundedReadResult
{
    private BoundedReadResult() { }

    /// <summary>Returns complete input or throws for the original read failure or byte limit.</summary>
    internal ReadOnlyMemory<byte> GetContentOrThrow()
    {
        switch (this)
        {
            case Complete complete:
                return complete.Content;
            case Failed failed:
                failed.Failure.ThrowIfError();
                break;
            case TooLarge:
                throw new ByteMemoryBuilder.LimitExceededException();
        }
        throw new InvalidOperationException("Unexpected whole-input read outcome.");
    }

    /// <summary>Bytes published only after successful EOF; their storage must not be mutated.</summary>
    public sealed record Complete(ReadOnlyMemory<byte> Content) : BoundedReadResult;

    /// <summary>The original descriptor failure; partial input is not published.</summary>
    /// <param name="Failure">The descriptor outcome reporting a read error.</param>
    /// <exception cref="ArgumentException">The outcome does not report a read error.</exception>
    public sealed record Failed(ByteReadResult Failure) : BoundedReadResult
    {
        private readonly ByteReadResult _failure = RequireFailure(Failure);

        /// <summary>Gets the read failure, including any partial byte count and EOF flag.</summary>
        /// <exception cref="ArgumentException">An assigned outcome does not report a read error.</exception>
        public ByteReadResult Failure
        {
            get => _failure;
            init => _failure = RequireFailure(value);
        }

        private static ByteReadResult RequireFailure(ByteReadResult result) => result.IsError
            ? result
            : throw new ArgumentException("A failed whole-input read must contain a descriptor read error.", nameof(Failure));
    }

    /// <summary>Input exceeded the caller's limit; partial input is not published.</summary>
    public sealed record TooLarge : BoundedReadResult;
}
