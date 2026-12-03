using System;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

internal sealed partial class EvaluationState
{
    private record struct BashCommandSelection(ICommand? Node, ShellValue? Text, bool WrapArithmetic,
        SourceMemory? Owner, long OwnedBytes);
    private const int CompactCommandSourceBytes = 16 * 1024;

    private BashCommandSelection _bashCommand;
    private BashCommandSelection? _outerReaderCommand;

    internal void SelectBashCommand(ICommand command, SourceMemory? owner)
    {
        if (Traps?.ExitTrapStatus != null || ReferenceEquals(_bashCommand.Node, command))
            return;
        if (_bashCommand.Node != null && ReferenceEquals(_bashCommand.Owner, owner))
        {
            // A syntax selection has no separately owned text to retire.
            _bashCommand.Node = command;
            return;
        }
        ChangeBashCommand(new BashCommandSelection(command, null, false, owner, 0));
    }

    internal void SelectBashArithmetic(ShellValue expression, ShellSource source, SourceMemory? owner)
    {
        if (Traps?.ExitTrapStatus == null)
        {
            var owned = expression.Bytes.Equals(source.Bytes) ? 0 : Variables.EstimateValueBytes(expression);
            if (owned != 0)
                _shellMemory?.PrepareRetainedStorage(owned);
            ChangeBashCommand(new BashCommandSelection(null, expression, true, owned == 0 ? owner : null, owned));
        }
    }

    private void ChangeBashCommand(BashCommandSelection selection)
    {
        var previous = _bashCommand.Owner;
        if (!ReferenceEquals(previous, selection.Owner))
            selection.Owner?.Retain();
        _bashCommand = selection;
        if (!ReferenceEquals(previous, selection.Owner))
            previous?.Release();
    }

    internal ShellValue ReadBashCommand() => ProjectBashCommand(_shellMemory?.CancellationToken ?? CancellationToken.None);

    internal EvaluationMemory? BashCommandMemory => _shellMemory;

    // An inherited local can reuse the flattened export until a binding changes the environment.
    internal long ExportEnvironmentRevision { get; private set; }
    internal void InvalidateExportEnvironment() => ExportEnvironmentRevision++;

    private ShellValue ProjectBashCommand(CancellationToken cancellationToken)
    {
        if (_shellMemory is not { } memory || _bashCommand.Node == null && !_bashCommand.WrapArithmetic)
            return _bashCommand.Text.GetValueOrDefault();

        var owner = new SourceMemory(memory.Budget.CreateScope());
        try
        {
            using var buffer = new ByteMemoryBuilder(0, owner.Budget);
            if (_bashCommand.Node is { } node)
            {
                if (!FunctionDefinitionFormatter.TryAppendBashCommand(node, buffer, cancellationToken))
                    throw new ByteMemoryBuilder.LimitExceededException();
            }
            else if (_bashCommand.Text is { } expression)
                buffer.Append("(("u8).Append(expression.Bytes).Append("))"u8);
            var value = ShellValue.FromBytes(buffer.DetachSnapshot());
            ChangeBashCommand(new BashCommandSelection(null, value, false, owner, 0));
            return value;
        }
        finally { owner.Release(); }
    }

    internal void CompactBashCommandSource(SourceMemory completedUnit, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(_bashCommand.Owner, completedUnit) || completedUnit.SyntaxMemory.Bytes <= CompactCommandSourceBytes)
            return;

        // Avoid carrying a large parse into the next reader unit for one selected command.
        // If the replacement does not fit, retain the already admitted syntax.
        try { ProjectBashCommand(cancellationToken); }
        catch (MemoryBudgetExceededException) { }
        catch (ByteMemoryBuilder.LimitExceededException) { }
    }

    internal BashCommandScope SaveBashCommand() => Traps?.ExitTrapStatus == null ? new(this) : default;

    internal void SelectBashCommandForExit()
    {
        if (_outerReaderCommand is { } invocation)
            ChangeBashCommand(invocation);
    }

    internal SourceMemory? RetainPipelineCommandSource(EvaluationMemory memory)
    {
        // Stages preceding the first simple command borrow the previously selected command.
        if (_bashCommand.OwnedBytes != 0)
            memory.Charge(_bashCommand.OwnedBytes);
        var source = _bashCommand.Owner;
        source?.Retain();
        return source;
    }

    internal readonly struct BashCommandScope : IDisposable
    {
        private readonly EvaluationState? _state;
        private readonly BashCommandSelection _selection;
        private readonly bool _ownsReaderInvocation;

        internal BashCommandScope(EvaluationState state)
        {
            _state = state;
            _selection = state._bashCommand;
            _selection.Owner?.Retain();
            _ownsReaderInvocation = !state._outerReaderCommand.HasValue;
            if (_ownsReaderInvocation)
                state._outerReaderCommand = _selection;
        }

        public void Dispose()
        {
            if (_state == null)
                return;
            _state.ChangeBashCommand(_selection);
            if (_ownsReaderInvocation)
                _state._outerReaderCommand = null;
            _selection.Owner?.Release();
        }
    }

    internal void ReleaseBashCommand() => ChangeBashCommand(default);
}
