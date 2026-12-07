using Lokad.Bash.Files;

namespace Lokad.Bash.Tests;

public sealed class WritableOpenFixtureTests
{
    [Theory]
    [InlineData((WritableFileOpenMode)127, FileCreationMode.OpenOrCreate, FileWriteRetention.AllowInMemory, "mode")]
    [InlineData(WritableFileOpenMode.WriteAppend, (FileCreationMode)127, FileWriteRetention.AllowInMemory, "creationMode")]
    [InlineData(WritableFileOpenMode.WriteAppend, FileCreationMode.OpenOrCreate, (FileWriteRetention)127, "retention")]
    public async Task InvalidModesAreRejectedBeforeCancellationOrOpenObservation(
        WritableFileOpenMode mode, FileCreationMode creationMode, FileWriteRetention retention, string parameter)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var visitor = new TestOperationVisitor([]);
        await using var filesystem = new MockFileSystem();
        var beforeOpen = new List<ShellPath>();
        filesystem.BeforeWritableOpen = beforeOpen.Add;
        var path = new FilePathLookup(FileDescriptor.DevNullPath, FileLinkFollowing.Follow);

        Assert.Throws<ArgumentOutOfRangeException>(parameter, () =>
        {
            _ = visitor.OpenWritableFileAsync(path, mode, creationMode, retention, cancellation.Token);
        });
        Assert.Throws<ArgumentOutOfRangeException>(parameter, () =>
        {
            _ = filesystem.OpenWritableFileAsync(path, mode, creationMode, retention, cancellation.Token);
        });

        Assert.Empty(visitor.WritableOpenRequests);
        Assert.Empty(beforeOpen);
    }

    [Fact]
    public async Task CreateNewCollidesWithTheNullDevice()
    {
        var visitor = new TestOperationVisitor([]);
        await using var filesystem = new MockFileSystem();
        filesystem.AddDirectory("/dev");
        var path = new FilePathLookup(FileDescriptor.DevNullPath, FileLinkFollowing.Follow);
        var beforeOpen = new List<ShellPath>();
        filesystem.BeforeWritableOpen = beforeOpen.Add;

        var recorded = await visitor.OpenWritableFileAsync(path, WritableFileOpenMode.WriteTruncate, FileCreationMode.CreateNew,
            FileWriteRetention.AllowInMemory, CancellationToken.None);
        var opened = await filesystem.OpenWritableFileAsync(path, WritableFileOpenMode.WriteTruncate, FileCreationMode.CreateNew,
            FileWriteRetention.AllowInMemory, CancellationToken.None);

        Assert.Equal((path, WritableFileOpenMode.WriteTruncate, FileCreationMode.CreateNew, FileWriteRetention.AllowInMemory),
            Assert.Single(visitor.WritableOpenRequests));
        Assert.Equal(FileDescriptor.DevNullPath, Assert.Single(beforeOpen));
        foreach (var result in new[] { recorded, opened })
        {
            Assert.Equal(FileOpenOutcome.Failed, result.Outcome);
            Assert.Equal(OperationErrorKind.AlreadyExists, result.Error?.Kind);
            Assert.Equal("File exists\n", result.Error?.Message);
            Assert.Null(result.FileDescriptor);
        }
        Assert.Equal(0, filesystem.OpenFileCount);
    }

    [Theory]
    [InlineData(WritableFileOpenMode.WriteTruncate, true)]
    [InlineData(WritableFileOpenMode.WriteAppend, true)]
    [InlineData(WritableFileOpenMode.ReadWrite, false)]
    public async Task WritableNullDeviceRetainsTheRequestedAccess(WritableFileOpenMode mode, bool writeOnly)
    {
        var visitor = new TestOperationVisitor([]);
        await using var filesystem = new MockFileSystem();
        filesystem.AddDirectory("/dev");
        var path = new FilePathLookup(FileDescriptor.DevNullPath, FileLinkFollowing.Follow);

        var recorded = await visitor.OpenWritableFileAsync(path, mode, FileCreationMode.OpenOrCreate,
            FileWriteRetention.ReleaseOnClose, CancellationToken.None);
        var opened = await filesystem.OpenWritableFileAsync(path, mode, FileCreationMode.OpenExisting,
            FileWriteRetention.AllowInMemory, CancellationToken.None);

        Assert.Equal((path, mode, FileCreationMode.OpenOrCreate, FileWriteRetention.ReleaseOnClose),
            Assert.Single(visitor.WritableOpenRequests));
        foreach (var result in new[] { recorded, opened })
        {
            Assert.Equal(FileOpenOutcome.Opened, result.Outcome);
            Assert.Null(result.ReadSize);
            var descriptor = Assert.IsType<FileDescriptor>(result.FileDescriptor);
            Assert.True(descriptor.IsDevNull);
            Assert.False(descriptor.IsReadOnlyDevNull);
            Assert.Equal(writeOnly, descriptor.IsWriteOnlyDevNull);
        }
        Assert.Equal(0, filesystem.OpenFileCount);
    }

    [Fact]
    public async Task OnlyTheFilesystemRecognizesAResolvedNullDeviceSpelling()
    {
        var visitor = new TestOperationVisitor([]);
        visitor.EnqueueOpenFileDescriptor(55);
        await using var filesystem = new MockFileSystem();
        filesystem.AddDirectory("/dev");
        var path = new FilePathLookup(RawShellPath.Parse("/dev/./null"), ShellPath.Root, FileLinkFollowing.Follow);

        var recorded = await visitor.OpenWritableFileAsync(path, WritableFileOpenMode.ReadWrite, FileCreationMode.OpenOrCreate,
            FileWriteRetention.AllowInMemory, CancellationToken.None);
        var opened = await filesystem.OpenWritableFileAsync(path, WritableFileOpenMode.ReadWrite, FileCreationMode.OpenOrCreate,
            FileWriteRetention.AllowInMemory, CancellationToken.None);

        Assert.Same(path, Assert.Single(visitor.WritableOpenRequests).Path);
        Assert.Equal(new FileDescriptor(55), recorded.FileDescriptor);
        Assert.Equal(FileDescriptor.DevNull, opened.FileDescriptor);
        Assert.Equal(0, filesystem.OpenFileCount);
    }

    [Fact]
    public async Task BeforeOpenCancellationPreventsCreatingTheFile()
    {
        using var cancellation = new CancellationTokenSource();
        var visitor = new TestOperationVisitor([]);
        await using var filesystem = new MockFileSystem();
        var path = new FilePathLookup(new ShellPath("/new-file"), FileLinkFollowing.Follow);
        var beforeOpen = new List<ShellPath>();
        filesystem.BeforeWritableOpen = name =>
        {
            beforeOpen.Add(name);
            cancellation.Cancel();
        };

        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            _ = filesystem.OpenWritableFileAsync(path, WritableFileOpenMode.WriteTruncate, FileCreationMode.CreateNew,
                FileWriteRetention.AllowInMemory, cancellation.Token);
        });

        Assert.Equal(new ShellPath("/new-file"), Assert.Single(beforeOpen));
        Assert.False(filesystem.FileExists("/new-file"));
        Assert.Equal(0, filesystem.OpenFileCount);
        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            _ = visitor.OpenWritableFileAsync(path, WritableFileOpenMode.WriteTruncate, FileCreationMode.CreateNew,
                FileWriteRetention.AllowInMemory, cancellation.Token);
        });
        Assert.Empty(visitor.WritableOpenRequests);
    }
}
