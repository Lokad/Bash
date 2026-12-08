using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Lokad.Bash.Commands;
using Lokad.Bash.Files;
using Lokad.Bash.Formatting;
using Lokad.Bash.Memory;
using Lokad.Bash.Helpers;
using Lokad.Bash.Syntax;
using BindingAttributes = Lokad.Bash.Evaluation.Variables.BindingAttributes;

namespace Lokad.Bash.Evaluation;

/// <summary>
/// Tracks progress through a parsed script and yields the next operation to execute.
/// </summary>
/// <remarks>
/// Evaluates deterministic shell syntax and emits host operations for I/O.
/// Lexical scopes own variable restoration and descriptor cleanup.
/// </remarks>
public sealed partial class Evaluation : IFileTester
{
    /// <summary> Holds the active mutable evaluation state; temporarily replaced while evaluating subshells. </summary>
    private EvaluationState _state;
    // In-process subshells borrow parent maps while their state is installed.
    private long _savedDescriptorMemoryBytes;
    private long _savedShellStateBytes;

    internal long RetainedDescriptorMemoryBytes => checked(_savedDescriptorMemoryBytes + _state.RetainedDescriptorMemoryBytes);
    internal long RetainedShellStateBytes => checked(_savedShellStateBytes + _state.RetainedShellStorageBytes);
    /// <summary> Holds the active variable state; temporarily replaced while evaluating subshells. </summary>
    private Variables _vars;
    /// <summary> Stores the base STDIN descriptor for command invocations. </summary>
    private readonly FileDescriptor _stdIn;
    /// <summary> Stores the base STDOUT descriptor for command invocations. </summary>
    private readonly FileDescriptor _stdOut;
    /// <summary> Stores the base STDERR descriptor for command invocations. </summary>
    private readonly FileDescriptor _stdErr;
    /// <summary> Coordinates producer/consumer handoff of the next operation between evaluation and callers. </summary>
    private readonly NextStepTracker _nextStepTracker = new();
    /// <summary> Publishes each new operation to external observers when provided. </summary>
    private readonly Action<EvaluationOperation?>? _forwardNextStep;
    /// <summary> Invoked when the evaluation reaches a terminal state. </summary>
    private readonly Action _onComplete;
    /// <summary>
    /// Tracks the running evaluation task; set on first GetNextStep call and reused to avoid duplicate execution.
    /// </summary>
    private Task? _running;
    /// <summary>
    /// Tracks the cancellation token driving this evaluation, if any.
    /// </summary>
    private CancellationToken _cancellationToken;
    /// <summary>Owns command workspace and retained values under the caller's live-memory allowance.</summary>
    internal EvaluationMemory Memory { get; }
    /// <summary>
    /// Carries the shell context visible when this evaluation starts.
    /// </summary>
    private readonly EvaluationContext _initialContext;
    // Forks borrow the run's cache for caller-prepared syntax. Runtime sources own their own entries.
    private readonly Evaluation _preparedSyntaxRoot;
    private SourceMemory? _preparedSubstitutionMemory;
    /// <summary>
    /// Indicates whether flow escaping the root script should be treated as invalid.
    /// </summary>
    private readonly RootFlowHandling _rootFlowHandling;
    // Pipelines retain completed evaluators until all stages and descriptor cleanup finish.
    private bool _retainCompletedMemory;
    // A caller stage is driven by its own operation stream while the caller awaits the pipeline.
    private readonly CallerPipelineStage? _callerPipelineStage;
    private Evaluation? _pipelineOperationTarget;
    // Simple stages can inherit the status rules of the reader that started the pipeline.
    private bool _pipelineUsesLoadedUnitStatus;
    private int? _loadedSyntaxFunctionDepth;
    private bool _loadedReaderIgnoresErrexit;
    private PipelineExitBoundary _pipelineExitBoundary;
    private RedirectionState.PipelineExitRedirections? _pipelineExitRedirections;
    // A |& stage may replace its root command to append a redirection while borrowing the original locations.
    private ICommand? _pipelineStageSource;
    private SimpleCommand? _finalCaptureInput;
    private CommandSubstitutionSyntax.Parsed? _renderedCapture;
    private int? _lastReaderQuoteMarker;
    private bool? _captureMayNeedQuoteReread;
    private bool CaptureUsesRenderedReader => _renderedCapture != null;
    /// <summary>
    /// Tracks descriptors inherited by a nested evaluator and therefore not owned by it.
    /// </summary>
    private readonly IReadOnlyList<FileDescriptor> _borrowedDescriptors;
    /// <summary>
    /// Tracks the complete borrowed handle set at each in-process subshell entry.
    /// </summary>
    private readonly Stack<HashSet<FileDescriptor>> _subshellBorrowedDescriptorScopes = new();
    private HashSet<FileDescriptor>? SubshellBorrowedDescriptors =>
        _subshellBorrowedDescriptorScopes.TryPeek(out var borrowed) ? borrowed : null;
    /// <summary> Retains owned descriptors until their terminal close completes. </summary>
    private readonly OrderedDescriptorSet _pendingDescriptorCleanup = new();
    // One serialized cleanup batch; capacity is prepared alongside pending ownership before acquisition.
    private readonly OrderedDescriptorSet _descriptorCloseBuffer = new();
    private RedirectionScope? _inactiveRedirectionScope;
    // This execution owner survives workspace retirement through Engine's final closes.
    private (IMemoryBudget Budget, MemoryCapacity Capacity)? _descriptorCleanupMemory;
    private Dictionary<FileDescriptor, PipeInputWriter>? _pipeInputs;

    /// <summary>
    /// Initializes a new instance of the <see cref="Evaluation"/> class.
    /// </summary>
    /// <param name="script">The parsed script to evaluate.</param>
    /// <param name="stdOutOverride">
    /// Optional STDOUT descriptor for the root evaluation.
    /// </param>
    /// <param name="publishNextStep">
    /// Optional forwarding callback for emitted operations.
    /// </param>
    /// <param name="onComplete">
    /// Optional callback invoked when the evaluation reaches completion. When omitted,
    /// completion emits a terminal <c>null</c> operation through <see cref="PublishOperation"/>.
    /// </param>
    /// <param name="options"> Additional configuration options. </param>
    public Evaluation(
        ParsedScript script,
        FileDescriptor? stdOutOverride = null,
        Action<EvaluationOperation?>? publishNextStep = null,
        Action? onComplete = null,
        EvaluationOptions? options = null)
        : this(
            script,
            stdOutOverride.HasValue
                ? new EvaluationDescriptorSetup(DescriptorTable.Snapshot.Standard.WithStandardStreams(
                    FileDescriptor.StdIn, stdOutOverride.Value, FileDescriptor.StdErr), [])
                : EvaluationDescriptorSetup.Standard,
            publishNextStep,
            onComplete,
            options ?? EvaluationOptions.Default,
            new MemoryGovernor(long.MaxValue), sourceMemory: null)
    {
    }

    internal Evaluation(
        ParsedScript script,
        EvaluationDescriptorSetup descriptorSetup,
        Action<EvaluationOperation?>? publishNextStep,
        Action? onComplete,
        EvaluationOptions options,
        IMemoryBudget memoryBudget,
        SourceMemory? sourceMemory)
        : this(
            new EvaluationState(script, options.CurrentDirectory, descriptorSetup.Bindings.Fork()),
            global::Lokad.Bash.Evaluation.Variables.CreateEmpty(),
            descriptorSetup,
            options,
            new EvaluationContext(0, null, ReturnTargetKind.None)
            {
                SourceMemory = sourceMemory,
                Coordinates = new CommandCoordinates(script.Locations, 0, 1, 1)
            },
            RootFlowHandling.Normalize,
            publishNextStep,
            onComplete,
            memoryBudget,
            preparedSyntaxRoot: null,
            callerPipelineStage: null)
    {
        _vars.TrySetScalar("PWD", _state.GetDirectoryStackEntry(0).Value);
        _vars.SetExported("PWD", true);
        _vars.TryDeclareName("OLDPWD");
        _vars.SetExported("OLDPWD", true);
        _vars.TrySetScalar(FieldSeparators.Name, FieldSeparators.DefaultValue);
        var one = ShellValue.FromText("1");
        SetExportedVariable(ShellLevelName, one);
        _vars.TrySetScalar("OPTIND", one);
        _vars.SetIntegerBinding("OPTIND", true);
        _vars.GetoptsPosition = GetoptsCursor.AtArgument(1);
        _vars.TrySetScalar("OPTERR", one);
        _vars.TrySetScalar(BashVersionName, DefaultBashVersion);
        _vars.TryAssignResolvedIndexedArray(BashVersionInfoName, DefaultBashVersionInfo);
        _vars.SetReadonlyBinding(BashVersionInfoName);
        _vars.TrySetScalar(TracePrefixName, DefaultTracePrefix);
        _vars.InitializeLineNumber();
        _vars.InitializeBashCommand();
        _vars.InitializeArgumentZero();
        _vars.InitializeCurrentShellIdentity();
        _vars.InitializeSubshellLevel();
        _vars.InitializeShellOptions();
        _vars.InitializeDirectoryStack(_state);
        _vars.InitializeCallerArrays();
    }

    /// <summary>Forks bindings and shell state; descriptors stay borrowed and live memory shares the caller's allowance.</summary>
    internal static Evaluation CreateSubstitution(
        ScopedEvaluation scope,
        ParsedScript script,
        FileDescriptor output,
        int hereDocumentWarningLine,
        SimpleCommand? finalInput,
        CommandSubstitutionSyntax.Parsed? renderedCapture,
        ShellForkKind forkKind = ShellForkKind.CommandSubstitution)
    {
        var outer = scope.Effects;
        var descriptors = outer.CreateCommandSubstitutionDescriptorSetup(output);
        var (variables, context) = scope.ForkBindings(outer._state);
        if (scope.ExpansionWriteTarget is { CapturesPreparedPrefixes: true, PrefixNames.Count: > 0 } prefixes)
        {
            if (context.GlobalPrefixes is { RetiresAfterCommand: true } inherited)
            {
                inherited.Bindings.AddCapturedBindings(prefixes.Variables, prefixes.PrefixNames,
                    outer.Memory, outer._cancellationToken);
            }
            else
            {
                var bindings = new Variables.CommandBindings(variables, prefixes.Variables, prefixes.PrefixNames,
                    outer.Memory, outer._cancellationToken);
                context = context with
                {
                    GlobalPrefixes = new GlobalPrefixBindings(bindings, context.FunctionContext?.Depth ?? 0,
                        context.GlobalPrefixes, RetiresAfterCommand: true)
                };
            }
        }
        variables.EnterSubshell();
        var line = Math.Max(scope.Context.FirstReaderLine, scope.Context.Coordinates.Line);
        context = context.WithCoordinates(new CommandCoordinates(script.Locations, line - 1, line, line)
        {
            CaptureFunctionDepth = context.FunctionContext?.Depth ?? 0,
            HereDocumentWarningLine = hereDocumentWarningLine
        });
        context = context with { TraceReaderDepth = context.TraceReaderDepth + 1 };
        var state = outer._state.CloneForNestedEvaluation(script, descriptors, forkKind,
            outer.Memory, inheritedExitBindings: null);
        return new Evaluation(
            state,
            variables,
            descriptors,
            outer.Options with { CurrentDirectory = state.CurrentDirectory },
            context,
            RootFlowHandling.Preserve,
            publishNextStep: null,
            onComplete: null,
            outer.Memory.Budget,
            outer._preparedSyntaxRoot,
            callerPipelineStage: null)
        {
            _finalCaptureInput = finalInput,
            _renderedCapture = renderedCapture,
            _pipelineExitBoundary = new PipelineExitBoundary(0, context.FunctionContext?.Depth ?? 0, context.CallerSource)
        };
    }

    private Evaluation(
        EvaluationState state,
        Variables variables,
        EvaluationDescriptorSetup descriptorSetup,
        EvaluationOptions options,
        EvaluationContext initialContext,
        RootFlowHandling rootFlowHandling,
        Action<EvaluationOperation?>? publishNextStep,
        Action? onComplete,
        IMemoryBudget memoryBudget,
        Evaluation? preparedSyntaxRoot,
        CallerPipelineStage? callerPipelineStage)
    {
        Options = options;
        _state = state;
        _vars = variables;
        _callerPipelineStage = callerPipelineStage;
        _stdIn = descriptorSetup.Bindings.StdIn;
        _stdOut = descriptorSetup.Bindings.StdOut;
        _stdErr = descriptorSetup.Bindings.StdErr;
        _forwardNextStep = publishNextStep;
        _onComplete = onComplete ?? (() => PublishOperation(null));
        _initialContext = initialContext;
        _preparedSyntaxRoot = preparedSyntaxRoot ?? this;
        _rootFlowHandling = rootFlowHandling;
        _borrowedDescriptors = descriptorSetup.BorrowedDescriptors;
        Memory = new EvaluationMemory(memoryBudget);
        if (callerPipelineStage == null)
        {
            _vars.RebindShellState(state);
            _state.SetShellMemory(Memory);
        }
    }

    /// <summary> Gets evaluation options. </summary>
    public EvaluationOptions Options { get; }

    internal ShellValue ShellOptionFlags => ShellOptions.Flags(_state.EnabledOptions);
    internal long ShellIdentity => _state.ShellIdentity;
    internal void InheritReplacementShellIdentity(long identity) => _state.InheritReplacementShellIdentity(identity);
    internal bool ExtendedQuotesDisabled => !_state.HasOption(ShellOption.ExtendedQuotes);
    internal bool BraceExpansionEnabled => _state.HasOption(ShellOption.BraceExpand);
    internal bool NounsetEnabled => _state.HasOption(ShellOption.Nounset);
    internal bool AllexportEnabled => _state.HasOption(ShellOption.Allexport);

    private void InvalidateOptionExport(Variables variables, BindingName optionName)
    {
        // Publishing an option list under allexport dirties the environment even when the list stays private.
        if (AllexportEnabled || variables.IsExported(optionName, detachBorrowed: false))
            _state.InvalidateExportEnvironment();
    }
    internal bool IgnoreCaseInPatterns => _state.HasOption(ShellOption.NoCaseMatch);
    internal bool PatternReplacementExpandsMatch => _state.HasOption(ShellOption.PatsubReplacement);
    internal bool AssocExpandOnceEnabled => _state.HasOption(ShellOption.AssocExpandOnce);

    /// <summary> Gets the last recorded exit code, if any. </summary>
    public int? LastExitCode => _callerPipelineStage == null ? _state.LastExitCode : _callerPipelineStage.Result?.ExitCode;

    /// <summary> Gets the current working directory. </summary>
    public ShellPath CurrentDirectory => _state.CurrentDirectory;

    /// <summary>Borrowed by word expansion on this evaluator's serialized execution path.</summary>
    internal int DirectoryStackCount => _state.DirectoryStackCount;
    internal EvaluationState.DirectoryStackEntry GetDirectoryStackEntry(int index) => _state.GetDirectoryStackEntry(index);

    /// <summary> Gets the current variable assignments. </summary>
    public IReadOnlyDictionary<BindingName, ShellValue> Variables => _vars.Scalars;

    /// <summary> Gets the exported variable names. </summary>
    public IReadOnlyCollection<BindingName> ExportedVariables => _vars.ExportedNames;

    /// <summary> Gets the readonly variable names. </summary>
    public IReadOnlyCollection<BindingName> ReadonlyVariables => _vars.ReadonlyNames;

    /// <summary>Gets a detached dense view of the indexed array values.</summary>
    /// <exception cref="InvalidOperationException">
    /// A sparse position exceeds the range of the legacy dense view.
    /// </exception>
    public IReadOnlyDictionary<BindingName, List<ShellValue>> IndexedArrays =>
        _vars.CaptureDenseIndexedArrays();

    /// <summary>Gets detached associative arrays with byte-valued keys and values.</summary>
    public IReadOnlyDictionary<BindingName, Dictionary<ShellValue, ShellValue>> AssociativeArrays =>
        _vars.CaptureAssociativeArrays();

    /// <summary>Gets detached nameref mappings, retaining unexpanded target bytes.</summary>
    public IReadOnlyDictionary<BindingName, ShellValue> Namerefs => _vars.Namerefs;

    /// <summary>Gets the live read-only positional parameters.</summary>
    public IReadOnlyList<ShellValue> PositionalParameters => _vars.PositionalParameters;

    /// <summary>Replaces positional parameters without exposing mutable storage.</summary>
    internal void ReplacePositionalParameters(IReadOnlyList<ShellValue> positionalParameters) =>
        _vars.ReplacePositionalParameters(positionalParameters);

    async Task<bool> IFileTester.IsDirectoryAsync(string path)
    {
        CheckCancellation();
        if (!TryReadFileOperand(path, _state.CurrentDirectory, out var raw) || raw is null)
            return false;
        // The candidate owns the pathname while the host resolves it.
        var lookup = new FilePathLookup(raw, _state.CurrentDirectory, FileLinkFollowing.Follow);
        var results = await PathInfosOperation.AsTask(PublishOperation, [lookup], FilePathInfoRequest.KindOnly, GetFileLookupFrame())
            .ConfigureAwait(false);
        CheckCancellation();
        return results[0].Error == null && results[0].Info.Kind == FilePathKind.Directory;
    }

    /// <summary>
    /// Collects the next host operation, or null once evaluation has completed successfully.
    /// </summary>
    /// <remarks>Only one wait may be outstanding. Later calls after normal completion also return null.</remarks>
    /// <param name="cancellationToken">
    /// Cancels this wait. If this call starts the evaluation, the token also controls its lifetime.
    /// </param>
    /// <exception cref="InvalidOperationException">Another evaluation step wait is active.</exception>
    public Task<EvaluationOperation?> GetNextStep(CancellationToken cancellationToken = default) =>
        _nextStepTracker.GetNextStep(cancellationToken, _running == null ? EnsureRunning : null);

    /// <summary>
    /// Waits for the next operation without changing the token that drives evaluation.
    /// </summary>
    internal Task<EvaluationOperation?> WaitForNextStepAsync(CancellationToken cancellationToken) =>
        _nextStepTracker.GetNextStep(cancellationToken);

    /// <summary>
    /// Starts evaluation if needed and returns the running task.
    /// </summary>
    internal Task EnsureRunning(CancellationToken cancellationToken)
    {
        if (_running == null)
        {
            _cancellationToken = cancellationToken;
            _running = EvaluateAsync();
        }

        return _running;
    }

    internal bool HasStarted => _running != null;

    /// <summary>
    /// Gets the evaluation task so the engine can wait for cancellation or failure cleanup state to settle.
    /// </summary>
    internal Task Completion => _running ?? Task.CompletedTask;

    /// <summary>Lets a driving engine consume writes without publishing a request to its own step loop.</summary>
    internal Func<FileDescriptor, ReadOnlyMemory<byte>, ValueTask<DescriptorWriteResult>>? EngineWrite { get; set; }

    private Func<FileDescriptor, ReadOnlyMemory<byte>, ValueTask<DescriptorWriteResult>>? SelectEngineWriter()
    {
        if (_pipelineOperationTarget is { } stage)
            return stage.SelectEngineWriter();
        return _forwardNextStep == null ? EngineWrite : null;
    }

    /// <summary>
    /// Gets descriptors that still require host-side cleanup.
    /// </summary>
    internal IReadOnlyList<FileDescriptor> GetDescriptorsForCleanup() => _pendingDescriptorCleanup.ToArray();

    internal bool TryGetDescriptorForCleanup(out FileDescriptor descriptor) =>
        _pendingDescriptorCleanup.TryPeekFirst(out descriptor);

    internal void ReleaseDescriptorCleanupMemory()
    {
        _pendingDescriptorCleanup.ReleaseStorage();
        _descriptorCloseBuffer.ReleaseStorage();
        _subshellBorrowedDescriptorScopes.Clear();
        _subshellBorrowedDescriptorScopes.TrimExcess();
        _pipeInputs = null;
        _descriptorCleanupMemory?.Capacity.Dispose();
        _descriptorCleanupMemory = null;
    }

    /// <summary>Prepares cleanup metadata before acquiring handles; callers remain serialized across acquisition.</summary>
    internal void PrepareOwnedDescriptors(int additional)
    {
        if (additional == 0)
            return;
        var capacity = GetDescriptorCleanupCapacity();
        _pendingDescriptorCleanup.PrepareAdditional(additional, capacity);
        _descriptorCloseBuffer.PrepareAdditional(checked(_pendingDescriptorCleanup.Count + additional), capacity);
        capacity.Resize(DescriptorCleanupMemoryBytes);
        capacity.TrimExcess();
    }

    private long PipeInputMemoryBytes => EstimatePipeInputMemoryBytes(_pipeInputs?.EnsureCapacity(0) ?? 0);

    private static long EstimatePipeInputMemoryBytes(long capacity) =>
        capacity == 0 ? 0 : checked(128L + 48L * capacity);

    private long DescriptorCleanupMemoryBytes
    {
        get
        {
            var scopeCapacity = _subshellBorrowedDescriptorScopes.EnsureCapacity(0);
            return checked(_pendingDescriptorCleanup.EstimatedMemoryBytes + _descriptorCloseBuffer.EstimatedMemoryBytes
                + PipeInputMemoryBytes + (scopeCapacity == 0 ? 0 : 32L + 8L * scopeCapacity));
        }
    }

    private MemoryCapacity GetDescriptorCleanupCapacity()
    {
        var budget = Memory.Budget;
        if (_descriptorCleanupMemory is { } current && ReferenceEquals(current.Budget, budget))
            return current.Capacity;
        var capacity = new MemoryCapacity(budget, 0);
        try { capacity.Grow(DescriptorCleanupMemoryBytes); }
        catch { capacity.Dispose(); throw; }
        _descriptorCleanupMemory?.Capacity.Dispose();
        _descriptorCleanupMemory = (budget, capacity);
        return capacity;
    }

    /// <summary>Admits registration growth before acquiring a here-input's endpoints.</summary>
    internal void PreparePipeInput()
    {
        var memory = GetDescriptorCleanupCapacity();
        var inputs = _pipeInputs ??= new Dictionary<FileDescriptor, PipeInputWriter>();
        var capacity = inputs.EnsureCapacity(0);
        if (inputs.Count < capacity)
            return;
        var target = (int)Math.Min(int.MaxValue, Math.Max(4L, 2L * capacity));
        memory.Grow(EstimatePipeInputMemoryBytes(2L * target + 1));
        inputs.EnsureCapacity(target);
        memory.Resize(DescriptorCleanupMemoryBytes);
        memory.TrimExcess();
    }

    /// <summary> Records that final host-side cleanup completed for a descriptor. </summary>
    internal void MarkDescriptorCleanupCompleted(FileDescriptor descriptor) =>
        MarkDescriptorClosed(descriptor);

    /// <summary>Transfers unfinished child cleanup to its parent after the child has settled.</summary>
    internal async ValueTask<MemoryBudgetExceededException?> TransferDescriptorCleanupToAsync(Evaluation parent)
    {
        var missing = 0;
        foreach (var descriptor in _pendingDescriptorCleanup)
            if (!parent._pendingDescriptorCleanup.Contains(descriptor))
                missing++;
        try { parent.PrepareOwnedDescriptors(missing); }
        catch (MemoryBudgetExceededException refusal)
        {
            // Refusal fails the enclosing command. The settled child keeps ownership
            // until the parent's ordinary operation path has attempted every close.
            while (TryGetDescriptorForCleanup(out var descriptor))
            {
                try { await parent.CloseOwnedDescriptorAsync(descriptor, this).ConfigureAwait(false); }
                catch { /* Preserve admission refusal after completing cleanup. */ }
            }
            ReleaseDescriptorCleanupMemory();
            return refusal;
        }
        while (TryGetDescriptorForCleanup(out var pending))
        {
            parent._pendingDescriptorCleanup.AddPrepared(pending);
            MarkDescriptorCleanupCompleted(pending);
        }
        ReleaseDescriptorCleanupMemory();
        return null;
    }

    /// <summary>Releases a private or child namespace; caller-owned prepared root state stays retained.</summary>
    internal void ReleaseFunctions()
    {
        if (_callerPipelineStage == null)
            _state.ReleaseFunctions();
    }

    /// <summary>Returns run-owned deferred syntax storage for a caller-prepared tree.</summary>
    internal SourceMemory GetPreparedSubstitutionMemory()
    {
        var root = _preparedSyntaxRoot;
        var owner = Volatile.Read(ref root._preparedSubstitutionMemory);
        if (owner != null)
            return owner;

        var candidate = new SourceMemory(root.Memory.Budget.CreateScope());
        owner = Interlocked.CompareExchange(ref root._preparedSubstitutionMemory, candidate, null);
        if (owner == null)
            return candidate;
        candidate.Release();
        return owner;
    }

    /// <summary>
    /// Runs the evaluation loop to completion and publishes the final null operation.
    /// </summary>
    /// <remarks>
    /// This method is invoked once on the first <see cref="GetNextStep"/> call and
    /// drives evaluation of the parsed script, updating the last exit code on completion.
    /// </remarks>
    private async Task EvaluateAsync()
    {
        try
        {
            if (_callerPipelineStage is { } callerStage)
            {
                await callerStage.RunAsync(this).ConfigureAwait(false);
                _onComplete();
                return;
            }
            var result = EvaluationResult.FromExitCode(0);
            Exception? failure = null;
            OperationError? closeError = null;
            SourceMemory? startupSource = null;
            try
            {
                var scope = new ScopedEvaluation(this, _vars, _initialContext)
                {
                    LoadedSyntaxFunctionDepth = _loadedSyntaxFunctionDepth,
                    LoadedReaderIgnoresErrexit = _loadedReaderIgnoresErrexit,
                    PipelineExitReader = _state.ForkKind == ShellForkKind.PipelineSimpleCommand ? default : _pipelineExitBoundary
                };
                var reader = _inheritedReader;
                var callerSource = reader is { Kind: SourceMemory.ReaderKind.Script } fileReader
                    ? fileReader.Name : (ShellValue?)null;
                _inheritedReader = null;
                var startup = await TryImportInheritedFunctionsAsync(scope).ConfigureAwait(false);
                if (startup.Outcome == FunctionImportOutcome.Rejected)
                    result = EvaluationResult.FromExitCode(2);
                else
                {
                    await ReportStartupShellLevelAsync().ConfigureAwait(false);
                    var parent = scope.Context.SourceMemory;
                    if (reader == null && startup.FallbackReaderName is { } recoveredName)
                        reader = (recoveredName, parent?.Kind ?? SourceMemory.ReaderKind.Script);
                    if (reader is { } origin && scope.Context.DiagnosticName == null)
                    {
                        startupSource = new SourceMemory((parent?.Budget ?? Memory.Budget).CreateScope(), parent, origin.Kind);
                        startupSource.OwnDiagnosticName(origin.Name);
                        scope = scope with { Context = scope.Context.WithSourceMemory(startupSource) };
                    }
                    using var caller = callerSource is { } sourceName
                        ? _vars.EnterCaller(sourceName, 0, CallerFrameKind.File, ShellValue.Empty, Memory) : default;
                    result = await EvaluateParsedScriptAsync(_state.Script, scope, _rootFlowHandling).ConfigureAwait(false);
                    if (_state.ForkKind is ShellForkKind.Subshell or ShellForkKind.ProcessSubstitution)
                        result = CompleteDiscardInChild(result);
                    result = await RunExitTrapAsync(scope, result).ConfigureAwait(false);
                }
            }
            catch (ByteMemoryBuilder.LimitExceededException)
            {
                result = EvaluationResult.FromExitCode(2);
            }
            catch (SyntaxException error)
            {
                // Deferred word parsing reports its diagnostic before unwinding redirections.
                failure = error;
                result = EvaluationResult.FromExitCode(2);
            }
            catch (Exception ex)
            {
                failure = ex;
                throw;
            }
            finally
            {
                try { closeError = await CloseEvaluationDescriptorsAsync(failure != null || result.ExitCode != 0).ConfigureAwait(false); }
                finally
                {
                    _state.PreparationDiagnosticName = default;
                    ReleaseGlobIgnoreDiagnostics();
                    ReleaseReadWorkspace();
                    _state.ReleaseBashCommand();
                    startupSource?.Release();
                    Interlocked.Exchange(ref _preparedSubstitutionMemory, null)?.Release();
                    _state.ReleaseExportedFunctionSelection();
                    _settledPrintfFormatter = null;
                    _settledBuiltinDiagnostics = null;
                    Memory.Finish(_rootFlowHandling == RootFlowHandling.Normalize || _retainCompletedMemory);
                }
            }

            result = await ApplyCloseErrorAsync(result, closeError).ConfigureAwait(false);
            _state.LastExitCode = result.ExitCode;
            _onComplete();
        }
        catch (OperationCanceledException ex)
        {
            _nextStepTracker.SetCanceled(ex.CancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            _nextStepTracker.SetException(ex);
            throw;
        }

        async Task<OperationError?> CloseEvaluationDescriptorsAsync(bool operationFailed)
        {
            var descriptors = CollectRedirectionDescriptorsToClose(excluded: null);
            try { return await CloseDescriptorsAsync(descriptors, operationFailed).ConfigureAwait(false); }
            finally { _state.RetireDescriptorHandles(); }
        }
    }

    /// <summary>
    /// Applies a leading negation to an evaluation result and updates the last exit code.
    /// </summary>
    /// <param name="result">The result to negate when requested.</param>
    /// <param name="negated">Whether the result should be negated.</param>
    /// <returns>The updated evaluation result with the correct exit code and flow.</returns>
    private EvaluationResult ApplyNegation(EvaluationResult result, bool negated)
    {
        if (result.Flow == FlowControlKind.Exit)
            return result;

        // Return unwinds past enclosing negation. Its caller negates the consumed status.
        if (negated && result.Flow != FlowControlKind.Return)
            result = result.WithExitCode(EvaluationRules.ApplyNegation(result.ExitCode, true));
        _state.LastExitCode = result.ExitCode;
        return result;
    }

    /// <summary>
    /// Normalizes flow control that is invalid at the current evaluation depth.
    /// </summary>
    /// <remarks>
    /// When break/continue/return escape their valid scopes, they become exit codes
    /// per requirements so evaluation can continue predictably.
    /// </remarks>
    private EvaluationResult NormalizeUnhandledFlow(EvaluationResult result)
    {
        switch (result.Flow)
        {
            case FlowControlKind.Break:
                var exitCode = result.ExitCode == 0 ? 1 : result.ExitCode;
                return EvaluationResult.FromExitCode(exitCode);
            case FlowControlKind.Continue:
            case FlowControlKind.Return:
                return EvaluationResult.FromExitCode(1);
            default:
                return result;
        }
    }

    /// <summary>
    /// Applies deferred expansion errors and negation before returning.
    /// </summary>
    private EvaluationResult FinalizeResult(EvaluationResult result, bool negated)
    {
        if (_state.FatalExpansion is { } failure)
            return EvaluationResult.Exit(failure.ExitCode);

        if (result.Flow != FlowControlKind.Exit && _state.TryConsumeExpansionError(out var errorExitCode))
        {
            result = result.WithExitCode(errorExitCode);
        }

        return ApplyNegation(result, negated);
    }

    private bool StopsAfterCommandUnit => _state.ForkKind == null && !_state.UsesCommandStringExpansionExit
        && _state.HasOption(ShellOption.OneCommand);

    /// <summary>
    /// Evaluates each command in a parsed script sequentially, honoring flow-control outcomes.
    /// </summary>
    private async Task<EvaluationResult> EvaluateParsedScriptAsync(
        ParsedScript script,
        ScopedEvaluation scope,
        RootFlowHandling rootFlowHandling)
    {
        var exitCode = 0;
        var authoredReader = _state.ForkKind is null or ShellForkKind.CommandSubstitution ? script.Reader : null;
        if (StopsAfterCommandUnit && authoredReader is { EmptyFirstUnitEnd: > 0 } reader)
        {
            await WriteVerboseSourceAsync(reader.Source, 0..reader.EmptyFirstUnitEnd, reader.Spelling).ConfigureAwait(false);
            return EvaluationResult.FromExitCode(0);
        }
        if (MayNeedQuoteModeReread)
        {
            if (CaptureUsesRenderedReader && authoredReader == null)
            {
                var owner = CreateRenderedReaderOwner(scope);
                try
                {
                    using var rendered = new RenderedCaptureInput(owner.Budget, RenderedCaptureInput.Tracking.None);
                    rendered.Render(script, CancellationToken);
                    return await EvaluateRenderedReaderAsync(rendered, owner, 0, scope).ConfigureAwait(false);
                }
                finally { owner.Release(); }
            }
            if (authoredReader != null && AuthoredReaderMayNeedQuoteReread(authoredReader, authoredReader.Content.Start.Value))
                return await RereadAuthoredReaderAsync(authoredReader, authoredReader.Content.Start.Value, scope)
                    .ConfigureAwait(false);
        }
        if (_state.CommandLaunchEnvironment != EvaluationState.LaunchEnvironment.Pipeline && script.Commands is [var unit]
            && (CaptureUsesRenderedReader || script.FinalUnitReachesInputEnd
                && (_state.UsesCommandStringExpansionExit || _state.ForkKind == ShellForkKind.CommandSubstitution)))
        {
            if (unit is ListCommand list && (list.StartsCommandUnit || list.StartsReaderUnit))
                unit = list.Right;
            scope = scope with { TerminalLaunch = SelectTerminalLaunch(unit, allowDirectRedirections: false) };
        }
        foreach (var command in script.Commands)
        {
            CheckCancellation();
            if (command is not ScriptCommand && ReadsNumberedCommandUnits && !_state.NoExecEnabled)
                _state.CommandNumber++;
            var result = await EvaluateCommandAsync(command, scope, negated: false, deferExpressionStatus: false, authoredReader,
                readerUnit: command is ListCommand ? -1 : 0,
                renderedReader: CaptureUsesRenderedReader && authoredReader == null && command is ListCommand
                    && (script.ExtendedQuotesDisabled || script.RenderedLineBreaks != 0) ? script : null)
                .ConfigureAwait(false);
            var completedUnit = result.Flow == FlowControlKind.None;

            if (result.DiscardsCommandUnit && rootFlowHandling == RootFlowHandling.Normalize)
                result = await RecoverDiscardedCommandUnitAsync(scope, result, scope.InNestedCommandUnits).ConfigureAwait(false);
            else if (result.Flow == FlowControlKind.Exit)
            {
                var recoveryStatus = RecoverableCommandSubstitutionStatus ?? RecoverableRootExpansionStatus;
                if (recoveryStatus is not { } status)
                    return result;
                result = await RecoverExpansionFailureAsync(status, scope, loadedReader: false).ConfigureAwait(false);
            }

            if (result.Flow != FlowControlKind.None)
            {
                if (rootFlowHandling == RootFlowHandling.Preserve)
                    return result;

                result = NormalizeUnhandledFlow(result);
                _state.LastExitCode = result.ExitCode;
            }

            exitCode = result.ExitCode;
            if (completedUnit && StopsAfterCommandUnit)
                break;
        }

        if (authoredReader != null && script.Commands is not [ListCommand]
            && (script.Commands.Count == 0 || !StopsAfterCommandUnit))
            await WriteVerboseSourceAsync(authoredReader.Source, authoredReader.TrailingInput,
                authoredReader.Spelling).ConfigureAwait(false);
        return EvaluationResult.FromExitCode(exitCode);
    }


    /// <summary>
    /// Evaluates a group command without creating a subshell.
    /// </summary>
    private async Task<EvaluationResult> EvaluateGroupAsync(
        GroupCommand groupCommand,
        ScopedEvaluation scope,
        bool negated)
    {
        var result = await EvaluateCommandAsync(groupCommand.Body, scope, negated: false).ConfigureAwait(false);
        return ApplyNegation(result, negated);
    }

    /// <summary>
    /// Evaluates a redirected command by applying redirections for the duration of the inner command.
    /// </summary>
    private async Task<EvaluationResult> EvaluateRedirectedCommandAsync(
        RedirectedCommand redirectedCommand,
        ScopedEvaluation scope,
        bool negated)
    {
        if (redirectedCommand.Body is SubshellCommand subshell)
            return await EvaluateSubshellAsync(subshell, scope, negated, redirectedCommand.Redirections).ConfigureAwait(false);
        var stageEntry = IsPipelineStageCommand(redirectedCommand);
        // A direct pipeline stage exposes the body's status to EXIT before retiring its redirections.
        var deferExpressionStatus = !stageEntry && redirectedCommand.Body is ArithmeticCommand or ConditionalCommand;
        var redirectionScope = await OpenRedirectionScopeAsync(redirectedCommand.Redirections, HereDocumentRedirectionScope(scope),
            RedirectionPersistence.AllocationsAndMoves, RedirectionLifetime.Command, RedirectionOrigin.Command,
            reportMoveRestorationFailure: !stageEntry)
            .ConfigureAwait(false);
        Exception? scopeFailure = null;
        var result = EvaluationResult.FromExitCode(0);
        OperationError? closeError = null;
        var redirectionFailed = false;
        try
        {
            redirectionFailed = _state.TryConsumeExpansionError(out var redirectionExitCode, out var errorKind);
            if (redirectionFailed)
            {
                result = await CompleteRedirectionFailureAsync(redirectionExitCode, errorKind, scope, redirectionScope,
                    isolated: false, fromSimpleCommand: false).ConfigureAwait(false);
            }
            else
            {
                if (stageEntry)
                    scope = scope with { PipelineExitReader = scope.PipelineExitReader with { RedirectionDepth = _state.RedirectionDepth } };
                if (deferExpressionStatus)
                    PreparePipelineStatusStorage(1);
                result = await EvaluateCommandAsync(redirectedCommand.Body, scope, negated: false, deferExpressionStatus,
                    authoredReader: null, readerUnit: -1, renderedReader: null).ConfigureAwait(false);
                if (stageEntry && result.Flow is FlowControlKind.None or FlowControlKind.Return)
                    result = await RunExitTrapAsync(scope, result).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            scopeFailure = ex;
            throw;
        }
        finally
        {
            closeError = await redirectionScope.CloseAsync(scopeFailure != null || result.ExitCode != 0).ConfigureAwait(false);
        }
        result = await ApplyCloseErrorAsync(result, closeError).ConfigureAwait(false);
        result = ApplyNegation(result, negated && !redirectionFailed);
        if (result.PendingExpressionStatus)
        {
            scope.Variables.SetPipelineStatus(result.ExitCode, scope.Context, _cancellationToken);
            result = result with { PendingExpressionStatus = false };
        }
        return result;

        ScopedEvaluation HereDocumentRedirectionScope(ScopedEvaluation commandScope)
        {
            var coordinates = commandScope.Context.Coordinates;
            if (coordinates.CompoundHereDocumentLine == 0
                || redirectedCommand.Body is not (ArithmeticCommand or ConditionalCommand)
                || coordinates.Locations?.TryGet(redirectedCommand.Body, out var location) != true)
                return commandScope;
            return commandScope with
            {
                Context = commandScope.Context.WithCoordinates(coordinates with
                {
                    HereDocumentWarningLine = coordinates.Offset + location.EndLine
                })
            };
        }
    }

    private ValueTask<EvaluationResult> CompleteHereDocumentParameterFailureAsync(int status, ScopedEvaluation scope)
    {
        _state.LastExitCode = status;
        PublishExpansionPipelineStatus(1, scope);
        if (ReaderErrexitEnabled(scope))
            return RunExitTrapAsync(scope, EvaluationResult.Exit(status), ExitTrapKind.Expansion);
        var result = _state.FatalExpansion is { } fatal
            ? EvaluationResult.Exit(fatal.ExitCode)
            : EvaluationResult.DiscardHereDocumentUnit(1, rejectedCommandLine: 0, resetsReaderStatus: false);
        return ValueTask.FromResult(result);
    }

    private ValueTask<EvaluationResult> CompleteRedirectionFailureAsync(
        int status, ExpansionErrorKind kind, ScopedEvaluation scope, RedirectionScope redirections,
        bool isolated, bool fromSimpleCommand)
    {
        if (kind == ExpansionErrorKind.HereDocumentParameter && (!isolated || _state.FatalExpansion.HasValue))
            return CompleteHereDocumentParameterFailureAsync(status, scope);
        if (IsHereDocumentSyntaxFailure(kind) && _state.FatalExpansion == null)
            return CompleteHereDocumentSyntaxFailureAsync(kind, scope, redirections, isolated, fromSimpleCommand);
        if (_state.FatalExpansion is { Kind: ExpansionFailureKind.ArrayRead } failure)
            return RunExitTrapAsync(scope, EvaluationResult.Exit(failure.ExitCode), ExitTrapKind.Expansion);
        return ValueTask.FromResult(FinalizeResult(EvaluationResult.FromExitCode(status), negated: false));
    }

    private static bool IsHereDocumentSyntaxFailure(ExpansionErrorKind kind) => kind is
        ExpansionErrorKind.HereDocumentSyntax or ExpansionErrorKind.HereDocumentReaderSyntax or ExpansionErrorKind.HereDocumentNestedSyntax
        or ExpansionErrorKind.HereDocumentArithmeticHeader or ExpansionErrorKind.HereDocumentWordSyntax or ExpansionErrorKind.HereDocumentMissingBrace;

    private async ValueTask<EvaluationResult> CompleteHereDocumentSyntaxFailureAsync(
        ExpansionErrorKind kind, ScopedEvaluation scope, RedirectionScope? redirections,
        bool isolated, bool fromSimpleCommand)
    {
        var previous = _state.LastExitCode.GetValueOrDefault();
        var wordSyntax = kind is ExpansionErrorKind.HereDocumentWordSyntax or ExpansionErrorKind.HereDocumentMissingBrace;
        var recoveryStatus = wordSyntax || previous == 0 ? 1 : previous;
        var errexit = ReaderErrexitEnabled(scope);
        var nested = kind == ExpansionErrorKind.HereDocumentNestedSyntax;
        var syntaxStatus = wordSyntax ? 1 : 2;
        // An isolated redirection returns to the enclosing list, which owns status publication.
        if (isolated)
            return ApplyNegation(EvaluationResult.FromExitCode(errexit || nested ? syntaxStatus : recoveryStatus), negated: false);
        if (errexit)
        {
            if (kind == ExpansionErrorKind.HereDocumentWordSyntax)
                PublishExpansionPipelineStatus(1, scope);
            return await RunExitTrapAsync(scope, EvaluationResult.Exit(syntaxStatus), ExitTrapKind.Expansion).ConfigureAwait(false);
        }

        // Publish in the reached child bindings before the reader or EXIT action unwinds.
        var fork = _state.ForkKind;
        if (fork != null && (scope.InNestedCommandUnits || wordSyntax
            || fork == ShellForkKind.CommandSubstitution && kind == ExpansionErrorKind.HereDocumentArithmeticHeader))
        {
            PublishExpansionPipelineStatus(1, scope);
            _state.LastExitCode = 1;
        }
        if (fork != null && (scope.InNestedCommandUnits || fork == ShellForkKind.CommandSubstitution))
            return await PreserveReachedBindingsAsync(EvaluationResult.Exit(1)).ConfigureAwait(false);
        if (nested)
        {
            if (scope.InNestedCommandUnits)
            {
                PublishExpansionPipelineStatus(BuiltinSyntaxErrorStatus, scope);
                SetFatalExpansionError(new ExpansionFailure(ExpansionFailureKind.ReaderSyntax, 1));
                return EvaluationResult.Exit(1);
            }
            PublishExpansionPipelineStatus(2, scope);
            return await RunExitTrapAsync(scope, EvaluationResult.Exit(2), ExitTrapKind.Expansion).ConfigureAwait(false);
        }

        // A reader recovery can leave an empty binding before any foreground status is published.
        if (kind is ExpansionErrorKind.HereDocumentReaderSyntax or ExpansionErrorKind.HereDocumentArithmeticHeader
            && fork == null
            && scope.Variables.TryKeepEmptyRecoveryPipelineStatus(Memory))
            _state.LastExitCode = recoveryStatus;
        // A function body keeps its own definition coordinates. Only the active
        // reader's simple commands can rebase the remaining input of that reader.
        var coordinates = scope.Context.Coordinates;
        var commandLine = fromSimpleCommand && coordinates.FunctionBodyLine == 0 ? coordinates.Line : 0;
        return await PreserveReachedBindingsAsync(EvaluationResult.DiscardHereDocumentUnit(recoveryStatus, commandLine, wordSyntax))
            .ConfigureAwait(false);

        async ValueTask<EvaluationResult> PreserveReachedBindingsAsync(EvaluationResult result)
        {
            // A rejected word unwinds the setup. Capture grammar failures keep reached mappings.
            if (!wordSyntax && redirections is { HasRestorableMappings: true })
                await redirections.PreserveAsync(operationFailed: true).ConfigureAwait(false);
            return result;
        }
    }

    /// <summary>
    /// Evaluates a subshell command and returns its exit code to the caller.
    /// </summary>
    private async Task<EvaluationResult> EvaluateSubshellAsync(
        SubshellCommand subshellCommand,
        ScopedEvaluation scope,
        bool negated,
        IReadOnlyList<Redirection>? redirections)
    {
        PreparePipelineStatusStorage(1);
        var parentState = _state;
        var parentVars = _vars;
        var available = CollectDescriptorsAvailable();
        var borrowedDescriptors = available.TakeIndex();
        var scopeCapacity = _subshellBorrowedDescriptorScopes.EnsureCapacity(0);
        if (_subshellBorrowedDescriptorScopes.Count == scopeCapacity)
        {
            var target = (int)Math.Min(int.MaxValue, Math.Max(4L, 2L * scopeCapacity));
            var memory = GetDescriptorCleanupCapacity();
            memory.Grow(checked(32L + 8L * target));
            _subshellBorrowedDescriptorScopes.EnsureCapacity(target);
            memory.Resize(DescriptorCleanupMemoryBytes);
            memory.TrimExcess();
        }
        var (childVars, childContext) = scope.ForkBindings(parentState);
        childVars.EnterSubshell();
        var coordinates = childContext.Coordinates;
        if (coordinates.Locations?.TryGet(subshellCommand, out var location) == true)
        {
            var closingLine = coordinates.Offset + location.EndLine;
            childContext = childContext.WithCoordinates(coordinates with
            {
                CompoundOpenLine = closingLine,
                UnitReadLine = closingLine,
                EnclosingExecutionLine = null
            });
        }
        var exitBoundary = SubshellExitBoundary(scope);
        var inheritedExitBindings = exitBoundary.KeepsReachedBindings ? null
            : parentState.CaptureInheritedExitBindings(scope.PipelineExitReader.RedirectionDepth, Memory);
        var childState = parentState.CloneForSubshell(Memory, inheritedExitBindings);
        childState.SetShellMemory(Memory);
        childVars.RebindShellState(childState);
        var result = EvaluationResult.FromExitCode(0);
        OperationError? closeError = null;
        var failedOpening = false;

        var savedDescriptorBytes = parentState.RetainedDescriptorMemoryBytes;
        var savedShellStateBytes = parentState.RetainedShellStorageBytes;
        _savedDescriptorMemoryBytes = checked(_savedDescriptorMemoryBytes + savedDescriptorBytes);
        _savedShellStateBytes = checked(_savedShellStateBytes + savedShellStateBytes);
        _state = childState;
        _vars = childVars;
        _subshellBorrowedDescriptorScopes.Push(borrowedDescriptors);
        Exception? failure = null;
        try
        {
            var childScope = scope with
            {
                Variables = childVars,
                Context = childContext.WithLoopDepth(0),
                ErrexitRedirections = null,
                Timing = null,
                ReaderEntryTiming = null,
                InNestedCommandUnits = false,
                InnerReaderRedirectionDepth = null,
                CaptureReader = null,
                InDirectPipelineReader = false,
                TerminalLaunch = ReferenceEquals(scope.Timing?.Subshell, subshellCommand)
                    ? null : SelectTerminalLaunch(subshellCommand.Body, allowDirectRedirections: true)
            };
            if (redirections != null)
            {
                // The child owns this frame through EXIT and descriptor cleanup below.
                _ = await OpenRedirectionScopeAsync(redirections, childScope,
                    RedirectionPersistence.Allocations, RedirectionLifetime.Command, RedirectionOrigin.Command,
                    reportMoveRestorationFailure: false)
                    .ConfigureAwait(false);
                if (_state.TryConsumeExpansionError(out var redirectionExitCode, out var errorKind))
                {
                    if (IsHereDocumentSyntaxFailure(errorKind))
                        result = await CompleteHereDocumentSyntaxFailureAsync(errorKind, childScope, redirections: null,
                            isolated: false, fromSimpleCommand: false).ConfigureAwait(false);
                    else
                    {
                        failedOpening = _state.FatalExpansion == null;
                        result = EvaluationResult.FromExitCode(redirectionExitCode);
                    }
                }
            }

            if (result.ExitCode == 0)
            {
                childScope = childScope with { PipelineExitReader = exitBoundary with { RedirectionDepth = _state.RedirectionDepth } };
                result = await EvaluateCommandAsync(subshellCommand.Body, childScope, negated: false)
                    .ConfigureAwait(false);
                result = CompleteDiscardInChild(result);
                result = await RunExitTrapAsync(childScope, result).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            var descriptorsToClose = CollectRedirectionDescriptorsToClose(borrowedDescriptors);

            try
            {
                closeError = await CloseDescriptorsAsync(descriptorsToClose,
                    operationFailed: failure != null || result.ExitCode != 0).ConfigureAwait(false);
            }
            finally
            {
                childState.ReleaseBashCommand();
                childState.ReleaseFunctions();
                _state = parentState;
                _savedDescriptorMemoryBytes -= savedDescriptorBytes;
                _savedShellStateBytes -= savedShellStateBytes;
                _vars = parentVars;
                _ = _subshellBorrowedDescriptorScopes.Pop();
            }
        }

        result = await ApplyCloseErrorAsync(result, closeError).ConfigureAwait(false);
        result = EvaluationResult.FromExitCode(result.ExitCode);

        // A child with a failed redirection inverts its wait status before the parent inverts it again.
        var waitStatus = negated && failedOpening ? 0 : result.ExitCode;
        scope.Variables.SetPipelineStatus(waitStatus, scope.Context, _cancellationToken);
        return ApplyNegation(result, negated && !failedOpening);
    }


    private static readonly Redirection[] PipeStandardErrorRedirections =
    [
        new(RedirectionKind.DuplicateOutput, 2, new Word([WordPart.FromText(WordPartKind.Unquoted, "1")]),
            string.Empty, hereDocumentDelimiter: null)
    ];

    /// <summary>Borrows a stage's parsed redirections and exposes the implicit alias after them.</summary>
    private sealed class PipelineStderrRedirections(IReadOnlyList<Redirection> explicitRedirections) : IReadOnlyList<Redirection>
    {
        public int Count => checked(explicitRedirections.Count + 1);

        public Redirection this[int index] => index == explicitRedirections.Count
            ? PipeStandardErrorRedirections[0] : explicitRedirections[index];

        public IEnumerator<Redirection> GetEnumerator()
        {
            for (var index = 0; index < explicitRedirections.Count; index++)
                yield return explicitRedirections[index];
            yield return PipeStandardErrorRedirections[0];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private bool IsPipelineStageCommand(ICommand command) =>
        _pipelineStageSource != null && _state.Script.Commands is [var stage] && ReferenceEquals(stage, command);

    private PipelineExitBoundary SubshellExitBoundary(ScopedEvaluation scope) =>
        new(0, FunctionDepth: null, Source: null)
        {
            KeepsReachedBindings = scope.InNestedCommandUnits || scope.PipelineExitReader.KeepsReachedBindings
                || _state.ForkKind == ShellForkKind.CommandSubstitution
        };

    /// <summary>
    /// Evaluates a pipeline by preparing pipe descriptors, running commands, and collecting exit codes.
    /// </summary>
    private async Task<EvaluationResult> EvaluatePipelineAsync(
        PipelineCommand pipelineCommand,
        ScopedEvaluation scope,
        bool negated)
    {
        CheckCancellation();
        // Only the left spine belongs to this pipeline. A compound right operand stays one stage.
        ICommand first = pipelineCommand;
        var stageCount = 1;
        while (first is PipelineCommand link)
        {
            CheckCancellation();
            stageCount = checked(stageCount + 1);
            first = link.Left;
        }
        // Admit link scratch and the parent storage needed through dispatch, status publication and cleanup.
        var pipeCount = stageCount - 1;
        var linkBytes = MemoryCapacity.ArrayBackingBytes<PipelineCommand>(pipeCount);
        Memory.Charge(linkBytes);
        var statusBytes = PreparePipelineStatusStorage(stageCount);
        var dispatchBytes = checked(192L + 128L * stageCount);
        Memory.Charge(dispatchBytes);
        var workspace = Memory.Workspace;
        var pipes = new List<PipeDescriptors>(pipeCount);
        List<PipelineEvaluationStage>? stages = null;
        using var pipelineMemory = Memory.Budget.CreateScope();
        var runsLastStageInCaller = _state.HasOption(ShellOption.LastPipe);
        if (runsLastStageInCaller)
            PrepareOwnedDescriptors(1);
        CallerPipelineStage? callerStage = null;
        SourceMemory? priorCommandSource = null;
        var ownershipTransferred = false;
        try
        {
            for (var index = 0; index < pipeCount; index++)
            {
                var creation = await ExecuteCreatePipeAsync().ConfigureAwait(false);
                if (creation.Descriptors is not { } pipe)
                {
                    // The undispatched stages and status array have no users. The pipe list still owns cleanup.
                    var unusedBytes = linkBytes + statusBytes + dispatchBytes
                        - MemoryCapacity.ArrayBackingBytes<PipeDescriptors>(pipeCount);
                    workspace.Resize(workspace.Bytes - unusedBytes);
                    workspace.ReleaseUnusedCapacityOnPublication();
                    await ReportOperationErrorAsync(creation.Error.GetValueOrDefault()).ConfigureAwait(false);
                    var exitCode = EvaluationRules.ApplyNegation(1, pipelineCommand.Negated ^ negated);
                    return FinalizeResult(EvaluationResult.FromExitCode(exitCode), negated: false);
                }
                pipes.Add(pipe);
                CheckCancellation();
            }

            var links = new PipelineCommand[pipeCount];
            var position = links.Length;
            for (ICommand remaining = pipelineCommand; remaining is PipelineCommand link; remaining = link.Left)
            {
                CheckCancellation();
                links[--position] = link;
            }
            stages = new List<PipelineEvaluationStage>(stageCount);

            // All stages borrow the same parent handles. Collect them before a stage retains
            // namespace owners so refusal cannot strand a partially constructed stage.
            var borrowedDescriptors = CollectDescriptorsAvailableToNestedEvaluation();
            var bindings = CaptureDescriptorBindings();
            var exitReader = scope.PipelineExitReader;
            var exitRedirections = !_state.ErrexitEnabled && !exitReader.KeepsReachedBindings
                && _state.Traps?.HasPendingExitAction == true
                    ? _state.CapturePipelineExitRedirections(exitReader.RedirectionDepth,
                        useInherited: !scope.InNestedCommandUnits, Memory) : null;
            var subshellExitBoundary = SubshellExitBoundary(scope);
            RedirectionState.InheritedExitBindings? inheritedExitBindings = null;
            var capturedInheritedExitBindings = false;
            if (first is not SimpleCommand { IsEmpty: false })
                priorCommandSource = _state.RetainPipelineCommandSource(Memory);
            for (var index = 0; index < stageCount; index++)
            {
                var stdIn = index > 0 ? new DescriptorBinding(pipes[index - 1].Read)
                    : bindings.ResolveBinding(LogicalDescriptor.StdIn);
                var stdOut = index < links.Length ? new DescriptorBinding(pipes[index].Write, IsWriteOnly: true)
                    : bindings.ResolveBinding(LogicalDescriptor.StdOut);
                var sourceCommand = index == 0 ? first : links[index - 1].Right;
                // A simple pipeline stage inherits the export prepared before it forks.
                if (sourceCommand is SimpleCommand)
                    scope.Variables.StageBashCommandExport().Publish();
                if (sourceCommand is SimpleCommand { IsEmpty: false })
                    _state.SelectBashCommand(sourceCommand, scope.Context.SourceMemory);
                var command = index < links.Length && links[index].Operator == PipelineOperator.PipeAndError
                    ? AppendPipeStandardError(sourceCommand) : sourceCommand;
                var descriptors = new EvaluationDescriptorSetup(
                    bindings.WithStandardStreams(stdIn, stdOut, bindings.ResolveBinding(LogicalDescriptor.StdErr)), borrowedDescriptors);
                if (runsLastStageInCaller && index == links.Length)
                {
                    callerStage = new CallerPipelineStage(this, command, scope, stdIn);
                    var relay = new Evaluation(
                        _state, scope.Variables, descriptors, Options with { CurrentDirectory = _state.CurrentDirectory },
                        scope.Context, RootFlowHandling.Preserve, publishNextStep: null, onComplete: null,
                        pipelineMemory, _preparedSyntaxRoot, callerStage);
                    // Caller aliases can keep the pipe reader after the stage finishes.
                    _pendingDescriptorCleanup.AddPrepared(stdIn.Handle);
                    stages.Add(new PipelineEvaluationStage(relay, []));
                    continue;
                }
                if (sourceCommand is SimpleCommand)
                {
                    var coordinates = scope.Context.Coordinates;
                    var line = coordinates.Locations?.TryGet(sourceCommand, out var location) == true
                        ? coordinates.Offset + location.CommandLine : coordinates.Line;
                    scope.Variables.RefreshExportedLineNumber(line);
                }
                var script = new ParsedScript([command]);
                var forkKind = command is SimpleCommand ? ShellForkKind.PipelineSimpleCommand : ShellForkKind.Subshell;
                if (forkKind == ShellForkKind.Subshell && !subshellExitBoundary.KeepsReachedBindings && !capturedInheritedExitBindings)
                {
                    inheritedExitBindings = _state.CaptureInheritedExitBindings(exitReader.RedirectionDepth, Memory);
                    capturedInheritedExitBindings = true;
                }
                var (stageVars, stageContext) = scope.ForkBindings(_state);
                // A parenthesized stage enters its own level. Simple stages expand
                // their argument fields and prefix right-hand sides first.
                if (forkKind != ShellForkKind.PipelineSimpleCommand
                    && command is not (SubshellCommand or RedirectedCommand { Body: SubshellCommand }))
                    stageVars.EnterSubshell();
                var stageState = _state.CloneForNestedEvaluation(script, descriptors, forkKind, Memory,
                    forkKind == ShellForkKind.Subshell ? inheritedExitBindings : null);
                var stage = new Evaluation(
                    stageState,
                    stageVars,
                    descriptors,
                    Options with { CurrentDirectory = stageState.CurrentDirectory },
                    forkKind == ShellForkKind.Subshell ? stageContext.WithLoopDepth(0) : stageContext,
                    RootFlowHandling.Preserve,
                    publishNextStep: null,
                    onComplete: null,
                    pipelineMemory,
                    _preparedSyntaxRoot,
                    callerPipelineStage: null);
                FileDescriptor[] descriptorsToClose = index switch
                {
                    0 => [stdOut.Handle],
                    _ when index == links.Length => [stdIn.Handle],
                    _ => [stdIn.Handle, stdOut.Handle]
                };

                stage._retainCompletedMemory = true;
                stage._pipelineStageSource = sourceCommand;
                stage._loadedSyntaxFunctionDepth = scope.LoadedSyntaxFunctionDepth;
                stage._loadedReaderIgnoresErrexit = scope.LoadedReaderIgnoresErrexit;
                if (forkKind == ShellForkKind.PipelineSimpleCommand)
                {
                    stage._pipelineExitBoundary = exitReader;
                    stage._pipelineExitRedirections = exitRedirections;
                }
                else
                    stage._pipelineExitBoundary = subshellExitBoundary;
                stage._pipelineUsesLoadedUnitStatus = forkKind == ShellForkKind.PipelineSimpleCommand
                    && (scope.InNestedCommandUnits || _state.ForkKind == ShellForkKind.CommandSubstitution
                        || PipelineInheritsLoadedUnitStatus);
                stages.Add(new PipelineEvaluationStage(stage, descriptorsToClose));
            }

            // The stages hold their commands and endpoints. The parent keeps the pipe list for failed publication.
            links = [];
            workspace.Resize(workspace.Bytes - linkBytes);
            workspace.ReleaseUnusedCapacityOnPublication();
            var pipelineTask = RunPipelineEvaluations.AsTask(PublishOperation, stages);
            ownershipTransferred = true;
            Exception? pipelineFailure = null;
            try
            {
                // The host propagates cancellation to the stages. Await their cleanup before taking ownership.
                var results = await pipelineTask.ConfigureAwait(false);
                if (callerStage?.Result is { Flow: FlowControlKind.Return or FlowControlKind.Exit } departing)
                    return departing;
                scope.Variables.SetPipelineStatuses(results, scope.Context, _cancellationToken);
                var exitCode = ComputePipelineExitCode(results);
                var pipelineNegated = pipelineCommand.Negated ^ negated;
                var status = EvaluationRules.ApplyNegation(exitCode, pipelineNegated);
                var result = callerStage?.Result is { Flow: FlowControlKind.Break or FlowControlKind.Continue } loopTransfer
                    ? loopTransfer.WithExitCode(status) : EvaluationResult.FromExitCode(status);
                return FinalizeResult(result, negated: false);
            }
            catch (Exception error)
            {
                pipelineFailure = error;
                throw;
            }
            finally
            {
                if (callerStage is { Started: false })
                    await CloseOwnedDescriptorAsync(pipes[^1].Read, operationFailed: pipelineFailure != null).ConfigureAwait(false);
                MemoryBudgetExceededException? transferRefusal = null;
                foreach (var stage in stages)
                {
                    var refusal = await stage.Evaluation.TransferDescriptorCleanupToAsync(this).ConfigureAwait(false);
                    transferRefusal ??= refusal;
                }
                if (pipelineFailure == null && transferRefusal != null)
                    ExceptionDispatchInfo.Capture(transferRefusal).Throw();
            }
        }
        finally
        {
            try
            {
                if (!ownershipTransferred)
                    await CloseCreatedPipesPreservingFailureAsync().ConfigureAwait(false);
            }
            finally
            {
                priorCommandSource?.Release();
                if (stages != null)
                    foreach (var stage in stages)
                        stage.Evaluation.ReleaseFunctions();
            }
        }

        ICommand AppendPipeStandardError(ICommand command)
        {
            // 2>&1 runs after the stage's explicit redirections. Keep the resulting
            // alias in that redirection frame so inner commands can override it.
            Memory.Charge(96);
            return command switch
            {
                SimpleCommand simple => simple with { Redirections = Append(simple.Redirections) },
                RedirectedCommand redirected => redirected with { Redirections = Append(redirected.Redirections) },
                _ => new RedirectedCommand(command, PipeStandardErrorRedirections)
            };

            IReadOnlyList<Redirection> Append(IReadOnlyList<Redirection> redirections)
            {
                if (redirections.Count == 0)
                    return PipeStandardErrorRedirections;
                Memory.Charge(32);
                return new PipelineStderrRedirections(redirections);
            }
        }

        async Task CloseCreatedPipesPreservingFailureAsync()
        {
            for (var index = pipes.Count - 1; index >= 0; index--)
            {
                await TryCloseAsync(pipes[index].Write).ConfigureAwait(false);
                await TryCloseAsync(pipes[index].Read).ConfigureAwait(false);
            }

            async Task TryCloseAsync(FileDescriptor descriptor)
            {
                try
                {
                    await CloseOwnedDescriptorAsync(descriptor).ConfigureAwait(false);
                }
                catch
                {
                    // Preserve the setup failure while still attempting every owned endpoint.
                }
            }
        }

        static int ComputePipelineExitCode(IReadOnlyList<int> results)
        {
            for (var index = results.Count - 1; index >= 0; index--)
            {
                if (results[index] != 0)
                    return results[index];
            }

            return 0;
        }
    }

    private readonly record struct ReachedSimpleCommand(
        SimpleCommand Syntax, bool PipelineStage, bool TerminalLaunch, bool PublishesStatus);

    private readonly record struct SimpleCommandPreparation(
        ReachedSimpleCommand Reached,
        IReadOnlyList<AssignmentWord> Assignments,
        IReadOnlyList<Word> Words,
        bool DefersCaptureExportRefresh,
        PreparedDeclaration? Declaration = null);

    /// <summary>
    /// Evaluates a simple command, including assignments, builtins, functions, and external invocations.
    /// </summary>
    private ValueTask<EvaluationResult> EvaluateSimpleCommandAsync(SimpleCommand command, in ScopedEvaluation scope)
    {
        var reached = new ReachedSimpleCommand(command, IsPipelineStageCommand(command),
            ReferenceEquals(scope.TerminalLaunch, command) && _state.Traps?.PreventsTerminalReplacement != true,
            !command.IsEmpty || command.IsBarePipelinePrefix);
        if (reached.PublishesStatus)
            PreparePipelineStatusStorage(1);
        _state.LastCommandSubstitutionExitCode = null;
        if (command.Words.Count == 0 && !Tracing && !_state.HasOption(ShellOption.Keyword))
        {
            return _state.HasPendingExpansionError
                ? RejectSimpleCommandAsync(scope, reached.PublishesStatus)
                : EvaluateAssignmentCommandAsync(command, scope, command.Assignments, reached.PipelineStage,
                    reached.PublishesStatus, defersCaptureExportRefresh: false);
        }
        if (command is { Words: PreparedSimpleCommandWords { Count: > 0 } words, Assignments.Count: 0,
                DeclarationAssignments.Count: 0, Redirections.Count: 0 }
            && words[0].PreparedBuiltin is { } builtin
            && (words.Count == 1 && builtin.Kind is BuiltinKind.Colon or BuiltinKind.True or BuiltinKind.False or BuiltinKind.Shift
                || words.HasLiteralPositionalArguments || words.LiteralLastArgument.HasValue
                || builtin.Kind == BuiltinKind.Printf && !words.PrintfOperands.IsEmpty)
            && !reached.PipelineStage && scope.Context.CaptureEnvironment == null
            && !Tracing && !_state.HasOption(ShellOption.Keyword) && scope.CanExpand
            && !_state.MightShadowBuiltin(builtin.Kind))
        {
            CheckCancellation();
            if (builtin.Kind == BuiltinKind.Printf)
            {
                if (words.LiteralPrintfOutput is { } output)
                    return EvaluatePreparedBuiltinAsync(builtin, [], output, scope, reached.PublishesStatus, output.Bytes);
                if (!words.PrintfOperands.IsEmpty
                    && TryReadPreparedPrintfArguments(words.PrintfOperands.Span, scope.Variables, out var arguments))
                    return EvaluatePreparedBuiltinAsync(builtin, arguments, arguments[^1], scope, reached.PublishesStatus);
            }
            else
            {
                var operands = words.LiteralPositionalArguments ?? (words.HasLiteralPositionalArguments
                    ? PrepareLiteralPositionalArguments(words, builtin.NameValue) : builtin.NameOnlyOperands);
                return EvaluatePreparedBuiltinAsync(builtin, operands, words.LiteralLastArgument ?? operands[^1], scope,
                    reached.PublishesStatus);
            }
        }
        var syntax = WordExpansion.CheckWordSyntaxAsync(command.Words, scope);
        return syntax.IsCompletedSuccessfully
            ? ContinueSimpleCommandAsync(reached, scope, syntax.Result)
            : AwaitSimpleCommandSyntaxAsync(syntax, reached, scope);
    }

    [InlineArray(PreparedSimpleCommandWords.InlinePrintfArgumentCapacity)]
    private struct PreparedPrintfArguments
    {
        private ShellValue _value;
    }

    private bool TryReadPreparedPrintfArguments(ReadOnlySpan<PreparedSimpleCommandWords.PreparedPrintfOperand> operands, Variables variables,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ShellValue[]? arguments)
    {
        PreparedPrintfArguments values = default;
        for (var index = 0; index < operands.Length; index++)
        {
            CheckCancellation();
            var operand = operands[index];
            if (!operand.IsVariable)
                values[index] = operand.Spelling;
            else if (!variables.TryReadPlainScalar(operand.VariableName ?? operand.Spelling.ToUtf8String(), out values[index]))
            {
                arguments = null;
                return false;
            }
        }

        // All reads above are effect-free. Let normal expansion handle aliases and projected values.
        Memory.Charge(MemoryCapacity.ArrayBackingBytes<ShellValue>(operands.Length));
        arguments = new ShellValue[operands.Length];
        for (var index = 0; index < arguments.Length; index++)
            arguments[index] = operands[index].IsVariable ? RetainOperandValue(values[index], out _) : values[index];
        return true;
    }

    private ShellValue[] PrepareLiteralPositionalArguments(PreparedSimpleCommandWords words, ShellValue name)
    {
        Memory.Charge(MemoryCapacity.ArrayBackingBytes<ShellValue>(words.Count));
        var operands = new ShellValue[words.Count];
        words.CopyLiteralPositionalArguments(operands, name, CancellationToken);
        return operands;
    }

    // Command entry, status publication and flow still belong to their usual boundaries.
    private ValueTask<EvaluationResult> EvaluatePreparedBuiltinAsync(
        BuiltinRegistration builtin, IReadOnlyList<ShellValue> operands, ShellValue lastArgument,
        in ScopedEvaluation scope, bool publishesStatus, ReadOnlyMemory<byte>? preparedOutput = null)
    {
        var diagnosticName = new EvaluationState.CommandDiagnosticScope(_state, builtin.NameValue);
        try
        {
            ValueTask<EvaluationResult> invocation;
            try
            {
                if (preparedOutput is { } output)
                    invocation = AwaitWordExpansionAsync(EvaluateBuiltinOutputAsync(builtin.Name, output,
                        outputMemory: null, scope.Context));
                else if (builtin.Kind == BuiltinKind.Printf)
                    invocation = InvokePreparedPrintfAsync(operands, scope);
                else
                    invocation = InvokeControlBuiltinAsync(builtin.Kind, operands, scope.Variables, scope);
            }
            catch (MemoryBudgetExceededException refusal)
            {
                invocation = ValueTask.FromException<EvaluationResult>(refusal);
            }

            if (!invocation.IsCompletedSuccessfully)
                return AwaitPreparedBuiltinInvocationAsync(invocation, builtin.Name, lastArgument, scope, publishesStatus, diagnosticName);

            var completion = CompleteSimpleCommandAsync(invocation.Result, closeError: null, lastArgument, scope,
                publishesStatus, publishesStatus);
            if (!completion.IsCompletedSuccessfully)
                return AwaitPreparedBuiltinSettlementAsync(completion, diagnosticName);

            diagnosticName.Dispose();
            return completion;
        }
        catch
        {
            diagnosticName.Dispose();
            throw;
        }
    }

    private ValueTask<EvaluationResult> InvokePreparedPrintfAsync(IReadOnlyList<ShellValue> operands, in ScopedEvaluation scope)
    {
        var result = AwaitWordExpansionAsync(EvaluateBuiltinPrintfAsync(operands, scope.Variables, bindings: null, scope.Context));
        return result.IsCompletedSuccessfully && !_state.PendingTraceDescriptor.HasValue && _globIgnoreDiagnostics == null
            && !HasFatalGlobIgnoreSyntax ? result : CompleteAsync(result, scope);

        async ValueTask<EvaluationResult> CompleteAsync(ValueTask<EvaluationResult> invocation, ScopedEvaluation active)
        {
            var completed = await invocation.ConfigureAwait(false);
            // Count assignments can change tracing or queue GLOBIGNORE diagnostics.
            if (_state.PendingTraceDescriptor.HasValue)
                await ApplyTraceDescriptorAsync(active).ConfigureAwait(false);
            await FlushGlobIgnoreDiagnosticsAsync().ConfigureAwait(false);
            return HasFatalGlobIgnoreSyntax ? EvaluationResult.Exit(2) : completed;
        }
    }

    private async ValueTask<EvaluationResult> AwaitPreparedBuiltinInvocationAsync(
        ValueTask<EvaluationResult> invocation, string name, ShellValue lastArgument, ScopedEvaluation scope,
        bool publishesStatus, EvaluationState.CommandDiagnosticScope diagnosticName)
    {
        using (diagnosticName)
        {
            EvaluationResult result;
            try
            {
                result = await invocation.ConfigureAwait(false);
            }
            catch (MemoryBudgetExceededException)
            {
                await ReportMemoryRefusalAsync(name).ConfigureAwait(false);
                result = FinalizeResult(EvaluationResult.FromExitCode(1), negated: false);
            }
            return await CompleteSimpleCommandAsync(result, closeError: null, lastArgument, scope,
                publishesStatus, publishesStatus).ConfigureAwait(false);
        }
    }

    private static async ValueTask<EvaluationResult> AwaitPreparedBuiltinSettlementAsync(
        ValueTask<EvaluationResult> completion, EvaluationState.CommandDiagnosticScope diagnosticName)
    {
        using (diagnosticName)
            return await completion.ConfigureAwait(false);
    }

    private ValueTask<EvaluationResult> InvokeControlBuiltinAsync(BuiltinKind kind,
        IReadOnlyList<ShellValue> operands, Variables variables, in ScopedEvaluation scope) =>
        kind switch
        {
            BuiltinKind.Set => EvaluateBuiltinSetAsync(operands, variables, scope.Context, negated: false),
            BuiltinKind.Shift => AwaitWordExpansionAsync(EvaluateBuiltinShiftAsync(operands, variables, scope, negated: false)),
            _ => new(FinalizeResult(EvaluationResult.FromExitCode(kind == BuiltinKind.False ? 1 : 0), negated: false))
        };

    private async ValueTask<EvaluationResult> AwaitSimpleCommandSyntaxAsync(
        ValueTask<bool> syntax, ReachedSimpleCommand reached, ScopedEvaluation scope)
    {
        var valid = await syntax.ConfigureAwait(false);
        return await ContinueSimpleCommandAsync(reached, scope, valid).ConfigureAwait(false);
    }

    private ValueTask<EvaluationResult> ContinueSimpleCommandAsync(
        ReachedSimpleCommand reached, in ScopedEvaluation scope, bool valid)
    {
        if (!valid)
            return RejectSimpleCommandAsync(scope, reached.PublishesStatus);
        return Tracing ? EvaluateTracedSimpleCommandAsync(reached, scope)
            : PrepareSimpleCommandAsync(reached, scope, trace: null);
    }

    private async ValueTask<EvaluationResult> EvaluateTracedSimpleCommandAsync(
        ReachedSimpleCommand reached, ScopedEvaluation scope)
    {
        using var trace = new ByteMemoryBuilder(0, Memory.Budget);
        return await PrepareSimpleCommandAsync(reached, scope, trace).ConfigureAwait(false);
    }

    private ValueTask<EvaluationResult> PrepareSimpleCommandAsync(
        ReachedSimpleCommand reached, in ScopedEvaluation readerScope, ByteMemoryBuilder? trace)
    {
        var assignments = reached.Syntax.Assignments;
        var words = reached.Syntax.Words;
        if (_state.HasOption(ShellOption.Keyword))
            (words, assignments) = SelectKeywordAssignments(reached.Syntax);
        var defersCaptureExportRefresh = assignments.Count != 0 && words.Count != 0;
        var preparation = new SimpleCommandPreparation(reached, assignments, words, defersCaptureExportRefresh);
        return defersCaptureExportRefresh
            ? PrepareSelectedCommandAsync(preparation, readerScope with { DefersCaptureExportRefresh = true }, trace)
            : PrepareSelectedCommandAsync(preparation, readerScope, trace);
    }

    private ValueTask<EvaluationResult> PrepareSelectedCommandAsync(
        in SimpleCommandPreparation preparation, in ScopedEvaluation scope, ByteMemoryBuilder? trace)
    {
        var command = preparation.Reached.Syntax;
        if (command.DeclarationAssignments.Count > 0 && ReferenceEquals(preparation.Words, command.Words))
            return PrepareDeclarationInvocationAsync(preparation, scope, trace);
        return ExpandSimpleCommandNameAsync(preparation, scope, trace);
    }

    private async ValueTask<EvaluationResult> PrepareDeclarationInvocationAsync(
        SimpleCommandPreparation preparation, ScopedEvaluation scope, ByteMemoryBuilder? trace)
    {
        // Parser-staged assignments use the authored declaration even if a function later shadows it.
        var command = preparation.Reached.Syntax;
        var commandWord = command.Words[0];
        var prepared = commandWord.PreparedBuiltin;
        var kind = prepared?.Kind;
        if (!kind.HasValue)
        {
            if (!BuiltinClassification.TryResolve(commandWord.Parts[0].GetUtf8Text().AsSpan(), out var authoredKind))
                throw new InvalidOperationException("A declaration requires a declaration command name.");
            kind = authoredKind;
        }
        if (trace != null)
            AppendTraceWord(trace, prepared?.NameValue ?? commandWord.Parts[0].GetUnexpandedValue());
        var declaration = await AwaitWordExpansionAsync(PrepareDeclarationAsync(
            command, new CommandWords(command.Words), scope, kind.Value, captureCommandWords: true, trace))
            .ConfigureAwait(false);
        var selected = preparation with
        {
            Reached = preparation.Reached with { Syntax = declaration.Command },
            Words = declaration.Command.Words,
            Declaration = declaration
        };
        return await ExpandSimpleCommandNameAsync(selected, scope, trace).ConfigureAwait(false);
    }

    private ValueTask<EvaluationResult> ExpandSimpleCommandNameAsync(
        in SimpleCommandPreparation preparation, in ScopedEvaluation scope, ByteMemoryBuilder? trace)
    {
        var words = preparation.Words;
        var builtin = words.Count != 0 && scope.CanExpand ? words[0].PreparedBuiltin : null;
        if (builtin != null)
            return InvokeSimpleCommandAsync(preparation, scope, new CommandWords(words), builtin, trace);
        var name = ExpandCommandNameAsync(words, scope);
        return name.IsCompletedSuccessfully
            ? InvokeSimpleCommandAsync(preparation, scope, name.Result, builtin: null, trace)
            : AwaitSimpleCommandNameAsync(name, preparation, scope, trace);
    }

    private async ValueTask<EvaluationResult> AwaitSimpleCommandNameAsync(
        ValueTask<CommandWords> name, SimpleCommandPreparation preparation, ScopedEvaluation scope, ByteMemoryBuilder? trace)
    {
        var words = await name.ConfigureAwait(false);
        return await InvokeSimpleCommandAsync(preparation, scope, words, builtin: null, trace).ConfigureAwait(false);
    }

    private ValueTask<EvaluationResult> InvokeSimpleCommandAsync(
        in SimpleCommandPreparation preparation, in ScopedEvaluation scope, CommandWords words,
        BuiltinRegistration? builtin, ByteMemoryBuilder? trace)
    {
        var reached = preparation.Reached;
        if (_state.HasPendingExpansionError)
            return RejectSimpleCommandAsync(scope, reached.PublishesStatus);
        return words.Count == 0
            ? EvaluateAssignmentCommandAsync(reached.Syntax, scope, preparation.Assignments, reached.PipelineStage,
                reached.PublishesStatus, preparation.DefersCaptureExportRefresh)
            : EvaluateNamedSimpleCommandAsync(preparation, scope, words, builtin, trace);
    }

    private async ValueTask<EvaluationResult> RejectSimpleCommandAsync(ScopedEvaluation scope, bool publishStatus) =>
        PublishSimpleCommandStatus(FinalizeResult(EvaluationResult.FromExitCode(1), false),
            scope, publishStatus);

    private async ValueTask<EvaluationResult> EvaluateAssignmentCommandAsync(
        SimpleCommand reachedSimpleCommand, ScopedEvaluation readerScope, IReadOnlyList<AssignmentWord> sourceAssignments,
        bool enteredPipelineStage, bool reachedCommand, bool defersCaptureExportRefresh)
    {
        _state.PreparationDiagnosticName = default;
        // Assignments run in the enclosing descriptor scope, before any command-local redirections.
        var exitCode = 0;
        for (var index = 0; index < sourceAssignments.Count; index++)
        {
            var applied = await AwaitWordExpansionAsync(ApplyDirectAssignmentAsync(sourceAssignments[index], reachedSimpleCommand, readerScope))
                .ConfigureAwait(false);
            if (_globIgnoreDiagnostics != null)
                await FlushGlobIgnoreDiagnosticsAsync().ConfigureAwait(false);
            if (_state.HasPendingExpansionError)
            {
                PublishAssignmentTargetFailure(readerScope);
                return PublishSimpleCommandStatus(
                    FinalizeResult(EvaluationResult.FromExitCode(1), false),
                    readerScope, reachedCommand);
            }
            if (applied == DirectAssignmentResult.DiscardUnit)
            {
                readerScope.Variables.RetainCallerNameVisibilityOnDiscard();
                _state.LastExitCode = 1;
                PublishExpansionPipelineStatus(1, readerScope);
                return EvaluationResult.DiscardCompoundInitializerUnit();
            }
            if (applied == DirectAssignmentResult.Failed)
                exitCode = 1;
        }

        if (defersCaptureExportRefresh)
            readerScope = readerScope with { DefersCaptureExportRefresh = false };

        if (reachedSimpleCommand.Redirections.Count == 0 && !_state.HasPendingExpansionError)
        {
            var completed = FinalizeAssignmentCommand(exitCode, useSubstitutionStatus: true);
            return await CompleteSimpleCommandAsync(completed, closeError: null, ShellValue.Empty,
                readerScope, reachedCommand, publishStatus: reachedCommand).ConfigureAwait(false);
        }

        return await CompleteAssignmentRedirectionsAsync(reachedSimpleCommand, readerScope, enteredPipelineStage,
            reachedCommand, exitCode).ConfigureAwait(false);
    }

    private EvaluationResult FinalizeAssignmentCommand(int exitCode, bool useSubstitutionStatus)
    {
        if (exitCode == 0 && useSubstitutionStatus)
            exitCode = _state.LastCommandSubstitutionExitCode ?? 0;
        return FinalizeResult(EvaluationResult.FromExitCode(exitCode), negated: false);
    }

    private async ValueTask<EvaluationResult> CompleteAssignmentRedirectionsAsync(
        SimpleCommand reachedSimpleCommand, ScopedEvaluation readerScope, bool enteredPipelineStage, bool reachedCommand, int exitCode)
    {
        var isolateRedirections = reachedSimpleCommand.Redirections.Any(RequiresCommandlessRedirectionIsolation);
        var assignmentRedirections = isolateRedirections ? IsolateRedirectionBindings(reachedSimpleCommand, readerScope) : readerScope;
        var redirectionScope = await OpenRedirectionScopeAsync(reachedSimpleCommand.Redirections, assignmentRedirections,
            isolateRedirections ? RedirectionPersistence.None : RedirectionPersistence.AllocationsAndMoves,
            RedirectionLifetime.Command,
            isolateRedirections ? RedirectionOrigin.IsolatedCommandless : RedirectionOrigin.Command,
            reportMoveRestorationFailure: true)
            .ConfigureAwait(false);
        Exception? assignmentFailure = null;
        var assignmentResult = EvaluationResult.FromExitCode(exitCode);
        OperationError? assignmentCloseError = null;
        bool redirectionFailed;
        try
        {
            // An isolated redirection produces its own status, including a local expansion failure.
            if (isolateRedirections)
                _state.FatalExpansion = null;
            redirectionFailed = _state.TryConsumeExpansionError(out var assignmentRedirectionExitCode, out var errorKind);
            if (redirectionFailed)
                assignmentResult = await CompleteRedirectionFailureAsync(assignmentRedirectionExitCode, errorKind, readerScope,
                        redirectionScope, isolated: isolateRedirections, fromSimpleCommand: true)
                    .ConfigureAwait(false);
            else
                assignmentResult = FinalizeAssignmentCommand(exitCode, useSubstitutionStatus: !isolateRedirections);
        }
        catch (Exception ex)
        {
            assignmentFailure = ex;
            throw;
        }
        finally
        {
            assignmentCloseError = await redirectionScope.CloseAsync(
                assignmentFailure != null || assignmentResult.ExitCode != 0).ConfigureAwait(false);
        }
        // A commandless pipeline stage publishes its assignment status after isolated
        // redirection setup. Cleanup still sees the actual setup failure.
        if (redirectionFailed && isolateRedirections && enteredPipelineStage)
            assignmentResult = assignmentResult.WithExitCode(exitCode);
        return await CompleteSimpleCommandAsync(assignmentResult, assignmentCloseError, ShellValue.Empty,
                readerScope, reachedCommand, publishStatus: reachedCommand)
            .ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<EvaluationResult> EvaluateNamedSimpleCommandAsync(
        SimpleCommandPreparation selection, ScopedEvaluation readerScope, CommandWords commandWords,
        BuiltinRegistration? preparedBuiltin, ByteMemoryBuilder? commandTrace)
    {
        // Command preparation and invocation can suspend with their own captured state.
        var simpleCommand = selection.Reached.Syntax;
        var scope = readerScope;
        var directPipelineStage = selection.Reached.PipelineStage;
        var terminalLaunch = selection.Reached.TerminalLaunch;
        var trace = commandTrace;
        var assignments = selection.Assignments;
        var declaration = selection.Declaration;
        var reachedCommand = selection.Reached.PublishesStatus;
        var publishStatus = reachedCommand;
        if (preparedBuiltin != null)
            CheckCancellation();
        var commandValue = preparedBuiltin != null ? preparedBuiltin.NameValue
            : await ExpandWordValueAsync(commandWords[0], scope).ConfigureAwait(false);
        var commandName = string.Empty;
        if (_state.TryConsumeExpansionError(out var nameError))
            return PublishStatus(FinalizeResult(EvaluationResult.FromExitCode(nameError), false));

        if (declaration == null)
            AppendTraceWord(trace, commandValue);
        var preparation = await AwaitWordExpansionAsync(PrepareCommandAsync(
            commandWords, commandValue, scope, declaration == null ? trace : null, preparedBuiltin)).ConfigureAwait(false);
        using var executableLease = new PreparedExecutableLease(this, preparation);
        using var functionBorrow = new FunctionBinding.Borrow(preparation is PreparedCommand.Executable
            { Resolution: CommandResolution.Function selectedFunction } ? selectedFunction.Binding : null);
        if (_state.TryConsumeExpansionError(out var preparationError))
            return PublishStatus(await FailPreparationAsync(preparationError).ConfigureAwait(false));

        // Expand once in the caller scope before redirections and temporary bindings.
        IReadOnlyList<ShellValue> byteOperands = [];
        var pwdOptions = new PwdOptions();
        var lastArgument = commandValue;
        if (preparation is PreparedCommand.Executable command)
        {
            lastArgument = command.CommandValue;
            var kind = (command.Resolution as CommandResolution.EvaluatorBuiltin)?.Kind;
            if (kind is { } declarationKind
                && declarationKind is BuiltinKind.Export or BuiltinKind.Readonly or BuiltinKind.Declare or BuiltinKind.Local)
            {
                declaration ??= await AwaitWordExpansionAsync(PrepareDeclarationAsync(
                    simpleCommand, command.Words, scope, declarationKind, captureCommandWords: false, trace)).ConfigureAwait(false);
                if (_state.TryConsumeExpansionError(out var declarationError))
                    return PublishStatus(await FailPreparationAsync(declarationError).ConfigureAwait(false));

                lastArgument = declaration.LastArgument ?? lastArgument;
            }
            else if (command.Resolution is CommandResolution.Function && trace == null && scope.CanExpand
                && command.Words.LiteralFunctionArguments is { } literalArguments)
            {
                CheckCancellation();
                byteOperands = literalArguments;
                lastArgument = literalArguments[^1];
            }
            else if (kind == BuiltinKind.Printf && trace == null && scope.CanExpand
                && command.Words.LiteralPrintfAssignmentArguments is { } printfArguments)
            {
                CheckCancellation();
                byteOperands = printfArguments;
                lastArgument = printfArguments[^1];
            }
            else if (kind is null or BuiltinKind.Printf or BuiltinKind.Echo or BuiltinKind.Hash or BuiltinKind.Type or BuiltinKind.Help
                or BuiltinKind.Set or BuiltinKind.Source or BuiltinKind.Getopts or BuiltinKind.Compgen or BuiltinKind.Eval or BuiltinKind.Let
                or BuiltinKind.Read or BuiltinKind.Mapfile or BuiltinKind.Unset or BuiltinKind.Return or BuiltinKind.Trap or BuiltinKind.Test
                or BuiltinKind.Exit or BuiltinKind.Break or BuiltinKind.Continue or BuiltinKind.Cd or BuiltinKind.Shift
                or BuiltinKind.Dirs or BuiltinKind.Pushd or BuiltinKind.Popd or BuiltinKind.Caller or BuiltinKind.Shopt)
            {
                var words = command.Words;
                var includesName = kind is not null and not BuiltinKind.Printf and not BuiltinKind.Echo;
                if (words.Count == 1 && preparedBuiltin != null && kind == preparedBuiltin.Kind
                    && command.CommandValue.Bytes.Equals(preparedBuiltin.NameBytes))
                {
                    if (includesName)
                        byteOperands = preparedBuiltin.NameOnlyOperands;
                }
                else
                {
                    var operands = new List<ShellValue>();
                    if (includesName)
                        AddOperand(operands, command.CommandValue);
                    var traceStart = operands.Count;
                    for (var index = 1; index < words.Count; index++)
                    {
                        await AppendOperandValuesAsync(words[index], scope, operands).ConfigureAwait(false);
                        if (_state.HasPendingExpansionError)
                            break;
                    }
                    byteOperands = operands;
                    if (declaration == null && !_state.HasPendingExpansionError)
                        AppendTraceWords(trace, operands, traceStart);
                    if (operands.Count != 0)
                        lastArgument = operands[^1];
                }
            }
            else
            {
                var words = command.Words;
                if (trace == null && scope.CanExpand && words.LiteralLastArgument is { } literal)
                {
                    CheckCancellation();
                    lastArgument = literal;
                }
                else if (words.Count > 1)
                {
                    await ExpandArgumentTailAsync(words, 1,
                        scanPwdOptions: command.Resolution is CommandResolution.EvaluatorBuiltin { Kind: BuiltinKind.Pwd })
                        .ConfigureAwait(false);
                }
            }
        }
        else if (preparation is PreparedCommand.Terminal terminalArguments)
        {
            lastArgument = terminalArguments.LastReadArgument;
            await ExpandArgumentTailAsync(terminalArguments.Words, 0, scanPwdOptions: false).ConfigureAwait(false);
        }
        else if (preparation is PreparedCommand.Query queryArguments)
            lastArgument = queryArguments.LastReadArgument;

        if (_state.TryConsumeExpansionError(out var argumentError))
            return PublishStatus(await FailPreparationAsync(argumentError).ConfigureAwait(false));
        if (_state.PendingTraceDescriptor.HasValue)
            await ApplyTraceDescriptorAsync(scope).ConfigureAwait(false);

        // Prepare echo output before prefix assignments and redirections can cause effects.
        ReadOnlyMemory<byte> echoContent = default;
        IMemoryScope? echoOwner = null;
        if (preparation is PreparedCommand.Executable
            { Resolution: CommandResolution.EvaluatorBuiltin { Kind: BuiltinKind.Echo } })
        {
            try
            {
                echoContent = EchoFormatting.Format(byteOperands, _state.HasOption(ShellOption.XpgEcho),
                    Memory.Budget, out echoOwner);
            }
            catch (MemoryBudgetExceededException)
            {
                await ReportMemoryRefusalAsync("echo").ConfigureAwait(false);
                return PublishStatus(await FailPreparationAsync(1).ConfigureAwait(false));
            }
        }
        using var echoMemory = echoOwner;

        var commandVars = scope.Variables;
        var commandAssignmentsSuccessful = true;
        var prefixNames = assignments.Count == 0 ? null : new Variables.PreparedPrefixNames();
        using var prefixCollections = prefixNames == null ? null : new MemoryCapacity(Memory.Budget, 0);
        await using var tracePrefix = prefixNames == null ? default : new TraceDescriptorPrefix(
            this, scope.Variables, prefixNames, GetTraceDescriptorDiagnosticPrefix(scope));
        var mayDeferPrefixPromotion = prefixNames != null && scope.Context.FunctionContext == null
            && declaration is { Options.PromotesTemporaryBindings: true };
        List<BindingName>? declarationPrefixOrder = mayDeferPrefixPromotion && assignments.Count > 1 ? [] : null;
        var assignmentError = prefixNames != null && prefixCollections != null
            ? await AwaitWordExpansionAsync(PrepareAssignmentsAsync(prefixNames, prefixCollections)).ConfigureAwait(false)
            : null;
        if (selection.DefersCaptureExportRefresh)
            scope = scope with { DefersCaptureExportRefresh = false };
        if (prefixCollections != null)
        {
            commandVars.CompletePrefixPreparation();
            prefixCollections.ReleaseUnusedCapacityOnPublication();
        }
        if (assignmentError.HasValue)
        {
            _state.FinishGlobIgnorePrefixExpansion();
            if (HasFatalGlobIgnoreSyntax)
                return EvaluationResult.Exit(2);
            return PublishStatus(await FailPreparationAsync(assignmentError.Value).ConfigureAwait(false));
        }

        if (trace != null)
        {
            await WriteTraceAsync(trace, scope).ConfigureAwait(false);
            if (_state.HasPendingExpansionError)
                return await FailPreparationAsync(1).ConfigureAwait(false);
        }

        if (directPipelineStage)
        {
            scope.Variables.EnterSubshell();
            commandVars.SubshellLevel = scope.Variables.SubshellLevel;
        }

        // In-process redirections write both caller bindings and the prepared command scope.
        // Do not infer writes by comparing values: assigning the caller's old value still replaces a prefix.
        var redirectionExpansionScope = scope;
        // exec keeps redirections in the current shell, including their writes and fatal expansion state.
        var externalRedirections = simpleCommand.Redirections.Count > 0
            && preparation is PreparedCommand.Executable
                { Resolution: CommandResolution.Host, Completion: CommandCompletion.Continue };
        if (externalRedirections)
        {
            redirectionExpansionScope = IsolateRedirectionBindings(simpleCommand, scope);
        }
        else if (simpleCommand.Redirections.Count > 0 && prefixNames != null)
        {
            redirectionExpansionScope = scope with
            {
                ExpansionWriteTarget = new ScopedEvaluation.ExpansionBindings(commandVars, prefixNames)
            };
        }
        using var diagnosticName = new EvaluationState.CommandDiagnosticScope(_state,
            preparation is PreparedCommand.Executable invocation ? invocation.CommandValue : commandValue);
        IReadOnlyList<EnvironmentVariable>? preparedLaunchEnvironment = null;
        Variables.EnvironmentPublication preparedExports = default;
        (ShellLevelDiagnostic Diagnostic, FileDescriptor Descriptor)? deferredLevel = null;
        if (externalRedirections && terminalLaunch && preparation is PreparedCommand.Executable launch)
        {
            var adjustment = PrepareReplacementShellLevel(commandVars, prefixNames, beforeRedirections: true);
            var redirectionLevel = ReferenceEquals(scope.Variables, redirectionExpansionScope.Variables)
                ? null : adjustment.Redirection;
            var stderr = GetStdErrDescriptor();
            var reportsLevel = !stderr.IsClosed && !adjustment.Diagnostic.IsEmpty;
            // A plain redirection has no expression that can read the adjusted binding.
            // Only a reached binding or diagnostic needs an early availability check.
            if (redirectionLevel.HasValue || reportsLevel)
            {
                var environment = BuildExportedEnvironment(commandVars, scope.Context, Memory.Workspace, replacement: null,
                    out preparedExports);
                if (await ReachesLaunchAttemptAsync(launch.DecodedHostName, _state.CurrentDirectory, environment).ConfigureAwait(false))
                {
                    if (reportsLevel)
                        await ReportReplacementShellLevelAsync(adjustment.Diagnostic, stderr, scope.Context).ConfigureAwait(false);
                    if (redirectionLevel is { } level)
                        await ApplyRedirectionLevelAsync(redirectionExpansionScope, level).ConfigureAwait(false);
                }
                else if (reportsLevel)
                    deferredLevel = (adjustment.Diagnostic, stderr);
                if (adjustment.Export is { } export)
                    global::Lokad.Bash.Evaluation.Variables.SetEnvironmentExport(
                        environment, export, Memory, Memory.Workspace, _cancellationToken);
                preparedLaunchEnvironment = environment;
            }
            else
                preparedLaunchEnvironment = BuildExportedEnvironment(commandVars, scope.Context, Memory.Workspace, adjustment.Export,
                    out preparedExports);
        }
        else if (externalRedirections && (commandVars.HasPendingBashCommandExport || commandVars.HasPendingLineNumberExport))
        {
            // A redirection operand can refresh the stored value after the launch environment is selected.
            preparedLaunchEnvironment = BuildExportedEnvironment(commandVars, scope.Context, Memory.Workspace, replacement: null,
                out preparedExports);
        }
        preparedExports.RetainAcrossRedirections(Memory);
        var commandRedirections = await OpenRedirectionScopeAsync(
                simpleCommand.Redirections, redirectionExpansionScope,
                externalRedirections ? RedirectionPersistence.None : RedirectionPersistence.AllocationsAndMoves,
                preparation.RedirectionLifetime,
                externalRedirections ? RedirectionOrigin.IsolatedHostCommand : RedirectionOrigin.Command,
                reportMoveRestorationFailure: !externalRedirections && !directPipelineStage)
            .ConfigureAwait(false);
        _state.FinishGlobIgnorePrefixExpansion();
        Exception? scopeFailure = null;
        FunctionBinding[]? exportOwners = null;
        var retainedExportCount = 0;
        var preparedResult = EvaluationResult.FromExitCode(0);
        OperationError? commandCloseError = null;
        try
        {
            preparedResult = await ExecuteWithRedirectionsAsync().ConfigureAwait(false);
            await FlushGlobIgnoreDiagnosticsAsync().ConfigureAwait(false);
            if (HasFatalGlobIgnoreSyntax)
                preparedResult = EvaluationResult.Exit(2);
        }
        catch (MemoryBudgetExceededException ex)
        {
            scopeFailure = ex;
            await ReportMemoryRefusalAsync(commandName).ConfigureAwait(false);
            preparedResult = FinalizeResult(EvaluationResult.FromExitCode(1), negated: false);
        }
        catch (Exception ex)
        {
            scopeFailure = ex;
            throw;
        }
        finally
        {
            try
            {
                commandCloseError = await commandRedirections.CloseAsync(
                    scopeFailure != null || preparedResult.ExitCode != 0).ConfigureAwait(false);
                if (scopeFailure == null)
                {
                    _state.RestoreUnusedGlobIgnorePrefix(scope.Variables);
                    // Disposing the temporary environment publishes the restored export candidate.
                    if (prefixNames is { Count: > 0 })
                    {
                        scope.Variables.StageBashCommandExport().Publish();
                        if (preparation is not PreparedCommand.Executable { Resolution: CommandResolution.Function }
                            && (preparation is not PreparedCommand.Executable
                                { Resolution: CommandResolution.EvaluatorBuiltin builtin } || !UsesScopedTemporaryBindings(builtin.Kind)))
                        {
                            _state.InvalidateExportEnvironment();
                            scope.Variables.RefreshExportedLineNumber(scope.Context.Coordinates.RestoredExecutionLine);
                        }
                    }
                }
            }
            finally
            {
                if (exportOwners is { } owners)
                    for (var index = 0; index < retainedExportCount; index++)
                        owners[index].Release();
            }
        }
        return await CompleteSimpleCommandAsync(preparedResult, commandCloseError,
                lastArgument, scope, reachedCommand, publishStatus)
            .ConfigureAwait(false);

        void PublishRejectedDeclarationOperand(ShellValue operand) => lastArgument = operand;

        EvaluationResult PublishStatus(EvaluationResult result) => PublishSimpleCommandStatus(result, scope, publishStatus);

        static bool UsesScopedTemporaryBindings(BuiltinKind kind) => kind is BuiltinKind.Eval or BuiltinKind.Source
            or BuiltinKind.Unset or BuiltinKind.Read or BuiltinKind.Mapfile;

        async ValueTask ApplyRedirectionLevelAsync(ScopedEvaluation expansionScope, ShellLevelRedirection adjustment)
        {
            var variables = expansionScope.Variables;
            var (target, replacementValue) = adjustment;
            if (replacementValue is { } value)
            {
                if (target.Kind == VariableReferenceKind.Name)
                    variables.SetResolvedValuePreservingArray(target.Name, value, Memory);
                else
                {
                    var element = await WordExpansion.ResolveBuiltinReferenceAsync(target, expansionScope, variables, variables)
                        .ConfigureAwait(false);
                    if (element == null || await element.AssignValueAsync(
                            expansionScope, target.Name, value, AssignmentOperator.Replace).ConfigureAwait(false) == null)
                        return;
                }
            }
            variables.SetExported(target.Name, true);
        }

        ValueTask<EvaluationResult> ExecuteWithRedirectionsAsync()
        {
            // Exit only the child; the pending error still prevents invoking the command.
            if (externalRedirections)
                _state.FatalExpansion = null;
            if (_state.TryConsumeExpansionError(out var error, out var kind))
                return FailRedirectionsAsync(error, kind);
            return preparation.RedirectionLifetime == RedirectionLifetime.Evaluation
                ? PreserveAndInvokeAsync() : InvokePreparedCommandAsync();
        }

        async ValueTask<EvaluationResult> FailRedirectionsAsync(int redirectionError, ExpansionErrorKind errorKind)
        {
            if (preparedExports.IsPending && preparedLaunchEnvironment != null
                && preparation is PreparedCommand.Executable launch
                && await ReachesLaunchAttemptAsync(launch.DecodedHostName, _state.CurrentDirectory, preparedLaunchEnvironment)
                    .ConfigureAwait(false))
            {
                preparedExports.Prepare(Memory);
                preparedExports.Publish();
            }
            // A failed redirection never enters exec, so it neither replaces the shell
            // nor suppresses timing. Fatal expansion errors still terminate the evaluator.
            return await CompleteRedirectionFailureAsync(redirectionError, errorKind, scope, commandRedirections,
                isolated: externalRedirections, fromSimpleCommand: true).ConfigureAwait(false);
        }

        async ValueTask<EvaluationResult> PreserveAndInvokeAsync()
        {
            if (await commandRedirections.PreserveAsync(operationFailed: false).ConfigureAwait(false) is { } preserveError)
                return await ApplyCloseErrorAsync(EvaluationResult.FromExitCode(0), preserveError).ConfigureAwait(false);
            return await InvokePreparedCommandAsync().ConfigureAwait(false);
        }

        ValueTask<EvaluationResult> InvokePreparedCommandAsync()
        {
            if (!commandAssignmentsSuccessful)
                return new(FailPreparationAsync(1));

            var hasStatusPrefix = prefixNames?.Contains(global::Lokad.Bash.Evaluation.Variables.PipelineStatusName) == true;
            if (preparation is PreparedCommand.Query query)
                return InvokeQueryAsync(query, hasStatusPrefix);
            if (preparation is PreparedCommand.Terminal terminal)
                return InvokeTerminalAsync(terminal, hasStatusPrefix);
            var executable = (PreparedCommand.Executable)preparation;
            if (scope.Context.CaptureEnvironment is { CommandActive: true, RetiresAfterInvocation: true } pendingPrefixes)
                pendingPrefixes.InvocationReached = true;
            switch (executable.Resolution)
            {
                case CommandResolution.Function function:
                    return InvokeFunctionAsync(executable, function.Binding);
                case CommandResolution.EvaluatorBuiltin builtin:
                    commandName = builtin.Name;
                    return InvokeBuiltinAsync(executable, builtin, SelectArgumentZero(), hasStatusPrefix);
                case CommandResolution.HostBuiltin builtin:
                    commandName = builtin.Name;
                    break;
                case CommandResolution.Host:
                    commandName = executable.DecodedHostName;
                    break;
                default:
                    throw new InvalidOperationException("The selected command has no dispatch.");
            }
            return InvokeHostAsync(executable, SelectArgumentZero());

            // A failed redirection must not change exports or $0.
            ShellValue? SelectArgumentZero() => executable.ExecutionOptions is { } executionOptions
                ? PrepareExecArgumentZero(executionOptions, commandName) : null;
        }

        // A direct pipeline invocation owns its descriptor mapping through completion.
        ScopedEvaluation SelectInvocationScope() =>
            !directPipelineStage && commandRedirections is { IsActive: true, HasRestorableMappings: true }
                ? scope with { ErrexitRedirections = commandRedirections }
                : scope;

        async ValueTask<EvaluationResult> InvokeQueryAsync(PreparedCommand.Query query, bool hasStatusPrefix)
        {
            publishStatus &= !hasStatusPrefix;
            var queryScope = scope with { Variables = commandVars };
            if (query.ExecutionOptions is { } queryOptions)
            {
                var queryName = PrepareExecArgumentZero(queryOptions, "command");
                queryScope = ForkExecScope(queryScope, queryName);
            }
            using var clearedExports = query.ExecutionOptions is { ClearEnvironment: true }
                ? ClearExecExports(queryScope, queryScope.Variables) : null;
            var queryExitCode = await EvaluateCommandQueryAsync(
                    BuiltinKind.Command,
                    query.Arguments,
                    firstName: 0,
                    query.OutputMode,
                    CommandLookupMode.Normal,
                    listAll: false,
                    queryScope.Variables,
                    queryScope.Context)
                .ConfigureAwait(false);
            var queryResult = FinalizeResult(EvaluationResult.FromExitCode(queryExitCode), false);
            clearedExports?.Commit();
            return CompleteCommandResult(queryResult, query.Completion, commandInvoked: true);
        }

        async ValueTask<EvaluationResult> InvokeTerminalAsync(PreparedCommand.Terminal terminal, bool hasStatusPrefix)
        {
            publishStatus &= !hasStatusPrefix;
            // Argument/prefix expansion and redirections can supersede a prepared failure.
            if (terminal.Help is { } help)
            {
                var helpResult = await WriteBuiltinHelpUnlessStdoutClosedAsync(help.Name, help.Kind, help.CommandName,
                    negated: false).ConfigureAwait(false);
                return CompleteCommandResult(helpResult, terminal.Completion, commandInvoked: true);
            }
            if (terminal.Diagnostic is { } diagnostic)
            {
                var prefix = GetBuiltinDiagnosticPrefix(scope.Context);
                if (diagnostic.UsageKind is { } kind)
                    await WriteBuiltinOptionDiagnosticAsync(diagnostic.Command, ShellValue.Empty, diagnostic.Operand,
                        diagnostic.Detail, kind, diagnostic.CommandName, prefix).ConfigureAwait(false);
                else
                    await WriteDiagnosticUnlessStderrClosedAsync(
                        [diagnostic.Command, ShellValue.FromText(": "), diagnostic.Operand],
                        [ShellValue.FromText(diagnostic.Detail)], scope: null, prefix).ConfigureAwait(false);
            }
            var terminalResult = FinalizeResult(terminal.Result, false);
            return CompleteCommandResult(terminalResult, terminal.Completion, commandInvoked: true);
        }

        async ValueTask<EvaluationResult> InvokeFunctionAsync(PreparedCommand.Executable executable, FunctionBinding function)
        {
            var functionResult = await EvaluateFunctionAsync(
                    function,
                    byteOperands,
                    SelectInvocationScope(),
                    commandVars,
                    prefixNames,
                    terminalLaunch && executable.ExecutionOptions == null && _state.ForkKind == ShellForkKind.CommandSubstitution,
                    false)
                .ConfigureAwait(false);
            return CompleteCommandResult(functionResult, executable.Completion, commandInvoked: true);
        }

        ValueTask<EvaluationResult> InvokeBuiltinAsync(PreparedCommand.Executable executable,
            CommandResolution.EvaluatorBuiltin evaluatorBuiltin, ShellValue? argumentZero, bool hasStatusPrefix)
        {
            if (prefixNames != null || scope.Context.CaptureEnvironment != null || directPipelineStage
                || commandRedirections.IsActive || executable.ExecutionOptions != null)
                return InvokeScopedBuiltinAsync(executable, evaluatorBuiltin, argumentZero, hasStatusPrefix);

            var body = InvokeBuiltinBody(executable, evaluatorBuiltin.Kind, scope, bindings: null, captureBindings: null);
            return body.IsCompletedSuccessfully && !_state.PendingTraceDescriptor.HasValue
                ? new(CompleteCommandResult(body.Result, executable.Completion, commandInvoked: true))
                : CompleteUnscopedBuiltinAsync(body, executable);
        }

        async ValueTask<EvaluationResult> CompleteUnscopedBuiltinAsync(
            ValueTask<EvaluationResult> body, PreparedCommand.Executable executable)
        {
            var result = await CompleteBuiltinBodyAsync(body, executable, scope).ConfigureAwait(false);
            return CompleteCommandResult(result, executable.Completion, commandInvoked: true);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        async ValueTask<EvaluationResult> InvokeScopedBuiltinAsync(PreparedCommand.Executable executable,
            CommandResolution.EvaluatorBuiltin evaluatorBuiltin, ShellValue? argumentZero, bool hasStatusPrefix)
        {
            // A piped builtin handles failures from its body after argument and redirection preparation.
            if (directPipelineStage)
                _state.UsesCommandStringExpansionExit = false;
            // These builtins publish after their temporary environment has retired.
            // Other builtins see the temporary scalar when selecting the status array.
            publishStatus &= !hasStatusPrefix || UsesScopedTemporaryBindings(evaluatorBuiltin.Kind);
            var builtinScope = SelectInvocationScope();
            if (argumentZero is { } builtinName)
            {
                // Fork before installing temporary bindings so builtin writes cannot reach the caller's frames.
                builtinScope = ForkExecScope(builtinScope, builtinName);
                if (ReferenceEquals(commandVars, scope.Variables))
                    commandVars = builtinScope.Variables;
                else
                    commandVars.ArgumentZero = builtinName;
            }

            // Ordinary builtin lookup skips this invocation's pending prefixes after capture recovery.
            // Loaded readers and explicit temporary-binding operations still consume them.
            var useCallerBindings = prefixNames != null && _state.SuppressTemporaryLookup
                && evaluatorBuiltin.Kind is not (BuiltinKind.Eval or BuiltinKind.Source or BuiltinKind.Local
                    or BuiltinKind.Export or BuiltinKind.Readonly or BuiltinKind.Unset);
            if (useCallerBindings)
            {
                commandVars = builtinScope.Variables;
                if (prefixNames?.Contains(FieldSeparators.Name) == true)
                    commandVars.UseVisibleFieldSeparators();
            }

            var captureBindings = builtinScope.Context.CaptureEnvironment is { CommandActive: true } inherited
                && !builtinScope.InNestedCommandUnits
                && (builtinScope.Context.FunctionContext?.Depth ?? 0) == inherited.FunctionDepth
                && (evaluatorBuiltin.Kind is BuiltinKind.Printf or BuiltinKind.Export or BuiltinKind.Readonly
                    || declaration is { Options.PromotesTemporaryBindings: true }) ? inherited.Bindings : null;
            // local/declare already publish declarations through the owning function's LocalBindings.
            var installPrefixes = !useCallerBindings && !(builtinScope.Context.FunctionContext != null
                && evaluatorBuiltin.Kind is BuiltinKind.Local or BuiltinKind.Declare);
            using var installed = installPrefixes && prefixNames != null && captureBindings == null
                ? new Variables.CommandBindings(builtinScope.Variables, commandVars, prefixNames,
                    _state.SuppressTemporaryLookup, Memory, _cancellationToken) : null;
            var bindings = installed;
            if (installPrefixes && prefixNames != null && captureBindings != null)
            {
                captureBindings.InstallCaptureCommandBindings(commandVars, prefixNames, Memory, _cancellationToken);
                bindings = captureBindings;
            }
            if (bindings != null)
            {
                if (prefixNames?.Contains(global::Lokad.Bash.Evaluation.Variables.GlobIgnoreName) == true)
                    bindings.ActivateGlobIgnorePrefix();
                await FlushGlobIgnoreDiagnosticsAsync().ConfigureAwait(false);
                if (HasFatalGlobIgnoreSyntax)
                    return EvaluationResult.Exit(2);
                commandVars = builtinScope.Variables;
            }

            var enclosingFunction = builtinScope.Context.FunctionContext;
            using var scriptFunction = enclosingFunction != null && bindings != null
                && evaluatorBuiltin.Kind is BuiltinKind.Eval or BuiltinKind.Source
                ? new FunctionContext(enclosingFunction.FunctionName,
                    enclosingFunction.Locals.WithTemporaryPrefixes(bindings), enclosingFunction)
                : null;
            if (scriptFunction != null)
            {
                builtinScope = builtinScope with
                {
                    Context = new EvaluationContext(builtinScope.Context.LoopDepth, scriptFunction, builtinScope.Context.ReturnTarget)
                    {
                        GlobalPrefixes = builtinScope.Context.GlobalPrefixes,
                        CallerSource = builtinScope.Context.CallerSource,
                        ErrexitIgnored = builtinScope.Context.ErrexitIgnored,
                        SourceMemory = builtinScope.Context.SourceMemory,
                        TraceReaderDepth = builtinScope.Context.TraceReaderDepth,
                        Coordinates = builtinScope.Context.Coordinates
                    }
                };
            }

            if (bindings != null && prefixNames != null
                && evaluatorBuiltin.Kind is BuiltinKind.Eval or BuiltinKind.Source)
            {
                builtinScope = builtinScope with
                {
                    Context = new EvaluationContext(builtinScope.Context.LoopDepth, builtinScope.Context.FunctionContext, builtinScope.Context.ReturnTarget)
                    {
                        ErrexitIgnored = builtinScope.Context.ErrexitIgnored,
                        SourceMemory = builtinScope.Context.SourceMemory,
                        CallerSource = builtinScope.Context.CallerSource,
                        TraceReaderDepth = builtinScope.Context.TraceReaderDepth,
                        Coordinates = builtinScope.Context.Coordinates,
                        GlobalPrefixes = new GlobalPrefixBindings(bindings,
                            builtinScope.Context.FunctionContext?.Depth ?? 0, builtinScope.Context.GlobalPrefixes,
                            RetiresAfterCommand: false)
                    }
                };
            }

            using var clearedExports = executable.ExecutionOptions is { ClearEnvironment: true }
                ? ClearExecExports(builtinScope, commandVars) : null;

            var body = InvokeBuiltinBody(executable, evaluatorBuiltin.Kind, builtinScope, bindings, captureBindings);
            var builtinResult = await CompleteBuiltinBodyAsync(body, executable, builtinScope).ConfigureAwait(false);
            if (scriptFunction != null)
                CompletePromotions(scriptFunction, enclosingFunction, commandVars, bindings);
            clearedExports?.Commit();
            return CompleteCommandResult(builtinResult, executable.Completion, commandInvoked: true);
        }

        ValueTask<EvaluationResult> InvokeBuiltinBody(PreparedCommand.Executable executable, BuiltinKind kind,
            in ScopedEvaluation builtinScope, Variables.CommandBindings? bindings, Variables.CommandBindings? captureBindings) =>
            kind switch
            {
                BuiltinKind.Colon or BuiltinKind.True or BuiltinKind.False or BuiltinKind.Shift =>
                    InvokeControlBuiltinAsync(kind, byteOperands, commandVars, builtinScope),
                BuiltinKind.Break or BuiltinKind.Continue => new(EvaluateBuiltinLoopControlAsync(
                    kind, byteOperands, builtinScope, false)),
                BuiltinKind.Exit => new(EvaluateBuiltinExitAsync(byteOperands, builtinScope, executable.Completion)),
                BuiltinKind.Test => new(EvaluateBuiltinTestAsync(commandName, byteOperands,
                    builtinScope with { Variables = commandVars, SelectorBindings = bindings, AfterPipelineExitReset = true },
                    false)),
                BuiltinKind.Echo => EvaluateBuiltinOutputAsync("echo",
                    TakeEchoContent(ref echoContent), echoMemory, builtinScope.Context),
                BuiltinKind.Type => new(EvaluateBuiltinTypeAsync(byteOperands, commandVars, builtinScope.Context, false)),
                BuiltinKind.Compgen => new(EvaluateBuiltinCompgenAsync(byteOperands, commandVars, builtinScope.Context)),
                BuiltinKind.Help => new(AwaitWordExpansionAsync(
                    EvaluateBuiltinHelpAsync(byteOperands, builtinScope.Context, false))),
                BuiltinKind.Printf => AwaitWordExpansionAsync(EvaluateBuiltinPrintfAsync(
                    byteOperands, commandVars, bindings ?? captureBindings, builtinScope.Context)),
                BuiltinKind.Read => new(AwaitWordExpansionAsync(EvaluateBuiltinReadAsync(
                    byteOperands, new ScopedEvaluation(this, commandVars, builtinScope.Context), bindings, false))),
                BuiltinKind.Mapfile => new(AwaitWordExpansionAsync(EvaluateBuiltinMapfileAsync(
                    byteOperands, builtinScope with { Variables = commandVars },
                    executable.InvokedByBuiltinWrapper ? bindings : null, false))),
                BuiltinKind.Export or BuiltinKind.Readonly or BuiltinKind.Declare or BuiltinKind.Local =>
                    new(AwaitWordExpansionAsync(ExecuteDeclarationAsync(commandName, builtinScope, commandVars,
                        new(bindings ?? captureBindings, prefixNames, declarationPrefixOrder, mayDeferPrefixPromotion),
                        directPipelineStage, declaration ?? throw new InvalidOperationException("Declaration was not prepared."),
                        PublishRejectedDeclarationOperand))),
                BuiltinKind.Set when byteOperands.Count == 1 => new(AwaitWordExpansionAsync(
                    ExecuteDeclarationAsync(commandName, builtinScope, commandVars,
                        new(bindings, prefixNames, declarationPrefixOrder, mayDeferPrefixPromotion), directPipelineStage,
                        prepared: null, publishRejectedOperand: null))),
                BuiltinKind.Set => InvokeControlBuiltinAsync(kind, byteOperands, commandVars, builtinScope),
                BuiltinKind.Shopt => new(EvaluateBuiltinShoptAsync(byteOperands, commandVars, builtinScope.Context, false)),
                BuiltinKind.Unset => new(AwaitWordExpansionAsync(
                    EvaluateBuiltinUnsetAsync(byteOperands, commandVars, builtinScope, bindings, false))),
                BuiltinKind.Eval or BuiltinKind.Source => new(EvaluateBuiltinScriptingAsync(kind,
                    commandName, byteOperands, builtinScope with
                    {
                        Variables = commandVars,
                        InDirectPipelineReader = builtinScope.InDirectPipelineReader
                            || directPipelineStage && executable.Completion == CommandCompletion.Continue
                    }, false)),
                BuiltinKind.Trap => new(AwaitWordExpansionAsync(EvaluateBuiltinTrapAsync(byteOperands, builtinScope.Context))),
                BuiltinKind.Return => new(AwaitWordExpansionAsync(
                    EvaluateBuiltinReturnAsync(byteOperands, builtinScope, false))),
                BuiltinKind.Let => new(EvaluateBuiltinLetAsync(byteOperands, commandVars, bindings, builtinScope.Context, false)),
                BuiltinKind.Getopts => new(AwaitWordExpansionAsync(EvaluateBuiltinGetoptsAsync(
                    byteOperands, builtinScope with { Variables = commandVars }, bindings, false))),
                BuiltinKind.Cd => new(EvaluateBuiltinCdAsync(byteOperands, commandVars, bindings, builtinScope.Context, false)),
                BuiltinKind.Pwd => new(EvaluateBuiltinPwdAsync(executable.CommandValue, pwdOptions, builtinScope.Context, false)),
                BuiltinKind.Dirs => new(EvaluateBuiltinDirsAsync(byteOperands, commandVars, builtinScope.Context, false)),
                BuiltinKind.Pushd => new(EvaluateBuiltinPushdAsync(byteOperands, commandVars, bindings, builtinScope.Context, false)),
                BuiltinKind.Popd => new(EvaluateBuiltinPopdAsync(byteOperands, commandVars, bindings, builtinScope.Context, false)),
                BuiltinKind.Caller => new(EvaluateBuiltinCallerAsync(byteOperands, commandVars, builtinScope.Context, false)),
                BuiltinKind.Hash => new(EvaluateBuiltinHashAsync(byteOperands, builtinScope.Context)),
                _ => throw new InvalidOperationException($"Builtin '{commandName}' has no evaluator dispatch.")
            };

        async ValueTask<EvaluationResult> CompleteBuiltinBodyAsync(
            ValueTask<EvaluationResult> body, PreparedCommand.Executable executable, ScopedEvaluation builtinScope)
        {
            var builtinResult = await body.ConfigureAwait(false);
            if (_state.PendingTraceDescriptor.HasValue)
                await ApplyTraceDescriptorAsync(builtinScope).ConfigureAwait(false);
            if (directPipelineStage && executable.Completion == CommandCompletion.Continue
                && builtinResult.Flow is FlowControlKind.None or FlowControlKind.Return)
                builtinResult = await RunExitTrapAsync(builtinScope with { Variables = commandVars }, builtinResult)
                    .ConfigureAwait(false);
            return builtinResult;
        }

        async ValueTask<EvaluationResult> InvokeHostAsync(PreparedCommand.Executable executable, ShellValue? argumentZero)
        {
            var invocationScope = SelectInvocationScope();
            if (!TryBuildFunctionExports(out var functions, out var functionImports))
            {
                await ReportExpansionDiagnosticAsync(ShellValue.FromText(commandName), ShellValue.FromText("exported function limit exceeded"))
                    .ConfigureAwait(false);
                return FinalizeResult(EvaluationResult.FromExitCode(1), false);
            }
            var inheritedDescriptors = CollectDescriptorsAvailable();
            var adjustment = executable.ExecutionOptions switch
            {
                null when terminalLaunch && preparedLaunchEnvironment == null
                    => PrepareReplacementShellLevel(scope.Variables, prefixNames, beforeRedirections: false),
                { ClearEnvironment: false } when _state.CommandLaunchEnvironment != EvaluationState.LaunchEnvironment.Parenthesized
                    => PrepareReplacementShellLevel(commandVars, prefixes: null, beforeRedirections: false),
                _ => default
            };
            var publication = preparedExports;
            var environment = executable.ExecutionOptions is { ClearEnvironment: true }
                ? [] : preparedLaunchEnvironment
                    ?? BuildExportedEnvironment(commandVars, scope.Context, Memory.Workspace, adjustment.Export, out publication);
            publication.Prepare(Memory);
            var commandInvocation = BashCommandInheritance.CreateInheritedCommand(
                commandName,
                argumentZero,
                byteOperands,
                _state.CurrentDirectory,
                environment,
                GetStdInDescriptor(),
                GetStdOutDescriptor(),
                GetStdErrDescriptor(),
                ref inheritedDescriptors,
                CaptureDescriptorBindings().Bindings,
                functions,
                functionImports,
                executable.Completion == CommandCompletion.ExitEvaluation ? _state.CurrentShellIdentity : null);
            var execution = await ExecuteRunCommandAsync(commandInvocation, invocationScope,
                executable.Completion == CommandCompletion.ExitEvaluation,
                deferredLevel?.Diagnostic ?? adjustment.Diagnostic, deferredLevel?.Descriptor).ConfigureAwait(false);
            if (execution is not CommandExecutionResult.NotFound)
                publication.Publish();
            else if (commandName.Contains('/'))
                publication.LineNumber.Publish();
            var commandResult = FinalizeResult(
                    EvaluationResult.FromExitCode(execution.ShellExitCode),
                    false);
            if (executable.Completion == CommandCompletion.ExitEvaluation
                && execution is CommandExecutionResult.NotFound or CommandExecutionResult.NotExecutable)
            {
                if (ReturnsFromFailedExec)
                    return commandResult;
                // Name lookup fails before exec resets traps; explicit paths reach the exec attempt with traps reset.
                if (!commandName.Contains('/'))
                {
                    using var bindings = prefixNames == null ? null
                        : new Variables.CommandBindings(scope.Variables, commandVars, prefixNames,
                            _state.SuppressTemporaryLookup, Memory, _cancellationToken);
                    bindings?.ActivateGlobIgnorePrefix();
                    commandResult = await RunExitTrapAsync(scope, EvaluationResult.Exit(commandResult.ExitCode)).ConfigureAwait(false);
                }
            }
            return CompleteCommandResult(commandResult, executable.Completion, commandInvoked: true);
        }

        static ReadOnlyMemory<byte> TakeEchoContent(ref ReadOnlyMemory<byte> content)
        {
            var prepared = content;
            content = default;
            return prepared;
        }

        ShellValue PrepareExecArgumentZero(ExecOptions options, string defaultName)
        {
            var name = options.ArgumentZero ?? ShellValue.FromText(defaultName);
            if (!options.Login)
                return name;
            Memory.Charge(checked(4L * (1L + name.Bytes.Length)));
            return ShellValue.FromBytes(ByteMemoryBuilder.CreateUnaccounted(name.Bytes.Length + 1)
                .Append((byte)'-').Append(name.Bytes).ToMemory());
        }

        ScopedEvaluation ForkExecScope(ScopedEvaluation source, ShellValue name)
        {
            var (variables, context) = source.ForkBindings(_state);
            variables.ArgumentZero = name;
            return source with { Variables = variables, Context = context };
        }

        EvaluationState.FunctionExportClear? ClearExecExports(ScopedEvaluation executionScope, Variables commandVariables)
        {
            // Prepare the fork's visible and saved bindings before updating the function namespace.
            ClearExports(commandVariables);
            if (!ReferenceEquals(commandVariables, executionScope.Variables))
                ClearExports(executionScope.Variables);
            for (var prefix = executionScope.Context.GlobalPrefixes; prefix != null; prefix = prefix.Enclosing)
                ClearExports(prefix.Saved);
            for (var frame = executionScope.Context.FunctionContext; frame != null; frame = frame.Enclosing)
            {
                if (frame.Locals.SavedBindings is { } locals)
                    ClearExports(locals);
                if (frame.PrefixBindings is { } functionBindings)
                    ClearExports(functionBindings.SavedVariables);
            }

            return _state.BeginClearFunctionExports(Memory, _cancellationToken);

            void ClearExports(Variables variables) => variables.ClearExportAttributes(Memory, _cancellationToken);
        }

        bool TryBuildFunctionExports(out IReadOnlyList<ExportedFunction> exports,
            out BashCommandInheritance.FunctionImports? imports)
        {
            exports = [];
            imports = null;
            if (preparation is PreparedCommand.Executable { ExecutionOptions.ClearEnvironment: true })
                return true;
            var selected = _state.GetExportedFunctions(Memory);
            if (selected.IsEmpty)
                return true;
            Memory.Charge(checked(MemoryCapacity.ArrayBackingBytes<ExportedFunction>(selected.Length)
                + MemoryCapacity.ArrayBackingBytes<FunctionBinding>(selected.Length)));
            var result = new ExportedFunction[selected.Length];
            var owners = new FunctionBinding[selected.Length];
            exportOwners = owners;
            BashCommandInheritance.ImportEntry[]? entries = selected.Length > 1 ? CreateImportEntries(selected.Length) : null;
            var remaining = ExportedFunction.MaximumSourceBytes;
            for (var index = 0; index < selected.Length; index++)
            {
                var function = selected[index];
                function.Retain();
                owners[retainedExportCount++] = function;
                if (!function.TryGetExport(remaining, out result[index], out var hasDecodedNulCapture)) return false;
                if (hasDecodedNulCapture && entries == null)
                    entries = CreateImportEntries(selected.Length);
                if (entries != null)
                    entries[index] = new BashCommandInheritance.ImportEntry(index, hasDecodedNulCapture ? function.Definition.Name : null);
                remaining -= result[index].Source.Length;
            }
            if (entries != null)
            {
                if (entries.Length > 1)
                    _state.SortFunctionImports(entries, Memory);
                imports = new BashCommandInheritance.FunctionImports(result, entries);
            }
            exports = result;
            return true;

            BashCommandInheritance.ImportEntry[] CreateImportEntries(int count)
            {
                Memory.Charge(checked(32L + MemoryCapacity.ArrayBackingBytes<BashCommandInheritance.ImportEntry>(count)));
                return new BashCommandInheritance.ImportEntry[count];
            }
        }

        async ValueTask<int?> PrepareAssignmentsAsync(Variables.PreparedPrefixNames prefixNames, MemoryCapacity prefixCollections)
        {
            // Copy reached bindings only; actual RHS writes still use the existing caller target.
            commandVars = global::Lokad.Bash.Evaluation.Variables.CreateCommandScope(
                scope.Variables, Memory, _cancellationToken, prefixCollections);
            var assignmentScope = scope with
            {
                Variables = commandVars,
                ExpansionWriteTarget = new ScopedEvaluation.ExpansionBindings(scope.Variables, prefixNames)
                    { PreparingPrefixes = true, CapturesPreparedPrefixes = true }
            };
            foreach (var assignment in assignments)
            {
                // Element prefixes are invalid identifiers, even before expanding their operands.
                if (assignment.Target.AsSpan().Contains((byte)'['))
                {
                    await ReportInvalidElementPrefixAsync(assignment.Target, assignmentScope).ConfigureAwait(false);
                    continue;
                }

                var target = assignment.PreparedScalarName ?? await DecodeExpandedValueAsync(assignment.Target.ToValue())
                    .ConfigureAwait(false);
                if (_state.TryConsumeExpansionError(out var error))
                    return error;

                // Select before RHS effects: unset and element namerefs are shadowed, not followed.
                var resolvedPrefix = commandVars.TryResolveReadBinding(target, out var prefixBinding);
                var circularPrefix = !resolvedPrefix;
                if (circularPrefix)
                    await ReportCircularNameReferenceAsync(target, assignmentScope).ConfigureAwait(false);
                var projectedPrefix = resolvedPrefix && prefixBinding.IsArrayNameref;
                var unresolvedProjection = projectedPrefix
                    && (!WordExpansion.TryFollowArrayNamerefProjections(ref prefixBinding, assignmentScope,
                        BindingResolution.Referent, WordExpansion.MissingProjectedLiteral.RetainNameref) || prefixBinding.IsArrayNameref);
                var elementNameref = resolvedPrefix && prefixBinding.Reference.Kind != VariableReferenceKind.Name;
                var shadowNameref = resolvedPrefix
                    && (unresolvedProjection || prefixBinding.IsUnsetNameref || prefixBinding.TryGetInvalidNameref(out _));
                BindingName selectedName = resolvedPrefix ? prefixBinding.Name : target;
                if (elementNameref && commandVars.TryResolveBinding(target, selectOwner: null,
                        BindingResolution.LastNameref, out var elementAlias))
                    selectedName = elementAlias.Name;
                commandVars.RefreshBashCommandBinding(selectedName);
                // Readonly belongs to the selected binding, not a reference followed to reach it.
                if (commandVars.IsReadonlyBinding(selectedName))
                {
                    await ReportCommandDiagnosticAsync([assignment.Target.ToValue()],
                        [ShellValue.FromText("readonly variable")], scope).ConfigureAwait(false);
                    continue;
                }

                ShellValue value;
                if (assignment.ArrayValues is { } compoundValues)
                {
                    // A compound prefix is scalar parenthesized text, unlike an assignment-only array.
                    value = await ExpandCompoundPrefixAsync(compoundValues).ConfigureAwait(false);
                }
                else
                {
                    value = await WordExpansion.ExpandAssignmentValueAsync(assignment.Value, assignmentScope).ConfigureAwait(false);
                }

                if (_state.TryConsumeExpansionError(out error))
                    return error;
                var traceValue = value;

                BindingName name = elementNameref || shadowNameref ? target : selectedName;
                if (elementNameref || shadowNameref || circularPrefix)
                {
                    if (assignment.Operator == AssignmentOperator.Append)
                    {
                        // += reads the selected binding after RHS effects, without following a newly initialized nameref.
                        var previous = elementNameref ? prefixBinding.Reference.ToValue(Memory)
                            : commandVars.TryGetNameref(prefixBinding.Name, out var reference) ? reference : ShellValue.Empty;
                        value = WordExpansion.AppendAssignmentValue(previous, value, assignmentScope);
                    }
                    commandVars.SetTemporaryScalar(name, value);
                }
                else
                {
                    commandVars.InitializeCallerArgumentSnapshot(name, Memory);
                    if (assignment.Operator == AssignmentOperator.Append)
                    {
                        var hasPrevious = commandVars.TryGetExpansionValue(name, out var previous);
                        if (commandVars.IsIntegerBinding(name))
                        {
                            var integer = await WordExpansion.EvaluateIntegerAssignmentAsync(
                                value, hasPrevious ? previous : null, assignmentScope, ShellValue.Empty).ConfigureAwait(false);
                            if (!integer.HasValue)
                                return _state.TryConsumeExpansionError(out error) ? error : 1;
                            value = integer.Value;
                        }
                        else if (hasPrevious)
                            value = WordExpansion.AppendAssignmentValue(previous, value, assignmentScope);
                    }

                    var assigned = projectedPrefix && !name.IsIdentifier
                        ? commandVars.TrySetResolvedPrefixScalar(name, value, Memory, assignment.Operator)
                        : commandVars.TrySetScalar(name, value, Memory, assignment.Operator);
                    if (!assigned)
                    {
                        if (commandVars.IsReadonly(name))
                            await ReportCommandDiagnosticAsync([assignment.Target.ToValue()],
                                [ShellValue.FromText("readonly variable")], scope).ConfigureAwait(false);
                        else
                            commandAssignmentsSuccessful = false;
                        continue;
                    }
                }

                prefixCollections.PrepareSetCapacity(prefixNames, name, global::Lokad.Bash.Evaluation.Variables.BindingNameSetEntryBytes);
                if (prefixNames.Add(name) && declarationPrefixOrder != null)
                {
                    Memory.PrepareListCapacity(declarationPrefixOrder, 1);
                    declarationPrefixOrder.Add(name);
                }
                // Append preparation can use the previous binding's attributes. The temporary value drops them.
                commandVars.UpdateBindingAttributes(name, BindingAttributes.Exported,
                    BindingAttributes.Integer | BindingAttributes.Case, storeUnchanged: true);
                if (name == global::Lokad.Bash.Evaluation.Variables.TraceDescriptorName)
                    await RefreshTraceDescriptorAsync(commandVars, GetTraceDescriptorDiagnosticPrefix(scope)).ConfigureAwait(false);
                if (Tracing)
                {
                    await TraceAssignmentAsync(assignment.Target.Bytes, assignment.Operator, traceValue, assignmentScope).ConfigureAwait(false);
                    if (_state.HasPendingExpansionError)
                        return 1;
                }
                if (name == global::Lokad.Bash.Evaluation.Variables.GlobIgnoreName
                    && preparation is not PreparedCommand.Executable
                        { Resolution: CommandResolution.Host, Completion: CommandCompletion.Continue }
                    && commandVars.TryGetExpansionValue(name, out var selected))
                {
                    // A later RHS or redirection uses the temporary filter. The binding is still staged.
                    _state.PrepareGlobIgnorePrefix(selected, Memory);
                    await FlushGlobIgnoreDiagnosticsAsync().ConfigureAwait(false);
                    if (HasFatalGlobIgnoreSyntax)
                        return 2;
                }
            }
            return null;

            async Task<ShellValue> ExpandCompoundPrefixAsync(IReadOnlyList<CompoundArrayItem> words)
            {
                var prefixScope = assignmentScope with { CompoundPrefixItems = words };
                var length = 2L;
                var firstStaged = 0;
                for (; firstStaged < words.Count && prefixScope.CanExpand
                    && words[firstStaged].Word.LiteralFields is { } literal; firstStaged++)
                {
                    CheckCancellation();
                    length += ExpandedWord.GetJoinedValueLength(literal) + (firstStaged == 0 ? 0L : 1L);
                }

                using var itemMemory = new MemoryCapacity(Memory.Budget, 0);
                var items = new List<IReadOnlyList<ExpandedWord>>();
                for (var index = firstStaged; index < words.Count; index++)
                {
                    // The enclosing await reports any limit once, before active redirections unwind.
                    var expanded = await WordExpansion.ExpandWithoutBraceAsync(
                        words[index].Word, prefixScope, allowWordSplitting: false, ExpansionPurpose.CompoundPrefix,
                        TildeExpansion.None)
                        .ConfigureAwait(false);
                    if (_state.HasPendingExpansionError)
                        return ShellValue.Empty;

                    // Even a group with no fields occupies its source item's place in the prefix text.
                    length += ExpandedWord.GetJoinedValueLength(expanded) + (index == 0 ? 0L : 1L);
                    Memory.PrepareListCapacity(itemMemory, items, 1);
                    items.Add(expanded);
                }

                // Copy the segments, parentheses and separators straight into the budgeted result.
                if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
                    throw new ByteMemoryBuilder.LimitExceededException();
                Memory.Charge(checked(4L * length));
                var joined = new byte[(int)length];
                joined[0] = (byte)'(';
                joined[^1] = (byte)')';
                var destination = joined.AsSpan(1, joined.Length - 2);
                for (var index = 0; index < words.Count; index++)
                {
                    if (index > 0)
                    {
                        destination[0] = (byte)' ';
                        destination = destination[1..];
                    }
                    var fields = index < firstStaged
                        ? words[index].Word.LiteralFields ?? throw new InvalidOperationException("Expected frozen compound prefix fields.")
                        : items[index - firstStaged];
                    destination = ExpandedWord.CopyJoinedValueTo(fields, destination);
                }
                return ShellValue.FromBytes(joined);
            }
        }

        async Task<EvaluationResult> FailPreparationAsync(int exitCode)
        {
            var result = FinalizeResult(
                    EvaluationResult.FromExitCode(exitCode),
                    false);
            return CompleteCommandResult(result, preparation.Completion, commandInvoked: false);
        }

        async Task ExpandArgumentTailAsync(CommandWords words, int start, bool scanPwdOptions)
        {
            MemoryCapacity? fieldMemory = null;
            List<ShellValue>? fields = null;
            try
            {
                for (var index = start; index < words.Count && scope.CanExpand; index++)
                {
                    CheckCancellation();
                    var word = words[index];
                    ShellValue? singleArgument = null;
                    if (GetLiteralWithoutGlob(word) is { } literal)
                        singleArgument = literal.ToValue(Memory);
                    else if (WordExpansion.TryGetStandaloneQuotedName(word, out var name, out var preparedName)
                        && scope.Variables.TryReadPlainScalar(preparedName ?? name.ToUtf8String(), out var scalar))
                        singleArgument = RetainOperandValue(scalar, out _);
                    if (singleArgument is { } argument)
                    {
                        lastArgument = argument;
                        if (declaration == null)
                            AppendTraceWord(trace, lastArgument);
                        if (scanPwdOptions && !pwdOptions.Finished)
                            pwdOptions.Read(lastArgument);
                        continue;
                    }

                    fieldMemory ??= new MemoryCapacity(Memory.Budget, 0);
                    fields ??= [];
                    await AppendOperandValuesAsync(word, scope, fields, fieldMemory).ConfigureAwait(false);
                    if (_state.HasPendingExpansionError)
                        break;
                    if (fields.Count != 0)
                        lastArgument = fields[^1];
                    if (declaration == null)
                        AppendTraceWords(trace, fields, 0);
                    if (scanPwdOptions && !pwdOptions.Finished)
                    {
                        foreach (var field in fields)
                        {
                            pwdOptions.Read(field);
                            if (pwdOptions.Finished)
                                break;
                        }
                    }
                    fields.Clear();
                }
            }
            finally { fieldMemory?.Dispose(); }
        }
    }

    private static bool RequiresCommandlessRedirectionIsolation(Redirection redirection) =>
        redirection.VariableName.Length != 0
        || (redirection.FileDescriptor ?? redirection.DefaultFileDescriptor) == 0
            && (redirection.Kind is RedirectionKind.Input or RedirectionKind.InputOutput
                    or RedirectionKind.CloseInput or RedirectionKind.CloseOutput
                || redirection.Kind is RedirectionKind.DuplicateInput or RedirectionKind.DuplicateOutput
                    && !redirection.TryGetLiteralDescriptor(out _));

    private ScopedEvaluation IsolateRedirectionBindings(SimpleCommand simpleCommand, ScopedEvaluation scope)
    {
        foreach (var redirection in simpleCommand.Redirections)
        {
            // Include generated and apparently read-only syntax. Literal targets need no variable owner.
            if (redirection.VariableName.Length != 0 || redirection.Target.Parts.Any(static part =>
                part is CommandSubstitutionWordPart || part is SourceWordPart source
                && (source.Kind == WordPartKind.Unquoted && source.Source.AsSpan().Contains((byte)'{')
                    || source.Source.AsSpan().IndexOfAny((byte)'$', (byte)'`') >= 0)))
            {
                var (variables, context) = scope.Context.ForkForRedirections(scope.Variables, Memory, _cancellationToken);
                return scope with { Variables = variables, Context = context, ExpansionWriteTarget = null, SelectorBindings = null };
            }
        }
        return scope;
    }

    private ValueTask<EvaluationResult> CompleteSimpleCommandAsync(
        EvaluationResult result, OperationError? closeError, ShellValue last,
        in ScopedEvaluation scope, bool reachedCommand, bool publishStatus)
    {
        return closeError.HasValue
            ? ReportCloseAndCompleteAsync(result, closeError.Value, last, scope, reachedCommand, publishStatus)
            : CompleteArgument(result, last, scope, reachedCommand, publishStatus);

        async ValueTask<EvaluationResult> ReportCloseAndCompleteAsync(EvaluationResult current, OperationError error,
            ShellValue value, ScopedEvaluation active, bool reached, bool publish)
        {
            current = await ApplyCloseErrorAsync(current, error).ConfigureAwait(false);
            return await CompleteArgument(current, value, active, reached, publish).ConfigureAwait(false);
        }

        ValueTask<EvaluationResult> CompleteArgument(EvaluationResult current, ShellValue value,
            in ScopedEvaluation active, bool reached, bool publish)
        {
            if (!reached || current.Flow == FlowControlKind.Exit)
                return new(PublishSimpleCommandStatus(current, active, publish));
            CheckCancellation();
            return active.Variables.HasOwnedLastArgument(value)
                ? new(PublishAfterBinding(current, active, publish)) : BindAndCompleteAsync(current, value, active, publish);
        }

        async ValueTask<EvaluationResult> BindAndCompleteAsync(EvaluationResult current, ShellValue value,
            ScopedEvaluation active, bool publish)
        {
            await BindLastArgumentAsync(value, active).ConfigureAwait(false);
            return PublishAfterBinding(current, active, publish);
        }

        EvaluationResult PublishAfterBinding(EvaluationResult current, in ScopedEvaluation active, bool publish)
        {
            if (_state.TryConsumeExpansionError(out var status))
                current = FinalizeResult(EvaluationResult.FromExitCode(status), negated: false);
            return PublishSimpleCommandStatus(current, active, publish);
        }
    }

    private async Task BindLastArgumentAsync(ShellValue value, ScopedEvaluation scope)
    {
        var variables = scope.Variables;
        var name = global::Lokad.Bash.Evaluation.Variables.LastArgumentName;
        if (variables.IsReadonly(name))
        {
            var subject = !variables.IsReadonlyBinding(name)
                && variables.TryResolveBinding(name, selectOwner: null, out var binding) ? binding.Name : name;
            await ReportExpansionDiagnosticAsync(GetDiagnosticName(subject), ShellValue.FromText("readonly variable"))
                .ConfigureAwait(false);
            return;
        }

        // The retained value can outlive the command unit and its syntax owner.
        if (!value.IsEmpty && !value.TryGetCompactArrayCapacity(out _))
        {
            Memory.Charge(MemoryCapacity.ArrayBackingBytes<byte>(value.Bytes.Length));
            value = ShellValue.FromBytes(value.Bytes.ToArray());
        }
        Memory.PrepareRetainedStorage(160 + global::Lokad.Bash.Evaluation.Variables.EstimateValueBytes(value));
        if (variables.TrySetLastArgumentScalar(value))
            return;

        var target = await WordExpansion.ResolveBuiltinReferenceAsync(
            VariableReference.ForName(name), scope, variables, variables).ConfigureAwait(false);
        if (target != null && await target.AssignValueAsync(scope, name, value, AssignmentOperator.Replace)
                .ConfigureAwait(false) is not null)
            variables.SetExported(target.Name, false);
    }

    private EvaluationResult PublishSimpleCommandStatus(EvaluationResult result, in ScopedEvaluation scope, bool publishStatus)
    {
        // A return unwinds to its caller before publishing the invocation status.
        if (publishStatus && result.Flow is not (FlowControlKind.Exit or FlowControlKind.Return))
            scope.Variables.SetPipelineStatus(result.ExitCode, scope.Context, _cancellationToken);
        return result;
    }

    private (IReadOnlyList<Word> Words, IReadOnlyList<AssignmentWord> Assignments) SelectKeywordAssignments(SimpleCommand simpleCommand)
    {
        var source = simpleCommand.Words;
        var prefixes = simpleCommand.Assignments;
        List<Word>? operands = null;
        List<AssignmentWord>? selected = null;
        for (var index = 1; index < source.Count; index++)
        {
            CheckCancellation();
            var word = source[index];
            if (simpleCommand.DeclarationAssignments.TryGetValue(word, out var assignment)
                || AssignmentWord.TrySplitScalar(word, Memory.Workspace, out assignment)
                || Tokenizer.TryReadKeywordArrayAssignment(word, simpleCommand.KeywordArraySources, Memory.Workspace,
                    ExtendedQuotesDisabled, out assignment))
            {
                if (selected == null)
                {
                    selected = [];
                    Memory.PrepareListCapacity(selected, checked(prefixes.Count + 1));
                    selected.AddRange(prefixes);
                    operands = [];
                    Memory.PrepareListCapacity(operands, index);
                    for (var before = 0; before < index; before++)
                        operands.Add(source[before]);
                }
                else
                    Memory.PrepareListCapacity(selected, 1);
                selected.Add(assignment);
            }
            else if (operands != null)
            {
                Memory.PrepareListCapacity(operands, 1);
                operands.Add(word);
            }
        }
        return (operands ?? source, selected ?? prefixes);
    }

    // Capture the first surviving command field, retaining other fields without replaying their expansion.
    private ValueTask<CommandWords> ExpandCommandNameAsync(IReadOnlyList<Word> source, in ScopedEvaluation scope)
    {
        // A prepared field can stay in its original word unless pathname expansion can replace it.
        if (source.Count == 0 || GetLiteralWithoutGlob(source[0]) != null)
            return ValueTask.FromResult(new CommandWords(source));
        return ExpandCommandNameFieldsAsync(source, scope);
    }

    private async ValueTask<CommandWords> ExpandCommandNameFieldsAsync(IReadOnlyList<Word> source, ScopedEvaluation scope)
    {
        using var fieldMemory = new MemoryCapacity(Memory.Budget, 0);
        var fields = new List<ShellValue>();
        for (var index = 0; index < source.Count; index++)
        {
            await AppendOperandValuesAsync(source[index], scope, fields, fieldMemory).ConfigureAwait(false);
            if (_state.HasPendingExpansionError)
                break;
            if (fields.Count == 0)
                continue;
            return new CommandWords(source, index + 1, CaptureLiteralWords(CollectionsMarshal.AsSpan(fields), first: null));
        }
        return new CommandWords([]);
    }

    private async ValueTask<DirectAssignmentResult> ApplyDirectAssignmentAsync(
        AssignmentWord assignment, SimpleCommand simpleCommand, ScopedEvaluation scope)
    {
        if (assignment.ArrayValues is not { } items)
        {
            var value = await WordExpansion.ExpandAssignmentValueAsync(assignment.Value, scope).ConfigureAwait(false);
            if (_state.HasPendingExpansionError)
                return DirectAssignmentResult.Failed;
            if (Tracing)
            {
                await TraceAssignmentAsync(assignment.Target.Bytes, assignment.Operator, value, scope).ConfigureAwait(false);
                if (_state.HasPendingExpansionError)
                    return DirectAssignmentResult.Failed;
            }
            if (!await WordExpansion.TryAssignAsync(assignment, value, scope, simpleCommand).ConfigureAwait(false))
                return DirectAssignmentResult.Failed;
            if (_state.PendingTraceDescriptor.HasValue)
                await ApplyTraceDescriptorAsync(scope).ConfigureAwait(false);
            return DirectAssignmentResult.Assigned;
        }

        if (!VariableReference.TryParse(assignment.Target, Memory, out var compoundTarget))
            return DirectAssignmentResult.Failed;
        var variables = scope.Variables;
        scope.ExposeCaptureAssignment(compoundTarget.Name);
        var name = variables.ResolveNamerefName(compoundTarget.Name);
        if (compoundTarget.Kind != VariableReferenceKind.Name || !name.IsIdentifier)
        {
            await ReportAssignmentTargetFailureAsync(assignment.Target.ToValue(), "cannot assign list to array member", scope)
                .ConfigureAwait(false);
            return DirectAssignmentResult.Failed;
        }
        var destination = new VariableBinding(VariableReference.ForName(name), variables);
        var createsGlobalArray = false;
        if (destination.IsArrayNameref)
        {
            var selected = await SelectArrayNamerefDestinationAsync(name, compoundTarget.Name, scope).ConfigureAwait(false);
            if (selected is not { } target)
                return DirectAssignmentResult.Failed;
            (destination, createsGlobalArray) = target;
        }
        destination.Owner.InitializeCallerArgumentSnapshot(destination.Name, Memory);
        if (destination.Owner.IsReadonly(destination.Name))
        {
            await ReportAssignmentTargetFailureAsync(assignment.Target.ToValue(), "readonly variable", scope).ConfigureAwait(false);
            return DirectAssignmentResult.Failed;
        }
        if (destination.Owner.IsCallerArray(destination.Name))
            return scope.Variables.HasActiveCallerFunction ? DirectAssignmentResult.DiscardUnit : DirectAssignmentResult.Failed;
        if (!await ValidateCompoundInitializerCapturesAsync(items, scope).ConfigureAwait(false))
            return DirectAssignmentResult.Failed;

        var kind = !createsGlobalArray && destination.Owner.AssociativeArrays.ContainsKey(destination.Name)
            ? ArrayKind.Associative : ArrayKind.Indexed;
        if (Tracing)
        {
            await TraceCompoundAssignmentAsync(assignment, scope).ConfigureAwait(false);
            if (_state.HasPendingExpansionError)
                return DirectAssignmentResult.Failed;
        }
        return await ExpandAndApplyCompoundArrayItemsAsync(
            destination, kind, createsGlobalArray ? AssignmentOperator.Replace : assignment.Operator, items,
            AssignmentContext.Direct, scope, scope, compoundTarget.Name, initializeReadonly: false).ConfigureAwait(false)
            ? DirectAssignmentResult.Assigned : DirectAssignmentResult.Failed;
    }

    private async Task<(VariableBinding Binding, bool CreatesGlobalArray)?> SelectArrayNamerefDestinationAsync(
        BindingName initial, BindingName source, ScopedEvaluation scope)
    {
        var variables = scope.Variables;
        var binding = new VariableBinding(VariableReference.ForName(initial), variables);
        if (!WordExpansion.TryFollowArrayNamerefProjections(ref binding, scope, BindingResolution.Referent,
                WordExpansion.MissingProjectedLiteral.RetainNameref))
        {
            await ReportCircularNameReferenceAsync(source, scope).ConfigureAwait(false);
            SetFatalExpansionError(ExpansionFailureKind.AssignmentTarget);
            return null;
        }
        if (binding.IsArrayNameref && variables.GetArrayMetadata(binding.Name) is { } array)
        {
            if (!array.IsInitialized)
                return await DetachAsync(binding).ConfigureAwait(false) ? (binding, false) : null;

            var spelling = array.Kind == ArrayKind.Indexed
                ? WordExpansion.GetIndexedArrayNamerefSpelling(array.MaxIndex)
                : binding.Name.ToValue();
            if (spelling.IsEmpty)
                return (new VariableBinding(VariableReference.ForName(source),
                    scope.Context.GetGlobalBindingOwner(source, variables)), true);
            await ReportInvalidNamerefElementTargetAsync(spelling, scope).ConfigureAwait(false);
            return null;
        }

        if (binding.IsUnsetNameref)
            return await DetachAsync(binding).ConfigureAwait(false) ? (binding, false) : null;
        if (binding.TryGetInvalidNameref(out var invalid) || binding.Reference.Kind != VariableReferenceKind.Name)
        {
            var subject = binding.Reference.Kind == VariableReferenceKind.Name ? invalid : binding.Reference.ToValue(Memory);
            await ReportInvalidNamerefElementTargetAsync(subject, scope).ConfigureAwait(false);
            return null;
        }
        return (binding, false);

        async Task<bool> DetachAsync(VariableBinding selected)
        {
            await ReportRemovingNamerefAsync(source, GetCommandDiagnosticPrefix(scope)).ConfigureAwait(false);
            if (!scope.CanExpand)
                return false;
            // The unassigned array loses the flag even if readonly rejects the later write.
            if (selected.IsArrayNameref)
                variables.UpdateBindingAttributes(selected.Name, BindingAttributes.None, BindingAttributes.ArrayNameref);
            else
                variables.TryRemoveNamerefAttribute(selected.Name);
            return true;
        }
    }

    private EvaluationResult CompleteCommandResult(
        EvaluationResult result,
        CommandCompletion completion,
        bool commandInvoked)
    {
        if (completion != CommandCompletion.ExitEvaluation)
            return result;
        _state.ExitedThroughExec |= commandInvoked;
        return EvaluationResult.Exit(result.ExitCode);
    }

    private CommandResolution ResolveCommandName(ShellValue commandName, CommandLookupMode lookupMode,
        BuiltinRegistration? preparedBuiltin = null)
    {
        if ((preparedBuiltin == null || _state.MightShadowBuiltin(preparedBuiltin.Kind))
            && FindCommandFunction(commandName, lookupMode) is { } function)
            return new CommandResolution.Function(function);

        if (FindCommandBuiltin(commandName, lookupMode, preparedBuiltin) is { } builtin)
            return builtin.Resolution;

        return CommandResolution.Host.Instance;
    }

    private FunctionBinding? FindCommandFunction(ShellValue name, CommandLookupMode lookupMode) =>
        lookupMode == CommandLookupMode.Normal && _state.TryGetFunction(name, out var function)
            ? function : null;

    private static BuiltinRegistration? FindCommandBuiltin(ShellValue name, CommandLookupMode lookupMode,
        BuiltinRegistration? preparedBuiltin = null) =>
        lookupMode == CommandLookupMode.HostOnly ? null : preparedBuiltin ?? BuiltinClassification.FindRegistration(name.Bytes.Span);

    /// <summary>
    /// Opens a lexical redirection scope and records ownership of every descriptor it creates.
    /// The command's execution policy determines which bindings can reach the enclosing scope.
    /// </summary>
    private ValueTask<RedirectionScope> OpenRedirectionScopeAsync(
        IReadOnlyList<Redirection> redirections,
        in ScopedEvaluation scope,
        RedirectionPersistence persistence,
        RedirectionLifetime lifetime,
        RedirectionOrigin origin,
        bool reportMoveRestorationFailure) =>
        redirections.Count == 0 ? ValueTask.FromResult(InactiveRedirectionScope)
            : OpenNonEmptyRedirectionScopeAsync(redirections, scope, persistence, lifetime, origin, reportMoveRestorationFailure);

    private async ValueTask<RedirectionScope> OpenNonEmptyRedirectionScopeAsync(
        IReadOnlyList<Redirection> redirections,
        ScopedEvaluation scope,
        RedirectionPersistence persistence,
        RedirectionLifetime lifetime,
        RedirectionOrigin origin,
        bool reportMoveRestorationFailure)
    {
        if (_state.CurrentRedirectionTable == null)
            throw new InvalidOperationException("Redirection setup requires an enclosing descriptor table.");
        if (_state.HasOption(ShellOption.VarRedirClose))
            persistence &= ~RedirectionPersistence.Allocations;
        // Setup before an expanded here-document can survive recovery in the same shell.
        var tracksReplacements = lifetime == RedirectionLifetime.Evaluation
            || (persistence & RedirectionPersistence.Moves) != 0 && !ReaderErrexitEnabled(scope)
            && HasExpandableDocumentAfterFirstRedirection();
        var evaluation = new RedirectionEvaluation(redirections, CaptureDescriptorBindings().Fork(), origin,
            tracksReplacements, reportMoveRestorationFailure);
        // Expose the table as setup advances, so later target expansions and their substitutions
        // inherit earlier redirections. Descriptor ownership is finalized after setup succeeds.
        _state.PushRedirectionTable(evaluation.DescriptorTable, evaluation.OpenedDescriptors, evaluation.TouchedDescriptors, Memory);
        var suppressedLookup = _state.SuppressTemporaryLookup;
        try
        {
            await evaluation.EvaluateAsync(scope with { AfterPipelineExitReset = true }, persistence).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            try
            {
                if (error is MemoryBudgetExceededException)
                {
                    Memory.ReleaseUnusedCapacity();
                    await ReportMemoryRefusalAsync("shell").ConfigureAwait(false);
                    _state.SetExpansionError(1);
                }
            }
            finally
            {
                await new RedirectionScope(this, active: true, [], evaluation.ConsumedSources)
                    .CloseAsync(operationFailed: true).ConfigureAwait(false);
            }
            if (error is MemoryBudgetExceededException)
                return InactiveRedirectionScope;
            throw;
        }
        finally
        {
            if (evaluation.IsIsolated)
                _state.SuppressTemporaryLookup = suppressedLookup;
        }
        return new RedirectionScope(this, active: true, evaluation.ReplacedHandles, evaluation.ConsumedSources)
        {
            InputOpenFailed = evaluation.InputOpenFailed,
            HasRestorableMappings = evaluation.TouchedDescriptors.Count != 0
        };

        bool HasExpandableDocumentAfterFirstRedirection()
        {
            // A first redirection that fails during expansion has no mapping of its own to preserve.
            for (var index = 1; index < redirections.Count; index++)
                if (redirections[index].Target.Parts.Any(static part => part.Kind == WordPartKind.HereDocument))
                    return true;
            return false;
        }
    }

    internal bool SuppressesTemporaryLookup => _state.SuppressTemporaryLookup;

    internal void ResumeTemporaryLookup() => _state.SuppressTemporaryLookup = false;

    internal IReadOnlyList<FileDescriptor> CollectDescriptorsAvailableToNestedEvaluation() =>
        CollectDescriptorsAvailable().TakeList();

    private DescriptorHandleCollector CollectDescriptorsAvailable()
    {
        var descriptors = new DescriptorHandleCollector(new List<FileDescriptor>(), Memory.Workspace);
        descriptors.Add(_stdIn);
        descriptors.Add(_stdOut);
        descriptors.Add(_stdErr);
        descriptors.Add(GetStdInDescriptor());
        descriptors.Add(GetStdOutDescriptor());
        descriptors.Add(GetStdErrDescriptor());
        descriptors.AddRange(_borrowedDescriptors);
        if (SubshellBorrowedDescriptors is { } borrowedScope)
        {
            foreach (var descriptor in borrowedScope)
                descriptors.Add(descriptor);
        }

        foreach (var descriptor in _state.EnumerateRedirectionHandles())
            descriptors.Add(descriptor);
        return descriptors;
    }

    // Immediate lookup borrows the active mapping, including its access mode.
    private DescriptorBinding ResolveDescriptorBinding(LogicalDescriptor descriptor) =>
        _state.CurrentRedirectionTable?.ResolveBinding(descriptor) ?? CaptureDescriptorBindings().ResolveBinding(descriptor);

    private DescriptorTable.Snapshot CaptureDescriptorBindings() =>
        _state.CurrentRedirectionTable?.Capture()
        ?? DescriptorTable.Snapshot.Standard.WithStandardStreams(
            ResolveEffectiveStdIn(null),
            ResolveEffectiveStdOut(null),
            ResolveEffectiveStdErr(null));

    /// <summary>
    /// Creates the inherited descriptor context for a command substitution, replacing its standard output with
    /// the capture pipe while leaving ownership of every outer descriptor with this evaluation.
    /// </summary>
    /// <param name="stdOut">The command-substitution capture descriptor.</param>
    internal EvaluationDescriptorSetup CreateCommandSubstitutionDescriptorSetup(FileDescriptor stdOut)
    {
        var inherited = CaptureDescriptorBindings();
        var bindings = inherited.WithStandardStreams(inherited.ResolveBinding(LogicalDescriptor.StdIn),
            new DescriptorBinding(stdOut, IsWriteOnly: true), inherited.ResolveBinding(LogicalDescriptor.StdErr));

        var borrowedDescriptors = CollectDescriptorsAvailable();
        bindings.AddReferencedHandlesTo(ref borrowedDescriptors);
        return new EvaluationDescriptorSetup(bindings, borrowedDescriptors.TakeList());
    }

    private FileDescriptor ResolveEffectiveStdIn(FileDescriptor? descriptor) =>
        descriptor ?? _state.GetStdInOverride() ?? _stdIn;

    private FileDescriptor ResolveEffectiveStdOut(FileDescriptor? descriptor) =>
        descriptor ?? _state.GetStdOutOverride() ?? _stdOut;

    private FileDescriptor ResolveEffectiveStdErr(FileDescriptor? descriptor) =>
        descriptor ?? _state.GetStdErrOverride() ?? _stdErr;

    /// <summary>Completes every owned close while preserving an earlier scope failure.</summary>
    internal async Task<OperationError?> CloseDescriptorsAsync(IReadOnlyCollection<FileDescriptor> descriptors, bool operationFailed)
    {
        var failure = new DescriptorCloseResult(true, null, null);
        try
        {
            foreach (var descriptor in descriptors)
            {
                DescriptorCloseResult close;
                try
                {
                    var error = await CloseOwnedDescriptorAsync(descriptor).ConfigureAwait(false);
                    close = new DescriptorCloseResult(error == null, error, null);
                }
                catch (Exception ex)
                {
                    close = new DescriptorCloseResult(false, null, ExceptionDispatchInfo.Capture(ex));
                }
                failure = DescriptorCloseResult.FirstFailure(failure, close);
            }
        }
        finally
        {
            if (ReferenceEquals(descriptors, _descriptorCloseBuffer))
                _descriptorCloseBuffer.Clear();
        }

        if (operationFailed)
            return null;
        failure.Exception?.Throw();
        return failure.Error;
    }

    private IReadOnlyCollection<FileDescriptor> CollectRedirectionDescriptorsToClose(IReadOnlySet<FileDescriptor>? excluded)
    {
        _descriptorCloseBuffer.Clear();
        foreach (var descriptor in _state.EnumerateRedirectionHandles())
            if (_pendingDescriptorCleanup.Contains(descriptor) && excluded?.Contains(descriptor) != true)
                _descriptorCloseBuffer.AddPrepared(descriptor);
        return _descriptorCloseBuffer;
    }

    /// <summary>Reports an expected host failure without unwinding shell control flow.</summary>
    internal Task ReportOperationErrorAsync(OperationError error) =>
        WriteOperationDiagnosticAsync(GetStdErrDescriptor(), "shell: ", path: null, error);

    /// <summary>Writes LF-framed host detail through the supplied descriptor, with an optional path.</summary>
    internal Task WriteOperationDiagnosticAsync(FileDescriptor descriptor, string prefix, string? path, OperationError error) =>
        WriteOperationDiagnosticAsync(descriptor, ShellValue.Empty, prefix, path, error, default);

    internal Task WriteRedirectionOperationDiagnosticAsync(FileDescriptor descriptor, string? path, OperationError error,
        EvaluationContext context)
    {
        var coordinates = context.Coordinates;
        var line = coordinates.RedirectionOpenLine ?? coordinates.Line;
        var prefix = path != null && error.Kind != OperationErrorKind.Unknown
            && (coordinates.Locations != null || context.DiagnosticName.HasValue)
            ? new SyntaxDiagnosticPrefix(context.DiagnosticName, SyntaxDiagnosticOrigin.ScriptLine, line == 0 ? null : line) : default;
        return WriteOperationDiagnosticAsync(descriptor, ShellValue.Empty, string.Empty, path, error, prefix);
    }

    internal Task WriteDescriptorAssignmentErrorAsync(FileDescriptor descriptor, ShellValue variable, EvaluationContext context) =>
        WriteOperationDiagnosticAsync(descriptor, variable, string.Empty, path: null,
            new OperationError("cannot assign fd to variable\n"), GetBuiltinDiagnosticPrefix(context));

    internal async Task WriteBadDescriptorDiagnosticAsync(FileDescriptor descriptor, LogicalDescriptor? label,
        Word? spelling, bool reportDuplication, EvaluationContext context)
    {
        var path = context.DiagnosticName;
        var error = OperationError.BadFileDescriptor;
        if (reportDuplication)
        {
            await WriteOperationDiagnosticAsync(descriptor, ShellValue.Empty, "redirection error: cannot duplicate fd: ", path: null,
                error, new SyntaxDiagnosticPrefix(path, SyntaxDiagnosticOrigin.Script, line: null))
                .ConfigureAwait(false);
        }
        var line = context.Coordinates.RedirectionOpenLine ?? context.Coordinates.Line;
        var prefix = line == 0 ? new SyntaxDiagnosticPrefix(path, SyntaxDiagnosticOrigin.Script, line: null)
            : new SyntaxDiagnosticPrefix(path, SyntaxDiagnosticOrigin.ScriptLine, line);
        if (spelling != null)
            await WriteRedirectionSpellingDiagnosticAsync(descriptor, spelling, ShellValue.FromText(error.MessageWithoutTerminator),
                prefix).ConfigureAwait(false);
        else
            await WriteOperationDiagnosticAsync(descriptor, ShellValue.Empty, string.Empty, label?.ToString() ?? string.Empty,
                error, prefix).ConfigureAwait(false);
    }

    private Task WriteOperationDiagnosticAsync(FileDescriptor descriptor, ShellValue name, string prefix, string? path,
        OperationError error, SyntaxDiagnosticPrefix sourcePrefix) =>
        WriteOperationDiagnosticAsync(descriptor, name, prefix, path, error, sourcePrefix,
            relativeDirectory: null, detailPrefix: string.Empty);

    private async Task<DescriptorWriteResult?> WriteOperationDiagnosticAsync(FileDescriptor descriptor, ShellValue name,
        string prefix, string? path, OperationError error, SyntaxDiagnosticPrefix sourcePrefix, ShellPath? relativeDirectory,
        string detailPrefix)
    {
        var result = await TryWriteOperationDiagnosticAsync(descriptor, name, prefix, path, error, sourcePrefix,
            relativeDirectory, detailPrefix).ConfigureAwait(false);
        if (result == null)
        {
            // The operation already failed. Keep the bounded message on its status and cleanup path.
            await ExecuteWriteAsync(descriptor, ShellDiagnostic.MemoryRefusal).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>Formats directly into the admitted output buffer. A null result means admission refused.</summary>
    private async Task<DescriptorWriteResult?> TryWriteOperationDiagnosticAsync(
        FileDescriptor descriptor, ShellValue name, string prefix, string? path, OperationError error,
        SyntaxDiagnosticPrefix sourcePrefix, ShellPath? relativeDirectory, string detailPrefix)
    {
        var encoding = Utf8Text.StrictUtf8;
        var pathText = path.AsSpan();
        if (relativeDirectory != null && pathText.StartsWith("./", StringComparison.Ordinal))
            pathText = pathText[2..];
        var directoryText = (relativeDirectory?.Path).AsSpan();
        var directoryLength = encoding.GetByteCount(directoryText);
        var separatorLength = relativeDirectory is { IsRoot: false } ? 1 : 0;
        var prefixLength = encoding.GetByteCount(prefix);
        var pathLength = encoding.GetByteCount(pathText);
        var detailPrefixLength = encoding.GetByteCount(detailPrefix);
        var detailLength = encoding.GetByteCount(error.Message.AsSpan());
        var nameLength = name.IsEmpty ? 0 : (long)name.Bytes.Length + 2;
        var length = nameLength + prefixLength + directoryLength + separatorLength + pathLength
            + (path is null ? 0 : 2) + detailPrefixLength + detailLength + sourcePrefix.Length;
        if (!TryReserveDiagnostic(length, out var reservation))
            return null;

        using var memory = reservation;
        using var diagnostic = ByteMemoryBuilder.CreateUnaccounted((int)length);
        sourcePrefix.AppendTo(diagnostic);
        if (!name.IsEmpty)
            diagnostic.Append(name.Bytes).Append(": "u8);
        encoding.GetBytes(prefix.AsSpan(), diagnostic.AppendSpan(prefixLength));
        if (path != null)
        {
            encoding.GetBytes(directoryText, diagnostic.AppendSpan(directoryLength));
            if (separatorLength != 0)
                diagnostic.Append("/"u8);
            encoding.GetBytes(pathText, diagnostic.AppendSpan(pathLength));
            diagnostic.Append(": "u8);
        }
        encoding.GetBytes(detailPrefix.AsSpan(), diagnostic.AppendSpan(detailPrefixLength));
        encoding.GetBytes(error.Message.AsSpan(), diagnostic.AppendSpan(detailLength));
        return await ExecuteWriteAsync(descriptor, diagnostic.ToMemory()).ConfigureAwait(false);
    }

    private async ValueTask<EvaluationResult> ApplyCloseErrorAsync(EvaluationResult result, OperationError? error)
    {
        if (error is not { } failure)
            return result;
        await ReportOperationErrorAsync(failure).ConfigureAwait(false);
        return result.WithExitCode(1);
    }

    internal ValueTask<ShellValue> ExpandWordValueAsync(Word word, ScopedEvaluation scope) =>
        AwaitWordExpansionAsync(WordExpansion.ExpandAsync(word, scope, ExpansionPurpose.Scalar));

    /// <summary>Expands here-input fields under their assembly owner without joining their bytes.</summary>
    internal Task<(IReadOnlyList<ExpandedWord> Fields, int Length)> ExpandHereInputAsync(
        Word word, ScopedEvaluation scope, MemoryCapacity storage)
    {
        return AwaitWordExpansionAsync(ExpandAsync());

        async Task<(IReadOnlyList<ExpandedWord>, int)> ExpandAsync()
        {
            var fields = await WordExpansion.ExpandHereInputAsync(word, scope, storage).ConfigureAwait(false);
            var length = ExpandedWord.GetJoinedValueLength(fields);
            // A single existing value can use its full length. A joined value has the
            // same representational bound as ordinary scalar expansion.
            if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes
                && (length != ByteMemoryBuilder.MaxMemoryBuilderBytes || fields is not [{ Segments.Count: 1 }]))
                throw new ByteMemoryBuilder.LimitExceededException();
            return (fields, (int)length);
        }
    }

    private ExpandedWord? GetLiteralWithoutGlob(Word word) => word.LiteralFields is [var literal]
        && (_state.HasOption(ShellOption.Noglob) || literal.Segments is [{ IsGlobQuoted: true }]
            || !GlobPattern.RequiresExpansion(literal)) ? literal : null;

    private Word[] CaptureLiteralWords(ReadOnlySpan<ShellValue> fields, ShellValue? first)
    {
        var count = checked(fields.Length + (first.HasValue ? 1 : 0));
        Memory.Charge(MemoryCapacity.ArrayBackingBytes<Word>(count));
        var words = new Word[count];
        var index = 0;
        if (first is { } value)
            words[index++] = Capture(value);
        foreach (var field in fields)
            words[index++] = Capture(field);
        return words;

        Word Capture(ShellValue field)
        {
            // The argument borrows the expanded bytes and owns its syntax and cached expansion.
            Memory.Charge(256);
            return new Word([WordPart.FromValue(WordPartKind.SingleQuoted, field)]);
        }
    }

    /// <summary>Expands directly into the command's admitted operand list.</summary>
    private Task AppendOperandValuesAsync(Word word, ScopedEvaluation scope, List<ShellValue> operands) =>
        AppendOperandValuesAsync(word, scope, operands, Memory.Workspace);

    private Task AppendOperandValuesAsync(Word word, ScopedEvaluation scope, List<ShellValue> operands, MemoryCapacity backingOwner)
    {
        if (!scope.CanExpand)
            return Task.CompletedTask;

        // A frozen, non-globbing field already owns its bytes through syntax.
        if (GetLiteralWithoutGlob(word)?.Segments is [var segment])
        {
            CheckCancellation();
            Memory.PrepareListCapacity(backingOwner, operands, 1);
            operands.Add(segment.Content);
            return Task.CompletedTask;
        }

        if (WordExpansion.TryGetStandaloneQuotedName(word, out var name, out var preparedName))
        {
            CheckCancellation();
            BindingName binding = preparedName ?? name.ToUtf8String();
            if (!scope.Variables.TryReadPlainScalar(binding, out var value))
                return AwaitWordExpansionAsync(AppendSelectedQuotedOperandAsync(word, name, binding, scope, operands, backingOwner));

            AppendRetainedOperand(value, operands, backingOwner);
            return Task.CompletedTask;
        }

        if (TryAppendQuotedScalarSuffix(word, scope, operands, backingOwner))
            return Task.CompletedTask;
        if (TryAppendSplitScalarOperand(word, scope, operands, backingOwner))
            return Task.CompletedTask;

        return AwaitWordExpansionAsync(AppendDynamicOperandValuesAsync(word, scope, operands, backingOwner));
    }

    private bool TryAppendSplitScalarOperand(
        Word word, ScopedEvaluation scope, List<ShellValue> operands, MemoryCapacity backingOwner)
    {
        if (!WordExpansion.TryGetStandaloneUnquotedName(word, out var name))
            return false;
        CheckCancellation();
        var separators = FieldSeparators.FromVariables(scope.Variables);
        if (separators.UsesIndexedBinding || separators.Bytes.Span is not [> 0 and < 0x80 and var separator]
            || separators.CaseQuoteDelimiters != CaseQuoteBytes.None
            || FieldSeparators.HasWhitespaceSemantics(new Rune(separator)))
            return false;

        if (!scope.Variables.TryReadPlainScalar(name.ToUtf8String(), out var value))
            return false;
        var remaining = value.Bytes;
        var bytes = remaining.Span;
        // Keep the scans bounded between cancellation checks. Pathname expansion owns fields with active patterns.
        if (bytes.Length > 4096 || !_state.HasOption(ShellOption.Noglob) && GlobPattern.MayRequireExpansion(bytes))
            return false;
        if (bytes.IsEmpty)
            return true;

        var count = bytes.Count(separator) + (bytes[^1] == separator ? 0 : 1);
        Memory.PrepareListCapacity(backingOwner, operands, count);
        while (!remaining.IsEmpty)
        {
            var boundary = remaining.Span.IndexOf(separator);
            CheckCancellation();
            if (boundary < 0)
            {
                AppendRetainedOperandToPreparedList(ShellValue.FromBytes(remaining), operands);
                break;
            }
            // A separator emits the field before it, including a leading or adjacent empty field.
            AppendRetainedOperandToPreparedList(ShellValue.FromBytes(remaining[..boundary]), operands);
            remaining = remaining[(boundary + 1)..];
        }
        return true;
    }

    private bool TryAppendQuotedScalarSuffix(
        Word word, ScopedEvaluation scope, List<ShellValue> operands, MemoryCapacity backingOwner)
    {
        if (word.Parts is not [SourceWordPart
            {
                Kind: WordPartKind.DoubleQuoted, EndsAtDecodedNul: false, HasExpandedParameterQuoteSyntax: false,
                ParameterSubscriptFailure: ParameterSubscriptFailure.None, SpellingCaptures: null
            } part])
            return false;
        var source = part.Source.AsSpan();
        var expansion = source.IndexOfAny("$\\`"u8);
        if (expansion <= 0 || source[expansion] != (byte)'$' || !VariableNames.IsValidVariableName(source[(expansion + 1)..]))
            return false;

        CheckCancellation();
        var name = part.Source[(expansion + 1)..];
        Memory.Charge(24L + 2L * name.Length);
        if (!scope.Variables.TryReadPlainScalar(name.ToUtf8String(), out var value))
            return false;
        var length = (long)expansion + value.Bytes.Length;
        if (length >= ByteMemoryBuilder.MaxMemoryBuilderBytes)
            return false;

        // The entire word stays quoted. Retain one joined value before later operands can change the binding.
        var bytes = ExpandedWord.AllocateValue(length, Memory, out var valueBytes);
        source[..expansion].CopyTo(bytes);
        value.Bytes.Span.CopyTo(bytes.AsSpan(expansion));
        Memory.PrepareListCapacity(backingOwner, operands, 1);
        operands.Add(ShellValue.FromBytes(bytes));
        RecordForItemValueBytes(operands, valueBytes);
        return true;
    }

    private async Task<bool> AppendDynamicOperandValuesAsync(
        Word word, ScopedEvaluation scope, List<ShellValue> operands, MemoryCapacity backingOwner)
    {
        if (WordExpansion.TryReadStandaloneQuotedReplacement(word, scope, out var replacement, out var replacementBytes))
        {
            // The complete quoted expansion produces one operand, including an empty result.
            Memory.PrepareListCapacity(backingOwner, operands, 1);
            operands.Add(replacement);
            RecordForItemValueBytes(operands, replacementBytes);
            return true;
        }

        if (WordExpansion.TryGetStandaloneQuotedAt(word, out var braced)
            && (!braced || !FieldSeparators.FromVariables(scope.Variables).UsesQuoteBytesInAggregateJoin(scope.Variables)))
        {
            CheckCancellation();
            var arguments = scope.Variables.PositionalParameters;
            var count = arguments.Count;
            Memory.PrepareListCapacity(backingOwner, operands, count);
            long positionalBytes = 0;
            for (var index = 0; index < count; index++)
            {
                CheckCancellation();
                operands.Add(RetainOperandValue(arguments[index], out var valueBytes));
                positionalBytes += valueBytes;
            }
            RecordForItemValueBytes(operands, positionalBytes);
            return true;
        }

        var expanded = word.LiteralFields;
        if (expanded == null)
            expanded = await WordExpansion.ExpandToWordsAsync(word, scope).ConfigureAwait(false);
        else
            CheckCancellation();
        return await AppendExpandedWordsAsync(expanded, operands, backingOwner, scope, static value => value)
            .ConfigureAwait(false);
    }

    private async Task<bool> AppendSelectedQuotedOperandAsync(Word word, ShellSource name, BindingName binding,
        ScopedEvaluation scope, List<ShellValue> operands, MemoryCapacity backingOwner)
    {
        var selection = await WordExpansion.ReadSelectedQuotedOperandAsync(word, name, binding, scope).ConfigureAwait(false);
        if (selection is not { } reached)
            return false;
        if (reached.Aggregate is { } fields)
            return await AppendExpandedWordsAsync(fields, operands, backingOwner, scope, static value => value)
                .ConfigureAwait(false);

        AppendRetainedOperand(reached.Value, operands, backingOwner);
        return true;
    }

    private void AppendRetainedOperand(ShellValue value, List<ShellValue> operands, MemoryCapacity backingOwner)
    {
        CheckCancellation();
        Memory.PrepareListCapacity(backingOwner, operands, 1);
        AppendRetainedOperandToPreparedList(value, operands);
    }

    private void AppendRetainedOperandToPreparedList(ShellValue value, List<ShellValue> operands)
    {
        operands.Add(RetainOperandValue(value, out var valueBytes));
        RecordForItemValueBytes(operands, valueBytes);
    }

    internal ShellValue RetainOperandValue(ShellValue value, out long valueBytes)
    {
        valueBytes = 0;
        if (value.IsEmpty)
            return ShellValue.Empty;

        // A later operand can replace the binding or positional frame that supplied this value.
        var compact = value.TryGetCompactArrayCapacity(out var capacity);
        valueBytes = MemoryCapacity.ArrayBackingBytes<byte>(compact ? capacity : value.Bytes.Length);
        Memory.Charge(valueBytes);
        return compact ? value : ShellValue.FromBytes(value.Bytes.ToArray());
    }

    private void RecordForItemValueBytes(List<ShellValue> operands, long valueBytes)
    {
        if (Memory.ActiveCommand is { } frame && ReferenceEquals(frame.ExpandingForItemList, operands))
            frame.ExpandingForItemValueBytes += valueBytes;
    }

    private void AddOperand<T>(List<T> operands, T value)
    {
        Memory.PrepareListCapacity(operands, 1);
        operands.Add(value);
    }

    /// <summary>Validates redirection fields in order and decodes a single candidate.</summary>
    internal async Task<(int Count, string Value)> ExpandRedirectionFieldsAsync(Word word, ScopedEvaluation scope)
    {
        if (scope.CanExpand && !await WordExpansion.CheckWordSyntaxAsync(word, scope).ConfigureAwait(false))
            return (0, string.Empty);
        var (count, field) = await CollectRedirectionFieldsAsync(word, scope).ConfigureAwait(false);
        return (count, count == 1 ? await DecodeExpandedValueAsync(field, scope).ConfigureAwait(false) : string.Empty);
    }

    /// <summary>Builds the ambiguity diagnostic before restoring the redirection frame.</summary>
    internal async Task ReportAmbiguousRedirectAsync(
        DescriptorTable descriptors, Word target, int fieldCount, ScopedEvaluation scope)
    {
        var emptyNullglob = fieldCount == 0 && _state.HasOption(ShellOption.Nullglob);
        ShellValue? diagnosticField = null;
        if (!emptyNullglob || target.LiteralFields == null)
        {
            // Dynamic operands can repeat arithmetic and parameter effects even with stderr closed.
            var (count, field) = await CollectRedirectionFieldsAsync(
                target, scope with { PreserveCommandSubstitutionSpelling = true }).ConfigureAwait(false);
            if (_state.HasPendingExpansionError)
                return;
            if (count == 1)
                diagnosticField = field;
        }
        await CompleteAmbiguousRedirectionAsync(descriptors, scope, diagnosticField.GetValueOrDefault(),
            diagnosticField.HasValue ? null : target).ConfigureAwait(false);
    }

    internal Task ReportAmbiguousRedirectAsync(DescriptorTable descriptors, ShellValue name, ScopedEvaluation scope) =>
        CompleteAmbiguousRedirectionAsync(descriptors, scope, name, target: null);

    private async Task CompleteAmbiguousRedirectionAsync(
        DescriptorTable descriptors, ScopedEvaluation scope, ShellValue name, Word? target)
    {
        var standardError = descriptors.Resolve(LogicalDescriptor.StdErr);
        if (!standardError.IsClosed)
        {
            var detail = ShellValue.FromText("ambiguous redirect");
            var coordinates = scope.Context.Coordinates;
            var prefix = GetReachedDiagnosticPrefix(scope.Context,
                coordinates.RedirectionOpenLine ?? coordinates.Line, includeImportedLineZero: false);
            if (target == null)
                await WriteDiagnosticAsync(standardError, [name], [detail], scope: null, prefix).ConfigureAwait(false);
            else
                await WriteRedirectionSpellingDiagnosticAsync(standardError, target, detail, prefix).ConfigureAwait(false);
        }
        _state.SetExpansionError(1);
    }

    private async ValueTask<(int Count, ShellValue Value)> CollectRedirectionFieldsAsync(Word word, ScopedEvaluation scope)
    {
        if (scope.CanExpand && GetLiteralWithoutGlob(word) is { } literal)
        {
            CheckCancellation();
            return (1, literal.ToValue(Memory));
        }

        using var fieldMemory = new MemoryCapacity(Memory.Budget, 0);
        var values = new List<ShellValue>();
        await AppendOperandValuesAsync(word, scope, values, fieldMemory).ConfigureAwait(false);
        if (_state.HasPendingExpansionError)
            return (0, ShellValue.Empty);
        if (values.Count == 1)
            return (1, values[0]);
        if (scope.PreserveCommandSubstitutionSpelling)
            return (values.Count, ShellValue.Empty);

        foreach (var value in values)
        {
            CheckCancellation();
            if (!System.Text.Unicode.Utf8.IsValid(value.Bytes.Span))
            {
                await ReportInvalidTextValueAsync(scope).ConfigureAwait(false);
                return (0, ShellValue.Empty);
            }
        }
        return (values.Count, ShellValue.Empty);
    }

    private Task<string> DecodeExpandedValueAsync(ShellValue value) => DecodeExpandedValueAsync(value, scope: null);

    private async Task<string> DecodeExpandedValueAsync(ShellValue value, ScopedEvaluation? scope)
    {
        if (_state.HasPendingExpansionError)
            return string.Empty;
        Memory.Charge(checked(4L * value.Bytes.Length));
        if (value.TryGetUtf8Text(out var text))
            return text;

        await ReportInvalidTextValueAsync(scope).ConfigureAwait(false);
        return string.Empty;
    }

    private Task ReportInvalidTextValueAsync(ScopedEvaluation? scope) => ReportFatalExpansionAsync([ShellValue.FromText("shell")],
        [ShellValue.FromText("text value must be valid UTF-8")], ExpansionFailureKind.Parameter, scope, prefix: default);

    private Task<T> AwaitWordExpansionAsync<T>(Task<T> expansion) =>
        expansion.IsCompletedSuccessfully ? expansion : AwaitExpansionWithDiagnosticsAsync(new ValueTask<T>(expansion)).AsTask();

    private ValueTask<T> AwaitWordExpansionAsync<T>(ValueTask<T> expansion) =>
        expansion.IsCompletedSuccessfully ? expansion : AwaitExpansionWithDiagnosticsAsync(expansion);

    private async ValueTask<T> AwaitExpansionWithDiagnosticsAsync<T>(ValueTask<T> expansion)
    {
        try
        {
            return await expansion.ConfigureAwait(false);
        }
        catch (ByteMemoryBuilder.LimitExceededException error) when (_state.FatalExpansion == null)
        {
            _state.FatalExpansion = new ExpansionFailure(ExpansionFailureKind.Parameter, 2);
            await ExecuteWriteAsync(GetStdErrDescriptor(), Utf8Text.Encode($"shell: {error.Message}\n")).ConfigureAwait(false);
            throw;
        }
        catch (SyntaxException exception)
        {
            await ReportSyntaxErrorAsync(exception.Error).ConfigureAwait(false);
            throw;
        }
    }

    private List<EnvironmentVariable> BuildExportedEnvironment(
        Variables variables, EvaluationContext context, MemoryCapacity resultMemory, EnvironmentVariable? replacement) =>
        BuildExportedEnvironment(variables, context, resultMemory, replacement, out _);

    private List<EnvironmentVariable> BuildExportedEnvironment(
        Variables variables, EvaluationContext context, MemoryCapacity resultMemory, EnvironmentVariable? replacement,
        out Variables.EnvironmentPublication publication)
    {
        using var selectionMemory = context.FunctionContext == null && context.GlobalPrefixes == null
            ? null : new MemoryCapacity(Memory.Budget, 0);
        var exports = selectionMemory == null ? variables.ExportedBindings : ExportBindings(selectionMemory);
        return global::Lokad.Bash.Evaluation.Variables.BuildExportedEnvironment(
            exports, (Memory, resultMemory), selectionMemory, _cancellationToken, replacement,
            _state.ExportEnvironmentRevision, context.Coordinates.Line, out publication);

        IEnumerable<global::Lokad.Bash.Evaluation.Variables.ExportedBinding> ExportBindings(MemoryCapacity selection)
        {
            foreach (var binding in variables.ExportedBindings)
                yield return binding;

            var functionPrefixes = new HashSet<BindingName>();
            for (var function = context.FunctionContext; function != null; function = function.Enclosing)
            {
                foreach (var name in function.PrefixNames)
                {
                    CheckCancellation();
                    if (functionPrefixes.Contains(name))
                        continue;
                    selection.Grow(global::Lokad.Bash.Evaluation.Variables.BindingNameSelectionBytes);
                    functionPrefixes.Add(name);
                }
            }
            var visibleOwners = new Dictionary<BindingName, Variables>();
            var prefix = context.GlobalPrefixes;
            for (var function = context.FunctionContext; function != null; function = function.Enclosing)
            {
                while (prefix != null && prefix.FunctionDepth == function.Depth)
                {
                    foreach (var binding in Unhide(prefix.Saved, prefix.Names, callPrefixes: null))
                        yield return binding;
                    prefix = prefix.Enclosing;
                }
                if (function.Locals.SavedBindings is { } locals)
                    foreach (var binding in Unhide(locals, function.Locals.SavedNames, function.PrefixNames))
                        yield return binding;
                if (function.PrefixBindings is { } bindings)
                    foreach (var binding in Unhide(bindings.SavedVariables, function.PrefixNames, callPrefixes: null))
                        yield return binding;
            }
            while (prefix != null)
            {
                foreach (var binding in Unhide(prefix.Saved, prefix.Names, callPrefixes: null))
                    yield return binding;
                prefix = prefix.Enclosing;
            }

            IEnumerable<global::Lokad.Bash.Evaluation.Variables.ExportedBinding> Unhide(Variables saved, IReadOnlySet<BindingName> names, IReadOnlySet<BindingName>? callPrefixes)
            {
                foreach (var binding in saved.ExportedBindings)
                {
                    CheckCancellation();
                    // Removing a local export also hides its saved function-call prefix, but not outer exports.
                    if (callPrefixes?.Contains(binding.Name) != true
                        || visibleOwners.GetValueOrDefault(binding.Name, variables).IsExported(binding.Name, detachBorrowed: false))
                        yield return binding;
                }
                // A scope often saves only a few names, independently of the call depth.
                var scanSavedNames = names.Count < functionPrefixes.Count;
                var candidates = scanSavedNames ? names : functionPrefixes;
                var other = scanSavedNames ? functionPrefixes : names;
                foreach (var name in candidates)
                {
                    CheckCancellation();
                    if (!other.Contains(name))
                        continue;
                    if (!visibleOwners.ContainsKey(name))
                        selection.Grow(192); // Dictionary slots also hold a reference to the owner.
                    visibleOwners[name] = saved;
                }
            }
        }
    }

    private async Task<bool> AppendExpandedWordsAsync<T>(
        IReadOnlyList<ExpandedWord> expanded, List<T> results, MemoryCapacity backingOwner, ScopedEvaluation scope,
        Func<ShellValue, T> createItem)
    {
        var noglob = _state.HasOption(ShellOption.Noglob);
        var skipUnmatched = _state.HasOption(ShellOption.Nullglob);
        var rejectUnmatched = _state.HasOption(ShellOption.Failglob);
        var ignored = noglob ? ShellValue.Empty : _state.GlobIgnore;
        var ignoreCase = !ignored.IsEmpty && _state.HasOption(ShellOption.NoCaseGlob);
        var ignoreRanges = ignored.IsEmpty ? null : _state.GlobIgnoreRanges;
        GlobIgnorePatterns? ignorePatterns = null;
        var forFrame = Memory.ActiveCommand;
        if (!ReferenceEquals(forFrame?.ExpandingForItemList, results))
            forFrame = null;
        var count = expanded.Count;
        if (count > 1 && (noglob || !skipUnmatched && !rejectUnmatched))
            Memory.PrepareListCapacity(backingOwner, results, count);
        try
        {
            for (var index = 0; index < count; index++)
            {
                CheckCancellation();
                var expandedWord = expanded[index];
                if (noglob || !GlobPattern.RequiresExpansion(expandedWord))
                {
                    Memory.PrepareListCapacity(backingOwner, results, 1);
                    var value = expandedWord.ToValue(Memory, out var valueBytes);
                    AddResult(value, valueBytes);
                    continue;
                }

                var beforeJoining = Memory.Workspace.Bytes;
                using var patternMemory = new MemoryCapacity(Memory.Budget, 0);
                if (!GlobPattern.TryFromExpandedWord(expandedWord, Memory, patternMemory, out var pattern))
                {
                    patternMemory.Dispose();
                    ReleaseIgnorePatterns(ref ignorePatterns);
                    ReleaseJoinedPathname(Memory.Workspace.Bytes - beforeJoining);
                    await ReportFatalExpansionAsync(ShellValue.FromText("shell"),
                        ShellValue.FromText("pathname pattern must be valid UTF-8"), ExpansionFailureKind.Parameter, scope)
                        .ConfigureAwait(false);
                    return false;
                }
                // The command workspace only grew for a joined original. The pattern owner holds the text and mask.
                var joinedBytes = Memory.Workspace.Bytes - beforeJoining;
                var original = pattern.Original;
                using var globMemory = new MemoryCapacity(Memory.Budget, 0);
                var glob = new GlobEvaluation(pattern, _state.CurrentDirectory,
                    globMemory, _cancellationToken, _state.ExpansionOptions);
                if (ignorePatterns is null && !ignored.IsEmpty)
                    ignorePatterns = new GlobIgnorePatterns(ignored, ignoreCase, Memory) { PreparedRanges = ignoreRanges };
                var matches = await glob.EvaluateAsync(this, ignorePatterns).ConfigureAwait(false);
                patternMemory.Dispose();
                if (matches.Count != 0)
                {
                    ReleaseJoinedPathname(joinedBytes);
                    Memory.PrepareListCapacity(backingOwner, results, matches.Count);
                    foreach (var match in matches)
                    {
                        _cancellationToken.ThrowIfCancellationRequested();
                        // Glob paths are UTF-16; reserve their UTF-8 copies before building argument values.
                        var valueBytes = checked(256L + 4L * Encoding.UTF8.GetByteCount(match));
                        Memory.Charge(valueBytes);
                        AddResult(ShellValue.FromText(match), valueBytes);
                    }
                    continue;
                }
                if (rejectUnmatched)
                {
                    ReleaseIgnorePatterns(ref ignorePatterns);
                    await ReportUnitExpansionFailureAsync([ShellValue.FromText("no match")], [original], scope,
                        ExpansionFailureKind.PathnameNoMatch, GetBuiltinDiagnosticPrefix(scope.Context)).ConfigureAwait(false);
                    ReleaseJoinedPathname(joinedBytes);
                    return false;
                }
                if (!skipUnmatched)
                {
                    Memory.PrepareListCapacity(backingOwner, results, 1);
                    AddResult(original, joinedBytes);
                }
                else
                    ReleaseJoinedPathname(joinedBytes);
            }
        }
        finally { ReleaseIgnorePatterns(ref ignorePatterns); }

        return true;

        void AddResult(ShellValue value, long valueBytes)
        {
            results.Add(createItem(value));
            if (forFrame != null)
                forFrame.ExpandingForItemValueBytes += valueBytes;
        }

        static void ReleaseIgnorePatterns(ref GlobIgnorePatterns? patterns)
        {
            patterns?.Dispose();
            patterns = null;
        }

        void ReleaseJoinedPathname(long bytes)
        {
            if (bytes == 0)
                return;
            Memory.Workspace.Resize(Memory.Workspace.Bytes - bytes);
            Memory.Workspace.TrimExcess();
        }
    }

    /// <summary>
    /// Sets a variable in the evaluation state, honoring name references.
    /// </summary>
    internal void SetVariable(BindingName name, ShellValue value) =>
        _vars.SetScalarIgnoringReadonly(name, value);

    /// <summary>Imports a validated definition without invoking it or retaining parent-only readonly attributes.</summary>
    public void SetExportedFunction(FunctionDefinition definition)
    {
        // Host initialization is admitted at Engine startup; callbacks during execution
        // share the active namespace's prepublication admission.
        if (Memory.HasCommand) Memory.Charge(EvaluationState.FunctionPublicationBytes);
        _state.RegisterFunctionDefinition(new FunctionBinding(definition, FunctionAttributes.Exported, sourceMemory: null, Memory));
    }

    internal long RetainedFunctionMemoryBytes => _state.EstimatedFunctionMemoryBytes;

    /// <summary>Sets an exported variable, bypassing readonly checks for host-provided environment.</summary>
    internal void SetExportedVariable(BindingName name, ShellValue value)
    {
        if (name == ShellOptions.BashOptionsName || name == ShellOptions.SetOptionsName)
            _state.EnabledOptions |= ShellOptions.ParseImported(value.Bytes.Span, setOptions: name == ShellOptions.SetOptionsName);
        else if (name == global::Lokad.Bash.Evaluation.Variables.GlobIgnoreName)
            _vars.ImportGlobIgnore(value);
        else
        {
            _vars.KeepImportedFunctionName(name);
            _vars.SetScalarIgnoringReadonly(name, value);
        }
        _vars.SetExported(name, true);
    }

    /// <summary>
    /// Persists an allocated script binding through its enclosing restoration boundary.
    /// </summary>
    internal void BindPersistentDescriptor(LogicalDescriptor descriptor, DescriptorBinding binding) =>
        _state.SetPersistentDescriptor(descriptor, binding, Memory, OwnsPersistentHandle(binding.Handle));

    private bool OwnsPersistentHandle(FileDescriptor descriptor) =>
        _pendingDescriptorCleanup.Contains(descriptor) && SubshellBorrowedDescriptors?.Contains(descriptor) != true;

    /// <summary>
    /// Tracks an evaluator-owned descriptor until close completes, across redirection ownership transfers.
    /// </summary>
    internal void TrackOwnedDescriptor(FileDescriptor descriptor) =>
        ScheduleDescriptorCleanup(descriptor);

    /// <summary>
    /// Records an expansion error exit code for the current evaluation.
    /// </summary>
    internal void SetExpansionError(int exitCode) =>
        _state.SetExpansionError(exitCode);

    internal Task ReportHereDocumentParameterFailureAsync(ReadOnlySpan<ShellValue> subject, ReadOnlySpan<ShellValue> message,
        ScopedEvaluation scope, ExpansionFailure? failure)
    {
        if (_state.FatalExpansion.HasValue)
            return Task.CompletedTask;
        if (failure is { } fatal)
        {
            SetScopedExpansionFailure(fatal, scope);
            if (scope.InTracePrefix)
                PublishExpansionPipelineStatus(1, scope);
        }
        _state.SetExpansionError(failure?.ExitCode ?? 1, ExpansionErrorKind.HereDocumentParameter);
        return WriteExpansionFailureDiagnosticAsync(subject, message, GetHereDocumentParameterDiagnosticPrefix(scope), scope);
    }

    internal Task ReportHereDocumentWordSyntaxAsync(ReadOnlySpan<ShellValue> subject, ReadOnlySpan<ShellValue> message,
        ScopedEvaluation scope, bool missingBrace)
    {
        if (_state.FatalExpansion.HasValue)
            return Task.CompletedTask;
        _state.SetExpansionError(1, missingBrace ? ExpansionErrorKind.HereDocumentMissingBrace : ExpansionErrorKind.HereDocumentWordSyntax);
        if (scope.InTracePrefix)
            PublishExpansionPipelineStatus(1, scope);
        return WriteExpansionFailureDiagnosticAsync(subject, message, GetHereDocumentParameterDiagnosticPrefix(scope), scope);
    }

    internal Task ReportInvalidParameterTransformAsync(ShellValue subject, ScopedEvaluation scope, bool hereDocument)
    {
        ReadOnlySpan<ShellValue> message = [ShellValue.FromText("bad substitution")];
        if (hereDocument)
            return ReportHereDocumentParameterFailureAsync([subject], message, scope,
                new ExpansionFailure(ExpansionFailureKind.InvalidParameterTransform));
        return ReportUnitExpansionFailureAsync([subject], message, scope, ExpansionFailureKind.InvalidParameterTransform,
            GetCommandDiagnosticPrefix(scope));
    }

    internal Task ReportUnboundParameterAsync(ReadOnlySpan<ShellValue> subject, ScopedEvaluation scope, bool hereDocument) =>
        ReportUnboundParameterAsync(subject, scope, hereDocument, ExpansionFailureKind.UnboundParameter);

    internal Task ReportIndirectUnboundParameterAsync(ShellValue subject, ScopedEvaluation scope, bool hereDocument)
    {
        if (ReaderErrexitEnabled(scope))
            return ReportUnboundParameterAsync([subject], scope, hereDocument);
        return WriteDiagnosticAsync([subject], [ShellValue.FromText("unbound variable")],
            _builtinDiagnostics, ClosedStderrHandling.AttemptWrite, GetParameterExpansionDiagnosticPrefix(scope));
    }

    internal Task ReportUnboundArrayLengthAsync(ShellValue name, ScopedEvaluation scope, bool hereDocument)
    {
        var recoverable = !ReaderErrexitEnabled(scope) && (_state.ForkKind == null || hereDocument);
        return ReportUnboundParameterAsync([name], scope, hereDocument,
            recoverable ? ExpansionFailureKind.UnboundArrayLength : ExpansionFailureKind.UnboundParameter);
    }

    private Task ReportUnboundParameterAsync(ReadOnlySpan<ShellValue> subject, ScopedEvaluation scope, bool hereDocument,
        ExpansionFailureKind kind)
    {
        ReadOnlySpan<ShellValue> message = [ShellValue.FromText("unbound variable")];
        return hereDocument
            ? ReportHereDocumentParameterFailureAsync(subject, message, scope,
                kind == ExpansionFailureKind.UnboundParameter || scope.InTracePrefix ? GetUnitExpansionFailure(kind, scope) : null)
            : ReportParameterExpansionFailureAsync(subject, message, scope, kind);
    }

    /// <summary>Reports the first fatal expansion through the active stderr mapping without decoding message bytes.</summary>
    internal Task ReportFatalExpansionAsync(ShellValue name, ShellValue message, ExpansionFailureKind kind, ScopedEvaluation scope) =>
        ReportFatalExpansionAsync([name], [message], kind, scope);

    internal Task ReportFatalExpansionAsync(ReadOnlySpan<ShellValue> name, ReadOnlySpan<ShellValue> message,
        ExpansionFailureKind kind, ScopedEvaluation scope) =>
        ReportFatalExpansionAsync(name, message, kind, scope, default);

    /// <summary>Reports a rejected assignment with the lexical coordinate of the reached command.</summary>
    internal Task ReportAssignmentTargetFailureAsync(ShellValue name, string message, ScopedEvaluation scope) =>
        ReportAssignmentTargetFailureAsync([name], [ShellValue.FromText(message)], scope);

    internal Task ReportAssignmentTargetFailureAsync(ReadOnlySpan<ShellValue> name, ReadOnlySpan<ShellValue> message,
        ScopedEvaluation scope) =>
        ReportFatalExpansionAsync(name, message, ExpansionFailureKind.AssignmentTarget, scope,
            GetCommandDiagnosticPrefix(scope));

    internal Task ReportInvalidNamerefElementTargetAsync(ShellValue target, ScopedEvaluation scope) =>
        ReportFatalExpansionAsync([ShellValue.FromText("`"), target, ShellValue.FromText("'")],
            [ShellValue.FromText("not a valid identifier")], ExpansionFailureKind.AssignmentTarget, scope,
            GetCommandDiagnosticPrefix(scope), canResumeUntestedUnit: true);

    internal Task ReportArrayReadFailureAsync(ReadOnlySpan<ShellValue> subject, ScopedEvaluation scope, bool length)
    {
        if (_state.FatalExpansion.HasValue)
            return Task.CompletedTask;

        ReadOnlySpan<ShellValue> message = [ShellValue.FromText("bad array subscript")];
        if (ReaderErrexitEnabled(scope))
        {
            // Selection precedes command execution and leaves the previous PIPESTATUS visible.
            var status = _state.LastExitCode is { } previous && previous != 0 ? previous : 1;
            PublishExpansionFailure(new ExpansionFailure(ExpansionFailureKind.ArrayRead, status)
                { UseInheritedPipelineExitAction = !scope.AfterPipelineExitReset && UsesInheritedPipelineExitAction(scope) }, scope);
        }
        else if (length)
            return ReportParameterExpansionFailureAsync(subject, message, scope, ExpansionFailureKind.Arithmetic);
        return WriteDiagnosticAsync(subject, message, _builtinDiagnostics, ClosedStderrHandling.AttemptWrite,
            GetParameterExpansionDiagnosticPrefix(scope));
    }

    /// <summary>Uses the assignment's lexical spelling while retaining its original source location.</summary>
    internal ShellValue GetAssignmentDiagnosticSpelling(ShellSource spelling, LegacySubstitutionOrigin origin) =>
        ShellSourceCursor.RemoveLineContinuations(spelling, Memory.Workspace, origin).ToValue();

    private async Task ReportInvalidElementPrefixAsync(ShellSource target, ScopedEvaluation scope)
    {
        var spelling = GetAssignmentDiagnosticSpelling(target, scope.ExpansionOrigin);
        if (spelling.Bytes.Span.IndexOf("$("u8) >= 0)
        {
            using var syntax = new MemoryCapacity(Memory.Budget, 0);
            if (Tokenizer.TryReadExpansionWord(ShellSource.FromBytes(spelling.Bytes), ExpansionWordSyntax.Parameter,
                    ShellQuoteKind.None, syntax, out var word, out _))
            {
                using var output = new ByteMemoryBuilder(0, Memory.Budget);
                if (!SyntaxRenderer.TryAppendWordDiagnostic(word, output, Memory.Budget, _cancellationToken))
                    throw new ByteMemoryBuilder.LimitExceededException();
                await ReportInvalidIdentifierAsync(ShellValue.FromBytes(output.ToMemory()), scope).ConfigureAwait(false);
                return;
            }
        }
        await ReportInvalidIdentifierAsync(spelling, scope).ConfigureAwait(false);
    }

    internal Task ReportIntegerAssignmentFailureAsync(ReadOnlySpan<ShellValue> name, ReadOnlySpan<ShellValue> message,
        ScopedEvaluation scope) => ReportFatalExpansionAsync(name, message, ExpansionFailureKind.IntegerAssignment, scope,
            GetBuiltinDiagnosticPrefix(scope.Context));

    internal Task ReportNamerefAssignmentFailureAsync(ReadOnlySpan<ShellValue> name, ReadOnlySpan<ShellValue> message,
        ExpansionFailureKind kind, ScopedEvaluation scope) => ReportFatalExpansionAsync(name, message, kind, scope,
            kind == ExpansionFailureKind.AssignmentTarget ? GetCommandDiagnosticPrefix(scope) : GetBuiltinDiagnosticPrefix(scope.Context));

    private Task ReportFatalExpansionAsync(ReadOnlySpan<ShellValue> name, ReadOnlySpan<ShellValue> message,
        ExpansionFailureKind kind, ScopedEvaluation? scope, SyntaxDiagnosticPrefix prefix) =>
        ReportFatalExpansionAsync(name, message, kind, scope, prefix, canResumeUntestedUnit: false);

    private Task ReportFatalExpansionAsync(ReadOnlySpan<ShellValue> name, ReadOnlySpan<ShellValue> message,
        ExpansionFailureKind kind, ScopedEvaluation? scope, SyntaxDiagnosticPrefix prefix, bool canResumeUntestedUnit)
    {
        if (_state.FatalExpansion.HasValue)
            return Task.CompletedTask;

        var failure = kind == ExpansionFailureKind.IntegerAssignment ? GetIntegerAssignmentFailure()
            : canResumeUntestedUnit ? new ExpansionFailure(kind, 1) { CanResumeUntestedUnit = true }
            : new ExpansionFailure(kind);
        PublishExpansionFailure(failure, scope);
        return WriteDiagnosticAsync(name, message, _builtinDiagnostics, ClosedStderrHandling.AttemptWrite, prefix);
    }

    private ExpansionFailure GetIntegerAssignmentFailure() =>
        _state.ForkKind is null or ShellForkKind.Subshell && _state.LastExitCode is { } previousStatus && previousStatus != 0
            ? new ExpansionFailure(ExpansionFailureKind.IntegerAssignment, previousStatus)
            : new ExpansionFailure(ExpansionFailureKind.IntegerAssignment);

    internal void SetFatalExpansionError(ExpansionFailureKind kind) =>
        SetFatalExpansionError(new ExpansionFailure(kind));

    private void SetFatalExpansionError(ExpansionFailure failure)
    {
        _state.FatalExpansion ??= failure;
        _state.SetExpansionError(_state.FatalExpansion.Value.ExitCode);
    }

    internal Task ReportUnitExpansionFailureAsync(ReadOnlySpan<ShellValue> subject, ReadOnlySpan<ShellValue> message, ScopedEvaluation scope,
        ExpansionFailureKind kind) =>
        ReportUnitExpansionFailureAsync(subject, message, scope, kind,
            kind is ExpansionFailureKind.Arithmetic or ExpansionFailureKind.ArrayIndex ? GetBuiltinDiagnosticPrefix(scope.Context) : default);

    private static SyntaxDiagnosticPrefix GetParameterExpansionDiagnosticPrefix(ScopedEvaluation scope) =>
        scope.ExpansionOrigin == LegacySubstitutionOrigin.HereDocument
            ? GetHereDocumentParameterDiagnosticPrefix(scope)
            : GetCommandDiagnosticPrefix(scope);

    internal Task ReportParameterExpansionFailureAsync(ReadOnlySpan<ShellValue> subject, ReadOnlySpan<ShellValue> message,
        ScopedEvaluation scope, ExpansionFailureKind kind) =>
        ReportUnitExpansionFailureAsync(subject, message, scope, kind, GetParameterExpansionDiagnosticPrefix(scope));

    internal Task ReportParameterFatalExpansionAsync(ShellValue subject, ShellValue message, ScopedEvaluation scope,
        ExpansionFailureKind kind) =>
        ReportFatalExpansionAsync([subject], [message], kind, scope, GetParameterExpansionDiagnosticPrefix(scope));

    internal Task ReportBraceExpansionFailureAsync(ShellValue message, ScopedEvaluation scope) =>
        ReportFatalExpansionAsync([ShellValue.FromText("bad substitution")], [message], ExpansionFailureKind.WordSyntax, scope,
            GetCommandDiagnosticPrefix(scope));

    private Task ReportUnitExpansionFailureAsync(ReadOnlySpan<ShellValue> subject, ReadOnlySpan<ShellValue> message, ScopedEvaluation scope,
        ExpansionFailureKind kind, SyntaxDiagnosticPrefix prefix)
    {
        if (_state.FatalExpansion.HasValue)
            return Task.CompletedTask;

        var failure = GetUnitExpansionFailure(kind, scope);
        // Expansion publishes its failure before the reader selects the shell's exit status.
        SetScopedExpansionFailure(failure, scope);
        _state.LastExitCode = failure.ExitCode;
        if (!scope.InTracePrefix || kind != ExpansionFailureKind.Arithmetic)
            PublishExpansionPipelineStatus(1, scope);
        return WriteExpansionFailureDiagnosticAsync(subject, message, prefix, scope);
    }

    private ExpansionFailure GetUnitExpansionFailure(ExpansionFailureKind kind, ScopedEvaluation scope)
    {
        var failure = new ExpansionFailure(kind);
        if (!failure.IsTerminalParameterFailure)
            return failure;

        var exitsCommandString = _state.UsesCommandStringExpansionExit && !ReaderErrexitEnabled(scope);
        return failure with
        {
            ExitCode = exitsCommandString ? 127 : failure.ExitCode,
            ExitsCommandString = exitsCommandString,
            UseInheritedPipelineExitAction = !scope.AfterPipelineExitReset && UsesInheritedPipelineExitAction(scope)
        };
    }

    private void SetScopedExpansionFailure(ExpansionFailure failure, ScopedEvaluation scope)
    {
        if (scope.InTracePrefix && (scope.InTraceOperand || scope.Arithmetic != null && failure.IsTerminalParameterFailure))
            failure = failure with { InTraceOperand = true };
        if (failure.IsTerminalParameterFailure)
            failure = failure with
            {
                UnwindsLoadedReader = scope.InNestedCommandUnits && (!_state.ErrexitEnabled || failure.ExitsCommandString)
            };
        PublishExpansionFailure(failure, scope);
    }

    private void PublishExpansionFailure(ExpansionFailure failure, ScopedEvaluation? scope)
    {
        SetFatalExpansionError(failure);
        if (scope is { } active)
            RetireStagedForItemsAfterExpansionFailure(active);
    }

    private Task WriteExpansionFailureDiagnosticAsync(ReadOnlySpan<ShellValue> subject, ReadOnlySpan<ShellValue> message,
        SyntaxDiagnosticPrefix prefix, ScopedEvaluation scope)
    {
        var write = WriteDiagnosticAsync(subject, message, _builtinDiagnostics, ClosedStderrHandling.AttemptWrite, prefix);
        return !scope.InTracePrefix && scope.Timing != null && _state.FatalExpansion is { IsTerminalParameterFailure: true } failure
            && (failure.UnwindsLoadedReader || _state.ErrexitEnabled)
            ? SettleTimingAfterParameterFailureAsync(write, scope, failure.UnwindsLoadedReader) : write;

        static async Task SettleTimingAfterParameterFailureAsync(Task diagnostic, ScopedEvaluation active, bool unwindsReader)
        {
            await diagnostic.ConfigureAwait(false);
            if (unwindsReader)
                await active.Effects.ReportPendingTimingsAsync(active.Timing, active.ReaderEntryTiming).ConfigureAwait(false);
            else
                SuppressPendingTimings(active.Timing);
        }
    }

    private void PublishAssignmentTargetFailure(ScopedEvaluation scope)
    {
        if (_state.FatalExpansion is not { Kind: ExpansionFailureKind.AssignmentTarget } failure)
            return;

        var canResume = failure.CanResumeUntestedUnit || !_state.ErrexitEnabled;
        var previousStatus = _state.LastExitCode.GetValueOrDefault();
        var status = !canResume && previousStatus != 0 ? previousStatus : 1;
        _state.FatalExpansion = failure with { ExitCode = status, CanResumeUntestedUnit = canResume };
        _state.SetExpansionError(status);
        // Loaded in-process readers publish after unwind. Other writes use the
        // foreground status storage admitted before the simple command expanded.
        if (canResume && (_state.ForkKind != null || !scope.InNestedCommandUnits && _state.Traps?.ExitTrapStatus == null))
        {
            _state.LastExitCode = status;
            scope.Variables.SetPipelineStatus(status, scope.Context, _cancellationToken);
        }
    }

    internal Task ReportParameterDefaultFailureAsync(
        ReadOnlySpan<ShellValue> subject, ReadOnlySpan<ShellValue> message, ScopedEvaluation scope)
    {
        if (_state.FatalExpansion.HasValue)
            return Task.CompletedTask;

        var exitActionStatus = _state.Traps?.ExitTrapStatus;
        var loadedUnits = scope.InNestedCommandUnits || PipelineInheritsLoadedUnitStatus || exitActionStatus != null;
        var canResume = !_state.ErrexitEnabled;
        int exitCode;
        if (!canResume)
        {
            // An errexit unwind retains an existing nonzero status.
            exitCode = _state.LastExitCode is { } previous && previous != 0 ? previous : 1;
        }
        else if (_state.ForkKind == ShellForkKind.PipelineSimpleCommand && !scope.InNestedCommandUnits && exitActionStatus is { } saved)
        {
            // A simple pipeline stage inherits the status that entered the EXIT action.
            exitCode = saved;
        }
        else
        {
            exitCode = loadedUnits || _state.ForkKind == ShellForkKind.CommandSubstitution ? 1 : 2;
        }
        PublishExpansionFailure(new ExpansionFailure(ExpansionFailureKind.ParameterDefaultAssignment, exitCode)
            { CanResumeUntestedUnit = canResume }, scope);
        // Publish in the reached bindings before a function can restore its locals.
        // An in-process loaded reader publishes its own status after unwinding.
        if (canResume && (!loadedUnits || _state.ForkKind != null))
        {
            _state.LastExitCode = exitCode;
            PublishExpansionPipelineStatus(exitCode, scope);
        }
        return ReportBuiltinDiagnosticAsync(subject, message, scope.Context);
    }

    private void PublishExpansionPipelineStatus(int exitCode, ScopedEvaluation scope)
    {
        PreparePipelineStatusStorage(1);
        // A failed prefix RHS publishes to the caller before its temporary bindings go away.
        var variables = scope.ExpansionWriteTarget is { PreparingPrefixes: true } prefix ? prefix.Variables : scope.Variables;
        variables.SetPipelineStatus(exitCode, scope.Context, _cancellationToken);
    }

    private bool PipelineInheritsLoadedUnitStatus => _state.ForkKind == ShellForkKind.PipelineSimpleCommand
        && _pipelineUsesLoadedUnitStatus;

    private bool ReaderErrexitEnabled(ScopedEvaluation scope) =>
        _state.ErrexitEnabled && !scope.LoadedReaderIgnoresErrexit;

    private int ReaderSyntaxExitCode(ScopedEvaluation scope) =>
        !ReaderErrexitEnabled(scope) && scope.LoadedSyntaxFunctionDepth.HasValue ? 1 : 2;

    private bool IsDirectPipelineStageScope(ScopedEvaluation scope) =>
        !scope.InNestedCommandUnits && IsPipelineEntryScope(scope);

    private bool IsPipelineEntryScope(ScopedEvaluation scope)
    {
        if (_state.ForkKind != ShellForkKind.PipelineSimpleCommand)
            return false;

        var function = scope.Context.FunctionContext;
        while (!ReferenceEquals(function, _initialContext.FunctionContext) && function?.Locals.IsTemporaryPrefixScope == true)
            function = function.Enclosing;
        return ReferenceEquals(function, _initialContext.FunctionContext);
    }

    private bool UsesInheritedPipelineExitAction(ScopedEvaluation scope) =>
        IsDirectPipelineStageScope(scope) && _state.Traps?.HasInheritedPipelineExitAction == true;

    internal Task ReportReachedCaptureEofAsync(UnclosedDelimiter eof, int lines, ScopedEvaluation scope)
    {
        if (!TrySetReachedCaptureSyntaxFailure())
            return Task.CompletedTask;
        var line = Math.Max(1, scope.Context.Coordinates.Line) + lines + 1;
        return ReportUnclosedDelimiterAsync(eof, line, scope.Context.DiagnosticName,
            SyntaxDiagnosticOrigin.CommandSubstitution, SyntaxDiagnosticDetail.PrimaryOnly);
    }

    internal Task ReportExpansionCaptureFailureAsync(ExpansionDelimiterFailure failure, ShellSource source, ScopedEvaluation scope)
    {
        if (failure.Diagnostic?.UnclosedDelimiter is { } delimiter)
        {
            // An unmatched capture reaches the synthetic input terminator.
            var lines = delimiter.Delimiter == ')' ? 1 : 0;
            if (ShellSourceCursor.TryMatchLogicalText(source.AsSpan(), failure.Opener, "$(", out var payloadStart)
                && delimiter.ReadPosition >= payloadStart && delimiter.ReadPosition <= source.Length)
            {
                var payload = source.Slice(payloadStart, delimiter.ReadPosition - payloadStart);
                var spelling = ShellSourceCursor.RemoveLineContinuations(payload, Memory.Workspace, LegacySubstitutionOrigin.Temporary);
                lines += spelling.AsSpan().Count((byte)'\n');
            }
            return ReportReachedCaptureEofAsync(delimiter, lines, scope);
        }
        if (!TrySetReachedCaptureSyntaxFailure())
            return Task.CompletedTask;
        if (failure.Diagnostic?.UnexpectedToken is { } token)
        {
            var line = GetCaptureDiagnosticLine(token, source.Bytes, scope.Context.Coordinates.Line);
            var detail = _state.ErrexitEnabled ? SyntaxDiagnosticDetail.WithoutSourceLine : SyntaxDiagnosticDetail.Complete;
            return ReportUnexpectedSyntaxAsync(TrimCaptureDiagnosticLine(token, source.Bytes), scope.Context.DiagnosticName,
                SyntaxDiagnosticOrigin.CommandSubstitution, line, detail);
        }
        return ReportSyntaxErrorAsync(failure.Diagnostic?.Error ?? new SyntaxError("Unterminated command substitution.", 0));
    }

    private bool TrySetReachedCaptureSyntaxFailure()
    {
        if (_state.FatalExpansion.HasValue)
            return false;
        var exitCode = _state.ErrexitEnabled ? 2 : 1;
        SetFatalExpansionError(new ExpansionFailure(ExpansionFailureKind.CommandSubstitutionSyntax, exitCode));
        _state.LastExitCode = exitCode;
        return true;
    }

    internal async Task ReportCommandSubstitutionSyntaxAsync(SubstitutionSyntaxFailure failure,
        CommandSubstitutionSyntax.Parsed? capture, ScopedEvaluation scope, bool quoted, RejectedSelectorCapture rejectedSelector)
    {
        if (_state.FatalExpansion.HasValue)
            return;

        var terminatesReader = failure == SubstitutionSyntaxFailure.NestedHereDocumentSeparator;
        var separatorFailure = terminatesReader || failure == SubstitutionSyntaxFailure.HereDocumentSeparator;
        var barePrefix = failure == SubstitutionSyntaxFailure.MissingPipelinePrefixCommand;
        var prefixFailure = barePrefix || failure == SubstitutionSyntaxFailure.NestedPipelinePrefixCommand;
        var errexit = separatorFailure || barePrefix && scope.InNestedCommandUnits
            ? ReaderErrexitEnabled(scope) : _state.ErrexitEnabled;
        var exitCode = terminatesReader ? ReaderSyntaxExitCode(scope)
            : errexit || failure is SubstitutionSyntaxFailure.NestedSyntax or SubstitutionSyntaxFailure.NestedPipelinePrefixCommand ? 2 : 1;
        var kind = terminatesReader ? ExpansionFailureKind.ReaderSyntax
            : barePrefix && !errexit ? ExpansionFailureKind.BarePipelinePrefixSyntax : ExpansionFailureKind.CommandSubstitutionSyntax;
        if (kind == ExpansionFailureKind.BarePipelinePrefixSyntax && !scope.InNestedCommandUnits
            && _state.LastExitCode is { } previous && previous != 0)
            exitCode = previous;
        if (kind == ExpansionFailureKind.BarePipelinePrefixSyntax && _state.ForkKind == null
            && scope.Variables.TryKeepEmptyRecoveryPipelineStatus(Memory))
            _state.LastExitCode = exitCode;
        SetFatalExpansionError(new ExpansionFailure(kind, exitCode)
        {
            UseInheritedPipelineExitAction = separatorFailure && UsesInheritedPipelineExitAction(scope)
        });
        if (kind != ExpansionFailureKind.BarePipelinePrefixSyntax)
            _state.LastExitCode = exitCode;
        if ((separatorFailure || prefixFailure) && (capture != null || scope.ExpansionWord != null || !rejectedSelector.Operand.IsEmpty)
            && !GetStdErrDescriptor().IsClosed)
        {
            // The rendered word supplies the delimiters and literal text following a rejected capture.
            using var spelling = new ByteMemoryBuilder(0, Memory.Budget);
            using var workspace = new MemoryCapacity(Memory.Budget, 0);
            UnexpectedSyntax? token = null;
            var word = scope.ExpansionWord;
            if (!rejectedSelector.Operand.IsEmpty && Tokenizer.TryReadExpansionWord(rejectedSelector.Operand, ExpansionWordSyntax.Parameter,
                ShellQuoteKind.None, workspace, out var selectorWord, out _))
                word = selectorWord;
            if (word != null)
            {
                if (scope.CompoundPrefixItems is { } prefixItems && rejectedSelector.Operand.IsEmpty)
                {
                    spelling.Append((byte)'(');
                    AppendCompoundInitializerDisplay(prefixItems, spelling);
                    spelling.Append((byte)')');
                }
                else if (!SyntaxRenderer.TryAppendWordDiagnostic(word, spelling, Memory.Budget, _cancellationToken))
                    throw new ByteMemoryBuilder.LimitExceededException();
                token = Tokenizer.ReadUnexpectedWordToken(ShellSource.FromBytes(spelling.ToMemory()),
                    new ShellScanContext { SyntaxMemory = workspace });
            }
            if (token == null && capture != null)
            {
                spelling.Truncate(0);
                if (!SyntaxRenderer.TryAppendSubstitutionDiagnostic(capture, spelling, Memory.Budget, _cancellationToken))
                    throw new ByteMemoryBuilder.LimitExceededException();
                if (quoted)
                    spelling.Append((byte)'"');
                var source = ShellSource.FromBytes(spelling.ToMemory());
                Parser.ScanCommandSubstitutionEnd(new ShellScanContext { SyntaxMemory = workspace }, source, 2,
                    out _, out _, out _, out _, out _, out _, out var report);
                token = report?.UnexpectedToken;
            }
            if (token != null)
            {
                var renderedSource = spelling.ToMemory();
                var line = GetCaptureDiagnosticLine(token, renderedSource, scope.Context.Coordinates.Line);
                if (prefixFailure)
                    token = TrimCaptureDiagnosticLine(token, renderedSource);
                var path = scope.Context.DiagnosticName;
                await ReportUnexpectedSyntaxAsync(token, path, SyntaxDiagnosticOrigin.CommandSubstitution,
                    line, errexit ? SyntaxDiagnosticDetail.WithoutSourceLine : SyntaxDiagnosticDetail.Complete).ConfigureAwait(false);
                if (rejectedSelector.NeedsParameterDiagnostic && !errexit && word != null)
                {
                    var descriptor = GetStdErrDescriptor();
                    var prefix = new SyntaxDiagnosticPrefix(path,
                        scope.CompoundPrefixItems == null ? SyntaxDiagnosticOrigin.Script : SyntaxDiagnosticOrigin.ScriptLine,
                        Math.Max(1, scope.Context.Coordinates.Line));
                    var badSubstitution = ShellValue.FromText("bad substitution");
                    var rendered = ShellValue.FromBytes(spelling.ToMemory());
                    if (!quoted && rejectedSelector.NeedsCaptureEofDiagnostic)
                        await WriteSyntaxDiagnosticLineAsync(descriptor,
                            new SyntaxDiagnosticPrefix(path, SyntaxDiagnosticOrigin.CommandSubstitution, line + 1),
                            MissingCommandSubstitutionClose).ConfigureAwait(false);
                    if (quoted)
                        await WriteDiagnosticAsync(descriptor, [badSubstitution],
                            [ShellValue.FromText("no closing `}' in "), rendered], scope: null, prefix).ConfigureAwait(false);
                    else
                        await WriteDiagnosticAsync(descriptor, [rendered], [badSubstitution], scope: null, prefix).ConfigureAwait(false);
                }
                return;
            }
        }
        var message = separatorFailure
            ? "Unexpected token after a here-document in command substitution."
            : "Unexpected ')' after a pipeline prefix in command substitution.";
        await ReportSyntaxErrorAsync(new SyntaxError(message, 0)).ConfigureAwait(false);
    }

    private static int GetCaptureDiagnosticLine(UnexpectedSyntax token, ReadOnlyMemory<byte> spelling, int baseLine) =>
        Math.Max(1, baseLine) + spelling.Span[token.CapturePayloadStart..token.ReadPosition].Count((byte)'\n') + 1 + token.LineAdvance;

    private static UnexpectedSyntax TrimCaptureDiagnosticLine(UnexpectedSyntax token, ReadOnlyMemory<byte> spelling) =>
        // Here-document collection can advance the read cursor beyond the rejected token's line.
        spelling.Span.Overlaps(token.Line.AsSpan(), out var start) && start < token.CapturePayloadStart
            && token.CapturePayloadStart <= start + token.Line.Length
            ? token with { Line = token.Line.Slice(token.CapturePayloadStart - start) } : token;

    private const int DiagnosticPunctuationBytes = 3; // Colon, space and LF.

    private ShellValue GetDiagnosticName(BindingName name)
    {
        if (name.NeedsValueEncoding)
            Memory.Charge(checked(4L * name.ByteLength));
        return name.ToValue();
    }

    private Task ReportInvalidIdentifierAsync(ShellValue identifier, ScopedEvaluation scope) =>
        ReportInvalidIdentifierAsync(identifier, scope, scope.Context.Coordinates.Line);

    private Task ReportInvalidIdentifierAsync(ShellValue identifier, ScopedEvaluation scope, int? line) =>
        WriteDiagnosticAsync([ShellValue.FromText("`"), identifier, ShellValue.FromText("'")],
            [ShellValue.FromText("not a valid identifier")], _builtinDiagnostics, ClosedStderrHandling.AttemptWrite,
            GetCommandDiagnosticPrefix(scope.Context, line));

    /// <summary>Emits an expansion diagnostic without changing the caller's expansion status.</summary>
    internal Task ReportExpansionDiagnosticAsync(ShellValue name, ShellValue message) =>
        ReportExpansionDiagnosticAsync([name], [message]);

    /// <summary>Writes one admitted record from borrowed fragments of the name and message.</summary>
    internal Task ReportExpansionDiagnosticAsync(ReadOnlySpan<ShellValue> name, ReadOnlySpan<ShellValue> message) =>
        WriteDiagnosticAsync(name, message, _builtinDiagnostics, ClosedStderrHandling.AttemptWrite);

    internal Task ReportCommandDiagnosticAsync(ReadOnlySpan<ShellValue> name, ReadOnlySpan<ShellValue> message,
        ScopedEvaluation scope) => WriteDiagnosticAsync(name, message, _builtinDiagnostics, ClosedStderrHandling.AttemptWrite,
            GetCommandDiagnosticPrefix(scope));

    private static SyntaxDiagnosticPrefix GetCommandDiagnosticPrefix(ScopedEvaluation scope) =>
        GetCommandDiagnosticPrefix(scope.Context, scope.Context.Coordinates.Line);

    private static SyntaxDiagnosticPrefix GetBuiltinDiagnosticPrefix(EvaluationContext context) =>
        GetReachedDiagnosticPrefix(context, context.Coordinates.Line, includeImportedLineZero: true);

    private static SyntaxDiagnosticPrefix GetReachedDiagnosticPrefix(
        EvaluationContext context, int fallbackLine, bool includeImportedLineZero)
    {
        var originLine = context.Coordinates.RedirectionDiagnosticLine;
        var line = originLine != 0 ? originLine : fallbackLine;
        return context.SourceMemory?.Kind == SourceMemory.ReaderKind.ImportedFunction && (line != 0 || includeImportedLineZero)
            ? new SyntaxDiagnosticPrefix(context.DiagnosticName, SyntaxDiagnosticOrigin.ScriptLine, line)
            : GetCommandDiagnosticPrefix(context, line);
    }

    private static SyntaxDiagnosticPrefix GetCommandDiagnosticPrefix(EvaluationContext context, int? line) =>
        new(context.DiagnosticName, SyntaxDiagnosticOrigin.ScriptLine, GetCommandDiagnosticLine(context, line));

    private static int? GetCommandDiagnosticLine(EvaluationContext context, int? line) =>
        context.Coordinates.Locations == null || (line == 0 && context.SourceMemory?.Kind == SourceMemory.ReaderKind.ImportedFunction)
            ? null : line;

    private Task<DescriptorWriteResult> WriteDiagnosticAsync(ReadOnlySpan<ShellValue> name, ReadOnlySpan<ShellValue> message,
        BuiltinDiagnosticScope? scope, ClosedStderrHandling closedStderr) =>
        WriteDiagnosticAsync(name, message, scope, closedStderr, default);

    private Task<DescriptorWriteResult> WriteDiagnosticAsync(ReadOnlySpan<ShellValue> name, ReadOnlySpan<ShellValue> message,
        BuiltinDiagnosticScope? scope, ClosedStderrHandling closedStderr, SyntaxDiagnosticPrefix prefix)
    {
        if (scope is { Result.CanAcceptMore: false })
            return Task.FromResult(scope.Result);

        var descriptor = GetStdErrDescriptor();
        if (closedStderr == ClosedStderrHandling.Discard && descriptor.IsClosed)
        {
            CheckCancellation();
            return Task.FromResult(DescriptorWriteResult.Closed);
        }

        return WriteDiagnosticAsync(descriptor, name, message, scope, prefix);
    }

    private async Task WriteRedirectionSpellingDiagnosticAsync(
        FileDescriptor descriptor, Word target, ShellValue detail, SyntaxDiagnosticPrefix prefix)
    {
        // A single plain source part already holds the exact diagnostic spelling.
        if (target.Parts is [SourceWordPart { Kind: WordPartKind.Unquoted, IsDoubleQuoted: false,
                SpellingCaptures: null, EndsAtDecodedNul: false } source])
        {
            CheckCancellation();
            await WriteDiagnosticAsync(descriptor, [source.Source.ToValue()], [detail], scope: null, prefix)
                .ConfigureAwait(false);
            return;
        }

        using var diagnostic = new ByteMemoryBuilder(0, Memory.Budget);
        prefix.AppendTo(diagnostic);
        if (!SyntaxRenderer.TryAppendWordSource(target, diagnostic, Memory.Budget, _cancellationToken))
            throw new ByteMemoryBuilder.LimitExceededException();

        diagnostic.Append(": "u8).Append(detail.Bytes).Append((byte)'\n');
        await ExecuteWriteAsync(descriptor, diagnostic.ToMemory()).ConfigureAwait(false);
    }

    private Task<DescriptorWriteResult> WriteDiagnosticAsync(FileDescriptor descriptor, ReadOnlySpan<ShellValue> name,
        ReadOnlySpan<ShellValue> message, BuiltinDiagnosticScope? scope) =>
        WriteDiagnosticAsync(descriptor, name, message, scope, default);

    private Task<DescriptorWriteResult> WriteDiagnosticAsync(FileDescriptor descriptor, ReadOnlySpan<ShellValue> name,
        ReadOnlySpan<ShellValue> message, BuiltinDiagnosticScope? scope, SyntaxDiagnosticPrefix prefix)
    {
        var length = (long)DiagnosticPunctuationBytes + prefix.Length;
        foreach (var part in name)
            length += part.Bytes.Length;
        foreach (var part in message)
            length += part.Bytes.Length;
        if (!TryReserveDiagnostic(length, out var reservation))
            throw new MemoryBudgetExceededException();

        try
        {
            using var diagnostic = ByteMemoryBuilder.CreateUnaccounted((int)length);
            prefix.AppendTo(diagnostic);
            foreach (var part in name)
                diagnostic.Append(part.Bytes);
            diagnostic.Append(": "u8);
            foreach (var part in message)
                diagnostic.Append(part.Bytes);
            diagnostic.Append((byte)'\n');
            return WriteAsync(descriptor, diagnostic.ToMemory(), scope, reservation);
        }
        catch
        {
            reservation?.Dispose();
            throw;
        }

        async Task<DescriptorWriteResult> WriteAsync(FileDescriptor descriptor, ReadOnlyMemory<byte> bytes, BuiltinDiagnosticScope? scope,
            IMemoryReservation? reservation)
        {
            using var memory = reservation;
            var result = await ExecuteWriteAsync(descriptor, bytes).ConfigureAwait(false);
            if (scope != null)
                scope.Result = result;
            return result;
        }
    }

    private bool TryReserveDiagnostic(long length, out IMemoryReservation? reservation) =>
        ShellDiagnostic.TryReserve(Memory.Budget, length, out reservation);

    internal bool HasPendingExpansionError => _state.HasPendingExpansionError;

    /// <summary>
    /// Gets the cancellation token associated with the current evaluation.
    /// </summary>
    internal CancellationToken CancellationToken => _cancellationToken;

    internal void PublishOperation(EvaluationOperation? operation)
    {
        if (_pipelineOperationTarget is { } target)
        {
            target.PublishOperation(operation);
            return;
        }
        if (operation != null && _forwardNextStep != null)
        {
            _forwardNextStep(operation);
            return;
        }

        _nextStepTracker.SetNextStep(operation);
    }

    private void CheckCancellation() => _cancellationToken.ThrowIfCancellationRequested();

    private async Task<T> AwaitOperationAsync<T>(Task<T> task)
    {
        if (!_cancellationToken.CanBeCanceled)
            return await task.ConfigureAwait(false);

        return await task.WaitAsync(_cancellationToken).ConfigureAwait(false);
    }

    internal async Task ReportSyntaxErrorAsync(SyntaxError error)
    {
        await ExecuteWriteAsync(GetStdErrDescriptor(), Utf8Text.EncodeLine(error.ToDiagnosticMessage()))
            .ConfigureAwait(false);
    }

    private enum SyntaxDiagnosticOrigin { Script, ScriptLine, CommandString, Eval, ExitTrap, CommandSubstitution, ArrayAssignment, ArrayReaderCallback }
    private enum SyntaxDiagnosticDetail { Complete, WithoutSourceLine, PrimaryOnly }

    private readonly struct SyntaxDiagnosticPrefix
    {
        private readonly ShellValue? _readerName;
        private readonly ShellValue _subject;
        private readonly SyntaxDiagnosticOrigin _origin;
        private readonly int? _lineNumber;
        private readonly int _fixedLength;

        internal SyntaxDiagnosticPrefix(ShellValue? readerName, SyntaxDiagnosticOrigin origin, int? line)
            : this(readerName, ShellValue.Empty, origin, line) { }

        internal SyntaxDiagnosticPrefix(ShellValue? readerName, ShellValue subject, SyntaxDiagnosticOrigin origin, int? line)
        {
            _readerName = readerName;
            _subject = subject;
            _origin = origin;
            var hasPrefix = readerName != null || !subject.IsEmpty || origin != SyntaxDiagnosticOrigin.Script;
            _lineNumber = hasPrefix ? line : null;
            _fixedLength = (readerName is { } name ? name.Bytes.Length + 2 : 0)
                + (subject.IsEmpty ? 0 : subject.Bytes.Length + 2) + GetOrigin().Length;
        }

        internal int Length
        {
            get
            {
                if (_lineNumber is not { } line)
                    return _fixedLength;
                var digits = line < 0 ? 2 : 1;
                for (var magnitude = Math.Abs((long)line); magnitude >= 10; magnitude /= 10)
                    digits++;
                return _fixedLength + "line "u8.Length + digits + ": "u8.Length;
            }
        }

        internal void AppendTo(ByteMemoryBuilder diagnostic)
        {
            if (_fixedLength == 0 && !_lineNumber.HasValue)
                return;
            if (_readerName is { } name)
                diagnostic.Append(name.Bytes).Append(": "u8);
            if (!_subject.IsEmpty)
                diagnostic.Append(_subject.Bytes.Span).Append(": "u8);
            diagnostic.Append(GetOrigin());
            if (_lineNumber is { } line)
            {
                Span<byte> digits = stackalloc byte[NumberFormatting.MaximumNumberLength];
                diagnostic.Append("line "u8).Append(NumberFormatting.FormatNumber(line, digits)).Append(": "u8);
            }
        }

        private ReadOnlySpan<byte> GetOrigin() => _origin switch
        {
            SyntaxDiagnosticOrigin.CommandString => "-c: "u8,
            SyntaxDiagnosticOrigin.Eval => "eval: "u8,
            SyntaxDiagnosticOrigin.ExitTrap => "exit trap: "u8,
            SyntaxDiagnosticOrigin.CommandSubstitution => "command substitution: "u8,
            SyntaxDiagnosticOrigin.ArrayAssignment => "array assign: "u8,
            SyntaxDiagnosticOrigin.ArrayReaderCallback => "stdin: "u8,
            _ => []
        };
    }

    private Task ReportUnexpectedSyntaxAsync(UnexpectedSyntax syntax, ShellValue? readerName, SyntaxDiagnosticOrigin origin,
        int line, SyntaxDiagnosticDetail detail) =>
        ReportUnexpectedSyntaxAsync(syntax, readerName, ShellValue.Empty, origin, line, detail);

    private Task ReportUnexpectedSyntaxAsync(UnexpectedSyntax syntax, ShellValue? readerName, ShellValue subject,
        SyntaxDiagnosticOrigin origin, int line, SyntaxDiagnosticDetail detail) =>
        ReportUnexpectedSyntaxAsync(GetStdErrDescriptor(), syntax, readerName, subject, origin, line, detail);

    private async Task ReportUnexpectedSyntaxAsync(FileDescriptor descriptor, UnexpectedSyntax syntax,
        ShellValue? readerName, ShellValue subject, SyntaxDiagnosticOrigin origin, int line, SyntaxDiagnosticDetail detail)
    {
        CheckCancellation();
        if (descriptor.IsClosed)
            return;

        var conditional = syntax.Conditional;
        var error = conditional?.Error ?? ConditionalReaderError.None;
        var hasArgument = !syntax.Argument.IsEmpty;
        var argumentPrefix = !hasArgument ? ReadOnlySpan<byte>.Empty : error switch
        {
            ConditionalReaderError.UnaryOperand or ConditionalReaderError.BinaryOperand => "unexpected argument `"u8,
            ConditionalReaderError.Expression => "syntax error in conditional expression: unexpected token `"u8,
            _ => "unexpected token `"u8
        };
        var reason = error switch
        {
            ConditionalReaderError.UnaryOperand when hasArgument => "' to conditional unary operator\n"u8,
            ConditionalReaderError.UnaryOperand => MissingConditionalUnaryArgument,
            ConditionalReaderError.BinaryOperand when hasArgument => "' to conditional binary operator\n"u8,
            ConditionalReaderError.BinaryOperand => MissingConditionalBinaryArgument,
            ConditionalReaderError.BinaryOperator when hasArgument => "', conditional binary operator expected\n"u8,
            ConditionalReaderError.BinaryOperator => MissingConditionalBinaryOperator,
            ConditionalReaderError.GroupClose when hasArgument => "', expected `)'\n"u8,
            ConditionalReaderError.GroupClose => MissingConditionalGroup,
            ConditionalReaderError.Expression when hasArgument => "'\n"u8,
            ConditionalReaderError.Expression => "syntax error in conditional expression\n"u8,
            ConditionalReaderError.Term => "' in conditional command\n"u8,
            // The pinned Bash parsers report their lexer token numbers in the term position.
            ConditionalReaderError.DescriptorNumberTerm => "unexpected token 284 in conditional command\n"u8,
            ConditionalReaderError.DescriptorVariableTerm => "unexpected token 283 in conditional command\n"u8,
            _ => ReadOnlySpan<byte>.Empty
        };
        // Operator lookahead can reach EOF between physical lines, leaving no text to quote.
        var hasNearToken = !syntax.Token.IsEmpty || conditional == null && !syntax.UseNearPrefix;
        var primaryOnly = detail == SyntaxDiagnosticDetail.PrimaryOnly;
        var includeLine = hasNearToken && detail == SyntaxDiagnosticDetail.Complete;
        var groups = conditional?.UnclosedGroupLines;
        var groupCount = groups?.Count ?? 0;
        if (primaryOnly)
            groupCount = reason.IsEmpty ? Math.Min(groupCount, 1) : 0;
        var reportNearToken = !primaryOnly || (reason.IsEmpty && groupCount == 0);
        var tokenPrefix = conditional != null || syntax.UseNearPrefix
            ? "syntax error near `"u8 : "syntax error near unexpected token `"u8;
        if (!hasNearToken)
            tokenPrefix = "syntax error\n"u8;
        var prefix = new SyntaxDiagnosticPrefix(readerName, subject, origin, line);
        var prefixLength = prefix.Length;
        var length = reportNearToken
            ? (long)prefixLength + tokenPrefix.Length + (hasNearToken ? syntax.Token.Length + 2L : 0)
            : 0;
        var lineOffset = line - (conditional?.ReadLine ?? line);
        var reasonPrefix = reason.IsEmpty || conditional is not { } read || read.ReasonLine == read.ReadLine
            ? prefix : new SyntaxDiagnosticPrefix(readerName, subject, origin, lineOffset + read.ReasonLine);
        if (groupCount != 0)
        {
            // Reserve for any 32-bit line number without formatting each prefix twice.
            const int maximumLineNumberGrowth = 10;
            length += groupCount * (long)(prefixLength + maximumLineNumberGrowth + MissingConditionalGroup.Length);
        }
        if (includeLine)
            length += prefixLength + (long)syntax.Line.Length + 3;
        if (!reason.IsEmpty)
            length += reasonPrefix.Length + argumentPrefix.Length + syntax.Argument.Length + reason.Length;
        if (!TryReserveDiagnostic(length, out var reservation))
            throw new MemoryBudgetExceededException();

        using var memory = reservation;
        using var diagnostic = ByteMemoryBuilder.CreateUnaccounted((int)length);
        if (!reason.IsEmpty)
        {
            reasonPrefix.AppendTo(diagnostic);
            diagnostic.Append(argumentPrefix);
            AppendToken(syntax.Argument.AsSpan());
            diagnostic.Append(reason);
        }
        if (groups != null)
        {
            for (var index = 0; index < groupCount; index++)
            {
                var groupLine = lineOffset + groups[index];
                var groupPrefix = groupLine == line ? prefix : new SyntaxDiagnosticPrefix(readerName, subject, origin, groupLine);
                groupPrefix.AppendTo(diagnostic);
                diagnostic.Append(MissingConditionalGroup);
            }
        }
        if (reportNearToken)
        {
            prefix.AppendTo(diagnostic);
            diagnostic.Append(tokenPrefix);
            if (hasNearToken)
            {
                AppendToken(syntax.Token.AsSpan());
                diagnostic.Append("'\n"u8);
            }
        }
        if (includeLine)
        {
            prefix.AppendTo(diagnostic);
            diagnostic.Append((byte)'`').Append(syntax.Line.AsSpan()).Append("'\n"u8);
        }
        await ExecuteWriteAsync(descriptor, diagnostic.ToMemory()).ConfigureAwait(false);

        void AppendToken(ReadOnlySpan<byte> token)
        {
            while (token.IndexOf("\\\n"u8) is var continuation && continuation >= 0)
            {
                diagnostic.Append(token[..continuation]);
                token = token[(continuation + 2)..];
            }
            diagnostic.Append(token);
        }
    }

    private async Task ReportArithmeticForHeaderAsync(ArithmeticForHeaderError header, ShellValue? readerName,
        SyntaxDiagnosticOrigin origin, int line, SyntaxDiagnosticDetail detail)
    {
        var descriptor = GetStdErrDescriptor();
        CheckCancellation();
        if (descriptor.IsClosed)
            return;

        var prefix = new SyntaxDiagnosticPrefix(readerName,
            origin == SyntaxDiagnosticOrigin.Script ? SyntaxDiagnosticOrigin.ScriptLine : origin, line);
        var reason = header.HasExtraSeparator ? "syntax error: `;' unexpected\n"u8
            : "syntax error: arithmetic expression required\n"u8;
        var expressionPrefix = "syntax error: `(("u8;
        var expressionSuffix = "))'\n"u8;
        var includeExpression = detail != SyntaxDiagnosticDetail.PrimaryOnly;
        var prefixLength = prefix.Length;
        var length = (long)prefixLength + reason.Length;
        if (includeExpression)
            length += prefixLength + expressionPrefix.Length + (long)header.Expression.Length + expressionSuffix.Length;
        if (!TryReserveDiagnostic(length, out var reservation))
            throw new MemoryBudgetExceededException();

        using var memory = reservation;
        using var diagnostic = ByteMemoryBuilder.CreateUnaccounted((int)length);
        prefix.AppendTo(diagnostic);
        diagnostic.Append(reason);
        if (includeExpression)
        {
            prefix.AppendTo(diagnostic);
            diagnostic.Append(expressionPrefix).Append(header.Expression.AsSpan()).Append(expressionSuffix);
        }
        await ExecuteWriteAsync(descriptor, diagnostic.ToMemory()).ConfigureAwait(false);
    }

    private static readonly ShellValue HereDocumentWarningName = ShellValue.FromText("warning");
    private static readonly ShellValue HereDocumentWarningPrefix = ShellValue.FromText("here-document at line ");
    private static readonly ShellValue HereDocumentWarningDelimiter = ShellValue.FromText(" delimited by end-of-file (wanted `");
    private static readonly ShellValue HereDocumentWarningClose = ShellValue.FromText("')");
    private static readonly ShellValue PendingCaptureWarningPrefix = ShellValue.FromText("command substitution: ");
    private static readonly ShellValue PendingCaptureWarningSingular = ShellValue.FromText(" unterminated here-document");
    private static readonly ShellValue PendingCaptureWarningPlural = ShellValue.FromText(" unterminated here-documents");
    private static readonly byte[] UnreadConditionalToken =
        [.. "unexpected token `"u8, 0xff, .. "' in conditional command\n"u8];
    private static readonly byte[] UnexpectedSyntaxEndOfInput = "syntax error: unexpected end of file\n"u8.ToArray();
    private static readonly byte[] MissingCommandSubstitutionClose = "unexpected EOF while looking for matching `)'\n"u8.ToArray();
    private static readonly byte[] MissingDoubleQuote = "unexpected EOF while looking for matching `\"'\n"u8.ToArray();
    private static readonly byte[] MissingSingleQuote = "unexpected EOF while looking for matching `''\n"u8.ToArray();
    private static readonly byte[] MissingBacktick = "unexpected EOF while looking for matching ``'\n"u8.ToArray();
    private static readonly byte[] MissingConditionalUnaryArgument = "unexpected argument to conditional unary operator\n"u8.ToArray();
    private static readonly byte[] MissingConditionalBinaryArgument = "unexpected argument to conditional binary operator\n"u8.ToArray();
    private static readonly byte[] MissingConditionalBinaryOperator = "conditional binary operator expected\n"u8.ToArray();
    private static readonly byte[] MissingConditionalUnaryArgumentAtEnd = "unexpected argument `EOF' to conditional unary operator\n"u8.ToArray();
    private static readonly byte[] MissingConditionalBinaryArgumentAtEnd = "unexpected argument `EOF' to conditional binary operator\n"u8.ToArray();
    private static readonly byte[] MissingConditionalBinaryOperatorAtEnd = "unexpected token `EOF', conditional binary operator expected\n"u8.ToArray();
    private static readonly byte[] MissingConditionalGroup = "expected `)'\n"u8.ToArray();
    private static readonly byte[] MissingConditionalGroupAtEnd = "unexpected token `EOF', expected `)'\n"u8.ToArray();
    private static readonly byte[] MissingConditionalClose = "unexpected EOF while looking for `]]'\n"u8.ToArray();
    private static readonly byte[] MissingConditionalTermAtEnd = "unexpected token `EOF' in conditional command\n"u8.ToArray();

    private async Task ReportConditionalEndOfInputAsync(ConditionalEndOfInput failure, ShellValue? readerName,
        SyntaxDiagnosticOrigin origin, int lineOffset, SyntaxDiagnosticDetail detail)
    {
        var descriptor = GetStdErrDescriptor();
        if (descriptor.IsClosed)
            return;
        lineOffset += failure.CaptureLineOffset.GetValueOrDefault();
        if (origin == SyntaxDiagnosticOrigin.Script)
            origin = SyntaxDiagnosticOrigin.ScriptLine;
        var primaryOnly = detail == SyntaxDiagnosticDetail.PrimaryOnly;
        if (failure.DoubleQuoted is { } doubleQuoted)
        {
            await WriteSyntaxDiagnosticLineAsync(descriptor, Prefix(failure.QuoteLine),
                doubleQuoted ? MissingDoubleQuote : MissingSingleQuote).ConfigureAwait(false);
            if (primaryOnly)
                return;
        }
        await WriteSyntaxDiagnosticLineAsync(descriptor, Prefix(failure.Diagnostic.ReasonLine),
            GetConditionalEndOfInputMessage(failure.Diagnostic.Error, failure.DoubleQuoted.HasValue)).ConfigureAwait(false);
        if (primaryOnly)
            return;
        if (failure.Diagnostic.UnclosedGroupLines is { } groups)
            foreach (var groupLine in groups)
                await WriteSyntaxDiagnosticLineAsync(descriptor, Prefix(groupLine), MissingConditionalGroup).ConfigureAwait(false);
        if (!failure.DoubleQuoted.HasValue)
            await WriteSyntaxDiagnosticLineAsync(descriptor, Prefix(failure.EndLine), UnexpectedSyntaxEndOfInput).ConfigureAwait(false);

        SyntaxDiagnosticPrefix Prefix(int line) => new(readerName, origin, lineOffset + line);
    }

    private static ReadOnlyMemory<byte> GetConditionalEndOfInputMessage(ConditionalReaderError error, bool followsUnclosedDelimiter) => error switch
    {
        ConditionalReaderError.UnaryOperand => followsUnclosedDelimiter ? MissingConditionalUnaryArgument : MissingConditionalUnaryArgumentAtEnd,
        ConditionalReaderError.BinaryOperand => followsUnclosedDelimiter ? MissingConditionalBinaryArgument : MissingConditionalBinaryArgumentAtEnd,
        ConditionalReaderError.BinaryOperator => followsUnclosedDelimiter ? MissingConditionalBinaryOperator : MissingConditionalBinaryOperatorAtEnd,
        ConditionalReaderError.GroupClose => followsUnclosedDelimiter ? MissingConditionalGroup : MissingConditionalGroupAtEnd,
        ConditionalReaderError.MissingCloser => MissingConditionalClose,
        _ => followsUnclosedDelimiter ? UnreadConditionalToken : MissingConditionalTermAtEnd
    };

    internal async Task RejectHereDocumentSubstitutionAsync(
        ShellScanStatus status, ParserFailure? failure, ShellSource source, ScopedEvaluation scope,
        bool interruptedCapture)
    {
        if (failure?.CaptureDocumentInput is { } input)
            await WriteVerboseSourceAsync(input.Source, input.Read, input.Spelling).ConfigureAwait(false);
        if (failure?.CaptureWarnings is { } captureWarnings)
            await ReportHereDocumentCaptureWarningsAsync(captureWarnings.Warnings, scope).ConfigureAwait(false);
        if (failure?.UnclosedDelimiter is { } endOfInput)
        {
            var origin = endOfInput.PayloadLine != 0
                || (scope.Context.Coordinates.CaptureFunctionDepth.HasValue && !scope.InNestedCommandUnits)
                ? SyntaxDiagnosticOrigin.CommandSubstitution
                : scope.InEvalReader ? SyntaxDiagnosticOrigin.Eval : SyntaxDiagnosticOrigin.ScriptLine;
            await ReportUnclosedDelimiterAsync(endOfInput, HereDocumentExpansionLine(scope) + endOfInput.PayloadLine,
                scope.Context.DiagnosticName, origin, SyntaxDiagnosticDetail.Complete).ConfigureAwait(false);
        }
        else if (failure is { Kind: ParserFailureKind.SubstitutionGrammar, UnexpectedToken: { } token })
            await ReportExpandedCaptureTokenAsync(token, source, scope, ReaderErrexitEnabled(scope)).ConfigureAwait(false);
        else if (failure?.ArithmeticForHeader is { CaptureLine: > 0 } header)
        {
            var line = HereDocumentExpansionLine(scope) + header.CaptureLine;
            var detail = ReaderErrexitEnabled(scope) ? SyntaxDiagnosticDetail.PrimaryOnly : SyntaxDiagnosticDetail.Complete;
            await ReportArithmeticForHeaderAsync(header, scope.Context.DiagnosticName, SyntaxDiagnosticOrigin.CommandSubstitution,
                line, detail).ConfigureAwait(false);
        }
        else
        {
            await ReportExpansionDiagnosticAsync(ShellValue.FromText("here-document"),
                ShellValue.FromText(failure?.Error.ToDiagnosticMessage() ?? (status == ShellScanStatus.Incomplete
                    ? "unexpected end of substitution" : "invalid substitution"))).ConfigureAwait(false);
        }
        var kind = failure switch
        {
            { ExitsSubstitution: true, IsNestedSubstitution: true } => ExpansionErrorKind.HereDocumentNestedSyntax,
            { ArithmeticForHeader: { CaptureLine: > 0 } } => ExpansionErrorKind.HereDocumentArithmeticHeader,
            { ExitsSubstitution: true } or { UnclosedDelimiter: { Delimiter: ')', PayloadLine: > 0 } } =>
                ExpansionErrorKind.HereDocumentReaderSyntax,
            _ => ExpansionErrorKind.HereDocumentSyntax
        };
        if (interruptedCapture)
            _state.SuppressTemporaryLookup = true;
        _state.SetExpansionError(1, kind);
    }

    private Task ReportExpandedCaptureTokenAsync(UnexpectedSyntax token, ShellSource source, ScopedEvaluation scope, bool brief)
    {
        var line = GetCaptureDiagnosticLine(token, source.Bytes, HereDocumentExpansionLine(scope));
        var detail = brief ? SyntaxDiagnosticDetail.WithoutSourceLine : SyntaxDiagnosticDetail.Complete;
        return ReportUnexpectedSyntaxAsync(TrimCaptureDiagnosticLine(token, source.Bytes), scope.Context.DiagnosticName,
            SyntaxDiagnosticOrigin.CommandSubstitution, line, detail);
    }

    internal Task ReportHereDocumentCaptureWarningsAsync(IReadOnlyList<HereDocumentWarning> warnings, ScopedEvaluation scope) =>
        ReportHereDocumentWarningsAsync(warnings, HereDocumentExpansionLine(scope), scope.Context.DiagnosticName,
            fixedPrefix: GetHereDocumentWarningPrefix(scope));

    private static SyntaxDiagnosticPrefix GetHereDocumentParameterDiagnosticPrefix(ScopedEvaluation scope) =>
        GetHereDocumentWarningPrefix(scope) ?? GetCommandDiagnosticPrefix(scope.Context, HereDocumentExpansionLine(scope));

    private static SyntaxDiagnosticPrefix? GetHereDocumentWarningPrefix(ScopedEvaluation scope)
    {
        var line = scope.Context.Coordinates.HereDocumentWarningLine;
        return line != 0
            ? new SyntaxDiagnosticPrefix(scope.Context.DiagnosticName, SyntaxDiagnosticOrigin.ScriptLine, line)
            : null;
    }

    internal static int HereDocumentExpansionLine(ScopedEvaluation scope)
    {
        var coordinates = scope.Context.Coordinates;
        if (coordinates.CompoundHereDocumentLine == 0)
            return coordinates.Line;
        var readerDepth = coordinates.CaptureFunctionDepth ?? scope.LoadedSyntaxFunctionDepth.GetValueOrDefault();
        if ((scope.Context.FunctionContext?.Depth ?? 0) <= readerDepth)
            return coordinates.CompoundHereDocumentLine;
        return coordinates.FunctionBodyLine != 0 ? coordinates.FunctionBodyLine : coordinates.Line;
    }

    private Task ReportUnclosedDelimiterAsync(
        UnclosedDelimiter endOfInput, int line, ShellValue? readerName, SyntaxDiagnosticOrigin origin, SyntaxDiagnosticDetail detail) =>
        ReportUnclosedDelimiterAsync(endOfInput, line, readerName, ShellValue.Empty, origin, detail);

    private Task ReportUnclosedDelimiterAsync(
        UnclosedDelimiter endOfInput, int line, ShellValue? readerName, ShellValue subject, SyntaxDiagnosticOrigin origin,
        SyntaxDiagnosticDetail detail) =>
        ReportUnclosedDelimiterAsync(GetStdErrDescriptor(), endOfInput, line, readerName, subject, origin, detail);

    private async Task ReportUnclosedDelimiterAsync(FileDescriptor descriptor, UnclosedDelimiter endOfInput, int line,
        ShellValue? readerName, ShellValue subject, SyntaxDiagnosticOrigin origin, SyntaxDiagnosticDetail detail)
    {
        if (descriptor.IsClosed)
            return;
        if (origin == SyntaxDiagnosticOrigin.Script && (endOfInput.AtOpeningDelimiter || endOfInput.IncludeScriptLine))
            origin = SyntaxDiagnosticOrigin.ScriptLine;
        var prefix = new SyntaxDiagnosticPrefix(readerName, subject, origin, line);
        await WriteMissingDelimiterAsync(descriptor, prefix, endOfInput.Delimiter).ConfigureAwait(false);
        if (endOfInput.Conditional is { } conditional && detail != SyntaxDiagnosticDetail.PrimaryOnly)
        {
            var lineOffset = line - conditional.ReadLine;
            await WriteSyntaxDiagnosticLineAsync(descriptor, new SyntaxDiagnosticPrefix(readerName, subject, origin, lineOffset + conditional.ReasonLine),
                GetConditionalEndOfInputMessage(conditional.Error, followsUnclosedDelimiter: true)).ConfigureAwait(false);
            if (conditional.UnclosedGroupLines is { } groups)
                foreach (var groupLine in groups)
                    await WriteSyntaxDiagnosticLineAsync(descriptor, new SyntaxDiagnosticPrefix(readerName, subject, origin, lineOffset + groupLine),
                        MissingConditionalGroup).ConfigureAwait(false);
        }
    }

    private Task WriteMissingDelimiterAsync(FileDescriptor descriptor, SyntaxDiagnosticPrefix prefix, char delimiter) =>
        WriteSyntaxDiagnosticLineAsync(descriptor, prefix, delimiter switch
        {
            ')' => MissingCommandSubstitutionClose,
            '"' => MissingDoubleQuote,
            '\'' => MissingSingleQuote,
            '`' => MissingBacktick,
            _ => Utf8Text.EncodeLine($"unexpected EOF while looking for matching `{delimiter}'")
        });

    private async Task ReportReaderGrammarEndOfInputAsync(ShellValue? readerName, SyntaxDiagnosticOrigin origin, int line)
    {
        var descriptor = GetStdErrDescriptor();
        if (!descriptor.IsClosed)
            await WriteSyntaxDiagnosticLineAsync(descriptor, new SyntaxDiagnosticPrefix(readerName, origin, line),
                UnexpectedSyntaxEndOfInput).ConfigureAwait(false);
    }

    private async Task WriteSyntaxDiagnosticLineAsync(FileDescriptor descriptor, SyntaxDiagnosticPrefix prefix,
        ReadOnlyMemory<byte> message)
    {
        var prefixLength = prefix.Length;
        if (prefixLength == 0)
        {
            await ExecuteWriteAsync(descriptor, message).ConfigureAwait(false);
            return;
        }
        var length = (long)prefixLength + message.Length;
        if (!TryReserveDiagnostic(length, out var reservation))
            throw new MemoryBudgetExceededException();
        using var memory = reservation;
        using var diagnostic = ByteMemoryBuilder.CreateUnaccounted((int)length);
        prefix.AppendTo(diagnostic);
        diagnostic.Append(message);
        await ExecuteWriteAsync(descriptor, diagnostic.ToMemory()).ConfigureAwait(false);
    }

    private Task ReportCaptureHereDocumentWarningsAsync(CaptureHereDocumentWarnings captured, ShellValue? readerName, int offset, int line) =>
        ReportHereDocumentWarningsAsync(captured.Warnings, offset + captured.LineOffset, readerName,
            fixedPrefix: new SyntaxDiagnosticPrefix(readerName,
                line > 0 ? SyntaxDiagnosticOrigin.ScriptLine : SyntaxDiagnosticOrigin.Script, Math.Max(1, line)));

    private Task ReportHereDocumentWarningsAsync(
        IReadOnlyList<HereDocumentWarning> warnings, int offset, ShellValue? readerName,
        SyntaxDiagnosticPrefix? fixedPrefix) =>
        ReportReaderHereDocumentsAsync(default, warnings, offset, readerName, useDocumentLine: false, fixedPrefix);

    private async Task ReportReaderHereDocumentsAsync(
        ReaderInput input, IReadOnlyList<HereDocumentWarning>? warnings, int offset, ShellValue? readerName,
        bool useDocumentLine, SyntaxDiagnosticPrefix? fixedPrefix)
    {
        if (warnings == null)
        {
            await WriteVerboseSourceAsync(input.Source, input.Read, input.Spelling).ConfigureAwait(false);
            return;
        }

        var descriptor = GetStdErrDescriptor();
        if (descriptor.IsClosed)
            return;

        var remainingStart = input.Read.Start.Value;
        var readEnd = _state.HasOption(ShellOption.Verbose) ? input.Read.End.Value : remainingStart;
        foreach (var warning in warnings)
        {
            CheckCancellation();
            var next = warning.SourceEchoOffset == 0 ? readEnd
                : Math.Clamp(warning.SourceEchoOffset, remainingStart, readEnd);
            if (next != remainingStart)
            {
                await WriteVerboseSourceAsync(input.Source, remainingStart..next, input.Spelling).ConfigureAwait(false);
                remainingStart = next;
            }
            var warningLine = warning.Line + offset;
            var readerLine = useDocumentLine && warning.PendingCaptureDocuments == 0 ? warning.Line : warning.ReaderLine;
            var reachedPrefix = fixedPrefix ?? (readerLine == 0 ? default
                : new SyntaxDiagnosticPrefix(readerName, SyntaxDiagnosticOrigin.ScriptLine, readerLine + offset));
            if (warning.PendingCaptureDocuments != 0)
            {
                await WriteDiagnosticAsync(descriptor, [HereDocumentWarningName],
                    [PendingCaptureWarningPrefix, ShellValue.FromInteger(warning.PendingCaptureDocuments),
                        warning.PendingCaptureDocuments == 1 ? PendingCaptureWarningSingular : PendingCaptureWarningPlural],
                    scope: null, reachedPrefix).ConfigureAwait(false);
                continue;
            }
            await WriteDiagnosticAsync(descriptor, [HereDocumentWarningName],
                [HereDocumentWarningPrefix, ShellValue.FromInteger(warningLine), HereDocumentWarningDelimiter,
                    warning.Delimiter.ToValue(), HereDocumentWarningClose], scope: null, reachedPrefix).ConfigureAwait(false);
        }
        if (remainingStart < readEnd)
            await WriteVerboseSourceAsync(input.Source, remainingStart..readEnd, input.Spelling).ConfigureAwait(false);
    }

    /// <summary>
    /// Emits an append operation, retaining downstream closure and any known failure cause.
    /// </summary>
    internal ValueTask<DescriptorWriteResult> ExecuteWriteAsync(FileDescriptor fileDescriptor, ReadOnlyMemory<byte> content) =>
        CompleteWriteAsync(fileDescriptor, content);

    /// <summary>Settles queued diagnostics for an output the shell has already closed.</summary>
    private ValueTask<DescriptorWriteResult> CompleteClosedWriteAsync() =>
        CompleteWriteAsync(destination: null, content: ReadOnlyMemory<byte>.Empty);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<DescriptorWriteResult> CompleteWriteAsync(FileDescriptor? destination, ReadOnlyMemory<byte> content)
    {
        CheckCancellation();
        await FlushGlobIgnoreDiagnosticsAsync().ConfigureAwait(false);
        // Keep the buffer and descriptor borrowed until the host finishes the write.
        if (destination is not { } descriptor)
        {
            CheckCancellation();
            return DescriptorWriteResult.WriteFailure;
        }
        var writer = SelectEngineWriter();
        var result = writer != null
            ? await writer(descriptor, content).ConfigureAwait(false)
            : await WriteOperation.AsTask(PublishOperation, descriptor, content).ConfigureAwait(false);
        CheckCancellation();
        return result;
    }

    /// <summary>
    /// Executes file tests and evaluates the aggregated result with a provided evaluator.
    /// </summary>
    private async Task<int> ExecuteFileTestsForEvaluationAsync(
        IReadOnlyList<UnresolvedFileTest> tests,
        Func<IReadOnlyList<bool>, bool> evaluator)
    {
        CheckCancellation();
        using var lookupMemory = new MemoryCapacity(Memory.Budget, MemoryCapacity.ArrayBackingBytes<bool>(tests.Count));
        var currentDirectory = _state.CurrentDirectory;
        List<FileDescriptor>? terminalDescriptors = null;
        List<int>? terminalResultIndices = null;
        FilePathLookup.BatchComparer? pathComparer = null;
        PathLookupBatch<FilePathLookup>? kindPaths = null;
        PathLookupBatch<FilePathLookup>? metadataPaths = null;
        PathLookupBatch<FilePathLookup>? sizePaths = null;
        var unaryPathIndices = Array.Empty<int>();
        List<(int TestIndex, FileTimeComparison Comparison, int Left, int Right)>? comparisons = null;
        List<(int TestIndex, int Left, int Right)>? identityTests = null;
        var results = new bool[tests.Count];
        for (var index = 0; index < tests.Count; index++)
        {
            CheckCancellation();
            var test = tests[index];
            if (test.TryGetTerminal(out var terminal))
            {
                lookupMemory.PrepareListCapacity(terminalDescriptors ??= [], 1);
                lookupMemory.PrepareListCapacity(terminalResultIndices ??= [], 1);
                terminalDescriptors.Add(_state.CurrentRedirectionTable?.Resolve(terminal) ?? FileDescriptor.Closed);
                terminalResultIndices.Add(index);
            }
            else if (test.Kind.ComparesIdentity)
            {
                var (first, second) = test.ComparedPaths;
                if (TryReadFileOperand(first, currentDirectory, out var left) && left is not null
                    && TryReadFileOperand(second, currentDirectory, out var right) && right is not null)
                {
                    lookupMemory.PrepareListCapacity(identityTests ??= [], 1);
                    metadataPaths ??= CreatePathBatch();
                    identityTests.Add((index, AddPath(metadataPaths, left, FileLinkFollowing.Follow),
                        AddPath(metadataPaths, right, FileLinkFollowing.Follow)));
                }
            }
            else if (test.Kind.TimeComparison is { } comparison)
            {
                var (first, second) = test.ComparedPaths;
                if (TryReadFileOperand(first, currentDirectory, out var left)
                    && TryReadFileOperand(second, currentDirectory, out var right))
                {
                    lookupMemory.PrepareListCapacity(comparisons ??= [], 1);
                    comparisons.Add((index, comparison,
                        left is null ? -1 : AddPath(metadataPaths ??= CreatePathBatch(), left, FileLinkFollowing.Follow),
                        right is null ? -1 : AddPath(metadataPaths ??= CreatePathBatch(), right, FileLinkFollowing.Follow)));
                }
            }
            else
            {
                var following = test.Kind.RequiredKind == FilePathKind.SymbolicLink
                    ? FileLinkFollowing.NoFollow : FileLinkFollowing.Follow;
                if (!TryReadFileOperand(test.UnaryPath, currentDirectory, out var path) || path is null)
                    continue;
                if (unaryPathIndices.Length == 0)
                {
                    lookupMemory.Grow(MemoryCapacity.ArrayBackingBytes<int>(tests.Count));
                    unaryPathIndices = new int[tests.Count];
                }
                var batch = test.Kind.MetadataPredicate is not null ? (metadataPaths ??= CreatePathBatch())
                    : test.Kind.IsNonEmpty ? (sizePaths ??= CreatePathBatch()) : (kindPaths ??= CreatePathBatch());
                // Zero denotes a predicate without a unary path response.
                unaryPathIndices[index] = AddPath(batch, path, following) + 1;
            }
        }

        // The evaluator retains one ordered response slot per request through result mapping.
        // Referenced payloads and provider scratch remain under their original owners.
        lookupMemory.Grow(MemoryCapacity.ArrayBackingBytes<FilePathResolutionResult>(kindPaths?.Paths.Count ?? 0)
            + MemoryCapacity.ArrayBackingBytes<FilePathResolutionResult>(metadataPaths?.Paths.Count ?? 0)
            + MemoryCapacity.ArrayBackingBytes<FilePathResolutionResult>(sizePaths?.Paths.Count ?? 0)
            + MemoryCapacity.ArrayBackingBytes<bool>(terminalDescriptors?.Count ?? 0));

        // Kind, metadata and exact-size failures remain independent. Hosts validate traversal
        // before fetching content; lexical normalization here would erase symbolic-link semantics.
        var kinds = await ReadPathsAsync(kindPaths, FilePathInfoRequest.KindOnly).ConfigureAwait(false);
        var infos = await ReadPathsAsync(metadataPaths, FilePathInfoRequest.Metadata).ConfigureAwait(false);
        var sizes = await ReadPathsAsync(sizePaths, FilePathInfoRequest.MetadataWithExactSize).ConfigureAwait(false);
        for (var index = 0; index < unaryPathIndices.Length; index++)
        {
            CheckCancellation();
            var pathIndex = unaryPathIndices[index] - 1;
            if (pathIndex < 0)
                continue;
            var test = tests[index];
            var result = test.Kind.MetadataPredicate is not null ? infos[pathIndex]
                : test.Kind.IsNonEmpty ? sizes[pathIndex] : kinds[pathIndex];
            if (result.Error is not null)
                continue;
            var info = result.Info;
            if (test.Kind.MetadataPredicate is { } predicate)
            {
                if (!info.HasMetadata)
                    continue;
                results[index] = predicate switch
                {
                    FileMetadataPredicate.ModifiedSinceAccess => info.Metadata.AccessedAt is { } accessedAt
                        && info.Metadata.ModifiedAt > accessedAt,
                    FileMetadataPredicate.Writable => (info.Metadata.EffectiveAccess & FileAccessRights.Write) != 0,
                    FileMetadataPredicate.Readable => (info.Metadata.EffectiveAccess & FileAccessRights.Read) != 0,
                    FileMetadataPredicate.Executable => (info.Metadata.EffectiveAccess & FileAccessRights.Execute) != 0,
                    FileMetadataPredicate.SetUserId => info.Metadata.SpecialModeBits is { } userBits
                        && (userBits & FileSpecialModeBits.SetUserId) != 0,
                    FileMetadataPredicate.SetGroupId => info.Metadata.SpecialModeBits is { } groupBits
                        && (groupBits & FileSpecialModeBits.SetGroupId) != 0,
                    FileMetadataPredicate.Sticky => info.Metadata.SpecialModeBits is { } stickyBits
                        && (stickyBits & FileSpecialModeBits.Sticky) != 0,
                    FileMetadataPredicate.OwnedByEffectiveUser => info.Metadata.OwnershipMatch is { } userOwnership
                        && (userOwnership & FileOwnershipMatch.EffectiveUser) != 0,
                    FileMetadataPredicate.OwnedByEffectiveGroup => info.Metadata.OwnershipMatch is { } groupOwnership
                        && (groupOwnership & FileOwnershipMatch.EffectiveGroup) != 0,
                    _ => throw new InvalidOperationException("Unsupported metadata predicate.")
                };
            }
            else if (test.Kind.IsNonEmpty)
                results[index] = info.Kind != FilePathKind.Missing && info.Metadata.GetRequiredSize() > 0;
            else
                results[index] = test.Kind.RequiredKind is { } requiredKind
                    ? info.Kind == requiredKind : info.Kind != FilePathKind.Missing;
        }
        if (comparisons != null)
        {
            foreach (var comparison in comparisons)
                results[comparison.TestIndex] = CompareTimes(comparison.Comparison,
                    comparison.Left < 0 ? default : infos[comparison.Left],
                    comparison.Right < 0 ? default : infos[comparison.Right]);
        }
        if (identityTests != null)
        {
            foreach (var test in identityTests)
            {
                var left = infos[test.Left];
                var right = infos[test.Right];
                if (left.Error is not null || right.Error is not null)
                    continue;
                results[test.TestIndex] = left.Info.HasMetadata && right.Info.HasMetadata
                    && left.Info.Metadata.Identity is { } leftIdentity
                    && right.Info.Metadata.Identity is { } rightIdentity && leftIdentity == rightIdentity;
            }
        }
        if (terminalDescriptors != null && terminalResultIndices != null)
        {
            CheckCancellation();
            var terminalStatuses = await TerminalStatusesOperation.AsTask(PublishOperation, terminalDescriptors)
                .ConfigureAwait(false);
            CheckCancellation();
            for (var index = 0; index < terminalDescriptors.Count; index++)
                results[terminalResultIndices[index]] = terminalStatuses[index];
        }
        CheckCancellation();
        return evaluator(results) ? 0 : 1;

        PathLookupBatch<FilePathLookup> CreatePathBatch() =>
            new(pathComparer ??= new FilePathLookup.BatchComparer(currentDirectory));

        int AddPath(PathLookupBatch<FilePathLookup> batch, RawShellPath operand, FileLinkFollowing following)
        {
            if (batch.TryGetIndex((operand, following), out var index))
                return index;

            var bytes = 40L;
            if (operand.Raw[0] != '/')
            {
                var prefixLength = currentDirectory.IsRoot ? 1 : currentDirectory.Path.Length + 1;
                bytes += 32L + 2L * (prefixLength + operand.Raw.Length);
            }

            lookupMemory.Grow(bytes);
            return batch.AddDistinct(new FilePathLookup(operand, currentDirectory, following), lookupMemory);
        }

        async Task<IReadOnlyList<FilePathResolutionResult>> ReadPathsAsync(
            PathLookupBatch<FilePathLookup>? paths, FilePathInfoRequest request)
        {
            CheckCancellation();
            if (paths == null)
                return Array.Empty<FilePathResolutionResult>();
            // A cancelled wait cannot release the borrowed paths before the host has settled.
            var infos = await PathInfosOperation.AsTask(PublishOperation, paths.Paths, request, GetFileLookupFrame())
                .ConfigureAwait(false);
            CheckCancellation();
            return infos;
        }

        static bool CompareTimes(FileTimeComparison comparison, FilePathResolutionResult left, FilePathResolutionResult right)
        {
            // Time comparisons treat a non-directory traversal as a missing operand.
            // Other lookup failures do not establish absence, even when the other operand exists.
            if (left.Error is { Kind: not OperationErrorKind.NotDirectory }
                || right.Error is { Kind: not OperationErrorKind.NotDirectory })
                return false;
            var leftInfo = left.Error is null ? left.Info : FilePathInfo.FromKind(FilePathKind.Missing);
            var rightInfo = right.Error is null ? right.Info : FilePathInfo.FromKind(FilePathKind.Missing);
            return comparison switch
            {
                FileTimeComparison.NewerThan => leftInfo.Kind != FilePathKind.Missing
                    && (rightInfo.Kind == FilePathKind.Missing || leftInfo.Metadata.ModifiedAt > rightInfo.Metadata.ModifiedAt),
                FileTimeComparison.OlderThan => rightInfo.Kind != FilePathKind.Missing
                    && (leftInfo.Kind == FilePathKind.Missing || leftInfo.Metadata.ModifiedAt < rightInfo.Metadata.ModifiedAt),
                _ => throw new ArgumentOutOfRangeException(nameof(comparison))
            };
        }
    }

    /// <summary>
    /// Emits a bounded line-read operation on a borrowed descriptor and returns its result.
    /// </summary>
    /// <param name="destinationBudget">Owns the copied batch, or null to retain it with the descriptor.</param>
    /// <param name="fileDescriptor">The host descriptor to read.</param>
    /// <param name="limit">The positive maximum number of records to return.</param>
    public Task<ReadResult> ExecuteReadAsync(FileDescriptor fileDescriptor, int limit, IMemoryBudget? destinationBudget) =>
        ExecuteReadBatchAsync(fileDescriptor, limit, destinationBudget, retainImmutable: false);

    private async Task<ReadResult> ExecuteReadBatchAsync(
        FileDescriptor fileDescriptor, int limit, IMemoryBudget? destinationBudget, bool retainImmutable)
    {
        CheckCancellation();
        // The host may still be reading into storage owned by the caller after cancellation.
        var result = await ReadLineOperation.ReadBatchAsync(PublishOperation, fileDescriptor, limit, destinationBudget, retainImmutable)
            .ConfigureAwait(false);
        CheckCancellation();
        return result;
    }

    private async Task<ReadResult> ExecuteReusableLineReadAsync(FileDescriptor descriptor, ByteMemoryBuilder destination)
    {
        CheckCancellation();
        var result = await ReadLineOperation.ReadReusableLineAsync(PublishOperation, descriptor, destination).ConfigureAwait(false);
        CheckCancellation();
        return result;
    }

    /// <summary>
    /// Reads bounded source, then executes complete command units in the caller's context.
    /// </summary>
    private async Task<EvaluationResult> ExecuteSourceAsync(string commandName, string path, ScopedEvaluation scope,
        Variables.PositionalParametersScope? callerPositionals)
    {
        var searchPath = _state.HasOption(ShellOption.SourcePath) && !path.Contains('/')
            && scope.Variables.TryGetScalar("PATH", out var value)
            ? value.Bytes : ReadOnlyMemory<byte>.Empty;
        using var lookupMemory = searchPath.IsEmpty ? null : new MemoryCapacity(Memory.Budget, 0);
        var (open, openedPath, currentSearchEntry) = lookupMemory != null && RawShellPath.TryParse(path, out var fileName)
            ? await SearchSourcePathAsync(fileName, searchPath, scope, lookupMemory).ConfigureAwait(false)
            : (await ExecuteOpenFileAsync(path, FileOpenMode.Read).ConfigureAwait(false), path, false);
        var descriptor = open.FileDescriptor;
        if (!descriptor.HasValue)
        {
            if (open.Error is { Message.Length: > 0 } error)
                await ReportSourceOpenFailureAsync(commandName, openedPath, error, scope.Context).ConfigureAwait(false);
            return EvaluationResult.FromExitCode(1);
        }

        var sourceMemory = new SourceMemory(Memory.Budget.CreateScope());
        OperationError? closeError = null;
        try
        {
            BoundedReadResult input;
            var readFailed = false;
            Exception? readException = null;
            try
            {
                lookupMemory?.ReleaseUnusedCapacityOnPublication();
                var expectedLength = open.ReadSize is { } size && size <= Parser.MaximumScriptBytes ? (int)size : 0;
                input = await ReadStagedSourceAsync(descriptor.Value, expectedLength, sourceMemory.Budget).ConfigureAwait(false);
                readFailed = input is not BoundedReadResult.Complete;
            }
            catch (Exception error)
            {
                readException = error;
                throw;
            }
            finally
            {
                closeError = await CloseOwnedDescriptorAsync(descriptor.Value, operationFailed: readException != null || readFailed).ConfigureAwait(false);
            }

            if (closeError is { } closeFailure)
            {
                await WriteOperationDiagnosticAsync(GetStdErrDescriptor(), "shell: ", openedPath, closeFailure).ConfigureAwait(false);
                return EvaluationResult.FromExitCode(1);
            }
            if (input is BoundedReadResult.Failed)
                return EvaluationResult.FromExitCode(1);
            if (input is BoundedReadResult.TooLarge)
            {
                await ReportSyntaxErrorAsync(new SyntaxError(Parser.ScriptSizeLimitMessage, 0)).ConfigureAwait(false);
                return EvaluationResult.FromExitCode(2);
            }

            // The source can outlive this invocation through its function definitions.
            sourceMemory.OwnDiagnosticName(openedPath, currentSearchEntry);
            lookupMemory?.Dispose();
            using var caller = scope.Variables.EnterCaller(sourceMemory.GetDiagnosticName(inFunction: false) ?? ShellValue.Empty,
                scope.Context.Coordinates.Line, CallerFrameKind.Source, ShellValue.Empty, Memory);
            // The active command owns the frame until the sourced invocation and its children settle.
            Memory.Charge(48);
            var sourceScope = scope with
            {
                Context = new EvaluationContext(scope.Context.LoopDepth, scope.Context.FunctionContext, ReturnTargetKind.Source)
                {
                    GlobalPrefixes = scope.Context.GlobalPrefixes,
                    ErrexitIgnored = scope.Context.ErrexitIgnored,
                    TraceReaderDepth = scope.Context.TraceReaderDepth,
                    CallerSource = new SourceCallerFrame(scope.Context.FunctionContext?.Depth ?? 0,
                        scope.Context.CallerSource, callerPositionals, scope.Context.SourceMemory),
                    SourceMemory = sourceMemory
                }
            };
            return await EvaluateCommandUnitsAsync(
                ShellSource.FromBytes(((BoundedReadResult.Complete)input).Content), sourceScope, ScriptExecutionKind.Source)
                .ConfigureAwait(false);
        }
        finally
        {
            sourceMemory.Release();
        }
    }

    private async Task<BoundedReadResult> ReadStagedSourceAsync(FileDescriptor descriptor, int expectedLength, IMemoryBudget budget)
    {
        const int LineBatchLimit = 128;
        using var output = new ByteMemoryBuilder(budget, expectedLength);
        while (true)
        {
            CheckCancellation();
            using var batch = budget.CreateScope();
            CheckCancellation();
            var read = await ReadLineOperation.ReadSourceAsync(PublishOperation, descriptor, LineBatchLimit,
                new SourceReadDestination(output, Parser.MaximumScriptBytes, batch)).ConfigureAwait(false);
            CheckCancellation();
            if (read.Kind == SourceReadKind.Failed)
                return new BoundedReadResult.Failed(read.Outcome);
            if (read.Kind == SourceReadKind.TooLarge)
                return new BoundedReadResult.TooLarge();

            if (read.Kind == SourceReadKind.SteppedBatch)
            {
                var pending = read.PendingLineBytes;
                if (pending.Length > Parser.MaximumScriptBytes - output.Length)
                    return new BoundedReadResult.TooLarge();
                output.Append(pending.Span, exactCapacity: read.Outcome.ReachedEoF);
            }
            if (read.Outcome.ReachedEoF)
                break;
        }
        return new BoundedReadResult.Complete(output.DetachSnapshot());
    }

    /// <summary>
    /// Emits a run-command operation and renders any negotiated launch diagnostic.
    /// </summary>
    private async Task<CommandExecutionResult> ExecuteRunCommandAsync(CommandInvocation command, ScopedEvaluation scope, bool exec,
        ShellLevelDiagnostic levelDiagnostic, FileDescriptor? deferredLevelStderr)
    {
        CheckCancellation();
        var levelStderr = deferredLevelStderr ?? command.StdErr;
        var reportLevel = !levelStderr.IsClosed && !levelDiagnostic.IsEmpty;
        if (reportLevel && deferredLevelStderr == null
            && await ReachesLaunchAttemptAsync(command.CommandName, command.CurrentDirectory, command.Environment)
                .ConfigureAwait(false))
        {
            await ReportReplacementShellLevelAsync(levelDiagnostic, levelStderr, scope.Context).ConfigureAwait(false);
            reportLevel = false;
        }
        // The current redirection frame retains stderr until the command and any launch diagnostic settle.
        var result = await RunCommand.AsTask(PublishOperation, command, canReportLaunchFailure: true, out var request)
            .ConfigureAwait(false);
        CheckCancellation();
        if (reportLevel && result is CommandExecutionResult.Completed)
            await ReportReplacementShellLevelAsync(levelDiagnostic, levelStderr, scope.Context).ConfigureAwait(false);
        if (!request.CallerReportsLaunchFailure || command.StdErr.IsClosed || result is CommandExecutionResult.Completed)
            return result;

        const string cannotExecute = "cannot execute: ";
        var name = command.CommandName;
        var directPath = name.Contains('/');
        var error = result is CommandExecutionResult.NotExecutable notExecutable ? notExecutable.Error
            : new OperationError(directPath ? "No such file or directory\n" : exec ? "not found\n" : "command not found\n");
        var directExec = exec && directPath;
        var directory = directExec && !name.StartsWith('/') ? command.CurrentDirectory : null;
        var sourcePrefix = exec && scope.Context.SourceMemory?.Kind == SourceMemory.ReaderKind.ImportedFunction
            ? GetBuiltinDiagnosticPrefix(scope.Context) : GetCommandDiagnosticPrefix(scope);
        var namedExec = exec && !directPath;
        var prefix = namedExec ? "exec: " : string.Empty;
        var detail = namedExec && error.Kind == OperationErrorKind.IsDirectory ? cannotExecute : string.Empty;
        var written = await WriteOperationDiagnosticAsync(command.StdErr, ShellValue.Empty, prefix, name, error,
            sourcePrefix, directory, detail).ConfigureAwait(false);
        if (written is { CanAcceptMore: true } && directExec
            && error.Kind is OperationErrorKind.IsDirectory or OperationErrorKind.NotDirectory or OperationErrorKind.PermissionDenied)
        {
            await WriteOperationDiagnosticAsync(command.StdErr, ShellValue.Empty, "exec: ", name, error, sourcePrefix,
                directory, cannotExecute).ConfigureAwait(false);
        }
        return result;
    }

    private async ValueTask<bool> ReachesLaunchAttemptAsync(string name, ShellPath directory,
        IReadOnlyList<EnvironmentVariable> environment)
    {
        CheckCancellation();
        // A direct path reaches a launch attempt even when it is absent.
        if (name.Contains('/'))
            return true;
        Memory.Charge(MemoryCapacity.ArrayBackingBytes<string>(1));
        var lookup = await ResolveCommandsOperation.AsTask(PublishOperation, [name], directory, environment).ConfigureAwait(false);
        CheckCancellation();
        return lookup[0] is CommandLookupResult.Found;
    }

    private async Task ReportReplacementShellLevelAsync(ShellLevelDiagnostic diagnostic, FileDescriptor descriptor,
        EvaluationContext context)
    {
        var prefix = GetBuiltinDiagnosticPrefix(context);
        if (diagnostic.ExcessiveLevel != 0)
            await WriteDiagnosticAsync(descriptor, [WarningSubject],
                [ShellLevelWarningMessage, ShellValue.FromInteger(diagnostic.ExcessiveLevel), ShellLevelReset],
                scope: null, prefix).ConfigureAwait(false);
        if (!diagnostic.ReadonlyName.IsEmpty)
            await WriteDiagnosticAsync(descriptor, [diagnostic.ReadonlyName.ToValue()],
                [ShellValue.FromText("readonly variable")], scope: null, prefix).ConfigureAwait(false);
    }

    /// <summary>
    /// Emits a create-pipe operation and returns both endpoints or an acquisition failure.
    /// </summary>
    internal async Task<PipeCreationResult> ExecuteCreatePipeAsync()
    {
        CheckCancellation();
        var result = await CreatePipeOperation.AsTask(PublishOperation).ConfigureAwait(false);
        if (_cancellationToken.IsCancellationRequested)
        {
            // A successful acquisition transfers both handles even if cancellation raced the response.
            if (result.Descriptors is { } pipe)
                await CloseDescriptorsAsync([pipe.Write, pipe.Read], operationFailed: true).ConfigureAwait(false);
            CheckCancellation();
        }
        return result;
    }

    /// <summary>Transfers a here-input's writer/payload to an independent owner registered on its reader.</summary>
    internal async Task<OperationError?> StartPipeInputAsync(
        PipeDescriptors pipe, IReadOnlyList<ExpandedWord> fields, int length, bool appendNewline)
    {
        var inputs = _pipeInputs ?? throw new InvalidOperationException("Here-input registration was not prepared.");
        PipeInputWriter writer;
        try
        {
            CheckCancellation();
            writer = new PipeInputWriter(pipe, fields, length, appendNewline, Memory.Budget);
        }
        catch
        {
            await CloseOwnedDescriptorAsync(pipe.Write, operationFailed: true).ConfigureAwait(false);
            throw;
        }
        inputs.Add(pipe.Read, writer);
        var completion = new TaskCompletionSource<OperationError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        PublishOperation(new StartPipeInputOperation(completion, writer));
        // Keep the registration/payload until dispatch settles, even if the caller cancels startup.
        var result = await completion.Task.ConfigureAwait(false);
        CheckCancellation();
        return result;
    }

    /// <summary>
    /// Emits a list-directory operation and retains its outcome until glob expansion consumes it.
    /// </summary>
    async Task<DirectoryListingResult> IFileTester.ListDirectoryAsync(string path)
    {
        CheckCancellation();
        if (!RawShellPath.TryParse(path, out var raw))
            return DirectoryListingResult.Failure(new OperationError("Invalid file path\n"));
        // Keep the candidate generation admitted until the host settles its borrowed path.
        var result = await ListDirectoryOperation.AsTask(PublishOperation,
            new FilePathLookup(raw, _state.CurrentDirectory, FileLinkFollowing.Follow), GetFileLookupFrame()).ConfigureAwait(false);
        CheckCancellation();
        return result;
    }

    private static bool TryReadFileOperand(string operand, ShellPath currentDirectory, out RawShellPath? path)
    {
        // An empty operand denotes a missing path, including in time comparisons.
        path = null;
        if (operand.Length == 0)
            return true;
        var prefix = operand.StartsWith('/') ? "" : currentDirectory.Path;
        return PathResolution.FitsPathLimits(prefix, operand) && RawShellPath.TryParse(operand, out path);
    }

    /// <summary>
    /// Emits an open-file operation and returns the allocated descriptor.
    /// </summary>
    internal Task<FileOpenResult> ExecuteOpenFileAsync(string path, FileOpenMode mode)
    {
        if (!RawShellPath.TryParse(path, out var raw))
            return Task.FromResult(FileOpenResult.Failed(new OperationError("Invalid file path\n")));
        return ExecuteOpenFileAsync(raw, mode);
    }

    private Task<FileOpenResult> ExecuteOpenFileAsync(RawShellPath path, FileOpenMode mode)
    {
        CheckCancellation();
        // A successful open transfers ownership even if cancellation races its completion.
        return OpenFileOperation.AsTask(PublishOperation,
            new FilePathLookup(path, _state.CurrentDirectory, FileLinkFollowing.Follow), mode, GetFileLookupFrame());
    }

    /// <summary>Transfers an owned descriptor to the host and awaits cleanup without cancellation.</summary>
    private Task<OperationError?> CloseOwnedDescriptorAsync(FileDescriptor descriptor) =>
        CloseOwnedDescriptorAsync(descriptor, this);

    /// <summary>Settles a single owned close while preserving an earlier scope failure.</summary>
    internal async Task<OperationError?> CloseOwnedDescriptorAsync(FileDescriptor descriptor, bool operationFailed)
    {
        try
        {
            var error = await CloseOwnedDescriptorAsync(descriptor).ConfigureAwait(false);
            return operationFailed ? null : error;
        }
        catch (Exception) when (operationFailed)
        {
            return null;
        }
    }

    private async Task<OperationError?> CloseOwnedDescriptorAsync(FileDescriptor descriptor, Evaluation owner)
    {
        var source = new TaskCompletionSource<OperationError?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = owner._pipeInputs != null && owner._pipeInputs.Remove(descriptor, out var writer) ? writer : null;
        try
        {
            PublishOperation(new CloseDescriptorOperation(source, descriptor) { PipeInput = input });
            return await source.Task.ConfigureAwait(false);
        }
        finally
        {
            owner.MarkDescriptorClosed(descriptor);
        }
    }

    /// <summary>Reads a file substitution's redirection in the selected shell context.</summary>
    internal async Task<CommandSubstitutionResult> ReadInputSubstitutionAsync(
        IReadOnlyList<Redirection> redirections, ScopedEvaluation scope, bool writeToCapture)
    {
        // The direct $(<file) shortcut expands in the caller but owns a separate command's lookups.
        var fileLookups = BeginFileLookupBoundary(active: true);
        var commandCompleted = false;
        try
        {
            var result = await ReadInputSubstitutionCoreAsync(redirections, scope, writeToCapture).ConfigureAwait(false);
            commandCompleted = true;
            return result;
        }
        finally
        {
            await fileLookups.EndAsync(commandCompleted).ConfigureAwait(false);
        }
    }

    private async Task<CommandSubstitutionResult> ReadInputSubstitutionCoreAsync(
        IReadOnlyList<Redirection> redirections, ScopedEvaluation scope, bool writeToCapture)
    {
        var redirectionScope = await OpenRedirectionScopeAsync(redirections, scope,
            RedirectionPersistence.None, RedirectionLifetime.Command, RedirectionOrigin.InputSubstitution, reportMoveRestorationFailure: false)
            .ConfigureAwait(false);
        var result = new CommandSubstitutionResult(ShellValue.Empty, 1, IgnoredNuls: false);
        OperationError? closeError;
        try
        {
            if (_state.FatalExpansion is { } targetFailure)
                result = result with { ExitCode = targetFailure.ExitCode };
            else if (_state.TryConsumeExpansionError(out var redirectionStatus))
            {
                result = result with { ExitCode = redirectionStatus };
                if (!writeToCapture && redirectionScope.InputOpenFailed && _state.ErrexitEnabled)
                    SetFatalExpansionError(ExpansionFailureKind.InputSubstitution);
            }
            else if (writeToCapture)
            {
                CheckCancellation();
                var completion = new TaskCompletionSource<SubstitutionInputCopyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                PublishOperation(new CopySubstitutionInputOperation(completion, GetStdInDescriptor(), GetStdOutDescriptor()));
                var copy = await completion.Task.ConfigureAwait(false);
                CheckCancellation();
                if (copy.Error is { } copyError)
                    await ReportOperationErrorAsync(copyError).ConfigureAwait(false);
                if (copy.Outcome == SubstitutionInputCopyOutcome.ReachedEof)
                    result = result with { ExitCode = 0 };
            }
            else
            {
                using var outputMemory = Memory.Budget.CreateScope();
                CheckCancellation();
                var completion = new TaskCompletionSource<BoundedReadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                PublishOperation(new ReadSubstitutionInputOperation(completion, GetStdInDescriptor(), outputMemory));
                // Keep both the read buffer owner and the descriptor until the host operation settles.
                var read = await completion.Task.ConfigureAwait(false);
                CheckCancellation();
                switch (read)
                {
                    case BoundedReadResult.Complete complete:
                        result = CommandSubstitutionResult.FromCapture(complete.Content, 0, Memory);
                        break;
                    case BoundedReadResult.Failed { Failure.Error: { } error }:
                        await ReportOperationErrorAsync(error).ConfigureAwait(false);
                        break;
                    case BoundedReadResult.TooLarge:
                        throw new ByteMemoryBuilder.LimitExceededException();
                    default:
                        throw new InvalidOperationException("Unexpected file substitution read outcome.");
                }
            }
        }
        finally
        {
            closeError = await redirectionScope.CloseAsync(operationFailed: result.ExitCode != 0).ConfigureAwait(false);
        }
        if (closeError is { } failure)
        {
            await ReportOperationErrorAsync(failure).ConfigureAwait(false);
            return result with { ExitCode = 1 };
        }
        return result;
    }

    private static readonly ReadOnlyMemory<byte> CommandSubstitutionNulWarning =
        "warning: command substitution: ignored null byte in input\n"u8.ToArray();

    /// <summary>
    /// Returns substitution bytes after discarding NULs and trailing LF bytes, preserving CR.
    /// Records nested status for later expansions and assignment-only completion.
    /// </summary>
    internal async Task<ShellValue> ExecuteCommandSubstitutionAsync(CommandSubstitutionSyntax script, ScopedEvaluation scope)
    {
        // Modern word captures run from rendered commands. Here-document captures use authored bytes.
        var emptyBody = script switch
        {
            CommandSubstitutionSyntax.Parsed { CanRenderBody: true, Script.Commands.Count: 0 } =>
                scope.ExpansionOrigin != LegacySubstitutionOrigin.HereDocument || IsBlank(script.Source),
            CommandSubstitutionSyntax.Legacy or CommandSubstitutionSyntax.Deferred => IsBlank(script.Source),
            _ => false
        };
        if (emptyBody)
        {
            CheckCancellation();
            return ShellValue.Empty;
        }

        // Before the child starts, the caller reads the rendered capture from its current line.
        if (script is CommandSubstitutionSyntax.Parsed parsed)
            ApplyReadFunctionBraceLine(scope.Context.Coordinates.Line, parsed.Script.RenderedFunctionBraceLine);
        var evaluation = new CommandSubstitutionEvaluation(script);
        var result = await evaluation.EvaluateAsync(scope).ConfigureAwait(false);
        _state.LastExitCode = result.ExitCode;
        _state.LastCommandSubstitutionExitCode = result.ExitCode;
        if (result.IgnoredNuls)
        {
            var descriptor = GetStdErrDescriptor();
            var prefix = descriptor.IsClosed ? default : GetCommandDiagnosticPrefix(scope);
            await WriteSyntaxDiagnosticLineAsync(descriptor, prefix, CommandSubstitutionNulWarning).ConfigureAwait(false);
        }
        return result.Output;

        static bool IsBlank(ShellSource source) =>
            source.AsSpan().IndexOfAnyExcept((byte)' ', (byte)'\t', (byte)'\n') < 0;
    }

    /// <summary>
    /// Resolves STDOUT descriptor, honoring redirection context and explicit overrides.
    /// </summary>
    internal FileDescriptor GetStdOutDescriptor() =>
        _state.GetStdOutOverride() ?? _stdOut;

    /// <summary>
    /// Resolves STDIN descriptor, honoring redirection context and explicit overrides.
    /// </summary>
    private FileDescriptor GetStdInDescriptor() =>
        _state.GetStdInOverride() ?? _stdIn;

    /// <summary>
    /// Resolves STDERR descriptor, honoring redirection context and explicit overrides.
    /// </summary>
    internal FileDescriptor GetStdErrDescriptor() =>
        _state.GetStdErrOverride() ?? _stdErr;

    /// <summary>
    /// Removes a trailing array subscript from a variable name when present.
    /// </summary>
    private static BindingName StripArraySubscript(BindingName name)
    {
        if (name.IsIdentifier) return name;
        var span = name.ToValue().Bytes.Span;
        var bracketIndex = -1;
        for (var index = 0; index < span.Length; index++)
        {
            if (span[index] == '[')
            {
                bracketIndex = index;
                break;
            }
        }

        if (bracketIndex < 0 || span[^1] != ']')
        {
            return name;
        }

        return BindingName.FromValue(ShellValue.FromBytes(name.ToValue().Bytes[..bracketIndex]));
    }

    private static readonly ShellValue ArithmeticCommandName = ShellValue.FromText("((");

    /// <summary>Expands a reached command or loop operand once before numeric evaluation.</summary>
    private ValueTask<long?> EvaluateArithmeticCommandOperandAsync(ArithmeticSource expression, in ScopedEvaluation scope, bool loopClause)
    {
        var preparation = WordExpansion.PrepareArithmeticAsync(expression, scope, ExpansionPurpose.ArithmeticSource);
        return AwaitWordExpansionAsync(preparation.IsCompletedSuccessfully && !Tracing
            ? EvaluateExpandedArithmeticCommandOperandAsync(preparation.Result, expression.Source, scope, loopClause)
            : AwaitArithmeticOperandPreparationAsync(preparation, expression.Source, scope, loopClause));
    }

    private async ValueTask<long?> AwaitArithmeticOperandPreparationAsync(ValueTask<ArithmeticOperand?> preparation,
        ShellSource source, ScopedEvaluation scope, bool loopClause)
    {
        var operand = await preparation.ConfigureAwait(false);
        if (Tracing && operand != null)
        {
            await TraceArithmeticAsync(operand.Value, scope).ConfigureAwait(false);
            if (_state.HasPendingExpansionError)
                return null;
        }
        return await EvaluateExpandedArithmeticCommandOperandAsync(operand, source, scope, loopClause).ConfigureAwait(false);
    }

    private ValueTask<long?> EvaluateExpandedArithmeticCommandOperandAsync(ArithmeticOperand? operand,
        ShellSource source, in ScopedEvaluation scope, bool loopClause)
    {
        if (operand == null)
            return ValueTask.FromResult<long?>(null);
        try
        {
            if (loopClause)
                _state.SelectBashArithmetic(operand.Value, source, scope.Context.SourceMemory);
            return WordExpansion.EvaluateArithmeticAsync(operand, scope,
                WordExpansion.ArithmeticFailureMode.Diagnostic, ArithmeticCommandName);
        }
        catch (Exception error) when (error is ByteMemoryBuilder.LimitExceededException or SyntaxException)
        {
            return ValueTask.FromException<long?>(error);
        }
    }

    /// <summary>Reads captured fields followed by a borrowed range of immutable source words.</summary>
    private readonly struct CommandWords(IReadOnlyList<Word> source, int start, ReadOnlyMemory<Word> captures)
    {
        public CommandWords(IReadOnlyList<Word> source) : this(source, 0, ReadOnlyMemory<Word>.Empty) { }

        public int CapturedCount => captures.Length;
        public int Count => checked(captures.Length + (source.Count - start));
        private PreparedSimpleCommandWords? PreparedSource =>
            start == 0 && captures.IsEmpty ? source as PreparedSimpleCommandWords : null;

        public ShellValue? LiteralLastArgument => PreparedSource?.LiteralLastArgument;
        public IReadOnlyList<ShellValue>? LiteralFunctionArguments =>
            PreparedSource?.LiteralFunctionArguments;
        public IReadOnlyList<ShellValue>? LiteralPrintfAssignmentArguments =>
            PreparedSource?.LiteralPrintfAssignmentArguments;

        public Word this[int index] => index < captures.Length
            ? captures.Span[index] : source[start + (index - captures.Length)];

        public CommandWords Slice(int index) => index < captures.Length
            ? new CommandWords(source, start, captures[index..])
            : new CommandWords(source, start + (index - captures.Length), ReadOnlyMemory<Word>.Empty);

        /// <summary>Attaches a new prefix after every previous capture has been consumed.</summary>
        public CommandWords WithCapturedPrefix(int consumed, Word[] prefix) =>
            new(source, start + (consumed - captures.Length), prefix);
    }

    /// <summary>Captures resolved command dispatch and completion semantics.</summary>
    private abstract record PreparedCommand(
        CommandCompletion Completion,
        RedirectionLifetime RedirectionLifetime)
    {
        public sealed record Terminal(
            EvaluationResult Result,
            PreparedWrapperDiagnostic? Diagnostic,
            PreparedHelp? Help,
            CommandWords Words,
            ShellValue LastReadArgument,
            CommandCompletion Completion,
            RedirectionLifetime RedirectionLifetime)
            : PreparedCommand(Completion, RedirectionLifetime);

        public sealed record Query(
            IReadOnlyList<ShellValue> Arguments,
            ShellValue LastReadArgument,
            CommandQueryOutputMode OutputMode,
            ExecOptions? ExecutionOptions,
            CommandCompletion Completion,
            RedirectionLifetime RedirectionLifetime)
            : PreparedCommand(Completion, RedirectionLifetime);

        public sealed record Executable : PreparedCommand
        {
            private (CommandWords Words, ShellValue Value, CommandResolution Resolution, string? HostName) _target;
            internal CommandWords Words => _target.Words;
            internal ShellValue CommandValue => _target.Value;
            internal CommandResolution Resolution => _target.Resolution;
            internal string DecodedHostName => _target.HostName
                ?? throw new InvalidOperationException("The selected host command has no decoded name.");
            internal ExecOptions? ExecutionOptions { get; }
            internal bool IsReusable { get; init; }
            internal bool InvokedByBuiltinWrapper { get; init; }

            internal Executable(CommandWords words, ShellValue value, CommandResolution resolution, string? hostName,
                ExecOptions? executionOptions, CommandCompletion completion, RedirectionLifetime redirectionLifetime)
                : base(completion, redirectionLifetime)
            {
                ExecutionOptions = executionOptions;
                SelectTarget(words, value, resolution, hostName);
            }

            internal void SelectTarget(CommandWords words, ShellValue value, CommandResolution resolution, string? hostName) =>
                _target = (words, value, resolution, hostName);

            internal void ClearTarget() => _target = default;
        }
    }

    /// <summary>Keeps the selected command alive through invocation and descriptor cleanup.</summary>
    private readonly struct PreparedExecutableLease(Evaluation evaluation, PreparedCommand preparation) : IDisposable
    {
        public void Dispose()
        {
            if (preparation is not PreparedCommand.Executable { IsReusable: true } executable)
                return;

            executable.ClearTarget();
            Interlocked.CompareExchange(ref evaluation._settledExecutableCommand, executable, null);
        }
    }

    private sealed record ExecOptions(ShellValue? ArgumentZero, bool Login, bool ClearEnvironment);

    private readonly record struct PreparedWrapperDiagnostic(
        ShellValue Command, ShellValue Operand, string Detail, BuiltinKind? UsageKind, string CommandName);

    private readonly record struct PreparedHelp(ShellValue Name, string CommandName, BuiltinKind Kind);

    private enum CommandCompletion
    {
        Continue,
        ExitEvaluation
    }

    private enum RedirectionLifetime
    {
        Command,
        Evaluation
    }

    private RedirectionScope InactiveRedirectionScope =>
        _inactiveRedirectionScope ??= new RedirectionScope(this, active: false, [], []);

    internal sealed class RedirectionScope(
        Evaluation owner,
        bool active,
        IReadOnlyCollection<FileDescriptor> replacedHandles,
        IReadOnlyCollection<FileDescriptor> consumedSources)
    {
        private bool _active = active;
        private bool _preservationStarted;

        internal bool IsActive => _active;
        internal bool HasRestorableMappings { get; init; }
        public bool InputOpenFailed { get; init; }

        public Task<OperationError?> PreserveAsync(bool operationFailed)
        {
            if (!_active)
                return Task.FromResult<OperationError?>(null);

            _preservationStarted = true;
            var preservedTable = owner._state.CurrentRedirectionTable;
            var openedDescriptors = owner._state.PreserveRedirectionTable(
                owner.Memory, owner._pendingDescriptorCleanup, owner.SubshellBorrowedDescriptors);
            _active = false;
            return FinishAsync(openedDescriptors, preservedTable, operationFailed);
        }

        public async ValueTask<OperationError?> CloseAsync(bool operationFailed)
        {
            if (!_active)
                return null;

            _active = false;
            // Refusal can interrupt preservation after an earlier binding was committed.
            var preservedTable = _preservationStarted ? owner._state.CurrentRedirectionTable : null;
            return await FinishAsync(owner._state.PopRedirectionTable(), preservedTable, operationFailed).ConfigureAwait(false);
        }

        private Task<OperationError?> FinishAsync(IReadOnlyCollection<FileDescriptor> openedDescriptors,
            DescriptorTable? preservedTable, bool operationFailed)
        {
            var handles = owner._descriptorCloseBuffer;
            owner._state.TransferRedirectionDescriptors(openedDescriptors, owner.Memory, handles);
            if (preservedTable != null)
                foreach (var descriptor in replacedHandles)
                    if (!preservedTable.References(descriptor))
                        RetireUnreferenced(descriptor);
            foreach (var descriptor in consumedSources)
                RetireUnreferenced(descriptor);
            return owner.CloseDescriptorsAsync(handles, operationFailed);

            void RetireUnreferenced(FileDescriptor descriptor)
            {
                if (owner.OwnsPersistentHandle(descriptor) && !owner._state.ReferencesDescriptor(descriptor)
                    && owner._state.TryTakeRedirectionDescriptor(descriptor, owner.Memory))
                {
                    handles.AddPrepared(descriptor);
                }
            }
        }

    }

    private void MarkDescriptorClosed(FileDescriptor descriptor) =>
        _pendingDescriptorCleanup.Remove(descriptor);

    private void ScheduleDescriptorCleanup(FileDescriptor descriptor)
    {
        if (_pendingDescriptorCleanup.Contains(descriptor))
            return;
        PrepareOwnedDescriptors(1);
        _pendingDescriptorCleanup.AddPrepared(descriptor);
    }

    internal abstract record CommandResolution
    {
        public sealed record Function(FunctionBinding Binding) : CommandResolution;

        public abstract record Builtin(string Name) : CommandResolution;

        public sealed record EvaluatorBuiltin(string Name, BuiltinKind Kind) : Builtin(Name);

        internal static Builtin CreateBuiltin(string name, BuiltinKind kind) =>
            kind == BuiltinKind.ApplyPatch ? new HostBuiltin(name) : new EvaluatorBuiltin(name, kind);

        // Host-backed builtins dispatch through the host with in-process redirection scope.
        public sealed record HostBuiltin(string Name) : Builtin(Name);

        public sealed record Host : CommandResolution
        {
            public static readonly Host Instance = new();
        }
    }

    /// <summary> Describes how a queried command name resolves without executing it. </summary>
    private abstract record CommandQueryResolution
    {
        /// <summary>The name resolves to a shell function. Descriptive output borrows its definition.</summary>
        public sealed record Function(FunctionBinding? Binding) : CommandQueryResolution
        {
            public static readonly Function Classification = new(Binding: null);

            // Offsets into this query's output survive replacement of its backing array.
            public (int Start, int Length)? RenderedDefinition { get; set; }
        }

        /// <summary> The name resolves to an evaluator-owned or host-backed shell builtin. </summary>
        public sealed record Builtin : CommandQueryResolution
        {
            public static readonly Builtin Instance = new();
        }

        /// <summary> The name resolves to a reserved shell keyword. </summary>
        public sealed record Keyword : CommandQueryResolution
        {
            public static readonly Keyword Instance = new();
        }

        /// <summary>The host batch supplies this operand's resolution.</summary>
        public sealed record Host : CommandQueryResolution
        {
            public static readonly Host Instance = new();
        }

        /// <summary>The host batch confirms whether this hosted builtin is available.</summary>
        public sealed record HostBuiltin : CommandQueryResolution
        {
            public static readonly HostBuiltin Instance = new();
        }

        /// <summary> The name does not resolve to any function, builtin, keyword, or host command. </summary>
        public sealed record Missing : CommandQueryResolution
        {
            public static readonly Missing Instance = new();
        }
    }

    private enum CommandQueryOutputMode
    {
        CommandName,
        TypeKind,
        TypePath,
        TypeDescription
    }

    private enum CommandLookupMode
    {
        Normal,
        BypassFunctions,
        HostOnly
    }

    private enum RootFlowHandling
    {
        Normalize,
        Preserve
    }

    /// <summary>Carries function identity and its active local-binding scope, including temporary commands.</summary>
    internal sealed class FunctionContext : IDisposable
    {
        public FunctionContext(ShellValue functionName, Variables.LocalBindings locals, FunctionContext? enclosing)
        {
            FunctionName = functionName;
            Enclosing = enclosing;
            Depth = (enclosing?.Depth ?? 0) + 1;
            Locals = locals;
            locals.TrackSavedMemory(enclosing?.Locals.SavedMemoryTracker ?? new EvaluationMemory.SavedLocalMemory());
        }

        public void Dispose() => Locals.RetireSavedMemory();

        public ShellValue FunctionName { get; }
        public FunctionContext? Enclosing { get; }
        public int Depth { get; }

        public Variables.LocalBindings Locals { get; }
        /// <summary>Borrows the inactive argument frame while the invocation and its children run.</summary>
        internal Variables.PositionalParametersScope? CallerPositionals { get; set; }
        /// <summary>Borrows the caller's diagnostic source while the invocation is active.</summary>
        internal SourceMemory? CallerSourceMemory { get; init; }
        public Variables.CommandBindings? PrefixBindings { get; init; }
        internal bool BindingsRestoredForExit { get; set; }
        public IReadOnlySet<BindingName> PrefixNames => PrefixBindings?.PrefixNames ?? NoPrefixNames;
        private static IReadOnlySet<BindingName> NoPrefixNames { get; } = new HashSet<BindingName>();

        /// <summary>Promotion candidates for this scope, filtered before its bindings are restored.</summary>
        public HashSet<BindingName> PromotedNames { get; } = new();

        /// <summary>The supported option state saved by the first local dash operand in this invocation.</summary>
        internal ShellOption? SavedOptions { get; private set; }

        internal FunctionContext InvocationOwner
        {
            get
            {
                var owner = this;
                // Prefix wrappers around eval and source share the active function invocation.
                while (owner.Locals.IsTemporaryPrefixScope && owner.Enclosing is { } enclosing)
                    owner = enclosing;
                return owner;
            }
        }

        internal void SaveOptions(ShellOption options) => InvocationOwner.SavedOptions ??= options & ShellOptions.LocalSnapshot;

        internal bool HasOwnOptionSnapshot => InvocationOwner.SavedOptions.HasValue;

        internal bool HasVisibleOptionSnapshot()
        {
            for (FunctionContext? frame = this; frame != null; frame = frame.Enclosing)
                if (frame.SavedOptions.HasValue)
                    return true;
            return false;
        }

        public bool IsLocal(BindingName name)
        {
            // Each temporary local scope's parent is already the next function frame.
            for (FunctionContext? frame = this; frame != null; frame = frame.Enclosing)
                if (frame.Locals.OwnsDeclaration(name))
                    return true;
            return false;
        }

        internal long ForkMemoryBytes => checked(128 + Locals.ForkMemoryBytes + (PrefixBindings?.ForkMemoryBytes ?? 0));

        internal FunctionContext ForkFrame(
            Variables variables, FunctionContext? enclosing, Variables.CommandBindings? scriptPrefixes)
        {
            var callPrefixes = PrefixBindings?.Fork(variables);
            return new FunctionContext(FunctionName, Locals.Fork(variables, enclosing?.Locals, scriptPrefixes ?? callPrefixes), enclosing)
            {
                PrefixBindings = callPrefixes,
                CallerPositionals = CallerPositionals,
                CallerSourceMemory = CallerSourceMemory,
                SavedOptions = SavedOptions
            };
        }

    }

    /// <summary>Bindings hidden by a reader or first-command prefix, independently of function locals.</summary>
    internal sealed record GlobalPrefixBindings(
        Variables.CommandBindings Bindings, int FunctionDepth, GlobalPrefixBindings? Enclosing, bool RetiresAfterCommand)
    {
        private readonly GlobalPrefixBindings? _enclosingCapture = Enclosing?.CaptureEnvironment;
        public Variables Saved => Bindings.SavedVariables;
        public IReadOnlySet<BindingName> Names => Bindings.PrefixNames;
        internal bool CommandActive { get; set; }
        // A builtin-wrapped array reader keeps its prefix if callback expansion exits before dispatch.
        internal bool RetiresAfterInvocation { get; init; }
        internal bool InvocationReached { get; set; }
        internal GlobalPrefixBindings? CaptureEnvironment => RetiresAfterCommand && Names.Count != 0
            ? this : _enclosingCapture?.CaptureEnvironment;
    }

    internal abstract record LocalNamerefAssignment
    {
        internal sealed record Write(VariableBinding Binding) : LocalNamerefAssignment;
        internal sealed record Circular(BindingName? LookupWarning) : LocalNamerefAssignment;
    }

    /// <summary>The nearest construct that permits and consumes return flow.</summary>
    internal enum ReturnTargetKind { None, Function, Source }

    /// <summary>An active source invocation above the recorded function depth.</summary>
    internal sealed record SourceCallerFrame(int FunctionDepth, SourceCallerFrame? Enclosing,
        Variables.PositionalParametersScope? CallerPositionals, SourceMemory? CallerSourceMemory);

    /// <summary>Carries control-flow boundaries independently of function-local binding ownership.</summary>
    internal readonly struct EvaluationContext(int loopDepth, FunctionContext? functionContext, ReturnTargetKind returnTarget)
    {
        public int LoopDepth { get; init; } = loopDepth;

        public FunctionContext? FunctionContext { get; } = functionContext;
        public ReturnTargetKind ReturnTarget { get; init; } = returnTarget;
        public GlobalPrefixBindings? GlobalPrefixes { get; init; }
        public SourceCallerFrame? CallerSource { get; init; }
        public bool ErrexitIgnored { get; init; }
        public SourceMemory? SourceMemory { get; init; }
        internal CommandCoordinates Coordinates { get; init; }
        internal int TraceReaderDepth { get; init; }

        /// <summary>The source that supplies the reached command's syntax and coordinates.</summary>
        internal ShellValue? DiagnosticName => SourceMemory?.GetDiagnosticName(ReturnTarget == ReturnTargetKind.Function);
        internal int FirstReaderLine => SourceMemory?.Kind == SourceMemory.ReaderKind.ImportedFunction ? 0 : 1;

        public EvaluationContext WithErrexitIgnored() => this with { ErrexitIgnored = true };

        public EvaluationContext WithLoopDepth(int loopDepth) => this with { LoopDepth = loopDepth };

        public EvaluationContext WithSourceMemory(SourceMemory? sourceMemory) => this with { SourceMemory = sourceMemory };

        internal EvaluationContext WithCoordinates(CommandCoordinates coordinates) => this with { Coordinates = coordinates };

        internal GlobalPrefixBindings? CaptureEnvironment => GlobalPrefixes?.CaptureEnvironment;

        /// <summary>Preserves local declaration identity while isolating child bindings and restoration.</summary>
        internal (Variables, EvaluationContext) Fork(Variables source, EvaluationState? directoryStack, EvaluationMemory memory,
            CancellationToken cancellationToken, bool insideLoadedReader) =>
            ForkCore(source, directoryStack, memory, cancellationToken, borrowVisible: false, insideLoadedReader);

        /// <summary>Isolates redirection writes while borrowing visible bindings until selected.</summary>
        internal (Variables, EvaluationContext) ForkForRedirections(Variables source, EvaluationMemory memory,
            CancellationToken cancellationToken) =>
            ForkCore(source, directoryStack: null, memory, cancellationToken, borrowVisible: true, insideLoadedReader: false);

        private (Variables, EvaluationContext) ForkCore(Variables source, EvaluationState? directoryStack, EvaluationMemory memory,
            CancellationToken cancellationToken, bool borrowVisible, bool insideLoadedReader)
        {
            var bytes = borrowVisible ? 0 : source.EstimatedMemoryBytes;
            var functionDepth = FunctionContext?.Depth ?? 0;
            var prefixCount = 0;
            for (var prefix = GlobalPrefixes; prefix != null; prefix = prefix.Enclosing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (prefix is { RetiresAfterCommand: true, Names.Count: 0 })
                    continue;
                prefixCount++;
                bytes = checked(bytes + prefix.Bindings.ForkMemoryBytes + 48);
            }
            for (var frame = FunctionContext; frame != null; frame = frame.Enclosing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bytes = checked(bytes + frame.ForkMemoryBytes);
            }
            // The surrounding command owns these copies until the child and its cleanup finish.
            memory.Charge(checked(bytes + (functionDepth == 0 ? 0 : 32L + 8L * functionDepth)
                + (prefixCount == 0 ? 0 : 32L + 8L * prefixCount)));
            cancellationToken.ThrowIfCancellationRequested();
            var variables = borrowVisible
                ? global::Lokad.Bash.Evaluation.Variables.CreateRedirectionScope(source, memory, cancellationToken)
                : directoryStack == null ? source.Clone() : source.CloneForShell(directoryStack);
            if (functionDepth == 0 && prefixCount == 0)
                return (variables, this);

            var frames = functionDepth == 0 ? [] : new FunctionContext[functionDepth];
            for (var frame = FunctionContext; frame != null; frame = frame.Enclosing)
                frames[frame.Depth - 1] = frame;
            var scriptPrefixes = prefixCount == 0 ? [] : new GlobalPrefixBindings[prefixCount];
            var index = 0;
            for (var prefix = GlobalPrefixes; prefix != null; prefix = prefix.Enclosing)
                if (prefix is not { RetiresAfterCommand: true, Names.Count: 0 })
                    scriptPrefixes[index++] = prefix;

            // Each eval/source prefix is pushed at the active function depth. Rebuild both chains
            // outermost-first, selecting the innermost script prefix at each matching depth.
            GlobalPrefixBindings? prefixes = null;
            FunctionContext? function = null;
            for (var depth = 0; depth <= functionDepth; depth++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (index > 0 && scriptPrefixes[index - 1].FunctionDepth == depth)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var prefix = scriptPrefixes[--index];
                    var holdsInvocation = prefix.CommandActive && (insideLoadedReader || functionDepth > prefix.FunctionDepth);
                    prefixes = new GlobalPrefixBindings(prefix.Bindings.Fork(variables), depth, prefixes,
                        prefix.RetiresAfterCommand && !holdsInvocation)
                    {
                        RetiresAfterInvocation = prefix.RetiresAfterInvocation
                    };
                }
                if (depth != 0)
                    function = frames[depth - 1].ForkFrame(variables, function,
                        prefixes?.FunctionDepth == depth ? prefixes.Bindings : null);
            }

            // The source chain is immutable and its function-depth anchors survive reconstruction.
            return (variables, new EvaluationContext(LoopDepth, function, ReturnTarget)
            {
                GlobalPrefixes = prefixes,
                CallerSource = CallerSource,
                ErrexitIgnored = ErrexitIgnored,
                SourceMemory = SourceMemory,
                Coordinates = Coordinates,
                TraceReaderDepth = TraceReaderDepth
            });
        }

        public Variables GetGlobalBindingOwner(BindingName name, Variables active)
            => GetGlobalBindingOwner(name, active, commandBindings: null, outerBoundary: null);

        public Variables GetGlobalBindingOwner(BindingName name, Variables active, Variables.CommandBindings? commandBindings)
            => GetGlobalBindingOwner(name, active, commandBindings, outerBoundary: null);

        private Variables GetGlobalBindingOwner(BindingName name, Variables active,
            Variables.CommandBindings? commandBindings, FunctionContext? outerBoundary)
        {
            List<Variables.CommandBindings>? exposedPrefixes = null;
            return GetBindingOwner(name, active, DeclarationBindingScope.Global, prefixMemory: null, ref exposedPrefixes, outerBoundary, commandBindings);
        }

        public Variables GetVisibleBindingOwner(BindingName name, Variables active, EvaluationMemory memory,
            ref List<Variables.CommandBindings>? exposedPrefixes) =>
            GetBindingOwner(name, active, DeclarationBindingScope.Visible, memory, ref exposedPrefixes, outerBoundary: null, commandBindings: null);

        private Variables GetBindingOwner(BindingName bindingName, Variables active, DeclarationBindingScope lookup,
            EvaluationMemory? prefixMemory, ref List<Variables.CommandBindings>? exposedPrefixes,
            FunctionContext? outerBoundary, Variables.CommandBindings? commandBindings)
        {
            // Parsed selectors supply a base name. A literal binding keeps its full spelling.
            // The reached command's prefixes are the innermost restoration scope.
            var owner = commandBindings?.Contains(bindingName) == true ? commandBindings.SavedVariables : active;
            var prefix = GlobalPrefixes;
            var visible = lookup == DeclarationBindingScope.Visible;
            Variables.LocalBindings? localOwner = null;
            Variables? savedLocal = null;
            var declares = false;
            var blocksPromotion = false;
            // Interleave script prefixes with function frames in nesting order:
            // eval may be inside a function or may itself invoke a function.
            for (var function = FunctionContext; function != null && function != outerBoundary; function = function.Enclosing)
            {
                var locals = function.Locals;
                // Reuse the selected namespace until the enclosing walk passes it.
                if (localOwner == null)
                {
                    if (visible)
                    {
                        localOwner = locals.DeclarationOwner(bindingName);
                        declares = localOwner.OwnsDeclaration(bindingName);
                        blocksPromotion = declares && localOwner.BlocksPromotion(bindingName);
                    }
                    else
                    {
                        localOwner = function.InvocationOwner.Locals;
                        savedLocal = localOwner.SavedOwner(bindingName);
                    }
                }
                if (declares)
                {
                    if (function.PrefixNames.Contains(bindingName) && !blocksPromotion)
                    {
                        var inherited = function.InvocationOwner.Locals.SavedOwner(bindingName) ?? owner;
                        // Unset from a helper cancels this saved prefix export, not the caller local's promotion.
                        if (inherited.IsExported(bindingName))
                            return inherited;
                    }
                    if (!locals.IsTemporaryPrefixScope || blocksPromotion)
                        return owner;
                }
                while (prefix != null && prefix.FunctionDepth == function.Depth)
                {
                    UnhidePrefix(ref exposedPrefixes);
                    if (visible && owner.HasBinding(bindingName) && !owner.IsUnassignedScalar(bindingName))
                        return owner;
                }
                owner = savedLocal ?? owner;
                if (function.PrefixBindings is { } bindings && bindings.Contains(bindingName))
                {
                    owner = bindings.SavedVariables;
                    RecordExposedPrefix(bindings, ref exposedPrefixes);
                }
                if (visible && owner.HasBinding(bindingName) && !owner.IsUnassignedScalar(bindingName))
                    return owner;
                if (ReferenceEquals(locals, localOwner))
                    localOwner = null;
            }
            while (prefix != null && (outerBoundary == null || prefix.FunctionDepth > outerBoundary.Depth))
            {
                UnhidePrefix(ref exposedPrefixes);
                if (visible && owner.HasBinding(bindingName))
                    return owner;
            }
            return owner;

            void UnhidePrefix(ref List<Variables.CommandBindings>? exposed)
            {
                if (prefix is not { } current)
                    return;
                if (current.Names.Contains(bindingName))
                {
                    owner = current.Saved;
                    RecordExposedPrefix(current.Bindings, ref exposed);
                }
                prefix = current.Enclosing;
            }

            void RecordExposedPrefix(Variables.CommandBindings bindings, ref List<Variables.CommandBindings>? exposed)
            {
                if (prefixMemory == null)
                    return;
                // Finish the admitted lookup before exposing or restoring any binding.
                var prefixes = exposed ??= [];
                prefixMemory.PrepareListCapacity(prefixes, 1);
                prefixes.Add(bindings);
            }
        }

        public bool TryResolveGlobalBinding(BindingName name, Variables active, out VariableBinding binding)
            => TryResolveGlobalBinding(name, active, active, prefixes: null, commandBindings: null, BindingResolution.Referent, out binding);

        /// <summary>A circular local lookup retries the original name in the global namespace.</summary>
        public bool TryResolveCircularBinding(BindingName name, Variables active, out VariableBinding binding)
        {
            binding = default;
            return !ReferenceEquals(GetGlobalBindingOwner(name, active), active)
                && TryResolveGlobalBinding(name, active, out binding);
        }

        /// <summary>Finds the writable binding beyond an unset chain reached through a local nameref.</summary>
        public bool TryResolveLocalNamerefAssignment(BindingName name, Variables active, EvaluationMemory memory,
            out LocalNamerefAssignment? target) =>
            TryResolveLocalNamerefAssignment(name, active, memory, reached: null, out target);

        public bool TryResolveLocalNamerefAssignment(BindingName name, Variables active, EvaluationMemory memory,
            VariableBinding? reached, out LocalNamerefAssignment? target)
        {
            target = null;
            var source = FunctionContext;
            while (source != null && !source.Locals.OwnsDeclaration(name))
                source = source.Enclosing;
            if (source == null)
                return false;
            VariableBinding binding;
            if (reached is { } selected)
                binding = selected;
            else if (!active.TryResolveBinding(name, selectOwner: null, out binding))
                return false;

            var context = this;
            var crossedOuterLocal = false;
            for (var function = FunctionContext; function != null; function = function.Enclosing)
            {
                if (!function.Locals.OwnsDeclaration(binding.Name))
                    continue;
                crossedOuterLocal |= function.Depth <= source.Depth;
                var outerBoundary = function.Enclosing;
                var owner = CallerOwner(binding.Name);
                var lookupName = binding.Name;
                if (!owner.TryResolveBinding(lookupName, CallerOwner, out binding))
                {
                    target = new LocalNamerefAssignment.Circular(binding.Name == lookupName ? (BindingName?)lookupName : null);
                    return true;
                }
                if (!binding.Owner.IsUnsetNameref(binding.Name))
                {
                    target = new LocalNamerefAssignment.Write(binding);
                    return true;
                }

                Variables CallerOwner(BindingName variable) => context.GetGlobalBindingOwner(variable, active, commandBindings: null, outerBoundary);
            }

            // Inner locals can hide the scalar created in the source frame. A target owned by
            // that frame or its caller instead leaves no write when every outer reference is unset.
            if (!crossedOuterLocal)
            {
                source.Locals.ShadowNamerefTarget(binding.Name, binding.Owner, memory);
                target = new LocalNamerefAssignment.Write(binding);
            }
            return true;
        }

        public bool TryResolveGlobalBinding(BindingName name, Variables persistent, Variables active,
            IReadOnlySet<BindingName>? prefixes, Variables.CommandBindings? commandBindings, BindingResolution resolution, out VariableBinding binding)
        {
            var context = this;
            var owner = SelectGlobalOwner(name);
            if (!owner.TryResolveBinding(name, SelectGlobalOwner, resolution, out binding))
                return owner.TryResolveBinding(name, SelectActiveOwner, resolution, out binding);

            // An unset global chain can still name an active referent; +n must not detach that chain.
            return !binding.Owner.IsUnsetNameref(binding.Name)
                || owner.TryResolveBinding(name, SelectActiveOwner, out binding);

            Variables SelectGlobalOwner(BindingName current) => context.GetGlobalBindingOwner(current, persistent, commandBindings);

            Variables SelectActiveOwner(BindingName current) => prefixes?.Contains(current) == true
                ? active : persistent;
        }

    }

    /// <summary> Enumerates loop kinds supported by evaluation. </summary>
    private enum LoopKind
    {
        While,
        Until
    }
}
