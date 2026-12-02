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

Use the SDK in `global.json` and run `dotnet test Lokad.Bash.slnx -c Release`.
The suite targets .NET 10 and .NET 11. CI also performs locked restore, packs
on Windows and Linux, and verifies the installed package on both runtimes.

`scripts/Test-NuGetPackage.ps1 -PackagePath <nupkg>` restores the public
consumer from an isolated feed and cache. It verifies the loaded assembly
against the archive, checks for zero runtime package dependencies and records
the probe results. Evidence defaults to `artifacts/package-validation`.

## Verify against GNU Bash

The [conformance catalog][catalog] pins reference versions and binary hashes.
Compare status, exact stdout and stderr bytes and the complete synthetic file
tree. `files` plus `fileEffects` defines the default expected tree.
`finalEntries` can specify it outright for renames, removals or empty
directories. Normalize only the declared anonymous GNU diagnostic prefix.

Run `scripts/Verify-GnuBash.ps1` with the pinned `-ReferencePath` and a fresh
`-OutputPath`. On Windows, use the pinned MSYS executable or add
`-WslDistribution Ubuntu` for the Linux reference. Linux `C.utf8` covers
character semantics. The verifier uses `TZ=UTC0` and records explicit
reference exclusions and managed departures.

See the [benchmark guide](BENCHMARKS.md) for correctness gates and measurement.

[catalog]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
