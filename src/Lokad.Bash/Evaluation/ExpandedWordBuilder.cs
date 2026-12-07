using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using Lokad.Bash.Commands;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using static Lokad.Bash.Evaluation.CaseQuoting;

namespace Lokad.Bash.Evaluation;

/// <summary>Controls whether expansion preserves quoted aggregate fields.</summary>
internal enum ExpansionQuoteContext
{
    Unquoted,
    DoubleQuoted,
    HereDocument,
}

internal enum HereDocumentJoin
{
    At,
    PositionalStar,
    SpaceBetweenProtectedValues,
    UnprotectedIfs,
    IfsBetweenProtectedValues,
}

internal enum ParameterFieldJoin { Default, IfsOrSpace, Space, AssignmentSpace, SpaceWithEmptyIfs, QuotedAtAssignment }

internal enum AtFieldSource { Other, Array, Positional, UnbracedPositional, Projected }

internal enum CasePatternOperand { None, SelectFields, PreserveQuotedNulls }

[Flags]
internal enum CaseQuoteBytes : byte
{
    None, Escape = 1, Null = 2, Captured = 4, Expansion = 8, ProtectSpace = 16, OperandField = 32,
    ReleaseSpaceProtectionOnRefresh = 64,
}

internal static class CaseQuoting
{
    internal const byte CaseQuoteEscape = ShellEscapeDecoder.QuoteEscape;
    internal const byte CaseQuoteNull = ShellEscapeDecoder.QuoteNull;

    internal static CaseQuoteBytes GetCaseQuoteBytes(ReadOnlySpan<byte> bytes)
    {
        var first = bytes.IndexOfAny(CaseQuoteEscape, CaseQuoteNull);
        if (first < 0)
            return CaseQuoteBytes.None;
        var rest = bytes[(first + 1)..];
        if (bytes[first] == CaseQuoteEscape)
            return rest.Contains(CaseQuoteNull) ? CaseQuoteBytes.Escape | CaseQuoteBytes.Null : CaseQuoteBytes.Escape;
        return rest.Contains(CaseQuoteEscape) ? CaseQuoteBytes.Escape | CaseQuoteBytes.Null : CaseQuoteBytes.Null;
    }
}

/// <summary>Controls whether an unquoted positional star selects spaces with empty IFS.</summary>
internal enum PositionalStarSplit { Default, WhenPresent, EvenWhenEmpty }

internal enum SliceQuoteRemoval { Assignment, PrefixedAssignment, SplitOnSpaces, SplitFields }
internal enum CommandSliceSplit { Ifs, IfsOrSpaces, Spaces }

/// <summary>Controls aggregate handling and operand syntax for values, diagnostics and arithmetic.</summary>
internal enum ExpansionPurpose
{
    Normal,
    Scalar,
    CaseSubject,
    ConditionalScalar,
    ConditionalPattern,
    CasePattern,
    ParameterReplacement,
    Assignment,
    AssociativeCompound,
    IndexedCompound,
    IndexedCompoundOperand,
    CompoundPrefix,
    ErrorMessage,
    Arithmetic,
    ArithmeticSource,
}

/// <summary>Controls empty unquoted substitutions while collecting unsplit operands.</summary>
internal enum ImplicitEmptyPolicy
{
    Preserve,
    PreserveAggregate,
    Remove,
}

/// <summary>Records the starting IFS mode of an unquoted default or alternate operand.</summary>
internal enum ParameterOperandFields : byte { Default, Unquoted, UnquotedWithEmptyIfs }

/// <summary>Assembles word bytes and their provenance before applying IFS boundaries.</summary>
internal sealed class ExpandedWordBuilder
{
    private const int UntrackedSourceSeparators = 0;
    private const int EmptySourceSeparators = -1;
    private const int DefaultSourceSeparators = -2;
    private const int QuoteChunkSize = 256;

    private static readonly ShellValue Space = ShellValue.FromText(" ");
    private static readonly ShellValue SliceQuoteEscape = ShellValue.FromByte(CaseQuoteEscape);
    private static readonly ShellValue QuotedNullByte = ShellValue.FromText("\u007f");
    private static readonly SearchValues<byte> HereDocumentPunctuation = SearchValues.Create(":~=<>[\"'"u8);
    private static readonly SearchValues<byte> HereDocumentPunctuationWithoutColon = SearchValues.Create("~=<>[\"'"u8);
    private static readonly SearchValues<byte> HereDocumentPunctuationWithoutEquals = SearchValues.Create(":~<>[\"'"u8);
    private static readonly SearchValues<byte> HereDocumentPunctuationWithoutAssignmentSeparators = SearchValues.Create("~<>[\"'"u8);
    private static readonly ExpandedWord QuotedNullField =
        new([new ExpandedSegment(QuotedNullByte, isGlobQuoted: true)]);
    private static readonly ExpandedWord CaseQuotedNullField =
        new([new ExpandedSegment(QuotedNullByte, isGlobQuoted: true) { IsCaseQuotedNull = true }]);
    private readonly Variables _variables;
    private readonly EvaluationMemory _memory;
    private readonly MemoryCapacity _storage;
    private readonly CancellationToken _cancellationToken;
    private readonly bool _casePatternStartsWithEmptyIfs;
    private readonly List<InputWord> _words = [];
    private List<FieldSeparators.ByteMembership>? _sourceSeparators;
    private InputWord _current;
    private DoubleQuoteState _doubleQuote;
    private WordCursor _doubleQuoteStart;
    private bool _doubleQuoteFirstEmptyField;
    private bool _doubleQuoteHasAggregate;
    private bool _doubleQuoteHasControlAggregate;
    private bool _doubleQuoteHasEncodedExpansion;
    private bool _doubleQuoteHasNumber;
    private bool _hereDocumentHasAt;
    private int _hereDocumentAtCount;
    private int _hereDocumentEncodedAtCount;
    private int _hereDocumentNumberCount;
    private int _hereDocumentRawStarCount;
    private SegmentBuilder? _hereDocumentSpare;
    private bool _casePatternHasAt;
    private bool _casePatternHasRawQuoteBytes;
    private bool _hasQuotedAggregate;
    private bool _hasNormalQuotedAggregate;
    private bool _hasControlQuotedAggregate;
    private bool _hasScalarControlAt;
    private bool _decodeScalarAtJoin;
    private IndexedOperandSelection _indexedSelection;
    private bool _decodeIndexedOperandJoin;
    private SliceQuoteRemoval? _sliceQuoteRemoval;
    private bool _hasQuotedScalarSlice;
    private bool _hasQuotedFieldlessAt;
    private bool _hasUnquotedAggregate;
    private bool _hasAggregateFieldSplit;
    private bool _hasUnquotedAggregateSlice;
    private bool _splitOnSpaces;
    private bool _splitIndirectSliceOnSpaces;
    private bool _hasOperandAt;

    private enum DoubleQuoteState : byte { Outside, Open, EmptyExpansion, EmptyAggregate }
    private enum CaseFieldSelection : byte { None, All, First, Unsplit }

    public ExpandedWordBuilder(
        Variables variables,
        EvaluationMemory memory,
        ExpansionPurpose purpose,
        ImplicitEmptyPolicy implicitEmptyPolicy)
        : this(variables, memory, purpose, implicitEmptyPolicy, CancellationToken.None)
    {
    }

    public ExpandedWordBuilder(
        Variables variables,
        EvaluationMemory memory,
        ExpansionPurpose purpose,
        ImplicitEmptyPolicy implicitEmptyPolicy,
        CancellationToken cancellationToken)
        : this(variables, memory, purpose, implicitEmptyPolicy, cancellationToken, memory.Workspace)
    {
    }

    internal ExpandedWordBuilder(
        Variables variables,
        EvaluationMemory memory,
        ExpansionPurpose purpose,
        ImplicitEmptyPolicy implicitEmptyPolicy,
        CancellationToken cancellationToken,
        MemoryCapacity storage)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _cancellationToken = cancellationToken;
        Purpose = purpose;
        _variables = variables;
        _memory = memory;
        _storage = storage;
        EmptyPolicy = implicitEmptyPolicy;
        _casePatternStartsWithEmptyIfs = purpose == ExpansionPurpose.CasePattern
            && FieldSeparators.FromVariables(variables).IsEmpty;
        memory.Charge(storage, 256);
        _current = new();
        _words.Add(_current);
    }

    public ExpansionPurpose Purpose { get; }
    internal ImplicitEmptyPolicy EmptyPolicy { get; }
    internal bool AssigningHereDocumentOperand { get; init; }
    internal CasePatternOperand CaseOperand { get; init; }
    internal bool InheritsDoubleQuotes { get; init; }
    internal ParameterOperandFields OperandFields { get; init; }
    internal bool IsParameterOperand { get; init; }
    internal bool PromotedIndexedIfsInArithmetic { get; set; }
    internal bool PromotedIndexedIfsInOperand { get; private set; }
    internal bool RefreshedIndexedIfs { get; set; }
    internal AssignmentContext? AssociativeInitializer { get; init; }
    internal bool IsUnbracedQuotedAt { get; init; }
    internal bool SelectsScalarAtFields =>
        Purpose is ExpansionPurpose.CaseSubject or ExpansionPurpose.ConditionalScalar or ExpansionPurpose.ConditionalPattern;
    private bool SelectsHereDocumentFields => Purpose == ExpansionPurpose.Assignment && !IsParameterOperand;
    private bool IsIndexedCompound => Purpose is ExpansionPurpose.IndexedCompound or ExpansionPurpose.IndexedCompoundOperand;
    // Associative initializers select quoted fields before joining them with spaces.
    private bool SplitsControlQuotedFields => Purpose == ExpansionPurpose.Normal && !IsUnbracedQuotedAt
        || AssociativeInitializer.HasValue || _hasScalarControlAt;
    private bool UsesControlQuotedFields => SplitsControlQuotedFields
        || IsIndexedCompound && !InheritsDoubleQuotes;
    private bool LeavesCasePatternUnsplit => _casePatternStartsWithEmptyIfs && CaseOperand == CasePatternOperand.None;
    internal bool PreservesCasePatternQuotedNulls => LeavesCasePatternUnsplit || CaseOperand == CasePatternOperand.PreserveQuotedNulls;

    internal void BeginDoubleQuote()
    {
        _doubleQuote = DoubleQuoteState.Open;
        _doubleQuoteStart = new WordCursor(_words.Count - 1, _current.Parts.Count, Offset: null);
        _doubleQuoteFirstEmptyField = _current.HasEmptyAggregateField;
        _doubleQuoteHasAggregate = false;
        _doubleQuoteHasControlAggregate = false;
        _doubleQuoteHasEncodedExpansion = false;
        _doubleQuoteHasNumber = false;
    }

    internal void EndDoubleQuote()
    {
        if (_doubleQuote == DoubleQuoteState.EmptyExpansion)
            MarkCurrentWordForEmission();
        _doubleQuote = DoubleQuoteState.Outside;

        var casePattern = Purpose == ExpansionPurpose.CasePattern;
        // The selected operand was expanded inside the enclosing quote group.
        if (casePattern && InheritsDoubleQuotes)
            return;
        if (!_doubleQuoteHasAggregate && !_doubleQuoteHasEncodedExpansion)
            return;

        // A quoted group selects its fields before rejoining them for the enclosing word.
        var separators = FieldSeparators.FromVariables(_variables);
        var controlIfs = _doubleQuoteHasAggregate && UsesControlQuotedFields
            && (_doubleQuoteHasControlAggregate || separators.UsesQuoteBytesInAggregateJoin(_variables));
        if (controlIfs && InheritsDoubleQuotes)
        {
            _hasControlQuotedAggregate = true;
            return;
        }
        if (!casePattern && !controlIfs && !_doubleQuoteHasEncodedExpansion
            && !_doubleQuoteHasNumber && _doubleQuoteStart.Word == _words.Count - 1)
            return;
        if (casePattern && !UsesCaseQuoteBytes(separators))
            return;

        var join = controlIfs ? QuotedFieldJoin(separators) : AggregateSeparator(separators);
        if (casePattern || controlIfs || _doubleQuoteHasEncodedExpansion || _doubleQuoteHasNumber && HasNumericSeparator(ref separators))
        {
            _hasControlQuotedAggregate |= controlIfs;
            using var groupStorage = new MemoryCapacity(_memory.Budget, 0);
            var fields = new List<ExpandedWord>();
            AppendTo(fields, separators, casePattern ? CaseFieldSelection.All : CaseFieldSelection.None,
                _doubleQuoteStart, FieldSelection.DoubleQuote, preserveSliceQuotes: false, groupStorage, operandJoin: null);
            Truncate(_doubleQuoteStart);
            _current.HasEmptyAggregateField = _doubleQuoteFirstEmptyField;
            for (var index = 0; index < fields.Count; index++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (index != 0)
                    StartNewWord(join, casePattern ? WordBoundary.Fixed : WordBoundary.QuotedAggregate);
                var field = fields[index];
                if (casePattern && (ReferenceEquals(field, CaseQuotedNullField) || field.Segments.Count == 0))
                    GetPart(PartOrigin.CaseQuotedNull, globQuoted: true).AppendValue(QuotedNullByte);
                else if (field.Segments.Count == 0)
                {
                    if (controlIfs)
                        AppendEmptyQuotedAggregateField(omitFromNonemptyGroup: false);
                    else
                        AppendEmptyAggregateField();
                }
                else
                    foreach (var segment in field.Segments)
                        AppendValue(segment.Content, globQuoted: true);
            }
            return;
        }
        for (var index = _doubleQuoteStart.Word + 1; index < _words.Count; index++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var boundary = _words[index];
            if (boundary.BoundaryBefore != WordBoundary.QuotedAggregate)
                continue;
            if (ContainsAggregateSeparator(ref separators, join, boundary.SeparatorBefore))
                boundary.SeparatorBefore = join;
            else
                boundary.BoundaryBefore = WordBoundary.ProtectedQuoteSeparator;
        }
    }

    private bool HasNumericSeparator(ref FieldSeparators ifs)
    {
        var membership = FieldSeparators.CaptureSourceBytes(ref ifs, _variables, _memory, _cancellationToken);
        if (membership.Contains((byte)'-'))
            return true;
        for (var digit = (byte)'0'; digit <= (byte)'9'; digit++)
            if (membership.Contains(digit))
                return true;
        return false;
    }

    /// <summary>Retains literal-source provenance before field splitting.</summary>
    public void AppendSource(ShellSource source, bool globQuoted) =>
        AppendSource(source, globQuoted, retainCompactBacking: true);

    internal void AppendSource(ShellSource source, bool globQuoted, bool retainCompactBacking)
    {
        if (!globQuoted && OperandFields != ParameterOperandFields.Default)
            AppendExpansion(source.ToValue(), allowWordSplitting: false, globQuoted: false);
        else
            GetPart(globQuoted ? PartOrigin.Protected : Purpose == ExpansionPurpose.CasePattern
                ? PartOrigin.Expansion : PartOrigin.Source, globQuoted).AppendValue(source.ToValue(), retainCompactBacking);
    }

    /// <summary>Records the source run's IFS membership before later expansions can change it.</summary>
    internal void AppendUnquotedSource(ShellSource source, ref int sourceSeparators, bool retainCompactBacking)
    {
        if (_splitOnSpaces || _splitIndirectSliceOnSpaces)
        {
            AppendSource(source, globQuoted: false, retainCompactBacking);
            return;
        }
        if (sourceSeparators == UntrackedSourceSeparators)
            sourceSeparators = CaptureSourceSeparators();
        GetPart(PartOrigin.Source, globQuoted: false, sourceSeparators).AppendValue(source.ToValue(), retainCompactBacking);
    }

    internal void AppendHereDocumentLiteral(ShellSource source, bool retainCompactBacking)
    {
        var part = GetPart(PartOrigin.Protected, globQuoted: true);
        var start = part.Length;
        part.AppendValue(source.ToValue(), retainCompactBacking);
        var bytes = source.AsSpan();
        if (!bytes.ContainsAny(HereDocumentPunctuation))
            return;

        // A colon or equals sign that is already in IFS is quoted by the source reader.
        var separators = bytes.ContainsAny((byte)':', (byte)'=') ? CaptureSourceSeparators() : UntrackedSourceSeparators;
        part.MarkHereDocumentRun(start, separators);
    }

    private int CaptureSourceSeparators()
    {
        var ifs = FieldSeparators.FromVariables(_variables);
        if (ifs.IsEmpty)
            return EmptySourceSeparators;
        if (ReferenceEquals(ifs, FieldSeparators.Default))
            return DefaultSourceSeparators;

        var membership = FieldSeparators.CaptureSourceBytes(ref ifs, _variables, _memory, _cancellationToken);
        var snapshots = _sourceSeparators;
        if (snapshots == null || snapshots[^1] != membership)
        {
            _memory.Charge(_storage, 128);
            (snapshots ??= _sourceSeparators = []).Add(membership);
        }
        return snapshots.Count;
    }

    public void AppendValue(ShellValue value, bool globQuoted) =>
        GetPart(PartOrigin.Protected, globQuoted).AppendValue(value);

    public void AppendExpansion(ShellValue value, bool allowWordSplitting, bool globQuoted) =>
        AppendExpansion(value, allowWordSplitting, globQuoted, CaseQuoteBytes.None);

    internal void AppendScalarSliceWithSuppressedSplitting(ShellValue value, bool globQuoted) =>
        AppendExpansion(value, allowWordSplitting: true, globQuoted, CaseQuoteBytes.ReleaseSpaceProtectionOnRefresh);

    private void AppendExpansion(ShellValue value, bool allowWordSplitting, bool globQuoted, CaseQuoteBytes spaceProtection)
    {
        _current.NeedsSplitting |= allowWordSplitting;
        if (!value.IsEmpty)
        {
            var origin = ExpansionOrigin(allowWordSplitting, globQuoted);
            FieldSeparators? separators = null;
            if (Purpose == ExpansionPurpose.Normal && (allowWordSplitting || !globQuoted && OperandFields != ParameterOperandFields.Default)
                && value.Bytes.Span.Contains((byte)' '))
            {
                separators = FieldSeparators.FromVariables(_variables);
                if (separators.IsEmpty)
                    origin = PartOrigin.ExpansionWithProtectedSpaces;
                else
                    _current.HasUnquotedSpaces = true;
            }
            var quoteOrigin = Purpose == ExpansionPurpose.CasePattern && origin == PartOrigin.Expansion
                ? CaseQuoteBytes.Captured : (Purpose == ExpansionPurpose.Normal || IsIndexedCompound || AssociativeInitializer.HasValue) && !globQuoted
                    ? CaseQuoteBytes.Expansion : CaseQuoteBytes.None;
            var quoteBytes = quoteOrigin == CaseQuoteBytes.None ? CaseQuoteBytes.None : GetCaseQuoteBytes(value.Bytes.Span);
            var raw = quoteBytes != CaseQuoteBytes.None
                ? quoteOrigin | (quoteBytes & (separators ?? FieldSeparators.FromVariables(_variables)).CaseQuoteDelimiters)
                : Purpose == ExpansionPurpose.CasePattern ? CaseQuoteBytes.Captured : CaseQuoteBytes.None;
            if (origin == PartOrigin.ExpansionWithProtectedSpaces)
                raw |= spaceProtection;
            GetPart(origin, globQuoted, UntrackedSourceSeparators, raw).AppendValue(value);
        }
        else if (!allowWordSplitting && (globQuoted || EmptyPolicy == ImplicitEmptyPolicy.Preserve))
            AppendEmptyExpansion(globQuoted);
    }

    public void AppendIntegerExpansion(long value, bool allowWordSplitting, bool globQuoted, ExpansionQuoteContext quoteContext)
    {
        var part = GetIntegerExpansionPart(allowWordSplitting, globQuoted, quoteContext, out var numberStart);
        part.AppendInteger(value);
        if (numberStart is { } start)
            part.MarkHereDocumentRun(start, sourceSeparators: null);
    }

    internal void AppendIntegerExpansion(ShellValue value, bool allowWordSplitting, bool globQuoted, ExpansionQuoteContext quoteContext)
    {
        var part = GetIntegerExpansionPart(allowWordSplitting, globQuoted, quoteContext, out var numberStart);
        part.AppendValue(value);
        if (numberStart is { } start)
            part.MarkHereDocumentRun(start, sourceSeparators: null);
    }

    private SegmentBuilder GetIntegerExpansionPart(bool allowWordSplitting, bool globQuoted, ExpansionQuoteContext quoteContext,
        out int? numberStart)
    {
        _current.NeedsSplitting |= allowWordSplitting;
        var quotedNumber = Purpose == ExpansionPurpose.Normal && globQuoted && _doubleQuote != DoubleQuoteState.Outside;
        _doubleQuoteHasNumber |= quotedNumber;
        var part = GetPart(quotedNumber ? PartOrigin.QuotedNumber : ExpansionOrigin(allowWordSplitting, globQuoted), globQuoted);
        var hereDocumentNumber = quoteContext == ExpansionQuoteContext.HereDocument && SelectsHereDocumentFields;
        if (hereDocumentNumber)
            _hereDocumentNumberCount++;
        numberStart = hereDocumentNumber ? part.Length : null;
        return part;
    }

    private PartOrigin ExpansionOrigin(bool allowWordSplitting, bool globQuoted)
    {
        if (allowWordSplitting || !globQuoted && (Purpose == ExpansionPurpose.CasePattern || OperandFields != ParameterOperandFields.Default))
            return PartOrigin.Expansion;
        return !globQuoted && Purpose == ExpansionPurpose.IndexedCompoundOperand
            ? PartOrigin.IndexedOperandExpansion
            : PartOrigin.Protected;
    }

    private void AppendEmptyExpansion(bool globQuoted)
    {
        // An empty scalar or substitution in these quotes emits a field only if the
        // same quotes contain no fieldless aggregate. Literal empty fields are explicit.
        if (globQuoted && _doubleQuote != DoubleQuoteState.Outside)
        {
            if (_doubleQuote == DoubleQuoteState.Open)
                _doubleQuote = DoubleQuoteState.EmptyExpansion;
        }
        else
            GetPart(ExpansionOrigin(allowWordSplitting: false, globQuoted), globQuoted);
    }

    internal void AppendFields(
        IEnumerable<ShellValue> fields,
        bool allowWordSplitting,
        bool globQuoted,
        ExpansionQuoteContext quoteContext,
        AtFieldSource source = AtFieldSource.Other)
    {
        if (quoteContext == ExpansionQuoteContext.HereDocument)
        {
            AppendHereDocumentFields(fields, HereDocumentJoin.At);
            return;
        }

        var separators = FieldSeparators.FromVariables(_variables);
        if (OperandFields != ParameterOperandFields.Default && quoteContext == ExpansionQuoteContext.Unquoted)
        {
            _hasOperandAt = true;
            var protectFields = separators.HasNonSpaceFirst;
            // Array @ references use the assignment join when their values require protection.
            var separator = source == AtFieldSource.Array && protectFields ? Space : AggregateSeparator(separators);
            var quoteBytes = source == AtFieldSource.Projected && separators.CaseQuoteDelimiters is not CaseQuoteBytes.None and var delimiters
                ? CaseQuoteBytes.Captured | CaseQuoteBytes.OperandField | delimiters
                : CaseQuoteBytes.None;
            AppendOperandFields(fields, separator, separators.IsEmpty, protectFields, quoteBytes);
            return;
        }
        AppendFields(fields, allowWordSplitting, globQuoted, quoteContext, separators, positionalStarWithEmptyIfs: false, source);
    }

    private bool AppendFields(
        IEnumerable<ShellValue> fields,
        bool allowWordSplitting,
        bool globQuoted,
        ExpansionQuoteContext quoteContext,
        FieldSeparators fieldSeparators,
        bool positionalStarWithEmptyIfs,
        AtFieldSource source = AtFieldSource.Other)
    {
        if (Purpose == ExpansionPurpose.CasePattern)
            return AppendCaseFields();
        var directAt = source is AtFieldSource.Array or AtFieldSource.Positional or AtFieldSource.UnbracedPositional;
        var scalarAt = SelectsScalarAtFields && directAt;
        if (scalarAt && quoteContext == ExpansionQuoteContext.Unquoted && !fieldSeparators.HasNonSpaceFirst
            && fieldSeparators.CaseQuoteDelimiters is not CaseQuoteBytes.None and var delimiters)
        {
            // With a leading space, the scalar expansion bypasses field selection.
            _decodeScalarAtJoin = true;
            var part = GetPart(PartOrigin.Expansion, globQuoted: false, UntrackedSourceSeparators,
                CaseQuoteBytes.Captured | delimiters);
            var firstField = true;
            foreach (var value in fields)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (!firstField)
                    part.AppendValue(Space);
                firstField = false;
                part.AppendValue(value);
            }
            return !firstField;
        }
        var scalarJoin = scalarAt && source == AtFieldSource.Array && quoteContext == ExpansionQuoteContext.Unquoted
            ? ParameterFieldJoin.Space : ParameterFieldJoin.Default;
        if (TryAppendControlAtFields(fields, quoteContext, fieldSeparators, scalarJoin,
                markSingleEmpty: source == AtFieldSource.Projected || scalarAt && source == AtFieldSource.UnbracedPositional,
                scalarAt))
            return true;
        if (Purpose == ExpansionPurpose.IndexedCompound
            || Purpose == ExpansionPurpose.IndexedCompoundOperand && quoteContext == ExpansionQuoteContext.DoubleQuoted)
        {
            // Compound @ joins use IFS except in unquoted parameter operands; empty IFS uses a space.
            var compoundSeparator = fieldSeparators.IsEmpty ? Space : _variables.FirstFieldJoin(fieldSeparators);
            var hasFields = AppendSeparatedFields(fields, compoundSeparator, allowWordSplitting, globQuoted);
            _hasQuotedFieldlessAt |= !hasFields && quoteContext == ExpansionQuoteContext.DoubleQuoted;
            return hasFields;
        }
        var unquotedAggregate = Purpose == ExpansionPurpose.Normal && allowWordSplitting && !positionalStarWithEmptyIfs;
        _hasUnquotedAggregate |= unquotedAggregate;
        _hasAggregateFieldSplit |= unquotedAggregate;
        if (allowWordSplitting && !fieldSeparators.IsEmpty)
        {
            return AppendSeparatedFields(fields, fieldSeparators.First, allowWordSplitting, globQuoted);
        }
        // Direct @ in conditional patterns and diagnostic parameter words protects fields with non-space IFS.
        var conditionalFields = Purpose == ExpansionPurpose.ConditionalPattern && !globQuoted
            && fieldSeparators.HasNonSpaceFirst;
        var protectFields = quoteContext == ExpansionQuoteContext.DoubleQuoted
            || (Purpose == ExpansionPurpose.ErrorMessage && !allowWordSplitting && fieldSeparators.HasNonSpaceFirst)
            || conditionalFields && directAt;
        var dropEmptyFields = conditionalFields && !protectFields;
        var quotedAggregate = Purpose == ExpansionPurpose.Normal && quoteContext == ExpansionQuoteContext.DoubleQuoted
            && _doubleQuote != DoubleQuoteState.Outside;
        _doubleQuoteHasAggregate |= quotedAggregate;
        _hasNormalQuotedAggregate |= quotedAggregate;
        var separator = unquotedAggregate ? Space : quotedAggregate ? AggregateSeparator(fieldSeparators) : default;
        var boundary = unquotedAggregate ? WordBoundary.UnquotedAggregate
            : quotedAggregate ? WordBoundary.QuotedAggregate : WordBoundary.Fixed;
        var first = true;
        foreach (var value in fields)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (dropEmptyFields && value.IsEmpty)
                continue;
            if (!first)
                StartNewWord(separator, boundary);
            first = false;

            if (protectFields)
            {
                if (value.IsEmpty)
                    AppendEmptyAggregateField();
                else
                    AppendValue(value, globQuoted: true);
            }
            else if (positionalStarWithEmptyIfs)
            {
                if (!value.IsEmpty)
                    AppendValue(value, globQuoted);
            }
            else if (unquotedAggregate)
            {
                _current.NeedsSplitting = true;
                if (!value.IsEmpty)
                    GetPart(PartOrigin.ExpansionWithProtectedSpaces, globQuoted).AppendValue(value);
            }
            else
            {
                AppendAggregateValue(value, allowWordSplitting, globQuoted);
            }
        }
        if (first && quoteContext == ExpansionQuoteContext.DoubleQuoted)
        {
            _hasQuotedFieldlessAt = true;
            if (_doubleQuote != DoubleQuoteState.Outside)
                _doubleQuote = DoubleQuoteState.EmptyAggregate;
        }
        return !first;

        bool AppendCaseFields()
        {
            var explicitlyQuoted = quoteContext == ExpansionQuoteContext.DoubleQuoted;
            _casePatternHasAt = true;
            _hasQuotedAggregate |= explicitlyQuoted;
            _doubleQuoteHasAggregate |= explicitlyQuoted && _doubleQuote != DoubleQuoteState.Outside;
            var protect = explicitlyQuoted || source != AtFieldSource.Projected && fieldSeparators.HasNonSpaceFirst;
            var join = source == AtFieldSource.Array && !explicitlyQuoted ? Space : AggregateSeparator(fieldSeparators);
            if (!protect)
                return AppendSeparatedFields(fields, join, allowWordSplitting: false, globQuoted: false);

            var hasField = false;
            foreach (var value in fields)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (hasField)
                    AppendExpansion(join, allowWordSplitting: false, globQuoted: false);
                hasField = true;
                if (value.IsEmpty)
                    GetPart(PartOrigin.CaseQuotedNull, globQuoted: true).AppendValue(QuotedNullByte);
                else
                    AppendValue(value, globQuoted: true);
            }
            if (!hasField && explicitlyQuoted && _doubleQuote != DoubleQuoteState.Outside)
                _doubleQuote = DoubleQuoteState.EmptyAggregate;
            return hasField;
        }
    }

    internal bool TryAppendQuotedAtWithControlIfs(IEnumerable<ShellValue> fields, ExpansionQuoteContext quoteContext,
        FieldSeparators separators, ParameterFieldJoin join, bool markSingleEmpty) =>
        TryAppendControlAtFields(fields, quoteContext, separators, join, markSingleEmpty, scalarAt: false);

    internal bool TryAppendQuotedTransformedAtWithControlIfs(IEnumerable<ShellValue> fields, ExpansionQuoteContext quoteContext,
        FieldSeparators separators, ParameterFieldJoin join, bool markSingleEmpty) =>
        quoteContext == ExpansionQuoteContext.DoubleQuoted
        && TryAppendControlAtFields(fields, quoteContext, separators, join, markSingleEmpty, scalarAt: SelectsScalarAtFields);

    private bool TryAppendControlAtFields(IEnumerable<ShellValue> fields, ExpansionQuoteContext quoteContext,
        FieldSeparators separators, ParameterFieldJoin join, bool markSingleEmpty, bool scalarAt)
    {
        var quoted = quoteContext == ExpansionQuoteContext.DoubleQuoted && _doubleQuote != DoubleQuoteState.Outside;
        var unquotedScalar = scalarAt && quoteContext == ExpansionQuoteContext.Unquoted && separators.HasNonSpaceFirst;
        if (!(UsesControlQuotedFields || scalarAt) || !(quoted || unquotedScalar)
            || !separators.UsesQuoteBytesInAggregateJoin(_variables))
            return false;

        _hasScalarControlAt |= scalarAt;
        if (quoted)
            MarkControlQuotedAggregate();
        else
            _hasNormalQuotedAggregate = _hasControlQuotedAggregate = true;
        var separator = join is ParameterFieldJoin.Space or ParameterFieldJoin.AssignmentSpace ? Space : QuotedFieldJoin(separators);
        var first = true;
        var emptyFirst = false;
        foreach (var field in fields)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!first)
            {
                if (emptyFirst)
                    AppendEmptyQuotedAggregateField(omitFromNonemptyGroup: false);
                emptyFirst = false;
                StartNewWord(separator, WordBoundary.QuotedAggregate);
            }
            if (field.IsEmpty)
            {
                if (first)
                    emptyFirst = true;
                else
                    AppendEmptyQuotedAggregateField(omitFromNonemptyGroup: false);
            }
            else
                AppendValue(field, globQuoted: true);
            first = false;
        }
        if (emptyFirst)
            AppendEmptyQuotedAggregateField(omitFromNonemptyGroup: !markSingleEmpty);
        if (first && quoted)
        {
            _hasQuotedFieldlessAt = true;
            _doubleQuote = DoubleQuoteState.EmptyAggregate;
        }
        return true;
    }

    private void AppendEmptyQuotedAggregateField(bool omitFromNonemptyGroup)
    {
        _current.HasEmptyAggregateField = true;
        GetPart(omitFromNonemptyGroup ? PartOrigin.SingleEmptyQuotedAt : PartOrigin.QuotedAggregateNull, globQuoted: true);
    }

    private void MarkControlQuotedAggregate()
    {
        _doubleQuoteHasAggregate = _hasNormalQuotedAggregate = true;
        _doubleQuoteHasControlAggregate = true;
    }

    /// <summary>Records the protected text and exposed separators until the complete body is expanded.</summary>
    internal void AppendHereDocumentFields(IEnumerable<ShellValue> fields, HereDocumentJoin join) =>
        AppendHereDocumentFields(fields, join, markSingleEmpty: false);

    internal void AppendUnbracedHereDocumentAt(IEnumerable<ShellValue> fields) =>
        AppendHereDocumentFields(fields, HereDocumentJoin.At, markSingleEmpty: true);

    private void AppendHereDocumentFields(IEnumerable<ShellValue> fields, HereDocumentJoin join, bool markSingleEmpty)
    {
        var preserveEmptyFields = join == HereDocumentJoin.At;
        var selectsBody = preserveEmptyFields && SelectsHereDocumentFields;
        if (selectsBody)
            _hereDocumentAtCount++;
        var separator = Space;
        if (join is not (HereDocumentJoin.PositionalStar or HereDocumentJoin.SpaceBetweenProtectedValues)
            && !(preserveEmptyFields && AssigningHereDocumentOperand))
        {
            var ifs = FieldSeparators.FromVariables(_variables);
            separator = ifs.IsEmpty ? preserveEmptyFields ? Space : ShellValue.Empty : ifs.First;
            if (selectsBody && ifs.CaseQuoteDelimiters != CaseQuoteBytes.None)
            {
                AppendEncodedHereDocumentAt(fields, separator, markSingleEmpty);
                return;
            }
        }
        _hereDocumentHasAt |= preserveEmptyFields;
        var origin = join is HereDocumentJoin.PositionalStar or HereDocumentJoin.UnprotectedIfs
            ? PartOrigin.Expansion : PartOrigin.Protected;
        AppendHereDocumentFields(fields, separator, origin, preserveEmptyFields,
            rawPositionalStar: join == HereDocumentJoin.PositionalStar && (SelectsHereDocumentFields || AssigningHereDocumentOperand));
    }

    private void AppendHereDocumentFields(
        IEnumerable<ShellValue> fields, ShellValue separator, PartOrigin origin, bool preserveEmptyFields,
        bool rawPositionalStar)
    {
        var first = true;
        foreach (var value in fields)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!first && !separator.IsEmpty)
                GetPart(PartOrigin.Expansion, globQuoted: true).AppendValue(separator);
            first = false;
            if (rawPositionalStar && value.Bytes.Span.ContainsAny(CaseQuoteEscape, CaseQuoteNull))
            {
                // These are the raw bytes of the space join. Quote removal follows the enclosing selection.
                _hereDocumentRawStarCount++;
                GetPart(PartOrigin.EncodedQuotedExpansion, globQuoted: true).AppendValue(value);
            }
            else if (preserveEmptyFields && value.IsEmpty)
                GetPart(PartOrigin.QuotedAggregateNull, globQuoted: true);
            else if (!value.IsEmpty)
                GetPart(origin, globQuoted: true).AppendValue(value);
        }
    }

    internal void IncludeOperand(ExpandedWordBuilder operand)
    {
        _hereDocumentHasAt |= operand._hereDocumentHasAt;
        if (SelectsHereDocumentFields && operand.AssigningHereDocumentOperand && operand._hereDocumentHasAt)
        {
            // The assignment stores an unsplit value. The enclosing body still selects its quoted fields.
            _hereDocumentAtCount++;
            if (FieldSeparators.FromVariables(_variables).CaseQuoteDelimiters != CaseQuoteBytes.None)
                _hereDocumentEncodedAtCount++;
        }
        _casePatternHasAt |= operand._casePatternHasAt;
        _hasQuotedAggregate |= operand._hasQuotedAggregate;
        _doubleQuoteHasAggregate |= operand._casePatternHasAt && _doubleQuote != DoubleQuoteState.Outside;
    }

    internal void AppendHereDocumentUnprotected(ShellValue value)
    {
        var segment = GetPart(PartOrigin.Expansion, globQuoted: true);
        segment.AppendValue(value);
        segment.MarkHereDocumentOperandSource();
    }

    internal readonly record struct HereDocumentOperand(
        WordCursor Start, int AtCount, int EncodedAtCount, int NumberCount, int RawStarCount);

    internal readonly record struct WordCursor(int Word, int Part, int? Offset);

    internal HereDocumentOperand BeginHereDocumentOperand()
    {
        // A normal operand can keep appending to the same segment.
        var parts = _current.Parts;
        var start = parts.Count == 0
            ? new WordCursor(_words.Count - 1, 0, Offset: null)
            : new WordCursor(_words.Count - 1, parts.Count - 1, parts[^1].Segment.Length);
        return new HereDocumentOperand(start, _hereDocumentAtCount, _hereDocumentEncodedAtCount,
            _hereDocumentNumberCount, _hereDocumentRawStarCount);
    }

    internal void EndHereDocumentOperand(HereDocumentOperand operand)
    {
        if (operand.AtCount == _hereDocumentAtCount)
            return;

        var ifs = FieldSeparators.FromVariables(_variables);
        if (operand.EncodedAtCount == _hereDocumentEncodedAtCount)
        {
            if (operand.RawStarCount == _hereDocumentRawStarCount
                && (operand.NumberCount == _hereDocumentNumberCount || !HasNumericSeparator(ref ifs)))
            {
                ConsumeTrailingSeparator(operand.Start, ifs);
                return;
            }
            _hereDocumentEncodedAtCount++;
        }
        var join = new HereDocumentFieldJoin(this, ifs.IsEmpty ? Space : ifs.First);
        AppendTo(null, ifs, CaseFieldSelection.None, operand.Start,
            FieldSelection.Word, preserveSliceQuotes: false, _storage, join);
        if (join.KeepsInput)
            return;
        var encoded = join.Finish();
        var reusable = GetDiscardedJoin(operand.Start);
        Truncate(operand.Start);
        if (reusable != null && reusable != encoded)
        {
            // The splitter has finished borrowing its input and the discarded part is no longer visible.
            reusable.Truncate(0);
            _hereDocumentSpare = reusable;
        }
        // Publish the completed segment without copying it into the retained prefix.
        if (encoded != null)
            _current.Parts.Add(new InputPart(PartOrigin.EncodedQuotedExpansion, CaseQuoteBytes.None,
                UntrackedSourceSeparators, encoded));

        SegmentBuilder? GetDiscardedJoin(WordCursor start)
        {
            var parts = _current.Parts;
            var firstDiscarded = start.Part + (start.Offset.HasValue ? 1 : 0);
            if (_hereDocumentSpare == null && parts.Count != 0
                && (_words.Count - 1 > start.Word || parts.Count > firstDiscarded)
                && parts[^1] is { Origin: PartOrigin.EncodedQuotedExpansion, Segment: { IsHereDocumentJoin: true } segment })
                return segment;
            return null;
        }

        void ConsumeTrailingSeparator(WordCursor start, FieldSeparators separators)
        {
            var parts = _current.Parts;
            for (var index = parts.Count - 1; index >= start.Part; index--)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var part = parts[index];
                var offset = index == start.Part ? start.Offset.GetValueOrDefault() : 0;
                var segment = part.Segment;
                // A nested operand may have consumed this separator already, even if it left no bytes.
                if (segment.EndsAtHereDocumentOperandBoundary)
                    return;
                var text = segment.Bytes[offset..];
                if (text.IsEmpty)
                    continue;
                if (!segment.EndsWithHereDocumentOperandSource)
                    return;
                var valid = Rune.DecodeLastFromUtf8(text, out var rune, out var width) == OperationStatus.Done;
                var delimiter = valid
                    ? separators.PrepareCharacters(_variables, _memory, _cancellationToken).Contains(rune)
                    : separators.PrepareBytes(_variables, _memory, _cancellationToken).Contains(text[^1]);
                if (delimiter)
                    segment.ConsumeHereDocumentOperandSeparator(valid ? width : 1);
                return;
            }
        }
    }

    internal bool TryAppendHereDocumentTransformedAt(IEnumerable<ShellValue> fields, FieldSeparators ifs)
    {
        if (AssigningHereDocumentOperand)
        {
            _hereDocumentHasAt = true;
            return false;
        }
        _hereDocumentAtCount++;
        if (ifs.CaseQuoteDelimiters == CaseQuoteBytes.None)
            return false;
        AppendEncodedHereDocumentAt(fields, Space, markSingleEmpty: false);
        return true;
    }

    private void AppendEncodedHereDocumentAt(IEnumerable<ShellValue> fields, ShellValue separator, bool markSingleEmpty)
    {
        _hereDocumentEncodedAtCount++;
        var first = true;
        var emptyFirst = false;
        var encoded = GetPart(PartOrigin.EncodedQuotedExpansion, globQuoted: true);
        foreach (var field in fields)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!first)
            {
                if (emptyFirst)
                    encoded.AppendCopy([CaseQuoteNull]);
                emptyFirst = false;
                encoded.AppendCopy(separator.Bytes.Span);
            }
            // A lone empty braced field contributes no marker to the body.
            if (first && field.IsEmpty && !markSingleEmpty)
                emptyFirst = true;
            else
                AppendFullyQuotedField(encoded, field, quoteEmptyField: true);
            first = false;
        }
    }

    internal void MarkAggregateFieldSplit() => _hasAggregateFieldSplit = true;

    /// <summary>Splices operand fields into the enclosing word without flattening their quote metadata.</summary>
    internal void AppendSelectedOperand(
        ExpandedWordBuilder? operand,
        bool allowWordSplitting,
        bool globQuoted,
        ExpansionQuoteContext quoteContext)
    {
        var separators = FieldSeparators.FromVariables(_variables);
        var sliceQuoteRemoval = quoteContext == ExpansionQuoteContext.Unquoted ? operand?._sliceQuoteRemoval : null;
        if (operand != null)
        {
            if (quoteContext == ExpansionQuoteContext.Unquoted)
                PromotedIndexedIfsInOperand |= operand.PromotedIndexedIfsInArithmetic || operand.PromotedIndexedIfsInOperand;
            RefreshedIndexedIfs |= operand.RefreshedIndexedIfs;
            _hasAggregateFieldSplit |= !globQuoted && (operand._hasOperandAt || operand._hasAggregateFieldSplit);
        }
        var words = operand == null ? [] : SelectFields(operand);
        if (words.Count == 0)
        {
            // A selected fieldless @ operand contributes a protected empty field inside double quotes.
            if (quoteContext == ExpansionQuoteContext.DoubleQuoted && operand?._hasQuotedFieldlessAt == true)
            {
                MarkAggregateFieldSplit();
                if (operand._hasScalarControlAt)
                {
                    _hasScalarControlAt = true;
                    MarkControlQuotedAggregate();
                }
                AppendEmptyAggregateField();
            }
            else
                AppendExpansion(ShellValue.Empty, allowWordSplitting, globQuoted);
            return;
        }
        _hasUnquotedAggregateSlice |= quoteContext == ExpansionQuoteContext.Unquoted && operand?._hasUnquotedAggregateSlice == true;

        if (quoteContext == ExpansionQuoteContext.Unquoted && Purpose == ExpansionPurpose.CaseSubject
            && operand is { _hasScalarControlAt: false, _decodeScalarAtJoin: false }
            && separators.CaseQuoteDelimiters != CaseQuoteBytes.None
            && words.Count == 1 && IsQuotedEmpty(words[0]))
        {
            // An explicitly quoted empty operand can reach the subject as a null marker.
            _decodeScalarAtJoin = true;
            GetPart(PartOrigin.CaseQuotedNull, globQuoted: true).AppendValue(QuotedNullByte);
            return;
        }

        var encodedQuotedOperand = (SplitsControlQuotedFields || operand?._hasScalarControlAt == true)
            && quoteContext == ExpansionQuoteContext.DoubleQuoted
            && operand is { InheritsDoubleQuotes: true, _hasControlQuotedAggregate: true };
        var encodedScalarOperand = quoteContext == ExpansionQuoteContext.Unquoted
            && operand is { _hasScalarControlAt: true } or { _decodeScalarAtJoin: true };
        var encodedIndexedOperand = IsIndexedCompound && quoteContext == ExpansionQuoteContext.Unquoted
            && (operand?._indexedSelection == IndexedOperandSelection.Encoded || operand?._hasControlQuotedAggregate == true);
        if (encodedQuotedOperand || encodedScalarOperand || encodedIndexedOperand || sliceQuoteRemoval != null)
        {
            // The enclosing expansion receives the selected fields with their quote bytes intact.
            if (encodedQuotedOperand)
            {
                _hasScalarControlAt |= operand?._hasScalarControlAt == true;
                MarkControlQuotedAggregate();
                if (operand?._hasScalarControlAt == true && words.Count == 1 && words[0].Segments.Count == 0)
                {
                    AppendEmptyQuotedAggregateField(omitFromNonemptyGroup: true);
                    return;
                }
            }
            if (encodedScalarOperand)
            {
                if (words.Count == 1 && (!separators.HasNonSpaceFirst || operand?._decodeScalarAtJoin == true))
                    _decodeScalarAtJoin = true;
                else
                    _hasScalarControlAt = _hasNormalQuotedAggregate = _hasControlQuotedAggregate = true;
            }
            if (encodedIndexedOperand && IsParameterOperand)
            {
                _indexedSelection = IndexedOperandSelection.Encoded;
                _hasControlQuotedAggregate |= operand?._hasControlQuotedAggregate == true;
            }
            else if (encodedIndexedOperand)
                _decodeIndexedOperandJoin = true;
            _sliceQuoteRemoval ??= sliceQuoteRemoval;
            var preserveRuns = sliceQuoteRemoval != null && AssociativeInitializer == AssignmentContext.Declaration;
            var join = (encodedQuotedOperand || encodedScalarOperand || (encodedIndexedOperand || sliceQuoteRemoval == SliceQuoteRemoval.SplitFields)
                && operand?._hasControlQuotedAggregate == true
                ? QuotedFieldJoin(separators) : Space).Bytes.Span;
            for (var index = 0; index < words.Count; index++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (index != 0)
                    GetPart(PartOrigin.EncodedQuotedExpansion, globQuoted: !preserveRuns).AppendCopy(join);
                var field = words[index];
                if (field.Segments.Count == 0)
                    GetPart(PartOrigin.EncodedQuotedExpansion, globQuoted: !preserveRuns).AppendCopy([CaseQuoteNull]);
                else
                    foreach (var segment in field.Segments)
                        GetPart(PartOrigin.EncodedQuotedExpansion, globQuoted: !preserveRuns || segment.IsGlobQuoted).AppendValue(segment.Content);
            }
            return;
        }

        var quotedAggregate = words.Count > 1 && operand?._hasNormalQuotedAggregate == true;
        var unquotedAt = !globQuoted && operand?._hasOperandAt == true;
        var spaceSplit = !globQuoted && operand?._splitOnSpaces == true;
        // The operand's unquoted @ fields rejoin with spaces after any IFS selection in the operand.
        // A forced space split uses the current IFS to join its resulting fields instead.
        var rejoinOnSpace = unquotedAt && !quotedAggregate && !spaceSplit;
        if (unquotedAt || spaceSplit)
        {
            _hasOperandAt |= OperandFields != ParameterOperandFields.Default;
            _hasUnquotedAggregate |= OperandFields == ParameterOperandFields.Default;
            _splitOnSpaces |= spaceSplit && words.Count > 1 && separators.IsEmpty;
        }
        if (quotedAggregate)
        {
            // The selected operand has already chosen its fields. Its exposed join still belongs to the enclosing word.
            _hasNormalQuotedAggregate = true;
            _doubleQuoteHasAggregate |= globQuoted && _doubleQuote != DoubleQuoteState.Outside;
            if (!globQuoted && separators.IsEmpty)
                _splitOnSpaces = true;
        }
        var separator = quotedAggregate || spaceSplit || Purpose == ExpansionPurpose.CasePattern && words.Count > 1
            ? AggregateSeparator(separators) : default;
        for (var index = 0; index < words.Count; index++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (index > 0)
            {
                if (rejoinOnSpace || spaceSplit && !quotedAggregate)
                    AppendExposedOperandValue(rejoinOnSpace ? Space : separator, allowWordSplitting);
                else
                    StartNewWord(separator, quotedAggregate ? WordBoundary.QuotedAggregate : WordBoundary.Fixed);
            }
            var word = words[index];
            if (word.IsEmptyAggregateField)
            {
                AppendEmptyAggregateField();
                continue;
            }
            if (word.Segments.Count == 0)
                MarkCurrentWordForEmission();
            foreach (var segment in word.Segments)
            {
                var quoted = segment.IsGlobQuoted || (globQuoted && Purpose != ExpansionPurpose.CasePattern);
                if (segment.IsCaseQuotedNull)
                    GetPart(PartOrigin.CaseQuotedNull, globQuoted: true).AppendValue(segment.Content);
                else if (segment.IsCasePatternIfsProtected)
                    AppendValue(segment.Content, quoted);
                else if (segment.CaseQuoteBytes != CaseQuoteBytes.None
                    && (IsIndexedCompound || AssociativeInitializer.HasValue || (segment.CaseQuoteBytes & CaseQuoteBytes.Captured) != 0))
                    GetPart(ExpansionOrigin(allowWordSplitting: false, quoted), quoted,
                        UntrackedSourceSeparators, segment.CaseQuoteBytes).AppendValue(segment.Content);
                else if (!quoted && segment.Spaces == OperandSpaces.Exposed)
                    AppendExposedOperandValue(segment.Content, allowWordSplitting);
                else if (!quoted && segment.Spaces == OperandSpaces.Protected)
                {
                    _current.NeedsSplitting |= allowWordSplitting;
                    GetPart(PartOrigin.ExpansionWithProtectedSpaces, globQuoted: false).AppendValue(segment.Content);
                }
                else
                    AppendExpansion(segment.Content, allowWordSplitting && !segment.IsGlobQuoted, quoted);
            }
        }

        IReadOnlyList<ExpandedWord> SelectFields(ExpandedWordBuilder selected)
        {
            IncludeOperand(selected);
            if (Purpose == ExpansionPurpose.CasePattern)
            {
                if (quoteContext == ExpansionQuoteContext.Unquoted)
                    return selected.BuildUnquotedCasePatternOperand();
                if (selected._casePatternHasAt && !separators.IsEmpty && selected.UsesCaseQuoteBytes(separators))
                    return selected.Build(separators, CaseFieldSelection.All);
            }
            return selected.Build(separators, CaseFieldSelection.None, preserveSliceQuotes: sliceQuoteRemoval != null);
        }

        static bool IsQuotedEmpty(ExpandedWord word)
        {
            var quoted = false;
            foreach (var segment in word.Segments)
            {
                if (!segment.Content.IsEmpty)
                    return false;
                quoted |= segment.IsGlobQuoted;
            }
            return quoted;
        }
    }

    private void StartNewWord(ShellValue separator, WordBoundary boundary)
    {
        if (Purpose == ExpansionPurpose.CasePattern)
            _casePatternHasRawQuoteBytes |= separator.Bytes.Span.ContainsAny(CaseQuoteEscape, CaseQuoteNull);
        _memory.Charge(_storage, 256);
        _current = new InputWord
        {
            SeparatorBefore = separator,
            BoundaryBefore = boundary,
        };
        _words.Add(_current);
    }

    private void Truncate(WordCursor cursor)
    {
        _current = _words[cursor.Word];
        var part = cursor.Part;
        if (cursor.Offset is { } offset)
            _current.Parts[part++].Segment.Truncate(offset);
        _current.Parts.RemoveRange(part, _current.Parts.Count - part);
        var following = cursor.Word + 1;
        _words.RemoveRange(following, _words.Count - following);
    }

    public void AppendJoinedFields(
        IEnumerable<ShellValue> fields,
        bool allowWordSplitting,
        bool globQuoted) =>
        AppendJoinedFields(fields, allowWordSplitting, globQuoted, PositionalStarSplit.Default, preserveQuotedEmpty: false);

    internal void AppendJoinedFields(
        IEnumerable<ShellValue> fields,
        bool allowWordSplitting,
        bool globQuoted,
        PositionalStarSplit positionalStar,
        bool preserveQuotedEmpty)
    {
        var fieldSeparators = FieldSeparators.FromVariables(_variables);
        if (!globQuoted && fieldSeparators.IsEmpty && OperandFields == ParameterOperandFields.UnquotedWithEmptyIfs)
        {
            // At-like array stars retain their joins. Positional stars select spaces inside the operand.
            var hasFields = AppendOperandFields(fields, Space, protectSpaces: true, protectFields: false, CaseQuoteBytes.None);
            if (positionalStar == PositionalStarSplit.Default)
                _hasOperandAt = true;
            else
                _splitOnSpaces |= hasFields || positionalStar == PositionalStarSplit.EvenWhenEmpty;
            return;
        }
        if (fieldSeparators.IsEmpty && allowWordSplitting)
        {
            var positionalStarWithEmptyIfs = positionalStar != PositionalStarSplit.Default && Purpose == ExpansionPurpose.Normal;
            // A saved empty join concatenates the values before the positional star scans for spaces.
            var hasFields = positionalStarWithEmptyIfs && !globQuoted && fieldSeparators.SuppressesIndexedSplitting
                && _variables.FirstFieldJoin(fieldSeparators).IsEmpty
                ? AppendOperandFields(fields, ShellValue.Empty, protectSpaces: false, protectFields: false, CaseQuoteBytes.None)
                : AppendFields(fields, allowWordSplitting, globQuoted, ExpansionQuoteContext.Unquoted, fieldSeparators,
                    positionalStarWithEmptyIfs);
            // An unquoted positional star expanded with empty IFS selects spaces
            // for this word, even if a later expansion assigns another separator.
            _splitOnSpaces |= positionalStarWithEmptyIfs
                && (hasFields || positionalStar == PositionalStarSplit.EvenWhenEmpty);
            return;
        }

        _hasUnquotedAggregate |= Purpose == ExpansionPurpose.Normal && allowWordSplitting;
        var separator = _variables.FirstFieldJoin(fieldSeparators);
        // A saved quoting byte only separates unquoted star fields while it remains a delimiter.
        // Apply this to the inserted separator so the payload of each field stays byte-preserving.
        if (Purpose == ExpansionPurpose.Normal && allowWordSplitting && !globQuoted
            && fieldSeparators.UsesIndexedBinding && separator.Bytes.Span is [CaseQuoteEscape or CaseQuoteNull]
            && !fieldSeparators.Bytes.Span.Contains(separator.Bytes.Span[0]))
            separator = ShellValue.Empty;
        AppendSeparatedFields(fields, separator, allowWordSplitting, globQuoted,
            preserveQuotedEmpty && globQuoted && _doubleQuote != DoubleQuoteState.Outside, protectAssignmentBytes: false);
    }

    private bool AppendOperandFields(
        IEnumerable<ShellValue> fields, ShellValue separator, bool protectSpaces, bool protectFields, CaseQuoteBytes quoteBytes)
    {
        var first = true;
        foreach (var value in fields)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!first)
                AppendExposedOperandValue(separator, allowWordSplitting: false, quoteBytes);
            first = false;
            if (protectFields)
            {
                if (value.IsEmpty)
                    AppendEmptyAggregateField();
                else
                    GetPart(PartOrigin.Protected, globQuoted: true, UntrackedSourceSeparators, quoteBytes).AppendValue(value);
            }
            else if (!value.IsEmpty)
            {
                if (protectSpaces)
                    GetPart(PartOrigin.ExpansionWithProtectedSpaces, globQuoted: false).AppendValue(value);
                else
                    AppendExposedOperandValue(value, allowWordSplitting: false, quoteBytes);
            }
        }
        return !first;
    }

    private void AppendExposedOperandValue(ShellValue value, bool allowWordSplitting) =>
        AppendExposedOperandValue(value, allowWordSplitting, CaseQuoteBytes.None);

    private void AppendExposedOperandValue(ShellValue value, bool allowWordSplitting, CaseQuoteBytes quoteBytes)
    {
        _current.NeedsSplitting |= allowWordSplitting;
        _current.HasUnquotedSpaces |= value.Bytes.Span.Contains((byte)' ');
        var part = quoteBytes == CaseQuoteBytes.None ? GetPart(PartOrigin.Expansion, globQuoted: false)
            : GetPart(PartOrigin.Expansion, globQuoted: false, UntrackedSourceSeparators, quoteBytes);
        part.AppendValue(value);
    }

    /// <summary>Removes Bash quote bytes after selecting and joining the slice values.</summary>
    internal void AppendRawSliceFields(IEnumerable<ShellValue> fields, ShellValue separator, SliceQuoteRemoval removal,
        byte? protectedQuote)
    {
        var splitOnSpaces = removal == SliceQuoteRemoval.SplitOnSpaces;
        var first = true;
        var escaped = false;
        var fieldHasBytes = false;
        foreach (var value in fields)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!first)
                Append(separator.Bytes);
            first = false;
            var bytes = value.Bytes;
            if (protectedQuote is { } marker)
            {
                // Insert Bash's scalar protection before interpreting the raw assignment stream.
                for (var start = 0; bytes.Span[start..].IndexOf(marker) is >= 0 and var next; start = 1)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var position = start + next;
                    Append(bytes[..position]);
                    Append(SliceQuoteEscape.Bytes);
                    bytes = bytes[position..];
                }
            }
            Append(bytes);
        }
        if (escaped && !fieldHasBytes && removal != SliceQuoteRemoval.PrefixedAssignment)
            GetPart(PartOrigin.LoneSliceEscape, globQuoted: false).AppendValue(SliceQuoteEscape);
        // A later promotion can suppress field selection without undoing quote removal.
        _splitIndirectSliceOnSpaces |= splitOnSpaces && !first;

        void Append(ReadOnlyMemory<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (escaped)
                {
                    var width = Utf8Text.FirstCharacterLength(bytes.Span);
                    AppendValue(ShellValue.FromBytes(bytes[..width]), globQuoted: splitOnSpaces);
                    bytes = bytes[width..];
                    escaped = false;
                    fieldHasBytes = true;
                    continue;
                }
                var marker = bytes.Span.IndexOfAny(CaseQuoteEscape, CaseQuoteNull);
                var plain = marker < 0 ? bytes : bytes[..marker];
                if (!plain.IsEmpty)
                {
                    var value = ShellValue.FromBytes(plain);
                    if (splitOnSpaces)
                        AppendExposedOperandValue(value, allowWordSplitting: false);
                    else
                        AppendExpansion(value, allowWordSplitting: false, globQuoted: false);
                    fieldHasBytes = !splitOnSpaces || plain.Span[^1] != (byte)' ';
                }
                if (marker < 0)
                    break;
                escaped = bytes.Span[marker] == CaseQuoteEscape;
                if (!escaped && splitOnSpaces)
                    MarkCurrentWordForEmission();
                bytes = bytes[(marker + 1)..];
            }
        }
    }

    internal void AppendSliceValue(ShellValue value, SliceQuoteRemoval removal, FieldSeparators separators) =>
        GetSlicePart(removal, separators, separators.CaseQuoteDelimiters).AppendValue(value);

    internal void AppendCommandSliceFields(IEnumerable<ShellValue> fields, ShellValue separator, FieldSeparators separators,
        CaseQuoteBytes quoteDelimiters, bool at, CommandSliceSplit split)
    {
        var hasField = false;
        var delimiters = CaseQuoteBytes.Captured | quoteDelimiters;
        foreach (var field in fields)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (hasField)
                GetPart(PartOrigin.Slice, globQuoted: false, UntrackedSourceSeparators, delimiters).AppendValue(separator);
            hasField = true;
            GetSlicePart(SliceQuoteRemoval.SplitFields, separators, quoteDelimiters).AppendValue(field);
        }
        _hasOperandAt |= at && IsParameterOperand && hasField;
        _hasUnquotedAggregate |= !IsParameterOperand && split == CommandSliceSplit.IfsOrSpaces && hasField;
        _splitOnSpaces |= split == CommandSliceSplit.Spaces && hasField;
    }

    private SegmentBuilder GetSlicePart(SliceQuoteRemoval removal, FieldSeparators separators, CaseQuoteBytes quoteDelimiters)
    {
        _sliceQuoteRemoval = removal;
        var quotes = quoteDelimiters | CaseQuoteBytes.Captured;
        if (removal == SliceQuoteRemoval.SplitFields && separators.IsEmpty && !separators.SuppressesIndexedSplitting)
            quotes |= CaseQuoteBytes.ProtectSpace;
        return GetPart(PartOrigin.Slice, globQuoted: false, UntrackedSourceSeparators, quotes);
    }

    internal void MarkQuotedScalarSlice() => _hasQuotedScalarSlice = true;

    internal void MarkUnquotedAggregateSlice() => _hasUnquotedAggregateSlice = true;

    internal void AppendIndexedSliceOperandFields(IEnumerable<ShellValue> fields, ShellValue separator, CaseQuoteBytes delimiters)
    {
        if (delimiters == CaseQuoteBytes.None)
        {
            if (_indexedSelection == IndexedOperandSelection.None)
                _indexedSelection = IndexedOperandSelection.Plain;
            AppendSeparatedFields(fields, separator, allowWordSplitting: true, globQuoted: false);
            return;
        }

        _indexedSelection = IndexedOperandSelection.Encoded;
        var part = GetPart(PartOrigin.Expansion, globQuoted: false, UntrackedSourceSeparators, CaseQuoteBytes.Captured | delimiters);
        var first = true;
        foreach (var field in fields)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!first)
                part.AppendValue(separator);
            first = false;
            part.AppendValue(field);
        }
    }

    internal void AppendQuotedTransformedStarFields(IEnumerable<ShellValue> fields)
    {
        var separator = _variables.FirstFieldJoin(FieldSeparators.FromVariables(_variables));
        if (!TryAppendQuotedJoinedFields(fields, separator, quoteEmptyFields: false))
            AppendSeparatedFields(fields, separator, allowWordSplitting: false, globQuoted: true);
    }

    internal bool TryAppendQuotedJoinedFields(IEnumerable<ShellValue> fields, ShellValue separator, bool quoteEmptyFields)
    {
        if (_doubleQuote == DoubleQuoteState.Outside || separator.Bytes.Span is not [CaseQuoteEscape or CaseQuoteNull])
            return false;

        // The quote group removes escapes after assembling adjacent literals and expansions.
        SegmentBuilder? encoded = null;
        var first = true;
        var pendingNullSeparator = false;
        var nullSeparator = separator.Bytes.Span[0] == CaseQuoteNull;
        foreach (var field in fields)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!first)
            {
                if (nullSeparator && encoded == null && !pendingNullSeparator)
                    pendingNullSeparator = true;
                else
                    PrepareEncoded().AppendCopy(separator.Bytes.Span);
            }
            first = false;
            if (!field.IsEmpty || quoteEmptyFields)
                AppendFullyQuotedField(PrepareEncoded(), field, quoteEmptyFields);
        }
        // A join consisting of one null separator is a quoted empty result.
        if (encoded == null)
            AppendExpansion(ShellValue.Empty, allowWordSplitting: false, globQuoted: true);
        else
            _doubleQuoteHasEncodedExpansion = true;
        return true;

        SegmentBuilder PrepareEncoded()
        {
            encoded ??= GetPart(PartOrigin.EncodedQuotedExpansion, globQuoted: true);
            if (pendingNullSeparator)
            {
                encoded.AppendCopy([CaseQuoteNull]);
                pendingNullSeparator = false;
            }
            return encoded;
        }
    }

    private void AppendFullyQuotedField(SegmentBuilder encoded, ShellValue field, bool quoteEmptyField)
    {
        var bytes = field.Bytes.Span;
        if (bytes.IsEmpty && quoteEmptyField)
            encoded.AppendCopy([CaseQuoteNull]);

        Span<byte> buffer = stackalloc byte[QuoteChunkSize];
        while (!bytes.IsEmpty)
        {
            var length = EncodeFullyQuotedChunk(ref bytes, buffer);
            encoded.AppendCopy(buffer[..length]);
        }
    }

    private int EncodeFullyQuotedChunk(ref ReadOnlySpan<byte> input, scoped Span<byte> output)
    {
        // Leave room for one quote byte and the longest UTF-8 character.
        var written = 0;
        while (!input.IsEmpty && output.Length - written >= 5)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var width = Utf8Text.FirstCharacterLength(input);
            output[written++] = CaseQuoteEscape;
            input[..width].CopyTo(output[written..]);
            written += width;
            input = input[width..];
        }
        return written;
    }

    internal bool AppendSeparatedFields(
        IEnumerable<ShellValue> fields,
        ShellValue separator,
        bool allowWordSplitting,
        bool globQuoted) =>
        AppendSeparatedFields(fields, separator, allowWordSplitting, globQuoted,
            preserveQuotedEmpty: false, protectAssignmentBytes: false);

    private bool AppendSeparatedFields(
        IEnumerable<ShellValue> fields,
        ShellValue separator,
        bool allowWordSplitting,
        bool globQuoted,
        bool preserveQuotedEmpty,
        bool protectAssignmentBytes)
    {
        var first = true;
        foreach (var value in fields)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!first)
                AppendExpansion(separator, allowWordSplitting, globQuoted);
            first = false;
            if (preserveQuotedEmpty && value.IsEmpty && EmptyPolicy != ImplicitEmptyPolicy.PreserveAggregate)
                AppendEmptyAggregateField();
            else if (protectAssignmentBytes && !value.IsEmpty)
                AppendProtectedAssignmentField(value, globQuoted);
            else
                AppendAggregateValue(value, allowWordSplitting, globQuoted);
        }
        if (first && !allowWordSplitting && (globQuoted || EmptyPolicy != ImplicitEmptyPolicy.PreserveAggregate))
            AppendEmptyExpansion(globQuoted: true);
        return !first;
    }

    private void AppendProtectedAssignmentField(ShellValue value, bool globQuoted)
    {
        var remaining = value.Bytes.Span;
        var nextQuote = remaining.IndexOfAny(CaseQuoteEscape, CaseQuoteNull);
        if (nextQuote < 0)
        {
            AppendAggregateValue(value, allowWordSplitting: false, globQuoted);
            return;
        }

        var part = GetPart(ExpansionOrigin(allowWordSplitting: false, globQuoted), globQuoted);
        do
        {
            _cancellationToken.ThrowIfCancellationRequested();
            part.AppendCopy(remaining[..nextQuote]);
            part.AppendCopy([CaseQuoteEscape]);
            part.AppendCopy(remaining.Slice(nextQuote, 1));
            remaining = remaining[(nextQuote + 1)..];
            nextQuote = remaining.IndexOfAny(CaseQuoteEscape, CaseQuoteNull);
        } while (nextQuote >= 0);
        part.AppendCopy(remaining);
    }

    private void AppendAggregateValue(ShellValue value, bool allowWordSplitting, bool globQuoted)
    {
        if (EmptyPolicy == ImplicitEmptyPolicy.PreserveAggregate && value.IsEmpty)
            AppendEmptyAggregateField();
        else
            AppendExpansion(value, allowWordSplitting, globQuoted);
    }

    internal bool TryAppendSelectedFields(ParameterFieldJoin join, IEnumerable<ShellValue> fields,
        bool allowWordSplitting, bool globQuoted, ExpansionQuoteContext quoteContext)
    {
        if (join == ParameterFieldJoin.Default)
            return false;
        var ifs = FieldSeparators.FromVariables(_variables);
        if (join == ParameterFieldJoin.SpaceWithEmptyIfs && !ifs.IsEmpty)
            return false;
        var separator = Space;
        if (join is ParameterFieldJoin.IfsOrSpace or ParameterFieldJoin.QuotedAtAssignment && !ifs.IsEmpty)
            separator = Purpose == ExpansionPurpose.Assignment ? _variables.FirstFieldJoin(ifs) : ifs.First;
        if (join == ParameterFieldJoin.QuotedAtAssignment && TryAppendQuotedJoinedFields(fields, separator, quoteEmptyFields: true))
            return true;
        if (quoteContext == ExpansionQuoteContext.HereDocument)
            AppendHereDocumentFields(fields, separator, PartOrigin.Protected, preserveEmptyFields: false, rawPositionalStar: false);
        else
            AppendSeparatedFields(fields, separator, allowWordSplitting, globQuoted, preserveQuotedEmpty: false,
                protectAssignmentBytes: join == ParameterFieldJoin.AssignmentSpace
                    && !ifs.IsEmpty && ifs.CaseQuoteDelimiters == CaseQuoteBytes.None);
        return true;
    }

    public void MarkCurrentWordForEmission() =>
        GetPart(PartOrigin.Protected, globQuoted: true);

    internal void AppendEmptyAggregateField()
    {
        _current.HasEmptyAggregateField = true;
        MarkCurrentWordForEmission();
    }

    public IReadOnlyList<ExpandedWord> Build() => Build(FieldSeparators.FromVariables(_variables), CaseFieldSelection.None);

    internal IReadOnlyList<ExpandedWord> BuildCasePattern()
    {
        var separators = FieldSeparators.FromVariables(_variables);
        var selection = LeavesCasePatternUnsplit ? CaseFieldSelection.None : SelectCaseFields(separators);
        if (selection == CaseFieldSelection.None)
        {
            if (UsesCaseQuoteBytes(separators))
                selection = CaseFieldSelection.Unsplit;
            else if (HasSingleCaseQuotedNull())
                return [];
        }
        var fields = Build(separators, selection);
        return fields.Count == 1 && ReferenceEquals(fields[0], CaseQuotedNullField) ? [] : fields;

        bool HasSingleCaseQuotedNull()
        {
            if (_words.Count != 1)
                return false;
            var foundNull = false;
            foreach (var part in _words[0].Parts)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var length = part.Segment.Length;
                if (length == 0)
                    continue;
                if (foundNull || length != 1 || part.Origin != PartOrigin.CaseQuotedNull)
                    return false;
                foundNull = true;
            }
            return foundNull;
        }
    }

    private CaseFieldSelection SelectCaseFields(FieldSeparators separators) => _hasQuotedAggregate && !separators.IsEmpty
        ? CaseFieldSelection.First : _casePatternHasAt && separators.HasNonSpaceFirst
            ? CaseFieldSelection.All : CaseFieldSelection.None;

    private IReadOnlyList<ExpandedWord> BuildUnquotedCasePatternOperand()
    {
        var separators = FieldSeparators.FromVariables(_variables);
        var selection = SelectCaseFields(separators);
        if (selection == CaseFieldSelection.First && CaseOperand == CasePatternOperand.PreserveQuotedNulls
            && !UsesCaseQuoteBytes(separators))
            return Build(separators, CaseFieldSelection.None);
        var fields = Build(separators, selection == CaseFieldSelection.None ? selection : CaseFieldSelection.All);
        // An unquoted operand rejoins selected fields before the enclosing pattern applies its IFS.
        return selection == CaseFieldSelection.All && fields.Count > 1
            ? [ExpandedWord.JoinWithSpaces(fields, _memory)] : fields;
    }

    private bool UsesCaseQuoteBytes(FieldSeparators separators) =>
        _casePatternHasRawQuoteBytes || separators.CaseQuoteDelimiters != CaseQuoteBytes.None;

    private static ShellValue AggregateSeparator(FieldSeparators separators) =>
        separators.HasNonSpaceFirst ? separators.CompactFirst : Space;

    private ShellValue QuotedFieldJoin(FieldSeparators separators) =>
        separators.UsesIndexedBinding && !separators.IsEmpty ? _variables.FirstFieldJoin(separators) : AggregateSeparator(separators);

    private bool ContainsAggregateSeparator(ref FieldSeparators separators, ShellValue first, ShellValue value)
    {
        if (value.Bytes.Span.SequenceEqual(first.Bytes.Span))
            return true;
        if (separators.IsEmpty)
            return false;

        var bytes = value.Bytes.Span;
        if (Rune.DecodeFromUtf8(bytes, out var character, out _) == OperationStatus.Done)
        {
            separators = separators.PrepareCharacters(_variables, _memory, _cancellationToken);
            return separators.Contains(character);
        }
        separators = separators.PrepareBytes(_variables, _memory, _cancellationToken);
        return separators.Contains(bytes[0]);
    }

    private IReadOnlyList<ExpandedWord> Build(FieldSeparators fieldSeparators, CaseFieldSelection selection) =>
        Build(fieldSeparators, selection, preserveSliceQuotes: false);

    private IReadOnlyList<ExpandedWord> Build(FieldSeparators fieldSeparators, CaseFieldSelection selection, bool preserveSliceQuotes)
    {
        var results = new List<ExpandedWord>();
        AppendTo(results, fieldSeparators, selection, cursor: default, FieldSelection.Word, preserveSliceQuotes, _storage,
            operandJoin: null);
        // The case subject preserves empty-field markers between fields. A lone marker dequotes to empty.
        if (Purpose == ExpansionPurpose.CaseSubject && !IsParameterOperand
            && results.Count == 1 && ReferenceEquals(results[0], QuotedNullField))
            return [];
        return results;
    }

    // Expansions can assign IFS: joins use its value at expansion time, splitting uses the final value.
    internal void AppendTo(List<ExpandedWord> results) =>
        AppendTo(results, FieldSeparators.FromVariables(_variables), CaseFieldSelection.None,
            cursor: default, FieldSelection.Word, preserveSliceQuotes: false, _storage, operandJoin: null);

    private enum FieldSelection : byte { Word, DoubleQuote }

    private void AppendTo(List<ExpandedWord>? results, FieldSeparators fieldSeparators, CaseFieldSelection selection,
        WordCursor cursor, FieldSelection phase, bool preserveSliceQuotes, MemoryCapacity fieldStorage,
        HereDocumentFieldJoin? operandJoin)
    {
        var (firstWord, firstPart, firstPartOffset) = cursor;
        var quotedGroup = phase == FieldSelection.DoubleQuote;
        var hereDocumentOperand = operandJoin != null;
        var splitCasePattern = selection is CaseFieldSelection.All or CaseFieldSelection.First;
        var assembleCasePattern = selection != CaseFieldSelection.None;
        var decodeHereDocumentStar = !quotedGroup && _hereDocumentRawStarCount != 0;
        var splitEncodedHereDocument = !quotedGroup && !AssigningHereDocumentOperand && (_hereDocumentEncodedAtCount != 0
            || _hereDocumentHasAt && decodeHereDocumentStar
            || _hereDocumentAtCount != 0 && _hereDocumentNumberCount != 0 && HasNumericSeparator(ref fieldSeparators));
        var maySplitQuotedAggregate = quotedGroup ? UsesControlQuotedFields && _doubleQuoteHasAggregate
            : SplitsControlQuotedFields && _hasNormalQuotedAggregate;
        var splitIndexedOperand = !quotedGroup && (_indexedSelection == IndexedOperandSelection.Encoded
            || IsIndexedCompound && IsParameterOperand && _hasControlQuotedAggregate);
        var quotedSliceWithAggregate = _hasUnquotedAggregate && _hasQuotedScalarSlice
            && fieldSeparators.CaseQuoteDelimiters != CaseQuoteBytes.None;
        var splitRefreshedIfs = RefreshedIndexedIfs && !InheritsDoubleQuotes && fieldSeparators.UsesIndexedBinding
            && fieldSeparators.CaseQuoteDelimiters != CaseQuoteBytes.None;
        var decodeSlice = !quotedGroup && (_sliceQuoteRemoval.HasValue || quotedSliceWithAggregate || splitRefreshedIfs);
        var preserveAssociativeRuns = decodeSlice && AssociativeInitializer == AssignmentContext.Declaration;
        var commandSlice = decodeSlice && (_sliceQuoteRemoval == SliceQuoteRemoval.SplitFields || quotedSliceWithAggregate || splitRefreshedIfs);
        var selectOperandAt = commandSlice && preserveSliceQuotes && _hasOperandAt && fieldSeparators.HasNonSpaceFirst;
        var splitCommandSlice = commandSlice && (!preserveSliceQuotes || selectOperandAt);
        var quoteDelimiters = assembleCasePattern || maySplitQuotedAggregate || splitIndexedOperand
            || splitCommandSlice || splitEncodedHereDocument
            ? fieldSeparators.CaseQuoteDelimiters : CaseQuoteBytes.None;
        // A group reached under control-byte IFS retains its encoded join until the final field selection.
        var splitQuotedAggregate = maySplitQuotedAggregate && (quoteDelimiters != CaseQuoteBytes.None
            || (quotedGroup ? _doubleQuoteHasControlAggregate : _hasControlQuotedAggregate));
        var decodeScalarJoin = !quotedGroup && !splitQuotedAggregate && _decodeScalarAtJoin;
        var splitEncodedFields = splitQuotedAggregate || splitIndexedOperand || splitCommandSlice || splitEncodedHereDocument;
        var keepCaseSubjectNull = splitQuotedAggregate && !quotedGroup && !IsParameterOperand
            && Purpose == ExpansionPurpose.CaseSubject;
        var decodeQuotedGroup = quotedGroup && _doubleQuoteHasEncodedExpansion;
        var decodeIndexedValue = !quotedGroup && IsIndexedCompound && !IsParameterOperand
            && (_hasControlQuotedAggregate || _decodeIndexedOperandJoin);
        // Assignment quote removal drops unescaped null markers before dequoting the value.
        var removeQuoteNulls = splitCasePattern || splitEncodedFields || decodeIndexedValue || decodeSlice || decodeHereDocumentStar
            || decodeQuotedGroup && Purpose == ExpansionPurpose.Assignment
            || decodeScalarJoin && Purpose != ExpansionPurpose.CaseSubject && !IsParameterOperand;
        var decodeUnsplit = decodeIndexedValue || (decodeSlice || decodeHereDocumentStar) && !splitEncodedFields
            || decodeQuotedGroup && !splitQuotedAggregate || decodeScalarJoin;
        var outputProtected = splitQuotedAggregate || splitEncodedHereDocument || decodeUnsplit;
        var protectDecodedValue = outputProtected && !decodeScalarJoin && (quotedGroup || !splitQuotedAggregate);
        var keepQuotedBytes = hereDocumentOperand || splitIndexedOperand
            || splitQuotedAggregate && !quotedGroup && (InheritsDoubleQuotes || IsParameterOperand && _hasScalarControlAt)
            || commandSlice && preserveSliceQuotes && splitEncodedFields || decodeScalarJoin && IsParameterOperand;
        var singleQuoteSeparator = (splitCasePattern || splitEncodedFields)
            && fieldSeparators.Bytes.Span is [var single] ? single : -1;
        var splitsEscape = (quoteDelimiters & CaseQuoteBytes.Escape) != 0;
        var splitsNull = (quoteDelimiters & CaseQuoteBytes.Null) != 0;
        var encodesCaseQuoting = assembleCasePattern && (_casePatternHasRawQuoteBytes || splitsEscape || splitsNull);
        var encodesQuoting = outputProtected || encodesCaseQuoting || splitIndexedOperand || splitCommandSlice;
        var splitHereDocument = !quotedGroup && _hereDocumentHasAt && !AssigningHereDocumentOperand;
        var splitHereDocumentPunctuation = splitHereDocument && fieldSeparators.Bytes.Span.ContainsAny(HereDocumentPunctuation);
        var aggregateSliceSuppressesSplit = _hasUnquotedAggregateSlice && fieldSeparators.SuppressesIndexedSplitting;
        var splitAggregateOnSpace = (!quotedGroup && (_splitOnSpaces
            || _splitIndirectSliceOnSpaces && !fieldSeparators.SuppressesIndexedSplitting))
            || (_hasNormalQuotedAggregate || _hasUnquotedAggregate && !aggregateSliceSuppressesSplit) && fieldSeparators.IsEmpty;
        var splitOnSpace = splitAggregateOnSpace || splitHereDocument && fieldSeparators.IsEmpty;
        // A selected @ operand resolves non-space IFS before the enclosing word receives its join.
        var splitOperandAt = _hasOperandAt && (fieldSeparators.HasNonSpaceFirst || _hasNormalQuotedAggregate);
        // Preserve the original space joins when the word finishes with a different IFS.
        var joinUnquotedAggregate = !quotedGroup && _hasUnquotedAggregate && !splitAggregateOnSpace;
        var quotedSplitSeparator = _hasNormalQuotedAggregate
            ? splitOnSpace ? Space : fieldSeparators.First : default;
        FieldSeparators.ByteMembership? finalSourceSeparators = null;
        for (var inputIndex = firstWord; inputIndex < _words.Count;)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var first = inputIndex;
            var word = _words[inputIndex++];
            if (assembleCasePattern)
                inputIndex = _words.Count;
            else if (joinUnquotedAggregate || _hasNormalQuotedAggregate)
            {
                while (inputIndex < _words.Count && JoinBoundary(_words[inputIndex]))
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    inputIndex++;
                }
            }
            var joinWords = inputIndex > first + 1;
            if (!joinWords && word.Parts.Count == (first == firstWord ? firstPart : 0))
                continue;
            var split = assembleCasePattern || outputProtected || splitIndexedOperand || splitCommandSlice || quotedGroup || joinWords || splitOperandAt
                || splitHereDocument && word.Parts.Exists(static part => part.Origin == PartOrigin.Expansion)
                || splitHereDocumentPunctuation && word.Parts.Exists(static part => part.Segment.HasHereDocumentPunctuation)
                || (splitAggregateOnSpace ? word.HasUnquotedSpaces : !fieldSeparators.IsEmpty
                    && (word.NeedsSplitting || _hasNormalQuotedAggregate && HasExposedSource(word)));
            if (!split)
            {
                var words = results ?? throw new InvalidOperationException("A here-document operand requires field selection.");
                // Retain completed buffers and decide whether to emit the field in the same pass.
                var segments = new ExpandedSegment[word.Parts.Count];
                var segmentCount = 0;
                SegmentBuilder? loneSliceEscape = null;
                var hasBytes = false;
                var hasProtectedPart = false;
                foreach (var part in word.Parts)
                {
                    if (part.Origin == PartOrigin.LoneSliceEscape)
                    {
                        loneSliceEscape = part.Segment;
                        continue;
                    }
                    var segment = part.Segment.ToSegment() with { CaseQuoteBytes = part.CaseQuoteBytes };
                    if (part.Origin == PartOrigin.CaseQuotedNull)
                        segment = segment with { IsCaseQuotedNull = true };
                    else if (OperandFields != ParameterOperandFields.Default)
                        segment = part.Origin switch
                        {
                            PartOrigin.ExpansionWithProtectedSpaces => segment with { Spaces = OperandSpaces.Protected },
                            PartOrigin.Expansion => segment with { Spaces = OperandSpaces.Exposed },
                            _ => segment,
                        };
                    segments[segmentCount++] = segment;
                    hasBytes |= !segment.Content.IsEmpty;
                    hasProtectedPart |= part.Origin is PartOrigin.Protected or PartOrigin.IndexedOperandExpansion
                        or PartOrigin.QuotedAggregateNull or PartOrigin.SingleEmptyQuotedAt;
                }
                if (!hasBytes && loneSliceEscape != null)
                {
                    segments[segmentCount++] = loneSliceEscape.ToSegment();
                    hasBytes = true;
                }
                if (hasBytes || hasProtectedPart || Purpose == ExpansionPurpose.CasePattern)
                {
                    var emptyAggregateField = !hasBytes && word.HasEmptyAggregateField;
                    IReadOnlyList<ExpandedSegment> emitted = segmentCount == segments.Length
                        ? segments : new ArraySegment<ExpandedSegment>(segments, 0, segmentCount);
                    words.Add(Purpose == ExpansionPurpose.ParameterReplacement && emptyAggregateField && words.Count != 0
                        ? QuotedNullField : new ExpandedWord(emitted, emptyAggregateField));
                }
                continue;
            }

            var (borrowed, borrowedOffset) = operandJoin != null && !joinWords && !preserveAssociativeRuns
                ? BorrowEncodedOperand() : default;
            var completeBorrow = borrowed != null && first == firstWord && inputIndex == _words.Count;
            // A single-byte separator and these flags make the encoded selection independent of other splitting modes.
            var selectsSingleByteOperand = splitEncodedHereDocument && !splitOnSpace && !decodeUnsplit
                && !splitQuotedAggregate && !splitIndexedOperand && !splitCommandSlice && singleQuoteSeparator is >= 0 and < 0x80;
            var cacheSeparator = completeBorrow && selectsSingleByteOperand ? singleQuoteSeparator : -1;
            var borrowsEncodedTail = hereDocumentOperand && !joinWords && !preserveAssociativeRuns && selectsSingleByteOperand
                && singleQuoteSeparator is CaseQuoteEscape or CaseQuoteNull;
            if (operandJoin != null && borrowsEncodedTail && first == firstWord && inputIndex == _words.Count)
                operandJoin.StableSeparator = singleQuoteSeparator;
            var encoded = borrowed == null ? default : borrowed.Memory[borrowedOffset..];
            if (cacheSeparator >= 0 && borrowed?.IsStableHereDocumentSelection(cacheSeparator, borrowedOffset) == true)
            {
                operandJoin?.Keep(encoded);
                return;
            }

            using var caseFieldScratch = assembleCasePattern ? new MemoryCapacity(_memory.Budget, 0) : null;
            if (operandJoin == null)
                _memory.Charge(fieldStorage, 256);
            var field = new List<SegmentBuilder>();
            SegmentBuilder? firstUnquotedSegment = null;
            var borrowedTail = false;
            var emitEmpty = false;
            SegmentBuilder? loneSliceEscapeInField = null;
            var caseNullCount = 0;
            var pendingBreak = false;
            // Bash starts aggregate splitting without trimming a leading run of IFS whitespace.
            var combineLeadingAggregateDelimiter = first == firstWord && Purpose == ExpansionPurpose.Normal
                && !quotedGroup && !encodesQuoting && !splitOnSpace
                && (_hasNormalQuotedAggregate || _hasAggregateFieldSplit || _hasOperandAt);
            ReadOnlyMemory<byte> pendingSlice = default;
            var pendingSliceQuoted = false;
            using var pendingBytes = new ByteMemoryBuilder(0, _memory.Budget);
            using var quoteScratch = new MemoryCapacity(_memory.Budget, 0);
            var quoteRuns = new List<QuoteRun>();

            if (borrowed != null)
            {
                pendingSlice = encoded;
                // Only a borrow covering the complete operand can keep its original parts.
                if (completeBorrow)
                    operandJoin?.CompareWith(encoded);
            }
            else
            {
                for (var wordIndex = first; wordIndex < inputIndex; wordIndex++)
                {
                    if (wordIndex > first)
                    {
                        var boundary = _words[wordIndex];
                        if (encodesQuoting)
                        {
                            pendingBytes.Append(boundary.SeparatorBefore.Bytes);
                            if (preserveAssociativeRuns && !boundary.SeparatorBefore.IsEmpty)
                                RecordQuoteRun(globQuoted: false);
                        }
                        else
                        {
                            if (!splitCasePattern)
                                FlushExpansion();
                            if (boundary.BoundaryBefore == WordBoundary.ProtectedQuoteSeparator)
                                AppendLiteral(boundary.SeparatorBefore.Bytes, globQuoted: true);
                            else
                                QueueExpansion(boundary.SeparatorBefore.Bytes, globQuoted: false);
                        }
                    }
                    var parts = _words[wordIndex].Parts;
                    var partIndex = wordIndex == firstWord ? firstPart : 0;
                    if (wordIndex == firstWord && firstPartOffset is { } offset && partIndex < parts.Count)
                    {
                        // Only the bytes appended after the saved cursor belong to the operand.
                        var tail = parts[partIndex++];
                        if (tail.Segment.Length > offset)
                            BufferQuotePart(tail, offset);
                    }
                    for (; partIndex < parts.Count; partIndex++)
                    {
                        if (HasFirstCasePatternField())
                            return;
                        var part = parts[partIndex];
                        if (borrowsEncodedTail && partIndex == parts.Count - 1 && part.Origin == PartOrigin.EncodedQuotedExpansion
                            && pendingBytes.WrittenSpan is [.., < 0x80 and not CaseQuoteEscape])
                        {
                            // The prefix ends at a complete character and quote boundary. These IFS bytes
                            // leave no whitespace state across the two spans, so the tail can be borrowed.
                            FlushExpansion();
                            if (operandJoin is { StableSeparator: >= 0 } stableJoin
                                && part.Segment.IsStableHereDocumentSelection(stableJoin.StableSeparator, 0))
                                stableJoin.AppendStableTail(part.Segment,
                                    partIndex > firstPart || firstPartOffset is null);
                            else
                                pendingSlice = part.Segment.Memory;
                        }
                        else
                            AppendPart(part);
                    }
                }
            }
            if (HasFirstCasePatternField())
                return;
            FlushExpansion();
            if (HasFirstCasePatternField())
                return;
            CompleteField();
            if (cacheSeparator >= 0 && operandJoin is { KeepsInput: true })
                borrowed?.RememberStableHereDocumentSelection(cacheSeparator, borrowedOffset);
            if (HasFirstCasePatternField())
                return;

            (SegmentBuilder? Segment, int Offset) BorrowEncodedOperand()
            {
                var index = first == firstWord ? firstPart : 0;
                var offset = first == firstWord ? firstPartOffset : null;
                if (offset is { } end && index < word.Parts.Count && word.Parts[index].Segment.Length == end)
                {
                    index++;
                    offset = null;
                }
                // The input segment stays unchanged until the selected operand is published.
                if (word.Parts.Count == index + 1 && word.Parts[index] is { Origin: PartOrigin.EncodedQuotedExpansion } part)
                    return (part.Segment, offset.GetValueOrDefault());
                return default;
            }

            void AppendPart(InputPart part)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (part.Origin == PartOrigin.LoneSliceEscape)
                {
                    FlushExpansion();
                    ApplyPendingBreak();
                    if (operandJoin != null)
                        operandJoin.StableSeparator = -1;
                    loneSliceEscapeInField = part.Segment;
                    return;
                }
                if (encodesQuoting)
                {
                    var start = pendingBytes.Length;
                    BufferQuotePart(part, offset: 0);
                    if (preserveAssociativeRuns && pendingBytes.Length != start)
                    {
                        // Associative declarations remove quote pairs from quoted and expanded values
                        // after the complete encoded word has passed through quote removal.
                        var eligible = part.Segment.IsGlobQuoted || (part.CaseQuoteBytes & CaseQuoteBytes.Expansion) != 0;
                        RecordQuoteRun(eligible);
                    }
                    return;
                }
                if (part.Origin == PartOrigin.CaseQuotedNull)
                {
                    FlushExpansion();
                    if (!HasFirstCasePatternField())
                        ApplyPendingBreak();
                    if (!HasFirstCasePatternField())
                    {
                        caseNullCount = Math.Min(2, caseNullCount + Math.Min(2, part.Segment.Length));
                        emitEmpty = true;
                    }
                    return;
                }
                if (splitHereDocumentPunctuation && part.Segment.HasHereDocumentPunctuation
                    && part.Segment.HereDocumentRuns is { } runs)
                {
                    AppendHereDocumentRuns(part.Segment.Memory, runs, 0, encode: false);
                    return;
                }
                if ((splitHereDocument || splitCasePattern) && part.Origin == PartOrigin.Protected)
                {
                    if (splitCasePattern && part.Segment.IsEmpty)
                        return;
                    // The input owns this segment through emission. Retain it without copying its bytes.
                    FlushExpansion();
                    if (HasFirstCasePatternField())
                        return;
                    ApplyPendingBreak();
                    if (HasFirstCasePatternField())
                        return;
                    if (part.Segment.IsEmpty)
                        emitEmpty = true;
                    else
                    {
                        AddFieldSegment(part.Segment);
                        borrowedTail = true;
                    }
                    return;
                }
                var value = part.Segment.ToValue();
                var quoted = part.Segment.IsGlobQuoted;
                if (part.Origin is PartOrigin.Protected or PartOrigin.QuotedAggregateNull or PartOrigin.SingleEmptyQuotedAt
                    || part.Origin == PartOrigin.IndexedOperandExpansion && _indexedSelection == IndexedOperandSelection.None
                    || !quotedGroup && part.Origin == PartOrigin.QuotedNumber
                    || splitAggregateOnSpace && part.Origin == PartOrigin.ExpansionWithProtectedSpaces)
                {
                    if (value.IsEmpty)
                    {
                        FlushExpansion();
                        ApplyPendingBreak();
                        emitEmpty = true;
                    }
                    else
                    {
                        AppendLiteral(value.Bytes, quoted);
                    }
                }
                else if (part.Origin is PartOrigin.Expansion or PartOrigin.IndexedOperandExpansion
                    or PartOrigin.ExpansionWithProtectedSpaces or PartOrigin.QuotedNumber)
                {
                    var bytes = value.Bytes;
                    if (part.Origin == PartOrigin.ExpansionWithProtectedSpaces)
                    {
                        while (bytes.Span.IndexOf((byte)' ') is >= 0 and var space)
                        {
                            _cancellationToken.ThrowIfCancellationRequested();
                            QueueExpansion(bytes[..space], quoted);
                            var length = bytes.Span[space..].IndexOfAnyExcept((byte)' ');
                            var afterSpace = length < 0 ? bytes.Length : space + length;
                            AppendLiteral(bytes[space..afterSpace], quoted);
                            bytes = bytes[afterSpace..];
                        }
                    }
                    QueueExpansion(bytes, quoted);
                }
                else
                {
                    var bytes = value.Bytes;
                    var sourceSeparators = EarlierSourceSeparators(part);
                    if (sourceSeparators == default(FieldSeparators.ByteMembership))
                    {
                        QueueExpansion(bytes, quoted);
                        return;
                    }
                    for (var position = 0; position < bytes.Length;)
                    {
                        _cancellationToken.ThrowIfCancellationRequested();
                        var length = Utf8Text.FirstCharacterLength(bytes.Span[position..]);
                        // With a changed IFS, protect only leading source bytes that belonged to the earlier IFS.
                        var protectedLength = sourceSeparators == null || sourceSeparators.Value.Contains(bytes.Span[position])
                            ? 1 : 0;
                        if (protectedLength != 0)
                            AppendLiteral(bytes.Slice(position, protectedLength), quoted);
                        if (length > protectedLength)
                            QueueExpansion(bytes.Slice(position + protectedLength, length - protectedLength), quoted);
                        position += length;
                    }
                }
            }

            void BufferQuotePart(InputPart part, int offset)
            {
                var segmentBytes = part.Segment.Bytes;
                var bytes = segmentBytes[offset..];
                if (part.Origin == PartOrigin.EncodedQuotedExpansion)
                {
                    pendingBytes.Append(bytes);
                    return;
                }
                if ((splitEncodedHereDocument || decodeHereDocumentStar) && part.Segment.HereDocumentRuns is { Count: > 0 } runs)
                {
                    AppendHereDocumentRuns(part.Segment.Memory, runs, offset, encode: true);
                    return;
                }
                if (part.Origin == PartOrigin.SingleEmptyQuotedAt && (quotedGroup || keepQuotedBytes))
                {
                    emitEmpty = true;
                    return;
                }
                if (part.Origin == PartOrigin.QuotedAggregateNull
                    || part.Origin == PartOrigin.SingleEmptyQuotedAt
                    || splitQuotedAggregate && bytes.IsEmpty && part.Origin == PartOrigin.Protected)
                {
                    pendingBytes.Append(CaseQuoteNull);
                    return;
                }
                if (part.Origin == PartOrigin.CaseQuotedNull)
                {
                    pendingBytes.Append(bytes);
                    return;
                }

                // Bash's quote bytes become visible to the splitter when IFS contains them.
                var rawBytes = part.CaseQuoteBytes;
                var quoteAll = decodeSlice
                    ? part.Segment.IsGlobQuoted && (rawBytes & CaseQuoteBytes.OperandField) == 0
                    : part.Origin == PartOrigin.Protected && (!decodeScalarJoin || part.Segment.IsGlobQuoted)
                        || decodeUnsplit && !decodeScalarJoin && !decodeHereDocumentStar
                        || !splitIndexedOperand && part.Origin == PartOrigin.IndexedOperandExpansion
                        || splitQuotedAggregate && !quotedGroup && part.Origin == PartOrigin.QuotedNumber;
                if (quoteAll)
                {
                    BufferFullyQuoted(bytes);
                    return;
                }
                if ((rawBytes & CaseQuoteBytes.Expansion) != 0 && !decodeSlice)
                    rawBytes = CaseQuoteBytes.None;
                var protectedBytes = (splitQuotedAggregate || splitIndexedOperand)
                    && (rawBytes & (CaseQuoteBytes.Captured | CaseQuoteBytes.Expansion)) == 0
                    ? quoteDelimiters : rawBytes;
                var sourceIfs = part.Origin != PartOrigin.Source ? null
                    : splitCommandSlice ? SourceSeparators(part.SourceSeparators) : splitQuotedAggregate ? EarlierSourceSeparators(part) : null;
                var releaseSpaceProtection = splitRefreshedIfs && (rawBytes & CaseQuoteBytes.ReleaseSpaceProtectionOnRefresh) != 0;
                var protectSpace = commandSlice && (part.Origin == PartOrigin.ExpansionWithProtectedSpaces && !releaseSpaceProtection
                    || (rawBytes & CaseQuoteBytes.ProtectSpace) != 0);
                if (sourceIfs == null && !protectSpace && !bytes.ContainsAny(CaseQuoteEscape, CaseQuoteNull))
                {
                    pendingBytes.Append(bytes);
                    return;
                }
                for (var position = 0; position < bytes.Length;)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var length = Utf8Text.FirstCharacterLength(bytes[position..]);
                    if (sourceIfs?.Contains(bytes[position]) == true || protectSpace && bytes[position] == (byte)' '
                        || bytes[position] == CaseQuoteEscape && (protectedBytes & CaseQuoteBytes.Escape) == 0
                        || bytes[position] == CaseQuoteNull && (protectedBytes & CaseQuoteBytes.Null) == 0)
                        pendingBytes.Append(CaseQuoteEscape);
                    pendingBytes.Append(bytes.Slice(position, length));
                    position += length;
                }
            }

            void AppendHereDocumentRuns(ReadOnlyMemory<byte> bytes, IReadOnlyList<HereDocumentRun> runs, int offset, bool encode)
            {
                // Numbers and source punctuation can be exposed even when they share a segment with scalar values.
                for (var index = FindHereDocumentRun(runs, offset); index < runs.Count; index++)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var run = runs[index];
                    if (!encode && run.SourceSeparators == null)
                        continue;
                    if (offset < run.Start)
                        AppendProtected(bytes[offset..run.Start]);
                    var remaining = bytes[Math.Max(offset, run.Start)..run.End];
                    if (run.SourceSeparators is { } sourceSeparators)
                    {
                        var sourcePunctuation = ExposedHereDocumentPunctuation(SourceSeparators(sourceSeparators));
                        while (remaining.Span.IndexOfAny(sourcePunctuation) is >= 0 and var next)
                        {
                            _cancellationToken.ThrowIfCancellationRequested();
                            AppendProtected(remaining[..next]);
                            var punctuation = remaining.Slice(next, 1);
                            if (encode)
                                pendingBytes.Append(punctuation);
                            else
                                QueueExpansion(punctuation, globQuoted: true);
                            remaining = remaining[(next + 1)..];
                        }
                        AppendProtected(remaining);
                    }
                    else
                        pendingBytes.Append(remaining);
                    offset = run.End;
                }
                AppendProtected(bytes[offset..]);

                void AppendProtected(ReadOnlyMemory<byte> value)
                {
                    if (value.IsEmpty)
                        return;
                    if (encode)
                        BufferFullyQuoted(value.Span);
                    else
                        AppendLiteral(value, globQuoted: true);
                }
            }

            void BufferFullyQuoted(ReadOnlySpan<byte> input)
            {
                Span<byte> buffer = stackalloc byte[QuoteChunkSize];
                while (!input.IsEmpty)
                {
                    var length = EncodeFullyQuotedChunk(ref input, buffer);
                    pendingBytes.Append(buffer[..length]);
                }
            }

            void QueueExpansion(ReadOnlyMemory<byte> bytes, bool globQuoted)
            {
                if (bytes.IsEmpty)
                    return;
                if (pendingBytes.Length == 0)
                {
                    if (pendingSlice.IsEmpty)
                    {
                        pendingSlice = bytes;
                        pendingSliceQuoted = globQuoted;
                        return;
                    }
                    // Adjacent spans can form one separator character. Combine them before decoding.
                    BufferExpansion(pendingSlice, pendingSliceQuoted);
                    pendingSlice = default;
                }
                BufferExpansion(bytes, globQuoted);
            }

            void BufferExpansion(ReadOnlyMemory<byte> bytes, bool globQuoted)
            {
                pendingBytes.Append(bytes);
                RecordQuoteRun(globQuoted);
            }

            void RecordQuoteRun(bool globQuoted)
            {
                var run = new QuoteRun(pendingBytes.Length, globQuoted);
                if (quoteRuns.Count > 0 && quoteRuns[^1].IsGlobQuoted == globQuoted)
                    quoteRuns[^1] = run;
                else
                {
                    // Cover both backing arrays at list growth, then reuse that allowance on every flush.
                    var needed = 32L * (quoteRuns.Count + 1L) + 32;
                    if (needed > quoteScratch.Bytes)
                        quoteScratch.Resize(needed);
                    quoteRuns.Add(run);
                }
            }

            void AppendLiteral(ReadOnlyMemory<byte> bytes, bool globQuoted)
            {
                FlushExpansion();
                if (bytes.IsEmpty || HasFirstCasePatternField())
                    return;
                ApplyPendingBreak();
                if (!HasFirstCasePatternField())
                    AppendBytes(bytes, globQuoted, borrowInput: false);
            }

            void AddFieldSegment(SegmentBuilder segment)
            {
                if (operandJoin != null)
                {
                    operandJoin.Append(segment.Bytes);
                    return;
                }
                if (caseFieldScratch is { } scratch && field.Count == field.Capacity)
                {
                    // The splitter's initial estimate covers the first four references.
                    if (field.Capacity == 0)
                        field.Capacity = 4;
                    else
                        _memory.PrepareListCapacity(scratch, field, 1);
                }
                field.Add(segment);
            }

            void AppendBytes(ReadOnlyMemory<byte> bytes, bool globQuoted, bool borrowInput, bool compactCopy = false)
            {
                combineLeadingAggregateDelimiter = false;
                if (operandJoin != null)
                {
                    operandJoin.Append(bytes.Span);
                    return;
                }
                var protectedCaseBytes = encodesCaseQuoting && globQuoted;
                if (field.Count == 0 || borrowedTail || field[^1].IsGlobQuoted != globQuoted)
                {
                    if (compactCopy && !borrowInput && !globQuoted && field.Count == 0)
                    {
                        // Field completion retains the bytes independently of the builder.
                        firstUnquotedSegment ??= new SegmentBuilder(false, _memory, fieldStorage);
                        firstUnquotedSegment.ClearCompletedField();
                        AddFieldSegment(firstUnquotedSegment);
                    }
                    else
                    {
                        AddFieldSegment(new SegmentBuilder(globQuoted, _memory, fieldStorage)
                        {
                            IsCasePatternIfsProtected = protectedCaseBytes,
                        });
                    }
                    borrowedTail = false;
                }
                if (borrowInput)
                    field[^1].AppendBorrowed(bytes);
                else if (compactCopy)
                    field[^1].AppendCompact(bytes.Span);
                else
                    field[^1].AppendCopy(bytes.Span);
            }

            void FlushExpansion()
            {
                var buffered = pendingBytes.Length != 0;
                var bytes = buffered ? pendingBytes.ToMemory() : pendingSlice;
                if (bytes.IsEmpty)
                    return;
                var quoteIndex = 0;

                if (selection == CaseFieldSelection.Unsplit || decodeUnsplit)
                {
                    // An enclosing scalar operand still needs the original quote spelling.
                    if (decodeScalarJoin && IsParameterOperand)
                        AppendBytes(bytes, globQuoted: true, borrowInput: false);
                    else if (decodeSlice && preserveSliceQuotes)
                        AppendDecodedBytes(0, bytes.Length, globQuoted: true);
                    else if (bytes.Span is [CaseQuoteNull])
                    {
                        emitEmpty = true;
                        caseNullCount = 1;
                    }
                    else
                        AppendDecodedQuoteBytes(0, bytes.Length);
                    pendingBytes.Truncate(0);
                    quoteRuns.Clear();
                    return;
                }

                var literalStart = 0;
                var position = 0;
                var whitespaceAfterField = false;
                var searchOrdinarySeparator = !encodesQuoting && !hereDocumentOperand && !splitOnSpace;
                var singleByteSeparator = singleQuoteSeparator;
                if (singleByteSeparator < 0 && searchOrdinarySeparator && fieldSeparators.Bytes.Span is [< 0x80 and var separator])
                    singleByteSeparator = separator;
                var searchAsciiSeparator = (hereDocumentOperand || searchOrdinarySeparator) && !splitOnSpace
                    && singleByteSeparator is >= 0 and < 0x80;
                var span = bytes.Span;
                while (position < span.Length)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var firstByte = span[position];
                    if (searchAsciiSeparator && span.Length - position >= 16
                        && firstByte != singleByteSeparator && (searchOrdinarySeparator || firstByte != CaseQuoteEscape))
                    {
                        // An ASCII separator cannot be part of a multibyte scalar. Keep the original
                        // bytes for emission and stop before either the separator or a quote escape.
                        // Bound the search so cancellation is checked between windows.
                        var window = span.Slice(position, Math.Min(span.Length - position, 4096));
                        var next = searchOrdinarySeparator ? window.IndexOf((byte)singleByteSeparator)
                            : window.IndexOfAny((byte)singleByteSeparator, CaseQuoteEscape);
                        position += next >= 0 ? next : window.Length;
                        whitespaceAfterField = false;
                        continue;
                    }

                    if (encodesQuoting && firstByte == CaseQuoteEscape
                        && position + 1 < span.Length
                        && (!splitsEscape || !whitespaceAfterField && !splitsNull && span[position + 1] == CaseQuoteNull))
                    {
                        whitespaceAfterField = false;
                        position += 1 + Utf8Text.FirstCharacterLength(span[(position + 1)..]);
                        continue;
                    }
                    var status = Rune.DecodeFromUtf8(span[position..], out var character, out var length);
                    var isCharacter = status == OperationStatus.Done;
                    if (!isCharacter)
                        length = 1;
                    bool isDelimiter;
                    if (splitOnSpace)
                    {
                        isDelimiter = isCharacter && character.Value == ' ';
                    }
                    else if (singleByteSeparator >= 0)
                    {
                        // A single byte serves as its own membership index.
                        isDelimiter = length == 1 && firstByte == singleByteSeparator;
                    }
                    else
                    {
                        fieldSeparators = isCharacter
                            ? fieldSeparators.PrepareCharacters(_variables, _memory, _cancellationToken)
                            : fieldSeparators.PrepareBytes(_variables, _memory, _cancellationToken);
                        isDelimiter = isCharacter ? fieldSeparators.Contains(character)
                            : fieldSeparators.Contains(firstByte);
                    }
                    if (!isDelimiter)
                    {
                        whitespaceAfterField = false;
                        position += length;
                        continue;
                    }

                    if (position > literalStart)
                    {
                        AppendPendingBytes(literalStart, position);
                        if (HasFirstCasePatternField())
                            return;
                    }
                    if (isCharacter && FieldSeparators.HasWhitespaceSemantics(character))
                    {
                        // Adjacent expansions can contribute to the same whitespace boundary.
                        pendingBreak = true;
                        // After a completed field, a following non-whitespace IFS byte joins this delimiter.
                        whitespaceAfterField |= splitEncodedFields && position > literalStart;
                    }
                    else
                    {
                        whitespaceAfterField = false;
                        if (combineLeadingAggregateDelimiter && pendingBreak && field.Count == 0 && !emitEmpty)
                        {
                            // The first non-whitespace IFS byte belongs to the leading whitespace delimiter.
                            combineLeadingAggregateDelimiter = false;
                            pendingBreak = false;
                        }
                        else
                        {
                            emitEmpty = true;
                            if ((splitCasePattern || keepCaseSubjectNull) && field.Count == 0 && caseNullCount == 0)
                                caseNullCount = 1;
                            StartNewField();
                            if (HasFirstCasePatternField())
                                return;
                        }
                    }
                    position += length;
                    literalStart = position;
                }

                if (literalStart < bytes.Length)
                {
                    AppendPendingBytes(literalStart, bytes.Length);
                }
                if (buffered)
                {
                    // Output segments own copies made from reusable scratch.
                    pendingBytes.Truncate(0);
                    quoteRuns.Clear();
                }
                pendingSlice = default;

                void AppendPendingBytes(int start, int end)
                {
                    ApplyPendingBreak();
                    if (HasFirstCasePatternField())
                        return;
                    if (encodesQuoting)
                    {
                        AppendDecodedQuoteBytes(start, end);
                        return;
                    }
                    if (!buffered)
                    {
                        // Case fields can share their input. Other fields own their retained bytes.
                        AppendBytes(bytes[start..end], pendingSliceQuoted, borrowInput: splitCasePattern, compactCopy: true);
                        return;
                    }
                    AppendQuoteRuns(start, end);
                }

                void AppendDecodedBytes(int start, int end, bool globQuoted)
                {
                    if (preserveAssociativeRuns)
                        AppendQuoteRuns(start, end);
                    else
                        AppendBytes(bytes[start..end], globQuoted, borrowInput: false);
                }

                void AppendQuoteRuns(int start, int end)
                {
                    while (start < end)
                    {
                        _cancellationToken.ThrowIfCancellationRequested();
                        while (start >= quoteRuns[quoteIndex].End)
                            quoteIndex++;
                        var run = quoteRuns[quoteIndex];
                        var next = Math.Min(end, run.End);
                        AppendBytes(bytes[start..next], run.IsGlobQuoted, borrowInput: false);
                        start = next;
                    }
                }

                void AppendDecodedQuoteBytes(int start, int end)
                {
                    var span = bytes.Span;
                    if (keepCaseSubjectNull && end - start == 1 && span[start] == CaseQuoteNull)
                        caseNullCount = Math.Min(2, caseNullCount + 1);
                    if (splitQuotedAggregate || splitIndexedOperand)
                        emitEmpty = true;
                    var tokenHasBytes = false;
                    while (start < end)
                    {
                        _cancellationToken.ThrowIfCancellationRequested();
                        var nextControl = span[start..end].IndexOfAny(CaseQuoteEscape, CaseQuoteNull);
                        if (nextControl < 0)
                        {
                            AppendDecodedBytes(start, end, globQuoted: protectDecodedValue);
                            return;
                        }
                        if (nextControl > 0)
                        {
                            AppendDecodedBytes(start, start + nextControl, globQuoted: protectDecodedValue);
                            start += nextControl;
                            tokenHasBytes = true;
                        }
                        var quote = span[start] == CaseQuoteEscape && start + 1 < end;
                        var spellingStart = start;
                        if (quote)
                            start++;
                        else if (removeQuoteNulls && span[start] == CaseQuoteNull)
                        {
                            if (splitCasePattern)
                                caseNullCount = Math.Min(2, caseNullCount + 1);
                            emitEmpty = true;
                            start++;
                            continue;
                        }
                        else if (!keepQuotedBytes && (outputProtected || splitCommandSlice) && span[start] == CaseQuoteEscape
                            && (!decodeHereDocumentStar || AssigningHereDocumentOperand)
                            && (decodeIndexedValue || tokenHasBytes || decodeSlice
                                && _sliceQuoteRemoval == SliceQuoteRemoval.PrefixedAssignment))
                            return;
                        var length = Utf8Text.FirstCharacterLength(span[start..end]);
                        var begin = keepQuotedBytes ? spellingStart : start;
                        AppendDecodedBytes(begin, start + length, globQuoted: quote || protectDecodedValue);
                        tokenHasBytes = true;
                        start += length;
                    }
                }
            }

            void ApplyPendingBreak()
            {
                if (!pendingBreak)
                    return;
                pendingBreak = false;
                if (field.Count > 0 || operandJoin?.HasFieldBytes == true || emitEmpty || loneSliceEscapeInField != null)
                    StartNewField();
            }

            void StartNewField()
            {
                if (!splitCasePattern && operandJoin == null)
                    _memory.Charge(fieldStorage, 256);
                combineLeadingAggregateDelimiter = false;
                pendingBreak = false;
                CompleteField();
            }

            void CompleteField()
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (operandJoin != null)
                {
                    if (!operandJoin.HasFieldBytes && loneSliceEscapeInField != null)
                        operandJoin.Append(loneSliceEscapeInField.Bytes);
                    operandJoin.CompleteField(emitEmpty);
                    emitEmpty = false;
                    loneSliceEscapeInField = null;
                    return;
                }
                if (field.Count == 0 && loneSliceEscapeInField != null)
                    field.Add(loneSliceEscapeInField);
                if (field.Count == 0 && !emitEmpty)
                    return;
                var words = results ?? throw new InvalidOperationException("Field selection requires a result list.");
                if (assembleCasePattern)
                    _memory.PrepareListCapacity(fieldStorage, words, 1);
                if (assembleCasePattern && field.Count == 0 && caseNullCount == 1)
                    words.Add(CaseQuotedNullField);
                else if (keepCaseSubjectNull && field.Count == 0 && caseNullCount == 1)
                    words.Add(QuotedNullField);
                else
                {
                    if (assembleCasePattern)
                        _memory.Charge(fieldStorage, 64L + MemoryCapacity.ArrayBackingBytes<ExpandedSegment>(field.Count));
                    ExpandedSegment[] segments = field.Count == 0 ? [] : new ExpandedSegment[field.Count];
                    for (var index = 0; index < segments.Length; index++)
                        segments[index] = field[index].ToSegment() with
                        {
                            CaseQuoteBytes = assembleCasePattern ? CaseQuoteBytes.Captured : CaseQuoteBytes.None,
                        };
                    words.Add(new ExpandedWord(segments));
                }
                field.Clear();
                emitEmpty = false;
                loneSliceEscapeInField = null;
                caseNullCount = 0;
            }
        }

        bool HasFirstCasePatternField() => selection == CaseFieldSelection.First && results is { Count: > 0 };

        FieldSeparators.ByteMembership? EarlierSourceSeparators(InputPart part)
        {
            if (splitOnSpace || SourceSeparators(part.SourceSeparators) is not { } earlier)
                return null;
            finalSourceSeparators ??= FieldSeparators.CaptureSourceBytes(
                ref fieldSeparators, _variables, _memory, _cancellationToken);
            return earlier == finalSourceSeparators ? null : earlier;
        }

        FieldSeparators.ByteMembership? SourceSeparators(int sourceSeparators) =>
            sourceSeparators switch
            {
                UntrackedSourceSeparators => null,
                EmptySourceSeparators => default(FieldSeparators.ByteMembership),
                DefaultSourceSeparators => FieldSeparators.ByteMembership.Default,
                _ => _sourceSeparators?[sourceSeparators - 1],
            };

        bool HasExposedSource(InputWord word)
        {
            foreach (var part in word.Parts)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (EarlierSourceSeparators(part) != null)
                    return true;
            }
            return false;
        }

        bool JoinBoundary(InputWord word) => word.BoundaryBefore switch
        {
            WordBoundary.UnquotedAggregate => joinUnquotedAggregate,
            WordBoundary.QuotedAggregate => outputProtected || splitIndexedOperand || quotedGroup || (splitOnSpace
                ? !word.SeparatorBefore.Bytes.Span.SequenceEqual(Space.Bytes.Span)
                : !ContainsAggregateSeparator(ref fieldSeparators, quotedSplitSeparator, word.SeparatorBefore)),
            WordBoundary.ProtectedQuoteSeparator => true,
            _ => false,
        };
    }

    private static SearchValues<byte> ExposedHereDocumentPunctuation(FieldSeparators.ByteMembership? protectedSeparators)
    {
        var protectColon = protectedSeparators?.Contains((byte)':') == true;
        var protectEquals = protectedSeparators?.Contains((byte)'=') == true;
        return (protectColon, protectEquals) switch
        {
            (true, true) => HereDocumentPunctuationWithoutAssignmentSeparators,
            (true, false) => HereDocumentPunctuationWithoutColon,
            (false, true) => HereDocumentPunctuationWithoutEquals,
            _ => HereDocumentPunctuation,
        };
    }

    private SegmentBuilder GetPart(PartOrigin origin, bool globQuoted) =>
        GetPart(origin, globQuoted, UntrackedSourceSeparators);

    private SegmentBuilder GetPart(PartOrigin origin, bool globQuoted, int sourceSeparators) =>
        GetPart(origin, globQuoted, sourceSeparators,
            Purpose == ExpansionPurpose.CasePattern ? CaseQuoteBytes.Captured : CaseQuoteBytes.None);

    private SegmentBuilder GetPart(PartOrigin origin, bool globQuoted, int sourceSeparators, CaseQuoteBytes caseQuoteBytes)
    {
        _casePatternHasRawQuoteBytes |= (caseQuoteBytes & (CaseQuoteBytes.Escape | CaseQuoteBytes.Null)) != 0;
        if (_current.Parts.Count == 0
            || (Purpose is ExpansionPurpose.Normal or ExpansionPurpose.CasePattern) && _doubleQuote != DoubleQuoteState.Outside
                && _current.Parts.Count == _doubleQuoteStart.Part && _words.Count - 1 == _doubleQuoteStart.Word
            || _current.Parts[^1].Origin != origin
            || origin == PartOrigin.QuotedAggregateNull
            || _current.Parts[^1].SourceSeparators != sourceSeparators
            || _current.Parts[^1].CaseQuoteBytes != caseQuoteBytes
            || _current.Parts[^1].Segment.IsGlobQuoted != globQuoted)
        {
            var segment = new SegmentBuilder(globQuoted, _memory, _storage)
            {
                IsCasePatternIfsProtected = Purpose == ExpansionPurpose.CasePattern && origin == PartOrigin.Protected,
            };
            _current.Parts.Add(new InputPart(origin, caseQuoteBytes, sourceSeparators, segment));
        }
        return _current.Parts[^1].Segment;
    }

    private enum PartOrigin : byte
    {
        /// <summary>Literal source characters with leading-byte protection from the IFS at emission.</summary>
        Source,
        /// <summary>Quoted values or literal expansion results; every byte is protected.</summary>
        Protected,
        /// <summary>An empty value from a quoted aggregate remains a marker during control-byte splitting.</summary>
        QuotedAggregateNull,
        /// <summary>A whole at expansion's single empty value contributes no marker inside a nonempty quote group.</summary>
        SingleEmptyQuotedAt,
        /// <summary>Quote bytes produced by an expansion and retained through the quote group.</summary>
        EncodedQuotedExpansion,
        /// <summary>Unquoted slice bytes awaiting the enclosing word's quote removal.</summary>
        Slice,
        /// <summary>Unquoted expansion bytes that can join across adjacent parts before splitting.</summary>
        Expansion,
        /// <summary>Unquoted scalar bytes exposed only during an indexed operand's encoded field selection.</summary>
        IndexedOperandExpansion,
        /// <summary>Spaces in values expanded with empty IFS stay protected during splitting.</summary>
        ExpansionWithProtectedSpaces,
        /// <summary>A trailing Bash slice escape is literal when it is the only byte of a field.</summary>
        LoneSliceEscape,
        /// <summary>Numeric bytes can delimit fields inside a quoted aggregate before they are protected.</summary>
        QuotedNumber,
        /// <summary>A synthesized DEL in a case pattern whose initial empty IFS bypasses splitting.</summary>
        CaseQuotedNull,
    }

    private enum WordBoundary : byte { Fixed, UnquotedAggregate, QuotedAggregate, ProtectedQuoteSeparator }

    private enum IndexedOperandSelection : byte { None, Plain, Encoded }

    private sealed class InputWord
    {
        public List<InputPart> Parts { get; } = [];
        public bool NeedsSplitting { get; set; }
        public bool HasUnquotedSpaces { get; set; }
        public bool HasEmptyAggregateField { get; set; }
        public WordBoundary BoundaryBefore { get; set; }
        public ShellValue SeparatorBefore { get; set; }
    }

    private readonly record struct InputPart(PartOrigin Origin, CaseQuoteBytes CaseQuoteBytes, int SourceSeparators, SegmentBuilder Segment);

    /// <summary>A glob-quote run ending at a byte offset, independent of IFS character boundaries.</summary>
    private readonly record struct QuoteRun(int End, bool IsGlobQuoted);

    // Only source runs carry a separator snapshot. The remaining runs are numeric.
    private readonly record struct HereDocumentRun(int Start, int End, int? SourceSeparators);

    /// <summary>Rejoins selected fields as the splitter emits their encoded bytes.</summary>
    private sealed class HereDocumentFieldJoin(ExpandedWordBuilder owner, ShellValue separator)
    {
        private ReadOnlyMemory<byte> _input;
        private SegmentBuilder? _segment;
        private bool _hasField;
        private int _fieldStart;
        private int _length;

        public int StableSeparator { get; set; } = -1;
        public bool HasFieldBytes => _length > _fieldStart;
        public bool KeepsInput => !_input.IsEmpty && _segment == null && _length == _input.Length;

        public void CompareWith(ReadOnlyMemory<byte> input) => _input = input;

        public void Keep(ReadOnlyMemory<byte> input)
        {
            _input = input;
            _length = input.Length;
        }

        // Finish any borrowed prefix before the caller truncates the input.
        public SegmentBuilder? Finish()
        {
            if (_length == 0)
                return null;
            var segment = Materialize();
            if (StableSeparator >= 0)
                segment.RememberStableHereDocumentSelection(StableSeparator, 0);
            return segment;
        }

        public void AppendStableTail(SegmentBuilder tail, bool discardTail)
        {
            var skip = 0;
            if (StableSeparator == CaseQuoteEscape && tail.Bytes[0] == CaseQuoteNull)
            {
                // The tail's first field merges with the open prefix field.
                if (HasFieldBytes)
                    skip = 1;
                else if (_hasField && _length == 0)
                    StableSeparator = -1;
            }

            if (!HasFieldBytes)
                BeginField();
            var prefix = _segment;
            // Selection has finished reading both pieces. Only a wholly discarded join is mutable here.
            if (!discardTail || !tail.TryPrependJoin(prefix == null ? default : prefix.Bytes, skip))
            {
                Write(tail.Bytes[skip..]);
                return;
            }
            if (prefix != null)
            {
                prefix.Truncate(0);
                owner._hereDocumentSpare = prefix;
            }
            _segment = tail;
            _length = tail.Length;
        }

        public void Append(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
                return;
            if (!HasFieldBytes)
                BeginField();
            Write(bytes);
        }

        public void CompleteField(bool emitEmpty)
        {
            if (!HasFieldBytes)
            {
                if (!emitEmpty)
                    return;
                // With DEL as the separator, the empty-field marker also delimits fields.
                if (StableSeparator == CaseQuoteNull)
                    StableSeparator = -1;
                if (_hasField)
                {
                    // Two initial empty fields produce a marker followed by an escaped marker.
                    // A later selection can consume that first marker.
                    if (_length == 0)
                        StableSeparator = -1;
                    BeginField();
                    Write([CaseQuoteNull]);
                }
            }
            // Delay a first empty field. It contributes a marker only if a second field follows.
            _hasField = true;
            _fieldStart = _length;
        }

        private void BeginField()
        {
            if (!_hasField)
                return;
            if (_length == 0)
                Write([CaseQuoteNull]);
            Write(separator.Bytes.Span);
        }

        private void Write(ReadOnlySpan<byte> bytes)
        {
            // Keep matching bytes in their original segment until selection changes the spelling.
            if (_segment != null || bytes.Length > _input.Length - _length
                || !_input.Span.Slice(_length, bytes.Length).SequenceEqual(bytes))
                Materialize().AppendCopy(bytes);
            _length += bytes.Length;
        }

        private SegmentBuilder Materialize()
        {
            if (_segment is { } existing)
                return existing;
            var segment = owner._hereDocumentSpare
                ?? new SegmentBuilder(isGlobQuoted: true, owner._memory, owner._storage) { IsHereDocumentJoin = true };
            owner._hereDocumentSpare = null;
            segment.AppendCopy(_input.Span[.._length]);
            _segment = segment;
            return segment;
        }
    }

    private static int FindHereDocumentRun(IReadOnlyList<HereDocumentRun> runs, int offset)
    {
        var first = 0;
        var last = runs.Count;
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            if (runs[middle].End <= offset)
                first = middle + 1;
            else
                last = middle;
        }
        return first;
    }

    private sealed class SegmentBuilder
    {
        private readonly EvaluationMemory _memory;
        private readonly MemoryCapacity _storage;
        private ShellValue _retained;
        private ByteMemoryBuilder? _bytes;
        private int _byteStart;
        private List<HereDocumentRun>? _hereDocumentRuns;
        private int _hereDocumentOperandSourceEnd = -1;
        private int _hereDocumentOperandEnd = -1;
        private (int Separator, int Offset, int Length)? _stableHereDocumentSelection;

        public SegmentBuilder(bool isGlobQuoted, EvaluationMemory memory, MemoryCapacity storage)
        {
            memory.Charge(storage, 256);
            _memory = memory;
            _storage = storage;
            IsGlobQuoted = isGlobQuoted;
        }

        public bool IsGlobQuoted { get; }
        public bool IsCasePatternIfsProtected { get; init; }
        public bool IsHereDocumentJoin { get; init; }
        public int Length => _bytes is { } bytes ? bytes.Length - _byteStart : _retained.Bytes.Length;
        public bool IsEmpty => Length == 0;
        public ReadOnlySpan<byte> Bytes => _bytes == null ? _retained.Bytes.Span : _bytes.WrittenSpan[_byteStart..];
        public ReadOnlyMemory<byte> Memory => _bytes == null ? _retained.Bytes : _bytes.ToMemory()[_byteStart..];
        public IReadOnlyList<HereDocumentRun>? HereDocumentRuns => _hereDocumentRuns;
        public bool HasHereDocumentPunctuation => _hereDocumentRuns?.Exists(static run => run.SourceSeparators.HasValue) == true;
        public bool EndsWithHereDocumentOperandSource => _hereDocumentOperandSourceEnd == Length;
        public bool EndsAtHereDocumentOperandBoundary => _hereDocumentOperandEnd == Length;

        public bool IsStableHereDocumentSelection(int separator, int offset) =>
            _stableHereDocumentSelection == (separator, offset, Length);

        public void RememberStableHereDocumentSelection(int separator, int offset) =>
            _stableHereDocumentSelection = (separator, offset, Length);

        public void MarkHereDocumentOperandSource() => _hereDocumentOperandSourceEnd = Length;

        public void ConsumeHereDocumentOperandSeparator(int width)
        {
            Truncate(Length - width);
            _hereDocumentOperandEnd = Length;
        }

        public void MarkHereDocumentRun(int start, int? sourceSeparators)
        {
            if (start == Length)
                return;
            var runs = _hereDocumentRuns ??= [];
            if (runs.Count > 0 && runs[^1].End == start && runs[^1].SourceSeparators == sourceSeparators)
                runs[^1] = runs[^1] with { End = Length };
            else
            {
                _memory.PrepareListCapacity(_storage, runs, 1);
                runs.Add(new HereDocumentRun(start, Length, sourceSeparators));
            }
        }

        public void Truncate(int length)
        {
            if (length == Length)
                return;
            _hereDocumentOperandSourceEnd = -1;
            _hereDocumentOperandEnd = -1;
            _stableHereDocumentSelection = null;
            if (_bytes != null)
            {
                if (length == 0)
                    _byteStart = 0;
                _bytes.Truncate(_byteStart + length);
            }
            else
                _retained = ShellValue.FromBytes(_retained.Bytes[..length]);
            if (_hereDocumentRuns is { } runs)
            {
                var firstRemoved = FindHereDocumentRun(runs, length);
                if (firstRemoved < runs.Count && runs[firstRemoved].Start < length)
                {
                    runs[firstRemoved] = runs[firstRemoved] with { End = length };
                    firstRemoved++;
                }
                runs.RemoveRange(firstRemoved, runs.Count - firstRemoved);
            }
        }

        public void AppendValue(ShellValue value) => AppendValue(value, retainCompactBacking: true);

        public void AppendValue(ShellValue value, bool retainCompactBacking)
        {
            if (value.IsEmpty)
                return;
            if (retainCompactBacking && _bytes == null && _retained.IsEmpty && value.TryGetCompactArrayCapacity(out var capacity))
            {
                // The result retains the array even when its producer gives up its charge.
                _memory.Charge(_storage, 32L + capacity);
                _retained = value;
                return;
            }
            AppendCopy(value.Bytes.Span);
        }

        public void AppendInteger(long value)
        {
            // A single result can retain exact-sized backing. Joined results copy digits
            // from scratch directly into the segment's admitted buffer.
            if (_bytes == null && _retained.IsEmpty)
            {
                AppendValue(ShellValue.FromInteger(value));
                return;
            }

            Span<byte> buffer = stackalloc byte[NumberFormatting.MaximumNumberLength];
            AppendCopy(NumberFormatting.FormatNumber(value, buffer));
        }

        public ShellValue ToValue() => _bytes == null ? _retained : ShellValue.FromBytes(_bytes.ToCompactMemory(_byteStart, _storage));

        public ExpandedSegment ToSegment() => new(ToValue(), IsGlobQuoted)
        {
            IsCasePatternIfsProtected = IsCasePatternIfsProtected,
        };

        /// <summary>Retains a span from immutable input already charged to the result's workspace.</summary>
        public void AppendBorrowed(ReadOnlyMemory<byte> bytes)
        {
            if (_bytes == null && _retained.IsEmpty)
                _retained = ShellValue.FromBytes(bytes);
            else
                AppendCopy(bytes.Span);
        }

        /// <summary>Copies a short first fragment directly to compact, owned backing.</summary>
        public void AppendCompact(ReadOnlySpan<byte> bytes)
        {
            if (_bytes != null || !_retained.IsEmpty || bytes.Length > 32)
            {
                AppendCopy(bytes);
                return;
            }

            _memory.Charge(_storage, MemoryCapacity.ArrayBackingBytes<byte>(bytes.Length));
            _retained = ShellValue.FromBytes(bytes.ToArray());
        }

        /// <summary>Drops builder references after the field has retained its own values.</summary>
        public void ClearCompletedField()
        {
            _retained = default;
            _bytes = null;
            _byteStart = 0;
        }

        public bool TryPrependJoin(ReadOnlySpan<byte> prefix, int skip)
        {
            if (!IsHereDocumentJoin || _bytes is not { } bytes)
                return false;
            var start = _byteStart + skip;
            var length = bytes.Length - start;
            if (start < prefix.Length)
            {
                var required = (long)length + prefix.Length;
                if (required >= ByteMemoryBuilder.MaxMemoryBuilderBytes || !bytes.TryRightAlign(start, (int)required))
                    return false;
                start = bytes.Length - length;
            }
            _byteStart = start - prefix.Length;
            prefix.CopyTo(bytes.WrittenSpan.Slice(_byteStart, prefix.Length));
            _stableHereDocumentSelection = null;
            return true;
        }

        public void AppendCopy(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
                return;
            if (_bytes != null && (_byteStart == 0 || bytes.Length <= _bytes.Capacity - _bytes.Length))
            {
                _bytes.Append(bytes);
                return;
            }

            // Use only the live range if an append needs new backing after a prepend.
            var prefix = Bytes;
            if (bytes.Length > int.MaxValue - prefix.Length)
                throw new ByteMemoryBuilder.LimitExceededException();
            var buffer = new ByteMemoryBuilder(0, _storage);
            var destination = buffer.AppendSpan(prefix.Length + bytes.Length);
            prefix.CopyTo(destination);
            bytes.CopyTo(destination[prefix.Length..]);
            _bytes = buffer;
            _byteStart = 0;
            _retained = ShellValue.Empty;
        }
    }
}
