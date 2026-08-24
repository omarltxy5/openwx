# FSX Live Weather via FSUIPC

Fetches real-world METAR weather + GFS winds aloft for your FSX aircraft position every 15 minutes.

## Architecture

```
┌──────────────────┐      TCP JSON       ┌──────────────────┐
│  FSUIPCBridge.exe│◄───────────────────►│ weather_driver.py│
│  (32-bit C#)     │  127.0.0.1:5000     │ (64-bit Python)  │
└────────┬─────────┘                      └────────┬─────────┘
         │ P/Invoke                                │ HTTP
         ▼                                         ▼
┌──────────────────┐                     ┌──────────────────┐
│ FSUIPC_USER.DLL  │                     │  NOAA ADDS API   │
│ (FSUIPC4 SDK)    │                     │  Open-Meteo GFS  │
└────────┬─────────┘                     └──────────────────┘
         │
         ▼
┌──────────────────┐
│  FSX / FSUIPC4   │
│  (32-bit sim)     │
└──────────────────┘
```

**Why two processes?**
FSUIPC4 (the version for FSX) is a 32-bit DLL. It can only be loaded by a 32-bit process. The C# bridge runs as 32-bit, reads FSUIPC offsets, and exposes them over TCP. The Python driver runs as 64-bit, handles METAR fetching, GFS winds aloft, scheduling, and any heavier logic.

## Prerequisites

| Component | Version | Notes |
|-----------|---------|-------|
| **FSX** | any | Must be running with FSUIPC4 installed |
| **FSUIPC4** | 4.977+ | Registered (free version works for reading) |
| **FSUIPC_USER.DLL** | from FSUIPC4 SDK | Place next to bridge .exe |
| **.NET Framework** | 4.0+ | Windows built-in |
| **Python** | 3.10+ | 64-bit is fine |

## Step 1 — Get FSUIPC_USER.DLL

Download the FSUIPC4 SDK from https://fsuipc.com/downloadspage/

Extract `FSUIPC_USER.DLL` (32-bit) and copy it into the `Bridge/bin/` folder (or wherever the bridge .exe lives).

## Step 2 — Build the Bridge

Run the build script from the project root:

```bash
powershell -ExecutionPolicy Bypass -File build.ps1
```

This uses `csc.exe` (C# 5 compiler from .NET Framework 4.0) to compile the bridge as a 32-bit executable.

Output: `Bridge\bin\FSUIPCBridge.exe`

## Step 3 — Run

Start FSX first, then open two terminals:

**Terminal 1 — Bridge (32-bit):**
```bash
cd Bridge\bin
FSUIPCBridge.exe
```

**Terminal 2 — Driver (64-bit Python):**
```bash
cd driver
python weather_driver.py
```

### Options

```
python weather_driver.py --host 127.0.0.1 --port 5000 --interval 900 --inject
```

| Flag | Default | Description |
|------|---------|-------------|
| `--host` | `127.0.0.1` | Bridge TCP host |
| `--port` | `5000` | Bridge TCP port |
| `--interval` | `900` (15 min) | Seconds between weather fetches |
| `--inject` | off | Write weather data to FSUIPC (experimental) |

## What it does

1. Every 30 seconds: reads your aircraft lat/lon/alt from FSUIPC
2. Every 15 minutes:
   - Reverse-geocodes your position to the nearest METAR station
   - Fetches the latest METAR from NOAA's aviation weather API
   - Fetches GFS winds aloft from Open-Meteo (16 pressure levels, 1000–100 hPa)
   - Prints summary of cruise-level winds (FL300/FL350/FL400)
3. If `--inject` is set: writes wind layers, temperature layers, and surface pressure to FSUIPC via the NWI (New Weather Interface) write area at offset 0xC800

### Data Sources

| Data | Source | Rate Limit |
|------|--------|------------|
| METAR | NOAA ADDS XML API | Free, no key needed |
| ICAO station lookup | api.weather.gov/points | Free, no key needed |
| Winds aloft | Open-Meteo GFS API | Free, no key needed |

### NWI Write Area (0xC800)

The bridge writes a 4096-byte block to FSUIPC offset 0xC800 containing:

| Offset | Size | Content |
|--------|------|---------|
| 0x000 | 2B | Command (NW_SET = 1) |
| 0x004 | 4B | Signature ("WEAT") |
| 0x028 | 2B | Pressure (QNH × 16) |
| 0x034 | 4B | Temperature layer count |
| 0x038 | 192B | Temperature layers (24 × 8B) |
| 0x0F8 | 4B | Wind layer count |
| 0x0FC | 384B | Wind layers (24 × 16B) |

Each wind layer: altitude (m), speed (kt), gust (kt), direction, turbulence, shear, variance.

Each temperature layer: altitude (m), daytime temp (°C), day/night variance, dew point (°C).

## Troubleshooting

| Error | Fix |
|-------|-----|
| `Cannot reach bridge` | Make sure FSUIPCBridge.exe is running on the same port |
| `FSUIPC version: 0.0 build 0` | FSX is not running or FSUIPC4 is not installed |
| `IPC request contains bad data` | Bridge must be 32-bit; use `PlatformTarget=x86` |
| `No METAR available` | You may be over open ocean; no nearby METAR station |
| `NWI write failed` | FSUIPC may not be registered; get a license from simMarket |
| `[gfs] Failed to fetch winds aloft` | Check internet connection; Open-Meteo may be rate-limited |

## Extending

- **IVAO METAR:** Replace `fetch_metar()` URL with `https://ivao.int/metar/{icao}` (requires IVAO account)
- **Weather injection via SimConnect:** For proper weather, use SimConnect's `SimConnect_WeatherSetModeCustom` + `SimConnect_WeatherSetObservation`
- **WebSocket bridge:** Replace the TCP server with a WebSocket server for browser-based dashboards
- **Data logging:** Write position + METAR to CSV/SQLite for flight analysis
