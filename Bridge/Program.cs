using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.IO;
using FSUIPC;

namespace FSUIPCBridge
{
    class Program
    {
        // Offsets
        static Offset<long> playerLatitude  = new Offset<long>(0x0560);
        static Offset<long> playerLongitude = new Offset<long>(0x0568);
        static Offset<double> playerAltitude = new Offset<double>(0x0570);
        static Offset<short> onGround       = new Offset<short>(0x0366);

        static void Main(string[] args)
        {
            int port = 5000;
            if (args.Length > 0) int.TryParse(args[0], out port);

            Console.WriteLine("=== FSUIPC Bridge (32-bit) ===");
            Console.WriteLine("Serving aircraft position on TCP port " + port);
            Console.WriteLine();

            try
            {
                FSUIPCConnection.Open();
                Console.WriteLine("[OK] Connected to FSUIPC");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[!!] " + ex.Message);
                Console.WriteLine("Make sure FSX is running and FSUIPC4 is installed.");
                Console.WriteLine("Press any key to exit...");
                Console.ReadKey();
                return;
            }

            var server = new TcpListener(IPAddress.Loopback, port);
            server.Start();
            Console.WriteLine("[OK] Listening on 127.0.0.1:" + port);
            Console.WriteLine();

            bool running = true;
            Console.CancelKeyPress += (s, e) => { e.Cancel = true; running = false; };

            while (running)
            {
                if (server.Pending())
                {
                    TcpClient client = server.AcceptTcpClient();
                    Thread t = new Thread(() => HandleClient(client)) { IsBackground = true };
                    t.Start();
                }
                Thread.Sleep(50);
            }

            FSUIPCConnection.Close();
            server.Stop();
            Console.WriteLine("[exit] Stopped.");
        }

        static void HandleClient(TcpClient client)
        {
            using (client)
            using (NetworkStream ns = client.GetStream())
            using (var reader = new StreamReader(ns, new UTF8Encoding(false)))
            using (var writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true })
            {
                Console.WriteLine("[conn] " + client.Client.RemoteEndPoint);

                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string response = ProcessCommand(line.Trim());
                    writer.WriteLine(response);
                }

                Console.WriteLine("[disc] " + client.Client.RemoteEndPoint);
            }
        }

        static string ProcessCommand(string json)
        {
            try
            {
                string cmd = JsonGet(json, "cmd");

                if (cmd == "position")
                    return ReadPosition();

                if (cmd == "ping")
                    return "{\"ok\":true}";

                if (cmd == "set_nwi")
                    return SetNwiWeather(json);

                if (cmd == "set_metar")
                    return SetMetarWeather(json);

                return "{\"ok\":false,\"error\":\"unknown cmd\"}";
            }
            catch (FSUIPCException ex)
            {
                return "{\"ok\":false,\"error\":\"" + Esc(ex.Message) + "\"}";
            }
            catch (Exception ex)
            {
                return "{\"ok\":false,\"error\":\"" + Esc(ex.Message) + "\"}";
            }
        }

        static string ReadPosition()
        {
            FSUIPCConnection.Process();

            // FsLatitude/FsLongitude handle the semicircle → degrees conversion
            FsLatitude lat = new FsLatitude(playerLatitude.Value);
            FsLongitude lon = new FsLongitude(playerLongitude.Value);

            double latDeg = lat.DecimalDegrees;
            double lonDeg = lon.DecimalDegrees;
            double altMeters = playerAltitude.Value;
            double altFeet = altMeters * 3.28084;
            short ground = onGround.Value;

            StringBuilder sb = new StringBuilder();
            sb.Append("{\"lat\":").Append(latDeg.ToString("F6"));
            sb.Append(",\"lon\":").Append(lonDeg.ToString("F6"));
            sb.Append(",\"alt\":").Append(altFeet.ToString("F1"));
            sb.Append(",\"ground\":").Append(ground == 1 ? "true" : "false");
            sb.Append(",\"ok\":true}");
            return sb.ToString();
        }

        // Minimal JSON string extractor
        static string JsonGet(string json, string key)
        {
            string needle = "\"" + key + "\"";
            int i = json.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            i = json.IndexOf(':', i + needle.Length);
            if (i < 0) return null;
            i++;
            while (i < json.Length && json[i] == ' ') i++;
            if (i >= json.Length) return null;
            if (json[i] == '"')
            {
                int s = i + 1;
                int e = json.IndexOf('"', s);
                return e > s ? json.Substring(s, e - s) : null;
            }
            int e2 = json.IndexOfAny(new[] { '}', ',' }, i);
            return e2 > i ? json.Substring(i, e2 - i) : json.Substring(i);
        }

        // ---------------------------------------------------------------
        // NWI Weather Write
        // ---------------------------------------------------------------
        // Writes wind layers + temp layers + pressure to FSUIPC NWI area at 0xC800
        //
        // JSON payload:
        // {
        //   "cmd": "set_nwi",
        //   "winds": [
        //     {"alt_m":1000, "speed_kt":25, "dir_deg":270, "gust_kt":0, "turb":0},
        //     ...
        //   ],
        //   "temps": [
        //     {"alt_m":0, "temp_c":15, "dewpoint_c":10},
        //     ...
        //   ],
        //   "pressure_qnh": 1013
        // }
        //
        // NWI layout at 0xC800:
        //   +0x000  uCommand  (ushort)  = 1 (NW_SET)
        //   +0x002  uFlags    (ushort)  = 0
        //   +0x004  signature (uint)    = 0x57454154
        //   +0x008  ICAO      (4 bytes)
        //   +0x00C  uDynamics (ushort)  = 0
        //   +0x00E  uSeconds  (ushort)  = 0
        //   +0x010  dLat      (double)  = 0
        //   +0x018  dLon      (double)  = 0
        //   +0x020  nElev     (int)     = 0
        //   +0x024  ulTS      (uint)    = 0
        //   +0x028  Press     (4 bytes): Pressure (ushort, mb*16), Drift (short)
        //   +0x02C  Vis       (8 bytes): UpperAlt(ushort m), LowerAlt(short m), Range(ushort 1/100sm), Spare(ushort)
        //   +0x034  nTempCtr  (int)
        //   +0x038  Temp[24]  (24 * 8 = 192 bytes): Alt(ushort m), Day(short C*256), DayNightVar(short C*256), DewPoint(short C*256)
        //   +0x0F8  nWindsCtr (int)
        //   +0x0FC  Wind[24]  (24 * 16 = 384 bytes): UpperAlt(ushort m), Speed(ushort kt), Gust(ushort kt), Dir(ushort *360/65536), Turb(uchar 0-4), Shear(uchar 0-3), Variance(ushort), SpeedFract(ushort), GapAbove(ushort)

        static string SetNwiWeather(string json)
        {
            byte[] block = new byte[4096];

            // Header
            WriteUShort(block, 0x000, 1);           // uCommand = NW_SET
            WriteUShort(block, 0x002, 0);           // uFlags
            WriteUInt(block, 0x004, 0x57454154);    // signature "WEAT"
            // ICAO at 0x008 = 4 bytes of spaces
            block[0x008] = 0x20; block[0x009] = 0x20;
            block[0x00A] = 0x20; block[0x00B] = 0x20;
            WriteUShort(block, 0x00C, 0);           // uDynamics
            WriteUShort(block, 0x00E, 0);           // uSeconds

            // Pressure (offset 0x028)
            double qnh = 1013.25;
            string qnhStr = JsonGet(json, "pressure_qnh");
            if (qnhStr != null) double.TryParse(qnhStr,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out qnh);
            WriteUShort(block, 0x028, (ushort)(qnh * 16.0));
            // Drift at 0x02A = 0

            // Parse wind layers
            string windsArr = JsonGetArray(json, "winds");
            int windCount = 0;
            if (windsArr != null && windsArr.Length > 2)
            {
                string[] windItems = JsonSplitArray(windsArr);
                windCount = windItems.Length;
                if (windCount > 24) windCount = 24;

                for (int w = 0; w < windCount; w++)
                {
                    string wi = windItems[w];
                    int altM = JsonGetInt(wi, "alt_m");
                    int speedKt = JsonGetInt(wi, "speed_kt");
                    int dirDeg = JsonGetInt(wi, "dir_deg");
                    int gustKt = JsonGetInt(wi, "gust_kt");
                    int turb = JsonGetInt(wi, "turb");

                    // Wind struct at 0xC8FC, each 16 bytes
                    int off = 0x0FC + w * 16;
                    WriteUShort(block, off + 0, (ushort)altM);           // UpperAlt
                    WriteUShort(block, off + 2, (ushort)speedKt);       // Speed
                    WriteUShort(block, off + 4, (ushort)gustKt);        // Gust
                    WriteUShort(block, off + 6, (ushort)(dirDeg * 65536 / 360)); // Direction
                    block[off + 8] = (byte)(turb & 0xFF);               // Turbulence
                    block[off + 9] = 0;                                  // Shear
                    WriteUShort(block, off + 10, 0);                    // Variance
                    WriteUShort(block, off + 12, 0);                    // SpeedFract
                    WriteUShort(block, off + 14, 0);                    // GapAbove
                }
            }
            // nWindsCtr at offset 0x0F8
            WriteInt(block, 0x0F8, windCount);

            // Parse temp layers
            string tempsArr = JsonGetArray(json, "temps");
            int tempCount = 0;
            if (tempsArr != null && tempsArr.Length > 2)
            {
                string[] tempItems = JsonSplitArray(tempsArr);
                tempCount = tempItems.Length;
                if (tempCount > 24) tempCount = 24;

                for (int t = 0; t < tempCount; t++)
                {
                    string ti = tempItems[t];
                    int altM = JsonGetInt(ti, "alt_m");
                    double tempC = JsonGetDouble(ti, "temp_c");
                    double dewC = JsonGetDouble(ti, "dewpoint_c");

                    // Temp struct at 0xC838, each 8 bytes
                    int off = 0x038 + t * 8;
                    WriteUShort(block, off + 0, (ushort)altM);          // Alt
                    WriteShort(block, off + 2, (short)(tempC * 256));   // Day
                    WriteShort(block, off + 4, 0);                      // DayNightVar
                    WriteShort(block, off + 6, (short)(dewC * 256));    // DewPoint
                }
            }
            // nTempCtr at offset 0x034
            WriteInt(block, 0x034, tempCount);

            // Write the entire 4096-byte block to FSUIPC at 0xC800
            // The official FSUIPCClient.dll uses Offset<byte[]> for raw writes
            Offset<byte[]> nwiOffset = new Offset<byte[]>(0xC800, 4096);
            nwiOffset.Value = block;
            FSUIPCConnection.Process();

            return "{\"ok\":true,\"winds\":" + windCount + ",\"temps\":" + tempCount + "}";
        }

        // ---------------------------------------------------------------
        // METAR String Write (offset 0xB000)
        // ---------------------------------------------------------------
        // Writes a SimConnect-format METAR string to FSUIPC offset 0xB000.
        // The string must be in SimConnect METAR format:
        //   "ICAO METAR 0000Z DDDSSSUUU ... QNNNN"
        // With optional winds aloft extension:
        //   "@@@ ATDS | ATDS | ..."
        // where A=alt(100s ft), T=temp(°C), D=dir(°), S=speed(kt)

        static string SetMetarWeather(string json)
        {
            string metar = JsonGet(json, "metar");
            if (metar == null || metar.Length == 0)
                return "{\"ok\":false,\"error\":\"missing metar field\"}";

            // FSUIPC offset 0xB000 is 4096 bytes for METAR strings
            // Write as null-terminated byte array
            byte[] metarBytes = Encoding.ASCII.GetBytes(metar);
            if (metarBytes.Length >= 4095)
                metarBytes = new byte[4094]; // truncate if too long

            // Create the byte array with null terminator
            byte[] block = new byte[4096];
            Array.Copy(metarBytes, block, metarBytes.Length);
            block[metarBytes.Length] = 0; // null terminator

            Offset<byte[]> metarOffset = new Offset<byte[]>(0xB000, 4096);
            metarOffset.Value = block;
            FSUIPCConnection.Process();

            return "{\"ok\":true,\"len\":" + metarBytes.Length + "}";
        }

        // ---- Binary write helpers ----

        static void WriteUShort(byte[] buf, int off, ushort val)
        {
            buf[off]     = (byte)(val & 0xFF);
            buf[off + 1] = (byte)((val >> 8) & 0xFF);
        }

        static void WriteShort(byte[] buf, int off, short val)
        {
            buf[off]     = (byte)(val & 0xFF);
            buf[off + 1] = (byte)((val >> 8) & 0xFF);
        }

        static void WriteInt(byte[] buf, int off, int val)
        {
            buf[off]     = (byte)(val & 0xFF);
            buf[off + 1] = (byte)((val >> 8) & 0xFF);
            buf[off + 2] = (byte)((val >> 16) & 0xFF);
            buf[off + 3] = (byte)((val >> 24) & 0xFF);
        }

        static void WriteUInt(byte[] buf, int off, uint val)
        {
            buf[off]     = (byte)(val & 0xFF);
            buf[off + 1] = (byte)((val >> 8) & 0xFF);
            buf[off + 2] = (byte)((val >> 16) & 0xFF);
            buf[off + 3] = (byte)((val >> 24) & 0xFF);
        }

        // ---- JSON array helpers (minimal, no dependencies) ----

        static string JsonGetArray(string json, string key)
        {
            string needle = "\"" + key + "\"";
            int i = json.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            i = json.IndexOf('[', i + needle.Length);
            if (i < 0) return null;
            int depth = 0;
            int start = i;
            for (int j = i; j < json.Length; j++)
            {
                if (json[j] == '[') depth++;
                else if (json[j] == ']') { depth--; if (depth == 0) return json.Substring(start, j - start + 1); }
            }
            return null;
        }

        static string[] JsonSplitArray(string arr)
        {
            // arr starts with '[' ends with ']'
            string inner = arr.Substring(1, arr.Length - 2).Trim();
            if (inner.Length == 0) return new string[0];

            var items = new System.Collections.Generic.List<string>();
            int depth = 0;
            int start = 0;
            for (int i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '{') { if (depth == 0) start = i; depth++; }
                else if (inner[i] == '}') { depth--; if (depth == 0) items.Add(inner.Substring(start, i - start + 1)); }
                else if (inner[i] == '[') depth++;
                else if (inner[i] == ']') depth--;
            }
            return items.ToArray();
        }

        static int JsonGetInt(string obj, string key)
        {
            string val = JsonGet(obj, key);
            if (val == null) return 0;
            int result = 0;
            int.TryParse(val, out result);
            return result;
        }

        static double JsonGetDouble(string obj, string key)
        {
            string val = JsonGet(obj, key);
            if (val == null) return 0;
            double result = 0;
            double.TryParse(val, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out result);
            return result;
        }

        static string Esc(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
        }
    }
}
