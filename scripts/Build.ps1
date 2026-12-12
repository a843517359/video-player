[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ProjectEnvironment.ps1')
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dotnet = Get-ProjectDotnet
$project = Join-Path $projectRoot 'src\LocalPlayer\LocalPlayer.csproj'
$restoreConfig = Join-Path $projectRoot 'NuGet.Config'

Invoke-InProjectBuildEnvironment {
    & $dotnet build $project --configuration $Configuration "-p:RestoreConfigFile=$restoreConfig" --nologo
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
    if ($Test) {
        foreach ($testName in @('LocalPlayer.Core.Tests', 'LocalPlayer.SubtitleDiscovery.Tests', 'LocalPlayer.SubtitlePresentation.Tests', 'LocalPlayer.Preferences.Tests', 'LocalPlayer.VideoSettings.Tests', 'LocalPlayer.OverlayPlacement.Tests', 'LocalPlayer.Fullscreen.Tests')) {
            $testProject = Join-Path $projectRoot "tests\$testName\$testName.csproj"
            $testArguments = @()
            if ($testName -in @('LocalPlayer.Core.Tests', 'LocalPlayer.SubtitleDiscovery.Tests')) { $testArguments = @('--', '--watcher') }
            & $dotnet run --project $testProject --configuration $Configuration "-p:RestoreConfigFile=$restoreConfig" -p:UseSharedCompilation=false @testArguments
            if ($LASTEXITCODE -ne 0) { throw "$testName failed with exit code $LASTEXITCODE." }
        }
    }
}
