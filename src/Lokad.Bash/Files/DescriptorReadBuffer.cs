using System;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Files;

/// <summary>A borrowed byte buffer whose consumed prefix is committed on disposal.</summary>
/// <remarks>
/// Content is valid only until disposal. Consume marks an absolute prefix, never moving backward.
/// Dispose before awaiting another operation on this descriptor. Disposal without consumption leaves
/// all bytes available. Copies share the same borrow; disposing one retires them all.
/// Consumers serialize access to the borrow; disposal of stale copies is harmless.
/// </remarks>
public readonly struct DescriptorReadBuffer : IDisposable
{
    private readonly DescriptorReadBufferOwner? _owner;
    private readonly long _generation;
    private readonly ReadOnlyMemory<byte> _content;
    private readonly bool _canRetain;

    /// <summary>Pairs a borrow's content with its exact byte-read outcome.</summary>
    /// <remarks>Providers use <see cref="DescriptorReadBufferOwner.Borrow"/> to start a borrow, or
    /// <see cref="EndOfFile"/> and <see cref="Failure"/> for results without an owner.
    /// An owner and generation supplied here must identify the active borrow for these bytes.</remarks>
    public DescriptorReadBuffer(DescriptorReadBufferOwner? owner, long generation,
        ReadOnlyMemory<byte> content, ByteReadResult result, bool canRetain)
    {
        if (content.Length != result.BytesRead)
            throw new ArgumentException("The read outcome must describe the offered bytes.", nameof(result));
        if (owner == null && !content.IsEmpty)
            throw new ArgumentException("Nonempty content requires a read buffer owner.", nameof(owner));
        _owner = owner;
        _generation = generation;
        _content = content;
        Result = result;
        _canRetain = canRetain;
    }

    /// <summary>The offered bytes, valid until disposal. Use Retain for a longer lifetime.</summary>
    public ReadOnlyMemory<byte> Content
    {
        get
        {
            _owner?.Validate(_generation);
            return _content;
        }
    }

    /// <summary>The outcome at the end of the offered data, independent of consumption.</summary>
    public ByteReadResult Result { get; }

    internal bool CanRetain => _canRetain;

    /// <summary>Retains an immutable prefix past disposal, copying only when the provider reuses its storage.</summary>
    public ReadOnlyMemory<byte> Retain(int length)
    {
        if (_owner is not { } owner)
            return _content[..length];
        if (_canRetain)
            return owner.RetainPrefix(_generation, _content, length);

        var content = Content[..length];
        var copy = ScopedMemory.Allocate(length, owner.MemoryBudget);
        content.CopyTo(copy);
        return copy;
    }

    /// <summary>Marks the length of the prefix to commit on disposal.</summary>
    public void Consume(int byteCount)
    {
        if ((uint)byteCount > (uint)_content.Length)
            throw new ArgumentOutOfRangeException(nameof(byteCount));
        _owner?.Consume(_generation, byteCount);
    }

    /// <summary>Commits the marked prefix and releases ownership once, without cancellation.</summary>
    /// <remarks>Attempts every release callback and propagates the first exception.</remarks>
    public void Dispose() => _owner?.Release(_generation);

    public bool HasOwner => _owner != null;
    public IMemoryBudget MemoryBudget => _owner?.MemoryBudget
        ?? throw new InvalidOperationException("A nonempty read buffer requires an owner.");
    public (DescriptorReadBufferOwner? Owner, long Offset) Position => (_owner, _owner?.Position ?? 0);

    /// <summary>Registers a synchronous callback to run after this borrow's commit attempt.</summary>
    public void ReleaseWith(Action release) => _owner?.ReleaseWith(_generation, release);

    /// <summary>Normal EOF without bytes or an outstanding borrow.</summary>
    public static DescriptorReadBuffer EndOfFile => default;

    /// <summary>A descriptor failure without bytes or an outstanding borrow.</summary>
    public static DescriptorReadBuffer Failure(ByteReadResult failure)
    {
        if (!failure.IsError || failure.BytesRead != 0)
            throw new ArgumentException("An empty failure must contain no bytes.", nameof(failure));
        return new DescriptorReadBuffer(null, 0, ReadOnlyMemory<byte>.Empty, failure, canRetain: true);
    }
}
