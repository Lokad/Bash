using Lokad.Bash.Files;

namespace Lokad.Bash.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleLoggingCollection
{
    public const string Name = "Console logging";
}

[Collection(ConsoleLoggingCollection.Name)]
public sealed class LoggingBashHostTests
{
    [Fact]
    public async Task CloseLogsItsEndAfterTheHostSettles()
    {
        using var output = new CapturedConsole();
        var visitor = new TestOperationVisitor([]);
        var host = new LoggingBashHost(visitor);
        var descriptor = new FileDescriptor(71);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        visitor.EnqueueCloseDescriptorTask(completion.Task);

        var closing = host.CloseDescriptorAsync(descriptor);
        OperationError? closeError;
        try
        {
            Assert.False(closing.IsCompleted);
            Assert.Equal([descriptor], visitor.CloseRequests);
            Assert.Equal("IBashHost.CloseDescriptorAsync start", Assert.Single(output.Lines));
        }
        finally
        {
            completion.SetResult();
            closeError = await closing;
        }

        Assert.Null(closeError);
        AssertTimedEnd(output, "CloseDescriptorAsync");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ClosePreservesItsOutcomeWhenLoggingThrows(bool closeThrows, bool closeRejected)
    {
        using var output = new CapturedConsole(static _ => true);
        var visitor = new TestOperationVisitor([]);
        var host = new LoggingBashHost(visitor);
        var descriptor = new FileDescriptor(72);
        var closeFailure = new IOException("close failed");
        var closeError = new OperationError("close rejected\n");
        if (closeThrows)
            visitor.EnqueueCloseDescriptorException(closeFailure);
        else if (closeRejected)
            visitor.EnqueueCloseDescriptorResult(closeError);
        else
            visitor.EnqueueCloseDescriptor();

        if (closeThrows)
            Assert.Same(closeFailure, await Assert.ThrowsAsync<IOException>(() => host.CloseDescriptorAsync(descriptor)));
        else if (closeRejected)
            Assert.Equal(closeError, await host.CloseDescriptorAsync(descriptor));
        else
            Assert.Same(output.StartFailure, await Assert.ThrowsAsync<InvalidOperationException>(() => host.CloseDescriptorAsync(descriptor)));

        Assert.Equal([descriptor], visitor.CloseRequests);
        Assert.Equal("IBashHost.CloseDescriptorAsync start", output.Lines[0]);
        AssertTimedEnd(output, "CloseDescriptorAsync");
    }

    [Fact]
    public async Task FailedEndLogClosesAnOpenResultAndPreservesTheLogFailure()
    {
        using var output = new CapturedConsole(static line => line.StartsWith("IBashHost.OpenWritableFileAsync end (", StringComparison.Ordinal));
        var visitor = new TestOperationVisitor([]);
        var host = new LoggingBashHost(visitor);
        var descriptor = new FileDescriptor(73);
        visitor.EnqueueOpenFileDescriptor(descriptor.Id);
        visitor.EnqueueCloseDescriptorException(new IOException("discard close failed"));
        var path = new FilePathLookup(new ShellPath("/file"), FileLinkFollowing.Follow);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.OpenWritableFileAsync(path,
            WritableFileOpenMode.WriteTruncate, FileCreationMode.OpenOrCreate, FileWriteRetention.AllowInMemory, CancellationToken.None));

        Assert.Same(output.EndFailure, error);
        Assert.Equal(path, Assert.Single(visitor.WritableOpenRequests).Path);
        Assert.Equal([descriptor], visitor.CloseRequests);
        Assert.Equal("IBashHost.OpenWritableFileAsync start", output.Lines[0]);
        AssertTimedEnd(output, "OpenWritableFileAsync");
    }

    [Fact]
    public async Task FailedEndLogPreservesTheOriginalOpenException()
    {
        using var output = new CapturedConsole(static line => line.StartsWith("IBashHost.OpenWritableFileAsync end (", StringComparison.Ordinal));
        var visitor = new TestOperationVisitor([]);
        var host = new LoggingBashHost(visitor);
        var openFailure = new IOException("open failed");
        visitor.EnqueueFileOpenTask(Task.FromException<FileOpenResult>(openFailure));
        var path = new FilePathLookup(new ShellPath("/file"), FileLinkFollowing.Follow);

        var error = await Assert.ThrowsAsync<IOException>(() => host.OpenWritableFileAsync(path,
            WritableFileOpenMode.WriteTruncate, FileCreationMode.OpenOrCreate, FileWriteRetention.AllowInMemory, CancellationToken.None));

        Assert.Same(openFailure, error);
        Assert.Equal(path, Assert.Single(visitor.WritableOpenRequests).Path);
        Assert.Empty(visitor.CloseRequests);
        Assert.Equal("IBashHost.OpenWritableFileAsync start", output.Lines[0]);
        AssertTimedEnd(output, "OpenWritableFileAsync");
    }

    private static void AssertTimedEnd(CapturedConsole output, string operation)
    {
        Assert.Equal(2, output.Lines.Count);
        var prefix = $"IBashHost.{operation} end (";
        var line = output.Lines[1];
        Assert.StartsWith(prefix, line);
        Assert.EndsWith(")", line);
        Assert.True(TimeSpan.TryParse(line.AsSpan(prefix.Length, line.Length - prefix.Length - 1), out var elapsed));
        Assert.True(elapsed >= TimeSpan.Zero);
    }

    private sealed class CapturedConsole : StringWriter
    {
        private readonly TextWriter _previous = Console.Out;
        private readonly Predicate<string>? _fail;

        public CapturedConsole(Predicate<string>? fail = null)
        {
            _fail = fail;
            Console.SetOut(this);
        }

        public List<string> Lines { get; } = [];
        public InvalidOperationException StartFailure { get; } = new("start log failed");
        public InvalidOperationException EndFailure { get; } = new("end log failed");

        public override void WriteLine(string? value)
        {
            if (value is not { } line)
                return;
            Lines.Add(line);
            if (_fail?.Invoke(line) == true)
                throw line.EndsWith(" start", StringComparison.Ordinal) ? StartFailure : EndFailure;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Console.SetOut(_previous);
            base.Dispose(disposing);
        }
    }
}
