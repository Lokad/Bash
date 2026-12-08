# Cooperative memory admission

Share one live-memory allowance across the interpreter, host and nested
commands. The allowance estimates live storage and overlapping buffers.
Leave headroom for the CLR, small objects, native allocations and delayed
garbage collection.

## Contract

| Interface | Responsibility |
| --- | --- |
| `IMemoryBudget` | Admit a nonnegative estimate immediately or refuse it without changing accounting. Create empty scopes against the same allowance. |
| `IMemoryScope` | Own reservations and descendant scopes. Disposal refunds and invalidates the subtree. A descendant cannot outlive its parent. |
| `IMemoryReservation` | Hold the current estimate in `Bytes`. `TryResize` replaces it on success and preserves the previous estimate on refusal. |

Admission is thread-safe and immediate. Disposal is idempotent and
non-throwing. A disposed owner rejects admission and resizing. Reservation
`Bytes` becomes zero when it or an ancestor is disposed. Owners must still
settle operations and dispose runtime resources.

Use `MemoryGovernor` or an adapter to the application's governor.
`MemoryCapacity.Bytes` tracks logical use, while its reservation can hold
prepaid capacity. Every capacity adjustment requires a live scope.

## Calls, results and streaming

1. Reserve material backing, caches and temporary peaks before allocation,
   including old and new storage during replacement. Use coarse work, batch
   and result owners.
2. Keep borrowed data and its charge through the last consumer. Admit
   retained copies under their receiving owner before publication.
3. Use caller-owned scopes for formatting, whole-input reads and other
   results that survive a call. Callees dispose the scopes they create.
4. Await child work, deferred enumeration, canceled reads, borrowed writes
   and cleanup before releasing owners. Refund storage when relinquished.

## Refusal

Required refusal fails the current command. Settle pending users and
preserve earlier effects and retained charges. Distinguish refusal from
cancellation and `OutOfMemoryException`. Optional batching can decline
admission before taking ownership and use the ordinary row-by-row path.

`AsyncLineReader.TryReadToEndAsync` can try an exact-size copy before using
its regular batch path. On a limit or admission refusal during batching,
the next batch's unread bytes remain available and earlier batches stay
consumed.

## Bash integration

- Pending commands retain their workspace. Settled commands can reuse it
  while keeping surviving bindings and buffers charged.
- Source owners keep runtime source, parsed units and retained definitions
  alive through their last consumer. Public preparation remains caller-owned.
- Shared snapshots and aliases keep their original owner. Here-input,
  capture buffers and diagnostics stay charged through descriptor cleanup.
  Admit a surviving capture under its enclosing owner before retiring the
  temporary reader.

See the [runtime contracts](RUNTIME.md) for execution and host lifetime rules.
