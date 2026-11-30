using Lokad.Bash.Evaluation;
using Lokad.Bash.Files;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

public sealed class ParameterOperatorTests
{
    [Theory]
    [BothExecutionModes("(exit 7) | (exit 4)\n{ cat; } <<DOC; printf same\n${name\nDOC\nprintf '<%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"",
        0, "<1:1>", "line 4: ${name\n: bad substitution\n", null, null)]
    [BothExecutionModes("cat <<DOC; printf '<%s>' \"$?\"\n${x.y}\nDOC\nprintf next",
        0, "<1>next", "line 1: ${x.y}\n: bad substitution\n", null, null)]
    [BothExecutionModes("{ cat; } <<DOC; printf skipped\nlead ${items[1]:-value\nDOC\nprintf '<%s>' \"$?\"",
        0, "<1>", "line 3: bad substitution: no closing `}' in lead ${items[1]:-value\n\n", null, null)]
    [BothExecutionModes("s=prefix\n{ cat; } <<DOC; printf skipped\nfirst\r\n$s ${name\r\nDOC\nprintf '<%s>' \"$?\"",
        0, "<1>", "line 5: first\r\n$s ${name\r\n: bad substitution\n", null, null)]
    [BothExecutionModes("set -e; trap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\" >&2' EXIT\n"
        + "{ cat; } 2>errors <<DOC || printf skipped\n${name\nDOC\nprintf next",
        1, "", "", "line 4: ${name\n: bad substitution\n<exit:1:1>", null)]
    [BothExecutionModes("set -e; trap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\" >&2' EXIT\n"
        + "[[ x ]] 2>errors <<DOC || printf skipped\n${name:?message \"$(printf nested)\"}\nDOC\nprintf next",
        1, "", "", "line 2: name: message nested\n<exit:1:1>", null)]
    [BothExecutionModes("source ./fixture; printf caller",
        1, "", "./fixture: line 4: name: message\n", null,
        "# preface\n{ cat; } <<DOC; printf skipped\n${name:?message}\nDOC\nprintf loaded\n")]
    [BothExecutionModes("v=$(\nprintf inside\n{ cat; } <<DOC; printf skipped\n${name\nDOC\nprintf more\n);"
        + " printf '<%s:%s>' \"$?\" \"$v\"",
        0, "<1:inside>", "line 10: ${name\n: bad substitution\n", null, null)]
    [BothExecutionModes("unset value\nprintf '<%s:%s>' \"${value@}\" \"${value@ZZ}\"; printf after",
        0, "<:>after", "", null, null)]
    [BothExecutionModes("value=([0]=zero); i=1\n{ cat; } <<DOC; printf same\n${value[i++]@Z}\nDOC\nprintf '<%s>' \"$i\"",
        0, "\nsame<2>", "", null, null)]
    [BothExecutionModes("value=\ntrap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\"' EXIT\n(exit 7) | (exit 4)\n"
        + "printf '%s' \"${value@Z}\"; printf skipped\nprintf next",
        1, "<exit:1:1>", "line 4: ${value@Z}: bad substitution\n", null, null)]
    [BothExecutionModes("value=set\nprintf '%s' \"lead${value@Z}tail\"",
        1, "", "line 2: lead${value@Z}tail: bad substitution\n", null, null)]
    [BothExecutionModes("value=set\nprintf '%s' \"lead\"${value@Z}tail",
        1, "", "line 2: \"lead\"${value@Z}tail: bad substitution\n", null, null)]
    [BothExecutionModes("value=set\nprintf '%s' \"${value@$(printf touched >&2; printf Z)}\"",
        1, "", "line 2: ${value@$(printf touched 1>&2; printf Z)}: bad substitution\n", null, null)]
    [BothExecutionModes("value=set\ntrap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\" >&2' EXIT\n"
        + "printf '%s' \"${value@Z}\" | cat\nprintf '<next:%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"",
        0, "<next:1:1 0>", "line 3: ${value@Z}: bad substitution\n<exit:1:1><exit:0:0>", null, null)]
    [BothExecutionModes("value=set\nset -e\ntrap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\" >&2' EXIT\n"
        + "name=ok 2>errors <<DOC\n${value@Z}\nDOC\nprintf next",
        1, "", "", "line 4: ${value@Z}\n: bad substitution\n<exit:1:1>", null)]
    [BothExecutionModes("value=outer\nset -e\ntrap 'printf \"<exit:%s:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\" \"$value\" >&2' EXIT\n"
        + "f() {\nlocal value=inner\nprintf '%s' \"${value@Z}\"\n}\nf 2>errors\nprintf next",
        1, "", "", "line 6: ${value@Z}: bad substitution\n<exit:1:1:inner>", null)]
    [BothExecutionModes("set -e\ntrap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\" >&2' EXIT\n"
        + ": 2>errors <<DOC\n${value:?stop}\nDOC\nprintf next",
        1, "", "", "line 3: value: stop\n<exit:1:1>", null)]
    [BothExecutionModes(":\nprintf '<%s>' \"${a[-3]}\" \\\n2>errors\nprintf '<after:%s>' \"$?\"",
        0, "<><after:0>", "line 2: a: bad array subscript\n", "", null)]
    [BothExecutionModes("set -e\ntrap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\"' EXIT\n"
        + "(exit 7) && :\n! printf '<%s>' \"${a[-3]}\"\nprintf skipped",
        7, "<exit:7:7>", "line 4: a: bad array subscript\n", null, null)]
    [BothExecutionModes("set -e\nsource ./fixture || printf failed\nprintf after",
        0, "<read:>after", "./fixture: line 1: a: bad array subscript\n", null, "printf '<read:%s>' \"${a[-3]}\" | cat")]
    [BothExecutionModes("set -e\ntrap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\"' EXIT\n"
        + "printf '<%s>' \"${a[-3]}\" | cat\nprintf skipped",
        1, "<exit:1:0><exit:1:1 0>", "line 3: a: bad array subscript\n", null, null)]
    [BothExecutionModes("set -e\ntrap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\" >&2' EXIT\n"
        + "{ printf inside; } 2>errors <<DOC\n${a[-3]}\nDOC\nprintf skipped",
        1, "", "", "line 5: a: bad array subscript\n<exit:1:0>", null)]
    [BothExecutionModes("declare -A a=([one]=value); key=\nprintf '<%s>' \"${#a[$key]}\"\nprintf after",
        0, "after", "line 2: $key]: bad array subscript\n", null, null)]
    [BothExecutionModes("value=outer\nset -e\ntrap 'printf \"<exit:%s:%s>\" \"$?\" \"$value\" >&2' EXIT\n"
        + "f(){ local value=inner; printf '<%s>' \"${a[-3]}\"; }\nf 2>errors",
        1, "", "", "line 4: a: bad array subscript\n<exit:1:inner>", null)]
    [BothExecutionModes("source ./fixture 2>errors\nprintf '<caller:%s>' \"$?\"",
        0, "before<next:1><caller:0>", "", "./fixture: line 4: ${value!@Z}: bad substitution\n",
        "value=set\nprintf before\nprintf \\\n  \"${value!@Z}\"\nprintf '<next:%s>' \"$?\"\n")]
    [BothExecutionModes("source ./fixture 2>errors\nprintf '<caller:%s>' \"$?\"",
        0, "before<next:1><caller:0>", "", "./fixture: line 3: ref: invalid indirect expansion\n",
        "unset ref\nprintf before\nprintf '<%s>' \"${!ref@Z}\" \\\n  later\nprintf '<next:%s>' \"$?\"\n")]
    [BothExecutionModes("unset ref\nprintf before\ncat <<DOC\n${!ref@Z}\nDOC\nprintf '<next:%s>' \"$?\"\n",
        0, "before<next:1>", "line 3: ref: invalid indirect expansion\n", null, null)]
    [BothExecutionModes("set --\n(exit 7) | (exit 4)\n"
        + "prefix=\"${1:=$(printf skipped >&2; printf value)}\" :; printf skipped\nprintf '<%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"",
        0, "<1:1>", "line 3: $1: cannot assign in this way\n", null, null)]
    [BothExecutionModes("set --\nset -e\ntrap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\" >&2' EXIT\n"
        + ": \"${1=$(printf skipped >&2; printf value)}\" || printf skipped\nprintf after",
        1, "", "line 4: $1: cannot assign in this way\n<exit:1:1>", null, null)]
    [BothExecutionModes("source ./fixture 2>errors; printf skipped",
        1, "before", "", "message:./fixture: line 3: name: required\n",
        "unset name\nprintf before\n: \"${name:?$(printf message: >&2; printf required)}\"\nprintf skipped\n")]
    [BothExecutionModes("unset name\ntrap 'printf \"<exit:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\" >&2' EXIT\n"
        + "(exit 7) | (exit 4)\n: \"${name:?$(printf message: >&2; printf required)}\"\nprintf skipped",
        1, "", "message:line 4: name: required\n<exit:1:1>", null, null)]
    public async Task ParameterDiagnosticsFollowSelectionAndTheReachedReader(
        bool prepared, string source, int status, string output, string diagnostic, string? redirectedDiagnostic, string? sourcedInput)
    {
        var governor = new MemoryGovernor(1024 * 1024);
        using var owner = governor.CreateScope();
        await using var host = new TestHost { MemoryBudget = owner };
        if (sourcedInput != null)
            host.AddFile("/fixture", sourcedInput);
        var result = prepared
            ? await new Engine().RunAsync(new Eval(Parser.Parse(source)), host, owner, CancellationToken.None)
            : await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(diagnostic, host.StandardError.TextContent);
        if (redirectedDiagnostic != null)
            Assert.Equal(redirectedDiagnostic, host.ReadFile("/errors"));
        Assert.Equal(0, host.OpenFileCount);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }

    [Theory]
    [BothExecutionModes("a=(); i=0; saved=prior\nsaved=${a[@]:=$((++i))}; printf skipped\nprintf '[%s:%s:%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\" \"$saved\"",
        0, "[2:2:1:prior]", "line 2: a[@]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0; saved=prior\nsaved=\"${a[@]:=$((++i))}\" true; printf skipped\nprintf '[%s:%s:%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\" \"$saved\"",
        0, "[2:2:1:prior]", "line 2: a[@]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0\nf() { local PIPESTATUS=(8 9); printf '%s' \"${a[*]:=$((++i))}\"; }; f; printf skipped\nprintf '[%s:%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\"",
        0, "[2:0:1]", "line 2: a[*]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0\nf() { local -; set +e; printf '%s' \"${a[@]:=$((++i))}\"; }; set -e\neval 'f; printf skipped\nprintf \"[%s:%s:%s]\" \"$?\" \"${PIPESTATUS[*]}\" \"$i\"'",
        0, "[1:1:1]", "line 2: a[@]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0\nset -e\nsource ./fixture || printf alternative\nprintf '[%s:%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\"",
        0, "[1:1:1][0:0:1]", "./fixture: line 1: a[@]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0\nprintf '%s' \"${a[@]:=$((++i))}\" | cat\nprintf '[%s:%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\"",
        0, "[2:2 0:0]", "line 2: a[@]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0\neval 'printf \"%s\" \"${a[@]:=$((++i))}\" | cat\nprintf \"[%s:%s:%s]\" \"$?\" \"${PIPESTATUS[*]}\" \"$i\"\n{ printf \"%s\" \"${a[@]:=$((++i))}\"; } | cat\nprintf \"[%s:%s:%s]\" \"$?\" \"${PIPESTATUS[*]}\" \"$i\"'",
        0, "[1:1 0:0][2:2 0:0]", "line 5: a[@]: bad array subscript\nline 7: a[@]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0\nsaved=$(printf prior; printf '%s' \"${a[@]:=$((++i))}\"\nprintf skipped)\nprintf '[%s:%s:%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\" \"$saved\"",
        0, "[1:1:0:prior]", "line 3: a[@]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0\ntrap 'printf \"[%s:%s:%s]\" \"$?\" \"${PIPESTATUS[*]}\" \"$i\"' EXIT\nset -e\n! printf '%s' \"${a[@]:=$((++i))}\"\nprintf skipped",
        1, "[1:0:1]", "line 4: a[@]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0\ntrap 'printf \"[%s:%s:%s]\" \"$?\" \"${PIPESTATUS[*]}\" \"$i\"' EXIT\nset -e\n(exit 7) && :\nprintf '%s' \"${a[@]:=$((++i))}\"",
        7, "[7:7:1]", "line 5: a[@]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0\ntrap 'printf \"%s\" \"${a[@]:=$((++i))}\" | cat\nprintf \"[%s:%s:%s]\" \"$?\" \"${PIPESTATUS[*]}\" \"$i\"' EXIT\nexit 7",
        7, "[7:7 0:0]", "line 1: a[@]: bad array subscript\n")]
    public async Task RejectedIndexedAggregateDefaultUsesTheReachedReadersStatus(bool prepared, string script, int status, string output, string error)
    {
        await using var host = new TestHost();
        host.AddFile("/fixture", "printf '%s' \"${a[@]:=$((++i))}\"; printf skipped\nprintf '[%s:%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\"\n");
        var actual = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(status, actual);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("readonly v=\"\"; i=0\nsaved=prior\nsaved=${v:=$((++i))}; printf skipped\nprintf \"[%s:%s:%s]\" \"$?\" \"${PIPESTATUS[*]}\" \"$i\"; printf \"|%s\" \"$saved\"",
        "[2:2:1]|prior", "line 3: v: readonly variable\n")]
    [BothExecutionModes("a=(); i=0\nprintf \"%s\" \"${a[-2]:=$((++i))}\"; printf skipped\nprintf \"[%s:%s:%s]\" \"$?\" \"${PIPESTATUS[*]}\" \"$i\"",
        "[2:2:1]", "line 2: a: bad array subscript\nline 2: a[-2]: bad array subscript\n")]
    [BothExecutionModes("declare -A a=(); key=\"\"; i=0\nprintf \"%s\" \"${a[$key]:=$((++i))}\"; printf skipped\nprintf \"[%s:%s:%s]\" \"$?\" \"${PIPESTATUS[*]}\" \"$i\"",
        "[2:2:1]", "line 2: a: bad array subscript\nline 2: a[$key]: bad array subscript\n")]
    [BothExecutionModes("a=(); i=0\nprintf \"<%s>\" \"${a[-2]:=$((++i, a[2]=8, i))}\"\nprintf \"|%s\" \"${a[1]}\"; printf \"[%s:%s:%s]\" \"$?\" \"${PIPESTATUS[*]}\" \"$i\"",
        "<1>|1[0:0:1]", "line 2: a: bad array subscript\n")]
    [BothExecutionModes("readonly v=; i=0; declare -n r=v\n: \"${r:=$((++i))}\"; printf skipped\nprintf '[%s:%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\"",
        "[2:2:1]", "line 2: v: readonly variable\n")]
    [BothExecutionModes("a=(keep ''); readonly a; declare -n r=a; i=0\n: \"${r[1]:=$((++i))}\"; printf skipped\nprintf '[%s:%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\"",
        "[2:2:1]", "line 2: r: readonly variable\n")]
    public async Task DefaultAssignmentSelectsTheWriteTargetAfterItsRightHandSide(bool prepared, string script, string output, string error)
    {
        await using var host = new TestHost();
        var result = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, result);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false, "+")]
    [InlineData(false, ":+")]
    [InlineData(true, ":+")]
    public async Task SelectedAggregateAlternateUsesConstantWorkspace(bool associative, string operation)
    {
        Assert.Equal(await MeasureAsync(1), await MeasureAsync(1024));

        async Task<long> MeasureAsync(int count)
        {
            var entries = Enumerable.Range(0, count).Select(index => associative ? $"[key{index}]=value" : "value");
            var setup = associative ? "declare -A a=(" : "a=(";
            var script = setup + string.Join(' ', entries) + "); printf begin; printf '%s' \"${a[@]" + operation + "selected}\"";
            var evaluation = new Eval(Parser.Parse(script));
            var governor = new MemoryGovernor(4 * 1024 * 1024);
            using var owner = governor.CreateScope();
            evaluation.Memory.Budget = owner;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var marker = Assert.IsType<WriteOperation>(await evaluation.GetNextStep(deadline.Token));
            Assert.Equal("begin", ShellValue.FromBytes(marker.Content).ToUtf8String());
            var before = evaluation.Memory.Workspace.Bytes;
            marker.SetResult(DescriptorWriteResult.Open);

            var output = Assert.IsType<WriteOperation>(await evaluation.GetNextStep(deadline.Token));
            Assert.Equal("selected", ShellValue.FromBytes(output.Content).ToUtf8String());
            var additional = evaluation.Memory.Workspace.Bytes - before;
            output.SetResult(DescriptorWriteResult.Open);

            Assert.Null(await evaluation.GetNextStep(deadline.Token));
            await evaluation.Completion;
            Assert.Equal(0, evaluation.LastExitCode);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return additional;
        }
    }

    [Theory]
    [InlineData("a=('' ''); IFS=:; printf '<%s>' \"${a[*]:+selected}\"", "<selected>")]
    [InlineData("a=('' ''); IFS=; printf '<%s>' \"${a[*]:+selected}\"", "<>")]
    [InlineData("a=([3]=one [10]='' [90]=last); printf '<%s>' \"${a[@]:-$(printf skipped >&2)}\"", "<one><><last>")]
    [InlineData("a=(''); i=0; printf '<%s>' \"${a[@]:-$((i++, a[0]=4, i))}\"; printf '|%s:%s' \"$i\" \"${a[0]}\"", "<1>|1:4")]
    public async Task ConditionalAggregateOperatorsRetainFieldShapeAndSelectedOperandEffects(string script, string output)
    {
        var result = await EvaluationTestHelper.RunAsync(script);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [BothExecutionModes("printf '%s' \"${a[]}\"", "line 3: ${a[]}: bad substitution\n")]
    [BothExecutionModes("printf '%s' \"${a[1}\"", "line 3: bad substitution: no closing `}' in \"${a[1}\"\n")]
    [BothExecutionModes("printf '%s' ${a[1}", "line 3: ${a[1}: bad substitution\n")]
    [BothExecutionModes("printf '%s' \"${a.dot}\"", "line 3: ${a.dot}: bad substitution\n")]
    [BothExecutionModes("printf '%s' \"${saved:-${a[1}}\"", "line 3: bad substitution: no closing `}' in ${saved:-${a[1}}\n")]
    public async Task MalformedBracedParametersPublishStatusBeforeRecoveringTheNextUnit(bool prepared, string command, string error)
    {
        var script = "a=(old); saved=prior\n(exit 7) | true\n" + command
            + "; printf skipped\nprintf '[%s:%s]' \"$?\" \"${PIPESTATUS[*]}\"";

        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("[1:1]", host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task IncompleteQuotedSubscriptStopsItsWordAfterEarlierArguments()
    {
        const string script = "printf '%s' \"$(printf earlier >&2)\" \"$(printf skipped >&2)${a[1}\"\nprintf '%s' \"$?\"";
        await using var host = new TestHost();
        var result = await host.RunAsync(script, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("1", host.StandardOutput.TextContent);
        Assert.Equal("earlierline 1: bad substitution: no closing `}' in \"$(printf skipped 1>&2)${a[1}\"\n",
            host.StandardError.TextContent);
    }

    [Fact]
    public async Task MalformedDeclarationRetainsItsAssignmentSpellingInRedirectedSource()
    {
        await using var host = new TestHost();
        host.AddFile("/part", "printf before\ndeclare result+=\"${probe[0}\"\nprintf '<inner:%s>' \"$?\"\n");

        var result = await host.RunAsync(". ./part 2>diagnostics\nprintf '<outer:%s>' \"$?\"\n", CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("before<inner:1><outer:0>", host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal("./part: line 2: bad substitution: no closing `}' in result+=\"${probe[0}\"\n",
            host.ReadFile("/diagnostics"));
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("trap 'printf \"<exit:%s>\" \"$?\"' EXIT\n", "printf '%s' \"${probe[0}\"", "<capture:1:before<exit:1>>",
        "line 7: bad substitution: no closing `}' in \"${probe[0}\"\n")]
    [BothExecutionModes("", "printf '%s' \"$((1/0))\"", "<capture:1:before>",
        "line 5: 1/0: division by 0 (error token is \"0\")\n")]
    public async Task LegacyCaptureStopsAfterTheFailedExpansion(bool prepared, string setup, string command, string output, string diagnostic)
    {
        var script = "held=`" + setup + "printf before\n" + command
            + "\nprintf discarded\n`\nprintf '<capture:%s:%s>' \"$?\" \"$held\"\n";
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;
        Assert.Equal(0, status);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(diagnostic, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task MalformedSelectorInSourcedCaptureEndsTheChildReader()
    {
        await using var host = new TestHost();
        host.AddFile("/part", "printf before\nprintf '<%s>' \"${probe[0}\"\nprintf inner\n");

        var result = await host.RunAsync(
            "held=$(. ./part\nprintf '<reached:%s>' \"$?\"\n)\nprintf '<%s:%s>' \"$?\" \"$held\"\n",
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1:before>", host.StandardOutput.TextContent);
        Assert.Equal("./part: line 2: bad substitution: no closing `}' in \"${probe[0}\"\n", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("${a[i++}]", 1, "line 2: i++}: syntax error: invalid arithmetic operator (error token is \"}\")\n")]
    [BothExecutionModes("\"${a[i++}]\"", 0, "line 2: bad substitution: no closing `}' in \"${a[i++}]\"\n")]
    [BothExecutionModes("${a[i++}]suffix", 0, "line 2: ${a[i++}]suffix: bad substitution\n")]
    [BothExecutionModes("${saved:-${a[i++}]}", 0, "line 2: bad substitution: no closing `}' in ${saved:-${a[i++}]}\n")]
    public async Task LateSubscriptFailureKeepsOnlyTheReachedSelectorEffects(bool prepared, string word, int index, string error)
    {
        var script = "a=(one two); i=0; saved=prior\n"
            + "printf '%s' " + word + "; printf skipped\n"
            + "printf '[%s:%s:%s]' \"$?\" \"${PIPESTATUS[*]}\" \"$i\"";

        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal($"[1:1:{index}]", host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("printf '%s' ${m[x}]}", "known", "")]
    [BothExecutionModes("printf '%s' \"${missing:-${m[x}]}}\"", "known", "")]
    [BothExecutionModes("printf '%s' \"${saved:-${#m[x}]}}\"", "prior}", "")]
    [BothExecutionModes("cat <<EOF\n${m[x}]}\nEOF\n", "known\n", "")]
    [BothExecutionModes("printf '%s' ${m[$(printf selector >&2; printf x)}]", "",
        "selectorline 2: ${m[$(printf selector 1>&2; printf x)}]: bad substitution\n")]
    [BothExecutionModes("printf '%s' ${m[x}]:-$(printf skipped >&2)", "",
        "line 2: bad substitution: no closing `}' in ${m[x}]:-$(printf skipped 1>&2)\n")]
    public async Task LateAssociativeBracketPreservesBraceOwnershipAndReadOrder(bool prepared, string command, string output, string error)
    {
        var script = "declare -A m; m['x}']=known; saved=prior\n" + command + "\nprintf keep\n";
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(output + "keep", host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    private const string MarkedSelectorCapture = "$(printf reached >&2; printf ok)";

    [Theory]
    [BothExecutionModes("value=\"${map[}" + MarkedSelectorCapture + "tail]:-fallback}\"")]
    [BothExecutionModes("value=\"${map[}" + MarkedSelectorCapture + "\"\"tail]:-fallback}\"")]
    [BothExecutionModes("value=\"${outer:-${map[}" + MarkedSelectorCapture + "tail]:-fallback}}\"")]
    public async Task AClosedLateSelectorConsumesItsCaptureExactlyOnce(bool prepared, string assignment)
    {
        var source = "declare -A map\nmap['}oktail']=selected\n" + assignment
            + "\nprintf '<%s:%s>' \"$?\" \"$value\"\n";
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(source, host)).ExitCode
            : (await host.RunAsync(source, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<0:selected>", host.StandardOutput.TextContent);
        Assert.Equal("reached", host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Fact]
    public async Task ABracketInTheNextWordCannotCompleteAQuotedSelector()
    {
        const string source = "printf '%s' \"${map[}" + MarkedSelectorCapture
            + "\" 'tail]:-fallback}'\nprintf '<%s>' \"$?\"";
        await using var host = new TestHost();
        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1>", host.StandardOutput.TextContent);
        Assert.Equal("line 1: bad substitution: no closing `}' in \"${map[}$(printf reached 1>&2; printf ok)\"\n",
            host.StandardError.TextContent);
    }

    private const string RejectedSelectorBody = "$({ cat <<DATA\nbody\nDATA\n}; printf extra)";
    private const string RenderedSelectorBody = "$({ cat <<DATA\nbody\nDATA\n } printf extra)";
    private const string SelectorTokenDiagnostic = "command substitution: line 9: syntax error near unexpected token `printf'\n";

    [Theory]
    [BothExecutionModes("\"${map[}", "tail]:-fallback}\"", " } printf extra)tail")]
    [BothExecutionModes("\"${map[", "}tail]:-fallback}\"", " } printf extra)}tail")]
    public async Task ARejectedCaptureReportsThroughTheLateSelectorBoundary(bool prepared, string opening, string closing, string line)
    {
        var source = "value=initial\nvalue=" + opening + RejectedSelectorBody + closing
            + "\nprintf '<%s:%s>' \"$?\" \"$value\"\n";
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(source, host)).ExitCode
            : (await host.RunAsync(source, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<1:initial>", host.StandardOutput.TextContent);
        Assert.Equal(SelectorTokenDiagnostic + $"command substitution: line 9: `{line}'\n",
            host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("${map[\"lead", "tail\"]:-fallback}", " } printf extra)tail\"]:-fallback}",
        "command substitution: line 10: unexpected EOF while looking for matching `)'\n",
        "${map[\"lead" + RenderedSelectorBody + "tail\"]:-fallback}: bad substitution\n")]
    [InlineData("${map[\"1+", "+2\"]:-fallback}", " } printf extra)+2\"]:-fallback}", "",
        "${map[\"1+" + RenderedSelectorBody + "+2\"]:-fallback}: bad substitution\n")]
    [InlineData("\"${map[${missing:-", "end}+2]:-fallback}tail\"", " } printf extra)end}+2]:-fallback}tail\"", "",
        "bad substitution: no closing `}' in \"${map[${missing:-" + RenderedSelectorBody + "end}+2]:-fallback}tail\"\n")]
    public async Task ARejectedSelectorReportsTheFollowupForItsQuotedOrNestedRole(
        string opening, string closing, string line, string eof, string parameterError)
    {
        var source = "value=initial\nvalue=" + opening + RejectedSelectorBody + closing
            + "\nprintf '<%s:%s>' \"$?\" \"$value\"\n";
        await using var host = new TestHost();
        var result = await host.RunAsync(source, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("<1:initial>", host.StandardOutput.TextContent);
        Assert.Equal(SelectorTokenDiagnostic + $"command substitution: line 9: `{line}'\n" + eof + parameterError,
            host.StandardError.TextContent);
    }

    [Theory]
    [InlineData(":1:2", "bc")]
    [InlineData("#a", "bcdef")]
    [InlineData("##a*", "")]
    [InlineData("%f", "abcde")]
    [InlineData("%%*f", "")]
    [InlineData("/a/Z", "Zbcdef")]
    [InlineData("^", "Abcdef")]
    [InlineData("^^", "ABCDEF")]
    [InlineData(",", "abcdef")]
    [InlineData(",,", "abcdef")]
    [InlineData("@Q", "'abcdef'")]
    [InlineData("@E", "abcdef")]
    public async Task IndirectValueOperatorsSelectNamedNamerefsOnce(string operation, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(
            "a=(abcdef uvwxyz); i=0; declare -n r='a[i++]'; p=r; "
            + "printf '<%s>|%s' \"${!p" + operation + "}\" \"$i\"");

        Assert.Equal("<" + expected + ">|1", result.StdOut);
        Assert.Empty(result.StdErr);
        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("unset IFS; set -- x '' y", "\"${value/match/\"$@\"}\"", "<x \u007f y-tail>")]
    [InlineData("IFS=:; set -- x y ''", "\"${value/match/\"$@\"}\"", "<x y \u007f-tail>")]
    [InlineData("set -- '' x y", "\"${value/match/\"$@\"}\"", "< x y-tail>")]
    [InlineData("set -- ''", "\"${value/match/\"$@\"}\"", "<-tail>")]
    [InlineData("set -- x '' y", "\"${value/match/\"$*\"}\"", "<x  y-tail>")]
    [InlineData("set -- x '' y", "${value/match/\"$@\"}", "<x><\u007f><y-tail>")]
    [InlineData("IFS=; items=(x '' y)", "\"${value/match/\"${items[@]}\"}\"", "<x \u007f y-tail>")]
    [InlineData("unset missing; set -- x '' y", "\"${value/match/${missing:-\"$@\"}}\"", "<x \u007f y-tail>")]
    public async Task ParameterReplacementPreservesLaterQuotedEmptyFields(string setup, string operand, string expected)
    {
        var result = await EvaluationTestHelper.RunAsync(
            setup + "\nvalue=match-tail\nprintf '<%s>' " + operand + "\n");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [BothExecutionModes("""unset x; printf '<%s>' "${x:-"a\ b"}" """, "<a b>", "", 0)]
    [BothExecutionModes("""x=set; printf '<%s>' "${x:+"\q"}" """, "<q>", "", 0)]
    [BothExecutionModes("""unset x; printf '<%s>' "${x:="\q"}" "$x" """, "<q><q>", "", 0)]
    [BothExecutionModes("""set +B; unset x; printf '<%s>' "${x:-"\{1,2}"}" """, "<{1,2}>", "", 0)]
    [BothExecutionModes("""unset x; printf '<%s>' ${x:-"\q"} "${x:-\q}" """, """<\q><\q>""", "", 0)]
    [BothExecutionModes("""x=qxyz; printf '<%s>' "${x#"\q"}" "${x/x/"\q"}" """, """<qxyz><q\qyz>""", "", 0)]
    [BothExecutionModes("""unset x; printf '<%s>' "${x:?"\q"}" """, "", "line 1: x: \\q\n", 1)]
    public async Task NestedQuoteEscapesFollowTheParameterOperandRole(
        bool prepared, string script, string output, string error, int status)
    {
        await using var host = new TestHost();
        var exitCode = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(status, exitCode);
        Assert.Equal(output, host.StandardOutput.TextContent);
        Assert.Equal(error, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("set --; v=; show \"$@${v^^$(printf p >&2; printf a)}\"; show \"${v^^}$@\"",
        "[1]<>[1]<>", "p", 0)]
    [InlineData("set --; v=; unset u; show \"$@${v}\"; show \"${u^^$(printf p >&2; printf a)}$@\"",
        "[0][0]", "", 0)]
    [InlineData("set --; v=a; show \"$@${v/a/}\"; show \"${v#a}$@\"; v=; show \"$@${v@E}\"",
        "[1]<>[1]<>[1]<>", "", 0)]
    [InlineData("set --; a=([2]=); unset pattern; show \"$@${a[2],,${pattern:=A}}\" \"$pattern\"",
        "[2]<><A>", "", 0)]
    [InlineData("set --; v=a; show \"$@${v:1}\"; show \"${v:2}$@\"; show \"$@${v[@]:2}\"",
        "[1]<>[0][0]", "", 0)]
    [InlineData("set --; IFS=:; a=(''); show \"$@${a[*]}\"; show \"$@${a[*]^^x}\"; a=(); show \"${a[*]}$@\"",
        "[1]<>[0][0]", "", 0)]
    [InlineData("empty=(); IFS=; set -- '' ''; show \"${empty[@]}$*\"; set --; show \"$*${empty[@]}\"",
        "[1]<>[0]", "", 0)]
    [InlineData("set --; v=; show \"$@${v[*]^^x}\"; show \"${v[*]:0}$@\"",
        "[1]<>[1]<>", "", 0)]
    [InlineData("""set --; unset v; show "$@${v-$@}" """, "[1]<>", "", 0)]
    [InlineData("""set --; zero=(); v=x; show "${v:+"${zero[@]}"}$@" """, "[1]<>", "", 0)]
    [InlineData("""set --; unset v; show "$@${v-${@#x}}" """, "[1]<>", "", 0)]
    [InlineData("""set --; a=([3]=''); show "$@${a[*]:+$(printf skipped >&2)}" """, "[1]<>", "", 0)]
    [InlineData("""zero=(); IFS=; set -- '' ''; show "${*:+unused}${zero[@]}" """, "[1]<>", "", 0)]
    [InlineData("""set --; unset v missing; values=("$@${v-${missing-$@}}"); show "${values[@]}" """, "[1]<>", "", 0)]
    [InlineData("""zero=(); IFS=; set -- ''; unset v; show "${zero[@]}${v-${*:+unused}}"; show "${zero[@]}${v-$*}" """,
        "[1]<>[1]<>", "", 0)]
    [InlineData("""set --; zero=(); unset v; show "$@${v-}"; show ${v-"$@"}; show "${zero[@]}${*:+unused}" """,
        "[0][0][0]", "", 0)]
    [InlineData("v=; unset missing; show \"${v^^${missing:?required}}\"\nprintf skipped",
        "", "line 2: missing: required\n", 1)]
    public async Task QuotedParameterExpansionPreservesAnExplicitEmptyResult(string body, string expectedOutput,
        string expectedError, int expectedStatus)
    {
        const string show = "show(){ printf '[%s]' \"$#\"; for field; do printf '<%s>' \"$field\"; done; }\n";
        var result = await EndToEndHarness.RunScriptAsync(show + body, EndToEndHarness.BuildTree([]));

        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
    }

    [Theory]
    [BothExecutionModes("""
        p=('a[q++]' 'b[r++]'); a=(alpha amber); b=(beta brown); i=0; q=0; r=0
        printf '<%s>|%s:%s:%s' "${!p[i++]#$(printf pattern >&2; printf a)}" "$i" "$q" "$r"
        """, "<beta>|2:1:1", "pattern")]
    [BothExecutionModes("""
        p=(reference reference); a=(alpha amber); declare -n reference='a[q++]'; i=0; q=0
        printf '<%s>|%s:%s' "${!p[i++]^^}" "$i" "$q"
        """, "<ALPHA>|2:1", "")]
    [BothExecutionModes("""
        p=(before after); before=alpha; export after=beta; i=0
        printf '<%s>|%s' "${!p[i++]@A}" "$i"
        """, "<declare -x after='alpha'>|2", "")]
    [BothExecutionModes("""
        p=(value 'a[@]'); value=alpha; a=('amber gold' 'apricot red'); IFS=:; i=0
        printf '<%s>' "${!p[i++]^^}"
        printf '|%s' "$i"
        """, "<AMBER GOLD:APRICOT RED>|2", "")]
    [BothExecutionModes("""
        p=('a[@]' 'a[@]'); a=('amber gold' 'apricot red'); IFS=:; i=0
        printf '<%s>' "${!p[i++]^^}"
        printf '|%s' "$i"
        """, "<AMBER GOLD><APRICOT RED>|2", "")]
    [BothExecutionModes("""
        p=('a[q++]' 'b[r++]'); a=(alpha amber); b=(beta brown); i=0; q=0; r=0
        printf '<%s>|%s:%s:%s' "${!p[i++]#}" "$i" "$q" "$r"
        i=0; q=0; r=0
        printf '<%s>|%s:%s:%s' "${!p[i++]##}" "$i" "$q" "$r"
        """, "<alpha>|1:1:0<beta>|2:1:1", "")]
    [BothExecutionModes("""
        p=(value); value=alpha; i=0
        printf '<%s>|%s' "${!p[i++]/$(printf pattern >&2; printf a)/$(printf replacement >&2; printf z)}" "$i"
        """, "<>|2", "patternreplacement")]
    [BothExecutionModes("""
        IFS=:; p=('a[@]' value); a=(alpha beta); value=scalar; i=0
        printf '<%s>' "${!p[i+++(i>1?(a[0]=9,0):0)]@Q}"
        printf '|%s:%s' "$i" "${a[0]}"
        """, "<'alpha:beta'>|2:9", "")]
    [BothExecutionModes("""
        q=0; a=(alpha amber); declare -n p='a[q++]'
        printf '<%s>|%s' "${!p@Q}" "$q"
        """, "<'alpha'>|1", "")]
    [BothExecutionModes("""
        IFS=''; a=('' $'\177' alpha); p=('a[@]' value); value=scalar; i=0
        printf '<%s>|%s' "${!p[i++]#$(printf pattern >&2; printf a)}" "$i"
        """, "< \u007F alpha>|2", "pattern")]
    public async Task IndirectValueOperatorsDistinguishInitialPayloadFromSelectedBinding(
        bool prepared, string script, string expectedOutput, string expectedError)
    {
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(expectedOutput, host.StandardOutput.TextContent);
        Assert.Equal(expectedError, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    // Bash 5.2.21: unbound namerefs fail before operands; invalid assignment targets fail after the RHS.
    [Theory]
    [InlineData("declare -n p; printf '%s' \"${!p}\"; printf after", "line 1: p: invalid indirect expansion\n")]
    [InlineData("declare -n p; printf '%s' \"${!p:-$(printf effect >&2; printf fallback)}\"; printf after", "line 1: p: invalid indirect expansion\n")]
    [InlineData("declare -n p; printf '%s' \"${!p:=$(printf effect >&2; printf value)}\"; printf after", "line 1: p: invalid indirect expansion\n")]
    [InlineData("p=(); printf '%s' \"${!p[@]:=$(printf effect >&2; printf value)}\"; printf after", "effectline 1: !p[@]: invalid indirect expansion\n")]
    [InlineData("declare -A p; printf '%s' \"${!p[*]:=$(printf effect >&2; printf value)}\"; printf after", "effectline 1: !p[*]: invalid indirect expansion\n")]
    [InlineData("p=(); printf '%s' \"${!p[@]:=${missing:?inner}}\"; printf after", "line 1: missing: inner\n")]
    [InlineData("a=(); p='a[0]'; printf '%s' \"${!p:=new}\"; printf after", "line 1: a[0]: invalid variable name\n")]
    [InlineData("a=(); p='a[0]'; printf '%s' \"${!p=new}\"; printf after", "line 1: a[0]: invalid variable name\n")]
    [InlineData("declare -A a; p='a[key]'; printf '%s' \"${!p:=new}\"; printf after", "line 1: a[key]: invalid variable name\n")]
    [InlineData("declare -A a; p='a[key]'; printf '%s' \"${!p=new}\"; printf after", "line 1: a[key]: invalid variable name\n")]
    [InlineData("a=(); p='a[$(printf selector >&2; printf 0)]'; printf '%s' \"${!p:=$(printf rhs >&2; printf new)}\"; printf after", "selectorrhsline 1: a[$(printf selector >&2; printf 0)]: invalid variable name\n")]
    [InlineData("declare -A a; p='a[$(printf selector >&2; printf key)]'; printf '%s' \"${!p:=$(printf rhs >&2; printf new)}\"; printf after", "selectorrhsline 1: a[$(printf selector >&2; printf key)]: invalid variable name\n")]
    [InlineData("a=(); p='a[0]'; printf '%s' \"${!p:=${bad:?inner}}\"; printf after", "line 1: bad: inner\n")]
    public async Task Evaluation_InvalidIndirectionRetainsOnlyReachedOperandEffects(string script, string expectedError)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
    }

    [Theory]
    [BothExecutionModes("unset p early late\nprintf '%s' \"${early:=one}\" \"${!p:-${late:=operand}}\" \"${late:=argument}\"; printf skipped\nprintf '<%s:%s:%s:%s>' \"$?\" \"${PIPESTATUS[*]}\" \"${early-unset}\" \"${late-unset}\"",
        "<1:1:one:unset>", "line 2: p: invalid indirect expansion\n", 0)]
    [BothExecutionModes("a=(); p='a[0]'\nprintf '%s' \"${!p:=$(printf rhs: >&2; printf value)}\"; printf skipped\nprintf '<%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"",
        "<1:1>", "rhs:line 2: a[0]: invalid variable name\n", 0)]
    [BothExecutionModes("f() { local -n p; printf '%s' \"${!p}\"; printf skipped; }\nf; printf skipped\nprintf '<%s:%s>' \"$?\" \"${PIPESTATUS[*]}\"",
        "<1:1>", "line 1: p: invalid indirect expansion\n", 0)]
    [BothExecutionModes("unset p\nset -e\nprintf '%s' \"${!p}\" || printf skipped\nprintf after",
        "", "line 3: p: invalid indirect expansion\n", 1)]
    [BothExecutionModes("unset p\nset -e\neval 'printf \"%s\" \"${!p}\"; printf skipped\nprintf \"<loaded:%s:%s>\" \"$?\" \"${PIPESTATUS[*]}\"' || printf skipped\nprintf '<caller:%s>' \"$?\"",
        "<loaded:1:1><caller:0>", "line 4: p: invalid indirect expansion\n", 0)]
    [BothExecutionModes("unset p\nvalue=$(eval 'printf \"%s\" \"${!p}\"\nprintf skipped')\nprintf '<%s:%s>' \"$?\" \"$value\"",
        "<1:>", "line 4: p: invalid indirect expansion\n", 0)]
    [BothExecutionModes("a=([2]=present); i=0\nprintf '<%s:%s>' \"${!a[i++]:-fallback}\" \"$i\"",
        "<fallback:1>", "", 0)]
    [BothExecutionModes("unset a; i=0\nprintf '%s' \"${!a[i++]:-fallback}\"\nprintf '<%s:%s:%s>' \"$?\" \"${PIPESTATUS[*]}\" \"$i\"",
        "<1:1:1>", "line 2: a[i++]: invalid indirect expansion\n", 0)]
    [BothExecutionModes("declare -A a; export b\nprintf '<%s:%s>' \"${!a[missing]:-fallback}\" \"${!b[1]:-unset}\"",
        "<fallback:unset>", "", 0)]
    public async Task IndirectNameFailuresUseTheReachedCommandUnit(bool prepared, string script, string expectedOutput,
        string expectedError, int expectedStatus)
    {
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(expectedStatus, status);
        Assert.Equal(expectedOutput, host.StandardOutput.TextContent);
        Assert.Equal(expectedError, host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData("declare -n p=absent; printf '%s' \"${!p:-fallback}\"", "absent")]
    [InlineData("declare -n p; value=keep; printf '%s' \"${value:-${!p}}\"", "keep")]
    [InlineData("declare -n p; false && printf '%s' \"${!p}\"; printf after", "after")]
    [InlineData("p=(); printf '%s' \"${!p[@]:-fallback}\"", "fallback")]
    [InlineData("a=(old); p='a[0]'; printf '%s' \"${!p:=$(printf bad >&2; printf new)}\"", "old")]
    [InlineData("a=(''); p='a[0]'; printf '<%s>' \"${!p=new}\"", "<>")]
    [InlineData("p=a; printf '%s|%s' \"${!p:=new}\" \"$a\"", "new|new")]
    [InlineData("declare -n p=absent; printf '%s' \"${!p:?stop}\"", "absent")]
    public async Task Evaluation_IndirectFailuresDoNotRejectNamedTargetsOrUnreachedOperands(string script, string expected)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    // Bash exits 127 for these errors; the engine retains its fatal-expansion status of 1.
    [Theory]
    [InlineData("p=absent; printf '%s' \"${!p:?stop}\"; printf after", "line 1: !p: stop\n")]
    [InlineData("p=absent; printf '%s' \"${!p?}\"; printf after", "line 1: !p: parameter not set\n")]
    [InlineData("p=absent; absent=; printf '%s' \"${!p:?}\"; printf after", "line 1: !p: parameter null or not set\n")]
    [InlineData("p=absent; printf '%s' \"${!p:?${bad:?inner}}\"; printf after", "line 1: bad: inner\n")]
    public async Task Evaluation_IndirectErrorRetainsSubjectAndFirstFailure(string script, string expectedError)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
    }

    // Bash 5.2.21: indirect aggregate reads select the name before applying its value operator.
    [Theory]
    [InlineData("p=(target); target=VALUE; printf '<%s>' \"${!p[@]:1}\"", "<ALUE>")]
    [InlineData("p=(target); target=VALUE; printf '<%s>' \"${!p[*]:1:2}\"", "<AL>")]
    [InlineData("declare -A p; p[key]=target; target=VALUE; printf '<%s>' \"${!p[@]:1}\"", "<ALUE>")]
    [InlineData("p=([999999999]=target); target=VALUE; printf '<%s>' \"${!p[@]:1}\"", "<ALUE>")]
    [InlineData("p=(target); target=VALUE; i=0; printf '<%s>|%s' \"${!p[@]:i++:i++}\" \"$i\"", "<V>|2")]
    [InlineData("p=(target); target=VALUE; printf '<%s>' \"${!p[@]}\"", "<0>")]
    [InlineData("set -- target; target=VALUE; printf '<%s>' \"${!@:-fallback}\" \"${!*#V}\" \"${!@:1}\"", "<VALUE><ALUE><ALUE>")]
    [InlineData("set -- target; target=VALUE; printf '<%s>' \"${!@:+yes}\" \"${!@%UE}\"", "<yes><VAL>")]
    [InlineData("set -- target; target=VALUE; printf '<%s>' \"${!@=$(printf bad >&2; printf one)}\"", "<VALUE>")]
    [InlineData("set -- missing; printf '<%s>' \"${!@:-fallback}\"", "<fallback>")]
    [InlineData("set --; printf '<%s>' \"${!@}\" \"${!*:-fallback}\"", "<><fallback>")]
    [InlineData("set -- target; printf '<%s>' \"${!#:-fallback}\"", "<target>")]
    [InlineData("set -- zero one; false; printf '<%s>' \"${!?:1}\"", "<ero>")]
    [InlineData("p=(a b); IFS=; ab=VALUE; printf '<%s>' \"${!p[*]:1}\"", "<ALUE>")]
    public async Task Evaluation_IndirectAggregatesSupportValueOperators(string script, string expected)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(expected, result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("set -- target; unset target", "!@")]
    [InlineData("set -- target; unset target", "!*")]
    [InlineData("set --", "!@")]
    public async Task Evaluation_IndirectPositionalAssignmentRejectsBeforeOperandEffects(string setup, string parameter)
    {
        var result = await EndToEndHarness.RunScriptAsync(setup
            + "; printf '%s' \"${" + parameter + ":=$(printf bad >&2; printf one)}\"; printf after",
            EndToEndHarness.BuildTree([]));

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal("line 1: $" + parameter + ": cannot assign in this way\n", result.StdErr);
    }

    [Theory]
    [InlineData("set -- a b; IFS=:; ab=VALUE", "${!@:-fallback}")]
    [InlineData("p=(a b); IFS=; ab=VALUE", "${!p[@]:1}")]
    public async Task Evaluation_IndirectAtFieldsRetainNameSeparators(string setup, string expansion)
    {
        var result = await EndToEndHarness.RunScriptAsync(setup
            + "; printf '%s' \"" + expansion + "\"; printf after", EndToEndHarness.BuildTree([]));

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal("line 1: a b: invalid variable name\n", result.StdErr);
    }

    [Theory]
    [InlineData("p='\\101:$x:$(printf tail)'; x=value; false; printf '<%s:%s>' \"${p@P}\" \"$?\"",
        "<A:value:tail:1>", "", 0)]
    [InlineData("shopt -u promptvars; p='\\101:$x:$(printf tail)'; x=value; printf '<%s>' \"${p@P}\"",
        "<A:$x:$(printf tail)>", "", 0)]
    [InlineData("a=('field $x'); x=value; i=0; printf '<%s:%s>' \"${a[i++]@P}\" \"$i\"",
        "<field value:1>", "", 0)]
    [InlineData("a=('${a[2]:=new}' second); printf '<%s>' \"${a[@]@P}\"; printf 'stored:%s' \"${a[2]}\"",
        "<new><second>stored:new", "", 0)]
    [InlineData("a=(first '$((a[2]=7))' '$x'); x=last; printf '<%s>' \"${a[@]@P}\"; printf 'stored:%s' \"${a[2]}\"",
        "<first><7><last>stored:7", "", 0)]
    [InlineData("p='x$(exit 7)y'; out=$(exit 5)${p@P}; printf '<%s:%s>' \"$?\" \"$out\"",
        "<5:xy>", "", 0)]
    [InlineData("p='before:${missing:?needed}:end'; printf '<%s>' \"${p@P}\"; printf '<after:%s>' \"$?\"",
        "<before:${missing:?needed}:end><after:0>", "line 1: missing: needed\n", 0)]
    [InlineData("set -e; p='before:${missing:?needed}:end'; printf '<%s>' \"${p@P}\"; printf after",
        "", "line 1: missing: needed\n", 1)]
    public async Task Evaluation_PromptTransformUsesReachedFieldsAndPromptRules(
        string script, string output, string error, int status)
    {
        await using var host = new TestHost();
        var result = await EndToEndHarness.RunScriptAsync(script, host);

        Assert.Equal(status, result.ExitCode);
        Assert.Equal(output, result.StdOut);
        Assert.Equal(error, result.StdErr);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes(false, "<$><$value><$$value><$$><\\$>")]
    [BothExecutionModes(true, "<$><$value><$expanded><$$><\\$>")]
    public async Task Evaluation_PromptTransformDecodesTheDollarIndicator(
        bool prepared, bool promptVariables, string expected)
    {
        var setting = promptVariables ? "" : "shopt -u promptvars\n";
        var script = setting + """
            value=expanded
            scalar='\$'
            fields=('\$value' '\$$value' '\$\$' '\\\$')
            printf '<%s>' "${scalar@P}" "${fields[@]@P}"
            """;

        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Evaluation_PromptTransformDecodesShortOctalAtEachFieldEnd(bool prepared)
    {
        const string script = """
            token=seen
            empty='\0'
            fields=('$token\1' 'next\11' 'before\07z' '\08' '\101' '\00')
            printf '<%s>' "${empty@P}" "${fields[@]@P}"
            shopt -u promptvars
            printf '|'
            printf '<%s>' "${empty@P}" "${fields[@]@P}"
            """;

        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal("<><seen\u0001><next\t><before\\07z><\\08><A><>|<><$token\u0001><next\t><before\\07z><\\08><A><>",
            host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [BothExecutionModes("""
        shopt -u promptvars
        fields=(one two)
        IFS=$'\001'
        set -- "${fields[@]}"
        printf '<%s>' "${*@P}" "${*@E}"
        """, "<\u0001o\u0001n\u0001e\u007f\u0001t\u0001w\u0001o><\u0001o\u0001n\u0001e\u007f\u0001t\u0001w\u0001o>")]
    [BothExecutionModes("""
        shopt -u promptvars
        IFS=$'\177'
        pair=('' '')
        triple=('' '' '')
        result="${triple[*]@E}"
        printf '<%s>' "${pair[*]@P}" "L${triple[*]@E}R" "$result"
        """, "<><L\u007f\u007fR><>")]
    [BothExecutionModes("""
        shopt -u promptvars
        IFS=$'\177'
        fields=($'a\001b' $'\177' $'\001')
        result="${fields[*]@P}"
        printf '<%s>' "$result"
        """, "<a\u0001b\u007f\u0001>")]
    [BothExecutionModes("""
        IFS=$'\001'
        fields=('' '' abc '')
        printf '<%s>' "${fields[*]@k}"
        """, "<0\u00011\u00012\u0001abc\u00013>")]
    [BothExecutionModes("""
        shopt -u promptvars
        fields=('' '\[\]' '\000' end)
        IFS=$'\001'
        prompt="${fields[@]@P}"
        ordinary="${fields[@]}"
        printf '<%s>' "$prompt" "$ordinary"
        """, "<\u007f\u007f\u0001end>< \\[\\] \\000 end>")]
    [BothExecutionModes("""
        set -- $'a\001b' $'\177' ''
        IFS=$'\177'
        escaped="${@@E}"
        ordinary="$@"
        printf '<%s>' "$escaped" "$ordinary"
        """, "<a\u0001b\u007f><a\u0001b \u007f >")]
    [BothExecutionModes("""
        set -- '' ''
        IFS=$'\001'
        result="${@@U}"
        printf '<%s>' "$result"
        """, "<\u007f>")]
    [BothExecutionModes("""
        fields=([1]='' [5]='' [9]='')
        IFS=$'\001'
        control="${fields[@]@k}"
        IFS=$':\001\177'
        ordinary="${fields[@]@k}"
        printf '<%s>' "$control" "$ordinary"
        """, "<1\u007f\u00015\u007f\u00019\u007f><1::5::9:>")]
    [BothExecutionModes("""
        shopt -u promptvars
        fields=('' '' '')
        set -- '' '' ''
        IFS=$'\001'
        declare -A bracketed
        bracketed=([id]="${fields[@]@P}")
        declare -A alternating=(id "${@@E}")
        unset IFS
        printf '<%s>' "${bracketed[id]}" "${alternating[id]}"
        """, "<\u007f\u007f><\u007f\u007f>")]
    [BothExecutionModes("""
        set -- 'red blue' '' 'green:gold'
        IFS=$'\177'
        declare -A result
        result=(["L${@}R"]=item)
        unset IFS
        printf '<%s>' "${!result[@]}"
        """, "<Lred blue     green:goldR>")]
    [BothExecutionModes("""
        shopt -u promptvars
        fields=('' '' '')
        IFS=$'\001'
        declare -A result=([id]="${missing:-L${fields[@]@P}R}")
        unset IFS
        printf '<%s>' "${result[id]}"
        """, "<  L\u007f\u007f  R>")]
    [BothExecutionModes("""
        shopt -u promptvars
        set -- one '\000' two
        ref='*'
        IFS=:
        assigned="${!ref@P}"
        printf '<%s>' "${!ref@P}" "${!ref@E}" "$assigned"
        """, "<one \u007f two><one \u007f two><one  two>")]
    [BothExecutionModes("""
        shopt -u promptvars
        ref='@'
        IFS=$'\177'
        set -- '' '' ''
        printf '<%s>' "${missing:-L${!ref@P}R}"
        set -- ''
        printf '<%s>' "L${!ref@E}R"
        """, "<L>< >< ><R><LR>")]
    [BothExecutionModes("""
        ref='@'
        IFS=$'\177\001'
        set -- ''
        printf '<%s>' "L${!ref@E}R"
        """, "<><><><L><><R>")]
    [BothExecutionModes("""
        ref='*'
        IFS=:
        set -- first second
        printf '<%s>' "${!ref@a}"
        """, "<\u007f \u007f>")]
    public async Task Evaluation_QuotedAggregatesRemoveControlQuoteBytesAtTheConsumer(bool prepared, string script, string expected)
    {
        await using var host = new TestHost();
        var status = prepared
            ? (await EndToEndHarness.RunScriptAsync(script, host)).ExitCode
            : (await host.RunAsync(script, CancellationToken.None)).ExitCode;

        Assert.Equal(0, status);
        Assert.Equal(expected, host.StandardOutput.TextContent);
        Assert.Empty(host.StandardError.TextContent);
        Assert.Equal(0, host.OpenFileCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Evaluation_SynchronousAggregatePromptBorrowsSelectedFields(bool decodeEscapes, bool prepared)
    {
        var field = "v" + new string('a', decodeEscapes ? 61 : 63);
        var sourceField = decodeEscapes ? "'" + field + "\\n'" : field;
        var setup = "elements=(" + string.Join(' ', Enumerable.Repeat(sourceField, 32)) + ")\n";
        if (decodeEscapes)
        {
            setup = "shopt -u promptvars\n" + setup;
            field += "\n";
        }
        var expected = string.Concat(Enumerable.Repeat(field, 32));

        var ordinary = await MeasureAsync(decodeEscapes ? "%b" : "%s", "${elements[@]}");
        var prompt = await MeasureAsync("%s", "${elements[@]@P}");

        // Allow the prompt spelling and one field of decoder scratch above the ordinary expansion.
        Assert.InRange(prompt - ordinary, 0, 512);

        async Task<long> MeasureAsync(string format, string expansion)
        {
            var script = setup + "printf \"" + format + "\" \"" + expansion + "\"\n";
            var governor = new MemoryGovernor(256 * 1024);
            using var owner = governor.CreateScope();
            await using var host = new TestHost { MemoryBudget = governor };
            var status = prepared
                ? (await new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, CancellationToken.None)).ExitCode
                : (await host.RunAsync(script, CancellationToken.None)).ExitCode;
            Assert.Equal(0, status);
            Assert.Equal(expected, host.StandardOutput.TextContent);
            Assert.Empty(host.StandardError.TextContent);
            Assert.Equal(0, host.OpenFileCount);
            owner.Dispose();
            Assert.Equal(0, governor.ReservedBytes);
            return governor.PeakBytes;
        }
    }

    [Fact]
    public async Task Evaluation_UnreachedUnsupportedParameterOperatorsRemainLazy()
    {
        const string Script = "false && printf '%s' \"${x@A}\"; x=keep; printf '%s' \"${x:-${a[$(printf effect >&2; printf 0)]@A}}\"";
        var result = await EndToEndHarness.RunScriptAsync(Script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("keep", result.StdOut);
        Assert.Empty(result.StdErr);
    }

    // Isolated Bash files; retain the reached reader line on parameter diagnostics.
    [Theory]
    [InlineData("printf '<%s>\\n' \"${bad!}\"; printf 'after\\n'\n", "", "line 1: ${bad!}: bad substitution\n", 1)]
    [InlineData("printf '<%s>\\n' \"${bad.dot}\"; printf 'after\\n'\n", "", "line 1: ${bad.dot}: bad substitution\n", 1)]
    [InlineData("printf '<%s>\\n' \"${bad name}\"; printf 'after\\n'\n", "", "line 1: ${bad name}: bad substitution\n", 1)]
    [InlineData("printf '<%s>\\n' \"${2bad}\"; printf 'after\\n'\n", "", "line 1: ${2bad}: bad substitution\n", 1)]
    [InlineData("printf '<%s>\\n' \"${}\"; printf 'after\\n'\n", "", "line 1: ${}: bad substitution\n", 1)]
    [InlineData("false && printf '<%s>\\n' \"${bad!}\"; printf 'after\\n'\n", "after\n", "", 0)]
    [InlineData("name=ok; printf '<%s>\\n' \"${name:-${bad!}}\"; printf 'after\\n'\n", "<ok>\nafter\n", "", 0)]
    [InlineData("unset name; printf '<%s>\\n' \"${name:-${bad!}}\"; printf 'after\\n'\n", "", "line 1: ${bad!}: bad substitution\n", 1)]
    [InlineData("probe_aa=1; probe_bb=2; printf '<%s>\\n' \"${!probe_*}\"; printf 'after\\n'\n", "<probe_aa probe_bb>\nafter\n", "", 0)]
    [InlineData("x=abc; printf '<%s>\\n' \"${x:}\" \"${x:1:}\"\n", "", "line 1: ${x:}: bad substitution\n", 1)]
    [InlineData("set -- a b c d e; x=abc; printf '<%s>\\n' \"${##abc}\" \"${#x:-d}\"\n", "", "line 1: ${#x:-d}: bad substitution\n", 1)]
    [InlineData("p=target; target=VALUE; printf '<%s>\\n' \"${!p}\"; p=absent; printf '<%s>\\n' \"${!p:-fallback}\"\n", "<VALUE>\n<fallback>\n", "", 0)]
    [InlineData("p='bad!'; printf '<%s>\\n' \"${!p}\"; printf after\n", "", "line 1: bad!: invalid variable name\n", 1)]
    [InlineData("unset p; printf '<%s>\\n' \"${!p}\"; printf after\n", "", "line 1: p: invalid indirect expansion\n", 1)]
    [InlineData("x=VALUE; declare -n p=x; printf '<%s>\\n' \"${!p}\"\n", "<x>\n", "", 0)]
    [InlineData("set -- target; unset target; printf '<%s>\\n' \"${!1:=value}\" \"$target\"\n", "<value>\n<value>\n", "", 0)]
    [InlineData("p=9; set --; printf '<%s>\\n' \"${!p:=$(printf effect >&2; printf value)}\"; printf after\n", "", "effectline 1: 9: invalid variable name\n", 1)]
    [InlineData("a=(zero one two); p='a[i++]'; i=1; printf '<%s>\\n' \"${!p}\" \"$i\"\n", "<one>\n<2>\n", "", 0)]
    [InlineData("p=('a[q++]' spare); a=(alpha amber); p_index=0; q=0\nprintf '<%s>|%s|%s' \"${!p[p_index++]}\" \"$p_index\" \"$q\"\n",
        "<alpha>|1|1", "", 0)]
    [InlineData("false && printf '<%s>\\n' \"${x@Z}\"; printf after\n", "after", "", 0)]
    [InlineData("probe_a=1; probe_b=2; f(){ printf 'n=%s\\n' \"$#\"; printf '<%s>\\n' \"$@\"; }; f \"${!probe_@}\"\n", "n=2\n<probe_a>\n<probe_b>\n", "", 0)]
    [InlineData("printf '<%s>\\n' \"${!:-missing}\" \"$!\" \"${#!}\"\n", "<missing>\n<>\n<0>\n", "", 0)]
    [InlineData("printf '<%s>\\n' \"${!:=$(printf bad >&2; printf value)}\"; printf after\n", "", "line 1: $!: cannot assign in this way\n", 1)]
    [InlineData("printf '<%s>\\n' \"${!!}\"; printf after\n", "", "line 1: ${!!}: bad substitution\n", 1)]
    [InlineData("a=([2]=abcdef [3]=uvwxyz); p='a[i++]'; i=2; printf '<%s>\\n' \"${!p:-fallback}\" \"$i\"\n", "<abcdef>\n<3>\n", "", 0)]
    [InlineData("a=([2]=abc [3]=xyz); p='a[i++]'; i=2; printf '<%s>\\n' \"${!p#x}\" \"$i\"\n", "<yz>\n<4>\n", "", 0)]
    public async Task Evaluation_ParameterGrammarAndOperators(
        string script, string expectedOutput, string expectedError, int expectedStatus)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(expectedStatus, result.ExitCode);
        Assert.Equal(expectedOutput, result.StdOut);
        Assert.Equal(expectedError, result.StdErr);
    }

    // Diagnostic source rendering remains separate from the reached-error/effect contract.
    [Theory]
    [InlineData("printf '<%s>\\n' \"$(printf 'effect\\n' >&2)${bad!}\"; printf 'after\\n'\n", 1)]
    [InlineData("printf '<%s>\\n' \"${bad!}$(printf 'effect\\n' >&2)\"; printf 'after\\n'\n", 0)]
    public async Task Evaluation_MalformedParametersRetainOnlyEarlierEffects(string script, int expectedEffects)
    {
        var result = await EndToEndHarness.RunScriptAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Contains("bad substitution", result.StdErr);
        Assert.Equal(expectedEffects, result.StdErr.Split("effect\n").Length - 1);
    }

    [Fact]
    public async Task Evaluation_InvalidParameterTailDoesNotEvaluateItsSelector()
    {
        const string Script = "printf '<%s>\\n' \"${a[$(printf bad >&2; printf 0)]!}\"; printf after\n";
        var result = await EndToEndHarness.RunScriptAsync(Script, EndToEndHarness.BuildTree([]));

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.StartsWith("line 1: ${a[", result.StdErr);
        Assert.Contains("bad substitution", result.StdErr);
    }
}
