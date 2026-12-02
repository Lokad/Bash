# Benchmarks

**Lokad.Bash / bash** divides Lokad.Bash's elapsed median by GNU Bash's.
**1× is parity. Lower is better.**

Current parity work measures warmed .NET 11 execution. The historical table
below measured fresh processes.

## Hot comparison

Both engines prepare the same driver and run it in a resident process. Each
engine runs six warmup batches, then seven timed batches per launch. Each
timed batch repeats the same workload with live output. The runner validates
exit status, stdout bytes, stderr timing lines and file effects. It reports
the median of three launch medians. Startup, source preparation and warmup
are outside the ratio. An untimed-lane `:` control reports fresh-process
setup separately.

Prepare and verify the benchmark catalog with the steps below. Use an exact
case ID and enough repetitions for both engines' timed batches to reach 50 ms.

```powershell
dotnet run -c Release -f net11.0 --project benchmarks/Lokad.Bash.Benchmarks --no-build -- hot-check artifacts/benchmarks/prepared /usr/bin/bash pattern-replacement-256-amortized 64
dotnet run -c Release -f net11.0 --project benchmarks/Lokad.Bash.Benchmarks --no-build -- measure-hot artifacts/benchmarks/prepared /usr/bin/bash pattern-replacement-256-amortized vm.json 64
```

## Historical fresh-process comparison

The November 14, 2026 campaign measured `c3139d7` on a quiet Ubuntu 24.04.5
x64 VM with four AMD EPYC 9V45 vCPUs. It used .NET `11.0.0-rc.3.26522.148`,
BenchmarkDotNet 0.15.8 and the pinned GNU Bash 5.2.21.
[Full campaign results][full-report].

## Representative workloads

These are the largest published startup-amortized variants (catalog scale
256). Each process repeats the body for the stated rounds. Both sides include
startup, script execution and output drain. The managed side also includes
its apphost and host setup. Each time is the median of three launch medians.

| Case | Work per process | Rounds | Lokad.Bash ms | bash ms | Lokad.Bash / bash |
| --- | --- | ---: | ---: | ---: | ---: |
| Arithmetic and branching | 262,144 loop iterations | 1,024 | 2605.757 | 277.989 | 9.37× |
| Function calls, three arguments | 262,144 calls with three arguments | 1,024 | 3319.672 | 587.138 | 5.65× |
| Function calls, 256 arguments | 16,384 calls with 256 arguments | 1,024 | 2001.702 | 571.460 | 3.50× |
| Positional shifts | 262,144 single-argument shifts | 1,024 | 2765.101 | 331.907 | 8.33× |
| Prefix assignments in a wide scope | 32,768 prefix commands against 4,096 retained bindings | 128 | 4538.015 | 1167.173 | 3.89× |
| Array aggregation | 262,144 array insertions and aggregation terms | 1,024 | 3578.582 | 537.408 | 6.66× |
| Sparse indexed-array windows | 262,144 late one-element sparse windows | 1,024 | 5368.781 | 3334.806 | 1.61× |
| IFS field splitting | 262,144 IFS-separated fields | 1,024 | 2087.858 | 160.011 | 13.05× |
| Parameter slicing and length | 262,144 parameter slices and length queries | 1,024 | 4195.145 | 559.707 | 7.50× |
| Unmatched prefix/suffix patterns | 128 unmatched prefix/suffix selections | 4 | 190.959 | 2235.445 | 0.09× |
| Global literal replacement | 64 global literal replacements | 4 | 188.166 | 1.646† | 114.32× |
| Formatted output | 32,768 formatted output records | 128 | 1810.207 | 91.602† | 19.76× |
| Raw byte output | 32,768 two-byte malformed/CR output records | 128 | 1574.284 | 81.519† | 19.31× |
| Unicode pattern operations | 48 UTF-8 prefix/suffix/replacement operations over 261 scalars | 16 | 189.949 | 7.459† | 25.47× |

† The original report flagged a short timing iteration. Ratios use the
displayed medians. The unmatched prefix/suffix row is a specific large-pattern
case. The comparison covers matched process workloads. Input, pipeline,
capture and file cases with different host boundaries have separate results
in the archive.

## Startup control

An empty command (`:`) measures the full process path, including bootstrap.
Its elapsed time stays in the workload comparisons.

| Case | Lokad.Bash ms | bash ms | Lokad.Bash / bash |
| --- | ---: | ---: | ---: |
| Empty command | 111.808 | 0.741† | 150.89× |

## Refresh the comparison

Use a clean Release checkout and the SDK in `global.json`. Run the commands
from the repository root on a quiet Linux VM. Set `DOTNET_ROOT` if using a
side-by-side installation. Choose a fresh catalog directory and use the
[pinned Bash binary][pins].

```powershell
$project = 'benchmarks/Lokad.Bash.Benchmarks'
$catalog = 'artifacts/benchmarks/prepared'
$bashReference = '/usr/bin/bash'
$case = 'arithmetic-branch-256-amortized'

dotnet restore Lokad.Bash.slnx --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
dotnet build Lokad.Bash.slnx -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
foreach ($step in 'prepare', 'verify-managed', 'verify-process', 'verify-gates', 'micro-verify', 'build-check') {
    dotnet run -c Release -f net11.0 --project $project --no-build --no-restore -- $step $catalog
    if ($LASTEXITCODE -ne 0) { throw "$step failed" }
}
dotnet run -c Release -f net11.0 --project $project --no-build --no-restore -- verify-native $catalog $bashReference
if ($LASTEXITCODE -ne 0) { throw 'Native verification failed' }
```

The verifier checks status, output bytes and final files against the catalog
and records the exact runtime and binary hashes. Preview both process lanes
with `plan`. For timing, create `vm.json` with `quietDedicated` set to `true`
and record the VM's `machineLabel`, `isolation`, `backgroundLoad` and
`powerPolicy`. Change `$case` to select another catalog case and run the two
timing commands in sequence.

```powershell
dotnet run -c Release -f net11.0 --project $project --no-build --no-restore -- plan $catalog managed-process $case
dotnet run -c Release -f net11.0 --project $project --no-build --no-restore -- plan $catalog native-process $case $bashReference
dotnet run -c Release -f net11.0 --project $project --no-build --no-restore -- measure $catalog managed-process vm.json $case
dotnet run -c Release -f net11.0 --project $project --no-build --no-restore -- measure $catalog native-process vm.json $case $bashReference
```

Keep the case, variant, runtime and reference fixed when comparing revisions.
Retain the raw reports and record the measured commit with the ratios.

[pins]: ../tests/Lokad.Bash.Tests/Conformance/cases.json
[full-report]: https://github.com/Lokad/Bash/blob/e29ef3678510a3fae4ed76bf2e12222ef7f36441/BENCHMARKS.md
