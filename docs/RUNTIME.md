# Runtime contracts

`Syntax.Parser` prepares syntax for read-only reuse. Syntax can retain source
storage and command collections supplied by the caller. Keep them unchanged
and alive through their last use. `Evaluation.Evaluation` owns shell state and
emits typed operations. `Engine` drives them through `IBashHost`. Nested
evaluation, command substitution and pipeline stages use the same execution
and cleanup path. The application controls external effects.

## Entry points

| Use | Entry point |
| --- | --- |
| Execute text source | `BashScript.RunAsync(host, source, options, cancellationToken)` takes a .NET string, runs a fresh script, owns its evaluation scope and returns exit status and final working directory. |
| Inspect or reuse syntax | Use the text or `ReadOnlyMemory<byte>` overload of `Parser.TryParse` or `Parser.Parse` to prepare the complete input, then create an evaluator for each execution. |
| Embed or step an evaluator | Drive the evaluator through `Engine.RunAsync` or consume its typed operations. A caller-owned evaluation scope can retain evaluator state after execution. Keep it alive through the last user. |

The public script runner, hosted command strings, `source`, `eval` and reached
EXIT actions read complete command units. Quoting, continuations, compound
syntax and pending here-documents determine where a unit ends. A later syntax
error preserves earlier units' effects. Full-source preparation rejects
invalid syntax before execution. Diagnostics use the reached reader and active
stderr mapping. Retained function definitions keep their original source
owner and coordinates after the reader returns.

Text entry points use strict UTF-8 encoding and throw `EncoderFallbackException`
for malformed UTF-16 unless the string length already exceeds the source limit.
`BashScript.RunAsync` checks for existing cancellation before sizing source.
The byte parser overloads preserve literal source bytes, including malformed
UTF-8, and report byte offsets. Text parser overloads report UTF-16 offsets.
LF ends physical source lines and CR remains data.

Standalone helpers for applications and host commands include
`CommandLineOptionParser` for expanded byte arguments and
`DelimitedRecordReader` for records from a host descriptor.
`ResolvedPath.TryChild` builds a child path, and `PathResolution.PruneCreatePathsAsync`
prepares a list of paths for a caller's creation operation.

## Host operations

- `IBashHost` supplies command resolution and launch, filesystem queries and
  updates, descriptor I/O, pipes, timing and memory admission. It may also
  supply a monitored execution context. Scope that context to its descriptors
  and keep it through cleanup. The engine attempts monitor and timing disposal
  in order after descriptor cleanup and propagates the first exception.
  To monitor individual launches, the host calls
  `ShellExecutionContext.BeginCommand` in `RunCommandAsync` and keeps the returned
  scope through command cleanup.
- `BeginCommandFileLookups` lets a host share filesystem lookup work within
  one simple command. The engine starts the scope at the first lookup,
  including lookups during argument and redirection expansion, and awaits
  disposal after command settlement. Nested commands and pipeline stages get
  independent scopes. Returned listings, snapshots and descriptors keep their
  usual contracts after the scope closes.
- Return one result per command, path, directory or terminal request, in input
  order. The engine rejects batches with a different result count. An expected
  lookup failure belongs to that operand, and launch has its own outcome.
  Use the invocation's working directory for relative paths independently of
  `PWD`. Preserve raw traversal and final-link policy when resolving paths.
  `ResolvePathsAsync` uses `FilePathInfoRequest` to select kind, metadata or
  metadata with exact size.
- `ListCommandNamesAsync` optionally enumerates available commands for
  `compgen -c` using the host's command registry or search path. Admit any
  materialized results under the supplied budget.
- Keep established absence, typed provider failures, and completed command exit
  statuses distinct. Preserve failure detail for the component that reports it.
  The evaluator writes caller-reported launch diagnostics through the reached
  stderr before restoring redirections. Tool stderr passes through unchanged.
- `CommandInvocation` supplies byte arguments, environment, cwd, descriptors,
  exported functions and optional interpreter state. Borrow those values
  through completion and cleanup. Admit independent copies under the host's
  budget before keeping them longer. A same-host child inherits the supplied
  invocation state. Fresh-host startup uses its own environment and descriptors.
- Snapshot tokens identify immutable file versions without opening streams.
  Use `DescriptorReadBufferOwner.Borrow` for reads with bytes. Mark the
  consumed prefix before disposal, which leaves unconsumed bytes available
  to aliases. Retain or copy bytes before the buffer ends and dispose it
  before waiting on another operation on that descriptor.

See the XML documentation on `IBashHost` for individual operation contracts.

## Descriptors, pipes and cleanup

Logical descriptor numbers belong to the evaluator. Several numbers can
share one host handle. A borrowed handle stays with its caller. An owned
handle closes once after its last reference ends. Restore temporary bindings
at the owning command boundary. Persistent `exec` publication prepares each
receiving owner before changing its bindings. Preserve already-published
bindings when later work fails.

Hosts must allow overlapping producer and consumer calls. Pipes preserve byte
order and apply backpressure. Keep shared filesystem locks outside awaited
descriptor I/O. Distinguish downstream closure from a failed write. A pending
write borrows its buffer until completion, and downstream closure leaves
delivery of that entire buffer unspecified.

Here-input producers can start before their consumers. Their payload and
endpoint owners survive while a descriptor alias can still read. A pipeline or
capture waits for stages, producers and endpoint cleanup before completing.
An exceptional stage requests cancellation of its peers and preserves the
first failure. Ordinary shell statuses settle through shell flow. With
`lastpipe`, stdin restores after the caller stage even when an independently
retained alias keeps the pipe reader alive.

Readable process substitution starts the producer in its own evaluator and
streams its output while the foreground command runs. `IReadablePipeHost`
publishes each read endpoint at a temporary path that `OpenFileAsync` can
open. When the receiving command settles, the evaluator retires the path,
stops any unfinished producer, and awaits its cleanup.

## Binding and execution boundaries

- Prefix assignments take effect in their reached command scope, with
  detachment and publication at the owning boundary. Full child state keeps
  independent bindings. Positional frames restore across functions and sourced
  invocations according to their respective rules.
- Conditions expand reached operands only. Loops consume flow at the owning
  level. Word loops stage items before executing the body and select the current
  binding at each assignment, including after any integer evaluation.
- Publish command status and `PIPESTATUS` at the foreground completion boundary.
  Ordinary command arguments see the preceding status. Tested contexts suppress
  errexit where the language requires it. Reached EXIT actions see the active
  shell scope and descriptors for their invocation.
- A caller cancellation token controls the evaluation lifetime. A separate
  token can wait for an operation. Await all pending users and uncancellable
  cleanup before returning, releasing a borrow or disposing an owner. Supply
  finite application deadlines and use the host's cancellation contract.

See [compatibility](COMPATIBILITY.md) for the shell profile and
[memory admission](MEMORY.md) for ownership and refusal.
