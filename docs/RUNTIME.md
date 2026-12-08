# Runtime contracts

## Entry points

| Use | Entry point |
| --- | --- |
| Execute text | `BashScript.RunAsync` owns a fresh scope and returns exit status and final working directory. |
| Prepare reusable syntax | `Parser.Parse` or `Parser.TryParse` takes text or bytes. Create a fresh evaluator per execution. |
| Drive or step an evaluator | `Engine.RunAsync` drives typed operations through `IBashHost`. Callers can also consume operations directly and keep state in a caller-owned scope. |

Keep caller-supplied source and syntax collections alive and immutable through
their last use. The script runner, hosted command strings, `source`, `eval`
and reached EXIT actions read complete command units. A later syntax error
preserves earlier effects. Prepared parsing validates the entire input.
Diagnostics use the active reader and stderr. Retained functions keep their
source owner and coordinates.

Text entry points throw `EncoderFallbackException` for malformed UTF-16 within
the source length limit. `BashScript.RunAsync` checks cancellation before
sizing source. The parser reports UTF-16 offsets for text and byte offsets
for byte input, including malformed UTF-8. LF ends lines and CR is data.

Host tools can use `CommandLineOptionParser` for byte arguments,
`DelimitedRecordReader` for input records, `ResolvedPath.TryChild` for child
paths and `PathResolution.PruneCreatePathsAsync` for creation paths.

## Host operations

- `IBashHost` supplies commands, filesystem operations, descriptors, pipes,
  timing and memory. Keep optional monitoring scopes through descriptor
  cleanup. The engine then disposes monitoring and timing in order and
  propagates the first exception. To monitor launches, call
  `ShellExecutionContext.BeginCommand` in `RunCommandAsync`.
- `BeginCommandFileLookups` starts on the first lookup in a simple command,
  including expansion. Nested commands and pipeline stages get independent
  scopes. The engine awaits disposal after settlement. Results keep their
  ordinary lifetimes.
- Return one result per command, path, directory or terminal request, in
  input order. Resolve relative paths from the invocation's working
  directory, preserving traversal and final-link policy. `FilePathInfoRequest`
  selects kind, metadata or metadata with exact size.
- `ListCommandNamesAsync` optionally enumerates available commands for
  `compgen -c` using the host's command registry or search path. Admit any
  materialized results under the supplied budget.
- Distinguish established absence, typed provider failures and command exit
  statuses. Keep provider detail. The evaluator writes caller-reported launch
  errors before restoring stderr. Tool stderr passes through unchanged.
- Borrow `CommandInvocation` arguments, environment, working directory,
  descriptors, functions and interpreter state through cleanup. Admit copies
  under the host budget to retain them. Same-host children inherit invocation
  state. Fresh hosts supply their own environment and descriptors.
- File snapshots identify immutable versions without opening streams.
  `DescriptorReadBufferOwner.Borrow` lends bytes until disposal. Mark the
  consumed prefix so aliases can read the rest. Retain or copy needed bytes
  and dispose the buffer before awaiting another operation on that handle.

See the XML documentation on `IBashHost` for individual operation contracts.

## Descriptors, pipes and cleanup

Evaluator descriptor numbers can alias one host handle. Borrowed handles
stay with their caller. Owned handles close after their last reference.
Temporary bindings restore at the command boundary. Persistent `exec`
bindings admit storage before publication and survive later failures.

Hosts must allow overlapping producer and consumer calls. Pipes preserve byte
order and apply backpressure. Keep shared filesystem locks outside awaited
descriptor I/O. Distinguish downstream closure from a failed write. A pending
write borrows its buffer until completion, and downstream closure leaves
delivery of that entire buffer unspecified.

Here-input keeps payload and endpoint owners while aliases can still read.
Pipelines and captures await stages, producers and endpoint cleanup.
An exception cancels peer stages and preserves the first failure. With
`lastpipe`, stdin restores after the caller stage even if an alias keeps
the pipe reader alive.

`IBashHost.CreateReadablePipeAsync` publishes the read endpoint at a fresh
absolute path. `OpenFileAsync` uses `TryOpenReadablePipeAsync` before ordinary
file lookup. Closing the original reader retires the path. Previously opened
readers keep their handles and can drain bytes while the pipe lifetime allows
it. At command settlement the evaluator stops unfinished producers and
awaits cleanup.

## Binding and execution boundaries

- Prefix assignments take effect in their command scope and publish at the
  owning boundary. Children keep independent bindings. Functions and sourced
  calls restore their positional frames.
- Foreground completion publishes status and `PIPESTATUS`. Arguments see
  the preceding status. EXIT actions see the active shell scope and descriptors.
- The caller's cancellation token controls evaluation lifetime. A separate
  token can wait for an operation. Await pending users and uncancellable
  cleanup before releasing borrows or disposing owners.

See [compatibility](COMPATIBILITY.md) for the shell profile and
[memory admission](MEMORY.md) for ownership and refusal.
