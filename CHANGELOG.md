# Changelog

## Unreleased

### Upgrading from 0.1.0

- **Execution budgets.** Remove `CommandAllocationBudget`, `AllocationAllowance`,
  `ArgumentCopyAllowance`, and the argument-copy charge and rejection members.
  `CommandContext` and `CommandInvocation.CreateWithInheritance` no longer
  take budgets or prepaid counts. Hosts admit argument copies under their own
  scopes and pass a shared `IMemoryBudget` to nested hosts. Live-memory admission,
  cancellation and structural guards replace cumulative execution quotas.
- **Fresh hosts.** Drop the parent `CommandInvocation` argument from
  `ShellEvaluationStartup.CreateForNewHost` and `BashScript.RunAsync`.
  The new host supplies its own environment and descriptors. Give both hosts
  the same `IMemoryBudget` when they share a memory allowance.
- **Conditionals.** Remove `ConditionalEvaluation`. Execute conditionals through
  `BashScript` or parsed syntax and `Engine`. `ConditionalCommand` is an
  immutable class with a read-only `Expression` and a validating source
  constructor. Use `Parser.TryParse` for a non-throwing syntax result.
- **Patterns.** Remove `ByteGlobMatcher`, `ByteGlobPattern` and their related
  types. For shell-word pattern matching, use `TextGlobMatcher.MatchUtf8`
  with an empty `GlobMaskSpan`, `requireEnd: true` and a cancellation token.
  It matches UTF-8 scalar values with malformed-input byte fallback.
  Applications own raw-byte, ASCII-insensitive and globstar pathname policies.
  Pattern matching uses cancellation in place of a step-count limit.

### Shell behavior

- Add context-sensitive `errexit` and EXIT handling, foreground `PIPESTATUS`,
  and complete command-unit execution for scripts, `source`, `eval` and
  reached trap actions. Earlier units retain their effects after a later
  syntax error. Prepared parsing still validates the complete input.
- Add shell option support for tracing, verbose and syntax-only readers,
  nounset, one-command mode, automatic export and trailing assignments.
  Add supported `shopt` settings for pipeline, pathname, declaration,
  prompt and input behavior. Expose readonly option lists and shell identity,
  call-stack, execution-string and directory-stack variables.
- Improve byte-preserving expansion, arithmetic and conditionals. Add POSIX
  bracket atoms, scoped regex captures, brace and tilde forms, array and
  nameref handling, parameter transforms and legacy arithmetic and capture
  syntax. Improve source coordinates, quoting and function display and export.
- Extend directory navigation, `getopts`, `read`, `mapfile`, `readarray`,
  declaration builtins, `echo` and `printf`. Preserve reached operand order,
  temporary bindings, selected descriptors and diagnostic status.
- Extend descriptor moves, variable allocations, file captures and here-input.
  Apply `|&` after explicit stage redirects and preserve logical alias and
  cleanup order across nested commands.
- Add `compgen -c` with optional host command enumeration.
- Add `<(command)` with host-backed readable pipes.

### Runtime and tooling

- Add opt-in host scopes for filesystem lookups within a simple command,
  including argument and redirection expansion.
- Enforce ordered host response counts, require owners for nonempty descriptor
  reads, and reject closed or aliased handles where a successful acquisition
  requires open descriptors. Use `DescriptorReadBufferOwner.Borrow` for reads
  with bytes and the terminal factories for empty EOF or failure results.
  Known file sizes must be nonnegative. `BoundedReadResult.Failed` requires a
  descriptor read error.
- Disposing a descriptor write stream stops further writes through that
  adapter. The descriptor stays with its caller.
- Share parsed syntax, binding and descriptor snapshots, and reusable
  workspaces. Avoid repeated traversal of unaffected entries. Keep memory
  charged through retained values, pending I/O and cleanup, then refund it
  at the owning boundary.
- Add pinned GNU Bash correctness fixtures, guarded benchmark and allocation
  lanes, and isolated installed-package verification on Windows and Ubuntu
  with .NET 10 and .NET 11.
  [Compatibility][compatibility] · [Benchmarks][benchmarks]

## 0.1.0

Initial standalone byte-oriented Bash parser, operation-based evaluator and
host contracts. Included streaming pipelines, descriptor ownership,
cooperative resource limits and a bounded .NET regex match. Targeted
.NET 10 and .NET 11 with portable symbols and SourceLink.

[compatibility]: docs/COMPATIBILITY.md
[benchmarks]: docs/BENCHMARKS.md
