using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private readonly record struct GlobIgnoreDiagnostic(FileDescriptor Descriptor, ShellValue? ReaderName,
        int Line, UnexpectedSyntax? Token, char? MissingDelimiter);

    private List<GlobIgnoreDiagnostic>? _globIgnoreDiagnostics;
    private MemoryCapacity? _globIgnoreDiagnosticMemory;

    private bool HasFatalGlobIgnoreSyntax => _state.FatalExpansion is { Kind: ExpansionFailureKind.GlobIgnoreSyntax };

    internal void RecordGlobIgnoreDiagnostic(ShellSource source, ParserFailure failure, ScopedEvaluation scope)
    {
        if (HasFatalGlobIgnoreSyntax || failure is { UnexpectedToken: null, UnclosedDelimiter: null })
            return;
        if (_state.ErrexitEnabled)
            SetFatalExpansionError(new ExpansionFailure(ExpansionFailureKind.GlobIgnoreSyntax, 2));

        var descriptor = GetStdErrDescriptor();
        if (descriptor.IsClosed)
            return;

        var owner = _globIgnoreDiagnosticMemory ??= new MemoryCapacity(Memory.Budget, 0);
        if (_globIgnoreDiagnostics == null)
        {
            Memory.Charge(owner, 32);
            _globIgnoreDiagnostics = [];
        }
        UnexpectedSyntax? token = null;
        var delimiter = failure.UnclosedDelimiter;
        var line = Math.Max(1, scope.Context.Coordinates.Line);
        var reader = scope.Context.DiagnosticName;
        var retainedBytes = 512L + 4L * (reader?.Bytes.Length ?? 0);
        if (delimiter is { } unclosed)
            line += source.AsSpan(0, unclosed.ReadPosition).Count((byte)'\n') + unclosed.LineAdvance + 1;
        else if (failure.UnexpectedToken is { } unexpected)
        {
            line = GetCaptureDiagnosticLine(unexpected, source.Bytes, line);
            token = TrimCaptureDiagnosticLine(unexpected, source.Bytes);
            // Token and line slices can keep the input spelling alive after parser scratch is released.
            retainedBytes += 4L * (source.Length + (long)token.Line.Length + token.Token.Length + token.Argument.Length);
        }
        Memory.Charge(owner, retainedBytes);
        Memory.PrepareListCapacity(owner, _globIgnoreDiagnostics, 1);
        _globIgnoreDiagnostics.Add(new GlobIgnoreDiagnostic(descriptor, reader, line, token, delimiter?.Delimiter));
    }

    private Task FlushGlobIgnoreDiagnosticsAsync()
    {
        if (_globIgnoreDiagnostics is not { } diagnostics)
            return Task.CompletedTask;
        var owner = _globIgnoreDiagnosticMemory;
        _globIgnoreDiagnostics = null;
        _globIgnoreDiagnosticMemory = null;
        return FlushAsync(diagnostics, owner);

        async Task FlushAsync(List<GlobIgnoreDiagnostic> pending, MemoryCapacity? memory)
        {
            using var admitted = memory;
            foreach (var item in pending)
            {
                if (item.MissingDelimiter is { } delimiter)
                    await WriteMissingDelimiterAsync(item.Descriptor,
                        new SyntaxDiagnosticPrefix(item.ReaderName, SyntaxDiagnosticOrigin.CommandSubstitution, item.Line), delimiter)
                        .ConfigureAwait(false);
                else if (item.Token is { } token)
                    await ReportUnexpectedSyntaxAsync(item.Descriptor, token, item.ReaderName, ShellValue.Empty,
                        SyntaxDiagnosticOrigin.CommandSubstitution, item.Line, SyntaxDiagnosticDetail.Complete)
                        .ConfigureAwait(false);
            }
        }
    }

    private void ReleaseGlobIgnoreDiagnostics()
    {
        _globIgnoreDiagnostics = null;
        _globIgnoreDiagnosticMemory?.Dispose();
        _globIgnoreDiagnosticMemory = null;
    }
}
