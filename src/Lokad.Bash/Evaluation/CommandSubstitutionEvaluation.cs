using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

/// <summary>Evaluates command substitution syntax using descriptor input or nested capture.</summary>
internal sealed class CommandSubstitutionEvaluation(CommandSubstitutionSyntax script)
{
    public async Task<CommandSubstitutionResult> EvaluateAsync(ScopedEvaluation scope)
    {
        var outer = scope.Effects;
        SourceMemory? parsedMemory = null;
        try
        {
            ParsedScript? parsed;
            SimpleCommand? finalInput;
            bool readInCaller;
            try
            {
                if (script is CommandSubstitutionSyntax.Parsed retained)
                    parsed = retained.Script;
                else if (script is CommandSubstitutionSyntax.Recovered recovered)
                {
                    if (StartsWithInput(recovered.Source))
                    {
                        // The file shortcut checks its whole input in the caller before selecting an open.
                        parsedMemory = CreateParseOwner();
                        var scanner = new ShellScanContext
                        {
                            SyntaxMemory = parsedMemory.SyntaxMemory, ReadsCommandString = true, RetainCaptureEofDelimiter = true,
                            RetainAuthoredReader = recovered.Source.AsSpan().Contains((byte)'\n')
                        };
                        if (!Parser.TryParseScript(recovered.Source.Bytes, scanner, out var input, out var failure))
                        {
                            await outer.ReportRecoveredInputCaptureFailureAsync(failure, recovered.Source, scope).ConfigureAwait(false);
                            return new CommandSubstitutionResult(ShellValue.Empty, 1, IgnoredNuls: false);
                        }
                        parsed = input;
                        scope = scope with { Context = scope.Context.WithSourceMemory(parsedMemory) };
                    }
                    else
                        parsed = new ParsedScript([new ScriptCommand(recovered.Source) { SourceReader = ScriptCommand.Reader.RecoveredCapture }]);
                }
                else if (script is CommandSubstitutionSyntax.AdjacentSubshell adjacent)
                    parsed = new ParsedScript([new ScriptCommand(adjacent.Source) { SourceReader = ScriptCommand.Reader.AdjacentCapture }]);
                else if (script is CommandSubstitutionSyntax.Legacy legacy)
                {
                    // The spelling's lifetime follows the scan even when a nested evaluator reaches it.
                    var temporary = legacy.Origin switch
                    {
                        LegacySubstitutionOrigin.Temporary => true,
                        LegacySubstitutionOrigin.HereDocument => !legacy.HasAuthoredHereDocumentSpelling,
                        _ => false
                    };
                    var owner = temporary ? (parsedMemory = CreateParseOwner())
                        : scope.Context.SourceMemory ?? outer.GetPreparedSubstitutionMemory();
                    ParsedScript? prepared;
                    ParserFailure? failure;
                    if (temporary)
                    {
                        outer.CancellationToken.ThrowIfCancellationRequested();
                        Parser.TryParseLegacyCapture(legacy.Source.Bytes, owner.SyntaxMemory, outer.ExtendedQuotesDisabled,
                            out prepared, out failure);
                    }
                    else
                        owner.TryPrepareLegacy(legacy, outer.ExtendedQuotesDisabled, outer.CancellationToken, out prepared, out failure);

                    if (prepared != null)
                    {
                        parsed = prepared;
                        scope = scope with { Context = scope.Context.WithSourceMemory(owner) };
                    }
                    else
                    {
                        parsedMemory?.Release();
                        parsedMemory = null;
                        if (failure is { Kind: ParserFailureKind.Limit })
                        {
                            await outer.ReportSyntaxErrorAsync(failure.Error).ConfigureAwait(false);
                            return new CommandSubstitutionResult(ShellValue.Empty, 2, IgnoredNuls: false);
                        }

                        // A body with a grammar error can still have earlier complete units to execute.
                        parsed = new ParsedScript([new ScriptCommand(legacy.Source) { SourceReader = ScriptCommand.Reader.LegacyCapture }]);
                    }
                }
                else
                {
                    parsedMemory = CreateParseOwner();
                    parsed = Parser.Parse(script.Source.Bytes, new ShellScanContext { SyntaxMemory = parsedMemory.SyntaxMemory });
                    scope = scope with { Context = scope.Context.WithSourceMemory(parsedMemory) };
                }

                finalInput = SelectFinalInput(parsed, outer.CancellationToken, out readInCaller);
                if (readInCaller && script is CommandSubstitutionSyntax.Parsed capture && parsed.ExtendedQuotesDisabled
                    && !outer.ExtendedQuotesDisabled && capture.MayNeedExtendedQuoteReread(outer.CancellationToken))
                {
                    // The file shortcut still expands in the caller after rereading its preserved spelling.
                    parsedMemory = CreateParseOwner();
                    using var input = new RenderedCaptureInput(parsedMemory.Budget, RenderedCaptureInput.Tracking.None);
                    input.Render(parsed, outer.CancellationToken);
                    var source = input.DetachSource(parsedMemory.Budget);
                    parsed = Parser.Parse(source.Bytes, new ShellScanContext { SyntaxMemory = parsedMemory.SyntaxMemory });
                    scope = scope with { Context = scope.Context.WithSourceMemory(parsedMemory) };
                    finalInput = SelectFinalInput(parsed, outer.CancellationToken, out readInCaller);
                }
            }
            catch (SyntaxException exception)
            {
                await outer.ReportSyntaxErrorAsync(exception.Error).ConfigureAwait(false);
                return new CommandSubstitutionResult(ShellValue.Empty, 2, IgnoredNuls: false);
            }

            parsedMemory?.SyntaxMemory.ReleaseUnusedCapacityOnPublication();
            if (finalInput != null && readInCaller)
                return await outer.ReadInputSubstitutionAsync(finalInput.Redirections, scope, writeToCapture: false).ConfigureAwait(false);

            if (parsed.Commands.Count != 0 && !scope.DefersCaptureExportRefresh)
                scope.Variables.RefreshExportedLineNumber(scope.Context.Coordinates.Line);
            outer.PrepareOwnedDescriptors(2);
            var creation = await outer.ExecuteCreatePipeAsync().ConfigureAwait(false);
            if (creation.Descriptors is not { } pipe)
            {
                await outer.ReportOperationErrorAsync(creation.Error.GetValueOrDefault()).ConfigureAwait(false);
                return new CommandSubstitutionResult(ShellValue.Empty, 1, IgnoredNuls: false);
            }
            outer.TrackOwnedDescriptor(pipe.Read);
            outer.TrackOwnedDescriptor(pipe.Write);
            outer.CancellationToken.ThrowIfCancellationRequested();
            CommandSubstitutionResult output;
            using (var outputMemory = outer.Memory.Budget.CreateScope())
            {
                var warningLine = script is CommandSubstitutionSyntax.Deferred { ReadWarnings: not null }
                    ? scope.Context.Coordinates.HereDocumentWarningLine : 0;
                Evaluation? nested = Evaluation.CreateCommandSubstitution(scope, parsed, pipe.Write, warningLine, finalInput,
                    script as CommandSubstitutionSyntax.Parsed);
                // Only the child uses this syntax from here through settlement.
                parsed = null;
                finalInput = null;
                CapturedEvaluationResult result;
                Exception? captureFailure = null;
                try
                {
                    // Hosting drives the nested evaluator and drains its output concurrently. Await both
                    // through cancellation so unfinished cleanup transfers only after they have settled.
                    var capture = RunCapturedEvaluation.AsTask(outer.PublishOperation,
                        new PipelineEvaluationStage(nested, [pipe.Write]), pipe.Read, ByteMemoryBuilder.MaxMemoryBuilderBytes - 1,
                        outputMemory);
                    // The stage owns the writer once published; setup refusal leaves it with the caller.
                    outer.MarkDescriptorCleanupCompleted(pipe.Write);
                    result = await capture.ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    captureFailure = error;
                    throw;
                }
                finally
                {
                    var refusal = await nested.TransferDescriptorCleanupToAsync(outer).ConfigureAwait(false);
                    nested.ReleaseFunctions();
                    if (captureFailure == null && refusal != null)
                        ExceptionDispatchInfo.Capture(refusal).Throw();
                }

                // The child and its cleanup have settled. The captured bytes have a separate owner.
                nested = null;
                parsedMemory?.Release();
                parsedMemory = null;

                // Normalization admits the surviving bytes to the caller before the read owner ends.
                output = CommandSubstitutionResult.FromCapture(result.Output.GetContentOrThrow(), result.ExitCode, outer.Memory);
            }

            var closeError = await outer.CloseDescriptorsAsync([pipe.Read], operationFailed: output.ExitCode != 0).ConfigureAwait(false);
            if (closeError is { } closeFailure)
            {
                await outer.ReportOperationErrorAsync(closeFailure).ConfigureAwait(false);
                return output with { ExitCode = 1 };
            }
            return output;
        }
        finally { parsedMemory?.Release(); }

        SourceMemory CreateParseOwner()
        {
            var parent = scope.Context.SourceMemory;
            return new SourceMemory((parent?.Budget ?? outer.Memory.Budget).CreateScope(), parent);
        }
    }

    private SimpleCommand? SelectFinalInput(ParsedScript parsed, CancellationToken cancellationToken, out bool readInCaller)
    {
        readInCaller = false;
        if (parsed.Commands is not [var first])
            return null;

        var rendered = script is CommandSubstitutionSyntax.Parsed;
        var last = first;
        if (first is ListCommand list)
        {
            // The redirection must be the only command in the final reader unit.
            if (list.Operator != ListOperator.Sequence || (!list.HasNewlineConnector && (rendered || !list.StartsCommandUnit)))
                return null;
            last = list.Right;
        }

        if (SelectInputCommand(last) is not { } input)
            return null;

        if (rendered)
        {
            // The renderer prints a simple command's words and assignments before its redirects.
            for (;;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (first is ListCommand connected)
                    first = connected.Left;
                else if (first is PipelineCommand { Negated: false } pipeline)
                    first = pipeline.Left;
                else
                    break;
            }
            readInCaller = first is SimpleCommand
            {
                Assignments.Count: 0, Words.Count: 0,
                Redirections: [{ Kind: RedirectionKind.Input, FileDescriptor: null or 0, VariableName.Length: 0 }, ..]
            };
            return input;
        }

        var suffix = script.Source.AsSpan()[parsed.LastCommandEnd..].TrimStart(" \t"u8);
        if (suffix.StartsWith(";"u8))
            suffix = suffix[1..].TrimStart(" \t"u8);
        // The reader consumes an inline comment with its unit. A separate comment or blank line
        // leaves more input after the redirection and prevents the terminal read.
        if (suffix.StartsWith("#"u8))
        {
            var newline = suffix.IndexOf((byte)'\n');
            suffix = newline < 0 ? [] : suffix[newline..];
        }
        if (suffix is not ([] or [(byte)'\n']))
            return null;
        readInCaller = StartsWithInput(script.Source);
        return input;
    }

    internal static SimpleCommand? SelectInputCommand(ICommand command)
    {
        while (command is NegatedCommand negated)
            command = negated.Inner;
        return command is SimpleCommand
        {
            Assignments.Count: 0, Words.Count: 0,
            Redirections: [{ Kind: RedirectionKind.Input, FileDescriptor: null or 0, VariableName.Length: 0 }]
        } input ? input : null;
    }

    private static bool StartsWithInput(ShellSource source)
    {
        var prefix = source.AsSpan().TrimStart(" \t\n"u8);
        while (prefix.StartsWith("\\\n"u8))
            prefix = prefix[2..].TrimStart(" \t\n"u8);
        return prefix is [(byte)'<', var next, ..] && next is not ((byte)'<' or (byte)'>' or (byte)'&');
    }
}

/// <summary>Normalized capture bytes, the nested shell's status and whether to warn about NULs.</summary>
internal readonly record struct CommandSubstitutionResult(ShellValue Output, int ExitCode, bool IgnoredNuls)
{
    /// <summary>Normalizes while the capture owner is live and admits the result to the caller.</summary>
    internal static CommandSubstitutionResult FromCapture(ReadOnlyMemory<byte> capture, int exitCode, EvaluationMemory memory)
    {
        var bytes = capture.Span;
        var length = bytes.LastIndexOfAnyExcept((byte)'\n') + 1;
        var trailingNul = length != 0 && bytes[length - 1] == 0;
        if (trailingNul)
        {
            // LFs separated from the end only by NULs are trailing after filtering.
            length = bytes[..(length - 1)].LastIndexOfAnyExcept((byte)0, (byte)'\n') + 1;
        }
        if (length == 0)
            return new(ShellValue.Empty, exitCode, trailingNul);

        var trimmed = capture[..length];
        var firstNul = trimmed.Span.IndexOf((byte)0);
        if (firstNul >= 0)
        {
            var tail = trimmed.Span[(firstNul + 1)..];
            var outputLength = length - 1 - tail.Count((byte)0);
            memory.Charge(Variables.EstimateValueBytes(outputLength));
            using var filtered = ByteMemoryBuilder.CreateUnaccounted(outputLength);
            ShellValue.AppendWithoutNuls(filtered, trimmed.Span, firstNul);
            return new(ShellValue.FromBytes(filtered.ToMemory()), exitCode, IgnoredNuls: true);
        }

        memory.Charge(Variables.EstimateValueBytes(length));
        var value = ShellValue.FromBytes(trimmed);
        if (!value.TryGetCompactArrayCapacity(out _))
            value = ShellValue.FromBytes(trimmed.ToArray());
        return new(value, exitCode, trailingNul);
    }
}
