using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using FSUIPC;

namespace FSXLiveWeather
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            // TLS 1.2 is required by iatageo/aviationweather.gov/open-meteo
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)(48 | 192 | 768 | 3072); } catch { }
            // Register resolver BEFORE any FSUIPC type is JITed.
            AppDomain.CurrentDomain.AssemblyResolve += ResolveFsuipc;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            RunMain();
        }

        static void RunMain()
        {
            Application.Run(new MainForm());
        }

        // FSUIPCClient.dll is embedded as a resource -> single exe
        static Assembly ResolveFsuipc(object sender, ResolveEventArgs args)
        {
            if (!args.Name.StartsWith("FSUIPCClient")) return null;
            using (Stream s = Assembly.GetExecutingAssembly()
                       .GetManifestResourceStream("FSUIPCClient.dll"))
            {
                if (s == null) return null;
                using (MemoryStream ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    return Assembly.Load(ms.ToArray());
                }
            }
        }
    }

    // NOAA Aviation Weather Center returns plain-text METARs, not JSON.
    internal static class NoaaMetar
    {
        internal static string NormalizeIcao(string icao)
        {
            if (String.IsNullOrEmpty(icao)) return null;
            string code = icao.Trim().ToUpperInvariant();
            if (code.Length != 4) return null;
            foreach (char c in code)
                if (c < 'A' || c > 'Z') return null;
            return code;
        }

        internal static string ParseRaw(string raw, string icao)
        {
            if (String.IsNullOrEmpty(raw)) return null;
            using (StringReader reader = new StringReader(raw))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string[] tokens = line.Trim().Split(
                        new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    int i = 0;
                    while (i < tokens.Length &&
                        (tokens[i] == "METAR" || tokens[i] == "SPECI" || tokens[i] == "COR"))
                        i++;

                    // Expect the requested station, a DDHHMMZ timestamp, and weather.
                    // Do not hand an HTML/error body or another station to the simulator.
                    if (tokens.Length <= i + 2 || tokens[i] != icao) continue;
                    string time = tokens[i + 1];
                    if (time.Length != 7 || time[6] != 'Z') continue;
                    bool valid = true;
                    for (int n = 0; n < 6; n++)
                        if (time[n] < '0' || time[n] > '9') valid = false;
                    if (valid && tokens[i + 2] != "NIL") return String.Join(" ", tokens);
                }
            }
            return null;
        }
    }

    // FSUIPC4 documents B000-B7FF as the write area; B800-BFFF is readback.
    internal static class MetarWriteBuffer
    {
        internal const int Address = 0xB000;
        internal const int Size = 0x800;
        internal const int MaxMetarLength = 2000;
        internal const string Group = "METAR_WRITE";

        internal static byte[] Encode(string metar)
        {
            if (String.IsNullOrEmpty(metar) || metar.Trim().Length == 0 ||
                metar.Length > MaxMetarLength)
                throw new ArgumentException("METAR is empty or exceeds 2000 characters.");
            foreach (char c in metar)
                if (c < 0x20 || c > 0x7E)
                    throw new ArgumentException("METAR must contain printable ASCII only.");

            byte[] block = new byte[Size];
            byte[] bytes = Encoding.ASCII.GetBytes(metar);
            Array.Copy(bytes, block, bytes.Length);
            // The zero-initialized buffer terminates the string and clears stale bytes.
            return block;
        }
    }

    public class MainForm : Form
    {
        // ---- FSUIPC offsets ----
        Offset<long> oLat = new Offset<long>(0x0560);
        Offset<long> oLon = new Offset<long>(0x0568);
        Offset<double> oAlt = new Offset<double>(0x6020); // GPS altitude in metres (FSUIPC offset 0x6020) - easier than FsAltitude at 0x0570
        // Explicit writes only; the regular position/ambient Process() must not touch B000.
        Offset<byte[]> oMetar = new Offset<byte[]>(MetarWriteBuffer.Group,
            MetarWriteBuffer.Address, MetarWriteBuffer.Size, true);
        Offset<ushort> oWeatherReady = new Offset<ushort>(0x04D6); // FADE when weather interface initialized
        Offset<short> oAmbientWindSpd = new Offset<short>(0x0E90); // ambient wind at aircraft, knots
        Offset<short> oAmbientWindDir = new Offset<short>(0x0E92); // *360/65536
        Offset<short> oKollsmanMb = new Offset<short>(0x0330); // altimeter setting mb*16
        Offset<double> oSeaLevelPressure = new Offset<double>(0x34A0); // sea level pressure (QNH) double hPa

        // ---- UI ----
        Label lblConn;
        Label lblPos;
        Label lblStation;
        Label lblLast;
        CheckBox chkAuto;
        Button btnUpdate;
        Button btnClear;
        TextBox txtLog;

        // ---- state ----
        volatile bool running = true;
        volatile bool autoFetch = true;
        volatile bool forceFetch = false;
        DateTime lastFetchUtc = DateTime.MinValue;
        Thread worker;

        const int FETCH_INTERVAL_SEC = 900;   // 15 minutes
        const int POLL_MS = 2000;             // position poll

        string lastIcao = "-";
        string lastMetar = "";

        public MainForm()
        {
            Text = "FSX Live Weather";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new System.Drawing.Size(660, 420);
            Font = new System.Drawing.Font("Segoe UI", 9F);

            lblConn = MakeLabel(16, 14, 620, 20, "FSUIPC: connecting...");
            lblConn.Font = new System.Drawing.Font("Segoe UI", 9.75F, System.Drawing.FontStyle.Bold);
            lblPos = MakeLabel(16, 40, 620, 18, "Position: -");
            lblStation = MakeLabel(16, 62, 620, 18, "Station: -");
            lblLast = MakeLabel(16, 84, 620, 18, "Last weather: never");

            chkAuto = new CheckBox();
            chkAuto.Text = "Fetch automatically every 15 min";
            chkAuto.Checked = true;
            chkAuto.Location = new System.Drawing.Point(16, 112);
            chkAuto.Size = new System.Drawing.Size(260, 22);
            chkAuto.CheckedChanged += delegate { autoFetch = chkAuto.Checked; };
            Controls.Add(chkAuto);

            btnUpdate = new Button();
            btnUpdate.Text = "Update Now";
            btnUpdate.Location = new System.Drawing.Point(300, 110);
            btnUpdate.Size = new System.Drawing.Size(110, 26);
            btnUpdate.Click += delegate { forceFetch = true; };
            Controls.Add(btnUpdate);

            btnClear = new Button();
            btnClear.Text = "Clear Log";
            btnClear.Location = new System.Drawing.Point(420, 110);
            btnClear.Size = new System.Drawing.Size(90, 26);
            btnClear.Click += delegate { txtLog.Text = ""; };
            Controls.Add(btnClear);

            txtLog = new TextBox();
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.WordWrap = false;
            txtLog.Font = new System.Drawing.Font("Consolas", 8.5F);
            txtLog.Location = new System.Drawing.Point(16, 144);
            txtLog.Size = new System.Drawing.Size(628, 260);
            txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            Controls.Add(txtLog);

            Controls.Add(lblConn); Controls.Add(lblPos);
            Controls.Add(lblStation); Controls.Add(lblLast);

            // TLS 1.2 is required by iatageo/aviationweather.gov/open-meteo on .NET 4.0
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)(48 | 192 | 768 | 3072); } catch { }

            worker = new Thread(WorkerLoop);
            worker.IsBackground = true;
            worker.Start();

            FormClosed += delegate { running = false; };
        }

        Label MakeLabel(int x, int y, int w, int h, string text)
        {
            Label l = new Label();
            l.Location = new System.Drawing.Point(x, y);
            l.Size = new System.Drawing.Size(w, h);
            l.Text = text;
            return l;
        }

        delegate void StrDelegate(string s);

        void Log(string s)
        {
            if (!IsHandleCreated) return;
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    txtLog.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + s + "\r\n");
                });
            }
            catch { }
        }

        void SetLabel(Label lbl, string s)
        {
            if (!IsHandleCreated) return;
            try { BeginInvoke((MethodInvoker)delegate { lbl.Text = s; }); } catch { }
        }

        // ================================================================
        // Worker: FSUIPC connection + polling + weather fetch/inject
        // ================================================================

        void WorkerLoop()
        {
            bool connected = false;
            while (running)
            {
                try
                {
                    if (!connected)
                    {
                        SetLabel(lblConn, "FSUIPC: connecting...");
                        FSUIPCConnection.Open();
                        connected = true;
                        SetLabel(lblConn, "FSUIPC: CONNECTED");
                        Log("[OK] Connected to FSUIPC4 / FSX");
                    }

                    FSUIPCConnection.Process();

                    FsLatitude lat = new FsLatitude(oLat.Value);
                    FsLongitude lon = new FsLongitude(oLon.Value);
                    double altFt = oAlt.Value * 3.28084;
                    double latD = lat.DecimalDegrees;
                    double lonD = lon.DecimalDegrees;

                    SetLabel(lblPos, String.Format("Position: {0:F4}, {1:F4}   Alt: {2:F0} ft",
                        latD, lonD, altFt));

                    bool due = autoFetch &&
                        (DateTime.UtcNow - lastFetchUtc).TotalSeconds >= FETCH_INTERVAL_SEC;

                    if (forceFetch || due)
                    {
                        forceFetch = false;
                        DoWeather(latD, lonD);
                        lastFetchUtc = DateTime.UtcNow;
                    }
                }
                catch (Exception ex)
                {
                    if (connected)
                    {
                        connected = false;
                        Log("[!!] FSUIPC lost: " + ex.Message);
                    }
                    try { FSUIPCConnection.Close(); } catch { }
                    SetLabel(lblConn, "FSUIPC: not connected (retrying)");
                    Thread.Sleep(5000);
                    continue;
                }
                Thread.Sleep(POLL_MS);
            }
        }

        void DoWeather(double lat, double lon)
        {
            Log(String.Format("[wx] Fetching weather for {0:F3}, {1:F3} ...", lat, lon));

            // 1. Nearest station
            string icao = LookupIcao(lat, lon);
            lastIcao = icao ?? "-";
            SetLabel(lblStation, "Station: " + lastIcao + (icao != null ? "" : "  (lookup failed)"));

            // 2. METAR
            string metar = null;
            if (icao != null)
            {
                metar = FetchMetar(icao);
                if (metar != null) Log("[wx] METAR [" + icao + "]: " + metar);
                else Log("[wx] No METAR available for " + icao);
            }

            // 3. Winds aloft
            var layers = FetchWindsAloft(lat, lon);
            Log("[wx] GFS pressure levels fetched: " + layers.Count);
            foreach (WindLayer w in layers)
            {
                if (w.Hpa == 300 || w.Hpa == 250 || w.Hpa == 200)
                {
                    int fl = (int)Math.Round(w.AltM * 3.28084 / 100.0);
                    Log(String.Format("[wx]   {0}hPa ~FL{1}: {2}kt @ {3} deg  {4}C",
                        w.Hpa, fl, w.SpeedKt, w.DirDeg, w.TempC));
                }
            }

            // 4. Build + inject. Never send an empty header when both providers failed.
            if (String.IsNullOrEmpty(metar) && layers.Count == 0)
            {
                Log("[warn] No surface report or winds aloft; leaving simulator weather unchanged.");
                return;
            }
            string simMetar = BuildSimMetar(metar, icao, layers);
            if (String.IsNullOrEmpty(metar))
                Log("[warn] No surface METAR; sending available winds aloft only.");
            else if (layers.Count == 0)
                Log("[warn] No winds aloft; sending surface METAR only.");
            string station = simMetar.Substring(0, simMetar.IndexOf(' '));
            string globMetar = "GLOB" + simMetar.Substring(simMetar.IndexOf(' '));
            byte[] stationBlock;
            byte[] globBlock = null;
            try
            {
                stationBlock = MetarWriteBuffer.Encode(simMetar);
                if (station != "GLOB") globBlock = MetarWriteBuffer.Encode(globMetar);
            }
            catch (ArgumentException ex)
            {
                Log("[inject] Invalid payload, not sent: " + ex.Message);
                return;
            }

            // Compare actual simulator values before and after the IPC transaction.
            // 0x0330 is the cockpit barometer, not ambient pressure. Never write it
            // to disguise rejected weather or override the pilot's altimeter.
            double? expectedQnh = ExtractQnh(metar);
            FSUIPCConnection.Process();
            LogObservedWeather("before");
            Log("[inject] " + simMetar);
            WriteMetar(stationBlock);
            Log("[inject] Sent " + station + " to B000-B7FF ("
                + Encoding.ASCII.GetByteCount(simMetar) + " text bytes; IPC write succeeded)");
            if (globBlock != null)
            {
                Thread.Sleep(400);
                WriteMetar(globBlock);
                Log("[inject] Sent GLOB to B000-B7FF (IPC write succeeded)");
            }

            // Keep all Process calls on the same worker. IPC success alone does not
            // prove that SimConnect applied the data, so log actual readback separately.
            Thread.Sleep(6000);
            if (!running) return;
            FSUIPCConnection.Process();
            LogObservedWeather("after");
            if (expectedQnh.HasValue)
                Log("[verify] Requested station QNH: " + expectedQnh.Value.ToString("F1", CultureInfo.InvariantCulture)
                    + " hPa; compare with the simulator SLP above (station/weather interpolation can differ).");
            Log("[verify] Confirm FSX is in User-defined weather and conditions change; IPC success is not simulator confirmation.");

            lastMetar = metar ?? "(none)";
            SetLabel(lblLast, "Last weather sent: " + DateTime.Now.ToString("HH:mm") +
                "   Source QNH: " + (expectedQnh.HasValue ?
                    expectedQnh.Value.ToString("F1", CultureInfo.InvariantCulture) + " hPa" : "unavailable"));
        }

        void LogObservedWeather(string phase)
        {
            int dirRaw = oAmbientWindDir.Value & 0xFFFF;
            Log(String.Format(CultureInfo.InvariantCulture,
                "[verify:{0}] Ambient wind {1}kt @ {2:F0} deg; SLP 0x34A0={3:F1} hPa; cockpit BARO 0x0330={4:F1} hPa; weather interface 0x04D6=0x{5:X4}",
                phase, oAmbientWindSpd.Value, dirRaw * 360.0 / 65536.0,
                oSeaLevelPressure.Value, oKollsmanMb.Value / 16.0, oWeatherReady.Value));
        }

        // ================================================================
        // HTTP fetchers
        // ================================================================

        string HttpGet(string url, string ua)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = ua;
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            {
                // AviationWeather returns HTTP 204 when no METAR is available.
                if (resp.StatusCode == HttpStatusCode.NoContent) return String.Empty;
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    return sr.ReadToEnd();
                }
            }
        }

        string LookupIcao(double lat, double lon)
        {
            try
            {
                string url = "https://www.iatageo.com/v2/airports/nearest?lat=" +
                    lat.ToString("R", CultureInfo.InvariantCulture) +
                    "&lng=" + lon.ToString("R", CultureInfo.InvariantCulture);
                string json = HttpGet(url, "Mozilla/5.0");
                string code = JsonGetString(json, "icaoCode");
                if (code != null && code.Length >= 3) return code;
            }
            catch (Exception ex) { Log("[wx] IATAGeo lookup failed: " + ex.Message); }
            return null;
        }

        string FetchMetar(string icao)
        {
            string code = NoaaMetar.NormalizeIcao(icao);
            if (code == null)
            {
                Log("[wx] Invalid ICAO for METAR lookup: " + icao);
                return null;
            }

            try
            {
                string url = "https://aviationweather.gov/api/data/metar?ids=" + code + "&format=raw";
                string raw = HttpGet(url, "FSXLiveWeather/1.1");
                string metar = NoaaMetar.ParseRaw(raw, code);
                if (metar == null && raw.Trim().Length > 0)
                    Log("[wx] NOAA response contained no valid METAR for " + code);
                return metar;
            }
            catch (Exception ex) { Log("[wx] NOAA METAR fetch failed: " + ex.Message); }
            return null;
        }

        class WindLayer
        {
            public int Hpa; public int AltM; public int SpeedKt; public int DirDeg; public double TempC;
        }

        static readonly int[] PRESSURE_LEVELS =
            { 850, 700, 500, 400, 300, 250, 200, 150, 100 };

        System.Collections.Generic.List<WindLayer> FetchWindsAloft(double lat, double lon)
        {
            var result = new System.Collections.Generic.List<WindLayer>();
            try
            {
                StringBuilder hv = new StringBuilder();
                for (int pass = 0; pass < 4; pass++)
                {
                    foreach (int lev in PRESSURE_LEVELS)
                    {
                        if (hv.Length > 0) hv.Append(',');
                        if (pass == 0) hv.Append("wind_speed_" + lev + "hPa");
                        else if (pass == 1) hv.Append("wind_direction_" + lev + "hPa");
                        else if (pass == 2) hv.Append("temperature_" + lev + "hPa");
                        else hv.Append("geopotential_height_" + lev + "hPa");
                    }
                }
                string url = "https://api.open-meteo.com/v1/gfs?latitude=" +
                    lat.ToString("R", CultureInfo.InvariantCulture) +
                    "&longitude=" + lon.ToString("R", CultureInfo.InvariantCulture) +
                    "&hourly=" + hv.ToString() +
                    "&wind_speed_unit=kn&forecast_days=1";

                string json = HttpGet(url, "FSXLiveWeather/1.0");
                int hourIdx = FindCurrentHourIndex(json);
                Log("[wx] GFS hour index: " + hourIdx);
                if (hourIdx < 0 || hourIdx > 23) hourIdx = 0;

                foreach (int lev in PRESSURE_LEVELS)
                {
                    double? sp = JsonArrAt(json, "wind_speed_" + lev + "hPa", hourIdx);
                    double? di = JsonArrAt(json, "wind_direction_" + lev + "hPa", hourIdx);
                    double? te = JsonArrAt(json, "temperature_" + lev + "hPa", hourIdx);
                    double? gh = JsonArrAt(json, "geopotential_height_" + lev + "hPa", hourIdx);
                    // fallback to index 0 if current hour has no data
                    if (!sp.HasValue) sp = JsonArrAt(json, "wind_speed_" + lev + "hPa", 0);
                    if (!di.HasValue) di = JsonArrAt(json, "wind_direction_" + lev + "hPa", 0);
                    if (!te.HasValue) te = JsonArrAt(json, "temperature_" + lev + "hPa", 0);
                    if (!gh.HasValue) gh = JsonArrAt(json, "geopotential_height_" + lev + "hPa", 0);
                    if (!sp.HasValue || !di.HasValue || !te.HasValue || !gh.HasValue)
                    {
                        Log(String.Format("[wx] GFS {0}hPa null (sp={1} di={2} te={3} gh={4})",
                            lev, sp.HasValue ? sp.Value.ToString(CultureInfo.InvariantCulture) : "null",
                            di.HasValue ? di.Value.ToString(CultureInfo.InvariantCulture) : "null",
                            te.HasValue ? te.Value.ToString(CultureInfo.InvariantCulture) : "null",
                            gh.HasValue ? gh.Value.ToString(CultureInfo.InvariantCulture) : "null"));
                        continue;
                    }
                    WindLayer wl = new WindLayer();
                    wl.Hpa = lev;
                    wl.AltM = (int)Math.Round(gh.Value);
                    wl.SpeedKt = (int)Math.Round(sp.Value);
                    wl.DirDeg = ((int)Math.Round(di.Value)) % 360;
                    wl.TempC = Math.Round(te.Value, 1);
                    result.Add(wl);
                }
            }
            catch (Exception ex) { Log("[wx] GFS fetch failed: " + ex.Message); }
            return result;
        }

        // ================================================================
        // SimConnect-format METAR builder
        // ================================================================

        static bool IsKeyword(string t)
        {
            return t == "METAR" || t == "SPECI" || t == "COR" || t == "AUTO";
        }

        static bool IsTimeToken(string t)
        {
            if (string.IsNullOrEmpty(t)) return false;
            int n = t.Length;
            if (t[n - 1] == 'Z') n--;
            if (n != 4 && n != 6) return false;
            for (int i = 0; i < n; i++)
                if (t[i] < '0' || t[i] > '9') return false;
            return true;
        }

        string BuildSimMetar(string metar, string icao, System.Collections.Generic.List<WindLayer> layers)
        {
            string station = "GLOB";
            string body = "";

            if (!string.IsNullOrEmpty(metar))
            {
                string[] parts = metar.Trim().Split(' ');
                int idx = -1;
                for (int i = 0; i < parts.Length; i++)
                {
                    if (IsKeyword(parts[i])) continue;
                    if (parts[i].Length == 4 && IsAlpha(parts[i]))
                    {
                        station = parts[i];
                        idx = i;
                        break;
                    }
                }
                // Body = tokens after ICAO
                StringBuilder b = new StringBuilder();
                int start = (idx >= 0 ? idx + 1 : 0);
                for (int i = start; i < parts.Length; i++)
                {
                    if (b.Length > 0) b.Append(' ');
                    b.Append(parts[i]);
                }
                body = b.ToString();

                // Strip remarks
                int r = body.IndexOf(" RMK ");
                if (body.StartsWith("RMK ")) body = "";
                else if (r >= 0) body = body.Substring(0, r);
                r = body.IndexOf(" NOSIG");
                if (r >= 0) body = body.Substring(0, r);

                // Strip original time group
                string[] bp = body.Split(' ');
                if (bp.Length > 0 && IsTimeToken(bp[0]))
                {
                    StringBuilder b2 = new StringBuilder();
                    for (int i = 1; i < bp.Length; i++)
                    {
                        if (b2.Length > 0) b2.Append(' ');
                        b2.Append(bp[i]);
                    }
                    body = b2.ToString();
                }

                // Remove &A extension (not allowed when setting)
                int amp = body.IndexOf("&A");
                if (amp >= 0) body = body.Substring(0, amp).Trim();
            }
            else if (NoaaMetar.NormalizeIcao(icao) != null)
            {
                station = NoaaMetar.NormalizeIcao(icao);
            }

            string ts = DateTime.UtcNow.ToString("ddHHmm", CultureInfo.InvariantCulture) + "Z";
            StringBuilder sb = new StringBuilder();
            sb.Append(station).Append(" METAR ").Append(ts).Append(" ").Append(body.Trim());
            string head = sb.ToString().TrimEnd();

            // Winds aloft extension  "@@@" format 2: A(100s ft) T(C) D(deg) S(kt)  " |" terminated, sorted low->high
            if (layers != null && layers.Count > 0)
            {
                layers.Sort((x, y) => x.AltM.CompareTo(y.AltM));
                StringBuilder w = new StringBuilder();
                foreach (WindLayer lw in layers)
                {
                    int a = (int)Math.Round(lw.AltM * 3.28084 / 100.0);
                    if (a < -1500) a = -1500;
                    if (a > 100000) a = 100000;
                    int t = (int)Math.Round(lw.TempC);
                    if (t < -250) t = -250;
                    if (t > 100) t = 100;
                    int d = ((lw.DirDeg % 360) + 360) % 360;
                    int s = lw.SpeedKt;
                    if (s < 0) s = 0;
                    if (s > 400) s = 400;
                    if (w.Length > 0) w.Append(" | ");
                    w.Append(a).Append(' ').Append(t).Append(' ').Append(d).Append(' ').Append(s);
                }
                w.Append(" |"); // trailing pipe required by SimConnect parser (per P3D SDK example)
                head = head + " @@@ " + w.ToString();
            }
            return head;
        }

        static bool IsAlpha(string s)
        {
            foreach (char c in s)
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))) return false;
            return true;
        }

        double? ExtractQnh(string metar)
        {
            if (string.IsNullOrEmpty(metar)) return null;
            string[] p = metar.Split(' ');
            foreach (string tok in p)
            {
                if (tok.StartsWith("Q") && tok.Length == 5)
                {
                    int v;
                    if (int.TryParse(tok.Substring(1), out v)) return v;
                }
                if (tok.StartsWith("A") && tok.Length == 5)
                {
                    int v;
                    if (int.TryParse(tok.Substring(1), out v))
                        return (v / 100.0) * 33.8639;
                }
            }
            return null;
        }

        // ================================================================
        // FSUIPC write (offset 0xB000)
        // ================================================================

        void WriteMetar(byte[] block)
        {
            oMetar.Value = block;
            FSUIPCConnection.Process(MetarWriteBuffer.Group);
        }

        // ================================================================
        // Minimal JSON helpers (C# 5, no dependencies)
        // ================================================================

        static string JsonGetString(string json, string key)
        {
            string needle = "\"" + key + "\"";
            int searchFrom = 0;
            while (true)
            {
                int i = json.IndexOf(needle, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (i < 0) return null;
                i = json.IndexOf(':', i + needle.Length);
                if (i < 0) return null;
                i++;
                while (i < json.Length && json[i] == ' ') i++;
                if (i < json.Length && json[i] == '"')
                {
                    int s = i + 1;
                    // find closing quote handling escapes
                    int e = s;
                    while (e < json.Length)
                    {
                        e = json.IndexOf('"', e);
                        if (e < 0) return null;
                        // check if quote is escaped
                        int bs = 0;
                        for (int k = e - 1; k >= s && json[k] == '\\'; k--) bs++;
                        if (bs % 2 == 0) break; // not escaped
                        e++;
                    }
                    string raw = e > s ? json.Substring(s, e - s) : "";
                    // JSON unescape: \/ -> /, \\ -> \, \" -> ", \n etc.
                    raw = raw.Replace("\\/", "/").Replace("\\\"", "\"").Replace("\\\\", "\\");
                    return raw;
                }
                // not a string value (e.g. number) - this key occurrence isn't the one we want
                searchFrom = i + 1;
            }
        }

        // First element of the numeric array assigned to key
        static double? JsonArr0(string json, string key)
        {
            return JsonArrAt(json, key, 0);
        }

        static double? JsonArrAt(string json, string key, int idx)
        {
            string needle = "\"" + key + "\"";
            int searchFrom = 0;
            while (true)
            {
                int i = json.IndexOf(needle, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (i < 0) return null;
                int colon = json.IndexOf(':', i + needle.Length);
                if (colon < 0) return null;
                int p = colon + 1;
                while (p < json.Length && (json[p] == ' ' || json[p] == '\n' || json[p] == '\r' || json[p] == '\t')) p++;
                if (p >= json.Length || json[p] != '[')
                {
                    // this occurrence is not an array (e.g. inside hourly_units where value is "kn") - keep searching
                    searchFrom = i + needle.Length;
                    continue;
                }
                int arrStart = p; // position of '['
                int depth = 0; int start = arrStart + 1; int count = 0;
                for (int j = arrStart + 1; j < json.Length; j++)
                {
                    char c = json[j];
                    if (c == '[') depth++;
                    else if (c == ']')
                    {
                        if (depth == 0) break;
                        depth--;
                    }
                    else if (c == ',' && depth == 0)
                    {
                        if (count == idx)
                        {
                            string v = json.Substring(start, j - start).Trim();
                            double d2;
                            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d2)) return d2;
                            return null;
                        }
                        count++; start = j + 1;
                    }
                }
                if (count == idx)
                {
                    int e = json.IndexOf(']', start);
                    if (e < 0) return null;
                    string v = json.Substring(start, e - start).Trim();
                    double d2;
                    if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d2)) return d2;
                }
                return null;
            }
        }

        static int FindCurrentHourIndex(string json)
        {
            try
            {
                int t = json.IndexOf("\"time\"", StringComparison.OrdinalIgnoreCase);
                if (t < 0) return 0;
                t = json.IndexOf('[', t);
                if (t < 0) return 0;
                int e = json.IndexOf(']', t);
                if (e < 0) return 0;
                string arr = json.Substring(t + 1, e - t - 1);
                string[] times = arr.Split(',');
                string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH", CultureInfo.InvariantCulture);
                for (int i = 0; i < times.Length; i++)
                {
                    string ti = times[i].Trim().Trim('"');
                    if (ti.StartsWith(now)) return i;
                }
                // fallback: closest to current hour
                return Math.Max(0, Math.Min(times.Length - 1, DateTime.UtcNow.Hour));
            }
            catch { return 0; }
        }
    }
}
