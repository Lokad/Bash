using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Formatting;

/// <summary>
/// Formats printf output and reports conversion events without owning shell state.
/// </summary>
public static partial class PrintfFormatting
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private static readonly Encoding Utf8 = new UTF8Encoding(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: false);
    private const int MaximumOutputBytes = ByteMemoryBuilder.MaxMemoryBuilderBytes - 1;

    /// <summary>Recognizes an unmodified string conversion whose result can borrow the input through a write.</summary>
    internal static bool TryBorrowStringOutput(ShellValue format, IReadOnlyList<ShellValue> arguments,
        int firstArgument, out ReadOnlyMemory<byte> output)
    {
        output = default;
        var remaining = arguments.Count - firstArgument;
        if (remaining > 1 || !IsPlainStringFormat(format))
            return false;
        if (remaining == 0)
            return true;

        return TryBorrowStringArgument(arguments[firstArgument], out output);
    }

    internal static bool IsPlainStringFormat(ShellValue format) => format.Bytes.Span.SequenceEqual("%s"u8);

    private static bool IsPlainStringLineFormat(ReadOnlySpan<byte> format) =>
        format is [(byte)'%', (byte)'s', (byte)'\\', (byte)'n'] or [(byte)'%', (byte)'s', (byte)'\n'];

    internal enum DirectStringOutput { None, Borrowed, Line }

    internal enum CountAssignments : byte { Reject, Validate, Publish }

    /// <summary>Selects direct stdout output from the first format word and at most one operand.</summary>
    internal static DirectStringOutput SelectDirectStringOutput(IReadOnlyList<ShellValue> operands,
        out ReadOnlyMemory<byte> argument)
    {
        argument = default;
        var count = operands.Count;
        if (count is < 1 or > 2)
            return DirectStringOutput.None;

        var format = operands[0].Bytes;
        var output = format.Length switch
        {
            2 when format.Span.SequenceEqual("%s"u8) => DirectStringOutput.Borrowed,
            3 or 4 when IsPlainStringLineFormat(format.Span) => DirectStringOutput.Line,
            _ => DirectStringOutput.None
        };
        if (output == DirectStringOutput.None || count == 1)
            return output;

        var bytes = operands[1].Bytes;
        var maximumArgumentBytes = output == DirectStringOutput.Line ? MaximumOutputBytes - 1 : MaximumOutputBytes;
        if (bytes.Length > maximumArgumentBytes)
            return DirectStringOutput.None;
        argument = bytes;
        return output;
    }

    internal static bool TryBorrowStringArgument(ShellValue argument, out ReadOnlyMemory<byte> output)
    {
        output = default;
        var bytes = argument.Bytes;
        if (bytes.Length > MaximumOutputBytes)
            return false;
        output = bytes;
        return true;
    }

    /// <summary>
    /// Formats arguments without applying the variable assignments produced by <c>%n</c>.
    /// </summary>
    /// <remarks>
    /// Supply a caller-owned <see cref="IMemoryScope"/> as <paramref name="memoryBudget"/>.
    /// Keep it alive until every consumer of the returned buffer finishes.
    ///
    /// This output-only entry point uses the Unix epoch for the special <c>-1</c> and <c>-2</c>
    /// timestamp arguments. Shell invocations use the timestamp supplied by the evaluator.
    /// Explicit timestamp operands use the pinned Linux calendar range. An operand
    /// whose calendar year cannot be represented in that profile falls back to the Unix epoch.
    /// </remarks>
    public static ReadOnlyMemory<byte> Format(ShellValue format, IReadOnlyList<ShellValue> arguments, IMemoryBudget memoryBudget) =>
        RunSynchronously(format, arguments, CountAssignments.Validate, memoryBudget, reportDiagnostic: null).Output;

    /// <summary>Runs count writes and diagnostics in conversion order; false stops later formatting.</summary>
    /// <remarks>
    /// A null diagnostic callback discards records while retaining their effect on status.
    /// Assignment output contains the retained prefix and reports whether it discarded a suffix.
    /// </remarks>
    internal static ValueTask<(ReadOnlyMemory<byte> Output, int ExitCode, bool DiscardedSuffix)> EvaluateAsync(
        ShellValue format, IReadOnlyList<ShellValue> arguments, DateTimeOffset timestamp, bool assignOutput, IMemoryBudget memoryBudget,
        Func<PrintfVariableAssignment, ValueTask<bool>> assignCount,
        Func<Diagnostic, ValueTask<bool>>? reportDiagnostic, CancellationToken cancellationToken) =>
        new CallbackFormatter(format, arguments, timestamp, CountAssignments.Publish, assignOutput,
            memoryBudget, assignCount, reportDiagnostic, cancellationToken).RunAsync();

    /// <summary>Formats command output, rejecting the shell-only <c>%n</c> assignment.</summary>
    /// <remarks>
    /// Supply a caller-owned <see cref="IMemoryScope"/> as <paramref name="memoryBudget"/>.
    /// Keep it alive while consuming the output and diagnostics. Like <see cref="Format"/>,
    /// this method uses the Unix epoch for implicit timestamps.
    /// </remarks>
    public static PrintfResult EvaluateCommand(ShellValue format, IReadOnlyList<ShellValue> arguments, IMemoryBudget memoryBudget)
    {
        List<ShellValue>? diagnostics = null;
        using var resultMemory = new MemoryCapacity(memoryBudget, 0);
        var result = RunSynchronously(format, arguments, CountAssignments.Reject, memoryBudget, CaptureDiagnostic);
        resultMemory.DetachReservation();
        return new PrintfResult(result.Output, Array.Empty<PrintfVariableAssignment>(),
            diagnostics is null ? Array.Empty<ShellValue>() : diagnostics, result.ExitCode);

        ValueTask<bool> CaptureDiagnostic(Diagnostic diagnostic)
        {
            var records = diagnostics ??= [];
            // Every admitted diagnostic leaves room to report a later refusal.
            if (diagnostic == Diagnostic.MemoryRefusal)
                records.Add(Diagnostic.MemoryRefusalValue);
            else
            {
                resultMemory.PrepareListCapacity(records, 2);
                records.Add(diagnostic.ToValue(memoryBudget));
            }
            return ValueTask.FromResult(true);
        }
    }

    private static (ReadOnlyMemory<byte> Output, int ExitCode, bool DiscardedSuffix) RunSynchronously(
        ShellValue format, IReadOnlyList<ShellValue> arguments, CountAssignments countAssignments,
        IMemoryBudget memoryBudget, Func<Diagnostic, ValueTask<bool>>? reportDiagnostic)
    {
        var pending = new CallbackFormatter(format, arguments, DateTimeOffset.UnixEpoch, countAssignments, assignOutput: false,
            memoryBudget, assignCount: null, reportDiagnostic, CancellationToken.None).RunAsync();
        // These callbacks never suspend; do not block the synchronous formatting API.
        if (!pending.IsCompleted)
            throw new InvalidOperationException("Synchronous printf callbacks must complete synchronously.");
        return pending.GetAwaiter().GetResult();
    }

    /// <summary>A diagnostic borrows its operand through the awaited reporting callback.</summary>
    internal readonly record struct Diagnostic(string Prefix, ShellValue Operand, string Suffix)
    {
        internal static readonly Diagnostic MemoryRefusal = FromText("shared memory budget exhausted");
        internal static readonly ShellValue MemoryRefusalValue = ShellValue.FromText(MemoryRefusal.Suffix);

        internal static Diagnostic FromText(string message) => new(string.Empty, ShellValue.Empty, message);

        internal ShellValue ToValue(IMemoryBudget memoryBudget)
        {
            var length = (long)Utf8Text.StrictUtf8.GetByteCount(Prefix) + Operand.Bytes.Length
                + Utf8Text.StrictUtf8.GetByteCount(Suffix);
            if (length > ByteMemoryBuilder.MaxMemoryBuilderBytes)
                throw new ByteMemoryBuilder.LimitExceededException();
            var bytes = ScopedMemory.Allocate((int)length, memoryBudget);
            var start = Utf8Text.StrictUtf8.GetBytes(Prefix, bytes);
            Operand.Bytes.Span.CopyTo(bytes.AsSpan(start));
            Utf8Text.StrictUtf8.GetBytes(Suffix, bytes.AsSpan(start + Operand.Bytes.Length));
            return ShellValue.FromBytes(bytes);
        }
    }

    private enum OutputRetention { All, BeforeNul }

    /// <summary>Bounds the logical output and retains the bytes selected for publication.</summary>
    private sealed class OutputBuffer(ByteMemoryBuilder bytes) : IByteMemoryWriter, IDisposable
    {
        private readonly ByteMemoryBuilder _bytes = bytes;
        private int _maximumLength;
        private int _retainedLimit;
        private OutputRetention _retention;
        private int _discarded;

        public int Length => _bytes.Length + _discarded;
        public int RemainingLength => _maximumLength - Length;
        public bool HasDiscardedBytes => _discarded != 0;
        public bool IsDiscarding => HasDiscardedBytes || _bytes.Length == _retainedLimit;
        public ReadOnlyMemory<byte> RetainedBytes => _bytes.ToMemory();

        public bool TryAppend(byte value)
        {
            if (RemainingLength == 0)
                return false;
            if (!IsDiscarding && (_retention != OutputRetention.BeforeNul || value != 0))
                return _bytes.TryAppend(value);
            _discarded++;
            return true;
        }

        public bool TryAppend(int count, byte value)
        {
            if (count < 0 || count > RemainingLength)
                return false;
            if (!IsDiscarding && (_retention != OutputRetention.BeforeNul || value != 0))
            {
                var retained = Math.Min(count, _retainedLimit - _bytes.Length);
                if (!_bytes.TryAppend(retained, value))
                    return false;
                count -= retained;
            }
            _discarded += count;
            return true;
        }

        public bool TryAppend(ReadOnlySpan<byte> bytes) => TryAppendConversion(bytes, bytes.Length);

        // A conversion can provide its retained prefix and the length including its discarded suffix.
        public bool TryAppendConversion(ReadOnlySpan<byte> prefix, int length)
        {
            if (length > RemainingLength)
                return false;
            if (!IsDiscarding)
            {
                prefix = prefix[..Math.Min(prefix.Length, _retainedLimit - _bytes.Length)];
                var nul = _retention == OutputRetention.BeforeNul ? prefix.IndexOf((byte)0) : -1;
                if (nul >= 0)
                    prefix = prefix[..nul];
                if (!_bytes.TryAppend(prefix))
                    return false;
                length -= prefix.Length;
            }
            _discarded += length;
            return true;
        }

        public bool TryAppendCompleteQuote(ReadOnlySpan<byte> input, ShellQuoteStyle style)
        {
            var retained = _bytes.Length;
            var discarded = _discarded;
            if (ShellArgumentEscaping.TryAppendQuoted(this, input, style))
                return true;

            _bytes.Truncate(retained);
            _discarded = discarded;
            return false;
        }

        public void RewindByte()
        {
            if (HasDiscardedBytes)
                _discarded--;
            else
                _bytes.Truncate(_bytes.Length - 1);
        }

        public void Reset(int lengthLimit, int retainedLimit, OutputRetention mode)
        {
            _bytes.Truncate(0);
            _maximumLength = lengthLimit;
            _retainedLimit = retainedLimit;
            _retention = mode;
            _discarded = 0;
        }

        public void Begin(int lengthLimit, OutputRetention mode, IMemoryBudget budget)
        {
            _bytes.BindEmpty(budget);
            Reset(lengthLimit, lengthLimit, mode);
        }

        public ReadOnlyMemory<byte> DetachSnapshot() => _bytes.DetachSnapshot();
        public void Dispose() => _bytes.Unbind();
    }

    private sealed class CallbackFormatter(ShellValue format, IReadOnlyList<ShellValue> arguments,
        DateTimeOffset timestamp, CountAssignments countAssignments, bool assignOutput, IMemoryBudget memoryBudget,
        Func<PrintfVariableAssignment, ValueTask<bool>>? assignCount,
        Func<Diagnostic, ValueTask<bool>>? reportDiagnostic, CancellationToken cancellationToken)
        : Formatter(format, arguments, firstArgument: 0, timestamp, countAssignments, assignOutput, memoryBudget,
            reportDiagnostic != null, cancellationToken)
    {
        protected override ValueTask<bool> AssignCountAsync(PrintfVariableAssignment assignment) =>
            (assignCount ?? throw new InvalidOperationException("Count publication requires an assignment callback."))(assignment);

        protected override ValueTask<bool> ReportDiagnosticAsync(Diagnostic diagnostic) =>
            reportDiagnostic?.Invoke(diagnostic) ?? ValueTask.FromResult(true);
    }

    internal abstract partial class Formatter
    {
        private FormatInput _input;
        private OutputBuffer Output { get; } = new(ByteMemoryBuilder.CreateUnaccounted(0));
        private List<Diagnostic>? _pendingDiagnostics;
        private MemoryCapacity? _diagnosticMemory;
        private OutputBuffer? _temporaryOutput;
        private int _argumentIndex;
        private int _cycleOutputStart;
        private int _cycleCountAdjustment;
        private bool _conversionError;
        private bool _failed;
        private bool _stop;

        protected Formatter() { }

        protected Formatter(ShellValue format, IReadOnlyList<ShellValue> arguments, int firstArgument, DateTimeOffset timestamp,
            CountAssignments countAssignments, bool assignOutput, IMemoryBudget memoryBudget, bool hasDiagnosticSink,
            CancellationToken cancellationToken) =>
            BeginFormat(format, arguments, firstArgument, timestamp, countAssignments, assignOutput, memoryBudget,
                hasDiagnosticSink, cancellationToken);

        /// <summary>Installs the operands and output owner for one invocation.</summary>
        protected void BeginFormat(ShellValue format, IReadOnlyList<ShellValue> arguments, int firstArgument, DateTimeOffset timestamp,
            CountAssignments countAssignments, bool assignOutput, IMemoryBudget memoryBudget, bool hasDiagnosticSink,
            CancellationToken cancellationToken)
        {
            Output.Begin(MaximumOutputBytes, assignOutput ? OutputRetention.BeforeNul : OutputRetention.All, memoryBudget);
            _input = new FormatInput(format.Bytes, arguments, timestamp, countAssignments, assignOutput, memoryBudget,
                hasDiagnosticSink, cancellationToken);
            _argumentIndex = firstArgument;
        }

        private void ClearFormat()
        {
            _input = default;
            _pendingDiagnostics = null;
            _diagnosticMemory = null;
            _temporaryOutput = null;
            _argumentIndex = 0;
            _cycleOutputStart = 0;
            _cycleCountAdjustment = 0;
            _conversionError = false;
            _failed = false;
            _stop = false;
        }

        private readonly record struct FormatInput(ReadOnlyMemory<byte> Format, IReadOnlyList<ShellValue> Arguments,
            DateTimeOffset Timestamp, CountAssignments CountAssignments, bool AssignOutput, IMemoryBudget MemoryBudget,
            bool HasDiagnosticSink, CancellationToken CancellationToken);

        /// <summary>Publishes a reached count assignment. Returning false stops conversion.</summary>
        protected abstract ValueTask<bool> AssignCountAsync(PrintfVariableAssignment assignment);

        /// <summary>Reports a reached diagnostic through its settled write. Returning false stops conversion.</summary>
        protected abstract ValueTask<bool> ReportDiagnosticAsync(Diagnostic diagnostic);

        private bool TryGetArgument(out ShellValue argument)
        {
            if (_argumentIndex >= _input.Arguments.Count)
            {
                argument = ShellValue.Empty;
                return false;
            }

            argument = _input.Arguments[_argumentIndex++];
            return true;
        }

        private void AddWarning(string message) => AddDiagnostic(Diagnostic.FromText(message));

        private void AddFatalDiagnostic(string message) => AddFatalDiagnostic(Diagnostic.FromText(message));

        private void AddFatalDiagnostic(Diagnostic diagnostic)
        {
            AddDiagnostic(diagnostic);
            _failed = true;
        }

        private void AddDiagnostic(Diagnostic diagnostic)
        {
            if (!_input.HasDiagnosticSink)
                return;
            var pending = _pendingDiagnostics ??= [];
            (_diagnosticMemory ??= new MemoryCapacity(_input.MemoryBudget, 0)).PrepareListCapacity(pending, 1);
            pending.Add(diagnostic);
        }

        private void AppendByte(byte value) => TryAppendByte(Output, value);

        private void AppendPadding(int count, byte value)
        {
            if (_failed)
                return;

            if (count > Output.RemainingLength)
            {
                FailOutputLimit();
                return;
            }
            var quantum = Output.IsDiscarding ? count : 64 * 1024;
            while (count > 0)
            {
                _input.CancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(count, quantum);
                if (!Output.TryAppend(length, value))
                {
                    FailOutputLimit();
                    return;
                }
                count -= length;
            }
        }

        private bool TryAppendByte(OutputBuffer output, byte value)
        {
            if (_failed)
                return false;

            if (output.TryAppend(value))
                return true;

            FailOutputLimit();
            return false;
        }

        private bool TryAppendBytes(OutputBuffer output, ReadOnlySpan<byte> values)
        {
            if (_failed)
                return false;

            if (output.TryAppend(values))
                return true;

            FailOutputLimit();
            return false;
        }

        private void AppendText(string text)
        {
            const int CharacterChunkLength = 256;
            Span<byte> encoded = stackalloc byte[1024];
            for (var index = 0; index < text.Length;)
            {
                var characterLength = Math.Min(CharacterChunkLength, text.Length - index);
                if (index + characterLength < text.Length
                    && char.IsHighSurrogate(text[index + characterLength - 1])
                    && char.IsLowSurrogate(text[index + characterLength]))
                {
                    characterLength--;
                }

                var encodedLength = Utf8.GetBytes(text.AsSpan(index, characterLength), encoded);
                if (!TryAppendBytes(Output, encoded[..encodedLength]))
                    return;
                index += characterLength;
            }
        }

        private OutputBuffer GetTemporaryOutput(int requestedCapacity, int maximumLength, int? outputPrecision)
        {
            var retention = _input.AssignOutput ? OutputRetention.BeforeNul : OutputRetention.All;
            var retainedLimit = Output.IsDiscarding ? 0 : Math.Min(maximumLength, outputPrecision ?? maximumLength);
            _temporaryOutput ??= new OutputBuffer(new ByteMemoryBuilder(
                Math.Min(Math.Clamp(requestedCapacity, 16, 4096), retainedLimit), _input.MemoryBudget));
            _temporaryOutput.Reset(maximumLength, retainedLimit, retention);
            return _temporaryOutput;
        }

        private void FailOutputLimit()
        {
            AddFatalDiagnostic($"output exceeds {MaximumOutputBytes} bytes");
            _stop = true;
        }
    }
}
