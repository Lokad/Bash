using Lokad.Bash.Evaluation;
using Lokad.Bash.Helpers;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;

namespace Lokad.Bash.Tests;

public sealed class ByteNamerefTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid")]
    public void WholeNameResolutionPreservesDirectAndFollowedTerminalNamerefStates(string? spelling)
    {
        var variables = Variables.CreateEmpty();
        var budget = new MemoryGovernor(64 * 1024);
        var memory = new EvaluationMemory(budget);
        try
        {
            Assert.True(variables.TrySetNameref("terminal", ShellValue.Empty));
            Assert.True(variables.TrySetNameref("hop", ShellValue.FromText("terminal")));
            if (spelling != null)
                variables.PublishNamerefPrefix("terminal",
                    spelling.Length == 0 ? ShellValue.Empty : ShellValue.FromByte(0xff), memory);

            Assert.Equal((BindingName)"missing", variables.ResolveNamerefName("missing"));
            foreach (BindingName name in new BindingName[] { "terminal", "hop" })
            {
                Assert.True(variables.ResolveNamerefName(name).IsEmpty);
                Assert.False(variables.TryGetArray(name, out _));
                Assert.True(variables.TryResolveBinding(name, selectOwner: null, out var binding));
                Assert.Equal((BindingName)"terminal", binding.Name);
                Assert.Equal(spelling == null, binding.IsUnsetNameref);
                Assert.Equal(spelling != null, binding.TryGetInvalidNameref(out var invalid));
                Assert.Equal(spelling == "invalid" ? ShellValue.FromByte(0xff) : ShellValue.Empty, invalid);
            }

            Assert.True(variables.TrySetNameref("terminal", ShellValue.FromText("referent")));
            Assert.Equal((BindingName)"referent", variables.ResolveNamerefName("hop"));
            Assert.True(variables.TrySetNameref("terminal", ShellValue.FromText("hop")));
            Assert.True(variables.ResolveNamerefName("hop").IsEmpty);
            Assert.False(variables.TryResolveBinding("hop", selectOwner: null, out _));
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, budget.ReservedBytes);
    }

    [Fact]
    public void SingleHopLookupStaysWithinAllocationBudget()
    {
        var variables = Variables.CreateEmpty();
        var original = ShellValue.FromText("value");
        Assert.True(variables.TrySetScalar("target", original));
        Assert.True(variables.TrySetNameref("reference", ShellValue.FromText("target")));

        AllocationAssert.SustainedReuse(() =>
        {
            if (!variables.TryGetScalar("reference", out var value) || !value.Equals(original))
                throw new InvalidOperationException("Expected the referred scalar.");
        }, iterations: 1024, maximumBytes: 1024);
    }

    [Fact]
    public void MultiHopLookupStaysWithinAllocationBudget()
    {
        var variables = Variables.CreateEmpty();
        var value = ShellValue.FromText("value");
        var target = "terminal";
        Assert.True(variables.TrySetScalar(target, value));
        for (var index = 0; index < 32; index++)
        {
            var alias = "alias" + index;
            Assert.True(variables.TrySetNameref(alias, ShellValue.FromText(target)));
            target = alias;
        }
        BindingName first = target;

        AllocationAssert.SustainedReuse(() =>
        {
            if (!variables.TryGetScalar(first, out var reached) || reached != value)
                throw new InvalidOperationException("Expected the last scalar in the chain.");
        }, iterations: 1024, maximumBytes: 1024);
    }

    [Fact]
    public void SameNamedBindingsInDifferentOwnersDoNotFormACycle()
    {
        var local = Variables.CreateEmpty();
        var outer = Variables.CreateEmpty();
        Assert.True(local.TrySetNameref("reference", ShellValue.FromText("reference")));
        Assert.True(outer.TrySetNameref("reference", ShellValue.FromText("target")));
        Assert.True(outer.TrySetScalar("target", ShellValue.FromText("value")));

        Assert.True(local.TryResolveBinding("reference", _ => outer, out var binding));
        Assert.Same(outer, binding.Owner);
        Assert.Equal("target", binding.Name);
    }

    [Theory]
    [InlineData("first")]
    [InlineData("second")]
    public void CycleResolutionStopsAtTheFirstRepeatedBinding(string target)
    {
        var variables = Variables.CreateEmpty();
        Assert.True(variables.TrySetNameref("first", ShellValue.FromText("second")));
        Assert.True(variables.TrySetNameref("second", ShellValue.FromText("third")));
        Assert.True(variables.TrySetNameref("third", ShellValue.FromText(target)));

        Assert.False(variables.TryResolveBinding("first", selectOwner: null, out var binding));
        Assert.Same(variables, binding.Owner);
        Assert.Equal((BindingName)target, binding.Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CycleReachedThroughAChainKeepsItsEntryBinding(bool selectLastNameref)
    {
        var variables = Variables.CreateEmpty();
        Assert.True(variables.TrySetNameref("origin", ShellValue.FromText("first")));
        Assert.True(variables.TrySetNameref("first", ShellValue.FromText("second")));
        Assert.True(variables.TrySetNameref("second", ShellValue.FromText("third")));
        Assert.True(variables.TrySetNameref("third", ShellValue.FromText("entry")));
        Assert.True(variables.TrySetNameref("entry", ShellValue.FromText("next")));
        Assert.True(variables.TrySetNameref("next", ShellValue.FromText("last")));
        Assert.True(variables.TrySetNameref("last", ShellValue.FromText("entry")));
        var mode = selectLastNameref ? BindingResolution.LastNameref : BindingResolution.Referent;

        Assert.False(variables.TryResolveBinding("origin", selectOwner: null, mode, out var binding));
        Assert.Same(variables, binding.Owner);
        Assert.Equal("entry", binding.Name);
    }

    [Fact]
    public void RepeatedBindingKeepsTheOwnerReachedByTheChain()
    {
        var local = Variables.CreateEmpty();
        var outer = Variables.CreateEmpty();
        Assert.True(local.TrySetNameref("alias", ShellValue.FromText("alias")));
        Assert.True(outer.TrySetNameref("alias", ShellValue.FromText("middle")));
        Assert.True(local.TrySetNameref("middle", ShellValue.FromText("alias")));

        Assert.False(local.TryResolveBinding("alias", name => name == "middle" ? local : outer, out var binding));
        Assert.Same(outer, binding.Owner);
        Assert.Equal("alias", binding.Name);
    }

    // Recorded byte contracts; target inspection never evaluates its stored selector.
    [Theory]
    [InlineData("declare -A a=([$'\\377']=2); declare -n ref=$'a[\\377]'; printf '<%s><%s>' \"$((ref+=3))\" \"${a[$'\\377']}\"", "3C353E3C353E")]
    [InlineData("declare -A a=([$'\\377']=outer); f(){ local -n r=$'a[\\377]'; local r=inner; tmp=x printf -v r new; printf '<%s>/<%s>/<%s>' \"$?\" \"$r\" \"${a[$'\\377']}\"; }; f", "3C303E2F3C6E65773E2F3C6F757465723E")]
    [InlineData("declare -A a=([$'\\377']=outer); f(){ local -n r=$'a[\\377]' s=$'a[\\377]'; local r=inner; declare +n r=new; printf '<%s>/<%s>' \"$r\" \"$s\"; }; f", "3C6E65773E2F3C696E6E65723E")]
    [InlineData("declare -A a=([$'\\377']=outer); f(){ local -n r=$'a[\\377]'; local r=inner; declare +n r; printf '<%s>/<%s>' \"$?\" \"$r\"; }; f; printf '<%s>' \"${a[$'\\377']}\"", "3C303E2F3C615BFF5D3E3C6F757465723E")]
    [InlineData("a=(outer); f(){ local -n r='a[0]'; local r=$'\\377'; printf '<%s>/<%s>/<%s>' \"$?\" \"$r\" \"${a[0]}\"; }; f", "3C303E2F3CFF3E2F3C6F757465723E")]
    [InlineData("declare -A a=([$'\\377']=outer); f(){ local -n r=$'a[\\377]'; local r=inner; printf '<%s>/<%s>' \"$?\" \"$r\"; }; f; printf '<%s>' \"${a[$'\\377']}\"", "3C303E2F3C696E6E65723E3C6F757465723E")]
    [InlineData("declare -A a=([$'\\377']=outer); f(){ local -n r=$'a[\\377]'; declare +n r=inner; printf '<%s>/<%s>' \"$?\" \"$r\"; }; f; printf '<%s>' \"${a[$'\\377']}\"", "3C303E2F3C696E6E65723E3C6F757465723E")]
    [InlineData("declare -A a=([$'\\377']=outer); f(){ local -n r=$'a[\\377]'; local r=inner; (r=child; printf '<%s>' \"$r\"); printf '<%s>' \"$r\"; }; f; printf '<%s>' \"${a[$'\\377']}\"", "3C6368696C643E3C696E6E65723E3C6F757465723E")]
    // Bash 5.2 crashes on this default; retain the ordinary selected-element write contract.
    [InlineData("declare -A a=(); declare -n r=$'a[\\377]'; : ${r:=new}; printf '<%s>' \"${a[$'\\377']}\"", "3C6E65773E")]
    [InlineData("declare -A a=([$'\\377']=old [keep]=sibling); declare -n r=$'a[\\377]' s=r; unset s; printf '<%s>/<%s>/<%s>' \"${!s}\" \"${a[$'\\377']-unset}\" \"${a[keep]}\"", "3C615BFF5D3E2F3C756E7365743E2F3C7369626C696E673E")]
    [InlineData("declare -A a=([$'\\377']=old); declare -n ref=$'a[\\377]'; printf '<%s><%s><%s>' \"$ref\" \"${!ref}\" \"${#ref}\"", "3C6F6C643E3C615BFF5D3E3C303E")]
    [InlineData("declare -A a=([$'\\377']=old); declare -n ref=$'a[\\377]'; ref=new; printf '<%s>' \"${a[$'\\377']}\"", "3C6E65773E")]
    [InlineData("declare -A a=([$'\\377']=old); declare -n ref=$'a[\\377]' hop=ref; printf '<%s><%s>' \"$hop\" \"${!hop}\"", "3C6F6C643E3C615BFF5D3E")]
    [InlineData("declare -A a=([$'\\377']=old); declare -n ref=$'a[\\377]'; f(){ local -n ref='other'; ref=inner; }; f; printf '<%s><%s><%s>' \"$ref\" \"${!ref}\" \"$other\"", "3C6F6C643E3C615BFF5D3E3C696E6E65723E")]
    [InlineData("declare -A a=([$'\\377']=old); declare -n ref; ref=$'a[\\377]'; printf '<%s><%s>' \"$ref\" \"${!ref}\"", "3C6F6C643E3C615BFF5D3E")]
    [InlineData("declare -A a=([$'\\377']=outer); declare -n ref=$'a[\\377]'; f(){ local -A a=([$'\\377']=local); declare -g ref=new; printf '<%s>' \"${a[$'\\377']}\"; }; f; printf '<%s>' \"${a[$'\\377']}\"", "3C6E65773E3C6F757465723E")]
    [InlineData("i=0; declare -n ref='a[i++]'; printf '<%s><%s><%s>' \"${!ref}\" \"${#ref}\" \"$i\"", "3C615B692B2B5D3E3C303E3C303E")]
    [InlineData("declare -A a=([key]=old [keep]=sibling); declare -n ref='a[key]'; printf '<%s><%s><%s>' \"${ref[@]}\" \"${ref[0]}\" \"${#ref}\"", "3C3E3C303E3C3E")]
    [InlineData("declare -n ref=$'a[\\377]'; declare +n ref; printf '<%s>' \"$ref\"; declare -p ref", "3C615BFF5D3E6465636C617265202D2D207265663D2427615B5C3337375D270A")]
    [InlineData("declare -n ref=$'a[\\377]'; declare -p ref", "6465636C617265202D6E207265663D2427615B5C3337375D270A")]
    public async Task RetainsTargetBytesAcrossConsumers(string script, string outputHex)
    {
        var result = await EndToEndHarness.RunScriptBytesAsync(script, EndToEndHarness.BuildTree([]));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Convert.FromHexString(outputHex), result.StdOut);
        Assert.Empty(result.StdErr);
    }

    [Theory]
    [InlineData("export")]
    [InlineData("readonly")]
    public async Task AttributeDiagnosticsRetainElementTargetBytes(string builtin)
    {
        var script = "declare -A a=(); declare -n r=$'a[\\377]'; " + builtin + " r";
        var result = await EndToEndHarness.RunScriptBytesAsync(script, EndToEndHarness.BuildTree([]));
        var expected = ByteMemoryBuilder.CreateUnaccounted(0).Append("line 1: "u8).Append(ShellValue.FromText(builtin).Bytes)
            .Append(": `a["u8).Append(0xff).Append("]': not a valid identifier\n"u8).ToMemory();

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.StdOut);
        Assert.Equal(expected.ToArray(), result.StdErr);
    }

    [Fact]
    public void CloneAndRestoreKeepTypedElementTargetsOutOfWholeVariableLookup()
    {
        var variables = Variables.CreateEmpty();
        var target = ShellValue.FromBytes(new byte[] { (byte)'a', (byte)'[', 0xff, (byte)']' });
        Assert.True(variables.TrySetNameref("ref", target));
        var clone = variables.Clone();
        Assert.True(clone.TrySetNameref("ref", ShellValue.FromText("other")));
        Assert.Equal(target, variables.Namerefs["ref"]);

        clone.CopyBindingFrom(variables, "ref");
        Assert.Equal(target, clone.Namerefs["ref"]);
        Assert.True(clone.TryResolveBinding("ref", selectOwner: null, out var binding));
        Assert.Equal(VariableReferenceKind.Element, binding.Reference.Kind);
        Assert.Equal("a", binding.Reference.Name);
        Assert.Equal(new byte[] { 0xff }, binding.Reference.Subscript.Bytes.ToArray());
        Assert.False(clone.TryGetScalar("ref", out _));
        Assert.Equal(string.Empty, clone.ResolveNamerefName("ref"));
    }
}
