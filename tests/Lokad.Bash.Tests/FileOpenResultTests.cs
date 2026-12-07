using Lokad.Bash.Files;

namespace Lokad.Bash.Tests;

public sealed class FileOpenResultTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(long.MaxValue)]
    public void OpenedRetainsDescriptorAndOptionalSizeWithoutAnError(long? size)
    {
        var result = FileOpenResult.Opened(FileDescriptor.StdIn, size);

        Assert.Equal(FileOpenOutcome.Opened, result.Outcome);
        Assert.Equal(FileDescriptor.StdIn, result.FileDescriptor);
        Assert.Equal(size, result.ReadSize);
        Assert.Null(result.Error);
    }

    [Fact]
    public void DefaultIsAnUnknownFailureWithADiagnostic()
    {
        var result = default(FileOpenResult);

        Assert.Equal(FileOpenOutcome.Failed, result.Outcome);
        Assert.Null(result.FileDescriptor);
        Assert.Null(result.ReadSize);
        Assert.Equal(OperationErrorKind.Unknown, result.Error?.Kind);
        Assert.Equal("Cannot open file\n", result.Error?.Message);
    }

    [Fact]
    public void FailedRetainsTheDiagnosticWithoutADescriptorOrSize()
    {
        var error = new OperationError("provider refused\r\n") { Kind = OperationErrorKind.PermissionDenied };
        var result = FileOpenResult.Failed(error);

        Assert.Equal(FileOpenOutcome.Failed, result.Outcome);
        Assert.Equal(error, result.Error);
        Assert.Null(result.FileDescriptor);
        Assert.Null(result.ReadSize);
    }

    [Fact]
    public void OpenedRejectsNegativeSizes()
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            FileOpenResult.Opened(FileDescriptor.StdIn, readSize: -1));

        Assert.Equal("readSize", error.ParamName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamWritePreservesOpenDiagnosticWithoutReadingInput(bool explicitError)
    {
        var host = new TestOperationVisitor([]);
        var path = new FilePathLookup(new ShellPath("/file"), FileLinkFollowing.Follow);
        var error = explicitError
            ? new OperationError("Sample destination refusal\r\n") { Kind = OperationErrorKind.PermissionDenied }
            : new OperationError("Cannot open file\n");
        host.EnqueueFileOpenResult(explicitError ? FileOpenResult.Failed(error) : default);
        using var content = new MemoryStream([0xff, 13, 10]);

        var result = await host.WriteFileAsync(path, content, FileCreationMode.OpenOrCreate, CancellationToken.None);

        Assert.Equal(error, result);
        Assert.Equal(0, content.Position);
        Assert.Empty(host.CloseRequests);
    }

    [Fact]
    public void OpenedRejectsClosedDescriptorAndKeepsNullDeviceAccessMode()
    {
        Assert.Throws<ArgumentException>("fileDescriptor", () => FileOpenResult.Opened(FileDescriptor.Closed, null));
        var readOnly = FileDescriptor.ForDevNull(FileOpenMode.Read);
        Assert.Equal(readOnly, FileOpenResult.Opened(readOnly, 0).FileDescriptor);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(int.MinValue, 11)]
    [InlineData(10, int.MinValue)]
    [InlineData(10, 10)]
    [InlineData(10, int.MaxValue)]
    public void CreatedPipeRequiresDistinctOpenPipeEndpoints(int read, int write) =>
        Assert.Throws<ArgumentException>("descriptors", () => PipeCreationResult.Created(new PipeDescriptors(read, write)));
}
