# Test ownership

Add regressions beside the code that owns the invariant. Keep separate cases
when they establish different behavior, such as a stepped test for write order
and an integrated test for output and file effects.

## Pick the boundary

| Invariant | Examples under `tests/Lokad.Bash.Tests/` |
| --- | --- |
| Syntax, offsets and quote provenance | `ParserTests.cs`, `ParserCommandUnitTests.cs`, `ParserHereDocumentTests.cs` |
| Expansion, bytes and binding effects | `ByteValuedWordTests.cs`, `ConditionalExpansionTests.cs`, `ArithmeticBindingTests.cs` |
| Scope, admission and cleanup | `PrefixScopeOwnershipTests.cs`, `SourceMemoryLifetimeTests.cs`, `DescriptorMemoryTests.cs` |
| Alias sharing and pending I/O | `DescriptorBindingsTests.cs`, `DescriptorReferenceTests.cs`, `HereInputLifetimeTests.cs` |
| Visible status, output and effects | `EndToEnd/` and `ConformanceTests.cs` |

`EndToEndHarness.RunScriptAsync` prepares the full script. `TestHost.RunAsync`
exercises the public command-unit reader, including earlier effects before a
later syntax failure. Use `BothExecutionModes` when the same assertions should
hold through both. The fixtures use synthetic commands and files.

Use controlled pending reads, writes and closes to test cancellation and
ownership. Await cleanup before checking refunds. For synchronous allocation,
use caller-thread measurements and vary dimensions independently, such as
binding width and frame depth. Benchmark asynchronous allocation separately
from live-memory admission.

## Verify the build

Install the SDK in `global.json` and the .NET 10 SDK, as in CI. Both targets
use the ASP.NET Core shared framework for checkout tests. Run
`dotnet test Lokad.Bash.slnx -c Release`. CI also performs locked restore,
packs on Windows and Linux, and verifies the package on both runtimes.

CI also runs the benchmark harness's `verify-gates`, `micro-verify` and
`build-check` developer checks. For `verify-gates`, run `prepare DIRECTORY`,
`verify-managed DIRECTORY`, and `verify-gates DIRECTORY` on the same target
framework. To require the fresh-process checks as CI does, run
`verify-process DIRECTORY` before `verify-gates DIRECTORY --require-process`.

Use `pwsh -NoProfile -File ./scripts/Test-NuGetPackage.ps1 -PackagePath <nupkg>`
to restore the public consumer from an isolated feed and cache. It checks the
archive's asset layout and empty runtime dependency groups, verifies the loaded
assembly and records the probe results. Install the .NET 10 targeting and
app-host packs requested by the selected .NET 11 SDK. The isolated feed
contains only the Lokad.Bash package. Evidence defaults to
`artifacts/package-validation` and includes the restore log.

CI supplies `-SymbolPackagePath <snupkg>` to verify both portable PDBs
against the DLLs in the runtime package.

## Verify against GNU Bash

The [conformance catalog][catalog] pins reference versions and binary hashes.
Compare status, exact stdout and stderr bytes and the complete synthetic file
tree. `files` plus `fileEffects` defines the default expected tree, with
effects overriding fixture files at the same path. `finalEntries` can
specify the complete tree outright for renames, removals or empty
directories. When supplied, both the explicit tree and the listed file
effects must match the observed entries. A declared GNU diagnostic prefix
adds bytes at the specified offset in the reference expectation. The managed
expectation uses the shared stderr bytes from the catalog.

Paths in all three lists are relative to the fixture root and use forward
slashes. Empty components, `.`, `..`, backslashes, colons, and NUL are
rejected before any fixture input is created. Paths must be distinct under
ordinal comparison within each list. The native runner also checks that
the resolved paths stay within the fixture directory and retain their
relative spelling.

Run `pwsh -NoProfile -File ./scripts/Verify-GnuBash.ps1` with the pinned
`-ReferencePath` and a fresh `-OutputPath`. On Windows, use the pinned MSYS
executable or add `-WslDistribution Ubuntu` for the Linux reference. Linux `C.utf8` covers
character semantics. The verifier uses `TZ=UTC0` and records explicit
reference exclusions and managed departures.

Direct Linux verification checks and launches one owned copy of the pinned
Bash executable per run. Its loader, libraries and locale data come from
the Linux host. The MSYS and WSL paths verify the executable in its live
installation before using that installation for the cases.

See the [benchmark guide](BENCHMARKS.md) for correctness gates and measurement.

[catalog]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
