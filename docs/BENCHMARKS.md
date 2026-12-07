# Benchmarks

## Hot results

The `3da622e` snapshot ran at or below 1× GNU Bash elapsed time in all 57
workloads in the published corpus.
**The highest ratio was 0.956×**, for scale-256 small prefix assignments.
Lower is better.

The December 4–5, 2026 measurements used Ubuntu x64, .NET
`11.0.0-rc.3.26522.148` and pinned GNU Bash 5.2.21. The 62 measurements
include independent repeats for cases closest to parity.

| Workload | Scale 16 | Scale 64 | Scale 256 |
| --- | ---: | ---: | ---: |
| Small prefix assignments | 0.941× | 0.946× | 0.956× |
| Formatted output | 0.901× | 0.931× | 0.948× |
| Positional shifts | 0.946× | 0.813× | 0.774× |
| Function calls with three arguments | 0.935× | 0.892× | 0.854× |
| Arithmetic and branching | 0.934× | 0.872× | 0.871× |
| IFS splitting | 0.864× | 0.750× | 0.657× |
| Wide prefix assignments | 0.847× | 0.782× | 0.655× |
| Array aggregation | 0.811× | 0.680× | 0.591× |
| Parameter slicing and length | 0.799× | 0.710× | 0.696× |
| Raw byte output | 0.788× | 0.780× | 0.720× |
| Function calls with many arguments | 0.779× | 0.551× | 0.308× |
| Unicode patterns | 0.753× | 0.420× | 0.219× |
| Malformed-byte patterns | 0.749× | 0.461× | 0.181× |
| Quoted literal operands | 0.699× | 0.639× | 0.559× |
| Sparse indexed-array windows | 0.697× | 0.462× | 0.134× |
| No-match patterns | 0.631× | 0.537× | 0.165× |
| Global literal replacement | 0.567× | 0.322× | 0.119× |
| Unicode parameter slicing | 0.534× | 0.328× | ≤0.250× |
| Prefix and suffix patterns | ≤0.532× | ≤0.341× | ≤0.023× |

Batch medians from individual measurements for four cases near parity.

| Workload | Work units per timed batch | Lokad.Bash ms | Bash ms |
| --- | ---: | ---: | ---: |
| Small prefix assignments, scale 256 | 262,144 | 618 | 644 |
| Formatted output, scale 256 | 65,536 | 172 | 183 |
| Small prefix assignments, scale 64 | 131,072 | 336 | 355 |
| Positional shifts, scale 16 | 262,144 | 447 | 468 |

## Measurement method

Both engines prepare the same driver and run identical batches in resident
processes. Each measurement uses three launches per engine. Each launch
discards at least six warmup batches and keeps seven. Startup and source
preparation precede those batches. Retained elapsed time includes loop
control, live output and any JIT work reached during the sample. The runner
checks exit status, stdout bytes and stderr timing records. The observed
regular-file set must be empty.

The ratio divides Lokad.Bash's elapsed median by GNU Bash's. Each engine
reports the median of its three launch medians. Cases with repeat
measurements use the median of their ratios. A **≤** result uses 50 ms
divided by the shortest Bash sample when all Lokad.Bash samples fall below
the 50 ms floor and all Bash samples reach it.

## Setup overhead

The fresh-process `:` control measures child launch through exit and output
drain. For Lokad.Bash this includes reading the request, creating the host,
preparing and running the command, writing the child result, and disposing
the host. Parent-side staging and result verification sit outside the interval.
Across 186 launches per engine, the medians were **128.34 ms** for Lokad.Bash
and **1.34 ms** for Bash.

## Interpreter coverage

Use the warmed .NET 11 interpreter profile for input, pipelines, command
substitution, file redirects, `source`, `eval`, and shell exit handling.
The host uses in-memory descriptors, prebuilt directory listings, and a
synthetic command that checks argument and environment handoff. The
backpressure case holds the reader until the writer reaches a full buffer.
It verifies that the write waited and that the payload arrived intact.

The prepared lane times execution and evaluation cleanup with a warmed AST.
Fixture setup, bounded capture buffers, hashing, and result verification sit
outside the interval. The timed path includes copying bytes into the capture
buffer and the in-memory host callbacks. The parse lane times `Parser.Parse`
over source already in memory. Each profile warms every case, records the
raw elapsed samples and median nanoseconds per work unit, and collects
managed allocated bytes in a separate pass. Prepared receipts also report
peak admitted bytes, including pre-admitted fixture memory. These are local
.NET measurements. The published GNU Bash ratios use the resident comparison
above.

The default profile uses three sizes for scaling cases and a representative
size for byte and Unicode variants. Prefix cases vary command count and
binding width separately. The binding-width script includes one seeding
pass followed by 4,096 prefix commands. Record-width cases hold record
count fixed. Directory width, export width, associative lookup, scope depth,
nameref depth, conditional width, and here-document command units each have
their own workloads. The existing catalog remains available for targeted
runs.

```bash
catalog=artifacts/benchmarks/prepared
tool=benchmarks/Lokad.Bash.Benchmarks/bin/Release/net11.0/Lokad.Bash.Benchmarks.dll

dotnet "$tool" prepare "$catalog"
dotnet "$tool" verify-managed "$catalog"
dotnet "$tool" measure-interpreter "$catalog" prepared
dotnet "$tool" measure-interpreter "$catalog" parse
```

Add a case ID prefix to measure a focused set, such as `command-environment-width`.
Use a fresh catalog directory when preparing. Compare receipts on the same
machine and runtime with matching case inputs, fixture geometry, and work
units.

## Reproduce the comparison

Use a clean Release checkout on a quiet Linux VM with the [pinned SDK][sdk]
and [Bash binary][pins]. Set `DOTNET_ROOT` if using a side-by-side SDK.
Run from the repository root with a fresh catalog directory.

```bash
set -eu
catalog=artifacts/benchmarks/prepared
tool=benchmarks/Lokad.Bash.Benchmarks/bin/Release/net11.0/Lokad.Bash.Benchmarks.dll
native=/usr/bin/bash

dotnet restore Lokad.Bash.slnx --locked-mode
dotnet build Lokad.Bash.slnx -c Release --no-restore
for step in prepare verify-managed verify-process; do
    dotnet "$tool" "$step" "$catalog"
done
dotnet "$tool" verify-native "$catalog" "$native"
```

Catalogs use flat file names for input fixtures and expected file output.
Each name identifies one file directly in the workload directory.
The benchmark compares the final file names and byte digests. The [conformance
suite](TESTING.md#verify-against-gnu-bash) covers complete directory trees.

Choose a startup-amortized case from `catalog.json` that qualifies for direct
Linux process comparison, exits successfully, and has empty stdin and
expected stderr. Use a case with no file fixtures or expected file changes.
Use up to 4,096 repetitions. A ratio requires every retained batch on both
engines to reach 50 ms. The runner reports an upper bound when every
Lokad.Bash batch falls below 50 ms and every Bash batch reaches it. Increase
repetitions if any Bash batch falls below 50 ms or if Lokad.Bash batches
straddle the floor.
Increase warmup to as many as 64 batches if the measured samples still
trend. Create `artifacts/benchmarks/vm.json` with `quietDedicated` set to
`true` and record `machineLabel`, `isolation`, `backgroundLoad` and
`powerPolicy`. See the [test guide](TESTING.md) for the developer checks.

```bash
case_id=shift-16-amortized
repetitions=16
warmup_batches=6
dotnet "$tool" hot-check "$catalog" "$native" "$case_id" "$repetitions"
dotnet "$tool" measure-hot "$catalog" "$native" "$case_id" artifacts/benchmarks/vm.json "$repetitions" "$warmup_batches"
```

When comparing revisions, match the driver hash, expected stdout digest,
locale, work per sample, repetitions, warmup count, runtime and Bash pin.
Timing runs check the managed assemblies' embedded build revisions against
the clean checkout. Rebuild and requalify after changing revisions. Keep
the raw launch samples with the timing receipt.

A prepared catalog directory is one evidence window. The first hot check or
measurement freezes the catalog, .NET 11 managed and process reports, direct
Linux Bash report, reference pins, probe and pinned Bash executable in
`hot/evidence`. All native launches in the window use that executable with
the host Linux loader, libraries and locale data. Start with a fresh prepared
catalog if the inputs or binaries change. Keep `evidence` beside downloaded
case directories.
Run `dotnet "$tool" verify-hot-evidence CASE_DIRECTORY` to check the workload,
reference pin, frozen correctness reports and saved drivers and recompute the
ratio or upper bound. Pass several case directories to reuse qualification of
each shared evidence window while checking every receipt in argument order.
Version 4 binds the case to the saved Bash image and the digest the managed
probe computes from the timed driver bytes before parsing. Versions 3 and 4
retain one `script.bash` after checking the independently staged drivers.
Setup drivers and durations stay separate. Versions 2 through 4 include
timing transcripts and the resident managed probe's GC mode. Versions 1 and
2 use six saved timed drivers. Version 1 recomputes the summary from the
samples in its receipt.

[pins]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
[sdk]: ../global.json
