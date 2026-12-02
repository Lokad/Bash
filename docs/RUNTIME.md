# Runtime contracts

`Syntax.Parser` creates immutable syntax. `Evaluation.Evaluation` owns shell
state and emits typed operations. `Engine` drives those operations through
`IBashHost`. Nested evaluation, command substitution and pipeline stages use
the same execution and cleanup path. The application controls external effects.

## Entry points

| Use | Entry point |
| --- | --- |
| Execute source | `BashScript.RunAsync(host, source, options, cancellationToken)` runs a fresh script, owns its evaluation scope and returns exit status and final working directory. |
| Inspect or reuse syntax | Use `Parser.TryParse` or `Parser.Parse` to prepare the complete input, then create an evaluator for each execution. Keep source storage immutable and live through all syntax users. |
| Embed or step an evaluator | Drive the evaluator through `Engine.RunAsync` or consume its typed operations. A caller-owned evaluation scope can retain evaluator state after execution. Keep it alive through the last user. |

The public script runner, hosted command strings, `source`, `eval` and reached
EXIT actions read complete command units. Quoting, continuations, compound
syntax and pending here-documents determine where a unit ends. A later syntax
error preserves earlier units' effects. Full-source preparation rejects
invalid syntax before execution. Diagnostics use the reached reader and active
stderr mapping. Retained function definitions keep their original source
owner and coordinates after the reader returns.

Source and shell values preserve bytes. LF ends physical source lines. CR and
malformed UTF-8 remain data until an operation requires validated text.

## Host operations

- `IBashHost` supplies command resolution and launch, filesystem queries and
  updates, descriptor I/O, pipes, timing and memory admission. It may also
  supply a monitored execution context. Scope that context to its descriptors
  and keep it through cleanup.
- `BeginCommandFileLookups` lets a host share filesystem lookup work within
  one simple command. The engine starts the scope at the first lookup,
  including lookups during argument and redirection expansion, and awaits
  disposal after command settlement. Nested commands and pipeline stages get
  independent scopes. Returned listings, snapshots and descriptors keep their
  usual contracts after the scope closes.
- Resolve each requested command in order. An expected lookup failure belongs
  to that operand, and a successful lookup leaves launch as a separate outcome.
  Use the invocation's working directory for relative paths independently of
  `PWD`. Preserve raw traversal and final-link policy when resolving paths.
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
  A read buffer is borrowed until disposal. Mark the consumed prefix before
  disposal, which leaves unconsumed bytes available to aliases. Retain or copy
  bytes before the buffer ends and dispose it before waiting on another
  operation on that descriptor.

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
