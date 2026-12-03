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

The December 3 jq VM runs used the same .NET 11 runtime, pinned Bash,
and warmup and sampling protocol.

| Workload | Interpreter | Work per timed batch | Lokad.Bash ms | bash ms | Lokad.Bash / bash |
| --- | --- | ---: | ---: | ---: | ---: |
| Positional shifts, scale 64 | `05e38cc` | 262,144 shifts | 580 | 358 | 1.620× |
| Positional shifts, scale 16 | `05e38cc` | 262,144 shifts | 723 | 449 | 1.610× |
| Positional shifts, scale 256 | `05e38cc` | 262,144 shifts | 508 | 349 | 1.456× |
| IFS splitting, scale 16 | `f1bae13` | 262,144 IFS-separated fields | 346 | 265 | 1.306× |
| Formatted output, scale 16 | `d37ad78` | 65,536 formatted records | 265 | 206 | 1.286× |
| Sparse indexed-array windows, scale 16 | `f1bae13` | 16,384 windows | 95 | 74 | 1.284× |
| Formatted output | `05e38cc` | 65,536 formatted records | 238 | 191 | 1.246× |
| Small prefix assignments | `d37ad78` | 262,144 prefix commands against eight bindings | 789 | 642 | 1.229× |
| Small prefix assignments, scale 64 | `05e38cc` | 131,072 prefix commands against eight bindings | 430 | 353 | 1.218× |
| Small prefix assignments, scale 16 | `05e38cc` | 65,536 prefix commands against eight bindings | 316 | 260 | 1.215× |
| Arithmetic and branching | `05e38cc` | 262,144 loop iterations | 374 | 309 | 1.210× |
| Raw byte output | `05e38cc` | 65,536 two-byte records | 204 | 174 | 1.172× |
| Quoted literal operands, scale 16 | `05e38cc` | 196,608 operand expansions | 181 | 156 | 1.160× |
| Function calls, scale 16 | `05e38cc` | 65,536 calls with three arguments | 221 | 191 | 1.157× |
| IFS splitting, scale 64 | `f1bae13` | 262,144 IFS-separated fields | 211 | 185 | 1.141× |
| Function calls | `d37ad78` | 262,144 calls with three arguments | 663 | 601 | 1.103× |
| Array aggregation, scale 16 | `05e38cc` | 131,072 insertions and aggregation terms | 378 | 352 | 1.074× |
| Function calls, scale 64 | `05e38cc` | 131,072 calls with three arguments | 331 | 310 | 1.068× |
| Raw operand control | `f1bae13` | 131,072 loop visits | 154 | 146 | 1.055× |
| Quoted literal operands | `f1bae13` | 786,432 operand expansions | 508 | 486 | 1.045× |
| Array aggregation | `db96f66` | 262,144 insertions and aggregation terms | 541 | 557 | 0.971× |
| Array aggregation, scale 64 | `05e38cc` | 131,072 insertions and aggregation terms | 259 | 273 | 0.949× |
| Wide prefix assignments | `dfdefce` | 32,768 temporary prefixes after 524,288 scalar assignments | 1,156 | 1,224 | 0.944× |
| Formatted operand control | `f1bae13` | 131,072 loop visits | 168 | 180 | 0.933× |
| Sparse indexed-array windows, scale 64 | `d37ad78` | 131,072 windows | 660 | 718 | 0.919× |
| Indexed insertion | `f1bae13` | 262,144 assignments | 311 | 356 | 0.874× |
| Global literal replacement | `aff1c8c` | 8,192 replacements | 74 | 105 | 0.705× |

Rows without an explicit scale use 256.

## Setup overhead

The separate fresh-process `:` control includes launching the engine,
preparing the empty command, and exiting. The initial baseline's pooled
median was **169.71 ms** for Lokad.Bash and **1.31 ms** for GNU Bash.
The `661b1d3` run's corresponding 21-launch medians were **162.90 ms**
and **1.22 ms**. Setup is outside the ratios.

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
