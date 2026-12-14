# qFan

Controlador moderno de ventilador para **Lenovo ThinkPad** (diseñado para **ThinkPad L490** y compatible con series T, X, L, P, W) que reemplaza al antiguo `TVicPort.sys` / `WinRing0.sys` usando **PawnIO** (driver firmado por Microsoft WHQL) y sus módulos oficiales firmados (`LpcThinkpadEC.bin` y `LpcACPIEC.bin`).

## Instalación rápida (1 clic)
1. Haz doble clic en **`Instalar_qFan.bat`**.
2. El instalador descargará e instalará automáticamente el driver oficial **PawnIO (WHQL)** desde GitHub, compilará `bin\qFan.exe` (sin necesitar Visual Studio ni .NET SDK) y te preguntará si deseas abrirlo.

## Características
* **Sin `TVicPort` ni `WinRing0`:** usa los módulos oficiales firmados de `namazso/PawnIO.Modules` v0.2.12:
  1. `LpcThinkpadEC.bin` (ventana dedicada ThinkPad `0x1600`/`0x1604`, sin conflictos con Windows ACPI).
  2. Fallback automático a `LpcACPIEC.bin` (`0x62`/`0x66` con mutex `Global\Access_EC`).
* **4 modos de control:** `BIOS Auto` (`0x80`), `Smart Curva` (con histéresis configurable), `Manual` (`0–7` y `64 = Max/Disengaged`), y **`Anticheat`** (restaura BIOS Auto y cierra la conexión PawnIO antes de abrir juegos con Vanguard/FACEIT).
* **Seguridad y Fail-Safes del EC:**
  * **Restauración obligatoria a `BIOS Auto (0x80)`:** intercepta `WM_QUERYENDSESSION`, `WM_ENDSESSION`, `WM_POWERBROADCAST` (`PBT_APMSUSPEND`/`STANDBY`), `SetConsoleCtrlHandler`, `ProcessExit` y prioridad alta `SetProcessShutdownParameters(0x3FF)` con escritura de emergencia `< 100 ms`.
  * **Fail-safe de batería baja:** bloquea modos `Manual` y `Smart` y fuerza `BIOS Auto (0x80)` si la batería cae a `<= 20%` sin cargador AC (se desbloquea solo al conectar cargador o superar `25%`).
  * **Fail-safe térmico en 2 etapas (sin ciclado):** cancela el modo `Manual` lento a `>= 85 °C` y fuerza retorno permanente a `BIOS Auto (0x80)` a `>= 90 °C`.
  * **Escritura EC blindada:** whitelist exclusiva al registro `0x2F` (`0x00..0x07`, `0x40`, `0x80`), mutex multi-proceso `Global\Access_EC` y recuperación a `BIOS Auto` ante `>= 3` errores seguidos del EC.
* **Bandeja del sistema (System Tray):** al cerrar la ventana se minimiza a la bandeja; para salir por completo usa *Clic derecho → Salir (Restaurar BIOS)*.

## Compilar manualmente
No requiere Visual Studio ni .NET SDK externo (usa el compilador de C# incluido en Windows):
```powershell
.\build.ps1
```

## Personalizar la curva Smart
Tras el primer cambio de modo se crea `qFan.ini` junto al ejecutable:
```ini
DefaultMode=Smart
ManualLevel=3
HysteresisC=3
PollIntervalMs=2000
EmergencyBiosTempC=92
Level=45,0
Level=55,1
Level=62,2
Level=68,3
Level=74,5
Level=80,7
Level=88,64
```