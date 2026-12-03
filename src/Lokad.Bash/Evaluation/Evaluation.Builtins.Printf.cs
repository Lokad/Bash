using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Files;
using Lokad.Bash.Formatting;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private BuiltinPrintfFormatter? _settledPrintfFormatter;

    /// <summary>Writes an unmodified string conversion directly, or runs the formatter with its shell bindings.</summary>
    private ValueTask<EvaluationResult> EvaluateBuiltinPrintfAsync(
        IReadOnlyList<ShellValue> operands, Variables targetVars, Variables.CommandBindings? bindings,
        in EvaluationContext context, bool negated)
    {
        if (operands.Count > 0 && PrintfFormatting.TryBorrowStringOutput(operands[0], operands, 1, out var output))
        {
            CheckCancellation();
            return WritePreparedBuiltinOutputAsync("printf", output, outputMemory: null, context, negated);
        }
        return EvaluateFormattedPrintfAsync(operands, targetVars, bindings, context, negated);
    }

    /// <summary>Formats printf output and applies count writes before selecting the final -v destination.</summary>
    /// <returns>The finalized evaluation result.</returns>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<EvaluationResult> EvaluateFormattedPrintfAsync(
        IReadOnlyList<ShellValue> operands,
        Variables targetVars,
        Variables.CommandBindings? bindings,
        EvaluationContext context,
        bool negated)
    {
        static string Usage() => "usage: " + BuiltinDocumentation.For(BuiltinKind.Printf).Synopsis("printf");

        VariableReference? outputReference = null;
        var operandIndex = 0;
        while (operandIndex < operands.Count)
        {
            var optionBytes = operands[operandIndex].Bytes;
            var option = ClassifyShortOptionField(optionBytes.Span);
            if (option == ShortOptionField.Operand)
                break;

            if (option == ShortOptionField.Terminator)
            {
                operandIndex++;
                break;
            }

            if (option == ShortOptionField.Help)
                return await WriteBuiltinHelpUnlessStdoutClosedAsync(ShellValue.FromText("printf"), BuiltinKind.Printf,
                    "printf", negated).ConfigureAwait(false);

            if (optionBytes.Span[1] != (byte)'v')
                return await FinishInvalidInvocationAsync(this, negated, WriteInvalidShortOptionUnlessStderrClosedAsync(
                    ShellValue.FromText("printf"), ShellValue.FromText("-"), optionBytes.Slice(1, 1), BuiltinKind.Printf,
                    "printf", GetBuiltinDiagnosticPrefix(context)))
                    .ConfigureAwait(false);

            ShellValue outputVariable;
            if (optionBytes.Length > 2)
                outputVariable = ShellValue.FromBytes(optionBytes[2..]);
            else
            {
                operandIndex++;
                if (operandIndex >= operands.Count)
                    return await ReportUsageAsync(this, context, negated, missingDestination: true).ConfigureAwait(false);
                outputVariable = operands[operandIndex];
            }

            if (!VariableReference.TryParseBuiltinOperand(ShellSource.FromBytes(outputVariable.Bytes), Memory.Workspace,
                    AssocExpandOnceEnabled ? targetVars : null, out var reference)
                || reference.Kind != VariableReferenceKind.Name && reference.Subscript.IsEmpty)
                return await FinishInvalidInvocationAsync(this, negated,
                    WriteInvalidIdentifierDiagnosticAsync(ShellValue.FromText("printf"), outputVariable,
                        scope: null, ClosedStderrHandling.Discard, GetBuiltinDiagnosticPrefix(context))).ConfigureAwait(false);

            outputReference = reference;
            operandIndex++;
        }

        if (operandIndex >= operands.Count)
            return await ReportUsageAsync(this, context, negated, missingDestination: false).ConfigureAwait(false);

        var format = operands[operandIndex++];
        var scope = new ScopedEvaluation(this, targetVars, context) { SelectorBindings = bindings };
        using var diagnostics = BeginBuiltinDiagnostics();
        // A stored value can share compact immutable backing. Let the formatter handle truncation and slices of large storage.
        var borrowsOutput = PrintfFormatting.TryBorrowStringOutput(format, operands, operandIndex, out var borrowedOutput)
            && (!outputReference.HasValue || borrowedOutput.IsEmpty
                || ShellValue.FromBytes(borrowedOutput).TryGetCompactArrayCapacity(out _) && !borrowedOutput.Span.Contains((byte)0));
        IMemoryScope? outputMemory = borrowsOutput ? null : Memory.Budget.CreateScope();
        IMemoryReservation? truncatedMemory = null;
        try
        {
            if (borrowsOutput)
                _cancellationToken.ThrowIfCancellationRequested();
            // Expanded operands remain alive until the host settles the write.
            var result = outputMemory == null
                ? (Output: borrowedOutput, ExitCode: 0, DiscardedSuffix: false)
                : await FormatBuiltinPrintfAsync(format, operands, operandIndex, outputReference.HasValue, outputMemory,
                    scope, diagnostics).ConfigureAwait(false);
            var exitCode = result.ExitCode;

            if (outputReference is { } destination && !HasPendingExpansionError && diagnostics.Result.CanAcceptMore)
            {
                // Admit the formatter's retained prefix to the variable owner before publication.
                var value = ShellValue.FromBytes(result.Output);
                result.Output = default;
                Memory.Charge(global::Lokad.Bash.Evaluation.Variables.EstimateValueBytes(value));
                if (result.DiscardedSuffix)
                {
                    // Keep the retained value independent of spare formatting capacity.
                    value = ShellValue.FromBytes(ScopedMemory.Copy(value.Bytes, Memory.Budget, out truncatedMemory));
                    outputMemory?.Dispose();
                }
                // Select the live slot after formatting and its count writes have completed.
                var assignedDirectly = bindings == null && destination.Kind == VariableReferenceKind.Name
                    && scope.CanExpand && targetVars.TryReplaceOwnedScalar(destination.Name, value, Memory, AllexportEnabled);
                if (!assignedDirectly)
                {
                    var assignment = await AssignBuiltinAsync(destination, value,
                        scope, bindings, BuiltinAssignmentKind.Value, ShellValue.FromText("printf"), expansionWriteTarget: null,
                        pendingReadFields: null, pendingValueOwner: (IDisposable?)truncatedMemory ?? outputMemory).ConfigureAwait(false);
                    if (assignment == BuiltinAssignmentResult.Failed)
                        exitCode = 1;
                }
            }

            if (outputReference == null && diagnostics.Result.CanAcceptMore && !result.Output.IsEmpty)
            {
                var write = await ExecuteWriteAsync(GetStdOutDescriptor(), result.Output).ConfigureAwait(false);
                if (write.IsError)
                {
                    // Stdout has settled; the diagnostic only uses the host's write result.
                    result.Output = default;
                    outputMemory?.Dispose();
                    outputMemory = null;
                    await ReportBuiltinWriteFailureAsync(ShellValue.FromText("printf"), write, GetBuiltinDiagnosticPrefix(context))
                        .ConfigureAwait(false);
                    exitCode = 1;
                }
            }
            if (diagnostics.Result.IsError)
                exitCode = 1;

            return await FinalizeResultAsync(EvaluationResult.FromExitCode(exitCode), negated);
        }
        finally
        {
            // Accepted -v output is covered by the variable owner before releasing formatting scratch.
            outputMemory?.Dispose();
            truncatedMemory?.Dispose();
        }

        static Task<EvaluationResult> ReportUsageAsync(Evaluation evaluation, EvaluationContext context,
            bool negated, bool missingDestination) => FinishInvalidInvocationAsync(evaluation, negated,
            evaluation.WriteDiagnosticUnlessStderrClosedAsync([ShellValue.FromText("printf")],
                [ShellValue.FromText(missingDestination ? "-v: option requires an argument\nprintf: " + Usage() : Usage())],
                scope: null, missingDestination ? GetBuiltinDiagnosticPrefix(context) : default));

        static async Task<EvaluationResult> FinishInvalidInvocationAsync(Evaluation evaluation, bool negated,
            Task<DescriptorWriteResult> diagnostic)
        {
            var result = await diagnostic.ConfigureAwait(false);
            return await evaluation.FinalizeResultAsync(EvaluationResult.FromExitCode(result.IsError ? 1 : 2), negated)
                .ConfigureAwait(false);
        }

    }

    private async ValueTask<(ReadOnlyMemory<byte> Output, int ExitCode, bool DiscardedSuffix)> FormatBuiltinPrintfAsync(
        ShellValue format, IReadOnlyList<ShellValue> operands, int firstArgument, bool assignOutput,
        IMemoryScope outputMemory, ScopedEvaluation scope, BuiltinDiagnosticScope diagnostics)
    {
        var formatter = Interlocked.Exchange(ref _settledPrintfFormatter, null) ?? new BuiltinPrintfFormatter();
        try
        {
            return await formatter.FormatAsync(format, operands, firstArgument, assignOutput, outputMemory,
                scope, diagnostics).ConfigureAwait(false);
        }
        finally
        {
            formatter.ClearInvocation();
            Interlocked.CompareExchange(ref _settledPrintfFormatter, formatter, null);
        }
    }

    /// <summary>Keeps the reached shell bindings and diagnostic scope through formatting.</summary>
    private sealed class BuiltinPrintfFormatter : PrintfFormatting.Formatter
    {
        private readonly record struct Invocation(ScopedEvaluation Scope, BuiltinDiagnosticScope Diagnostics);
        private Invocation _invocation;

        internal ValueTask<(ReadOnlyMemory<byte> Output, int ExitCode, bool DiscardedSuffix)> FormatAsync(
            ShellValue format, IReadOnlyList<ShellValue> operands, int firstArgument, bool assignOutput,
            IMemoryScope outputMemory, ScopedEvaluation scope, BuiltinDiagnosticScope diagnostics)
        {
            _invocation = new Invocation(scope, diagnostics);
            BeginFormat(format, operands, firstArgument, scope.Effects.Options.Timestamp, allowAssignments: true,
                assignOutput, outputMemory, !scope.Effects.GetStdErrDescriptor().IsClosed, scope.Effects._cancellationToken);
            return RunAsync();
        }

        internal void ClearInvocation() => _invocation = default;

        protected override async ValueTask<bool> AssignCountAsync(PrintfVariableAssignment assignment)
        {
            var (scope, diagnostics) = _invocation;
            // A rejected binding is recoverable for %n; an expansion failure stops later conversions.
            await scope.Effects.AssignBuiltinAsync(VariableReference.ForName(assignment.Name), ShellValue.FromInteger(assignment.Count),
                scope, scope.SelectorBindings, BuiltinAssignmentKind.PrintfCount, ShellValue.FromText("printf"),
                expansionWriteTarget: null).ConfigureAwait(false);
            return !scope.Effects.HasPendingExpansionError && diagnostics.Result.CanAcceptMore;
        }

        protected override async ValueTask<bool> ReportDiagnosticAsync(PrintfFormatting.Diagnostic diagnostic)
        {
            var (scope, diagnostics) = _invocation;
            var prefix = diagnostic == PrintfFormatting.Diagnostic.MemoryRefusal
                ? default : GetBuiltinDiagnosticPrefix(scope.Context);
            await scope.Effects.WriteDiagnosticAsync([ShellValue.FromText("printf")],
                [ShellValue.FromText(diagnostic.Prefix), diagnostic.Operand, ShellValue.FromText(diagnostic.Suffix)],
                diagnostics, ClosedStderrHandling.AttemptWrite, prefix).ConfigureAwait(false);
            return diagnostics.Result.CanAcceptMore;
        }
    }
}
