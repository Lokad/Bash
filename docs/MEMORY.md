# Cooperative memory admission

The application shares one live-memory allowance across the interpreter, host
and nested commands.

## Estimates and owners

The allowance estimates owned storage and overlaps independently of physical
collection. Leave headroom for small objects, the CLR, native allocations
and delayed GC.

## Contract

| Interface | Responsibility |
| --- | --- |
| `IMemoryBudget` | Admit a nonnegative estimate immediately or refuse it without changing accounting. Create empty scopes against the same allowance. |
| `IMemoryScope` | Own reservations and descendant scopes. Disposal refunds and invalidates the subtree. A descendant cannot outlive its parent. |
| `IMemoryReservation` | Hold the current estimate in `Bytes`. `TryResize` replaces it on success and preserves the previous estimate on refusal. |

Admission is thread-safe and non-waiting. Disposal is idempotent and
non-throwing. Disposed owners reject new admission and resizing.
Reservation `Bytes` becomes zero after reservation or ancestor disposal.
Owners serialize disposal with outstanding operations. Accounting disposal
leaves cancellation and runtime-object disposal to their owners.

Use `MemoryGovernor` or an adapter to the application's governor.
Its limit, reserved bytes and peak bytes describe estimates. Propagate the
same allowance through nested calls. `MemoryCapacity.Bytes` tracks logical use.
The underlying reservation can retain prepaid spare capacity for reuse.
Capacity changes require a live enclosing scope, including a zero-size
adjustment.

See the XML documentation for `Lokad.Bash.Memory` for individual interface
contracts.

## Calls, results and streaming

1. Reserve material backing, caches and temporary peaks before allocation,
   including old and new storage during replacement. Use coarse work, batch
   and result owners.
2. Keep borrowed data and its existing charge through the last consumer.
   A retained copy needs admission from the owner that keeps it. Callers own
   their scopes, and callees dispose scopes they create.
3. Give returned or deferred results an owner that outlives consumption.
   For standalone formatting or whole-input materialization, pass a
   caller-owned scope and keep it alive through the final consumer.
4. Await child work, deferred enumeration, cancelled reads, borrowed writes
   and cleanup before releasing their owners. Return the accounting charge
   when storage is relinquished. Releasing it has no dependency on GC.

Reuse workspace after settled commands and at safe streaming boundaries.
Keep retained values and any still-live input, output or replacement buffers
charged. Reuse an existing owner where its lifetime fits.

## Refusal

Required admission refusal fails the current command. The
command boundary reports it, settles pending users and refunds relinquished
storage. Earlier effects and retained charges survive. Avoid retries,
waiting, eviction, spilling or a change of storage strategy to recover
from a declined reservation. Keep refusal distinct from cancellation and
`OutOfMemoryException`.

An optional output batch can decline admission before it takes ownership.
The existing row-by-row path then admits and settles each reached row.

For borrowed input, `AsyncLineReader.TryReadToEndAsync` can try to copy the
remaining bytes into one exactly sized buffer. If the input exceeds the byte
limit or the optional reservation is refused, the reader uses its ordinary
batch path. Each reached batch still needs admission for any required storage.
If the next buffered batch would exceed the limit or appending it requires
storage that is refused, its unread bytes remain available to the reader.
Earlier consumed batches stay consumed.

## Bash integration

- The evaluator retains bindings and coarse command workspace. Pending
  parents keep their allowance while completed siblings reuse capacity.
  An eligible first readonly loop assignment can refund completed item
  scratch and settled document reads before reporting. Later growth still
  admits against the current budget.
- Runtime source copies and parsed command units have source owners.
  Retained definitions and active consumers extend those lifetimes. Public
  parser calls and host-side preparation remain caller-owned.
- Command-prefix and descriptor snapshots can borrow existing storage.
  A receiving owner admits private writes, retained replacements and
  overlapping backing before publication. Shared snapshots and aliases
  keep their original ownership.
- Here-input payloads, capture output, held diagnostics and pending descriptor
  cleanup stay admitted through the operations that use them. A capture
  admits any surviving result under its enclosing owner before releasing
  its temporary reader.
- Bounded input batches and reusable output buffers retire after their users
  settle. Published values keep their own allowance. Pending host operations
  can outlive the command that staged their data.

See the [runtime contracts](RUNTIME.md) for execution and host lifetime rules.
