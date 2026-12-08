# Changelog

## Unreleased

- **Host API.** Implement `CreateReadablePipeAsync` and
  `TryOpenReadablePipeAsync` on `IBashHost`. Replace any use of
  `IReadablePipeHost` with `IBashHost`.

## 0.2.0

- Execute complete units in scripts, `source` and `eval`. Earlier units keep
  their effects if a later unit has a syntax error.
- Extend Bash control flow and shell state with `errexit`, EXIT traps,
  foreground `PIPESTATUS`, `lastpipe` and additional `set` and `shopt` options.
- Improve byte-preserving expansion, arithmetic, conditionals, input and
  formatting. Add `compgen -c` and host-backed readable `<(command)`.
- Reuse prepared syntax and retain memory charges through pending I/O and
  descriptor cleanup. Hosts can scope filesystem lookups to each command.

See the [compatibility guide][compatibility] for the shell subset and
[runtime contracts][runtime] for host integration.

### Upgrading from 0.1.0

- **Execution budgets.** Remove `CommandAllocationBudget`, `AllocationAllowance`,
  `ArgumentCopyAllowance`, and the argument-copy charge and rejection members.
  `CommandContext` and `CommandInvocation.CreateWithInheritance` no longer
  take budgets or prepaid counts. Admit retained argument copies under host
  scopes and share an `IMemoryBudget` with nested hosts.
- **Fresh hosts.** Drop the parent `CommandInvocation` argument from
  `ShellEvaluationStartup.CreateForNewHost` and `BashScript.RunAsync`.
  The new host supplies its own environment and descriptors.
- **Conditionals.** Remove `ConditionalEvaluation`. Execute conditionals through
  `BashScript` or `Engine`. `ConditionalCommand` has a read-only `Expression`
  and validates its source. Use `Parser.TryParse` for recoverable syntax errors.
- **Patterns.** Remove `ByteGlobMatcher`, `ByteGlobPattern` and their related
  types. For shell-word pattern matching, use `TextGlobMatcher.MatchUtf8`
  with an empty `GlobMaskSpan`, `requireEnd: true` and a cancellation token.
  Applications own raw-byte, ASCII-insensitive and globstar pathname policies.
- **Host I/O.** Return one result per batched request in order, and return
  distinct open handles for a pipe. Use `DescriptorReadBufferOwner.Borrow`
  for nonempty reads and the terminal factories for empty EOF or failure.
  Known file sizes must be nonnegative. `BoundedReadResult.Failed` requires
  a descriptor read error. A disposed descriptor write stream leaves its
  underlying descriptor with the caller.

## 0.1.0

Initial release for .NET 10 and .NET 11 with a byte-oriented parser,
operation-based evaluator, streaming pipelines and cooperative resource limits.

[compatibility]: docs/COMPATIBILITY.md
[runtime]: docs/RUNTIME.md
