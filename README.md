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
* **Seguridad térmica integrada:** devuelve automáticamente el ventilador a `BIOS Auto` al cerrar la app, al suspender el equipo o si la temperatura supera `EmergencyBiosTempC` (92 °C por defecto).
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