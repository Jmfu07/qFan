---
name: ec-bios-hardware-safety
description: >-
  Mandatory hardware safety protocol for writing, auditing, or modifying software
  that accesses Embedded Controllers (EC ports 0x62/0x66, 0x1600/0x1604, Super I/O),
  ACPI registers, fan controllers, or BIOS/UEFI interfaces on laptops and PCs
  (Lenovo ThinkPad, HP, Dell, ASUS, etc.). Activate whenever developing fan control,
  thermal management, PawnIO/WinRing0/TVicPort tools, or low-level hardware utilities.
---

# Embedded Controller (EC) & BIOS Hardware Safety Protocol

Improper writes or interrupted transactions on battery-backed Embedded Controller (EC) buses (`0x62/0x66`, `0x1600/0x1604`, Super I/O) can wedge the EC state machine across hard power-offs, causing BIOS POST hangs, boot failures, or overheating. Always enforce every rule below.

## 1. Multi-Brand SMBIOS Identification Before Any Write
* Read SMBIOS (`HKLM\HARDWARE\DESCRIPTION\System\BIOS`: `SystemManufacturer`, `SystemFamily`, `SystemProductName`, `SystemVersion`) at startup before enabling any write command.
* **Never** apply one vendor's EC register map to another vendor (e.g., ThinkPad's `0x2F` fan register must **never** be written on HP, Dell, ASUS, or desktop motherboards, where `0x2F` may control battery/VR state).
* On unrecognized or read-only profiles (e.g., generic HP/ACPI), force **Read-Only / Safe Telemetry Mode** until a model-verified EC register profile is matched.

## 2. Strict Register & Value Whitelisting
* Reject at the lowest write function any register offset not explicitly whitelisted for the active hardware profile (e.g., on single-fan ThinkPads like L490, allow **only** `0x2F`; never write `0x31` dual-fan switch registers unless dual-fan hardware is confirmed).
* Validate the payload byte against an explicit allowlist (e.g., `0x00..0x07`, `0x40` Disengaged, `0x80` BIOS Auto for ThinkPad `0x2F`).

## 3. Atomic Sub-Millisecond EC Transactions (Hard Power-Off Survival)
* **Zero `Thread.Sleep` mid-transaction:** Once a command byte (`0x80` read / `0x81` write) is sent to the EC command port (`0x66` / `0x1604`), complete the address and data phase using bounded micro-spins (`< 2-4 ms` total) without yielding the CPU for 15 ms OS timer sleeps. Leaving an unfinished command latched in `0x66` when power is abruptly cut can wedge battery-backed EC firmware during the next BIOS POST.
* **Bus idle cleanup:** If any `IBF`/`OBF` wait times out, drain any pending `OBF` byte from the data port before releasing `Global\Access_EC` so the EC command state machine returns to idle.
* **Low bus duty cycle (`< 0.2%`):** Poll every `2500-4000 ms` (never hammer `0x62/0x66` dozens of times per second), skip unwired dead sensor offsets, and **never re-write the fan register when it already holds the target byte** (spurious re-writes reset EC PWM tachometer loops and cause periodic RPM drops).
* **No collided fallback bytes:** When verifying a shared-bus (`0x62/0x66`) read via paired reads (`b1 == b2`), discard mismatches (`return false`) instead of returning an unverified byte that could trigger false register writes.

## 4. Mandatory Five-Layer Fail-Safes
Every hardware fan/thermal tool must implement all five fail-safes:
1. **OS Shutdown / Forced Termination:** `SetProcessShutdownParameters(0x3FF, 0)`, `WM_QUERYENDSESSION`, `WM_ENDSESSION` (`ShutdownBlockReasonCreate`), `SetConsoleCtrlHandler` (rooted static delegate), `AppDomain.ProcessExit`, and `UnhandledException` -> fast `< 100 ms` restore to BIOS Auto (`0x80`).
2. **S3/S4 & Modern Standby (S0ix / Screen Off / Lid Close):** Intercept `WM_POWERBROADCAST` (`PBT_APMSUSPEND`) **and** `RegisterPowerSettingNotification` (`GUID_CONSOLE_DISPLAY_STATE`, `GUID_LIDSWITCH_STATE_CHANGE`) to restore BIOS Auto (`0x80`) and pause EC polling while sleeping/screen-off.
3. **Low-Battery Lockout (Critical):** Monitor AC & battery (`GetSystemPowerStatus` + `PBT_APMPOWERSTATUSCHANGE`). On DC battery `<= 20%`, force BIOS Auto (`0x80`) and lock out manual/custom modes until AC is connected or charge exceeds hysteresis (`>= 25%`).
4. **Permanent Two-Stage Thermal Cutoff:** Exit low-RPM manual mode permanently at `>= 85 C` and force BIOS Auto (`0x80`) globally at `>= 90 C` (must change active mode so it never cycles back to low RPM upon cooling 1 C).
5. **Consecutive Bus Error Recovery:** After `>= 3` consecutive EC read/write failures, execute fast BIOS Auto restore and revert to BIOS mode.