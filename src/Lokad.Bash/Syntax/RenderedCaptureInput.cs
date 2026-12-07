using System;
using System.Collections.Generic;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>Owns the rendered bytes for a reached modern capture reader and indexes its command units.</summary>
internal sealed class RenderedCaptureInput(IMemoryBudget budget, RenderedCaptureInput.Tracking tracking)
    : ISubstitutionSpellingWriter, IDisposable
{
    internal enum Tracking { None, CommandUnits, Verbose }

    private readonly ByteMemoryBuilder _bytes = new(0, budget);
    private readonly MemoryCapacity _memory = new(budget, 0);
    private Dictionary<ICommand, Range>? _units;
    private List<Range>? _captureContinuations;
    private List<Range>? _documents;
    private ICommand? _firstCommand;
    private int _unitStart;
    private int _nestedDepth;

    internal int Length => _bytes.Length;
    internal IMemoryBudget Budget => _memory.Budget;
    internal bool InsideSubstitution => _nestedDepth != 0;
    internal ShellSource Source { get; private set; }
    internal ReaderSpelling Spelling { get; private set; }

    internal void BeginCommand(ICommand command)
    {
        if (tracking != Tracking.None)
            _firstCommand ??= command;
    }

    internal void FinishUnit()
    {
        if (_firstCommand == null)
            return;
        _units ??= new(ReferenceEqualityComparer.Instance);
        _memory.PrepareDictionaryCapacity(_units, 48);
        _units.Add(_firstCommand, _unitStart..Length);
        _firstCommand = null;
        _unitStart = Length;
    }

    internal bool TryGetUnit(ICommand command, out Range range)
    {
        range = default;
        return _units != null && _units.TryGetValue(command, out range);
    }

    /// <summary>Hands the buffer to its existing source scope and releases the rendering indexes.</summary>
    internal ShellSource DetachSource(IMemoryScope owner)
    {
        if (!ReferenceEquals(owner, Budget))
            throw new InvalidOperationException("The source scope must own the rendered buffer.");
        var source = ShellSource.FromBytes(_bytes.DetachSnapshot());
        Dispose();
        return source;
    }

    int ISubstitutionSpellingWriter.EnterSubstitution() => _nestedDepth++ == 0 && tracking == Tracking.Verbose ? Length : -1;

    void ISubstitutionSpellingWriter.LeaveSubstitution(int start)
    {
        _nestedDepth--;
        if (start < 0)
            return;
        var newline = _bytes.ToMemory().Span[start..].IndexOf((byte)'\n');
        var afterNewline = start + newline + 1;
        if (newline < 0 || afterNewline == Length)
            return;
        _captureContinuations ??= [];
        _memory.PrepareListCapacity(_captureContinuations, 1);
        _captureContinuations.Add(afterNewline..Length);
    }

    internal void RecordDocumentLines(int start)
    {
        if (tracking != Tracking.Verbose || start == Length)
            return;
        _documents ??= [];
        _memory.PrepareListCapacity(_documents, 1);
        _documents.Add(start..Length);
    }

    internal void Render(ParsedScript script, CancellationToken cancellationToken)
    {
        if (!SyntaxRenderer.TryAppendCaptureInput(script, this, cancellationToken))
            throw new ByteMemoryBuilder.LimitExceededException();
        Complete();
    }

    private void Complete()
    {
        FinishUnit();
        Source = ShellSource.FromBytes(_bytes.ToMemory());
        var continuations = _captureContinuations;
        if (continuations != null)
        {
            for (var index = 0; index < continuations.Count; index++)
            {
                var range = continuations[index];
                continuations[index] = ShellScanContext.ExtendQuietCaptureContinuation(Source, range.Start.Value, range.End.Value);
            }
            Spelling = ShellScanContext.NormalizeReaderSpelling(continuations, _documents, splices: null, escapedEof: false, _memory);
        }
        var released = MemoryCapacity.ArrayBackingBytes<Range>(_documents?.Capacity ?? 0);
        if (!ReferenceEquals(Spelling.Omissions, continuations))
            released += MemoryCapacity.ArrayBackingBytes<Range>(continuations?.Capacity ?? 0);
        _captureContinuations = null;
        _documents = null;
        if (released != 0)
            _memory.Resize(_memory.Bytes - released);
    }

    public bool TryAppend(ReadOnlySpan<byte> bytes) => _bytes.TryAppend(bytes);
    public bool TryAppend(byte value) => _bytes.TryAppend(value);
    public bool TryAppend(int count, byte value) => _bytes.TryAppend(count, value);

    public void Dispose()
    {
        _units = null;
        _captureContinuations = null;
        _documents = null;
        _firstCommand = null;
        Source = default;
        Spelling = default;
        _bytes.Dispose();
        _memory.Dispose();
    }
}

/// <summary>Records the boundaries of substitutions written by the source formatter.</summary>
internal interface ISubstitutionSpellingWriter : IByteMemoryWriter
{
    int EnterSubstitution();
    void LeaveSubstitution(int start);
}
