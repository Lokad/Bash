using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Commands;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private static readonly BindingName ExecutionStringName = "BASH_EXECUTION_STRING";
    private static readonly BindingName ShellLevelName = "SHLVL";
    private static readonly BindingName BashVersionName = "BASH_VERSION";
    private static readonly BindingName BashVersionInfoName = "BASH_VERSINFO";
    // The Ubuntu reference build supplies the version fields and prompt escapes on every platform.
    private const string BashMajor = "5";
    private const string BashMinor = "2";
    private const string BashPatch = "21";
    private const string BashBuild = "1";
    private const string BashRelease = "release";
    private const string BashMajorMinorVersion = BashMajor + "." + BashMinor;
    private const string BashPatchVersion = BashMajorMinorVersion + "." + BashPatch;
    private static readonly ShellValue DefaultBashVersion = ShellValue.FromText(BashPatchVersion + "(" + BashBuild + ")-" + BashRelease);
    private static readonly IndexedArray DefaultBashVersionInfo = new(
    [
        ShellValue.FromText(BashMajor), ShellValue.FromText(BashMinor), ShellValue.FromText(BashPatch),
        ShellValue.FromText(BashBuild), ShellValue.FromText(BashRelease), ShellValue.FromText("x86_64-pc-linux-gnu")
    ]);
    private static readonly ShellValue WarningPrefix = ShellValue.FromText("warning: ");
    private static readonly ShellValue ShellLevelReset = ShellValue.FromText(") too high, resetting to 1");
    private static readonly ShellValue WarningSubject = ShellValue.FromText("warning");
    private static readonly ShellValue ShellLevelWarningMessage = ShellValue.FromText("shell level (");

    /// <summary>Initializes evaluation from captured interpreter values, independently of command hosting.</summary>
    /// <remarks>
    /// Captured descriptor bindings are forked and their handles remain borrowed. Environment and positional
    /// entries initialize caller-prepared state before the engine installs its runtime budget.
    /// </remarks>
    internal Evaluation(
        ParsedScript script,
        EvaluationOptions options,
        EvaluationDescriptorSetup descriptors,
        string invocationName,
        IReadOnlyList<EnvironmentVariable> environment,
        ShellValue argumentZero,
        IReadOnlyList<ShellValue> positionalParameters,
        ShellOption launchOptions,
        bool commandString)
        : this(script, descriptors, publishNextStep: null, onComplete: null,
            options, new MemoryGovernor(long.MaxValue), sourceMemory: null)
    {
        _state.EnabledOptions = launchOptions;
        var inheritedLevel = ShellValue.Empty;
        ShellValue? bashOptions = null;
        ShellValue? setOptions = null;
        foreach (var variable in environment)
        {
            // This initialized array supersedes an incoming scalar and its export attribute.
            if (variable.Name == BashVersionInfoName)
                continue;
            if (variable.Name == ShellLevelName)
                inheritedLevel = variable.Value;
            else if (variable.Name == ShellOptions.BashOptionsName)
                bashOptions = variable.Value;
            else if (variable.Name == ShellOptions.SetOptionsName)
                setOptions = variable.Value;
            else if (variable.Name == BashVersionName
                || variable.Name == global::Lokad.Bash.Evaluation.Variables.BashCommandName
                || variable.Name == global::Lokad.Bash.Evaluation.Variables.GetoptsDiagnosticsName
                || variable.Name == "OPTIND")
                _vars.SetExported(variable.Name, true);
            else
                SetExportedVariable(variable.Name, variable.Value);
        }
        // Startup flags run first. Each inherited list then enables its recognized options.
        if (bashOptions is { } bash)
            SetExportedVariable(ShellOptions.BashOptionsName, bash);
        if (setOptions is { } flags)
            SetExportedVariable(ShellOptions.SetOptionsName, flags);
        _state.PublishBashOptions();
        var level = AdjustShellLevel(inheritedLevel, 1, CancellationToken.None, out var excessiveLevel);
        if (excessiveLevel != 0)
            _startupShellLevelWarning = (invocationName, excessiveLevel);
        else if (level != 1)
            SetExportedVariable(ShellLevelName, ShellValue.FromInteger(level));
        _vars.ArgumentZero = argumentZero;
        if (!commandString)
            _vars.SetShellInvocationName(invocationName);
        _vars.SubshellLevel = 0;
        ReplacePositionalParameters(positionalParameters);
    }

    private (string CommandName, IReadOnlyList<ExportedFunction> Functions,
        BashCommandInheritance.ImportEntry[]? ImportOrder)? _inheritedFunctions;
    private (ShellValue Name, SourceMemory.ReaderKind Kind)? _inheritedReader;
    private (string InvocationName, int Level)? _startupShellLevelWarning;

    private static int AdjustShellLevel(ShellValue value, int change, CancellationToken cancellationToken, out int excessiveLevel)
    {
        if (!Integers.TryParseBuiltinNumber(value.Bytes.Span, cancellationToken, out var previous))
            previous = 0;
        // Bash stores the adjusted value in a signed C int before checking the range.
        var level = unchecked((int)previous + change);
        excessiveLevel = level >= 1000 ? level : 0;
        return excessiveLevel != 0 ? 1 : Math.Max(0, level);
    }

    private static SimpleCommand? SelectTerminalLaunch(ICommand command, bool allowDirectRedirections) => command switch
    {
        SimpleCommand simple when allowDirectRedirections || simple.Redirections.Count == 0 => simple,
        ListCommand { Right: SimpleCommand { Redirections.Count: 0 } simple } => simple,
        _ => null
    };

    private readonly record struct ShellLevelDiagnostic(BindingName ReadonlyName, int ExcessiveLevel)
    {
        internal bool IsEmpty => ReadonlyName.IsEmpty && ExcessiveLevel == 0;
    }

    // Both actions export the target. An absent value preserves the existing readonly binding.
    private readonly record struct ShellLevelRedirection(VariableReference Target, ShellValue? ReplacementValue);

    private readonly record struct ShellLevelReplacement(EnvironmentVariable? Export, ShellLevelDiagnostic Diagnostic,
        ShellLevelRedirection? Redirection);

    private ShellLevelReplacement PrepareReplacementShellLevel(Variables variables, IReadOnlySet<BindingName>? prefixes,
        bool beforeRedirections)
    {
        if (!variables.TryResolveBinding(ShellLevelName, selectOwner: null, out var binding))
            return default;

        var (reference, owner) = binding;
        var name = reference.Name;
        var isReadonly = owner.IsReadonlyBinding(name);
        var previous = ShellValue.Empty;
        var whole = reference.Kind == VariableReferenceKind.Name;
        var hasValue = whole && owner.TryReadResolvedExpansionValue(name, out previous);
        var level = AdjustShellLevel(previous, -1, _cancellationToken, out var excessiveLevel);
        var diagnostic = new ShellLevelDiagnostic(isReadonly ? name : default, excessiveLevel);
        var hasPrefix = prefixes?.Contains(name) == true;
        var unresolvedReference = whole && owner.TryGetNameref(name, out _);
        var exportsValue = whole && !unresolvedReference
            && (hasPrefix ? beforeRedirections || name == ShellLevelName : owner.GetArrayMetadata(name) == null);
        // A prefix on a nameref's referent changes the temporary export but leaves the
        // binder seen by redirection expansion alone.
        VariableReference? redirectionTarget = beforeRedirections && !unresolvedReference
            && (!hasPrefix || name == ShellLevelName) ? reference : null;
        if (isReadonly)
            return new(exportsValue && hasValue ? new EnvironmentVariable(name, previous) : null, diagnostic,
                redirectionTarget is { } readonlyTarget ? new ShellLevelRedirection(readonlyTarget, null) : null);
        if (!exportsValue && redirectionTarget == null)
            return new(null, diagnostic, null);
        if (level > 9)
            Memory.Charge(MemoryCapacity.ArrayBackingBytes<byte>(level < 100 ? 2 : 3));
        var value = level == 0 ? ShellValue.FromByte((byte)'0') : ShellValue.FromInteger(level);
        return new(exportsValue ? new EnvironmentVariable(name, value) : null, diagnostic,
            redirectionTarget is { } target ? new ShellLevelRedirection(target, value) : null);
    }

    private Task ReportStartupShellLevelAsync()
    {
        if (_startupShellLevelWarning is not { } warning)
            return Task.CompletedTask;
        _startupShellLevelWarning = null;
        var descriptor = GetStdErrDescriptor();
        return descriptor.IsClosed
            ? Task.CompletedTask
            : WriteDiagnosticAsync(descriptor, [ShellValue.FromText(warning.InvocationName)],
                [WarningPrefix, ShellLevelWarningMessage, ShellValue.FromInteger(warning.Level), ShellLevelReset], scope: null);
    }

    internal void SetInheritedReader(ShellValue name, SourceMemory.ReaderKind kind)
    {
        _inheritedReader = (name, kind);
        _vars.UsesBashCallerOutput = true;
        _state.UsesCommandStringExpansionExit = kind == SourceMemory.ReaderKind.CommandString;
    }

    internal void SetInheritedCommandString(ShellValue name, ShellValue commandString)
    {
        SetInheritedReader(name, SourceMemory.ReaderKind.CommandString);
        _vars.SetScalarIgnoringReadonly(ExecutionStringName, commandString);
    }

    internal void SetInheritedFunctions(string commandName, IReadOnlyList<ExportedFunction> functions,
        BashCommandInheritance.FunctionImports? imports)
    {
        if (functions.Count != 0)
            _inheritedFunctions = (commandName, functions,
                imports != null && ReferenceEquals(imports.Functions, functions) ? imports.Entries : null);
    }

    private enum FunctionImportOutcome { Ready, Recovered, Rejected }

    private readonly struct FunctionImportResult
    {
        private FunctionImportResult(FunctionImportOutcome outcome, ShellValue? fallbackReaderName)
        {
            Outcome = outcome;
            FallbackReaderName = fallbackReaderName;
        }

        public FunctionImportOutcome Outcome { get; }
        public ShellValue? FallbackReaderName { get; }
        public static FunctionImportResult Ready => default;
        public static FunctionImportResult Rejected => new(FunctionImportOutcome.Rejected, null);
        public static FunctionImportResult Recovered(ShellValue fallbackReaderName) => new(FunctionImportOutcome.Recovered, fallbackReaderName);
    }

    private async Task<FunctionImportResult> TryImportInheritedFunctionsAsync(ScopedEvaluation scope)
    {
        if (_inheritedFunctions is not { } inherited)
            return FunctionImportResult.Ready;
        _inheritedFunctions = null;

        using var command = Memory.BeginCommand(scope);
        var bindings = new List<EvaluationState.FunctionImport>();
        var skippedExport = false;
        try
        {
            for (var ordinal = 0; ordinal < inherited.Functions.Count; ordinal++)
            {
                CheckCancellation();
                var entry = inherited.ImportOrder?[ordinal] ?? new BashCommandInheritance.ImportEntry(ordinal, null);
                var owner = new SourceMemory(Memory.Budget.CreateScope(), parent: null, SourceMemory.ReaderKind.ImportedFunction);
                try
                {
                    var source = inherited.Functions[entry.Index].Source;
                    owner.SyntaxMemory.Grow(32L + source.Length);
                    source = source.ToArray();
                    var parser = new ShellScanContext
                    {
                        SyntaxMemory = owner.SyntaxMemory,
                        RetainCaptureEofDelimiter = entry.DamagedName != null
                    };
                    if (!Parser.TryParseScript(source, parser, out var parsed, out var failure))
                    {
                        if (entry.DamagedName is { } name && failure is { Kind: not ParserFailureKind.Limit, UnclosedDelimiter: { } delimiter })
                        {
                            await ReportTruncatedExportAsync(name.Value, delimiter, source).ConfigureAwait(false);
                            skippedExport = true;
                            continue;
                        }
                        await ReportSyntaxErrorAsync(failure.Error).ConfigureAwait(false);
                        return FunctionImportResult.Rejected;
                    }
                    if (parsed.Commands is not [FunctionDefinition definition]
                        || definition.Name.Syntax.HasFlag(FunctionNameSyntax.Invalid))
                    {
                        await ReportSyntaxErrorAsync(new SyntaxError("Expected a single exported function definition.", 0))
                            .ConfigureAwait(false);
                        return FunctionImportResult.Rejected;
                    }
                    if (!definition.Name.CanExport)
                    {
                        var descriptor = GetStdErrDescriptor();
                        if (!descriptor.IsClosed)
                            await WriteDiagnosticAsync(descriptor, [ShellValue.FromText(inherited.CommandName)],
                                [ShellValue.FromText("error importing function definition for `"), definition.Name.Value,
                                    ShellValue.FromText("'")], scope: null).ConfigureAwait(false);
                        skippedExport = true;
                        continue;
                    }
                    owner.SyntaxMemory.ReleaseUnusedCapacityOnPublication();
                    if (parser.RejectedCaptureReads != 0 && !await ValidateImportSpellingAsync(definition).ConfigureAwait(false))
                        return FunctionImportResult.Rejected;
                    if (_state.TryGetFunction(definition.Name.Value, out _))
                        continue;
                    Memory.PrepareListCapacity(bindings, 1);
                    Memory.Charge(EvaluationState.FunctionPublicationBytes);
                    // The compact import starts on line zero. Completing a definition
                    // retains the most recent function brace read, including nested braces.
                    const int importLineOffset = -1;
                    var braceLine = parsed.Locations is { } locations
                        ? importLineOffset + SyntaxRenderer.ProjectImportLocations(definition, locations,
                            owner.Budget, _cancellationToken) : 0;
                    var binding = new FunctionBinding(definition, FunctionAttributes.Exported, owner, Memory)
                    {
                        Coordinates = new CommandCoordinates(parsed.Locations, importLineOffset, 0, 0) { CompoundOpenLine = braceLine }
                    };
                    bindings.Add(new EvaluationState.FunctionImport(binding, entry.Index, 0));
                    binding.Retain();
                }
                finally { owner.Release(); }
            }

            _state.PublishFunctionImports(bindings, inherited.ImportOrder is { Length: > 1 });
            return skippedExport ? FunctionImportResult.Recovered(_vars.ArgumentZero) : FunctionImportResult.Ready;
        }
        finally
        {
            foreach (var import in bindings)
                import.Binding.Release();
        }

        async Task ReportTruncatedExportAsync(ShellValue name, UnclosedDelimiter delimiter, ReadOnlyMemory<byte> source)
        {
            var descriptor = GetStdErrDescriptor();
            if (descriptor.IsClosed)
                return;
            // The function import reader begins on line zero.
            var line = source.Span[..delimiter.ReadPosition].Count((byte)'\n') + delimiter.LineAdvance;
            var invocationName = ShellValue.FromText(inherited.CommandName);
            await ReportUnclosedDelimiterAsync(delimiter, line, invocationName, name,
                SyntaxDiagnosticOrigin.Script, SyntaxDiagnosticDetail.Complete).ConfigureAwait(false);
            await WriteDiagnosticAsync(descriptor, [invocationName],
                [ShellValue.FromText("error importing function definition for `"), name, ShellValue.FromText("'")], scope: null)
                .ConfigureAwait(false);
        }

        async Task<bool> ValidateImportSpellingAsync(FunctionDefinition definition)
        {
            using var validation = Memory.Budget.CreateScope();
            using var source = new BoundedByteMemoryBuilder(0, Parser.MaximumScriptBytes, validation);
            if (!SyntaxRenderer.TryAppendImportValidation(definition, source, _cancellationToken))
                throw new ByteMemoryBuilder.LimitExceededException();
            using var syntax = new MemoryCapacity(validation, 0);
            var unit = Parser.TryParseCommandUnits(source.ToMemory(), new ShellScanContext { SyntaxMemory = syntax }).First();
            if (unit is not CommandUnitParseResult.Failed failed)
                return true;
            if (failed.Failure.UnexpectedToken is { } token)
            {
                // Bash imports before setting the script reader's initial line to one.
                var line = source.ToMemory().Span[..token.ReadPosition].Count((byte)'\n') + token.LineAdvance;
                await ReportUnexpectedSyntaxAsync(token, ShellValue.FromText(inherited.CommandName), definition.Name.Value,
                    SyntaxDiagnosticOrigin.Script, line, SyntaxDiagnosticDetail.Complete).ConfigureAwait(false);
            }
            else
                await ReportSyntaxErrorAsync(failed.Error).ConfigureAwait(false);
            return false;
        }
    }
}
