using System;
using System.Buffers.Text;
using System.Globalization;
using System.Numerics;
using System.Threading;

namespace Lokad.Bash.Helpers;

/// <summary>Parses ASCII integer operands and formats invariant decimal values.</summary>
public static class Integers
{
    private const int MinimumSpanScanBytes = 32;

    /// <summary>Parses a nonnegative Int32 from ASCII chars or bytes, without a leading plus.</summary>
    public static bool TryParseExitStatus<T>(ReadOnlySpan<T> input, out int value) where T : IBinaryInteger<T>
    {
        value = 0;
        if (!TryParseNumberToken(input, out var parsed, out _, out _))
        {
            return false;
        }

        if (parsed < 0)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    public static bool TryParseArrayIndex(ReadOnlySpan<char> span, out int index) =>
        TryParseExitStatus(span, out index);

    public static bool TryParseDescriptor(ReadOnlySpan<char> span, out int descriptor) =>
        TryParseExitStatus(span, out descriptor);

    /// <summary>Parses a complete ASCII Int32 with an optional single leading sign.</summary>
    public static bool TryParseInt(ReadOnlySpan<char> span, out int value)
    {
        value = 0;
        if (!TryParseNumber(span, out var parsed) || parsed is < int.MinValue or > int.MaxValue)
            return false;

        value = (int)parsed;
        return true;
    }

    /// <summary>Parses a complete signed 64-bit decimal without whitespace or base prefixes.</summary>
    public static bool TryParseNumber(ReadOnlySpan<char> span, out long value)
    {
        value = 0;
        // Int64.TryParse otherwise accepts terminating NUL characters.
        return !span.Contains('\0')
            && long.TryParse(span, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    public static bool TryParseNumberToken<T>(
        ReadOnlySpan<T> span,
        out int value,
        out int digits,
        out bool padded) where T : IBinaryInteger<T>
    {
        value = 0;
        digits = 0;
        padded = false;
        if (span.IsEmpty)
        {
            return false;
        }

        var index = 0;
        var negative = false;
        if (span[index] == T.CreateChecked('-'))
        {
            negative = true;
            index++;
        }

        if (index >= span.Length)
        {
            return false;
        }

        digits = span.Length - index;
        padded = digits > 1 && span[index] == T.CreateChecked('0');

        var parsed = 0L;
        var limit = negative ? -(long)int.MinValue : int.MaxValue;
        for (; index < span.Length; index++)
        {
            var valueUnit = span[index];
            if (valueUnit < T.CreateChecked('0') || valueUnit > T.CreateChecked('9'))
            {
                return false;
            }

            var digit = int.CreateChecked(valueUnit) - '0';
            if (parsed > (limit - digit) / 10)
            {
                return false;
            }

            parsed = (parsed * 10) + digit;
        }

        value = negative ? (int)-parsed : (int)parsed;
        return true;
    }

    /// <summary>
    /// Parses a complete signed 64-bit ASCII decimal without whitespace or base prefixes.
    /// </summary>
    public static bool TryParseNumber(ReadOnlySpan<byte> span, out long value)
    {
        value = 0;
        if (!Utf8Parser.TryParse(span, out long parsed, out var consumed, 'D') || consumed != span.Length)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    /// <summary>Parses a builtin decimal operand with leading ASCII whitespace and trailing space or tab.</summary>
    internal static bool TryParseBuiltinNumber(ReadOnlySpan<byte> span, out long value) =>
        TryParseBuiltinNumber(span, CancellationToken.None, out value);

    internal static bool TryParseBuiltinNumber(ReadOnlySpan<byte> span, CancellationToken cancellationToken, out long value)
    {
        var start = 0;
        var end = span.Length;
        while (start < end && AsciiByte.IsPosixWhitespace(span[start]))
        {
            if (end - start >= MinimumSpanScanBytes)
            {
                start = end - AsciiByte.TrimLeadingPosixWhitespace(span[start..end], cancellationToken).Length;
                break;
            }
            cancellationToken.ThrowIfCancellationRequested();
            start++;
        }
        while (end > start && span[end - 1] is (byte)' ' or (byte)'\t')
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (end - start < MinimumSpanScanBytes)
            {
                end--;
                continue;
            }
            var blockStart = Math.Max(start, end - AsciiByte.WhitespaceScanBlockBytes);
            var last = span[blockStart..end].LastIndexOfAnyExcept((byte)' ', (byte)'\t');
            end = blockStart + last + 1;
            if (last >= 0)
                break;
        }
        return TryParseNumber(span[start..end], out value);
    }

    /// <summary>
    /// Parses a signed decimal with surrounding ASCII whitespace and an optional
    /// K/M/G binary suffix. Rejects overflow after scaling.
    /// </summary>
    public static bool TryParseHumanNumber(ReadOnlySpan<byte> span, out long value)
    {
        value = 0;
        span = TrimWhitespace(span);
        if (span.IsEmpty)
        {
            return false;
        }

        long multiplier = 1;
        var suffix = span[^1];
        if (suffix is (byte)'K' or (byte)'k')
        {
            multiplier = 1024;
            span = span[..^1];
        }
        else if (suffix is (byte)'M' or (byte)'m')
        {
            multiplier = 1024L * 1024L;
            span = span[..^1];
        }
        else if (suffix is (byte)'G' or (byte)'g')
        {
            multiplier = 1024L * 1024L * 1024L;
            span = span[..^1];
        }

        if (!TryParseNumber(span, out var parsed)
            || parsed < long.MinValue / multiplier
            || parsed > long.MaxValue / multiplier)
        {
            return false;
        }

        value = parsed * multiplier;
        return true;
    }

    public static bool IsDigit(byte value)
    {
        return value is >= (byte)'0' and <= (byte)'9';
    }

    internal static ReadOnlySpan<byte> TrimWhitespace(ReadOnlySpan<byte> span)
    {
        var start = 0;
        var end = span.Length - 1;

        while (start < span.Length && AsciiByte.IsWhitespace(span[start]))
        {
            start++;
        }

        while (end >= start && AsciiByte.IsWhitespace(span[end]))
        {
            end--;
        }

        return start <= end ? span[start..(end + 1)] : ReadOnlySpan<byte>.Empty;
    }

    /// <summary>
    /// Formats a signed 64-bit value as invariant decimal.
    /// </summary>
    public static string FormatNumber(long value) => value.ToString(CultureInfo.InvariantCulture);
}
