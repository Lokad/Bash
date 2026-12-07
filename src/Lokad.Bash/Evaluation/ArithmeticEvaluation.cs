using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Lokad.Bash.Commands;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

/// <summary>
/// Evaluates wrapping signed 64-bit arithmetic with immediate or staged assignments.
/// </summary>
public static partial class ArithmeticEvaluation
{
    private static readonly Action<string, long> IgnoreAssignments = static (_, _) => { };

    /// <summary>
    /// Evaluates a byte-valued arithmetic expression and returns its integer result.
    /// </summary>
    /// <param name="expression">The expanded expression bytes.</param>
    /// <returns>The evaluated integer result, or 0 on invalid input.</returns>
    public static long Evaluate(ReadOnlySpan<byte> expression)
    {
        return Evaluate(ShellValue.FromBytes(expression.ToArray()), static _ => 0, IgnoreAssignments);
    }

    /// <summary>
    /// Evaluates a text arithmetic expression and returns its integer result.
    /// </summary>
    /// <param name="expression">The arithmetic expression.</param>
    /// <returns>The evaluated integer result, or 0 on invalid input.</returns>
    public static long Evaluate(ReadOnlySpan<char> expression)
    {
        return Evaluate(expression, static _ => 0, IgnoreAssignments);
    }

    /// <summary>
    /// Evaluates a text arithmetic expression with variable resolution.
    /// </summary>
    /// <param name="expression">The arithmetic expression.</param>
    /// <param name="resolveVariable">Resolves variable names to integer values.</param>
    /// <returns>The evaluated integer result, or 0 on invalid input.</returns>
    public static long Evaluate(
        ReadOnlySpan<char> expression,
        Func<string, long> resolveVariable)
    {
        return Evaluate(expression, resolveVariable, IgnoreAssignments);
    }

    /// <summary>
    /// Evaluates a text arithmetic expression with variable resolution and assignment.
    /// </summary>
    /// <param name="expression">The arithmetic expression.</param>
    /// <param name="resolveVariable">Resolves variable names to integer values.</param>
    /// <param name="assignVariable">Receives assignments in order only after the whole expression succeeds.</param>
    /// <returns>The evaluated integer result, or 0 on invalid input.</returns>
    public static long Evaluate(
        ReadOnlySpan<char> expression,
        Func<string, long> resolveVariable,
        Action<string, long> assignVariable)
    {
        return Evaluate(ShellValue.FromText(expression.ToString()), resolveVariable, assignVariable);
    }

    private static long Evaluate(
        ShellValue expression,
        Func<string, long> resolveVariable,
        Action<string, long> assignVariable)
    {
        StagedAssignments? assignments = null;
        Func<string, long, ArithmeticError?> stageVariable =
            ReferenceEquals(assignVariable, IgnoreAssignments) ? StageLocalAssignment : StagePublishedAssignment;
        if (!TryEvaluate(expression, ResolveStagedVariable, stageVariable, out var value, out _))
            return 0;

        assignments?.Commit(assignVariable);
        return value;

        long ResolveStagedVariable(string name) =>
            assignments != null && assignments.TryResolve(name, out var staged) ? staged : resolveVariable(name);

        ArithmeticError? StageLocalAssignment(string name, long assigned) => StageAssignment(name, assigned, retainOrder: false);

        ArithmeticError? StagePublishedAssignment(string name, long assigned) => StageAssignment(name, assigned, retainOrder: true);

        ArithmeticError? StageAssignment(string name, long assigned, bool retainOrder)
        {
            (assignments ??= new StagedAssignments(retainOrder)).Add(name, assigned);
            return null;
        }
    }

    /// <summary>
    /// Evaluates with immediate assignments, stopping at the first error without undoing earlier writes.
    /// An empty expression succeeds with zero. Assignment callbacks return null on success; resolution
    /// must observe their writes. The staged Evaluate helper deliberately has a different commit contract.
    /// </summary>
    internal static bool TryEvaluate(
        ShellValue expression,
        Func<string, long> resolveVariable,
        Func<string, long, ArithmeticError?> assignVariable,
        out long value,
        [NotNullWhen(false)] out ArithmeticError? error)
    {
        var pending = EvaluateAsync<string>(ArithmeticOperand.FromValue(expression), Bind, Assign);
        // These adapters only return completed values; never block a synchronous caller.
        if (!pending.IsCompleted)
            throw new InvalidOperationException("Synchronous arithmetic callbacks must complete synchronously.");
        var result = pending.GetAwaiter().GetResult();
        value = result.Value;
        error = result.Error;
        return error == null;

        ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            // Text callbacks receive raw reference spelling, not an expanded shell location.
            var name = reference.Syntax.Name.CachedText ?? string.Empty;
            if (reference.Syntax.Kind != VariableReferenceKind.Name)
            {
                var target = reference.Syntax.ToValue(null);
                if (!target.TryGetUtf8Text(out name))
                    return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>(
                        new ArithmeticError(ArithmeticErrorKind.InvalidTarget, target)));
            }
            return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>(
                name, use == ArithmeticReferenceUse.Read ? resolveVariable(name) : 0));
        }

        ValueTask<ArithmeticError?> Assign(ArithmeticReference reference, string target, long assigned) =>
            ValueTask.FromResult(assignVariable(target, assigned));
    }

    /// <summary>
    /// Evaluates reached references through an awaitable binding contract. Assignment selects its target
    /// after the right-hand side; compound and increment operations retain the target selected for their read.
    /// Binding must defer readonly rejection until assignment, and assignments must be visible to later reads.
    /// Prepared selector values are literal; binding must not expand them again.
    /// </summary>
    internal static ValueTask<ArithmeticResult> EvaluateAsync<TTarget>(
        ArithmeticOperand expression,
        Func<ArithmeticReference, ArithmeticReferenceUse, ValueTask<ArithmeticBinding<TTarget>>> bindReference,
        Func<ArithmeticReference, TTarget, long, ValueTask<ArithmeticError?>> assignTarget) =>
        EvaluateAsync(expression, bindReference, assignTarget, null, CancellationToken.None);

    internal static ValueTask<ArithmeticResult> EvaluateAsync<TTarget>(
        ArithmeticOperand expression,
        Func<ArithmeticReference, ArithmeticReferenceUse, ValueTask<ArithmeticBinding<TTarget>>> bindReference,
        Func<ArithmeticReference, TTarget, long, ValueTask<ArithmeticError?>> assignTarget,
        MemoryCapacity? memory,
        CancellationToken cancellationToken) =>
        new CallbackParser<TTarget>(expression, bindReference, assignTarget, memory, cancellationToken).EvaluateAsync();

    internal static bool TryApplyIntegerAssignment(AssignmentOperator op, long current, long operand, bool suppressed, out long value)
    {
        if (op == AssignmentOperator.Assign)
        {
            value = operand;
            return true;
        }

        var binary = op switch
        {
            AssignmentOperator.Add => BinaryOperator.Add,
            AssignmentOperator.Subtract => BinaryOperator.Subtract,
            AssignmentOperator.Multiply => BinaryOperator.Multiply,
            AssignmentOperator.Divide => BinaryOperator.Divide,
            AssignmentOperator.Remainder => BinaryOperator.Remainder,
            AssignmentOperator.LeftShift => BinaryOperator.LeftShift,
            AssignmentOperator.RightShift => BinaryOperator.RightShift,
            AssignmentOperator.BitwiseAnd => BinaryOperator.BitwiseAnd,
            AssignmentOperator.BitwiseXor => BinaryOperator.BitwiseXor,
            AssignmentOperator.BitwiseOr => BinaryOperator.BitwiseOr,
            _ => throw new NotSupportedException($"Unsupported assignment operator '{op}'.")
        };
        return TryApplyIntegerBinary(binary, current, operand, suppressed, out value);
    }

    internal static bool TryApplyIntegerBinary(BinaryOperator op, long left, long right, bool suppressed, out long value)
    {
        if (op == BinaryOperator.Power)
        {
            if (right < 0)
            {
                value = 0;
                return false;
            }

            value = 1;
            var factor = left;
            var remaining = right;
            while (remaining != 0)
            {
                if ((remaining & 1) != 0)
                    value = unchecked(value * factor);

                remaining >>= 1;
                if (remaining != 0)
                    factor = unchecked(factor * factor);
            }

            return true;
        }

        if (op is BinaryOperator.Divide or BinaryOperator.Remainder && right == 0)
        {
            // Skipped branches still compute values for exponent validation.
            // Bash substitutes a divisor of one without reporting an error here.
            if (!suppressed)
            {
                value = 0;
                return false;
            }
            right = 1;
        }

        // CLR division traps on MinValue / -1 even unchecked; Bash wraps.
        // Long shifts use the low six count bits, including for negative counts.
        value = op switch
        {
            BinaryOperator.LogicalOr => left != 0 || right != 0 ? 1 : 0,
            BinaryOperator.LogicalAnd => left != 0 && right != 0 ? 1 : 0,
            BinaryOperator.Equal => left == right ? 1 : 0,
            BinaryOperator.NotEqual => left != right ? 1 : 0,
            BinaryOperator.Less => left < right ? 1 : 0,
            BinaryOperator.LessOrEqual => left <= right ? 1 : 0,
            BinaryOperator.Greater => left > right ? 1 : 0,
            BinaryOperator.GreaterOrEqual => left >= right ? 1 : 0,
            BinaryOperator.Add => unchecked(left + right),
            BinaryOperator.Subtract => unchecked(left - right),
            BinaryOperator.Multiply => unchecked(left * right),
            BinaryOperator.Divide => left == long.MinValue && right == -1 ? long.MinValue : left / right,
            BinaryOperator.Remainder => right == -1 ? 0 : left % right,
            BinaryOperator.LeftShift => left << unchecked((int)right),
            BinaryOperator.RightShift => left >> unchecked((int)right),
            BinaryOperator.BitwiseAnd => left & right,
            BinaryOperator.BitwiseXor => left ^ right,
            BinaryOperator.BitwiseOr => left | right,
            _ => throw new NotSupportedException($"Unsupported binary operator '{op}'.")
        };
        return true;
    }

    /// <summary>Parses Bash integer constants modulo 2^64, without decoding byte-valued operands.</summary>
    internal static bool TryParseIntegerLiteral<T>(ReadOnlySpan<T> text, CancellationToken cancellationToken, out long value)
        where T : IBinaryInteger<T> => ReadIntegerLiteral(text, cancellationToken, out value) == null;

    private static ArithmeticErrorKind? ReadIntegerLiteral<T>(ReadOnlySpan<T> text, CancellationToken cancellationToken, out long value)
        where T : IBinaryInteger<T>
    {
        value = 0;
        cancellationToken.ThrowIfCancellationRequested();
        var negative = !text.IsEmpty && text[0] == T.CreateChecked('-');
        if (!text.IsEmpty && (negative || text[0] == T.CreateChecked('+')))
            text = text[1..];
        if (text.IsEmpty)
            return ArithmeticErrorKind.InvalidNumber;

        if (text.Length <= 9 && (text.Length == 1 || text[0] != T.CreateChecked('0'))
            && TryReadShortDecimal(text, out var decimalValue))
        {
            value = negative ? -decimalValue : decimalValue;
            return null;
        }

        var radix = 10;
        if (text.Length > 1 && text[0] == T.CreateChecked('0'))
        {
            if (text[1] == T.CreateChecked('x') || text[1] == T.CreateChecked('X'))
            {
                radix = 16;
                text = text[2..];
            }
            else
                radix = 8;
        }
        else if (text.IndexOf(T.CreateChecked('#')) is >= 0 and var separator)
        {
            radix = 0;
            if (separator == 0)
                return ArithmeticErrorKind.InvalidNumber;
            foreach (var character in text[..separator])
            {
                cancellationToken.ThrowIfCancellationRequested();
                var digit = int.CreateChecked(character) - '0';
                if (digit is < 0 or > 9)
                    return ArithmeticErrorKind.DigitOutsideBase;
                if (radix > 64)
                    return ArithmeticErrorKind.InvalidArithmeticBase;
                radix = radix * 10 + digit;
            }
            if (radix is < 2 or > 64)
                return ArithmeticErrorKind.InvalidArithmeticBase;
            if (separator == text.Length - 1 || text[separator + 1] == T.CreateChecked('#'))
                return ArithmeticErrorKind.InvalidIntegerConstant;
            text = text[(separator + 1)..];
        }

        long number = 0;
        foreach (var character in text)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var digit = int.CreateChecked(character) switch
            {
                >= '0' and <= '9' => int.CreateChecked(character) - '0',
                >= 'a' and <= 'z' => int.CreateChecked(character) - 'a' + 10,
                >= 'A' and <= 'Z' => int.CreateChecked(character) - 'A' + (radix <= 36 ? 10 : 36),
                '@' => 62,
                '_' => 63,
                _ => -1
            };
            if (digit < 0)
                return ArithmeticErrorKind.InvalidNumber;
            if (digit >= radix)
                return ArithmeticErrorKind.DigitOutsideBase;
            number = unchecked(number * radix + digit);
        }
        value = negative ? unchecked(-number) : number;
        return null;
    }

    private static bool TryReadShortDecimal<T>(ReadOnlySpan<T> text, out int value) where T : IBinaryInteger<T>
    {
        value = 0;
        foreach (var character in text)
        {
            var digit = int.CreateChecked(character) - '0';
            if ((uint)digit > 9)
                return false;
            value = value * 10 + digit;
        }
        return true;
    }

    private sealed class StagedAssignments(bool retainOrder)
    {
        private readonly List<Assignment>? _ordered = retainOrder ? [] : null;
        private readonly Dictionary<string, long> _latest = new(StringComparer.Ordinal);

        public bool TryResolve(string name, out long value)
        {
            return _latest.TryGetValue(name, out value);
        }

        public void Add(string name, long value)
        {
            _ordered?.Add(new Assignment(name, value));
            _latest[name] = value;
        }

        public void Commit(Action<string, long> assignVariable)
        {
            if (_ordered == null)
                return;
            foreach (var assignment in _ordered)
            {
                assignVariable(assignment.Name, assignment.Value);
            }
        }

        private readonly record struct Assignment(string Name, long Value);
    }

    private sealed class CallbackParser<TTarget>(ArithmeticOperand expression,
        Func<ArithmeticReference, ArithmeticReferenceUse, ValueTask<ArithmeticBinding<TTarget>>> bindReference,
        Func<ArithmeticReference, TTarget, long, ValueTask<ArithmeticError?>> assignTarget,
        MemoryCapacity? memory, CancellationToken cancellationToken)
        : Parser<TTarget>(expression, memory, cancellationToken, literalAssociativeVariables: null)
    {
        protected override ValueTask<ArithmeticBinding<TTarget>> BindReferenceAsync(ArithmeticReference reference, ArithmeticReferenceUse use) =>
            bindReference(reference, use);

        protected override ValueTask<ArithmeticError?> AssignTargetAsync(ArithmeticReference reference, TTarget target, long value) =>
            assignTarget(reference, target, value);
    }

    internal abstract class Parser<TTarget>
    {
        private const int InlineFrameCapacity = 12;
        private static readonly ArithmeticOperand EmptyOperand = ArithmeticOperand.FromValue(ShellValue.Empty);
        private ArithmeticOperand _operand = EmptyOperand;
        private ShellValue _expression;
        private ReadOnlySpan<byte> Span => _expression.Bytes.Span;
        private CancellationToken _cancellationToken;
        private MemoryCapacity? _memory;
        private Variables? _literalAssociativeVariables;
        private int _index;
        private int _lastTokenStart;
        private int _leadingNumberLength;
        private int _suppressedEvaluation;
        private int _nestedParseDepth;
        private ((int Index, int LastTokenStart) Cursor, ArithmeticReference Reference)? _referenceLookahead;
        private ParseResult _parsed;
        private ArithmeticBinding<TTarget>.Bound? _bound;
        // One serialized parser request is outstanding at a time; results use _parsed and _bound.
        // A child frame is created and consumed once.
        private IEnumerator<ParseStep>? _nextProduction;
        private ArithmeticReference _requestedReference;
        private ArithmeticReferenceUse _requestedUse;
        private ArithmeticBinding<TTarget>.Bound? _writeBinding;
        private long _requestedValue;
        private ReferenceRead? _settledReferenceRead;

        protected Parser() { }

        protected Parser(
            ArithmeticOperand expression,
            MemoryCapacity? memory,
            CancellationToken cancellationToken,
            Variables? literalAssociativeVariables) =>
            BeginParse(expression, memory, cancellationToken, literalAssociativeVariables);

        /// <summary>Installs the operand and its live owners for one parse.</summary>
        protected void BeginParse(ArithmeticOperand expression, MemoryCapacity? memory,
            CancellationToken cancellationToken, Variables? literalAssociativeVariables)
        {
            _operand = expression;
            _expression = expression.Value;
            _cancellationToken = cancellationToken;
            _memory = memory;
            _literalAssociativeVariables = literalAssociativeVariables;
        }

        /// <summary>Releases the previous operand after its grammar frames and effects settle.</summary>
        protected void ClearParse()
        {
            _operand = EmptyOperand;
            _expression = default;
            _cancellationToken = default;
            _memory = null;
            _literalAssociativeVariables = null;
            _index = 0;
            _lastTokenStart = 0;
            _leadingNumberLength = 0;
            _suppressedEvaluation = 0;
            _nestedParseDepth = 0;
            _referenceLookahead = null;
            _parsed = default;
            _bound = null;
            _nextProduction = null;
            _requestedReference = default;
            _requestedUse = default;
            _writeBinding = null;
            _requestedValue = 0;
            Error = null;
        }

        /// <summary>Selects a reached binding and reads its value for read operands.</summary>
        protected abstract ValueTask<ArithmeticBinding<TTarget>> BindReferenceAsync(ArithmeticReference reference, ArithmeticReferenceUse use);

        /// <summary>Publishes a reached write to its selected target.</summary>
        protected abstract ValueTask<ArithmeticError?> AssignTargetAsync(ArithmeticReference reference, TTarget target, long value);

        public async ValueTask<ArithmeticResult> EvaluateAsync()
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var prepared = _operand.Syntax?.Prepared ?? default;
            if (prepared.LiteralValue is { } literal)
                return new ArithmeticResult(literal, null);
            if (_operand.ExpandedAssignment is { } expandedAssignment)
                return await EvaluateNameAssignmentAsync(expandedAssignment.Template.Target, new AtomicRightOperand(expandedAssignment.Value))
                    .ConfigureAwait(false);
            // The binary RHS shortcut requires effect-free integer reads. The
            // grammar reevaluates both sides when that shortcut declines.
            var operation = prepared.BindingOperation;
            if (operation is NameAssignment.Atomic assignment)
                return await EvaluateNameAssignmentAsync(assignment.Target, assignment.Operand)
                    .ConfigureAwait(false);
            if ((prepared.SingleName ?? (operation as PreparedNameOperation)?.Name) is { } name)
            {
                // Prepared forms use the same binding and publication as the grammar driver.
                var reference = new ArithmeticReference(VariableReference.ForName(name.Name), null, name);
                var binding = await BindReferenceAsync(reference, ArithmeticReferenceUse.Read).ConfigureAwait(false);
                _cancellationToken.ThrowIfCancellationRequested();
                if (!binding.TryGetSelection(out var selected, out var error))
                    return new ArithmeticResult(0, error);
                var value = selected.Value;
                if (operation is NameUpdate update)
                {
                    if (!TryApplyBinary(update.Operator, value, 1, out var assigned))
                        return new ArithmeticResult(0, Error);
                    var writeError = await AssignTargetAsync(reference, selected.Target, assigned).ConfigureAwait(false);
                    _cancellationToken.ThrowIfCancellationRequested();
                    var updated = update.Postfix ? value : assigned;
                    return new ArithmeticResult(writeError == null ? updated : 0, writeError);
                }
                if (operation is not NameBinary binary)
                    return new ArithmeticResult(value, null);
                var left = binary.ConstantFirst ? binary.Constant : value;
                var right = binary.ConstantFirst ? value : binary.Constant;
                var success = TryApplyBinary(binary.Operator, left, right, out var computed);
                return new ArithmeticResult(success ? computed : 0, Error);
            }
            SkipWhitespace();
            if (IsAtEnd)
                return new ArithmeticResult(0, null);
            if (_operand.Syntax == null && Span[_index] is >= (byte)'0' and <= (byte)'9')
            {
                var length = ReadTokenShape(Span[_index..], _cancellationToken).Length;
                var tail = SkipArithmeticBlanks(Span, _index + length, _cancellationToken);
                if (tail == Span.Length)
                {
                    var valid = TryReadNumberToken(Span.Slice(_index, length), out var value);
                    return new ArithmeticResult(valid ? value : 0, Error);
                }

                // The grammar can reuse the first token if this operand has more syntax.
                _leadingNumberLength = length;
            }

            // Grammar calls suspend here instead of growing the CLR stack at each precedence level.
            // Only binding and publication await effects; completed adapters stay synchronous.
            using var frameMemory = _memory == null ? null : new MemoryCapacity(_memory.Budget, 0);
            InlineFrames frames = default;
            List<IEnumerator<ParseStep>>? overflowFrames = null;
            var frameCount = 0;
            var admittedFrames = 0;
            AdmitNextFrame();
            // Prepared operands with a binary root can enter that grammar directly.
            var root = _operand.Syntax is { CanStartWithBinary: true }
                ? TryParseBinary(ArithmeticPrecedence.LogicalOr)
                : TryParseExpression();
            if (root != null)
                PushFrame(root);
            try
            {
                while (frameCount != 0)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    // A production can construct its child while advancing. Prepay that slot
                    // before MoveNext and reuse it for subsequent calls at the same depth.
                    if (frameCount == admittedFrames)
                        AdmitNextFrame();
                    var frame = PeekFrame();
                    if (!frame.MoveNext())
                    {
                        DisposeTopFrame();
                        continue;
                    }

                    switch (frame.Current)
                    {
                        case ParseStep.Call:
                            if (_nextProduction is { } production)
                            {
                                _nextProduction = null;
                                PushFrame(production);
                            }
                            break;
                        case ParseStep.Bind:
                            var result = await BindReferenceAsync(_requestedReference, _requestedUse).ConfigureAwait(false);
                            if (result.TryGetSelection(out var selection, out var bindingError))
                                _bound = selection;
                            else
                            {
                                _bound = null;
                                Error = bindingError;
                            }
                            break;
                        case ParseStep.Write when _writeBinding is { } binding:
                            _writeBinding = null;
                            Error = await AssignTargetAsync(_requestedReference, binding.Target, _requestedValue).ConfigureAwait(false);
                            break;
                        default:
                            throw new InvalidOperationException("Missing arithmetic parser request.");
                    }
                }
            }
            finally
            {
                while (frameCount != 0)
                    DisposeTopFrame();
            }

            if (_parsed.Success)
            {
                SkipWhitespace();
                if (IsAtEnd)
                    return new ArithmeticResult(_parsed.Value, null);
                if (IsNextTokenValid())
                    Error ??= CreateError(ArithmeticErrorKind.UnexpectedToken, _index);
            }
            return new ArithmeticResult(0, Error ?? new ArithmeticError(ArithmeticErrorKind.InvalidExpression, _expression));

            void AdmitNextFrame()
            {
                if (frameMemory == null)
                    return;
                const int estimatedFrameBytes = 192;
                // Admit iterator state, including temporary child state retained by a production.
                frameMemory.Grow(estimatedFrameBytes);
                if (frameCount >= InlineFrameCapacity)
                    frameMemory.PrepareListCapacity(overflowFrames ??= new(), 1);
                admittedFrames++;
            }

            void PushFrame(IEnumerator<ParseStep> production)
            {
                if (frameCount < InlineFrameCapacity)
                    frames[frameCount] = production;
                else
                    (overflowFrames ??= new()).Add(production);
                frameCount++;
            }

            IEnumerator<ParseStep> PeekFrame() => overflowFrames is { Count: > 0 } overflow
                ? overflow[^1]
                : frames[frameCount - 1] ?? throw new InvalidOperationException("Missing arithmetic parser frame.");

            void DisposeTopFrame()
            {
                var frame = PeekFrame();
                if (--frameCount < InlineFrameCapacity)
                    frames[frameCount] = null;
                else if (overflowFrames is { } overflow)
                    overflow.RemoveAt(overflow.Count - 1);
                frame.Dispose();
            }
        }

        [InlineArray(InlineFrameCapacity)]
        private struct InlineFrames
        {
            private IEnumerator<ParseStep>? _element;
        }

        // The driver returns child results through _parsed and binding results through _bound.
        // A production must copy any result it needs to retain before yielding its next request.
        private enum ParseStep { Call, Bind, Write }

        private ParseStep Call(IEnumerator<ParseStep>? production)
        {
            // A literal operand or empty binary tail may have completed inline.
            _nextProduction = production;
            return ParseStep.Call;
        }

        private ParseStep Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
        {
            _requestedReference = reference;
            _requestedUse = use;
            return ParseStep.Bind;
        }

        private ParseStep Write(ArithmeticReference reference, ArithmeticBinding<TTarget>.Bound binding, long value)
        {
            _requestedReference = reference;
            _writeBinding = binding;
            _requestedValue = value;
            return ParseStep.Write;
        }

        private readonly record struct ParseResult(bool Success, long Value)
        {
            public bool TryGet(out long value)
            {
                value = Value;
                return Success;
            }
        }

        private ArithmeticError? Error { get; set; }

        private bool IsAtEnd => _index >= Span.Length;

        private bool IsSuppressed => _suppressedEvaluation != 0;

        private void ConsumeToken(int length)
        {
            _lastTokenStart = _index;
            _index += length;
        }

        private int CurrentTokenStart()
        {
            SkipWhitespace();
            return IsAtEnd ? _lastTokenStart : _index;
        }

        private ArithmeticError CreateError(ArithmeticErrorKind kind, int tokenStart) =>
            CreateError(kind, tokenStart, Span.Length);

        private ArithmeticError CreateError(ArithmeticErrorKind kind, int tokenStart, int end)
        {
            return new ArithmeticError(kind, ShellValue.FromBytes(_expression.Bytes[SkipDiagnosticBlanks(0)..end]))
            {
                Token = ShellValue.FromBytes(_expression.Bytes[tokenStart..end]),
            };
        }

        private int SkipDiagnosticBlanks(int start)
        {
            while (start < Span.Length && Span[start] is (byte)' ' or (byte)'\t')
            {
                _cancellationToken.ThrowIfCancellationRequested();
                start++;
            }
            return start;
        }

        private void SkipWhitespace()
        {
            if (_operand.Syntax is { } syntax && syntax.TrySkipBlanks(_index, out var end))
            {
                _cancellationToken.ThrowIfCancellationRequested();
                _index = end;
                return;
            }
            _index = SkipArithmeticBlanks(Span, _index, _cancellationToken);
        }

        private IEnumerator<ParseStep> TryParseExpression()
        {
            long value;
            yield return Call(TryParseAssignment());
            if (!_parsed.TryGet(out value))
                yield break;

            while (TryMatch(","u8))
            {
                yield return Call(TryParseAssignment());
                if (!_parsed.TryGet(out value))
                    yield break;
            }

            _parsed = new ParseResult(true, value);
            yield break;
        }

        private async ValueTask<ArithmeticResult> EvaluateNameAssignmentAsync(AssignmentTarget assignment, AtomicRightOperand right)
        {
            var reference = new ArithmeticReference(VariableReference.ForName(assignment.Name.Name), null, assignment.Name);
            var use = assignment.Operator == AssignmentOperator.Assign ? ArithmeticReferenceUse.Assign : ArithmeticReferenceUse.Read;
            var binding = await BindReferenceAsync(reference, use).ConfigureAwait(false);
            _cancellationToken.ThrowIfCancellationRequested();
            if (!binding.TryGetSelection(out var selected, out var error))
                return new ArithmeticResult(0, error);
            var operand = right.Number;
            if (right.Name is { } name)
            {
                // Read the RHS after capturing the left value, including any effects of a stored expression.
                var rhsReference = new ArithmeticReference(VariableReference.ForName(name.Name), null, name);
                var rhs = await BindReferenceAsync(rhsReference, ArithmeticReferenceUse.Read).ConfigureAwait(false);
                _cancellationToken.ThrowIfCancellationRequested();
                if (!rhs.TryGetSelection(out var selectedRight, out var rhsError))
                    return new ArithmeticResult(0, rhsError);
                operand = selectedRight.Value;
            }

            if (!TryApplyAssignment(assignment.Operator, selected.Value, operand, out var value))
                return new ArithmeticResult(0, CreateError(ArithmeticErrorKind.DivisionByZero, assignment.OperandStart));

            var writeError = await AssignTargetAsync(reference, selected.Target, value).ConfigureAwait(false);
            _cancellationToken.ThrowIfCancellationRequested();
            return new ArithmeticResult(writeError == null ? value : 0, writeError);
        }

        private IEnumerator<ParseStep>? TryParseAssignment()
        {
            var saved = (_index, _lastTokenStart);
            var hasReference = TryParseReference(out var reference);
            var afterReference = (_index, _lastTokenStart);
            if (hasReference && TryMatchAssignmentOperator(out var op, out var atomicRight))
                return ParseAssignment(reference, op, atomicRight);
            if (Error != null)
            {
                _parsed = default;
                return null;
            }
            if (hasReference)
                _referenceLookahead = (afterReference, reference);
            (_index, _lastTokenStart) = saved;
            return TryParseConditional(rejectAssignment: true);
        }

        private IEnumerator<ParseStep> ParseAssignment(ArithmeticReference reference, AssignmentOperator op, ArithmeticTokenKind atomicRight)
        {
            ArithmeticBinding<TTarget>.Bound? binding = null;
            if (op != AssignmentOperator.Assign && !IsSuppressed)
            {
                yield return Bind(reference, ArithmeticReferenceUse.Read);
                binding = _bound;
                if (binding == null)
                {
                    _parsed = default;
                    yield break;
                }
            }

            if (TryReadFinalAssignmentLiteral(out var rhs))
                _parsed = new ParseResult(true, rhs);
            else
            {
                if (atomicRight != ArithmeticTokenKind.End)
                {
                    if (!TryEnterNestedProduction())
                        yield break;
                    try
                    {
                        if (atomicRight == ArithmeticTokenKind.Number)
                            yield return Call(TryParseUnary());
                        else if (!TryParseReference(out var operand) || Error != null)
                        {
                            Error ??= CreateError(ArithmeticErrorKind.OperandExpected, CurrentTokenStart());
                            _parsed = default;
                        }
                        else
                        {
                            // Preparation established the closing token. Read only the reached binding.
                            SkipWhitespace();
                            if (IsSuppressed)
                                _parsed = new ParseResult(true, 0);
                            else
                            {
                                yield return Bind(operand, ArithmeticReferenceUse.Read);
                                _parsed = _bound is { } selected ? new ParseResult(true, selected.Value) : default;
                            }
                        }
                    }
                    finally { _nestedParseDepth--; }
                }
                else
                    yield return Call(TryParseNested(ParseProduction.Assignment));
                if (!_parsed.TryGet(out rhs) || !IsNextTokenValid())
                {
                    _parsed = default;
                    yield break;
                }
            }
            if (!TryApplyAssignment(op, binding?.Value ?? 0, rhs, out var value))
            {
                Error = CreateError(ArithmeticErrorKind.DivisionByZero, CurrentTokenStart());
                _parsed = default;
                yield break;
            }

            if (IsSuppressed)
            {
                _parsed = new ParseResult(true, value);
                yield break;
            }

            if (op == AssignmentOperator.Assign)
            {
                yield return Bind(reference, ArithmeticReferenceUse.Assign);
                binding = _bound;
            }
            if (binding is not { } target)
            {
                _parsed = default;
                yield break;
            }
            yield return Write(reference, target, value);
            _parsed = Error == null ? new ParseResult(true, value) : default;
        }

        private bool TryApplyAssignment(AssignmentOperator op, long current, long operand, out long value) =>
            TryApplyIntegerAssignment(op, current, operand, IsSuppressed, out value);

        private bool TryReadFinalAssignmentLiteral(out long value)
        {
            value = 0;
            if (_nestedParseDepth != 0 || IsSuppressed)
                return false;

            var start = _index;
            var token = PeekToken(out var kind);
            if (kind == ArithmeticTokenKind.Number
                && SkipArithmeticBlanks(Span, _index + token.Length, _cancellationToken) == Span.Length
                && ReadIntegerLiteral(token, _cancellationToken, out value) == null)
            {
                // Reuse the token cursor for reached arithmetic diagnostics and writeback.
                ConsumeToken(token.Length);
                _index = Span.Length;
                return true;
            }

            _index = start;
            return false;
        }

        private IEnumerator<ParseStep> TryParseConditional(bool rejectAssignment = false)
        {
            long value;
            yield return Call(TryParseBinary(ArithmeticPrecedence.LogicalOr));
            if (!_parsed.TryGet(out var condition))
                yield break;

            if (!TryMatch("?"u8))
            {
                _parsed = new ParseResult(true, condition);
                RejectAssignmentWithoutTarget(rejectAssignment);
                yield break;
            }

            SkipWhitespace();
            if (IsAtEnd || Span[_index] == (byte)':')
            {
                Error = CreateError(ArithmeticErrorKind.ExpressionExpected, CurrentTokenStart());
                _parsed = default;
                yield break;
            }

            if (condition != 0)
            {
                yield return Call(TryParseNested(ParseProduction.Expression));
                if (!_parsed.TryGet(out value))
                    yield break;

                if (!TryReadConditionalSeparator())
                {
                    _parsed = default;
                    yield break;
                }

                yield return Call(TryParseSuppressed(ParseProduction.Conditional));
                _parsed = _parsed.Success ? new ParseResult(true, value) : default;
                RejectAssignmentWithoutTarget(rejectAssignment);
                yield break;
            }

            yield return Call(TryParseSuppressed(ParseProduction.Expression));
            if (!_parsed.Success)
                yield break;

            if (!TryReadConditionalSeparator())
            {
                _parsed = default;
                yield break;
            }

            yield return Call(TryParseNested(ParseProduction.Conditional));
            RejectAssignmentWithoutTarget(rejectAssignment);
            yield break;

            bool TryReadConditionalSeparator()
            {
                if (!TryMatch(":"u8))
                {
                    if (IsNextTokenValid())
                        Error = CreateError(ArithmeticErrorKind.MissingConditionalColon, CurrentTokenStart());
                    return false;
                }
                SkipWhitespace();
                if (!IsAtEnd)
                    return true;
                Error = CreateError(ArithmeticErrorKind.ExpressionExpected, _lastTokenStart);
                return false;
            }
        }

        private void RejectAssignmentWithoutTarget(bool enabled)
        {
            if (!enabled || !_parsed.Success || IsAtEnd || !TryMatchAssignmentOperator(out _, out _))
                return;
            Error = CreateError(ArithmeticErrorKind.AssignmentToNonVariable, _lastTokenStart);
            _parsed = default;
        }

        // Precedence climbing creates continuations only for pending operators or asynchronous operands.
        private IEnumerator<ParseStep>? TryParseBinary(ArithmeticPrecedence minimum)
        {
            var initial = TryParseUnary();
            // A reached unary operand at end of input has no binary tail to resume.
            if (IsAtEnd)
                return initial;
            if (initial == null && (!_parsed.Success || !TryPeekBinary(this, out var token) || token.Precedence < minimum))
                return null;
            return Parse(this, minimum, initial);

            static IEnumerator<ParseStep> Parse(
                Parser<TTarget> parser, ArithmeticPrecedence minimum, IEnumerator<ParseStep>? initial)
            {
                if (initial != null)
                    yield return parser.Call(initial);
                if (!parser._parsed.TryGet(out var value))
                    yield break;

                while (TryPeekBinary(parser, out var token) && token.Precedence >= minimum)
                {
                    parser.ConsumeToken(token.Length);
                    var rhsStart = parser._index;
                    var suppressed = parser.IsSuppressed
                        || token.Operator == BinaryOperator.LogicalAnd && value == 0
                        || token.Operator == BinaryOperator.LogicalOr && value != 0;
                    var nested = token.Operator == BinaryOperator.Power || suppressed
                        && token.Operator is BinaryOperator.LogicalAnd or BinaryOperator.LogicalOr;
                    if (nested && parser._nestedParseDepth >= ShellSourceCursor.MaximumNestedExpansionDepth)
                    {
                        parser.Error = new ArithmeticError(ArithmeticErrorKind.NestingLimit, parser._expression);
                        parser._parsed = default;
                        yield break;
                    }

                    if (nested)
                        parser._nestedParseDepth++;
                    if (suppressed)
                        parser._suppressedEvaluation++;
                    try
                    {
                        var right = parser.TryParseBinary(token.Operator == BinaryOperator.Power
                            ? token.Precedence : token.Precedence + 1);
                        if (right != null)
                            yield return parser.Call(right);
                        else
                            parser._cancellationToken.ThrowIfCancellationRequested();
                    }
                    finally
                    {
                        if (suppressed)
                            parser._suppressedEvaluation--;
                        if (nested)
                            parser._nestedParseDepth--;
                    }
                    if (!parser._parsed.TryGet(out var rhs))
                        yield break;
                    if (!parser.TryApplyBinary(token.Operator, value, rhs, out value))
                    {
                        if (parser.IsNextTokenValid())
                            parser.Error = token.Operator == BinaryOperator.Power
                                ? parser.CreateError(ArithmeticErrorKind.NegativeExponent, parser.CurrentTokenStart())
                                : parser.CreateError(ArithmeticErrorKind.DivisionByZero, parser.SkipDiagnosticBlanks(rhsStart));
                        parser._parsed = default;
                        yield break;
                    }
                }
                parser._parsed = new ParseResult(true, value);
            }

            static bool TryPeekBinary(Parser<TTarget> parser, out BinaryToken binary)
            {
                if (parser.TryPeekCachedToken(out var cached))
                    binary = cached.Binary;
                else
                {
                    var token = parser.ReadTokenAtCursor(out var kind);
                    binary = GetBinaryToken(token, kind, parser.Span[(parser._index + token.Length)..], parser._cancellationToken);
                }
                return binary.Length != 0;
            }
        }

        private IEnumerator<ParseStep>? TryParseUnary()
        {
            // The first operand after a rewind already has an identifier token.
            if (_referenceLookahead.HasValue)
                return PrepareReference();

            ReadOnlySpan<byte> token;
            ArithmeticTokenKind kind;
            if (_leadingNumberLength != 0)
            {
                // Assignment lookahead cannot consume a number. The first unary production
                // still starts at the token we checked before entering the grammar.
                token = Span.Slice(_index, _leadingNumberLength);
                _leadingNumberLength = 0;
                kind = ArithmeticTokenKind.Number;
            }
            else
                token = PeekToken(out kind);
            if (kind == ArithmeticTokenKind.Number)
            {
                var valid = TryReadNumberToken(token, out var number);
                ConsumeToken(token.Length);
                _parsed = valid ? new ParseResult(true, number) : default;
                return valid ? PrepareTrailingReference() : null;
            }
            if (kind == ArithmeticTokenKind.Identifier)
                return PrepareReference();
            if (kind == ArithmeticTokenKind.Operator && token is [(byte)'('])
                return ParseGroup(this);
            return ParsePrefix(this);

            IEnumerator<ParseStep>? PrepareReference()
            {
                if (!TryParseReference(out var identifier))
                {
                    Error ??= CreateError(ArithmeticErrorKind.OperandExpected, CurrentTokenStart());
                    _parsed = default;
                    return null;
                }

                var postfix = TryMatch("++"u8) || TryMatch("--"u8);
                var trailing = postfix ? null : PrepareTrailingReference();
                if (Error == null)
                {
                    var read = _settledReferenceRead ?? new ReferenceRead(this);
                    _settledReferenceRead = null;
                    read.Begin(identifier, postfix, trailing);
                    return read;
                }

                _parsed = default;
                return null;
            }

            static IEnumerator<ParseStep> ParsePrefix(Parser<TTarget> parser)
            {
                var prefixStart = parser._index;
                var previousToken = parser._lastTokenStart;
                if (parser.TryMatch("++"u8) || parser.TryMatch("--"u8))
                {
                    var op = parser.Span[prefixStart] == (byte)'+' ? BinaryOperator.Add : BinaryOperator.Subtract;
                    if (parser.TryParseReference(out var reference))
                    {
                        // Prefix mutation checks its following token before writing; postfix mutation does not.
                        if (!parser.IsNextTokenValid())
                        {
                            parser._parsed = default;
                            yield break;
                        }
                        var trailing = parser.PrepareTrailingReference();
                        if (parser.Error != null)
                            yield break;
                        if (parser.IsSuppressed)
                        {
                            parser.CompletePrefixMutation(op == BinaryOperator.Add ? 1 : -1);
                            yield break;
                        }
                        yield return parser.Bind(reference, ArithmeticReferenceUse.Read);
                        if (parser._bound is not { } binding || !parser.TryApplyBinary(op, binding.Value, 1, out var assigned))
                        {
                            parser._parsed = default;
                            yield break;
                        }
                        yield return parser.Write(reference, binding, assigned);
                        parser.CompletePrefixMutation(assigned);
                        if (parser._parsed.Success && trailing != null)
                            yield return parser.Call(trailing);
                        yield break;
                    }

                    if (parser.Error != null)
                    {
                        parser._parsed = default;
                        yield break;
                    }
                    // Only a variable takes prefix mutation; ++1 is two unary pluses.
                    parser._index = prefixStart;
                    parser._lastTokenStart = previousToken;
                }

                if (parser.TryMatchSingle((byte)'+'))
                {
                    yield return parser.Call(parser.TryParseNested(ParseProduction.Unary));
                    yield break;
                }

                if (parser.TryMatchSingle((byte)'-'))
                {
                    yield return parser.Call(parser.TryParseNested(ParseProduction.Unary));
                    if (!parser._parsed.TryGet(out var operand))
                        yield break;
                    parser._parsed = new ParseResult(true, unchecked(-operand));
                    yield break;
                }

                if (parser.TryMatchSingle((byte)'!'))
                {
                    yield return parser.Call(parser.TryParseNested(ParseProduction.Unary));
                    if (!parser._parsed.TryGet(out var operand))
                        yield break;
                    parser._parsed = new ParseResult(true, operand == 0 ? 1 : 0);
                    yield break;
                }

                if (parser.TryMatchSingle((byte)'~'))
                {
                    yield return parser.Call(parser.TryParseNested(ParseProduction.Unary));
                    if (!parser._parsed.TryGet(out var operand))
                        yield break;
                    parser._parsed = new ParseResult(true, ~operand);
                    yield break;
                }

                parser.SkipWhitespace();
                if (parser._index >= parser.Span.Length)
                {
                    parser.Error ??= parser.CreateError(ArithmeticErrorKind.OperandExpected, parser._lastTokenStart);
                    parser._parsed = default;
                    yield break;
                }

                parser.Error ??= parser.CreateError(ArithmeticErrorKind.OperandExpected, parser.CurrentTokenStart());
                parser._parsed = default;
            }

            static IEnumerator<ParseStep> ParseGroup(Parser<TTarget> parser)
            {
                parser._cancellationToken.ThrowIfCancellationRequested();
                var production = parser._operand.Syntax?.GetGroupProduction(parser._index) ?? ParseProduction.Expression;
                parser.ConsumeToken(1);
                if (!parser.TryEnterNestedProduction())
                    yield break;
                try { yield return parser.Call(parser.StartProduction(production)); }
                finally { parser._nestedParseDepth--; }
                if (!parser._parsed.Success)
                    yield break;
                if (parser.TryMatch(")"u8))
                {
                    var trailing = parser.PrepareTrailingReference();
                    if (trailing != null)
                        yield return parser.Call(trailing);
                    yield break;
                }

                if (parser.IsNextTokenValid())
                    parser.Error = parser.CreateError(ArithmeticErrorKind.MissingParenthesis, parser.CurrentTokenStart());
                parser._parsed = default;
            }

        }

        /// <summary>Drives a reached unary reference until its read, optional write and trailing syntax settle.</summary>
        private sealed class ReferenceRead(Parser<TTarget> parser) : IEnumerator<ParseStep>
        {
            private enum Stage { Read, Bound, Written, Complete }
            private Stage _stage;
            private ArithmeticReference _reference;
            private bool _postfix;
            private IEnumerator<ParseStep>? _trailing;

            public ParseStep Current { get; private set; }
            object System.Collections.IEnumerator.Current => Current;
            void System.Collections.IEnumerator.Reset() => throw new NotSupportedException();

            internal void Begin(ArithmeticReference reference, bool postfix, IEnumerator<ParseStep>? trailing)
            {
                _reference = reference;
                _postfix = postfix;
                _trailing = trailing;
                _stage = Stage.Read;
            }

            public bool MoveNext()
            {
                switch (_stage)
                {
                    case Stage.Read when parser.IsSuppressed:
                        return PublishValue(null);
                    case Stage.Read:
                        Current = parser.Bind(_reference, ArithmeticReferenceUse.Read);
                        _stage = Stage.Bound;
                        return true;
                    case Stage.Bound when parser._bound is { } binding:
                        return PublishValue(binding);
                    case Stage.Written when parser.Error == null:
                        return Complete();
                    case Stage.Complete:
                        return false;
                }

                parser._parsed = default;
                return false;
            }

            private bool PublishValue(ArithmeticBinding<TTarget>.Bound? selected)
            {
                var currentValue = selected?.Value ?? 0;
                parser._parsed = new ParseResult(true, currentValue);
                if (_postfix)
                {
                    var op = parser.Span[parser._index - 1] == (byte)'+' ? BinaryOperator.Add : BinaryOperator.Subtract;
                    if (!parser.TryApplyBinary(op, currentValue, 1, out var assigned))
                    {
                        parser._parsed = default;
                        return false;
                    }
                    if (selected is { } binding)
                    {
                        Current = parser.Write(_reference, binding, assigned);
                        _stage = Stage.Written;
                        return true;
                    }
                }
                return Complete();
            }

            private bool Complete()
            {
                _stage = Stage.Complete;
                var trailing = _postfix ? parser.PrepareTrailingReference() : _trailing;
                if (trailing == null)
                    return false;
                Current = parser.Call(trailing);
                return true;
            }

            public void Dispose()
            {
                // A suspended binding or trailing parse keeps this frame until the driver pops it.
                _reference = default;
                _trailing = null;
                _stage = Stage.Complete;
                parser._settledReferenceRead ??= this;
            }
        }

        private void CompletePrefixMutation(long value)
        {
            if (Error == null)
            {
                // Prefix mutation commits before the adjacent second mutation is rejected.
                var following = Span[_index..];
                if (following.StartsWith("++"u8))
                    Error = CreateError(ArithmeticErrorKind.IncrementRequiresVariable, _index);
                else if (following.StartsWith("--"u8))
                    Error = CreateError(ArithmeticErrorKind.DecrementRequiresVariable, _index);
            }
            _parsed = Error == null ? new ParseResult(true, value) : default;
        }

        private IEnumerator<ParseStep>? PrepareTrailingReference()
        {
            SkipWhitespace();
            if (IsAtEnd || !VariableNames.IsNameStart((char)Span[_index]))
                return null;

            // A reference token checks the next token before its value is read. Consecutive
            // names extend that lexical lookahead without evaluating the later references.
            var cursor = (_index, _lastTokenStart);
            try
            {
                if (TryParseReference(out var first))
                {
                    var assignment = PeekToken(out _).SequenceEqual("="u8);
                    while (!IsAtEnd && VariableNames.IsNameStart((char)Span[_index]))
                    {
                        if (!TryParseReference(out _))
                            break;
                        SkipWhitespace();
                    }
                    if (Error == null && IsNextTokenValid())
                        return IsSuppressed || assignment ? null : Read(this, first);
                }
                _parsed = default;
                return null;
            }
            finally
            {
                (_index, _lastTokenStart) = cursor;
            }

            static IEnumerator<ParseStep> Read(Parser<TTarget> parser, ArithmeticReference reference)
            {
                yield return parser.Bind(reference, ArithmeticReferenceUse.Read);
                if (parser._bound == null)
                    parser._parsed = default;
            }
        }

        private bool TryParseReference(out ArithmeticReference reference)
        {
            SkipWhitespace();
            if (_referenceLookahead is { } lookahead)
            {
                // Assignment lookahead only parsed the reference. Binding still happens when reached.
                _referenceLookahead = null;
                if (_index == lookahead.Cursor.LastTokenStart)
                {
                    (_index, _lastTokenStart) = lookahead.Cursor;
                    reference = lookahead.Reference;
                    return true;
                }
            }
            if (_index >= Span.Length || !VariableNames.IsNameStart((char)Span[_index]))
            {
                reference = default;
                return false;
            }

            var cached = default(CachedReference);
            var hasCached = _operand.Syntax?.TryGetReference(_index, out cached) == true;
            var nameLength = hasCached ? 0 : PeekToken(out _).Length;
            var bracket = hasCached ? cached.Bracket : _index + nameLength;
            var source = ShellSource.FromBytes(_expression.Bytes);
            if (_operand.Subscripts.Count != 0 && bracket >= 0 && _operand.Subscripts.TryGetValue(bracket, out var prepared))
            {
                // Preparation recorded the bracket offset before inserting the expanded bytes.
                // Those bytes can include shell punctuation and do not define the selector boundaries.
                var name = hasCached ? cached.Syntax.Name : ReadReferenceName(source, _index, nameLength, _memory);
                reference = new ArithmeticReference(VariableReference.ForElement(name, prepared.Source), prepared.Expansion);
                ConsumeToken(bracket + prepared.Expansion.Value.Bytes.Length + 2 - _index);
                return true;
            }
            if (!hasCached)
                cached = ReadReferenceSyntax(source, _index, nameLength, _memory, _literalAssociativeVariables);
            ConsumeToken(cached.End - _index);
            if (cached.IsIncomplete)
            {
                reference = default;
                Error = CreateError(ArithmeticErrorKind.BadArraySubscript, _lastTokenStart);
                return false;
            }
            // A quoted selector diagnoses a following malformed token before reading the variable's value.
            if (_operand.IsExpandedIndex && !IsNextTokenValid())
            {
                reference = default;
                return false;
            }
            reference = new ArithmeticReference(cached.Syntax, null, cached.PreparedScalar);
            return true;
        }

        private IEnumerator<ParseStep> TryParseSuppressed(ParseProduction production)
        {
            _suppressedEvaluation++;
            try
            {
                yield return Call(TryParseNested(production));
            }
            finally
            {
                _suppressedEvaluation--;
            }
        }

        // Bound recursive grammar edges, including unselected arms.
        private bool TryEnterNestedProduction()
        {
            if (_nestedParseDepth < ShellSourceCursor.MaximumNestedExpansionDepth)
            {
                _nestedParseDepth++;
                return true;
            }

            Error = new ArithmeticError(ArithmeticErrorKind.NestingLimit, _expression);
            _parsed = default;
            return false;
        }

        private IEnumerator<ParseStep> TryParseNested(ParseProduction production)
        {
            if (!TryEnterNestedProduction())
                yield break;

            try
            {
                yield return Call(StartProduction(production));
            }
            finally
            {
                _nestedParseDepth--;
            }
        }

        private IEnumerator<ParseStep>? StartProduction(ParseProduction production) => production switch
        {
            ParseProduction.Expression => TryParseExpression(),
            ParseProduction.Assignment => TryParseAssignment(),
            ParseProduction.Conditional => TryParseConditional(),
            ParseProduction.Binary => TryParseBinary(ArithmeticPrecedence.LogicalOr),
            ParseProduction.Unary => TryParseUnary(),
            _ => throw new NotSupportedException($"Unsupported parse production '{production}'.")
        };

        private bool TryApplyBinary(BinaryOperator op, long left, long right, out long value) =>
            TryApplyIntegerBinary(op, left, right, IsSuppressed, out value);

        private bool IsNextTokenValid()
        {
            var token = PeekToken(out var kind);
            if (kind == ArithmeticTokenKind.Invalid)
            {
                var failure = Span[_lastTokenStart] == (byte)')'
                    ? ArithmeticErrorKind.OperandExpected : ArithmeticErrorKind.InvalidOperator;
                Error ??= CreateError(failure, _index);
                return false;
            }
            return kind != ArithmeticTokenKind.Number || TryReadNumberToken(token, out _);
        }

        private bool TryReadNumberToken(ReadOnlySpan<byte> token, out long number)
        {
            ArithmeticErrorKind? failure;
            if (_operand.Syntax is { } syntax && syntax.TryGetToken(_index, out var cached))
            {
                number = cached.Number;
                failure = cached.NumberError;
            }
            else
                failure = ReadIntegerLiteral(token, _cancellationToken, out number);
            if (failure is not { } kind)
                return true;
            // The lexical diagnostic occurs while the number is isolated from its following bytes.
            Error ??= CreateError(kind, _index, _index + token.Length);
            return false;
        }

        // Prepared sources share the same token boundaries as dynamic operands.
        private ReadOnlySpan<byte> PeekToken(out ArithmeticTokenKind kind)
        {
            if (!TryPeekCachedToken(out var cached))
                return ReadTokenAtCursor(out kind);
            kind = cached.Shape.Kind;
            return Span.Slice(_index, cached.Shape.Length);
        }

        private bool TryPeekCachedToken(out CachedToken token)
        {
            SkipWhitespace();
            token = default;
            return _operand.Syntax?.TryGetToken(_index, out token) == true;
        }

        private ReadOnlySpan<byte> ReadTokenAtCursor(out ArithmeticTokenKind kind)
        {
            var token = ReadTokenShape(Span[_index..], _cancellationToken);
            kind = token.Kind;
            return Span.Slice(_index, token.Length);
        }

        private bool TryMatchAssignmentOperator(out AssignmentOperator op, out ArithmeticTokenKind atomicRight)
        {
            AssignmentOperator? assignment;
            int length;
            if (TryPeekCachedToken(out var cached))
            {
                assignment = cached.Assignment;
                length = cached.Shape.Length;
                atomicRight = cached.AtomicAssignmentRight;
            }
            else
            {
                var token = ReadTokenAtCursor(out _);
                assignment = GetAssignment(token);
                length = token.Length;
                atomicRight = ArithmeticTokenKind.End;
            }
            op = assignment.GetValueOrDefault();
            if (!assignment.HasValue)
                return false;
            ConsumeToken(length);
            return true;
        }

        private bool TryMatchSingle(byte token)
        {
            SkipWhitespace();
            if (IsAtEnd || Span[_index] != token)
                return false;

            var next = PeekToken(out var kind);
            // Outside variable mutation, adjacent signs remain separate binary/unary operators.
            if (kind != ArithmeticTokenKind.Operator
                || next.Length != 1 && !(token is (byte)'+' or (byte)'-' && next.Length == 2 && next[1] == token))
                return false;

            ConsumeToken(1);
            return true;
        }

        private bool TryMatch(ReadOnlySpan<byte> token)
        {
            SkipWhitespace();
            if (IsAtEnd || Span[_index] != token[0])
                return false;

            var next = PeekToken(out var kind);
            if (kind != ArithmeticTokenKind.Operator || !next.SequenceEqual(token))
                return false;

            ConsumeToken(token.Length);
            return true;
        }

    }

    internal enum ParseProduction
    {
        Expression,
        Assignment,
        Unary,
        Conditional,
        Binary,
    }
}
