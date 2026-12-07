using System;
using System.Threading;

namespace Lokad.Bash.Syntax;

/// <summary>Retains executable bytes and any tree already built to locate their closing delimiter.</summary>
internal abstract record CommandSubstitutionSyntax(ShellSource Source)
{
    /// <summary>A parenthesized body parsed by the delimiter grammar, including completed here-documents.</summary>
    internal sealed record Parsed : CommandSubstitutionSyntax
    {
        [Flags]
        private enum ExecutionTraits : byte
        {
            None = 0,
            PreserveAdjacentOpening = 1,
            ReadInputInCaller = 2,
            ExtendedQuoteMarker = 4,
            ExtendedQuoteMarkerClassified = 8,
        }

        private readonly SimpleCommand? _terminalInput;
        private readonly ExecutionTraits _traits;

        internal Parsed(ShellSource source, ParsedScript script, SubstitutionSyntaxFailure failure,
            bool preserveAdjacentOpening, SourceSpelling? adjacentSpelling = null) : base(source)
        {
            Script = script;
            Failure = failure;
            AdjacentSpelling = adjacentSpelling;
            _traits = preserveAdjacentOpening ? ExecutionTraits.PreserveAdjacentOpening : ExecutionTraits.None;
            var (input, readInCaller) = ClassifyRenderedInput(script, CancellationToken.None);
            _terminalInput = input;
            if (readInCaller)
                _traits |= ExecutionTraits.ReadInputInCaller;
            if (script.ExtendedQuotesDisabled && !HasRereadSpelling)
            {
                _traits |= ExecutionTraits.ExtendedQuoteMarkerClassified;
                if (ShellSourceCursor.FindLastExtendedQuoteMarker(source.AsSpan(), CancellationToken.None) >= 0)
                    _traits |= ExecutionTraits.ExtendedQuoteMarker;
            }
        }

        private Parsed(Parsed original) : base(original)
        {
            Script = original.Script;
            Failure = original.Failure;
            AdjacentSpelling = original.AdjacentSpelling;
            _terminalInput = original._terminalInput;
            // A record copy can replace the inherited Source, while keeping the same executable tree.
            _traits = original._traits & (ExecutionTraits.PreserveAdjacentOpening | ExecutionTraits.ReadInputInCaller);
        }

        internal ParsedScript Script { get; }
        internal SubstitutionSyntaxFailure Failure { get; }
        internal bool PreserveAdjacentOpening => (_traits & ExecutionTraits.PreserveAdjacentOpening) != 0;
        internal SourceSpelling? AdjacentSpelling { get; }

        public void Deconstruct(out ShellSource source, out ParsedScript script, out SubstitutionSyntaxFailure failure,
            out bool preserveAdjacentOpening) =>
            (source, script, failure, preserveAdjacentOpening) = (Source, Script, Failure, PreserveAdjacentOpening);

        internal bool CanRenderBody => Failure == SubstitutionSyntaxFailure.None && !PreserveAdjacentOpening;
        internal bool CanDisplayBody => !PreserveAdjacentOpening && Failure is SubstitutionSyntaxFailure.None
            or SubstitutionSyntaxFailure.HereDocumentSeparator or SubstitutionSyntaxFailure.NestedHereDocumentSeparator;
        internal bool HasRejectedDisplaySpelling => (Failure is SubstitutionSyntaxFailure.HereDocumentSeparator
            or SubstitutionSyntaxFailure.NestedHereDocumentSeparator) && (CanDisplayBody || AdjacentSpelling != null);
        internal bool HasDiagnosticSpelling => HasRejectedDisplaySpelling
            || Failure is SubstitutionSyntaxFailure.MissingPipelinePrefixCommand or SubstitutionSyntaxFailure.NestedPipelinePrefixCommand;
        internal bool HasDecodedNulWord => Script.HasDecodedNulWord || Script.TruncatedAdjacentDelimiter != '\0';

        private bool HasRereadSpelling => Script.HasReadAheadHereDocuments
            || Script.AuthoredCaptureCommands != null || AdjacentSpelling.HasValue;

        internal (SimpleCommand? Input, bool ReadInCaller) SelectPreparedInput(CancellationToken cancellationToken)
        {
            if (_terminalInput != null)
                cancellationToken.ThrowIfCancellationRequested();
            return (_terminalInput, (_traits & ExecutionTraits.ReadInputInCaller) != 0);
        }

        internal bool MayNeedExtendedQuoteReread(CancellationToken cancellationToken)
        {
            if (HasRereadSpelling)
                return true;
            if ((_traits & ExecutionTraits.ExtendedQuoteMarkerClassified) == 0)
                return ShellSourceCursor.FindLastExtendedQuoteMarker(Source.AsSpan(), cancellationToken) >= 0;
            if (!Source.IsEmpty)
                cancellationToken.ThrowIfCancellationRequested();
            return (_traits & ExecutionTraits.ExtendedQuoteMarker) != 0;
        }

        public bool Equals(Parsed? other) => other != null && base.Equals(other)
            && ReferenceEquals(Script, other.Script) && Failure == other.Failure
            && PreserveAdjacentOpening == other.PreserveAdjacentOpening && AdjacentSpelling == other.AdjacentSpelling;

        public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), Script, Failure,
            PreserveAdjacentOpening, AdjacentSpelling);
    }

    internal static (SimpleCommand? Input, bool ReadInCaller) ClassifyRenderedInput(ParsedScript parsed,
        CancellationToken cancellationToken)
    {
        if (parsed.Commands is not [var first] || SelectTerminalInput(first, rendered: true) is not { } input)
            return default;

        // The renderer prints a simple command's words and assignments before its redirects.
        for (;;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (first is ListCommand connected)
                first = connected.Left;
            else if (first is PipelineCommand { Negated: false } pipeline)
                first = pipeline.Left;
            else
                break;
        }
        var readInCaller = first is SimpleCommand
        {
            Assignments.Count: 0, Words.Count: 0,
            Redirections: [{ Kind: RedirectionKind.Input, FileDescriptor: null or 0, VariableName.Length: 0 }, ..]
        };
        return (input, readInCaller);
    }

    internal static SimpleCommand? SelectTerminalInput(ICommand first, bool rendered)
    {
        if (first is not ListCommand list)
            return SelectInputCommand(first);
        // The redirection must be the only command in the final reader unit.
        return list.Operator == ListOperator.Sequence && (list.HasNewlineConnector || !rendered && list.StartsCommandUnit)
            ? SelectInputCommand(list.Right) : null;
    }

    internal static SimpleCommand? SelectInputCommand(ICommand command)
    {
        while (command is NegatedCommand negated)
            command = negated.Inner;
        return command is SimpleCommand
        {
            Assignments.Count: 0, Words.Count: 0,
            Redirections: [{ Kind: RedirectionKind.Input, FileDescriptor: null or 0, VariableName.Length: 0 }]
        } input ? input : null;
    }

    /// <summary>Legacy executable bytes and their original delimiters/escapes, validated only when reached.</summary>
    internal sealed record Legacy(ShellSource Source, ShellSource Spelling, LegacySubstitutionOrigin Origin)
        : CommandSubstitutionSyntax(Source)
    {
        internal bool HasAuthoredHereDocumentSpelling { get; init; }
        internal int RemovedLineContinuations { get; init; }
        internal LegacyQuoteMode QuoteMode { get; init; }
    }

    /// <summary>Bytes still requiring execution-time parsing, including unfinished here-documents.</summary>
    internal sealed record Deferred(ShellSource Source) : CommandSubstitutionSyntax(Source)
    {
        /// <summary>Warnings from locating the closer during here-document expansion.</summary>
        internal IReadOnlyList<HereDocumentWarning>? ReadWarnings { get; init; }
    }

    /// <summary>Balanced adjacent subshell spelling to parse in complete units when reached.</summary>
    internal sealed record AdjacentSubshell(ShellSource Source) : CommandSubstitutionSyntax(Source)
    {
        internal bool MissingReachedParenthesis { get; init; }
    }

    /// <summary>Reached input to execute in complete units after a recoverable prompt scan error.</summary>
    internal sealed record Recovered(ShellSource Source) : CommandSubstitutionSyntax(Source);
}

/// <summary>Known syntax failures when Bash rereads the spelling of a parsed substitution.</summary>
internal enum SubstitutionSyntaxFailure
{
    None,
    MissingPipelinePrefixCommand,
    NestedPipelinePrefixCommand,
    AdjacentNestedSyntax,
    NestedSyntax,
    HereDocumentSeparator,
    NestedHereDocumentSeparator,
}

/// <summary>Identifies which legacy bytes can be owned with the surrounding syntax.</summary>
internal enum LegacySubstitutionOrigin { Temporary, Script, HereDocument }

/// <summary>Distinguishes decoded backtick bodies when enclosing double quotes affect their escapes.</summary>
internal enum LegacyQuoteMode { NoEscapedQuote, Unquoted, DoubleQuoted }
