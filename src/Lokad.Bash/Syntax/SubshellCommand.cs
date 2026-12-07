namespace Lokad.Bash.Syntax;

/// <summary>
/// Represents a subshell command of the form (list).
/// </summary>
/// <remarks>
/// Subshells execute lists in a separate shell environment.
/// </remarks>
/// <param name="Body">The list body executed in the subshell.</param>
public sealed record SubshellCommand(ICommand Body) : ICommand
{
    private ICommand _body = Body;

    /// <summary>The list body executed in the subshell.</summary>
    public ICommand Body
    {
        get => _body;
        init
        {
            if (!ReferenceEquals(_body, value))
                AuthoredTimingPortable = null;
            _body = value;
        }
    }

    // Timing runs inside the subshell, but renders at the authored prefix.
    internal bool? AuthoredTimingPortable { get; init; }
}
