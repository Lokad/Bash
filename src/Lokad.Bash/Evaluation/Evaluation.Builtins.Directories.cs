using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    /// <summary>Scans pwd flags as argument fields are expanded, without retaining ignored operands.</summary>
    private struct PwdOptions
    {
        public bool Finished { get; private set; }
        public bool RequestedHelp { get; private set; }
        public ReadOnlyMemory<byte> InvalidFlag { get; private set; }

        public void Read(ShellValue field)
        {
            var bytes = field.Bytes;
            var kind = ClassifyShortOptionField(bytes.Span);
            if (kind != ShortOptionField.Flags)
            {
                Finished = true;
                RequestedHelp = kind == ShortOptionField.Help;
                return;
            }

            var invalid = bytes.Span[1..].IndexOfAnyExcept((byte)'L', (byte)'P');
            if (invalid >= 0)
            {
                InvalidFlag = bytes.Slice(invalid + 1, 1);
                Finished = true;
            }
        }
    }

    /// <summary>
    /// Handles the <c>pwd</c> builtin, emitting the current directory to stdout.
    /// </summary>
    /// <returns>The finalized evaluation result.</returns>
    private async Task<EvaluationResult> EvaluateBuiltinPwdAsync(ShellValue name, PwdOptions options, EvaluationContext context, bool negated)
    {
        if (!options.InvalidFlag.IsEmpty)
        {
            await WriteInvalidShortOptionUnlessStderrClosedAsync(name, ShellValue.FromText("-"), options.InvalidFlag,
                    BuiltinKind.Pwd, "pwd", GetBuiltinDiagnosticPrefix(context))
                .ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(2), negated);
        }
        if (options.RequestedHelp)
            return await WriteBuiltinHelpUnlessStdoutClosedAsync(name, BuiltinKind.Pwd, "pwd", negated)
                .ConfigureAwait(false);

        var output = await WriteDirectoryStackAsync("pwd", 0, DirectoryStackLayout.Compact, ShellValue.Empty, context)
            .ConfigureAwait(false);
        var exitCode = output.IsError ? 1 : 0;
        return FinalizeResult(EvaluationResult.FromExitCode(exitCode), negated);
    }

    /// <summary>
    /// Handles the <c>cd</c> builtin, updating the working directory and related variables.
    /// </summary>
    /// <returns>The finalized evaluation result.</returns>
    private async Task<EvaluationResult> EvaluateBuiltinCdAsync(
        IReadOnlyList<ShellValue> words,
        Variables variables,
        Variables.CommandBindings? bindings,
        EvaluationContext context,
        bool negated)
    {
        var options = new ShortOptionCursor(words);
        ReadOnlyMemory<byte> physicalFlag = default;
        while (options.TryReadFlag(out var flag))
        {
            switch (flag.Span[0])
            {
                case (byte)'L': physicalFlag = default; continue;
                case (byte)'P': physicalFlag = flag; continue;
                // Bash's -e checks only the physical working directory.
                case (byte)'e': continue;
            }
            return await RejectOptionAsync(flag).ConfigureAwait(false);
        }

        if (options.RequestedHelp)
            return await WriteBuiltinHelpUnlessStdoutClosedAsync(words[0], BuiltinKind.Cd, "cd", negated)
                .ConfigureAwait(false);
        if (!physicalFlag.IsEmpty)
            return await RejectOptionAsync(physicalFlag).ConfigureAwait(false);

        var first = options.ArgumentIndex;
        if (words.Count - first > 1)
            return await FailAsync("too many arguments").ConfigureAwait(false);

        var destination = first < words.Count ? words[first] : ShellValue.Empty;
        var selection = first == words.Count ? DirectoryOperandKind.Home : ClassifyDirectoryOperand(destination);
        var result = await ChangeToDirectoryOperandAsync(
                DirectoryChangeKind.ChangeDirectory, destination, selection, variables, bindings, context)
            .ConfigureAwait(false);
        return FinalizeResult(result, negated);

        async Task<EvaluationResult> RejectOptionAsync(ReadOnlyMemory<byte> flag)
        {
            await WriteInvalidShortOptionUnlessStderrClosedAsync(words[0], ShellValue.FromText("-"), flag,
                    BuiltinKind.Cd, "cd", GetBuiltinDiagnosticPrefix(context)).ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(2), negated);
        }

        async Task<EvaluationResult> FailAsync(string message)
        {
            await ReportBuiltinDiagnosticAsync(ShellValue.FromText("cd"), message, context).ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(1), negated);
        }
    }

    /// <summary>
    /// Handles the <c>dirs</c> builtin by printing or clearing the directory stack.
    /// </summary>
    /// <returns>The finalized evaluation result.</returns>
    private async Task<EvaluationResult> EvaluateBuiltinDirsAsync(
        IReadOnlyList<ShellValue> words,
        Variables variables,
        EvaluationContext context,
        bool negated)
    {
        if (words.Count > 1 && words[1].Bytes.Span.SequenceEqual("--help"u8))
            return await WriteBuiltinHelpUnlessStdoutClosedAsync(words[0], BuiltinKind.Dirs, "dirs", negated)
                .ConfigureAwait(false);
        var documentation = BuiltinDocumentation.For(BuiltinKind.Dirs);

        var clear = false;
        var fullPaths = false;
        var layout = DirectoryStackLayout.Compact;
        DirectoryStackIndex index = default;
        for (var position = 1; position < words.Count; position++)
        {
            var operand = words[position];
            var option = operand.Bytes.Span;
            if (option.SequenceEqual("--"u8))
                break;
            if (option.SequenceEqual("-c"u8))
                clear = true;
            else if (option.SequenceEqual("-l"u8))
                fullPaths = true;
            else if (option.SequenceEqual("-v"u8))
                layout = DirectoryStackLayout.Numbered;
            else if (option.SequenceEqual("-p"u8))
            {
                if (layout == DirectoryStackLayout.Compact)
                    layout = DirectoryStackLayout.Lines;
            }
            else
            {
                if (option is not [(byte)'+' or (byte)'-', ..])
                    return await ReportDirectoryStackUsageAsync("dirs", documentation, operand, ": invalid option", context, negated)
                        .ConfigureAwait(false);
                index = ReadDirectoryStackIndex(operand, _state.DirectoryStackCount);
                if (index.Kind == DirectoryStackIndexKind.Malformed)
                    return await ReportDirectoryStackUsageAsync("dirs", documentation, index.Operand, ": invalid number", context, negated)
                        .ConfigureAwait(false);
            }
        }
        if (clear)
        {
            CheckCancellation();
            _state.ResetDirectoryStack();
            return FinalizeResult(EvaluationResult.FromExitCode(0), negated);
        }
        if (index.Kind == DirectoryStackIndexKind.OutOfRange)
            return await ReportDirectoryStackIndexAsync("dirs", ShellValue.FromBytes(index.Operand.Bytes[1..]), context, negated)
                .ConfigureAwait(false);
        var home = !fullPaths && variables.TryGetExpansionValue("HOME", out var value) ? value : ShellValue.Empty;
        var output = await WriteDirectoryStackAsync("dirs", index.Kind == DirectoryStackIndexKind.Selected ? index.Position : null,
            layout, home, context).ConfigureAwait(false);
        return FinalizeResult(EvaluationResult.FromExitCode(output.IsError ? 1 : 0), negated);
    }

    /// <summary>
    /// Handles the <c>pushd</c> builtin by pushing a directory or swapping stack entries.
    /// </summary>
    /// <returns>The finalized evaluation result.</returns>
    private async Task<EvaluationResult> EvaluateBuiltinPushdAsync(
        IReadOnlyList<ShellValue> words,
        Variables variables,
        Variables.CommandBindings? bindings,
        EvaluationContext context,
        bool negated)
    {
        var operands = ReadDirectoryStackOperands(words, BuiltinKind.Pushd);
        if (operands.RequiresOptionHandling)
            return await FinishDirectoryStackOperandsAsync(BuiltinKind.Pushd, operands, words, context, negated).ConfigureAwait(false);
        if (operands.Index.Kind == DirectoryStackIndexKind.OutOfRange)
            return await ReportDirectoryStackIndexAsync("pushd", operands.Index.Operand, context, negated).ConfigureAwait(false);
        if (operands.Index.Kind == DirectoryStackIndexKind.Selected)
        {
            CheckCancellation();
            var target = _state.RotateSavedDirectories(operands.Index.Position, Memory);
            if (operands.KeepDirectory)
                return FinalizeResult(EvaluationResult.FromExitCode(0), negated);

            var rotated = await ChangeToSavedDirectoryAsync(DirectoryChangeKind.RotateDirectories, target, variables, bindings, context)
                .ConfigureAwait(false);
            return FinalizeResult(rotated, negated);
        }

        if (operands.NextOperand == words.Count)
        {
            if (operands.KeepDirectory)
                return FinalizeResult(EvaluationResult.FromExitCode(0), negated);
            if (_state.DirectoryStackCount < 2)
            {
                await ReportBuiltinDiagnosticAsync(ShellValue.FromText("pushd"), "no other directory", context).ConfigureAwait(false);
                return FinalizeResult(EvaluationResult.FromExitCode(1), negated);
            }

            var result = await ChangeToSavedDirectoryAsync(DirectoryChangeKind.SwapDirectories,
                _state.GetDirectoryStackEntry(1), variables, bindings, context).ConfigureAwait(false);
            return FinalizeResult(result, negated);
        }

        var operand = words[operands.NextOperand];
        if (operands.KeepDirectory)
        {
            CheckCancellation();
            _state.PushDeferredDirectory(operand, Memory);
            return await FinishStackEditAsync("pushd", variables, context, negated).ConfigureAwait(false);
        }

        var pushResult = await ChangeToDirectoryOperandAsync(DirectoryChangeKind.PushDirectory, operand,
                ClassifyDirectoryOperand(operand), variables, bindings, context)
            .ConfigureAwait(false);
        return FinalizeResult(pushResult, negated);
    }

    /// <summary>
    /// Handles the <c>popd</c> builtin by popping the directory stack and updating the current directory.
    /// </summary>
    /// <returns>The finalized evaluation result.</returns>
    private async Task<EvaluationResult> EvaluateBuiltinPopdAsync(
        IReadOnlyList<ShellValue> words, Variables variables, Variables.CommandBindings? bindings, EvaluationContext context, bool negated)
    {
        var operands = ReadDirectoryStackOperands(words, BuiltinKind.Popd);
        if (operands.RequiresOptionHandling)
            return await FinishDirectoryStackOperandsAsync(BuiltinKind.Popd, operands, words, context, negated).ConfigureAwait(false);
        if (_state.DirectoryStackCount < 2)
        {
            await ReportBuiltinDiagnosticAsync(ShellValue.FromText("popd"), "directory stack empty", context).ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(1), negated);
        }

        if (operands.Index.Kind == DirectoryStackIndexKind.OutOfRange)
            return await ReportDirectoryStackIndexAsync("popd", operands.Index.Operand, context, negated).ConfigureAwait(false);
        var position = operands.Index.Kind == DirectoryStackIndexKind.Selected ? operands.Index.Position : 0;
        if (position > 0 || operands.KeepDirectory)
        {
            CheckCancellation();
            _state.RemoveSavedDirectory(Math.Max(1, position));
            return await FinishStackEditAsync("popd", variables, context, negated).ConfigureAwait(false);
        }

        var result = await ChangeToSavedDirectoryAsync(DirectoryChangeKind.PopDirectory,
            _state.GetDirectoryStackEntry(1), variables, bindings, context).ConfigureAwait(false);
        return FinalizeResult(result, negated);
    }

    private enum DirectoryStackIndexKind { Absent, Selected, Malformed, OutOfRange }

    private readonly struct DirectoryStackIndex
    {
        private DirectoryStackIndex(DirectoryStackIndexKind kind, int position, ShellValue operand)
        {
            Kind = kind;
            Position = position;
            Operand = operand;
        }

        public DirectoryStackIndexKind Kind { get; }
        public int Position { get; }
        public ShellValue Operand { get; }

        public static DirectoryStackIndex Selected(int position, ShellValue operand) => new(DirectoryStackIndexKind.Selected, position, operand);
        public static DirectoryStackIndex Malformed(ShellValue operand) => new(DirectoryStackIndexKind.Malformed, 0, operand);
        public static DirectoryStackIndex OutOfRange(ShellValue operand) => new(DirectoryStackIndexKind.OutOfRange, 0, operand);
    }

    private enum DirectoryStackOperandOutcome { Parsed, Help, InvalidArgument, TooManyArguments }

    private readonly record struct DirectoryStackOperands(
        int NextOperand, bool KeepDirectory, DirectoryStackIndex Index, DirectoryStackOperandOutcome Outcome)
    {
        public bool RequiresOptionHandling => Outcome != DirectoryStackOperandOutcome.Parsed || Index.Kind == DirectoryStackIndexKind.Malformed;
    }

    private DirectoryStackOperands ReadDirectoryStackOperands(IReadOnlyList<ShellValue> words, BuiltinKind kind)
    {
        if (words.Count > 1 && words[1].Bytes.Span.SequenceEqual("--help"u8))
            return new DirectoryStackOperands(1, false, default, DirectoryStackOperandOutcome.Help);

        var push = kind == BuiltinKind.Pushd;
        var size = _state.DirectoryStackCount;
        var keep = false;
        DirectoryStackIndex index = default;
        var next = 1;
        for (; next < words.Count; next++)
        {
            var operand = words[next];
            if (operand.Bytes.Span.SequenceEqual("-n"u8))
            {
                keep = true;
                continue;
            }
            if (operand.Bytes.Span.SequenceEqual("--"u8))
            {
                next++;
                break;
            }
            if (!push && operand.IsEmpty)
            {
                // An empty popd operand ends scanning and selects a saved entry from the bottom.
                if (index.Kind == DirectoryStackIndexKind.Absent)
                    index = DirectoryStackIndex.Selected(size - 1, ShellValue.Empty);
                else if (index.Kind == DirectoryStackIndexKind.Selected && index.Operand.Bytes.Span[0] == (byte)'+')
                    index = DirectoryStackIndex.Selected(size - index.Position - 1, index.Operand);
                if (index.Kind == DirectoryStackIndexKind.Selected && index.Position == 0)
                    index = DirectoryStackIndex.OutOfRange(index.Operand);
                break;
            }
            if (operand.Bytes.Span is not [(byte)'+' or (byte)'-', ..]
                || push && operand.Bytes.Span.SequenceEqual("-"u8))
            {
                if (!push)
                    return new DirectoryStackOperands(next, keep, index, DirectoryStackOperandOutcome.InvalidArgument);
                break;
            }
            index = ReadDirectoryStackIndex(operand, size);
            if (index.Kind == DirectoryStackIndexKind.Malformed || push && index.Kind == DirectoryStackIndexKind.OutOfRange)
                break;
        }
        var outcome = push && !keep && index.Kind == DirectoryStackIndexKind.Absent && words.Count - next > 1
            ? DirectoryStackOperandOutcome.TooManyArguments : DirectoryStackOperandOutcome.Parsed;
        return new DirectoryStackOperands(next, keep, index, outcome);
    }

    private static DirectoryStackIndex ReadDirectoryStackIndex(ShellValue operand, int size)
    {
        var bytes = operand.Bytes.Span;
        if (!Integers.TryParseBuiltinNumber(bytes[1..], out var count))
            return DirectoryStackIndex.Malformed(operand);
        if (count < 0 || count >= size)
            return DirectoryStackIndex.OutOfRange(operand);
        var position = bytes[0] == (byte)'-' ? size - (int)count - 1 : (int)count;
        return DirectoryStackIndex.Selected(position, operand);
    }

    private async Task<EvaluationResult> FinishDirectoryStackOperandsAsync(
        BuiltinKind kind, DirectoryStackOperands operands, IReadOnlyList<ShellValue> words, EvaluationContext context, bool negated)
    {
        var name = kind == BuiltinKind.Pushd ? "pushd" : "popd";
        if (operands.Outcome == DirectoryStackOperandOutcome.Help)
            return await WriteBuiltinHelpUnlessStdoutClosedAsync(words[0], kind, name, negated)
                .ConfigureAwait(false);
        if (operands.Outcome == DirectoryStackOperandOutcome.TooManyArguments)
        {
            await ReportBuiltinDiagnosticAsync(words[0], "too many arguments", context).ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(1), negated);
        }

        var malformedIndex = operands.Index.Kind == DirectoryStackIndexKind.Malformed;
        var operand = malformedIndex ? operands.Index.Operand : words[operands.NextOperand];
        return await ReportDirectoryStackUsageAsync(name, BuiltinDocumentation.For(kind), operand,
            malformedIndex ? ": invalid number" : ": invalid argument", context, negated).ConfigureAwait(false);
    }

    private async Task<EvaluationResult> ReportDirectoryStackUsageAsync(string name, BuiltinDocumentation documentation,
        ShellValue operand, string reason, EvaluationContext context, bool negated)
    {
        var command = ShellValue.FromText(name);
        await WriteDiagnosticAsync([command], [operand, ShellValue.FromText(reason)], _builtinDiagnostics,
                ClosedStderrHandling.Discard, GetBuiltinDiagnosticPrefix(context))
            .ConfigureAwait(false);
        await WriteDiagnosticUnlessStderrClosedAsync([command],
                [ShellValue.FromText("usage: "), ShellValue.FromText(documentation.Synopsis(name))], _builtinDiagnostics)
            .ConfigureAwait(false);
        return FinalizeResult(EvaluationResult.FromExitCode(2), negated);
    }

    private async Task<EvaluationResult> ReportDirectoryStackIndexAsync(string name, ShellValue operand,
        EvaluationContext context, bool negated)
    {
        var command = ShellValue.FromText(name);
        if (_state.DirectoryStackCount == 1)
            await ReportBuiltinDiagnosticAsync(command, "directory stack empty", context).ConfigureAwait(false);
        else
            await ReportBuiltinDiagnosticAsync([command], [operand, ShellValue.FromText(": directory stack index out of range")], context)
                .ConfigureAwait(false);
        return FinalizeResult(EvaluationResult.FromExitCode(1), negated);
    }

    private async Task<EvaluationResult> FinishStackEditAsync(string name, Variables variables, EvaluationContext context, bool negated)
    {
        await WriteDirectoryStackAsync(name, variables, context).ConfigureAwait(false);
        return FinalizeResult(EvaluationResult.FromExitCode(0), negated);
    }

    private enum DirectoryOperandKind { Explicit, Home, Previous }

    private static DirectoryOperandKind ClassifyDirectoryOperand(ShellValue operand) =>
        operand.Bytes.Span.SequenceEqual("-"u8) ? DirectoryOperandKind.Previous : DirectoryOperandKind.Explicit;

    private async Task<EvaluationResult> ChangeToDirectoryOperandAsync(
        DirectoryChangeKind kind, ShellValue destination, DirectoryOperandKind selection, Variables variables,
        Variables.CommandBindings? bindings, EvaluationContext context)
    {
        if (selection != DirectoryOperandKind.Explicit)
        {
            var variable = selection == DirectoryOperandKind.Home ? "HOME" : "OLDPWD";
            if (!variables.TryGetExpansionValue(variable, out destination))
            {
                if (kind == DirectoryChangeKind.SwapDirectories)
                {
                    CheckCancellation();
                    _state.ApplyDirectoryLookup(kind, _state.CurrentDirectory, succeeded: false, Memory);
                }
                await ReportBuiltinDiagnosticAsync(ShellValue.FromText(DirectoryCommandName(kind)),
                    variable + " not set", context).ConfigureAwait(false);
                return EvaluationResult.FromExitCode(1);
            }
        }

        var target = await DecodeExpandedValueAsync(destination).ConfigureAwait(false);
        if (HasPendingExpansionError)
            return EvaluationResult.FromExitCode(1);
        using var announcement = selection == DirectoryOperandKind.Previous
            ? new ByteMemoryBuilder(checked(destination.Bytes.Length + 1), Memory.Budget) : null;
        announcement?.Append(destination.Bytes).Append((byte)'\n');
        return await ExecuteDirectoryChangeAsync(kind, target, variables, bindings, context, announcement,
            searchAlternatives: selection == DirectoryOperandKind.Explicit).ConfigureAwait(false);
    }

    private Task<EvaluationResult> ChangeToSavedDirectoryAsync(
        DirectoryChangeKind kind, EvaluationState.DirectoryStackEntry entry,
        Variables variables, Variables.CommandBindings? bindings, EvaluationContext context)
    {
        if (entry.Path is { } path)
            return ExecuteDirectoryChangeAsync(kind, path, path.Path, variables, bindings, context, default);

        var operand = entry.DeferredPath;
        return ChangeToDirectoryOperandAsync(kind, operand, ClassifyDirectoryOperand(operand), variables, bindings, context);
    }

    private async Task<EvaluationResult> ExecuteDirectoryChangeAsync(
        DirectoryChangeKind kind, string target, Variables variables, Variables.CommandBindings? bindings,
        EvaluationContext context, ByteMemoryBuilder? announcement, bool searchAlternatives)
    {
        if (searchAlternatives && target is not ("." or "..")
            && !target.StartsWith('/') && !target.StartsWith("./", StringComparison.Ordinal)
            && !target.StartsWith("../", StringComparison.Ordinal)
            && variables.TryGetExpansionValue("CDPATH", out var cdPath) && !cdPath.IsEmpty
            && await TryChangeThroughCdPathAsync(cdPath.Bytes).ConfigureAwait(false) is { } searched)
            return searched;

        var resolved = await ResolveDirectoryCandidateAsync(target, Memory.Workspace).ConfigureAwait(false);
        ShellValue? alternateSpelling = null;
        if (searchAlternatives && _state.HasOption(ShellOption.CdableVariables)
            && (resolved == null || !IsDirectory(resolved.Value.Lookup))
            && variables.TryGetExpansionValue(target, out var destination))
        {
            var alternate = await DecodeExpandedValueAsync(destination).ConfigureAwait(false);
            if (HasPendingExpansionError)
                return EvaluationResult.FromExitCode(1);
            resolved = await ResolveDirectoryCandidateAsync(alternate, Memory.Workspace).ConfigureAwait(false);
            alternateSpelling = destination;
        }

        if (resolved is { } candidate)
        {
            using var alternateOutput = alternateSpelling.HasValue && IsDirectory(candidate.Lookup)
                ? new ByteMemoryBuilder(checked(alternateSpelling.Value.Bytes.Length + 1), Memory.Budget) : null;
            var alternateBytes = alternateOutput?.Append(alternateSpelling.GetValueOrDefault().Bytes)
                .Append((byte)'\n').ToMemory() ?? default;
            return await FinishDirectoryChangeAsync(kind, candidate.Path, target, candidate.Lookup,
                variables, bindings, context, alternateBytes, announcement).ConfigureAwait(false);
        }
        announcement?.Dispose();
        await ReportBuiltinOperationErrorAsync(ShellValue.FromText(DirectoryCommandName(kind)), string.Empty,
            target, new OperationError("invalid path\n"), GetBuiltinDiagnosticPrefix(context)).ConfigureAwait(false);
        return EvaluationResult.FromExitCode(1);

        async Task<EvaluationResult?> TryChangeThroughCdPathAsync(ReadOnlyMemory<byte> remaining)
        {
            using var lookupMemory = new MemoryCapacity(Memory.Budget, 0);
            var scope = new ScopedEvaluation(this, variables, context);
            while (true)
            {
                CheckCancellation();
                var separator = remaining.Span.IndexOf((byte)':');
                var component = separator < 0 ? remaining : remaining[..separator];
                var (prefix, suffix) = WordExpansion.ExpandPathTilde(component, scope);
                var joined = JoinSearchPathComponent(prefix, suffix, target, lookupMemory);
                if (joined != null && await ResolveDirectoryCandidateAsync(joined, lookupMemory).ConfigureAwait(false)
                    is { } candidate && IsDirectory(candidate.Lookup))
                {
                    var (path, lookup) = candidate;
                    ReadOnlyMemory<byte> output = default;
                    if (!component.IsEmpty)
                    {
                        var byteCount = Utf8Text.StrictUtf8.GetByteCount(path.Path);
                        Memory.Charge(lookupMemory, checked(33L + byteCount));
                        output = Utf8Text.EncodeLine(path.Path, byteCount);
                    }
                    // The command holds the new retained head after the candidate workspace is retired.
                    Memory.PrepareRetainedStorage(checked(48L + 2L * path.Path.Length));
                    return await FinishDirectoryChangeAsync(kind, path, target, lookup,
                        variables, bindings, context, output, previousDirectoryAnnouncement: null).ConfigureAwait(false);
                }
                lookupMemory.Resize(0);
                if (separator < 0)
                    return null;
                remaining = remaining[(separator + 1)..];
            }
        }
    }

    private static bool IsDirectory(FilePathResolutionResult result) =>
        result.Error == null && result.Info.Kind == FilePathKind.Directory;

    private async ValueTask<(ShellPath Path, FilePathResolutionResult Lookup)?> ResolveDirectoryCandidateAsync(
        string target, MemoryCapacity owner)
    {
        var current = _state.CurrentDirectory;
        if (target.Length == 0)
            return (current, await LookupDirectoryAsync(current).ConfigureAwait(false));
        if (!RawShellPath.TryParse(target, out var raw))
            return null;

        var outerBytes = owner.Bytes;
        var start = 0;
        if (target.Contains("..", StringComparison.Ordinal))
        {
            var hasNewDirectory = false;
            for (var offset = 0; offset < target.Length;)
            {
                CheckCancellation();
                var end = target.IndexOf('/', offset);
                if (end < 0)
                    end = target.Length;
                var segment = target.AsSpan(offset, end - offset);
                if (segment.SequenceEqual(".."))
                {
                    if (hasNewDirectory)
                    {
                        var checkpoint = Normalize(SlicePath(start, offset), current);
                        var lookup = await LookupDirectoryAsync(checkpoint).ConfigureAwait(false);
                        if (!IsDirectory(lookup))
                            return (checkpoint, lookup);

                        current = checkpoint;
                        start = offset;
                        hasNewDirectory = false;
                        // Keep only the normalized basis across successive checkpoint lookups.
                        owner.Resize(checked(outerBytes + 48L + 2L * checkpoint.Path.Length));
                    }
                }
                else if (!segment.IsEmpty && !segment.SequenceEqual("."))
                {
                    hasNewDirectory = true;
                }
                offset = end + 1;
            }
        }

        var resolved = Normalize(start == 0 ? raw : SlicePath(start, target.Length), current);
        return (resolved, await LookupDirectoryAsync(resolved).ConfigureAwait(false));

        RawShellPath SlicePath(int from, int to)
        {
            Memory.Charge(owner, checked(48L + 2L * (to - from)));
            return raw.Slice(from, to - from);
        }

        ShellPath Normalize(RawShellPath path, ShellPath basis)
        {
            var length = (long)path.Raw.Length + (path.Raw[0] == '/' ? 0 : (long)basis.Path.Length + 1);
            // Cover the combined and normalized text plus overlapping segment buffers.
            Memory.Charge(owner, checked(256 + 16 * length));
            return path.ToAbsoluteClamped(basis, requiredDirectories: null);
        }
    }

    /// <summary>Looks up the admitted candidate before any directory state is published.</summary>
    private async Task<FilePathResolutionResult> LookupDirectoryAsync(ShellPath target)
    {
        CheckCancellation();
        var result = await PathInfosOperation.AsTask(PublishOperation,
            [new FilePathLookup(target, FileLinkFollowing.Follow)], FilePathInfoRequest.KindOnly, GetFileLookupFrame()).ConfigureAwait(false);
        CheckCancellation();
        return result[0];
    }

    private async Task<EvaluationResult> ExecuteDirectoryChangeAsync(
        DirectoryChangeKind kind, ShellPath target, string diagnosticPath, Variables variables, Variables.CommandBindings? bindings,
        EvaluationContext context, ReadOnlyMemory<byte> announcement)
    {
        var lookup = await LookupDirectoryAsync(target).ConfigureAwait(false);
        return await FinishDirectoryChangeAsync(kind, target, diagnosticPath, lookup, variables, bindings, context, announcement, previousDirectoryAnnouncement: null)
            .ConfigureAwait(false);
    }

    /// <summary>Publishes the final settled lookup and applies its announcement and directory-variable effects.</summary>
    private async Task<EvaluationResult> FinishDirectoryChangeAsync(
        DirectoryChangeKind kind, ShellPath target, string diagnosticPath, FilePathResolutionResult selected,
        Variables variables, Variables.CommandBindings? bindings, EvaluationContext context, ReadOnlyMemory<byte> announcement,
        ByteMemoryBuilder? previousDirectoryAnnouncement)
    {
        var succeeded = IsDirectory(selected);
        var previous = _state.ApplyDirectoryLookup(kind, target, succeeded, Memory);
        if (!succeeded)
        {
            previousDirectoryAnnouncement?.Dispose();
            var error = selected.Error ?? new OperationError(
                selected.Info.Kind == FilePathKind.Missing ? "No such file or directory\n" : "Not a directory\n");
            await ReportBuiltinOperationErrorAsync(ShellValue.FromText(DirectoryCommandName(kind)), string.Empty,
                diagnosticPath, error, GetBuiltinDiagnosticPrefix(context)).ConfigureAwait(false);
            return EvaluationResult.FromExitCode(1);
        }

        // Announce the selected path before PWD and OLDPWD bookkeeping.
        var announced = DescriptorWriteResult.Open;
        announcement = previousDirectoryAnnouncement?.ToMemory() ?? announcement;
        if (!announcement.IsEmpty)
            announced = await ExecuteWriteAsync(GetStdOutDescriptor(), announcement).ConfigureAwait(false);
        announcement = default;
        // The previous-directory record's last reader is the settled writer.
        previousDirectoryAnnouncement?.Dispose();
        var scope = new ScopedEvaluation(this, variables, context);
        ShellValue? oldPwd = variables.TryGetExpansionValue("PWD", out var pwd) ? pwd : null;
        var oldResult = await AssignBuiltinAsync(VariableReference.ForName("OLDPWD"), oldPwd, scope,
            bindings, BuiltinAssignmentKind.Directory, ShellValue.FromText("cd"), expansionWriteTarget: null).ConfigureAwait(false);
        if (ExitsOnReadonly(oldResult))
            return await RunExitTrapAsync(scope, EvaluationResult.Exit(1)).ConfigureAwait(false);
        var currentPath = _state.GetDirectoryStackEntry(0).Value;
        var pwdResult = await AssignBuiltinAsync(VariableReference.ForName("PWD"), currentPath, scope,
            bindings, BuiltinAssignmentKind.Directory, ShellValue.FromText("cd"), expansionWriteTarget: null).ConfigureAwait(false);
        if (ExitsOnReadonly(pwdResult))
            return await RunExitTrapAsync(scope, EvaluationResult.Exit(1)).ConfigureAwait(false);
        if (announced.IsError)
            await ReportBuiltinWriteFailureAsync(ShellValue.FromText(DirectoryCommandName(kind)), announced,
                GetBuiltinDiagnosticPrefix(context)).ConfigureAwait(false);
        if (oldResult is BuiltinAssignmentResult.Failed or BuiltinAssignmentResult.Readonly
            || pwdResult is BuiltinAssignmentResult.Failed or BuiltinAssignmentResult.Readonly
            || announced.IsError)
            return EvaluationResult.FromExitCode(1);
        _state.CompleteDirectoryChange(kind, previous, Memory);
        if (kind != DirectoryChangeKind.ChangeDirectory)
            await WriteDirectoryStackAsync(DirectoryCommandName(kind), variables, context).ConfigureAwait(false);
        return EvaluationResult.FromExitCode(0);

        // Bash's readonly assignment exit precedes builtin/redirection restoration.
        // It follows the enabled option even when the command's status is tested.
        bool ExitsOnReadonly(BuiltinAssignmentResult assigned) =>
            assigned == BuiltinAssignmentResult.Readonly && _state.ErrexitEnabled;
    }

    private Task<DescriptorWriteResult> WriteDirectoryStackAsync(string commandName, Variables variables, EvaluationContext context)
    {
        variables.TryGetExpansionValue("HOME", out var home);
        return WriteDirectoryStackAsync(commandName, null, DirectoryStackLayout.Compact, home, context);
    }

    private async Task<DescriptorWriteResult> WriteDirectoryStackAsync(
        string commandName, int? index, DirectoryStackLayout layout, ShellValue home, EvaluationContext context)
    {
        var command = ShellValue.FromText(commandName);
        var prefix = GetBuiltinDiagnosticPrefix(context);
        var stdout = GetStdOutDescriptor();
        DescriptorWriteResult result;
        if (stdout.IsClosed)
        {
            CheckCancellation();
            result = DescriptorWriteResult.WriteFailure;
        }
        else
        {
            var content = _state.FormatDirectoryStack(index, layout, home, Memory, _cancellationToken);
            result = await ExecuteWriteAsync(stdout, content).ConfigureAwait(false);
            if (result.IsError)
            {
                var backing = MemoryCapacity.ArrayBackingBytes<byte>(content.Length);
                content = default;
                var workspace = Memory.Workspace;
                workspace.Resize(workspace.Bytes - backing);
                workspace.TrimExcessAtHandoff();
            }
        }
        await ReportBuiltinWriteFailureAsync(command, result, prefix).ConfigureAwait(false);
        return result;
    }

    private static string DirectoryCommandName(DirectoryChangeKind kind) => kind switch
    {
        DirectoryChangeKind.ChangeDirectory => "cd",
        DirectoryChangeKind.PopDirectory => "popd",
        DirectoryChangeKind.PushDirectory or DirectoryChangeKind.SwapDirectories or DirectoryChangeKind.RotateDirectories => "pushd",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
