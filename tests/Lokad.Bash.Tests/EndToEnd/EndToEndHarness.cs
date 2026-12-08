using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Formatting;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Files;

namespace Lokad.Bash.Tests.EndToEnd;

// A deliberately small application host for language regressions. Utility behavior
// belongs to the embedding application's integration tests.
public static class EndToEndHarness
{
    public sealed record ExecutionResult(int ExitCode, string StdOut, string StdErr, TestHost Host);
    public sealed record ByteExecutionResult(int ExitCode, byte[] StdOut, byte[] StdErr);

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    public static TestHost WithMemoryBudget(TestHost host, Memory.IMemoryBudget budget)
    {
        host.MemoryBudget = budget;
        return host;
    }

    public static TestHost BuildTree(IEnumerable<(string Path, string Content)> files) => BuildTree([], files);

    public static TestHost BuildTree(IEnumerable<(string Path, DateTimeOffset ModifiedAt)> directories,
        IEnumerable<(string Path, string Content, DateTimeOffset ModifiedAt)> files)
    {
        var host = new TestHost();
        foreach (var (path, modifiedAt) in directories) host.AddDirectory(path, modifiedAt);
        foreach (var (path, content, modifiedAt) in files) host.AddFile(path, content, modifiedAt);
        return host;
    }

    public static TestHost BuildTree(IEnumerable<string> directories, IEnumerable<(string Path, string Content)> files)
    {
        var host = new TestHost();
        foreach (var directory in directories) host.AddDirectory(directory);
        foreach (var (path, content) in files) host.AddFile(path, content);
        return host;
    }

    /// <summary>Runs a prepared script with empty stdin.</summary>
    public static Task<ExecutionResult> RunScriptAsync(string script, TestHost host) =>
        RunPreparedWithOwnedInputAsync(script, host, []);

    /// <summary>Runs a prepared script after replacing the host's stdin with the supplied bytes.</summary>
    public static Task<ExecutionResult> RunScriptAsync(string script, TestHost host, ReadOnlyMemory<byte> standardInput) =>
        RunScriptAsync(script, host, standardInput, DefaultTimeout);

    public static Task<ExecutionResult> RunScriptAsync(string script, TestHost host, ReadOnlyMemory<byte> standardInput, TimeSpan timeout) =>
        RunPreparedWithOwnedInputAsync(script, host, standardInput.ToArray(), timeout);

    /// <summary>Runs a prepared script after transferring a fixture-owned stdin array to the host.</summary>
    internal static Task<ExecutionResult> RunPreparedWithOwnedInputAsync(string script, TestHost host, byte[] standardInput) =>
        RunPreparedWithOwnedInputAsync(script, host, standardInput, DefaultTimeout);

    private static async Task<ExecutionResult> RunPreparedWithOwnedInputAsync(
        string script, TestHost host, byte[] standardInput, TimeSpan timeout)
    {
        host.SetStandardInputBytes(standardInput);
        var result = await RunParsedAsync(Parser.Parse(script), host, timeout).ConfigureAwait(false);
        return new(result.ExitCode, host.GetOutput(FileDescriptor.StdOut), host.GetOutput(FileDescriptor.StdErr), host);
    }

    /// <summary>Runs a prepared script using the host's existing stdin.</summary>
    public static Task<RunResult> RunWithConfiguredInputAsync(string script, TestHost host) =>
        RunParsedAsync(Parser.Parse(script), host, DefaultTimeout);

    /// <summary>Runs a prepared script with empty stdin and snapshots its output bytes.</summary>
    public static Task<ByteExecutionResult> RunScriptBytesAsync(string script, TestHost host) =>
        RunPreparedBytesWithOwnedInputAsync(script, host, []);

    /// <summary>Runs a prepared script with the supplied stdin and snapshots its output bytes.</summary>
    public static Task<ByteExecutionResult> RunScriptBytesAsync(string script, TestHost host, ReadOnlyMemory<byte> standardInput) =>
        RunPreparedBytesWithOwnedInputAsync(script, host, standardInput.ToArray());

    internal static Task<ByteExecutionResult> RunPreparedBytesWithOwnedInputAsync(string script, TestHost host, byte[] standardInput)
    {
        host.SetStandardInputBytes(standardInput);
        return CaptureBytesAsync(Parser.Parse(script), host, DefaultTimeout);
    }

    /// <summary>Runs prepared byte source with the host's existing stdin and snapshots its output bytes.</summary>
    public static Task<ByteExecutionResult> RunSourceBytesAsync(ReadOnlyMemory<byte> source, TestHost host, TimeSpan timeout) =>
        CaptureBytesAsync(Parser.Parse(source), host, timeout);

    private static async Task<ByteExecutionResult> CaptureBytesAsync(ParsedScript parsed, TestHost host, TimeSpan timeout)
    {
        var result = await RunParsedAsync(parsed, host, timeout).ConfigureAwait(false);
        return new(result.ExitCode, host.GetOutputBytes(FileDescriptor.StdOut), host.GetOutputBytes(FileDescriptor.StdErr));
    }

    private static async Task<RunResult> RunParsedAsync(ParsedScript parsed, TestHost host, TimeSpan timeout)
    {
        host.ResetOutput();
        var evaluation = new global::Lokad.Bash.Evaluation.Evaluation(parsed);
        using var owner = host.MemoryBudget.CreateScope();
        using var cancellation = new CancellationTokenSource(timeout);
        try { return await new Engine().RunAsync(evaluation, host, owner, cancellation.Token).ConfigureAwait(false); }
        finally { evaluation.ReleaseFunctions(); }
    }

    public static async Task<bool> FileExistsAsync(TestHost host, string path) =>
        await host.GetPathKindAsync(new FilePathLookup(new ShellPath(path), FileLinkFollowing.Follow), CancellationToken.None).ConfigureAwait(false) == FilePathKind.File;
}

public class TestHost : MockFileSystem
{
    private readonly ConcurrentDictionary<FileDescriptor, Endpoint> _pipes = new();
    private readonly Lock _pipeHandles = new();
    private Dictionary<string, FileDescriptor>? _readablePaths;
    private int _nextPipe = 1_000_000;
    internal int OpenPipeCount => _pipes.Count;
    internal int LiveReadablePipeCount
    {
        get { lock (_pipeHandles) return _readablePaths?.Count ?? 0; }
    }
    public Capture StandardOutput => new(GetOutputBytes(FileDescriptor.StdOut));
    public Capture StandardError => new(GetOutputBytes(FileDescriptor.StdErr));
    public readonly record struct Capture(ReadOnlyMemory<byte> Content)
    {
        public string TextContent => Encoding.UTF8.GetString(Content.Span);
    }

    public Task<RunResult> RunAsync(string script, CancellationToken cancel) =>
        BashScript.RunAsync(this, script, EvaluationOptions.Default, cancel);

    public override async ValueTask DisposeAsync()
    {
        foreach (var descriptor in _pipes.Keys)
            await CloseDescriptorAsync(descriptor).ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    public override Task<IReadOnlyList<CommandLookupResult>> ResolveCommandsAsync(
        IReadOnlyList<string> names, ShellPath directory, IReadOnlyList<EnvironmentVariable> environment, CancellationToken cancel)
    {
        var count = names.Count;
        CommandLookupResult[] results = count == 0 ? [] : new CommandLookupResult[count];
        for (var index = 0; index < results.Length; index++)
            results[index] = ResolveFixtureCommand(names[index]);
        return Task.FromResult<IReadOnlyList<CommandLookupResult>>(results);
    }

    protected virtual CommandLookupResult ResolveFixtureCommand(string name) =>
        name is "cat" or "sh" or "bash" or "echo" or "printf" or "fixture-bindings"
            ? new CommandLookupResult.Found("/usr/bin/" + name)
            : new CommandLookupResult.Missing();

    /// <summary>Returns null when the base fixture should run the command.</summary>
    protected virtual Task<CommandExecutionResult>? RunCustomFixtureCommandAsync(CommandInvocation command, CancellationToken cancel) => null;

    public override async Task<CommandExecutionResult> RunCommandAsync(
        CommandInvocation command, CommandLaunchFailureReporting reporting, CancellationToken cancel)
    {
        try
        {
            if (RunCustomFixtureCommandAsync(command, cancel) is { } custom)
                return await custom.ConfigureAwait(false);

            // Fixed byte-preserving projection for declaration assertions.
            if (command.CommandName == "fixture-bindings")
                return await RunBindingProjectionAsync().ConfigureAwait(false);
            if (command.CommandName is "sh" or "bash")
                return await RunFixtureShellAsync(command, cancel).ConfigureAwait(false);
            if (command.CommandName == "cat")
                return await RunCatAsync().ConfigureAwait(false);
            if (command.CommandName == "echo")
            {
                var bytes = EchoFormatting.Format(command.Arguments, escapesByDefault: false, MemoryBudget, out var memory);
                using (memory)
                    await WriteAsync(command.StdOut, bytes, cancel).ConfigureAwait(false);
                return new CommandExecutionResult.Completed(0);
            }
            var result = await ResolveFixtureLaunchFailureAsync(command, cancel).ConfigureAwait(false);
            if (reporting == CommandLaunchFailureReporting.Host && !command.StdErr.IsClosed)
            {
                var message = result switch
                {
                    CommandExecutionResult.NotExecutable failure => failure.Error.MessageWithoutTerminator,
                    _ when command.CommandName.Contains('/') => "No such file or directory",
                    _ => "command not found"
                };
                await this.WriteLineAsync(command.StdErr, $"{command.CommandName}: {message}", cancel).ConfigureAwait(false);
            }
            return result;
        }
        finally
        {
            foreach (var descriptor in command.DescriptorsToClose)
                await CloseDescriptorAsync(descriptor).ConfigureAwait(false);
        }

        async Task<CommandExecutionResult> RunBindingProjectionAsync()
        {
            using var memory = MemoryBudget.CreateScope();
            var input = await this.TryReadAllBytesAsync(command.StdIn, ByteMemoryBuilder.MaxMemoryBuilderBytes - 1,
                memory, cancel).ConfigureAwait(false);
            if (input is BoundedReadResult.Failed { Failure.Error: { } readError })
                return await CompleteFixtureIoAsync(readError).ConfigureAwait(false);

            var remaining = input.GetContentOrThrow();
            var matched = false;
            while (!remaining.IsEmpty)
            {
                var newline = remaining.Span.IndexOf((byte)'\n');
                var line = newline < 0 ? remaining : remaining[..newline];
                var name = line.Span;
                if (name.StartsWith("declare "u8))
                {
                    var separator = name[8..].IndexOf((byte)' ');
                    name = separator < 0 ? [] : name[(9 + separator)..];
                }
                if (name.StartsWith("probe_"u8))
                {
                    var record = newline < 0 ? remaining : remaining[..(newline + 1)];
                    if (newline < 0)
                    {
                        var terminated = ScopedMemory.Allocate(line.Length + 1, memory);
                        line.CopyTo(terminated);
                        terminated[^1] = (byte)'\n';
                        record = terminated;
                    }
                    var write = await WriteAsync(command.StdOut, record, cancel).ConfigureAwait(false);
                    if (!write.CanAcceptMore)
                        return await CompleteFixtureIoAsync(write.Error).ConfigureAwait(false);
                    matched = true;
                }
                remaining = newline < 0 ? default : remaining[(newline + 1)..];
            }
            return new CommandExecutionResult.Completed(matched ? 0 : 1);
        }

        async Task<CommandExecutionResult> RunCatAsync()
        {
            DescriptorWriteResult result = DescriptorWriteResult.Open;
            if (command.Arguments.Count == 0)
                result = await CopyCatInputAsync(command.StdIn).ConfigureAwait(false);
            foreach (var argument in command.Arguments)
            {
                if (!result.CanAcceptMore) break;
                if (!argument.TryGetUtf8Text(out var text) || !RawShellPath.TryParse(text, out var path))
                    return new CommandExecutionResult.Completed(1);
                var opened = await this.OpenFileAsync(new FilePathLookup(path, command.CurrentDirectory, FileLinkFollowing.Follow), cancel).ConfigureAwait(false);
                if (opened.FileDescriptor is not { } descriptor) return new CommandExecutionResult.Completed(1);
                try { result = await CopyCatInputAsync(descriptor).ConfigureAwait(false); }
                finally { await CloseDescriptorAsync(descriptor).ConfigureAwait(false); }
            }
            return await CompleteFixtureIoAsync(result.Error).ConfigureAwait(false);
        }

        async Task<CommandExecutionResult> CompleteFixtureIoAsync(OperationError? error)
        {
            if (error is { } failure && !command.StdErr.IsClosed)
                await this.WriteLineAsync(command.StdErr, $"{command.CommandName}: {failure.MessageWithoutTerminator}", cancel)
                    .ConfigureAwait(false);
            return new CommandExecutionResult.Completed(error.HasValue ? 1 : 0);
        }

        async Task<DescriptorWriteResult> CopyCatInputAsync(FileDescriptor input)
        {
            while (true)
            {
                byte[] content;
                ByteReadResult readResult;
                using (var read = await ReadAsync(input, DescriptorReadRequest.UpTo(64 * 1024), cancel).ConfigureAwait(false))
                {
                    readResult = read.Result;
                    content = read.Content.ToArray();
                    if (content.Length != 0) read.Consume(content.Length);
                }
                var write = content.Length == 0
                    ? DescriptorWriteResult.Open
                    : await WriteAsync(command.StdOut, content, cancel).ConfigureAwait(false);
                if (readResult.Error is { } error) return DescriptorWriteResult.Failure(error);
                if (!write.CanAcceptMore || readResult.ReachedEoF) return write;
            }
        }

        async Task<CommandExecutionResult> ResolveFixtureLaunchFailureAsync(CommandInvocation invocation, CancellationToken cancellationToken)
        {
            if (invocation.CommandName.Contains('/') && RawShellPath.TryParse(invocation.CommandName, out var path))
            {
                var lookup = new FilePathLookup(path, invocation.CurrentDirectory, FileLinkFollowing.Follow);
                var info = (await ResolvePathsAsync([lookup], FilePathInfoRequest.KindOnly, FileSnapshotRequest.None, cancellationToken)
                    .ConfigureAwait(false))[0];
                if (info.Error is { } error)
                    return new CommandExecutionResult.NotExecutable(error);
                if (info.Info.Kind == FilePathKind.Directory)
                    return new CommandExecutionResult.NotExecutable(new OperationError("Is a directory\n")
                    {
                        Kind = OperationErrorKind.IsDirectory
                    });
                // The fixture's registered tools are handled above. Existing fixture files are data.
                if (info.Info.Kind != FilePathKind.Missing)
                    return new CommandExecutionResult.NotExecutable(new OperationError("Permission denied\n")
                    {
                        Kind = OperationErrorKind.PermissionDenied
                    });
            }
            return new CommandExecutionResult.NotFound();
        }
    }

    // The dispatching fixture owns the invocation's descriptors. The child only borrows them.
    private protected async Task<CommandExecutionResult> RunFixtureShellAsync(CommandInvocation command, CancellationToken cancel)
    {
        var arguments = command.Arguments;
        var launch = ShellLaunchArguments.Parse(arguments);
        using var childMemory = MemoryBudget.CreateScope();
        if (launch.Rejection is { } rejection)
        {
            using var diagnostic = new ByteMemoryBuilder(0, childMemory);
            var name = ShellValue.FromText(command.CommandName).Bytes;
            diagnostic.Append(name).Append(": "u8);
            switch (rejection.Kind)
            {
                case ShellLaunchError.MissingCommandString:
                    diagnostic.Append("-c: option requires an argument\n"u8);
                    break;
                case ShellLaunchError.InvalidFlag:
                case ShellLaunchError.InvalidLongOption:
                case ShellLaunchError.UnsupportedFlag:
                    if (rejection.Flag is { } flag)
                        diagnostic.Append(rejection.Operand.Bytes[..1]).Append(flag);
                    else
                        diagnostic.Append(rejection.Operand.Bytes);
                    diagnostic.Append(rejection.Kind == ShellLaunchError.UnsupportedFlag ? ": unsupported option\n"u8 : ": invalid option\n"u8);
                    if (rejection.ExitCode == 2)
                        diagnostic.Append("Usage:\t"u8).Append(name).Append(" [option] -c command [argument ...]\n\t"u8)
                            .Append(name).Append(" [option] script-file [argument ...]\n"u8);
                    break;
                case ShellLaunchError.InvalidSetOptionName:
                    diagnostic.Append("line 0: "u8).Append(name).Append(": "u8).Append(rejection.Operand.Bytes)
                        .Append(": invalid option name\n"u8);
                    break;
                default:
                    diagnostic.Append("line 0: "u8).Append(rejection.Operand.Bytes)
                        .Append(rejection.Kind == ShellLaunchError.InvalidOptionName
                            ? ": invalid shell option name\n"u8 : ": option requires a name\n"u8);
                    break;
            }
            await WriteAsync(command.StdErr, diagnostic.ToMemory(), cancel).ConfigureAwait(false);
            return new CommandExecutionResult.Completed(rejection.ExitCode);
        }
        if (launch.Reader is not { Kind: not ShellLaunchReaderKind.Absent } selection)
            return await ReportFailureAsync("expected -c or a script file", 2)
                .ConfigureAwait(false);

        var reader = selection.ArgumentIndex;
        ReadOnlyMemory<byte> source;
        ShellValue argumentZero;
        var firstArgument = reader + 1;
        if (selection.Kind == ShellLaunchReaderKind.CommandString)
        {
            source = arguments[reader].Bytes;
            argumentZero = arguments.Count > firstArgument ? arguments[firstArgument]
                : command.ArgumentZeroOverride ?? ShellValue.FromText(command.CommandName);
            firstArgument++;
        }
        else
        {
            argumentZero = arguments[reader];
            if (!argumentZero.TryGetUtf8Text(out var text) || !RawShellPath.TryParse(text, out var path))
                return await ReportFailureAsync("invalid script path", 127).ConfigureAwait(false);

            var lookup = new FilePathLookup(path, command.CurrentDirectory, FileLinkFollowing.Follow);
            var opened = await this.OpenFileAsync(lookup, cancel).ConfigureAwait(false);
            if (opened.Error is { } error)
                return await ReportFailureAsync($"{text}: {error.MessageWithoutTerminator}",
                    error.Kind == OperationErrorKind.NotFound ? 127 : 126).ConfigureAwait(false);

            var descriptor = opened.FileDescriptor.GetValueOrDefault();
            BoundedReadResult? read = null;
            OperationError? closeError;
            try
            {
                read = await this.TryReadAllBytesAsync(descriptor, Parser.MaximumScriptBytes,
                    static _ => { }, childMemory, cancel).ConfigureAwait(false);
            }
            finally
            {
                closeError = await this.CloseOwnedDescriptorAsync(descriptor,
                    operationFailed: read is not BoundedReadResult.Complete).ConfigureAwait(false);
            }
            if (closeError is { } close)
                return await ReportFailureAsync($"{text}: {close.MessageWithoutTerminator}", 1).ConfigureAwait(false);
            if (read is BoundedReadResult.TooLarge)
                return await ReportFailureAsync(Parser.ScriptSizeLimitMessage, 2).ConfigureAwait(false);
            if (read is BoundedReadResult.Failed { Failure.Error: { } readError })
                return await ReportFailureAsync($"{text}: {readError.MessageWithoutTerminator}", 1).ConfigureAwait(false);
            source = read.GetContentOrThrow();
        }

        var script = new ParsedScript([new ScriptCommand(ShellSource.FromBytes(source))]);
        var child = ShellEvaluationStartup.CreateInherited(command, script, argumentZero, arguments.Skip(firstArgument).ToArray(), selection);
        try
        {
            var result = await new Engine().RunAsync(child, this, childMemory, cancel).ConfigureAwait(false);
            return new CommandExecutionResult.Completed(result.ExitCode);
        }
        finally { child.ReleaseFunctions(); }

        async Task<CommandExecutionResult> ReportFailureAsync(string detail, int status)
        {
            await this.WriteLineAsync(command.StdErr, $"{command.CommandName}: {detail}", cancel).ConfigureAwait(false);
            return new CommandExecutionResult.Completed(status);
        }
    }

    public override Task<PipeCreationResult> CreatePipeAsync(CancellationToken lifetime, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var pipe = new Pipe(new PipeOptions(useSynchronizationContext: false));
        var read = new FileDescriptor(Interlocked.Increment(ref _nextPipe));
        var write = new FileDescriptor(Interlocked.Increment(ref _nextPipe));
        _pipes[read] = new Endpoint(pipe, false, lifetime, MemoryBudget);
        _pipes[write] = new Endpoint(pipe, true, lifetime, MemoryBudget);
        return Task.FromResult(PipeCreationResult.Created(new PipeDescriptors(read, write)));
    }

    public override async Task<ReadablePipeCreationResult> CreateReadablePipeAsync(
        CancellationToken lifetimeToken, CancellationToken cancellationToken)
    {
        var result = await CreatePipeAsync(lifetimeToken, cancellationToken).ConfigureAwait(false);
        if (result.Descriptors is not { } pipe)
            return ReadablePipeCreationResult.Failed(result.Error.GetValueOrDefault());
        try
        {
            var path = new ShellPath("/process-input/" + pipe.Read.Id);
            lock (_pipeHandles)
            {
                var endpoint = _pipes[pipe.Read];
                (_readablePaths ??= new(StringComparer.Ordinal)).Add(path.Path, pipe.Read);
                endpoint.PublishedPath = path;
            }
            return ReadablePipeCreationResult.Created(pipe, path);
        }
        catch
        {
            try { await CloseDescriptorAsync(pipe.Read).ConfigureAwait(false); }
            finally { await CloseDescriptorAsync(pipe.Write).ConfigureAwait(false); }
            throw;
        }
    }

    public override ValueTask<FileOpenResult?> TryOpenReadablePipeAsync(FilePathLookup path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_pipeHandles)
        {
            if (_readablePaths?.TryGetValue(path.Path, out var descriptor) != true)
                return default;
            var endpoint = _pipes[descriptor];
            var alias = new FileDescriptor(Interlocked.Increment(ref _nextPipe));
            _pipes[alias] = endpoint;
            endpoint.Handles++;
            return ValueTask.FromResult<FileOpenResult?>(FileOpenResult.Opened(alias, readSize: null));
        }
    }

    public override async ValueTask<DescriptorWriteResult> WriteAsync(FileDescriptor descriptor, ReadOnlyMemory<byte> content, CancellationToken cancel)
    {
        if (descriptor.IsClosed) return DescriptorWriteResult.WriteFailure;
        if (!_pipes.TryGetValue(descriptor, out var endpoint))
            return await base.WriteAsync(descriptor, content, cancel).ConfigureAwait(false);
        if (!endpoint.IsWriter) return DescriptorWriteResult.WriteFailure;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, endpoint.Lifetime);
        var result = await endpoint.Pipe.Writer.WriteAsync(content, linked.Token).ConfigureAwait(false);
        return result.IsCompleted ? DescriptorWriteResult.Closed : DescriptorWriteResult.Open;
    }

    public override async ValueTask<DescriptorReadBuffer> ReadAsync(FileDescriptor descriptor, DescriptorReadRequest request, CancellationToken cancel)
    {
        if (!_pipes.TryGetValue(descriptor, out var endpoint))
            return await base.ReadAsync(descriptor, request, cancel).ConfigureAwait(false);
        if (endpoint.IsWriter) return DescriptorReadBuffer.Failure(ByteReadResult.ReadFailure);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, endpoint.Lifetime);
        var read = await endpoint.Pipe.Reader.ReadAtLeastAsync(request.MinimumBytes, linked.Token).ConfigureAwait(false);
        var buffer = read.Buffer;
        if (buffer.IsEmpty)
        {
            endpoint.Pipe.Reader.AdvanceTo(buffer.End);
            return DescriptorReadBuffer.EndOfFile;
        }
        var content = buffer.Slice(0, Math.Min(buffer.Length, request.MaximumBytes)).ToArray();
        endpoint.Pending = buffer;
        return endpoint.Owner.Borrow(content, ByteReadResult.Success(content.Length, read.IsCompleted && content.Length == buffer.Length), canRetain: true);
    }

    public override async Task<OperationError?> CloseDescriptorAsync(FileDescriptor descriptor)
    {
        Endpoint? endpoint;
        lock (_pipeHandles)
        {
            if (_pipes.TryRemove(descriptor, out endpoint))
            {
                if (endpoint.PublishedPath is { } path && _readablePaths?.GetValueOrDefault(path.Path) == descriptor)
                    _readablePaths.Remove(path.Path);
                if (--endpoint.Handles != 0)
                    return null;
            }
        }
        if (endpoint == null) return await base.CloseDescriptorAsync(descriptor).ConfigureAwait(false);
        if (endpoint.IsWriter) await endpoint.Pipe.Writer.CompleteAsync().ConfigureAwait(false);
        else await endpoint.Pipe.Reader.CompleteAsync().ConfigureAwait(false);
        return null;
    }

    private sealed class Endpoint
    {
        public Pipe Pipe { get; }
        public bool IsWriter { get; }
        public CancellationToken Lifetime { get; }
        public DescriptorReadBufferOwner Owner { get; }
        public ReadOnlySequence<byte> Pending { get; set; }
        public ShellPath? PublishedPath { get; set; }
        public int Handles { get; set; } = 1;
        public Endpoint(Pipe pipe, bool isWriter, CancellationToken lifetime, Memory.IMemoryBudget memory)
        {
            Pipe = pipe;
            IsWriter = isWriter;
            Lifetime = lifetime;
            Owner = new(count => pipe.Reader.AdvanceTo(Pending.GetPosition(count)), memory);
        }
    }
}
