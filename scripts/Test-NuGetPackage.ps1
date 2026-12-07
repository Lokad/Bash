[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [string]$OutputDirectory = 'artifacts/package-validation',
    [string]$SymbolPackagePath
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$package = (Resolve-Path -LiteralPath $PackagePath).Path
$outputRoot = [System.IO.Path]::GetFullPath($OutputDirectory, $repository)
$runDirectory = Join-Path $outputRoot ([Guid]::NewGuid().ToString('N'))
$feed = Join-Path $runDirectory 'feed'
$cache = Join-Path $runDirectory 'packages'
[void][System.IO.Directory]::CreateDirectory($feed)
$assemblyHashes = @{}
$frameworks = 'net10.0', 'net11.0'
$verifySymbols = $PSBoundParameters.ContainsKey('SymbolPackagePath')
$id = $null
$version = $null
$packageHash = $null
$symbolHash = $null
$documentation = $null
$symbols = [System.Collections.Generic.List[object]]::new()
$consumerHash = $null
$sdk = $null
$phase = 'stage archive'
$results = [System.Collections.Generic.List[object]]::new()
$manifestPath = Join-Path $runDirectory 'results.json'

function Write-Receipt([AllowNull()][string]$Failure) {
    $manifest = [ordered]@{
        schemaVersion = 1
        complete = [string]::IsNullOrEmpty($Failure)
        phase = $phase
        failure = $Failure
        packageId = $id
        packageVersion = $version
        packageSha256 = $packageHash
        symbolPackageSha256 = $symbolHash
        symbols = @($symbols.ToArray())
        documentation = $documentation
        sdk = $sdk
        os = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
        consumerSha256 = $consumerHash
        results = @($results.ToArray())
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Depth 8).Replace("`r`n", "`n"))
    $file = [IO.File]::Open($manifestPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try { $file.Write($bytes, 0, $bytes.Length) } finally { $file.Dispose() }
}

function Read-PackageMetadata([System.IO.Compression.ZipArchive]$Archive) {
    $nuspec = @($Archive.Entries | Where-Object FullName -like '*.nuspec')
    if ($nuspec.Count -ne 1) { throw 'Expected one NuGet specification.' }
    $reader = [System.IO.StreamReader]::new($nuspec[0].Open())
    try { [xml]$specification = $reader.ReadToEnd() } finally { $reader.Dispose() }
    return $specification.SelectSingleNode('/*[local-name()="package"]/*[local-name()="metadata"]')
}

function Read-PackageAssetEntries([System.IO.Compression.ZipArchive]$Archive, [string[]]$ExpectedAssets) {
    $entries = [Collections.Generic.Dictionary[string, IO.Compression.ZipArchiveEntry]]::new([StringComparer]::Ordinal)
    foreach ($entry in $Archive.Entries) {
        $path = $entry.FullName
        if (-not $entries.TryAdd($path, $entry)) { throw "Duplicate package entry: $path" }
        if ($path -match '^(lib|ref|runtimes)[/\\]' -and
            -not $path.EndsWith('/') -and $path -cnotin $ExpectedAssets) {
            throw "Unexpected package asset: $path"
        }
    }
    foreach ($path in $ExpectedAssets) {
        if (-not $entries.ContainsKey($path)) { throw "Missing package asset: $path" }
    }
    return ,$entries
}

function Test-PackageDocumentation(
    [Collections.Generic.Dictionary[string, IO.Compression.ZipArchiveEntry]]$Entries,
    [System.Xml.XmlElement]$Metadata
) {
    $readmePath = $Metadata.SelectSingleNode('*[local-name()="readme"]').InnerText
    if ($readmePath -cne 'README.md') { throw 'Expected the package README at the archive root.' }
    $repository = $Metadata.SelectSingleNode('*[local-name()="repository"]')
    $revision = if ($null -ne $repository) { $repository.GetAttribute('commit') } else { '' }
    $projectUrl = $Metadata.SelectSingleNode('*[local-name()="projectUrl"]').InnerText.TrimEnd('/')
    $sourcePrefix = "$projectUrl/blob/"
    $pinnedPrefix = "$sourcePrefix$([Uri]::EscapeDataString($revision))/"
    $archiveRoot = [Uri]::new('https://documentation.invalid/package/')
    foreach ($path in 'README.md', 'CHANGELOG.md', 'docs/BENCHMARKS.md', 'docs/COMPATIBILITY.md',
            'docs/CSHARP.md', 'docs/MEMORY.md', 'docs/RUNTIME.md', 'docs/TESTING.md') {
        if (-not $Entries.ContainsKey($path)) { throw "Missing $path in the package." }
    }

    # Keep these Markdown code rules aligned with PackageDocumentation.targets.
    $fencedCode = [regex]::new('^ {0,3}(?=\u0060{3,}[^\u0060\n]*$|~{3,})(?<fence>(?<marker>[\u0060~])\k<marker>{2,})[^\n]*' +
        '(?:\n(?s:.*?)(?:^ {0,3}\k<fence>\k<marker>*[ \t]*$|\z)|\z)', [Text.RegularExpressions.RegexOptions]::Multiline)
    $title = '(?:"(?:\\[^\n]|[^"\\\n])*"|''(?:\\[^\n]|[^''\\\n])*''|\((?:\\[^\n]|[^()\\\n])*\))'
    $codeStart = '(?<![\\\u0060])(?:\\\\)*(?<span>(?<ticks>\u0060+)(?!\u0060)'
    $codeEnd = '*?(?<!\u0060)\k<ticks>(?!\u0060))'
    $inline = [regex]::new('^ {0,3}\[[^\]\n]+\]:[ \t]+[^ \t\n]+[ \t]+' + $title + '[ \t]*$' +
        '|\[(?>(?:' + $codeStart + '[^\n]' + $codeEnd + '|[^\]\n])+)\]\([^()\s]+[ \t]+' + $title + '[ \t]*\)' +
        '|' + $codeStart + '(?:(?!\n[ \t]*\n)[\s\S])' + $codeEnd, [Text.RegularExpressions.RegexOptions]::Multiline)
    $links = [regex]::new('^ {0,3}\[[^\]\n]+\]:[ \t]+(?<destination>[^ \t\n]+)(?:[ \t]+' + $title + ')?' +
        '|\[[^\]\n]+\]\((?<destination>[^()\s]+)' +
        '(?:[ \t]+' + $title + ')?[ \t]*\)',
        [Text.RegularExpressions.RegexOptions]::Multiline)
    $documents = 0
    $bundled = 0
    $pinned = 0
    foreach ($entry in $Entries.get_Values()) {
        $path = $entry.FullName
        if (-not $path.EndsWith('.md', [StringComparison]::OrdinalIgnoreCase)) { continue }
        $documents++
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $text = $reader.ReadToEnd().Replace([string][char]13 + [char]10, [string][char]10) } finally { $reader.Dispose() }
        $documentUri = [Uri]::new($archiveRoot, $path)
        $prose = $fencedCode.Replace($text, { param($match) [regex]::Replace($match.Value, '[^\n]', ' ') })
        $prose = $inline.Replace($prose, {
            param($match)
            $spans = $match.Groups['span'].Captures
            if ($spans.Count -eq 0) { return $match.Value }
            $spelling = $match.Value.ToCharArray()
            foreach ($span in $spans) {
                $start = $span.Index - $match.Index
                for ($index = $start; $index -lt ($start + $span.Length); $index++) {
                    if ($spelling[$index] -ne [char]10) { $spelling[$index] = [char]'x' }
                }
            }
            [string]::new($spelling)
        })
        foreach ($match in $links.Matches($prose)) {
            $destinationGroup = $match.Groups['destination']
            $destination = $text.Substring($destinationGroup.Index, $destinationGroup.Length)
            if ($destination.StartsWith($sourcePrefix, [StringComparison]::OrdinalIgnoreCase)) {
                if ([string]::IsNullOrEmpty($revision) -or $destination.Length -le $pinnedPrefix.Length -or
                    -not $destination.StartsWith($pinnedPrefix, [StringComparison]::Ordinal)) {
                    throw "$path links to source outside its packaged repository revision: $destination"
                }
                $pinned++
                continue
            }
            if ($destination.StartsWith('#') -or $destination.StartsWith('//') -or
                (-not $destination.StartsWith('/') -and [Uri]::IsWellFormedUriString($destination, [UriKind]::Absolute))) {
                continue
            }
            $resolved = $null
            if (-not [Uri]::TryCreate($documentUri, $destination, [ref]$resolved) -or
                -not $resolved.AbsolutePath.StartsWith($archiveRoot.AbsolutePath, [StringComparison]::Ordinal) -or
                -not $Entries.ContainsKey([Uri]::UnescapeDataString($resolved.AbsolutePath.Substring($archiveRoot.AbsolutePath.Length)))) {
                throw "$path links to a missing package entry: $destination"
            }
            if ($path -ceq $readmePath) { throw "The displayed README must use a pinned URL for $destination." }
            $bundled++
        }
        if ([string]::IsNullOrEmpty($revision) -and $path -ceq $readmePath -and
            -not ($text -split '\n' -clike 'The package includes the changelog and guides in*')) {
            throw 'The source-only README must identify its bundled documentation.'
        }
    }

    return [pscustomobject]@{
        repositoryCommit = $revision
        documents = $documents
        bundledLinks = $bundled
        revisionBoundLinks = $pinned
    }
}

function Open-ArchiveEntryBuffer([System.IO.Compression.ZipArchiveEntry]$Entry) {
    $buffer = [IO.MemoryStream]::new()
    try {
        $inputStream = $Entry.Open()
        try { $inputStream.CopyTo($buffer) } finally { $inputStream.Dispose() }
        $buffer.Position = 0
        return $buffer
    } catch {
        $buffer.Dispose()
        throw
    }
}

function Read-VerifiedAssemblyAndSymbol(
    [string]$Framework,
    [System.IO.Compression.ZipArchiveEntry]$Assembly,
    [System.IO.Compression.ZipArchiveEntry]$Symbols
) {
    $assemblyBuffer = Open-ArchiveEntryBuffer $Assembly
    try {
        $assemblySha256 = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($assemblyBuffer)).ToLowerInvariant()
        $assemblyBuffer.Position = 0
        $pe = [System.Reflection.PortableExecutable.PEReader]::new(
            $assemblyBuffer, [System.Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try {
            $debugEntries = $pe.ReadDebugDirectory()
            $codeView = @($debugEntries | Where-Object Type -eq CodeView)
            if ($codeView.Count -ne 1) { throw "Expected one CodeView entry for $Framework." }
            $debug = $pe.ReadCodeViewDebugDirectoryData($codeView[0])
            $pdbChecksums = @($debugEntries | Where-Object Type -eq PdbChecksum)
            if ($pdbChecksums.Count -ne 1) { throw "Expected one PDB checksum entry for $Framework." }
            $pdbChecksum = $pe.ReadPdbChecksumDebugDirectoryData($pdbChecksums[0])
        } finally { $pe.Dispose() }
    } finally { $assemblyBuffer.Dispose() }

    $symbolBuffer = Open-ArchiveEntryBuffer $Symbols
    try {
        $provider = [System.Reflection.Metadata.MetadataReaderProvider]::FromPortablePdbStream(
            $symbolBuffer, [System.Reflection.Metadata.MetadataStreamOptions]::LeaveOpen)
        try {
            $header = $provider.GetMetadataReader().DebugMetadataHeader
            $contentId = [System.Reflection.Metadata.BlobContentId]::new($header.Id)
            if ($debug.Guid -ne $contentId.Guid -or $codeView[0].Stamp -ne $contentId.Stamp) {
                throw "Portable PDB identity does not match the packaged $Framework assembly."
            }
            $idOffset = $header.IdStartOffset
        } finally { $provider.Dispose() }
        $symbolBuffer.Position = 0
        $pdbSha256 = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($symbolBuffer)).ToLowerInvariant()

        # A PE PDB checksum covers the portable PDB with its 20-byte ID zeroed.
        if ($idOffset -lt 0 -or $idOffset -gt ($symbolBuffer.Length - 20)) {
            throw "Invalid portable PDB ID offset for $Framework."
        }
        [Array]::Clear($symbolBuffer.GetBuffer(), $idOffset, 20)
        $symbolBuffer.Position = 0
        $actualChecksum = switch -CaseSensitive ($pdbChecksum.AlgorithmName) {
            'SHA256' { [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($symbolBuffer)) }
            'SHA384' { [Convert]::ToHexString([System.Security.Cryptography.SHA384]::HashData($symbolBuffer)) }
            'SHA512' { [Convert]::ToHexString([System.Security.Cryptography.SHA512]::HashData($symbolBuffer)) }
            default { throw "Unsupported PDB checksum algorithm for $Framework." }
        }
        if ($actualChecksum -cne [Convert]::ToHexString([byte[]]$pdbChecksum.Checksum)) {
            throw "Portable PDB content checksum does not match the packaged $Framework assembly."
        }
        return [pscustomobject]@{
            assemblySha256 = $assemblySha256
            symbol = [pscustomobject]@{
                framework = $Framework
                pdbSha256 = $pdbSha256
                guid = $contentId.Guid.ToString()
                stamp = $contentId.Stamp
            }
        }
    } finally { $symbolBuffer.Dispose() }
}

try {
    $frozenPackage = Join-Path $runDirectory 'input.nupkg'
    [System.IO.File]::Copy($package, $frozenPackage)
    $packageHash = (Get-FileHash -LiteralPath $frozenPackage -Algorithm SHA256).Hash.ToLowerInvariant()
    $phase = 'inspect archive'
    $archive = [System.IO.Compression.ZipFile]::OpenRead($frozenPackage)
    try {
        $runtimeAssets = foreach ($framework in $frameworks) {
            "lib/$framework/Lokad.Bash.dll"
            "lib/$framework/Lokad.Bash.xml"
        }
        $entries = Read-PackageAssetEntries $archive $runtimeAssets
        $metadata = Read-PackageMetadata $archive
        $id = $metadata.SelectSingleNode('*[local-name()="id"]').InnerText
        $version = $metadata.SelectSingleNode('*[local-name()="version"]').InnerText
        if ($id -ne 'Lokad.Bash' -or $version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
            throw 'Unexpected package identity.'
        }
        if ($metadata.SelectNodes('.//*[local-name()="dependency"]').Count -ne 0) {
            throw 'The runtime NuGet must have no package dependencies.'
        }
        if ($metadata.SelectNodes('.//*[local-name()="frameworkReference"]').Count -ne 0) {
            throw 'The runtime NuGet must have no additional framework references.'
        }
        $documentation = Test-PackageDocumentation $entries $metadata
        $assemblies = [ordered]@{}
        foreach ($framework in $frameworks) {
            $entry = $entries["lib/$framework/Lokad.Bash.dll"]
            if ($verifySymbols) { $assemblies[$framework] = $entry }
            else {
                $stream = $entry.Open()
                try {
                    $assemblyHashes[$framework] = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()
                } finally { $stream.Dispose() }
            }
        }

        if ($verifySymbols) {
            $phase = 'stage symbol archive'
            $frozenSymbols = Join-Path $runDirectory 'input.snupkg'
            [IO.File]::Copy((Resolve-Path -LiteralPath $SymbolPackagePath).Path, $frozenSymbols)
            $symbolHash = (Get-FileHash -LiteralPath $frozenSymbols -Algorithm SHA256).Hash.ToLowerInvariant()
            $phase = 'inspect symbol archive'
            $symbolArchive = [IO.Compression.ZipFile]::OpenRead($frozenSymbols)
            try {
                $symbolAssets = foreach ($framework in $frameworks) { "lib/$framework/Lokad.Bash.pdb" }
                $symbolEntries = Read-PackageAssetEntries $symbolArchive $symbolAssets
                $symbolMetadata = Read-PackageMetadata $symbolArchive
                if ($symbolMetadata.SelectSingleNode('*[local-name()="id"]').InnerText -cne $id -or
                    $symbolMetadata.SelectSingleNode('*[local-name()="version"]').InnerText -cne $version) {
                    throw 'Symbol archive package identity does not match the runtime archive.'
                }
                foreach ($framework in $assemblies.Keys) {
                    $pdbPath = "lib/$framework/Lokad.Bash.pdb"
                    $verified = Read-VerifiedAssemblyAndSymbol $framework $assemblies[$framework] $symbolEntries[$pdbPath]
                    $assemblyHashes[$framework] = $verified.assemblySha256
                    $symbols.Add($verified.symbol)
                }
            } finally { $symbolArchive.Dispose() }
        }
    } finally { $archive.Dispose() }

    $phase = 'stage consumer'
    $feedPackage = Join-Path $feed "Lokad.Bash.$version.nupkg"
    [System.IO.File]::Move($frozenPackage, $feedPackage)
    $consumerPath = Join-Path $runDirectory 'Program.cs'
    [System.IO.File]::Copy((Join-Path $repository 'validation/PackageConsumer.cs'), $consumerPath)
    $consumerHash = (Get-FileHash -LiteralPath $consumerPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $projectPath = Join-Path $runDirectory 'Consumer.csproj'
    # Explicit SDK imports prevent repository build policy or a project reference from masking the installed-package boundary.
    $project = @"
<Project>
  <PropertyGroup>
    <ImportDirectoryBuildProps>false</ImportDirectoryBuildProps>
    <ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets>
  </PropertyGroup>
  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
    <IsPackable>false</IsPackable>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="Lokad.Bash" Version="$version" /></ItemGroup>
  <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
</Project>
"@
    [System.IO.File]::WriteAllText($projectPath, $project.Replace("`r`n", "`n"), [System.Text.UTF8Encoding]::new($false))
    $phase = 'identify SDK'
    $sdk = (& dotnet --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or -not $sdk) { throw 'Could not identify the .NET SDK for the isolated restore.' }
    $phase = 'restore consumer'
    $restoreLog = Join-Path $runDirectory 'restore.log'
    & dotnet restore $projectPath --source $feed --packages $cache --no-cache --nologo --verbosity quiet *> $restoreLog
    if ($LASTEXITCODE -ne 0) {
        Get-Content -LiteralPath $restoreLog | Out-Host
        throw 'Isolated package restore failed.'
    }
    foreach ($framework in $frameworks) {
        $phase = "verify $framework consumer"
        $log = Join-Path $runDirectory "$framework.log"
        & dotnet run --project $projectPath --framework $framework --configuration Release --no-restore --verbosity quiet *> $log
        if ($LASTEXITCODE -ne 0) {
            Get-Content -LiteralPath $log | Out-Host
            throw "Installed consumer failed on $framework."
        }
        $lines = @(Get-Content -LiteralPath $log | Where-Object { $_.StartsWith('{') })
        if ($lines.Count -ne 1) { throw 'Expected exactly one consumer result.' }
        $result = $lines[0] | ConvertFrom-Json
        if (-not $result.passed) { throw 'Consumer did not report success.' }
        if ($result.runtimeMajor -ne ([Version]$framework.Substring(3)).Major) {
            throw 'Consumer ran on a different major runtime.'
        }
        if ($result.assemblyFramework -cne ".NETCoreApp,Version=v$($framework.Substring(3))") {
            throw "The loaded Lokad.Bash assembly targets a different framework than $framework."
        }
        if ($result.loadedAssemblySha256 -cne $assemblyHashes[$framework]) {
            throw "Consumer did not report the packaged $framework assembly hash."
        }
        $results.Add([pscustomobject]@{ framework = $framework; assemblySha256 = $assemblyHashes[$framework]; result = $result })
    }
    $phase = 'complete'
} catch {
    try { Write-Receipt $_.Exception.Message }
    catch { Write-Warning "Could not write package validation receipt: $($_.Exception.Message)" }
    throw
}
Write-Receipt $null
Write-Host "Installed Lokad.Bash $version verified on .NET 10 and .NET 11. Evidence: $manifestPath"
