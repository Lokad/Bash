# Lokad.Bash

An embeddable, non-interactive Bash interpreter for .NET 10 and .NET 11.
Your application supplies command execution, filesystem access, pipes,
timing and memory admission through `IBashHost`. The package has zero
third-party runtime dependencies.

## Use it

Pass your application's host to `BashScript.RunAsync`.

```csharp
using System;
using System.Threading;
using Lokad.Bash;
using Lokad.Bash.Evaluation;

// host is your application's IBashHost implementation.
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
var result = await BashScript.RunAsync(
    host, "for name in alpha beta; do printf '%s\\n' \"$name\"; done",
    EvaluationOptions.Default, timeout.Token);
Console.WriteLine(result.ExitCode);
```

For syntax inspection or prepared execution, use `Syntax.Parser`. To step an
evaluation or retain its state, use `Evaluation.Evaluation` and `Engine`.
The [test host][test-host] shows an in-memory implementation.

Scripts follow the [documented Bash subset][compatibility]. External commands
are supplied by the host. Cancellation and memory admission are cooperative.
Applications that need OS isolation must supply it.

## Build and install locally

Install the SDK in `global.json` and the .NET 10 SDK. The
[test guide][testing] lists the prerequisites for checkout tests and
isolated package validation. Use PowerShell (`pwsh`) for package verification.
From this checkout:

```powershell
dotnet restore Lokad.Bash.slnx --locked-mode
dotnet test Lokad.Bash.slnx -c Release --no-restore
dotnet pack src/Lokad.Bash/Lokad.Bash.csproj -c Release --no-restore
pwsh -NoProfile -File ./scripts/Test-NuGetPackage.ps1 -PackagePath artifacts/nuget/Lokad.Bash.0.2.0.nupkg
```

By default, package source links point to the checkout's committed revision.
A local pack can include modified files, so its contents can differ from the
linked source. For releases, pack from a clean checkout and confirm that the
repository commit in the package's `.nuspec` matches `git rev-parse HEAD`.

From your consumer project, point NuGet to the checkout's package directory:

```powershell
dotnet add package Lokad.Bash --version 0.2.0 --source '<absolute checkout path>/artifacts/nuget'
```

This checkout prepares 0.2.0. See the [changelog][changelog] for migrations
from 0.1.0. Before 1.0, minor releases may change the public API.

## Guides

- [Compatibility][compatibility] covers syntax, options and host limits.
- [Runtime][runtime] and [memory][memory] describe embedding contracts.
- [Testing][testing] covers the pinned GNU Bash checks and package validation.
- [Benchmarks][benchmarks] gives hot .NET 11 results and reproduction steps.

[changelog]: CHANGELOG.md
[test-host]: tests/Lokad.Bash.Tests/EndToEnd/EndToEndHarness.cs
[compatibility]: docs/COMPATIBILITY.md
[runtime]: docs/RUNTIME.md
[memory]: docs/MEMORY.md
[testing]: docs/TESTING.md
[benchmarks]: docs/BENCHMARKS.md
