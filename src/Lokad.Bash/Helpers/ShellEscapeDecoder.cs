using System;
using System.Threading;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Helpers;

internal enum QuoteEscapeRemoval : byte { None, EscapePairs, ControlBytes, ControlBytesAndSpaces }

/// <summary>Escape grammars share byte decoding, but not stop, warning or NUL policy.</summary>
public enum ShellEscapeMode { PrintfFormat, PrintfArgument, AnsiCQuoted }

public enum ShellEscapeStatus { Literal, Decoded, StopOutput, MissingDigits }

/// <summary>Counts source bytes after the backslash and bytes written into the caller's scratch span.</summary>
public readonly record struct ShellEscapeResult(int Consumed, int Written, ShellEscapeStatus Status);

/// <summary>Shares byte decoding for shell literals, parameter values and formatting escapes.</summary>
public static class ShellEscapeDecoder
{
    public const int MaximumEscapeBytes = 6;
    internal const byte QuoteEscape = 0x01;
    internal const byte QuoteNull = 0x7f;


    /// <summary>Decodes an ANSI-C value to bytes, preserving unknown escapes and truncating at decoded NUL.</summary>
    public static ShellValue DecodeAnsiCValue(ReadOnlySpan<byte> source) => DecodeAnsiCValue(source, memory: null);

    /// <summary>Retains decoded backing capacities in the supplied parser or expansion owner.</summary>
    internal static ShellValue DecodeAnsiCValue(ReadOnlySpan<byte> source, MemoryCapacity? memory) =>
        DecodeAnsiCEscapes(source, memory, QuoteEscapeRemoval.None, out _) ?? CopyLiteral(source, memory);

    /// <summary>Reuses the input backing when no escape changes the value.</summary>
    internal static ShellValue DecodeAnsiCValue(ShellValue source, MemoryCapacity? memory) =>
        DecodeAnsiCValue(source, memory, out _);

    /// <summary>Reports whether a decoded NUL ended the returned literal value.</summary>
    internal static ShellValue DecodeAnsiCValue(ShellValue source, MemoryCapacity? memory, out bool decodedNul) =>
        DecodeAnsiCEscapes(source.Bytes.Span, memory, QuoteEscapeRemoval.None, out decodedNul) ?? source;

    /// <summary>Expands ANSI-C escapes and consumes the quote markers of a parameter transformation.</summary>
    internal static ShellValue DecodeParameterEscapes(ShellValue source, bool emptyIfs, MemoryCapacity memory) =>
        DecodeAnsiCEscapes(source.Bytes.Span, memory,
            emptyIfs ? QuoteEscapeRemoval.ControlBytesAndSpaces : QuoteEscapeRemoval.ControlBytes, out _) ?? source;

    /// <summary>Compacts the marker pairs protected by Bash's partial quoting of parameter values.</summary>
    internal static int RemoveQuoteEscapes(Span<byte> bytes, QuoteEscapeRemoval removal, CancellationToken cancellationToken)
    {
        if (removal == QuoteEscapeRemoval.None)
            return bytes.Length;
        var read = bytes.IndexOf(QuoteEscape);
        if (read < 0)
            return bytes.Length;
        var write = read;
        while (read < bytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bytes[read] == QuoteEscape)
            {
                read++;
                if (read == bytes.Length)
                {
                    bytes[write++] = QuoteEscape;
                    break;
                }

                // Every mode consumes an escaped quote marker, so the second byte cannot start another pair.
                var next = bytes[read++];
                if (!RemovesQuoteBefore(next, removal))
                    bytes[write++] = QuoteEscape;
                bytes[write++] = next;
                continue;
            }

            const int ScanBytes = 4096;
            var length = Math.Min(ScanBytes, bytes.Length - read);
            var marker = bytes.Slice(read + 1, length - 1).IndexOf(QuoteEscape);
            if (marker >= 0)
                length = marker + 1;
            if (write != read)
                bytes.Slice(read, length).CopyTo(bytes[write..]);
            write += length;
            read += length;
        }
        return write;
    }

    private static bool RemovesQuoteBefore(byte next, QuoteEscapeRemoval removal) =>
        next == QuoteEscape || next == QuoteNull && removal != QuoteEscapeRemoval.EscapePairs
        || next == (byte)' ' && removal == QuoteEscapeRemoval.ControlBytesAndSpaces;

    private static ShellValue? DecodeAnsiCEscapes(ReadOnlySpan<byte> source, MemoryCapacity? memory,
        QuoteEscapeRemoval quoteRemoval, out bool decodedNul)
    {
        decodedNul = false;
        Span<byte> encoded = stackalloc byte[MaximumEscapeBytes];
        var sawQuoteEscape = false;
        for (var scan = 0; scan < source.Length;)
        {
            var remaining = source[scan..];
            var relative = quoteRemoval == QuoteEscapeRemoval.None
                ? remaining.IndexOf((byte)'\\')
                : remaining.IndexOfAny((byte)'\\', QuoteEscape);
            if (relative < 0)
                break;
            var start = scan + relative;
            scan = start + 1;
            if (scan == source.Length)
                break;
            if (source[start] == QuoteEscape)
            {
                sawQuoteEscape = true;
                if (RemovesQuoteBefore(source[scan], quoteRemoval))
                    return BuildChangedValue(source, start, default, encoded, memory, quoteRemoval, out decodedNul);
                continue;
            }
            var escape = DecodeValueEscape(source[scan..], encoded, quoteRemoval);
            if (escape.Status != ShellEscapeStatus.Literal)
            {
                // No earlier escape changed the prefix, and the NUL discards the remaining bytes.
                if (escape.Written != 0 && encoded[0] == 0)
                {
                    decodedNul = true;
                    return start == 0 ? ShellValue.Empty : CopyLiteral(source[..start], memory);
                }
                // Without literal quote escapes the generated escape pairs cancel out.
                var removal = quoteRemoval != QuoteEscapeRemoval.None
                    && (sawQuoteEscape || source[scan..].Contains(QuoteEscape)) ? quoteRemoval : QuoteEscapeRemoval.None;
                return BuildChangedValue(source, start, escape, encoded, memory, removal, out decodedNul);
            }
        }
        return null;

        static ShellValue BuildChangedValue(ReadOnlySpan<byte> source, int start, ShellEscapeResult first,
            Span<byte> encoded, MemoryCapacity? memory, QuoteEscapeRemoval quoteRemoval, out bool decodedNul)
        {
            var capacity = Math.Min(source.Length, ByteMemoryBuilder.DefaultCapacity);
            using var output = memory is null ? ByteMemoryBuilder.CreateUnaccounted(capacity)
                : new ByteMemoryBuilder(capacity, memory);
            output.Append(source[..start]);
            var index = start;
            decodedNul = false;
            if (first.Status != ShellEscapeStatus.Literal)
            {
                decodedNul = !AppendEscape(first, encoded, output, quoteRemoval);
                index = decodedNul ? source.Length : start + 1 + first.Consumed;
            }
            while (index < source.Length)
            {
                if (source[index] != (byte)'\\' || index + 1 == source.Length)
                {
                    var textStart = index++;
                    if (index < source.Length && source[index] != (byte)'\\')
                    {
                        var nextSlash = source[(index + 1)..].IndexOf((byte)'\\');
                        index = nextSlash < 0 ? source.Length : index + 1 + nextSlash;
                    }
                    output.Append(source[textStart..index]);
                    continue;
                }

                var result = DecodeValueEscape(source[(index + 1)..], encoded, quoteRemoval);
                index += 1 + result.Consumed;
                if (result.Status == ShellEscapeStatus.Literal)
                {
                    output.Append((byte)'\\');
                    continue;
                }
                if (!AppendEscape(result, encoded, output, quoteRemoval))
                {
                    decodedNul = true;
                    break;
                }
            }
            if (quoteRemoval != QuoteEscapeRemoval.None)
                output.Truncate(RemoveQuoteEscapes(output.WrittenSpan, quoteRemoval, CancellationToken.None));
            return ShellValue.FromBytes(output.ToCompactMemory(memory));
        }

        static ShellEscapeResult DecodeValueEscape(ReadOnlySpan<byte> source, Span<byte> encoded,
            QuoteEscapeRemoval quoteRemoval)
        {
            var result = Decode(source, ShellEscapeMode.AnsiCQuoted, encoded);
            if (quoteRemoval == QuoteEscapeRemoval.None || result.Status != ShellEscapeStatus.Literal
                || source[0] is not (QuoteEscape or QuoteNull))
                return result;

            // The ANSI-C renderer preserves the backslash and protects the following control byte.
            encoded[0] = (byte)'\\';
            encoded[1] = source[0];
            return new(1, 2, ShellEscapeStatus.Decoded);
        }

        static bool AppendEscape(ShellEscapeResult escape, ReadOnlySpan<byte> encoded, ByteMemoryBuilder output,
            QuoteEscapeRemoval quoteRemoval)
        {
            // NUL ends this value; callers retain their lexical span, adjacent parts and other fields.
            if (escape.Written == 1 && quoteRemoval == QuoteEscapeRemoval.None)
            {
                if (encoded[0] == 0)
                    return false;
                output.Append(encoded[0]);
                return true;
            }
            var bytes = encoded[..escape.Written];
            var nul = bytes.IndexOf((byte)0);
            var payload = nul < 0 ? bytes : bytes[..nul];
            if (quoteRemoval == QuoteEscapeRemoval.None)
                output.Append(payload);
            else
            {
                foreach (var item in payload)
                {
                    if (item is QuoteEscape or QuoteNull)
                        output.Append(QuoteEscape);
                    output.Append(item);
                }
            }
            return nul < 0;
        }
    }

    private static ShellValue CopyLiteral(ReadOnlySpan<byte> source, MemoryCapacity? memory)
    {
        if (source.Length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();
        memory?.Grow(source.Length);
        return ShellValue.FromBytes(source.ToArray());
    }

    /// <summary>Decodes echo escapes, whose octal form requires a zero and whose unknown escapes are literal.</summary>
    internal static ShellEscapeResult DecodeEcho(ReadOnlySpan<byte> source, Span<byte> output)
    {
        if (source[0] is >= (byte)'1' and <= (byte)'7')
            return default;

        // Echo shares byte conversion and the stop escape with printf %b.
        var decoded = Decode(source, ShellEscapeMode.PrintfArgument, output);
        return decoded.Status == ShellEscapeStatus.MissingDigits ? default : decoded;
    }

    /// <summary>Requires nonempty source after a backslash and space for MaximumEscapeBytes.</summary>
    public static ShellEscapeResult Decode(ReadOnlySpan<byte> source, ShellEscapeMode mode, Span<byte> output)
    {
        var escaped = source[0];
        var value = escaped switch
        {
            (byte)'a' => 0x07,
            (byte)'b' => 0x08,
            (byte)'e' or (byte)'E' => 0x1b,
            (byte)'f' => 0x0c,
            (byte)'n' => 0x0a,
            (byte)'r' => 0x0d,
            (byte)'t' => 0x09,
            (byte)'v' => 0x0b,
            (byte)'\\' => (byte)'\\',
            (byte)'\'' or (byte)'"' or (byte)'?' when mode != ShellEscapeMode.PrintfArgument => escaped,
            _ => -1
        };
        if (value >= 0)
        {
            output[0] = (byte)value;
            return new(1, 1, ShellEscapeStatus.Decoded);
        }

        if (escaped == (byte)'c')
        {
            if (mode == ShellEscapeMode.PrintfArgument)
                return new(1, 0, ShellEscapeStatus.StopOutput);
            if (mode != ShellEscapeMode.AnsiCQuoted || source.Length == 1)
                return default;

            var control = source[1];
            if (control > 0x7f)
            {
                var length = Utf8Text.FirstCharacterLength(source[1..]);
                source.Slice(1, length).CopyTo(output);
                output[0] &= 0x1f;
                return new(1 + length, length, ShellEscapeStatus.Decoded);
            }
            output[0] = (byte)(control == (byte)'?' ? 0x7f : control & 0x1f);
            var consumed = control == (byte)'\\' && source.Length > 2 && source[2] == (byte)'\\' ? 3 : 2;
            return new(consumed, 1, ShellEscapeStatus.Decoded);
        }

        if (escaped is >= (byte)'0' and <= (byte)'7')
        {
            var limit = mode == ShellEscapeMode.PrintfArgument && escaped == (byte)'0' ? 4 : 3;
            var length = 0;
            value = 0;
            while (length < source.Length && length < limit && source[length] is >= (byte)'0' and <= (byte)'7')
                value = value * 8 + source[length++] - (byte)'0';
            output[0] = (byte)(value & 0xff);
            return new(length, 1, ShellEscapeStatus.Decoded);
        }

        if (escaped is not ((byte)'x' or (byte)'u' or (byte)'U'))
            return default;

        var bracedHex = escaped == (byte)'x' && mode == ShellEscapeMode.AnsiCQuoted
            && source.Length > 1 && source[1] == (byte)'{';
        var digitLimit = escaped == (byte)'x' ? 2 : escaped == (byte)'u' ? 4 : 8;
        var firstDigit = bracedHex ? 2 : 1;
        var digitEnd = bracedHex ? source.Length : Math.Min(source.Length, firstDigit + digitLimit);
        uint scalar = 0;
        var cursor = firstDigit;
        while (cursor < digitEnd && TryDigitValue((char)source[cursor], 16, out var digit))
        {
            scalar = unchecked(scalar * 16 + (uint)digit);
            cursor++;
        }
        if (cursor == firstDigit && !bracedHex)
            return mode == ShellEscapeMode.AnsiCQuoted ? default : new(0, 0, ShellEscapeStatus.MissingDigits);

        if (escaped == (byte)'x')
        {
            if (bracedHex && cursor < source.Length && source[cursor] == (byte)'}')
                cursor++;
            output[0] = unchecked((byte)scalar);
            return new(cursor, 1, ShellEscapeStatus.Decoded);
        }
        return new(cursor, EncodeExtendedUtf8(scalar, output), ShellEscapeStatus.Decoded);

        // Bash's numeric escapes retain its extended 1–6 byte encoding, including non-Unicode values.
        static int EncodeExtendedUtf8(uint scalar, Span<byte> encoded)
        {
            if (scalar <= 0x7f)
            {
                encoded[0] = (byte)scalar;
                return 1;
            }
            if (scalar <= 0x7ff)
            {
                encoded[0] = (byte)(0xc0 | scalar >> 6);
                encoded[1] = (byte)(0x80 | scalar & 0x3f);
                return 2;
            }
            if (scalar <= 0xffff)
            {
                encoded[0] = (byte)(0xe0 | scalar >> 12);
                encoded[1] = (byte)(0x80 | scalar >> 6 & 0x3f);
                encoded[2] = (byte)(0x80 | scalar & 0x3f);
                return 3;
            }
            if (scalar <= 0x1f_ffff)
            {
                encoded[0] = (byte)(0xf0 | scalar >> 18);
                encoded[1] = (byte)(0x80 | scalar >> 12 & 0x3f);
                encoded[2] = (byte)(0x80 | scalar >> 6 & 0x3f);
                encoded[3] = (byte)(0x80 | scalar & 0x3f);
                return 4;
            }
            if (scalar <= 0x3ff_ffff)
            {
                encoded[0] = (byte)(0xf8 | scalar >> 24);
                encoded[1] = (byte)(0x80 | scalar >> 18 & 0x3f);
                encoded[2] = (byte)(0x80 | scalar >> 12 & 0x3f);
                encoded[3] = (byte)(0x80 | scalar >> 6 & 0x3f);
                encoded[4] = (byte)(0x80 | scalar & 0x3f);
                return 5;
            }
            if (scalar <= 0x7fff_ffff)
            {
                encoded[0] = (byte)(0xfc | scalar >> 30);
                encoded[1] = (byte)(0x80 | scalar >> 24 & 0x3f);
                encoded[2] = (byte)(0x80 | scalar >> 18 & 0x3f);
                encoded[3] = (byte)(0x80 | scalar >> 12 & 0x3f);
                encoded[4] = (byte)(0x80 | scalar >> 6 & 0x3f);
                encoded[5] = (byte)(0x80 | scalar & 0x3f);
                return 6;
            }
            return 0;
        }
    }

    /// <summary>Shares printf's numeric digit recognition with hexadecimal escape readers.</summary>
    public static bool TryDigitValue(char value, int numberBase, out int digit)
    {
        if (value is >= '0' and <= '9')
            digit = value - '0';
        else if (value is >= 'a' and <= 'f')
            digit = value - 'a' + 10;
        else if (value is >= 'A' and <= 'F')
            digit = value - 'A' + 10;
        else
        {
            digit = 0;
            return false;
        }
        return digit < numberBase;
    }
}
