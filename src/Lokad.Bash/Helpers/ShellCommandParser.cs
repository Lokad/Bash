using System;
using System.Collections.Generic;
using System.Text;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Helpers;

/// <summary>
/// Inspects commands and pipelines for display without evaluation. Flattened stages omit
/// prefix assignments and redirections; they are not executable command serialization.
/// </summary>
public static class ShellCommandParser
{
    /// <summary>
    /// Attempts to parse <paramref name="commandLine"/> as a single simple command
    /// for display, excluding pipes, sub-commands, and command or process substitutions in words.
    /// </summary>
    /// <param name="commandLine">The raw shell command line to parse.</param>
    /// <returns>
    /// The command name and argument list if the command is a single simple command
    /// with UTF-8 words containing no command or process substitutions; <c>null</c> otherwise.
    /// </returns>
    /// <exception cref="EncoderFallbackException">The command line has malformed UTF-16 and its length does not already exceed the source limit.</exception>
    public static (string Name, IReadOnlyList<string> Arguments)? TryParse(string commandLine)
    {
        if (!Parser.TryParseDisplay(commandLine, out var script, out _))
            return null;

        if (script.Commands.Count != 1)
            return null;

        if (script.Commands[0] is not SimpleCommand simple)
            return null;

        return TryFlattenSimpleCommand(simple, out var result) ? result : null;
    }

    /// <summary>
    /// Attempts to parse <paramref name="commandLine"/> as a single simple command or a plain,
    /// left-associative pipeline of simple commands (segments joined by <c>|</c>), with no
    /// sequences, subshells, negation, or command or process substitutions in words. For display only.
    /// </summary>
    /// <param name="commandLine">The raw shell command line to parse.</param>
    /// <returns>
    /// The pipeline stages in left-to-right order, each as a command name and unquoted argument
    /// list; <c>null</c> if the command line isn't a single simple command or plain pipeline
    /// of simple commands with UTF-8 arguments.
    /// </returns>
    /// <exception cref="EncoderFallbackException">The command line has malformed UTF-16 and its length does not already exceed the source limit.</exception>
    public static IReadOnlyList<(string Name, IReadOnlyList<string> Arguments)>? TryParsePipeline(string commandLine)
    {
        if (!Parser.TryParseDisplay(commandLine, out var script, out _))
            return null;

        if (script.Commands.Count != 1)
            return null;

        return TryFlattenPipeline(script.Commands[0]);
    }

    /// <summary>
    /// Parses a chain for display, retaining each pipeline's own source text across
    /// <c>;</c>, newline, <c>&amp;&amp;</c>, and <c>||</c> boundaries. This does not
    /// evaluate conditional operators or imply that every displayed segment executes.
    /// </summary>
    /// <returns>
    /// Ordered segments with flattened simple pipeline stages where possible. Valid
    /// compound commands and substitutions retain their source but have null stages;
    /// headers sharing pending here-document bodies form one unflattened segment.
    /// Invalid shell syntax and input exceeding the parser's source limit return null for the whole chain.
    /// </returns>
    /// <exception cref="EncoderFallbackException">The command line has malformed UTF-16 and its length does not already exceed the source limit.</exception>
    public static IReadOnlyList<ShellCommandChainSegment>? TryParseChain(string commandLine)
    {
        if (string.IsNullOrEmpty(commandLine))
            return Array.Empty<ShellCommandChainSegment>();
        if (!Parser.TryMeasureTextSource(commandLine, out var byteCount))
            return null;

        // Token source ranges survive speculative lookahead and pushback. Reuse the
        // grammar's quote, expansion, comment, group, and heredoc handling instead of
        // maintaining a second character walker or reparsing each sliced pipeline.
        var source = ShellSource.FromMeasuredText(commandLine, byteCount);
        var scanContext = new ShellScanContext { ScriptInput = source, LegacyOrigin = LegacySubstitutionOrigin.Script, DisplayOnly = true };
        using var tokenizer = new Tokenizer(source, 0, scanContext);
        var result = new List<ShellCommandChainSegment>();
        var start = 0;
        var requiresCommand = false;
        var pipelines = 0;
        ICommand? singlePipeline = null;
        while (true)
        {
            if (!tokenizer.TryPeekToken(out var next, out _))
                return null;
            if (next.Kind == TokenKind.Newline)
            {
                if (pipelines != 0 && !requiresCommand)
                    AddSegment(next.Source.Start.Value);
                tokenizer.NextTokenCore();
                if (pipelines == 0)
                    start = next.Source.End.Value;
                continue;
            }

            if (next.Kind == TokenKind.Semicolon)
                return null;

            if (next.Kind == TokenKind.EndOfInput)
                return requiresCommand ? null : result;

            if (!Parser.TryParsePipeline(tokenizer, out var command, out _) || command is null)
                return null;

            singlePipeline = ++pipelines == 1 ? command : null;

            if (!tokenizer.TryPeekToken(out var boundary, out _))
                return null;
            if (boundary.Kind is not (TokenKind.Newline or TokenKind.Semicolon or TokenKind.ListOperator or TokenKind.EndOfInput))
                return null;

            // Keep the whole source region until its pending bodies have been consumed.
            // Splitting earlier would attach those bodies to an unrelated later command.
            if (!tokenizer.HasPendingHereDocumentRegion(boundary))
                AddSegment(boundary.Source.Start.Value);

            if (boundary.Kind == TokenKind.EndOfInput)
                return result;

            tokenizer.NextTokenCore();
            if (pipelines == 0)
                start = boundary.Source.End.Value;
            requiresCommand = boundary.Kind == TokenKind.ListOperator;
        }

        void AddSegment(int end)
        {
            // Pending here-documents can make several headers share one source segment.
            var stages = singlePipeline == null ? null : TryFlattenPipeline(singlePipeline);
            var text = source.Slice(start, end - start).AsSpan().Trim(" \t\n"u8);
            result.Add(new ShellCommandChainSegment(Utf8Text.StrictUtf8.GetString(text), stages));
            pipelines = 0;
            singlePipeline = null;
        }
    }

    /// <summary>
    /// Flattens a left-associative <c>|</c>-pipeline of simple commands into ordered stages.
    /// Returns <c>null</c> for anything else (negation, <c>|&amp;</c>, subshells, control structures).
    /// </summary>
    private static IReadOnlyList<(string Name, IReadOnlyList<string> Arguments)>? TryFlattenPipeline(ICommand command)
    {
        // Check the whole left spine before projecting any words.
        var first = command;
        var count = 1;
        while (first is PipelineCommand pipeline)
        {
            if (pipeline is not { Operator: PipelineOperator.Pipe, Negated: false, Right: SimpleCommand { Words.Count: > 0 } })
                return null;
            first = pipeline.Left;
            count++;
        }

        if (first is not SimpleCommand simple || !TryFlattenSimpleCommand(simple, out var firstStage))
            return null;
        if (count == 1)
            return [firstStage];

        var stages = new (string Name, IReadOnlyList<string> Arguments)[count];
        stages[0] = firstStage;
        for (var index = count - 1; command is PipelineCommand pipeline; index--)
        {
            if (!TryFlattenSimpleCommand((SimpleCommand)pipeline.Right, out stages[index]))
                return null;
            command = pipeline.Left;
        }
        return stages;
    }

    /// <summary>
    /// Flattens a simple command's words to a name and unquoted argument list, ignoring
    /// prefix assignments and redirections. Compound operands retain every item in an
    /// unquoted display form, not syntax intended for execution.
    /// </summary>
    private static bool TryFlattenSimpleCommand(SimpleCommand simple, out (string Name, IReadOnlyList<string> Arguments) result)
    {
        result = default;
        if (simple.Words.Count == 0 || !TryFlattenCommandWord(simple.Words[0], out var name))
            return false;
        if (simple.Words.Count == 1)
        {
            result = (name, Array.Empty<string>());
            return true;
        }

        var arguments = new List<string>(simple.Words.Count - 1);
        for (var index = 1; index < simple.Words.Count; index++)
        {
            if (!TryFlattenCommandWord(simple.Words[index], out var argument))
                return false;
            arguments.Add(argument);
        }

        result = (name, arguments);
        return true;

        bool TryFlattenCommandWord(Word word, out string text)
        {
            if (!simple.DeclarationAssignments.TryGetValue(word, out var assignment)
                || assignment.ArrayValues is not { } items)
                return TryFlattenWord(word, out text);

            using var compound = ByteMemoryBuilder.CreateUnaccounted(0);
            text = "";
            if (!TryAppendWord(word))
                return false;
            compound.Append((byte)'(');
            for (var index = 0; index < items.Count; index++)
            {
                if (index != 0)
                    compound.Append((byte)' ');
                if (!TryAppendWord(items[index].Word))
                    return false;
            }
            compound.Append((byte)')');
            // ASCII separators prevent incomplete UTF-8 from joining across words.
            return ShellValue.FromBytes(compound.ToMemory()).TryGetUtf8Text(out text);

            bool TryAppendWord(Word item)
            {
                foreach (var part in item.Parts)
                {
                    if (!TryGetDisplayPart(part, out var value))
                        return false;
                    compound.Append(value.Bytes);
                }
                return true;
            }
        }
    }

    /// <summary>
    /// Flattens a word to its unquoted string value.
    /// Returns false for substitutions, malformed nested expansion or a non-UTF-8 result.
    /// </summary>
    private static bool TryFlattenWord(Word word, out string result)
    {
        var first = ShellValue.Empty;
        ByteMemoryBuilder? joined = null;
        foreach (var part in word.Parts)
        {
            if (!TryGetDisplayPart(part, out var value))
            {
                result = "";
                return false;
            }
            if (value.IsEmpty)
                continue;
            if (joined != null)
                joined.Append(value.Bytes);
            else if (first.IsEmpty)
                first = value;
            else
                joined = ByteMemoryBuilder.CreateUnaccounted(0).Append(first.Bytes).Append(value.Bytes);
        }
        return (joined == null ? first : ShellValue.FromBytes(joined.ToMemory())).TryGetUtf8Text(out result);
    }

    private static bool TryGetDisplayPart(WordPart part, out ShellValue value)
    {
        if (part.Kind is WordPartKind.CommandSubstitution or WordPartKind.CommandSubstitutionQuoted or WordPartKind.ProcessSubstitution
            || part.Kind is (WordPartKind.Unquoted or WordPartKind.DoubleQuoted)
                && (part is not SourceWordPart source || ContainsNestedCommandSubstitutionOrMalformedExpansion(source)))
        {
            value = default;
            return false;
        }
        value = part.GetUnexpandedValue();
        return true;

        static bool ContainsNestedCommandSubstitutionOrMalformedExpansion(SourceWordPart source)
        {
            var text = source.Source;
            var bytes = text.AsSpan();
            for (var index = source.GetDisplayCheckedPrefixLength(); index < bytes.Length; index++)
            {
                // A continuation before the opener does not affect its classification.
                // The scanners still handle continuations within the opener.
                var next = bytes[index..].IndexOfAny((byte)'$', (byte)'`');
                if (next < 0)
                    break;
                index += next;
                if (bytes[index] == (byte)'`')
                    return true;
                // Ordinary dollar parameters need none of the nested expansion scanners.
                if (index + 1 == bytes.Length
                    || bytes[index + 1] is not ((byte)'(' or (byte)'[' or (byte)'{' or (byte)'\\'))
                    continue;

                if (ArithmeticExpansionScanner.HasPrefix(text, index))
                {
                    if (source.TryGetDisplayArithmeticEnd(index, out var checkedEnd))
                    {
                        index = checkedEnd;
                        continue;
                    }

                    if (ArithmeticExpansionScanner.ScanShape(new ShellScanContext(), text, index, out var arithmetic,
                            trackIncompleteDelimiter: false)
                        != ShellScanStatus.Complete || arithmetic.ContainsCommandSubstitution)
                        return true;

                    index = arithmetic.EndIndex;
                    continue;
                }

                if (BracedParameterScanner.HasPrefix(text, index))
                {
                    if (BracedParameterScanner.Scan(text, index, out var endIndex, out _, out var containsCommandSubstitution)
                        != BracedParameterScanStatus.Found || containsCommandSubstitution)
                        return true;

                    index = endIndex;
                    continue;
                }

                if (CommandSubstitutionScanner.HasPrefix(text, index))
                    return true;
            }

            return false;
        }
    }
}
