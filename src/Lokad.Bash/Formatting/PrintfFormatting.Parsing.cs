using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Formatting;

public static partial class PrintfFormatting
{
    partial class Formatter
    {
        public async ValueTask<(ReadOnlyMemory<byte> Output, int ExitCode, bool DiscardedSuffix)> RunAsync()
        {
            var format = _input.Format;
            var diagnosticOutputClosed = false;
            (MemoryCapacity Capacity, Action<int> ReserveCharacters)? timeScratch = null;
            MemoryCapacity? numericMemory = null;
            Action<long>? reserveNumericBytes = null;
            MemoryCapacity? editedFormatMemory = null;
            MemoryCapacity? timeIndexMemory = null;
            byte[]? editedFormat = null;
            Dictionary<int, int>? timeClosers = null;
            var indexedTimeStart = 0;
            var indexedTimeEnd = 0;
            try
            {
                _input.CancellationToken.ThrowIfCancellationRequested();
                if (format.Length == 0)
                    return BuildResult();

                do
                {
                    var argumentIndexAtCycleStart = _argumentIndex;
                    _cycleOutputStart = Output.Length;
                    _cycleCountAdjustment = 0;
                    await FormatCycleAsync().ConfigureAwait(false);

                    if (_stop || _failed || _argumentIndex == argumentIndexAtCycleStart)
                        break;
                }
                while (_argumentIndex < _input.Arguments.Count);

                await ReportPendingDiagnosticsAsync().ConfigureAwait(false);
                return BuildResult();
            }
            catch (MemoryBudgetExceededException)
            {
                ReleaseTemporaryOutput();
                try { await ReportPendingDiagnosticsAsync().ConfigureAwait(false); }
                catch (MemoryBudgetExceededException) { } // Report the refusal without retrying a queued record.
                if (_input.HasDiagnosticSink && !diagnosticOutputClosed)
                    await ReportDiagnosticAsync(Diagnostic.MemoryRefusal).ConfigureAwait(false);
                return (ReadOnlyMemory<byte>.Empty, 1, false);
            }
            finally
            {
                try
                {
                    timeScratch?.Capacity.Dispose();
                    editedFormatMemory?.Dispose();
                    ReleaseTimeIndex();
                    numericMemory?.Dispose();
                    _pendingDiagnostics?.Clear();
                    _diagnosticMemory?.Dispose();
                    ReleaseTemporaryOutput();
                    Output.Dispose();
                }
                finally { ClearFormat(); }
            }

            void ReleaseTemporaryOutput()
            {
                _temporaryOutput?.Dispose();
                _temporaryOutput = null;
            }

            static void ReleaseConversionScratch(MemoryCapacity capacity)
            {
                if (capacity.Bytes != 0)
                {
                    capacity.Resize(0);
                    capacity.ReleaseUnusedCapacity();
                }
            }

            async ValueTask FormatCycleAsync()
            {
                // Recovery can edit an earlier opening in a later format cycle.
                ReleaseTimeIndex();
                var index = 0;
                var nextLiteralScan = 0;
                while (index < format.Length && !_stop && !_failed
                    && TryReadNextSpecification(ref index, ref nextLiteralScan, out var specification))
                {
                    if (timeClosers != null && index >= indexedTimeEnd)
                        ReleaseTimeIndex();
                    if (specification.Conversion == 'n' && _input.AllowAssignments)
                        await PublishCountAsync().ConfigureAwait(false);
                    else
                        ApplySpecification(specification, index - 1);
                    if (_pendingDiagnostics is { Count: > 0 })
                        await ReportPendingDiagnosticsAsync().ConfigureAwait(false);
                }
            }

            bool TryReadNextSpecification(ref int index, ref int nextLiteralScan, out FormatSpecification specification)
            {
                // Borrow the bytes only until the next conversion can suspend.
                var source = format.Span;
                while (index < source.Length && !_stop && !_failed)
                {
                    if ((index & 4095) == 0) _input.CancellationToken.ThrowIfCancellationRequested();
                    var current = (char)source[index];
                    if (current == '\\')
                    {
                        index++;
                        if (index >= source.Length)
                        {
                            AppendByte((byte)'\\');
                            break;
                        }

                        var consumed = AppendEscape(Output, source, index, percentB: false, out _);
                        if (consumed == 0)
                        {
                            AppendByte((byte)'\\');
                        }
                        else
                        {
                            index += consumed;
                        }

                        continue;
                    }

                    if (current != '%')
                    {
                        if (index < nextLiteralScan)
                        {
                            AppendByte((byte)current);
                            index++;
                        }
                        else
                        {
                            var length = AppendLiteralRun(Output, source[index..], formatText: true);
                            index += length;
                            // Keep the byte path for a short window after a syntax-dense run.
                            if (length < 4)
                                nextLiteralScan = index + Math.Min(32, source.Length - index);
                        }
                        continue;
                    }

                    var specificationStart = index;
                    index++;
                    if (index < source.Length && source[index] == (byte)'%')
                    {
                        AppendByte((byte)'%');
                        index++;
                        continue;
                    }

                    return TryParseSpecification(source, specificationStart, ref index, out specification);
                }
                specification = default;
                return false;
            }

            bool TryParseSpecification(
                ReadOnlySpan<byte> source,
                int specificationStart,
                ref int index,
                out FormatSpecification specification)
            {
                var flags = FormatFlags.None;
                while (index < source.Length)
                {
                    var flag = (char)source[index] switch
                    {
                        '#' => FormatFlags.Alternate,
                        '0' => FormatFlags.ZeroPad,
                        '-' => FormatFlags.LeftJustify,
                        ' ' => FormatFlags.SpaceSign,
                        '+' => FormatFlags.PlusSign,
                        '\'' => FormatFlags.Grouping,
                        _ => FormatFlags.None
                    };

                    if (flag == FormatFlags.None)
                        break;

                    flags |= flag;
                    index++;
                }
                if (flags.HasFlag(FormatFlags.LeftJustify))
                    flags &= ~FormatFlags.ZeroPad;

                var width = 0;
                var literalWidthOverflow = false;
                long literalWidth = 0;
                if (index < source.Length && source[index] == (byte)'*')
                {
                    index++;
                    width = ReadDynamicField();
                    if (width < 0)
                    {
                        flags |= FormatFlags.LeftJustify;
                        if (width != int.MinValue)
                            width = -width;
                    }
                }
                else if (TryReadDecimal(source, ref index, out literalWidth))
                    width = (int)literalWidth;
                else
                    literalWidthOverflow = true;

                int? precision = null;
                int? dynamicPrecision = null;
                long literalPrecision = 0;
                var literalPrecisionOverflow = false;
                ReadOnlyMemory<byte> signedLiteralPrecision = default;
                if (index < source.Length && source[index] == (byte)'.')
                {
                    index++;
                    if (index < source.Length && source[index] == (byte)'*')
                    {
                        index++;
                        dynamicPrecision = ReadDynamicField();
                    }
                    else
                    {
                        var precisionStart = index;
                        var signed = index < source.Length && source[index] == (byte)'-';
                        if (signed)
                            index++;

                        var fits = TryReadDecimal(source, ref index, out literalPrecision);
                        if (signed)
                        {
                            signedLiteralPrecision = format[precisionStart..index];
                            precision = 0;
                        }
                        else if (fits)
                            precision = (int)literalPrecision;
                        else
                            literalPrecisionOverflow = true;
                    }
                }

                var modifierStart = index;
                while (index < source.Length && (char)source[index] is 'h' or 'j' or 'l' or 'L' or 't' or 'z')
                    index++;

                if (index >= source.Length)
                {
                    var incomplete = ShellValue.FromBytes(format[specificationStart..]);
                    AddFatalDiagnostic(new Diagnostic("`", incomplete, "': missing format character"));
                    specification = default;
                    return false;
                }

                var conversion = (char)source[index++];
                ShellValue? timeFormat = null;
                if (conversion == '(')
                {
                    var opening = index - 1;
                    var close = FindTimeCloser(source, opening, out var crossedNestedGroup);
                    var suffix = close < source.Length - 1 ? source[close + 1] : (byte)0;
                    if (suffix != (byte)'T')
                    {
                        AddDiagnostic(new Diagnostic("warning: `", ShellValue.FromByte(suffix), "': invalid time format specification"));
                        if (crossedNestedGroup)
                            IndexTimeClosers(source, opening + 1, close);
                        if (modifierStart < opening)
                        {
                            // Recovery resumes over a format with its first length modifier changed to '('.
                            if (editedFormat == null)
                            {
                                (editedFormatMemory ??= new MemoryCapacity(_input.MemoryBudget, 0))
                                    .Grow(MemoryCapacity.ArrayBackingBytes<byte>(source.Length));
                                editedFormat = source.ToArray();
                                format = editedFormat;
                            }
                            editedFormat[modifierStart] = (byte)'(';
                        }
                        index = specificationStart + 1;
                        specification = new FormatSpecification { Conversion = '(' };
                        return true;
                    }

                    timeFormat = ShellValue.FromBytes(format[index..close]);
                    index = close + 2;
                    conversion = 'T';
                }

                // %Q consumes the '*' argument and uses literal precision to limit the operand.
                if (dynamicPrecision is >= 0 && conversion != 'Q')
                    precision = dynamicPrecision;

                var suppressOutput = (literalWidthOverflow || literalPrecisionOverflow) && UsesSystemConversion(conversion);
                if (literalWidthOverflow && !suppressOutput)
                    width = ClampWrappedField(literalWidth);
                if (literalPrecisionOverflow && !suppressOutput)
                {
                    // %Q wraps at 32 bits before quoting. The outer text formatter wraps at 64 bits.
                    var wrapped = conversion == 'Q' ? unchecked((int)literalPrecision) : literalPrecision;
                    precision = ClampWrappedField(wrapped);
                }

                specification = new FormatSpecification(
                    flags,
                    width,
                    precision,
                    conversion,
                    timeFormat,
                    suppressOutput,
                    signedLiteralPrecision);
                return true;

                int ReadDynamicField()
                {
                    if (!TryGetArgument(out var argument))
                        return 0;

                    var value = ParseSigned(argument);
                    if (value is >= int.MinValue and <= int.MaxValue)
                        return (int)value;

                    if (_argumentIndex == _input.Arguments.Count)
                        return unchecked((int)value);
                    // The Bash field parser reports the next operand after consuming the width or precision.
                    AddNumericDiagnostic(_input.Arguments[_argumentIndex], ": Numerical result out of range", warning: true);
                    return value > 0 ? int.MaxValue : int.MinValue;
                }

                static int ClampWrappedField(long field) => field is >= 0 and <= int.MaxValue ? (int)field : int.MaxValue;

                bool TryReadDecimal(ReadOnlySpan<byte> digits, ref int cursor, out long value)
                {
                    value = 0;
                    var overflow = false;
                    while (cursor < digits.Length)
                    {
                        var digit = digits[cursor] - (byte)'0';
                        if (digit is < 0 or > 9)
                            break;
                        if ((cursor & 4095) == 0) _input.CancellationToken.ThrowIfCancellationRequested();
                        overflow |= value > (int.MaxValue - digit) / 10;
                        value = unchecked(value * 10 + digit);
                        cursor++;
                    }
                    return !overflow;
                }
            }

            int FindTimeCloser(ReadOnlySpan<byte> source, int opening, out bool crossedNestedGroup)
            {
                crossedNestedGroup = false;
                if (timeClosers != null && opening >= indexedTimeStart && opening < indexedTimeEnd)
                    return timeClosers.TryGetValue(opening, out var close) ? close : source.Length;

                var depth = 1;
                for (var index = opening + 1; index < source.Length; index++)
                {
                    if ((index & 4095) == 0) _input.CancellationToken.ThrowIfCancellationRequested();
                    if (source[index] == (byte)'(')
                    {
                        depth++;
                        crossedNestedGroup = true;
                    }
                    else if (source[index] == (byte)')' && --depth == 0)
                        return index;
                }
                return source.Length;
            }

            // Index the speculative read once when recovery will replay a nested region.
            void IndexTimeClosers(ReadOnlySpan<byte> source, int start, int end)
            {
                ReleaseTimeIndex();
                var indices = timeClosers = [];
                indexedTimeStart = start;
                indexedTimeEnd = end;
                using var scratch = new MemoryCapacity(_input.MemoryBudget, 0);
                var closes = new List<int>();
                var owner = timeIndexMemory = new MemoryCapacity(_input.MemoryBudget, 0);
                for (var index = end - 1; index >= start; index--)
                {
                    if ((index & 4095) == 0) _input.CancellationToken.ThrowIfCancellationRequested();
                    if (source[index] == (byte)')')
                    {
                        scratch.PrepareListCapacity(closes, 1);
                        closes.Add(index);
                    }
                    else if (source[index] == (byte)'(' && closes.Count > 0)
                    {
                        owner.PrepareDictionaryCapacity(indices, bytesPerEntry: 32);
                        indices.Add(index, closes[^1]);
                        closes.RemoveAt(closes.Count - 1);
                    }
                }
            }

            void ReleaseTimeIndex()
            {
                timeClosers = null;
                timeIndexMemory?.Dispose();
                timeIndexMemory = null;
            }

            ShellValue GetValueArgument() => TryGetArgument(out var argument) ? argument : ShellValue.Empty;

            async ValueTask PublishCountAsync()
            {
                _input.CancellationToken.ThrowIfCancellationRequested();
                var variable = GetValueArgument();
                if (variable.IsEmpty)
                    return;

                if (!VariableNames.IsValidVariableName(variable.Bytes.Span))
                {
                    AddFatalDiagnostic(new Diagnostic("`", variable, "': not a valid identifier"));
                    return;
                }

                await ReportPendingDiagnosticsAsync().ConfigureAwait(false);
                if (_stop)
                    return;

                ReleaseTemporaryOutput();
                if (!await AssignCountAsync(new PrintfVariableAssignment(
                        variable.ToUtf8String(), Output.Length - _cycleOutputStart + _cycleCountAdjustment)).ConfigureAwait(false))
                    _stop = true;
            }

            void ApplySpecification(FormatSpecification specification, int conversionOffset)
            {
                _input.CancellationToken.ThrowIfCancellationRequested();
                switch (specification.Conversion)
                {
                    case '(':
                        AppendByte((byte)'%');
                        return;
                    case 'c':
                        {
                            var argument = GetValueArgument().Bytes.Span;
                            ApplyText(specification, argument.IsEmpty ? "\0"u8 : argument[..1], ignorePrecision: true);
                            return;
                        }
                    case 's':
                        ApplyText(specification, GetValueArgument().Bytes.Span, ignorePrecision: false);
                        return;
                    case 'b':
                        AppendEscapedString(specification);
                        return;
                    case 'q':
                    case 'Q':
                        AppendQuotedString(specification);
                        return;
                    case 'T' when specification.TimeFormat is { } configuredFormat:
                        {
                            long seconds;
                            if (TryGetArgument(out var argument))
                                seconds = ParseSigned(argument);
                            else
                                seconds = -1;

                            if (seconds is -1 or -2)
                                seconds = _input.Timestamp.ToUnixTimeSeconds();

                            try
                            {
                                ApplyTime(specification, configuredFormat, seconds);
                            }
                            catch (GnuDateFormatException error)
                            {
                                AddFatalDiagnostic(error.Message);
                            }

                            return;
                        }
                    case 'd':
                    case 'i':
                        {
                            var value = ParseSigned(GetValueArgument());
                            var negative = value < 0;
                            var magnitude = negative ? unchecked((ulong)(-(value + 1)) + 1) : (ulong)value;
                            ApplyInteger(specification, magnitude,
                                negative ? FormattedNumberSign.Negative : FormattedNumberSign.Positive);
                            return;
                        }
                    case 'o':
                    case 'u':
                    case 'x':
                    case 'X':
                        {
                            var value = ParseUnsigned(GetValueArgument());
                            ApplyInteger(specification, value, FormattedNumberSign.None);
                            return;

                            ulong ParseUnsigned(ShellValue unsignedArgument)
                            {
                                if (unsignedArgument.IsEmpty)
                                    return 0;

                                if (TryParseCharacterConstant(unsignedArgument, out var character))
                                    return (ulong)character;

                                var parsed = ParseInteger(
                                    unsignedArgument,
                                    out var negative,
                                    out var valid,
                                    out var overflow);
                                if (!valid)
                                    AddNumericDiagnostic(unsignedArgument, NumericErrorSuffix(unsignedArgument), warning: false);
                                else if (overflow)
                                    AddNumericDiagnostic(unsignedArgument, ": Numerical result out of range", warning: true);

                                if (overflow)
                                    return ulong.MaxValue;

                                return negative ? unchecked(0UL - parsed) : parsed;
                            }
                        }
                    case 'a':
                    case 'A':
                    case 'e':
                    case 'E':
                    case 'f':
                    case 'F':
                    case 'g':
                    case 'G':
                        ApplyFloatingPoint(specification);
                        return;
                    default:
                        AddFatalDiagnostic(new Diagnostic("`", ShellValue.FromBytes(format.Slice(conversionOffset, 1)),
                            "': invalid format character"));
                        return;
                }

                void AppendEscapedString(FormatSpecification escapedSpecification)
                {
                    var argument = GetValueArgument().Bytes.Span;
                    var remaining = Output.RemainingLength;
                    // A literal prefix that exceeds the conversion limit cannot be shortened by a later escape.
                    var scanEnd = Math.Min(argument.Length, remaining + 1);
                    var literalEnd = 0;
                    while (literalEnd < scanEnd)
                    {
                        _input.CancellationToken.ThrowIfCancellationRequested();
                        var chunk = argument.Slice(literalEnd, Math.Min(scanEnd - literalEnd, MaximumLiteralChunkLength));
                        var escape = chunk.IndexOf((byte)'\\');
                        if (escape >= 0)
                        {
                            literalEnd += escape;
                            break;
                        }
                        literalEnd += chunk.Length;
                    }
                    if (literalEnd > remaining)
                    {
                        FailOutputLimit();
                        return;
                    }
                    if (literalEnd == argument.Length)
                    {
                        ApplyText(escapedSpecification, argument, ignorePrecision: false);
                        return;
                    }

                    // Escape decoding consumes at least as many source bytes as it writes.
                    var width = escapedSpecification.Width;
                    var writeDirectly = argument.Length <= remaining && width >= 0 && width <= remaining
                        && (width == 0 || (escapedSpecification.Flags & FormatFlags.LeftJustify) != 0)
                        && (escapedSpecification.Precision is not { } limit || limit >= argument.Length);
                    var start = Output.Length;
                    var bytes = writeDirectly
                        ? Output : GetTemporaryOutput(argument.Length, remaining, escapedSpecification.Precision);
                    if (literalEnd != 0 && !TryAppendBytes(bytes, argument[..literalEnd]))
                        return;
                    for (var index = literalEnd; index < argument.Length;)
                    {
                        if (argument[index] != (byte)'\\')
                        {
                            if (index + 1 == argument.Length || argument[index + 1] == (byte)'\\')
                                TryAppendByte(bytes, argument[index++]);
                            else
                                index += AppendLiteralRun(bytes, argument[index..], formatText: false);
                            if (_failed)
                                return;
                            continue;
                        }

                        index++;
                        if (index >= argument.Length)
                        {
                            TryAppendByte(bytes, (byte)'\\');
                            break;
                        }

                        var consumed = AppendEscape(bytes, argument, index, percentB: true, out var stop);
                        if (_failed)
                            return;

                        if (consumed == 0)
                        {
                            if (!TryAppendByte(bytes, (byte)'\\'))
                                return;
                        }
                        else
                        {
                            index += consumed;
                        }

                        if (stop)
                        {
                            _stop = true;
                            break;
                        }
                    }

                    if (writeDirectly)
                        AppendTrailingSpaces(width, start);
                    else
                        ApplyTextWithLength(escapedSpecification, bytes.RetainedBytes.Span, bytes.Length, ignorePrecision: false);
                }

                void AppendQuotedString(FormatSpecification quotedSpecification)
                {
                    var argument = GetValueArgument().Bytes;
                    if (!quotedSpecification.SignedLiteralPrecision.IsEmpty)
                    {
                        ApplyText(quotedSpecification, ReadOnlySpan<byte>.Empty, ignorePrecision: false);
                        return;
                    }

                    var rawByteLimit = quotedSpecification.Conversion == 'Q'
                        && quotedSpecification.Precision is { } rawPrecision
                        ? rawPrecision
                        : int.MaxValue;
                    var bytes = argument[..Math.Min(argument.Length, rawByteLimit)];
                    var style = quotedSpecification.Flags.HasFlag(FormatFlags.Alternate)
                        ? ShellQuoteStyle.SingleQuoted : ShellQuoteStyle.Backslash;
                    var adjusted = quotedSpecification.Conversion == 'Q'
                        ? quotedSpecification with { Precision = null }
                        : quotedSpecification;
                    // An escape emits at most four bytes per input byte, plus up to three quote bytes.
                    if (adjusted.Precision is not { } limit || limit >= (bytes.IsEmpty ? 2 : 4L * bytes.Length + 3))
                    {
                        // Quoting cannot shorten the operand. Left alignment only pads after the quote.
                        var width = GetFieldWidth(adjusted.Width, contentLength: 1);
                        if (width <= Output.RemainingLength
                            && (width <= bytes.Length || (adjusted.Flags & FormatFlags.LeftJustify) != 0))
                        {
                            var start = Output.Length;
                            if (!Output.TryAppendCompleteQuote(bytes.Span, style))
                            {
                                FailOutputLimit();
                                return;
                            }
                            AppendTrailingSpaces((int)width, start);
                            return;
                        }
                    }

                    // Empty %q syntax can be truncated by precision before consuming the final output budget.
                    var quoted = GetTemporaryOutput(bytes.IsEmpty ? 2 : bytes.Length,
                        bytes.IsEmpty ? 2 : Output.RemainingLength, adjusted.Precision);
                    if (!ShellArgumentEscaping.TryAppendQuoted(quoted, bytes.Span, style))
                    {
                        FailOutputLimit();
                        return;
                    }
                    ApplyTextWithLength(adjusted, quoted.RetainedBytes.Span, quoted.Length, ignorePrecision: false);
                }

                void AppendTrailingSpaces(int width, int start)
                {
                    var padding = width - (Output.Length - start);
                    if (padding > 0)
                        AppendPadding(padding, (byte)' ');
                }

                void ApplyInteger(FormatSpecification specification, ulong value, FormattedNumberSign sign)
                {
                    // A 64-bit unsigned value needs at most 22 octal digits.
                    Span<byte> buffer = stackalloc byte[22];
                    var conversion = specification.Conversion;
                    scoped ReadOnlySpan<byte> digits;
                    if (conversion == 'o')
                        digits = FormatOctal(value, buffer);
                    else
                    {
                        var format = conversion is 'x' or 'X' ? new StandardFormat(conversion) : default;
                        if (!Utf8Formatter.TryFormat(value, buffer, out var length, format))
                            throw new InvalidOperationException("Integer digits exceed their maximum format length.");
                        digits = buffer[..length];
                    }

                    var precision = specification.Precision;
                    if (precision == 0 && value == 0)
                        digits = [];
                    var zeros = precision is { } minimum ? Math.Max(0, minimum - digits.Length) : 0;
                    var prefix = string.Empty;
                    if ((specification.Flags & FormatFlags.Alternate) != 0)
                    {
                        prefix = conversion switch
                        {
                            'o' when digits.IsEmpty || zeros == 0 && value != 0 => "0",
                            'x' when value != 0 => "0x",
                            'X' when value != 0 => "0X",
                            _ => string.Empty
                        };
                    }

                    var padding = precision == null ? FormattedNumberPadding.ZeroAllowed : FormattedNumberPadding.SpaceOnly;
                    AppendNumber(specification,
                        new FormattedNumber(new NumberText(string.Empty, zeros, string.Empty), prefix, sign, padding), digits);

                    static ReadOnlySpan<byte> FormatOctal(ulong value, Span<byte> buffer)
                    {
                        var index = buffer.Length;
                        do
                        {
                            buffer[--index] = (byte)('0' + (value & 7));
                            value >>= 3;
                        } while (value != 0);
                        return buffer[index..];
                    }
                }

                void ApplyText(FormatSpecification textSpecification, ReadOnlySpan<byte> bytes, bool ignorePrecision) =>
                    ApplyTextWithLength(textSpecification, bytes, bytes.Length, ignorePrecision);

                void ApplyFloatingPoint(FormatSpecification numberSpecification)
                {
                    var argument = GetValueArgument();
                    var capacity = numericMemory ??= new MemoryCapacity(_input.MemoryBudget, 0);
                    try
                    {
                        var result = new FloatingPointFormatResult(
                            argument, numberSpecification.Conversion, numberSpecification.Precision,
                            numberSpecification.Flags.HasFlag(FormatFlags.Alternate), reserveNumericBytes ??= capacity.Grow,
                            _input.CancellationToken);
                        if (result.Invalid)
                            AddNumericDiagnostic(argument, NumericErrorSuffix(argument), warning: false);
                        else if (result.RangeError)
                            AddNumericDiagnostic(argument, ": Numerical result out of range", warning: true);

                        AppendNumber(numberSpecification, result.Number, []);
                    }
                    finally { ReleaseConversionScratch(capacity); }
                }

                void ApplyTime(FormatSpecification timeSpecification, ShellValue configuredFormat, long seconds)
                {
                    var (capacity, reserveCharacters) = timeScratch ??= CreateTimeScratch();
                    try
                    {
                        capacity.Grow(32L + 2L * configuredFormat.Bytes.Length);
                        _input.CancellationToken.ThrowIfCancellationRequested();
                        if (!GnuDateFormatting.TryFormatUnixTime(seconds, _input.Timestamp.Offset, configuredFormat.Bytes.Span,
                                out var text, reserveCharacters))
                        {
                            // A full strftime buffer produces an empty value before outer field formatting.
                            text = string.Empty;
                        }

                        _input.CancellationToken.ThrowIfCancellationRequested();
                        // Invariant directive results are ASCII; projected literals map back exactly.
                        Span<byte> rendered = stackalloc byte[GnuDateFormatting.MaximumShellTimeBytes];
                        var length = Encoding.Latin1.GetBytes(text, rendered);
                        ApplyText(timeSpecification, rendered[..length], ignorePrecision: false);
                    }
                    finally { ReleaseConversionScratch(capacity); }

                    (MemoryCapacity, Action<int>) CreateTimeScratch()
                    {
                        var scratch = new MemoryCapacity(_input.MemoryBudget, 0);
                        return (scratch, count =>
                        {
                            scratch.Grow(GnuDateFormatting.EstimatedBytesPerCharacter * count);
                            _input.CancellationToken.ThrowIfCancellationRequested();
                        });
                    }
                }

                void ApplyTextWithLength(
                    FormatSpecification textSpecification,
                    ReadOnlySpan<byte> prefix,
                    int length,
                    bool ignorePrecision)
                {
                    if (ApplyFieldOverride(textSpecification))
                        return;

                    if (!ignorePrecision
                        && textSpecification.Precision is { } precision
                        && precision < length)
                    {
                        length = precision;
                    }

                    var paddedLength = Math.Max(length, GetFieldWidth(textSpecification.Width, length));
                    if (paddedLength > Output.RemainingLength)
                    {
                        FailOutputLimit();
                        return;
                    }
                    var padding = (int)(paddedLength - length);
                    var left = textSpecification.Flags.HasFlag(FormatFlags.LeftJustify);
                    if (!left)
                        AppendPadding(padding, (byte)' ');
                    if (!_failed && !Output.TryAppendConversion(prefix[..Math.Min(prefix.Length, length)], length))
                        FailOutputLimit();
                    if (left)
                        AppendPadding(padding, (byte)' ');
                }

                void AppendNumber(
                    FormatSpecification numberSpecification,
                    FormattedNumber number,
                    scoped ReadOnlySpan<byte> trailingBytes)
                {
                    if (ApplyFieldOverride(numberSpecification))
                        return;

                    var flags = numberSpecification.Flags;
                    var sign = number.Sign switch
                    {
                        FormattedNumberSign.Negative => (byte)'-',
                        FormattedNumberSign.Positive
                            when (flags & FormatFlags.PlusSign) != 0 => (byte)'+',
                        FormattedNumberSign.Positive
                            when (flags & FormatFlags.SpaceSign) != 0 => (byte)' ',
                        _ => (byte)0
                    };
                    var length = (sign == 0 ? 0 : 1) + number.Prefix.Length + number.Text.Length + trailingBytes.Length;
                    var paddingLength = Math.Max(0L, GetFieldWidth(numberSpecification.Width, length) - length);
                    if (length + paddingLength > Output.RemainingLength)
                    {
                        FailOutputLimit();
                        return;
                    }
                    var padding = (int)paddingLength;
                    var left = (flags & FormatFlags.LeftJustify) != 0;
                    var zero = number.Padding == FormattedNumberPadding.ZeroAllowed
                        && (flags & FormatFlags.ZeroPad) != 0
                        && !left;

                    if (!left && !zero)
                        AppendPadding(padding, (byte)' ');

                    if (sign != 0)
                        AppendByte(sign);
                    if (number.Prefix.Length != 0)
                        AppendText(number.Prefix);
                    if (zero)
                        AppendPadding(padding, (byte)'0');
                    if (number.Text.BeforeZeros.Length != 0)
                        AppendText(number.Text.BeforeZeros);
                    if (number.Text.Zeros != 0)
                        AppendPadding(number.Text.Zeros, (byte)'0');
                    if (!trailingBytes.IsEmpty)
                        TryAppendBytes(Output, trailingBytes);
                    else if (number.Text.AfterZeros.Length != 0)
                        AppendText(number.Text.AfterZeros);

                    if (left)
                        AppendPadding(padding, (byte)' ');
                }

                static long GetFieldWidth(int width, long contentLength)
                {
                    // Bash's text output skips padding at the minimum signed width when the value is empty.
                    if (width == int.MinValue)
                        return contentLength == 0 ? 0 : -(long)width;
                    return width;
                }

                bool ApplyFieldOverride(FormatSpecification field)
                {
                    if (field.SuppressOutput)
                    {
                        // The Linux conversion contributes -1 to %n and can rewind the assignment buffer.
                        if (_input.AssignOutput && Output.Length > 0)
                            Output.RewindByte();
                        else
                            _cycleCountAdjustment--;
                        return true;
                    }

                    if (field.SignedLiteralPrecision.IsEmpty || !UsesSystemConversion(field.Conversion))
                        return false;

                    // Bash passes the minus to libc as an unknown conversion after a zero precision.
                    // Linux canonicalizes the prefix, then writes the rest of the format as text.
                    AppendByte((byte)'%');
                    if (field.Flags.HasFlag(FormatFlags.Alternate)) AppendByte((byte)'#');
                    if (field.Flags.HasFlag(FormatFlags.Grouping)) AppendByte((byte)'\'');
                    if (field.Flags.HasFlag(FormatFlags.PlusSign)) AppendByte((byte)'+');
                    else if (field.Flags.HasFlag(FormatFlags.SpaceSign)) AppendByte((byte)' ');
                    if (field.Flags.HasFlag(FormatFlags.LeftJustify)) AppendByte((byte)'-');
                    if (field.Flags.HasFlag(FormatFlags.ZeroPad)) AppendByte((byte)'0');
                    if (field.Width != 0)
                        AppendText(field.Width == int.MinValue
                            ? unchecked((ulong)(long)field.Width).ToString(Culture)
                            : field.Width.ToString(Culture));
                    TryAppendBytes(Output, ".0"u8);
                    TryAppendBytes(Output, field.SignedLiteralPrecision.Span);
                    if (field.Conversion is 'd' or 'i' or 'o' or 'u' or 'x' or 'X')
                        AppendByte((byte)'l');
                    else if (field.Conversion is not ('c' or 's'))
                        AppendByte((byte)'L');
                    AppendByte((byte)field.Conversion);
                    return true;
                }

            }

            async ValueTask ReportPendingDiagnosticsAsync()
            {
                if (!_input.HasDiagnosticSink || diagnosticOutputClosed || _pendingDiagnostics is not { Count: > 0 } pending)
                    return;

                ReleaseTemporaryOutput();
                try
                {
                    foreach (var diagnostic in pending)
                    {
                        if (!await ReportDiagnosticAsync(diagnostic).ConfigureAwait(false))
                        {
                            diagnosticOutputClosed = true;
                            _stop = true;
                            break;
                        }
                    }
                }
                finally { pending.Clear(); }
            }

            (ReadOnlyMemory<byte> Output, int ExitCode, bool DiscardedSuffix) BuildResult() =>
                (Output.DetachSnapshot(), _failed || _conversionError ? 1 : 0, Output.HasDiscardedBytes);
        }
    }

    [Flags]
    private enum FormatFlags
    {
        None = 0,
        Alternate = 1 << 0,
        ZeroPad = 1 << 1,
        LeftJustify = 1 << 2,
        SpaceSign = 1 << 3,
        PlusSign = 1 << 4,
        Grouping = 1 << 5
    }

    private static bool UsesSystemConversion(char conversion) => conversion is
        'c' or 's' or 'd' or 'i' or 'o' or 'u' or 'x' or 'X'
        or 'a' or 'A' or 'e' or 'E' or 'f' or 'F' or 'g' or 'G';

    private readonly record struct FormatSpecification(
        FormatFlags Flags,
        int Width,
        int? Precision,
        char Conversion,
        ShellValue? TimeFormat,
        bool SuppressOutput,
        ReadOnlyMemory<byte> SignedLiteralPrecision);
}
