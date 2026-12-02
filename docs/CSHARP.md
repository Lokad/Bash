# C# guidelines

Reuse existing code and name values and operations concretely.

## Failures and API changes

- Implement expected failure with `TryFoo` and build `Foo` on it. Preserve
  failure causes, cancellation and cleanup errors.
- Keep parameters explicit. Use a named overload or convenience method for
  common shorter calls.
- Update callers and implementations together. Check public compatibility
  and record breaking changes in the changelog.

## Values and collections

- Model absence with nullable types. Validate external input at its boundary.
  Fix violated internal contracts and avoid the null-forgiving operator.
- Use enums for closed sets and dedicated types for validated identifiers,
  paths and descriptors. Parse once and reuse the validated value.
- Use read-only collection interfaces for read-only access. Keep retained
  inputs immutable or own a copy. Use persistent collections when sharing
  and incremental updates justify them.
- Preserve shell bytes and decode explicitly where valid UTF-8 is required.
  Prefer `System.Text.Json` for new serialization.

## Ownership and concurrency

Identify owners and users through failure, cancellation and cleanup.
Continuations may still be one serialized producer. Keep latency-critical
owner loops independent and keep shared locks outside awaited descriptor I/O.
Test progress with controlled pending work. Use `ConfigureAwait(false)` for
library awaits and follow the [memory design](MEMORY.md).

## Helpers and extensibility

Use local functions for single-caller helpers, file-scoped namespaces and
sealed or readonly types where their ownership permits. Document interface,
abstract and virtual member semantics, including concurrency and cleanup.
Keep friend access in existing assembly metadata and keep test-only details
internal.
