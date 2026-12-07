using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

/// <summary>Tracks physical lines collected by a capture while its header is still buffered.</summary>
internal sealed class HereDocumentReadAhead(ShellSource source)
{
    private readonly List<Range> _bodies = [];
    private readonly List<HeaderAdvance> _headerAdvances = [];
    private int _headerEnd;
    private SourceLineCursor _lines;

    internal int CaptureCount => _headerAdvances.Count;
    internal int BufferedBodyEnd => _bodies.Count == 0 ? 0 : _bodies[^1].End.Value;

    internal int FindBodyStart(int afterCloser)
    {
        if (_headerEnd <= afterCloser)
            _headerEnd = source.FindNextPhysicalLineStart(afterCloser);
        return SkipBodies(_headerEnd);
    }

    internal void Add(int afterCloser, int beginning, int end, int lineFeeds, MemoryCapacity? memory)
    {
        if (beginning != end)
        {
            if (_bodies.Count != 0 && _bodies[^1].End.Value == beginning)
                _bodies[^1] = _bodies[^1].Start..end;
            else
            {
                memory?.PrepareListCapacity(_bodies, 1);
                _bodies.Add(beginning..end);
            }
        }

        var lines = lineFeeds;
        if (beginning != end && source[end - 1] != (byte)'\n')
            lines++;
        if (_headerAdvances.Count != 0 && _headerAdvances[^1].End == _headerEnd)
            lines += _headerAdvances[^1].Lines;
        memory?.PrepareListCapacity(_headerAdvances, 1);
        _headerAdvances.Add(new HeaderAdvance(afterCloser, _headerEnd, lines));
    }

    internal int GetBufferedLineAdvance(ShellSource view, int position)
    {
        if (!source.TryGetViewOffset(view, out var offset))
            return 0;
        position += offset;
        var low = 0;
        var high = _headerAdvances.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_headerAdvances[middle].Start <= position)
                low = middle + 1;
            else
                high = middle;
        }
        return low > 0 && position < _headerAdvances[low - 1].End ? _headerAdvances[low - 1].Lines : 0;
    }

    internal int GetLine(int position) => _lines.GetLine(source, position);

    internal int SkipBodies(ShellSource view, int position)
    {
        if (_bodies.Count == 0 || !source.TryGetViewOffset(view, out var offset))
            return position;
        return Math.Min(view.Length, SkipBodies(offset + position) - offset);
    }

    /// <summary>Finds the next buffered body intersecting this view at or after the given position.</summary>
    internal Range FindNextBody(ShellSource view, int position)
    {
        if (_bodies.Count != 0 && source.TryGetViewOffset(view, out var offset))
        {
            var first = FindFirstBodyEndingAfter(offset + position);
            if (first < _bodies.Count && _bodies[first].Start.Value < offset + view.Length)
            {
                var body = _bodies[first];
                return Math.Max(0, body.Start.Value - offset)..Math.Min(view.Length, body.End.Value - offset);
            }
        }

        return view.Length..view.Length;
    }

    internal ShellSource CopyWithoutBodies(ShellSource view, MemoryCapacity? resultMemory)
    {
        MemoryCapacity? workspace = null;
        return CopyWithoutBodies(view, workspaceContext: null, resultMemory, ref workspace);
    }

    internal ShellSource CopyWithoutBodies(ShellSource view, ShellScanContext? workspaceContext, MemoryCapacity? resultMemory,
        ref MemoryCapacity? workspace)
    {
        if (_bodies.Count == 0 || !source.TryGetViewOffset(view, out var offset))
            return view;
        var end = offset + view.Length;
        var first = FindFirstBodyEndingAfter(offset);
        if (first == _bodies.Count || _bodies[first].Start.Value >= end)
            return view;

        var length = view.Length;
        for (var index = first; index < _bodies.Count && _bodies[index].Start.Value < end; index++)
        {
            var body = _bodies[index];
            length -= Math.Min(end, body.End.Value) - Math.Max(offset, body.Start.Value);
        }
        if (length == 0)
            return ShellSource.Empty;

        using var buffer = resultMemory == null
            ? ByteMemoryBuilder.CreateForPublication(length, workspaceContext?.GetWorkspace(ref workspace))
            : new ByteMemoryBuilder(length, resultMemory);
        AppendWithoutBodies(buffer, offset, end, first);
        return ShellSource.FromBytes(buffer.DetachSnapshot());
    }

    internal void AppendWithoutBodies(ByteMemoryBuilder buffer, ShellSource view)
    {
        if (!source.TryGetViewOffset(view, out var offset))
        {
            buffer.Append(view.AsSpan());
            return;
        }
        AppendWithoutBodies(buffer, offset, offset + view.Length, FindFirstBodyEndingAfter(offset));
    }

    private void AppendWithoutBodies(ByteMemoryBuilder buffer, int offset, int end, int first)
    {
        var position = offset;
        for (var index = first; index < _bodies.Count; index++)
        {
            var body = _bodies[index];
            if (body.Start.Value >= end)
                break;
            if (body.Start.Value > position)
                buffer.Append(source.AsSpan(position, body.Start.Value - position));
            position = Math.Min(end, body.End.Value);
        }
        buffer.Append(source.AsSpan(position, end - position));
    }

    private int SkipBodies(int position)
    {
        var count = _bodies.Count;
        if (count == 0)
            return position;

        var first = _bodies[0];
        if (position < first.Start.Value)
            return position;
        if (position < first.End.Value)
            return first.End.Value;
        if (count == 1 || position >= _bodies[^1].End.Value)
            return position;

        var body = _bodies[FindFirstBodyEndingAfter(position)];
        return position < body.Start.Value ? position : body.End.Value;
    }

    private int FindFirstBodyEndingAfter(int position)
    {
        var low = 0;
        var high = _bodies.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_bodies[middle].End.Value <= position)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private readonly record struct HeaderAdvance(int Start, int End, int Lines);
}
