using System.Diagnostics;
using System.Globalization;
using System.Text;
using Lokad.Bash.Commands;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using BashEvaluation = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Benchmarks;

internal sealed record MicroObserved(long Checksum, Blob Sample, int PositionalCount, int IndexedCount, bool ExpansionHealthy);

/// <summary>Prepared state is reused; every measured call restores any positional mutation.</summary>
internal sealed class MicroInvocation : IDisposable
{
    private readonly MicroWorkload _row;
    private readonly MicroFixture _layout;
    private readonly Variables? _variables;
    private readonly ShellValue[] _callee = [];
    private readonly IndexedArray? _array;
    private readonly IndexedArrayIndex _window;
    private readonly BindingName _lookup;
    private readonly Word? _word;
    private readonly ArithmeticOperand? _arithmetic;
    private readonly CommandInvocation? _command;
    private readonly MemoryGovernor _memory = new(256 * 1024 * 1024);
    private readonly IMemoryScope _owner;
    private readonly BashEvaluation? _evaluation;
    private readonly ScopedEvaluation _scope;
    private GlobMatchResult _match;
    private int _matchLength;

    public MicroInvocation(MicroWorkload row)
    {
        _row = row;
        _layout = row.Layout;
        _owner = _memory.CreateScope();
        // Prepared fixture containers/bytes retain this owner across every kernel call.
        _owner.Reserve(checked(4 * 1024 * 1024L + 256L * (_layout.Scalars + _layout.CallerArguments + _layout.CalleeArguments + _layout.ArrayEntries)));
        if (row.Kind is MicroKind.Literal or MicroKind.Parameter or MicroKind.VariableLookup or MicroKind.PositionalFrame or MicroKind.Shift)
        {
            _variables = Variables.CreateEmpty();
            var value = ShellValue.FromBytes(row.Input.Bytes);
            _variables.TrySetScalar("value", value);
            if (row.Kind == MicroKind.VariableLookup)
            {
                for (var index = 0; index < _layout.Scalars; index++)
                    _variables.TrySetScalar($"v{row.Seed + index}", value);
                _lookup = $"v{row.Seed + _layout.Scalars - 1}";
            }
            else if (row.Kind is MicroKind.PositionalFrame or MicroKind.Shift)
            {
                _variables.PositionalParameters = Enumerable.Repeat(value, _layout.CallerArguments).ToArray();
                _callee = Enumerable.Repeat(value, _layout.CalleeArguments).ToArray();
            }
            else
            {
                var source = ShellSource.FromBytes(row.Source.Bytes);
                _word = Tokenizer.ReadExpansionWord(source, ExpansionWordSyntax.Parameter, ShellQuoteKind.None);
                _evaluation = new BashEvaluation(Parser.Parse(""), EvaluationDescriptorSetup.Standard, null, null,
                    EvaluationOptions.Default, _owner, sourceMemory: null);
                _scope = new ScopedEvaluation(_evaluation, _variables,
                    new BashEvaluation.EvaluationContext(0, null, BashEvaluation.ReturnTargetKind.None));
            }
        }
        else if (row.Kind == MicroKind.SparseWindow)
        {
            _array = new IndexedArray(false);
            var value = ShellValue.FromBytes(row.Input.Bytes);
            var otherBytes = row.Input.Bytes.ToArray();
            if (otherBytes.Length != 0)
                otherBytes[0] ^= 1;
            var otherValue = ShellValue.FromBytes(otherBytes);
            var last = _layout.ArrayEntries - 1;
            for (var index = 0; index < _layout.ArrayEntries; index++)
            {
                if (!IndexedArrayIndex.TryCreate(row.Seed + (long)index * _layout.Stride, out var position))
                    throw new InvalidDataException("Invalid generated array index.");
                _array.Set(position, index == last ? value : otherValue);
            }
            if (!IndexedArrayIndex.TryCreate(row.Seed + (long)Math.Max(0, last) * _layout.Stride, out _window))
                throw new InvalidDataException("Invalid generated window.");
        }
        else if (row.Kind is MicroKind.ArithmeticValue or MicroKind.ArithmeticPrepared)
        {
            var source = ShellSource.FromBytes(row.Source.Bytes);
            _arithmetic = row.Kind == MicroKind.ArithmeticPrepared
                ? new ArithmeticSource(source).DirectOperand ?? throw new InvalidDataException("Arithmetic metadata is missing.")
                : ArithmeticOperand.FromValue(source.ToValue());
        }
        else if (row.Kind == MicroKind.OperationDispatch)
            _command = new CommandInvocation("synthetic", [], ShellPath.Root, [], null, null, null);
    }

    public long Run()
    {
        byte[]? sample = null;
        return Run<Timing>(ref sample, _callee);
    }

    // The value-type argument specializes the same loops with or without exact observation.
    private readonly struct Timing { }
    private readonly struct Qualification { }

    private long Run<TMode>(ref byte[]? sample, ShellValue[] callee) where TMode : struct
    {
        long checksum = 0;
        switch (_row.Kind)
        {
            case MicroKind.Literal:
            case MicroKind.Parameter:
                Debug.Assert(_evaluation != null && _word != null);
                for (var index = 0; index < _row.Scale; index++)
                {
                    using var command = _evaluation.Memory.BeginCommand(_scope);
                    var words = Completed(WordExpansion.ExpandToWordsAsync(_word, _scope));
                    if (words.Count != 1) throw new InvalidDataException("Micro expansion changed field count.");
                    var value = words[0].ToValue(_evaluation.Memory);
                    checksum += value.Bytes.Length;
                    if (typeof(TMode) == typeof(Qualification))
                        ObserveExactValue(value, ref sample);
                }
                return checksum;
            case MicroKind.VariableLookup:
                Debug.Assert(_variables != null);
                for (var index = 0; index < _row.Scale; index++)
                {
                    if (!_variables.TryGetScalar(_lookup, out var value)) throw new InvalidDataException("Micro binding disappeared.");
                    checksum += value.Bytes.Length;
                }
                return checksum;
            case MicroKind.PositionalFrame:
                Debug.Assert(_variables != null);
                for (var index = 0; index < _row.Scale; index++)
                {
                    using var frame = _variables.EnterFunctionPositionals(callee);
                    checksum += _variables.PositionalParameters.Count;
                    if (typeof(TMode) == typeof(Qualification) && !_variables.PositionalParameters.SequenceEqual(callee))
                        throw new InvalidDataException(_row.Id + ": entered positional frame differs from the ordered arguments.");
                }
                return checksum;
            case MicroKind.Shift:
                Debug.Assert(_variables != null);
                using (var frame = _variables.EnterFunctionPositionals(callee))
                    for (var index = 0; index < _row.Scale; index++)
                    {
                        var positionals = _variables.PositionalParameters;
                        checksum += positionals.Count;
                        if (typeof(TMode) == typeof(Qualification)
                            && (positionals.Count != callee.Length - index || positionals[0] != callee[index]))
                            throw new InvalidDataException(_row.Id + ": shifted positional arguments differ from the ordered arguments.");
                        if (!_variables.TryShiftPositionalParameters(1)) throw new InvalidDataException("Micro shift failed.");
                    }
                return checksum;
            case MicroKind.ArithmeticValue:
            case MicroKind.ArithmeticPrepared:
                Debug.Assert(_arithmetic != null);
                var pending = ArithmeticEvaluation.EvaluateAsync<int>(_arithmetic, Bind, NoWrite);
                if (!pending.IsCompleted) throw new InvalidOperationException("Synchronous micro arithmetic became pending.");
                var result = pending.GetAwaiter().GetResult();
                if (result.Error != null) throw new InvalidDataException("Micro arithmetic failed: " + result.Error);
                return result.Value;
            case MicroKind.GlobUtf8:
            case MicroKind.GlobBytes:
            case MicroKind.GlobAdverse:
                _match = TextGlobMatcher.MatchUtf8(_row.Pattern.Bytes.Span, default, _row.Input.Bytes.Span, true, CancellationToken.None, out _matchLength);
                return _match == GlobMatchResult.Match ? _matchLength : -1;
            case MicroKind.SparseWindow:
                Debug.Assert(_array != null);
                for (var index = 0; index < _row.Scale; index++)
                    foreach (var value in _array.ValuesFrom(_window, 1))
                    {
                        checksum += value.Bytes.Length;
                        if (typeof(TMode) == typeof(Qualification))
                            ObserveExactValue(value, ref sample);
                    }
                return checksum;
            case MicroKind.OperationDispatch:
                Debug.Assert(_command != null);
                for (var index = 0; index < _row.Scale; index++)
                    checksum += Completed(RunCommand.AsTask(CompleteOperation, _command)).ShellExitCode;
                return checksum;
            default: throw new InvalidDataException("Unknown micro kind.");
        }

        static ValueTask<ArithmeticBinding<int>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use) =>
            ValueTask.FromResult(new ArithmeticBinding<int>(0, 7));
        static ValueTask<ArithmeticError?> NoWrite(ArithmeticReference reference, int target, long value) =>
            throw new InvalidOperationException("Read-only micro arithmetic attempted a write.");
        static void CompleteOperation(EvaluationOperation operation) =>
            ((RunCommand)operation).SetResult(new CommandExecutionResult.Completed(1));
    }

    public MicroObserved Observe()
    {
        var callee = _row.Kind is MicroKind.PositionalFrame or MicroKind.Shift
            ? Enumerable.Range(0, _callee.Length).Select(index => ShellValue.FromText(index.ToString(CultureInfo.InvariantCulture))).ToArray()
            : _callee;
        byte[]? sample = null;
        var checksum = Run<Qualification>(ref sample, callee);
        if (_row.Kind is MicroKind.Literal or MicroKind.Parameter or MicroKind.SparseWindow)
            sample = sample ?? throw new InvalidDataException(_row.Id + ": the exercised loop produced no sample.");
        else if (_row.Kind is MicroKind.GlobUtf8 or MicroKind.GlobBytes or MicroKind.GlobAdverse)
            sample = Encoding.UTF8.GetBytes($"{_match}:{_matchLength}");
        else if (_row.Kind is MicroKind.ArithmeticValue or MicroKind.ArithmeticPrepared)
            sample = Encoding.UTF8.GetBytes(checksum.ToString(CultureInfo.InvariantCulture));
        else if (_row.Kind == MicroKind.VariableLookup)
        {
            Debug.Assert(_variables != null);
            if (!_variables.TryGetScalar(_lookup, out var value)) throw new InvalidDataException("Missing micro binding.");
            sample = value.Bytes.ToArray();
        }
        else if (_row.Kind is MicroKind.PositionalFrame or MicroKind.Shift)
        {
            Debug.Assert(_variables != null);
            sample = _variables.PositionalParameters[^1].Bytes.ToArray();
        }
        else sample = Encoding.UTF8.GetBytes("1");
        return new(checksum, Blob.FromBytes(sample), _variables?.PositionalParameters.Count ?? 0, _array?.Count ?? 0,
            _evaluation == null || _scope.CanExpand);
    }

    private void ObserveExactValue(ShellValue value, ref byte[]? sample)
    {
        if (!value.Bytes.Span.SequenceEqual(_row.ExpectedSample.Bytes.Span))
            throw new InvalidDataException(_row.Id + ": an exercised loop value differs from the exact expected bytes.");
        sample ??= value.Bytes.ToArray();
    }

    public static void Verify(MicroWorkload row, MicroObserved observed)
    {
        observed.Sample.Validate();
        var layout = row.Layout;
        if (observed.Checksum != row.ExpectedChecksum || observed.Sample.Sha256 != row.ExpectedSample.Sha256
            || observed.Sample.Length != row.ExpectedSample.Length || observed.PositionalCount != layout.CallerArguments
            || observed.IndexedCount != layout.ArrayEntries || !observed.ExpansionHealthy)
            throw new InvalidDataException(row.Id + ": core result or restored state differs from its expectation.");
    }
    public void Dispose()
    {
        _evaluation?.Memory.Finish(false);
        _owner.Dispose();
        if (_memory.ReservedBytes != 0) throw new InvalidOperationException("Micro fixture disposal retained admission.");
    }
    private static T Completed<T>(Task<T> pending)
    {
        if (!pending.IsCompleted) throw new InvalidOperationException("Synchronous micro operation became pending.");
        return pending.GetAwaiter().GetResult();
    }
}
