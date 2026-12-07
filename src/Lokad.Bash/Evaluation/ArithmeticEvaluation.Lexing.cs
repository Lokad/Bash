using System;
using System.Collections.Generic;
using System.Threading;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public static partial class ArithmeticEvaluation
{
    internal enum ArithmeticTokenKind
    {
        End,
        Invalid,
        Number,
        Identifier,
        Operator
    }

    internal enum AssignmentOperator
    {
        Assign,
        Add,
        Subtract,
        Multiply,
        Divide,
        Remainder,
        LeftShift,
        RightShift,
        BitwiseAnd,
        BitwiseXor,
        BitwiseOr,
    }

    internal enum BinaryOperator
    {
        LogicalOr,
        LogicalAnd,
        Equal,
        NotEqual,
        Less,
        LessOrEqual,
        Greater,
        GreaterOrEqual,
        Power,
        LeftShift,
        RightShift,
        Add,
        Subtract,
        Multiply,
        Divide,
        Remainder,
        BitwiseAnd,
        BitwiseXor,
        BitwiseOr,
    }

    internal enum ArithmeticPrecedence
    {
        LogicalOr, LogicalAnd, BitwiseOr, BitwiseXor, BitwiseAnd, Equality,
        Relational, Shift, Additive, Multiplicative, Power
    }

    internal readonly record struct BinaryToken(BinaryOperator Operator, ArithmeticPrecedence Precedence, int Length);

    internal readonly record struct TokenShape(ArithmeticTokenKind Kind, int Length);
    internal readonly record struct CachedToken(TokenShape Shape, ArithmeticErrorKind? NumberError, long Number,
        BinaryToken Binary, AssignmentOperator? Assignment)
    {
        internal ParseProduction GroupProduction { get; init; }
        internal ArithmeticTokenKind AtomicAssignmentRight { get; init; }
    }
    internal readonly record struct CachedReference(VariableReference Syntax, int End, int Bracket, bool IsIncomplete)
    {
        internal WordExpansion.ResolvedVariableReference.Scalar? PreparedScalar { get; init; }
    }

    internal abstract record PreparedBindingOperation;

    internal abstract record PreparedNameOperation(WordExpansion.ResolvedVariableReference.Scalar Name) : PreparedBindingOperation;

    internal sealed record NameBinary(WordExpansion.ResolvedVariableReference.Scalar Name, BinaryOperator Operator,
        long Constant, bool ConstantFirst) : PreparedNameOperation(Name);

    internal sealed record NameUpdate(WordExpansion.ResolvedVariableReference.Scalar Name, BinaryOperator Operator, bool Postfix)
        : PreparedNameOperation(Name);

    internal readonly record struct AssignmentTarget(WordExpansion.ResolvedVariableReference.Scalar Name,
        AssignmentOperator Operator, int OperandStart);

    // Both atomic RHS forms can use the same binding and diagnostic path without reparsing.
    internal readonly struct AtomicRightOperand
    {
        internal long Number { get; }
        internal WordExpansion.ResolvedVariableReference.Scalar? Name { get; }

        internal AtomicRightOperand(long number) => Number = number;
        internal AtomicRightOperand(WordExpansion.ResolvedVariableReference.Scalar name) => Name = name;
    }

    internal abstract record NameAssignment(AssignmentTarget Target) : PreparedBindingOperation
    {
        internal sealed record Atomic(AssignmentTarget Target, AtomicRightOperand Operand) : NameAssignment(Target);
        internal sealed record WithBinaryOperand(AssignmentTarget Target, NameBinary Binary) : NameAssignment(Target);
    }

    internal sealed record ConditionalAssignment(NameBinary Condition, BinaryOperator Operator, NameAssignment Assignment)
        : PreparedBindingOperation;

    internal sealed record ParameterAssignment(AssignmentTarget Target);

    // Literals and single names need no additional heap object beyond the lexical syntax.
    internal readonly struct PreparedShape
    {
        private readonly long _literal;
        private readonly bool _hasLiteral;
        internal long? LiteralValue => _hasLiteral ? _literal : null;
        internal WordExpansion.ResolvedVariableReference.Scalar? SingleName { get; }
        internal PreparedBindingOperation? BindingOperation { get; }

        internal PreparedShape(long literal) { _literal = literal; _hasLiteral = true; }
        internal PreparedShape(WordExpansion.ResolvedVariableReference.Scalar name) => SingleName = name;
        internal PreparedShape(PreparedBindingOperation operation) => BindingOperation = operation;
    }

    internal static ParameterAssignment? PrepareParameterAssignment(ShellSource source, int expansionStart, int expansionEnd,
        MemoryCapacity? memory)
    {
        var bytes = source.AsSpan();
        if (SkipArithmeticBlanks(bytes, expansionEnd, CancellationToken.None) != bytes.Length)
            return null;
        var prefix = bytes[..expansionStart];
        var start = SkipArithmeticBlanks(prefix, 0, CancellationToken.None);
        if (start == prefix.Length)
            return null;
        var name = ReadTokenShape(prefix[start..], CancellationToken.None);
        if (name.Kind != ArithmeticTokenKind.Identifier)
            return null;
        var operatorStart = SkipArithmeticBlanks(prefix, start + name.Length, CancellationToken.None);
        if (operatorStart == prefix.Length)
            return null;
        var operation = ReadTokenShape(prefix[operatorStart..], CancellationToken.None);
        var operatorEnd = operatorStart + operation.Length;
        if (GetAssignment(prefix[operatorStart..operatorEnd]) is not { } assignment
            || SkipArithmeticBlanks(prefix, operatorEnd, CancellationToken.None) != prefix.Length)
            return null;

        memory?.Grow(160);
        var target = new WordExpansion.ResolvedVariableReference.Scalar(ReadReferenceName(source, start, name.Length, memory))
            { IsWholeBindingRead = true };
        return new ParameterAssignment(new AssignmentTarget(target, assignment, expansionStart));
    }

    private static bool IsArithmeticBlank(byte value) => value is (byte)' ' or (byte)'\t' or (byte)'\n';

    private static int SkipArithmeticBlanks(ReadOnlySpan<byte> bytes, int start, CancellationToken cancellationToken)
    {
        const int MaximumScanBytes = 4096;
        if (start >= bytes.Length || !IsArithmeticBlank(bytes[start]))
            return start;

        cancellationToken.ThrowIfCancellationRequested();
        start++;
        while (start < bytes.Length && IsArithmeticBlank(bytes[start]))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = Math.Min(bytes.Length - start, MaximumScanBytes);
            var next = bytes.Slice(start, length).IndexOfAnyExcept((byte)' ', (byte)'\t', (byte)'\n');
            if (next >= 0)
                return start + next;
            start += length;
        }
        return start;
    }

    /// <summary>Checks that an operand has only numeric and operator tokens, with no shell expansions or bindings.</summary>
    internal static bool IsReferenceFree(ReadOnlySpan<byte> expression, CancellationToken cancellationToken)
    {
        while (!expression.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            expression = expression[SkipArithmeticBlanks(expression, 0, cancellationToken)..];
            if (expression.IsEmpty)
                return true;
            var token = ReadTokenShape(expression, cancellationToken);
            if (token.Kind is not (ArithmeticTokenKind.Number or ArithmeticTokenKind.Operator))
                return false;
            expression = expression[token.Length..];
        }
        return true;
    }

    private static BinaryToken GetBinaryToken(ReadOnlySpan<byte> token, ArithmeticTokenKind kind,
        ReadOnlySpan<byte> following, CancellationToken cancellationToken)
    {
        if (kind != ArithmeticTokenKind.Operator)
            return default;

        if (token is [(byte)'+', (byte)'+'] or [(byte)'-', (byte)'-'])
        {
            // A doubled sign before a name stays a mutation token in infix position.
            var next = SkipArithmeticBlanks(following, 0, cancellationToken);
            if (next < following.Length && VariableNames.IsNameStart((char)following[next]))
                return default;
        }

        return token switch
        {
            [(byte)'|', (byte)'|'] => new(BinaryOperator.LogicalOr, ArithmeticPrecedence.LogicalOr, 2),
            [(byte)'&', (byte)'&'] => new(BinaryOperator.LogicalAnd, ArithmeticPrecedence.LogicalAnd, 2),
            [(byte)'|'] => new(BinaryOperator.BitwiseOr, ArithmeticPrecedence.BitwiseOr, 1),
            [(byte)'^'] => new(BinaryOperator.BitwiseXor, ArithmeticPrecedence.BitwiseXor, 1),
            [(byte)'&'] => new(BinaryOperator.BitwiseAnd, ArithmeticPrecedence.BitwiseAnd, 1),
            [(byte)'=', (byte)'='] => new(BinaryOperator.Equal, ArithmeticPrecedence.Equality, 2),
            [(byte)'!', (byte)'='] => new(BinaryOperator.NotEqual, ArithmeticPrecedence.Equality, 2),
            [(byte)'<', (byte)'='] => new(BinaryOperator.LessOrEqual, ArithmeticPrecedence.Relational, 2),
            [(byte)'>', (byte)'='] => new(BinaryOperator.GreaterOrEqual, ArithmeticPrecedence.Relational, 2),
            [(byte)'<'] => new(BinaryOperator.Less, ArithmeticPrecedence.Relational, 1),
            [(byte)'>'] => new(BinaryOperator.Greater, ArithmeticPrecedence.Relational, 1),
            [(byte)'<', (byte)'<'] => new(BinaryOperator.LeftShift, ArithmeticPrecedence.Shift, 2),
            [(byte)'>', (byte)'>'] => new(BinaryOperator.RightShift, ArithmeticPrecedence.Shift, 2),
            [(byte)'+'] or [(byte)'+', (byte)'+'] => new(BinaryOperator.Add, ArithmeticPrecedence.Additive, 1),
            [(byte)'-'] or [(byte)'-', (byte)'-'] => new(BinaryOperator.Subtract, ArithmeticPrecedence.Additive, 1),
            [(byte)'*'] => new(BinaryOperator.Multiply, ArithmeticPrecedence.Multiplicative, 1),
            [(byte)'/'] => new(BinaryOperator.Divide, ArithmeticPrecedence.Multiplicative, 1),
            [(byte)'%'] => new(BinaryOperator.Remainder, ArithmeticPrecedence.Multiplicative, 1),
            [(byte)'*', (byte)'*'] => new(BinaryOperator.Power, ArithmeticPrecedence.Power, 2),
            _ => default
        };
    }

    private static TokenShape ReadTokenShape(ReadOnlySpan<byte> remaining, CancellationToken cancellationToken)
    {
        if (remaining.IsEmpty) return new TokenShape(ArithmeticTokenKind.End, 0);
        ArithmeticTokenKind kind;
        var first = remaining[0];
        var length = 1;
        if (VariableNames.IsNamePart((char)first))
        {
            kind = VariableNames.IsNameStart((char)first) ? ArithmeticTokenKind.Identifier : ArithmeticTokenKind.Number;
            while (length < remaining.Length
                && (VariableNames.IsNamePart((char)remaining[length])
                    || kind == ArithmeticTokenKind.Number && remaining[length] is (byte)'#' or (byte)'@'))
            {
                cancellationToken.ThrowIfCancellationRequested();
                length++;
            }
        }
        else if (first is (byte)'(' or (byte)')' or (byte)'?' or (byte)':' or (byte)',' or (byte)'~'
            or (byte)'+' or (byte)'-' or (byte)'*' or (byte)'/' or (byte)'%' or (byte)'<' or (byte)'>' or (byte)'&' or (byte)'|' or (byte)'^' or (byte)'=' or (byte)'!')
        {
            kind = ArithmeticTokenKind.Operator;
            if (remaining.Length > 1)
            {
                var next = remaining[1];
                if (first == next && first is (byte)'<' or (byte)'>')
                    length = remaining.Length > 2 && remaining[2] == (byte)'=' ? 3 : 2;
                else if (first == next && first is (byte)'+' or (byte)'-' or (byte)'*' or (byte)'&' or (byte)'|'
                    || next == (byte)'=' && first is (byte)'+' or (byte)'-' or (byte)'*' or (byte)'/' or (byte)'%' or (byte)'<' or (byte)'>' or (byte)'&' or (byte)'|' or (byte)'^' or (byte)'=' or (byte)'!')
                    length = 2;
            }
        }
        else
        {
            kind = ArithmeticTokenKind.Invalid;
        }
        return new TokenShape(kind, length);
    }

    private static AssignmentOperator? GetAssignment(ReadOnlySpan<byte> token) => token switch
    {
        [(byte)'='] => AssignmentOperator.Assign,
        [(byte)'+', (byte)'='] => AssignmentOperator.Add,
        [(byte)'-', (byte)'='] => AssignmentOperator.Subtract,
        [(byte)'*', (byte)'='] => AssignmentOperator.Multiply,
        [(byte)'/', (byte)'='] => AssignmentOperator.Divide,
        [(byte)'%', (byte)'='] => AssignmentOperator.Remainder,
        [(byte)'<', (byte)'<', (byte)'='] => AssignmentOperator.LeftShift,
        [(byte)'>', (byte)'>', (byte)'='] => AssignmentOperator.RightShift,
        [(byte)'&', (byte)'='] => AssignmentOperator.BitwiseAnd,
        [(byte)'^', (byte)'='] => AssignmentOperator.BitwiseXor,
        [(byte)'|', (byte)'='] => AssignmentOperator.BitwiseOr,
        _ => null
    };

    private static CachedReference ReadReferenceSyntax(ShellSource source, int start, int nameLength, MemoryCapacity? memory,
        Variables? literalAssociativeVariables)
    {
        var name = ReadReferenceName(source, start, nameLength, memory);
        var reference = VariableReference.ForName(name);
        var end = start + nameLength;
        if (end == source.Length || source.AsSpan()[end] != (byte)'[')
            return new CachedReference(reference, end, -1, false);
        var bracket = end;
        var complete = literalAssociativeVariables?.ResolvesAssociativeArray(name) == true
            ? ArraySubscriptScanner.TryScanLiteral(source, bracket, out var closing)
            : ArraySubscriptScanner.TryScan(new ShellScanContext { SyntaxMemory = memory }, source, bracket, out closing);
        if (!complete)
            return new CachedReference(reference, end, bracket, true);
        reference = VariableReference.ForElement(name, source.Slice(bracket + 1, closing - bracket - 1));
        return new CachedReference(reference, closing + 1, bracket, false);
    }

    private static BindingName ReadReferenceName(ShellSource source, int start, int length, MemoryCapacity? memory)
    {
        memory?.Grow(checked(4L * length));
        return Utf8Text.Decode(source.Bytes.Slice(start, length));
    }

    /// <summary>Immutable lexical decisions owned by source syntax; no binding or execution state is retained.</summary>
    internal sealed class LexicalSyntax
    {
        private readonly record struct Group(int Start, ParseProduction OuterProduction);

        private readonly Dictionary<int, CachedToken>? _tokens;
        private readonly Dictionary<int, CachedReference>? _references;
        private readonly Dictionary<int, int>? _blanks;
        private readonly bool _onlyScalarReferences;
        internal readonly PreparedShape Prepared;
        internal bool CanStartWithBinary { get; }

        private LexicalSyntax(NameBinary binary)
        {
            Prepared = new PreparedShape(binary);
            CanStartWithBinary = true;
        }

        /// <summary>Prepares a read-only index with one name and one literal without retaining token tables.</summary>
        internal static LexicalSyntax? TryPrepareIndexBinary(ShellSource source, MemoryCapacity? memory)
        {
            var bytes = source.AsSpan();
            var firstStart = SkipArithmeticBlanks(bytes, 0, CancellationToken.None);
            var first = ReadTokenShape(bytes[firstStart..], CancellationToken.None);
            if (first.Kind is not (ArithmeticTokenKind.Identifier or ArithmeticTokenKind.Number))
                return null;
            var operatorStart = SkipArithmeticBlanks(bytes, firstStart + first.Length, CancellationToken.None);
            var operation = ReadTokenShape(bytes[operatorStart..], CancellationToken.None);
            var operatorEnd = operatorStart + operation.Length;
            var binary = GetBinaryToken(bytes[operatorStart..operatorEnd], operation.Kind, bytes[operatorEnd..], CancellationToken.None);
            if (!IsPreparedBinaryOperator(binary, operation.Length))
                return null;
            var lastStart = SkipArithmeticBlanks(bytes, operatorEnd, CancellationToken.None);
            var last = ReadTokenShape(bytes[lastStart..], CancellationToken.None);
            var constantFirst = first.Kind == ArithmeticTokenKind.Number;
            if (last.Kind != (constantFirst ? ArithmeticTokenKind.Identifier : ArithmeticTokenKind.Number)
                || SkipArithmeticBlanks(bytes, lastStart + last.Length, CancellationToken.None) != bytes.Length)
                return null;
            var number = constantFirst ? bytes.Slice(firstStart, first.Length) : bytes.Slice(lastStart, last.Length);
            if (ReadIntegerLiteral(number, CancellationToken.None, out var value) != null)
                return null;

            var name = constantFirst ? source.Slice(lastStart, last.Length) : source.Slice(firstStart, first.Length);
            memory?.Grow(checked(256L + 2L * name.Length));
            var selected = new WordExpansion.ResolvedVariableReference.Scalar(name.ToUtf8String()) { IsWholeBindingRead = true };
            return new LexicalSyntax(new NameBinary(selected, binary.Operator, value, constantFirst));
        }

        public LexicalSyntax(ShellSource source, MemoryCapacity? memory)
        {
            Dictionary<int, CachedToken>? tokens = null;
            Dictionary<int, CachedReference>? references = null;
            Dictionary<int, int>? blanks = null;
            var bytes = source.AsSpan();
            var previousEnd = 0;
            // Track shallow groups with fixed scratch. Deeper operands use ordinary entry.
            Span<Group> groups = stackalloc Group[8];
            var groupDepth = 0;
            var firstGroupClose = -1;
            var lastGroupClose = -1;
            var production = ParseProduction.Binary;
            var onlyScalarReferences = true;
            while (true)
            {
                var index = SkipArithmeticBlanks(bytes, previousEnd, CancellationToken.None);
                if (index == bytes.Length)
                {
                    if (tokens == null)
                    {
                        Prepared = new PreparedShape(0L);
                        return;
                    }
                    RememberBlanks(previousEnd, index);
                    break;
                }

                var shape = ReadTokenShape(bytes[index..], CancellationToken.None);
                var token = bytes.Slice(index, shape.Length);
                long value = 0;
                var numberError = shape.Kind == ArithmeticTokenKind.Number
                    ? ReadIntegerLiteral(token, CancellationToken.None, out value) : null;
                var end = index + shape.Length;
                var next = end;
                if (tokens == null && shape.Kind == ArithmeticTokenKind.Number && numberError == null)
                {
                    next = SkipArithmeticBlanks(bytes, end, CancellationToken.None);
                    if (next == bytes.Length)
                    {
                        Prepared = new PreparedShape(value);
                        return;
                    }
                }

                RememberBlanks(previousEnd, index);
                var assignment = GetAssignment(token);
                if (shape.Kind == ArithmeticTokenKind.Operator)
                {
                    if (token[0] == (byte)'(')
                    {
                        if (groupDepth < groups.Length)
                        {
                            groups[groupDepth] = new Group(index, production);
                            production = ParseProduction.Binary;
                        }
                        groupDepth++;
                    }
                    else if (token[0] == (byte)')')
                    {
                        if (groupDepth == 0)
                            production = ParseProduction.Expression;
                        else if (--groupDepth < groups.Length)
                        {
                            if (groupDepth == 0)
                            {
                                if (firstGroupClose < 0)
                                    firstGroupClose = index;
                                lastGroupClose = index;
                            }
                            var group = groups[groupDepth];
                            if (production != ParseProduction.Expression && tokens != null)
                                tokens[group.Start] = tokens[group.Start] with { GroupProduction = production };
                            production = group.OuterProduction;
                        }
                    }
                    else if (groupDepth <= groups.Length)
                    {
                        if (token[0] == (byte)',')
                            production = ParseProduction.Expression;
                        else if (production == ParseProduction.Binary && (assignment.HasValue || token[0] == (byte)'?'))
                            production = ParseProduction.Assignment;
                    }
                }
                memory?.Grow(256);
                (tokens ??= new()).Add(index, new CachedToken(shape, numberError, value,
                    GetBinaryToken(token, shape.Kind, bytes[end..], CancellationToken.None), assignment)
                {
                    AtomicAssignmentRight = assignment.HasValue ? ReadAtomicAssignmentRight(bytes, end) : ArithmeticTokenKind.End,
                });
                if (shape.Kind == ArithmeticTokenKind.Operator && token.Length == 2
                    && token[0] == token[1] && token[0] is (byte)'+' or (byte)'-')
                {
                    var tail = ReadTokenShape(bytes[(index + 1)..], CancellationToken.None);
                    var tailText = bytes.Slice(index + 1, tail.Length);
                    memory?.Grow(256);
                    tokens.Add(index + 1, new CachedToken(tail, null, 0,
                        GetBinaryToken(tailText, tail.Kind, bytes[(index + 1 + tail.Length)..], CancellationToken.None),
                        GetAssignment(tailText)));
                }
                RememberBlanks(end, next);
                if (shape.Kind == ArithmeticTokenKind.Identifier)
                {
                    memory?.Grow(256);
                    var reference = ReadReferenceSyntax(source, index, shape.Length, memory, literalAssociativeVariables: null);
                    next = reference.End;
                    onlyScalarReferences &= reference.Bracket < 0 && !reference.IsIncomplete;
                    if (reference.Bracket < 0)
                    {
                        memory?.Grow(96);
                        reference = reference with
                        {
                            PreparedScalar = new WordExpansion.ResolvedVariableReference.Scalar(reference.Syntax.Name)
                                { IsWholeBindingRead = true },
                        };
                        if (tokens.Count == 1 && SkipArithmeticBlanks(bytes, next, CancellationToken.None) == bytes.Length)
                            Prepared = new PreparedShape(reference.PreparedScalar);
                    }
                    (references ??= new()).Add(index, reference);
                    // No execution can pass a malformed reference. Avoid rescanning its
                    // remainder for another incomplete selector at every identifier.
                    if (reference.IsIncomplete)
                        break;
                }
                previousEnd = next;
            }
            _tokens = tokens;
            _references = references;
            _blanks = blanks;
            _onlyScalarReferences = onlyScalarReferences;
            CanStartWithBinary = production == ParseProduction.Binary && groupDepth == 0 && onlyScalarReferences;
            PreparedBindingOperation? selected = PrepareBinary(bytes, tokens, references, memory);
            selected ??= PrepareUpdate(bytes, tokens, references, memory);
            selected ??= PrepareNameAssignment(bytes, tokens, references, memory);
            // Guarded assignments contain two groups and cannot match the atomic forms above.
            if (selected == null && CanStartWithBinary && firstGroupClose >= 0 && firstGroupClose < lastGroupClose)
                selected = PrepareConditionalAssignment(bytes, firstGroupClose, lastGroupClose, tokens, references, memory);
            if (selected != null)
                Prepared = new PreparedShape(selected);

            void RememberBlanks(int start, int end)
            {
                if (start == end)
                    return;
                memory?.Grow(128); // Coarse dictionary capacity, including growth overlap.
                (blanks ??= new()).Add(start, end);
            }
        }

        internal ParseProduction GetGroupProduction(int start) => _onlyScalarReferences && TryGetToken(start, out var token)
            ? token.GroupProduction : ParseProduction.Expression;

        private static ArithmeticTokenKind ReadAtomicAssignmentRight(ReadOnlySpan<byte> bytes, int start)
        {
            start = SkipArithmeticBlanks(bytes, start, CancellationToken.None);
            var token = ReadTokenShape(bytes[start..], CancellationToken.None);
            if (token.Kind is not (ArithmeticTokenKind.Identifier or ArithmeticTokenKind.Number))
                return ArithmeticTokenKind.End;

            var end = SkipArithmeticBlanks(bytes, start + token.Length, CancellationToken.None);
            return end == bytes.Length || bytes[end] == (byte)')' ? token.Kind : ArithmeticTokenKind.End;
        }

        private static NameBinary? PrepareBinary(ReadOnlySpan<byte> bytes, Dictionary<int, CachedToken>? tokens,
            Dictionary<int, CachedReference>? references, MemoryCapacity? memory)
        {
            if (tokens?.Count != 3 || references?.Count != 1)
                return null;
            return PrepareBinary(bytes, 0, bytes.Length, tokens, references, memory);
        }

        private static NameBinary? PrepareBinary(ReadOnlySpan<byte> bytes, int start, int end,
            Dictionary<int, CachedToken> tokens, Dictionary<int, CachedReference> references, MemoryCapacity? memory)
        {
            var firstStart = SkipArithmeticBlanks(bytes, start, CancellationToken.None);
            if (!tokens.TryGetValue(firstStart, out var first))
                return null;
            var operatorStart = SkipArithmeticBlanks(bytes, firstStart + first.Shape.Length, CancellationToken.None);
            if (!tokens.TryGetValue(operatorStart, out var operation)
                || !IsPreparedBinaryOperator(operation.Binary, operation.Shape.Length))
                return null;

            var lastStart = SkipArithmeticBlanks(bytes, operatorStart + operation.Shape.Length, CancellationToken.None);
            if (!tokens.TryGetValue(lastStart, out var last)
                || SkipArithmeticBlanks(bytes, lastStart + last.Shape.Length, CancellationToken.None) != end)
                return null;

            var constantFirst = first.Shape.Kind == ArithmeticTokenKind.Number;
            var constant = constantFirst ? first : last;
            if (constant.Shape.Kind != ArithmeticTokenKind.Number || constant.NumberError != null
                || !references.TryGetValue(constantFirst ? lastStart : firstStart, out var reference)
                || reference.PreparedScalar is not { } name)
                return null;

            memory?.Grow(64);
            return new NameBinary(name, operation.Binary.Operator, constant.Number, constantFirst);
        }

        private static ConditionalAssignment? PrepareConditionalAssignment(ReadOnlySpan<byte> bytes, int firstClose, int lastClose,
            Dictionary<int, CachedToken>? tokens, Dictionary<int, CachedReference>? references, MemoryCapacity? memory)
        {
            // Both groups contain an atomic prepared operation. The left group is read-only.
            if (tokens?.Count != 11 || references is not { Count: 2 or 3 })
                return null;
            var firstOpen = SkipArithmeticBlanks(bytes, 0, CancellationToken.None);
            var operatorStart = SkipArithmeticBlanks(bytes, firstClose + 1, CancellationToken.None);
            if (bytes[firstOpen] != (byte)'(' || !tokens.TryGetValue(operatorStart, out var token)
                || token.Binary.Operator is not (BinaryOperator.LogicalAnd or BinaryOperator.LogicalOr))
                return null;
            var lastOpen = SkipArithmeticBlanks(bytes, operatorStart + token.Binary.Length, CancellationToken.None);
            if (lastOpen >= lastClose || bytes[lastOpen] != (byte)'('
                || SkipArithmeticBlanks(bytes, lastClose + 1, CancellationToken.None) != bytes.Length)
                return null;

            var condition = PrepareBinary(bytes, firstOpen + 1, firstClose, tokens, references, memory);
            var assignment = condition == null ? null
                : PrepareNameAssignment(bytes, lastOpen + 1, lastClose, tokens, references, memory);
            if (condition == null || assignment == null)
                return null;
            memory?.Grow(64);
            return new ConditionalAssignment(condition, token.Binary.Operator, assignment);
        }

        private static bool IsPreparedBinaryOperator(BinaryToken binary, int length) =>
            binary.Length == length && binary.Operator is (
                BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.Less or BinaryOperator.LessOrEqual
                or BinaryOperator.Greater or BinaryOperator.GreaterOrEqual or BinaryOperator.Add or BinaryOperator.Subtract
                or BinaryOperator.Multiply or BinaryOperator.LeftShift or BinaryOperator.RightShift
                or BinaryOperator.BitwiseAnd or BinaryOperator.BitwiseXor or BinaryOperator.BitwiseOr);

        private static NameUpdate? PrepareUpdate(ReadOnlySpan<byte> bytes, Dictionary<int, CachedToken>? tokens,
            Dictionary<int, CachedReference>? references, MemoryCapacity? memory)
        {
            // A doubled operator has a cached one-character suffix as well as its full token.
            if (tokens?.Count != 3 || references?.Count != 1)
                return null;

            var firstStart = SkipArithmeticBlanks(bytes, 0, CancellationToken.None);
            var first = tokens[firstStart].Shape;
            var secondStart = SkipArithmeticBlanks(bytes, firstStart + first.Length, CancellationToken.None);
            if (!tokens.TryGetValue(secondStart, out var second)
                || SkipArithmeticBlanks(bytes, secondStart + second.Shape.Length, CancellationToken.None) != bytes.Length)
                return null;

            var postfix = first.Kind == ArithmeticTokenKind.Identifier;
            var operatorStart = postfix ? secondStart : firstStart;
            var operation = postfix ? second.Shape : first;
            if (operation is not { Kind: ArithmeticTokenKind.Operator, Length: 2 }
                || !references.TryGetValue(postfix ? firstStart : secondStart, out var reference)
                || reference.PreparedScalar is not { } name)
                return null;

            var token = bytes.Slice(operatorStart, operation.Length);
            var increment = token.SequenceEqual("++"u8);
            if (!increment && !token.SequenceEqual("--"u8))
                return null;
            memory?.Grow(64);
            return new NameUpdate(name, increment ? BinaryOperator.Add : BinaryOperator.Subtract, postfix);
        }

        private static NameAssignment? PrepareNameAssignment(ReadOnlySpan<byte> bytes, Dictionary<int, CachedToken>? tokens,
            Dictionary<int, CachedReference>? references, MemoryCapacity? memory)
        {
            if (tokens is not { Count: 3 or 5 } || references is not { Count: 1 or 2 })
                return null;
            return PrepareNameAssignment(bytes, 0, bytes.Length, tokens, references, memory);
        }

        private static NameAssignment? PrepareNameAssignment(ReadOnlySpan<byte> bytes, int start, int end,
            Dictionary<int, CachedToken> tokens, Dictionary<int, CachedReference> references, MemoryCapacity? memory)
        {
            var firstStart = SkipArithmeticBlanks(bytes, start, CancellationToken.None);
            if (!references.TryGetValue(firstStart, out var reference) || reference.PreparedScalar is not { } name)
                return null;
            var operatorStart = SkipArithmeticBlanks(bytes, reference.End, CancellationToken.None);
            if (!tokens.TryGetValue(operatorStart, out var operation) || operation.Assignment is not { } assignment)
                return null;
            var operandStart = SkipArithmeticBlanks(bytes, operatorStart + operation.Shape.Length, CancellationToken.None);
            if (!tokens.TryGetValue(operandStart, out var operand))
                return null;
            var target = new AssignmentTarget(name, assignment, operandStart);

            if (SkipArithmeticBlanks(bytes, operandStart + operand.Shape.Length, CancellationToken.None) != end)
            {
                if (assignment == AssignmentOperator.Assign
                    || PrepareBinary(bytes, operandStart, end, tokens, references, memory) is not { } binary)
                    return null;
                memory?.Grow(64);
                return new NameAssignment.WithBinaryOperand(target, binary);
            }

            WordExpansion.ResolvedVariableReference.Scalar? operandName = null;
            if (operand is not { Shape.Kind: ArithmeticTokenKind.Number, NumberError: null })
            {
                // A plain assignment selects its destination after evaluating an effectful RHS.
                if (assignment == AssignmentOperator.Assign || !references.TryGetValue(operandStart, out var right)
                    || right.PreparedScalar is not { } rhs)
                    return null;
                operandName = rhs;
            }

            memory?.Grow(64);
            var atomic = operandName == null ? new AtomicRightOperand(operand.Number) : new AtomicRightOperand(operandName);
            return new NameAssignment.Atomic(target, atomic);
        }

        public bool TryGetToken(int start, out CachedToken token)
        {
            token = default;
            return _tokens?.TryGetValue(start, out token) == true;
        }

        public bool TryGetReference(int start, out CachedReference reference)
        {
            reference = default;
            return _references?.TryGetValue(start, out reference) == true;
        }

        public bool TrySkipBlanks(int start, out int end)
        {
            end = default;
            return _blanks?.TryGetValue(start, out end) == true;
        }
    }
}
