[CmdletBinding()]
param(
    [string]$BuildRoot,
    [switch]$TrustTestCertificate,
    [string]$LogPath
)

$ErrorActionPreference = 'Stop'

if (-not $BuildRoot) {
    $BuildRoot = Join-Path $PSScriptRoot 'x64\Debug'
}

if ($LogPath) {
    Start-Transcript -Path $LogPath -Force | Out-Null
}

trap {
    Write-Error $_
    if ($LogPath) {
        Stop-Transcript | Out-Null
    }
    exit 1
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Запустите PowerShell от имени администратора.'
}

if (-not (Test-Path -LiteralPath $BuildRoot)) {
    throw "Каталог сборки не найден: $BuildRoot"
}

$candidateDirectories = @((Get-Item -LiteralPath $BuildRoot)) +
    @(Get-ChildItem -LiteralPath $BuildRoot -Recurse -Directory)

$packageDirectory = $candidateDirectories |
    Where-Object {
        (Test-Path -LiteralPath (Join-Path $_.FullName 'DeviceEmulatorUde.inf')) -and
        (Test-Path -LiteralPath (Join-Path $_.FullName 'DeviceEmulatorUde.sys')) -and
        (Test-Path -LiteralPath (Join-Path $_.FullName 'deviceemulatorude.cat')) -and
        (Test-Path -LiteralPath (Join-Path $_.FullName 'VirtualUsbWinUsb.inf')) -and
        (Test-Path -LiteralPath (Join-Path $_.FullName 'virtualusbwinusb.cat'))
    } |
    Select-Object -First 1

if (-not $packageDirectory) {
    throw "Полный собранный пакет не найден в $BuildRoot. Сначала запустите Build-Driver.ps1."
}

$controllerInf = Join-Path $packageDirectory.FullName 'DeviceEmulatorUde.inf'
$winUsbInf = Join-Path $packageDirectory.FullName 'VirtualUsbWinUsb.inf'

if ($TrustTestCertificate) {
    $certificate = Get-ChildItem -LiteralPath $BuildRoot -Recurse -Filter 'DeviceEmulatorUde.cer' -File |
        Select-Object -First 1

    if (-not $certificate) {
        throw "Тестовый сертификат DeviceEmulatorUde.cer не найден в $BuildRoot."
    }

    foreach ($storeName in @('Root', 'TrustedPublisher')) {
        & certutil.exe -f -addstore $storeName $certificate.FullName
        if ($LASTEXITCODE -ne 0) {
            throw "Не удалось добавить тестовый сертификат в хранилище $storeName, код $LASTEXITCODE."
        }
    }
}

$devcon = Get-Command devcon.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
if (-not $devcon) {
    $kitsTools = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Tools'
    $devcon = Get-ChildItem $kitsTools -Recurse -Filter devcon.exe -ErrorAction SilentlyContinue |
        Where-Object FullName -Match '\\x64\\' |
        Sort-Object FullName -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}

if (-not $devcon) {
    throw 'devcon.exe не найден. Установите Windows Driver Kit или добавьте devcon.exe в PATH.'
}

& pnputil.exe /add-driver $winUsbInf /install
if ($LASTEXITCODE -ne 0) {
    throw "Не удалось подготовить WinUSB INF, код $LASTEXITCODE."
}

& $devcon install $controllerInf 'Root\DeviceEmulatorUde'
if ($LASTEXITCODE -ne 0) {
    throw "Не удалось установить UdeCx-контроллер, код $LASTEXITCODE."
}

Write-Host "UdeCx-контроллер и WinUSB-пакет установлены из $($packageDirectory.FullName)."

if ($LogPath) {
    Stop-Transcript | Out-Null
}
