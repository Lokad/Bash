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

The December 3 jq VM run used interpreter revision `aff1c8c` with the
same .NET 11 runtime, pinned Bash, and warmup and sampling protocol.

| Workload, scale 256 | Work per timed batch | Lokad.Bash ms | bash ms | Lokad.Bash / bash |
| --- | ---: | ---: | ---: | ---: |
| Positional shifts | 262,144 shifts | 760 | 336 | 2.262× |
| Raw operand control | 131,072 loop visits | 217 | 140 | 1.550× |
| Quoted literal operands | 786,432 operand expansions | 690 | 477 | 1.447× |
| Arithmetic and branching | 262,144 loop iterations | 430 | 306 | 1.405× |

## Setup overhead

The separate fresh-process `:` control includes launching the engine,
preparing the empty command, and exiting. The initial baseline's pooled
median was **169.71 ms** for Lokad.Bash and **1.31 ms** for GNU Bash.
The hot interpreter checkpoint's corresponding 12-launch medians were
**169.99 ms** and **1.22 ms**. Setup is outside the ratios.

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

Choose an exact case ID and enough repetitions for both engines' timed
batches to reach 50 ms. Create `vm.json` with `quietDedicated` set to `true`
and record `machineLabel`, `isolation`, `backgroundLoad` and `powerPolicy`.

```bash
case_id=pattern-replacement-256-amortized
dotnet "$tool" hot-check "$catalog" "$native" "$case_id"
dotnet "$tool" measure-hot "$catalog" "$native" "$case_id" vm.json 128
```

Keep the case, repetitions, runtime and reference fixed when comparing
revisions. Keep the raw launch samples and report the measured commit with
the ratios. [Historical fresh-process campaign][full-report].

[pins]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
[full-report]: https://github.com/Lokad/Bash/blob/e29ef3678510a3fae4ed76bf2e12222ef7f36441/BENCHMARKS.md
