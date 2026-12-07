using Lokad.Bash.Files;

namespace Lokad.Bash.Tests;

internal static class WritableOpenFixture
{
    internal static void ValidateModes(WritableFileOpenMode mode, FileCreationMode creationMode, FileWriteRetention retention)
    {
        if (mode is not (WritableFileOpenMode.WriteTruncate or WritableFileOpenMode.WriteAppend or WritableFileOpenMode.ReadWrite))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (creationMode is not (FileCreationMode.OpenOrCreate or FileCreationMode.CreateNew or FileCreationMode.OpenExisting))
            throw new ArgumentOutOfRangeException(nameof(creationMode));
        if (retention is not (FileWriteRetention.AllowInMemory or FileWriteRetention.ReleaseOnClose))
            throw new ArgumentOutOfRangeException(nameof(retention));
    }

    internal static FileOpenResult OpenNullDevice(WritableFileOpenMode mode, FileCreationMode creationMode) =>
        creationMode == FileCreationMode.CreateNew
            ? FileOpenResult.Failed(new OperationError("File exists\n") { Kind = OperationErrorKind.AlreadyExists })
            : FileOpenResult.Opened(FileDescriptor.ForWritableDevNull(mode), readSize: null);
}
