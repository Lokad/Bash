using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;
using Lokad.Bash.Syntax;
using Lokad.Bash.Tests.EndToEnd;
using Eval = Lokad.Bash.Evaluation.Evaluation;

namespace Lokad.Bash.Tests;

internal static class ManagedReplay
{
    public static TheoryData<string, bool> CasesForModes(IEnumerable<string> names)
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in names)
        {
            data.Add(name, false);
            data.Add(name, true);
        }
        return data;
    }

    public static Task<RunResult> RunAsync(string script, bool prepared, TestHost host, IMemoryScope owner,
        CancellationToken cancellationToken) => prepared
        ? new Engine().RunAsync(new Eval(Parser.Parse(script)), host, owner, cancellationToken)
        : BashScript.RunAsync(host, script, EvaluationOptions.Default, cancellationToken);

    public static void AssertSettled(TestHost host, MemoryGovernor governor, IMemoryScope owner, bool prepared)
    {
        Assert.Equal(0, host.OpenFileCount);
        if (!prepared) Assert.Equal(0, governor.ReservedBytes);
        owner.Dispose();
        Assert.Equal(0, governor.ReservedBytes);
    }
}
