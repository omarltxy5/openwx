# FSX Live Weather

Injects **real-world live weather** into Microsoft Flight Simulator X (FSX) through
FSUIPC4. For your current aircraft position it fetches the nearest METAR and the GFS
winds‑aloft model, then writes a SimConnect‑format METAR into FSX — surface conditions,
altimeter setting, and upper winds/temperatures at every pressure level.

The whole thing ships as **one 32‑bit Windows executable** (`FSXWeather.exe`) with the
FSUIPC client library embedded. No Python, no Java, no .NET SDK, no separate bridge
process.

---

## Architecture

```
┌──────────────────────────────────────┐
│          FSXWeather.exe              │   single 32-bit WinForms app
│  (C#, .NET 4.0, FSUIPCClient.dll     │
│   embedded as a resource)            │
│                                       │
│   ├─ FSUIPC offset reads (lat/lon/alt)│
│   ├─ HTTP: IATAGeo  → nearest ICAO    │
│   ├─ HTTP: NOAA AWC → METAR            │
│   ├─ HTTP: Open-Meteo GFS → winds aloft│
│   └─ FSUIPC write @ 0xB000 (METAR)     │
└───────────────┬──────────────────────┘
                │ SimConnect / memory IPC
                ▼
        ┌──────────────────┐
        │  FSX  +  FSUIPC4  │
        └──────────────────┘
```

**Why a single 32‑bit exe?** FSUIPC4 is a 32‑bit in‑process module in FSX. Any program
that talks to it through the official `FSUIPCClient.dll` must also be 32‑bit. The GUI app
is compiled `/platform:x86` and the managed `FSUIPCClient.dll` is embedded, so it runs
standalone next to FSX with nothing else to install or keep in sync.

**How injection works.** FSX does not accept the binary FS2004 "New Weather Interface"
(0xC800). The working method — the same one used by ActiveSky, FSRealWX and other weather
engines — is to send a **SimConnect‑format METAR string** to FSUIPC offset **0xB000**.
The writable region is **0xB000–0xB7FF (2,048 bytes)**; 0xB800–0xBFFF is
for weather readback. The app sends data through an isolated write-only IPC group.
A successful IPC write does not prove FSX applied the observation. The string looks like:

```
KNUW METAR 0000Z 27009KT 10SM BKN010 OVC100 17/13 A3004 @@@ 50 3 209 22 | 100 -12 247 34
```

where the `@@@` extension carries winds aloft as `A T D S` groups:
`A` = altitude in 100s of feet, `T` = temperature °C, `D` = direction °, `S` = speed kt.

> Requires **FSUIPC4 ≥ 4.745** (the B000–B7FF METAR write area only works from that
> version on). No FSUIPC registration required — weather injection works with the free version.

---

## Features

- Live aircraft position read every 5 s from FSUIPC.
- Weather fetch on a configurable interval (1 / 5 / 15 / 30 min, default 15).
- Worldwide station METAR reports via **NOAA Aviation Weather Center** (no API key).
- Nearest station resolved via **IATAGeo** (works outside the US, no API key).
- GFS winds aloft at 9 pressure levels (850 → 100 hPa) via **Open‑Meteo** (no key).
- Cruise‑level wind summary (FL300 / FL350 / FL400) printed to the log.
- Scrolling log window; **Connect / Start / Stop** buttons.

---

## Prerequisites

| Component | Version | Notes |
|-----------|---------|-------|
| **FSX** (boxed / Steam / SE) | any | Must be running with FSUIPC4 loaded |
| **FSUIPC4** | ≥ 4.745 | No registration required |
| **.NET Framework** | 4.0+ | Built into Windows |
| Administrator rights | — | Run the app elevated if FSX runs elevated |

No Python or external runtime is required by the end user.

---

## Install (end users)

Download `FSXWeather_Setup.exe` and run it as administrator. The installer:

1. Detects the FSX install path from the registry (boxed / Dovetail / FSX‑SE) and
   defaults to `D:\FSX\Modules` if none is found.
2. Copies `FSXWeather.exe` into the FSX `Modules` folder.
3. Creates Start‑Menu and Desktop shortcuts and an uninstaller.

To use: launch **FSX Live Weather** (as admin if FSX is admin), click **Connect**, then
**Start**.

---

## Build from source (developers)

No Visual Studio or .NET SDK is required — the project compiles with the `csc.exe` that
ships inside .NET Framework 4.x.

### 1. FSUIPC SDK

Download the FSUIPC4 SDK from <https://fsuipc.com/> and extract the managed client
library:

```
FSUIPCDotNetClient2.4\DLL\4.0 Framework\FSUIPCClient.dll
```

The build scripts read it from the `FSUIPCDotNetClient2.4` SDK folder
(edit the `$sdkDir` variable in the scripts to point at your extracted SDK
location).

### 2. Build the GUI

```powershell
powershell -ExecutionPolicy Bypass -File build_gui.ps1
```

Produces a single self‑contained `Gui\bin\FSXWeather.exe` with `FSUIPCClient.dll`
embedded as a resource.

### 3. Build the installer (optional)

Requires [NSIS](https://nsis.sourceforge.io/) (installed via `winget install NSIS.NSIS`).

```powershell
powershell -ExecutionPolicy Bypass -File build_installer.ps1
```

Copies the exe into `installer\` and runs `makensis` to produce
`installer\FSXWeather_Setup.exe`.

---

## Project layout

| Path | Purpose |
|------|---------|
| `Gui/WeatherGui.cs` | The single‑exe WinForms app (current). `Gui/Program.cs` is legacy. |
| `installer/FSXWeather.nsi` | NSIS script for the installer. |
| `build_gui.ps1` | Compiles `FSXWeather.exe` (32‑bit, embedded FSUIPCClient). |
| `build_installer.ps1` | Builds the NSIS installer. |
| `driver/weather_driver.py` | Legacy 64‑bit Python driver (superseded by the GUI). |
| `Bridge/Program.cs` | Legacy 32‑bit TCP bridge (superseded by the GUI). |
| `build.ps1` | Legacy bridge build script. |
| `start_weather.bat` | Legacy two‑process launcher (superseded). |

The `driver/`, `Bridge/`, `build.ps1` and `start_weather.bat` files are kept for
reference but are **no longer needed** — the GUI replaces the entire bridge + driver +
batch workflow.

---

## Data sources (all free, no API key)

| Data | Source | Notes |
|------|--------|-------|
| Nearest station | `iatageo.com/v2/airports/nearest` | Worldwide, works outside the US |
| METAR | `aviationweather.gov/api/data/metar?ids={icao}&format=raw` | Worldwide reporting stations; raw text, HTTP 204 if no report |
| Winds aloft (GFS) | `api.open-meteo.com/v1/gfs` | 9 pressure levels, knots |

---

## Troubleshooting

| Symptom | Fix |
|---------|-----|
| "Connect" fails / FSUIPC error | FSX not running, or FSUIPC4 not installed/loaded |
| Weather never changes in FSX | Ensure FSUIPC4 ≥ 4.745, load a flight, manually select **User-defined weather** if FSX stays in a theme or real-world mode, click **Update Now**, and compare the `[verify:before]` / `[verify:after]` wind and sea-level pressure logs. The cockpit BARO value is not ambient QNH. |
| No METAR available | Check that the nearest ICAO reports METAR to NOAA. If both METAR and GFS are unavailable, no weather is injected. |
| `[gfs] failed` | Check internet; Open‑Meteo may be rate‑limited |
| App won't start | Run as administrator if FSX is elevated |

---

## Release notes — v1.0.0

Plain-text release notes for this edition:

```
FSX Live Weather v1.0.0 — Single-EXE GUI Edition

Highlights
- Rewrote the entire weather injection mechanism. The FS2004-style
  New Weather Interface (binary block at FSUIPC offset 0xC800) does
  not work in FSX. Replaced with the SimConnect METAR string method
  at FSUIPC offset 0xB000 (B000-B7FF, 2048-byte write region) — the same method
  used by FSRealWX and ActiveSky. The string is now
  "ICAO METAR ddHHmmZ <surface> @@@ A T D S | ..." where @@@ carries
  winds aloft (A=altitude in 100s ft, T=temp C, D=dir deg, S=speed kt).

- Collapsed the old two-process architecture (32-bit C# TCP bridge
  + 64-bit Python driver + batch launcher) into one 32-bit WinForms
  exe (Gui/WeatherGui.cs). FSUIPCClient.dll is embedded as a resource
  so the app is truly single-file. No Python or .NET SDK required.

Fixes
- SSL/TLS: .NET 4.0 defaults to TLS 1.0 and fails against modern
  HTTPS hosts. Force SecurityProtocol to Ssl3|Tls|Tls11|Tls12
  (48|192|768|3072) at startup so IATAGeo, MetarCentral and
  Open-Meteo all connect.

- Altitude reads 0 ft: offset 0x0570 as double misinterprets FSUnits
  (long). Switched to offset 0x6020 (GPS altitude, double metres)
  and convert to feet. Position now shows correct altitude.

- Weather sets once then never again: B000 writes are deduplicated
  by FSUIPC when the string is identical. Changed the METAR time
  from fixed 0000Z to live UTC ddHHmmZ so every injection is unique,
  and reuses a single class-level Offset<byte[]> at 0xB000 instead
  of creating a new offset each time.

- Winds aloft not setting (only QNH): fixed three bugs:
  a) GFS hour selection — was always reading index 0 (midnight).
     Now parses the "time" array and picks the current UTC hour.
  b) JSON key collision — "wind_speed_850hPa" exists in both
     hourly_units (string "kn") and hourly (array). Parser now skips
     non-array values and finds the correct array.
  c) @@@ formatting — sorted low->high, clamped ranges
     (-1500..100000 ft, -250..100 C, 0..400 kt), and added the
     required trailing " |" per the P3D/FSX SDK example.

- METAR rejected (QNH/wind stayed at 1013.2/0kt): MetarCentral JSON
  escapes "/" as "\/". The old minimal parser kept the backslash,
  producing "33\/10" which SimConnect rejects. Added proper JSON
  unescaping (\/ -> /, \\ -> \, \" -> "). Also strips RMK/NOSIG
  and the original time group, and correctly extracts the ICAO
  when the raw starts with "METAR".

- Station coverage: writes the same METAR twice — first to the
  nearest station ICAO, then 400 ms later to GLOB (global fallback).
  FSX interpolates between stations, so enroute winds now apply.
  Also writes QNH directly to offset 0x0330 (mb*16) as a fallback
  because SimConnect with CAVOK sometimes leaves the altimeter at
  standard pressure. Verification now reads both 0x0330 and 0x34A0
  and ambient wind (0x0E90/0x0E92) 6 s after inject.

Build / distribution
- build_gui.ps1 now compiles Gui/WeatherGui.cs (x86, embedded
  FSUIPCClient.dll). build_installer.ps1 produces
  installer/FSXWeather_Setup.exe (NSIS, admin, auto-detects FSX
  path, defaults to D:\FSX\Modules, Start Menu + Desktop shortcuts).
- Added LICENSE (GPL-3.0) and removed device-specific SDK paths
  from docs.
```

---

## License

This project is licensed under the **GNU General Public License v3.0 (GPL-3.0)** — see the
`LICENSE` file for the full text. In short: you are free to use, study, modify, and
distribute it, provided that any derivative work is also released under the GPL-3.0 and
the corresponding source is made available under the same terms.

FSUIPC4 itself is a separate payware product by Pete Dowson / John Dowson and requires its
own license for weather injection. This project is not affiliated with or endorsed by the
FSUIPC authors.
