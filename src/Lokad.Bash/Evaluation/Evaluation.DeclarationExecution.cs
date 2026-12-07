using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Lokad.Bash.Commands;
using Lokad.Bash.Files;
using Lokad.Bash.Formatting;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using BindingAttributes = Lokad.Bash.Evaluation.Variables.BindingAttributes;
using VariableDeclaration = Lokad.Bash.Evaluation.Variables.VariableDeclaration;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private readonly record struct DeclarationPrefixBindings(
        Variables.CommandBindings? Installed, Variables.PreparedPrefixNames? Names,
        IReadOnlyList<BindingName>? Order, bool DeferPromotion);

    // Applies or inspects prepared declarations without replaying expansion effects.
    private async Task<EvaluationResult> ExecuteDeclarationAsync(
        string commandName, ScopedEvaluation declarationScope, Variables commandVars,
        DeclarationPrefixBindings prefixBindings, bool directPipelineStage, PreparedDeclaration? prepared,
        Action<ShellValue>? publishRejectedOperand)
    {
        // An operandless set shares the declaration listing path without preparation.
        var options = prepared?.Options ?? new DeclarationOptions(BuiltinKind.Set);
        var operands = prepared?.Operands ?? [];
        var (bindings, prefixNames, declarationPrefixOrder, mayDeferPrefixPromotion) = prefixBindings;
        var executionScope = declarationScope with { Variables = commandVars };
        var functionContext = declarationScope.Context.FunctionContext;
        var localBuiltinFrame = options.Builtin == BuiltinKind.Local ? functionContext : null;
        var inheritLocals = options.Inherit || _state.LocalVariableInheritance;
        var skipReadonlyAttribute = options.Builtin == BuiltinKind.Readonly && !options.Readonly;
        var missingLocalScope = options.Builtin == BuiltinKind.Local && localBuiltinFrame == null;
        if (options.Help == DeclarationHelp.FirstField || options.Help == DeclarationHelp.AfterOptions && !missingLocalScope)
        {
            if (GetStdOutDescriptor().IsClosed)
                return FinalizeResult(EvaluationResult.FromExitCode(2), false);
            return await WriteBuiltinHelpAsync(ShellValue.FromText(commandName),
                BuiltinDocumentation.DeclarationOptionSynopsis(options.Builtin, commandName),
                BuiltinDocumentation.For(options.Builtin).Description, false)
                .ConfigureAwait(false);
        }
        if (missingLocalScope)
        {
            await ReportDeclarationDiagnosticAsync([ShellValue.FromText("can only be used in a function")])
                .ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(1), false);
        }
        if (!options.InvalidOption.IsEmpty)
        {
            await ReportDeclarationOperandAsync(options.InvalidOption, "invalid option").ConfigureAwait(false);
            await ReportExpansionDiagnosticAsync(ShellValue.FromText(commandName), ShellValue.FromText("usage: "
                + BuiltinDocumentation.DeclarationOptionSynopsis(options.Builtin, commandName))).ConfigureAwait(false);
            return FinalizeResult(EvaluationResult.FromExitCode(2), false);
        }
        var listing = operands.Count == 0;
        // Attribute requests can dirty the export snapshot before any operand resolves.
        if (options.Builtin == BuiltinKind.Export ? !listing
            : options.ListingAttributes.HasFlag(DeclarationListingAttributes.Exported)
                || options.ExportChange == DeclarationAttributeChange.Clear)
            _state.InvalidateExportEnvironment();
        if (options.Functions && (!listing || options.Builtin != BuiltinKind.Local))
            return FinalizeResult(EvaluationResult.FromExitCode(await EvaluateFunctionsAsync().ConfigureAwait(false)), false);
        if (listing || options.PrintNamedVariables)
            return FinalizeResult(EvaluationResult.FromExitCode(await ListVariablesAsync().ConfigureAwait(false)), false);

        async ValueTask<int> ListVariablesAsync()
        {
            var listOptionSnapshot = listing && localBuiltinFrame?.HasOwnOptionSnapshot == true;
            var showAssignments = options.Builtin == BuiltinKind.Set
                || listing && options.Builtin == BuiltinKind.Declare && !options.Print
                && options.ListingAttributes == DeclarationListingAttributes.None && options.CaseChange.Set == BindingAttributes.None;
            var style = showAssignments ? VariableDisplayStyle.Assignment
                : options.FunctionNamesOnly ? VariableDisplayStyle.DeclarationWithoutScalarValues
                : listing && localBuiltinFrame != null ? VariableDisplayStyle.LocalDeclaration : VariableDisplayStyle.Declaration;
            var preserveStatusOnClosedOutput = listing && (options.Builtin is BuiltinKind.Declare or BuiltinKind.Local)
                && style != VariableDisplayStyle.Assignment;
            var deferClosedOutput = !listing && GetStdOutDescriptor().IsClosed;
            var deferredFailure = DescriptorWriteResult.Open;
            var printStatus = 0;
            var outputClosed = false;
            await foreach (var name in GetNamesAsync(GetListedNames,
                value => BindingNameExpansion.FromValue(value, Memory)).ConfigureAwait(false))
            {
                if (HasPendingExpansionError)
                    break;
                var optionSnapshot = name == "-"
                    && (listing ? listOptionSnapshot : HasOptionSnapshot());
                var variables = SelectVariables(name);
                var declaration = default(VariableDeclaration);
                if (!optionSnapshot && (!VariableDeclaration.TrySelect(variables, name, out declaration)
                    || localBuiltinFrame != null && !localBuiltinFrame.Locals.Declares(name)))
                {
                    printStatus = 1;
                    await ReportDeclarationOperandAsync(name.ToValue(), "not found").ConfigureAwait(false);
                    continue;
                }
                if (!listing)
                {
                    variables.InitializeCallerArgumentSnapshot(name, Memory);
                    if (!outputClosed)
                        variables.RefreshDirectoryStackListing(name);
                }
                if (outputClosed)
                    continue;
                DescriptorWriteResult result;
                using (var output = new ByteMemoryBuilder(0, Memory.Budget))
                {
                    if (optionSnapshot)
                        output.Append(listing && localBuiltinFrame != null ? "local -\n"u8 : "declare -- -\n"u8);
                    else if (!declaration.TryAppend(output, style, named: !listing))
                    {
                        printStatus = 1;
                        await ReportExpansionDiagnosticAsync(ShellValue.FromText(commandName), ShellValue.FromText("output limit exceeded")).ConfigureAwait(false);
                        break;
                    }
                    if (output.Length == 0)
                        continue;
                    result = await ExecuteWriteAsync(GetStdOutDescriptor(), output.ToMemory()).ConfigureAwait(false);
                }
                if (!result.CanAcceptMore)
                {
                    printStatus = GetListingWriteStatus(result, printStatus, preserveStatusOnClosedOutput);
                    outputClosed = true;
                    if (listing)
                        deferredFailure = result;
                    else if (deferClosedOutput && result.IsError)
                    {
                        // Named -p reports the buffered output failure after visiting the operands.
                        deferredFailure = result;
                        continue;
                    }
                    else if (result.IsError)
                        await ReportListingOutputFailureAsync(result).ConfigureAwait(false);
                    break;
                }
            }
            if (deferredFailure.IsError)
                await ReportListingOutputFailureAsync(deferredFailure).ConfigureAwait(false);
            if (printStatus == 0 && !outputClosed && style == VariableDisplayStyle.Assignment && !HasPendingExpansionError)
                printStatus = await EvaluateFunctionsAsync().ConfigureAwait(false);
            return printStatus;

            bool HasOptionSnapshot() => localBuiltinFrame?.HasOwnOptionSnapshot == true
                || options.Builtin == BuiltinKind.Declare && options.Print
                && functionContext?.HasVisibleOptionSnapshot() == true;

            // No-argument listings hide only this command's prefixes; named queries inspect them.
            Variables SelectVariables(BindingName name) => !listing ? commandVars
                : bindings?.Contains(name) == true ? bindings.SavedVariables : declarationScope.Variables;

            IEnumerable<BindingName> GetListedNames(MemoryCapacity listingMemory)
            {
                // Attribute options do not narrow a local listing.
                var filters = localBuiltinFrame == null ? options.ListingAttributes : DeclarationListingAttributes.None;
                var caseFilter = localBuiltinFrame == null ? options.CaseChange.Set : BindingAttributes.None;
                var names = declarationScope.Variables.EnumerateDeclarationNames(filters, caseFilter, style);
                if (bindings is { } savedBindings)
                {
                    // Each store is unique. A saved prefix replaces the active entry for listing.
                    names = names.Where(name => !savedBindings.Contains(name))
                        .Concat(savedBindings.SavedVariables.EnumerateDeclarationNames(filters, caseFilter, style));
                }
                // Uninstalled function prefixes can supply a separate view of visible names.
                if (!ReferenceEquals(commandVars, declarationScope.Variables))
                    names = names.Where(commandVars.HasBinding);
                if (localBuiltinFrame != null)
                    names = names.Where(localBuiltinFrame.Locals.Declares);
                if (listOptionSnapshot)
                    names = names.Prepend("-");
                var sorted = new List<BindingName>();
                foreach (var name in names)
                {
                    Memory.PrepareListCapacity(listingMemory, sorted, 1);
                    if (name.NeedsValueEncoding)
                        Memory.Charge(listingMemory, MemoryCapacity.ArrayBackingBytes<byte>(name.ByteLength));
                    sorted.Add(name.WithEncodedSpelling());
                }
                sorted.Sort(static (left, right) => ShellValue.ByteOrder.Compare(left.ToValue(), right.ToValue()));
                return sorted;
            }
        }

        // Downstream closure ends the write without replacing an earlier operand failure.
        // Buffered declaration listings also keep their status on shell-closed stdout.
        int GetListingWriteStatus(DescriptorWriteResult result, int status, bool preserveStatusOnClosedOutput) =>
            result.IsError && (!preserveStatusOnClosedOutput || !GetStdOutDescriptor().IsClosed) ? 1 : status;

        Task ReportListingOutputFailureAsync(DescriptorWriteResult result) => ReportBuiltinWriteFailureAsync(
            ShellValue.FromText(commandName), result, GetBuiltinDiagnosticPrefix(declarationScope.Context));

        async Task<int> EvaluateFunctionsAsync()
        {
            const DeclarationListingAttributes ArrayFilters =
                DeclarationListingAttributes.Indexed | DeclarationListingAttributes.Associative;
            var noOperands = listing;
            var preserveStatusOnClosedOutput = noOperands && options.Builtin == BuiltinKind.Declare && options.Functions;
            if (noOperands && (options.ListingAttributes & ArrayFilters) != DeclarationListingAttributes.None)
                return 0;
            if (!noOperands && !options.Print && options.Builtin is BuiltinKind.Declare or BuiltinKind.Local
                && options.FirstFunctionIncompatibleFlag is { } incompatible)
            {
                await ReportDeclarationOperandAsync(ShellValue.FromText("-" + (char)incompatible), "invalid option")
                    .ConfigureAwait(false);
                return 1;
            }

            var inspect = noOperands || options.Builtin is BuiltinKind.Declare or BuiltinKind.Local
                && (options.Print || !options.RemoveFunctions
                    && options.ExportChange == DeclarationAttributeChange.Unchanged
                    && options.ReadonlyChange == DeclarationAttributeChange.Unchanged
                    && options.IndexedChange == DeclarationAttributeChange.Unchanged
                    && options.AssociativeChange == DeclarationAttributeChange.Unchanged
                    && options.IntegerChange == DeclarationAttributeChange.Unchanged
                    && options.NamerefChange == DeclarationAttributeChange.Unchanged
                    && options.CaseChange.IsEmpty);
            var caseAttributes = (FunctionAttributes)options.CaseChange.Set;
            var filter = caseAttributes;
            if (options.ListingAttributes.HasFlag(DeclarationListingAttributes.Readonly)) filter |= FunctionAttributes.Readonly;
            if (options.ListingAttributes.HasFlag(DeclarationListingAttributes.Exported)) filter |= FunctionAttributes.Exported;
            var filterNames = noOperands && (options.ListingAttributes != DeclarationListingAttributes.None
                || caseAttributes != FunctionAttributes.None);
            var namedClosedOutput = !noOperands && GetStdOutDescriptor().IsClosed;
            var deferredFailure = DescriptorWriteResult.Open;
            var functionStatus = 0;
            await foreach (var name in GetNamesAsync(GetListedFunctionNames, static value => value).ConfigureAwait(false))
            {
                if (HasPendingExpansionError) break;
                if (!options.Print && TrySaveLocalOptions(name))
                    continue;
                if (!noOperands && !options.Print && name.Bytes.Span.Contains((byte)'=')
                    && options.Builtin is BuiltinKind.Declare or BuiltinKind.Local)
                {
                    // Unlike a missing name, an attempted function assignment stops later attribute writes.
                    await ReportDeclarationDiagnosticAsync([ShellValue.FromText("cannot use `-f' to make functions")])
                        .ConfigureAwait(false);
                    return 1;
                }
                if (!_state.TryGetFunction(name, out var function))
                {
                    functionStatus = 1;
                    if (options.Builtin is BuiltinKind.Export or BuiltinKind.Readonly)
                        await ReportDeclarationOperandAsync(name, "not a function").ConfigureAwait(false);
                    else if (options.Print)
                        await ReportDeclarationOperandAsync(name, "not found").ConfigureAwait(false);
                    continue;
                }
                if (filterNames && !MatchesFilter(function))
                    continue;
                if (!inspect)
                {
                    var attributes = function.Attributes;
                    // Export validates transport names; declare/local only set the attribute.
                    if (options.Builtin == BuiltinKind.Export && options.ExportChange == DeclarationAttributeChange.Set
                        && !function.Definition.Name.CanExport)
                    {
                        functionStatus = 1;
                        await ReportDeclarationOperandAsync(name, "cannot export").ConfigureAwait(false);
                        continue;
                    }
                    if (options.ReadonlyChange == DeclarationAttributeChange.Clear && attributes.HasFlag(FunctionAttributes.Readonly))
                    {
                        functionStatus = 1;
                        await ReportDeclarationOperandAsync(name, "readonly function").ConfigureAwait(false);
                        continue;
                    }
                    if (options.Readonly) attributes |= FunctionAttributes.Readonly;
                    if (options.ExportChange == DeclarationAttributeChange.Set) attributes |= FunctionAttributes.Exported;
                    if (options.ExportChange == DeclarationAttributeChange.Clear) attributes &= ~FunctionAttributes.Exported;
                    attributes = (attributes | caseAttributes) & ~(FunctionAttributes)options.CaseChange.Clear;
                    if (attributes != function.Attributes)
                        _state.SetFunctionBinding(function with { Attributes = attributes });
                    continue;
                }

                if (deferredFailure.IsError)
                    continue;
                DescriptorWriteResult result;
                using (var output = new ByteMemoryBuilder(0, Memory.Budget))
                {
                    var style = !options.Functions ? FunctionDisplayStyle.Definition : !options.FunctionNamesOnly
                        ? noOperands || options.Print ? FunctionDisplayStyle.DefinitionWithAttributes : FunctionDisplayStyle.Definition
                        : noOperands || options.Print ? FunctionDisplayStyle.Attributes : FunctionDisplayStyle.Name;
                    if (!function.TryAppend(output, style))
                    {
                        await ReportExpansionDiagnosticAsync(ShellValue.FromText(commandName), ShellValue.FromText("output limit exceeded")).ConfigureAwait(false);
                        return 1;
                    }
                    result = await ExecuteWriteAsync(GetStdOutDescriptor(), output.ToMemory()).ConfigureAwait(false);
                }
                if (namedClosedOutput && result.IsError)
                {
                    functionStatus = 1;
                    if (options.Print)
                        deferredFailure = result;
                    else
                        await ReportListingOutputFailureAsync(result).ConfigureAwait(false);
                    continue;
                }
                if (!result.CanAcceptMore)
                {
                    functionStatus = GetListingWriteStatus(result, functionStatus, preserveStatusOnClosedOutput);
                    if (!noOperands)
                    {
                        if (result.IsError)
                            await ReportListingOutputFailureAsync(result).ConfigureAwait(false);
                        return functionStatus;
                    }
                    deferredFailure = result;
                    break;
                }
            }
            if (deferredFailure.IsError)
                await ReportListingOutputFailureAsync(deferredFailure).ConfigureAwait(false);
            return functionStatus;

            IEnumerable<ShellValue> GetListedFunctionNames(MemoryCapacity listingMemory)
            {
                var count = _state.FunctionCount;
                if (count == 0 || filterNames && !HasListingMatch())
                    return [];

                // A host write can replace attributes on any name already in the listing.
                Memory.Charge(listingMemory, MemoryCapacity.ArrayBackingBytes<ShellValue>(count));
                var sorted = new ShellValue[count];
                var index = 0;
                foreach (var (name, function) in _state.EnumerateFunctions())
                {
                    CheckCancellation();
                    // A replacement can retire evaluator-owned source during a write.
                    var spelling = name;
                    if (function.SourceMemory != null)
                    {
                        Memory.Charge(listingMemory, MemoryCapacity.ArrayBackingBytes<byte>(name.Bytes.Length));
                        spelling = ShellValue.FromBytes(name.Bytes.ToArray());
                    }
                    sorted[index++] = spelling;
                }
                Array.Sort(sorted, ShellValue.ByteOrder);
                return sorted;

                bool HasListingMatch()
                {
                    CheckCancellation();
                    if (filter.HasFlag(FunctionAttributes.Exported) && _state.HasExportedFunctions)
                        return true;
                    return (filter & ~FunctionAttributes.Exported) != FunctionAttributes.None
                        && _state.EnumerateFunctions().Any(entry => MatchesFilter(entry.Value));
                }
            }

            bool MatchesFilter(FunctionBinding function)
            {
                CheckCancellation();
                return (function.Attributes & filter) != FunctionAttributes.None;
            }
        }

        async IAsyncEnumerable<T> GetNamesAsync<T>(Func<MemoryCapacity, IEnumerable<T>> listNames, Func<ShellValue, T> bindOperand)
        {
            if (listing)
            {
                // Keep the sorted snapshot through each awaited consumer and release it when enumeration ends.
                using var listingMemory = new MemoryCapacity(Memory.Budget, 0);
                foreach (var name in listNames(listingMemory))
                    yield return name;
            }
            else
            {
                // Named inspection materializes only the reached operand.
                foreach (var operand in operands)
                {
                    var value = await GetDeclarationOperandValueAsync(operand, declarationScope).ConfigureAwait(false);
                    if (HasPendingExpansionError)
                        yield break;
                    yield return bindOperand(value);
                }
            }
        }

        var setsNamedAttribute = options.Builtin is BuiltinKind.Export or BuiltinKind.Readonly;
        var conflictingArrayKinds = options.IndexedChange == DeclarationAttributeChange.Set
            && options.AssociativeChange == DeclarationAttributeChange.Set;
        var mixedArrayKind = options.MixedArrayKind;
        var globalBindings = options.Global ? bindings : null;
        const string NamerefArrayError = "reference variable cannot be an array";
        const string ArrayRemovalError = "cannot destroy array variables in this way";
        const int PipelineAssignmentFailure = 4;
        var exitCode = 0;
        var operandFailureStatus = 1;
        List<Variables.CommandBindings>? exposedPrefixes = null;
        Dictionary<BindingName, DeclarationPrefixPromotion>? deferredPrefixPromotions = null;
        ExpansionFailure? failedIntegerPromotion = null;
        for (var index = 0; index < operands.Count; index++)
        {
            var operand = operands[index];
            operandFailureStatus = 1;
            if (operand.InitializerOutcome == DeclarationInitializerOutcome.Rejected)
            {
                RecordOperandFailure();
                continue;
            }
            if (operand.Value == null && TrySaveLocalOptions(operand.Name))
                continue;
            VariableReference reference;
            if (operand.ParsedCompoundName is { } nameFromInitializer)
                reference = VariableReference.ForName(nameFromInitializer);
            else if (!TryParseDeclarationReference(ShellSource.FromBytes(operand.Name.Bytes), out reference)
                || operand.Value == null && reference is { Kind: VariableReferenceKind.Element, Subscript.IsEmpty: true })
            {
                var invalidOperand = await GetDeclarationOperandValueAsync(operand, declarationScope).ConfigureAwait(false);
                if (HasPendingExpansionError)
                    break;
                await DiagnoseQuotedAsync(invalidOperand, "not a valid identifier").ConfigureAwait(false);
                continue;
            }
            // A direct stage exposes the named-attribute builtin's assignment failure status.
            if (directPipelineStage && setsNamedAttribute && operand.Value.HasValue)
                operandFailureStatus = PipelineAssignmentFailure;
            if (reference.Kind != VariableReferenceKind.Name && setsNamedAttribute)
            {
                // A rejected assignment to an element leaves its name as the argument.
                if (operand.Value.HasValue && index == operands.Count - 1)
                    publishRejectedOperand?.Invoke(operand.Name);
                await DiagnoseQuotedAsync(operand.Name, "not a valid identifier").ConfigureAwait(false);
                continue;
            }
            var element = reference.Kind != VariableReferenceKind.Name;
            var setsNameref = options.NamerefChange == DeclarationAttributeChange.Set;
            if (element && !reference.Subscript.IsEmpty && setsNameref)
            {
                RecordOperandFailure();
                await ReportDeclarationOperandAsync(operand.Name, NamerefArrayError).ConfigureAwait(false);
                continue;
            }
            var local = options.IsLocal(declarationScope, options.Global);
            BindingName projectedDiagnosticName = default;
            if (local && functionContext is { } markedFunction
                && options.NamerefChange != DeclarationAttributeChange.Set
                && markedFunction.Locals.Declares(reference.Name)
                && commandVars.TryResolveBinding(reference.Name, selectOwner: null, out var markedBinding)
                && markedBinding.IsArrayNameref && commandVars.GetArrayMetadata(markedBinding.Name) is { } markedArray)
            {
                var selected = await SelectLocalArrayNamerefDeclarationAsync(reference, operand, markedBinding, markedArray, markedFunction)
                    .ConfigureAwait(false);
                if (HasPendingExpansionError)
                    break;
                if (selected is not { } selectedReference)
                    continue;
                if (selectedReference.Name != reference.Name)
                    projectedDiagnosticName = reference.Name;
                reference = selectedReference;
            }
            if (element && reference.Subscript.IsEmpty)
            {
                var clearsArrayKind = options.IndexedChange == DeclarationAttributeChange.Clear
                    || options.AssociativeChange == DeclarationAttributeChange.Clear;
                if (setsNameref && !clearsArrayKind && operand.Operator == AssignmentOperator.Replace
                    && operand.Value is { IsEmpty: false } initializer
                    && !VariableReference.TryParseNamerefTarget(initializer, Memory, out _))
                {
                    await DiagnoseQuotedAsync(initializer, "invalid variable name for name reference").ConfigureAwait(false);
                    continue;
                }
                if (local && functionContext is { } function)
                {
                    if ((!setsNameref || !clearsArrayKind)
                        && await TryHandleLocalElementDeclarationAsync(reference, operand, function, setsNameref).ConfigureAwait(false))
                        continue;
                }
                else if (options.IndexedChange != DeclarationAttributeChange.Clear)
                {
                    if (options.NamerefChange == DeclarationAttributeChange.Clear)
                    {
                        if (await TryRejectEmptyElementAfterNamerefClearAsync(reference.Name, operand).ConfigureAwait(false))
                            continue;
                    }
                    else if (!clearsArrayKind)
                    {
                        await RejectEmptyElementInitializerAsync(reference, operand, setsNameref).ConfigureAwait(false);
                        continue;
                    }
                }
            }
            else if (local && reference.Kind == VariableReferenceKind.Element
                && functionContext is { } selectorFunction
                && await TryHandleLocalElementDeclarationAsync(reference, operand, selectorFunction, setsNameref: false).ConfigureAwait(false))
            {
                if (HasPendingExpansionError)
                    break;
                continue;
            }
            if (skipReadonlyAttribute && !operand.InitializerSatisfiesDeclaration && operand.Value == null)
            {
                // The flag only looks up a named operand, even with an array option.
                if (!commandVars.TryResolveBinding(reference.Name, selectOwner: null, out _))
                    await ReportCircularNameReferenceAsync(reference.Name, declarationScope).ConfigureAwait(false);
                continue;
            }
            // Array flags affect assignment operands. A parsed compound initializer
            // reaches dispatch as a name, with its array already initialized.
            var arrayKind = !setsNamedAttribute ? options.ArrayKind
                : operand.Value == null ? ArrayAssignmentKind.Auto
                : options.IndexedChange == DeclarationAttributeChange.Set ? ArrayAssignmentKind.Indexed : options.ArrayKind;
            var arrayAttributeAssignment = setsNamedAttribute && arrayKind != ArrayAssignmentKind.Auto;
            if (setsNamedAttribute && !arrayAttributeAssignment && operand.Value is { } traceValue && Tracing)
            {
                // export and readonly trace the prepared assignment in the builtin's descriptor and binding scope.
                await TraceAssignmentAsync(operand.Name.Bytes, operand.Operator, traceValue, executionScope).ConfigureAwait(false);
                if (HasPendingExpansionError)
                    break;
            }
            var assignmentExport = arrayAttributeAssignment && options.Builtin == BuiltinKind.Export
                ? DeclarationAttributeChange.Set : options.ExportChange;
            if (assignmentExport == DeclarationAttributeChange.Clear && AllexportEnabled && !setsNamedAttribute
                && operand.Value.HasValue && reference.Kind == VariableReferenceKind.Name && arrayKind == ArrayAssignmentKind.Auto
                && (local && functionContext?.IsLocal(reference.Name) != true || commandVars.GetArrayMetadata(reference.Name) == null))
            {
                // A scalar declaration's assignment exports even when +x appears on the declaration.
                assignmentExport = DeclarationAttributeChange.Unchanged;
            }
            // Global declarations can write indexed elements through the active scope.
            var sourceName = reference.Name;
            if (options.NamerefChange == DeclarationAttributeChange.Clear)
                (options.Global ? SelectGlobalOwner(sourceName) : commandVars).RefreshBashCommandBinding(sourceName);
            commandVars.InitializeCallerArgumentSnapshot(sourceName, Memory);
            if (commandVars.IsCallerArray(sourceName))
            {
                if (local)
                {
                    await DiagnoseAsync(sourceName, "variable may not be assigned value").ConfigureAwait(false);
                    continue;
                }
                if (!setsNamedAttribute && operand.Value.HasValue)
                {
                    RecordOperandFailure();
                    continue;
                }
            }
            ShellValue? assignmentPrefix = arrayAttributeAssignment
                && (options.ExportChange == DeclarationAttributeChange.Set || options.Readonly)
                && bindings?.Contains(sourceName) == true && commandVars.Scalars.TryGetValue(sourceName, out var prefixValue)
                ? prefixValue : null;
            var inferElementArray = element && operand.Value == null && !local && arrayKind == ArrayAssignmentKind.Auto
                && options.IndexedChange != DeclarationAttributeChange.Clear;
            var clearIndexedElement = element && !local && !operand.InitializerSatisfiesDeclaration
                && arrayKind == ArrayAssignmentKind.Auto && options.IndexedChange == DeclarationAttributeChange.Clear;
            var assignsGlobalElement = options.Global && element && operand.Value != null && !clearIndexedElement
                && options.NamerefChange != DeclarationAttributeChange.Set && !conflictingArrayKinds;
            var selectElementBinding = inferElementArray || clearIndexedElement && (operand.Value == null || options.Global);
            var global = (options.Global || arrayAttributeAssignment)
                && (reference.Kind == VariableReferenceKind.Name || selectElementBinding || assignsGlobalElement);
            if (!global && !local && !operand.InitializerSatisfiesDeclaration && operand.Value == null)
            {
                var visibleName = options.Nameref ? sourceName : StripArraySubscript(commandVars.ResolveNamerefName(sourceName));
                if (!visibleName.IsEmpty && (!commandVars.HasBinding(visibleName)
                    || commandVars.IsUnassignedScalar(visibleName) && (options.Readonly || options.ExportChange == DeclarationAttributeChange.Set)))
                {
                    // An unset prefix exposes its caller's binding; an unset local still hides it.
                    var owner = declarationScope.Context.GetVisibleBindingOwner(visibleName, commandVars, Memory, ref exposedPrefixes);
                    if (!ReferenceEquals(owner, commandVars))
                        commandVars.CopyBindingFrom(owner, visibleName);
                    if (exposedPrefixes is { } selected)
                    {
                        foreach (var prefix in selected)
                            prefix.ExposeBinding(visibleName, commandVars);
                        selected.Clear();
                    }
                }
            }
            var resolution = !local && options.NamerefChange == DeclarationAttributeChange.Clear
                ? BindingResolution.LastNameref : BindingResolution.Referent;
            var targetVars = commandVars;
            var circular = false;
            var recreateArrayReference = false;
            var detachElementNameref = false;
            if (global || selectElementBinding)
            {
                if (assignsGlobalElement && resolution != BindingResolution.LastNameref
                    || options.NamerefChange == DeclarationAttributeChange.Set)
                    targetVars = SelectGlobalOwner(reference.Name);
                else
                {
                    var found = global
                        ? declarationScope.Context.TryResolveGlobalBinding(sourceName, declarationScope.Variables,
                            commandVars, ReferenceEquals(commandVars, declarationScope.Variables) && bindings == null
                                ? null : prefixNames, globalBindings, resolution, out var binding)
                        : commandVars.TryResolveBinding(sourceName, selectOwner: null, resolution, out binding);
                    if (!found)
                    {
                        circular = true;
                        binding = new VariableBinding(VariableReference.ForName(sourceName),
                            global ? SelectGlobalOwner(sourceName) : commandVars);
                    }
                    if (selectElementBinding)
                    {
                        if (circular)
                            await ReportCircularNameReferenceAsync(sourceName, declarationScope).ConfigureAwait(false);
                        if ((global || clearIndexedElement) && binding.Reference.Kind != VariableReferenceKind.Name)
                        {
                            RecordOperandFailure();
                            await ReportCommandDiagnosticAsync([ShellValue.FromText(commandName)],
                                [ShellValue.FromText("`"), binding.Reference.ToValue(Memory),
                                    ShellValue.FromBytes(operand.Name.Bytes[sourceName.ByteLength..]),
                                    ShellValue.FromText("': not a valid identifier")], declarationScope).ConfigureAwait(false);
                            continue;
                        }
                        // Ordinary inference keeps an existing whole referent. Global lookup and +a can declare a missing one.
                        if (binding.IsUnsetNameref || binding.Reference.Kind != VariableReferenceKind.Name
                            || !global && !clearIndexedElement && binding.Name != sourceName && !binding.Owner.HasBinding(binding.Name))
                            binding = new VariableBinding(VariableReference.ForName(sourceName),
                                global ? SelectGlobalOwner(sourceName) : commandVars);
                        else
                            detachElementNameref = !circular && resolution == BindingResolution.LastNameref
                                && binding.Owner.TryGetNameref(binding.Name, out _);
                    }
                    else if (!assignsGlobalElement && !circular && arrayKind != ArrayAssignmentKind.Auto
                        && (resolution == BindingResolution.Referent
                            || binding.Owner.IsUnsetNameref(binding.Name)))
                    {
                        var declaredOwner = SelectGlobalOwner(reference.Name);
                        binding = declaredOwner.SelectArrayDeclarationBinding(reference.Name, binding);
                        recreateArrayReference = binding.Owner.TryGetNameref(binding.Name, out _);
                    }
                    reference = selectElementBinding || assignsGlobalElement
                        ? VariableReference.ForElement(binding.Name, reference.Subscript) : binding.Reference;
                    targetVars = binding.Owner;
                    if (global && !assignsGlobalElement && reference.Kind != VariableReferenceKind.Name && bindings?.Contains(reference.Name) == true)
                        targetVars = bindings.SavedVariables;
                }
            }
            else if (resolution == BindingResolution.LastNameref
                && targetVars.TryResolveBinding(reference.Name, selectOwner: null, resolution, out var lastReference))
            {
                if (arrayKind != ArrayAssignmentKind.Auto)
                    lastReference = targetVars.SelectArrayDeclarationBinding(sourceName, lastReference);
                var lastTarget = lastReference.Reference;
                reference = reference.Kind == VariableReferenceKind.Name ? lastTarget
                    : VariableReference.ForElement(lastTarget.Name, reference.Subscript);
            }
            var name = reference.Name;
            if (assignsGlobalElement && circular)
            {
                // +n replaces the circular global declaration before evaluating the selector.
                await ReportCircularNameReferenceAsync(sourceName, declarationScope).ConfigureAwait(false);
                targetVars.RecreateDeclarationArray(name,
                    arrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed);
            }
            var existingLocal = declarationScope.Context.FunctionContext?.Locals.Declares(name) == true;
            var hasIntegerInitializer = options.IntegerChange == DeclarationAttributeChange.Set && operand.Value != null;
            var rejectsIntegerNamerefInitializer = hasIntegerInitializer && options.Nameref;
            ShellValue? clearedNamerefTarget = options.NamerefChange == DeclarationAttributeChange.Clear
                && (!local || existingLocal) && targetVars.TryGetNameref(name, out var removedTarget) ? removedTarget : null;
            var clearsWholeNameref = clearedNamerefTarget.HasValue && arrayKind == ArrayAssignmentKind.Auto && !element;
            var clearsUnsetNameref = clearsWholeNameref && targetVars.IsUnsetNameref(name);
            var rejectsIntegerNamerefRemoval = hasIntegerInitializer && clearsWholeNameref
                && (local || name == sourceName && clearsUnsetNameref);
            if (resolution == BindingResolution.LastNameref && name != sourceName
                && arrayKind == ArrayAssignmentKind.Auto && !operand.InitializerSatisfiesDeclaration
                && targetVars.IsUnsetNameref(name))
                continue; // +n cannot detach an indirectly reached unset reference or apply attributes to it.
            if (!assignsGlobalElement && !operand.InitializerSatisfiesDeclaration && !local && options.NamerefChange != DeclarationAttributeChange.Set
                && arrayKind != ArrayAssignmentKind.Auto && mixedArrayKind == ArrayAssignmentKind.Auto
                && (recreateArrayReference || targetVars.TryResolveBinding(name, selectOwner: null, out var arrayBinding)
                    && arrayBinding.Owner.IsUnsetNameref(arrayBinding.Name)))
            {
                // Recreating an unset reference discards its old attributes before checking the initializer.
                targetVars.RecreateDeclarationArray(name,
                    arrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed);
            }
            var circularLocalReference = false;
            var checksWholeBinding = !operand.InitializerSatisfiesDeclaration && reference.Kind == VariableReferenceKind.Name
                && (local || options.NamerefChange != DeclarationAttributeChange.Set);
            VariableBinding? selectedWholeBinding = checksWholeBinding && !circular
                && targetVars.TryResolveBinding(name, selectOwner: null, out var wholeBinding) ? wholeBinding : null;
            var completesLocalNamerefArray = false;
            // A typed declaration prepares the binding before validating the initializer or the nameref flag.
            if (local && existingLocal && arrayKind != ArrayAssignmentKind.Auto
                && options.NamerefChange != DeclarationAttributeChange.Clear
                && selectedWholeBinding is { } reachedArrayTarget && functionContext is { } arrayFunction
                && targetVars.TryGetNameref(name, out var sourceReference))
            {
                var kind = arrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed;
                if (setsNameref && !reachedArrayTarget.IsUnsetNameref
                    && (reachedArrayTarget.Reference.Kind != VariableReferenceKind.Name
                        || !reachedArrayTarget.Owner.HasBindingOrAttributes(reachedArrayTarget.Name)))
                {
                    var declaration = new VariableOperand(VariableOperandKind.Name, reference, ShellValue.Empty);
                    if (arrayFunction.Locals.TryDeclare(declarationScope.Variables, targetVars, declaration, prefixNames,
                            arrayKind, isNameref: false, inheritLocals, caseChange: default,
                            elementAttributes: default, Memory, arrayFunction.Enclosing) == LocalDeclarationResult.Declared)
                        await DiagnoseAsync(name, NamerefArrayError).ConfigureAwait(false);
                    else
                        await DiagnoseAsync(name, "invalid local declaration").ConfigureAwait(false);
                    continue;
                }
                if (reachedArrayTarget.IsUnsetNameref || setsNameref)
                {
                    var readonlySource = targetVars.IsReadonlyBinding(name);
                    var convertsUnsetReference = _state.LocalVariableInheritance
                        && reachedArrayTarget.IsUnsetNameref && !setsNameref;
                    var invalidValue = !convertsUnsetReference && !setsNameref && operand.Value is { } proposedValue
                        && !VariableReference.TryParseNamerefTarget(proposedValue, Memory, out _);
                    var applyAttributes = !setsNameref && !readonlySource && !invalidValue && !conflictingArrayKinds;
                    completesLocalNamerefArray = applyAttributes
                        && (convertsUnsetReference || kind == ArrayKind.Associative && operand.Value.HasValue);
                    arrayFunction.Locals.PrepareNamerefArray(targetVars, name, kind,
                        initialized: !sourceReference.IsEmpty, retainNameref: !completesLocalNamerefArray,
                        applyAttributes && !completesLocalNamerefArray ? GetAttributeChanges(assignmentExport) : default, Memory);
                    if (!completesLocalNamerefArray)
                    {
                        if (setsNameref)
                            await DiagnoseAsync(name, NamerefArrayError).ConfigureAwait(false);
                        else if (invalidValue)
                            await DiagnoseQuotedAsync(operand.Value.GetValueOrDefault(), "invalid variable name for name reference")
                                .ConfigureAwait(false);
                        else if (readonlySource && (operand.Value.HasValue || conflictingArrayKinds
                                || options.ReadonlyChange == DeclarationAttributeChange.Clear))
                            await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                        else if (conflictingArrayKinds)
                            await DiagnoseAsync(name, ArrayConversionMessage(ArrayKind.Indexed)).ConfigureAwait(false);
                        else if (operand.Value.HasValue)
                            await ReportQuotedDeclarationOperandAsync(WordExpansion.IndexedArrayNamerefSpelling,
                                "not a valid identifier").ConfigureAwait(false);
                        continue;
                    }
                }
            }
            if (!element && (!local || existingLocal)
                && options.NamerefChange != DeclarationAttributeChange.Set
                && selectedWholeBinding is { } rawBinding && rawBinding.TryGetInvalidNameref(out var rawTarget)
                && (arrayKind == ArrayAssignmentKind.Auto || !rawTarget.IsEmpty))
            {
                if (setsNamedAttribute)
                {
                    if (operand.Value.HasValue)
                        RecordOperandFailure();
                    if (!rawTarget.IsEmpty)
                    {
                        if (operand.Value.HasValue || options.ExportChange != DeclarationAttributeChange.Clear)
                            await ReportInvalidAssignmentIdentifierAsync(ShellValue.FromText(commandName), rawTarget, declarationScope)
                                .ConfigureAwait(false);
                        if (operand.Value.HasValue && options.ExportChange != DeclarationAttributeChange.Clear)
                            await ReportInvalidAssignmentIdentifierAsync(ShellValue.FromText(commandName), rawTarget, declarationScope)
                                .ConfigureAwait(false);
                    }
                    continue;
                }
                if (clearsWholeNameref && rawBinding.Owner.IsReadonlyBinding(rawBinding.Name))
                {
                    await DiagnoseReadonlyAsync(sourceName).ConfigureAwait(false);
                    continue;
                }
                if (rawTarget.IsEmpty)
                    continue;
                var emptySelector = operand.Value.HasValue
                    && TryParseDeclarationReference(ShellSource.FromBytes(rawTarget.Bytes), out var rawReference)
                    && rawReference is { Kind: VariableReferenceKind.Element, Subscript.IsEmpty: true };
                if (clearsWholeNameref && (!operand.Value.HasValue || emptySelector))
                {
                    using var diagnostics = rawBinding.Owner.PreserveGetoptsDiagnostics(rawBinding.Name);
                    var preservesValue = rawBinding.Owner.IsBashCommandNameref(rawBinding.Name);
                    if (rawBinding.Owner.TryRemoveNamerefAttribute(rawBinding.Name) && !preservesValue)
                        rawBinding.Owner.TrySetResolvedScalar(rawBinding.Name, rawTarget, Memory);
                }
                if (operand.Value is { } invalidAssignment)
                {
                    RecordOperandFailure();
                    if (emptySelector)
                        await ReportCommandDiagnosticAsync([rawTarget], [ShellValue.FromText("bad array subscript")], declarationScope)
                            .ConfigureAwait(false);
                    else
                        await ReportDeclarationDiagnosticAsync([ShellValue.FromText("`"), rawTarget, operand.AssignmentSeparator,
                            invalidAssignment, ShellValue.FromText("': not a valid identifier")]).ConfigureAwait(false);
                }
                else
                {
                    var (set, clear) = GetAttributeChanges(assignmentExport);
                    var hasOtherOptions = options.Global || (set | clear) != BindingAttributes.None
                        || options.ReadonlyChange != DeclarationAttributeChange.Unchanged
                        || options.IndexedChange != DeclarationAttributeChange.Unchanged
                        || options.AssociativeChange != DeclarationAttributeChange.Unchanged;
                    if (hasOtherOptions)
                        RecordOperandFailure();
                    if (!clearsWholeNameref || hasOtherOptions)
                        await ReportInvalidAssignmentIdentifierAsync(ShellValue.FromText(commandName), rawTarget, declarationScope)
                            .ConfigureAwait(false);
                }
                continue;
            }
            if (checksWholeBinding && selectedWholeBinding == null)
            {
                await ReportCircularNameReferenceAsync(name, declarationScope).ConfigureAwait(false);
                if (local)
                {
                    // Local creation performs its own lookup, then reuses a reference already local to this frame.
                    await ReportCircularNameReferenceAsync(name, declarationScope).ConfigureAwait(false);
                    circularLocalReference = existingLocal && arrayKind == ArrayAssignmentKind.Auto;
                }
                else if (arrayKind == ArrayAssignmentKind.Auto)
                {
                    if (options.Builtin == BuiltinKind.Export
                        && options.ExportChange == DeclarationAttributeChange.Clear && operand.Value == null)
                        continue;
                    // Ordinary binding cannot create through a cycle; this is a successful declaration no-op.
                    await ReportCircularNameReferenceAsync(name, declarationScope).ConfigureAwait(false);
                    if (operand.Value != null && setsNamedAttribute)
                    {
                        if (options.ExportChange != DeclarationAttributeChange.Clear && !skipReadonlyAttribute)
                            await ReportCircularNameReferenceAsync(name, declarationScope).ConfigureAwait(false); // Attribute target lookup.
                        RecordOperandFailure();
                    }
                    continue;
                }
                if (arrayKind != ArrayAssignmentKind.Auto && (!local || existingLocal))
                    targetVars.RecreateDeclarationArray(name,
                        arrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed);
            }
            var selfNameref = false;
            var rejectsNamerefAssignment = false;
            ShellValue? namerefTarget = null;
            VariableReference? namerefReference = null;
            if (!operand.InitializerSatisfiesDeclaration && (setsNameref || circularLocalReference)
                && operand.Value is { } initializerValue)
            {
                if (VariableReference.TryParseNamerefTarget(initializerValue, Memory, out var initializerReference))
                    namerefReference = initializerReference;
                else if (setsNameref && operand.Operator == AssignmentOperator.Replace && !initializerValue.IsEmpty)
                {
                    await DiagnoseQuotedAsync(initializerValue, "invalid variable name for name reference").ConfigureAwait(false);
                    continue;
                }
            }
            var validNamerefOperand = namerefReference.HasValue;
            if (!operand.InitializerSatisfiesDeclaration && (options.Nameref || circularLocalReference))
            {
                // Declaration initializers reject self targets at script scope, before
                // replacing values or attributes. Ordinary assignments may create cycles.
                if (options.Nameref && namerefReference is { } selfReference && selfReference.Name == name)
                {
                    if (declarationScope.Context.FunctionContext == null)
                    {
                        await DiagnoseAsync(name, "nameref variable self references not allowed").ConfigureAwait(false);
                        continue;
                    }
                    await ReportCommandDiagnosticAsync([ShellValue.FromText(commandName)],
                        [ShellValue.FromText("warning: "), GetDiagnosticName(name), ShellValue.FromText(": circular name reference")],
                        declarationScope)
                        .ConfigureAwait(false);
                    selfNameref = true;
                }
                // Integer append and empty initializers validate their original spelling after arithmetic.
                if (!rejectsIntegerNamerefInitializer || operand.Operator == AssignmentOperator.Replace && operand.Value is { IsEmpty: false })
                {
                    ShellValue? previous = null;
                    if (!local || existingLocal || prefixNames?.Contains(name) == true || targetVars.IsTemporaryBinding(name))
                        previous = targetVars.TryGetNameref(name, out var referenced)
                            ? referenced.IsEmpty ? null : referenced
                            : targetVars.Scalars.TryGetValue(name, out var scalar) ? scalar : null;
                    // Validate before creating a local: invalid targets leave the outer binding visible.
                    namerefTarget = operand.Value ?? previous;
                    if (operand.Operator == AssignmentOperator.Append && operand.Value != null)
                        namerefTarget = WordExpansion.AppendAssignmentValue(previous ?? ShellValue.Empty, operand.Value.Value, declarationScope);
                    if (namerefTarget is { } targetValue)
                    {
                        if (operand.Value == null || operand.Operator == AssignmentOperator.Append)
                            namerefReference = VariableReference.TryParseNamerefTarget(targetValue, Memory, out var targetReference)
                                ? targetReference : null;
                        if (namerefReference == null)
                        {
                            if (options.Nameref && operand.Value.HasValue)
                                rejectsNamerefAssignment = true;
                            else
                            {
                                await DiagnoseQuotedAsync(targetValue, "invalid variable name for name reference").ConfigureAwait(false);
                                continue;
                            }
                        }
                    }
                }
            }
            var elementNameref = ShellValue.Empty;
            var removeElementNameref = operand.Value != null && reference.Kind != VariableReferenceKind.Name
                && !local && options.NamerefChange != DeclarationAttributeChange.Clear
                && targetVars.TryGetNameref(name, out elementNameref);
            var initializeGlobalArray = assignsGlobalElement && (removeElementNameref
                ? !elementNameref.IsEmpty : !targetVars.HasBinding(name));
            if (removeElementNameref)
            {
                if (targetVars.IsReadonlyBinding(name))
                {
                    await RejectReadonlyElementNamerefAsync(name, targetVars).ConfigureAwait(false);
                    continue;
                }
                if (!targetVars.TryRemoveNamerefAttribute(name))
                {
                    await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                    continue;
                }
                await ReportElementNamerefRemovalAsync(name).ConfigureAwait(false);
            }
            VariableBinding? selectedLocalBinding = local && existingLocal && options.NamerefChange == DeclarationAttributeChange.Unchanged
                && targetVars.TryResolveBinding(name, selectOwner: null, out var declaredBinding) ? declaredBinding : null;
            var followsLocalNameref = selectedLocalBinding is { Reference.Kind: VariableReferenceKind.Name } reached
                && reached.Name != name && !reached.IsUnsetNameref;
            var localDeclarationTarget = followsLocalNameref ? selectedLocalBinding.GetValueOrDefault().Name : name;
            var existingTargetLocal = followsLocalNameref
                ? functionContext?.Locals.Declares(localDeclarationTarget) == true : existingLocal;
            var shadowEnclosingLocal = followsLocalNameref && !existingTargetLocal
                && functionContext?.Enclosing?.IsLocal(localDeclarationTarget) == true;
            // When +n cannot find the immediate target's spelling, the local declaration creates it.
            var keepLocalNameref = local && clearedNamerefTarget is { IsEmpty: false } localTarget
                && !targetVars.HasBinding(BindingNameExpansion.FromValue(localTarget, Memory));
            var localizesTarget = keepLocalNameref && !rejectsIntegerNamerefRemoval;
            var convertsLocalNamerefToArray = local && !element && !keepLocalNameref
                && arrayKind != ArrayAssignmentKind.Auto && clearedNamerefTarget.HasValue;
            var localizesElementSpelling = selectedLocalBinding is { Reference.Kind: not VariableReferenceKind.Name };
            var clearsReadonlyUnsetNameref = clearsUnsetNameref
                && operand.Value == null && options.ReadonlyChange != DeclarationAttributeChange.Clear
                && targetVars.IsReadonlyBinding(name);
            var namedAssignmentBinding = setsNamedAttribute && operand.Value.HasValue ? selectedWholeBinding : null;
            var writesNamedElement = namedAssignmentBinding is { Reference.Kind: VariableReferenceKind.Element };
            var ordinaryDeclaration = options.Builtin == BuiltinKind.Declare && !local
                && options.NamerefChange == DeclarationAttributeChange.Unchanged;
            var ordinaryAssignment = ordinaryDeclaration && operand.Value.HasValue;
            var selectedUnsetNameref = selectedWholeBinding is { IsUnsetNameref: true } ? selectedWholeBinding : null;
            if (ordinaryAssignment && mixedArrayKind == ArrayAssignmentKind.Auto && selectedUnsetNameref is { } unsetBinding
                && unsetBinding.Name != sourceName)
                continue; // Only the declaration of the unset reference itself can give it a target.
            var ordinaryAssignmentBinding = ordinaryAssignment && !global ? selectedWholeBinding : null;
            var ordinaryElement = ordinaryAssignmentBinding is { Reference.Kind: VariableReferenceKind.Element }
                ? ordinaryAssignmentBinding : null;
            var clearsArrayAttribute = options.IndexedChange == DeclarationAttributeChange.Clear
                || options.AssociativeChange == DeclarationAttributeChange.Clear;
            if (ordinaryDeclaration && operand.Value == null && !operand.InitializerSatisfiesDeclaration && !element
                && arrayKind == ArrayAssignmentKind.Auto && !clearsArrayAttribute)
            {
                var elementBinding = global ? new VariableBinding(reference, targetVars) : selectedWholeBinding;
                // Attribute publication through a valueless element reference leaves a temporary scalar prefix alone.
                if (elementBinding is { Reference.Kind: not VariableReferenceKind.Name } binding
                    && (bindings?.Contains(binding.Name) != true || assignmentExport != DeclarationAttributeChange.Set && !options.Readonly))
                {
                    if (options.ReadonlyChange == DeclarationAttributeChange.Clear && binding.Owner.IsReadonlyBinding(binding.Name))
                    {
                        await DiagnoseReadonlyAsync(binding.Name).ConfigureAwait(false);
                        continue;
                    }
                    var (set, clear) = GetAttributeChanges(assignmentExport);
                    var assignsCell = !global && (set | clear) == BindingAttributes.None
                        && options.ReadonlyChange == DeclarationAttributeChange.Unchanged;
                    var destination = assignsCell && bindings?.Contains(binding.Name) == true
                        && bindings.SavedVariables.HasBindingOrAttributes(binding.Name) ? bindings.SavedVariables : binding.Owner;
                    if (await PrepareImplicitElementArrayAsync(binding, GetDeclarationElementScope(), destination, assignsCell)
                            .ConfigureAwait(false))
                        await ApplyAttributesAsync(binding.Name, destination, global, local, assignmentExport).ConfigureAwait(false);
                    else if (HasPendingExpansionError)
                        break;
                    else
                        RecordOperandFailure();
                    continue;
                }
            }
            if (ordinaryAssignment && !global && !operand.InitializerSatisfiesDeclaration
                && reference is { Kind: VariableReferenceKind.Element, Subscript.IsEmpty: false }
                && arrayKind == ArrayAssignmentKind.Auto && clearsArrayAttribute
                && !(removeElementNameref && options.IndexedChange == DeclarationAttributeChange.Clear)
                && targetVars.TryResolveBinding(name, selectOwner: null, out var selectedArray)
                && selectedArray is { Reference.Kind: VariableReferenceKind.Name, IsUnsetNameref: false })
                ordinaryElement = selectedArray with { Reference = VariableReference.ForElement(selectedArray.Name, reference.Subscript) };
            var prefixedOrdinaryElement = ordinaryElement is { } selectedElement && bindings?.Contains(selectedElement.Name) == true;
            // Local redeclarations apply readonly and initialization to the reached binding.
            var readonlyBinding = (namedAssignmentBinding ?? ordinaryAssignmentBinding) is { IsUnsetNameref: false } assignmentBinding
                ? !writesNamedElement && assignmentBinding.Owner.IsReadonlyBinding(assignmentBinding.Name)
                : followsLocalNameref ? !shadowEnclosingLocal && targetVars.IsReadonlyBinding(localDeclarationTarget)
                    : !localizesTarget
                        && (options.NamerefChange != DeclarationAttributeChange.Unchanged && reference.Kind == VariableReferenceKind.Name
                            ? !clearsReadonlyUnsetNameref && targetVars.IsReadonlyBinding(name)
                            : !localizesElementSpelling && targetVars.IsReadonly(name));
            var declarationName = resolution == BindingResolution.LastNameref || followsLocalNameref && existingTargetLocal
                ? sourceName : selectedLocalBinding?.Name ?? name;
            var redeclaresLocalArray = followsLocalNameref && existingTargetLocal && element && operand.Value == null;
            if (local && existingLocal && !element && (arrayKind != ArrayAssignmentKind.Auto || operand.Value == null) && setsNameref
                && targetVars.GetArrayMetadata(name) != null)
            {
                await DiagnoseAsync(name, NamerefArrayError).ConfigureAwait(false);
                continue;
            }
            if (convertsLocalNamerefToArray && (readonlyBinding || conflictingArrayKinds)
                && functionContext is { } localOwner)
            {
                var kind = arrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed;
                localOwner.Locals.PrepareNamerefArray(targetVars, name, kind,
                    initialized: !clearedNamerefTarget.GetValueOrDefault().IsEmpty, retainNameref: true, attributes: default, Memory);
                if (readonlyBinding)
                    await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                else
                    await DiagnoseAsync(name, ArrayConversionMessage(ArrayKind.Indexed)).ConfigureAwait(false);
                continue;
            }
            if (!operand.InitializerSatisfiesDeclaration
                && (operand.Value != null || options.Nameref || options.ReadonlyChange == DeclarationAttributeChange.Clear)
                && (!local || existingLocal) && readonlyBinding)
            {
                if (arrayAttributeAssignment)
                {
                    await DiagnoseReadonlyAsync(reference.Kind == VariableReferenceKind.Element ? name : sourceName)
                        .ConfigureAwait(false);
                    await ApplyNamedAttributesAsync(sourceName, assignmentPrefix).ConfigureAwait(false);
                }
                else if (operand.Value != null && setsNamedAttribute)
                {
                    // These builtins apply attributes even when their assignment fails.
                    RecordOperandFailure();
                    await ReportCommandDiagnosticAsync([GetDiagnosticName(namedAssignmentBinding?.Name ?? name)],
                        [ShellValue.FromText("readonly variable")], declarationScope).ConfigureAwait(false);
                    await ApplyAttributesAsync(name, targetVars, global, local, assignmentExport).ConfigureAwait(false);
                }
                else
                {
                    if (local && existingTargetLocal && (element || arrayKind != ArrayAssignmentKind.Auto
                            || mixedArrayKind != ArrayAssignmentKind.Auto)
                        && (operand.Value != null || options.ReadonlyChange == DeclarationAttributeChange.Clear)
                        && functionContext is { } function)
                        function.Locals.PrepareReadonlyArrayDeclaration(targetVars, localDeclarationTarget,
                            arrayKind == ArrayAssignmentKind.Associative || mixedArrayKind == ArrayAssignmentKind.Associative
                                ? ArrayKind.Associative : ArrayKind.Indexed);
                    if (ordinaryAssignment && directPipelineStage)
                        operandFailureStatus = PipelineAssignmentFailure;
                    var readonlyName = ordinaryAssignmentBinding is { Reference.Kind: VariableReferenceKind.Element } readonlyElement
                        ? readonlyElement.Name : ordinaryAssignment && global && reference.Kind == VariableReferenceKind.Name
                            ? sourceName : declarationName;
                    await DiagnoseReadonlyAsync(followsLocalNameref && options.ReadonlyChange == DeclarationAttributeChange.Clear
                        ? localDeclarationTarget : readonlyName).ConfigureAwait(false);
                }
                continue;
            }
            if (rejectsNamerefAssignment || rejectsIntegerNamerefInitializer || rejectsIntegerNamerefRemoval)
            {
                if ((rejectsNamerefAssignment || rejectsIntegerNamerefInitializer) && (!local || existingLocal)
                    && (targetVars.IndexedArrays.ContainsKey(name) || targetVars.AssociativeArrays.ContainsKey(name)))
                {
                    await DiagnoseAsync(name, NamerefArrayError).ConfigureAwait(false);
                    continue;
                }
                if (local && !existingLocal && functionContext is { } function
                    && function.Locals.TryDeclare(declarationScope.Variables, targetVars,
                        new VariableOperand(VariableOperandKind.Name, reference, ShellValue.Empty), prefixNames,
                        ArrayAssignmentKind.Auto, isNameref: false, inheritLocals, options.CaseChange,
                        elementAttributes: default, Memory, function.Enclosing) != LocalDeclarationResult.Declared)
                {
                    await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                    continue;
                }

                if (rejectsNamerefAssignment)
                {
                    // Attributes and local creation precede an empty or appended value's binding failure.
                    if (targetVars.HasBinding(name))
                        SetAttributes(name, targetVars, assignmentExport);
                    if (validNamerefOperand)
                        RecordOperandFailure();
                    else
                        await DiagnoseQuotedAsync(operand.Value.GetValueOrDefault(), "not a valid identifier").ConfigureAwait(false);
                    continue;
                }

                // Clearing a nonlocal unset reference deletes the slot and its old attributes.
                // Otherwise the integer flag applies to the declaration before binding fails.
                if (rejectsIntegerNamerefRemoval && !local)
                    _ = targetVars.TryUnsetSelected(new VariableUnsetTarget(name, RequiresSelector: false, BindingName.Empty), UnsetFlags.None);
                else if (targetVars.HasBinding(name))
                    await ApplyAttributesAsync(name, targetVars, global, local, assignmentExport).ConfigureAwait(false);
                RecordOperandFailure();
                var initializer = operand.Value.GetValueOrDefault();
                var integerScope = executionScope with { Variables = targetVars };
                ShellValue? previous = null;
                if (operand.Operator == AssignmentOperator.Append)
                {
                    var selected = await AwaitWordExpansionAsync(WordExpansion.ResolveReadReferenceAsync(reference, integerScope))
                        .ConfigureAwait(false);
                    if (HasPendingExpansionError)
                        break;
                    if (selected != null && selected.TryRead(targetVars, out var stored))
                        previous = stored;
                }
                await AwaitWordExpansionAsync(WordExpansion.EvaluateIntegerAssignmentAsync(initializer, previous,
                    integerScope, ShellValue.FromText(commandName))).ConfigureAwait(false);
                if (HasPendingExpansionError)
                    break;
                if (rejectsIntegerNamerefRemoval)
                    namerefReference = VariableReference.TryParseNamerefTarget(initializer, Memory, out var target) ? target : null;
                if (namerefReference == null)
                    await DiagnoseQuotedAsync(initializer, "not a valid identifier").ConfigureAwait(false);
                continue;
            }
            if (!element && options.NamerefChange == DeclarationAttributeChange.Clear && targetVars.IsArrayNameref(name))
            {
                var kind = arrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed;
                if (arrayKind != ArrayAssignmentKind.Auto && !targetVars.IsReadonlyBinding(name)
                    && HasConflictingArrayKind(targetVars, name, kind))
                {
                    await DiagnoseAsync(name, ArrayConversionMessage(kind)).ConfigureAwait(false);
                    continue;
                }
                if (!targetVars.TryRemoveNamerefAttribute(name))
                {
                    await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                    continue;
                }
            }
            else if (clearsReadonlyUnsetNameref)
                targetVars.DetachNamerefToUnassigned(name);
            else if (local && !keepLocalNameref && clearedNamerefTarget is { } oldTarget
                && (!oldTarget.IsEmpty || clearsWholeNameref))
            {
                if (clearsWholeNameref && operand.Value is { } initializer)
                {
                    // Validate the bound spelling while the name is still a reference.
                    var append = operand.Operator == AssignmentOperator.Append;
                    var value = append ? WordExpansion.AppendAssignmentValue(oldTarget, initializer, declarationScope) : initializer;
                    if (!VariableReference.TryParseNamerefTarget(value, Memory, out _))
                    {
                        if (!append || !VariableReference.TryParseNamerefTarget(initializer, Memory, out _))
                            await DiagnoseQuotedAsync(initializer, "not a valid identifier").ConfigureAwait(false);
                        else
                            RecordOperandFailure();
                        continue;
                    }
                    operand = operand with { Value = value, Operator = AssignmentOperator.Replace };
                }
                if (!targetVars.TryRemoveNamerefAttribute(name))
                {
                    await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                    continue;
                }
                if (convertsLocalNamerefToArray && operand.InitializerSatisfiesDeclaration)
                {
                    var kind = arrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed;
                    _ = targetVars.TryAssignResolvedArray(name, [], kind, initializeReadonly: false);
                }
                else if (!oldTarget.IsEmpty)
                {
                    using var diagnostics = targetVars.PreserveGetoptsDiagnostics(name);
                    targetVars.TrySetResolvedScalar(name, oldTarget, Memory);
                }
            }
            var convertedReference = completesLocalNamerefArray;
            if (options.Nameref && (!local || existingLocal)
                && (targetVars.IndexedArrays.ContainsKey(name) || targetVars.AssociativeArrays.ContainsKey(name)))
            {
                await DiagnoseAsync(name, NamerefArrayError).ConfigureAwait(false);
                continue;
            }
            if (options.NamerefChange == DeclarationAttributeChange.Set && arrayKind != ArrayAssignmentKind.Auto
                && targetVars.TryGetNameref(name, out var arrayReference) && (!local && !arrayReference.IsEmpty || local && existingLocal))
            {
                // With both -n and an array flag, the builtin converts the reference itself,
                // independently of any compound write already applied to its referent.
                var kind = arrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed;
                if (local)
                {
                    if (operand.InitializerSatisfiesDeclaration && functionContext is { } compoundFunction)
                    {
                        compoundFunction.Locals.PrepareNamerefArray(targetVars, name, kind,
                            initialized: !arrayReference.IsEmpty, retainNameref: true, attributes: default, Memory);
                        await DiagnoseAsync(name, NamerefArrayError).ConfigureAwait(false);
                        continue;
                    }
                    if (!targetVars.TryDeclareResolvedArray(name, kind, ScalarArrayPromotion.DiscardValue))
                    {
                        await DiagnoseAsync(name, "invalid local declaration").ConfigureAwait(false);
                        continue;
                    }
                }
                else
                {
                    if (!targetVars.TryRemoveNamerefAttribute(name))
                    {
                        await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                        continue;
                    }
                    targetVars.TrySetResolvedScalar(name, arrayReference, Memory);
                }
                convertedReference = true;
            }
            var localReferenceAssigned = false;
            VariableBinding? initializedNameref = null;
            if ((!operand.InitializerSatisfiesDeclaration || prefixNames?.Contains(name) == true) && !convertedReference
                && local && !circularLocalReference && declarationScope.Context.FunctionContext is { } localFunction)
            {
                var initializingReference = existingLocal && arrayKind == ArrayAssignmentKind.Auto
                    && operand.Value != null && targetVars.TryResolveBinding(name, selectOwner: null, out var terminalBinding)
                    && terminalBinding.IsUnsetNameref;
                var localValue = operand.Value ?? ShellValue.Empty;
                if (initializingReference && !VariableReference.TryParseNamerefTarget(localValue, Memory, out _))
                {
                    await DiagnoseQuotedAsync(localValue, "invalid variable name for name reference").ConfigureAwait(false);
                    continue;
                }
                var hasReferenceValue = (options.Nameref || initializingReference) && operand.Value != null;
                var localOperand = new VariableOperand(
                    hasReferenceValue ? VariableOperandKind.Assignment : VariableOperandKind.Name,
                    reference, hasReferenceValue ? namerefTarget ?? localValue : ShellValue.Empty)
                {
                    HasDeferredInitializer = operand.Value.HasValue && !hasReferenceValue
                };
                var checkInheritedReadonly = !existingTargetLocal && inheritLocals
                    && (operand.Value != null || options.ReadonlyChange == DeclarationAttributeChange.Clear);
                var inheritedReadonly = checkInheritedReadonly && targetVars.IsReadonlyBinding(localDeclarationTarget);
                var localCaseChange = inheritedReadonly || setsNameref && arrayKind != ArrayAssignmentKind.Auto
                    ? default : options.CaseChange;
                var elementAttributes = element && operand.Value != null && !options.Readonly && !inheritedReadonly
                    ? GetAttributeChanges(assignmentExport) : default;
                var localArrayKind = mixedArrayKind == ArrayAssignmentKind.Auto ? arrayKind : mixedArrayKind;
                var declarationResult = localFunction.Locals.TryDeclare(declarationScope.Variables, targetVars,
                        localOperand, prefixNames, localArrayKind, options.Nameref, inheritLocals, localCaseChange,
                        elementAttributes, Memory, localFunction.Enclosing);
                if (declarationResult != LocalDeclarationResult.Declared)
                {
                    var rejectsArrayNamerefKind = operand.Value == null && arrayKind != ArrayAssignmentKind.Auto
                        && targetVars.IsArrayNameref(name);
                    var kindConflict = declarationResult == LocalDeclarationResult.IncompatibleArrayKind;
                    if (kindConflict && mixedArrayKind != ArrayAssignmentKind.Auto
                        && RejectsArrayAttributeRemoval(targetVars, localDeclarationTarget))
                        await DiagnoseAsync(sourceName, ArrayRemovalError).ConfigureAwait(false);
                    else if (kindConflict && inheritedReadonly && followsLocalNameref)
                        await DiagnoseReadonlyAsync(options.ReadonlyChange == DeclarationAttributeChange.Clear
                            ? localDeclarationTarget : sourceName).ConfigureAwait(false);
                    else if (!redeclaresLocalArray && !rejectsArrayNamerefKind
                        && (!kindConflict || operand.Value != null || options.ReadonlyChange == DeclarationAttributeChange.Clear)
                        && (followsLocalNameref ? readonlyBinding : targetVars.IsReadonly(name)))
                        await DiagnoseReadonlyAsync(declarationName).ConfigureAwait(false);
                    else
                    {
                        var message = localArrayKind == ArrayAssignmentKind.Auto ? "invalid local declaration"
                            : ArrayConversionMessage(localArrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed);
                        await DiagnoseAsync(kindConflict && inheritLocals ? sourceName : declarationName, message)
                            .ConfigureAwait(false);
                    }
                    continue;
                }
                if (checkInheritedReadonly && targetVars.IsReadonlyBinding(localDeclarationTarget))
                {
                    await DiagnoseReadonlyAsync(followsLocalNameref ? sourceName : declarationName).ConfigureAwait(false);
                    continue;
                }
                localReferenceAssigned = options.Nameref || initializingReference;
                if (initializingReference)
                    initializedNameref = new VariableBinding(VariableReference.ForName(name), targetVars);
            }
            if ((options.Nameref || (operand.InitializerSatisfiesDeclaration || local) && options.NamerefChange == DeclarationAttributeChange.Set)
                && (targetVars.IndexedArrays.ContainsKey(name) || targetVars.AssociativeArrays.ContainsKey(name)))
            {
                await DiagnoseAsync(name, NamerefArrayError).ConfigureAwait(false);
                continue;
            }
            var resolvedName = targetVars.ResolveNamerefName(name);
            VariableBinding? mixedIndexedInitializer = null;
            if (mixedArrayKind != ArrayAssignmentKind.Auto)
            {
                // Preparation uses the set flags. The reached array rejects removal before an initializer can write.
                var binding = local
                    ? new VariableBinding(VariableReference.ForName(localDeclarationTarget), targetVars)
                    : selectedWholeBinding ?? (element && !global
                        && targetVars.TryResolveBinding(name, null, out var selected)
                        ? selected : new VariableBinding(reference, targetVars));
                var owner = binding.Owner;
                var arrayName = binding.Name;
                var requestedKind = mixedArrayKind == ArrayAssignmentKind.Associative
                    ? ArrayKind.Associative : ArrayKind.Indexed;
                var created = false;
                if (!setsNameref && owner.IsUnsetNameref(arrayName))
                {
                    owner.RecreateDeclarationArray(arrayName, requestedKind, operand.Value.HasValue);
                    created = true;
                }
                else if (!owner.HasBindingOrAttributes(arrayName))
                {
                    created = operand.Value.HasValue
                        ? owner.TryAssignResolvedArray(arrayName, [], requestedKind, initializeReadonly: false)
                        : owner.TryDeclareResolvedArray(arrayName, requestedKind, ScalarArrayPromotion.DiscardValue);
                }
                if (RejectsArrayAttributeRemoval(owner, arrayName))
                {
                    await DiagnoseAsync(created || binding.Reference.Kind == VariableReferenceKind.Element ? arrayName : sourceName,
                            ArrayRemovalError)
                        .ConfigureAwait(false);
                    continue;
                }
                var incompatibleKind = options.RequestsIndexedKind && owner.AssociativeArrays.ContainsKey(arrayName)
                    ? ArrayKind.Indexed
                    : options.RequestsAssociativeKind && owner.IndexedArrays.ContainsKey(arrayName)
                        ? ArrayKind.Associative : (ArrayKind?)null;
                if (incompatibleKind is { } incompatible)
                {
                    await DiagnoseAsync(sourceName, ArrayConversionMessage(incompatible)).ConfigureAwait(false);
                    continue;
                }
                if (options.Nameref && operand.Value == null)
                {
                    if (owner.TryGetNameref(arrayName, out var previous))
                        owner.DetachNamerefToUnassigned(arrayName);
                    if (mixedArrayKind == ArrayAssignmentKind.Indexed)
                        owner.ClearScalarForArrayAttributeRemoval(arrayName, !previous.IsEmpty);
                    await ApplyAttributesAsync(arrayName, owner, global, local, assignmentExport).ConfigureAwait(false);
                    continue;
                }
                if (!local && !setsNameref && !element && binding.Reference.Kind == VariableReferenceKind.Name
                    && arrayKind == ArrayAssignmentKind.Auto)
                {
                    if (operand.Value is { } initializer && initializer.Bytes.Span is not [(byte)'(', .., (byte)')'])
                    {
                        // Clearing the kind leaves a simple array assignment targeting the active indexed binding.
                        mixedIndexedInitializer = binding;
                        if (global && mixedArrayKind == ArrayAssignmentKind.Indexed)
                            owner.ClearScalarForArrayAttributeRemoval(arrayName, assignsEmptyValue: false);
                    }
                    else if (mixedArrayKind == ArrayAssignmentKind.Indexed)
                    {
                        owner.ClearScalarForArrayAttributeRemoval(arrayName, operand.Value.HasValue);
                        operand = operand with { Value = null };
                    }
                }
            }
            var arrayRemovalName = name;
            VariableBinding? arrayRemovalElement = null;
            // Prepare the declared owner before a global write or a name-only declaration.
            if (ordinaryDeclaration && clearsArrayAttribute && !operand.InitializerSatisfiesDeclaration)
            {
                if (global && !element && reference.Kind == VariableReferenceKind.Element)
                    arrayRemovalElement = new VariableBinding(reference, targetVars);
                else if (operand.Value == null && selectedWholeBinding is { Reference.Kind: VariableReferenceKind.Element })
                    arrayRemovalElement = selectedWholeBinding;
            }
            if (arrayRemovalElement is { } attributeElement
                && !(removeElementNameref && options.IndexedChange == DeclarationAttributeChange.Clear))
            {
                if (!await PrepareReferencedElementDeclarationAsync(attributeElement, arrayKind, operand.Value.HasValue).ConfigureAwait(false))
                    continue;
                if (operand.Value == null)
                {
                    SetAttributes(attributeElement.Name, attributeElement.Owner, assignmentExport);
                    PublishAttributes(attributeElement.Name, attributeElement.Owner, global, local, assignmentExport);
                    continue;
                }
            }
            if (ordinaryElement == null && clearIndexedElement && !removeElementNameref)
            {
                if (resolvedName.IsEmpty)
                    resolvedName = name;
                // A refusal names an existing operand. A newly created array names its binding.
                arrayRemovalName = targetVars.PrepareIndexedAttributeRemoval(resolvedName, operand.Value != null)
                    ? resolvedName : sourceName;
            }
            if (ordinaryElement == null && arrayRemovalElement == null && RejectsArrayAttributeRemoval(targetVars, resolvedName))
            {
                await DiagnoseAsync(arrayRemovalName, ArrayRemovalError).ConfigureAwait(false);
                continue;
            }
            // Global element references and +n keep attribute ownership separate from the active write owner.
            VariableBinding? referentAttributes = global && reference.Kind != VariableReferenceKind.Name
                ? new VariableBinding(VariableReference.ForName(name), targetVars) : null;
            VariableReference? referentElement = !operand.InitializerSatisfiesDeclaration && operand.Value != null
                && referentAttributes != null
                ? assignsGlobalElement ? VariableReference.ForElement(sourceName, reference.Subscript) : reference
                : null;
            if (!local && options.NamerefChange == DeclarationAttributeChange.Clear
                && targetVars.TryGetNameref(name, out var finalTarget) && !finalTarget.IsEmpty && (global
                    ? TryResolveGlobalReferent(name, out var referent)
                    : targetVars.TryResolveBinding(name, selectOwner: null, out referent)))
            {
                if (assignsGlobalElement && referent.Reference.Kind != VariableReferenceKind.Name)
                {
                    await DiagnoseComposedElementAsync(referent.Reference, sourceName, operand).ConfigureAwait(false);
                    continue;
                }
                referentAttributes = referent with { Reference = VariableReference.ForName(referent.Name) };
                if (!operand.InitializerSatisfiesDeclaration && operand.Value != null && reference.Kind == VariableReferenceKind.Name
                    && referent.Reference.Kind != VariableReferenceKind.Name)
                    referentElement = referent.Reference;
            }
            if (assignsGlobalElement && referentAttributes is { } globalAttributes)
            {
                var owner = globalAttributes.Owner;
                var globalName = globalAttributes.Name;
                var kind = arrayKind == ArrayAssignmentKind.Associative
                    || arrayKind == ArrayAssignmentKind.Auto && owner.AssociativeArrays.ContainsKey(globalName)
                    ? ArrayKind.Associative : ArrayKind.Indexed;
                if ((globalName != name || !ReferenceEquals(owner, targetVars)) && owner.IsReadonly(globalName))
                {
                    await DiagnoseReadonlyAsync(sourceName).ConfigureAwait(false);
                    continue;
                }
                if (mixedArrayKind == ArrayAssignmentKind.Auto || arrayKind != ArrayAssignmentKind.Auto)
                {
                    var initialize = initializeGlobalArray || options.NamerefChange == DeclarationAttributeChange.Clear
                        && (!owner.HasBinding(globalName) || globalAttributes.IsUnsetNameref);
                    var declared = initialize
                        ? owner.TryAssignResolvedArray(globalName, [], kind, initializeReadonly: false)
                        : owner.TryDeclareResolvedArray(globalName, kind, ScalarArrayPromotion.RetainValue);
                    if (!declared)
                    {
                        await DiagnoseAsync(sourceName, ArrayConversionMessage(kind)).ConfigureAwait(false);
                        continue;
                    }
                }
            }
            else if (ordinaryElement == null && (!operand.InitializerSatisfiesDeclaration || convertedReference) && !local && arrayKind != ArrayAssignmentKind.Auto)
            {
                var kind = arrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed;
                var arrayDeclarationBinding = referentAttributes ?? new VariableBinding(VariableReference.ForName(name), targetVars);
                var owner = arrayDeclarationBinding.Owner;
                var arrayName = arrayDeclarationBinding.Name;
                var initializesIntegerArray = operand.Value.HasValue && PreparesIntegerDeclaration(owner, arrayName)
                    && !owner.HasBinding(arrayName);
                var declared = initializesIntegerArray
                    ? owner.TryAssignResolvedArray(arrayName, [], kind, initializeReadonly: false)
                    : owner.TryDeclareArray(arrayName, kind, ScalarArrayPromotion.RetainValue);
                if (!declared)
                {
                    var diagnosticName = operand.Value == null && selectedWholeBinding is { Reference.Kind: not VariableReferenceKind.Name } elementBinding
                        ? elementBinding.Name
                        : global && reference.Kind == VariableReferenceKind.Name ? sourceName : name;
                    await DiagnoseAsync(diagnosticName, ArrayConversionMessage(kind)).ConfigureAwait(false);
                    if (arrayAttributeAssignment)
                        await ApplyNamedAttributesAsync(sourceName, assignmentPrefix).ConfigureAwait(false);
                    continue;
                }
            }
            if (!setsNamedAttribute && conflictingArrayKinds)
            {
                await DiagnoseAsync(name, ArrayConversionMessage(ArrayKind.Indexed)).ConfigureAwait(false);
                continue;
            }

            var attributesPrepared = false;
            var retainUnmarkedPrefix = arrayAttributeAssignment && skipReadonlyAttribute
                && bindings?.Contains(sourceName) == true;
            var wroteUnmarkedPrefix = false;
            if (!operand.InitializerSatisfiesDeclaration && !localReferenceAssigned && !options.Nameref
                && operand.Value is { } expandedInitializer && expandedInitializer.Bytes.Span is [(byte)'(', .., (byte)')']
                && TrySelectExpandedInitializer(name, reference, targetVars, arrayKind,
                    assignsGlobalElement ? referentAttributes : null, out var initializerTarget, out var initializerKind))
            {
                // The declared attributes are visible to reads during item expansion.
                var initializeReadonly = options.Readonly && !initializerTarget.Owner.IsReadonlyBinding(initializerTarget.Name);
                SetAttributes(initializerTarget.Name, initializerTarget.Owner, assignmentExport);
                var listSource = ShellSource.FromBytes(expandedInitializer.Bytes[1..^1]);
                using var syntaxMemory = new MemoryCapacity(Memory.Budget, 0);
                if (!Parser.TryParseCompoundInitializer(listSource, syntaxMemory, out var items, out var error))
                {
                    var status = ReaderErrexitEnabled(executionScope) ? 2 : 1;
                    await ReportExpansionDiagnosticAsync(ShellValue.FromText(commandName),
                        ShellValue.FromText("syntax error in array initializer: " + error.Message)).ConfigureAwait(false);
                    _state.LastExitCode = status;
                    PublishExpansionPipelineStatus(status, executionScope);
                    return status == 2 ? EvaluationResult.Exit(status) : EvaluationResult.DiscardCompoundInitializerUnit();
                }
                var initializerScope = options.Global ? GetGlobalInitializerScope(executionScope) : executionScope;
                if (!await AwaitWordExpansionAsync(ExpandAndApplyCompoundArrayItemsAsync(initializerTarget, initializerKind,
                        operand.Operator, items, AssignmentContext.Declaration, initializerScope, executionScope, sourceName, initializeReadonly))
                        .ConfigureAwait(false))
                {
                    RecordOperandFailure();
                    if (HasPendingExpansionError)
                        break;
                    if (arrayAttributeAssignment)
                        await ApplyNamedAttributesAsync(sourceName, assignmentPrefix).ConfigureAwait(false);
                    continue;
                }
                wroteUnmarkedPrefix = retainUnmarkedPrefix && initializerTarget.Name == sourceName
                    && ReferenceEquals(initializerTarget.Owner, commandVars);
                referentElement = null;
            }
            else if (referentElement is { } elementReference && referentAttributes is { } elementAttributes
                && operand.Value is { } elementValue)
            {
                if (assignsGlobalElement && arrayKind == ArrayAssignmentKind.Auto
                    && elementValue.Bytes.Span is [(byte)'(', .., (byte)')'])
                    await ReportBuiltinDiagnosticAsync([ShellValue.FromText("warning")],
                        [operand.Name, operand.AssignmentSeparator, elementValue,
                            ShellValue.FromText(": quoted compound array assignment deprecated")], declarationScope.Context)
                        .ConfigureAwait(false);
                if (global && !assignsGlobalElement && bindings?.Contains(elementAttributes.Name) == true)
                    elementAttributes = elementAttributes with { Owner = bindings.SavedVariables };
                if (!await AwaitWordExpansionAsync(AssignReferencedElementAsync(
                        elementReference, elementAttributes, elementValue, operand.Operator, assignsGlobalElement,
                        circular, assignmentExport)).ConfigureAwait(false))
                    break;
            }
            else if (!operand.InitializerSatisfiesDeclaration)
            {
                if ((options.Nameref || circularLocalReference) && !localReferenceAssigned)
                {
                    var target = namerefTarget ?? ShellValue.Empty;
                    Memory.Charge(checked(4L * target.Bytes.Length));
                    targetVars.SetCaseAttributes(name, options.CaseChange);
                    if (!targetVars.TrySetNameref(name, target, Memory,
                        export: AllexportEnabled && (operand.Value.HasValue || !targetVars.HasBinding(name))))
                    {
                        RecordOperandFailure();
                        continue;
                    }
                }
                else if (convertsLocalNamerefToArray && arrayKind == ArrayAssignmentKind.Indexed
                    && operand.Value.HasValue)
                {
                    // Array preparation already cleared the reference. This diagnostic leaves the builtin status alone.
                    await ReportQuotedDeclarationOperandAsync(WordExpansion.IndexedArrayNamerefSpelling, "not a valid identifier")
                        .ConfigureAwait(false);
                }
                else if (operand.Value is { } value && !localReferenceAssigned)
                {
                    var writeReference = reference;
                    var writeVariables = targetVars;
                    var declarationWrite = WordExpansion.DeclarationWrite.Ordinary;
                    WordExpansion.ResolvedVariableReference? activeIndex = null;
                    if (global && (arrayKind == ArrayAssignmentKind.Indexed || mixedIndexedInitializer != null
                        || options.Global && arrayKind == ArrayAssignmentKind.Auto
                            && options.NamerefChange == DeclarationAttributeChange.Unchanged
                            && reference.Kind == VariableReferenceKind.Name
                            && targetVars.GetArrayMetadata(name) is { Kind: ArrayKind.Indexed }))
                    {
                        if (options.Global && options.NamerefChange == DeclarationAttributeChange.Unchanged)
                        {
                            SetAttributes(name, targetVars, assignmentExport);
                            attributesPrepared = true;
                        }
                        // Bash writes element zero through the active caller binding, even if it is readonly.
                        writeReference = VariableReference.ForName(sourceName);
                        writeVariables = declarationScope.Variables;
                        if (name == sourceName && globalBindings?.Contains(sourceName) == true)
                            writeVariables = globalBindings.SavedVariables;
                        else if (prefixNames != null)
                        {
                            var initializerScope = executionScope with
                            {
                                ExpansionWriteTarget = new ScopedEvaluation.ExpansionBindings(declarationScope.Variables, prefixNames)
                            };
                            writeVariables = initializerScope.GetExpansionWriteTarget(sourceName) ?? commandVars;
                        }
                        var hasWholeBinding = writeVariables.TryResolveBinding(sourceName, selectOwner: null, out var activeBinding)
                            && activeBinding.Reference.Kind == VariableReferenceKind.Name && !activeBinding.IsUnsetNameref;
                        var invalidSpelling = ShellValue.Empty;
                        var invalidNameref = (hasWholeBinding || options.Global)
                            && activeBinding.TryGetInvalidNameref(out invalidSpelling);
                        if (!hasWholeBinding || invalidNameref)
                        {
                            var command = ShellValue.FromText(commandName);
                            if (options.Global)
                            {
                                var subject = invalidNameref ? invalidSpelling
                                    : activeBinding.Reference.Kind != VariableReferenceKind.Name
                                        ? activeBinding.Reference.ToValue(Memory) : ShellValue.Empty;
                                await ReportInvalidAssignmentIdentifierAsync(command, subject, declarationScope).ConfigureAwait(false);
                            }
                            else
                                await WriteInvalidIdentifierDiagnosticAsync(command, ShellValue.Empty, _builtinDiagnostics,
                                    ClosedStderrHandling.AttemptWrite).ConfigureAwait(false);
                            if (arrayAttributeAssignment)
                                await ApplyNamedAttributesAsync(sourceName, assignmentPrefix).ConfigureAwait(false);
                            continue;
                        }
                        var activeName = activeBinding.Name;
                        if (writeVariables.AssociativeArrays.ContainsKey(activeName))
                        {
                            // Keep the active binding's attributes. Append uses its element zero.
                            IReadOnlyList<ShellValue> prior = operand.Operator == AssignmentOperator.Append
                                && writeVariables.TryGetExpansionValue(activeName, out var previous) ? [previous] : [];
                            _ = writeVariables.TryAssignResolvedArray(activeName, prior, ArrayKind.Indexed, initializeReadonly: true);
                        }
                        activeIndex = new WordExpansion.ResolvedVariableReference.Indexed(activeName, default);
                        declarationWrite = WordExpansion.DeclarationWrite.ActiveGlobalIndexed;
                    }
                    else if (mixedIndexedInitializer is { } mixed)
                    {
                        // A direct write with a prefix sees the pre-command value for append.
                        var owner = sourceName == mixed.Name && bindings is { } prefixes
                            ? prefixes.SelectCallerOwner(sourceName) : mixed.Owner;
                        var promotion = bindings == null ? ScalarArrayPromotion.DiscardValue : ScalarArrayPromotion.RetainValue;
                        if (owner.TryDeclareResolvedArray(mixed.Name, ArrayKind.Indexed, promotion))
                        {
                            writeVariables = owner;
                            writeReference = mixed.Reference;
                        }
                    }
                    else if (!local && reference.Kind == VariableReferenceKind.Name
                        && options.NamerefChange == DeclarationAttributeChange.Clear
                        && targetVars.TryGetNameref(name, out _))
                    {
                        var resolved = global
                            ? TryResolveGlobalReferent(name, out var binding)
                            : targetVars.TryResolveBinding(name, selectOwner: null, out binding);
                        if (!resolved)
                        {
                            await DiagnoseAsync(name, "invalid name reference").ConfigureAwait(false);
                            continue;
                        }
                        writeReference = binding.Reference;
                        writeVariables = writeReference.Kind == VariableReferenceKind.Name ? binding.Owner : commandVars;
                    }
                    else if (!arrayAttributeAssignment && options.Builtin == BuiltinKind.Export
                        && options.ExportChange == DeclarationAttributeChange.Clear && (prefixNames?.Contains(name) == true) && !(bindings?.SavedVariables ?? declarationScope.Variables).TryGetNameref(name, out _))
                    {
                        // Explicit export -n writes use the persistent value, including append, but keep its attributes.
                        writeVariables = (bindings?.SavedVariables ?? declarationScope.Variables);
                    }
                    if (writeReference.Kind == VariableReferenceKind.Name && options.NamerefChange != DeclarationAttributeChange.Set)
                    {
                        var failure = writeVariables.GetNamerefAssignmentFailure(sourceName, writeReference.Name, value, Memory);
                        if (failure != NamerefAssignmentFailure.None)
                        {
                            // Declarations recover and visit later operands; indirect unset targets remain unchanged.
                            if (failure == NamerefAssignmentFailure.InvalidTarget)
                            {
                                if (ordinaryAssignment && arrayKind == ArrayAssignmentKind.Auto
                                    && !writeVariables.IsReadonlyBinding(sourceName))
                                    _ = writeVariables.TryUnsetSelected(
                                        new VariableUnsetTarget(sourceName, RequiresSelector: false, BindingName.Empty), UnsetFlags.None);
                                await DiagnoseQuotedAsync(value, "not a valid identifier").ConfigureAwait(false);
                            }
                            if (options.Builtin is BuiltinKind.Export or BuiltinKind.Readonly)
                            {
                                // Attribute-setting also diagnoses the unresolved name; export -n only fails.
                                RecordOperandFailure();
                                if (options.ExportChange != DeclarationAttributeChange.Clear)
                                    await DiagnoseQuotedAsync(ShellValue.Empty, "not a valid identifier").ConfigureAwait(false);
                            }
                            continue;
                        }
                    }
                    if (ordinaryElement is { } elementDeclaration)
                    {
                        if (!await PrepareReferencedElementDeclarationAsync(elementDeclaration, arrayKind, hasInitializer: true).ConfigureAwait(false))
                            continue;
                        SetAttributes(elementDeclaration.Name, elementDeclaration.Owner, assignmentExport);
                        writeReference = elementDeclaration.Reference;
                        // An element write can reach an existing binding saved under a temporary prefix.
                        writeVariables = prefixedOrdinaryElement && arrayKind == ArrayAssignmentKind.Auto && bindings is { } elementPrefix
                            && elementPrefix.SavedVariables.HasBindingOrAttributes(elementDeclaration.Name)
                            ? elementPrefix.SavedVariables : elementDeclaration.Owner;
                        attributesPrepared = true;
                    }
                    // Element assignments can reach the binding saved under a command prefix.
                    else if (reference.Kind != VariableReferenceKind.Name && bindings?.Contains(writeReference.Name) == true
                        && !commandVars.TryGetNameref(writeReference.Name, out _))
                        writeVariables = bindings.SavedVariables;
                    else if (writesNamedElement && namedAssignmentBinding is { } elementBinding
                        && bindings?.Contains(elementBinding.Name) == true)
                    {
                        writeReference = elementBinding.Reference;
                        writeVariables = bindings.SavedVariables;
                    }
                    var writeScope = global ? declarationScope : executionScope;
                    var selectorOwner = ordinaryElement?.Owner ?? writeVariables;
                    if (!local && !attributesPrepared && reference.Kind != VariableReferenceKind.Name
                        && !clearsArrayAttribute && bindings?.Contains(writeReference.Name) != true
                        && PreparesIntegerDeclaration(selectorOwner, writeReference.Name))
                    {
                        var selected = new VariableBinding(writeReference, selectorOwner);
                        if (!await PrepareReferencedElementDeclarationAsync(selected, arrayKind, hasInitializer: true).ConfigureAwait(false))
                            continue;
                        SetAttributes(selected.Name, selected.Owner, assignmentExport);
                        attributesPrepared = true;
                    }
                    else if (ordinaryElement == null && reference.Kind != VariableReferenceKind.Name && options.Readonly)
                    {
                        // Element declarations create the array and set attributes before selecting its slot.
                        var attributeName = targetVars.ResolveNamerefName(name);
                        var kind = targetVars.AssociativeArrays.ContainsKey(attributeName) ? ArrayKind.Associative : ArrayKind.Indexed;
                        if (!targetVars.TryDeclareArray(attributeName, kind, ScalarArrayPromotion.RetainValue))
                        {
                            await DiagnoseAsync(name, "invalid name reference").ConfigureAwait(false);
                            continue;
                        }
                        SetAttributes(attributeName, targetVars, assignmentExport);
                        attributesPrepared = true;
                    }
                    var writeTarget = activeIndex ?? await AwaitWordExpansionAsync(WordExpansion.ResolveDeclarationReferenceAsync(
                        writeReference, ordinaryElement == null ? writeScope : GetDeclarationElementScope(), selectorOwner,
                        reference.Kind != VariableReferenceKind.Name || writesNamedElement || ordinaryElement != null ? commandVars : writeVariables,
                        projectedDiagnosticName))
                        .ConfigureAwait(false);
                    if (writeTarget != null && !ReferenceEquals(selectorOwner, writeVariables))
                    {
                        // A scalar prefix can select an indexed element for a saved associative binding.
                        writeTarget = writeTarget is WordExpansion.ResolvedVariableReference.Indexed indexed
                            && writeVariables.AssociativeArrays.ContainsKey(indexed.Name)
                            ? indexed with { BindingOwner = writeVariables, ReplaceAssociative = true }
                            : writeTarget with { BindingOwner = writeVariables };
                    }
                    var assigned = !HasPendingExpansionError && writeTarget != null
                        && await TryAssignDeclarationValueAsync(writeTarget, writeReference,
                            writeScope, writeVariables, value, operand.Operator,
                            declarationWrite, ordinaryElement?.Name ?? (!projectedDiagnosticName.IsEmpty ? projectedDiagnosticName
                                : local && reference.Kind != VariableReferenceKind.Name ? sourceName : declarationName),
                            applyAssignmentAttributes: !attributesPrepared, writesNamedElement).ConfigureAwait(false);
                    if (completesLocalNamerefArray)
                    {
                        targetVars.UpdateBindingAttributes(name, BindingAttributes.ArrayNameref, BindingAttributes.None);
                        functionContext?.Locals.Publish(name, targetVars);
                    }
                    if (!assigned || writeTarget == null)
                    {
                        RecordOperandFailure();
                        if (HasPendingExpansionError) break;
                        if (arrayAttributeAssignment)
                            await ApplyNamedAttributesAsync(sourceName, assignmentPrefix).ConfigureAwait(false);
                        else if (writesNamedElement)
                            await ApplyAttributesAsync(name, targetVars, global, local, assignmentExport).ConfigureAwait(false);
                        continue;
                    }
                    wroteUnmarkedPrefix = retainUnmarkedPrefix && writeTarget.Name == sourceName
                        && ReferenceEquals(writeVariables, commandVars);
                    if (!setsNamedAttribute && arrayKind == ArrayAssignmentKind.Auto
                        && options.NamerefChange == DeclarationAttributeChange.Unchanged
                        && selectedUnsetNameref is { } unset
                        && writeTarget is WordExpansion.ResolvedVariableReference.Scalar
                        && writeTarget.Name == unset.Name && ReferenceEquals(writeVariables, unset.Owner))
                        initializedNameref = unset;
                }
                else if (inferElementArray)
                {
                    // The selector declares the binding's kind and leaves the index unevaluated.
                    if (!detachElementNameref)
                    {
                        if (targetVars.TryGetNameref(name, out _))
                            targetVars.RecreateDeclarationArray(name, ArrayKind.Indexed);
                        else if (!targetVars.AssociativeArrays.ContainsKey(name)
                            && !targetVars.TryDeclareResolvedArray(name, ArrayKind.Indexed, ScalarArrayPromotion.RetainValue))
                        {
                            RecordOperandFailure();
                            continue;
                        }
                    }
                }
                else if (!local && !(global && !element && !name.IsIdentifier && targetVars.HasBinding(name)))
                {
                    var selected = resolvedName.IsEmpty ? name : resolvedName;
                    if (options.Builtin == BuiltinKind.Export && options.ExportChange == DeclarationAttributeChange.Clear)
                    {
                        targetVars.RefreshBashCommandBinding(selected);
                        targetVars.RefreshListingScalar(selected);
                    }
                    else if (!targetVars.TryDeclareName(selected))
                    {
                        RecordOperandFailure();
                        continue;
                    }
                }
            }

            // Nonlocal +n writes through the referent before detaching the reference.
            if (!keepLocalNameref && options.NamerefChange == DeclarationAttributeChange.Clear
                && targetVars.TryGetNameref(name, out var formerTarget))
            {
                if (!targetVars.TryRemoveNamerefAttribute(name))
                {
                    await DiagnoseReadonlyAsync(declarationName).ConfigureAwait(false);
                    continue;
                }
                if (formerTarget.IsEmpty || local) targetVars.TryDeclareName(name);
                else
                {
                    using var diagnostics = targetVars.PreserveGetoptsDiagnostics(name);
                    targetVars.TrySetScalar(name, formerTarget);
                }
            }
            if (local && options.Nameref && operand.Value == null && prefixNames?.Contains(name) == true)
                continue; // A valueless -n on a prefix does not create a function local.
            if (selfNameref && namerefReference is { } assignedReference && assignedReference.Name == name)
                await ReportCircularNameReferenceAsync(name, declarationScope).ConfigureAwait(false);
            var attributeBinding = referentAttributes ?? (attributesPrepared ? ordinaryElement : null)
                ?? (local && !options.Nameref && targetVars.TryResolveBinding(name, null, out var localBinding)
                    ? localBinding : new VariableBinding(VariableReference.ForName(name), targetVars));
            if (initializedNameref is { } initialized)
            {
                // The first write binds this slot. Resolving its new target here would move the declaration's flags.
                SetAttributes(initialized.Name, initialized.Owner, assignmentExport);
                if (local)
                    declarationScope.Context.FunctionContext?.Locals.Publish(initialized.Name, initialized.Owner);
            }
            else if (referentElement == null && !prefixedOrdinaryElement
                && (global || reference.Kind == VariableReferenceKind.Name || bindings?.Contains(attributeBinding.Name) != true))
            {
                if (attributesPrepared)
                    PublishAttributes(attributeBinding.Name, attributeBinding.Owner, global, local, assignmentExport);
                else
                    await ApplyAttributesAsync(attributeBinding.Name, attributeBinding.Owner, global, local, assignmentExport).ConfigureAwait(false);
            }
            if (failedIntegerPromotion.HasValue)
                break;
            if (wroteUnmarkedPrefix && bindings != null)
            {
                // The assignment persists without carrying export from the command prefix.
                commandVars.SetExported(sourceName, bindings.SavedVariables.IsExported(sourceName));
                bindings.RetainBinding(sourceName, Memory, _cancellationToken);
            }
            else if (arrayAttributeAssignment)
                await ApplyNamedAttributesAsync(sourceName, assignmentPrefix).ConfigureAwait(false);
        }

        if (deferredPrefixPromotions is { Count: > 0 } && bindings != null)
            await PublishDeclarationPrefixesAsync(bindings, declarationPrefixOrder, deferredPrefixPromotions).ConfigureAwait(false);
        if (failedIntegerPromotion is { } failedPromotion)
            SetFatalExpansionError(failedPromotion);
        return FinalizeResult(EvaluationResult.FromExitCode(exitCode), false);

        async Task PublishDeclarationPrefixesAsync(Variables.CommandBindings commandBindings,
            IReadOnlyList<BindingName>? prefixOrder, IReadOnlyDictionary<BindingName, DeclarationPrefixPromotion> deferredPromotions)
        {
            using var promotionMemory = new MemoryCapacity(Memory.Budget, 0);
            var promotions = new List<(BindingName Name, ShellValue Value, BindingAttributes Attributes)>();
            if (prefixOrder is { Count: > 1 })
                CaptureInVariableBucketOrder(prefixOrder);
            else
                foreach (var name in commandBindings.PrefixNames)
                    CapturePromotion(name);

            // The declaration has settled its operands. Selectors read the restored caller and earlier publications.
            commandBindings.Dispose();
            foreach (var (name, value, attributes) in promotions)
            {
                CheckCancellation();
                if (deferredPromotions.TryGetValue(name, out var promotion) && promotion == DeclarationPrefixPromotion.Nameref
                    && commandVars.IsUnsetNameref(name))
                {
                    commandVars.PublishNamerefPrefix(name, value, Memory);
                    commandVars.UpdateBindingAttributes(name, attributes, BindingAttributes.None);
                    continue;
                }
                if (!commandVars.TryResolveBinding(name, selectOwner: null, out var binding)
                    || binding.IsUnsetNameref || binding.TryGetInvalidNameref(out _))
                    continue;
                var publicationScope = executionScope with { Variables = binding.Owner };
                if (binding.Reference.Kind == VariableReferenceKind.Name)
                {
                    var assignmentAttributes = binding.Owner.GetAssignmentAttributes(binding.Name);
                    if (promotion == DeclarationPrefixPromotion.Integer && (assignmentAttributes & BindingAttributes.Integer) != 0)
                    {
                        await PublishIntegerAsync(binding, value, publicationScope, target: null).ConfigureAwait(false);
                    }
                    else
                    {
                        var prepared = await WordExpansion.PrepareAssignmentValueAsync(value, previous: null,
                            assignmentAttributes, publicationScope, ShellValue.Empty).ConfigureAwait(false);
                        if (prepared is not { } assigned)
                            continue;
                        binding.Owner.SetResolvedValuePreservingArray(binding.Name, assigned, Memory);
                    }
                }
                else
                {
                    var target = await WordExpansion.ResolveDeclarationReferenceAsync(binding.Reference,
                        executionScope, binding.Owner, binding.Owner).ConfigureAwait(false);
                    if (target == null)
                        continue;
                    var published = binding.Owner.IsIntegerBinding(binding.Name)
                        ? await PublishIntegerAsync(binding, value, publicationScope, target).ConfigureAwait(false)
                        : target.TryPublishValue(publicationScope, binding.Name, value, WordExpansion.DeclarationWrite.PromotedPrefix);
                    if (!published)
                        continue;
                }
                binding.Owner.UpdateBindingAttributes(binding.Name, attributes, BindingAttributes.None);
            }

            async ValueTask<bool> PublishIntegerAsync(VariableBinding binding, ShellValue value, ScopedEvaluation publicationScope,
                WordExpansion.ResolvedVariableReference? target)
            {
                var failedOperand = _state.TryConsumeExpansionError(out var status, out var kind);
                var fatalOperand = _state.FatalExpansion;
                if (failedOperand)
                    _state.FatalExpansion = null;
                try
                {
                    var converted = await WordExpansion.EvaluateIntegerAssignmentAsync(value, addend: null,
                        publicationScope, ShellValue.Empty,
                        WordExpansion.ArithmeticFailureMode.Promotion).ConfigureAwait(false);
                    // An arithmetic diagnostic keeps the staged spelling. A failed selector stops the write.
                    if (HasPendingExpansionError)
                        return false;
                    var published = converted ?? value;
                    if (target != null)
                        return target.TryPublishValue(publicationScope, binding.Name, published, WordExpansion.DeclarationWrite.PromotedPrefix);
                    binding.Owner.SetResolvedValuePreservingArray(binding.Name, published, Memory);
                    return true;
                }
                finally
                {
                    // A completed operand publishes during unwind. The failed operand still selects the result.
                    if (failedOperand)
                    {
                        _state.FatalExpansion = fatalOperand;
                        _state.SetExpansionError(status, kind);
                    }
                }
            }

            void CaptureInVariableBucketOrder(IReadOnlyList<BindingName> insertionOrder)
            {
                using var orderMemory = new MemoryCapacity(Memory.Budget, 0);
                var count = insertionOrder.Count;
                orderMemory.Grow(checked(MemoryCapacity.ArrayBackingBytes<BindingName>(count)
                    + MemoryCapacity.ArrayBackingBytes<ulong>(count)));
                var names = new BindingName[count];
                var keys = new ulong[count];
                for (var index = 0; index < count; index++)
                    names[index] = insertionOrder[index];

                // The variable table inserts at the head of a bucket and reverses each surviving chain when it grows.
                var bucketCount = 4;
                while (count > 2 * bucketCount)
                {
                    names.AsSpan(0, 2 * bucketCount).Reverse();
                    bucketCount = checked(4 * bucketCount);
                }
                for (var index = 0; index < count; index++)
                {
                    CheckCancellation();
                    var name = names[index];
                    if (name.NeedsValueEncoding)
                        orderMemory.Grow(checked(4L * name.ByteLength));
                    var hash = 2166136261u;
                    foreach (var value in name.ToValue().Bytes.Span)
                        hash = unchecked(hash * 16777619u ^ value);
                    var bucket = hash & (uint)(bucketCount - 1);
                    var chainOrder = (uint)(count - index - 1);
                    keys[index] = ((ulong)bucket << 32) | chainOrder;
                }
                Array.Sort(keys, names);
                foreach (var name in names)
                    CapturePromotion(name);
            }

            void CapturePromotion(BindingName name)
            {
                if ((!deferredPromotions.ContainsKey(name) && !commandBindings.RetainsBinding(name))
                    || !commandBindings.Contains(name) || !commandVars.Scalars.TryGetValue(name, out var value))
                    return;
                promotionMemory.Grow(global::Lokad.Bash.Evaluation.Variables.EstimateValueBytes(value));
                promotionMemory.PrepareListCapacity(promotions, 1);
                promotions.Add((name, value, GetPromotionAttributes(commandVars, name)));
            }
        }

        async Task<VariableReference?> SelectLocalArrayNamerefDeclarationAsync(VariableReference reference, PreparedDeclarationOperand operand,
            VariableBinding binding, Variables.ArrayMetadata array, FunctionContext function)
        {
            var source = reference.Name;
            var alias = source != binding.Name;
            var clears = options.NamerefChange == DeclarationAttributeChange.Clear;
            var subscripted = reference.Kind != VariableReferenceKind.Name;
            var indexed = array.Kind == ArrayKind.Indexed;
            var requested = options.ArrayKind;
            var requestedKind = requested == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed;
            var spelling = indexed ? WordExpansion.GetIndexedArrayNamerefSpelling(array.MaxIndex) : ShellValue.Empty;
            if (indexed && (!alias || !clears) && !spelling.IsEmpty
                && VariableReference.TryParseNamerefTarget(spelling, Memory, out var projected))
            {
                var name = WordExpansion.GetArrayNamerefProjectionName(projected, spelling, Memory);
                if (name == source)
                    return reference;
                if (operand.InitializerSatisfiesDeclaration)
                {
                    if (clears)
                        return reference;
                    // Preparation already wrote the marked cells. Late declaration follows
                    // only namerefs declared by this invocation, stopping at a caller's ref.
                    if (commandVars.HasNamerefAttribute(name))
                    {
                        if (!commandVars.TryResolveBinding(name, selectOwner: null, BindingResolution.Referent,
                                function.Locals, out var target)
                            || !WordExpansion.TryFollowArrayNamerefProjections(ref target, executionScope,
                                BindingResolution.Referent, WordExpansion.MissingProjectedLiteral.Unassigned,
                                selectOwner: null, function.Locals)
                            || target.Reference.Kind == VariableReferenceKind.Name && target.Owner.HasNamerefAttribute(target.Name))
                        {
                            await ApplyAttributesAsync(source, commandVars, global: false, local: true, options.ExportChange)
                                .ConfigureAwait(false);
                            return null;
                        }
                        name = WordExpansion.GetArrayNamerefProjectionName(target.Reference, target.Reference.ToValue(Memory), Memory);
                    }
                    if (name == source)
                        return null;
                    var declaration = new VariableOperand(VariableOperandKind.Name, VariableReference.ForName(name), ShellValue.Empty);
                    var declarationResult = function.Locals.TryDeclare(declarationScope.Variables, commandVars, declaration, prefixNames,
                            requested, isNameref: false, inheritLocals, caseChange: default, elementAttributes: default,
                            Memory, function.Enclosing);
                    if (declarationResult == LocalDeclarationResult.Declared)
                        await ApplyAttributesAsync(name, commandVars, global: false, local: true, options.ExportChange)
                            .ConfigureAwait(false);
                    else if (declarationResult == LocalDeclarationResult.Readonly)
                        await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                    else
                        await DiagnoseAsync(source, ArrayConversionMessage(requestedKind)).ConfigureAwait(false);
                    return null;
                }
                if (operand.Value.HasValue && (commandVars.IsReadonly(name)
                    || clears && !subscripted && commandVars.IsReadonlyBinding(source)))
                {
                    await DiagnoseReadonlyAsync(source).ConfigureAwait(false);
                    return null;
                }
                if (requested != ArrayAssignmentKind.Auto && HasConflictingArrayKind(commandVars, name, requestedKind))
                {
                    await DiagnoseAsync(source, ArrayConversionMessage(requestedKind)).ConfigureAwait(false);
                    return null;
                }
                if (!await TryApplyNamerefChangeAsync().ConfigureAwait(false))
                    return null;
                return subscripted ? VariableReference.ForElement(name, reference.Subscript) : VariableReference.ForName(name);
            }
            if (operand.InitializerSatisfiesDeclaration || operand.Value == null
                && (clears || options.ReadonlyChange == DeclarationAttributeChange.Clear))
                return reference;

            if (alias && requested == ArrayAssignmentKind.Auto && clears)
                return reference;
            var preparesAliasArray = alias && (requested != ArrayAssignmentKind.Auto || subscripted);
            if (preparesAliasArray)
            {
                // The authored scalar alias becomes a separate marked array.
                indexed = requested != ArrayAssignmentKind.Associative;
                spelling = indexed ? WordExpansion.IndexedArrayNamerefSpelling : ShellValue.Empty;
                function.Locals.PrepareNamerefArray(commandVars, source, indexed ? ArrayKind.Indexed : ArrayKind.Associative, initialized: true,
                    retainNameref: true, attributes: default, Memory);
            }
            if (operand.Value is not { } value)
            {
                if (!alias)
                    return reference;
                await ApplyAttributesAsync(source, commandVars, global: false, local: true, options.ExportChange)
                    .ConfigureAwait(false);
                return null;
            }
            if (!clears && !VariableReference.TryParseNamerefTarget(value, Memory, out _))
            {
                await DiagnoseQuotedAsync(value, "invalid variable name for name reference").ConfigureAwait(false);
                return null;
            }
            if (commandVars.IsReadonlyBinding(source))
            {
                await DiagnoseReadonlyAsync(source).ConfigureAwait(false);
                return null;
            }
            if (conflictingArrayKinds || requested != ArrayAssignmentKind.Auto
                && indexed != (requested == ArrayAssignmentKind.Indexed))
            {
                var conflictingKind = conflictingArrayKinds
                    ? indexed ? ArrayKind.Associative : ArrayKind.Indexed
                    : requestedKind;
                await DiagnoseAsync(source, ArrayConversionMessage(conflictingKind)).ConfigureAwait(false);
                return null;
            }
            if (!await TryApplyNamerefChangeAsync().ConfigureAwait(false))
                return null;

            if (alias && !preparesAliasArray)
            {
                var target = operand.Operator == AssignmentOperator.Append && commandVars.TryGetNameref(source, out var previous)
                    ? WordExpansion.AppendAssignmentValue(previous, value, executionScope) : value;
                if (!commandVars.TrySetNameref(source, target, Memory))
                    RecordOperandFailure();
                await ApplyAttributesAsync(source, commandVars, global: false, local: true, options.ExportChange)
                    .ConfigureAwait(false);
                return null;
            }
            if (!indexed && !subscripted)
            {
                var target = new WordExpansion.ResolvedVariableReference.Associative(source, AssociativeArrayKey.Zero)
                    { InitializesArrayNameref = true };
                if (await TryAssignDeclarationValueAsync(target, reference, executionScope, commandVars, value, operand.Operator,
                        WordExpansion.DeclarationWrite.Ordinary, source, applyAssignmentAttributes: true, writesNamedElement: false)
                        .ConfigureAwait(false))
                    await ApplyAttributesAsync(source, commandVars, global: false, local: true, options.ExportChange).ConfigureAwait(false);
                return null;
            }

            await ApplyAttributesAsync(source, commandVars, global: false, local: true, options.ExportChange).ConfigureAwait(false);
            IndexedArrayIndex position = default;
            if (subscripted)
            {
                var target = await AwaitWordExpansionAsync(WordExpansion.ResolveRejectedNamerefSelectorAsync(reference, executionScope))
                    .ConfigureAwait(false);
                if (target is not WordExpansion.ResolvedVariableReference.Indexed element)
                {
                    RecordOperandFailure();
                    return null;
                }
                position = element.Index;
            }
            if (!indexed || !spelling.IsEmpty)
            {
                if (subscripted)
                    RecordOperandFailure();
                await ReportQuotedDeclarationOperandAsync(indexed ? spelling : source.ToValue(), "not a valid identifier")
                    .ConfigureAwait(false);
                return null;
            }

            var owner = SelectGlobalOwner(source);
            if (!owner.TryAssignResolvedArray(source, [], ArrayKind.Indexed, initializeReadonly: false))
                await DiagnoseReadonlyAsync(source).ConfigureAwait(false);
            else
                await TryAssignDeclarationValueAsync(new WordExpansion.ResolvedVariableReference.Indexed(source, position),
                    reference, executionScope, owner, value, AssignmentOperator.Replace, WordExpansion.DeclarationWrite.Ordinary,
                    source, applyAssignmentAttributes: false, writesNamedElement: false).ConfigureAwait(false);
            return null;

            async ValueTask<bool> TryApplyNamerefChangeAsync()
            {
                if (RejectsArrayAttributeRemoval(commandVars, source))
                {
                    await DiagnoseAsync(source, ArrayRemovalError).ConfigureAwait(false);
                    return false;
                }
                if (subscripted && reference.Subscript.IsEmpty)
                {
                    await DiagnoseBadArraySubscriptAsync(operand.Name).ConfigureAwait(false);
                    return false;
                }
                if (clears && !subscripted)
                    commandVars.TryRemoveNamerefAttribute(source);
                return true;
            }
        }

        async Task<bool> TryHandleLocalElementDeclarationAsync(VariableReference reference, PreparedDeclarationOperand operand,
            FunctionContext function, bool setsNameref)
        {
            var name = reference.Name;
            var emptySelector = reference.Subscript.IsEmpty;
            var clearsNameref = options.NamerefChange == DeclarationAttributeChange.Clear;
            var existing = function.Locals.Declares(name);
            var hasReference = commandVars.TryGetNameref(name, out var previous);
            VariableBinding reached = default;
            var resolved = hasReference && commandVars.TryResolveBinding(name, selectOwner: null, out reached);
            var circular = hasReference && !resolved;
            if (circular && !setsNameref)
            {
                await ReportCircularNameReferenceAsync(name, declarationScope).ConfigureAwait(false);
                await ReportCircularNameReferenceAsync(name, declarationScope).ConfigureAwait(false);
                if (!existing)
                    return false;
                await PrepareNamerefArrayAsync(initialized: true).ConfigureAwait(false);
                return true;
            }
            if (!setsNameref && (!existing || operand.Value == null && (emptySelector || !resolved || !reached.IsUnsetNameref)))
                return false;
            var prepareTarget = setsNameref && (!existing || !hasReference && commandVars.GetArrayMetadata(name) == null);
            if (existing && resolved)
            {
                if (reached.Reference.Kind == VariableReferenceKind.Name)
                {
                    var missing = !reached.Owner.HasBindingOrAttributes(reached.Name);
                    // A missing target of a reference owned by this frame can become another local.
                    var localizesMissing = missing && commandVars.TryResolveBinding(name, selectOwner: null,
                        BindingResolution.LastNameref, out var last) && function.Locals.Declares(last.Name);
                    if (localizesMissing)
                        prepareTarget = emptySelector && (setsNameref || clearsNameref || conflictingArrayKinds);
                    else if (setsNameref || clearsNameref || missing || reached.IsUnsetNameref)
                    {
                        await PrepareNamerefArrayAsync(!previous.IsEmpty).ConfigureAwait(false);
                        return true;
                    }
                }
                else if (setsNameref && reached.Reference.Kind == VariableReferenceKind.Element)
                    prepareTarget = true;
            }

            if (!setsNameref && !prepareTarget)
                return false;
            var declaration = new VariableOperand(VariableOperandKind.Name, reference, ShellValue.Empty);
            var attributes = setsNameref || conflictingArrayKinds ? default : GetAttributeChanges(options.ExportChange);
            if (prepareTarget && function.Locals.TryDeclare(declarationScope.Variables, commandVars, declaration,
                    prefixNames, options.ArrayKind, isNameref: false, inheritLocals, caseChange: default,
                    attributes, Memory, function.Enclosing) != LocalDeclarationResult.Declared)
                await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
            else if (setsNameref)
                await DiagnoseAsync(name, NamerefArrayError).ConfigureAwait(false);
            else if (conflictingArrayKinds)
                await DiagnoseAsync(name, ArrayConversionMessage(ArrayKind.Indexed)).ConfigureAwait(false);
            else
                await DiagnoseBadArraySubscriptAsync(operand.Name).ConfigureAwait(false);
            return true;

            async Task PrepareNamerefArrayAsync(bool initialized)
            {
                var kind = options.ArrayKind == ArrayAssignmentKind.Associative ? ArrayKind.Associative : ArrayKind.Indexed;
                var readonlyBinding = commandVars.IsReadonlyBinding(name);
                var initializer = operand.Value.GetValueOrDefault();
                var invalidTarget = operand.Value.HasValue && !setsNameref && !clearsNameref
                    && !VariableReference.TryParseNamerefTarget(initializer, Memory, out _);
                var destroysArray = !setsNameref && (kind == ArrayKind.Indexed
                    ? options.IndexedChange == DeclarationAttributeChange.Clear
                    : options.AssociativeChange == DeclarationAttributeChange.Clear);
                var declaresKindOnly = operand.Value == null && !emptySelector && !setsNameref && !circular;
                var rejectsAttributeRemoval = declaresKindOnly && readonlyBinding
                    && (clearsNameref || options.ReadonlyChange == DeclarationAttributeChange.Clear);
                var applyAttributes = !setsNameref && !invalidTarget && !destroysArray && !conflictingArrayKinds
                    && (!readonlyBinding || declaresKindOnly && !rejectsAttributeRemoval);
                var reportsIndexedNamerefSpelling = kind == ArrayKind.Indexed
                    && (circular || (clearsNameref || reached.IsUnsetNameref)
                        && options.IndexedChange == DeclarationAttributeChange.Set);
                var retainsNameref = !declaresKindOnly || !clearsNameref || !applyAttributes;
                function.Locals.PrepareNamerefArray(commandVars, name, kind, initialized, retainsNameref,
                    applyAttributes ? GetAttributeChanges(options.ExportChange) : default, Memory);
                if (operand.Value == null)
                {
                    if (declaresKindOnly && destroysArray)
                        await DiagnoseAsync(name, ArrayRemovalError).ConfigureAwait(false);
                    else if (declaresKindOnly && conflictingArrayKinds)
                        await DiagnoseAsync(name, ArrayConversionMessage(kind)).ConfigureAwait(false);
                    else if (rejectsAttributeRemoval)
                        await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                    return;
                }
                if (setsNameref)
                    await DiagnoseAsync(name, NamerefArrayError).ConfigureAwait(false);
                else if (invalidTarget)
                    await DiagnoseQuotedAsync(initializer, "invalid variable name for name reference").ConfigureAwait(false);
                else if (readonlyBinding)
                    await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                else if (destroysArray)
                    await DiagnoseAsync(name, ArrayRemovalError).ConfigureAwait(false);
                else if (conflictingArrayKinds)
                    await DiagnoseAsync(name, ArrayConversionMessage(ArrayKind.Indexed)).ConfigureAwait(false);
                else if (emptySelector)
                    await DiagnoseBadArraySubscriptAsync(operand.Name).ConfigureAwait(false);
                else
                {
                    RecordOperandFailure();
                    var target = await AwaitWordExpansionAsync(WordExpansion.ResolveRejectedNamerefSelectorAsync(reference, executionScope))
                        .ConfigureAwait(false);
                    if (target != null && !HasPendingExpansionError)
                    {
                        var subject = reportsIndexedNamerefSpelling
                            ? WordExpansion.IndexedArrayNamerefSpelling : operand.Name;
                        await DiagnoseQuotedAsync(subject, "not a valid identifier").ConfigureAwait(false);
                    }
                }
            }
        }

        async Task RejectEmptyElementInitializerAsync(VariableReference reference, PreparedDeclarationOperand operand, bool setsNameref)
        {
            var name = reference.Name;
            var variables = options.Global ? SelectGlobalOwner(name) : commandVars;
            var indexed = variables.IndexedArrays.ContainsKey(name);
            var associative = variables.AssociativeArrays.ContainsKey(name);
            var hasReference = variables.TryGetNameref(name, out var referenceValue);
            if (variables.IsReadonlyBinding(name))
            {
                if (hasReference && !setsNameref)
                    await RejectReadonlyElementNamerefAsync(name, variables).ConfigureAwait(false);
                else
                    await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                return;
            }
            if (setsNameref && (indexed || associative))
            {
                await DiagnoseAsync(name, NamerefArrayError).ConfigureAwait(false);
                return;
            }
            var kind = options.ArrayKind == ArrayAssignmentKind.Associative
                || options.ArrayKind == ArrayAssignmentKind.Auto && associative
                ? ArrayKind.Associative : ArrayKind.Indexed;
            // An absent binding starts initialized. A declared-but-unset binding retains its state.
            if (!variables.HasBinding(name) || hasReference && !referenceValue.IsEmpty)
            {
                IReadOnlyList<ShellValue> initial = !setsNameref || referenceValue.IsEmpty ? []
                    : kind == ArrayKind.Indexed ? [referenceValue] : [ShellValue.FromText("0"), referenceValue];
                _ = variables.TryAssignResolvedArray(name, initial, kind, initializeReadonly: true);
            }
            else if (!variables.TryDeclareResolvedArray(name, kind, ScalarArrayPromotion.RetainValue))
            {
                await DiagnoseAsync(name, ArrayConversionMessage(kind)).ConfigureAwait(false);
                return;
            }
            if (hasReference && !setsNameref)
                await ReportElementNamerefRemovalAsync(name).ConfigureAwait(false);
            if (conflictingArrayKinds)
            {
                await DiagnoseAsync(name, ArrayConversionMessage(ArrayKind.Indexed)).ConfigureAwait(false);
                return;
            }
            if (setsNameref)
            {
                variables.SetIntegerBinding(name, false);
                variables.SetCaseAttributes(name, new(BindingAttributes.None, BindingAttributes.Case));
            }
            await ApplyAttributesAsync(name, variables, options.Global, local: false, options.ExportChange).ConfigureAwait(false);
            await DiagnoseBadArraySubscriptAsync(operand.Name).ConfigureAwait(false);
        }

        Task DiagnoseBadArraySubscriptAsync(ShellValue spelling)
        {
            RecordOperandFailure();
            return ReportBuiltinDiagnosticAsync([spelling], [ShellValue.FromText("bad array subscript")], declarationScope.Context);
        }

        async Task<bool> TryRejectEmptyElementAfterNamerefClearAsync(BindingName source, PreparedDeclarationOperand operand)
        {
            if (!TryResolve(BindingResolution.Referent, out var target))
                return false;

            var kind = options.ArrayKind == ArrayAssignmentKind.Associative
                || options.ArrayKind == ArrayAssignmentKind.Auto && target.Owner.AssociativeArrays.ContainsKey(target.Name)
                ? ArrayKind.Associative : ArrayKind.Indexed;
            var missingReferent = false;
            if (target.IsUnsetNameref)
            {
                // An unset chain recreates the operand's binding rather than the terminal alias.
                var owner = options.Global ? SelectGlobalOwner(source) : commandVars;
                owner.RecreateDeclarationArray(source, kind, initialize: true);
                target = new VariableBinding(VariableReference.ForName(source), owner);
            }
            else
            {
                if (!TryResolve(BindingResolution.LastNameref, out var holder))
                    return false;
                if (holder.Owner.IsReadonlyBinding(holder.Name)
                    || target.Reference.Kind == VariableReferenceKind.Name && target.Owner.IsReadonlyBinding(target.Name))
                {
                    await DiagnoseReadonlyAsync(source).ConfigureAwait(false);
                    return true;
                }
                if (target.Reference.Kind != VariableReferenceKind.Name)
                {
                    await DiagnoseComposedElementAsync(target.Reference, source, operand).ConfigureAwait(false);
                    return true;
                }
                if (options.AssociativeChange == DeclarationAttributeChange.Clear && target.Owner.AssociativeArrays.ContainsKey(target.Name))
                {
                    await DiagnoseAsync(source, ArrayRemovalError).ConfigureAwait(false);
                    return true;
                }
                if (!target.Owner.HasBinding(target.Name))
                {
                    if (holder.Owner.TryGetNameref(holder.Name, out var formerTarget))
                    {
                        if (!holder.Owner.TryRemoveNamerefAttribute(holder.Name))
                        {
                            await DiagnoseReadonlyAsync(source).ConfigureAwait(false);
                            return true;
                        }
                        holder.Owner.TrySetScalar(holder.Name, formerTarget);
                        missingReferent = true;
                    }
                    _ = target.Owner.TryAssignResolvedArray(target.Name, [], kind, initializeReadonly: false);
                }
                else if (!target.Owner.TryDeclareResolvedArray(target.Name, kind, ScalarArrayPromotion.RetainValue))
                {
                    await DiagnoseAsync(source, ArrayConversionMessage(kind)).ConfigureAwait(false);
                    return true;
                }
            }

            await ApplyAttributesAsync(target.Name, target.Owner, options.Global, local: false, options.ExportChange)
                .ConfigureAwait(false);
            RecordOperandFailure();
            var message = ShellValue.FromText("bad array subscript");
            if (missingReferent)
                await ReportBuiltinDiagnosticAsync([GetDiagnosticName(target.Name),
                    ShellValue.FromBytes(operand.Name.Bytes[source.ByteLength..])], [message],
                    declarationScope.Context).ConfigureAwait(false);
            else
                await ReportBuiltinDiagnosticAsync([operand.Name], [message], declarationScope.Context).ConfigureAwait(false);
            return true;

            bool TryResolve(BindingResolution resolution, out VariableBinding binding) => options.Global
                ? declarationScope.Context.TryResolveGlobalBinding(source, declarationScope.Variables,
                    commandVars, prefixNames, globalBindings, resolution, out binding)
                : commandVars.TryResolveBinding(source, selectOwner: null, resolution, out binding);
        }

        async Task RejectReadonlyElementNamerefAsync(BindingName name, Variables variables)
        {
            variables.DetachNamerefToUnassigned(name);
            await ReportElementNamerefRemovalAsync(name).ConfigureAwait(false);
            await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
        }

        Task ReportElementNamerefRemovalAsync(BindingName name) => ReportBuiltinDiagnosticAsync([ShellValue.FromText("warning")],
            [GetDiagnosticName(name), ShellValue.FromText(": removing nameref attribute")], declarationScope.Context);

        Variables SelectGlobalOwner(BindingName name) =>
            declarationScope.Context.GetGlobalBindingOwner(name, declarationScope.Variables, globalBindings);

        bool TryResolveGlobalReferent(BindingName name, out VariableBinding binding) =>
            declarationScope.Context.TryResolveGlobalBinding(name, declarationScope.Variables,
                declarationScope.Variables, prefixes: null, globalBindings, BindingResolution.Referent, out binding);

        bool TrySelectExpandedInitializer(BindingName name, VariableReference reference, Variables variables, ArrayAssignmentKind arrayKind,
            VariableBinding? declaredArray, out VariableBinding binding, out ArrayKind kind)
        {
            kind = default;
            binding = default;
            if (arrayKind == ArrayAssignmentKind.Auto
                && (reference.Kind != VariableReferenceKind.Name || options.Builtin is BuiltinKind.Export or BuiltinKind.Readonly))
                return false;
            if (declaredArray is { } selected)
                binding = selected;
            else if (!variables.TryResolveBinding(name, selectOwner: null, out binding)
                || arrayKind == ArrayAssignmentKind.Auto && binding.Reference.Kind != VariableReferenceKind.Name)
                return false;
            if (binding.Owner.AssociativeArrays.ContainsKey(binding.Name))
            {
                kind = ArrayKind.Associative;
                return true;
            }
            kind = ArrayKind.Indexed;
            return binding.Owner.IndexedArrays.ContainsKey(binding.Name);
        }

        bool TrySaveLocalOptions(ShellValue operand)
        {
            if (localBuiltinFrame == null || !operand.Bytes.Span.SequenceEqual("-"u8))
                return false;
            localBuiltinFrame.SaveOptions(_state.EnabledOptions);
            return true;
        }

        async Task<bool> PrepareReferencedElementDeclarationAsync(
            VariableBinding element, ArrayAssignmentKind arrayKind, bool hasInitializer)
        {
            var owner = element.Owner;
            var name = element.Name;
            var clearsIndexed = arrayKind == ArrayAssignmentKind.Auto && options.IndexedChange == DeclarationAttributeChange.Clear;
            var kind = arrayKind == ArrayAssignmentKind.Associative
                || arrayKind == ArrayAssignmentKind.Auto && owner.AssociativeArrays.ContainsKey(name)
                ? ArrayKind.Associative : ArrayKind.Indexed;
            if (owner.TryGetNameref(name, out _))
            {
                await ReportCommandDiagnosticAsync([ShellValue.FromText("warning")],
                    [GetDiagnosticName(name), ShellValue.FromText(": removing nameref attribute")], declarationScope).ConfigureAwait(false);
                if (!owner.TryRemoveNamerefAttribute(name))
                {
                    await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                    return false;
                }
                if (clearsIndexed && !owner.TrySetResolvedScalar(name, ShellValue.Empty, Memory))
                {
                    await DiagnoseReadonlyAsync(name).ConfigureAwait(false);
                    return false;
                }
            }
            else if (clearsIndexed)
                owner.PrepareIndexedAttributeRemoval(name, hasInitializer);
            if (RejectsArrayAttributeRemoval(owner, name))
            {
                await DiagnoseAsync(name, ArrayRemovalError).ConfigureAwait(false);
                return false;
            }
            if (!clearsIndexed)
            {
                var declared = !hasInitializer || owner.HasBinding(name)
                    ? owner.TryDeclareResolvedArray(name, kind, ScalarArrayPromotion.RetainValue)
                    : owner.TryAssignResolvedArray(name, [], kind, initializeReadonly: false);
                if (!declared)
                {
                    await DiagnoseAsync(name, ArrayConversionMessage(kind)).ConfigureAwait(false);
                    return false;
                }
            }
            return true;
        }

        bool RejectsArrayAttributeRemoval(Variables owner, BindingName name) =>
            options.IndexedChange == DeclarationAttributeChange.Clear && owner.IndexedArrays.ContainsKey(name)
            || options.AssociativeChange == DeclarationAttributeChange.Clear && owner.AssociativeArrays.ContainsKey(name);

        bool PreparesIntegerDeclaration(Variables owner, BindingName name) =>
            !setsNamedAttribute && options.NamerefChange == DeclarationAttributeChange.Unchanged
            && !name.IsEmpty
            && (options.IntegerChange == DeclarationAttributeChange.Set
                || options.IntegerChange == DeclarationAttributeChange.Unchanged && owner.IsIntegerBinding(name))
            && !owner.IsUnsetNameref(name);

        async Task<bool> AssignReferencedElementAsync(
            VariableReference reference, VariableBinding attributes, ShellValue value, AssignmentOperator operation,
            bool assignsGlobalElement, bool circularGlobal, DeclarationAttributeChange exportChange)
        {
            // Attributes select the declaration binding; element writes use the active caller array.
            if (!assignsGlobalElement && attributes.Owner.IsReadonly(attributes.Name))
            {
                await DiagnoseReadonlyAsync(attributes.Name).ConfigureAwait(false);
                return true; // Visit later operands, and still detach +n, without evaluating the selector.
            }
            SetAttributes(attributes.Name, attributes.Owner, exportChange);

            var selectionScope = GetDeclarationElementScope();
            var variables = bindings?.Contains(reference.Name) == true ? bindings.SavedVariables : declarationScope.Variables;
            if (prefixNames != null && variables.TryGetNameref(reference.Name, out _)
                && (prefixNames.Contains(reference.Name) || selectionScope.IsIndirectPrefixWrite(reference.Name, prefixNames)))
                variables = commandVars; // Indirect writes stay inside a prefix, including one hiding the nameref itself.
            VariableBinding? activeBinding = null;
            var indexVariables = commandVars;
            if (assignsGlobalElement)
            {
                if (variables.TryResolveBinding(reference.Name, selectOwner: null, out var selected))
                    activeBinding = selected;
                else if (declarationScope.Context.TryResolveCircularBinding(reference.Name, variables, out var fallback))
                {
                    await ReportCircularNameReferenceAsync(reference.Name, declarationScope).ConfigureAwait(false);
                    // Indexed declarations also look up the binding for arithmetic selection.
                    if (!circularGlobal && !fallback.Owner.AssociativeArrays.ContainsKey(fallback.Name))
                        await ReportCircularNameReferenceAsync(reference.Name, declarationScope).ConfigureAwait(false);
                    variables = indexVariables = fallback.Owner;
                    activeBinding = fallback;
                }
            }
            var activeUnsetNameref = activeBinding is { IsUnsetNameref: true };
            // Prefixes affect selector arithmetic and negative-index bounds, not the stored value used by +=.
            var target = await WordExpansion.ResolveDeclarationReferenceAsync(
                reference, selectionScope, variables, indexVariables).ConfigureAwait(false);
            if (HasPendingExpansionError)
                return false;
            if (target is { Name.IsEmpty: true }
                && (activeUnsetNameref || activeBinding is { Reference.Kind: not VariableReferenceKind.Name }))
            {
                var invalidName = activeUnsetNameref ? ShellValue.Empty : activeBinding.GetValueOrDefault().Reference.ToValue(Memory);
                await DiagnoseQuotedAsync(invalidName, "not a valid identifier").ConfigureAwait(false);
                return true;
            }
            if (target == null)
                RecordOperandFailure();
            else if (!await TryAssignDeclarationValueAsync(target, reference, declarationScope, variables,
                value, operation, WordExpansion.DeclarationWrite.Ordinary, reference.Name,
                applyAssignmentAttributes: !assignsGlobalElement, writesNamedElement: false).ConfigureAwait(false))
                RecordOperandFailure();
            return true;
        }

        ScopedEvaluation GetDeclarationElementScope() => prefixNames == null ? executionScope : executionScope with
        {
            ExpansionWriteTarget = (bindings is { } commandBindings
                ? ScopedEvaluation.ExpansionBindings.ForSavedPrefixes(commandBindings)
                : new ScopedEvaluation.ExpansionBindings(declarationScope.Variables, prefixNames)) with
            {
                DeclarationSelector = true
            }
        };

        ScopedEvaluation GetIntegerPromotionScope(ScopedEvaluation writeScope, Variables.CommandBindings commandBindings) => writeScope with
        {
            ExpansionWriteTarget = ScopedEvaluation.ExpansionBindings.ForSavedPrefixes(commandBindings) with
            {
                PreparingPrefixes = true
            }
        };

        ScopedEvaluation GetGlobalInitializerScope(ScopedEvaluation scope) =>
            bindings is { } commandBindings ? GetIntegerPromotionScope(scope, commandBindings)
            : prefixNames == null ? scope : scope with
            {
                ExpansionWriteTarget = new ScopedEvaluation.ExpansionBindings(declarationScope.Variables, prefixNames)
                {
                    PreparingPrefixes = true
                }
            };

        async Task<bool> TryAssignDeclarationValueAsync(
            WordExpansion.ResolvedVariableReference target, VariableReference reference, ScopedEvaluation writeScope, Variables destination,
            ShellValue value, AssignmentOperator operation, WordExpansion.DeclarationWrite declarationWrite, BindingName diagnosticName,
            bool applyAssignmentAttributes, bool writesNamedElement)
        {
            if (declarationWrite != WordExpansion.DeclarationWrite.ActiveGlobalIndexed && destination.IsReadonly(target.Name))
            {
                if (writesNamedElement)
                {
                    await ReportCommandDiagnosticAsync([GetDiagnosticName(target.Name)],
                        [ShellValue.FromText("readonly variable")], declarationScope).ConfigureAwait(false);
                    return false;
                }
                if (reference.Kind != VariableReferenceKind.Name)
                {
                    // A newly applied -r rejects the element write but leaves the declaration successful.
                    await ReportCommandDiagnosticAsync([GetDiagnosticName(diagnosticName)], [ShellValue.FromText("readonly variable")], declarationScope)
                        .ConfigureAwait(false);
                    return true;
                }
                await DiagnoseReadonlyAsync(diagnosticName).ConfigureAwait(false);
                return false;
            }
            var writesTemporary = ReferenceEquals(destination, commandVars) && bindings?.Contains(target.Name) == true;
            if (applyAssignmentAttributes)
            {
                if (!writesTemporary && declarationWrite == WordExpansion.DeclarationWrite.Ordinary
                    && PreparesIntegerDeclaration(destination, target.Name))
                {
                    if (target is WordExpansion.ResolvedVariableReference.Scalar)
                        destination.TryDeclareName(target.Name);
                    SetAttributes(target.Name, destination, options.ExportChange);
                    // The declaration may initialize its new readonly binding. Operand arithmetic still observes readonly.
                    if (options.Readonly)
                        declarationWrite = WordExpansion.DeclarationWrite.ReadonlyInitializer;
                }
                else
                {
                    const BindingAttributes valueAttributes = BindingAttributes.Integer | BindingAttributes.Case;
                    var (set, clear) = GetAttributeChanges(options.ExportChange);
                    destination.UpdateBindingAttributes(target.Name, set & valueAttributes, clear & valueAttributes);
                }
            }
            var valueScope = options.Global
                ? GetGlobalInitializerScope(executionScope)
                : bindings is { } commandBindings && target is WordExpansion.ResolvedVariableReference.Scalar
                && writesTemporary && mayDeferPrefixPromotion
                && destination.IsIntegerBinding(target.Name)
                ? GetIntegerPromotionScope(writeScope, commandBindings) : writeScope;
            var assigned = await target.AssignValueAsync(writeScope, destination, reference.Name, value, operation,
                ShellValue.FromText(commandName), declarationWrite, valueScope).ConfigureAwait(false) is not null;
            if (assigned)
            {
                if (target is WordExpansion.ResolvedVariableReference.Scalar
                    && options.Builtin is BuiltinKind.Declare or BuiltinKind.Local)
                    destination.PublishDynamicScalarDeclaration(target.Name, AllexportEnabled);
                if (target.Name == FieldSeparators.Name && reference.Name == target.Name
                    && options.Builtin is BuiltinKind.Declare or BuiltinKind.Local)
                    destination.RefreshIndexedFieldSeparators();
            }
            return assigned;
        }

        async Task ApplyNamedAttributesAsync(BindingName name, ShellValue? assignmentPrefix)
        {
            if (assignmentPrefix is { } value)
            {
                // Named attributes promote the original command prefix into the reached array.
                var resolved = commandVars.ResolveNamerefName(name);
                if (!resolved.IsEmpty)
                {
                    if (commandVars.IsReadonlyBinding(resolved))
                        await ReportCommandDiagnosticAsync([GetDiagnosticName(resolved)], [ShellValue.FromText("readonly variable")], declarationScope)
                            .ConfigureAwait(false);
                    else
                        commandVars.SetResolvedValuePreservingArray(resolved, value, Memory);
                }
            }
            await ApplyAttributesAsync(name, commandVars, global: false, local: false, options.ExportChange).ConfigureAwait(false);
        }

        async Task ApplyAttributesAsync(
            BindingName name, Variables variables, bool global, bool local, DeclarationAttributeChange exportChange)
        {
            if (skipReadonlyAttribute)
                return;
            var attributeName = options.Nameref || local ? name : variables.ResolveNamerefName(name);
            if (attributeName.IsEmpty)
            {
                // Neither an unset reference nor an element provides a whole binding to mark.
                if (options.Builtin is BuiltinKind.Export or BuiltinKind.Readonly
                    && exportChange != DeclarationAttributeChange.Clear)
                {
                    var command = ShellValue.FromText(commandName);
                    if (variables.TryResolveBinding(name, selectOwner: null, out var binding)
                        && binding.Reference.Kind != VariableReferenceKind.Name)
                    {
                        var target = binding.Reference;
                        await ReportDeclarationDiagnosticAsync(
                            [ShellValue.FromText("`"), GetDiagnosticName(target.Name), ShellValue.FromText("["),
                                ShellValue.FromBytes(target.Subscript.Bytes), ShellValue.FromText("]': not a valid identifier")])
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteInvalidIdentifierDiagnosticAsync(command, ShellValue.Empty, _builtinDiagnostics,
                            ClosedStderrHandling.AttemptWrite, GetBuiltinDiagnosticPrefix(declarationScope.Context)).ConfigureAwait(false);
                    }
                }
                return;
            }
            var promotionBindings = !global && !local && (exportChange == DeclarationAttributeChange.Set || options.Readonly)
                ? bindings : null;
            if (promotionBindings is { } integerBindings && mayDeferPrefixPromotion && integerBindings.Contains(attributeName)
                && integerBindings.SavedVariables.IsIntegerBinding(attributeName)
                && variables.Scalars.TryGetValue(attributeName, out var integerOperand))
            {
                var deferred = GetDeferredPrefixPromotions(integerBindings.PrefixNames.Count);
                var converted = await WordExpansion.EvaluateIntegerAssignmentAsync(integerOperand, addend: null,
                    GetIntegerPromotionScope(executionScope, integerBindings), ShellValue.FromText(commandName),
                    WordExpansion.ArithmeticFailureMode.Promotion)
                    .ConfigureAwait(false);
                if (converted is not { } integerValue)
                {
                    failedIntegerPromotion = GetIntegerAssignmentFailure();
                    return;
                }
                // A prefix remains writable while its staged arithmetic runs. Publish flags with the converted value.
                SetAttributes(attributeName, variables, exportChange);
                var assignmentAttributes = GetPromotionAttributes(variables, attributeName)
                    & (BindingAttributes.Integer | BindingAttributes.Case);
                integerBindings.RetainScalarBinding(attributeName, integerValue, Memory, _cancellationToken, assignmentAttributes);
                deferred[attributeName] = DeclarationPrefixPromotion.Integer;
                return;
            }
            SetAttributes(attributeName, variables, exportChange);
            if (promotionBindings is { } commandBindings)
            {
                // A nonlocal declaration promotes the prefix reached through its reference.
                if (options.Builtin == BuiltinKind.Declare && options.NamerefChange == DeclarationAttributeChange.Unchanged
                    && attributeName != name && commandBindings.Contains(attributeName))
                {
                    var assignmentAttributes = variables.GetAssignmentAttributes(attributeName)
                        & (BindingAttributes.Integer | BindingAttributes.Case);
                    commandBindings.RetainBinding(attributeName, Memory, _cancellationToken, assignmentAttributes);
                    return;
                }
                if (mayDeferPrefixPromotion && commandBindings.Contains(name))
                {
                    var caller = commandBindings.SavedVariables;
                    if (caller.IsUnsetNameref(name) && variables.Scalars.TryGetValue(name, out var initializer))
                    {
                        var deferred = GetDeferredPrefixPromotions(commandBindings.PrefixNames.Count);
                        Memory.Charge(checked(4L * initializer.Bytes.Length));
                        if (!initializer.IsEmpty && caller.TrySetNameref(name, initializer, Memory))
                        {
                            // The saved binding keeps the first target. Later operands can still replace the temporary value.
                            caller.UpdateBindingAttributes(name, GetPromotionAttributes(variables, name), BindingAttributes.None);
                        }
                        else
                            await ReportInvalidAssignmentIdentifierAsync(ShellValue.FromText(commandName), initializer, declarationScope)
                                .ConfigureAwait(false);
                        deferred[name] = DeclarationPrefixPromotion.Nameref;
                        return;
                    }
                    if (deferredPrefixPromotions?.TryGetValue(name, out var promotion) == true
                        && promotion == DeclarationPrefixPromotion.Nameref)
                        return;
                    if (caller.TryGetInvalidNameref(name, out var rawTarget))
                    {
                        if (!rawTarget.IsEmpty)
                            await ReportInvalidAssignmentIdentifierAsync(ShellValue.Empty, rawTarget, declarationScope).ConfigureAwait(false);
                        return;
                    }
                }
                // A named attribute builtin can use a temporary scalar while restoring its saved element reference.
                if ((setsNamedAttribute && options.ArrayKind == ArrayAssignmentKind.Auto || mayDeferPrefixPromotion)
                    && commandBindings.Contains(name)
                    && commandBindings.SavedVariables.TryResolveBinding(name,
                        current => commandBindings.Contains(current) ? commandBindings.SavedVariables : variables, out var saved)
                    && saved.Reference.Kind == VariableReferenceKind.Element
                    && (setsNamedAttribute || !saved.Reference.Subscript.IsEmpty))
                {
                    if (!setsNamedAttribute)
                    {
                        GetDeferredPrefixPromotions(commandBindings.PrefixNames.Count)[name] = DeclarationPrefixPromotion.Element;
                        if (options.Readonly)
                            await ReportCommandDiagnosticAsync([GetDiagnosticName(name)],
                                [ShellValue.FromText("readonly variable")], declarationScope).ConfigureAwait(false);
                    }
                    return;
                }
            }
            PublishAttributes(name, variables, global, local, exportChange);
        }

        Dictionary<BindingName, DeclarationPrefixPromotion> GetDeferredPrefixPromotions(int prefixCount)
        {
            if (deferredPrefixPromotions == null)
            {
                const int EntryBytes = global::Lokad.Bash.Evaluation.Variables.BindingNameSelectionBytes + 4 * sizeof(int);
                Memory.Charge(checked(64L + (long)EntryBytes * prefixCount));
                deferredPrefixPromotions = new Dictionary<BindingName, DeclarationPrefixPromotion>(prefixCount);
            }
            return deferredPrefixPromotions;
        }

        static BindingAttributes GetPromotionAttributes(Variables variables, BindingName name) =>
            variables.GetAssignmentAttributes(name)
            & (BindingAttributes.Integer | BindingAttributes.Case | BindingAttributes.Exported | BindingAttributes.Readonly);

        void PublishAttributes(
            BindingName name, Variables variables, bool global, bool local, DeclarationAttributeChange exportChange)
        {
            if (global && ReferenceEquals(variables, commandVars))
            {
                // Explicit global declarations already write to their selected caller binding.
                if (!options.Global)
                    bindings?.Retain(name, Memory, _cancellationToken);
                // Active fallback attributes can promote this declaration's prefix, not the enclosing call's.
                if (bindings == null && prefixNames?.Contains(name) == true
                    && (exportChange == DeclarationAttributeChange.Set || options.Readonly))
                    declarationScope.Context.FunctionContext?.Locals.Publish(name, variables);
            }
            if (!global && (local || exportChange == DeclarationAttributeChange.Set || options.Readonly))
            {
                if (local)
                    declarationScope.Context.FunctionContext?.Locals.Publish(name, variables);
                if (exportChange == DeclarationAttributeChange.Set || options.Readonly)
                    PromoteAttributeBinding(variables, name, declarationScope.Context, bindings, appliesToNameref: options.Nameref);
            }
        }

        void SetAttributes(BindingName name, Variables variables, DeclarationAttributeChange exportChange)
        {
            var (set, clear) = GetAttributeChanges(exportChange);
            if (AllexportEnabled && options.ArrayKind == ArrayAssignmentKind.Auto && !variables.HasBinding(name))
                set |= BindingAttributes.Exported;
            variables.RefreshDirectoryStackListing(name);
            variables.UpdateBindingAttributes(name, set, clear);
        }

        (BindingAttributes Set, BindingAttributes Clear) GetAttributeChanges(DeclarationAttributeChange exportChange)
        {
            var (set, clear) = options.CaseChange;
            Include(BindingAttributes.Integer, options.IntegerChange);
            Include(BindingAttributes.Exported, exportChange);
            if (options.Readonly) set |= BindingAttributes.Readonly;
            return (set, clear);

            void Include(BindingAttributes attribute, DeclarationAttributeChange change)
            {
                if (change == DeclarationAttributeChange.Set)
                    set |= attribute;
                else if (change == DeclarationAttributeChange.Clear)
                    clear |= attribute;
            }
        }

        Task ReportDeclarationDiagnosticAsync(ReadOnlySpan<ShellValue> message) =>
            WriteDiagnosticAsync([ShellValue.FromText(commandName)], message, _builtinDiagnostics,
                ClosedStderrHandling.AttemptWrite, GetBuiltinDiagnosticPrefix(declarationScope.Context));

        Task ReportDeclarationOperandAsync(ShellValue subject, string message) =>
            ReportDeclarationDiagnosticAsync([subject, ShellValue.FromText(": " + message)]);

        void RecordOperandFailure() => exitCode = Math.Max(exitCode, operandFailureStatus);

        Task DiagnoseAsync(BindingName subject, string message)
        {
            RecordOperandFailure();
            return ReportDeclarationOperandAsync(GetDiagnosticName(subject), message);
        }

        Task DiagnoseReadonlyAsync(BindingName subject)
        {
            RecordOperandFailure();
            return ReportCommandDiagnosticAsync([ShellValue.FromText(commandName)],
                [GetDiagnosticName(subject), ShellValue.FromText(": readonly variable")], declarationScope);
        }

        Task DiagnoseQuotedAsync(ShellValue subject, string message)
        {
            RecordOperandFailure();
            return ReportQuotedDeclarationOperandAsync(subject, message);
        }

        Task ReportQuotedDeclarationOperandAsync(ShellValue subject, string message) =>
            WriteQuotedOperandDiagnosticAsync(ShellValue.FromText(commandName), subject, message,
                _builtinDiagnostics, ClosedStderrHandling.AttemptWrite, GetBuiltinDiagnosticPrefix(declarationScope.Context));

        Task DiagnoseComposedElementAsync(VariableReference target, BindingName source, PreparedDeclarationOperand operand)
        {
            RecordOperandFailure();
            return ReportDeclarationDiagnosticAsync([ShellValue.FromText("`"), target.ToValue(Memory),
                ShellValue.FromBytes(operand.Name.Bytes[source.ByteLength..]), operand.AssignmentSeparator,
                operand.Value.GetValueOrDefault(), ShellValue.FromText("': not a valid identifier")]);
        }
    }
}
