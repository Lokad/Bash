using System;
using System.Threading;
using System.Threading.Tasks;

namespace Lokad.Bash.Evaluation;

/// <summary>Acquires a readable process-substitution pipe through the host.</summary>
public sealed class CreateReadablePipeOperation : EvaluationOperation<ReadablePipeCreationResult>
{
    private CreateReadablePipeOperation(TaskCompletionSource<ReadablePipeCreationResult> completion,
        CancellationToken lifetimeToken) : base(completion) => LifetimeToken = lifetimeToken;

    /// <summary>The lifetime of the substitution's producer and pipe.</summary>
    public CancellationToken LifetimeToken { get; }

    internal static Task<ReadablePipeCreationResult> AsTask(Action<EvaluationOperation> use, CancellationToken lifetime)
    {
        var completion = new TaskCompletionSource<ReadablePipeCreationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new CreateReadablePipeOperation(completion, lifetime));
        return completion.Task;
    }
}

/// <summary>Starts a readable pipe's producer and returns its completion independently of the caller.</summary>
/// <remarks>
/// Publish the completion task before waiting for the producer. Once accepted, the stage owns its
/// listed descriptors through cleanup. The task completes only after evaluation and those closes settle.
/// </remarks>
public sealed class StartReadablePipeProducerOperation : EvaluationOperation<Task<int>>
{
    private StartReadablePipeProducerOperation(TaskCompletionSource<Task<int>> completion, PipelineEvaluationStage stage,
        CancellationToken lifetimeToken) : base(completion) => (Stage, LifetimeToken) = (stage, lifetimeToken);

    /// <summary>The child evaluator and the writer owned by the stage.</summary>
    public PipelineEvaluationStage Stage { get; }
    /// <summary>The cancellation token for the producer's execution.</summary>
    public CancellationToken LifetimeToken { get; }

    internal static Task<Task<int>> AsTask(Action<EvaluationOperation> use, PipelineEvaluationStage stage,
        CancellationToken lifetime)
    {
        var completion = new TaskCompletionSource<Task<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        use(new StartReadablePipeProducerOperation(completion, stage, lifetime));
        return completion.Task;
    }
}
