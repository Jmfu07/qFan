# qFan

Controlador moderno de ventilador con arquitectura multi-marca (activo para **Lenovo ThinkPad** como **ThinkPad L490** y series T, X, L, P, W; con protección automática de BIOS para **HP** y otros fabricantes) que reemplaza al antiguo `TVicPort.sys` / `WinRing0.sys` usando **PawnIO** (driver firmado por Microsoft WHQL) y sus módulos oficiales firmados (`LpcThinkpadEC.bin` y `LpcACPIEC.bin`).

## Instalación rápida (1 clic)
1. Haz doble clic en **`Instalar_qFan.bat`**.
2. El instalador descargará e instalará automáticamente el driver oficial **PawnIO (WHQL)** desde GitHub, compilará `bin\qFan.exe` (sin necesitar Visual Studio ni .NET SDK) y te preguntará si deseas abrirlo.

## Características
* **Sin `TVicPort` ni `WinRing0`:** usa los módulos oficiales firmados de `namazso/PawnIO.Modules` v0.2.12:
  1. `LpcThinkpadEC.bin` (ventana dedicada ThinkPad `0x1600`/`0x1604`, sin conflictos con Windows ACPI).
  2. Fallback automático a `LpcACPIEC.bin` (`0x62`/`0x66` con mutex `Global\Access_EC`).
* **5 modos de control:** `BIOS Auto` (`0x80`), `Smart Curva` (con histéresis configurable), `Manual` (`0–7`), **`TURBO`** (`0x40` Disengaged a máxima potencia constante), y **`Anticheat`** (restaura BIOS Auto y detiene PawnIO antes de abrir juegos con Vanguard/FACEIT).
* **Arquitectura Multi-Marca (`HardwareProfile.cs`):**
  * Detecta el fabricante y modelo real por SMBIOS (`HKLM\HARDWARE\DESCRIPTION\System\BIOS`).
  * Habilita escritura del registro `0x2F` **únicamente** en equipos confirmados como **Lenovo ThinkPad**.
  * En laptops **HP** (ProBook/EliteBook/OMEN/Pavilion), Lenovo IdeaPad/Legion u otras marcas, activa automáticamente la **Protección de BIOS** bloqueando cualquier escritura en `0x2F` mientras se agregan mapas EC verificados por modelo.
* **Seguridad de Hardware y Supervivencia ante Apagado Brusco (`ec-bios-hardware-safety`):**
  * **Transacciones EC atómicas sub-milisegundo (`0` `Thread.Sleep` a mitad de comando):** nunca deja un byte de comando (`0x80`/`0x81`) colgado en el puerto `0x66` si el equipo pierde energía de golpe, ocupando el bus EC `< 0.05%` del tiempo.
  * **RPM constantes en Nivel 7 y TURBO:** lectura estricta por pares atómicos (`b1 == b2`) sin bytes residuales de colisión y cero reescrituras periódicas sobre `0x2F` cuando el nivel ya está fijado.
  * **Protección de Pantalla Apagada / Tapa Cerrada (Modern Standby S0ix):** intercepta `GUID_CONSOLE_DISPLAY_STATE` y `GUID_LIDSWITCH_STATE_CHANGE` para restaurar `BIOS Auto (0x80)` y pausar el bus EC apenas se apaga la pantalla o se cierra la tapa, reanudando al despertar.
  * **Restauración obligatoria a `BIOS Auto (0x80)`:** intercepta `WM_QUERYENDSESSION`, `WM_ENDSESSION`, `WM_POWERBROADCAST` (`PBT_APMSUSPEND`/`STANDBY`), `SetConsoleCtrlHandler`, `ProcessExit` y prioridad alta `SetProcessShutdownParameters(0x3FF)` con escritura de emergencia `< 50 ms`.
  * **Fail-safe de batería baja:** bloquea modos `Manual`, `Smart` y `TURBO` y fuerza `BIOS Auto (0x80)` si la batería cae a `<= 20%` sin cargador AC (se desbloquea solo al conectar cargador o superar `25%`).
  * **Fail-safe térmico en 2 etapas (sin ciclado):** cancela el modo `Manual` lento a `>= 85 °C` y fuerza retorno permanente a `BIOS Auto (0x80)` a `>= 90 °C` (`94 °C` en `TURBO`).
  * **Escritura EC blindada:** whitelist exclusiva al registro `0x2F` (`0x00..0x07`, `0x40`, `0x80`), cero escrituras al registro `0x31`, mutex multi-proceso `Global\Access_EC` y recuperación a `BIOS Auto` ante `>= 5` errores seguidos del EC.
* **Inicio automático con Windows (sin aviso UAC):** opción de 1 clic que registra la tarea programada `qFan_AutoStart` (`--minimized`) para arrancar silenciosamente en la bandeja del sistema tanto en AC como en batería aplicando de inmediato el modo guardado (ej. `Nivel 7`).
* **Skill de seguridad incluida:** `.agents/skills/ec-bios-hardware-safety/SKILL.md`.

## Compilar manualmente
No requiere Visual Studio ni .NET SDK externo (usa el compilador de C# incluido en Windows):
```powershell
.\build.ps1
```
