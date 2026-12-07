using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Unicode;
using System.Threading.Tasks;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private static readonly ShellValue MissingCallerSource = ShellValue.FromText("NULL");

    /// <summary>
    /// Handles the <c>caller</c> builtin by selecting an active function or sourced invocation.
    /// </summary>
    /// <returns>The finalized evaluation result.</returns>
    private async Task<EvaluationResult> EvaluateBuiltinCallerAsync(
        IReadOnlyList<ShellValue> words,
        Variables variables,
        EvaluationContext context,
        bool negated)
    {
        var command = words[0];
        var first = 1;
        var field = first < words.Count ? ClassifyShortOptionField(words[first].Bytes.Span) : ShortOptionField.Operand;
        if (field == ShortOptionField.Help)
            return await WriteBuiltinHelpUnlessStdoutClosedAsync(command, BuiltinKind.Caller, "caller", negated)
                .ConfigureAwait(false);
        var bashOutput = variables.UsesBashCallerOutput;
        var count = variables.CallerCount;
        if (bashOutput && count == 0)
            return FinalizeResult(EvaluationResult.FromExitCode(1), negated);
        if (first < words.Count)
        {
            if (field == ShortOptionField.Terminator)
                first++;
            else if (field == ShortOptionField.Flags)
                return await ReportUsageAsync(ShellValue.FromBytes(words[first].Bytes[..2]), ": invalid option").ConfigureAwait(false);
        }

        var names = bashOutput && first < words.Count ? variables.FunctionNamesForCaller : null;
        if (bashOutput && first < words.Count && names is not { CallerNameCount: > 0 })
            return FinalizeResult(EvaluationResult.FromExitCode(1), negated);

        var index = -1L;
        if (first < words.Count)
        {
            var operand = words[first];
            if (!TryParseControlNumber(operand, out index))
                return await ReportUsageAsync(operand, InvalidDecimalOperandSuffix(operand)).ConfigureAwait(false);
            if (index < 0)
                return FinalizeResult(EvaluationResult.FromExitCode(1), negated);
        }
        CheckCancellation();
        if (index >= count - 1)
            return FinalizeResult(EvaluationResult.FromExitCode(1), negated);

        var lineIndex = (int)Math.Max(0, index);
        var callerIndex = lineIndex + 1;
        ShellValue? name = null;
        if (bashOutput && index >= 0)
        {
            if (names == null || !names.TryReadCallerName(IndexedArrayIndex.FromUnsigned((uint)callerIndex), out var function))
                return FinalizeResult(EvaluationResult.FromExitCode(1), negated);
            name = function;
        }

        var stdout = GetStdOutDescriptor();
        if (stdout.IsClosed)
        {
            // The selected frame determines the status independently of its output.
            await CompleteClosedWriteAsync().ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(0), negated);
        }

        var line = bashOutput ? variables.GetCallerEntry(lineIndex, CallerArrayKind.Line) : ShellValue.FromByte((byte)'0');
        ShellValue? source = null;
        if (bashOutput)
            source = count > 1 ? variables.GetCallerEntry(callerIndex, CallerArrayKind.Source) : MissingCallerSource;
        else
            name = variables.GetCallerEntry((int)(index + 1), CallerArrayKind.FunctionName);

        var length = line.Bytes.Length + 1L;
        if (name.HasValue)
            length += name.Value.Bytes.Length + 1L;
        if (source.HasValue)
            length += source.Value.Bytes.Length + 1L;
        if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();
        using var output = new ByteMemoryBuilder((int)length, Memory.Budget);
        output.Append(line.Bytes);
        if (name is { } functionName)
            output.Append((byte)' ').Append(functionName.Bytes);
        if (source is { } sourceName)
            output.Append((byte)' ').Append(sourceName.Bytes);
        output.Append((byte)'\n');
        await ExecuteWriteAsync(stdout, output.ToMemory()).ConfigureAwait(false);
        return FinalizeResult(EvaluationResult.FromExitCode(0), negated);

        async Task<EvaluationResult> ReportUsageAsync(ShellValue operand, string reason)
        {
            await ReportBuiltinDiagnosticAsync([command], [operand, ShellValue.FromText(reason)], context)
                .ConfigureAwait(false);
            var synopsis = BuiltinDocumentation.For(BuiltinKind.Caller).Synopsis("caller");
            await ReportExpansionDiagnosticAsync([command], [ShellValue.FromText("usage: "), ShellValue.FromText(synopsis)])
                .ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(2), negated);
        }

    }

    /// <summary>
    /// Selects the script operands of the resolved builtin before parsing or opening any source.
    /// </summary>
    /// <returns>The finalized evaluation result.</returns>
    private async Task<EvaluationResult> EvaluateBuiltinScriptingAsync(
        BuiltinKind kind,
        string commandName,
        IReadOnlyList<ShellValue> words,
        ScopedEvaluation scope,
        bool negated)
    {
        var first = 1;
        var command = words[0];
        if (first < words.Count)
        {
            var option = words[first].Bytes;
            var field = ClassifyShortOptionField(option.Span);
            if (field == ShortOptionField.Terminator)
                first++;
            else if (field == ShortOptionField.Help)
                return await WriteBuiltinHelpUnlessStdoutClosedAsync(command, kind, commandName, negated)
                    .ConfigureAwait(false);
            else if (field == ShortOptionField.Flags)
                return await ReportUsageAsync(ShellValue.FromBytes(option[..2]), ": invalid option").ConfigureAwait(false);
        }

        if (kind == BuiltinKind.Eval)
        {
            if (first == words.Count)
                return ApplyNegation(EvaluationResult.FromExitCode(0), negated);

            using var invokingCommand = _state.SaveBashCommand();
            var result = await EvaluateExpandedCommandUnitsAsync(words, first, scope, ScriptExecutionKind.Eval)
                .ConfigureAwait(false);
            return ApplyNegation(result, negated);
        }

        if (first == words.Count)
            return await ReportUsageAsync(ShellValue.Empty, "filename argument required").ConfigureAwait(false);
        if (words[first].IsEmpty)
        {
            // A supplied filename reaches the source boundary even when it is empty.
            scope.Variables.ClearPositionalReplacement();
            await ReportSourceOpenFailureAsync(commandName, string.Empty, new OperationError("No such file or directory\n"),
                scope.Context)
                .ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(1), negated);
        }

        var path = await DecodeExpandedValueAsync(words[first]).ConfigureAwait(false);
        if (HasPendingExpansionError)
            return FinalizeResult(EvaluationResult.FromExitCode(1), negated);

        var argumentStart = first + 1;
        var argumentCount = words.Count - argumentStart;
        if (argumentCount > 0)
            Memory.Charge(checked(scope.Variables.PositionalMemoryBytes + 32L * argumentCount));
        else
            scope.Variables.ClearPositionalReplacement();
        var restorePolicy = scope.Context.FunctionContext == null
            ? PositionalParametersRestorePolicy.UnlessReplaced : PositionalParametersRestorePolicy.Always;
        using var positionalScope = argumentCount == 0 ? null : scope.Variables.EnterSourcePositionals(
            words, argumentStart, restorePolicy);
        using var sourceInvocation = _state.SaveBashCommand();
        return ApplyNegation(await ExecuteSourceAsync(commandName, path, scope, positionalScope).ConfigureAwait(false), negated);

        async Task<EvaluationResult> ReportUsageAsync(ShellValue operand, string reason)
        {
            await WriteDiagnosticUnlessStderrClosedAsync([command], [operand, ShellValue.FromText(reason)], _builtinDiagnostics,
                GetBuiltinDiagnosticPrefix(scope.Context)).ConfigureAwait(false);
            await WriteDiagnosticUnlessStderrClosedAsync([command], [ShellValue.FromText("usage: "
                + BuiltinDocumentation.For(kind).Synopsis(commandName))], _builtinDiagnostics).ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(2), negated);
        }
    }

    private Task ReportSourceOpenFailureAsync(string commandName, string path, OperationError error, EvaluationContext context)
    {
        var standardError = GetStdErrDescriptor();
        if (standardError.IsClosed)
            return Task.CompletedTask;

        var sourcePrefix = GetBuiltinDiagnosticPrefix(context);
        return error.Kind == OperationErrorKind.IsDirectory
            ? WriteOperationDiagnosticAsync(standardError, ShellValue.Empty, commandName + ": ", path,
                new OperationError("is a directory\n"), sourcePrefix)
            : WriteOperationDiagnosticAsync(standardError, ShellValue.Empty, string.Empty, path, error, sourcePrefix);
    }

    private async Task<(FileOpenResult Result, string Path, bool CurrentSearchEntry)> SearchSourcePathAsync(
        RawShellPath fileName, ReadOnlyMemory<byte> searchPath, ScopedEvaluation scope, MemoryCapacity lookupMemory)
    {
        FileOpenResult? currentDirectoryAttempt = null;
        while (true)
        {
            CheckCancellation();
            var separator = searchPath.Span.IndexOf((byte)':');
            var component = separator < 0 ? searchPath : searchPath[..separator];
            if (BuildCandidate(component) is { } candidate)
            {
                var workingDirectory = ReferenceEquals(candidate, fileName);
                var open = workingDirectory && currentDirectoryAttempt is { } previous
                    ? previous : await OpenCandidateAsync(candidate).ConfigureAwait(false);
                if (workingDirectory)
                    currentDirectoryAttempt = open;
                if (open.Error is not { Kind: OperationErrorKind.NotFound or OperationErrorKind.NotDirectory
                    or OperationErrorKind.IsDirectory or OperationErrorKind.PermissionDenied })
                    return (open, candidate.Raw, workingDirectory);
            }

            lookupMemory.Resize(0);
            if (separator < 0)
                break;
            searchPath = searchPath[(separator + 1)..];
        }

        return (currentDirectoryAttempt ?? await OpenCandidateAsync(fileName).ConfigureAwait(false),
            fileName.Raw, false);

        Task<FileOpenResult> OpenCandidateAsync(RawShellPath candidate)
        {
            if (!candidate.Raw.StartsWith('/'))
                Memory.Charge(lookupMemory, 32L + 2L * (CurrentDirectory.Path.Length + 1L + candidate.Raw.Length));
            return ExecuteOpenFileAsync(candidate, FileOpenMode.Read);
        }

        RawShellPath? BuildCandidate(ReadOnlyMemory<byte> component)
        {
            var (prefix, suffix) = WordExpansion.ExpandPathTilde(component, scope);
            if (suffix.IsEmpty && (prefix.IsEmpty || prefix.Span.SequenceEqual("."u8)))
                return fileName;

            var joined = JoinSearchPathComponent(prefix, suffix, fileName.Raw, lookupMemory);
            return joined != null && TryReadFileOperand(joined, CurrentDirectory, out var raw) ? raw : null;
        }
    }

    /// <summary>Builds a host path from a tilde-expanded search component and a decoded operand.</summary>
    private string? JoinSearchPathComponent(ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> suffix,
        string operand, MemoryCapacity lookupMemory)
    {
        if (prefix.IsEmpty && suffix.IsEmpty)
            return operand;

        var last = suffix.IsEmpty ? prefix.Span[^1] : suffix.Span[^1];
        var addSlash = last != (byte)'/';
        var tailLength = operand.Length + (addSlash ? 1 : 0);
        var available = PathResolution.MaximumPathCharacters - tailLength;
        if (available < 0)
            return null;

        // Every input byte can contribute at most one UTF-16 code unit. Decode
        // each fragment on its own and bound the whole scratch by the path limit.
        var capacity = (int)Math.Min(available, (long)prefix.Length + suffix.Length);
        Span<char> scratch = stackalloc char[capacity + tailLength];
        var component = scratch[..capacity];
        if (Utf8.ToUtf16(prefix.Span, component, out _, out var prefixLength, replaceInvalidSequences: false) != OperationStatus.Done
            || Utf8.ToUtf16(suffix.Span, component[prefixLength..], out _, out var suffixLength, replaceInvalidSequences: false)
                != OperationStatus.Done)
            return null;

        var position = prefixLength + suffixLength;
        var length = position + tailLength;
        Memory.Charge(lookupMemory, checked(96L + 2L * length));
        if (addSlash)
            scratch[position++] = '/';
        operand.AsSpan().CopyTo(scratch[position..]);
        return new string(scratch[..length]);
    }

    private enum ScriptExecutionKind { Root, LegacyCapture, RecoveredCapture, Source, Eval, ArrayReaderCallback, Trap }
    private const int BuiltinSyntaxErrorStatus = 257;

    /// <summary>Admits eval/trap source through execution and any surviving syntax.</summary>
    private async Task<EvaluationResult> EvaluateExpandedCommandUnitsAsync(
        IReadOnlyList<ShellValue> words, int start, ScopedEvaluation scope, ScriptExecutionKind kind)
    {
        // Expansion is complete. Include a space between every pair of operands,
        // including empty ones, and admit the final backing before copying.
        long length = Math.Max(0, words.Count - start - 1);
        for (var index = start; index < words.Count; index++)
        {
            CheckCancellation();
            length += words[index].Bytes.Length;
        }
        if (length > ByteMemoryBuilder.MaxMemoryBuilderBytes)
            throw new ByteMemoryBuilder.LimitExceededException();

        var sourceMemory = SourceMemory.CreateIndependentReader(Memory.Budget, scope.Context.SourceMemory);
        try
        {
            ShellSource source;
            if (words.Count - start == 1 && words[start].TryGetCompactArrayCapacity(out var capacity) && capacity == length)
            {
                // The reader's own reservation survives the original value's scope.
                CheckCancellation();
                _ = sourceMemory.Budget.Reserve(capacity);
                source = ShellSource.FromBytes(words[start].Bytes);
            }
            else
            {
                using var builder = new ByteMemoryBuilder((int)length, sourceMemory.Budget);
                for (var index = start; index < words.Count; index++)
                {
                    CheckCancellation();
                    if (index > start) builder.Append((byte)' ');
                    builder.Append(words[index].Bytes);
                }
                source = ShellSource.FromBytes(builder.DetachSnapshot());
            }
            return await EvaluateCommandUnitsAsync(source,
                scope with { Context = scope.Context.WithSourceMemory(sourceMemory) }, kind).ConfigureAwait(false);
        }
        finally { sourceMemory.Release(); }
    }

    private Task<EvaluationResult> EvaluateCommandUnitsAsync(
        ShellSource source, ScopedEvaluation scope, ScriptExecutionKind kind) =>
        EvaluateCommandUnitsAsync(source, scope, kind, kind switch
        {
            ScriptExecutionKind.Eval => SyntaxDiagnosticOrigin.Eval,
            ScriptExecutionKind.ArrayReaderCallback => SyntaxDiagnosticOrigin.ArrayReaderCallback,
            ScriptExecutionKind.Trap => SyntaxDiagnosticOrigin.ExitTrap,
            _ => SyntaxDiagnosticOrigin.Script
        });

    private Task<EvaluationResult> EvaluateCommandUnitsAsync(
        ShellSource source, ScopedEvaluation scope, ScriptExecutionKind kind, SyntaxDiagnosticOrigin diagnosticOrigin) =>
        EvaluateCommandUnitsAsync(source, scope, kind, diagnosticOrigin, 0);

    // A modern capture without an authored reader keeps bytes already decoded by its enclosing reader.
    private bool MayNeedQuoteModeReread => _state.Script.ExtendedQuotesDisabled != ExtendedQuotesDisabled
        && (_renderedCapture is not { } capture || capture.Script.Reader != null || _state.Script.ExtendedQuotesDisabled
            && (_captureMayNeedQuoteReread ??= capture.MayNeedExtendedQuoteReread(CancellationToken)));

    private bool AuthoredReaderMayNeedQuoteReread(ParsedScript.AuthoredReader reader, int start)
    {
        var range = reader.Content;
        if (reader.Spelling.Omissions is { Count: > 0 })
            return true;
        var last = _lastReaderQuoteMarker ??=
            ShellSourceCursor.FindLastExtendedQuoteMarker(reader.Source.Bytes.Span[range], CancellationToken);
        return last >= start - range.Start.Value;
    }

    private SourceMemory CreateRenderedReaderOwner(ScopedEvaluation scope)
    {
        var parent = scope.Context.SourceMemory;
        return new SourceMemory((parent?.Budget ?? Memory.Budget).CreateScope(), parent);
    }

    private Task<EvaluationResult> EvaluateRenderedReaderAsync(RenderedCaptureInput input, SourceMemory owner, int start,
        ScopedEvaluation scope) =>
        EvaluateAuthoredReaderAsync(input.DetachSource(owner.Budget), start,
            scope with { Context = scope.Context.WithSourceMemory(owner) });

    private Task<EvaluationResult> RereadAuthoredReaderAsync(ParsedScript.AuthoredReader reader, int start,
        ScopedEvaluation scope) =>
        EvaluateAuthoredReaderAsync(reader.Source.Slice(0, reader.Content.End.Value), start, scope);

    private Task<EvaluationResult> EvaluateAuthoredReaderAsync(ShellSource source, int start, ScopedEvaluation scope)
    {
        if (_state.ForkKind == ShellForkKind.CommandSubstitution)
            return EvaluateCommandUnitsAsync(source, scope,
                CaptureUsesRenderedReader ? ScriptExecutionKind.Root : ScriptExecutionKind.LegacyCapture,
                SyntaxDiagnosticOrigin.CommandSubstitution, start);
        var origin = scope.Context.SourceMemory?.Kind == SourceMemory.ReaderKind.CommandString
            ? SyntaxDiagnosticOrigin.CommandString : SyntaxDiagnosticOrigin.Script;
        return EvaluateCommandUnitsAsync(source, scope, ScriptExecutionKind.Root, origin, start);
    }

    /// <summary>Shares reached command reading across root scripts, captures, loaded readers and EXIT actions.</summary>
    private async Task<EvaluationResult> EvaluateCommandUnitsAsync(ShellSource source, ScopedEvaluation scope,
        ScriptExecutionKind kind, SyntaxDiagnosticOrigin diagnosticOrigin, int start)
    {
        // A reached nested parser needs its own stack headroom for syntax guards,
        // independently of the caller's function/eval execution depth.
        if (kind is not (ScriptExecutionKind.Root or ScriptExecutionKind.LegacyCapture or ScriptExecutionKind.RecoveredCapture))
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var sourceOrEval = kind is ScriptExecutionKind.Source or ScriptExecutionKind.Eval;
        var pipelineReader = sourceOrEval && IsPipelineEntryScope(scope);
        var nestedPipelineReader = pipelineReader && scope.InNestedCommandUnits;
        var directPipelineReader = pipelineReader && !nestedPipelineReader;
        var nestedLoadedReader = IsNestedLoadedReader(kind);
        var outermostLoadedReader = nestedLoadedReader && !scope.InNestedCommandUnits;
        var enclosingReaderTiming = scope.ReaderEntryTiming;
        scope = scope with { InEvalReader = kind == ScriptExecutionKind.Eval };
        if (outermostLoadedReader && _state.ForkKind != ShellForkKind.CommandSubstitution)
            scope = scope with
            {
                PipelineExitReader = new PipelineExitBoundary(_state.RedirectionDepth,
                    scope.Context.FunctionContext?.Depth ?? 0, scope.Context.CallerSource)
            };
        if (nestedLoadedReader)
        {
            var redirectionDepth = _state.RedirectionDepth;
            var functionDepth = scope.Context.FunctionContext?.Depth ?? 0;
            var captureReader = scope.CaptureReader;
            if (_state.ForkKind == ShellForkKind.CommandSubstitution)
            {
                Memory.Charge(40);
                captureReader = new CaptureReaderFrame(redirectionDepth, functionDepth, scope.Context.CallerSource,
                    captureReader);
            }
            scope = scope with
            {
                InNestedCommandUnits = true,
                Context = scope.Context with { TraceReaderDepth = scope.Context.TraceReaderDepth + 1 },
                InnerReaderRedirectionDepth = !outermostLoadedReader || _state.ForkKind == ShellForkKind.CommandSubstitution
                    ? redirectionDepth : null,
                CaptureReader = captureReader,
                ReaderEntryTiming = scope.Timing,
                LoadedSyntaxFunctionDepth = functionDepth,
                LoadedReaderIgnoresErrexit = scope.Context.ErrexitIgnored
            };
        }
        var minimumEvalLine = scope.Context.FirstReaderLine;
        var lineOffset = kind switch
        {
            ScriptExecutionKind.Eval => Math.Max(minimumEvalLine, scope.Context.Coordinates.Line) - 1,
            ScriptExecutionKind.ArrayReaderCallback => Math.Max(1, scope.Context.Coordinates.Line) - 1,
            ScriptExecutionKind.Source or ScriptExecutionKind.Trap => 0,
            _ => scope.Context.Coordinates.Offset
        };
        var readerLineOffset = kind == ScriptExecutionKind.Eval
            ? Math.Max(minimumEvalLine, scope.Context.Coordinates.LastWordLine) - 1 : lineOffset;

        var result = EvaluationResult.FromExitCode(0);
        var scanContext = new ShellScanContext
        {
            ReadsCommandString = kind != ScriptExecutionKind.Root
                || diagnosticOrigin is SyntaxDiagnosticOrigin.CommandString or SyntaxDiagnosticOrigin.CommandSubstitution,
            RetainCaptureEofDelimiter = sourceOrEval
        };
        using var commands = Parser.TryParseCommandUnits(source.Bytes, scanContext, start).GetEnumerator();
        var streamedRoot = kind == ScriptExecutionKind.Root
            && diagnosticOrigin is SyntaxDiagnosticOrigin.Script or SyntaxDiagnosticOrigin.CommandString;
        var fileReader = streamedRoot && diagnosticOrigin == SyntaxDiagnosticOrigin.Script;
        var usesImmediateParserExit = streamedRoot || sourceOrEval
            || kind is ScriptExecutionKind.ArrayReaderCallback or ScriptExecutionKind.Trap;
        var renderedCapture = CaptureUsesRenderedReader && diagnosticOrigin == SyntaxDiagnosticOrigin.CommandSubstitution
            && kind == ScriptExecutionKind.Root;
        var reportReaderInput = usesImmediateParserExit || renderedCapture || kind == ScriptExecutionKind.LegacyCapture;
        var readEnd = start;
        while (true)
        {
            CheckCancellation();
            var parent = scope.Context.SourceMemory;
            var unitMemory = new SourceMemory((parent?.Budget ?? Memory.Budget).CreateScope(), parent);
            scanContext.SyntaxMemory = unitMemory.SyntaxMemory;
            // A completed unit can change errexit before the next parse.
            var stopAfterPrimaryDiagnostic = usesImmediateParserExit && _state.ErrexitEnabled && !scope.Context.ErrexitIgnored;
            scanContext.ReadQuotedRecovery = !stopAfterPrimaryDiagnostic;
            scanContext.ReadArrayRecovery = (streamedRoot || sourceOrEval)
                && _state.ForkKind == null && !stopAfterPrimaryDiagnostic;
            scanContext.ReadEmptyCommandUnit = fileReader && StopsAfterCommandUnit;
            scanContext.TrackReaderSpelling = reportReaderInput && _state.HasOption(ShellOption.Verbose);
            scanContext.ExtendedQuotesDisabled = ExtendedQuotesDisabled;
            try
            {
                var hasUnit = commands.MoveNext();
                var readerInput = default(ReaderInput);
                if (reportReaderInput && scanContext.ReaderEnd > readEnd)
                {
                    readerInput = new ReaderInput(source, readEnd..scanContext.ReaderEnd, scanContext.TakeReaderSpelling());
                    readEnd = scanContext.ReaderEnd;
                }
                if (!hasUnit || commands.Current is CommandUnitParseResult.Empty)
                {
                    await WriteVerboseSourceAsync(readerInput.Source, readerInput.Read, readerInput.Spelling).ConfigureAwait(false);
                    break;
                }
                var failedUnit = commands.Current as CommandUnitParseResult.Failed;
                var path = scope.Context.DiagnosticName;
                var diagnosticLine = failedUnit == null ? 0 : lineOffset + failedUnit.DiagnosticLine;
                var readDiagnostics = commands.Current.ReadDiagnostics;
                var unitCoordinates = BeginCommandUnit(
                    new CommandCoordinates(commands.Current.Locations, lineOffset, lineOffset + 1, lineOffset + 1)
                    {
                        UnitReadLine = commands.Current.UnitReadLine == 0 ? 0 : readerLineOffset + commands.Current.UnitReadLine
                    });
                ApplyReadFunctionBraceLine(lineOffset, readDiagnostics.FunctionBraceLine);
                var modernCapture = kind is ScriptExecutionKind.Root or ScriptExecutionKind.RecoveredCapture
                    && diagnosticOrigin == SyntaxDiagnosticOrigin.CommandSubstitution;
                await ReportReaderHereDocumentsAsync(readerInput, readDiagnostics.HereDocumentWarnings,
                    lineOffset, path, useDocumentLine: modernCapture, fixedPrefix: null).ConfigureAwait(false);
                if (readDiagnostics.CompoundItems is { } items
                    && await ReportCompoundItemReadDiagnosticsAsync(items, scope, lineOffset).ConfigureAwait(false) is { } readFailure)
                    return nestedLoadedReader
                        ? await ExitLoadedExpansionSyntaxAsync(scope, readFailure).ConfigureAwait(false)
                        : EvaluationResult.Exit(readFailure.ExitCode);
                var skipExecution = result.Flow is FlowControlKind.Break or FlowControlKind.Continue;
                var noExec = _state.NoExecEnabled;
                ICommand command;
                if (failedUnit != null)
                {
                    var failure = failedUnit.Failure;
                    var detail = stopAfterPrimaryDiagnostic ? SyntaxDiagnosticDetail.PrimaryOnly : SyntaxDiagnosticDetail.Complete;
                    if (failure.CaptureWarnings is { } captureWarnings)
                        await ReportCaptureHereDocumentWarningsAsync(captureWarnings, path, lineOffset,
                            failure.UnclosedDelimiter == null ? diagnosticLine : diagnosticLine - 1).ConfigureAwait(false);
                    if (failure.UnclosedDelimiter is { } captureEnd)
                    {
                        await ReportUnclosedDelimiterAsync(captureEnd, diagnosticLine, path, diagnosticOrigin, detail).ConfigureAwait(false);
                    }
                    else if (failure.UnexpectedToken is { } token)
                        await ReportUnexpectedSyntaxAsync(token, path, diagnosticOrigin, diagnosticLine, detail)
                            .ConfigureAwait(false);
                    else if (failure.ArithmeticForHeader is { } header)
                        await ReportArithmeticForHeaderAsync(header, path, diagnosticOrigin, diagnosticLine, detail).ConfigureAwait(false);
                    else if (failure.ConditionalEndOfInput is { } conditionalEnd)
                        await ReportConditionalEndOfInputAsync(conditionalEnd, path, diagnosticOrigin, lineOffset, detail).ConfigureAwait(false);
                    else if (failedUnit.DiagnosticLine != 0 && (failure.UnexpectedEndOfInput
                        || diagnosticOrigin == SyntaxDiagnosticOrigin.CommandSubstitution
                        || failure.Kind == ParserFailureKind.RedirectionOperand))
                    {
                        var eofOrigin = failure.UnexpectedEndOfInput && diagnosticOrigin == SyntaxDiagnosticOrigin.Script
                            ? SyntaxDiagnosticOrigin.ScriptLine : diagnosticOrigin;
                        await ReportReaderGrammarEndOfInputAsync(path, eofOrigin, diagnosticLine).ConfigureAwait(false);
                    }
                    else
                        await ReportSyntaxErrorAsync(failedUnit.Error).ConfigureAwait(false);
                    if (stopAfterPrimaryDiagnostic)
                    {
                        // The parser exits from the active reader, abandoning its pending timing reports.
                        SuppressPendingTimings(scope.Timing);
                        return await RunExitTrapAsync(scope, EvaluationResult.Exit(2)).ConfigureAwait(false);
                    }
                    if (failedUnit.QuotedRecovery is { } recovery)
                        await ReportUnclosedDelimiterAsync(recovery.Delimiter, lineOffset + recovery.Line, path,
                            diagnosticOrigin, detail).ConfigureAwait(false);
                    var quotedArrayFailure = failure.Kind == ParserFailureKind.ArrayQuotedSubstitutionForHeader;
                    var arrayDelimiterFailure = failure.Kind == ParserFailureKind.ArrayDelimiter
                        || quotedArrayFailure && failedUnit.QuotedRecovery.HasValue;
                    var parserStatus = arrayDelimiterFailure ? 1 : 2;
                    var exitsSubstitution = failure.ExitsSubstitution || quotedArrayFailure && !arrayDelimiterFailure;
                    var exitsLoadedReader = nestedLoadedReader && (exitsSubstitution
                        || sourceOrEval && arrayDelimiterFailure && _state.ForkKind.HasValue);
                    var reportsGrammarStatus = failure.UnexpectedToken != null || failure.ConditionalEndOfInput is { DoubleQuoted: null }
                        || failedUnit.DiagnosticLine != 0 && failure.UnclosedDelimiter == null;
                    var publishesPipelineReaderStatus = directPipelineReader && !exitsLoadedReader
                        && (failure.ArithmeticForHeader.HasValue || reportsGrammarStatus);
                    var publishesLoadedParserStatus = sourceOrEval && exitsLoadedReader
                        || publishesPipelineReaderStatus;
                    var loadedParserStatus = failure.Kind == ParserFailureKind.SubstitutionGrammar
                        || publishesPipelineReaderStatus && !failure.ArithmeticForHeader.HasValue
                        ? BuiltinSyntaxErrorStatus : parserStatus;
                    if (failedUnit.ResumesAfterArrayToken || failure.IsDirectQuotedSubstitutionFailure
                        || publishesLoadedParserStatus || exitsLoadedReader && failure.ArithmeticForHeader.HasValue
                        || streamedRoot && (arrayDelimiterFailure || failure.ArithmeticForHeader.HasValue || reportsGrammarStatus))
                    {
                        var publishedStatus = publishesLoadedParserStatus ? loadedParserStatus : parserStatus;
                        PreparePipelineStatusStorage(1);
                        scope.Variables.SetPipelineStatus(publishedStatus, scope.Context, _cancellationToken);
                        _state.LastExitCode = publishedStatus;
                    }
                    if (failedUnit.ResumesAfterArrayToken)
                    {
                        result = result.WithExitCode(parserStatus);
                        continue;
                    }
                    if (failedUnit.CompletedPrefix is { } prefix && !skipExecution && !noExec)
                        command = prefix;
                    else
                    {
                        if (kind == ScriptExecutionKind.LegacyCapture && exitsSubstitution)
                            return EvaluationResult.Exit(1);
                        if (exitsLoadedReader)
                        {
                            // Unwind inner readers before running EXIT in the directly invoked builtin.
                            if (nestedPipelineReader)
                                return EvaluationResult.ExitAfterNestedPipelineReader();
                            // A pipeline builtin can exit with 1 while PIPESTATUS still holds the parser status.
                            var status = directPipelineReader ? 1 : loadedParserStatus;
                            return await ExitLoadedSyntaxFailureAsync(scope, status, substitutionStatus: 1,
                                unwindPipelineBuiltin: !sourceOrEval).ConfigureAwait(false);
                        }
                        return result.WithExitCode(parserStatus);
                    }
                }
                else
                {
                    var unit = (CommandUnitParseResult.Parsed)commands.Current;
                    command = unit.Command;
                    if ((kind == ScriptExecutionKind.RecoveredCapture || renderedCapture) && unit.ReachesInputEnd)
                        _finalCaptureInput = CommandSubstitutionSyntax.SelectInputCommand(command);
                }

                // Loop flow skips execution but still checks the remaining source/eval syntax.
                if (skipExecution)
                    continue;
                if (noExec)
                {
                    // A suppressed loaded unit reports success to its caller.
                    if (sourceOrEval)
                        result = EvaluationResult.FromExitCode(0);
                    if (scanContext.ReadEmptyCommandUnit)
                        break;
                    continue;
                }

                // The completed unit can outlive this reader through a function definition.
                unitMemory.SyntaxMemory.ReleaseUnusedCapacityOnPublication();
                var terminal = commands.Current is CommandUnitParseResult.Parsed { ReachesInputEnd: true }
                    && _state.CommandLaunchEnvironment != EvaluationState.LaunchEnvironment.Pipeline
                    && (kind == ScriptExecutionKind.Root && diagnosticOrigin == SyntaxDiagnosticOrigin.CommandString
                        || _state.ForkKind == ShellForkKind.CommandSubstitution
                            && (kind == ScriptExecutionKind.LegacyCapture || kind == ScriptExecutionKind.Root
                                && diagnosticOrigin == SyntaxDiagnosticOrigin.CommandSubstitution));
                if (kind == ScriptExecutionKind.Root && ReadsNumberedCommandUnits
                    && diagnosticOrigin != SyntaxDiagnosticOrigin.CommandString)
                    _state.CommandNumber++;
                result = await EvaluateCommandAsync(command,
                    scope with
                    {
                        Context = scope.Context.WithSourceMemory(unitMemory).WithCoordinates(unitCoordinates),
                        TerminalLaunch = terminal ? SelectTerminalLaunch(command, allowDirectRedirections: false) : null
                    }, negated: false)
                    .ConfigureAwait(false);
                _state.CompactBashCommandSource(unitMemory, _cancellationToken);
                if (result.Flow == FlowControlKind.Return)
                    return kind == ScriptExecutionKind.Source ? EvaluationResult.FromExitCode(result.ExitCode) : result;
                if (_state.ForkKind == null
                    && (kind == ScriptExecutionKind.Root && result.DiscardsCommandUnit
                        || IsLoadedReader(kind) && result.DiscardsLoadedCommandUnit))
                {
                    // The parser retains physical source locations. Rebase only this
                    // reader's projection after the remainder of the unit is discarded.
                    if (commands.Current.UnitReadLine != 0)
                    {
                        var adjustment = result.ReaderLineAdjustment(lineOffset + commands.Current.UnitReadLine);
                        lineOffset += adjustment;
                        readerLineOffset += adjustment;
                    }
                    result = await RecoverDiscardedCommandUnitAsync(scope, result, IsLoadedReader(kind)).ConfigureAwait(false);
                }
                else if (result.Flow == FlowControlKind.Exit)
                {
                    if (nestedLoadedReader && _state.FatalExpansion is { UnwindsLoadedReader: true } failureAtReader)
                    {
                        // Timers around this invocation run through its still-active descriptors.
                        await ReportPendingTimingsAsync(scope.Timing, enclosingReaderTiming).ConfigureAwait(false);
                        if (outermostLoadedReader && _state.ForkKind != ShellForkKind.CommandSubstitution
                            && !failureAtReader.ExitsCommandString)
                            return await RunExitTrapAsync(scope with { Timing = null }, result, ExitTrapKind.Expansion)
                                .ConfigureAwait(false);
                        return result;
                    }
                    if (outermostLoadedReader && result.DefersLoadedErrexit && result.DeferredErrexit == null)
                        return await RunErrexitExitTrapAsync(scope, result, fromLoadedReader: true).ConfigureAwait(false);
                    if (directPipelineReader && result.ExitsNestedPipelineReader)
                        return await RunExitTrapAsync(scope, result).ConfigureAwait(false);
                    if (nestedLoadedReader
                        && _state.FatalExpansion is { Kind: ExpansionFailureKind.ReaderSyntax } failure)
                        return await ExitLoadedExpansionSyntaxAsync(scope, failure).ConfigureAwait(false);
                    // Recover only the expansion failures that end the current command unit.
                    // Explicit exit, errexit and unrecoverable expansion failures still terminate.
                    result = await RecoverScriptExpansionFailureAsync(result, kind, scope).ConfigureAwait(false);
                    result = FinalizeResult(result, negated: false);
                    if (result.Flow == FlowControlKind.Exit)
                        return result;
                }
                else if (fileReader && StopsAfterCommandUnit)
                    break;
                if (failedUnit != null)
                    break;
            }
            finally
            {
                scanContext.SyntaxMemory = null;
                unitMemory.Release();
            }
        }
        return await RecoverScriptExpansionFailureAsync(result, kind, scope).ConfigureAwait(false);
    }

    private readonly record struct ReaderInput(ShellSource Source, Range Read, ReaderSpelling Spelling);
    private static readonly ReadOnlyMemory<byte> EscapedReaderEof = new byte[] { 0xff, (byte)'\n' };

    internal bool CanEchoCaptureSource => _state.HasOption(ShellOption.Verbose) && !GetStdErrDescriptor().IsClosed;

    private CaptureDocumentReads DocumentReads => Memory.ActiveCommand?.DocumentReads
        ?? throw new InvalidOperationException("Capture spelling requires an active command owner.");

    internal bool CaptureSpellingHasOpeningBrace(CommandSubstitutionSyntax.Parsed capture) =>
        DocumentReads.Get(capture, CancellationToken).HasOpeningBrace;

    internal async Task EchoCaptureDocumentsAsync(CommandSubstitutionSyntax syntax)
    {
        if (syntax is not CommandSubstitutionSyntax.Parsed { Script.HasHereDocuments: true } capture
            || !CanEchoCaptureSource)
            return;

        if (capture.Script.Reader is { DocumentReads: { } ranges } authored)
        {
            foreach (var range in ranges)
                await WriteVerboseSourceAsync(authored.Source, range, authored.Spelling).ConfigureAwait(false);
            return;
        }

        var descriptor = GetStdErrDescriptor();
        foreach (var document in DocumentReads.Get(capture, CancellationToken).Documents)
        {
            foreach (var part in document.Target.Parts)
            {
                var bytes = part.GetUnexpandedValue().Bytes;
                if (!bytes.IsEmpty && !(await ExecuteWriteAsync(descriptor, bytes).ConfigureAwait(false)).CanAcceptMore)
                    return;
            }
            {
                ByteMemoryBuilder? scratch = null;
                var delimiter = document.DelimiterSyntax?.Value ?? HereDocumentReader.GetHereDocumentDelimiter(
                    document.HereDocumentDelimiter ?? throw new InvalidOperationException("A here-document requires a delimiter."),
                    Memory.Workspace, out _, out scratch);
                using (scratch)
                    if (!delimiter.IsEmpty && !(await ExecuteWriteAsync(descriptor, delimiter.Bytes).ConfigureAwait(false)).CanAcceptMore)
                        return;
            }
            if (!(await ExecuteWriteAsync(descriptor, ShellValue.FromByte((byte)'\n').Bytes).ConfigureAwait(false)).CanAcceptMore)
                return;
        }
    }

    private Task WriteVerboseSourceAsync(ShellSource source, Range read, ReaderSpelling spelling)
    {
        if (read.Start.Equals(read.End) || !_state.HasOption(ShellOption.Verbose))
            return Task.CompletedTask;
        var descriptor = GetStdErrDescriptor();
        return descriptor.IsClosed ? Task.CompletedTask
            : WriteReachedInputAsync(descriptor, source.Bytes, read, spelling);

        async Task WriteReachedInputAsync(FileDescriptor descriptor, ReadOnlyMemory<byte> bytes,
            Range read, ReaderSpelling spelling)
        {
            var start = read.Start.Value;
            var end = read.End.Value;
            var needsLf = false;
            if (spelling.Omissions is { } omissions)
            {
                var lower = 0;
                var upper = omissions.Count;
                while (lower < upper)
                {
                    var middle = lower + (upper - lower) / 2;
                    if (omissions[middle].End.Value <= start)
                        lower = middle + 1;
                    else
                        upper = middle;
                }
                for (var index = lower; index < omissions.Count; index++)
                {
                    var omission = omissions[index];
                    if (omission.Start.Value >= end)
                        break;
                    if (omission.Start.Value > start)
                    {
                        var write = await ExecuteWriteAsync(descriptor, bytes[start..omission.Start.Value]).ConfigureAwait(false);
                        if (!write.CanAcceptMore)
                            return;
                        needsLf = bytes.Span[omission.Start.Value - 1] != (byte)'\n';
                    }
                    start = omission.End.Value;
                    if (start >= end)
                        break;
                }
            }
            if (start < end)
            {
                var result = await ExecuteWriteAsync(descriptor, bytes[start..end]).ConfigureAwait(false);
                if (!result.CanAcceptMore)
                    return;
                needsLf = bytes.Span[end - 1] != (byte)'\n';
            }
            if (spelling.EscapedEof && end == bytes.Length)
                await ExecuteWriteAsync(descriptor, EscapedReaderEof).ConfigureAwait(false);
            else if (needsLf)
                await ExecuteWriteAsync(descriptor, ShellValue.FromByte((byte)'\n').Bytes).ConfigureAwait(false);
        }
    }

    private ValueTask<EvaluationResult> ExitLoadedExpansionSyntaxAsync(ScopedEvaluation scope, ExpansionFailure failure)
    {
        _state.FatalExpansion = null;
        _state.TryConsumeExpansionError(out _);
        var status = ExitActionStatus(failure);
        return ExitLoadedSyntaxFailureAsync(scope, status, substitutionStatus: status & byte.MaxValue, unwindPipelineBuiltin: false);
    }

    private async ValueTask<EvaluationResult> ExitLoadedSyntaxFailureAsync(ScopedEvaluation scope, int status,
        int substitutionStatus, bool unwindPipelineBuiltin)
    {
        // A capturing child unwinds the builtin before running its own EXIT action.
        if (_state.ForkKind == ShellForkKind.CommandSubstitution)
            return EvaluationResult.Exit(substitutionStatus);
        if (unwindPipelineBuiltin && _state.ForkKind == ShellForkKind.PipelineSimpleCommand)
            return EvaluationResult.Exit(1);

        // In the invoking shell, EXIT sees the full parser status and the active
        // builtin scope. The result crossing the shell boundary uses its low byte.
        var exit = await RunExitTrapAsync(scope, EvaluationResult.Exit(status)).ConfigureAwait(false);
        return exit.WithExitCode(exit.ExitCode & byte.MaxValue);
    }

    /// <summary>Recovers unit-scoped expansion failures while preserving root versus nested status rules.</summary>
    private ValueTask<EvaluationResult> RecoverScriptExpansionFailureAsync(
        EvaluationResult result, ScriptExecutionKind kind, ScopedEvaluation scope)
    {
        // Loaded readers in a fork abort the child after publishing to its active bindings.
        if (_state.ForkKind != null && IsNestedLoadedReader(kind)
            && _state.FatalExpansion is { Kind: ExpansionFailureKind.BarePipelinePrefixSyntax })
            return PublishAndExitAsync();

        return GetRecoverableScriptExpansionStatus(kind, scope) is { } status
            ? RecoverExpansionFailureAsync(status, scope, IsLoadedReader(kind))
            : ValueTask.FromResult(result);

        async ValueTask<EvaluationResult> PublishAndExitAsync()
        {
            await RecoverExpansionFailureAsync(result.ExitCode, scope, loadedReader: true).ConfigureAwait(false);
            return result;
        }
    }

    private int? GetRecoverableScriptExpansionStatus(ScriptExecutionKind kind, ScopedEvaluation scope)
    {
        if (_state.FatalExpansion is { Kind: ExpansionFailureKind.TraceOperandArithmetic } promptFailure)
            return _state.ForkKind == null && (scope.Context.FunctionContext == null || IsLoadedReader(kind))
                ? promptFailure.ExitCode : null;
        if (_state.FatalExpansion is { Kind: ExpansionFailureKind.PathnameNoMatch } pathnameFailure)
            return _state.ForkKind == null && (!_state.ErrexitEnabled || scope.Context.ErrexitIgnored)
                ? pathnameFailure.ExitCode : null;
        if (_state.FatalExpansion is { Kind: ExpansionFailureKind.UnboundArrayLength } unboundArrayLength)
            return unboundArrayLength.ExitCode;
        if (RecoverableCommandSubstitutionStatus is { } substitutionStatus)
            return substitutionStatus;
        if (kind == ScriptExecutionKind.Root)
        {
            // A list inside a loaded unit must unwind to that reader before it resumes.
            if (_state.FatalExpansion is { Kind: ExpansionFailureKind.AssignmentTarget }
                && (scope.InNestedCommandUnits || _state.Traps?.ExitTrapStatus != null))
                return null;
            if (RecoverableRootExpansionStatus is { } status)
                return status;
        }
        if (_state.FatalExpansion is
            { Kind: ExpansionFailureKind.ParameterDefaultAssignment or ExpansionFailureKind.AssignmentTarget } assignmentFailure)
        {
            // Loaded units recover at the invoking reader, including when it was tested.
            return _state.ForkKind == null && IsLoadedReader(kind)
                && (assignmentFailure.CanResumeUntestedUnit || scope.Context.ErrexitIgnored) ? 1 : null;
        }
        if (_state.FatalExpansion is not
            { Kind: ExpansionFailureKind.Arithmetic or ExpansionFailureKind.WordSyntax
                or ExpansionFailureKind.ParameterTarget or ExpansionFailureKind.NamerefDefault } failure)
            return null;

        // These expansion failures terminate the fork's reader, including a capture's source or eval.
        if (_state.ForkKind != null
            && failure.Kind is ExpansionFailureKind.Arithmetic or ExpansionFailureKind.WordSyntax or ExpansionFailureKind.ParameterTarget)
            return null;

        // Recovery uses the caller's errexit state, including for tested commands within the unit.
        if (_state.ErrexitEnabled && !scope.Context.ErrexitIgnored
            && failure.Kind is ExpansionFailureKind.WordSyntax or ExpansionFailureKind.ParameterTarget)
            return null;

        // Nameref defaults fail with 1 at script boundaries, but with 2 at the root.
        return failure.Kind == ExpansionFailureKind.NamerefDefault
            && kind is not (ScriptExecutionKind.Root or ScriptExecutionKind.LegacyCapture) ? 1 : failure.ExitCode;
    }

    private static bool IsLoadedReader(ScriptExecutionKind kind) =>
        kind == ScriptExecutionKind.Trap || IsNestedLoadedReader(kind);

    private static bool IsNestedLoadedReader(ScriptExecutionKind kind) =>
        kind is ScriptExecutionKind.Eval or ScriptExecutionKind.Source or ScriptExecutionKind.ArrayReaderCallback;

    private int? RecoverableCommandSubstitutionStatus => _state.FatalExpansion switch
    {
        { Kind: ExpansionFailureKind.CommandSubstitutionSyntax, ExitCode: 1, UseInheritedPipelineExitAction: false } => 1,
        { Kind: ExpansionFailureKind.BarePipelinePrefixSyntax, ExitCode: var status } when _state.ForkKind == null => status,
        _ => null
    };

    private int? RecoverableRootExpansionStatus => _state.ForkKind != null ? null : _state.FatalExpansion switch
    {
        { Kind: ExpansionFailureKind.IntegerAssignment or ExpansionFailureKind.ArrayIndex or ExpansionFailureKind.UnboundArrayLength,
            ExitCode: var status } => status,
        { Kind: ExpansionFailureKind.TraceOperandArithmetic, ExitCode: var status } => status,
        { Kind: ExpansionFailureKind.ParameterDefaultAssignment, ExitCode: 2 } => 2,
        { Kind: ExpansionFailureKind.AssignmentTarget, CanResumeUntestedUnit: true } => 1,
        _ => null
    };

    private ValueTask<EvaluationResult> RecoverDiscardedCommandUnitAsync(
        ScopedEvaluation scope, EvaluationResult result, bool loadedReader) =>
        RecoverDiscardedCommandUnitAsync(scope, resetStatus: result.ResetsReaderStatus || loadedReader && result.DiscardsHereDocumentUnit);

    private async ValueTask<EvaluationResult> RecoverDiscardedCommandUnitAsync(ScopedEvaluation scope, bool resetStatus)
    {
        // Loaded readers and word syntax failures can reset a previously nonzero status.
        var status = _state.LastExitCode.GetValueOrDefault();
        if (status != 0 && !resetStatus)
            return EvaluationResult.FromExitCode(status);

        await PublishRecoveredPipelineStatusAsync(1, scope).ConfigureAwait(false);
        _state.LastExitCode = 1;
        return EvaluationResult.FromExitCode(1);
    }

    private EvaluationResult CompleteDiscardInChild(EvaluationResult result) =>
        result.DiscardsCommandUnit && _state.LastExitCode is { } previous && previous != 0
            ? result.WithExitCode(previous) : result;

    private async ValueTask<EvaluationResult> RecoverExpansionFailureAsync(int exitCode, ScopedEvaluation scope, bool loadedReader)
    {
        var kind = _state.FatalExpansion?.Kind;
        var publishLoadedAssignment = loadedReader
            && kind is ExpansionFailureKind.ParameterDefaultAssignment or ExpansionFailureKind.AssignmentTarget;
        _state.FatalExpansion = null;
        _state.TryConsumeExpansionError(out _);

        if (kind == ExpansionFailureKind.BarePipelinePrefixSyntax)
        {
            // A fresh root has no previous foreground status to replace.
            if (loadedReader || _state.LastExitCode.HasValue)
                return await RecoverDiscardedCommandUnitAsync(scope, resetStatus: loadedReader).ConfigureAwait(false);
            _state.LastExitCode = exitCode;
        }
        if (kind is ExpansionFailureKind.IntegerAssignment or ExpansionFailureKind.TraceOperandArithmetic || publishLoadedAssignment)
        {
            // The caller's bindings and descriptors are visible again. Integer assignments
            // replace PIPESTATUS only after a previous success.
            if (publishLoadedAssignment || kind == ExpansionFailureKind.TraceOperandArithmetic || _state.LastExitCode.GetValueOrDefault() == 0)
                await PublishRecoveredPipelineStatusAsync(exitCode, scope).ConfigureAwait(false);
            _state.LastExitCode = exitCode;
        }
        return EvaluationResult.FromExitCode(exitCode);
    }

    private async ValueTask PublishRecoveredPipelineStatusAsync(int exitCode, ScopedEvaluation scope)
    {
        try
        {
            using var memory = Memory.BeginCommand(scope);
            PublishExpansionPipelineStatus(exitCode, scope);
        }
        catch (MemoryBudgetExceededException)
        {
            Memory.ReleaseUnusedCapacity();
            await ReportMemoryRefusalAsync("shell").ConfigureAwait(false);
        }
    }
}
