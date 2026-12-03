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
The interpreter in `4b55357` matches the benchmark source in `53d2530`.
The preceding interpreter in `84fbb85` matches `4f62ca7`.

| Workload | Interpreter | Work per timed batch | Lokad.Bash ms | bash ms | Lokad.Bash / bash |
| --- | --- | ---: | ---: | ---: | ---: |
| Positional shifts, scale 16 | `53d2530` | 262,144 shifts | 468 | 441 | 1.061× |
| Raw operand control | `f1bae13` | 131,072 loop visits | 154 | 146 | 1.055× |
| Small prefix assignments, scale 64 | `4f62ca7` | 131,072 prefix commands against eight bindings | 362 | 355 | 1.020× |
| Small prefix assignments | `4f62ca7` | 262,144 prefix commands against eight bindings | 645 | 643 | 1.003× |
| Arithmetic and branching | `47b278a` | 262,144 loop iterations | 289 | 290 | 0.997× |
| Arithmetic and branching, scale 16 | `53d2530` | 262,144 loop iterations | 401 | 404 | 0.993× |
| Function calls, scale 16 | `4f62ca7` | 65,536 calls with three arguments | 175 | 178 | 0.983× |
| Small prefix assignments, scale 16 | `53d2530` | 65,536 prefix commands against eight bindings | 239 | 244 | 0.980× |
| Arithmetic and branching, scale 64 | `53d2530` | 262,144 loop iterations | 298 | 309 | 0.964× |
| Formatted output, scale 16 | `72a153b` | 65,536 formatted records | 192 | 203 | 0.946× |
| Wide prefix assignments | `dfdefce` | 32,768 temporary prefixes after 524,288 scalar assignments | 1,156 | 1,224 | 0.944× |
| IFS splitting, scale 16 | `4f62ca7` | 262,144 IFS-separated fields | 241 | 256 | 0.941× |
| Formatted output, scale 64 | `8a91e10` | 65,536 formatted records | 173 | 184 | 0.940× |
| Function calls, scale 64 | `8a91e10` | 131,072 calls with three arguments | 294 | 315 | 0.933× |
| Positional shifts, scale 64 | `4f62ca7` | 262,144 shifts | 320 | 350 | 0.914× |
| Function calls | `fdc7c5b` | 262,144 calls with three arguments | 559 | 613 | 0.912× |
| Formatted operand control | `5813c16` | 131,072 loop visits | 176 | 193 | 0.912× |
| Wide prefix assignments, scale 64 | `0ffd67d` | 32,768 prefix commands against 1,024 bindings | 907 | 998 | 0.909× |
| Wide prefix assignments, scale 16 | `8a91e10` | 8,192 prefix commands against 256 bindings | 215 | 239 | 0.900× |
| Unicode patterns, scale 16 | `1822568` | 49,152 pattern operations | 225 | 252 | 0.893× |
| Positional shifts, scale 256 | `56645d1` | 524,288 shifts | 606 | 679 | 0.892× |
| Formatted output | `49aff58` | 65,536 formatted records | 175 | 197 | 0.888× |
| Array aggregation, scale 16 | `0546e25` | 131,072 insertions and aggregation terms | 295 | 334 | 0.883× |
| Compound arithmetic control, scale 16 | `dc61491` | 262,144 loop iterations | 341 | 386 | 0.883× |
| Indexed insertion | `f1bae13` | 262,144 assignments | 311 | 356 | 0.874× |
| Parameter slicing and length, scale 16 | `8a91e10` | 262,144 loop iterations | 585 | 685 | 0.854× |
| Malformed-byte patterns, scale 16 | `1822568` | 131,072 pattern selections | 194 | 228 | 0.851× |
| IFS splitting, scale 64 | `56645d1` | 262,144 IFS-separated fields | 151 | 178 | 0.848× |
| Wide function calls, scale 16 | `8a91e10` | 131,072 calls with 16 arguments | 426 | 515 | 0.827× |
| Raw byte output, scale 16 | `0546e25` | 65,536 two-byte records | 148 | 179 | 0.827× |
| Quoted literal operands, scale 16 | `fdc7c5b` | 393,216 operand expansions | 243 | 295 | 0.824× |
| Raw byte output, scale 64 | `49aff58` | 65,536 two-byte records | 134 | 163 | 0.822× |
| Parameter slicing and length, scale 64 | `49aff58` | 262,144 parameter slices and length queries | 482 | 592 | 0.814× |
| Malformed-byte patterns, scale 64 | `037a964` | 131,072 pattern selections | 297 | 369 | 0.805× |
| Array aggregation, scale 64 | `49aff58` | 131,072 insertions and aggregation terms | 221 | 277 | 0.798× |
| Raw byte output | `49aff58` | 65,536 two-byte records | 131 | 165 | 0.794× |
| Parameter slicing and length | `49aff58` | 262,144 parameter slices and length queries | 442 | 566 | 0.781× |
| Sparse indexed-array windows, scale 16 | `4f62ca7` | 32,768 windows | 115 | 148 | 0.777× |
| Quoted literal operands, scale 64 | `0546e25` | 196,608 operand expansions | 92 | 122 | 0.754× |
| IFS splitting | `8a91e10` | 262,144 IFS-separated fields | 114 | 162 | 0.704× |
| No-match patterns, scale 16 | `1822568` | 8,192 pattern operations | 97 | 139 | 0.698× |
| Array aggregation | `49aff58` | 262,144 insertions and aggregation terms | 379 | 554 | 0.684× |
| Unicode parameter slicing, scale 16 | `0ffd67d` | 131,072 three-scalar slices | 251 | 370 | 0.678× |
| Quoted literal operands | `fdc7c5b` | 786,432 operand expansions | 315 | 466 | 0.676× |
| Global literal replacement, scale 64 | `a6ce9d0` | 32,768 replacements | 106 | 157 | 0.675× |
| Global literal replacement, scale 16 | `1822568` | 32,768 replacements | 58 | 86 | 0.674× |
| Wide function calls, scale 64 | `05e38cc` | 16,384 calls with 64 arguments | 90 | 136 | 0.662× |
| Sparse indexed-array windows, scale 64 | `d1f39c9` | 131,072 windows | 372 | 724 | 0.514× |
| Unicode patterns, scale 64 | `a6ce9d0` | 12,288 pattern operations | 94 | 192 | 0.490× |
| Malformed-byte patterns | `0ffd67d` | 131,072 pattern selections | 450 | 986 | 0.456× |
| Unicode parameter slicing, scale 64 | `e7a4f90` | 131,072 three-scalar slices | 259 | 609 | 0.425× |
| Global literal replacement | `a6ce9d0` | 32,768 replacements | 107 | 418 | 0.256× |
| Sparse indexed-array windows | `49aff58` | 262,144 windows | 702 | 4,816 | 0.146× |

Rows without an explicit scale use 256. The scale-16 malformed-byte
case moved from 2.622× on `e7a4f90` to 0.851× on `1822568` at the same
work count. Compact flow results and value-returning lists lowered paired
managed shift medians from 532 to 500 ms at scale 16 and from 361 to
352 ms at scale 64. Packing command coordinates then moved the paired
scale-16 shift median from 510 to 489 managed ms. A second window moved
from 516 to 502 ms, with 455 ms in Bash for the candidate.

Caching owned invocation estimates lowered the paired scale-16 shift
median from 514 to 492 managed ms (1.077×), then from 504 to 501 ms
(1.099×) in the repeat. Scale-64 shifts took 352 ms with the cache and
350 ms on the paired baseline.

The combined prefix changes lowered managed medians from 259 to 251 ms,
376 to 356 ms and 674 to 634 ms at scales 16, 64 and 256. The scale-16
shift control took 487 ms on that build and 492 ms on its paired baseline.
Scale-64 prefix launch ratios ranged from 0.980× to 1.008×. All scale-256
prefix launches were below parity.

Reusing command state reduced paired scale-16 shift and branching medians
from 496 to 482 ms and from 433 to 426 ms. Scale-16 prefixes measured
1.012× with each build.

Streamlining accounting and foreground status lowered the paired
scale-16 managed medians from 487 to 469 ms for shifts, 427 to 416 ms
for branching and 247 to 242 ms for small prefixes.

Reusing prepared assignments for ordinary scalars lowered paired branching
medians from 417 to 401 managed ms at scale 16 and from 304 to 298 ms at
scale 64. Scale-16 prefixes moved from 244 to 239 managed ms. In that
window the scale-16 shift control moved from 474 to 468 managed ms and
from 458 to 441 ms in Bash. Scale-16 branching launch ratios ranged
from 0.936× to 1.027×.

Publishing temporary prefix attributes in one binding update lowered the
scale-256 managed median from 698 to 685 ms. The candidate launch medians
were 679–690 ms and the baseline medians were 696–704 ms. At scales 16
and 64 the managed launch ranges overlapped.

Reusing prepared scalar operations in a short-circuiting assignment took
the paired scale-16 compound control from 573 / 395 ms to 341 / 386 ms.
Prepared control operands lowered the paired quoted cases from 300 to
243 managed ms at scale 16 and from 127 to 92 ms at scale 64. Prepared
function arguments lowered the paired call cases from 192 to 186 ms
and from 318 to 304 ms at the same scales.

Reading one indexed entry directly for a standalone assignment reduced paired
managed sparse-window medians from 168 to 118 ms at scale 16 and from 565 to
372 ms at scale 64.

Passing prepared literal and quoted scalar operands directly to the shared
`printf` formatter lowered paired managed medians from 233 to 190 ms,
215 to 173 ms and 213 to 175 ms across scales 16, 64 and 256. These runs
discarded 12 warmup batches per launch.

Dispatching a prepared literal `printf '%s'` through the common writer
lowered paired raw-output medians from 197 to 148 ms, 191 to 134 ms, and
184 to 131 ms across scales 16, 64, and 256. Every candidate launch was
below 1×. The scale-16 formatted-output and shift controls had overlapping
managed launch times.

Appending fields from a standalone unquoted scalar with one non-whitespace
ASCII separator lowered the paired managed IFS medians from 298 to 268 ms at
scale 16, from 167 to 154 ms at scale 64 and from 264 to 222 ms at scale 256.
Scale-16 launch ratios ranged from 0.981× to 1.039×.

Inline foreground status and smaller parser frames lowered the paired
scale-16 branching median from 474 to 464 ms. In a separate pair, binary
entry for grouped arithmetic and wider parser frames lowered the compound
control from 822 / 389 ms (2.113×) on `c6b3325` to 750 / 397 ms (1.889×)
on `5bdca73`. Extending binary entry inside parentheses lowered a later
paired run from 752 / 393 ms (1.913×) to 726 / 396 ms (1.833×) on `6e61298`.
Choosing simpler productions for grouped assignments brought a new pair
from 737 / 394 ms (1.871×) on `e86bb76` to 689 / 393 ms (1.753×) on
`cddc6f0`. Folding the nesting check into the existing parser continuation
lowered a later pair from 704 / 392 ms (1.796×) to 672 / 384 ms (1.750×)
on `d22ae5a`.

In the six-warmup no-match run, managed samples were still falling during
measurement. The runner from `b1ad59b` repeated the same workload body
at 8,192 operations per batch. With 24 and 40 discarded batches, the
medians were 0.712× and 0.698×. The scale-16 literal replacement row
uses 24 discarded batches.

The formatted-output and raw-output rows, formatted operand control,
scale-64 arithmetic and branching, scale-256 shifts, function calls with
three arguments, small prefix assignments, and scale-16 wide prefix
assignments use 12 discarded batches.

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
commit with the ratios. [Historical fresh-process campaign][full-report].

[pins]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
[full-report]: https://github.com/Lokad/Bash/blob/e29ef3678510a3fae4ed76bf2e12222ef7f36441/BENCHMARKS.md
