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

    public class MainForm : Form
    {
        // ---- FSUIPC offsets ----
        Offset<long> oLat = new Offset<long>(0x0560);
        Offset<long> oLon = new Offset<long>(0x0568);
        Offset<double> oAlt = new Offset<double>(0x0570);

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

            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }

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

            // 4. Build + inject
            string simMetar = BuildSimMetar(metar, icao, layers);
            Log("[inject] " + simMetar);
            WriteMetar(simMetar);
            Log("[inject] Written to offset B000 (" + Encoding.ASCII.GetByteCount(simMetar) + " bytes)");

            lastMetar = metar ?? "(none)";
            SetLabel(lblLast, "Last weather: " + DateTime.Now.ToString("HH:mm") +
                "   QNH: " + ExtractQnh(metar).ToString("F1", CultureInfo.InvariantCulture) + " hPa");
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
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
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
            try
            {
                string url = "https://metarcentral.com/api/weather/" + icao;
                string json = HttpGet(url, "Mozilla/5.0");
                return JsonGetString(json, "raw");
            }
            catch (Exception ex) { Log("[wx] METAR fetch failed: " + ex.Message); }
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

                foreach (int lev in PRESSURE_LEVELS)
                {
                    double? sp = JsonArr0(json, "wind_speed_" + lev + "hPa");
                    double? di = JsonArr0(json, "wind_direction_" + lev + "hPa");
                    double? te = JsonArr0(json, "temperature_" + lev + "hPa");
                    double? gh = JsonArr0(json, "geopotential_height_" + lev + "hPa");
                    if (!sp.HasValue || !di.HasValue || !te.HasValue || !gh.HasValue) continue;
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
            else if (icao != null && icao.Length >= 4)
            {
                station = icao;
            }

            StringBuilder sb = new StringBuilder();
            sb.Append(station).Append(" METAR 0000Z ").Append(body.Trim());
            sb.Length = sb.Length; // trim handled below
            string head = sb.ToString().TrimEnd();

            // Winds aloft extension
            if (layers != null && layers.Count > 0)
            {
                StringBuilder w = new StringBuilder();
                foreach (WindLayer lw in layers)
                {
                    int a = (int)Math.Round(lw.AltM * 3.28084 / 100.0);
                    if (a < -1500) a = -1500;
                    if (a > 100000) a = 100000;
                    int t = (int)Math.Round(lw.TempC);
                    if (t < -250) t = -250;
                    if (t > 100) t = 100;
                    int d = lw.DirDeg % 360;
                    int s = lw.SpeedKt;
                    if (s < 0) s = 0;
                    if (s > 400) s = 400;
                    if (w.Length > 0) w.Append(" | ");
                    w.Append(a).Append(' ').Append(t).Append(' ').Append(d).Append(' ').Append(s);
                }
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

        double ExtractQnh(string metar)
        {
            if (string.IsNullOrEmpty(metar)) return 1013.25;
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
            return 1013.25;
        }

        // ================================================================
        // FSUIPC write (offset 0xB000)
        // ================================================================

        void WriteMetar(string metar)
        {
            byte[] str = Encoding.ASCII.GetBytes(metar);
            int n = str.Length;
            if (n > 4094) n = 4094;
            byte[] block = new byte[4096];
            Array.Copy(str, block, n);
            block[n] = 0;

            Offset<byte[]> off = new Offset<byte[]>(0xB000, 4096);
            off.Value = block;
            FSUIPCConnection.Process();
        }

        // ================================================================
        // Minimal JSON helpers (C# 5, no dependencies)
        // ================================================================

        static string JsonGetString(string json, string key)
        {
            string needle = "\"" + key + "\"";
            int i = json.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            i = json.IndexOf(':', i + needle.Length);
            if (i < 0) return null;
            i++;
            while (i < json.Length && json[i] == ' ') i++;
            if (i >= json.Length || json[i] != '"') return null;
            int s = i + 1;
            int e = json.IndexOf('"', s);
            return e > s ? json.Substring(s, e - s) : null;
        }

        // First element of the numeric array assigned to key
        static double? JsonArr0(string json, string key)
        {
            string needle = "\"" + key + "\"";
            int i = json.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            i = json.IndexOf('[', i + needle.Length);
            if (i < 0) return null;
            i++;
            while (i < json.Length && (json[i] == ' ' || json[i] == '\n' || json[i] == '\r')) i++;
            int j = i;
            const string numChars = "-+.eE0123456789";
            while (j < json.Length && numChars.IndexOf(json[j]) >= 0) j++;
            if (j == i) return null;
            double d;
            if (double.TryParse(json.Substring(i, j - i), NumberStyles.Float,
                CultureInfo.InvariantCulture, out d)) return d;
            return null;
        }
    }
}
