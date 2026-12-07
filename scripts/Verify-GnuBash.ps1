# Correctness verification only. No comparative timings are collected.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ReferencePath,
    [string]$WslDistribution,
    [string]$OutputPath = 'artifacts/conformance/results.json'
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$catalogPath = Join-Path $repository 'tests/Lokad.Bash.Tests/Conformance/cases.json'
$catalogBytes = [System.IO.File]::ReadAllBytes($catalogPath)
$catalog = [System.Text.Encoding]::UTF8.GetString($catalogBytes).TrimStart([char]0xfeff) | ConvertFrom-Json
if ($catalog.schemaVersion -ne 1) { throw 'Unsupported conformance catalog schema.' }
$referenceIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($reference in $catalog.references) {
    if ($reference.id -isnot [string] -or -not $reference.id -or -not $referenceIds.Add($reference.id)) {
        throw 'Missing or duplicate conformance reference identifier.'
    }
}
$caseIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($sample in $catalog.cases) {
    if ($sample.id -isnot [string] -or $sample.id -cnotmatch '\A[a-z0-9][a-z0-9-]+\z' -or -not $caseIds.Add($sample.id)) {
        throw 'Invalid or duplicate conformance case identifier.'
    }
    if ($sample.classification -isnot [string] -or $sample.classification -cnotin @('supported', 'deviation')) {
        throw "Invalid conformance classification: $($sample.id)"
    }
    if ($sample.classification -ceq 'deviation') {
        if ($sample.reason -isnot [string] -or -not $sample.reason) {
            throw "Every deviation needs an explicit reason: $($sample.id)"
        }
        if ($sample.managedExpectation -isnot [pscustomobject]) {
            throw "Every deviation needs a managed expectation object: $($sample.id)"
        }
    }
    if ($null -eq $sample.referenceIds) { continue }
    if ($sample.referenceIds -isnot [array]) { throw "Expected an array of conformance reference selectors: $($sample.id)" }
    $selectedIds = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($selector in $sample.referenceIds) {
        if ($selector -isnot [string] -or -not $referenceIds.Contains($selector)) {
            throw "Unknown conformance reference selector: $($sample.id)"
        }
        [void]$selectedIds.Add($selector)
    }
    if ($selectedIds.Count -gt 0 -and $selectedIds.Count -ne $referenceIds.Count -and
        ($sample.referenceReason -isnot [string] -or -not $sample.referenceReason)) {
        throw "Every excluded reference needs a reason: $($sample.id)"
    }
}
$referenceTimeZone = 'UTC0'
$commandName = 'lokad-conformance'
$destination = if ([System.IO.Path]::IsPathRooted($OutputPath)) { $OutputPath } else { Join-Path $repository $OutputPath }
if (Test-Path -LiteralPath $destination) { throw "Evidence output already exists: $destination" }

function Invoke-Reference([string[]]$Arguments, [string]$Locale, [byte[]]$InputBytes, [string]$WorkingDirectory,
    [string]$Executable, [switch]$ReadFirstLine) {
    $start = [System.Diagnostics.ProcessStartInfo]::new()
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment.Clear()
    if ($WorkingDirectory) { $start.WorkingDirectory = $WorkingDirectory }
    if ([System.OperatingSystem]::IsWindows()) {
        $start.Environment['SystemRoot'] = [System.Environment]::GetFolderPath('Windows')
    }
    if ($WslDistribution) {
        $start.FileName = Join-Path ([System.Environment]::GetFolderPath('System')) 'wsl.exe'
        foreach ($argument in @('--distribution', $WslDistribution, '--exec', '/usr/bin/env', '-i',
                "LC_ALL=$Locale", "LANG=$Locale", "TZ=$referenceTimeZone", 'PATH=/usr/bin:/bin',
                '/usr/bin/timeout', '--preserve-status', '--kill-after=2s', '32s', $Executable)) {
            $start.ArgumentList.Add($argument)
        }
    } else {
        $start.FileName = $Executable
        $start.Environment['LC_ALL'] = $Locale
        $start.Environment['LANG'] = $Locale
        $start.Environment['TZ'] = $referenceTimeZone
        $start.Environment['PATH'] = if ([System.OperatingSystem]::IsWindows()) {
            'C:\Program Files\Git\usr\bin;C:\Windows\System32'
        } else { '/usr/bin:/bin' }
    }
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $stdout = [System.IO.MemoryStream]::new()
    $stderr = [System.IO.MemoryStream]::new()
    $elapsed = [System.Diagnostics.Stopwatch]::StartNew()
    $deadline = [System.Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(30))
    $process = $null
    $streams = [System.Collections.Generic.List[System.IO.Stream]]::new()
    $pending = [System.Collections.Generic.List[System.Threading.Tasks.Task]]::new()
    try {
        $process = [System.Diagnostics.Process]::Start($start)
        if ($null -eq $process) { throw 'GNU Bash did not start.' }
        $token = $deadline.Token
        $inputStream = $process.StandardInput.BaseStream
        $outputStream = $process.StandardOutput.BaseStream
        $errorStream = $process.StandardError.BaseStream
        $streams.AddRange([System.IO.Stream[]]@($inputStream, $outputStream, $errorStream))
        $pending.Add($outputStream.CopyToAsync($stdout, $token))
        $pending.Add($errorStream.CopyToAsync($stderr, $token))
        $writeInput = $inputStream.WriteAsync($InputBytes, 0, $InputBytes.Length, $token)
        $pending.Add($writeInput)
        $pending.Add($process.WaitForExitAsync($token))
        while ($pending.Count) {
            $finished = [System.Threading.Tasks.Task]::WhenAny($pending).WaitAsync($token).GetAwaiter().GetResult()
            [void]$finished.GetAwaiter().GetResult()
            if ([object]::ReferenceEquals($finished, $writeInput)) { $inputStream.Close() }
            [void]$pending.Remove($finished)
        }
        $token.ThrowIfCancellationRequested()
        $stdoutBytes = $stdout.ToArray()
        if ($ReadFirstLine) {
            $firstLine = ([System.Text.Encoding]::UTF8.GetString($stdoutBytes) -split "`n", 2)[0].TrimEnd("`r")
            return [pscustomobject]@{ exitCode = $process.ExitCode; firstLine = $firstLine }
        }
        return [pscustomobject]@{
            exitCode = $process.ExitCode
            stdoutHex = [Convert]::ToHexString($stdoutBytes).ToLowerInvariant()
            stderrHex = [Convert]::ToHexString($stderr.ToArray()).ToLowerInvariant()
        }
    } catch {
        $failure = $_
        $timedOut = $deadline.IsCancellationRequested
        $deadline.Cancel()
        foreach ($stream in $streams) {
            try { $stream.Dispose() }
            catch { Write-Warning "GNU correctness stream cleanup failed: $_" -WarningAction Continue }
        }
        $streams.Clear()
        if ($null -ne $process) {
            try {
                # Leave time for the Linux guard to retire Bash before falling back to killing its launcher.
                if ($WslDistribution) { [void]$process.WaitForExit([int][Math]::Max(0, 35000 - $elapsed.ElapsedMilliseconds)) }
                if (-not $process.HasExited) { $process.Kill($true); [void]$process.WaitForExit(2000) }
            } catch {
                Write-Warning "GNU correctness process cleanup failed: $_" -WarningAction Continue
            }
        }
        if ($pending.Count) {
            try {
                if (-not [System.Threading.Tasks.Task]::WhenAll($pending).Wait(2000)) {
                    Write-Warning 'GNU correctness streams did not settle during cleanup.' -WarningAction Continue
                }
            } catch [System.AggregateException] {
                # Settled stream tasks can reflect the cancellation and pipe closure above.
            }
        }
        if ($timedOut) { throw 'GNU correctness case exceeded its deadline.' }
        throw $failure
    } finally {
        foreach ($stream in $streams) { $stream.Dispose() }
        if ($null -ne $process) { $process.Dispose() }
        $deadline.Dispose()
        $stdout.Dispose()
        $stderr.Dispose()
    }
}

$referenceId = if ($WslDistribution -or -not [System.OperatingSystem]::IsWindows()) { 'gnu-linux' } else { 'gnu-msys' }
$reference = @($catalog.references | Where-Object id -ceq $referenceId)
if ($reference.Count -ne 1) { throw "Missing pinned reference: $referenceId" }

function Get-ExpectedReferenceStderrHex($Sample, [string]$CommandName) {
    $expected = $Sample.stderrHex
    $offsetProperty = $Sample.PSObject.Properties['referenceStderrPrefixOffset']
    if ($null -eq $offsetProperty) { return $expected }

    $offset = $offsetProperty.Value
    if (($offset -isnot [int] -and $offset -isnot [long]) -or $offset -lt 0 -or $offset -ge ($expected.Length / 2)) {
        throw "Invalid reference stderr prefix byte offset: $($Sample.id)"
    }

    # Insert the one prefix at its recorded byte position without changing authored stderr bytes.
    $prefixHex = [Convert]::ToHexString([System.Text.Encoding]::ASCII.GetBytes("${CommandName}: "))
    return $expected.Insert(2 * $offset, $prefixHex)
}

function Read-EntryPaths($Entries, [string]$Layer, [string]$FixtureRoot) {
    $paths = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($entry in $Entries) {
        $path = $entry.path
        if ($path -isnot [string]) { throw "Missing conformance $Layer path." }
        if ($path.Contains('\') -or $path.Contains(':') -or $path.Contains([char]0) -or
            @($path.Split('/') | Where-Object { $_ -cin @('', '.', '..') }).Count) {
            throw "Invalid conformance $Layer path: $path"
        }
        if (-not $paths.Add($path)) { throw "Repeated conformance $Layer path: $path" }
        $fullPath = $null
        if ($FixtureRoot) {
            $fullPath = [System.IO.Path]::GetFullPath((Join-Path $FixtureRoot $path))
            if (-not $fullPath.StartsWith($FixtureRoot + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)) {
                throw "Conformance $Layer path must stay within its isolated directory: $path"
            }
            if ([System.IO.Path]::GetRelativePath($FixtureRoot, $fullPath).Replace('\', '/') -cne $path) {
                throw "Invalid conformance $Layer path on this host: $path"
            }
        }
        [pscustomobject]@{ path = $path; fullPath = $fullPath; entry = $entry }
    }
}

function Get-ExpectedEntries($Paths, $Effects) {
    $entries = [System.Collections.Generic.SortedDictionary[string, object]]::new([StringComparer]::Ordinal)
    function Add-ExpectedFile($File) {
        $path = $File.path
        $entries[$path] = $File
        for ($separator = $path.LastIndexOf('/'); $separator -ge 0; $separator = $path.LastIndexOf('/', $separator - 1)) {
            $parent = $path.Substring(0, $separator)
            $entries[$parent] = [pscustomobject]@{ path = $parent; kind = 'directory'; contentHex = '' }
        }
    }
    if ($Paths.deriveTree) {
        foreach ($file in $Paths.files) {
            Add-ExpectedFile ([pscustomobject]@{
                path = $file.path; kind = 'file'
                contentHex = [Convert]::ToHexString([Convert]::FromHexString($file.entry.contentHex)).ToLowerInvariant()
            })
        }
        foreach ($effect in $Effects) { Add-ExpectedFile $effect }
    } else {
        foreach ($final in $Paths.finalEntries) {
            $entry = $final.entry
            if ($entry.kind -cnotin @('file', 'directory')) { throw 'Unsupported expected entry kind.' }
            $content = if ($entry.kind -ceq 'file') {
                [Convert]::ToHexString([Convert]::FromHexString($entry.contentHex)).ToLowerInvariant()
            } else { '' }
            $entries.Add($final.path, [pscustomobject]@{ path = $final.path; kind = $entry.kind; contentHex = $content })
        }
    }
    return ,$entries
}

function Test-ExpectedFileState($Paths, $ObservedEntries) {
    $effects = @(
        foreach ($effect in $Paths.effects) {
            [pscustomobject]@{
                path = $effect.path; kind = 'file'
                contentHex = [Convert]::ToHexString([Convert]::FromHexString($effect.entry.contentHex)).ToLowerInvariant()
            }
        }
    )

    function Test-ObservedEntries($Entries) {
        foreach ($entry in $Entries) {
            $observed = $null
            if (-not $ObservedEntries.TryGetValue($entry.path, [ref]$observed) -or
                $entry.kind -cne $observed.kind -or $entry.contentHex -cne $observed.contentHex) { return $false }
        }
        return $true
    }

    $expectedEntries = Get-ExpectedEntries $Paths $effects
    if ($expectedEntries.Count -ne $ObservedEntries.Count -or -not (Test-ObservedEntries $expectedEntries.Values)) {
        return $false
    }
    # An authored final tree also leaves the listed file effects as independent expectations.
    return ($Paths.deriveTree -or (Test-ObservedEntries $effects))
}

function Get-ObservedEntries([string]$Root) {
    $entries = [System.Collections.Generic.SortedDictionary[string, object]]::new([StringComparer]::Ordinal)
    $pending = [System.Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    while ($pending.Count) {
        foreach ($entry in [System.IO.Directory]::GetFileSystemEntries($pending.Pop())) {
            $path = [System.IO.Path]::GetRelativePath($Root, $entry).Replace('\', '/')
            $attributes = [System.IO.File]::GetAttributes($entry)
            $content = ''
            if ($attributes -band [System.IO.FileAttributes]::ReparsePoint) { $kind = 'symbolic-link' }
            elseif ($attributes -band [System.IO.FileAttributes]::Directory) {
                $kind = 'directory'
                $pending.Push($entry)
            } else {
                $kind = 'file'
                $content = [Convert]::ToHexString([System.IO.File]::ReadAllBytes($entry)).ToLowerInvariant()
            }
            $entries.Add($path, [pscustomobject]@{ path = $path; kind = $kind; contentHex = $content })
        }
    }
    return ,$entries
}

function Invoke-ConformanceCase($Sample, [ref]$Phase, [string]$Executable) {
    $scriptBytes = [System.Text.Encoding]::UTF8.GetBytes($sample.script)
    $scriptHash = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($scriptBytes)).ToLowerInvariant()
    if ($scriptHash -ne $sample.scriptSha256) { throw "Script hash mismatch: $($sample.id)" }
    if ($sample.referenceIds -and $referenceId -cnotin $sample.referenceIds) {
        return [pscustomobject]@{ id = $sample.id; classification = $sample.classification; passed = $null; skipped = $sample.referenceReason; actual = $null }
    }
    $expectedStderrHex = Get-ExpectedReferenceStderrHex $sample $commandName
    $Phase.Value = 'fixture'
    $fixtureRoot = Join-Path $repository ("artifacts/conformance/fixtures/" + [Guid]::NewGuid().ToString('N'))
    $paths = @{
        files = @(Read-EntryPaths $sample.files 'fixture' $fixtureRoot)
        effects = @(Read-EntryPaths $sample.fileEffects 'effect' $fixtureRoot)
        finalEntries = @(Read-EntryPaths $sample.finalEntries 'final entry' $fixtureRoot)
        deriveTree = $null -eq $sample.finalEntries
    }
    $caseFailure = $null
    try {
        [void][System.IO.Directory]::CreateDirectory($fixtureRoot)
        foreach ($file in $paths.files) {
            $content = [Convert]::FromHexString($file.entry.contentHex)
            $contentHash = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($content)).ToLowerInvariant()
            if ($contentHash -ne $file.entry.sha256) { throw 'Fixture hash mismatch.' }
            [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($file.fullPath))
            [System.IO.File]::WriteAllBytes($file.fullPath, $content)
        }
        $arguments = @($catalog.options) + @('-c', $sample.script, $commandName)
        $inputBytes = [Convert]::FromHexString($sample.stdinHex)
        $Phase.Value = 'reference'
        $actual = Invoke-Reference -Executable $Executable -Arguments $arguments -Locale $sample.locale -InputBytes $inputBytes -WorkingDirectory $fixtureRoot
        $Phase.Value = 'verification'
        $passed = $actual.exitCode -eq $sample.exitCode -and $actual.stdoutHex -eq $sample.stdoutHex -and $actual.stderrHex -eq $expectedStderrHex
        $observedEntries = Get-ObservedEntries $fixtureRoot
        $fileStateMatches = Test-ExpectedFileState $paths $observedEntries
        $passed = $passed -and $fileStateMatches
        $actual | Add-Member -NotePropertyName finalEntries -NotePropertyValue @($observedEntries.Values)
        return [pscustomobject]@{ id = $sample.id; classification = $sample.classification; reason = $sample.reason; passed = $passed; actual = $actual }
    } catch {
        $caseFailure = $_
        throw
    } finally {
        try {
            $release = [System.Diagnostics.Stopwatch]::StartNew()
            while ([System.IO.Directory]::Exists($fixtureRoot)) {
                try {
                    [System.IO.Directory]::Delete($fixtureRoot, $true)
                    break
                } catch {
                    # WSL can still be releasing the Windows working directory after its launcher exits.
                    $failure = $_.Exception.GetBaseException()
                    if (-not $WslDistribution -or $failure -isnot [System.IO.IOException] -or
                        $failure.HResult -ne 0x80070020 -or $release.ElapsedMilliseconds -ge 2000) { throw }
                    Start-Sleep -Milliseconds 25
                }
            }
        } catch {
            if ($null -eq $caseFailure) {
                $Phase.Value = 'cleanup'
                throw
            }
            Write-Warning "GNU correctness fixture cleanup failed: $_" -WarningAction Continue
        }
    }
}

$results = [System.Collections.Generic.List[object]]::new()
$interruption = $null
$executable = if ($WslDistribution) { $ReferencePath } else { (Resolve-Path -LiteralPath $ReferencePath).Path }
$ownedImage = $null
try {
    if ([System.OperatingSystem]::IsLinux() -and -not $WslDistribution) {
        $directory = Join-Path $repository 'artifacts/conformance/reference'
        [void][System.IO.Directory]::CreateDirectory($directory)
        $image = Join-Path $directory ([Guid]::NewGuid().ToString('N'))
        [System.IO.File]::Copy($executable, $image)
        $ownedImage = $image
        [System.IO.File]::SetUnixFileMode($image, [System.IO.File]::GetUnixFileMode($executable))
        $executable = $image
    }
    $referenceHash = if ($WslDistribution) {
        $hash = Invoke-Reference -Executable '/usr/bin/sha256sum' -Arguments @('--', $executable) -Locale 'C' -InputBytes @() -ReadFirstLine
        if ($hash.exitCode -ne 0) { throw 'Cannot hash the Linux reference binary.' }
        ($hash.firstLine -split '\s+')[0]
    } else { (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash.ToLowerInvariant() }
    if ($referenceHash -ne $reference[0].sha256) { throw 'GNU Bash hash differs from the pinned reference.' }
    $version = Invoke-Reference -Executable $executable -Arguments @('--noprofile', '--norc', '--version') -Locale 'C' -InputBytes @() -ReadFirstLine
    if ($version.exitCode -ne 0 -or $version.firstLine -ne $reference[0].version) {
        throw 'GNU Bash version differs from the pinned reference.'
    }

    try {
        foreach ($sample in $catalog.cases) {
            $phase = 'preflight'
            $results.Add((Invoke-ConformanceCase $sample ([ref]$phase) $executable))
        }
    } catch {
        $interruption = $_
    }
} finally {
    if ($ownedImage) {
        try { [System.IO.File]::Delete($ownedImage) }
        catch { Write-Warning "GNU correctness reference image cleanup failed: $_" -WarningAction Continue }
    }
}

$export = [ordered]@{
    schemaVersion = 1
    referenceId = $referenceId
    referenceVersion = $reference[0].version
    referenceSha256 = $referenceHash
    referenceTimeZone = $referenceTimeZone
    catalogSha256 = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($catalogBytes)).ToLowerInvariant()
    results = $results.ToArray()
}
if ($null -ne $interruption) {
    $export.complete = $false
    $export.failure = [ordered]@{
        caseId = $sample.id
        phase = $phase
        diagnostic = $interruption.Exception.Message
    }
}
try {
    [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($destination))
    $bytes = [System.Text.Encoding]::UTF8.GetBytes(($export | ConvertTo-Json -Depth 12) + "`n")
    $outputFile = [System.IO.File]::Open($destination, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write)
    try { $outputFile.Write($bytes, 0, $bytes.Length) } finally { $outputFile.Dispose() }
} catch {
    if ($null -eq $interruption) { throw }
    Write-Warning "GNU correctness incomplete receipt could not be written: $_" -WarningAction Continue
}
if ($null -ne $interruption) { throw $interruption }

$failed = @($results | Where-Object { $_.passed -eq $false })
$skipped = @($results | Where-Object skipped)
$verifiedCount = $results.Count - $skipped.Count
$deviations = @($results | Where-Object { $_.classification -ceq 'deviation' -and $null -ne $_.passed })
Write-Output "$referenceId : $($verifiedCount - $failed.Count)/$verifiedCount native expectations verified; $($deviations.Count) declared managed deviations; $($skipped.Count) labelled reference exclusions. Results: $destination"
if ($failed.Count -ne 0) { throw "GNU correctness mismatches: $($failed.id -join ', ')" }
