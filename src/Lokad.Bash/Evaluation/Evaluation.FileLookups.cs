using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private (bool Active, CommandFileLookupFrame? Frame) _fileLookups;

    private FileLookupBoundary BeginFileLookupBoundary(bool active)
    {
        if (!active && !_fileLookups.Active)
            return default;
        var boundary = new FileLookupBoundary(this, _fileLookups);
        _fileLookups = (active, null);
        return boundary;
    }

    private CommandFileLookupFrame? GetFileLookupFrame() =>
        _fileLookups.Active ? _fileLookups.Frame ??= new CommandFileLookupFrame() : null;

    private readonly struct FileLookupBoundary(Evaluation? owner, (bool Active, CommandFileLookupFrame? Frame) saved)
    {
        public ValueTask EndAsync(bool commandCompleted)
        {
            if (owner == null)
                return ValueTask.CompletedTask;
            var frame = owner._fileLookups.Frame;
            owner._fileLookups = saved;
            if (frame?.Detach() is not { } scope)
                return ValueTask.CompletedTask;
            return CloseAsync(owner, scope, commandCompleted);
        }

        private static async ValueTask CloseAsync(Evaluation owner, ICommandFileLookupScope scope, bool commandCompleted)
        {
            var completion = new TaskCompletionSource<ExceptionDispatchInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
            owner.PublishOperation(new CloseCommandFileLookupScope(completion, scope));
            var failure = await completion.Task.ConfigureAwait(false);
            if (commandCompleted)
                failure?.Throw();
        }
    }
}

/// <summary>Lazily associates dispatched lookups with the reached command.</summary>
internal sealed class CommandFileLookupFrame
{
    private bool _initialized;
    private ICommandFileLookupScope? _scope;

    internal ICommandFileLookupScope? GetOrBegin(IBashHost host)
    {
        if (!_initialized)
        {
            _initialized = true;
            _scope = host.BeginCommandFileLookups();
        }
        return _scope;
    }

    internal ICommandFileLookupScope? Detach()
    {
        _initialized = true;
        var scope = _scope;
        _scope = null;
        return scope;
    }
}

internal sealed class CloseCommandFileLookupScope(
    TaskCompletionSource<ExceptionDispatchInfo?> completion, ICommandFileLookupScope scope)
    : EvaluationOperation<ExceptionDispatchInfo?>(completion)
{
    internal ICommandFileLookupScope Scope { get; } = scope;
}
