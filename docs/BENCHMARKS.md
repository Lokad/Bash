# Benchmarks

**Lokad.Bash / bash** divides the hot .NET 11 elapsed median by GNU Bash's.
**1× is parity. Lower is better.**

## Initial hot baseline

The December 2, 2026 run used the interpreter from `e5c0fb3` and the hot
driver from `0016291` on the jq Ubuntu x64 VM. It ran .NET
`11.0.0-rc.3.26522.148` and pinned GNU Bash 5.2.21. These are the first six
scale-256 workloads.

| Workload | Work per timed batch | Lokad.Bash ms | bash ms | Lokad.Bash / bash |
| --- | --- | ---: | ---: | ---: |
| Arithmetic and branching | 262,144 loop iterations | 2,049 | 292 | 7.017× |
| Raw byte output | 65,536 two-byte records | 1,124 | 172 | 6.535× |
| Formatted output | 65,536 formatted records | 1,255 | 195 | 6.436× |
| IFS splitting | 262,144 IFS-separated fields | 721 | 164 | 4.396× |
| Global literal replacement | 8,192 replacements | 164 | 109 | 1.505× |
| Unicode patterns | 768 UTF-8 pattern operations | 105 | 102 | 1.029× |

Both engines prepare the same driver and run it in a resident process. Each
launch discards six warmup batches and times seven batches. Timing covers
the repeated workload, loop control and live output. The runner verifies
status, stdout bytes, stderr timing records and file effects. Reported times
are medians of three launch medians. Startup, source preparation and warmup
are outside the ratio. The Unicode launch ratios ranged from 0.980× to
1.029×.

## Linux output checkpoint

On the same VM, `09e12bf` gives the .NET 11 probe ownership of its
redirected stdout pipe. Both builds used the interpreter source from
`c1ebeef`, identical drivers and the same parent byte collector.

| Workload | Console stream ratio | Lokad.Bash ms | bash ms | Owned pipe ratio |
| --- | ---: | ---: | ---: | ---: |
| Raw byte output | 4.690× | 312 | 159 | 1.962× |
| Formatted output | 4.714× | 390 | 185 | 2.108× |

## Hot interpreter checkpoint

On December 3, 2026, the interpreter in `f26f166d` reached parity on all
57 eligible workloads. Measured source `7135a88` used .NET
`11.0.0-rc.3.26522.148` and pinned Bash 5.2.21 on the jq Ubuntu x64 VM.
The highest ratio was **0.980×** for scale-256 small prefix assignments.

Paired scale-16 shift medians fell from 462 to 426 managed ms and
branching fell from 390 to 382 managed ms. Independent repeats verified
both cases and scale-16 small prefix assignments. The latest windows
for these workloads reported the following batch times.

| Workload | Work per timed batch | Lokad.Bash ms | Bash ms | Ratio |
| --- | ---: | ---: | ---: | ---: |
| Small prefix assignments, scale 256 | 262,144 prefix commands | 635 | 648 | 0.980× |
| Small prefix assignments, scale 16 | 65,536 prefix commands | 235 | 242 | 0.971× |
| Arithmetic and branching, scale 16 | 262,144 iterations | 380 | 398 | 0.955× |
| Positional shifts, scale 16 | 262,144 shifts | 427 | 450 | 0.949× |

The table below gives the hot ratio for all workload variants. Cases
measured in multiple windows use the median of those ratios. The **≤**
cells report conservative upper bounds from the 50 ms timing floor.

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

## Setup overhead

The fresh-process `:` control launches the engine, prepares the empty
command, and exits. Across 180 launches per engine, the medians were
**124.81 ms** for Lokad.Bash and **1.28 ms** for Bash. The hot
ratios exclude setup.

## Refresh the comparison

Use a clean Release checkout on a quiet Linux VM, the SDK in `global.json`,
and the [pinned Bash binary][pins]. Set `DOTNET_ROOT` if using a side-by-side
SDK. Run from the repository root with a fresh catalog directory.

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

Choose an exact case ID and enough repetitions (up to 4,096) for both
engines' timed batches to reach 50 ms. If all managed samples stay below
50 ms and all Bash samples reach it, the runner records an upper bound
using 50 ms divided by the shortest Bash sample. The optional final
argument increases the discarded warmup batches from six to as many as
64. Increase warmup and rerun if samples are still trending during the
measured batches. Create `vm.json` with `quietDedicated`
set to `true` and record `machineLabel`, `isolation`, `backgroundLoad`
and `powerPolicy`.

```bash
case_id=pattern-replacement-256-amortized
dotnet "$tool" hot-check "$catalog" "$native" "$case_id"
dotnet "$tool" measure-hot "$catalog" "$native" "$case_id" vm.json 128
```

Keep the case, repetitions, warmup count, runtime and reference fixed when
comparing revisions. Keep the raw launch samples and report the measured
commit with the ratios.

[pins]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
