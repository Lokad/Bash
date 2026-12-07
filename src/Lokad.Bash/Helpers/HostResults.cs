using System;
using System.Collections.Generic;

namespace Lokad.Bash.Helpers;

/// <summary>Validates the size of an ordered host response before its results are consumed.</summary>
internal static class HostResults
{
    internal static IReadOnlyList<T> RequireCount<T>(IReadOnlyList<T>? results, int count, string operation)
    {
        if (results is null || results.Count != count)
            throw new InvalidOperationException($"Host returned an unexpected number of {operation} results.");
        return results;
    }

    internal static T Single<T>(IReadOnlyList<T>? results, string operation) => RequireCount(results, 1, operation)[0];
}
