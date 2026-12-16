<#
.SYNOPSIS
  Alive launcher: builds and starts the micro-CRM with settings from alive.json.

.EXAMPLE
  .\run                                   # start with alive.json
  .\run -Planner rules                    # override the copilot
  .\run -Frontend js -Model opencode/hy4-flash-free -Urls http://localhost:5090
  .\run -Config my.json                   # another config file
  .\run test                              # run the test suite
  .\run build                             # build only
#>
param(
    [ValidateSet('start', 'build', 'test', 'help')]
    [string] $Command = 'start',
    [string] $Config = 'alive.json',
    [string] $Frontend,
    [ValidateSet('', 'rules', 'opencode', 'claude')]
    [string] $Planner = '',
    [string] $Model,
    [string] $Urls,
    [string] $Views,
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release',
    [switch] $NoBuild
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'src/Alive.Launcher/Alive.Launcher.csproj'
$exe = Join-Path $root "src/Alive.Launcher/bin/$Configuration/net10.0/Alive.exe"
if (-not $IsWindows -and $PSVersionTable.PSVersion.Major -ge 6) { $exe = $exe -replace '\.exe$', '' }

function Invoke-Build {
    & dotnet build $project -c $Configuration --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "build failed ($LASTEXITCODE)" }
}

switch ($Command) {
    'help' { Get-Help $MyInvocation.MyCommand.Path -Detailed; return }
    'build' { Invoke-Build; return }
    'test' {
        & dotnet test (Join-Path $root 'Alive.slnx') -c $Configuration --nologo
        exit $LASTEXITCODE
    }
}

if (-not $NoBuild) { Invoke-Build }

$configPath = if ([System.IO.Path]::IsPathRooted($Config)) { $Config } else { Join-Path $root $Config }
$launcherArgs = @()
if (Test-Path $configPath) { $launcherArgs += @('--config', $configPath) }
else { Write-Warning "no config file at $configPath; the launcher will ask" }
if ($Frontend) { $launcherArgs += @('--frontend', $Frontend) }
if ($Planner) { $launcherArgs += @('--planner', $Planner) }
if ($Model) { $launcherArgs += @('--model', $Model) }
if ($Urls) { $launcherArgs += @('--urls', $Urls) }
if ($Views) { $launcherArgs += @('--views', $Views) }

Push-Location $root
try { & $exe @launcherArgs; exit $LASTEXITCODE }
finally { Pop-Location }
