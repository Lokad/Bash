using Lokad.Bash.Evaluation;
using Lokad.Bash.Memory;

namespace Lokad.Bash.Tests;

public sealed class ShellTrapsTests
{
    [Fact]
    public void OnlyTheInheritedTrapListingIsSharedAcrossForks()
    {
        var governor = new MemoryGovernor(64 * 1024);
        using var owner = governor.CreateScope();
        var memory = new EvaluationMemory(owner);
        var parent = new ShellTraps();
        var initialExitAction = ShellValue.FromText(": first");
        var replacement = ShellValue.FromText(": replacement");
        try
        {
            parent.Set(TrapCondition.Exit, initialExitAction, memory);
            parent.Set(TrapCondition.Terminate, ShellValue.Empty, memory);

            memory.Charge(parent.EstimateForkBackingBytes());
            var pipeline = parent.Fork(ShellForkKind.PipelineSimpleCommand);
            memory.Charge(pipeline.EstimateForkBackingBytes());
            var capture = pipeline.Fork(ShellForkKind.CommandSubstitution);
            Assert.NotSame(parent.ListedHandlers, pipeline.ListedHandlers);
            Assert.Same(pipeline.ListedHandlers, capture.ListedHandlers);

            parent.Set(TrapCondition.Exit, replacement, memory);
            Assert.Equal(initialExitAction, capture.ListedHandlers[TrapCondition.Exit]);
            Assert.True(pipeline.HasInheritedPipelineExitAction);
            Assert.False(capture.HasInheritedPipelineExitAction);

            pipeline.DiscardInheritedListing();
            pipeline.Reset(TrapCondition.Terminate);
            pipeline.Set(TrapCondition.Terminate, replacement, memory);
            Assert.Equal(replacement, pipeline.ListedHandlers[TrapCondition.Terminate]);
            Assert.Equal(ShellValue.Empty, capture.ListedHandlers[TrapCondition.Terminate]);

            capture.DiscardInheritedListing();
            Assert.Equal(ShellValue.Empty, Assert.Single(capture.ListedHandlers).Value);
            Assert.Equal(replacement, parent.ListedHandlers[TrapCondition.Exit]);
        }
        finally { memory.Finish(retainVariables: false); }

        Assert.Equal(0, governor.ReservedBytes);
    }
}
