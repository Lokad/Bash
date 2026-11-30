using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    [Flags]
    private enum ShoptFlags { None = 0, Print = 1, Quiet = 2, SetOptions = 4, Enable = 8, Disable = 16 }

    private async Task<EvaluationResult> EvaluateBuiltinShoptAsync(
        IReadOnlyList<ShellValue> words, Variables variables, EvaluationContext context, bool negated)
    {
        var command = words[0];
        var prefix = GetBuiltinDiagnosticPrefix(context);
        var cursor = new ShortOptionCursor(words);
        var flags = ShoptFlags.None;
        while (cursor.TryReadFlag(out var flag))
        {
            CheckCancellation();
            var selected = flag.Span[0] switch
            {
                (byte)'p' => ShoptFlags.Print,
                (byte)'q' => ShoptFlags.Quiet,
                (byte)'o' => ShoptFlags.SetOptions,
                (byte)'s' => ShoptFlags.Enable,
                (byte)'u' => ShoptFlags.Disable,
                _ => ShoptFlags.None
            };
            if (selected == ShoptFlags.None)
            {
                await WriteInvalidShortOptionUnlessStderrClosedAsync(command, ShellValue.FromByte((byte)'-'),
                    flag, BuiltinKind.Shopt, "shopt", prefix).ConfigureAwait(false);
                return await FinishAsync(2).ConfigureAwait(false);
            }
            flags |= selected;
        }
        if (cursor.RequestedHelp)
            return await WriteBuiltinHelpUnlessStdoutClosedAsync(command, BuiltinKind.Shopt, "shopt", negated).ConfigureAwait(false);

        var mode = flags & (ShoptFlags.Enable | ShoptFlags.Disable);
        if (mode == (ShoptFlags.Enable | ShoptFlags.Disable))
        {
            await ReportBuiltinDiagnosticAsync(command, "cannot set and unset shell options simultaneously", context)
                .ConfigureAwait(false);
            return await FinishAsync(1).ConfigureAwait(false);
        }

        var setOptions = (flags & ShoptFlags.SetOptions) != 0;
        var first = cursor.ArgumentIndex;
        var listing = first == words.Count;
        var status = 0;
        var outputClosed = (flags & ShoptFlags.Quiet) != 0;
        using var output = !outputClosed && (listing || mode == ShoptFlags.None)
            ? new ByteMemoryBuilder(0, Memory.Budget)
            : null;
        if (listing && output != null)
        {
            var entries = ShellOptions.Names(setOptions);
            var batch = false;
            if (!GetStdOutDescriptor().IsClosed)
            {
                var length = 0;
                foreach (var entry in entries)
                {
                    var enabled = _state.HasOption(entry.Option);
                    if (IsListed(enabled))
                        length += FormatRow(entry.Name, enabled, destination: null);
                }
                // A narrow allowance can still admit and reuse the original row buffer.
                batch = output.TryEnsureCapacity(length, exactCapacity: true);
            }

            foreach (var entry in entries)
            {
                var enabled = _state.HasOption(entry.Option);
                if (!IsListed(enabled))
                    continue;
                if (batch)
                    FormatRow(entry.Name, enabled, output);
                else
                    await WriteRowAsync(entry.Name, enabled).ConfigureAwait(false);
            }
            if (batch && output.Length != 0)
            {
                var result = await ExecuteWriteAsync(GetStdOutDescriptor(), output.ToMemory()).ConfigureAwait(false);
                output.Dispose();
                await ReportBuiltinWriteFailureAsync(command, result, prefix).ConfigureAwait(false);
                status = result.IsError ? 1 : 0;
            }
        }
        for (var index = first; index < words.Count; index++)
        {
            CheckCancellation();
            var name = words[index];
            var option = ShellOptions.Find(name.Bytes.Span, setOptions);
            var state = _state.HasOption(option);
            var enabled = mode == ShoptFlags.Enable;
            var fixedOption = (option & ShellOptions.Fixed) != 0;
            var rejectsChange = fixedOption && mode != ShoptFlags.None && state != enabled;
            if (option == ShellOption.None || rejectsChange)
            {
                await ReportBuiltinDiagnosticAsync([command], [name, ShellValue.FromText(setOptions
                    ? ": invalid option name" : ": invalid shell option name")], context).ConfigureAwait(false);
                // The named -o write path reports invalid options without accumulating the query status.
                if (!setOptions || mode == ShoptFlags.None || rejectsChange)
                    status = 1;
                continue;
            }
            if (mode == ShoptFlags.None)
            {
                if (!state)
                    status = 1;
                await WriteRowAsync(name, state).ConfigureAwait(false);
            }
            else if (!fixedOption)
                _state.SetOption(option, enabled);
        }
        if (!listing && mode != ShoptFlags.None)
        {
            if (!setOptions)
                _state.PublishBashOptions();
            InvalidateOptionExport(variables, setOptions ? ShellOptions.SetOptionsName : ShellOptions.BashOptionsName);
        }
        return await FinishAsync(status).ConfigureAwait(false);

        bool IsListed(bool enabled) => mode == ShoptFlags.None || enabled == (mode == ShoptFlags.Enable);

        async Task WriteRowAsync(ShellValue name, bool enabled)
        {
            if (outputClosed || output == null)
                return;
            output.Truncate(0);
            FormatRow(name, enabled, output);
            var result = await WriteBuiltinOutputAsync(command, output.ToMemory(), prefix).ConfigureAwait(false);
            outputClosed = !result.CanAcceptMore;
            if (result.IsError)
                status = 1;
        }

        int FormatRow(ShellValue name, bool enabled, ByteMemoryBuilder? destination)
        {
            if ((flags & ShoptFlags.Print) != 0)
            {
                ReadOnlySpan<byte> operation = setOptions
                    ? enabled ? "set -o "u8 : "set +o "u8
                    : enabled ? "shopt -s "u8 : "shopt -u "u8;
                destination?.Append(operation).Append(name.Bytes).Append((byte)'\n');
                return operation.Length + name.Bytes.Length + 1;
            }

            var padding = "               "u8[..Math.Max(0, 15 - name.Bytes.Length)];
            var state = enabled ? "\ton\n"u8 : "\toff\n"u8;
            destination?.Append(name.Bytes).Append(padding).Append(state);
            return name.Bytes.Length + padding.Length + state.Length;
        }

        Task<EvaluationResult> FinishAsync(int status) =>
            FinalizeResultAsync(EvaluationResult.FromExitCode(status), negated);
    }
}
