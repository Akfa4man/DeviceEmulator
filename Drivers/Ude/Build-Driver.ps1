[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'

$vsWhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vsWhere)) {
    throw 'vswhere.exe не найден. Установите Visual Studio 2026 с компонентом Windows Driver Kit.'
}

$msBuild = $null
$installations = & $vsWhere -all -products * -requires Microsoft.Component.MSBuild -property installationPath
foreach ($installation in $installations) {
    $candidateMsBuild = Join-Path $installation 'MSBuild\Current\Bin\amd64\MSBuild.exe'
    $candidateToolset = Join-Path $installation 'MSBuild\Microsoft\VC\v180\Platforms\x64\PlatformToolsets\WindowsKernelModeDriver10.0'
    if ((Test-Path -LiteralPath $candidateMsBuild) -and (Test-Path -LiteralPath $candidateToolset)) {
        $msBuild = $candidateMsBuild
        break
    }
}

if (-not $msBuild) {
    throw 'Visual Studio 2026 с 64-битным MSBuild и WindowsKernelModeDriver10.0 не найдена.'
}

$project = Join-Path $PSScriptRoot 'DeviceEmulatorUde.vcxproj'
& $msBuild $project /t:Rebuild "/p:Configuration=$Configuration" /p:Platform=x64 /m /v:minimal
if ($LASTEXITCODE -ne 0) {
    throw "Сборка драйвера завершилась с кодом $LASTEXITCODE."
}

$package = Join-Path $PSScriptRoot "x64\$Configuration\DeviceEmulatorUde"
Write-Host "Пакет драйвера создан: $package"
