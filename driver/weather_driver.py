#!/usr/bin/env python3
"""
Live Weather for FSX via FSUIPC Bridge (64-bit Python)

Connects to the 32-bit C# bridge over TCP, reads aircraft position,
fetches METAR from NOAA, and displays/streams weather data.

Usage:
    python weather_driver.py [--port 5000] [--interval 900] [--inject]
"""

import socket
import json
import re
import time
import sys
import urllib.request
import xml.etree.ElementTree as ET
from datetime import datetime
from pathlib import Path

# ---------------------------------------------------------------------------
# Config
# ---------------------------------------------------------------------------

DEFAULT_BRIDGE_HOST = "127.0.0.1"
DEFAULT_BRIDGE_PORT = 5000
DEFAULT_INTERVAL    = 900   # 15 minutes in seconds

# ICAO station lookup: rough bounding-box → nearest major station
# (In production, use a proper geo database like `avwx` or `metar-parse`)
IATAGEO_NEAREST_URL  = "https://www.iatageo.com/v2/airports/nearest?lat={lat}&lng={lon}"
METARCENTRAL_URL     = "https://metarcentral.com/api/weather/{icao}"

# Open-Meteo GFS pressure-level API (no API key required)
# Returns wind speed, wind direction, temperature, and geopotential height at
# key aviation pressure levels from 850 hPa (~5000 ft) to 100 hPa (~52k ft).
GFS_PRESSURE_LEVELS = [
    850, 700, 500, 400, 300, 250, 200, 150, 100,
]

def _build_open_meteo_url(lat, lon):
    """Build the Open-Meteo GFS URL for pressure-level winds and temps."""
    base = "https://api.open-meteo.com/v1/gfs"
    hourly_vars = []
    for lev in GFS_PRESSURE_LEVELS:
        hourly_vars.append(f"wind_speed_{lev}hPa")
    for lev in GFS_PRESSURE_LEVELS:
        hourly_vars.append(f"wind_direction_{lev}hPa")
    for lev in GFS_PRESSURE_LEVELS:
        hourly_vars.append(f"temperature_{lev}hPa")
    for lev in GFS_PRESSURE_LEVELS:
        hourly_vars.append(f"geopotential_height_{lev}hPa")
    return f"{base}?latitude={lat}&longitude={lon}&hourly={','.join(hourly_vars)}&wind_speed_unit=kn&forecast_days=1"

# ---------------------------------------------------------------------------
# Bridge client
# ---------------------------------------------------------------------------

class FsuipcBridge:
    """Thin TCP client for the 32-bit FSUIPC bridge."""

    def __init__(self, host: str = DEFAULT_BRIDGE_HOST, port: int = DEFAULT_BRIDGE_PORT):
        self.addr = (host, port)
        self._sock = None

    def connect(self):
        self._sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self._sock.settimeout(5.0)
        self._sock.connect(self.addr)

    def close(self):
        if self._sock:
            self._sock.close()
            self._sock = None

    def _send_recv(self, obj: dict) -> dict:
        if not self._sock:
            self.connect()
        payload = json.dumps(obj) + "\n"
        self._sock.sendall(payload.encode())
        buf = b""
        while True:
            chunk = self._sock.recv(4096)
            if not chunk:
                raise ConnectionError("Bridge closed connection")
            buf += chunk
            if b"\n" in buf:
                break
        return json.loads(buf.split(b"\n", 1)[0].decode())

    def get_position(self) -> dict:
        """Return {"lat": float, "lon": float, "alt": float, "ok": bool}."""
        try:
            return self._send_recv({"cmd": "position"})
        except Exception as e:
            return {"ok": False, "error": str(e)}

    def write_offset(self, offset_hex: str, data_b64: str) -> dict:
        """Write base64-encoded data to an FSUIPC offset."""
        return self._send_recv({"cmd": "write", "offset": offset_hex, "data": data_b64})

# ---------------------------------------------------------------------------
# METAR fetcher
# ---------------------------------------------------------------------------

def icao_from_coords(lat: float, lon: float) -> str | None:
    """Use IATAGeo API to find the nearest airport by coordinates."""
    url = IATAGEO_NEAREST_URL.format(lat=lat, lon=lon)
    try:
        req = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0"})
        with urllib.request.urlopen(req, timeout=10) as resp:
            data = json.loads(resp.read().decode())
        if data.get("success") and data.get("data"):
            icao = data["data"].get("icaoCode")
            name = data["data"].get("name", "Unknown")
            dist = data["data"].get("distanceMeters", 0)
            print(f"  [station] Nearest: {name} ({icao}) - {dist/1000:.1f} km")
            return icao
    except Exception as e:
        print(f"  [station] IATAGeo lookup failed: {e}")
    return None


def fetch_metar(icao: str) -> str | None:
    """Fetch the latest METAR string for *icao* from MetarCentral (worldwide)."""
    url = METARCENTRAL_URL.format(icao=icao)
    try:
        req = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0"})
        with urllib.request.urlopen(req, timeout=10) as resp:
            data = json.loads(resp.read().decode())
        if data.get("metar") and data["metar"].get("raw"):
            return data["metar"]["raw"]
    except Exception as e:
        print(f"  [metar] fetch failed for {icao}: {e}")
    return None

# ---------------------------------------------------------------------------
# Winds aloft fetcher (Open-Meteo GFS pressure levels)
# ---------------------------------------------------------------------------

def fetch_winds_aloft(lat, lon):
    """
    Fetch wind speed, wind direction, temperature, and geopotential height
    at each pressure level from the Open-Meteo GFS API.
    
    Returns a list of dicts, one per pressure level, e.g.:
      [{"hpa":1000, "alt_m":110, "speed_kt":12, "dir_deg":270, "temp_c":15}, ...]
    """
    url = _build_open_meteo_url(lat, lon)
    try:
        req = urllib.request.Request(url, headers={"User-Agent": "FSXLiveWeather/1.0"})
        with urllib.request.urlopen(req, timeout=15) as resp:
            data = json.loads(resp.read().decode())

        hourly = data.get("hourly", {})
        if not hourly:
            print(f"  [gfs] No hourly data in response")
            return []

        # The API returns time-series arrays; take the first time step (nearest hour)
        layers = []
        for i, hpa in enumerate(GFS_PRESSURE_LEVELS):
            # Get value at index 0 (current/nearest hour)
            speed_kt = hourly.get(f"wind_speed_{hpa}hPa", [None])[0]
            dir_deg  = hourly.get(f"wind_direction_{hpa}hPa", [None])[0]
            temp_c   = hourly.get(f"temperature_{hpa}hPa", [None])[0]
            alt_m    = hourly.get(f"geopotential_height_{hpa}hPa", [None])[0]

            if speed_kt is None or dir_deg is None or temp_c is None or alt_m is None:
                continue

            layers.append({
                "hpa": hpa,
                "alt_m": int(alt_m),
                "speed_kt": round(speed_kt),
                "dir_deg": round(dir_deg),
                "temp_c": round(temp_c, 1),
            })

        print(f"  [gfs] Fetched {len(layers)} pressure levels from Open-Meteo")
        return layers

    except Exception as e:
        print(f"  [gfs] Failed to fetch winds aloft: {e}")
        return []


def inject_nwi(bridge, metar, winds_aloft, pressure_qnh=1013.25):
    """
    Write wind layers + temp layers + surface pressure to FSUIPC via the
    bridge's set_nwi command.
    
    The bridge writes a 4096-byte block to FSUIPC offset 0xC800 (NWI area).
    """
    # Build wind layers for NWI (up to 24 layers)
    wind_layers = []
    for w in winds_aloft[:24]:
        wind_layers.append({
            "alt_m": w["alt_m"],
            "speed_kt": w["speed_kt"],
            "dir_deg": w["dir_deg"],
            "gust_kt": 0,
            "turb": 0,
        })

    # Build temp layers (same altitudes as wind layers, up to 24)
    temp_layers = []
    for w in winds_aloft[:24]:
        temp_layers.append({
            "alt_m": w["alt_m"],
            "temp_c": w["temp_c"],
            "dewpoint_c": w["temp_c"] - 5,  # rough estimate: Td ≈ T - 5°C
        })

    payload = {
        "cmd": "set_nwi",
        "winds": wind_layers,
        "temps": temp_layers,
        "pressure_qnh": pressure_qnh,
    }

    result = bridge._send_recv(payload)
    if result.get("ok"):
        wc = result.get("winds", 0)
        tc = result.get("temps", 0)
        print(f"  [inject] NWI write OK — {wc} wind layers, {tc} temp layers")
    else:
        err = result.get("err") or result.get("error", "unknown")
        print(f"  [inject] NWI write failed: {err}")


# ---------------------------------------------------------------------------
# Optional: inject weather back into FSX via FSUIPC offset write
# ---------------------------------------------------------------------------

def extract_qnh(metar):
    """Extract QNH (altimeter setting) from a METAR string. Returns hPa."""
    import re
    # Match A#### pattern (altimeter in inches Hg)
    m = re.search(r'\sA(\d{4})\b', metar)
    if m:
        inches = float(m.group(1)) / 100.0
        return inches * 33.8639  # convert inHg to hPa
    # Match Q#### pattern (QNH in hPa directly)
    m = re.search(r'\sQ(\d{4})\b', metar)
    if m:
        return float(m.group(1))
    return 1013.25


def inject_metar(bridge: FsuipcBridge, metar: str, winds_aloft=None):
    """
    Write METAR + wind layers + temp layers into FSUIPC via offset 0xB000.
    
    Uses SimConnect METAR format:
      "ICAO METAR 0000Z DDDSSSUUU ... QNNNN @@@ ATDS | ATDS | ..."
    
    The @@@ extension contains winds aloft:
      A = altitude in 100s of feet (-1500 to 100000)
      T = temperature in Celsius (-250 to 100)
      D = direction in degrees (0-360)
      S = speed in knots (0-400)
    """
    qnh = extract_qnh(metar)
    print(f"  [inject] QNH: {qnh:.1f} hPa")

    # Extract ICAO from METAR, skipping METAR/SPECI keywords
    # Raw METARs often look like "METAR KNUW 221523Z ..." or "KNUW 221523Z ..."
    icao = None
    body = metar or ""
    parts = body.split()
    for i, tok in enumerate(parts):
        if tok in ("METAR", "SPECI", "COR", "AUTO"):
            continue
        # First non-keyword token should be the station ID (4 chars, or GLOB)
        if len(tok) == 4 and tok.isalpha():
            icao = tok
            # Body = everything after the ICAO token
            body = " ".join(parts[i+1:])
            break

    if not icao:
        icao = "GLOB"
        print("  [inject] No ICAO found — using GLOB (global weather)")

    # Strip remarks (RMK ...) — SimConnect may reject unknown trailing groups
    for kw in ("RMK", "NOSIG"):
        if f" {kw} " in f" {body} " or body.startswith(f"{kw} "):
            idx2 = (" " + body).find(f" {kw}")
            if idx2 >= 0:
                body = body[:idx2].strip()

    # Strip the original observation-time group (HHMM, DDHHMM, HHMMZ, DDHHMMZ)
    # since we already prepend our own "0000Z" — only one DATETIME is allowed
    bparts = body.split()
    if bparts and (re.match(r'^\d{4}Z?$', bparts[0]) or re.match(r'^\d{6}Z?$', bparts[0])):
        body = " ".join(bparts[1:])

    # Remove &A altitude extension if present (not allowed when setting)
    if '&A' in body:
        body = body.split('&A')[0].strip()

    # Build the SimConnect-format METAR string: ICAO METAR HHMMZ <body>
    sim_metar = f"{icao} METAR 0000Z {body}".strip()
    
    # Add winds aloft extension if available
    if winds_aloft:
        wind_parts = []
        for w in winds_aloft:
            # A = altitude in 100s of feet
            alt_100ft = round(w["alt_m"] * 3.28084 / 100)
            # T = temperature in Celsius
            temp_c = round(w["temp_c"])
            # D = direction in degrees
            dir_deg = w["dir_deg"]
            # S = speed in knots
            speed_kt = w["speed_kt"]
            
            # Clamp values to valid ranges
            alt_100ft = max(-1500, min(100000, alt_100ft))
            temp_c = max(-250, min(100, temp_c))
            dir_deg = dir_deg % 360
            speed_kt = max(0, min(400, speed_kt))
            
            wind_parts.append(f"{alt_100ft} {temp_c} {dir_deg} {speed_kt}")
        
        if wind_parts:
            sim_metar += " @@@ " + " | ".join(wind_parts)
    
    print(f"  [inject] SimConnect METAR: {sim_metar[:120]}...")
    
    # Send to bridge
    payload = {
        "cmd": "set_metar",
        "metar": sim_metar,
    }
    
    result = bridge._send_recv(payload)
    if result.get("ok"):
        print(f"  [inject] METAR write OK — {result.get('len', '?')} bytes")
    else:
        err = result.get("err") or result.get("error", "unknown")
        print(f"  [inject] METAR write failed: {err}")

# ---------------------------------------------------------------------------
# Main loop
# ---------------------------------------------------------------------------

def now_str():
    return datetime.now().strftime("%H:%M:%S")


def main():
    import argparse
    parser = argparse.ArgumentParser(description="Live Weather for FSX via FSUIPC Bridge")
    parser.add_argument("--host",     default=DEFAULT_BRIDGE_HOST, help="Bridge host (default 127.0.0.1)")
    parser.add_argument("--port",     type=int, default=DEFAULT_BRIDGE_PORT, help="Bridge port (default 5000)")
    parser.add_argument("--interval", type=int, default=DEFAULT_INTERVAL, help="Poll interval seconds (default 900)")
    parser.add_argument("--inject",   action="store_true", help="Write METAR back into FSUIPC (experimental)")
    args = parser.parse_args()

    print("=" * 56)
    print("  FSX Live Weather Driver  (64-bit Python)")
    print("=" * 56)
    print(f"  Bridge     : {args.host}:{args.port}")
    print(f"  Interval   : {args.interval}s  ({args.interval // 60} min)")
    print(f"  Injection  : {'ON' if args.inject else 'off'}")
    print()

    bridge = FsuipcBridge(args.host, args.port)

    # Test connection
    pos = bridge.get_position()
    if not pos.get("ok"):
        print(f"[!] Cannot reach bridge: {pos.get('error', 'unknown')}")
        print("    Make sure the 32-bit FSUIPCBridge.exe is running and FSX is active.")
        sys.exit(1)
    print(f"[OK] Bridge connected.  Initial pos: {pos['lat']:.4f}, {pos['lon']:.4f}, {pos['alt']:.0f} ft\n")

    last_fetch = 0.0

    try:
        while True:
            now = time.time()

            # Always fetch position for status
            pos = bridge.get_position()
            if not pos.get("ok"):
                print(f"[{now_str()}] Bridge read error: {pos.get('error')}")
                time.sleep(5)
                continue

            lat, lon, alt = pos["lat"], pos["lon"], pos["alt"]
            print(f"[{now_str()}] Position: {lat:.4f} N, {lon:.4f} E  |  Alt: {alt:.0f} ft")

            # Fetch weather every 15 minutes (or first run)
            if (now - last_fetch) >= args.interval or last_fetch == 0.0:
                print(f"  Fetching weather for {lat:.4f}, {lon:.4f} ...")
                icao = icao_from_coords(lat, lon)
                metar = None
                winds_aloft = []

                if icao:
                    metar = fetch_metar(icao)
                    if metar:
                        print(f"  METAR [{icao}]: {metar}")
                    else:
                        print(f"  No METAR available for {icao}")

                # Fetch GFS winds aloft (always, even without METAR)
                winds_aloft = fetch_winds_aloft(lat, lon)
                if winds_aloft:
                    # Show a summary of key cruise levels
                    for w in winds_aloft:
                        if w["hpa"] in [300, 250, 200]:  # FL300/FL350/FL400
                            fl = round(w["alt_m"] * 3.28084 / 100)
                            print(f"  {w['hpa']}hPa ~FL{fl}: {w['speed_kt']}kt @ {w['dir_deg']}°  {w['temp_c']}°C")

                if args.inject:
                    inject_metar(bridge, metar or "", winds_aloft)

                last_fetch = now
                print()

            # Sleep until next poll (check every 30 s for responsiveness)
            time.sleep(min(30, args.interval))

    except KeyboardInterrupt:
        print("\n[exit] Stopped.")
    finally:
        bridge.close()


if __name__ == "__main__":
    main()
