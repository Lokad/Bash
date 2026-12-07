using System.Diagnostics;

namespace Lokad.Bash.Benchmarks;

internal sealed record ProcessOutput(int ExitCode, ContentDigest Stdout, ContentDigest Stderr);
internal enum ChildTransport { Direct, WslTimeout }

/// <summary>The same startup and bounded output transport for native and managed child processes.</summary>
internal static class ProcessTransport
{
    public static async Task<ProcessOutput> RunAsync(ProcessStartInfo start, ReadOnlyMemory<byte> input,
        ChildTransport transport, byte[]? stderrPrefix, CancellationToken token)
    {
        var (status, stdout, stderr) = await CaptureAsync(start, input, transport,
            static (reader, cancellation) => DrainAsync(reader.BaseStream, prefix: null, cancellation),
            (reader, cancellation) => DrainAsync(reader.BaseStream, stderrPrefix, cancellation), token).ConfigureAwait(false);
        if (transport == ChildTransport.WslTimeout && status is 124 or 137)
            throw new TimeoutException("WSL correctness transport timed out; statuses 124/137 are reserved by its wrapper.");
        return new ProcessOutput(status, stdout, stderr);
    }

    internal static async Task<(int ExitCode, T Stdout, T Stderr)> CaptureAsync<T>(
        ProcessStartInfo start, ReadOnlyMemory<byte> input, ChildTransport transport,
        Func<StreamReader, CancellationToken, Task<T>> readOutput,
        Func<StreamReader, CancellationToken, Task<T>> readError, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Child process did not start.");
        Task<T>? output = null;
        Task<T>? error = null;
        Task? inputWrite = null;
        Task? exit = null;
        try
        {
            output = readOutput(process.StandardOutput, token);
            error = readError(process.StandardError, token);
            inputWrite = WriteInputAsync(process.StandardInput, input, token);
            exit = process.WaitForExitAsync(token);
            var pending = new List<Task> { output, error, inputWrite, exit };
            while (pending.Count != 0)
            {
                var finished = await Task.WhenAny(pending).ConfigureAwait(false);
                await finished.ConfigureAwait(false);
                pending.Remove(finished);
            }
            return (process.ExitCode, output.Result, error.Result);
        }
        catch
        {
            // Killing a WSL launcher does not establish termination of Linux users.
            if (transport == ChildTransport.Direct && !process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await ObserveAsync(output).ConfigureAwait(false);
            await ObserveAsync(error).ConfigureAwait(false);
            await ObserveAsync(inputWrite).ConfigureAwait(false);
            await ObserveAsync(exit).ConfigureAwait(false);
            throw;
        }

        static async Task WriteInputAsync(StreamWriter stream, ReadOnlyMemory<byte> bytes, CancellationToken cancellation)
        {
            await stream.BaseStream.WriteAsync(bytes, cancellation).ConfigureAwait(false);
            stream.Close();
        }

        static async Task ObserveAsync(Task? drain)
        {
            if (drain == null) return;
            try { await drain.ConfigureAwait(false); } catch { }
        }
    }

    private static async Task<ContentDigest> DrainAsync(Stream stream, byte[]? prefix, CancellationToken token)
    {
        using var digest = new Digest();
        var buffer = new byte[8192];
        var captured = 0;
        int length;
        while ((length = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            digest.Append(buffer.AsSpan(0, length));
            if (prefix != null && captured < prefix.Length)
            {
                var count = Math.Min(length, prefix.Length - captured);
                buffer.AsSpan(0, count).CopyTo(prefix.AsSpan(captured));
                captured += count;
            }
        }
        return digest.Snapshot();
    }
}
