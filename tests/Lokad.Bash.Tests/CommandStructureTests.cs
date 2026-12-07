using Lokad.Bash.Syntax;

namespace Lokad.Bash.Tests;

public sealed class CommandStructureTests
{
    [Fact]
    public void MixedTreesPreserveStructuralHashAndRecordOperations()
    {
        var first = new Leaf(1);
        var second = new Leaf(2);
        var list = new ListCommand(first, ListOperator.And, second)
        {
            StartsReaderUnit = true,
            SeparatorSource = 2..4,
        };
        var pipeline = new PipelineCommand(list, PipelineOperator.PipeAndError, null!, true);
        var tree = new ListCommand(pipeline, ListOperator.Or, new Leaf(3));
        var listClone = list with { Left = new Leaf(1), StartsReaderUnit = false, SeparatorSource = default };
        var pipelineClone = pipeline with { Left = listClone };
        var treeClone = tree with { Left = pipelineClone };

        var (listLeft, listOperator, listRight) = listClone;
        var (pipeLeft, pipeOperator, pipeRight, negated) = pipelineClone;
        Assert.Equal(first, listLeft);
        Assert.Equal(ListOperator.And, listOperator);
        Assert.Same(second, listRight);
        Assert.Same(listClone, pipeLeft);
        Assert.Equal(PipelineOperator.PipeAndError, pipeOperator);
        Assert.Null(pipeRight);
        Assert.True(negated);

        Assert.True(tree.Equals(treeClone));
        Assert.True(tree == treeClone);
        Assert.Equal(RecursiveHash(list), list.GetHashCode());
        Assert.Equal(RecursiveHash(pipeline), pipeline.GetHashCode());
        Assert.Equal(RecursiveHash(tree), tree.GetHashCode());
        Assert.Equal(tree.GetHashCode(), treeClone.GetHashCode());
        Assert.False(tree.Equals(treeClone with { Left = pipelineClone with { Negated = false } }));
        Assert.False(list.Equals(listClone with { Left = null! }));
        Assert.False(pipeline.Equals(pipelineClone with { Right = first }));
        Assert.False(pipeline.Equals(null));
    }

    [Fact]
    public void ListAndPipelineKeepTheirOwnCustomLeafComparisonRules()
    {
        var calls = new List<string>();
        var shared = new ObservedCommand(calls, "shared");
        var list = new ListCommand(shared, ListOperator.Sequence, new Leaf(3));
        var pipeline = new PipelineCommand(shared, PipelineOperator.Pipe, new Leaf(3), false);

        Assert.True(list.Equals(list with { }));
        Assert.Empty(calls);
        Assert.True(pipeline.Equals(pipeline));
        Assert.Empty(calls);
        Assert.False(pipeline.Equals(pipeline with { }));
        Assert.Equal(["equals shared"], calls);

        calls.Clear();
        shared.EqualTo = list;
        var customLeft = list with { Left = shared };
        var standardLeft = list with { Left = list };
        Assert.True(customLeft.Equals(standardLeft));
        Assert.False(standardLeft.Equals(customLeft));
        Assert.Equal(["equals shared"], calls);
    }

    [Fact]
    public void OperatorsAndNegationPreserveCustomLeafCallbackOrder()
    {
        var calls = new List<string>();
        var left = new ObservedCommand(calls, "left") { EqualTo = new Leaf(10) };
        var right = new ObservedCommand(calls, "right") { EqualTo = new Leaf(20) };
        var list = new ListCommand(left, ListOperator.And, right);
        var listWithEquivalentLeaves = new ListCommand(left.EqualTo, ListOperator.Or, right.EqualTo);
        Assert.False(list.Equals(listWithEquivalentLeaves));
        Assert.Equal(["equals left"], calls);

        calls.Clear();
        var pipeline = new PipelineCommand(left, PipelineOperator.Pipe, right, false);
        var pipeWithEquivalentLeaves = new PipelineCommand(left.EqualTo, PipelineOperator.Pipe, right.EqualTo, true);
        Assert.False(pipeline.Equals(pipeWithEquivalentLeaves with { Operator = PipelineOperator.PipeAndError }));
        Assert.Equal(["equals left"], calls);

        calls.Clear();
        Assert.False(pipeline.Equals(pipeWithEquivalentLeaves));
        Assert.Equal(["equals left", "equals right"], calls);

        calls.Clear();
        _ = new ListCommand(pipeline, ListOperator.Sequence, left).GetHashCode();
        Assert.Equal(["hash left", "hash right", "hash left"], calls);
    }

    [Theory]
    [InlineData(PipelineOperator.Pipe, false)]
    [InlineData(PipelineOperator.Pipe, true)]
    [InlineData(PipelineOperator.PipeAndError, false)]
    [InlineData(PipelineOperator.PipeAndError, true)]
    public void PipelineHashMatchesCompilerGeneratedRecord(PipelineOperator op, bool negated)
    {
        var left = new HashedCommand(13);
        var right = new HashedCommand(29);
        var expected = new GeneratedPipeline(left, op, right, negated);
        Assert.Equal(expected.GetHashCode(), new PipelineCommand(left, op, right, negated).GetHashCode());
    }

    [Theory]
    [InlineData(TreeShape.LeftList)]
    [InlineData(TreeShape.RightList)]
    [InlineData(TreeShape.LeftPipeline)]
    [InlineData(TreeShape.RightPipeline)]
    [InlineData(TreeShape.Mixed)]
    public void DeepCommandTreesCompareAndHash(TreeShape shape)
    {
        var first = Build(new Leaf(1));
        var equal = Build(new Leaf(1));
        var different = Build(new Leaf(2));
        Assert.True(first.Equals(equal));
        Assert.False(first.Equals(different));
        Assert.Equal(first.GetHashCode(), equal.GetHashCode());

        ICommand Build(ICommand tree)
        {
            var other = new Leaf(0);
            for (var index = 0; index < 40_000; index++)
            {
                tree = shape switch
                {
                    TreeShape.LeftList => new ListCommand(tree, ListOperator.And, other),
                    TreeShape.RightList => new ListCommand(other, ListOperator.And, tree),
                    TreeShape.LeftPipeline => new PipelineCommand(tree, PipelineOperator.Pipe, other, true),
                    TreeShape.RightPipeline => new PipelineCommand(other, PipelineOperator.Pipe, tree, true),
                    TreeShape.Mixed when index % 2 == 0 => new ListCommand(tree, ListOperator.And, other),
                    TreeShape.Mixed => new PipelineCommand(other, PipelineOperator.Pipe, tree, true),
                    _ => throw new ArgumentOutOfRangeException(nameof(shape)),
                };
            }

            return tree;
        }
    }

    public enum TreeShape { LeftList, RightList, LeftPipeline, RightPipeline, Mixed }

    private static int RecursiveHash(ICommand? command) => command switch
    {
        ListCommand list => HashCode.Combine(RecursiveHash(list.Left), list.Operator, RecursiveHash(list.Right)),
        PipelineCommand pipeline => new GeneratedPipeline(
            new HashedCommand(RecursiveHash(pipeline.Left)), pipeline.Operator,
            new HashedCommand(RecursiveHash(pipeline.Right)), pipeline.Negated).GetHashCode(),
        _ => command?.GetHashCode() ?? 0,
    };

    private sealed record Leaf(int Value) : ICommand;

    private sealed record GeneratedPipeline(ICommand Left, PipelineOperator Operator, ICommand Right, bool Negated)
    {
        // Use the production record's type seed and let the compiler hash the fields.
        private Type EqualityContract => typeof(PipelineCommand);
    }

    private sealed class HashedCommand(int hash) : ICommand
    {
        public override int GetHashCode() => hash;
    }

    private sealed class ObservedCommand(List<string> calls, string name) : ICommand
    {
        public ICommand EqualTo { get; set; } = null!;

        public override bool Equals(object? other)
        {
            calls.Add("equals " + name);
            return ReferenceEquals(other, EqualTo);
        }

        public override int GetHashCode()
        {
            calls.Add("hash " + name);
            return 42;
        }
    }
}
