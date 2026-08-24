using System;
using System.Net;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Collections.Generic;
using FSUIPC;

namespace FSXWeather
{
    public partial class MainForm : Form
    {
        static MainForm()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
            {
                if (e.Name.StartsWith("FSUIPCClient", StringComparison.OrdinalIgnoreCase))
                {
                    using (var s = System.Reflection.Assembly.GetExecutingAssembly()
                        .GetManifestResourceStream("FSUIPCClient.dll"))
                    {
                        if (s != null)
                        {
                            byte[] data = new byte[s.Length];
                            s.Read(data, 0, (int)s.Length);
                            return System.Reflection.Assembly.Load(data);
                        }
                    }
                }
                return null;
            };
        }

        // ---- FSUIPC offsets ----
        Offset<long> playerLatitude = new Offset<long>(0x0560);
        Offset<long> playerLongitude = new Offset<long>(0x0568);
        Offset<double> playerAltitude = new Offset<double>(0x0570);
        Offset<short> onGround = new Offset<short>(0x0366);

        private System.Windows.Forms.Timer pollTimer;
        private TextBox logBox;
        private Button btnConnect;
        private Button btnStart;
        private Button btnStop;
        private Label statusLabel;
        private ComboBox intervalBox;
        private bool running = false;
        private bool connected = false;
        private DateTime lastFetch = DateTime.MinValue;
        private int intervalSec = 900;

        public MainForm()
        {
            InitializeComponent();
            this.Text = "FSX Live Weather";
            this.Width = 720;
            this.Height = 480;
            this.FormClosing += MainForm_FormClosing;
        }

        private void InitializeComponent()
        {
            this.logBox = new TextBox();
            this.logBox.Multiline = true;
            this.logBox.ScrollBars = ScrollBars.Vertical;
            this.logBox.Dock = DockStyle.Fill;
            this.logBox.ReadOnly = true;
            this.logBox.Font = new System.Drawing.Font("Consolas", 9F);

            var top = new Panel();
            top.Height = 40;
            top.Dock = DockStyle.Top;

            btnConnect = new Button(); btnConnect.Text = "Connect"; btnConnect.Width = 90; btnConnect.Left = 8; btnConnect.Top = 8;
            btnConnect.Click += (s, e) => DoConnect();

            btnStart = new Button(); btnStart.Text = "Start"; btnStart.Width = 90; btnStart.Left = 104; btnStart.Top = 8; btnStart.Enabled = false;
            btnStart.Click += (s, e) => DoStart();

            btnStop = new Button(); btnStop.Text = "Stop"; btnStop.Width = 90; btnStop.Left = 200; btnStop.Top = 8; btnStop.Enabled = false;
            btnStop.Click += (s, e) => DoStop();

            statusLabel = new Label(); statusLabel.Left = 300; statusLabel.Top = 12; statusLabel.Width = 200; statusLabel.Text = "Not connected";

            var lblInt = new Label(); lblInt.Left = 500; lblInt.Top = 12; lblInt.Width = 60; lblInt.Text = "Interval";
            intervalBox = new ComboBox(); intervalBox.Left = 560; intervalBox.Top = 8; intervalBox.Width = 140; intervalBox.DropDownStyle = ComboBoxStyle.DropDownList;
            intervalBox.Items.Add("1 min"); intervalBox.Items.Add("5 min"); intervalBox.Items.Add("15 min"); intervalBox.Items.Add("30 min");
            intervalBox.SelectedIndex = 2;
            intervalBox.SelectedIndexChanged += (s, e) =>
            {
                int[] vals = { 60, 300, 900, 1800 };
                intervalSec = vals[intervalBox.SelectedIndex];
            };

            top.Controls.Add(btnConnect); top.Controls.Add(btnStart); top.Controls.Add(btnStop);
            top.Controls.Add(statusLabel); top.Controls.Add(lblInt); top.Controls.Add(intervalBox);

            this.Controls.Add(logBox);
            this.Controls.Add(top);

            pollTimer = new System.Windows.Forms.Timer();
            pollTimer.Interval = 5000;
            pollTimer.Tick += PollTimer_Tick;
        }

        private void Log(string s)
        {
            if (logBox.InvokeRequired)
            {
                logBox.Invoke((MethodInvoker)(() => Log(s)));
                return;
            }
            logBox.AppendText(s + Environment.NewLine);
        }

        private void DoConnect()
        {
            try
            {
                FSUIPCConnection.Open();
                connected = true;
                statusLabel.Text = "Connected to FSUIPC";
                btnStart.Enabled = true;
                btnConnect.Enabled = false;
                Log("[OK] Connected to FSUIPC");
            }
            catch (Exception ex)
            {
                Log("[!!] " + ex.Message);
            }
        }

        private void DoStart()
        {
            if (!connected) { Log("Connect first."); return; }
            running = true;
            btnStop.Enabled = true;
            btnStart.Enabled = false;
            statusLabel.Text = "Running";
            Log("=== Started. Fetching every " + (intervalSec / 60) + " min ===");
            lastFetch = DateTime.MinValue; // force immediate fetch
            pollTimer.Start();
            // immediate tick
            PollTimer_Tick(null, null);
        }

        private void DoStop()
        {
            running = false;
            pollTimer.Stop();
            btnStop.Enabled = false;
            btnStart.Enabled = true;
            statusLabel.Text = "Stopped";
            Log("=== Stopped ===");
        }

        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            try { FSUIPCConnection.Close(); } catch { }
        }

        private void PollTimer_Tick(object sender, EventArgs e)
        {
            if (!running || !connected) return;
            try
            {
                FSUIPCConnection.Process();
                FsLatitude lat = new FsLatitude(playerLatitude.Value);
                FsLongitude lon = new FsLongitude(playerLongitude.Value);
                double altFt = playerAltitude.Value * 3.28084;
                string latS = lat.DecimalDegrees.ToString("F4");
                string lonS = lon.DecimalDegrees.ToString("F4");
                Log(string.Format("[{0}] Pos: {1} N, {2} E  | Alt: {3:F0} ft",
                    DateTime.Now.ToString("HH:mm:ss"), latS, lonS, altFt));

                if ((DateTime.Now - lastFetch).TotalSeconds >= intervalSec || lastFetch == DateTime.MinValue)
                {
                    lastFetch = DateTime.Now;
                    FetchAndInject(lat.DecimalDegrees, lon.DecimalDegrees);
                }
            }
            catch (Exception ex)
            {
                Log("[err] " + ex.Message);
            }
        }

        // ---------------------------------------------------------------
        // Weather fetch + inject
        // ---------------------------------------------------------------
        private void FetchAndInject(double lat, double lon)
        {
            Log("Fetching weather for " + lat.ToString("F4") + ", " + lon.ToString("F4"));

            // 1. Nearest station via IATAGeo
            string icao = IataGeoNearest(lat, lon);
            string metar = null;
            if (!string.IsNullOrEmpty(icao))
            {
                metar = FetchMetar(icao);
                if (!string.IsNullOrEmpty(metar))
                    Log("  METAR [" + icao + "]: " + metar);
                else
                    Log("  No METAR for " + icao);
            }

            // 2. Winds aloft via Open-Meteo GFS
            List<WindLayer> winds = FetchWindsAloft(lat, lon);
            if (winds.Count > 0)
            {
                foreach (var w in winds)
                {
                    if (w.Hpa == 300 || w.Hpa == 250 || w.Hpa == 200)
                    {
                        int fl = (int)(w.AltM * 3.28084 / 100);
                        Log(string.Format("  {0}hPa ~FL{1}: {2}kt @{3}°  {4}°C", w.Hpa, fl, w.SpeedKt, w.DirDeg, w.TempC));
                    }
                }
            }

            // 3. Build SimConnect METAR and inject
            string simMetar = BuildSimMetar(metar, winds);
            if (string.IsNullOrEmpty(simMetar))
            {
                Log("  Nothing to inject.");
                return;
            }
            Log("  SimMETAR: " + simMetar.Substring(0, Math.Min(simMetar.Length, 140)) + "...");
            InjectMetar(simMetar);
        }

        private void InjectMetar(string metar)
        {
            try
            {
                byte[] mb = Encoding.ASCII.GetBytes(metar);
                if (mb.Length >= 4095) mb = new byte[4094]; // safety
                byte[] block = new byte[4096];
                Array.Copy(mb, block, mb.Length);
                block[mb.Length] = 0;
                Offset<byte[]> metarOffset = new Offset<byte[]>(0xB000, 4096);
                metarOffset.Value = block;
                FSUIPCConnection.Process();
                Log("  [inject] METAR write OK (" + mb.Length + " bytes)");
            }
            catch (Exception ex)
            {
                Log("  [inject] FAILED: " + ex.Message);
            }
        }

        // ---- SimConnect METAR builder (ported from Python) ----
        private string BuildSimMetar(string metar, List<WindLayer> winds)
        {
            string icao = null;
            string body = metar;
            if (!string.IsNullOrEmpty(metar))
            {
                string[] parts = metar.Split(' ');
                for (int i = 0; i < parts.Length; i++)
                {
                    string tok = parts[i];
                    if (tok == "METAR" || tok == "SPECI" || tok == "COR" || tok == "AUTO") continue;
                    if (tok.Length == 4 && IsAlpha(tok))
                    {
                        icao = tok;
                        body = string.Join(" ", parts, i + 1, parts.Length - (i + 1));
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(icao)) icao = "GLOB";

            // strip RMK / NOSIG
            foreach (string kw in new string[] { "RMK", "NOSIG" })
            {
                int idx = (" " + body).IndexOf(" " + kw);
                if (idx >= 0) body = body.Substring(0, idx).Trim();
            }
            // strip &A extension
            if (body.Contains("&A")) body = body.Split(new string[] { "&A" }, StringSplitOptions.None)[0].Trim();
            // strip original time group
            string[] bp = body.Split(' ');
            if (bp.Length > 0 && (System.Text.RegularExpressions.Regex.IsMatch(bp[0], @"^\d{4}Z?$")
                || System.Text.RegularExpressions.Regex.IsMatch(bp[0], @"^\d{6}Z?$")))
                body = string.Join(" ", bp, 1, bp.Length - 1);

            string sim = icao + " METAR 0000Z " + body;

            if (winds != null && winds.Count > 0)
            {
                var segs = new List<string>();
                foreach (var w in winds)
                {
                    int a = w.AltM * 328 / 100; // m -> 100s of ft  (m*3.28084/100 ~ m*0.0328; use *328/100)
                    a = Math.Max(-1500, Math.Min(100000, a));
                    int t = (int)Math.Round(w.TempC);
                    int d = ((int)w.DirDeg) % 360;
                    int s = Math.Max(0, Math.Min(400, (int)w.SpeedKt));
                    segs.Add(string.Format("{0} {1} {2} {3}", a, t, d, s));
                }
                sim += " @@@ " + string.Join(" | ", segs.ToArray());
            }
            return sim.Trim();
        }

        private static bool IsAlpha(string s)
        {
            foreach (char c in s) if (!char.IsLetter(c)) return false;
            return true;
        }

        // ---------------------------------------------------------------
        // HTTP helpers
        // ---------------------------------------------------------------
        private string HttpGet(string url)
        {
            var wc = new WebClient();
            wc.Headers.Add("User-Agent", "FSXLiveWeather/1.0");
            wc.Encoding = Encoding.UTF8;
            return wc.DownloadString(url);
        }

        private string IataGeoNearest(double lat, double lon)
        {
            try
            {
                string url = string.Format("https://www.iatageo.com/v2/airports/nearest?lat={0}&lng={1}", lat, lon);
                string json = HttpGet(url);
                // JSON: {"success":true,"data":{"icaoCode":"KNUW",...}}
                string code = JsonGet(json, "icaoCode");
                if (!string.IsNullOrEmpty(code))
                    Log("  [station] Nearest: " + code);
                return code;
            }
            catch (Exception ex)
            {
                Log("  [station] IATAGeo failed: " + ex.Message);
                return null;
            }
        }

        private string FetchMetar(string icao)
        {
            try
            {
                string url = "https://metarcentral.com/api/weather/" + icao;
                string json = HttpGet(url);
                // {"metar":{"raw":"..."}}
                int i = json.IndexOf("\"raw\"");
                if (i < 0) return null;
                return JsonGet(json, "raw");
            }
            catch (Exception ex)
            {
                Log("  [metar] fetch failed: " + ex.Message);
                return null;
            }
        }

        private List<WindLayer> FetchWindsAloft(double lat, double lon)
        {
            var levels = new int[] { 850, 700, 500, 400, 300, 250, 200, 150, 100 };
            var vars = new List<string>();
            foreach (int l in levels) vars.Add("wind_speed_" + l + "hPa");
            foreach (int l in levels) vars.Add("wind_direction_" + l + "hPa");
            foreach (int l in levels) vars.Add("temperature_" + l + "hPa");
            foreach (int l in levels) vars.Add("geopotential_height_" + l + "hPa");
            string url = "https://api.open-meteo.com/v1/gfs?latitude=" + lat.ToString("F4")
                + "&longitude=" + lon.ToString("F4")
                + "&hourly=" + string.Join(",", vars.ToArray())
                + "&wind_speed_unit=kn&forecast_days=1";
            try
            {
                string json = HttpGet(url);
                var list = new List<WindLayer>();
                for (int i = 0; i < levels.Length; i++)
                {
                    double? sp = JsonGetDoubleArr(json, "wind_speed_" + levels[i] + "hPa", 0);
                    double? dr = JsonGetDoubleArr(json, "wind_direction_" + levels[i] + "hPa", 0);
                    double? tp = JsonGetDoubleArr(json, "temperature_" + levels[i] + "hPa", 0);
                    double? al = JsonGetDoubleArr(json, "geopotential_height_" + levels[i] + "hPa", 0);
                    if (sp == null || dr == null || tp == null || al == null) continue;
                    list.Add(new WindLayer
                    {
                        Hpa = levels[i],
                        AltM = (int)Math.Round((double)al),
                        SpeedKt = (int)Math.Round((double)sp),
                        DirDeg = (int)Math.Round((double)dr),
                        TempC = (double)tp
                    });
                }
                Log("  [gfs] Fetched " + list.Count + " pressure levels");
                return list;
            }
            catch (Exception ex)
            {
                Log("  [gfs] failed: " + ex.Message);
                return new List<WindLayer>();
            }
        }

        // ---- Minimal JSON helpers (no deps) ----
        private string JsonGet(string json, string key)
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
            int e2 = json.IndexOfAny(new char[] { '}', ',' }, i);
            return e2 > i ? json.Substring(i, e2 - i) : json.Substring(i);
        }

        private double? JsonGetDoubleArr(string json, string key, int idx)
        {
            string needle = "\"" + key + "\"";
            int i = json.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            i = json.IndexOf('[', i + needle.Length);
            if (i < 0) return null;
            // find idx-th comma-separated value
            int depth = 0; int start = i + 1; int count = 0;
            for (int j = i + 1; j < json.Length; j++)
            {
                char c = json[j];
                if (c == '[') depth++;
                else if (c == ']')
                {
                    if (depth == 0) break; depth--;
                }
                else if (c == ',' && depth == 0)
                {
                    if (count == idx)
                    {
                        string v = json.Substring(start, j - start).Trim();
                        return ParseDouble(v);
                    }
                    count++; start = j + 1;
                }
            }
            if (count == idx)
            {
                string v = json.Substring(start, json.IndexOf(']', start) - start).Trim();
                return ParseDouble(v);
            }
            return null;
        }

        private double? ParseDouble(string s)
        {
            if (s == "null" || s == "") return null;
            double d;
            if (double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d))
                return d;
            return null;
        }

        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    public class WindLayer
    {
        public int Hpa;
        public int AltM;
        public int SpeedKt;
        public int DirDeg;
        public double TempC;
    }
}
