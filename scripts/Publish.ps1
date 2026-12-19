[CmdletBinding()]
param([string]$OutputRoot)

$ErrorActionPreference = 'Stop'

function Assert-NativeProvenance {
    param([string]$NativeDirectory)
    $manifestPath = Join-Path $NativeDirectory 'libmpv-source.json'
    $dllPath = Join-Path $NativeDirectory 'libmpv-2.dll'
    foreach ($path in @($manifestPath, $dllPath)) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing native playback file: $path" }
    }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    if ($manifest.dllSha256 -notmatch '^[a-fA-F0-9]{64}$' -or
        $manifest.archiveSha256 -notmatch '^[a-fA-F0-9]{64}$' -or
        $manifest.commit -notmatch '^[a-fA-F0-9]{7,40}$' -or
        $manifest.source -notmatch '^https://' -or [string]::IsNullOrWhiteSpace($manifest.license)) {
        throw "The native provenance manifest is incomplete: $manifestPath"
    }
    $actualHash = (Get-FileHash -LiteralPath $dllPath -Algorithm SHA256).Hash
    if ($actualHash -ne $manifest.dllSha256) { throw "Native DLL SHA256 does not match libmpv-source.json: $dllPath" }
    return $actualHash
}

function Assert-PublishFiles {
    param([string]$Directory, [string]$ExpectedNativeHash, [string]$ExpectedManifestHash)
    $required = @('LocalPlayer.exe', 'LocalPlayer.dll', 'LocalPlayer.deps.json', 'LocalPlayer.runtimeconfig.json',
        'README.md', 'THIRD-PARTY-NOTICES.md', 'Shaders\LocalPlayer-Sharpen.glsl',
        'runtimes\win-x64\native\libmpv-2.dll',
        'runtimes\win-x64\native\libmpv-source.json',
        'runtimes\win-x64\native\licenses\mpv-Copyright.txt',
        'runtimes\win-x64\native\licenses\mpv-LICENSE.GPL.txt')
    foreach ($relative in $required) {
        $path = Join-Path $Directory $relative
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
            throw "The published package is missing a required nonempty file: $relative"
        }
    }
    $native = Join-Path $Directory 'runtimes\win-x64\native'
    if ((Assert-NativeProvenance $native) -ne $ExpectedNativeHash -or
        (Get-FileHash -LiteralPath (Join-Path $native 'libmpv-source.json') -Algorithm SHA256).Hash -ne $ExpectedManifestHash) {
        throw 'The published native binary/provenance differs from the verified source files.'
    }
    $runtime = Get-Content -LiteralPath (Join-Path $Directory 'LocalPlayer.runtimeconfig.json') -Raw | ConvertFrom-Json
    if ($runtime.runtimeOptions.tfm -ne 'net10.0') { throw 'The published runtime configuration is not net10.0.' }
    $null = Get-Content -LiteralPath (Join-Path $Directory 'LocalPlayer.deps.json') -Raw | ConvertFrom-Json
}

function Assert-PublishArchive {
    param([string]$ArchivePath, [string]$PackageDirectory)
    $expected = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    $packageRoot = [IO.Path]::GetFullPath($PackageDirectory).TrimEnd('\', '/')
    $prefix = [IO.Path]::GetFileName($packageRoot) + '/'
    foreach ($file in Get-ChildItem -LiteralPath $packageRoot -File -Recurse -Force) {
        $relative = $file.FullName.Substring($packageRoot.Length + 1).Replace('\', '/')
        $expected.Add($prefix + $relative, @{ Length = $file.Length; Hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash })
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName.EndsWith('/')) { continue }
            $name = $entry.FullName.Replace('\', '/')
            if (-not $seen.Add($name) -or -not $expected.ContainsKey($name)) { throw "Unexpected or duplicate ZIP entry: $name" }
            $file = $expected[$name]
            if ($entry.Length -ne $file.Length) { throw "ZIP entry length mismatch: $name" }
            $stream = $entry.Open()
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $hash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
            finally { $sha.Dispose(); $stream.Dispose() }
            if ($hash -ne $file.Hash) { throw "ZIP entry SHA256 mismatch: $name" }
        }
        if ($seen.Count -ne $expected.Count) { throw 'The ZIP archive does not contain every published file.' }
    }
    finally { $archive.Dispose() }
}

function Move-VerifiedPublishArchive {
    param([string]$StagedArchive, [string]$ArchivePath, [string]$BackupPath)
    if (Test-Path -LiteralPath $ArchivePath) { [IO.File]::Move($ArchivePath, $BackupPath) }
    try { [IO.File]::Move($StagedArchive, $ArchivePath) }
    catch {
        if (Test-Path -LiteralPath $BackupPath) { [IO.File]::Move($BackupPath, $ArchivePath) }
        throw
    }
}

function Invoke-LocalPlayerPublish {
    param(
        [Parameter(Mandatory = $true)][string]$ProjectRoot,
        [Parameter(Mandatory = $true)][scriptblock]$PublishAction,
        [string]$DestinationRoot
    )
    $ProjectRoot = [IO.Path]::GetFullPath($ProjectRoot)
    if ([string]::IsNullOrWhiteSpace($DestinationRoot)) { $DestinationRoot = Join-Path $ProjectRoot 'dist' }
    $DestinationRoot = [IO.Path]::GetFullPath($DestinationRoot)
    [xml]$projectDocument = Get-Content -LiteralPath (Join-Path $ProjectRoot 'src\LocalPlayer\LocalPlayer.csproj') -Raw
    $version = [string]$projectDocument.Project.PropertyGroup.Version
    if ($version -notmatch '^\d+\.\d+\.\d+(?:[-+][A-Za-z0-9.-]+)?$') { throw 'The project version is missing or invalid.' }
    $nativeSource = Join-Path $ProjectRoot 'runtimes\win-x64\native'
    $nativeHash = Assert-NativeProvenance $nativeSource
    $manifestHash = (Get-FileHash -LiteralPath (Join-Path $nativeSource 'libmpv-source.json') -Algorithm SHA256).Hash
    New-Item -ItemType Directory -Force -Path $DestinationRoot | Out-Null
    $publishLock = [IO.File]::Open((Join-Path $DestinationRoot '.publish.lock'), [IO.FileMode]::OpenOrCreate,
        [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $work = $null
    $previousArchive = $null
    try {
        $id = [Guid]::NewGuid().ToString('N')
        $name = "LocalPlayer-$version"
        if (Test-Path -LiteralPath (Join-Path $DestinationRoot $name)) {
            # Never merge into, rename, or delete an existing version: it can be
            # running, or contain a user's own files.
            $name += '-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + $id.Substring(0, 8)
        }
        $publishDirectory = Join-Path $DestinationRoot $name
        $zipPath = Join-Path $DestinationRoot 'LocalPlayer-win-x64.zip'
        $work = Join-Path $DestinationRoot ('.publish-staging-' + $id)
        New-Item -ItemType Directory -Path $work | Out-Null
        $stagedDirectory = Join-Path $work $name
        New-Item -ItemType Directory -Path $stagedDirectory | Out-Null
        & $PublishAction $stagedDirectory
        foreach ($document in @('README.md', 'THIRD-PARTY-NOTICES.md', 'LICENSE', 'LICENSE.txt')) {
            $source = Join-Path $ProjectRoot $document
            if (Test-Path -LiteralPath $source -PathType Leaf) { Copy-Item -LiteralPath $source -Destination (Join-Path $stagedDirectory $document) }
        }
        Assert-PublishFiles $stagedDirectory $nativeHash $manifestHash
        $stagedZip = Join-Path $work 'LocalPlayer-win-x64.zip'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::CreateFromDirectory($stagedDirectory, $stagedZip, [IO.Compression.CompressionLevel]::Optimal, $true)
        Assert-PublishArchive $stagedZip $stagedDirectory

        # Validate before changing public artifacts. Move fails if a target
        # appeared meanwhile, rather than merging its files into this package.
        [IO.Directory]::Move($stagedDirectory, $publishDirectory)
        $previousArchive = Join-Path $work 'previous-complete-archive.zip'
        Move-VerifiedPublishArchive $stagedZip $zipPath $previousArchive
        # Existing versions remain untouched even if archive replacement fails.
        if ($previousArchive) {
            try { [IO.File]::Delete($previousArchive); $previousArchive = $null }
            catch { Write-Warning "The new package is complete; the previous archive backup could not be removed: $previousArchive" }
        }
        return [pscustomobject]@{ Version = $version; PublishDirectory = $publishDirectory; ArchivePath = $zipPath; NativeSha256 = $nativeHash }
    }
    finally {
        try {
        if ($work -and (Test-Path -LiteralPath $work) -and -not ($previousArchive -and (Test-Path -LiteralPath $previousArchive))) {
            # Only remove this call's unique staging directory. Check the final
            # absolute location before any recursive filesystem operation.
            $resolved = (Resolve-Path -LiteralPath $work).ProviderPath
            $rootPrefix = $DestinationRoot.TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
            if (-not $resolved.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase) -or
                [IO.Path]::GetFileName($resolved) -notmatch '^\.publish-staging-[a-f0-9]{32}$') {
                throw "Refusing to clean an unexpected staging path: $resolved"
            }
            try { Remove-Item -LiteralPath $resolved -Recurse -Force }
            catch { Write-Warning "Could not remove temporary publish files: $resolved. $($_.Exception.Message)" }
        }
        elseif ($previousArchive -and (Test-Path -LiteralPath $previousArchive)) {
            Write-Warning "The previous complete archive is preserved for recovery at $previousArchive"
        }
        }
        finally { $publishLock.Dispose() }
    }
}

# Fixture tests dot-source the same transaction without building the real app.
if ($MyInvocation.InvocationName -eq '.') { return }
. (Join-Path $PSScriptRoot 'ProjectEnvironment.ps1')
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dotnet = Get-ProjectDotnet
$project = Join-Path $projectRoot 'src\LocalPlayer\LocalPlayer.csproj'
$restoreConfig = Join-Path $projectRoot 'NuGet.Config'
$result = Invoke-LocalPlayerPublish -ProjectRoot $projectRoot -DestinationRoot $OutputRoot -PublishAction {
    param($stagedDirectory)
    Invoke-InProjectBuildEnvironment {
        & $dotnet publish $project --configuration Release --self-contained false --output $stagedDirectory "-p:RestoreConfigFile=$restoreConfig" -p:UseAppHost=true --nologo | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Publish failed with exit code $LASTEXITCODE." }
    }
}
Write-Host "Player: $(Join-Path $result.PublishDirectory 'LocalPlayer.exe')"
Write-Host "Archive: $($result.ArchivePath)"
Write-Host 'The published player requires Windows x64 and the .NET 10 Desktop Runtime.'
