using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Commands;
using Lokad.Bash.Files;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

/// <summary>
/// Expands glob patterns using directory listings.
/// </summary>
/// <remarks>
/// Fixed prefixes select the initial directory. After wildcard expansion, every
/// ordinary suffix component must exist.
/// </remarks>
internal sealed class GlobEvaluation
{
    private readonly struct OutputPathOrder(int fixedPrefixLength) : IComparer<string>
    {
        public int Compare(string? left, string? right)
        {
            var leftPath = left.AsSpan(fixedPrefixLength);
            var rightPath = right.AsSpan(fixedPrefixLength);
            var prefixLength = leftPath.CommonPrefixLength(rightPath);

            // A shared high surrogate may be the first half of two different scalars.
            if (prefixLength > 0 && char.IsHighSurrogate(leftPath[prefixLength - 1])
                && (StartsWithLowSurrogate(leftPath[prefixLength..]) || StartsWithLowSurrogate(rightPath[prefixLength..])))
                prefixLength--;

            var leftSuffix = leftPath[prefixLength..];
            var rightSuffix = rightPath[prefixLength..];
            if (leftSuffix.IsEmpty || rightSuffix.IsEmpty)
                return leftSuffix.Length.CompareTo(rightSuffix.Length);

            // Scalar order agrees with UTF-8 byte order. Compare just the differing characters.
            return FirstCharacter(leftSuffix).CompareTo(FirstCharacter(rightSuffix));

            static bool StartsWithLowSurrogate(ReadOnlySpan<char> suffix) =>
                !suffix.IsEmpty && char.IsLowSurrogate(suffix[0]);

            static int FirstCharacter(ReadOnlySpan<char> suffix) =>
                Rune.DecodeFromUtf16(suffix, out var rune, out _) == OperationStatus.Done ? rune.Value : suffix[0];
        }
    }

    private readonly GlobPattern _pattern;
    private readonly ShellPath _directory;
    private readonly MemoryCapacity _memory;
    private readonly CancellationToken _cancellationToken;
    private readonly ShellOption _options;

    public GlobEvaluation(GlobPattern pattern, ShellPath directory, MemoryCapacity memory,
        CancellationToken cancellationToken)
        : this(pattern, directory, memory, cancellationToken, ShellOptions.Default) { }

    internal GlobEvaluation(GlobPattern pattern, ShellPath directory, MemoryCapacity memory,
        CancellationToken cancellationToken, ShellOption options)
    {
        cancellationToken.ThrowIfCancellationRequested();
        memory.Grow(256);
        _pattern = pattern;
        _directory = directory;
        _memory = memory;
        _cancellationToken = cancellationToken;
        _options = options;
    }

    /// <summary>Returns matching path spellings in order.</summary>
    public Task<IReadOnlyList<string>> EvaluateAsync(IFileTester tester) => EvaluateAsync(tester, null);

    internal async Task<IReadOnlyList<string>> EvaluateAsync(IFileTester tester, GlobIgnorePatterns? ignorePatterns)
    {
        var baseline = _memory.Bytes;
        var cursor = 0;
        var text = _pattern.Pattern;
        Range component;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!_pattern.TryReadPathComponent(ref cursor, out component))
                return [];
            if (GlobPattern.RequiresExpansion(text.AsSpan(component), _pattern.GetMask(component)))
                break;
        }

        List<Candidate> candidates = [];
        List<Candidate> matches = [];
        var firstWildcardStart = component.Start.Value;
        var sortPrefixLength = firstWildcardStart;
        var prefix = PreparePrefix(firstWildcardStart, out var candidatePathBytes);
        _memory.PrepareListCapacity(candidates, 1);
        candidates.Add(prefix);
        var trailingSlash = text.EndsWith('/');
        var globstar = (_options & ShellOption.Globstar) != 0;
        var dotglob = (_options & ShellOption.Dotglob) != 0;
        while (true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var hasNext = _pattern.TryReadPathComponent(ref cursor, out var next);
            var recursive = globstar && _pattern.IsRecursiveComponent(component);
            var leadingRecursion = recursive && component.Start.Value == 0;
            var adjacentRecursion = false;
            while (recursive && hasNext && _pattern.IsRecursiveComponent(next)
                && (leadingRecursion || next.Start.Value == component.End.Value + 1))
            {
                _cancellationToken.ThrowIfCancellationRequested();
                adjacentRecursion = true;
                component = next;
                hasNext = _pattern.TryReadPathComponent(ref cursor, out next);
            }

            // Use the same directory listing for recursive descent and the following ordinary component.
            var terminalRecursion = recursive && !hasNext;
            var separateRecursion = recursive && hasNext && _pattern.IsRecursiveComponent(next);
            // A leading **// uses the directory results without a current-directory placeholder.
            var includeRecursiveRoot = !leadingRecursion || !hasNext || next.Start.Value == component.End.Value + 1;
            var matchLinkContents = recursive && !terminalRecursion && (!leadingRecursion || !includeRecursiveRoot);
            var collectDirectories = recursive && hasNext
                && (separateRecursion || text.AsSpan(next) is "." or "..");
            if (recursive && hasNext && !collectDirectories)
            {
                component = next;
                hasNext = _pattern.TryReadPathComponent(ref cursor, out next);
            }
            var name = text.AsMemory(component);
            var dotComponent = name.Span is "." or "..";
            var dotEnd = component.End.Value;
            var dotLength = name.Length;
            if (dotComponent)
            {
                // Consecutive dot components need no listing between them.
                while (hasNext && text.AsSpan(next) is "." or "..")
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    dotLength = checked(dotLength + 1 + (next.End.Value - next.Start.Value));
                    dotEnd = next.End.Value;
                    hasNext = _pattern.TryReadPathComponent(ref cursor, out next);
                }
            }
            var markDirectory = !hasNext && trailingSlash;
            var finalFilter = hasNext ? null : ignorePatterns;

            // Reaching dot components already required directory selection on the previous step.
            if (dotComponent)
            {
                var literal = name.Length == 1 ? "." : "..";
                var combinedBytes = 0L;
                if (dotLength != name.Length)
                {
                    combinedBytes = TextBytes(dotLength);
                    _memory.Grow(combinedBytes);
                    var spelling = text.AsMemory(component.Start.Value, dotEnd - component.Start.Value);
                    literal = spelling.Length == dotLength
                        ? spelling.ToString()
                        : string.Create(dotLength, spelling,
                            static (destination, source) => CopyWithoutRepeatedSlashes(source.Span, destination));
                }
                var kept = 0;
                for (var index = 0; index < candidates.Count; index++)
                {
                    var previous = candidates[index];
                    candidates[index] = default;
                    var lookupPath = hasNext ? AppendPath(previous.ListPath, literal, markDirectory: false) : string.Empty;
                    string outputPath;
                    if (hasNext && previous.HasSameAppendedPrefix())
                    {
                        _cancellationToken.ThrowIfCancellationRequested();
                        // Charge both path owners even when their spellings share storage.
                        _memory.Grow(TextBytes(lookupPath.Length));
                        outputPath = lookupPath;
                    }
                    else
                        outputPath = AppendPath(previous.OutputPath, literal, markDirectory);
                    var replacement = new Candidate(lookupPath, outputPath);
                    var released = previous.PathBytes;
                    candidatePathBytes -= released;
                    if (finalFilter?.Excludes(replacement.OutputPath, _cancellationToken) == true)
                        released += replacement.PathBytes;
                    else
                    {
                        candidates[kept++] = replacement;
                        candidatePathBytes = checked(candidatePathBytes + replacement.PathBytes);
                    }
                    _memory.Resize(_memory.Bytes - released);
                }
                if (kept == 0)
                    return NoMatches();
                candidates.RemoveRange(kept, candidates.Count - kept);
                if (combinedBytes != 0)
                    _memory.Resize(_memory.Bytes - combinedBytes);
                _memory.TrimExcess();
            }
            else
            {
                var requireDirectory = hasNext || markDirectory;
                var canSharePaths = hasNext && !recursive && _pattern.IsAbsolute;
                var startsWithDot = name.Span[0] == '.';
                var matchDot = startsWithDot || dotglob;
                var hasWildcard = component.Start.Value == firstWildcardStart
                    || GlobPattern.RequiresExpansion(name.Span, _pattern.GetMask(component));
                var matchSpecialEntries = startsWithDot && hasWildcard && (_options & ShellOption.GlobSkipDots) == 0;
                long matchPathBytes = 0;
                using (var matcher = new TextGlobMatcher.PathComponentMatcher(name, _pattern.GetMaskMemory(component),
                    _memory, ignoreAsciiCase: (_options & ShellOption.NoCaseGlob) != 0))
                {
                    var matchCurrent = matchSpecialEntries && matcher.Matches(".", _cancellationToken);
                    var matchParent = matchSpecialEntries && matcher.Matches("..", _cancellationToken);
                    using var traversalMemory = recursive ? new MemoryCapacity(_memory.Budget, 0) : null;
                    var pending = recursive ? new List<PendingDirectory>() : null;
                    for (var index = 0; index < candidates.Count; index++)
                    {
                        var parent = candidates[index];
                        candidates[index] = default;
                        // The singleton initial prefix can borrow the working directory.
                        var parentOwnedBytes = candidates.Count == 1 ? candidatePathBytes : parent.PathBytes;
                        var startsAtRoot = true;
                        var canDescend = recursive;
                        var shareAppendedPath = canSharePaths && parent.HasSameAppendedPrefix();
                        if (adjacentRecursion && terminalRecursion && !markDirectory && parent.OutputPath.Length > 1
                            && parent.OutputPath.EndsWith('/'))
                        {
                            var length = parent.OutputPath.Length - 1;
                            var replacementBytes = TextBytes(length);
                            _memory.Grow(replacementBytes);
                            parentOwnedBytes = checked(parentOwnedBytes + replacementBytes);
                            parent = parent with { OutputPath = parent.OutputPath[..length] };
                            sortPrefixLength = Math.Min(sortPrefixLength, length);
                        }
                        while (true)
                        {
                            _cancellationToken.ThrowIfCancellationRequested();
                            var listing = await tester.ListDirectoryAsync(parent.ListPath).ConfigureAwait(false);
                            _cancellationToken.ThrowIfCancellationRequested();
                            if (listing.Error == null)
                            {
                                var matchHere = !startsAtRoot || includeRecursiveRoot;
                                if (collectDirectories && matchHere
                                    || terminalRecursion && startsAtRoot && parent.OutputPath.Length != 0)
                                {
                                    var current = RetainCurrentDirectory(parent, collectDirectories, markDirectory || separateRecursion);
                                    matchPathBytes = checked(matchPathBytes + AddCandidate(matches, current, finalFilter));
                                }

                                // A successful listing establishes the directory even when the host omits dot entries.
                                if (matchHere && matchCurrent)
                                    matchPathBytes = checked(matchPathBytes + AddMatch(matches, parent.OutputPath, ".",
                                        hasNext ? AppendPath(parent.ListPath, ".", markDirectory: false) : string.Empty,
                                        markDirectory, finalFilter));
                                if (matchHere && matchParent)
                                    matchPathBytes = checked(matchPathBytes + AddMatch(matches, parent.OutputPath, "..",
                                        hasNext ? AppendPath(parent.ListPath, "..", markDirectory: false) : string.Empty,
                                        markDirectory, finalFilter));

                                foreach (var entry in listing.Entries)
                                {
                                    _cancellationToken.ThrowIfCancellationRequested();
                                    var entryName = entry.Name.AsSpan();
                                    if (entryName.IsEmpty || entryName is "." or "..")
                                        continue;
                                    string? walkedLookup = null;
                                    string? walkedOutput = null;
                                    if (canDescend && (entryName[0] != '.' || dotglob) && pending != null
                                        && (entry.Kind == FilePathKind.Directory
                                            || matchLinkContents && entry.Kind == FilePathKind.SymbolicLink))
                                    {
                                        traversalMemory?.PrepareListCapacity(pending, 1);
                                        walkedLookup = AppendPath(parent.ListPath, entry.Name, markDirectory: false);
                                        walkedOutput = AppendPath(parent.OutputPath, entry.Name, markDirectory: false);
                                        pending.Add(new PendingDirectory(new Candidate(walkedLookup, walkedOutput),
                                            entry.Kind == FilePathKind.Directory));
                                    }
                                    if (!matchHere || collectDirectories || entryName[0] == '.' && !matchDot)
                                        continue;
                                    if (requireDirectory && entry.Kind is not (FilePathKind.Directory or FilePathKind.SymbolicLink))
                                        continue;
                                    var matchesName = terminalRecursion || (hasWildcard
                                        ? matcher.Matches(entryName, _cancellationToken) : name.Span.SequenceEqual(entryName));
                                    if (!matchesName)
                                        continue;

                                    var checkLink = requireDirectory && entry.Kind == FilePathKind.SymbolicLink;
                                    var lookupPath = string.Empty;
                                    if (hasNext || checkLink)
                                    {
                                        if (walkedLookup == null)
                                            lookupPath = AppendPath(parent.ListPath, entry.Name, markDirectory: false);
                                        else
                                        {
                                            _cancellationToken.ThrowIfCancellationRequested();
                                            // Traversal and matching retire their lookup paths separately.
                                            _memory.Grow(TextBytes(walkedLookup.Length));
                                            lookupPath = walkedLookup;
                                        }
                                    }
                                    if (checkLink)
                                    {
                                        var isDirectory = await tester.IsDirectoryAsync(lookupPath).ConfigureAwait(false);
                                        if (!hasNext || !isDirectory)
                                        {
                                            _memory.Resize(_memory.Bytes - TextBytes(lookupPath.Length));
                                            lookupPath = string.Empty;
                                        }
                                        if (!isDirectory)
                                            continue;
                                    }
                                    var outputPath = markDirectory ? null : walkedOutput;
                                    if (shareAppendedPath && !checkLink)
                                    {
                                        _cancellationToken.ThrowIfCancellationRequested();
                                        // Keep lookup and output estimates independent through traversal.
                                        outputPath = lookupPath;
                                    }
                                    if (outputPath == null)
                                        outputPath = AppendPath(parent.OutputPath, entry.Name, markDirectory);
                                    else
                                        _memory.Grow(TextBytes(outputPath.Length));
                                    matchPathBytes = checked(matchPathBytes
                                        + AddCandidate(matches, new Candidate(lookupPath, outputPath), finalFilter));
                                }
                            }

                            if (parentOwnedBytes != 0)
                            {
                                _memory.Resize(_memory.Bytes - parentOwnedBytes);
                                // Return spare credit when handing off a root or finishing its frontier.
                                if (startsAtRoot || pending is not { Count: > 0 })
                                    _memory.TrimExcessAtHandoff();
                                else
                                    _memory.TrimExcess();
                            }
                            if (pending is not { Count: > 0 })
                                break;
                            var reached = pending[^1];
                            pending.RemoveAt(pending.Count - 1);
                            parent = reached.Path;
                            parentOwnedBytes = parent.PathBytes;
                            canDescend = reached.CanDescend;
                            startsAtRoot = false;
                        }
                    }
                }

                if (matches.Count == 0)
                    return NoMatches();
                (candidates, matches) = (matches, candidates);
                matches.Clear();
                candidatePathBytes = matchPathBytes;
                _memory.TrimExcess();
            }

            if (!hasNext)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var resultBytes = MemoryCapacity.ArrayBackingBytes<string>(candidates.Count);
                _memory.Grow(resultBytes);
                var result = new string[candidates.Count];
                long outputPathBytes = 0;
                for (var index = 0; index < candidates.Count; index++)
                {
                    var path = candidates[index].OutputPath;
                    result[index] = path;
                    outputPathBytes = checked(outputPathBytes + TextBytes(path.Length));
                }
                // Skip the shared literal prefix, which is empty or ends at a path separator.
                result.AsSpan().Sort(new OutputPathOrder(sortPrefixLength));
                _cancellationToken.ThrowIfCancellationRequested();
                ReleaseCandidateLists();
                _memory.Resize(checked(baseline + outputPathBytes + resultBytes));
                _memory.ReleaseUnusedCapacity();
                return result;
            }
            component = next;
        }

        void ReleaseCandidateLists()
        {
            candidates.Clear();
            candidates.Capacity = 0;
            matches.Capacity = 0;
        }

        IReadOnlyList<string> NoMatches()
        {
            ReleaseCandidateLists();
            _memory.Resize(baseline);
            _memory.ReleaseUnusedCapacity();
            return [];
        }
    }

    private long AddMatch(List<Candidate> matches, string outputPrefix, string name, string lookupPath, bool markDirectory,
        GlobIgnorePatterns? filter) => AddCandidate(matches, new Candidate(lookupPath, AppendPath(outputPrefix, name, markDirectory)), filter);

    private Candidate RetainCurrentDirectory(Candidate parent, bool hasNext, bool markDirectory)
    {
        var lookup = hasNext ? parent.ListPath : string.Empty;
        var output = parent.OutputPath;
        _memory.Grow(TextBytes(lookup.Length));
        if (markDirectory && !output.EndsWith('/'))
            output = AppendPath(output, string.Empty, markDirectory: false);
        else
            _memory.Grow(TextBytes(output.Length));
        return new Candidate(lookup, output);
    }

    private long AddCandidate(List<Candidate> matches, Candidate match, GlobIgnorePatterns? filter)
    {
        if (filter?.Excludes(match.OutputPath, _cancellationToken) == true)
        {
            _memory.Resize(_memory.Bytes - match.PathBytes);
            return 0;
        }
        _memory.PrepareListCapacity(matches, 1);
        matches.Add(match);
        return match.PathBytes;
    }

    /// <summary>Builds the literal prefix once per spelling, before any directory lookup.</summary>
    private Candidate PreparePrefix(int end, out long pathBytes)
    {
        var text = _pattern.Pattern;
        var root = _pattern.IsAbsolute ? "/" : _directory.Path;
        var trimmed = text.AsSpan(0, end).Trim('/');
        var lookupLength = trimmed.Length;
        for (var index = 1; index < trimmed.Length; index++)
            if (trimmed[index] == '/' && trimmed[index - 1] == '/')
                lookupLength--;

        var separator = root == "/" ? string.Empty : "/";
        var hasPrefix = lookupLength != 0;
        var totalLength = hasPrefix ? checked(root.Length + separator.Length + lookupLength) : 0;
        _cancellationToken.ThrowIfCancellationRequested();
        pathBytes = checked(TextBytes(end) + TextBytes(totalLength));
        _memory.Grow(pathBytes);
        var outputPath = text[..end];
        if (!hasPrefix)
            return new Candidate(root, outputPath);

        var start = end - text.AsSpan(0, end).TrimStart('/').Length;
        var lookupPath = string.Create(totalLength, (root, separator, text.AsMemory(start, trimmed.Length)),
            static (destination, state) =>
            {
                var (root, separator, prefix) = state;
                root.CopyTo(destination);
                separator.CopyTo(destination[root.Length..]);
                CopyWithoutRepeatedSlashes(prefix.Span, destination[(root.Length + separator.Length)..]);
            });
        return new Candidate(lookupPath, outputPath);
    }

    private static void CopyWithoutRepeatedSlashes(ReadOnlySpan<char> source, Span<char> destination)
    {
        var index = 0;
        var previous = '\0';
        foreach (var character in source)
        {
            if (character != '/' || previous != '/')
                destination[index++] = character;
            previous = character;
        }
    }

    private string AppendPath(string prefix, string name, bool markDirectory)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        var separator = prefix.Length == 0 || prefix.EndsWith('/') ? string.Empty : "/";
        var suffix = markDirectory ? "/" : string.Empty;
        var length = checked(prefix.Length + separator.Length + name.Length + suffix.Length);
        _memory.Grow(TextBytes(length));
        return string.Concat(prefix, separator, name, suffix);
    }

    private static long TextBytes(int length) => length == 0 ? 0 : 32L + 2L * length;

    private readonly record struct PendingDirectory(Candidate Path, bool CanDescend);

    private readonly record struct Candidate(string ListPath, string OutputPath)
    {
        // Terminal candidates have no list path. A prefix can borrow the current directory.
        public long PathBytes => checked(TextBytes(ListPath.Length) + TextBytes(OutputPath.Length));

        public bool HasSameAppendedPrefix()
        {
            var lookup = ListPath;
            return lookup == OutputPath || OutputPath.Length == lookup.Length + 1
                && OutputPath.EndsWith('/') && !lookup.EndsWith('/')
                && OutputPath.AsSpan(0, lookup.Length).SequenceEqual(lookup);
        }
    }
}
