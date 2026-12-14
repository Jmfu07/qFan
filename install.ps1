$ErrorActionPreference = 'Stop'

# Ensure Administrator privileges
$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Host "Solicitando permisos de Administrador..." -ForegroundColor Yellow
    Start-Process powershell -Verb RunAs -ArgumentList "-ExecutionPolicy Bypass -File `"$($MyInvocation.MyCommand.Path)`""
    exit 0
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Write-Host "============================================" -ForegroundColor Cyan
Write-Host "     Instalador de qFan + Driver PawnIO     " -ForegroundColor Cyan
Write-Host "============================================" -ForegroundColor Cyan
Write-Host ""

# 1. Check / Install official WHQL-signed PawnIO driver
$pawnDll = Join-Path $env:ProgramFiles 'PawnIO\PawnIOLib.dll'
if (Test-Path $pawnDll) {
    Write-Host "[OK] Driver PawnIO ya esta instalado en: $pawnDll" -ForegroundColor Green
} else {
    Write-Host "[1/2] Descargando driver oficial PawnIO (firmado WHQL) desde GitHub..." -ForegroundColor Yellow
    $setupPath = Join-Path $env:TEMP 'PawnIO_setup.exe'
    $url = 'https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe'

    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest -Uri $url -OutFile $setupPath -UseBasicParsing
    } catch {
        Write-Host "[ERROR] No se pudo descargar PawnIO_setup.exe automaticamente." -ForegroundColor Red
        Write-Host "Descargalo manualmente desde: https://pawnio.eu/" -ForegroundColor Yellow
        Pause
        exit 1
    }

    Write-Host "Ejecutando instalador oficial de PawnIO (sigue los pasos en pantalla)..." -ForegroundColor Cyan
    $proc = Start-Process -FilePath $setupPath -Wait -PassThru
    Remove-Item -Force $setupPath -ErrorAction SilentlyContinue

    if (-not (Test-Path $pawnDll)) {
        Write-Host "[AVISO] No se detecto PawnIOLib.dll tras el instalador. Verifica si completaste la instalacion." -ForegroundColor Yellow
    } else {
        Write-Host "[OK] Driver PawnIO instalado correctamente." -ForegroundColor Green
    }
}

# 2. Build qFan.exe if not already compiled
$exePath = Join-Path $root 'bin\qFan.exe'
if (-not (Test-Path $exePath)) {
    Write-Host "[2/2] Compilando qFan.exe (x64)..." -ForegroundColor Yellow
    & (Join-Path $root 'build.ps1')
} else {
    Write-Host "[OK] qFan.exe ya esta compilado en: $exePath" -ForegroundColor Green
}

Write-Host ""
Write-Host "Todo listo! Puedes ejecutar: $exePath" -ForegroundColor Green
$ans = Read-Host "Quieres abrir qFan ahora? (S/N)"
if ($ans -match '^[sSyY]') {
    Start-Process -FilePath $exePath
}