[CmdletBinding()]
param(
    [switch]$SkipSdk,
    [switch]$SkipMpv
)

$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$downloads = Join-Path $projectRoot '.tools\downloads'
$sdkDirectory = Join-Path $projectRoot '.tools\dotnet'
$nativeDirectory = Join-Path $projectRoot 'runtimes\win-x64\native'
New-Item -ItemType Directory -Force -Path $downloads | Out-Null

# Versions and upstream hashes are pinned so an upstream update cannot silently
# replace the toolchain or the native code loaded by the application.
$sdkVersion = '10.0.402'
$sdkName = "dotnet-sdk-$sdkVersion-win-x64.zip"
$sdkUrl = "https://builds.dotnet.microsoft.com/dotnet/Sdk/$sdkVersion/$sdkName"
$sdkHash = 'ae4fd528cb7e9f6af6aaf7de36715a69f761f183744f1bb3025d19f5a92447090ec561410e46266c1d10a63781ed6f3de771760bc76c876d87daabc367b898cd'
$mpvName = 'mpv-dev-x86_64-20261021-git-e471496c56.7z'
$mpvUrl = "https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261021/$mpvName"
$mpvHash = 'efc719eff3dc5954b4a5efc800632808bcec01cc9034940dd14e5eb7fe9ea633'

function Get-VerifiedDownload {
    param([string]$Url, [string]$Name, [string]$Algorithm, [string]$ExpectedHash)
    $destination = Join-Path $downloads $Name
    if (Test-Path -LiteralPath $destination) {
        if ((Get-FileHash -LiteralPath $destination -Algorithm $Algorithm).Hash -eq $ExpectedHash) {
            return $destination
        }
        throw "Cached archive has an unexpected hash: $destination. Remove that file and run Setup.ps1 again."
    }
    $partial = "$destination.partial"
    Write-Host "Downloading $Name"
    $curl = (Get-Command curl.exe -ErrorAction Stop).Source
    & $curl --fail --location --retry 3 --connect-timeout 20 --max-time 1800 --continue-at - --output $partial $Url
    if ($LASTEXITCODE -ne 0) { throw "Download failed: $Url" }
    if ((Get-FileHash -LiteralPath $partial -Algorithm $Algorithm).Hash -ne $ExpectedHash) {
        throw "Downloaded archive failed $Algorithm verification: $partial"
    }
    Move-Item -LiteralPath $partial -Destination $destination -Force
    return $destination
}

if (-not $SkipSdk) {
    $sdkExe = Join-Path $sdkDirectory 'dotnet.exe'
    $sdkInstalled = Test-Path -LiteralPath (Join-Path $sdkDirectory "sdk\$sdkVersion\dotnet.dll")
    if (-not $sdkInstalled) {
        $archive = Get-VerifiedDownload $sdkUrl $sdkName 'SHA512' $sdkHash
        New-Item -ItemType Directory -Force -Path $sdkDirectory | Out-Null
        Expand-Archive -LiteralPath $archive -DestinationPath $sdkDirectory -Force
    }
    & $sdkExe --version
    if ($LASTEXITCODE -ne 0) { throw 'The project-local .NET SDK did not start.' }
    Write-Host "SDK: $sdkExe"
}

if (-not $SkipMpv) {
    $archive = Get-VerifiedDownload $mpvUrl $mpvName 'SHA256' $mpvHash
    $unpackDirectory = Join-Path $projectRoot '.tools\libmpv-20261021'
    New-Item -ItemType Directory -Force -Path $unpackDirectory, $nativeDirectory | Out-Null
    # Windows 10/11 ships bsdtar with 7z support. Extract only the DLL, not any
    # executable scripts, player configuration, or installer from the archive.
    $tar = (Get-Command tar.exe -ErrorAction Stop).Source
    $entries = @(& $tar -tf $archive)
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the libmpv archive with Windows tar.exe.' }
    $dllEntry = @($entries | Where-Object { $_ -match '(^|/)libmpv-2\.dll$' })
    if ($dllEntry.Count -ne 1 -or $dllEntry[0] -match '(^/|^[A-Za-z]:|(^|/)\.\.(/|$))') {
        throw 'The libmpv archive has an unexpected DLL path.'
    }
    & $tar -xf $archive -C $unpackDirectory $dllEntry[0]
    if ($LASTEXITCODE -ne 0) { throw 'Could not extract libmpv-2.dll.' }
    $sourceDll = Join-Path $unpackDirectory $dllEntry[0]
    $destinationDll = Join-Path $nativeDirectory 'libmpv-2.dll'
    Copy-Item -LiteralPath $sourceDll -Destination $destinationDll -Force
    $manifest = [ordered]@{
        source = $mpvUrl
        sourceRelease = 'https://github.com/shinchiro/mpv-winbuild-cmake/releases/tag/20261021'
        upstreamRecommendation = 'https://mpv.io/installation/'
        commit = 'e471496c56'
        architecture = 'win-x64 (baseline x86_64, not x86_64-v3)'
        archiveSha256 = $mpvHash
        dllSha256 = (Get-FileHash -LiteralPath $destinationDll -Algorithm SHA256).Hash.ToLowerInvariant()
        license = 'GPL build; see THIRD-PARTY-NOTICES.md and upstream Copyright'
    }
    $manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $nativeDirectory 'libmpv-source.json') -Encoding UTF8
    Write-Host "libmpv: $destinationDll"
}

Write-Host 'Setup finished. No machine-wide installation, PATH change, or file association was made.'
