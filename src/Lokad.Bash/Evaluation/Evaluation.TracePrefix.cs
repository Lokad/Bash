using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    // The four trailing bytes need protection when the decoded prompt is expanded.
    private static ReadOnlySpan<byte> VisiblePromptBytes =>
        "\t !#%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[]^_abcdefghijklmnopqrstuvwxyz{|}~\"$`\\"u8;
    private static readonly SearchValues<byte> PromptLiteralBytes = SearchValues.Create(VisiblePromptBytes);
    private static readonly SearchValues<byte> PromptExpansionLiteralBytes = SearchValues.Create(VisiblePromptBytes[..^4]);

    internal readonly record struct PromptMarker(int Offset, bool ExpandVariables);

    internal readonly record struct PromptFieldStart(int Index, ShellValue Field, PromptMarker? Marker)
    {
        internal PromptMarker? MarkerFor(ShellValue field) => Field.Bytes.Equals(field.Bytes) ? Marker : null;
    }

    /// <summary>Finds where prompt processing begins and carries the reached field's marker.</summary>
    internal PromptFieldStart? FindFirstNonLiteralPromptField(IEnumerable<ShellValue> fields, ScopedEvaluation scope)
    {
        if (!CanReadPromptParameter(scope))
            return default(PromptFieldStart);
        var expandVariables = _state.HasOption(ShellOption.PromptVariables);
        var index = 0;
        foreach (var field in fields)
        {
            CheckCancellation();
            var marker = FindPromptMarker(field.Bytes.Span, expandVariables);
            if (marker >= 0)
                return new PromptFieldStart(index, field, new PromptMarker(marker, expandVariables));
            index++;
        }
        return null;
    }

    private static bool CanReadPromptParameter(ScopedEvaluation scope) =>
        scope.PromptParameterDepth < ShellSourceCursor.MaximumNestedExpansionDepth
        && RuntimeHelpers.TryEnsureSufficientExecutionStack();

    internal ShellValue DecodePromptParameter(ShellValue value, ScopedEvaluation scope, MemoryCapacity storage,
        PromptMarker? preparedMarker)
    {
        var bytes = value.Bytes.Span;
        var firstEscape = SelectPromptMarker(bytes, expandVariables: false, preparedMarker);
        if (firstEscape < 0)
            return value;
        using var decoded = DecodePromptString(bytes, firstEscape, scope, expandVariables: false, storage);
        return ShellValue.FromBytes(decoded.DetachSnapshot());
    }

    internal async ValueTask<ShellValue> ExpandPromptParameterAsync(ShellValue value, ScopedEvaluation scope, MemoryCapacity storage,
        PromptMarker? preparedMarker = null)
    {
        CheckCancellation();
        if (!CanReadPromptParameter(scope))
        {
            await ReportFatalExpansionAsync(ShellValue.FromText("shell"),
                ShellValue.FromText("prompt expansion nesting exceeds the expansion limit"), ExpansionFailureKind.Parameter, scope)
                .ConfigureAwait(false);
            return value;
        }

        using var decoded = PreparePromptString(value, scope, storage, out var expand, preparedMarker);
        var prompt = decoded == null ? value : ShellValue.FromBytes(decoded.ToMemory());
        if (!expand)
            return prompt;

        var lastStatus = _state.LastExitCode;
        var captureStatus = _state.LastCommandSubstitutionExitCode;
        var fatalExpansion = _state.FatalExpansion;
        var expanded = false;
        try
        {
            var result = await WordExpansion.ExpandPromptStringAsync(ShellSource.FromBytes(prompt.Bytes),
                scope with { PromptParameterDepth = scope.PromptParameterDepth + 1 }).ConfigureAwait(false);
            expanded = true;
            return result;
        }
        finally
        {
            var failure = _state.TryConsumeExpansionError(out _, out var kind) && expanded
                ? SelectPromptExpansionFailure(kind, scope) : null;
            _state.FatalExpansion = fatalExpansion;
            _state.LastExitCode = lastStatus;
            _state.LastCommandSubstitutionExitCode = captureStatus;
            if (failure is { } terminal)
                SetFatalExpansionError(terminal);
        }
    }

    private ExpansionFailure? SelectPromptExpansionFailure(ExpansionErrorKind kind, ScopedEvaluation scope)
    {
        var failure = _state.FatalExpansion;
        if (failure is { Kind: ExpansionFailureKind.TracePrefix })
            return failure;
        if (failure is { Kind: ExpansionFailureKind.ParameterDefaultAssignment })
            return new ExpansionFailure(ExpansionFailureKind.TracePrefix, _state.ErrexitEnabled ? 1 : 2);
        if (failure is { InTraceOperand: true } operand)
            return new ExpansionFailure(operand.Kind == ExpansionFailureKind.Arithmetic && scope.Context.ErrexitIgnored
                ? ExpansionFailureKind.TraceOperandArithmetic : ExpansionFailureKind.TracePrefix);
        return _state.ErrexitEnabled
            && (failure is { IsTerminalParameterFailure: true }
                or { Kind: ExpansionFailureKind.UnboundArrayLength or ExpansionFailureKind.WordSyntax or ExpansionFailureKind.ParameterTarget }
                || kind is ExpansionErrorKind.HereDocumentWordSyntax or ExpansionErrorKind.HereDocumentMissingBrace)
            ? new ExpansionFailure(ExpansionFailureKind.TracePrefix) : null;
    }

    private ByteMemoryBuilder? PreparePromptString(ShellValue value, ScopedEvaluation scope, MemoryCapacity? storage,
        out bool shouldExpand, PromptMarker? preparedMarker = null)
    {
        var expandVariables = _state.HasOption(ShellOption.PromptVariables);
        var bytes = value.Bytes.Span;
        var firstMarker = SelectPromptMarker(bytes, expandVariables, preparedMarker);
        var firstEscape = firstMarker;
        shouldExpand = expandVariables && firstMarker >= 0 && bytes[firstMarker] != (byte)'\\';
        if (shouldExpand)
        {
            var start = firstMarker + 1;
            var offset = bytes[start..].IndexOf((byte)'\\');
            firstEscape = offset < 0 ? -1 : start + offset;
        }
        if (firstEscape < 0)
            return null;

        // Expansion can borrow bytes from the decoded input.
        var decoded = DecodePromptString(bytes, firstEscape, scope, expandVariables, storage);
        // Decoding copies the bytes before the first escape unchanged.
        shouldExpand = shouldExpand || expandVariables && decoded.ToMemory().Span[firstEscape..].ContainsAny("$`\\"u8);
        return decoded;
    }

    private static int FindPromptMarker(ReadOnlySpan<byte> bytes, bool expandVariables) =>
        expandVariables ? bytes.IndexOfAny("$`\\"u8) : bytes.IndexOf((byte)'\\');

    private static int SelectPromptMarker(ReadOnlySpan<byte> bytes, bool expandVariables, PromptMarker? prepared) =>
        prepared is { } marker && marker.ExpandVariables == expandVariables
            ? marker.Offset : FindPromptMarker(bytes, expandVariables);

    private ByteMemoryBuilder DecodePromptString(ReadOnlySpan<byte> bytes, int firstEscape, ScopedEvaluation scope,
        bool expandVariables, MemoryCapacity? storage)
    {
        var result = storage == null ? new ByteMemoryBuilder(0, Memory.Budget) : new ByteMemoryBuilder(0, storage);
        try
        {
            result.Append(bytes[..firstEscape]);
            Span<byte> converted = stackalloc byte[20];
            var escapeStart = firstEscape;
            CheckCancellation();
            while (true)
            {
                if (escapeStart == bytes.Length - 1)
                {
                    result.Append((byte)'\\');
                    break;
                }

                var escape = bytes[escapeStart + 1];
                var position = escapeStart + 2;
                switch (escape)
                {
                    case >= (byte)'0' and <= (byte)'7':
                        var sequence = bytes[(escapeStart + 1)..];
                        var octal = ShellEscapeDecoder.Decode(sequence, ShellEscapeMode.AnsiCQuoted, converted);
                        if (octal.Consumed == 3 || octal.Consumed == sequence.Length)
                        {
                            // Decoded prompt bytes participate in the following expansion phase.
                            if (converted[0] != 0)
                                result.Append(converted[0]);
                            position += octal.Consumed - 1;
                        }
                        else
                            result.Append(bytes[escapeStart..position]);
                        break;
                    case (byte)'n': result.Append((byte)'\n'); break;
                    case (byte)'r': result.Append((byte)'\r'); break;
                    case (byte)'a': result.Append((byte)'\a'); break;
                    case (byte)'e': result.Append((byte)0x1b); break;
                    case (byte)'\\': result.Append((byte)'\\'); break;
                    case (byte)'$': AppendProtected((byte)'$'); break;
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
                    case (byte)'v': result.Append(DefaultBashVersion.Bytes.Span[..BashMajorMinorVersion.Length]); break;
                    case (byte)'V': result.Append(DefaultBashVersion.Bytes.Span[..BashPatchVersion.Length]); break;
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

                if (position == bytes.Length)
                    break;
                CheckCancellation();
                var nextEscape = bytes[position..].IndexOf((byte)'\\');
                if (nextEscape < 0)
                {
                    result.Append(bytes[position..]);
                    break;
                }

                escapeStart = position + nextEscape;
                result.Append(bytes[position..escapeStart]);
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
            var literal = expandVariables ? PromptExpansionLiteralBytes : PromptLiteralBytes;
            while (!value.IsEmpty)
            {
                var end = value.IndexOfAnyExcept(literal);
                if (end < 0)
                {
                    result.Append(value);
                    return;
                }

                if (end != 0)
                    result.Append(value[..end]);
                var item = value[end];
                value = value[(end + 1)..];
                if (item is < 0x20 or 0x7f)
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
            if (!GnuDateFormatting.TryFormatStrftime(Options.Timestamp, format,
                    out var text, count => scratch.Grow(GnuDateFormatting.EstimatedBytesPerCharacter * count)))
                return;

            // A rendered byte may need one extra byte to quote it for expansion.
            Span<byte> rendered = stackalloc byte[GnuDateFormatting.MaximumShellTimeBytes * 2];
            var written = 0;
            foreach (var character in text)
            {
                var value = (byte)character;
                if (expandVariables && NeedsPromptQuoting(value))
                    rendered[written++] = (byte)'\\';
                rendered[written++] = value;
            }
            result.Append(rendered[..written]);
        }

        // Values inserted by prompt escapes act as quoted data in the expansion pass.
        void AppendProtected(byte value)
        {
            if (expandVariables && NeedsPromptQuoting(value))
                result.Append((byte)'\\');
            result.Append(value);
        }

        static bool NeedsPromptQuoting(byte value) => value is (byte)'$' or (byte)'`' or (byte)'\\' or (byte)'"';
    }
}
