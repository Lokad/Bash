using System.Reflection;
using Xunit.Sdk;

namespace Lokad.Bash.Tests;

internal sealed class BothExecutionModesAttribute(params object?[] arguments) : DataAttribute
{
    public override IEnumerable<object?[]> GetData(MethodInfo testMethod)
    {
        yield return [false, ..arguments];
        yield return [true, ..arguments];
    }
}
