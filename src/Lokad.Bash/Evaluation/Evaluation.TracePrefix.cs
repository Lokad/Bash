using System;
using System.Buffers.Text;
using System.Text;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    // Use the same GNU Bash 5.2.21 profile for trace rendering on every host.
    private static ReadOnlySpan<byte> PromptVersion => "5.2"u8;
    private static ReadOnlySpan<byte> PromptPatchVersion => "5.2.21"u8;

    private ByteMemoryBuilder? DecodeTracePrefix(ShellValue prefix, ScopedEvaluation scope, bool expandVariables)
    {
        var bytes = prefix.Bytes.Span;
        var firstEscape = bytes.IndexOf((byte)'\\');
        if (firstEscape < 0)
            return null;

        var result = new ByteMemoryBuilder(0, Memory.Budget);
        try
        {
            result.Append(bytes[..firstEscape]);
            Span<byte> converted = stackalloc byte[20];
            var position = firstEscape;
            while (position < bytes.Length)
            {
                CheckCancellation();
                var slash = bytes[position..].IndexOf((byte)'\\');
                if (slash < 0)
                {
                    result.Append(bytes[position..]);
                    break;
                }

                var escapeStart = position + slash;
                result.Append(bytes[position..escapeStart]);
                if (escapeStart == bytes.Length - 1)
                {
                    result.Append((byte)'\\');
                    break;
                }

                var escape = bytes[escapeStart + 1];
                position = escapeStart + 2;
                switch (escape)
                {
                    case >= (byte)'0' and <= (byte)'7':
                        var octal = ShellEscapeDecoder.Decode(bytes[(escapeStart + 1)..], ShellEscapeMode.AnsiCQuoted, converted);
                        if (octal.Consumed == 3)
                        {
                            // Decoded prompt bytes participate in the following expansion phase.
                            if (converted[0] != 0)
                                result.Append(converted[0]);
                            position += 2;
                        }
                        else
                            result.Append(bytes[escapeStart..position]);
                        break;
                    case (byte)'n': result.Append((byte)'\n'); break;
                    case (byte)'r': result.Append((byte)'\r'); break;
                    case (byte)'a': result.Append((byte)'\a'); break;
                    case (byte)'e': result.Append((byte)0x1b); break;
                    case (byte)'\\': result.Append((byte)'\\'); break;
                    case (byte)'[':
                    case (byte)']': break;
                    case (byte)'#':
                        if (!Utf8Formatter.TryFormat(_state.CommandNumber, converted, out var length))
                            throw new InvalidOperationException("The command number exceeded its decimal buffer.");
                        result.Append(converted[..length]);
                        break;
                    case (byte)'!': result.Append((byte)'1'); break;
                    case (byte)'j': result.Append((byte)'0'); break;
                    case (byte)'l': result.Append("tty"u8); break;
                    case (byte)'s':
                        var name = scope.Variables.ShellName.BeforeFirstNul().Bytes.Span;
                        AppendVisible(name[(name.LastIndexOf((byte)'/') + 1)..]);
                        break;
                    case (byte)'v': result.Append(PromptVersion); break;
                    case (byte)'V': result.Append(PromptPatchVersion); break;
                    case (byte)'w':
                    case (byte)'W':
                        AppendDirectory(escape == (byte)'W');
                        break;
                    case (byte)'d': AppendDate("%a %b %d"u8); break;
                    case (byte)'t': AppendDate("%H:%M:%S"u8); break;
                    case (byte)'T': AppendDate("%I:%M:%S"u8); break;
                    case (byte)'@': AppendDate("%I:%M %p"u8); break;
                    case (byte)'A': AppendDate("%H:%M"u8); break;
                    case (byte)'D' when position < bytes.Length && bytes[position] == (byte)'{':
                        var tail = bytes[(position + 1)..];
                        var close = tail.IndexOf((byte)'}');
                        AppendDate(close < 0 ? tail : tail[..close]);
                        position = close < 0 ? bytes.Length : position + close + 2;
                        break;
                    default:
                        result.Append(bytes[escapeStart..position]);
                        break;
                }
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }

        void AppendDirectory(bool basename)
        {
            var directory = scope.Variables.TryGetExpansionValue("PWD", out var stored)
                ? stored.BeforeFirstNul().Bytes.Span : _state.GetDirectoryStackEntry(0).Value.Bytes.Span;
            scope.Variables.TryGetExpansionValue("HOME", out var home);
            var homeBytes = home.BeforeFirstNul().Bytes.Span;
            var abbreviatedHome = false;
            if (basename && !directory.SequenceEqual(homeBytes))
            {
                if (!(directory.SequenceEqual("/"u8) || directory.SequenceEqual("//"u8)))
                    directory = directory[(directory.LastIndexOf((byte)'/') + 1)..];
            }
            else
            {
                var homeLength = PathResolution.MatchingHomePrefixLength(directory, homeBytes);
                if (homeLength != 0)
                {
                    result.Append((byte)'~');
                    directory = directory[homeLength..];
                    abbreviatedHome = true;
                }
            }

            if (scope.Variables.TryGetExpansionValue("PROMPT_DIRTRIM", out var limit)
                && Integers.TryParseBuiltinNumber(limit.Bytes.Span, _cancellationToken, out var remaining) && remaining > 0)
            {
                var start = abbreviatedHome ? 1 : 0;
                if (!abbreviatedHome && directory is [(byte)'~', ..])
                {
                    var slash = directory.IndexOf((byte)'/');
                    start = slash < 0 ? directory.Length : slash + 1;
                }
                for (var index = directory.Length - 1; index > start; index--)
                {
                    if (directory[index] != (byte)'/' || --remaining != 0)
                        continue;
                    if (index - start > 3)
                    {
                        AppendVisible(directory[..start]);
                        result.Append("..."u8);
                        directory = directory[index..];
                    }
                    break;
                }
            }
            AppendVisible(directory);
        }

        void AppendVisible(ReadOnlySpan<byte> value)
        {
            foreach (var item in value)
            {
                if (item is < 0x20 and not (byte)'\t' or 0x7f)
                {
                    result.Append((byte)'^');
                    AppendProtected((byte)(item ^ 0x40));
                    continue;
                }
                if (item > 0x7f)
                {
                    result.Append("M-"u8);
                    if (item == 0x80)
                        break;
                    AppendProtected((byte)(item & 0x7f));
                }
                else
                    AppendProtected(item);
            }
        }

        void AppendDate(ReadOnlySpan<byte> format)
        {
            using var scratch = new MemoryCapacity(Memory.Budget, 0);
            scratch.Grow(32L + 2L * format.Length);
            var specifier = format.IsEmpty ? "%X" : Encoding.Latin1.GetString(format);
            const int MaximumPromptTimeBytes = 127;
            if (GnuDateFormatting.TryFormat(Options.Timestamp, specifier, GnuDateFormatDialect.Strftime, MaximumPromptTimeBytes,
                    out var text, count => scratch.Grow(GnuDateFormatting.EstimatedBytesPerCharacter * count)))
            {
                foreach (var character in text)
                    AppendProtected((byte)character);
            }
        }

        // Values inserted by prompt escapes act as quoted data in the expansion pass.
        void AppendProtected(byte value)
        {
            if (expandVariables && value is (byte)'$' or (byte)'`' or (byte)'\\' or (byte)'"')
                result.Append((byte)'\\');
            result.Append(value);
        }
    }
}
