[CmdletBinding()]
param(
    [string]$BuildRoot = (Join-Path $PSScriptRoot 'x64')
)

$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Запустите PowerShell от имени администратора.'
}

if (-not (Test-Path -LiteralPath $BuildRoot)) {
    throw "Каталог сборки не найден: $BuildRoot"
}

$controllerInf = Get-ChildItem $BuildRoot -Recurse -Filter 'DeviceEmulatorUde.inf' |
    Select-Object -First 1 -ExpandProperty FullName
$winUsbInf = Get-ChildItem $BuildRoot -Recurse -Filter 'VirtualUsbWinUsb.inf' |
    Select-Object -First 1 -ExpandProperty FullName

if (-not $controllerInf -or -not $winUsbInf) {
    throw "Собранный пакет не найден в $BuildRoot. Сначала соберите DeviceEmulatorUde.vcxproj в Visual Studio/WDK."
}

$devcon = Get-Command devcon.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
if (-not $devcon) {
    $kitsTools = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Tools'
    $devcon = Get-ChildItem $kitsTools -Recurse -Filter devcon.exe -ErrorAction SilentlyContinue |
        Where-Object FullName -Match '\\x64\\' |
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

Write-Host 'UdeCx-контроллер и WinUSB-пакет установлены.'
