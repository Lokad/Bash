using System.Runtime.InteropServices;
using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class ArithmeticOperandTests
{
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 1)]
    public async Task ArrayWritesKeepTheDestinationAndNegativeIndexBoundsOwners(bool compound, long expectedIndex)
    {
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var owner = governor.CreateScope();
        var evaluation = new Eval(Parser.Parse(string.Empty));
        evaluation.Memory.Budget = owner;
        var active = Variables.CreateEmpty();
        var destination = Variables.CreateEmpty();
        var value = ShellValue.FromText("value");
        Assert.True(active.TryAssignArray("items", [value, value, value, value], ArrayKind.Indexed));
        Assert.True(active.TrySetScalar("selector", ShellValue.FromText("-1")));
        Assert.True(destination.TryAssignArray("items", [value, value], ArrayKind.Indexed));
        var scope = new ScopedEvaluation(evaluation, active, default);
        var selector = ShellSource.FromText("selector");
        var reference = VariableReference.ForElement("items", selector);

        using (evaluation.Memory.BeginCommand(scope))
        {
            var resolved = compound
                ? await WordExpansion.ResolveCompoundElementAsync(reference, selector.ToValue(), value, AssignmentOperator.Replace,
                    scope, destination, initializesArrayNameref: false)
                : await WordExpansion.ResolveDeclarationReferenceAsync(reference, scope, destination, active);
            var indexed = Assert.IsType<WordExpansion.ResolvedVariableReference.Indexed>(resolved);
            Assert.Same(destination, indexed.BindingOwner);
            Assert.Equal(expectedIndex, indexed.Index.Value);
        }

        evaluation.Memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("[0]", false)]
    [InlineData("[0]", true)]
    public async Task DynamicReferencesDecodeTheirNameOnceInEitherOperand(string subscript, bool prepared)
    {
        var name = new string('a', 4096);
        var reference = name + subscript;
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var owner = governor.CreateScope();

        var leading = await EvaluateAsync(" " + reference + " + 1 ", 1);
        var right = await EvaluateAsync(" 1 + " + reference + " ", 5);
        Assert.Equal(right, leading);
        Assert.True(right > 0);
        Assert.Equal(0, governor.ReservedBytes);

        async Task<long> EvaluateAsync(string expression, int referenceStart)
        {
            var input = ShellValue.FromText(expression);
            var expandedSelector = prepared
                ? new ExpandedArraySubscript(ShellValue.FromText("0"), QuoteForArithmetic: true)
                : (ExpandedArraySubscript?)null;
            var operand = expandedSelector is { } selector
                ? new ArithmeticOperand(input, new Dictionary<int, ArithmeticOperand.Subscript>
                {
                    [referenceStart + name.Length] = new(ShellSource.FromText("0"), selector)
                }, syntax: null)
                : ArithmeticOperand.FromValue(input);
            using var scratch = new MemoryCapacity(owner, 0);
            var reads = 0;
            var result = await ArithmeticEvaluation.EvaluateAsync<string>(operand, Bind,
                static (_, _, _) => throw new InvalidOperationException("Unexpected write"), scratch, CancellationToken.None);
            Assert.Equal(new ArithmeticResult(8, null), result);
            Assert.Equal(1, reads);
            return scratch.Bytes;

            ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference parsed, ArithmeticReferenceUse use)
            {
                reads++;
                Assert.Equal(ArithmeticReferenceUse.Read, use);
                Assert.Equal((BindingName)name, parsed.Syntax.Name);
                Assert.Equal(subscript.Length == 0 ? "" : "0", parsed.Syntax.Subscript.ToUtf8String());
                Assert.Equal(expandedSelector, parsed.ExpandedSubscript);
                return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>(name, 7));
            }
        }
    }

    [Theory]
    [InlineData("map[$key]+1")]
    [InlineData("1+map[$key]")]
    public async Task EvaluatingPreparedSelectorsTreatsExpandedBytesAsData(string expression)
    {
        var evaluation = new Eval(Parser.Parse(":"));
        var variables = Variables.CreateEmpty();
        Assert.True(variables.TryDeclareResolvedArray("map", ArrayKind.Associative, ScalarArrayPromotion.DiscardValue));
        var scope = new ScopedEvaluation(evaluation, variables, default);
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var owner = governor.CreateScope();

        var plain = await ReadAsync(ShellValue.FromText("ordinary map key"));
        var punctuation = await ReadAsync(ShellValue.FromText("$(printf marker)"));
        Assert.Equal(plain, punctuation);
        Assert.Equal(0, governor.ReservedBytes);

        async Task<long> ReadAsync(ShellValue key)
        {
            Assert.True(variables.TrySetScalar("key", key));
            using var command = evaluation.Memory.BeginCommand(scope);
            var operand = Assert.IsType<ArithmeticOperand>(await WordExpansion.PrepareArithmeticAsync(
                ShellSource.FromText(expression), scope, ExpansionPurpose.ArithmeticSource));
            Assert.Null(operand.Syntax);
            using var scratch = new MemoryCapacity(owner, 0);
            var reads = 0;
            var result = await ArithmeticEvaluation.EvaluateAsync<string>(operand, Bind,
                static (_, _, _) => throw new InvalidOperationException("Unexpected write"), scratch, CancellationToken.None);
            Assert.Equal(new ArithmeticResult(8, null), result);
            Assert.Equal(1, reads);
            return scratch.Bytes;

            ValueTask<ArithmeticBinding<string>> Bind(ArithmeticReference reference, ArithmeticReferenceUse use)
            {
                reads++;
                Assert.Equal(ArithmeticReferenceUse.Read, use);
                Assert.Equal((BindingName)"map", reference.Syntax.Name);
                Assert.Equal("$key", reference.Syntax.Subscript.ToUtf8String());
                Assert.Equal(new ExpandedArraySubscript(key, QuoteForArithmetic: true), reference.ExpandedSubscript);
                return ValueTask.FromResult<ArithmeticBinding<string>>(new ArithmeticBinding<string>("map", 7));
            }
        }
    }

    [Fact]
    public async Task PreparingAnExpandedOperandKeepsItsBackingChargedToTheCommand()
    {
        var governor = new MemoryGovernor(4 * 1024 * 1024);
        using var owner = governor.CreateScope();
        var evaluation = new Eval(Parser.Parse(":"));
        evaluation.Memory.Budget = owner;
        var variables = Variables.CreateEmpty();
        var padding = new string(' ', 16 * 1024);
        Assert.True(variables.TrySetScalar("pad", ShellValue.FromText(padding)));
        Assert.True(variables.TrySetScalar("k", ShellValue.FromText("0")));
        var scope = new ScopedEvaluation(evaluation, variables, default);
        var memory = evaluation.Memory.Workspace;
        long otherRetained;

        using (evaluation.Memory.BeginCommand(scope))
        {
            var before = memory.Bytes;
            otherRetained = before - variables.EstimatedMemoryBytes;
            var operand = Assert.IsType<ArithmeticOperand>(await WordExpansion.PrepareArithmeticAsync(
                ShellSource.FromText("\"${pad}\"1+a[$k]+\"${pad}\"2"), scope, ExpansionPurpose.ArithmeticSource));

            Assert.Equal($"{padding}1+a[0]+{padding}2", operand.Value.ToUtf8String());
            var selector = Assert.Single(operand.Subscripts);
            Assert.Equal(padding.Length + 3, selector.Key);
            Assert.Equal(ShellValue.FromText("0"), selector.Value.Expansion.Value);
            Assert.True(MemoryMarshal.TryGetArray(operand.Value.Bytes, out var detached));
            Assert.NotNull(detached.Array);
            Assert.InRange(memory.Bytes - before, detached.Array.Length, 8L * operand.Value.Bytes.Length);
        }

        Assert.Equal(otherRetained + variables.EstimatedMemoryBytes, memory.Bytes);
        evaluation.Memory.Finish(retainVariables: false);
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Fact]
    public async Task PreparingASingleSegmentOperandReusesItsRawByteBacking()
    {
        var evaluation = new Eval(Parser.Parse(":"));
        var variables = Variables.CreateEmpty();
        var value = ShellValue.FromBytes(new byte[] { (byte)'1', 0xff, (byte)'\r' });
        Assert.True(variables.TrySetScalar("operand", value));
        var scope = new ScopedEvaluation(evaluation, variables, default);
        using var command = evaluation.Memory.BeginCommand(scope);

        var operand = Assert.IsType<ArithmeticOperand>(await WordExpansion.PrepareArithmeticAsync(
            ShellSource.FromText("\"$operand\""), scope, ExpansionPurpose.ArithmeticSource));

        Assert.True(operand.Value.Bytes.Equals(value.Bytes));
        Assert.Empty(operand.Subscripts);
    }

    [Fact]
    public async Task PreparingAnAggregateOperandRetainsTheSeparatorsAroundEmptyFields()
    {
        var evaluation = new Eval(Parser.Parse(":"));
        var variables = Variables.CreateEmpty();
        variables.ReplacePositionalParameters([ShellValue.FromText("1"), ShellValue.Empty,
            ShellValue.FromText("+"), ShellValue.FromBytes(new byte[] { 0xff })]);
        var scope = new ScopedEvaluation(evaluation, variables, default);
        using var command = evaluation.Memory.BeginCommand(scope);

        var operand = Assert.IsType<ArithmeticOperand>(await WordExpansion.PrepareArithmeticAsync(
            ShellSource.FromText("\"$@\""), scope, ExpansionPurpose.ArithmeticSource));

        byte[] expected = [.. "1  + "u8, 0xff];
        Assert.Equal(expected, operand.Value.Bytes.ToArray());
    }

    [Fact]
    public async Task PreparingASelectorFollowsTheCurrentNamerefAndArrayKind()
    {
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        var evaluation = new Eval(Parser.Parse(":"));
        evaluation.Memory.Budget = governor;
        var variables = Variables.CreateEmpty();
        var alias = "_" + new string('a', 128) + "7";
        var source = ShellSource.FromText("1 + " + alias + "['b[0]']");
        Assert.True(variables.TryDeclareResolvedArray("map", ArrayKind.Associative, ScalarArrayPromotion.DiscardValue));
        Assert.True(variables.TryDeclareResolvedArray("array", ArrayKind.Indexed, ScalarArrayPromotion.DiscardValue));
        var scope = new ScopedEvaluation(evaluation, variables, default);

        try
        {
            await CheckAsync("map", "b[0]");
            await CheckAsync("array", "'b[0]'");
        }
        finally { evaluation.Memory.Finish(retainVariables: false); }
        Assert.Equal(0, governor.ReservedBytes);

        async Task CheckAsync(string target, string expected)
        {
            Assert.True(variables.TrySetNameref(alias, ShellValue.FromText(target)));
            using var command = evaluation.Memory.BeginCommand(scope);
            var operand = Assert.IsType<ArithmeticOperand>(await WordExpansion.PrepareArithmeticAsync(
                source, scope, ExpansionPurpose.ArithmeticSource));
            var selector = Assert.Single(operand.Subscripts);
            Assert.Equal("1 + ".Length + alias.Length, selector.Key);
            Assert.Equal(ShellValue.FromText(expected), selector.Value.Expansion.Value);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("7alias")]
    public async Task PreparingASelectorWithoutAnIdentifierKeepsArithmeticSpelling(string prefix)
    {
        var evaluation = new Eval(Parser.Parse(":"));
        var variables = Variables.CreateEmpty();
        if (prefix.Length != 0)
            Assert.True(variables.TryDeclareResolvedArray(prefix, ArrayKind.Associative, ScalarArrayPromotion.DiscardValue));
        var scope = new ScopedEvaluation(evaluation, variables, default);
        using var command = evaluation.Memory.BeginCommand(scope);

        var operand = Assert.IsType<ArithmeticOperand>(await WordExpansion.PrepareArithmeticAsync(
            ShellSource.FromText(prefix + "['key']"), scope, ExpansionPurpose.ArithmeticSource));

        Assert.Equal(ShellValue.FromText("'key'"), Assert.Single(operand.Subscripts).Value.Expansion.Value);
    }

    // Bash 5.2.21: unquoted source arithmetic retains ANSI-C quotes, including nested indices/bounds.
    [Theory]
    [InlineData("let x=$'2'; printf '%s/%s' \"$?\" \"$x\"", "0/2", "", 0)]
    [InlineData("a=(zero one); printf '%s' \"${a[$'1']}\"", "one", "", 0)]
    [InlineData("v=abc; printf '%s' \"${v:$'1'}\"", "bc", "", 0)]
    [InlineData("v=abc; printf '%s' \"${v:0:$'1'}\"", "a", "", 0)]
    [InlineData("a=(1 2); ((x=\"${a[$'1']}\")); printf '%s/%s' \"$?\" \"$x\"", "0/2", "", 0)]
    [InlineData("v=12; ((x=\"${v:$'1'}\")); printf '%s/%s' \"$?\" \"$x\"", "0/2", "", 0)]
    [InlineData("v=12; ((x=\"${v:0:$'1'}\")); printf '%s/%s' \"$?\" \"$x\"", "0/1", "", 0)]
    [InlineData("declare -A a; a[1]=2; ((x=${a[$'1']})); printf '%s/%s' \"$?\" \"$x\"", "0/2", "", 0)]
    [InlineData("((x=\"${missing:=$'2'}\")); printf '%s/%s/%s' \"$?\" \"$x\" \"$missing\"", "0/2/2", "", 0)]
    [InlineData("false && ((x=$'$(printf bad >&2; printf 2)')); printf after", "after", "", 0)]
    public async Task Evaluation_AnsiQuotesRetainOperandContextAndLaziness(
        string script, string expectedOutput, string expectedError, int expectedStatus)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
    }

    // Git Bash 5.2.37, isolated script files; remove only recorded path/line diagnostic prefixes.
    [Theory]
    [InlineData("((i=\"2\")); printf 's=%s i=%s\\n' \"$?\" \"$i\"\n\n", "s=0 i=2\n", "", 0)]
    [InlineData("x=3; ((i=$x+1)); printf 's=%s i=%s x=%s\\n' \"$?\" \"$i\" \"$x\"\n\n", "s=0 i=4 x=3\n", "", 0)]
    [InlineData("unset x; ((i=${x:=2}+1)); printf 's=%s i=%s x=%s\\n' \"$?\" \"$i\" \"$x\"\n\n", "s=0 i=3 x=2\n", "", 0)]
    [InlineData("i=0; ((j=$((i+=2))+i)); printf 's=%s i=%s j=%s\\n' \"$?\" \"$i\" \"$j\"\n\n", "s=0 i=2 j=4\n", "", 0)]
    [InlineData("a=(4 5); ((total=\"$(printf p >&2; printf 2)\"+a[$(printf i >&2; printf 1)]+\"$(printf q >&2; printf 3)\"+a[$(printf j >&2; printf 0)]+\"$(printf r >&2; printf 1)\")); printf '%s' \"$total\"", "15", "piqjr", 0)]
    [InlineData("i=0; ((0 && $(printf 'effect\\n' >&2; printf 2))); printf 's=%s i=%s\\n' \"$?\" \"$i\"\n\n", "s=1 i=0\n", "effect\n", 0)]
    [InlineData("false && ((i=$(printf 'bad\\n' >&2; printf 2))); printf 's=%s i=%s\\n' \"$?\" \"${i-unset}\"\n\n", "s=1 i=unset\n", "", 0)]
    [InlineData("((0)); printf 's=%s\\n' \"$?\"\n\n", "s=1\n", "", 0)]
    [InlineData("unset missing; ((i=${missing:?stop})); printf continued\n\n", "", "line 1: missing: stop\n", 1)]
    [InlineData("x=9; f(){ local x=2; ((x=$x+1)); printf 'inner=%s\\n' \"$x\"; }; f; printf 'outer=%s\\n' \"$x\"\n\n", "inner=3\nouter=9\n", "", 0)]
    [InlineData("x=1; ( ((x=$x+1)); printf 'inner=%s\\n' \"$x\" ); printf 'outer=%s\\n' \"$x\"\n\n", "inner=2\nouter=1\n", "", 0)]
    [InlineData("unset x; (($x)); printf 's=%s\\n' \"$?\"\n\n", "s=1\n", "", 0)]
    [InlineData("for ((i=\"0\";i<\"2\";i+=\"1\")); do printf '<%s>\\n' \"$i\"; done; printf 's=%s i=%s\\n' \"$?\" \"$i\"\n\n", "<0>\n<1>\ns=0 i=2\n", "", 0)]
    [InlineData("for ((i=$(printf 'init\\n' >&2; printf 0);i<$(printf 'condition\\n' >&2; printf 2);i+=$(printf 'update\\n' >&2; printf 1))); do printf '<%s>\\n' \"$i\"; done; printf 's=%s i=%s\\n' \"$?\" \"$i\"\n\n", "<0>\n<1>\ns=0 i=2\n", "init\ncondition\nupdate\ncondition\nupdate\ncondition\n", 0)]
    [InlineData("for ((i=0;i<2;i+=$(printf 'update\\n' >&2; printf 1))); do continue; done; printf 's=%s i=%s\\n' \"$?\" \"$i\"\n\n", "s=0 i=2\n", "update\nupdate\n", 0)]
    [InlineData("for ((i=$(printf 'init\\n' >&2; printf 0);1;i+=$(printf 'bad\\n' >&2; printf 1))); do break; done; printf 's=%s i=%s\\n' \"$?\" \"$i\"\n\n", "s=0 i=0\n", "init\n", 0)]
    [InlineData("i=0; for ((;;i++)); do ((i==2)) && break; done; printf 's=%s i=%s\\n' \"$?\" \"$i\"\n\n", "s=0 i=2\n", "", 0)]
    [InlineData("unset missing; for ((i=0;i<${missing:?stop};i++)); do printf bad; done; printf continued\n\n", "", "line 1: missing: stop\n", 1)]
    [InlineData("unset missing; for ((i=0;i<1;i+=${missing:?stop})); do printf body; done; printf continued\n\n", "body", "line 1: missing: stop\n", 1)]
    [InlineData("false && for ((i=${missing:?stop};i<1;i++)); do printf bad; done; printf 's=%s\\n' \"$?\"\n\n", "s=1\n", "", 0)]
    [InlineData("x=2; let \"i=$x\"; printf 's=%s i=%s\\n' \"$?\" \"$i\"\n\n", "s=0 i=2\n", "", 0)]
    [InlineData("let \"i=$(printf 'effect\\n' >&2; printf 2)\"; printf 's=%s i=%s\\n' \"$?\" \"$i\"\n\n", "s=0 i=2\n", "effect\n", 0)]
    [InlineData("x=9; f(){ local x=2; let \"x=$x+1\"; printf 'inner=%s\\n' \"$x\"; }; f; printf 'outer=%s\\n' \"$x\"\n\n", "inner=3\nouter=9\n", "", 0)]
    [InlineData("i=0; readonly j=1; ((i=$((i+=1))+1,j=3)); printf 's=%s i=%s j=%s\\n' \"$?\" \"$i\" \"$j\"\n\n", "s=1 i=2 j=1\n", "line 1: j: readonly variable\n", 0)]
    [InlineData("((x=${missing:-1)); printf after\n\n", "", "bad substitution: no closing `}' in x=${missing:-1\n", 1)]
    [InlineData("false && ((x=${missing:-1)); printf after\n\n", "after", "", 0)]
    public async Task Evaluation_ArithmeticOperandsPreserveScopeAndTiming(
        string script, string expectedOutput, string expectedError, int expectedStatus)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
    }

    [Theory]
    [BothExecutionModes("-A", "let 'values[$((i++))]+=7'", "0:2:unset:10/17/30")]
    [BothExecutionModes("-A", "let 'values[$((i++))]+=(i=2)'", "0:3:unset:10/20/12")]
    [BothExecutionModes("-A", "let 'result=values[$((i++))]++'", "0:2:10:10/11/30")]
    [BothExecutionModes("-A", "let 'values[$((i++))]=7'", "0:1:unset:7/20/30")]
    [BothExecutionModes("-A", "let \"values[$((i++))]+=7\"", "0:1:unset:17/20/30")]
    [BothExecutionModes("-A", "(( values[$((i++))]+=7 ))", "0:1:unset:17/20/30")]
    [BothExecutionModes("-a", "let 'values[$((i++))]+=7'", "0:1:unset:17/20/30")]
    [BothExecutionModes("-A", "operand='values[$((i++))]+=7'; (( operand ))", "0:2:unset:10/17/30")]
    public async Task LetReselectsAnAssociativeElementForItsWrite(bool prepared, string arrayKind, string command, string expected)
    {
        var source = $$"""
            declare {{arrayKind}} values=([0]=10 [1]=20 [2]=30)
            i=0
            {{command}}
            printf '%s:%s:%s:%s/%s/%s' "$?" "$i" "${result-unset}" "${values[0]}" "${values[1]}" "${values[2]}"
            """;

        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };

        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("let 'values[$((i++))]+=7'", "0:10:27")]
    [InlineData("declare -n ref='values[$((i++))]'; let 'ref+=7'", "1:27:20")]
    [InlineData("key='x[y'; values[$key]=20; let \"values[$key]+=7\"", "0:10:27")]
    public async Task AssocExpandOnceSelectsTheReachedArithmeticKey(string command, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync($$"""
            shopt -s assoc_expand_once
            declare -A values=([0]=10)
            key='$((i++))'
            values[$key]=20
            i=0
            {{command}}
            printf '%s:%s:%s' "$i" "${values[0]}" "${values[$key]}"
            """);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [BothExecutionModes("printf '<%s>\\n' \"$(( $(case x in (x) printf inner >>events; printf unit;; esac) + 1 ))\"", "picked", "innerouter")]
    [BothExecutionModes("printf '<%s>\\n' \"$(( $(case x in x) printf \"inner\" >>events; printf \"unit\";; esac) + 1 ))\"", "picked", "innerouter")]
    [BothExecutionModes("printf '<%s>\\n' \"${missing:-$(( $(case x in x) printf inner >>events; printf unit;; esac) + 1 ))}\"", "picked", "innerouter")]
    [BothExecutionModes("cat <<EOF\n<$(( $(case x in x) printf inner >>events; printf unit;; esac) + 1 ))>\nEOF", "picked", "innerouter")]
    [BothExecutionModes("cat <<EOF\n<$(( $(case x in (x) printf inner >>events; printf unit;; esac) + 1 ))>\nEOF", "4", "inner")]
    [BothExecutionModes("cat <<EOF\n<${missing:-$(( $(case x in (x) printf inner >>events; printf unit;; esac) + 1 ))}>\nEOF", "4", "inner")]
    [BothExecutionModes("printf '<%s>\\n' \"$[ $(case x in x) printf inner >>events; printf unit;; esac) + 1 ]\"", "4", "inner")]
    [BothExecutionModes("printf '<%s>\\n' \"$(( $(printf %s \"$(case x in x) printf inner >>events; printf unit;; esac)\") + 1 ))\"", "4", "inner")]
    public async Task NestedCaseParenthesesUseTheReachedOperandSpelling(bool prepared, string command, string value, string effects)
    {
        var source = "unit=3\nunit() { printf outer >>events; printf picked; }\n" + command + "\n";
        var governor = new MemoryGovernor(TestMemoryBudget.EvaluationBytes);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };

        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"<{value}>\n", host.StandardOutput.TextContent);
        ByteCaptureAssert.Empty(host.StandardError.Content);
        Assert.Equal(effects, host.ReadFile("/events"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [InlineData("printf '<%s>\\n' \"$(( $(case x in (x) printf 3;; esac) + 1 ))\"\n", 5)]
    [InlineData("cat <<EOF\n<$(( $(case x in x) printf 3;; esac) + 1 ))>\nEOF\n", 1)]
    public async Task NestedCaseCommandLookupReportsReachedReaderLine(string source, int line)
    {
        await using var host = new TestHost();
        host.AddFile("/unit", source);

        var result = await host.RunAsync("bash ./unit", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<>\n", host.StandardOutput.TextContent);
        Assert.Equal($"./unit: line {line}: 3: command not found\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ArithmeticOperandRetainsEarlierSelectorEffectsWhenExpansionStops()
    {
        await using var host = new TestHost();
        var result = await host.RunAsync(
            "a=(4 5); unset missing; ((out=a[$(printf reached >effect; printf 1)]+${missing:?stop}+a[$(printf skipped >unreached; printf 0)]))",
            CancellationToken.None);

        Assert.Equal(1, result.ExitCode);
        ByteCaptureAssert.Empty(host.StandardOutput.Content);
        Assert.Equal("line 1: missing: stop\n", host.StandardError.TextContent);
        Assert.Equal("reached", host.ReadFile("/effect"));
        Assert.False(host.FileExists("/unreached"));
        Assert.Equal(0, host.OpenFileCount);
    }

    // Preserve effects and continuation without freezing incomplete arithmetic diagnostic wording.
    [Theory]
    [InlineData("i=0; ((i=2, j=1/0)); printf 's=%s i=%s j=%s\\n' \"$?\" \"$i\" \"${j-unset}\"\n\n", "s=1 i=2 j=unset\n", 0, "i=2, j=1/0", "")]
    [InlineData("i=0; for ((;i<1;i=2,j=1/0)); do printf body; done; printf 's=%s i=%s\\n' \"$?\" \"$i\"\n\n", "bodys=1 i=2\n", 0, "i=2,j=1/0", "")]
    [InlineData("x='$y'; y=2; let \"i=$x\"; printf 's=%s i=%s\\n' \"$?\" \"${i-unset}\"\n\n", "s=1 i=unset\n", 0, "i=$y", "")]
    [InlineData("i=0; let 'j=1/0' \"k=$((i+=1))\"; printf 's=%s i=%s k=%s\\n' \"$?\" \"$i\" \"${k-unset}\"\n\n", "s=1 i=1 k=unset\n", 0, "j=1/0", "")]
    [InlineData("((x=$'2')); printf '%s/%s' \"$?\" \"${x-unset}\"", "1/unset", 0, "x='2'", "")]
    [InlineData("((x=$'\\062')); printf '%s/%s' \"$?\" \"${x-unset}\"", "1/unset", 0, "x='2'", "")]
    [InlineData("((x=$'')); printf '%s/%s' \"$?\" \"${x-unset}\"", "1/unset", 0, "x=''", "")]
    [InlineData("((x=${missing:=$'2'})); printf '%s/%s/%s' \"$?\" \"${x-unset}\" \"$missing\"", "1/unset/'2'", 0, "x='2'", "")]
    [InlineData("((x=$'$(printf effect >&2; printf 2)')); printf '%s/%s' \"$?\" \"${x-unset}\"", "1/unset", 0, "x='2'", "effect")]
    [InlineData("((x=$'\"2\"')); printf '%s/%s' \"$?\" \"${x-unset}\"", "1/unset", 0, "x='2'", "")]
    [InlineData("((x=$'\"')); printf '%s/%s' \"$?\" \"${x-unset}\"", "1/unset", 0, "x=''", "")]
    [InlineData("((x=$'\\x22')); printf '%s/%s' \"$?\" \"${x-unset}\"", "1/unset", 0, "x=''", "")]
    [InlineData("((x=$'\"$(printf effect >&2; printf 2)')); printf '%s/%s' \"$?\" \"${x-unset}\"", "1/unset", 0, "x='2'", "effect")]
    [InlineData("for ((i=$'\"';i<1;i++)); do printf bad; done; printf '/%s' \"$?\"", "/1", 0, "i=''", "")]
    [InlineData("printf '%s' \"$(( $'\"' ))\"; printf after", "", 1, "'' ", "")]
    [InlineData("a=(1 2); ((x=${a[$'1']})); printf after", "", 1, "'1'", "")]
    [InlineData("a=(1 2); printf '%s' \"$(( ${a[$'1']} ))\"; printf after", "", 1, "'1'", "")]
    [InlineData("v=12; ((x=${v:$'1'})); printf after", "", 1, "'1'", "")]
    [InlineData("v=12; printf '%s' \"$(( ${v:$'1'} ))\"; printf after", "", 1, "'1'", "")]
    [InlineData("v=12; ((x=${v:0:$'1'})); printf after", "", 1, "'1'", "")]
    [InlineData("a=(1 2); ((x=${a[$'$(printf effect >&2; printf 1)']})); printf after", "", 1, "'1'", "effect")]
    [InlineData("((x=$'\\0472\\047')); printf '%s/%s' \"$?\" \"${x-unset}\"", "1/unset", 0, "x=''\\''2'\\'''", "")]
    [InlineData("((x=$'\\x24\\x272\\x27')); printf '%s/%s' \"$?\" \"${x-unset}\"", "1/unset", 0, "x='$'\\''2'\\'''", "")]
    [InlineData("printf '%s' \"$(( $'2' ))\"; printf after", "", 1, "'2' ", "")]
    [InlineData("for ((i=$'0';i<1;i++)); do printf bad; done; printf '/%s' \"$?\"", "/1", 0, "i='0'", "")]
    [InlineData("for ((i=0;$'1';i++)); do printf bad; break; done; printf '/%s' \"$?\"", "/1", 0, "'1'", "")]
    [InlineData("for ((i=0;i<1;i=$'1')); do printf body; done; printf '/%s' \"$?\"", "body/1", 0, "i='1'", "")]
    public async Task Evaluation_ArithmeticFailuresRetainCompletedEffects(
        string script, string expectedOutput, int expectedStatus, string expandedExpression, string effectPrefix)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Equal(expectedOutput, result.StdOut);
        Assert.StartsWith(effectPrefix, result.StdErr);
        Assert.Contains(expandedExpression + ":", result.StdErr);
    }

    [Theory]
    [InlineData("((x=$(printf 'effect\\n' >&2; printf 2)+${missing:-1)); printf after\n\n", "effect\n")]
    [InlineData("((x=${missing:-1+$(printf 'effect\\n' >&2; printf 2))); printf after\n\n", "")]
    [InlineData("((x=\\2+${missing:-1)); printf after\n\n", "")]
    [InlineData("((x=$(printf 'effect\\n' >&2; printf 2)+${bad!})); printf after\n\n", "effect\n")]
    public async Task Evaluation_MalformedOperandsStopAfterEarlierEffects(string script, string effectPrefix)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.StartsWith(effectPrefix, result.StdErr);
        Assert.Contains("bad substitution", result.StdErr);
    }

    [Fact]
    public void ArithmeticForSplitsHeaderWithoutSplittingNestedCommands()
    {
        const string Init = "i=$(printf 'init'; printf 0)";
        const string Condition = "i<$(printf 'condition'; printf 2)";
        const string Update = "i+=$(printf 'update'; printf 1)";
        var script = Parser.Parse($"for (({Init};{Condition};{Update})); do :; done");
        var loop = Assert.IsType<ArithmeticForCommand>(Assert.Single(script.Commands));

        var (init, condition, update) = loop.GetClauseSpellings();

        Assert.Equal(Init, init.ToUtf8String());
        Assert.Equal(Condition, condition.ToUtf8String());
        Assert.Equal(Update, update.ToUtf8String());
    }
}
