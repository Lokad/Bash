# Benchmarks

## Hot results

On the `3da622e` snapshot, all 57 workloads ran at or below 1× Bash elapsed
time. The highest ratio was **0.956×**. Lower is better. The 62 measurements,
including repeats near parity, used Ubuntu x64, .NET `11.0.0-rc.3.26522.148`
and pinned GNU Bash 5.2.21.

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
processes. Each of three launches per engine discards at least six warmup
batches and keeps seven. The timer includes loop control, live output and
any remaining JIT work. The runner checks status, byte output, timing records
and an empty regular-file inventory.

For each engine, take the median of the three launch medians. Divide
Lokad.Bash's result by Bash's. Repeats use the median ratio. A **≤** result
divides the 50 ms floor by the shortest Bash sample when all Lokad.Bash
samples fall below the floor and all Bash samples reach it.

## Setup overhead

The fresh-process `:` control measures launch through exit and output drain,
including child request handling, host setup and disposal. Parent staging
and verification sit outside the timer. Across 186 launches per engine, the
medians were **128.34 ms** for Lokad.Bash and **1.34 ms** for Bash.

## Interpreter coverage

The warmed .NET 11 interpreter profile uses an in-memory host for input,
pipelines, command substitution, redirects, `source` and `eval`. It checks
argument and environment handoff and verifies that a full pipe blocks its writer.

`prepared` times execution and cleanup on a warmed AST, including host
callbacks and output copies. `parse` times `Parser.Parse` over source in
memory. Setup, hashing and verification sit outside the timer. Receipts
report raw samples and median nanoseconds per work unit, allocated bytes
from a separate pass, and peak admitted bytes for prepared execution.

The default profile measures three sizes for scaling cases. Each varies one
dimension, such as record width at a fixed record count or binding width
across 4,096 prefix commands after seeding.

```bash
catalog=artifacts/benchmarks/prepared
tool=benchmarks/Lokad.Bash.Benchmarks/bin/Release/net11.0/Lokad.Bash.Benchmarks.dll

dotnet "$tool" prepare "$catalog"
dotnet "$tool" verify-managed "$catalog"
dotnet "$tool" measure-interpreter "$catalog" prepared
dotnet "$tool" measure-interpreter "$catalog" parse
```

Use a fresh catalog directory. Pass a case prefix such as
`command-environment-width` to select workloads. Compare matching inputs
and work units on the same machine and runtime.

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

The catalog compares flat file names and byte digests. The [conformance
suite](TESTING.md#verify-against-gnu-bash) checks complete directory trees.

Choose a successful, startup-amortized Linux process case with empty stdin
and stderr and no file fixtures or changes. Increase repetitions up to
4,096 if Bash falls below 50 ms or Lokad.Bash straddles the floor. If sample
times still trend, increase warmup up to 64 batches. In
`artifacts/benchmarks/vm.json` set `quietDedicated` to `true` and record
`machineLabel`, `isolation`, `backgroundLoad` and `powerPolicy`.

```bash
case_id=shift-16-amortized
repetitions=16
warmup_batches=6
dotnet "$tool" hot-check "$catalog" "$native" "$case_id" "$repetitions"
dotnet "$tool" measure-hot "$catalog" "$native" "$case_id" artifacts/benchmarks/vm.json "$repetitions" "$warmup_batches"
```

Match drivers, expected output, locale, batch sizes, warmups, runtime and
Bash pin when comparing revisions. Rebuild and requalify each checkout.
The first hot check freezes inputs, verification reports, probe and Bash
executable in `hot/evidence`. Prepare a fresh catalog when any input changes.

Keep the raw receipts and `evidence` alongside their case directories.
`dotnet "$tool" verify-hot-evidence CASE_DIRECTORY` checks the frozen inputs
and recomputes the ratio or bound. Pass several directories to reuse checks
of shared evidence.

[pins]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
[sdk]: ../global.json
