using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Lokad.Bash.Syntax;

/// <summary>Structural operations across adjacent list and pipeline nodes.</summary>
internal static class CommandTreeStructure
{
    internal static bool AreEqual(ICommand? left, ICommand? right)
    {
        var pending = new Pending<ComparisonFrame>();
        var useObjectEquality = true;
        while (true)
        {
            if (!useObjectEquality || !ReferenceEquals(left, right))
            {
                if (left is ListCommand leftList)
                {
                    if (right is not ListCommand rightList)
                        return false;
                    if (!ReferenceEquals(leftList, rightList))
                    {
                        pending.Push(new(leftList, rightList, ComparisonStage.ListLeft));
                        left = leftList.Left;
                        right = rightList.Left;
                        useObjectEquality = true;
                        continue;
                    }
                }
                else if (left is PipelineCommand leftPipeline)
                {
                    if (right is not PipelineCommand rightPipeline)
                        return false;
                    if (!ReferenceEquals(leftPipeline, rightPipeline))
                    {
                        pending.Push(new(leftPipeline, rightPipeline, ComparisonStage.PipelineLeft));
                        left = leftPipeline.Left;
                        right = rightPipeline.Left;
                        useObjectEquality = false;
                        continue;
                    }
                }
                else
                {
                    // Lists used object.Equals. The generated pipeline comparer calls custom
                    // leaf equality even when the two references are identical.
                    var equal = useObjectEquality ? object.Equals(left, right)
                        : EqualityComparer<ICommand>.Default.Equals(left, right);
                    if (!equal)
                        return false;
                }
            }

            while (true)
            {
                if (!pending.TryPop(out var frame))
                    return true;
                if (frame.Stage == ComparisonStage.ListLeft)
                {
                    var leftList = (ListCommand)frame.Left;
                    var rightList = (ListCommand)frame.Right;
                    if (leftList.Operator != rightList.Operator)
                        return false;
                    left = leftList.Right;
                    right = rightList.Right;
                    useObjectEquality = true;
                    break;
                }

                var leftPipeline = (PipelineCommand)frame.Left;
                var rightPipeline = (PipelineCommand)frame.Right;
                if (frame.Stage == ComparisonStage.PipelineLeft)
                {
                    if (leftPipeline.Operator != rightPipeline.Operator)
                        return false;
                    pending.Push(frame with { Stage = ComparisonStage.PipelineRight });
                    left = leftPipeline.Right;
                    right = rightPipeline.Right;
                    useObjectEquality = false;
                    break;
                }

                if (leftPipeline.Negated != rightPipeline.Negated)
                    return false;
            }
        }
    }

    internal static int GetStructuralHashCode(ICommand? command)
    {
        var pending = new Pending<HashFrame>();
        while (true)
        {
            switch (command)
            {
                case ListCommand list:
                    pending.Push(new(list, null));
                    command = list.Left;
                    continue;
                case PipelineCommand pipeline:
                    pending.Push(new(pipeline, null));
                    command = pipeline.Left;
                    continue;
            }

            var hash = command?.GetHashCode() ?? 0;
            while (true)
            {
                if (!pending.TryPop(out var frame))
                    return hash;
                if (frame.LeftHash is not { } leftHash)
                {
                    pending.Push(frame with { LeftHash = hash });
                    command = frame.Node is ListCommand list ? list.Right : ((PipelineCommand)frame.Node).Right;
                    break;
                }

                hash = frame.Node is ListCommand completedList
                    ? HashCode.Combine(leftHash, completedList.Operator, hash)
                    : GetPipelineHashCode((PipelineCommand)frame.Node, leftHash, hash);
            }
        }
    }

    private static int GetPipelineHashCode(PipelineCommand pipeline, int leftHash, int rightHash)
    {
        // Preserve the record's generated hash, including its type seed and field order.
        const int multiplier = -1521134295;
        unchecked
        {
            var hash = EqualityComparer<Type>.Default.GetHashCode(typeof(PipelineCommand));
            hash = hash * multiplier + leftHash;
            hash = hash * multiplier + pipeline.Operator.GetHashCode();
            hash = hash * multiplier + rightHash;
            return hash * multiplier + pipeline.Negated.GetHashCode();
        }
    }

    private enum ComparisonStage
    {
        ListLeft,
        PipelineLeft,
        PipelineRight,
    }

    private readonly record struct ComparisonFrame(ICommand Left, ICommand Right, ComparisonStage Stage);

    private readonly record struct HashFrame(ICommand Node, int? LeftHash);

    private struct Pending<T> where T : struct
    {
        private const int InlineCapacity = 8;

        [InlineArray(InlineCapacity)]
        private struct InlineFrames
        {
            private T _first;
        }

        private InlineFrames _inline;
        private int _inlineCount;
        private Stack<T>? _overflow;

        public void Push(T frame)
        {
            if (_inlineCount < InlineCapacity)
                _inline[_inlineCount++] = frame;
            else
                (_overflow ??= new Stack<T>()).Push(frame);
        }

        public bool TryPop(out T frame)
        {
            if (_overflow is not null && _overflow.TryPop(out frame))
                return true;
            if (_inlineCount > 0)
            {
                frame = _inline[--_inlineCount];
                return true;
            }

            frame = default;
            return false;
        }
    }
}
