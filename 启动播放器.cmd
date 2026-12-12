@echo off
setlocal DisableDelayedExpansion
set "LOCALPLAYER_DIST=%~dp0dist"
set "LOCALPLAYER_ARGC=0"
:media
if "%~1"=="" goto launch
set /a LOCALPLAYER_ARGC+=1 >nul
set "LOCALPLAYER_ARG_%LOCALPLAYER_ARGC%=%~f1"
shift
goto media
:launch
if exist "%~dp0.tools\dotnet\shared\Microsoft.WindowsDesktop.App\" set "DOTNET_ROOT_X64=%~dp0.tools\dotnet"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -Command ^
  "$ErrorActionPreference = 'Stop'; try {" ^
  "  $players = foreach ($dir in (Get-ChildItem -LiteralPath $env:LOCALPLAYER_DIST -Directory -Filter 'LocalPlayer*')) {" ^
  "    $release = $dir.Name; $build = ''; if ($release -match '^(.+)-([0-9]{8}-[0-9]{6})-[0-9a-f]{8}$') { $release = $Matches[1]; $build = $Matches[2] };" ^
  "    if ($release -match '^LocalPlayer-(\d+\.\d+\.\d+)([-+][A-Za-z0-9.-]+)?$') { $version = [version]$Matches[1]; $stable = $Matches[2] -notlike '-*' }" ^
  "    elseif ($release -eq 'LocalPlayer') { $version = [version]'0.0.0'; $stable = $true } else { continue };" ^
  "    $exe = Join-Path $dir.FullName 'LocalPlayer.exe'; if (Test-Path -LiteralPath $exe -PathType Leaf) {" ^
  "      [pscustomobject]@{ Version = $version; Stable = $stable; Build = $build; Created = $dir.CreationTimeUtc; Exe = $exe; Folder = $dir.FullName }" ^
  "    }" ^
  "  };" ^
  "  $latest = $players | Sort-Object Version, Stable, Build, Created -Descending | Select-Object -First 1;" ^
  "  if (!$latest) { throw 'No published LocalPlayer.exe found in dist. Run scripts\Publish.ps1 first.' };" ^
  "  foreach ($file in 'LocalPlayer.dll','LocalPlayer.runtimeconfig.json','LocalPlayer.deps.json','runtimes\win-x64\native\libmpv-2.dll') {" ^
  "    if (!(Test-Path -LiteralPath (Join-Path $latest.Folder $file) -PathType Leaf)) { throw ('Incomplete player package. Missing ' + $file + ' in ' + $latest.Folder) }" ^
  "  };" ^
  "  $media = for ($i=1; $i -le [int]$env:LOCALPLAYER_ARGC; $i++) {" ^
  "    $path = [Environment]::GetEnvironmentVariable('LOCALPLAYER_ARG_' + $i); if ($path.EndsWith('\')) { $path += '\' }; ([string][char]34 + $path + [char]34)" ^
  "  };" ^
  "  if ($env:LOCALPLAYER_LAUNCH_PREVIEW -eq '1') { $latest.Exe; $media; exit 0 };" ^
  "  $options = @{FilePath=$latest.Exe; WorkingDirectory=$latest.Folder}; if ($media) { $options.ArgumentList = $media -join ' ' };" ^
  "  Start-Process @options -ErrorAction Stop" ^
  "} catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }"
if not errorlevel 1 exit /b 0
pause
exit /b 1
