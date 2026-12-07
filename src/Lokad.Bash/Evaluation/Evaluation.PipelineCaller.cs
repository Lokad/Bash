using System.Collections.Generic;
using System.Threading.Tasks;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Evaluation
{
    private sealed class CallerPipelineStage(
        Evaluation owner, ICommand command, ScopedEvaluation scope, DescriptorBinding input)
    {
        private static readonly IReadOnlySet<LogicalDescriptor> ReplacedInput = new HashSet<LogicalDescriptor>
        {
            LogicalDescriptor.StdIn
        };

        internal bool Started { get; private set; }
        internal EvaluationResult? Result { get; private set; }

        internal async Task RunAsync(Evaluation relay)
        {
            Started = true;
            // Nested caller stages restore the enclosing stage's operation stream and token.
            var previousTarget = owner._pipelineOperationTarget;
            var previousCancellation = owner._cancellationToken;
            owner._pipelineOperationTarget = relay;
            owner._cancellationToken = relay._cancellationToken;
            RedirectionScope? redirection = null;
            var result = default(EvaluationResult);
            var failed = true;
            try
            {
                try
                {
                    var table = owner.CaptureDescriptorBindings().Fork();
                    table.Set(LogicalDescriptor.StdIn, input);
                    var opened = new DescriptorHandleOwner();
                    opened.PrepareAdditional(1, owner.Memory.Workspace);
                    opened.AddPrepared(input.Handle);
                    owner._state.PushRedirectionTable(table, opened, ReplacedInput, owner.Memory);
                    redirection = new RedirectionScope(owner, active: true, [], []);
                    result = await owner.EvaluateCommandAsync(command, scope, negated: false).ConfigureAwait(false);
                    failed = result.ExitCode != 0;
                }
                finally
                {
                    if (redirection != null)
                    {
                        var error = await redirection.CloseAsync(failed).ConfigureAwait(false);
                        if (!failed)
                            result = await owner.ApplyCloseErrorAsync(result, error).ConfigureAwait(false);
                    }
                    else
                        await owner.CloseOwnedDescriptorAsync(input.Handle, operationFailed: true).ConfigureAwait(false);
                }
                Result = result;
            }
            finally
            {
                owner._cancellationToken = previousCancellation;
                owner._pipelineOperationTarget = previousTarget;
            }
        }
    }
}
