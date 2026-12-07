using System;
using System.Collections.Generic;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Syntax;

internal readonly record struct HereDocumentWarning(int Line, ShellSource Delimiter)
{
    internal int ReaderLine { get; init; }
    internal int PendingCaptureDocuments { get; init; }
    // Absolute offset at which the reader reports this diagnostic, or zero for a detached source.
    internal int SourceEchoOffset { get; init; }
}

/// <summary>
/// Collects bodies in lexical order at a physical newline, independently of command boundaries.
/// Replaces provisional redirections before publishing the AST; constructor inputs stay untouched.
/// </summary>
internal sealed class HereDocumentReader
{
    private readonly Queue<Redirection> _pending = new();
    private readonly Dictionary<Redirection, Redirection> _completed = new();
    private List<HereDocumentWarning>? _warnings;

    internal bool HasPending => _pending.Count != 0;
    internal int PendingCount => _pending.Count;
    internal IReadOnlyList<HereDocumentWarning>? Warnings => _warnings;
    internal IReadOnlyList<HereDocumentWarning>? TakeWarnings()
    {
        var warnings = _warnings;
        _warnings = null;
        return warnings;
    }

    internal void Enqueue(Redirection redirection) => _pending.Enqueue(redirection);

    internal bool TryReadBodies(Tokenizer tokenizer) => TryReadBodies(tokenizer, out _);

    /// <summary>Collects bodies and returns the physical LFs consumed, including delimiter lines.</summary>
    internal bool TryReadBodies(Tokenizer tokenizer, out int lineFeeds)
    {
        lineFeeds = 0;
        var eofLineAdvance = tokenizer.HereDocumentHeaderLineAdvance;
        while (_pending.TryDequeue(out var redirection))
        {
            var memory = tokenizer.ScanContext.SyntaxMemory;
            bool allowExpansion;
            ShellSource delimiter;
            ByteMemoryBuilder? scratch = null;
            if (redirection.DelimiterSyntax is { } syntax)
            {
                allowExpansion = syntax.AllowsExpansion;
                delimiter = syntax.Value;
            }
            else delimiter = GetHereDocumentDelimiter(redirection.Target, memory, out allowExpansion, out scratch);
            ShellSource content;
            using (scratch)
            {
                var bodyStart = tokenizer.Position;
                var documentLineAdvance = eofLineAdvance;
                var complete = tokenizer.TryReadHereDocument(delimiter, redirection.Kind == RedirectionKind.HereDocumentStripTabs,
                    joinContinuations: allowExpansion, out content, out var continuedFinalLine, out var documentLineFeeds);
                tokenizer.RecordCaptureDocumentRead(bodyStart);
                lineFeeds += documentLineFeeds;
                if (continuedFinalLine)
                    eofLineAdvance = 1;
                if (!complete)
                {
                    if (!tokenizer.AllowEofHereDocuments)
                        return false;

                    if (_warnings == null)
                    {
                        memory?.Grow(32);
                        _warnings = [];
                    }
                    memory?.PrepareListCapacity(_warnings, 1);
                    // The reader starts after the header LF or the previous delimiter line.
                    var documentLine = tokenizer.GetHereDocumentWarningLine(Math.Max(0, bodyStart - 1)) + documentLineAdvance;
                    var readerLine = tokenizer.GetHereDocumentWarningLine(Math.Max(0, tokenizer.Position - 1)) + eofLineAdvance;
                    if (scratch is not null)
                        delimiter = ShellSource.FromBytes(scratch.DetachSnapshot());
                    _warnings.Add(new HereDocumentWarning(documentLine, delimiter)
                    {
                        ReaderLine = readerLine,
                        SourceEchoOffset = tokenizer.GetScriptReadOffset()
                    });
                }
            }
            var kind = allowExpansion ? WordPartKind.HereDocument : WordPartKind.SingleQuoted;
            _completed.Add(redirection, new Redirection(redirection.Kind, redirection.FileDescriptor,
                new Word([WordPart.FromSource(kind, content, tokenizer.ScanContext.SyntaxMemory)]), redirection.VariableName,
                redirection.Target, redirection.DescriptorTarget, tokenizer.ScanContext.SyntaxMemory)
            {
                DelimiterSyntax = redirection.DelimiterSyntax
            });
        }
        return true;
    }

    /// <summary>Borrows one part or joins multiple parts in caller-owned scratch.</summary>
    internal static ShellSource GetHereDocumentDelimiter(Word word, MemoryCapacity? memory, out bool allowExpansion,
        out ByteMemoryBuilder? scratch)
    {
        scratch = null;
        if (word.Parts is [var single])
        {
            // The delimiter word already owns the bytes used by the reader and formatter.
            allowExpansion = single.Kind == WordPartKind.Unquoted;
            return ShellSource.FromBytes(single.GetUnexpandedValue().Bytes);
        }

        allowExpansion = true;
        var builder = ByteMemoryBuilder.CreateForPublication(0, memory);
        try
        {
            foreach (var part in word.Parts)
            {
                if (part.Kind != WordPartKind.Unquoted)
                    allowExpansion = false;

                builder.Append(part.GetUnexpandedValue().Bytes);
            }
            scratch = builder;
            return ShellSource.FromBytes(builder.ToMemory());
        }
        catch
        {
            builder.Dispose();
            throw;
        }
    }

    /// <summary>Rebuilds only changed nodes, without recursive traversal of left-associated command lists.</summary>
    internal ICommand Complete(ICommand root, CommandLocations? locations, IMemoryBudget? budget)
    {
        if (_completed.Count == 0) return root;

        using var scratch = budget == null ? null : new MemoryCapacity(budget, 0);
        var traversal = new CompletionTraversal(scratch);
        traversal.Push(root, false);
        while (traversal.Work.Count != 0)
        {
            var (command, visited) = traversal.Work[^1];
            traversal.Work.RemoveAt(traversal.Work.Count - 1);
            if (!visited)
                traversal.Push(command, true);

            var result = command switch
            {
                SimpleCommand simple when visited && ReplaceRedirections(simple.Redirections) is { } redirections =>
                    simple with { Redirections = redirections },
                ListCommand list when traversal.MapPair(list.Left, list.Right, visited, out var left, out var right) =>
                    list with { Left = left, Right = right },
                PipelineCommand pipe when traversal.MapPair(pipe.Left, pipe.Right, visited, out var left, out var right) =>
                    pipe with { Left = left, Right = right },
                GroupCommand group when traversal.MapChild(group.Body, visited, out var body) => group with { Body = body },
                SubshellCommand subshell when traversal.MapChild(subshell.Body, visited, out var body) =>
                    subshell with { Body = body, AuthoredTimingPortable = subshell.AuthoredTimingPortable },
                RedirectedCommand redirected => ReplaceRedirected(redirected, visited),
                NegatedCommand negated when traversal.MapChild(negated.Inner, visited, out var inner) => negated with { Inner = inner },
                TimedCommand timed when traversal.MapChild(timed.Inner, visited, out var inner) => timed with { Inner = inner },
                FunctionDefinition function when traversal.MapChild(function.Body, visited, out var body) => function with { Body = body },
                ForCommand loop when traversal.MapChild(loop.Body, visited, out var body) => loop with { Body = body },
                ArithmeticForCommand loop when traversal.MapChild(loop.Body, visited, out var body) => loop with { Body = body },
                WhileCommand loop when traversal.MapPair(loop.Condition, loop.Body, visited, out var condition, out var body) =>
                    loop with { Condition = condition, Body = body },
                UntilCommand loop when traversal.MapPair(loop.Condition, loop.Body, visited, out var condition, out var body) =>
                    loop with { Condition = condition, Body = body },
                IfCommand conditional => ReplaceIf(conditional, visited),
                CaseCommand selection when ReplaceItems(selection.Items, (Traversal: traversal, Visited: visited), static (item, state) =>
                    state.Traversal.MapChild(item.Body, state.Visited, out var body)
                    ? new CaseItem(item.Patterns, body) { Continuation = item.Continuation }
                    : item) is { } items => selection with { Items = items },
                _ => command
            };
            if (!ReferenceEquals(result, command))
            {
                // Two references, hash and chain fields, bucket storage and alignment.
                scratch?.PrepareDictionaryCapacity(traversal.Replacements, bytesPerEntry: 32);
                traversal.Replacements.Add(command, result);
            }
        }
        // Publish location changes once all scratch growth has succeeded.
        if (locations != null)
            foreach (var replacement in traversal.Replacements)
                locations.Replace(replacement.Key, replacement.Value);
        return traversal.Replacements.TryGetValue(root, out var replacementRoot) ? replacementRoot : root;

        IReadOnlyList<Redirection>? ReplaceRedirections(IReadOnlyList<Redirection> redirections) =>
            ReplaceItems(redirections, _completed, static (redirection, completed) =>
                completed.TryGetValue(redirection, out var replacement) ? replacement : redirection);

        ICommand ReplaceRedirected(RedirectedCommand command, bool visited)
        {
            var redirections = visited ? ReplaceRedirections(command.Redirections) : null;
            var bodyChanged = traversal.MapChild(command.Body, visited, out var body);
            return redirections != null || bodyChanged
                ? command with { Body = body, Redirections = redirections ?? command.Redirections }
                : command;
        }

        ICommand ReplaceIf(IfCommand command, bool visited)
        {
            var branchChanged = traversal.MapPair(command.Condition, command.ThenBody, visited, out var condition, out var thenBody);
            var clauses = ReplaceItems(command.ElifClauses, (Traversal: traversal, Visited: visited), static (clause, state) =>
            {
                return state.Traversal.MapPair(clause.Condition, clause.Body, state.Visited, out var condition, out var body)
                    ? new ElifClause(condition, body)
                    : clause;
            });
            ICommand? elseBody = null;
            var elseChanged = command.ElseBody is { } body && traversal.MapChild(body, visited, out elseBody);
            return clauses != null || branchChanged || elseChanged
                ? command with { Condition = condition, ThenBody = thenBody,
                    ElifClauses = clauses ?? command.ElifClauses, ElseBody = elseBody }
                : command;
        }

        static IReadOnlyList<T>? ReplaceItems<T, TState>(IReadOnlyList<T> items, TState state, Func<T, TState, T> replace)
            where T : class
        {
            List<T>? result = null;
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                var replacement = replace(item, state);
                if (!ReferenceEquals(replacement, item))
                {
                    if (result == null)
                    {
                        result = new List<T>(items.Count);
                        for (var previous = 0; previous < index; previous++) result.Add(items[previous]);
                    }
                    result.Add(replacement);
                }
                else result?.Add(item);
            }
            return result;
        }
    }

    private readonly struct CompletionTraversal(MemoryCapacity? scratch)
    {
        internal List<(ICommand Command, bool Visited)> Work { get; } = [];
        internal Dictionary<ICommand, ICommand> Replacements { get; } = new(ReferenceEqualityComparer.Instance);

        internal void Push(ICommand command, bool visited)
        {
            scratch?.PrepareListCapacity(Work, 1);
            Work.Add((command, visited));
        }

        // Discover the child at this position on the first visit and replace it on the return visit.
        internal bool MapChild(ICommand child, bool visited, out ICommand replacement)
        {
            if (!visited)
                Push(child, false);
            else if (Replacements.TryGetValue(child, out var changed))
            {
                replacement = changed;
                return true;
            }
            replacement = child;
            return false;
        }

        internal bool MapPair(ICommand first, ICommand second, bool visited, out ICommand newFirst, out ICommand newSecond)
        {
            var firstChanged = MapChild(first, visited, out newFirst);
            var secondChanged = MapChild(second, visited, out newSecond);
            return firstChanged || secondChanged;
        }
    }
}
