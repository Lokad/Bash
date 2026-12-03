using System.Collections.Generic;
using System.Threading;
using Lokad.Bash.Syntax;

namespace Lokad.Bash.Evaluation;

public sealed partial class Variables
{
    internal static readonly BindingName PipelineStatusName = "PIPESTATUS";
    private VariableSlot? _ownedPipelineStatus;

    /// <summary>Retains a fresh recovery's empty indexed binding until the shell unsets that name.</summary>
    internal bool TryKeepEmptyRecoveryPipelineStatus(EvaluationMemory memory)
    {
        if (TryGetBinding(PipelineStatusName, detachBorrowed: false, out _))
            return false;
        memory.PrepareRetainedStorage(BindingOverheadBytes + (long)ValueCapacityMultiplier * PipelineStatusName.ByteLength);
        StoreBinding(PipelineStatusName, new IndexedSlot(IndexedArray.EmptyRecoveryPipelineStatus));
        return true;
    }

    /// <summary>Publishes one completed command status without allocating an input list.</summary>
    internal void SetPipelineStatus(int status, in Evaluation.EvaluationContext context, CancellationToken cancellationToken)
    {
        if (_commandSource == null && IsUnchangedCompactStatus(_ownedPipelineStatus, status))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }
        SetPipelineStatuses(new ForegroundStatuses(status), context, cancellationToken);
    }

    /// <summary>Publishes completed foreground statuses from the caller's admitted storage.</summary>
    internal void SetPipelineStatuses(IReadOnlyList<int> statuses, in Evaluation.EvaluationContext context, CancellationToken cancellationToken) =>
        SetPipelineStatuses(new ForegroundStatuses(statuses), context, cancellationToken);

    private static bool IsUnchangedCompactStatus(VariableSlot? slot, int status) =>
        status is >= 0 and <= 9 && slot is IndexedSlot { DirectoryListing: null, RemovedDirectoryListingIndex: null } indexed
        && indexed.Value.HasCompactStatus(ShellValue.FromInteger(status));

    private void SetPipelineStatuses(ForegroundStatuses statuses, in Evaluation.EvaluationContext context, CancellationToken cancellationToken)
    {
        var name = PipelineStatusName;
        var owner = this;
        // Only the replacement is published. Reading the previous shape and attributes
        // does not require a command-local copy of the old array.
        var slot = _ownedPipelineStatus;
        if (_commandSource != null)
        {
            TryGetBinding(name, detachBorrowed: false, out slot);
            if (statuses.SingleStatus is int status && IsUnchangedCompactStatus(slot, status) && !IsBorrowedBinding(name))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return;
            }
        }
        if (slot is NamerefSlot)
        {
            if (TryResolveBinding(name, selectOwner: null, out var target)
                && target.Reference.Kind == VariableReferenceKind.Name
                && target.Owner.TryGetBinding(target.Name, detachBorrowed: false, out var resolved))
            {
                name = target.Name;
                owner = target.Owner;
                slot = resolved;
            }
            else
            {
                // An unresolved nameref leaves the local alias intact and creates global metadata.
                owner = context.GetGlobalBindingOwner(name, this);
                slot = null;
            }
        }

        // Indexed arrays accept shell metadata even when readonly. A declaration-only array
        // retains this backing privately until an explicit assignment makes it visible.
        if (slot is not (null or IndexedSlot) || slot is IndexedSlot { Value.IsRecoveryPipelineStatus: true })
            return;

        var previous = (slot as IndexedSlot)?.Value;
        var array = IndexedArray.FromForegroundStatuses(statuses, previous, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        owner.StoreBinding(name, new IndexedSlot(array) { Attributes = slot?.Attributes ?? BindingAttributes.None });
    }

    internal readonly struct ForegroundStatuses
    {
        private readonly IReadOnlyList<int>? _pipeline;
        private readonly int _status;

        internal ForegroundStatuses(int status) => _status = status;

        internal ForegroundStatuses(IReadOnlyList<int> pipeline) => _pipeline = pipeline;

        internal int Count => _pipeline?.Count ?? 1;

        internal int? SingleStatus => _pipeline == null ? _status : null;

        internal int this[int index] => _pipeline is { } pipeline ? pipeline[index] : _status;
    }
}
