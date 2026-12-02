using System;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Helpers;

/// <summary> Builds a contiguous byte buffer that grows as data is appended. </summary>
/// <remarks>Governed owners reserve capacity and replacement overlap before allocation.</remarks>
public sealed class ByteMemoryBuilder : IDisposable, IByteMemoryWriter
{
    public const int MaxMemoryBuilderBytes = 0x7FFFFFC7; // CLR byte-array representation limit.
    public const int DefaultCapacity = 256;

    private IMemoryReservation? _reservation;
    private IMemoryBudget? _memoryBudget;
    private readonly MemoryCapacity? _prepaidMemory;
    private readonly bool _ownsPrepaidBacking;
    private readonly int _expectedLength;

    /// <summary> Stores the backing buffer for appended bytes. </summary>
    private byte[] _buffer;

    /// <summary> Tracks the number of bytes written into <see cref="_buffer"/>. </summary>
    private int _length;

    /// <summary>
    /// Creates a buffer without an internal memory reservation.
    /// </summary>
    /// <param name="capacity">Initial capacity for the backing buffer.</param>
    /// <remarks>Runtime callers admit the backing storage and any replacement overlap under their own owner.</remarks>
    public static ByteMemoryBuilder CreateUnaccounted(int capacity) => new(capacity);

    private ByteMemoryBuilder(int capacity)
    {
        _buffer = capacity > 0 ? new byte[capacity] : [];
    }

    /// <summary>Reserves backing capacity from the shared allowance before allocation.</summary>
    public ByteMemoryBuilder(int capacity, IMemoryBudget memoryBudget)
    {
        _memoryBudget = memoryBudget;
        _reservation = memoryBudget.Reserve((long)Math.Max(0, capacity));
        try { _buffer = capacity > 0 ? new byte[capacity] : []; }
        catch { _reservation?.Dispose(); throw; }
    }

    /// <summary>Caps geometric growth at the expected final length when it can fit the append.</summary>
    /// <remarks>Use zero when the final length is unknown.</remarks>
    internal ByteMemoryBuilder(IMemoryBudget memoryBudget, int expectedLength) : this(0, memoryBudget)
    {
        _expectedLength = expectedLength;
    }

    /// <summary>Spends a caller-owned allowance; snapshots remain charged until that owner resets it.</summary>
    public ByteMemoryBuilder(int capacity, MemoryCapacity prepaidMemory)
        : this(capacity, prepaidMemory, ownsPrepaidBacking: false) { }

    /// <summary>Builds a value whose backing is private until final publication.</summary>
    internal static ByteMemoryBuilder CreateForPublication(int capacity, MemoryCapacity? memory) => memory == null
        ? CreateUnaccounted(capacity) : new ByteMemoryBuilder(capacity, memory, ownsPrepaidBacking: true);

    private ByteMemoryBuilder(int capacity, MemoryCapacity prepaidMemory, bool ownsPrepaidBacking)
    {
        _prepaidMemory = prepaidMemory;
        _ownsPrepaidBacking = ownsPrepaidBacking;
        prepaidMemory.Grow(PrepaidBackingBytes(Math.Max(0, capacity)));
        _buffer = capacity > 0 ? new byte[capacity] : [];
    }

    /// <summary>Releases accounting only when the buffer and its unpublished content are discarded.</summary>
    public void Dispose()
    {
        ReleasePrivateBacking();
        _buffer = [];
        _length = 0;
        _reservation?.Dispose();
        _reservation = null;
    }

    /// <summary>Assigns a new output owner to an empty, unbound builder.</summary>
    internal void BindEmpty(IMemoryBudget memoryBudget)
    {
        if (_buffer.Length != 0 || _reservation != null || _memoryBudget != null || _prepaidMemory != null)
            throw new InvalidOperationException("The byte buffer already has an owner or backing storage.");

        _reservation = memoryBudget.Reserve(0);
        _memoryBudget = memoryBudget;
    }

    /// <summary>Releases unpublished storage and forgets the invocation's owner.</summary>
    internal void Unbind()
    {
        Dispose();
        _memoryBudget = null;
    }

    private long PrepaidBackingBytes(int capacity) =>
        _ownsPrepaidBacking ? MemoryCapacity.ArrayBackingBytes<byte>(capacity) : capacity;

    private void ReleasePrivateBacking()
    {
        if (_ownsPrepaidBacking && _prepaidMemory is { } prepaid && _buffer.Length != 0)
            prepaid.Resize(prepaid.Bytes - PrepaidBackingBytes(_buffer.Length));
    }

    /// <summary>
    /// Gets the number of bytes written into the buffer.
    /// </summary>
    public int Length => _length;

    /// <summary>Gets retained backing capacity, including unused space after truncation.</summary>
    public int Capacity => _buffer.Length;

    internal IMemoryBudget? Budget => _memoryBudget ?? _prepaidMemory?.Budget;

    /// <summary>Provides writable payload while the caller still owns the buffer.</summary>
    internal Span<byte> WrittenSpan => _buffer.AsSpan(0, _length);

    /// <summary> Appends a span of bytes to the buffer. </summary>
    /// <param name="bytes">The bytes to append.</param>
    public ByteMemoryBuilder Append(ReadOnlySpan<byte> bytes)
    {
        Append(bytes, exactCapacity: false);
        return this;
    }

    /// <summary>Appends bytes, optionally growing without spare capacity when the final length is known.</summary>
    internal void Append(ReadOnlySpan<byte> bytes, bool exactCapacity)
    {
        if (!TryAppend(bytes, int.MaxValue, exactCapacity))
            throw new LimitExceededException();
    }

    /// <summary> Appends a memory block of bytes to the buffer. </summary>
    /// <param name="bytes">The bytes to append.</param>
    public ByteMemoryBuilder Append(ReadOnlyMemory<byte> bytes) => Append(bytes.Span);

    /// <summary> Appends a single byte to the buffer. </summary>
    /// <param name="value">The byte to append.</param>
    public ByteMemoryBuilder Append(byte value)
    {
        if (!TryAppend(value, int.MaxValue))
            throw new LimitExceededException();
        return this;
    }

    // Display keeps its previous payload limit; ordinary appends may fill existing
    // capacity. Parser/export writers apply their own smaller bounds.
    public bool TryAppend(ReadOnlySpan<byte> bytes) => TryAppend(bytes, MaxMemoryBuilderBytes - 1, exactCapacity: false);

    public bool TryAppend(byte value) => TryAppend(value, MaxMemoryBuilderBytes - 1);

    /// <summary>Preflights display bytes before allocating encoded names or diagnostics.</summary>
    public bool CanAppend(int count) => CanAppend(count, MaxMemoryBuilderBytes - 1);

    private bool TryAppend(ReadOnlySpan<byte> bytes, int maximumLength, bool exactCapacity)
    {
        if (!CanAppend(bytes.Length, maximumLength))
            return false;
        if (bytes.IsEmpty)
            return true;

        EnsureCapacity(_length + bytes.Length, exactCapacity);
        bytes.CopyTo(_buffer.AsSpan(_length));
        _length += bytes.Length;
        return true;
    }

    private bool TryAppend(byte value, int maximumLength)
    {
        if (!CanAppend(1, maximumLength))
            return false;

        EnsureCapacity(_length + 1, exactCapacity: false);
        _buffer[_length++] = value;
        return true;
    }

    public bool TryAppend(int count, byte value)
    {
        if (!CanAppend(count))
            return false;

        AppendSpan(count).Fill(value);
        return true;
    }

    private bool CanAppend(int count, int maximumLength) => count >= 0 && count <= maximumLength - _length;

    bool IByteMemoryWriter.TryAppend(ReadOnlySpan<byte> bytes) => TryAppend(bytes);
    bool IByteMemoryWriter.TryAppend(byte value) => TryAppend(value);
    bool IByteMemoryWriter.TryAppend(int count, byte value) => TryAppend(count, value);

    /// <summary>
    /// Reserves appended bytes and returns the writable slice to fill.
    /// </summary>
    /// <remarks>The returned span is already part of the written payload.</remarks>
    /// <param name="length">The number of bytes to append.</param>
    public Span<byte> AppendSpan(int length) => AppendSpan(length, exactCapacity: false);

    internal Span<byte> AppendSpan(int length, bool exactCapacity)
    {
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));

        EnsureCapacity(checked(_length + length), exactCapacity);
        var span = _buffer.AsSpan(_length, length);
        _length += length;
        return span;
    }

    /// <summary>Opens space at the start of a completed record for its late-bound prefix.</summary>
    internal Span<byte> PrependSpan(int length)
    {
        var previousLength = _length;
        AppendSpan(length);
        _buffer.AsSpan(0, previousLength).CopyTo(_buffer.AsSpan(length));
        return _buffer.AsSpan(0, length);
    }

    /// <summary>
    /// Truncates the written payload to an earlier length.
    /// </summary>
    /// <param name="length">The new written length.</param>
    public void Truncate(int length)
    {
        if (length < 0 || length > _length)
            throw new ArgumentOutOfRangeException(nameof(length));

        _length = length;
    }

    /// <summary>
    /// Returns the written portion of the backing buffer.
    /// </summary>
    public ReadOnlyMemory<byte> ToMemory() => _length == 0
        ? ReadOnlyMemory<byte>.Empty
        : new ReadOnlyMemory<byte>(_buffer, 0, _length);

    /// <summary>Retains the written bytes under the destination allowance, compacting oversized backing.</summary>
    internal ReadOnlyMemory<byte> ToCompactMemory(MemoryCapacity? memory) => ToCompactMemory(start: 0, memory);

    internal ReadOnlyMemory<byte> ToCompactMemory(int start, MemoryCapacity? memory)
    {
        var written = ToMemory()[start..];
        if (written.IsEmpty)
            return written;
        if (_buffer.Length <= 2L * written.Length)
        {
            if (!ReferenceEquals(_prepaidMemory, memory))
                memory?.Grow(MemoryCapacity.ArrayBackingBytes<byte>(_buffer.Length));
            return written;
        }
        memory?.Grow(MemoryCapacity.ArrayBackingBytes<byte>(written.Length));
        return written.ToArray();
    }

    /// <summary>Finishes publication to the prepaid owner and releases an unused private backing.</summary>
    internal ReadOnlyMemory<byte> TakeCompactMemory()
    {
        var result = ToCompactMemory(_prepaidMemory);
        if (result.IsEmpty || !result.Equals(ToMemory()))
            Dispose();
        else
            _ = DetachSnapshot();
        return result;
    }

    /// <summary>
    /// Ensures the backing buffer can hold the requested capacity.
    /// </summary>
    private void EnsureCapacity(int capacity, bool exactCapacity)
    {
        if (!TryEnsureCapacity(capacity, exactCapacity))
            throw new MemoryBudgetExceededException();
    }

    /// <summary>Admits replacement overlap before growing, leaving content unchanged on refusal.</summary>
    public bool TryEnsureCapacity(int capacity) => TryEnsureCapacity(capacity, exactCapacity: false);

    internal bool TryEnsureCapacity(int capacity, bool exactCapacity)
    {
        if (capacity <= _buffer.Length) return true;
        if (capacity >= MaxMemoryBuilderBytes)
            throw new LimitExceededException();

        var newSize = exactCapacity ? capacity : CapacityForLength(capacity);
        return TryReplaceBuffer(newSize, WrittenSpan, destinationStart: 0);
    }

    /// <summary>Moves an exclusively owned range to the end of the backing buffer.</summary>
    /// <remarks>On success, <see cref="Length"/> is the backing capacity. The caller tracks the active start.
    /// On allowance refusal, the buffer and length stay intact.</remarks>
    internal bool TryRightAlign(int start, int minimumCapacity)
    {
        var active = WrittenSpan[start..];
        if (minimumCapacity > _buffer.Length)
        {
            var capacity = CapacityForLength(minimumCapacity);
            if (!TryReplaceBuffer(capacity, active, capacity - active.Length))
                return false;
        }
        else
            active.CopyTo(_buffer.AsSpan(_buffer.Length - active.Length));
        _length = _buffer.Length;
        return true;
    }

    private bool TryReplaceBuffer(int newSize, ReadOnlySpan<byte> previous, int destinationStart)
    {
        // Reserve the replacement before allocating: the old array still exists during growth.
        // A prepaid builder can release the old backing once it has no readers.
        _reservation ??= _memoryBudget?.Reserve(0);
        var previousBytes = _reservation?.Bytes ?? 0;
        var prepaid = _prepaidMemory;
        var previousPrepaidBytes = prepaid?.Bytes ?? 0;
        if (prepaid != null && !prepaid.TryResize(checked(previousPrepaidBytes + PrepaidBackingBytes(newSize))))
            return false;
        if (_reservation is { } reservation && !reservation.TryResize(previousBytes + newSize))
            return false;
        try
        {
            var replacement = new byte[newSize];
            previous.CopyTo(replacement.AsSpan(destinationStart));
            ReleasePrivateBacking();
            _buffer = replacement;
        }
        catch
        {
            prepaid?.Resize(previousPrepaidBytes);
            _reservation?.Resize(previousBytes);
            throw;
        }
        _reservation?.Resize((long)newSize);
        return true;
    }

    /// <summary>Returns the backing capacity an ordinary append needs for the given final length.</summary>
    internal int CapacityForLength(int length)
    {
        if (length <= _buffer.Length)
            return _buffer.Length;
        if (length >= MaxMemoryBuilderBytes)
            throw new LimitExceededException();
        var capacity = _buffer.Length == 0 ? 16 : _buffer.Length;
        while (capacity < length)
            capacity = (int)Math.Min(MaxMemoryBuilderBytes, 2L * capacity);
        return length <= _expectedLength ? Math.Min(capacity, _expectedLength) : capacity;
    }

    /// <summary>Leaves the backing array charged to the enclosing scope until that scope is disposed.</summary>
    /// <remarks>
    /// For a governed builder, supply a caller-owned <see cref="IMemoryScope"/> or prepaid capacity backed by one.
    /// Keep that scope alive until every consumer of the detached snapshot finishes.
    /// </remarks>
    public ReadOnlyMemory<byte> DetachSnapshot()
    {
        var bytes = _buffer;
        var length = _length;
        _buffer = [];
        _length = 0;
        _reservation = null;
        return bytes.AsMemory(0, length);
    }

    /// <summary>Identifies buffer exhaustion without masking unrelated unsupported operations.</summary>
    public sealed class LimitExceededException() : NotSupportedException("Byte buffer exceeds the CLR array length limit");
}
