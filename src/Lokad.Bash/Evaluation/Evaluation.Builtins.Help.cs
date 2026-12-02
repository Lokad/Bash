using System;
using System.Collections.Generic;
using System.Text.Unicode;
using System.Threading.Tasks;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private readonly record struct HelpTopicRange(ReadOnlyMemory<byte> Topic, int Start, int Length);

    private enum BuiltinHelpFormat { Catalog, Detailed, Description, Synopsis, Manual }

    /// <summary>Prints builtin documentation through the current command's stdout and redirections.</summary>
    private async Task<EvaluationResult> EvaluateBuiltinHelpAsync(
        IReadOnlyList<ShellValue> words, EvaluationContext context, bool negated)
    {
        var command = words[0];
        var sourcePrefix = GetBuiltinDiagnosticPrefix(context);
        var descriptions = false;
        var synopses = false;
        var manual = false;
        var options = new ShortOptionCursor(words);
        while (options.TryReadFlag(out var option))
        {
            switch (option.Span[0])
            {
                case (byte)'d': descriptions = true; break;
                case (byte)'s': synopses = true; break;
                case (byte)'m': manual = true; break;
                default:
                    await WriteInvalidShortOptionUnlessStderrClosedAsync(command, ShellValue.FromText("-"),
                        option, BuiltinKind.Help, "help", sourcePrefix)
                        .ConfigureAwait(false);
                    return await FinalizeResultAsync(EvaluationResult.FromExitCode(2), negated).ConfigureAwait(false);
            }
        }
        if (options.RequestedHelp)
            return await WriteBuiltinHelpUnlessStdoutClosedAsync(command, BuiltinKind.Help, "help", negated)
                .ConfigureAwait(false);

        var firstPattern = options.ArgumentIndex;
        var catalog = firstPattern == words.Count;
        var format = descriptions ? BuiltinHelpFormat.Description : manual ? BuiltinHelpFormat.Manual
            : synopses ? BuiltinHelpFormat.Synopsis : BuiltinHelpFormat.Detailed;
        using var output = GetStdOutDescriptor().IsClosed ? null : new ByteMemoryBuilder(0, Memory.Budget);
        var matched = false;
        if (catalog)
        {
            if (output != null)
            {
                output.Append("Supported shell builtins (use help name for details):\n"u8);
                foreach (var (name, kind) in BuiltinClassification.Entries)
                    AppendTopic(name, kind, BuiltinHelpFormat.Catalog);
            }
            matched = true;
        }
        else
        {
            MemoryCapacity? patternMemory = null;
            try
            {
                HelpTopicRange? recent = null;
                HelpTopicRange? earlier = null;
                for (var index = firstPattern; index < words.Count; index++)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var topic = words[index];
                    if (recent is not { } last || !topic.Bytes.Span.SequenceEqual(last.Topic.Span))
                    {
                        if (earlier is { } other && topic.Bytes.Span.SequenceEqual(other.Topic.Span))
                            (recent, earlier) = (earlier, recent);
                        else
                        {
                            var start = output?.Length ?? 0;
                            matched |= AppendTopics(topic);
                            if (output == null && matched)
                                break;
                            earlier = recent;
                            recent = new(topic.Bytes, start, (output?.Length ?? 0) - start);
                            continue;
                        }
                    }

                    var range = recent.GetValueOrDefault();
                    if (output != null && range.Length != 0)
                    {
                        // Read the source range after the builder admits any required growth.
                        var destination = output.AppendSpan(range.Length);
                        output.ToMemory().Span.Slice(range.Start, range.Length).CopyTo(destination);
                    }
                }
            }
            finally { patternMemory?.Dispose(); }

            bool AppendTopics(ShellValue topic)
            {
                if (topic.Bytes.Span.IndexOfAny("*?[\\"u8) >= 0)
                {
                    var scratch = patternMemory ??= new MemoryCapacity(Memory.Budget, 0);
                    try
                    {
                        if (!GlobMask.AllActive.TryUnescape(topic, Memory, scratch, _cancellationToken, out var pattern, out var mask))
                            return false;
                        if (AppendUnescapedTopics(pattern, mask, scratch))
                            return true;
                    }
                    finally
                    {
                        if (scratch.Bytes != 0)
                        {
                            scratch.Resize(0);
                            scratch.TrimExcess();
                        }
                    }
                }
                return AppendLiteralTopics(topic.Bytes.Span, allowPrefix: true);
            }
        }

        if (!matched)
        {
            var topic = words[^1];
            await WriteDiagnosticUnlessStderrClosedAsync([command], [ShellValue.FromText("no help topics match `"),
                topic, ShellValue.FromText("'.  Try `help help' or `man -k "),
                topic, ShellValue.FromText("' or `info "), topic, ShellValue.FromText("'.")], scope: null, sourcePrefix)
                .ConfigureAwait(false);
            return await FinalizeResultAsync(EvaluationResult.FromExitCode(1), negated).ConfigureAwait(false);
        }
        var status = 0;
        if (output == null)
        {
            var failure = await CompleteClosedWriteAsync().ConfigureAwait(false);
            if (!catalog)
            {
                await ReportBuiltinWriteFailureAsync(command, failure, sourcePrefix)
                    .ConfigureAwait(false);
                status = 1;
            }
        }
        else if (catalog)
        {
            // Bash's topicless catalog keeps its status even if the output is rejected.
            await ExecuteWriteAsync(GetStdOutDescriptor(), output.ToMemory()).ConfigureAwait(false);
        }
        else
        {
            var result = await ExecuteWriteAsync(GetStdOutDescriptor(), output.ToMemory()).ConfigureAwait(false);
            output.Dispose();
            await ReportBuiltinWriteFailureAsync(command, result, sourcePrefix).ConfigureAwait(false);
            status = result.IsError ? 1 : 0;
        }
        return await FinalizeResultAsync(EvaluationResult.FromExitCode(status), negated).ConfigureAwait(false);

        bool AppendUnescapedTopics(ShellValue pattern, GlobMask mask, MemoryCapacity scratch)
        {
            var activity = mask.AsSpan();
            var bytes = pattern.Bytes.Span;
            // Only the original topic can be used for the prefix fallback.
            if (!mask.Memory.IsEmpty && activity.IsLiteral(bytes, _cancellationToken))
                return AppendLiteralTopics(bytes, allowPrefix: false);

            var found = false;
            var byteCharacters = !Utf8.IsValid(bytes);
            foreach (var registration in BuiltinClassification.Entries)
            {
                if (TextGlobMatcher.MatchUtf8(bytes, in activity, registration.NameBytes.Span,
                        requireEnd: true, byteCharacters, ignoreAsciiCase: false, scratch, _cancellationToken, out _) != GlobMatchResult.Match)
                    continue;
                if (output == null)
                    return true;
                AppendTopic(registration.Name, registration.Kind, format);
                found = true;
            }
            return found;
        }

        bool AppendLiteralTopics(ReadOnlySpan<byte> topic, bool allowPrefix)
        {
            // The registry is sorted ordinally and its names are ASCII.
            var entries = BuiltinClassification.Entries;
            var first = 0;
            var end = entries.Count;
            while (first < end)
            {
                var middle = first + (end - first) / 2;
                var entry = entries[middle];
                var order = entry.NameBytes.Span.SequenceCompareTo(topic);
                if (order == 0)
                {
                    AppendTopic(entry.Name, entry.Kind, format);
                    return true;
                }
                if (order < 0)
                    first = middle + 1;
                else
                    end = middle;
            }

            if (!allowPrefix)
                return false;
            if (output == null)
                return first < entries.Count && entries[first].NameBytes.Span.StartsWith(topic);

            var index = first;
            for (; index < entries.Count; index++)
            {
                var entry = entries[index];
                if (!entry.NameBytes.Span.StartsWith(topic))
                    break;
                AppendTopic(entry.Name, entry.Kind, format);
            }
            return index != first;
        }

        void AppendTopic(string name, BuiltinKind kind, BuiltinHelpFormat topicFormat)
        {
            if (output == null)
                return;

            var documentation = BuiltinDocumentation.For(kind);
            var topic = name.AsMemory();
            var newline = "\n".AsMemory();
            if (topicFormat == BuiltinHelpFormat.Description)
            {
                AppendRecord(output, [topic, " - ".AsMemory(), documentation.Summary, newline]);
                return;
            }

            var arguments = documentation.SynopsisArguments(name).AsMemory();
            var separator = arguments.IsEmpty ? default : " ".AsMemory();
            switch (topicFormat)
            {
                case BuiltinHelpFormat.Catalog:
                    AppendRecord(output, [topic, separator, arguments, newline]);
                    break;
                case BuiltinHelpFormat.Synopsis:
                    AppendRecord(output, [topic, ": ".AsMemory(), topic, separator, arguments, newline]);
                    break;
                case BuiltinHelpFormat.Manual:
                    AppendRecord(output, ["NAME\n    ".AsMemory(), topic, " - ".AsMemory(), documentation.Summary,
                        "\n\nSYNOPSIS\n    ".AsMemory(), topic, separator, arguments,
                        "\n\nDESCRIPTION\n    ".AsMemory(), documentation.Description.AsMemory(), "\n\n".AsMemory()]);
                    break;
                default:
                    AppendRecord(output, [topic, ": ".AsMemory(), topic, separator, arguments, "\n    ".AsMemory(),
                        documentation.Description.AsMemory(), newline]);
                    break;
            }
        }

        static void AppendRecord(ByteMemoryBuilder output, ReadOnlySpan<ReadOnlyMemory<char>> fragments)
        {
            var encoding = Utf8Text.StrictUtf8;
            // Admit each complete record as one append before encoding its borrowed fragments.
            var byteCount = 0;
            foreach (var fragment in fragments)
                byteCount += encoding.GetByteCount(fragment.Span);
            var destination = output.AppendSpan(byteCount);
            foreach (var fragment in fragments)
                destination = destination[encoding.GetBytes(fragment.Span, destination)..];
        }
    }
}
