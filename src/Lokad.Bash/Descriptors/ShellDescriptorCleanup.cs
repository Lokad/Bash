using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash;

/// <summary>Closes owned descriptors without allowing cleanup failures to replace earlier failures.</summary>
/// <remarks>
/// Calls the host without cancellation. Callers retain ownership tracking and must not close borrowed handles.
/// </remarks>
public static class ShellDescriptorCleanup
{
    /// <summary>Projects the cleanup outcome once its owner has attempted every close.</summary>
    internal static ValueTask<int> SettleExitCodeAsync(int exitCode, DescriptorCloseResult cleanup,
        IBashHost host, Eval evaluation, IMemoryBudget budget, CancellationToken cancellationToken)
    {
        if (exitCode != 0)
            return new(exitCode);
        cleanup.Exception?.Throw();
        return cleanup.Error is { } error
            ? ReportCloseFailureAsync(host, evaluation.GetStdErrDescriptor(), error, budget, cancellationToken)
            : new(0);
    }

    private static async ValueTask<int> ReportCloseFailureAsync(IBashHost host, FileDescriptor descriptor, OperationError error,
        IMemoryBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var encoding = Utf8Text.StrictUtf8;
        var prefix = "shell: "u8;
        var detailBytes = encoding.GetByteCount(error.Message.AsSpan());
        var length = (long)prefix.Length + detailBytes;
        if (!ShellDiagnostic.TryReserve(budget, length, out var reservation))
        {
            await host.WriteAsync(descriptor, ShellDiagnostic.MemoryRefusal, cancellationToken).ConfigureAwait(false);
            return 1;
        }

        using var memory = reservation;
        var buffer = new byte[(int)length];
        prefix.CopyTo(buffer);
        encoding.GetBytes(error.Message.AsSpan(), buffer.AsSpan(prefix.Length));
        await host.WriteAsync(descriptor, buffer, cancellationToken).ConfigureAwait(false);
        return 1;
    }

    /// <summary>Completes an owned handle's cleanup, capturing its failure without retrying.</summary>
    public static ValueTask<DescriptorCloseResult> TryCloseOwnedAsync(
        IBashHost host,
        FileDescriptor descriptor) =>
        CloseAsync(host, descriptor, earlierException: null);

    /// <summary>Attempts one uncancelled close, preserving a supplied earlier exception even when closure succeeds.</summary>
    /// <returns>Whether cleanup succeeded and the first exception, if any. The handle is retired even on failure.</returns>
    public static async ValueTask<DescriptorCloseResult> CloseAsync(
        IBashHost host,
        FileDescriptor descriptor,
        ExceptionDispatchInfo? earlierException)
    {
        try
        {
            var error = await host.CloseDescriptorAsync(descriptor)
                .ConfigureAwait(false);
            return new DescriptorCloseResult(error == null, error, earlierException);
        }
        catch (Exception exception)
        {
            return new DescriptorCloseResult(
                Closed: false,
                Error: null,
                earlierException ?? ExceptionDispatchInfo.Capture(exception));
        }
    }
}

/// <summary>The outcome of closing an owned shell descriptor during cleanup.</summary>
/// <param name="Closed">Whether cleanup succeeded, independently of the preserved exception; failure still retires the handle.</param>
/// <param name="Error">An expected cleanup failure, independent of an earlier exception.</param>
/// <param name="Exception">The supplied earlier exception, otherwise a cleanup exception, or null when neither exists.</param>
public readonly record struct DescriptorCloseResult(
    bool Closed,
    OperationError? Error,
    ExceptionDispatchInfo? Exception)
{
    /// <summary>Keeps the first failure across expected errors and exceptions while cleanup continues.</summary>
    public static DescriptorCloseResult FirstFailure(DescriptorCloseResult earlier, DescriptorCloseResult later) =>
        earlier.Error != null || earlier.Exception != null ? earlier : later;
}
