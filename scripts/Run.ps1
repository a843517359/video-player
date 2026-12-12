[CmdletBinding()]
param(
    [Parameter(Position = 0)][string]$Video,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ($Video) {
    $Video = (Resolve-Path -LiteralPath $Video -ErrorAction Stop).ProviderPath
    if (-not (Test-Path -LiteralPath $Video -PathType Leaf)) { throw 'Video must be a file.' }
}
if (-not (Test-Path -LiteralPath (Join-Path $projectRoot 'runtimes\win-x64\native\libmpv-2.dll'))) {
    throw 'The native playback DLL is missing. Run scripts/Setup.ps1 first.'
}
if (-not $NoBuild) {
    & (Join-Path $PSScriptRoot 'Build.ps1') -Configuration $Configuration
}
$player = Join-Path $projectRoot "src\LocalPlayer\bin\$Configuration\net10.0-windows\LocalPlayer.exe"
if (-not (Test-Path -LiteralPath $player)) { throw 'Player executable not found. Run scripts/Build.ps1 first.' }

# Let the apphost find the project-local desktop runtime if a machine-wide
# .NET Desktop Runtime is absent. This variable is scoped to this invocation.
$savedDotnetRoot = [Environment]::GetEnvironmentVariable('DOTNET_ROOT_X64', 'Process')
try {
    $localDotnetRoot = Join-Path $projectRoot '.tools\dotnet'
    if (Test-Path -LiteralPath (Join-Path $localDotnetRoot 'dotnet.exe')) {
        [Environment]::SetEnvironmentVariable('DOTNET_ROOT_X64', $localDotnetRoot, 'Process')
    }
    if ($Video) { & $player $Video }
    else { & $player }
}
finally {
    [Environment]::SetEnvironmentVariable('DOTNET_ROOT_X64', $savedDotnetRoot, 'Process')
}
