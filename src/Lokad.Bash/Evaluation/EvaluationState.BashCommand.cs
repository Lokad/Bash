using System;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

internal sealed partial class EvaluationState
{
    private enum BashCommandForm : byte { Empty, Syntax, ArithmeticOperand, RenderedText }

    private struct BashCommandSelection
    {
        private readonly BashCommandForm _form;

        private BashCommandSelection(BashCommandForm form, ICommand? syntax, ShellValue text,
            SourceMemory? sourceOwner, long ownedBytes)
        {
            _form = form;
            Syntax = syntax;
            Text = text;
            SourceOwner = sourceOwner;
            OwnedBytes = ownedBytes;
        }

        public ICommand? Syntax { get; private set; }
        public ShellValue Text { get; }
        public SourceMemory? SourceOwner { get; }
        public long OwnedBytes { get; }
        public bool NeedsRendering => _form is BashCommandForm.Syntax or BashCommandForm.ArithmeticOperand;

        public static BashCommandSelection FromSyntax(ICommand syntax, SourceMemory? owner) =>
            new(BashCommandForm.Syntax, syntax, default, owner, 0);

        public static BashCommandSelection BorrowArithmetic(ShellValue operand, SourceMemory? owner) =>
            new(BashCommandForm.ArithmeticOperand, null, operand, owner, 0);

        public static BashCommandSelection OwnArithmetic(ShellValue operand, long bytes) =>
            new(BashCommandForm.ArithmeticOperand, null, operand, null, bytes);

        public static BashCommandSelection FromRenderedText(ShellValue text, SourceMemory owner) =>
            new(BashCommandForm.RenderedText, null, text, owner, 0);

        // A fork can read the selected syntax or text while its parent retains the backing.
        public BashCommandSelection BorrowForFork() => new(_form, Syntax, Text, null, 0);

        public bool TryUpdateSyntax(ICommand syntax, SourceMemory? owner)
        {
            if (_form != BashCommandForm.Syntax || !ReferenceEquals(SourceOwner, owner))
                return false;
            Syntax = syntax;
            return true;
        }
    }

    private const int CompactCommandSourceBytes = 16 * 1024;

    private BashCommandSelection _bashCommand;
    private BashCommandSelection? _outerReaderCommand;

    internal void SelectBashCommand(ICommand command, SourceMemory? owner)
    {
        if (Traps?.ExitTrapStatus != null || ReferenceEquals(_bashCommand.Syntax, command))
            return;
        if (!_bashCommand.TryUpdateSyntax(command, owner))
            ChangeBashCommand(BashCommandSelection.FromSyntax(command, owner));
    }

    internal void SelectBashArithmetic(ShellValue expression, ShellSource source, SourceMemory? owner)
    {
        if (Traps?.ExitTrapStatus != null)
            return;
        var owned = expression.Bytes.Equals(source.Bytes) ? 0 : Variables.EstimateValueBytes(expression);
        if (owned == 0)
        {
            ChangeBashCommand(BashCommandSelection.BorrowArithmetic(expression, owner));
            return;
        }
        _shellMemory?.PrepareRetainedStorage(owned);
        ChangeBashCommand(BashCommandSelection.OwnArithmetic(expression, owned));
    }

    private void ChangeBashCommand(BashCommandSelection selection)
    {
        var previous = _bashCommand.SourceOwner;
        var changesOwner = !ReferenceEquals(previous, selection.SourceOwner);
        if (changesOwner)
            selection.SourceOwner?.Retain();
        _bashCommand = selection;
        if (changesOwner)
            previous?.Release();
    }

    internal ShellValue ReadBashCommand() => ProjectBashCommand(_shellMemory?.CancellationToken ?? CancellationToken.None);

    internal EvaluationMemory? BashCommandMemory => _shellMemory;

    private ShellValue ProjectBashCommand(CancellationToken cancellationToken)
    {
        if (_shellMemory is not { } memory || !_bashCommand.NeedsRendering)
            return _bashCommand.Text;

        var owner = new SourceMemory(memory.Budget.CreateScope());
        try
        {
            using var buffer = new ByteMemoryBuilder(0, owner.Budget);
            if (_bashCommand.Syntax is { } node)
            {
                if (!SyntaxRenderer.TryAppendBashCommand(node, buffer, cancellationToken))
                    throw new ByteMemoryBuilder.LimitExceededException();
            }
            else
                buffer.Append("(("u8).Append(_bashCommand.Text.Bytes).Append("))"u8);
            var value = ShellValue.FromBytes(buffer.DetachSnapshot());
            ChangeBashCommand(BashCommandSelection.FromRenderedText(value, owner));
            return value;
        }
        finally { owner.Release(); }
    }

    internal void CompactBashCommandSource(SourceMemory completedUnit, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(_bashCommand.SourceOwner, completedUnit) || completedUnit.SyntaxMemory.Bytes <= CompactCommandSourceBytes)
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
        var source = _bashCommand.SourceOwner;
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
            _selection.SourceOwner?.Retain();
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
            _selection.SourceOwner?.Release();
        }
    }

    internal void ReleaseBashCommand() => ChangeBashCommand(default);
}
