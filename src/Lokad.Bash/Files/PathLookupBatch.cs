using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Files;

/// <summary>Collects distinct paths and maps operands to their ordered lookup results.</summary>
public sealed class PathLookupBatch<TPath> where TPath : notnull
{
    private readonly List<TPath> _paths = [];
    private readonly Dictionary<TPath, int> _indices;

    public PathLookupBatch() : this(EqualityComparer<TPath>.Default) { }

    internal PathLookupBatch(IEqualityComparer<TPath> comparer)
    {
        _indices = new(comparer);
        Paths = new PathView(_paths);
    }

    /// <summary>A live read-only view of the distinct paths in first-seen order.</summary>
    /// <remarks>Finish using the view before the batch owner modifies the batch.</remarks>
    public IReadOnlyList<TPath> Paths { get; }

    public int this[TPath path] => _indices[path];

    public int Add(TPath path) => Add(path, null);

    internal int Add(TPath path, MemoryCapacity? memory)
    {
        if (_indices.TryGetValue(path, out var index))
            return index;
        return AddDistinct(path, memory);
    }

    internal bool TryGetIndex<TAlternate>(TAlternate key, out int index) where TAlternate : notnull =>
        _indices.GetAlternateLookup<TAlternate>().TryGetValue(key, out index);

    /// <summary>Adds a path whose absence has already been checked.</summary>
    internal int AddDistinct(TPath path, MemoryCapacity? memory)
    {
        var index = _paths.Count;
        if (memory is not null)
        {
            memory.PrepareDictionaryCapacity(_indices, Unsafe.SizeOf<TPath>() + 24L);
            memory.PrepareListCapacity(_paths, 1);
        }
        _indices.Add(path, index);
        _paths.Add(path);
        return index;
    }

    private sealed class PathView(List<TPath> paths) : IReadOnlyList<TPath>
    {
        public int Count => paths.Count;
        public TPath this[int index] => paths[index];
        public IEnumerator<TPath> GetEnumerator() => ((IEnumerable<TPath>)paths).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
