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

The December 3 jq VM runs used the same .NET 11 runtime and pinned Bash.
Each launch discarded six warmup batches unless indicated.
The interpreter in `dcd1c4e` matches the benchmark source in `f278ee0`.
The preceding interpreter in `4b55357` matches `53d2530`.

| Workload | Interpreter | Work per timed batch | Lokad.Bash ms | bash ms | Lokad.Bash / bash |
| --- | --- | ---: | ---: | ---: | ---: |
| Raw operand control | `f1bae13` | 131,072 loop visits | 154 | 146 | 1.055× |
| Positional shifts, scale 16 | `f278ee0` | 262,144 shifts | 459 | 446 | 1.029× |
| Arithmetic and branching, scale 16 | `f278ee0` | 262,144 loop iterations | 402 | 403 | 0.998× |
| Small prefix assignments, scale 64 | `53d2530` | 131,072 prefix commands against eight bindings | 349 | 357 | 0.978× |
| Small prefix assignments | `53d2530` | 262,144 prefix commands against eight bindings | 625 | 643 | 0.972× |
| Arithmetic and branching | `53d2530` | 262,144 loop iterations | 276 | 287 | 0.962× |
| Function calls, scale 16 | `53d2530` | 65,536 calls with three arguments | 171 | 178 | 0.961× |
| Arithmetic and branching, scale 64 | `53d2530` | 262,144 loop iterations | 300 | 313 | 0.958× |
| Small prefix assignments, scale 16 | `f278ee0` | 65,536 prefix commands against eight bindings | 235 | 247 | 0.951× |
| Formatted output, scale 16 | `53d2530` | 65,536 formatted records | 183 | 197 | 0.929× |
| Formatted operand control | `5813c16` | 131,072 loop visits | 176 | 193 | 0.912× |
| Wide prefix assignments, scale 16 | `8a91e10` | 8,192 prefix commands against 256 bindings | 215 | 239 | 0.900× |
| Function calls, scale 64 | `53d2530` | 131,072 calls with three arguments | 277 | 309 | 0.896× |
| Unicode patterns, scale 16 | `1822568` | 49,152 pattern operations | 225 | 252 | 0.893× |
| Formatted output, scale 64 | `53d2530` | 65,536 formatted records | 172 | 193 | 0.891× |
| Positional shifts, scale 64 | `f278ee0` | 262,144 shifts | 309 | 348 | 0.888× |
| Formatted output | `49aff58` | 65,536 formatted records | 175 | 197 | 0.888× |
| Function calls | `53d2530` | 262,144 calls with three arguments | 529 | 597 | 0.886× |
| Array aggregation, scale 16 | `0546e25` | 131,072 insertions and aggregation terms | 295 | 334 | 0.883× |
| Compound arithmetic control, scale 16 | `dc61491` | 262,144 loop iterations | 341 | 386 | 0.883× |
| IFS splitting, scale 16 | `53d2530` | 262,144 IFS-separated fields | 238 | 271 | 0.878× |
| Indexed insertion | `f1bae13` | 262,144 assignments | 311 | 356 | 0.874× |
| Parameter slicing and length, scale 16 | `8a91e10` | 262,144 loop iterations | 585 | 685 | 0.854× |
| Malformed-byte patterns, scale 16 | `1822568` | 131,072 pattern selections | 194 | 228 | 0.851× |
| IFS splitting, scale 64 | `56645d1` | 262,144 IFS-separated fields | 151 | 178 | 0.848× |
| Positional shifts, scale 256 | `53d2530` | 524,288 shifts | 576 | 681 | 0.846× |
| Wide prefix assignments, scale 64 | `53d2530` | 32,768 prefix commands against 1,024 bindings | 811 | 981 | 0.827× |
| Wide function calls, scale 16 | `8a91e10` | 131,072 calls with 16 arguments | 426 | 515 | 0.827× |
| Raw byte output, scale 16 | `0546e25` | 65,536 two-byte records | 148 | 179 | 0.827× |
| Quoted literal operands, scale 16 | `fdc7c5b` | 393,216 operand expansions | 243 | 295 | 0.824× |
| Raw byte output, scale 64 | `49aff58` | 65,536 two-byte records | 134 | 163 | 0.822× |
| Parameter slicing and length, scale 64 | `49aff58` | 262,144 parameter slices and length queries | 482 | 592 | 0.814× |
| Malformed-byte patterns, scale 64 | `037a964` | 131,072 pattern selections | 297 | 369 | 0.805× |
| Array aggregation, scale 64 | `49aff58` | 131,072 insertions and aggregation terms | 221 | 277 | 0.798× |
| Raw byte output | `49aff58` | 65,536 two-byte records | 131 | 165 | 0.794× |
| Parameter slicing and length | `49aff58` | 262,144 parameter slices and length queries | 442 | 566 | 0.781× |
| Quoted literal operands, scale 64 | `0546e25` | 196,608 operand expansions | 92 | 122 | 0.754× |
| Sparse indexed-array windows, scale 16 | `53d2530` | 32,768 windows | 106 | 148 | 0.716× |
| IFS splitting | `8a91e10` | 262,144 IFS-separated fields | 114 | 162 | 0.704× |
| No-match patterns, scale 16 | `1822568` | 8,192 pattern operations | 97 | 139 | 0.698× |
| Array aggregation | `49aff58` | 262,144 insertions and aggregation terms | 379 | 554 | 0.684× |
| Unicode parameter slicing, scale 16 | `0ffd67d` | 131,072 three-scalar slices | 251 | 370 | 0.678× |
| Quoted literal operands | `fdc7c5b` | 786,432 operand expansions | 315 | 466 | 0.676× |
| Global literal replacement, scale 64 | `a6ce9d0` | 32,768 replacements | 106 | 157 | 0.675× |
| Global literal replacement, scale 16 | `1822568` | 32,768 replacements | 58 | 86 | 0.674× |
| Wide function calls, scale 64 | `05e38cc` | 16,384 calls with 64 arguments | 90 | 136 | 0.662× |
| Wide prefix assignments | `53d2530` | 32,768 temporary prefixes after 524,288 scalar assignments | 798 | 1,210 | 0.660× |
| Unicode patterns, scale 64 | `a6ce9d0` | 12,288 pattern operations | 94 | 192 | 0.490× |
| Sparse indexed-array windows, scale 64 | `53d2530` | 65,536 windows | 171 | 357 | 0.479× |
| Malformed-byte patterns | `0ffd67d` | 131,072 pattern selections | 450 | 986 | 0.456× |
| Unicode parameter slicing, scale 64 | `e7a4f90` | 131,072 three-scalar slices | 259 | 609 | 0.425× |
| Global literal replacement | `a6ce9d0` | 32,768 replacements | 107 | 418 | 0.256× |
| Sparse indexed-array windows | `49aff58` | 262,144 windows | 702 | 4,816 | 0.146× |

Rows without an explicit scale use 256. Paired scale-16 medians on
`53d2530` and `f278ee0` fell from 481 to 459 ms for shifts and from
417 to 402 ms for branching. The new shift and branch launch ratios ranged
from 1.009× to 1.042× and from 0.990× to 1.036×. Scale-16 function-call
launch ratios ranged from 0.939× to 1.011× on `53d2530`.

The formatted-output and raw-output rows, formatted operand control,
scale-64 branching, scale-256 shifts, function calls with three arguments,
small prefix assignments and scale-16 wide prefixes use 12 discarded
batches. Scale-16 literal replacement and no-match patterns use 24 and 40.

Scale-256 Unicode parameter slicing on `1822568` stayed below the managed
timing floor over 16,384 slices per batch after 24 warmups. Its conservative
upper bound is **≤0.249×**.

Unmatched prefix and suffix patterns on `d72f89d` stayed below the managed
timing floor. The conservative upper bounds were **≤0.544×**, **≤0.341×**
and **≤0.023×** at scales 16, 64 and 256.

## Setup overhead

The separate fresh-process `:` control includes launching the engine,
preparing the empty command, and exiting. The `49aff58` formatted output
and shift refresh pooled 39 launches per engine. The medians were
**124.94 ms** for Lokad.Bash and **1.28 ms** for GNU Bash. Setup is
outside the ratios.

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
