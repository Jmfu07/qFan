$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) {
    throw "No se encontro el compilador de C# en $csc"
}

$outDir = Join-Path $root 'bin'
$outModDir = Join-Path $outDir 'modules'
New-Item -ItemType Directory -Force -Path $outDir, $outModDir | Out-Null

# Signal any running qFan instance to restore BIOS and exit cleanly before overwriting qFan.exe
try {
    $ev = [System.Threading.EventWaitHandle]::OpenExisting('Local\qFan_Shutdown_Signal')
    $null = $ev.Set()
    $ev.Dispose()
    Start-Sleep -Milliseconds 900
} catch { }

$exePath = Join-Path $outDir 'qFan.exe'
$prevExe = Join-Path $outDir 'qFan.prev.exe'
Remove-Item -LiteralPath $prevExe -Force -ErrorAction SilentlyContinue
if (Test-Path -LiteralPath $exePath) {
    try {
        [System.IO.File]::OpenWrite($exePath).Close()
    } catch {
        Move-Item -LiteralPath $exePath -Destination $prevExe -Force -ErrorAction SilentlyContinue
    }
}
$manifestPath = Join-Path $root 'app.manifest'
$sources = @(
    (Join-Path $root 'src\HardwareProfile.cs'),
    (Join-Path $root 'src\StartupManager.cs'),
    (Join-Path $root 'src\PawnIODriver.cs'),
    (Join-Path $root 'src\PowerMonitor.cs'),
    (Join-Path $root 'src\ThinkPadEC.cs'),
    (Join-Path $root 'src\Config.cs'),
    (Join-Path $root 'src\FanCurveControl.cs'),
    (Join-Path $root 'src\MainForm.cs'),
    (Join-Path $root 'src\Program.cs')
)

Write-Host "Compilando qFan.exe (x64)..."
& $csc /nologo /target:winexe /platform:x64 /optimize+ `
    "/win32manifest:$manifestPath" `
    "/out:$exePath" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    @sources

if ($LASTEXITCODE -ne 0) {
    throw "Error de compilacion (exit code $LASTEXITCODE)"
}

Copy-Item -Path (Join-Path $root 'modules\*.bin') -Destination $outModDir -Force

Write-Host "Compilacion exitosa: $exePath"
Get-ChildItem $outDir -Recurse | Select-Object FullName, Length | Format-Table -AutoSize
