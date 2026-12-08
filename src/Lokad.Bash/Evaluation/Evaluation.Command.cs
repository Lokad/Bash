using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private static readonly ShellValue ArithmeticDiagnosticName = ShellValue.FromText("((");
    private static readonly ShellValue ConditionalDiagnosticName = ShellValue.FromText("[[");

    private enum CommandLocationSelection : byte { Resolve, Missing, Located }

    /// <summary>
    /// Dispatches evaluation based on the concrete command kind, handling negation chaining.
    /// </summary>
    private ValueTask<EvaluationResult> EvaluateCommandAsync(
        ICommand command,
        in ScopedEvaluation scope,
        bool negated,
        CommandLocationSelection locationSelection = CommandLocationSelection.Resolve) =>
        EvaluateCommandAsync(command, scope, negated, deferExpressionStatus: false,
            authoredReader: null, readerUnit: -1, renderedReader: null, locationSelection);

    // Each entered command has one awaiting consumer.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<EvaluationResult> EvaluateCommandAsync(
        ICommand command,
        ScopedEvaluation scope,
        bool negated,
        bool deferExpressionStatus,
        ParsedScript.AuthoredReader? authoredReader,
        int readerUnit,
        ParsedScript? renderedReader,
        CommandLocationSelection locationSelection = CommandLocationSelection.Resolve)
    {
        // Async calls can all complete synchronously. Resume on a fresh stack
        // before nested functions/source/eval exhaust the embedding thread's stack.
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        while (command is NegatedCommand negatedCommand)
        {
            negated = !negated;
            command = negatedCommand.Inner;
        }
        var ignoresErrexit = negated ^ command is PipelineCommand { Negated: true };
        var coordinates = scope.Context.Coordinates;
        var resolveLocation = locationSelection == CommandLocationSelection.Resolve;
        var updatesCoordinates = coordinates.FunctionBraceBeforeUnit == null && command is not ListCommand;
        var locationCommand = resolveLocation && _pipelineStageSource is { } source && IsPipelineStageCommand(command) ? source : command;
        var locations = resolveLocation ? coordinates.Locations : null;
        var readAnchor = updatesCoordinates && locations != null ? CommandLocations.UnitLocationAnchor(command) : null;
        CommandLocation location = default;
        var readLocated = readAnchor != null && locations?.TryGet(readAnchor, out location) == true;
        if (updatesCoordinates)
        {
            if (readLocated)
                coordinates = SelectPreparedUnitReadLine(coordinates, location);
            coordinates = BeginCommandUnit(coordinates);
        }
        var hasLocation = locationSelection == CommandLocationSelection.Located;
        var executionLocated = ReferenceEquals(readAnchor, locationCommand) ? readLocated
            : locations?.TryGet(locationCommand, out location) == true;
        if (executionLocated)
        {
            coordinates = coordinates.At(locationCommand, location);
            hasLocation = true;
            updatesCoordinates = true;
        }
        using var activeLine = hasLocation ? scope.Variables.EnterLineNumber(coordinates.Line) : default;
        if (updatesCoordinates || ignoresErrexit)
            scope = scope with
            {
                Context = scope.Context with
                {
                    Coordinates = coordinates,
                    ErrexitIgnored = ignoresErrexit || scope.Context.ErrexitIgnored
                }
            };

        // A script node owns a reader. It keeps parsing even when execution is disabled.
        var ownsPreparedReader = renderedReader != null || authoredReader != null && readerUnit < 0;
        var skipExecution = _state.NoExecEnabled && command is not ScriptCommand && !ownsPreparedReader;
        var captureEnvironment = !skipExecution && command is SimpleCommand or PipelineCommand
            && scope.Context.CaptureEnvironment is { CommandActive: false } environment ? environment : null;
        EvaluationResult result;
        try
        {
            using var memory = Memory.BeginCommand(scope);
            if (_globIgnoreDiagnostics != null)
                await FlushGlobIgnoreDiagnosticsAsync().ConfigureAwait(false);
            if (!skipExecution && _state.PendingTraceDescriptor.HasValue)
                await ApplyTraceDescriptorAsync(scope).ConfigureAwait(false);
            if (captureEnvironment != null)
                captureEnvironment.CommandActive = true;
            var fileLookups = BeginFileLookupBoundary(!skipExecution && command is SimpleCommand);
            var earlierSubstitutions = _processSubstitutions;
            OperationError? processCloseError = null;
            var commandCompleted = false;
            var commandFailed = true;
            try
            {
                result = await EvaluateCommandCoreAsync(command, scope, negated, locationCommand, skipExecution,
                    deferExpressionStatus, authoredReader, readerUnit, renderedReader, resolveLocation).ConfigureAwait(false);
                commandCompleted = true;
                commandFailed = result.ExitCode != 0;
            }
            finally
            {
                if (captureEnvironment != null)
                    captureEnvironment.CommandActive = false;
                var producersSettled = false;
                try
                {
                    if (!ReferenceEquals(_processSubstitutions, earlierSubstitutions))
                        processCloseError = await FinishProcessSubstitutionsAsync(earlierSubstitutions, commandFailed).ConfigureAwait(false);
                    producersSettled = true;
                }
                finally { await fileLookups.EndAsync(commandCompleted && producersSettled).ConfigureAwait(false); }
            }
            if (processCloseError != null)
                result = await ApplyCloseErrorAsync(result, processCloseError).ConfigureAwait(false);
            if (captureEnvironment != null && (!captureEnvironment.RetiresAfterInvocation
                || captureEnvironment.InvocationReached || result.Flow != FlowControlKind.Exit))
            {
                var refreshTrace = captureEnvironment.Names.Contains(global::Lokad.Bash.Evaluation.Variables.TraceDescriptorName);
                captureEnvironment.Bindings.Dispose();
                if (refreshTrace)
                    await RefreshTraceDescriptorAsync(scope.Variables, GetTraceDescriptorDiagnosticPrefix(scope)).ConfigureAwait(false);
            }
            if (_globIgnoreDiagnostics != null)
                await FlushGlobIgnoreDiagnosticsAsync().ConfigureAwait(false);
            if (!skipExecution && _state.PendingTraceDescriptor.HasValue)
                await ApplyTraceDescriptorAsync(scope).ConfigureAwait(false);
            if (HasFatalGlobIgnoreSyntax)
                result = EvaluationResult.Exit(2);
            // These compound forms publish the final (possibly negated) status only
            // if command execution returns normally to the caller.
            if (command is ArithmeticCommand or ConditionalCommand && result.Flow == FlowControlKind.None
                && !ShouldExitForFailure(result, scope))
            {
                if (deferExpressionStatus)
                    result = result with { PendingExpressionStatus = true };
                else
                    scope.Variables.SetPipelineStatus(result.ExitCode, scope.Context, _cancellationToken);
            }
        }
        catch (MemoryBudgetExceededException)
        {
            Memory.ReleaseUnusedCapacity();
            if (captureEnvironment is { Names.Count: > 0 })
            {
                try { captureEnvironment.Bindings.Dispose(); }
                catch (MemoryBudgetExceededException) { Memory.ReleaseUnusedCapacity(); }
            }
            await ReportMemoryRefusalAsync("shell").ConfigureAwait(false);
            result = FinalizeResult(EvaluationResult.FromExitCode(1),
                negated ^ command is PipelineCommand { Negated: true });
        }

        if (skipExecution)
            return result;

        // A simple command (including a function, eval or source invocation) exposes a
        // fresh status. Compound commands retain the tested origin of their final status.
        if (result.TestedStatus && command is SimpleCommand)
            result = result.WithTestedStatus(false);
        if (result is { Flow: FlowControlKind.None, DeferredErrexit: null })
        {
            if (result.ExitCode == 0)
                return result;
            if (scope.Context.ErrexitIgnored)
                return result.WithTestedStatus(true);
            if (!ShouldExitForFailure(result, scope))
                return result;
        }

        return await CompleteCommandFlowAsync(command, scope, result).ConfigureAwait(false);
    }

    private async ValueTask<EvaluationResult> CompleteCommandFlowAsync(
        ICommand command, ScopedEvaluation scope, EvaluationResult result)
    {
        var hasExitAction = !_state.ExitedThroughExec && _state.Traps?.HasPendingExitAction == true;
        if (hasExitAction)
        {
            if (result.Flow == FlowControlKind.Exit && _state.FatalExpansion is { Kind: ExpansionFailureKind.TracePrefix })
                return await RunExitTrapAsync(scope, result, ExitTrapKind.Expansion).ConfigureAwait(false);
            if (result.DeferredErrexit is { IsActive: false })
                return await RunErrexitExitTrapAsync(scope, result, result.DefersLoadedErrexit).ConfigureAwait(false);
            if (result.Flow == FlowControlKind.Exit && _state.ErrexitEnabled
                && _state.FatalExpansion is { Kind: ExpansionFailureKind.RequiredParameter or ExpansionFailureKind.UnboundParameter
                    or ExpansionFailureKind.InvalidParameterTransform
                    or ExpansionFailureKind.CompoundArrayIndex or ExpansionFailureKind.ArrayRead,
                    UseInheritedPipelineExitAction: false, UnwindsLoadedReader: false })
                return await RunExitTrapAsync(scope, result, ExitTrapKind.Expansion).ConfigureAwait(false);
        }
        var callbackLoopFlow = scope.InArrayReaderCallback && result.Flow is FlowControlKind.Break or FlowControlKind.Continue;
        if ((result.Flow == FlowControlKind.None || callbackLoopFlow) && result.ExitCode != 0)
        {
            if (scope.Context.ErrexitIgnored)
                result = result.WithTestedStatus(true);
            else if (ShouldExitForFailure(result, scope))
            {
                if (callbackLoopFlow)
                    return EvaluationResult.ExitFromArrayReaderLoopFailure(result.ExitCode);

                result = EvaluationResult.Exit(scope.InDirectPipelineReader ? 1 : result.ExitCode);
                if (hasExitAction)
                {
                    // Simple failures restore the nearest saved invocation. In a reader
                    // at global scope, other pending redirections unwind with its command units.
                    var pending = command is SimpleCommand ? scope.ErrexitRedirections : null;
                    if (pending is { IsActive: true })
                        return result.WithDeferredErrexit(pending, scope.InNestedCommandUnits);
                    if (scope.InNestedCommandUnits && scope.Context.FunctionContext == null)
                        return result.WithDeferredErrexit(null, fromLoadedReader: true);
                    return await RunErrexitExitTrapAsync(scope, result, scope.InNestedCommandUnits).ConfigureAwait(false);
                }
            }
        }
        return result;
    }

    private bool ShouldExitForFailure(EvaluationResult status, in ScopedEvaluation scope) =>
        status.ExitCode != 0 && _state.ErrexitEnabled && !scope.Context.ErrexitIgnored && !status.TestedStatus;

    private ValueTask<EvaluationResult> EvaluateCommandCoreAsync(
        ICommand command,
        in ScopedEvaluation scope,
        bool negated,
        ICommand locationCommand,
        bool skipExecution,
        bool deferExpressionStatus,
        ParsedScript.AuthoredReader? authoredReader,
        int readerUnit,
        ParsedScript? renderedReader,
        bool resolveLocation)
    {
        CheckCancellation();
        var coordinates = scope.Context.Coordinates;
        if (_state.FatalExpansion is { } failure)
            return new(EvaluationResult.Exit(failure.ExitCode));
        var readDiagnostics = resolveLocation ? coordinates.Locations?.GetReadDiagnostics(command) ?? default : default;
        ApplyReadFunctionBraceLine(coordinates.Offset, readDiagnostics.FunctionBraceLine);

        if (authoredReader != null && readerUnit >= 0
            || readDiagnostics.HereDocumentWarnings != null || readDiagnostics.CompoundItems != null)
            return ReportReadDiagnosticsAndDispatchAsync(command, scope, negated, locationCommand, skipExecution,
                deferExpressionStatus, authoredReader, readerUnit, renderedReader, readDiagnostics);
        return DispatchCommandAsync(command, scope, negated, locationCommand, skipExecution,
            deferExpressionStatus, authoredReader, renderedReader);
    }

    private async ValueTask<EvaluationResult> ReportReadDiagnosticsAndDispatchAsync(
        ICommand command, ScopedEvaluation scope, bool negated, ICommand locationCommand, bool skipExecution,
        bool deferExpressionStatus, ParsedScript.AuthoredReader? authoredReader, int readerUnit,
        ParsedScript? renderedReader, CommandReadDiagnostics readDiagnostics)
    {
        var coordinates = scope.Context.Coordinates;
        if (authoredReader != null && readerUnit >= 0)
            await ReportReaderHereDocumentsAsync(new ReaderInput(authoredReader.Source, authoredReader.Unit(readerUnit), authoredReader.Spelling),
                readDiagnostics.HereDocumentWarnings, coordinates.Offset, scope.Context.DiagnosticName,
                useDocumentLine: false, fixedPrefix: GetHereDocumentWarningPrefix(scope)).ConfigureAwait(false);
        else if (readDiagnostics.HereDocumentWarnings is { } warnings)
            await ReportHereDocumentWarningsAsync(warnings, coordinates.Offset, scope.Context.DiagnosticName,
                fixedPrefix: GetHereDocumentWarningPrefix(scope)).ConfigureAwait(false);
        if (readDiagnostics.CompoundItems is { } items
            && await ReportCompoundItemReadDiagnosticsAsync(items, scope, coordinates.Offset)
                .ConfigureAwait(false) is { } readFailure)
            return EvaluationResult.Exit(readFailure.ExitCode);

        return await DispatchCommandAsync(command, scope, negated, locationCommand, skipExecution,
            deferExpressionStatus, authoredReader, renderedReader).ConfigureAwait(false);
    }

    private ValueTask<EvaluationResult> DispatchCommandAsync(
        ICommand command, in ScopedEvaluation scope, bool negated, ICommand locationCommand, bool skipExecution,
        bool deferExpressionStatus, ParsedScript.AuthoredReader? authoredReader, ParsedScript? renderedReader)
    {
        if (skipExecution)
            return new(EvaluationResult.FromExitCode(_state.LastExitCode.GetValueOrDefault()));

        if (locationCommand is SimpleCommand { IsEmpty: false } or ArithmeticCommand or ConditionalCommand)
            _state.SelectBashCommand(locationCommand, scope.Context.SourceMemory);

        switch (command)
        {
            case ScriptCommand scriptCommand:
                return ApplyCommandNegationAsync(new(EvaluateCommandUnitsAsync(scriptCommand.Source, scope,
                        scriptCommand.SourceReader switch
                        {
                            ScriptCommand.Reader.LegacyCapture => ScriptExecutionKind.LegacyCapture,
                            ScriptCommand.Reader.RecoveredCapture => ScriptExecutionKind.RecoveredCapture,
                            _ => ScriptExecutionKind.Root
                        },
                        scriptCommand.SourceReader != ScriptCommand.Reader.Root ? SyntaxDiagnosticOrigin.CommandSubstitution
                            : scope.Context.SourceMemory?.Kind == SourceMemory.ReaderKind.CommandString ? SyntaxDiagnosticOrigin.CommandString
                            : SyntaxDiagnosticOrigin.Script)), negated);
            case ListCommand listCommand:
                return EvaluateListAsync(listCommand, scope, negated, authoredReader, renderedReader);
            case TimedCommand timedCommand:
                return new(EvaluateTimedCommandAsync(timedCommand, scope, negated));
            case GroupCommand groupCommand:
                return new(EvaluateGroupAsync(groupCommand, scope, negated));
            case RedirectedCommand redirectedCommand:
                return new(EvaluateRedirectedCommandAsync(redirectedCommand, scope, negated));
            case SubshellCommand subshellCommand:
                return new(EvaluateSubshellAsync(subshellCommand, scope, negated, redirections: null));
            case IfCommand ifCommand:
                return EvaluateIfAsync(ifCommand, scope, negated);
            case WhileCommand whileCommand:
                return EvaluateLoopAsync(LoopKind.While, whileCommand.Condition, whileCommand.Body, scope, negated);
            case UntilCommand untilCommand:
                return EvaluateLoopAsync(LoopKind.Until, untilCommand.Condition, untilCommand.Body, scope, negated);
            case ForCommand forCommand:
                return new(EvaluateForAsync(forCommand, scope, negated));
            case FunctionDefinition functionDefinition:
                return EvaluateFunctionDefinitionAsync(functionDefinition, scope, negated);
            case ArithmeticForCommand arithmeticForCommand:
                return EvaluateArithmeticForAsync(arithmeticForCommand, scope, negated);
            case PipelineCommand pipelineCommand:
                return new(EvaluatePipelineAsync(pipelineCommand, scope, negated));
            case ArithmeticCommand arithmeticCommand:
                return EvaluateArithmeticCommandAsync(arithmeticCommand, scope, negated, deferExpressionStatus);
            case ConditionalCommand conditionalCommand:
                _state.PreparationDiagnosticName = ConditionalDiagnosticName;
                if (!deferExpressionStatus)
                    PreparePipelineStatusStorage(1);
                return new(EvaluateConditionalCommandAsync(conditionalCommand, scope, negated));
            case CaseCommand caseCommand:
                return new(EvaluateCaseAsync(caseCommand, scope, negated));
            case SimpleCommand captureInput when ReferenceEquals(captureInput, _finalCaptureInput):
                return EvaluateFinalCaptureInputAsync(captureInput, scope);
            case SimpleCommand simpleCommand:
                return ApplyCommandNegationAsync(EvaluateSimpleCommandAsync(simpleCommand, scope), negated);
            default:
                throw new NotSupportedException($"Cannot evaluate command kind {command.GetType().Name}.");
        }
    }

    private ValueTask<EvaluationResult> ApplyCommandNegationAsync(ValueTask<EvaluationResult> execution, bool negated) =>
        execution.IsCompletedSuccessfully
            ? new(ApplyNegation(execution.Result, negated))
            : AwaitCommandNegationAsync(execution, negated);

    private async ValueTask<EvaluationResult> AwaitCommandNegationAsync(ValueTask<EvaluationResult> execution, bool negated) =>
        ApplyNegation(await execution.ConfigureAwait(false), negated);

    private async ValueTask<EvaluationResult> EvaluateFunctionDefinitionAsync(
        FunctionDefinition function, ScopedEvaluation scope, bool negated)
    {
        var line = scope.Context.Coordinates.FunctionDefinitionDiagnosticLine;
        if (function.Name.Syntax.HasFlag(FunctionNameSyntax.Invalid))
            await ReportInvalidIdentifierAsync(function.Name.Value, scope, line).ConfigureAwait(false);
        else if (_state.TryRegisterFunction(function, scope.Context, Memory))
            return FinalizeResult(EvaluationResult.FromExitCode(0), negated);
        else
            await WriteDiagnosticAsync([function.Name.Value], [ShellValue.FromText("readonly function")],
                _builtinDiagnostics, ClosedStderrHandling.AttemptWrite,
                GetCommandDiagnosticPrefix(scope.Context, line)).ConfigureAwait(false);
        return FinalizeResult(EvaluationResult.FromExitCode(1), negated);
    }

    private ValueTask<EvaluationResult> EvaluateArithmeticCommandAsync(
        ArithmeticCommand command, in ScopedEvaluation scope, bool negated, bool deferExpressionStatus)
    {
        _state.PreparationDiagnosticName = ArithmeticDiagnosticName;
        if (!deferExpressionStatus)
            PreparePipelineStatusStorage(1);
        if (command.Syntax.IsPositionalCount && !Tracing
            && scope.ExpansionOrigin != LegacySubstitutionOrigin.HereDocument)
        {
            CheckCancellation();
            return new(FinalizeArithmeticCommand(scope.CanExpand ? scope.Variables.PositionalParameterCount : null, negated));
        }
        var operand = scope.Context.CaptureEnvironment == null
            ? EvaluateArithmeticCommandOperandAsync(command.Syntax, scope, loopClause: false)
            : EvaluateArithmeticCommandOperandAsync(command.Syntax, scope with { AssignsCaptureArithmetic = true }, loopClause: false);
        return operand.IsCompletedSuccessfully
            ? new(FinalizeArithmeticCommand(operand.Result, negated))
            : AwaitArithmeticCommandAsync(operand, negated);
    }

    private async ValueTask<EvaluationResult> AwaitArithmeticCommandAsync(ValueTask<long?> operand, bool negated) =>
        FinalizeArithmeticCommand(await operand.ConfigureAwait(false), negated);

    private EvaluationResult FinalizeArithmeticCommand(long? value, bool negated) =>
        FinalizeResult(EvaluationResult.FromExitCode(value is null or 0 ? 1 : 0), negated);

    private async ValueTask<EvaluationResult> EvaluateFinalCaptureInputAsync(SimpleCommand input, ScopedEvaluation scope)
    {
        var result = await ReadInputSubstitutionAsync(input.Redirections, scope, writeToCapture: true).ConfigureAwait(false);
        return EvaluationResult.FromExitCode(result.ExitCode);
    }

    private async Task<EvaluationResult> EvaluateTimedCommandAsync(TimedCommand timed, ScopedEvaluation scope, bool negated)
    {
        Memory.Charge(128);
        var started = await AwaitOperationAsync(ReadTimingOperation.AsTask(PublishOperation)).ConfigureAwait(false);
        // Timing reports after the inner command restores its execution line.
        var coordinates = scope.Context.Coordinates;
        var line = coordinates.RestoredExecutionLine;
        var inner = timed.Inner;
        while (inner is NegatedCommand negation)
            inner = negation.Inner;
        var timedSubshell = inner as SubshellCommand ?? (inner as RedirectedCommand)?.Body as SubshellCommand;
        var timing = new ActiveTiming(started, timed.Portable, scope.Variables, scope.Timing,
            scope.Context.DiagnosticName, coordinates.Locations == null ? 0 : line, timedSubshell);
        var result = await EvaluateCommandAsync(timed.Inner, scope with { Timing = timing }, negated).ConfigureAwait(false);
        // Bash's return unwinds past the timer; the calling function's timer still reports.
        if (!_state.ExitedThroughExec && result.Flow != FlowControlKind.Return)
            await ReportTimingAsync(timing).ConfigureAwait(false);
        // Ordinary formatting diagnostics preserve status; memory refusal reaches the command boundary.
        return result;
    }

    private async ValueTask<EvaluationResult> EvaluateListAsync(
        ListCommand listCommand,
        ScopedEvaluation listScope,
        bool listNegated,
        ParsedScript.AuthoredReader? authoredReader,
        ParsedScript? renderedReader)
    {
        var traversal = listCommand.GetTraversal(CancellationToken).Steps;
        var result = EvaluationResult.FromExitCode(0);
        var unitCoordinates = listScope.Context.Coordinates;
        var recoveredUnit = false;
        var nextReaderUnit = 0;
        RenderedCaptureInput? renderedInput = null;
        SourceMemory? renderedOwner = null;
        try
        {
            for (var index = 0; index < traversal.Count; index++)
            {
                CheckCancellation();
                var step = traversal[index];
                if (step.Command is ListCommand branch)
                {
                    if (!EvaluationRules.ShouldExecuteRight(branch.Operator, result.ExitCode))
                        index = step.EndExclusive - 1;
                    continue;
                }

                if (step.StartsCommandUnit && !recoveredUnit && StopsAfterCommandUnit)
                    break;

                var beginsReaderUnit = index == 0 || step.StartsCommandUnit || step.StartsReaderUnit;
                var unitReader = beginsReaderUnit ? authoredReader : null;
                if (beginsReaderUnit && MayNeedQuoteModeReread)
                {
                    if (renderedReader != null)
                    {
                        var input = EnsureRenderedListInput(renderedReader, RenderedCaptureInput.Tracking.CommandUnits,
                            listScope, ref renderedInput, ref renderedOwner);
                        if (input.TryGetUnit(step.Command, out var unit))
                        {
                            var owner = renderedOwner ?? throw new InvalidOperationException("Missing rendered source owner.");
                            var remaining = await EvaluateRenderedReaderAsync(input, owner, unit.Start.Value,
                                listScope).ConfigureAwait(false);
                            return ApplyNegation(remaining, listNegated);
                        }
                    }
                    else if (unitReader != null)
                    {
                        var start = unitReader.Unit(nextReaderUnit).Start.Value;
                        if (AuthoredReaderMayNeedQuoteReread(unitReader, start))
                        {
                            var remaining = await RereadAuthoredReaderAsync(unitReader, start, listScope)
                                .ConfigureAwait(false);
                            return ApplyNegation(remaining, listNegated);
                        }
                    }
                }
                if (step.StartsCommandUnit)
                {
                    recoveredUnit = false;
                    if (authoredReader != null && ReadsNumberedCommandUnits && !_state.NoExecEnabled)
                        _state.CommandNumber++;
                }
                if (step.StartsCommandUnit || unitCoordinates.FunctionBraceBeforeUnit == null)
                    unitCoordinates = BeginPreparedUnitCoordinates(listScope.Context.Coordinates, step.Command, beginsExecutionUnit: true);
                else if (step.StartsReaderUnit)
                    unitCoordinates = BeginPreparedUnitCoordinates(unitCoordinates, step.Command, beginsExecutionUnit: false);
                if (index != 0 && authoredReader == null && renderedReader != null
                    && _state.HasOption(ShellOption.Verbose) && !GetStdErrDescriptor().IsClosed)
                {
                    var input = EnsureRenderedListInput(renderedReader, RenderedCaptureInput.Tracking.Verbose,
                        listScope, ref renderedInput, ref renderedOwner);
                    if (input.TryGetUnit(step.Command, out var read))
                        await WriteVerboseSourceAsync(input.Source, read, input.Spelling).ConfigureAwait(false);
                }
                var currentScope = listScope with
                {
                    Context = listScope.Context with
                    {
                        Coordinates = unitCoordinates,
                        ErrexitIgnored = step.ErrexitIgnored || listScope.Context.ErrexitIgnored
                    }
                };
                result = await EvaluateCommandAsync(step.Command, currentScope, negated: false,
                    deferExpressionStatus: false, unitReader,
                    unitReader != null ? nextReaderUnit++ : -1, renderedReader: null).ConfigureAwait(false);
                if (result.Flow != FlowControlKind.None)
                {
                    var recoveryStatus = result.Flow == FlowControlKind.Exit && !result.DiscardsCommandUnit
                        ? GetRecoverableScriptExpansionStatus(ScriptExecutionKind.Root, listScope) : null;
                    var resumeDiscard = result.DiscardsCommandUnit && _state.ForkKind == null;
                    if (recoveryStatus == null && !resumeDiscard)
                        return ApplyNegation(result, listNegated);
                    while (index + 1 < traversal.Count && !traversal[index + 1].StartsCommandUnit)
                    {
                        CheckCancellation();
                        index++;
                    }
                    if (index + 1 == traversal.Count)
                        return ApplyNegation(result, listNegated);
                    var adjustment = result.ReaderLineAdjustment(unitCoordinates.UnitReadLine);
                    if (adjustment != 0)
                    {
                        var location = listScope.Context.Coordinates;
                        listScope = listScope with
                        {
                            Context = listScope.Context.WithCoordinates(location with { Offset = location.Offset + adjustment })
                        };
                    }
                    result = resumeDiscard
                        ? await RecoverDiscardedCommandUnitAsync(listScope, result, listScope.InNestedCommandUnits).ConfigureAwait(false)
                        : ApplyNegation(await RecoverExpansionFailureAsync(recoveryStatus.GetValueOrDefault(), listScope,
                            loadedReader: false).ConfigureAwait(false), negated: false);
                    recoveredUnit = true;
                }
            }
            if (authoredReader != null && !StopsAfterCommandUnit)
                await WriteVerboseSourceAsync(authoredReader.Source, authoredReader.TrailingInput,
                    authoredReader.Spelling).ConfigureAwait(false);
            return ApplyNegation(result, listNegated);
        }
        finally
        {
            renderedInput?.Dispose();
            renderedOwner?.Release();
        }
    }

    private RenderedCaptureInput EnsureRenderedListInput(ParsedScript script, RenderedCaptureInput.Tracking tracking,
        in ScopedEvaluation scope, ref RenderedCaptureInput? input, ref SourceMemory? owner)
    {
        if (input != null)
            return input;
        if (script.ExtendedQuotesDisabled)
            owner = CreateRenderedReaderOwner(scope);
        input = new RenderedCaptureInput(owner?.Budget ?? Memory.Budget, tracking);
        input.Render(script, CancellationToken);
        return input;
    }

    private CommandCoordinates BeginPreparedUnitCoordinates(CommandCoordinates coordinates, ICommand command, bool beginsExecutionUnit)
    {
        if (coordinates.Locations is { } locations
            && locations.TryGet(CommandLocations.UnitLocationAnchor(command), out var location))
            coordinates = SelectPreparedUnitReadLine(coordinates, location);
        return beginsExecutionUnit ? BeginCommandUnit(coordinates) : coordinates;
    }

    private static CommandCoordinates SelectPreparedUnitReadLine(CommandCoordinates coordinates, CommandLocation location) =>
        location.UnitReadLine == 0 ? coordinates : coordinates with { UnitReadLine = coordinates.Offset + location.UnitReadLine };

    private CommandCoordinates BeginCommandUnit(CommandCoordinates coordinates) => coordinates with
    {
        FunctionBraceBeforeUnit = _state.FunctionBraceLine
    };

    private void ApplyReadFunctionBraceLine(int offset, int braceLine)
    {
        if (braceLine != 0)
            _state.FunctionBraceLine = offset + braceLine;
    }

    internal sealed class ActiveTiming(
        ShellTimingSnapshot started, bool portable, Variables variables, ActiveTiming? enclosing,
        ShellValue? diagnosticName, int diagnosticLine, SubshellCommand? subshell)
    {
        internal ShellTimingSnapshot Started { get; } = started;
        internal bool Portable { get; } = portable;
        internal Variables Variables { get; } = variables;
        internal ActiveTiming? Enclosing { get; } = enclosing;
        internal ShellValue? DiagnosticName { get; } = diagnosticName;
        internal int DiagnosticLine { get; } = diagnosticLine;
        internal SubshellCommand? Subshell { get; } = subshell;
        internal bool Settled { get; set; }
    }

    private static void SuppressPendingTimings(ActiveTiming? timing)
    {
        for (; timing != null; timing = timing.Enclosing)
            timing.Settled = true;
    }

    private async ValueTask ReportPendingTimingsAsync(ActiveTiming? timing, ActiveTiming? stop)
    {
        for (; timing != null && !ReferenceEquals(timing, stop); timing = timing.Enclosing)
            await ReportTimingAsync(timing).ConfigureAwait(false);
    }

    private async ValueTask ReportTimingAsync(ActiveTiming timing)
    {
        if (timing.Settled)
            return;
        timing.Settled = true;
        var ended = await AwaitOperationAsync(ReadTimingOperation.AsTask(PublishOperation)).ConfigureAwait(false);
        var format = timing.Portable
            ? ShellTimeFormatting.PortableFormat
            : timing.Variables.TryGetExpansionValue("TIMEFORMAT", out var value)
                ? value
                : ShellTimeFormatting.DefaultFormat;
        using var outputMemory = Memory.Budget.CreateScope();
        if (ShellTimeFormatting.TryFormat(format, ended - timing.Started, out var output, out var error, outputMemory))
        {
            if (!output.IsEmpty)
                await ExecuteWriteAsync(GetStdErrDescriptor(), output).ConfigureAwait(false);
        }
        else
        {
            var descriptor = GetStdErrDescriptor();
            var prefix = !descriptor.IsClosed && timing.DiagnosticLine > 0
                ? new SyntaxDiagnosticPrefix(timing.DiagnosticName, SyntaxDiagnosticOrigin.ScriptLine, timing.DiagnosticLine)
                : default;
            await WriteSyntaxDiagnosticLineAsync(descriptor, prefix, error).ConfigureAwait(false);
        }
    }

    /// <summary>Admits the replacement binding before foreground execution can publish effects.</summary>
    private long PreparePipelineStatusStorage(int count)
    {
        if (count >= Array.MaxLength)
            throw new ByteMemoryBuilder.LimitExceededException();
        var bytes = checked(512L + 256L * count);
        Memory.Charge(bytes);
        return bytes;
    }

    private async Task ReportMemoryRefusalAsync(string failedCommand)
    {
        var nameByteLimit = ShellDiagnostic.SmallBytes - ShellDiagnostic.MemoryRefusalMessage.Length - DiagnosticPunctuationBytes;
        var name = failedCommand.Length > nameByteLimit || Utf8Text.StrictUtf8.GetByteCount(failedCommand) > nameByteLimit
            ? "shell" : failedCommand;
        try
        {
            await ReportExpansionDiagnosticAsync(ShellValue.FromText(name), ShellValue.FromText(ShellDiagnostic.MemoryRefusalMessage))
                .ConfigureAwait(false);
        }
        catch (MemoryBudgetExceededException)
        {
            // Reporting a refusal must not require another successful admission.
        }
    }
}
