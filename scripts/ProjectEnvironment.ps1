# Shared process-local build isolation. The previous environment is restored
# even when the SDK returns an error; this never edits user or machine settings.
function Invoke-InProjectBuildEnvironment {
    param([Parameter(Mandatory = $true)][scriptblock]$Action)
    $projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    $buildEnvironment = @{
        APPDATA = Join-Path $projectRoot '.tools\appdata'
        DOTNET_CLI_HOME = Join-Path $projectRoot '.tools\cli-home'
        NUGET_PACKAGES = Join-Path $projectRoot '.tools\nuget'
        DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
        DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    }
    $savedEnvironment = @{}
    foreach ($name in $buildEnvironment.Keys) {
        $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $buildEnvironment[$name], 'Process')
    }
    try {
        foreach ($directory in @($buildEnvironment.APPDATA, $buildEnvironment.DOTNET_CLI_HOME, $buildEnvironment.NUGET_PACKAGES)) {
            New-Item -ItemType Directory -Force -Path $directory | Out-Null
        }
        & $Action
    }
    finally {
        foreach ($name in $buildEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name], 'Process')
        }
    }
}

function Get-ProjectDotnet {
    $projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    $localDotnet = Join-Path $projectRoot '.tools\dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $localDotnet) { return $localDotnet }
    $systemDotnet = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($null -eq $systemDotnet) { throw 'No .NET SDK found. Run scripts/Setup.ps1 first.' }
    return $systemDotnet.Source
}
