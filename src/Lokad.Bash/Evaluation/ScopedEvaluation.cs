using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

/// <summary>Relates the active syntax tree's lines to the current script invocation.</summary>
internal readonly record struct CommandCoordinates(CommandLocations? Locations, int Offset, int Line, int EndLine)
{
    [Flags]
    private enum Coordinate : byte
    {
        RedirectionOpen = 1,
        CaptureDepth = 2,
        FunctionBraceBeforeUnit = 4,
        CompoundOpen = 8,
        EnclosingExecution = 16
    }

    private readonly Coordinate _present;
    private readonly int _redirectionOpenLine;
    private readonly int _captureFunctionDepth;
    private readonly int _functionBraceBeforeUnit;
    private readonly int _compoundOpenLine;
    private readonly int _enclosingExecutionLine;

    /// <summary>The line reached by the reader for the whole command unit.</summary>
    internal int UnitReadLine { get; init; }
    internal int LastWordLine { get; init; }
    internal int RedirectionDiagnosticLine { get; init; }
    internal int? RedirectionOpenLine
    {
        get => GetOptional(Coordinate.RedirectionOpen, _redirectionOpenLine);
        init
        {
            _redirectionOpenLine = value.GetValueOrDefault();
            _present = WithOptional(Coordinate.RedirectionOpen, value);
        }
    }
    internal int CompoundHereDocumentLine { get; init; }
    /// <summary>Overrides a here-document warning's prefix while retaining the document's own line.</summary>
    internal int HereDocumentWarningLine { get; init; }
    /// <summary>Identifies the capture reader and the function depth where it began.</summary>
    internal int? CaptureFunctionDepth
    {
        get => GetOptional(Coordinate.CaptureDepth, _captureFunctionDepth);
        init
        {
            _captureFunctionDepth = value.GetValueOrDefault();
            _present = WithOptional(Coordinate.CaptureDepth, value);
        }
    }
    internal int FunctionBodyLine { get; init; }
    /// <summary>The absolute function brace line when the command unit began, or zero before any brace.</summary>
    internal int? FunctionBraceBeforeUnit
    {
        get => GetOptional(Coordinate.FunctionBraceBeforeUnit, _functionBraceBeforeUnit);
        init
        {
            _functionBraceBeforeUnit = value.GetValueOrDefault();
            _present = WithOptional(Coordinate.FunctionBraceBeforeUnit, value);
        }
    }
    /// <summary>The entry line inherited by non-forking compound redirections.</summary>
    internal int? CompoundOpenLine
    {
        get => GetOptional(Coordinate.CompoundOpen, _compoundOpenLine);
        init
        {
            _compoundOpenLine = value.GetValueOrDefault();
            _present = WithOptional(Coordinate.CompoundOpen, value);
        }
    }
    /// <summary>The line set by an enclosing for-in or case, which can be zero in an imported reader.</summary>
    internal int? EnclosingExecutionLine
    {
        get => GetOptional(Coordinate.EnclosingExecution, _enclosingExecutionLine);
        init
        {
            _enclosingExecutionLine = value.GetValueOrDefault();
            _present = WithOptional(Coordinate.EnclosingExecution, value);
        }
    }

    private int? GetOptional(Coordinate coordinate, int value) => (_present & coordinate) != 0 ? value : null;

    private Coordinate WithOptional(Coordinate coordinate, int? value) =>
        value.HasValue ? _present | coordinate : _present & ~coordinate;

    /// <summary>The active compound or reader line used by execution diagnostics.</summary>
    internal int ExecutionLine => EnclosingExecutionLine ?? UnitReadLine;

    /// <summary>The execution coordinate restored after a simple command returns.</summary>
    internal int RestoredExecutionLine => ExecutionLine != 0 ? ExecutionLine : FunctionBodyLine != 0 ? FunctionBodyLine : Line;

    internal int? FunctionDefinitionDiagnosticLine
    {
        get
        {
            if (EnclosingExecutionLine is { } enclosingLine)
                return enclosingLine;
            if (UnitReadLine != 0)
                return UnitReadLine;
            // A retained function enters with the last function brace read in its definition.
            if (CompoundOpenLine is { } braceLine)
                return braceLine > 0 ? braceLine : null;
            return FunctionBodyLine == 0 ? Line : null;
        }
    }

    internal CommandCoordinates At(ICommand command, CommandLocation location)
    {
        int line;
        int? redirectionOpenLine = location.RedirectionOpenLine == 0 ? null : Offset + location.RedirectionOpenLine;
        var enclosingExecutionLine = EnclosingExecutionLine;
        switch (command)
        {
            case SimpleCommand or ArithmeticForCommand or ConditionalCommand:
                line = Offset + location.CommandLine;
                break;
            case ArithmeticCommand:
                line = Offset + location.EndLine;
                break;
            case ForCommand loop:
                line = Offset + location.CommandLine;
                if (loop.InvalidName.IsEmpty)
                    enclosingExecutionLine = line;
                break;
            case CaseCommand:
                line = Offset + location.CommandLine;
                enclosingExecutionLine = line;
                break;
            case FunctionDefinition:
                line = Offset + location.StartLine;
                redirectionOpenLine = location.FunctionBraceLine == 0
                    ? FunctionBraceBeforeUnit.GetValueOrDefault() : Offset + location.FunctionBraceLine;
                break;
            case RedirectedCommand redirected:
                line = GetRedirectionOpenLine(redirected.Body, location, redirectionOpenLine);
                redirectionOpenLine = line;
                break;
            default:
                line = Offset + location.StartLine;
                break;
        }
        return this with
        {
            Line = line,
            EndLine = Offset + location.EndLine,
            EnclosingExecutionLine = enclosingExecutionLine,
            LastWordLine = Offset + (location.LastWordLine != 0 ? location.LastWordLine : location.EndLine),
            RedirectionDiagnosticLine = location.RedirectionDiagnosticLine == 0 ? 0 : Offset + location.RedirectionDiagnosticLine,
            RedirectionOpenLine = redirectionOpenLine,
            CompoundHereDocumentLine = location.CompoundHereDocumentLine == 0 ? 0 : Offset + location.CompoundHereDocumentLine
        };
    }

    private int GetRedirectionOpenLine(ICommand body, CommandLocation location, int? openLine) => body switch
    {
        GroupCommand or ForCommand or WhileCommand or UntilCommand or IfCommand or CaseCommand
            when (EnclosingExecutionLine ?? CompoundOpenLine) is { } enclosingLine => enclosingLine,
        _ when openLine.HasValue => openLine.GetValueOrDefault(),
        ArithmeticForCommand => Offset + location.StartLine,
        _ when location.CompoundHereDocumentLine != 0 => Offset + location.CompoundHereDocumentLine,
        _ when UnitReadLine != 0 => UnitReadLine,
        _ => Offset + location.EndLine
    };
}

/// <summary>
/// Selects active bindings and lexical context for evaluator-owned effects.
/// Creating a scope neither clones state nor transfers ownership.
/// </summary>
internal readonly record struct ScopedEvaluation(
    Evaluation Effects,
    Variables Variables,
    Evaluation.EvaluationContext Context)
{
    /// <summary>Bounds nested numeric evaluation and shares its stack-safe work pump.</summary>
    internal ArithmeticContext? Arithmetic { get; init; }
    internal bool AssignsCaptureArithmetic { get; init; }

    private readonly ExpansionBindings _expansionWriteTarget;

    /// <summary>
    /// Receives prefix-RHS writes in the caller, or caller redirection writes in temporary command bindings.
    /// Child evaluations construct their own scopes and do not inherit this target.
    /// </summary>
    public ExpansionBindings? ExpansionWriteTarget
    {
        get => _expansionWriteTarget.HasTarget ? _expansionWriteTarget : null;
        init => _expansionWriteTarget = value.GetValueOrDefault();
    }

    /// <summary>Retains builtin selector writes that belong to the caller rather than a temporary prefix.</summary>
    internal Variables.CommandBindings? SelectorBindings { get; init; }

    /// <summary>Diagnostic expansion retains command substitution spelling.</summary>
    internal bool PreserveCommandSubstitutionSpelling { get; init; }

    /// <summary>A prefixed command's word and assignment expansions use the existing capture export snapshot.</summary>
    internal bool DefersCaptureExportRefresh { get; init; }

    /// <summary>Retains the enclosing lexical word through nested operand expansion for diagnostics.</summary>
    internal Word? ExpansionWord { get; init; }

    /// <summary>Overrides the assignment default for a rejected selector's parameter diagnostic.</summary>
    internal bool? SelectorParameterDiagnostics { get; init; }

    /// <summary>Distinguishes a declaration builtin's unsplit RHS from an ordinary assignment.</summary>
    internal bool InDeclarationAssignment { get; init; }

    /// <summary>Retains the parenthesized scalar spelling of a compound prefix during item expansion.</summary>
    internal IReadOnlyList<CompoundArrayItem>? CompoundPrefixItems { get; init; }

    /// <summary>Source role of words read during expansion, including nested operands.</summary>
    internal LegacySubstitutionOrigin ExpansionOrigin { get; init; }

    /// <summary>Identifies authored here-document slices for the active expansion.</summary>
    internal HereDocumentParameterReads? HereDocumentReads { get; init; }

    /// <summary>Enables the operand preparatory reads performed during selector expansion.</summary>
    internal bool EchoSelectorOperands { get; init; }

    /// <summary>The trace prompt's word expansion has its own pipeline-status publication rules.</summary>
    internal bool InTracePrefix { get; init; }
    internal bool InTraceOperand { get; init; }
    internal int PromptParameterDepth { get; init; }

    /// <summary>The nearest in-process simple invocation with redirections to restore.</summary>
    internal Evaluation.RedirectionScope? ErrexitRedirections { get; init; }

    internal Evaluation.ActiveTiming? Timing { get; init; }

    /// <summary>Separates timers started by the active reader from its callers' timers.</summary>
    internal Evaluation.ActiveTiming? ReaderEntryTiming { get; init; }

    /// <summary>Eval and source use a command-unit boundary even in a child shell.</summary>
    internal bool InNestedCommandUnits { get; init; }

    /// <summary>A generated array-reader callback checks failures that also request loop control.</summary>
    internal bool InArrayReaderCallback { get; init; }

    private readonly int _innerReaderRedirectionDepth;
    private readonly bool _hasInnerReaderRedirectionDepth;

    /// <summary>The descriptor depth at the inner reader's entry for ordinary errexit.</summary>
    internal int? InnerReaderRedirectionDepth
    {
        get => _hasInnerReaderRedirectionDepth ? _innerReaderRedirectionDepth : null;
        init
        {
            _innerReaderRedirectionDepth = value.GetValueOrDefault();
            _hasInnerReaderRedirectionDepth = value.HasValue;
        }
    }

    /// <summary>Reader entries within the current command substitution.</summary>
    internal CaptureReaderFrame? CaptureReader { get; init; }

    /// <summary>A directly piped source or eval invocation catches ordinary errexit with status 1.</summary>
    internal bool InDirectPipelineReader { get; init; }

    /// <summary>Identifies a reached command from an eval reader for expansion diagnostics.</summary>
    internal bool InEvalReader { get; init; }

    private readonly int _loadedSyntaxFunctionDepth;
    private readonly bool _hasLoadedSyntaxFunctionDepth;

    /// <summary>Inherited syntax status and the function scope active when the reader entered.</summary>
    internal int? LoadedSyntaxFunctionDepth
    {
        get => _hasLoadedSyntaxFunctionDepth ? _loadedSyntaxFunctionDepth : null;
        init
        {
            _loadedSyntaxFunctionDepth = value.GetValueOrDefault();
            _hasLoadedSyntaxFunctionDepth = value.HasValue;
        }
    }

    /// <summary>Records whether a loaded reader was invoked as a tested command.</summary>
    internal bool LoadedReaderIgnoresErrexit { get; init; }

    /// <summary>The first reader's entry in this shell, for inherited EXIT after pipeline expansion.</summary>
    internal PipelineExitBoundary PipelineExitReader { get; init; }

    /// <summary>Redirections and builtin execution run after a pipeline stage resets its EXIT action.</summary>
    internal bool AfterPipelineExitReset { get; init; }

    /// <summary>The reached simple command that can replace the current reader's shell.</summary>
    internal SimpleCommand? TerminalLaunch { get; init; }

    /// <summary>A builtin's closed diagnostic output stops its expansion without making later commands fatal.</summary>
    internal bool CanExpand => !Effects.HasPendingExpansionError && Effects.BuiltinDiagnosticsOpen;

    /// <summary>A direct write reaches the caller slot after its operand expanded against the prefix.</summary>
    internal bool ExposeCaptureAssignment(BindingName name)
    {
        if (Context.CaptureEnvironment is not { } environment || !environment.Names.Contains(name)
            || InNestedCommandUnits && (!environment.RetiresAfterInvocation || environment.InvocationReached)
            || (Context.FunctionContext?.Depth ?? 0) > environment.FunctionDepth)
            return false;
        environment.Bindings.ExposeBinding(name, environment.Saved);
        return true;
    }

    /// <summary>Copies visible and hidden bindings under the surrounding command's admission.</summary>
    internal (Variables Variables, Evaluation.EvaluationContext Context) ForkBindings(EvaluationState directoryStack) =>
        Context.Fork(Variables, directoryStack, Effects.Memory, Effects.CancellationToken, InNestedCommandUnits);

    /// <summary>The current simple command owns the prefix-name set, adding names as their bindings are prepared.</summary>
    internal readonly record struct ExpansionBindings
    {
        private readonly object? _variablesOrSavedBindings;
        private readonly IReadOnlySet<BindingName>? _preparedPrefixNames;

        internal ExpansionBindings(Variables variables, IReadOnlySet<BindingName> prefixNames)
        {
            _variablesOrSavedBindings = variables;
            _preparedPrefixNames = prefixNames;
        }

        private ExpansionBindings(Variables.CommandBindings bindings) => _variablesOrSavedBindings = bindings;

        internal bool HasTarget => _variablesOrSavedBindings != null;
        internal Variables Variables => _variablesOrSavedBindings switch
        {
            Variables variables => variables,
            Variables.CommandBindings bindings => bindings.SavedVariables,
            _ => throw new InvalidOperationException("Missing expansion write target.")
        };

        internal IReadOnlySet<BindingName> PrefixNames => _variablesOrSavedBindings is Variables.CommandBindings bindings
            ? bindings.PrefixNames : _preparedPrefixNames ?? throw new InvalidOperationException("Missing prepared prefix names.");
        internal bool PreparingPrefixes { get; init; }
        internal bool CapturesPreparedPrefixes { get; init; }
        /// <summary>The receiving store contains saved prefix bindings.</summary>
        internal bool OnlyPrefixNames => _variablesOrSavedBindings is Variables.CommandBindings;
        /// <summary>Element writes in a declaration selector reach an existing caller binding or remain temporary.</summary>
        internal bool DeclarationSelector { get; init; }

        internal static ExpansionBindings ForSavedPrefixes(Variables.CommandBindings bindings) =>
            new(bindings);
    }

    internal ShellValue SetExpansionValueIgnoringReadonly(BindingName name, ShellValue value, bool exportArray)
    {
        if (SelectorBindings is { } bindings && Context.FunctionContext?.IsLocal(name) == true
            && Variables.TryGetNameref(name, out _))
        {
            var resolved = Variables.ResolveNamerefName(name);
            if (!resolved.IsEmpty && bindings.RetainSelectorBinding(resolved, Effects.Memory, Effects.CancellationToken) is { } retained)
            {
                // Scalar writes through local namerefs reach the caller; subsequent reads still see the prefix.
                return retained.SetResolvedValuePreservingArray(resolved, value, Effects.Memory, exportArray);
            }
        }

        var stored = Variables.SetExpansionValueIgnoringReadonly(name, value, Effects.Memory, exportArray);
        if (SelectorBindings != null)
        {
            var resolved = Variables.ResolveNamerefName(name);
            GetSelectorWriteTarget(name, resolved)?.SetResolvedValuePreservingArray(resolved, value, Effects.Memory, exportArray);
        }
        GetExpansionWriteTarget(name)?.SetExpansionValueIgnoringReadonly(name, value, Effects.Memory, exportArray);
        return stored;
    }

    /// <summary>Retains selected builtin writes, except indirect writes into temporary prefixes.</summary>
    internal Variables? GetSelectorWriteTarget(BindingName sourceName, BindingName selectedName)
    {
        if (SelectorBindings is not { } bindings || IsIndirectPrefixWrite(sourceName, bindings.PrefixNames))
            return null;
        return bindings.RetainSelectorBinding(selectedName, Effects.Memory, Effects.CancellationToken);
    }

    /// <summary>Selects the additional bindings receiving this expansion write, if any.</summary>
    public Variables? GetExpansionWriteTarget(BindingName name)
    {
        if (ExpansionWriteTarget is not { } target || target.OnlyPrefixNames && !target.PrefixNames.Contains(name))
            return null;

        return IsIndirectPrefixWrite(name, target.PrefixNames) ? null : target.Variables;
    }

    // Except for the local scalar case above, a nameref to a prefix updates only the expansion's own scope.
    // Direct writes cross the boundary, including assignments of the same value.
    internal bool IsIndirectPrefixWrite(BindingName name, IReadOnlySet<BindingName> prefixes) =>
        IsIndirectPrefixWrite(name, prefixes, allowElementNameref: false);

    internal bool IsIndirectPrefixWrite(BindingName name, IReadOnlySet<BindingName> prefixes, bool allowElementNameref) =>
        Variables.TryGetNameref(name, out _)
        && Variables.TryResolveBinding(name, selectOwner: null, out var binding)
        && (!allowElementNameref || binding.Reference.Kind != VariableReferenceKind.Element)
        && prefixes.Contains(binding.Name);
}

internal sealed record CaptureReaderFrame(int RedirectionDepth, int FunctionDepth, Evaluation.SourceCallerFrame? Source,
    CaptureReaderFrame? Enclosing)
{
    internal PipelineExitBoundary Boundary => new(RedirectionDepth, FunctionDepth, Source);
}

/// <summary>Enumerates the reader intervals unwound on ordinary errexit, from newest to oldest.</summary>
internal struct LoadedExitUnwind(ScopedEvaluation scope, int reachedDepth)
{
    private readonly PipelineExitBoundary _outermost = scope.PipelineExitReader;
    private readonly PipelineExitBoundary _reached = new(reachedDepth, scope.LoadedSyntaxFunctionDepth, scope.Context.CallerSource);
    private bool _hasSingleInterval = scope.CaptureReader == null;
    private CaptureReaderFrame? _reader = scope.CaptureReader;
    private Evaluation.FunctionContext? _function = scope.Context.FunctionContext;
    private bool _retainsReaderCommands;

    internal bool TryTake(out PipelineExitBoundary outer, out PipelineExitBoundary inner)
    {
        while (_reader is { } reader)
        {
            _reader = reader.Enclosing;
            inner = reader.Boundary;
            outer = _reader?.Boundary ?? _outermost;
            var outerFunctionDepth = outer.FunctionDepth.GetValueOrDefault();
            var unwindsFunction = false;
            for (; _function is { } frame && frame.Depth > outerFunctionDepth; _function = frame.Enclosing)
                unwindsFunction |= frame.Depth <= reader.FunctionDepth && frame.CallerPositionals != null;

            // The first reader clears the active function context. A later unwind that
            // pops a function frame from that cleared context makes the next enclosing
            // reader discard its command's cleanup instead of running it.
            var restore = !_retainsReaderCommands;
            _retainsReaderCommands = restore && unwindsFunction;
            if (restore)
                return true;
        }

        outer = _outermost;
        inner = _reached;
        var hasSingleInterval = _hasSingleInterval;
        _hasSingleInterval = false;
        return hasSingleInterval;
    }
}

internal readonly record struct PipelineExitBoundary(int RedirectionDepth, int? FunctionDepth, Evaluation.SourceCallerFrame? Source)
{
    internal bool KeepsReachedBindings { get; init; }
}

/// <summary>Shares one pump across a numeric expression and its nested selectors.</summary>
internal sealed class ArithmeticContext
{
    private readonly ArithmeticContext? _root;
    private ArithmeticWorkQueue? _work;

    internal ArithmeticContext(bool isIntegerPromotion, ArithmeticOperand? storedExpression)
    {
        Depth = 1;
        BeginRoot(isIntegerPromotion, storedExpression);
    }

    internal void BeginRoot(bool isIntegerPromotion, ArithmeticOperand? storedExpression)
    {
        IsIntegerPromotion = isIntegerPromotion;
        StoredExpression = storedExpression;
    }

    internal void ClearRoot()
    {
        StoredExpression = null;
        IsIntegerPromotion = false;
        // A late completion wakeup belongs to the old queue.
        _work = null;
    }

    private ArithmeticContext(ArithmeticContext parent, int depth, bool readThroughElement, ArithmeticOperand? storedExpression)
    {
        _root = parent._root ?? parent;
        Depth = depth;
        IsIntegerPromotion = parent.IsIntegerPromotion;
        ReadThroughElement = readThroughElement;
        StoredExpression = storedExpression;
    }

    internal int Depth { get; }
    internal bool IsIntegerPromotion { get; private set; }
    internal bool ReadThroughElement { get; }
    internal ArithmeticOperand? StoredExpression { get; private set; }

    internal ArithmeticWorkQueue Work => LazyInitializer.EnsureInitialized(ref (_root ?? this)._work);

    internal ValueTask<long?> RunAsync(ValueTask<long?> evaluation) =>
        evaluation.IsCompleted ? evaluation : Work.RunAsync(evaluation);

    internal ArithmeticContext EnterNested(ArithmeticOperand? storedExpression) =>
        new(this, Depth + 1, ReadThroughElement, storedExpression);

    internal ArithmeticContext ThroughElement() => new(this, Depth, readThroughElement: true, StoredExpression);
}
