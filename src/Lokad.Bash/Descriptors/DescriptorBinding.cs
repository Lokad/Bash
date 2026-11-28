namespace Lokad.Bash;

/// <summary>A borrowed handle and the file restrictions known to the shell.</summary>
internal readonly record struct DescriptorBinding(FileDescriptor Handle, bool IsWriteOnly)
{
    internal DescriptorBinding(FileDescriptor handle) : this(handle, IsWriteOnly: false) { }

    internal static DescriptorBinding Closed => new(FileDescriptor.Closed);

    internal bool IsReadOnly { get; init; }
    internal bool CannotRead => IsWriteOnly || Handle.IsClosed || Handle.IsWriteOnlyDevNull;
    internal bool CannotWrite => IsReadOnly || Handle.IsClosed || Handle.IsReadOnlyDevNull;

    internal DescriptorBinding WithHandle(FileDescriptor handle) => Handle == handle ? this : new(handle);
}
