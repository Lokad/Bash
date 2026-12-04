# Benchmarks

## Hot results

Lokad.Bash is at or below 1× GNU Bash elapsed time in all 57 measured
cases. **The highest ratio is 0.980×**, for scale-256 small prefix
assignments. Lower is better.

The December 3, 2026 measurements used Ubuntu x64, .NET
`11.0.0-rc.3.26522.148` and pinned GNU Bash 5.2.21. Measured source
`7135a88` matches the interpreter in `f26f166d`.

| Workload | Scale 16 | Scale 64 | Scale 256 |
| --- | ---: | ---: | ---: |
| Small prefix assignments | 0.975× | 0.964× | 0.980× |
| Arithmetic and branching | 0.961× | 0.904× | 0.893× |
| Positional shifts | 0.955× | 0.831× | 0.773× |
| Formatted output | 0.897× | 0.924× | 0.860× |
| Function calls with three arguments | 0.917× | 0.862× | 0.855× |
| IFS splitting | 0.863× | 0.765× | 0.665× |
| Wide prefix assignments | 0.851× | 0.804× | 0.656× |
| Array aggregation | 0.827× | 0.704× | 0.611× |
| Raw byte output | 0.812× | 0.822× | 0.816× |
| Unicode patterns | 0.807× | 0.384× | 0.259× |
| Function calls with many arguments | 0.805× | 0.588× | 0.294× |
| Parameter slicing and length | 0.799× | 0.738× | 0.696× |
| Malformed-byte patterns | 0.748× | 0.470× | 0.185× |
| Quoted literal operands | 0.698× | 0.608× | 0.553× |
| Sparse indexed-array windows | 0.694× | 0.475× | 0.131× |
| No-match patterns | 0.612× | 0.533× | 0.186× |
| Global literal replacement | 0.605× | 0.336× | 0.123× |
| Prefix and suffix patterns | ≤0.550× | ≤0.341× | ≤0.023× |
| Unicode parameter slicing | 0.531× | 0.325× | ≤0.248× |

Batch medians from individual measurements for four cases near parity.

| Workload | Work per timed batch | Lokad.Bash ms | Bash ms |
| --- | ---: | ---: | ---: |
| Small prefix assignments, scale 256 | 262,144 prefix commands | 635 | 648 |
| Small prefix assignments, scale 16 | 65,536 prefix commands | 235 | 242 |
| Arithmetic and branching, scale 16 | 262,144 iterations | 380 | 398 |
| Positional shifts, scale 16 | 262,144 shifts | 427 | 450 |

## Measurement method

Both engines prepare the same driver and run identical batches in resident
processes. Each measurement uses three launches per engine. Each launch
discards at least six warmup batches and times seven. Timing includes
loop control and live output. Startup, source preparation and JIT warmup
run outside the timed batches. The runner checks exit status, stdout
bytes, stderr timing records and filesystem state.

The ratio divides Lokad.Bash's elapsed median by GNU Bash's. Each engine
reports the median of its three launch medians. Cases with repeat
measurements use the median of their ratios. A **≤** result uses 50 ms
divided by the shortest Bash sample when all Lokad.Bash samples fall below
the 50 ms floor and all Bash samples reach it.

## Setup overhead

The fresh-process `:` control launches the engine, prepares the empty
command, and exits. Across 180 launches per engine, the medians were
**124.81 ms** for Lokad.Bash and **1.28 ms** for Bash.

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
for step in prepare verify-managed verify-process verify-gates micro-verify build-check; do
    dotnet "$tool" "$step" "$catalog"
done
dotnet "$tool" verify-native "$catalog" "$native"
```

Choose a case ID from `catalog.json` and enough repetitions for both
engines' timed batches to reach 50 ms. The limit is 4,096 repetitions.
Increase warmup to as many as 64 batches if the measured samples still
trend. Create `vm.json` with `quietDedicated` set to `true` and record
`machineLabel`, `isolation`, `backgroundLoad` and `powerPolicy`.

```bash
case_id=shift-16-amortized
repetitions=16
warmup_batches=6
dotnet "$tool" hot-check "$catalog" "$native" "$case_id" "$repetitions"
dotnet "$tool" measure-hot "$catalog" "$native" "$case_id" vm.json "$repetitions" "$warmup_batches"
```

Keep the case, repetitions, warmup count, runtime and reference fixed when
comparing revisions. Keep the raw launch samples and report the measured
commit with the ratios.

[pins]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
[sdk]: ../global.json
