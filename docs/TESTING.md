# Testing

Keep regressions beside the code that owns the invariant. Use stepped tests
for operation order and integrated tests for output and effects.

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

Use controlled pending operations to test cancellation and refund after
cleanup. Measure synchronous allocations on the caller thread. Vary one
dimension at a time and measure managed allocation separately from admission.

## Verify the build

Install the SDK in `global.json` and the .NET 10 SDK. The checkout tests use
ASP.NET Core on both targets. Run `dotnet test Lokad.Bash.slnx -c Release`.
CI also runs locked restore and package verification on Windows and Linux.

For the [benchmark gates](BENCHMARKS.md), prepare a catalog and run
`verify-managed` on the same target as `verify-gates`. CI also runs
`verify-process` before `verify-gates DIRECTORY --require-process`, plus
`micro-verify` and `build-check`.

## Verify the package

Pack from a clean checkout and confirm the `.nuspec` repository commit
matches `git rev-parse HEAD`. Install the .NET 10 targeting and app-host packs
requested by the .NET 11 SDK. The isolated feed contains only Lokad.Bash.

~~~powershell
pwsh -NoProfile -File ./scripts/Test-NuGetPackage.ps1 `
    -PackagePath artifacts/nuget/Lokad.Bash.0.2.0.nupkg `
    -SymbolPackagePath artifacts/nuget/Lokad.Bash.0.2.0.snupkg
~~~

The verifier checks archive layout, runtime dependencies and the installed
DLLs on both targets. Supply `-SymbolPackagePath <snupkg>` to match the
portable PDBs against the DLLs. Evidence and restore logs go to
`artifacts/package-validation` by default.

## Verify against GNU Bash

The [conformance catalog][catalog] pins executable hashes and compares
status, stdout and stderr bytes, and the complete synthetic file tree.
`fileEffects` overrides `files` in the expected tree. A supplied
`finalEntries` defines the complete tree, and `fileEffects` still applies
as an independent check. A GNU diagnostic prefix adds bytes at the declared
offset in the reference stderr expectation.

Use relative paths with forward slashes and nonempty components. The runner
rejects ordinal duplicates within each list, `.`, `..`, backslashes, colons
and NUL. Resolved paths must stay within the fixture root.

Run `pwsh -NoProfile -File ./scripts/Verify-GnuBash.ps1` with the pinned
`-ReferencePath` and a fresh `-OutputPath`. On Windows, use pinned MSYS Bash
or `-WslDistribution Ubuntu` for Linux Bash. Direct Linux runs use a verified
copy with the host loader and libraries. The verifier uses `TZ=UTC0` and
records reference exclusions and managed departures.

[catalog]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
