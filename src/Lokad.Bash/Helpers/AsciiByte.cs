using System;
using System.Buffers;
using System.Text;
using System.Threading;

namespace Lokad.Bash.Helpers;

public static class AsciiByte
{
    internal const int CaseBlockBytes = 4096;
    internal const int WhitespaceScanBlockBytes = 4096;

    private static readonly SearchValues<byte> PosixWhitespace = SearchValues.Create(" \t\r\n\v\f"u8);

    /// <summary>Compares borrowed source bytes with fixed ASCII grammar without decoding a word.</summary>
    internal static bool EqualsAscii(ReadOnlySpan<byte> bytes, ReadOnlySpan<char> text)
    {
        if (bytes.Length != text.Length)
            return false;
        for (var index = 0; index < bytes.Length; index++)
            if (text[index] > 127 || bytes[index] != text[index])
                return false;
        return true;
    }

    /// <summary>Compares byte strings while folding only the ASCII letters.</summary>
    internal static bool EqualsIgnoringAsciiCase(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right,
        CancellationToken cancellationToken)
    {
        if (left.Length != right.Length)
            return false;
        for (var offset = 0; offset < left.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = Math.Min(CaseBlockBytes, left.Length - offset);
            var leftBlock = left.Slice(offset, length);
            var rightBlock = right.Slice(offset, length);
            if (!leftBlock.SequenceEqual(rightBlock) && !Ascii.EqualsIgnoreCase(leftBlock, rightBlock))
            {
                // The ASCII routine rejects blocks containing high bytes. Those bytes compare verbatim.
                for (var index = 0; index < length; index++)
                    if (ToLowerAscii(leftBlock[index]) != ToLowerAscii(rightBlock[index]))
                        return false;
            }
            offset += length;
        }
        return true;
    }

    public static bool IsWhitespace(byte value) =>
        value is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r';

    /// <summary>Matches the six whitespace bytes recognized by POSIX tools in the C locale.</summary>
    public static bool IsPosixWhitespace(byte value) =>
        IsWhitespace(value) || value is (byte)'\v' or (byte)'\f';

    internal static ReadOnlySpan<byte> TrimLeadingPosixWhitespace(ReadOnlySpan<byte> value) =>
        TrimLeadingPosixWhitespace(value, CancellationToken.None);

    internal static ReadOnlySpan<byte> TrimLeadingPosixWhitespace(
        ReadOnlySpan<byte> value, CancellationToken cancellationToken)
    {
        while (!value.IsEmpty && IsPosixWhitespace(value[0]))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = Math.Min(WhitespaceScanBlockBytes, value.Length);
            var first = value[..length].IndexOfAnyExcept(PosixWhitespace);
            if (first >= 0)
                return value[first..];
            value = value[length..];
        }
        return value;
    }

    /// <summary>GNU sort recognizes LF as a blank even in NUL-terminated records.</summary>
    public static bool IsSortBlank(byte value) =>
        value is (byte)' ' or (byte)'\t' or (byte)'\n';

    public static ReadOnlySpan<byte> TrimLeadingSortBlanks(ReadOnlySpan<byte> value)
    {
        var index = 0;
        while (index < value.Length && IsSortBlank(value[index]))
            index++;
        return value[index..];
    }

    public static byte ToLowerAscii(byte value) => (byte)ToLowerAscii((int)value);

    internal static int ToLowerAscii(int value) => value is >= 'A' and <= 'Z' ? value + ('a' - 'A') : value;
}
