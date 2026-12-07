using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Unicode;
using System.Threading;
using Lokad.Bash.Helpers;

namespace Lokad.Bash;

/// <summary>Immutable shell data whose bytes need not form valid UTF-8.</summary>
public readonly struct ShellValue : IEquatable<ShellValue>
{
    private readonly ReadOnlyMemory<byte> _bytes;

    private ShellValue(ReadOnlyMemory<byte> bytes)
    {
        _bytes = bytes;
    }

    /// <summary>Gets the empty value.</summary>
    public static ShellValue Empty => default;

    /// <summary>Orders shell data lexicographically by unsigned bytes, independently of culture.</summary>
    public static IComparer<ShellValue> ByteOrder { get; } =
        Comparer<ShellValue>.Create((left, right) => ByteMemoryComparer.Compare(left.Bytes.Span, right.Bytes.Span));

    /// <summary>Gets the value bytes without text conversion.</summary>
    public ReadOnlyMemory<byte> Bytes => _bytes;

    /// <summary>Gets whether the value contains no bytes.</summary>
    public bool IsEmpty => _bytes.IsEmpty;

    /// <summary>Gets the backing capacity when a caller can retain this array slice as a compact value.</summary>
    internal bool TryGetCompactArrayCapacity(out int capacity)
    {
        if (MemoryMarshal.TryGetArray(_bytes, out var slice) && slice.Array is { } array
            && array.Length <= 2L * _bytes.Length && _bytes.Equals((ReadOnlyMemory<byte>)slice.AsMemory()))
        {
            capacity = array.Length;
            return true;
        }
        capacity = 0;
        return false;
    }

    /// <summary>Retains value bytes; the caller must not mutate their storage afterward.</summary>
    public static ShellValue FromBytes(ReadOnlyMemory<byte> bytes) => new(bytes);

    /// <summary>Encodes source or host text as UTF-8 value bytes.</summary>
    public static ShellValue FromText(string text) => new(Utf8Text.Encode(text));

    internal static ShellValue FromByte(byte value)
    {
        ref var entry = ref SingleByteStorage.Values[value];
        var bytes = Volatile.Read(ref entry);
        if (bytes == null)
        {
            // A slice of a shared large array would require copying into variable storage.
            bytes = [value];
            bytes = Interlocked.CompareExchange(ref entry, bytes, null) ?? bytes;
        }
        return new ShellValue(bytes);
    }

    internal static ShellValue FromInteger(long value) => value switch
    {
        >= 0 and <= 9 => FromByte((byte)('0' + value)),
        >= SmallDecimalStorage.First and <= byte.MaxValue => SmallDecimalStorage.Values[(int)value - SmallDecimalStorage.First],
        _ => new(NumberFormatting.FormatNumber(value)),
    };

    /// <summary>Decodes a value at a text boundary, throwing when its bytes are not valid UTF-8.</summary>
    public string ToUtf8String() => Utf8Text.Decode(_bytes);

    /// <summary>Decodes text only when every value byte forms valid UTF-8.</summary>
    public bool TryGetUtf8Text(out string text)
    {
        if (_bytes.Length is > 0 and <= 256)
            return TryDecodeShort(_bytes.Span, out text);

        if (!Utf8.IsValid(_bytes.Span))
        {
            text = string.Empty;
            return false;
        }

        text = Utf8Text.Decode(_bytes);
        return true;

        static bool TryDecodeShort(ReadOnlySpan<byte> bytes, out string text)
        {
            Span<char> characters = stackalloc char[bytes.Length];
            if (Utf8.ToUtf16(bytes, characters, out _, out var written, replaceInvalidSequences: false) != OperationStatus.Done)
            {
                text = string.Empty;
                return false;
            }

            text = new string(characters[..written]);
            return true;
        }
    }

    /// <summary>Returns the prefix before the first NUL, retaining the original storage.</summary>
    public ShellValue BeforeFirstNul()
    {
        var nul = Bytes.Span.IndexOf((byte)0);
        return nul < 0 ? this : FromBytes(Bytes[..nul]);
    }

    /// <summary>Discards NUL bytes, as required by read and command substitution.</summary>
    public ShellValue WithoutNuls()
    {
        var content = _bytes.Span;
        var nul = content.IndexOf((byte)0);
        if (nul < 0)
            return this;

        var filtered = ByteMemoryBuilder.CreateUnaccounted(0);
        AppendWithoutNuls(filtered, content, nul);
        return FromBytes(filtered.ToMemory());
    }

    /// <summary>Appends non-NUL bytes into the caller's builder without an intermediate copy.</summary>
    public void AppendWithoutNuls(ByteMemoryBuilder output)
    {
        var content = _bytes.Span;
        AppendWithoutNuls(output, content, content.IndexOf((byte)0));
    }

    /// <summary>Uses the caller's first NUL position or -1 for a clean span.</summary>
    internal static void AppendWithoutNuls(ByteMemoryBuilder output, ReadOnlySpan<byte> content, int nul)
    {
        while (nul >= 0)
        {
            output.Append(content[..nul]);
            content = content[(nul + 1)..];
            if (!content.IsEmpty && content[0] == 0)
            {
                var nextByte = content.IndexOfAnyExcept((byte)0);
                if (nextByte < 0)
                    return;
                content = content[nextByte..];
            }
            nul = content.IndexOf((byte)0);
        }
        output.Append(content);
    }

    /// <summary>Compares byte content, independently of storage identity.</summary>
    public bool Equals(ShellValue other) => _bytes.Span.SequenceEqual(other._bytes.Span);

    public override bool Equals(object? obj) => obj is ShellValue other && Equals(other);

    public override int GetHashCode() => ByteMemoryComparer.Instance.GetHashCode(_bytes);

    public static bool operator ==(ShellValue left, ShellValue right) => left.Equals(right);

    public static bool operator !=(ShellValue left, ShellValue right) => !left.Equals(right);

    private static class SmallDecimalStorage
    {
        internal const int First = 10;
        internal static readonly ShellValue[] Values = CreateValues();

        private static ShellValue[] CreateValues()
        {
            var values = new ShellValue[byte.MaxValue - First + 1];
            for (var index = 0; index < values.Length; index++)
                values[index] = new ShellValue(NumberFormatting.FormatNumber(First + index));
            return values;
        }
    }

    private static class SingleByteStorage
    {
        internal static readonly byte[]?[] Values = new byte[byte.MaxValue + 1][];
    }
}
