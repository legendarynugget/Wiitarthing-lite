using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Exceptions;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace WiitarLite
{
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            try { GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += (s, e) => AppLog.Error("UI Exception: " + e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => AppLog.Error("Fatal Exception: " + e.ExceptionObject);
            Application.Run(new MainForm());
        }
    }

    internal static class AppLog
    {
        private static readonly object LockObj = new object();
        private static readonly List<string> Lines = new List<string>(320);
        private static volatile int _version;

        public static int Version => _version;

        public static void Info(string msg) => Add("INFO", msg);
        public static void Warn(string msg) => Add("WARN", msg);
        public static void Error(string msg) => Add("ERR ", msg);

        private static void Add(string level, string msg)
        {
            string line = string.Format("[{0:HH:mm:ss.fff}] [{1}] {2}", DateTime.Now, level, msg);
            lock (LockObj)
            {
                if (Lines.Count >= 300) Lines.RemoveAt(0);
                Lines.Add(line);
                _version++;
            }
        }

        public static void Clear()
        {
            lock (LockObj)
            {
                Lines.Clear();
                _version++;
            }
        }

        public static string DumpAll()
        {
            lock (LockObj)
            {
                return string.Join(Environment.NewLine, Lines);
            }
        }
    }

    public struct GuitarState
    {
        public bool Green, Red, Yellow, Blue, Orange;
        public bool StrumUp, StrumDown, Start, Select, Home;
        public float StickX, StickY;       // -1..1
        public float Whammy;               //  0..1
        public float TiltIntensity;        //  0..1
        public bool TiltTriggered;
        public int BatteryPercent;
        public string ExtensionText;

        // Raw diagnostics
        public int RawAccY, TiltZero, RawWhammy, WhammyRest, WhammyMax;

        public bool SameInputsAs(GuitarState o)
        {
            return Green == o.Green && Red == o.Red && Yellow == o.Yellow && Blue == o.Blue && Orange == o.Orange
                && StrumUp == o.StrumUp && StrumDown == o.StrumDown && Start == o.Start && Select == o.Select && Home == o.Home
                && TiltTriggered == o.TiltTriggered
                && Math.Abs(StickX - o.StickX) < 0.01f
                && Math.Abs(StickY - o.StickY) < 0.01f
                && Math.Abs(Whammy - o.Whammy) < 0.01f;
        }
    }

    public struct TelemetrySnapshot
    {
        public int Hz;
        public double AvgGapMs;
        public double RecentPeakGapMs;
        public double AllTimeMaxGapMs;
        public int SpikeCount;
        public long TotalPackets;
    }

    public class MainForm : Form
    {
        private const int FormWidth = 476;
        private const int CollapsedHeight = 460;
        private const int ExpandedHeight = 660;
        private static readonly string SettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WiitarLite",
            "settings.ini");

        private readonly Font btnFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        private readonly Button btnPair = new Button();
        private readonly Button btnUnpair = new Button();
        private readonly Button btnBuzz = new Button();
        private readonly Button btnConnect = new Button();
        private readonly CheckBox chkAutoConnect = new CheckBox();
        private readonly CheckBox chkTray = new CheckBox();
        private readonly Label lblStatus = new Label();
        private readonly Label lblExt = new Label();
        private readonly Label lblBattery = new Label();
        private readonly Label lblStats = new Label();
        private readonly TrackBar trkTilt = new TrackBar();
        private readonly Label lblTiltVal = new Label();
        private readonly Button btnRezero = new Button();
        private readonly Button btnReinit = new Button();
        private readonly Button btnCopyDebug = new Button();
        private readonly Button btnToggleDebug = new Button();
        private readonly TextBox txtLog = new TextBox();
        private readonly Button btnClearLog = new Button();
        private readonly VisualizerPanel visualizer = new VisualizerPanel();
        private readonly System.Windows.Forms.Timer uiTimer = new System.Windows.Forms.Timer();
        private NotifyIcon trayIcon;

        private ViGEmClient vigemClient;
        private IXbox360Controller xboxPad;
        private volatile WiimoteGuitarBridge bridge;
        private CancellationTokenSource pairCts;
        private GuitarState lastSubmitted;
        private bool hasSubmitted;
        private readonly object connectLock = new object();
        private readonly object padLock = new object();
        private bool isConnecting;
        private volatile bool isClosing;
        private bool debugExpanded;
        private int lastLogVersion = -1;
        private long bridgeEmaBits;
        private DateTime extOverrideUntil;

        public MainForm()
        {
            Text = "WiitarLite — Clone Hero Wii Guitar";
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(FormWidth, CollapsedHeight);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(24, 24, 36);
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 9.5f);

            AppLog.Info(string.Format("WiitarLite started | OS: {0} | Arch: {1} | CLR: {2}",
                Environment.OSVersion, Environment.Is64BitProcess ? "x64" : "x86", Environment.Version));

            BuildUI();
            LoadSettings();
            SetupTray();

            if (!InitViGEm())
            {
                Load += (s, e) => Close();
                return;
            }

            uiTimer.Interval = 33;
            uiTimer.Tick += (s, e) => RefreshUI();
            uiTimer.Start();

            Shown += (s, e) =>
            {
                if (chkAutoConnect.Checked)
                    TryConnectAsync();
            };
        }

        private void BuildUI()
        {
            btnPair.Text = "Sync New Guitar";
            btnPair.SetBounds(12, 12, 204, 34);
            StyleButton(btnPair, Color.FromArgb(16, 185, 129));
            btnPair.Click += BtnPair_Click;

            btnUnpair.Text = "Unpair All";
            btnUnpair.SetBounds(224, 12, 118, 34);
            StyleButton(btnUnpair, Color.FromArgb(185, 45, 55));
            btnUnpair.Click += BtnUnpair_Click;

            btnBuzz.Text = "Test Buzz";
            btnBuzz.SetBounds(350, 12, 114, 34);
            StyleButton(btnBuzz, Color.FromArgb(71, 85, 105));
            btnBuzz.Enabled = false;
            btnBuzz.Click += (s, e) => bridge?.PulseBuzz();

            var card = new Panel { Bounds = new Rectangle(12, 54, 452, 110), BackColor = Color.FromArgb(35, 35, 52) };

            lblStatus.Text = "Status: Waiting for Wii Guitar...";
            lblStatus.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            lblStatus.SetBounds(12, 10, 310, 22);

            lblBattery.Text = "Battery: --";
            lblBattery.ForeColor = Color.LightGray;
            lblBattery.TextAlign = ContentAlignment.TopRight;
            lblBattery.SetBounds(326, 11, 114, 20);

            lblExt.Text = "Press any button on a paired guitar, or click Sync.";
            lblExt.ForeColor = Color.FromArgb(180, 185, 200);
            lblExt.SetBounds(12, 35, 428, 20);

            btnConnect.Text = "Connect";
            btnConnect.SetBounds(12, 64, 116, 32);
            StyleButton(btnConnect, Color.FromArgb(59, 130, 246));
            btnConnect.Click += BtnConnect_Click;

            chkAutoConnect.Text = "Auto-connect when guitar wakes";
            chkAutoConnect.Checked = true;
            chkAutoConnect.AutoSize = true;
            chkAutoConnect.ForeColor = Color.FromArgb(210, 215, 230);
            chkAutoConnect.Location = new Point(140, 58);
            chkAutoConnect.CheckedChanged += (s, e) => SaveSettings();

            chkTray.Text = "Minimize to tray";
            chkTray.Checked = false;
            chkTray.AutoSize = true;
            chkTray.ForeColor = Color.FromArgb(210, 215, 230);
            chkTray.Location = new Point(140, 82);
            chkTray.CheckedChanged += (s, e) => SaveSettings();

            card.Controls.AddRange(new Control[] { lblStatus, lblBattery, lblExt, btnConnect, chkAutoConnect, chkTray });

            var statsPanel = new Panel { Bounds = new Rectangle(12, 172, 452, 28), BackColor = Color.FromArgb(30, 30, 44) };
            lblStats.Text = "-- Hz | BT: -- ms (pk --) | ViGEm: -- ms | Spikes: 0";
            lblStats.Font = new Font("Consolas", 8.25f);
            lblStats.ForeColor = Color.FromArgb(156, 163, 175);
            lblStats.SetBounds(10, 6, 432, 18);
            statsPanel.Controls.Add(lblStats);

            visualizer.SetBounds(12, 208, 452, 154);
            visualizer.BackColor = Color.FromArgb(35, 35, 52);

            var lblTilt = new Label { Text = "Tilt Angle:", Location = new Point(12, 377), AutoSize = true, ForeColor = Color.LightGray };
            trkTilt.AutoSize = false;
            trkTilt.SetBounds(92, 372, 234, 28);
            trkTilt.Minimum = 25;
            trkTilt.Maximum = 90;
            trkTilt.Value = 55;
            trkTilt.TickStyle = TickStyle.None;
            trkTilt.BackColor = BackColor;
            trkTilt.Scroll += (s, e) =>
            {
                lblTiltVal.Text = trkTilt.Value + "%";
                var b = bridge;
                if (b != null) b.TiltThresholdPercent = trkTilt.Value;
                SaveSettings();
            };

            lblTiltVal.Text = "55%";
            lblTiltVal.SetBounds(330, 377, 40, 20);
            lblTiltVal.TextAlign = ContentAlignment.TopRight;

            btnRezero.Text = "Zero Rest";
            btnRezero.SetBounds(374, 372, 90, 28);
            StyleButton(btnRezero, Color.FromArgb(71, 85, 105));
            btnRezero.Enabled = false;
            btnRezero.Click += (s, e) => bridge?.ZeroRestingPosition();

            btnReinit.Text = "Re-Init Guitar";
            btnReinit.SetBounds(12, 414, 138, 32);
            StyleButton(btnReinit, Color.FromArgb(71, 85, 105));
            btnReinit.Enabled = false;
            btnReinit.Click += (s, e) => bridge?.ReinitExtension();

            btnCopyDebug.Text = "Copy Debug Report";
            btnCopyDebug.SetBounds(158, 414, 164, 32);
            StyleButton(btnCopyDebug, Color.FromArgb(79, 70, 229));
            btnCopyDebug.Click += BtnCopyDebug_Click;

            btnToggleDebug.Text = "Debug Log v";
            btnToggleDebug.SetBounds(330, 414, 134, 32);
            StyleButton(btnToggleDebug, Color.FromArgb(55, 65, 81));
            btnToggleDebug.Click += (s, e) => ToggleDebugPanel();

            txtLog.SetBounds(12, 458, 452, 154);
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.BackColor = Color.FromArgb(16, 16, 26);
            txtLog.ForeColor = Color.FromArgb(203, 213, 225);
            txtLog.BorderStyle = BorderStyle.FixedSingle;
            txtLog.Font = new Font("Consolas", 8.25f);
            txtLog.Visible = false;

            btnClearLog.Text = "Clear Log";
            btnClearLog.SetBounds(12, 620, 100, 28);
            StyleButton(btnClearLog, Color.FromArgb(71, 85, 105));
            btnClearLog.Visible = false;
            btnClearLog.Click += (s, e) => { AppLog.Clear(); txtLog.Clear(); };

            Controls.AddRange(new Control[]
            {
                btnPair, btnUnpair, btnBuzz, card, statsPanel, visualizer,
                lblTilt, trkTilt, lblTiltVal, btnRezero,
                btnReinit, btnCopyDebug, btnToggleDebug,
                txtLog, btnClearLog
            });
        }

        private void SetupTray()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Show WiitarLite", null, (s, e) => RestoreFromTray());
            menu.Items.Add("Exit", null, (s, e) => { trayIcon.Visible = false; Close(); });

            trayIcon = new NotifyIcon
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application,
                Text = "WiitarLite",
                ContextMenuStrip = menu,
                Visible = false
            };
            trayIcon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) RestoreFromTray(); };
            trayIcon.DoubleClick += (s, e) => RestoreFromTray();
        }

        private void RestoreFromTray()
        {
            trayIcon.Visible = false;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            RefreshUI();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized && chkTray.Checked && trayIcon != null)
            {
                trayIcon.Visible = true;
                Hide();
            }
        }

        private void ToggleDebugPanel()
        {
            debugExpanded = !debugExpanded;
            txtLog.Visible = debugExpanded;
            btnClearLog.Visible = debugExpanded;
            btnToggleDebug.Text = debugExpanded ? "Debug Log ^" : "Debug Log v";
            ClientSize = new Size(FormWidth, debugExpanded ? ExpandedHeight : CollapsedHeight);
            if (debugExpanded) SyncLogBox();
        }

        private void SyncLogBox()
        {
            int ver = AppLog.Version;
            if (ver == lastLogVersion) return;
            lastLogVersion = ver;
            txtLog.Text = AppLog.DumpAll();
            txtLog.SelectionStart = txtLog.TextLength;
            txtLog.ScrollToCaret();
        }

        private double GetBridgeEmaMs()
        {
            return BitConverter.Int64BitsToDouble(Interlocked.Read(ref bridgeEmaBits));
        }

        private void BtnCopyDebug_Click(object sender, EventArgs e)
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== WIITAR_LITE DEBUG REPORT ===");
            sb.AppendLine("Timestamp: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine(string.Format("OS: {0} | Process: {1} | CLR: {2}",
                Environment.OSVersion, Environment.Is64BitProcess ? "x64" : "x86", Environment.Version));
            sb.AppendLine("ViGEm Ready: " + (xboxPad != null));
            sb.AppendLine("Tilt Slider: " + trkTilt.Value + "% | AutoConnect: " + chkAutoConnect.Checked);

            var b = bridge;
            if (b != null)
            {
                var s = b.LatestState;
                sb.AppendLine("--- Connected Guitar ---");
                sb.AppendLine(b.GetDiagnosticsSummary(GetBridgeEmaMs()));
                sb.AppendLine(string.Format("Ext Text: {0} | Battery: {1}%", s.ExtensionText, s.BatteryPercent));
                sb.AppendLine(string.Format("Raw AccY={0} (zero={1}) | Raw Whammy={2} (rest={3}, max={4}) | Stick=({5:F2},{6:F2})",
                    s.RawAccY, s.TiltZero, s.RawWhammy, s.WhammyRest, s.WhammyMax, s.StickX, s.StickY));
            }
            else
            {
                sb.AppendLine("--- Connected Guitar: NONE ---");
                sb.AppendLine("HID Wiimote Paths Found: " + HidHelper.FindWiimotePaths().Count);
            }

            sb.AppendLine("--- Recent Logs ---");
            sb.AppendLine(AppLog.DumpAll());

            try
            {
                Clipboard.SetText(sb.ToString());
                extOverrideUntil = DateTime.UtcNow.AddSeconds(2);
                lblExt.Text = "Debug report copied to clipboard!";
            }
            catch (Exception ex)
            {
                AppLog.Error("Clipboard copy failed: " + ex.Message);
            }
        }

        private void LoadSettings()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return;
                foreach (var raw in File.ReadAllLines(SettingsPath))
                {
                    var parts = raw.Split(new[] { '=' }, 2);
                    if (parts.Length != 2) continue;
                    string k = parts[0].Trim(), v = parts[1].Trim();
                    int n; bool flag;
                    if (k == "tilt_pct" && int.TryParse(v, out n))
                    {
                        trkTilt.Value = Math.Max(trkTilt.Minimum, Math.Min(trkTilt.Maximum, n));
                        lblTiltVal.Text = trkTilt.Value + "%";
                    }
                    else if (k == "auto_connect" && bool.TryParse(v, out flag)) chkAutoConnect.Checked = flag;
                    else if (k == "min_to_tray" && bool.TryParse(v, out flag)) chkTray.Checked = flag;
                }
            }
            catch { }
        }

        private void SaveSettings()
        {
            try
            {
                string dir = Path.GetDirectoryName(SettingsPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(SettingsPath, string.Format(CultureInfo.InvariantCulture,
                    "tilt_pct={0}\r\nauto_connect={1}\r\nmin_to_tray={2}\r\n",
                    trkTilt.Value, chkAutoConnect.Checked, chkTray.Checked));
            }
            catch { }
        }

        private void StyleButton(Button b, Color bg)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = bg;
            b.ForeColor = Color.White;
            b.Font = btnFont;
            b.Cursor = Cursors.Hand;
        }

        private bool InitViGEm()
        {
            try
            {
                vigemClient = new ViGEmClient();
                xboxPad = vigemClient.CreateXbox360Controller(0x1430, 0x4734);
                xboxPad.AutoSubmitReport = false;
                xboxPad.Connect();
                ResetXboxPad();
                AppLog.Info("ViGEm connected (Xbox 360 Guitar VID=0x1430 PID=0x4734).");
                return true;
            }
            catch (VigemBusNotFoundException)
            {
                AppLog.Error("ViGEmBus driver not found.");
                if (MessageBox.Show(
                    "ViGEmBus driver is required to emulate an Xbox 360 Guitar.\n\nOpen the ViGEmBus download page now?",
                    "ViGEmBus Required", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                {
                    Process.Start(new ProcessStartInfo("https://github.com/nefarius/ViGEmBus/releases") { UseShellExecute = true });
                }
                return false;
            }
            catch (Exception ex)
            {
                AppLog.Error("ViGEm init failed: " + ex.Message);
                MessageBox.Show("Failed to start ViGEm: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_DEVICECHANGE = 0x0219;
            const int DBT_DEVNODES_CHANGED = 0x0007;

            if (m.Msg == WM_DEVICECHANGE && m.WParam == (IntPtr)DBT_DEVNODES_CHANGED)
            {
                if (!isClosing && chkAutoConnect.Checked && pairCts == null && bridge == null)
                    TryConnectAsync();
            }
            base.WndProc(ref m);
        }

        private void BtnConnect_Click(object sender, EventArgs e)
        {
            if (bridge != null)
                DisconnectGuitar();
            else
                TryConnectAsync(manual: true);
        }

        private void TryConnectAsync(bool manual = false)
        {
            lock (connectLock)
            {
                if (isClosing || bridge != null || IsDisposed) return;
                if (isConnecting)
                {
                    if (manual) SafeUI(() => lblExt.Text = "Already scanning for Wiimote...");
                    return;
                }
                isConnecting = true;
            }

            Task.Run(() =>
            {
                try
                {
                    int maxAttempts = manual ? 1 : 12;
                    for (int attempt = 0; attempt < maxAttempts && !isClosing; attempt++)
                    {
                        var paths = HidHelper.FindWiimotePaths();
                        if (attempt == 0) AppLog.Info("HID scan found " + paths.Count + " Wiimote path(s).");

                        foreach (var path in paths)
                        {
                            if (isClosing) return;
                            var b = WiimoteGuitarBridge.TryOpen(path, trkTilt.Value);
                            if (b != null)
                            {
                                bool accepted = false;
                                lock (connectLock)
                                {
                                    if (!isClosing && !IsDisposed && bridge == null)
                                    {
                                        bridge = b;
                                        b.StateUpdated += OnGuitarStateUpdated;
                                        b.Disconnected += OnGuitarDisconnected;
                                        accepted = true;
                                    }
                                }

                                if (!accepted)
                                {
                                    b.Dispose();
                                    return;
                                }

                                b.Start();

                                SafeUI(() =>
                                {
                                    lblStatus.Text = "Status: Connected (Xbox 360 Guitar)";
                                    lblStatus.ForeColor = Color.FromArgb(52, 211, 153);
                                    btnConnect.Text = "Disconnect";
                                    btnConnect.BackColor = Color.FromArgb(220, 38, 38);
                                    btnBuzz.Enabled = true;
                                    btnRezero.Enabled = true;
                                    btnReinit.Enabled = true;
                                });
                                return;
                            }
                        }
                        if (!manual && attempt + 1 < maxAttempts && !isClosing)
                            Thread.Sleep(250);
                    }

                    if (manual)
                    {
                        SafeUI(() => lblExt.Text = "No Wiimote found. Press 1+2 / Red Sync or wake a paired guitar.");
                    }
                }
                finally
                {
                    lock (connectLock) isConnecting = false;
                }
            });
        }

        private void DisconnectGuitar()
        {
            WiimoteGuitarBridge b;
            lock (connectLock)
            {
                b = bridge;
                bridge = null;
            }

            if (b != null)
            {
                b.StateUpdated -= OnGuitarStateUpdated;
                b.Disconnected -= OnGuitarDisconnected;
                b.Dispose();
            }
            ResetXboxPad();
            SafeUI(() =>
            {
                lblStatus.Text = "Status: Disconnected";
                lblStatus.ForeColor = Color.White;
                lblExt.Text = "Press any button on a paired guitar, or click Sync.";
                lblBattery.Text = "Battery: --";
                lblStats.Text = "-- Hz | BT: -- ms (pk --) | ViGEm: -- ms | Spikes: 0";
                btnConnect.Text = "Connect";
                btnConnect.BackColor = Color.FromArgb(59, 130, 246);
                btnBuzz.Enabled = false;
                btnRezero.Enabled = false;
                btnReinit.Enabled = false;
                visualizer.State = default(GuitarState);
                visualizer.Invalidate();
            });
        }

        private void OnGuitarDisconnected()
        {
            AppLog.Warn("Wiimote disconnected.");
            SafeUI(() => DisconnectGuitar());
        }

        private void OnGuitarStateUpdated(GuitarState s)
        {
            lock (padLock)
            {
                if (xboxPad == null) return;
                if (hasSubmitted && s.SameInputsAs(lastSubmitted)) return;

                long t0 = Stopwatch.GetTimestamp();
                lastSubmitted = s;
                hasSubmitted = true;

                xboxPad.SetButtonState(Xbox360Button.A, s.Green);
                xboxPad.SetButtonState(Xbox360Button.B, s.Red);
                xboxPad.SetButtonState(Xbox360Button.Y, s.Yellow);
                xboxPad.SetButtonState(Xbox360Button.X, s.Blue);
                xboxPad.SetButtonState(Xbox360Button.LeftShoulder, s.Orange);
                xboxPad.SetButtonState(Xbox360Button.Up, s.StrumUp);
                xboxPad.SetButtonState(Xbox360Button.Down, s.StrumDown);
                xboxPad.SetButtonState(Xbox360Button.Start, s.Start);
                xboxPad.SetButtonState(Xbox360Button.Back, s.Select);
                xboxPad.SetButtonState(Xbox360Button.Guide, s.Home);

                xboxPad.SetAxisValue(Xbox360Axis.LeftThumbX, ToAxis(s.StickX));
                xboxPad.SetAxisValue(Xbox360Axis.LeftThumbY, ToAxis(s.StickY));
                xboxPad.SetAxisValue(Xbox360Axis.RightThumbX, (short)Math.Round(-32768 + s.Whammy * 65535));
                xboxPad.SetAxisValue(Xbox360Axis.RightThumbY, (short)(s.TiltTriggered ? 32767 : 0));

                try { xboxPad.SubmitReport(); }
                catch (Exception ex) { AppLog.Error("ViGEm SubmitReport: " + ex.Message); }

                double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                double prev = GetBridgeEmaMs();
                double ema = prev <= 0 ? ms : (prev * 0.9 + ms * 0.1);
                Interlocked.Exchange(ref bridgeEmaBits, BitConverter.DoubleToInt64Bits(ema));
            }
        }

        private void ResetXboxPad()
        {
            lock (padLock)
            {
                if (xboxPad == null) return;
                hasSubmitted = false;
                try
                {
                    xboxPad.ResetReport();
                    xboxPad.SetAxisValue(Xbox360Axis.RightThumbX, -32768);
                    xboxPad.SubmitReport();
                }
                catch { }
            }
        }

        private static short ToAxis(float v)
        {
            if (v >= 1f) return short.MaxValue;
            if (v <= -1f) return short.MinValue;
            return (short)(v * short.MaxValue);
        }

        private void RefreshUI()
        {
            if (!Visible) return;
            if (debugExpanded) SyncLogBox();

            var b = bridge;
            if (b == null) return;

            var s = b.LatestState;
            var t = b.GetTelemetry();
            visualizer.State = s;
            visualizer.Invalidate();
            lblBattery.Text = s.BatteryPercent > 0 ? ("Battery: " + s.BatteryPercent + "%") : "Battery: --";
            if (!string.IsNullOrEmpty(s.ExtensionText) && DateTime.UtcNow >= extOverrideUntil)
                lblExt.Text = s.ExtensionText;

            lblStats.Text = string.Format(CultureInfo.InvariantCulture,
                "{0,3} Hz | BT: {1:0.0} ms (pk {2:0.0}) | ViGEm: {3:0.00} ms | Spikes: {4}",
                t.Hz, t.AvgGapMs, t.RecentPeakGapMs, GetBridgeEmaMs(), t.SpikeCount);
        }

        private void BtnPair_Click(object sender, EventArgs e)
        {
            if (pairCts != null)
            {
                pairCts.Cancel();
                return;
            }

            pairCts = new CancellationTokenSource();
            btnPair.Text = "Stop Syncing...";
            btnPair.BackColor = Color.FromArgb(217, 119, 6);
            lblExt.Text = "Press RED SYNC button inside battery cover (or hold 1+2)...";
            AppLog.Info("Bluetooth pairing started.");

            var token = pairCts.Token;
            Task.Run(() =>
            {
                bool paired = false;
                try
                {
                    paired = BluetoothHelper.PairFirstWiimote(token, msg => SafeUI(() => lblExt.Text = msg));
                }
                catch (Exception ex)
                {
                    AppLog.Error("Pairing error: " + ex.Message);
                    SafeUI(() => lblExt.Text = "Pairing error: " + ex.Message);
                }
                finally
                {
                    SafeUI(() =>
                    {
                        pairCts?.Dispose();
                        pairCts = null;
                        btnPair.Text = "Sync New Guitar";
                        btnPair.BackColor = Color.FromArgb(16, 185, 129);
                        if (paired) TryConnectAsync();
                    });
                }
            });
        }

        private void BtnUnpair_Click(object sender, EventArgs e)
        {
            if (MessageBox.Show("Remove all paired Nintendo Wiimotes from Windows Bluetooth?",
                "Unpair All", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;

            try { pairCts?.Cancel(); } catch (ObjectDisposedException) { }
            DisconnectGuitar();
            lblExt.Text = "Removing paired Wiimotes...";
            Task.Run(() =>
            {
                int count = BluetoothHelper.RemoveAllWiimotes();
                SafeUI(() => lblExt.Text = count > 0
                    ? ("Removed " + count + " Wiimote(s). Click Sync New Guitar to re-pair.")
                    : "No paired Nintendo Wiimotes found.");
            });
        }

        private void SafeUI(Action a)
        {
            if (!isClosing && !IsDisposed && IsHandleCreated)
            {
                try { BeginInvoke(a); } catch { }
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            isClosing = true;
            uiTimer.Stop();
            SaveSettings();
            try { pairCts?.Cancel(); } catch (ObjectDisposedException) { }
            DisconnectGuitar();
            lock (padLock)
            {
                try { xboxPad?.Disconnect(); } catch { }
                xboxPad = null;
                try { vigemClient?.Dispose(); } catch { }
                vigemClient = null;
            }
            try { trayIcon?.Dispose(); } catch { }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                btnFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal class VisualizerPanel : Panel
    {
        public GuitarState State;
        private readonly Font badgeFont = new Font("Segoe UI", 7.5f, FontStyle.Bold);
        private readonly Font meterFont = new Font("Segoe UI", 8f);
        private readonly StringFormat centerSf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        public VisualizerPanel()
        {
            DoubleBuffered = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Color[] fretColors =
            {
                Color.FromArgb(34, 197, 94),
                Color.FromArgb(239, 68, 68),
                Color.FromArgb(234, 179, 8),
                Color.FromArgb(59, 130, 246),
                Color.FromArgb(249, 115, 22)
            };
            bool[] frets = { State.Green, State.Red, State.Yellow, State.Blue, State.Orange };
            string[] names = { "G", "R", "Y", "B", "O" };

            for (int i = 0; i < 5; i++)
            {
                int x = 18 + i * 58;
                int y = 13;
                using (var fill = new SolidBrush(frets[i] ? fretColors[i] : Color.FromArgb(55, 55, 76)))
                using (var pen = new Pen(fretColors[i], 2.5f))
                using (var txtBrush = new SolidBrush(frets[i] ? Color.Black : Color.LightGray))
                {
                    g.FillEllipse(fill, x, y, 44, 44);
                    g.DrawEllipse(pen, x, y, 44, 44);
                    g.DrawString(names[i], Font, txtBrush, new RectangleF(x, y, 44, 44), centerSf);
                }
            }

            DrawBadge(g, new Rectangle(312, 13, 124, 20), "STRUM UP", State.StrumUp);
            DrawBadge(g, new Rectangle(312, 37, 124, 20), "STRUM DN", State.StrumDown);
            DrawBadge(g, new Rectangle(18, 68, 68, 20), "+ START", State.Start);
            DrawBadge(g, new Rectangle(92, 68, 68, 20), "- BACK", State.Select);
            DrawBadge(g, new Rectangle(166, 68, 58, 20), "HOME", State.Home);
            DrawBadge(g, new Rectangle(230, 68, 136, 20), State.TiltTriggered ? "STAR POWER!" : "TILT READY", State.TiltTriggered, Color.FromArgb(14, 165, 233));

            DrawMeter(g, 18, 102, 170, "Whammy (raw=" + State.RawWhammy + ")", State.Whammy, Color.FromArgb(168, 85, 247));
            DrawMeter(g, 200, 102, 170, "Tilt (dY=" + Math.Abs(State.RawAccY - State.TiltZero) + ")", State.TiltIntensity, State.TiltTriggered ? Color.FromArgb(56, 189, 248) : Color.FromArgb(100, 116, 139));

            var stickRect = new Rectangle(388, 96, 46, 46);
            using (var bg = new SolidBrush(Color.FromArgb(48, 48, 66)))
            using (var border = new Pen(Color.FromArgb(90, 95, 115)))
            using (var dot = new SolidBrush(Color.FromArgb(52, 211, 153)))
            {
                g.FillEllipse(bg, stickRect);
                g.DrawEllipse(border, stickRect);
                float cx = stickRect.X + stickRect.Width / 2f + State.StickX * 16f;
                float cy = stickRect.Y + stickRect.Height / 2f - State.StickY * 16f;
                g.FillEllipse(dot, cx - 4, cy - 4, 8, 8);
            }
        }

        private void DrawBadge(Graphics g, Rectangle r, string text, bool active, Color? activeColor = null)
        {
            Color c = active ? (activeColor ?? Color.FromArgb(16, 185, 129)) : Color.FromArgb(52, 52, 72);
            using (var b = new SolidBrush(c))
            using (var tb = new SolidBrush(active ? Color.Black : Color.LightGray))
            {
                g.FillRectangle(b, r);
                g.DrawString(text, badgeFont, tb, r, centerSf);
            }
        }

        private void DrawMeter(Graphics g, int x, int y, int w, string label, float val, Color fillCol)
        {
            using (var tb = new SolidBrush(Color.LightGray))
            using (var bg = new SolidBrush(Color.FromArgb(50, 50, 68)))
            using (var fg = new SolidBrush(fillCol))
            {
                g.DrawString(label, meterFont, tb, x, y);
                g.FillRectangle(bg, x, y + 17, w, 12);
                int fw = (int)(Math.Max(0f, Math.Min(1f, val)) * w);
                if (fw > 0) g.FillRectangle(fg, x, y + 17, fw, 12);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                badgeFont.Dispose();
                meterFont.Dispose();
                centerSf.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class WiimoteGuitarBridge : IDisposable
    {
        private readonly SafeFileHandle _handle;
        private readonly int _inputLen;
        private readonly int _outputLen;
        private readonly ManualResetEvent _stopEvent = new ManualResetEvent(false);
        private readonly ManualResetEvent _writeEvent = new ManualResetEvent(false);
        private readonly object _writeLock = new object();
        private readonly object _stateLock = new object();
        private readonly Thread _readThread;

        private volatile bool _running = true;
        private int _disposed;
        private int _started;
        private volatile bool _deviceLost;
        private volatile bool _extensionReady;
        private volatile bool _extConnected;
        private volatile bool _useOutputReportFallback;
        private int _initInProgress;
        private int _extRetryCount;
        private int _whammyRest = -1;
        private int _whammyMax = 25;
        private int _tiltZero = 512;
        private int _tilt1G = 104;
        private int _lastAccY = 512;
        private float _accYSmooth;
        private bool _hasAccSmooth;
        private int _lastWhammyRaw = -1;
        private bool _lastTilt;
        private bool _loggedFallback;
        private string _extIdHex = "none";
        private string _writeMode = "WriteFile";
        private GuitarState _state;

        private long _lastPktTicks;
        private long _hzWindowStart;
        private int _hzCount;
        private long _peakWindowStart;
        private double _windowMaxGap;
        private long _lastSpikeLogTicks;
        private TelemetrySnapshot _telemetry;

        public volatile int TiltThresholdPercent;

        public GuitarState LatestState
        {
            get { lock (_stateLock) return _state; }
        }

        public TelemetrySnapshot GetTelemetry()
        {
            lock (_stateLock) return _telemetry;
        }

        public event Action<GuitarState> StateUpdated;
        public event Action Disconnected;

        private WiimoteGuitarBridge(SafeFileHandle handle, int inputLen, int outputLen, int tiltPct)
        {
            _handle = handle;
            _inputLen = inputLen;
            _outputLen = outputLen;
            TiltThresholdPercent = tiltPct;
            _state.TiltZero = _tiltZero;

            long now = Stopwatch.GetTimestamp();
            _hzWindowStart = now;
            _peakWindowStart = now;

            _readThread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
        }

        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0 || !_running) return;
            _readThread.Start();

            Task.Run(() =>
            {
                SendReport(new byte[] { 0x11, 0x11 });
                Thread.Sleep(120);
                SendReport(new byte[] { 0x11, 0x10 });
                SendReport(new byte[] { 0x17, 0x00, 0x00, 0x00, 0x16, 0x00, 0x0A });
                Thread.Sleep(35);
                InitExtension();
                Thread.Sleep(60);
                SendReport(new byte[] { 0x15, 0x00 });
            });
        }

        public static WiimoteGuitarBridge TryOpen(string path, int tiltPct)
        {
            var handle = Native.CreateFile(path, FileAccess.ReadWrite, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                AppLog.Warn("CreateFile failed (Win32 err=" + err + ") for HID device.");
                return null;
            }

            int inLen = 22, outLen = 22;
            IntPtr ppd;
            if (Native.HidD_GetPreparsedData(handle, out ppd))
            {
                try
                {
                    Native.HIDP_CAPS caps;
                    if (Native.HidP_GetCaps(ppd, out caps) >= 0)
                    {
                        if (caps.InputReportByteLength >= 22) inLen = caps.InputReportByteLength;
                        if (caps.OutputReportByteLength >= 22) outLen = caps.OutputReportByteLength;
                    }
                }
                finally { Native.HidD_FreePreparsedData(ppd); }
            }

            AppLog.Info(string.Format("Opened Wiimote HID (In={0}B, Out={1}B).", inLen, outLen));
            return new WiimoteGuitarBridge(handle, inLen, outLen, tiltPct);
        }

        public void PulseBuzz()
        {
            Task.Run(() =>
            {
                SendReport(new byte[] { 0x11, 0x11 });
                Thread.Sleep(180);
                SendReport(new byte[] { 0x11, 0x10 });
            });
        }

        public void ZeroRestingPosition()
        {
            lock (_stateLock)
            {
                _tiltZero = _hasAccSmooth ? (int)Math.Round(_accYSmooth) : _lastAccY;
                if (_lastWhammyRaw >= 10 && _lastWhammyRaw <= 22)
                {
                    _whammyRest = _lastWhammyRaw;
                    _whammyMax = Math.Max(_whammyRest + 9, 25);
                }
                _state.TiltZero = _tiltZero;
                _state.WhammyRest = _whammyRest;
                _state.WhammyMax = _whammyMax;
            }
            AppLog.Info(string.Format("Re-zeroed resting state: TiltZero={0}, WhammyRest={1}", _tiltZero, _whammyRest));
        }

        public void ReinitExtension()
        {
            _extensionReady = false;
            _extRetryCount = 0;
            Task.Run(() => InitExtension());
        }

        public string GetDiagnosticsSummary(double bridgeMs)
        {
            var t = GetTelemetry();
            return string.Format(CultureInfo.InvariantCulture,
                "Packets={0} | Rate={1}Hz | AvgGap={2:0.00}ms | PeakGap={3:0.0}ms | MaxGap={4:0.0}ms | Spikes(>35ms)={5} | Bridge={6:0.000}ms | ExtID={7} | Write={8}",
                t.TotalPackets, t.Hz, t.AvgGapMs, t.RecentPeakGapMs, t.AllTimeMaxGapMs, t.SpikeCount, bridgeMs, _extIdHex, _writeMode);
        }

        private void InitExtension()
        {
            if (!_running) return;
            if (Interlocked.CompareExchange(ref _initInProgress, 1, 0) != 0) return;
            try
            {
                AppLog.Info("Running extension init handshake (0x55->F0, 0x00->FB, read FA)...");
                SendReport(new byte[] { 0x16, 0x04, 0xA4, 0x00, 0xF0, 0x01, 0x55 });
                Thread.Sleep(35);
                SendReport(new byte[] { 0x16, 0x04, 0xA4, 0x00, 0xFB, 0x01, 0x00 });
                Thread.Sleep(35);
                SendReport(new byte[] { 0x17, 0x04, 0xA4, 0x00, 0xFA, 0x00, 0x06 });
                Thread.Sleep(35);
                SendReport(new byte[] { 0x12, 0x04, 0x35 });
            }
            finally
            {
                Interlocked.Exchange(ref _initInProgress, 0);
            }
        }

        private void ReadLoop()
        {
            byte[] buf = new byte[_inputLen];
            GCHandle pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
            IntPtr ptr = pin.AddrOfPinnedObject();
            var readEvent = new ManualResetEvent(false);

            try
            {
                var waits = new WaitHandle[] { readEvent, _stopEvent };
                while (_running)
                {
                    readEvent.Reset();
                    var ov = new NativeOverlapped { EventHandle = readEvent.SafeWaitHandle.DangerousGetHandle() };
                    uint read;
                    bool ok = Native.ReadFile(_handle, ptr, (uint)buf.Length, out read, ref ov);
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != 997)
                        {
                            AppLog.Warn("ReadFile ended (Win32 err=" + err + ").");
                            break;
                        }
                        if (WaitHandle.WaitAny(waits) != 0)
                        {
                            Native.CancelIoEx(_handle, ref ov);
                            Native.GetOverlappedResult(_handle, ref ov, out read, true);
                            break;
                        }
                        if (!Native.GetOverlappedResult(_handle, ref ov, out read, false))
                        {
                            AppLog.Warn("GetOverlappedResult ended (Win32 err=" + Marshal.GetLastWin32Error() + ").");
                            break;
                        }
                    }

                    if (read > 0) ParsePacket(buf, (int)read);
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("ReadLoop exception: " + ex.Message);
            }
            finally
            {
                readEvent.Dispose();
                pin.Free();
                if (_running)
                {
                    _deviceLost = true;
                    Disconnected?.Invoke();
                }
            }
        }

        private void RecordTelemetryLocked()
        {
            long now = Stopwatch.GetTimestamp();
            _telemetry.TotalPackets++;
            _hzCount++;

            if (_lastPktTicks > 0)
            {
                double gapMs = (now - _lastPktTicks) * 1000.0 / Stopwatch.Frequency;
                _telemetry.AvgGapMs = _telemetry.AvgGapMs <= 0 ? gapMs : (_telemetry.AvgGapMs * 0.92 + gapMs * 0.08);
                if (gapMs > _windowMaxGap) _windowMaxGap = gapMs;
                if (gapMs > _telemetry.AllTimeMaxGapMs) _telemetry.AllTimeMaxGapMs = gapMs;

                if (_telemetry.TotalPackets > 10 && gapMs > 35.0)
                {
                    _telemetry.SpikeCount++;
                    if ((now - _lastSpikeLogTicks) > Stopwatch.Frequency * 2)
                    {
                        _lastSpikeLogTicks = now;
                        AppLog.Warn(string.Format(CultureInfo.InvariantCulture, "BT packet gap spike: {0:0.0} ms", gapMs));
                    }
                }
            }
            _lastPktTicks = now;

            double hzElapsed = (now - _hzWindowStart) / (double)Stopwatch.Frequency;
            if (hzElapsed >= 0.5)
            {
                _telemetry.Hz = (int)Math.Round(_hzCount / hzElapsed);
                _hzCount = 0;
                _hzWindowStart = now;
            }

            if ((now - _peakWindowStart) >= Stopwatch.Frequency * 2)
            {
                _telemetry.RecentPeakGapMs = _windowMaxGap;
                _windowMaxGap = 0;
                _peakWindowStart = now;
            }
        }

        private void ClearGuitarInputsLocked()
        {
            _state.Green = _state.Red = _state.Yellow = _state.Blue = _state.Orange = false;
            _state.StrumUp = _state.StrumDown = _state.Start = _state.Select = false;
            _state.StickX = _state.StickY = 0f;
            _state.Whammy = 0f;
        }

        private void ScheduleExtRetry()
        {
            if (!_extConnected || _extRetryCount >= 3) return;
            _extRetryCount++;
            Task.Run(() =>
            {
                Thread.Sleep(150);
                if (_running && !_extensionReady && _extConnected)
                    InitExtension();
            });
        }

        private void ParsePacket(byte[] b, int len)
        {
            byte reportId = b[0];

            if (reportId == 0x20 && len >= 7)
            {
                int batt = Math.Min(100, Math.Max(0, (int)Math.Round(b[6] * 100.0 / 200.0)));
                bool extConnected = (b[3] & 0x02) != 0;
                _extConnected = extConnected;

                GuitarState snapshot = default(GuitarState);
                bool emitCleared = false;
                lock (_stateLock)
                {
                    _state.BatteryPercent = batt;
                    if (!extConnected)
                    {
                        ClearGuitarInputsLocked();
                        _state.ExtensionText = "Wiimote connected — plug in Wii Guitar!";
                        snapshot = _state;
                        emitCleared = true;
                    }
                }

                AppLog.Info(string.Format("Status 0x20: Batt={0}% (raw=0x{1:X2}), ExtConnected={2}",
                    batt, b[6], extConnected));

                if (extConnected && !_extensionReady)
                {
                    _extRetryCount = 0;
                    Task.Run(() => InitExtension());
                }
                else
                {
                    if (!extConnected)
                    {
                        _extensionReady = false;
                        _extRetryCount = 0;
                        if (emitCleared) StateUpdated?.Invoke(snapshot);
                    }
                    Task.Run(() => SendReport(new byte[] { 0x12, 0x04, 0x35 }));
                }
                return;
            }

            if (reportId == 0x21 && len >= 12)
            {
                int err = b[3] & 0x0F;
                int offset = (b[4] << 8) | b[5];

                if (err == 0 && offset == 0x0016 && len >= 16)
                {
                    int y0 = (b[7] << 2) | ((b[9] >> 2) & 0x03);
                    int yg = (b[11] << 2) | ((b[13] >> 2) & 0x03);
                    int span = Math.Abs(yg - y0);
                    if (y0 >= 420 && y0 <= 600 && span >= 60 && span <= 150)
                    {
                        lock (_stateLock)
                        {
                            _tiltZero = y0;
                            _tilt1G = span;
                            _state.TiltZero = y0;
                        }
                        AppLog.Info(string.Format("Factory Accel Cal: Y0={0}, Y1G={1} (span={2})", y0, yg, span));
                    }
                    return;
                }

                if (offset == 0x00FA)
                {
                    _extIdHex = string.Format("{0:X2}{1:X2}{2:X2}{3:X2}{4:X2}{5:X2}", b[6], b[7], b[8], b[9], b[10], b[11]);
                    AppLog.Info(string.Format("RegRead 0x21: offset=0x{0:X4}, err={1}, ID={2}", offset, err, _extIdHex));

                    if (err == 0)
                    {
                        bool allFF = b[6] == 0xFF && b[7] == 0xFF && b[8] == 0xFF && b[9] == 0xFF && b[10] == 0xFF && b[11] == 0xFF;
                        if (allFF)
                        {
                            _extensionReady = false;
                            ScheduleExtRetry();
                        }
                        else if (b[10] == 0x01 && b[11] == 0x03)
                        {
                            _extRetryCount = 0;
                            _whammyRest = -1;
                            lock (_stateLock) _state.ExtensionText = "Wii Guitar Ready (Low-Latency Mode)";
                            _extensionReady = true;
                        }
                        else if (b[10] == 0x00 && b[11] == 0x00)
                        {
                            _extRetryCount = 0;
                            _extensionReady = false;
                            GuitarState snapshot;
                            lock (_stateLock)
                            {
                                ClearGuitarInputsLocked();
                                _state.ExtensionText = "Nunchuk detected — plug in Wii Guitar!";
                                snapshot = _state;
                            }
                            StateUpdated?.Invoke(snapshot);
                        }
                        else if (b[10] == 0x01 && b[11] == 0x20)
                        {
                            _extRetryCount = 0;
                            _extensionReady = false;
                            GuitarState snapshot;
                            lock (_stateLock)
                            {
                                ClearGuitarInputsLocked();
                                _state.ExtensionText = "Wii U Pro Controller — plug in a Wii Guitar!";
                                snapshot = _state;
                            }
                            StateUpdated?.Invoke(snapshot);
                        }
                        else
                        {
                            _extRetryCount = 0;
                            _whammyRest = -1;
                            lock (_stateLock) _state.ExtensionText = string.Format("Guitar Mode (Ext {0:X2}{1:X2})", b[10], b[11]);
                            _extensionReady = true;
                        }
                    }
                    else
                    {
                        ScheduleExtRetry();
                    }
                }
                return;
            }

            if (reportId == 0x35 && len >= 12)
            {
                GuitarState snapshot;
                lock (_stateLock)
                {
                    RecordTelemetryLocked();
                    _state.Home = (b[2] & 0x80) != 0;

                    int accY = (b[4] << 2) | ((b[2] >> 4) & 0x02);
                    _lastAccY = accY;
                    if (!_hasAccSmooth)
                    {
                        _accYSmooth = accY;
                        _hasAccSmooth = true;
                    }
                    else
                    {
                        _accYSmooth = _accYSmooth * 0.65f + accY * 0.35f;
                    }

                    _state.RawAccY = (int)Math.Round(_accYSmooth);
                    _state.TiltZero = _tiltZero;

                    float deltaY = Math.Abs(_accYSmooth - _tiltZero);
                    int threshCounts = (int)Math.Round(_tilt1G * (TiltThresholdPercent / 100.0));
                    _lastTilt = _lastTilt ? (deltaY >= threshCounts - 6) : (deltaY >= threshCounts);
                    _state.TiltTriggered = _lastTilt;
                    _state.TiltIntensity = Math.Min(1f, deltaY / (float)Math.Max(1, _tilt1G));

                    bool allExtFF = b[6] == 0xFF && b[7] == 0xFF && b[8] == 0xFF && b[9] == 0xFF && b[10] == 0xFF && b[11] == 0xFF;
                    if (_extensionReady && !allExtFF)
                    {
                        _state.StickX = NormalizeStick(b[6] & 0x3F);
                        _state.StickY = NormalizeStick(b[7] & 0x3F);

                        int whammyRaw = b[9] & 0x1F;
                        _lastWhammyRaw = whammyRaw;
                        _state.RawWhammy = whammyRaw;

                        if (_whammyRest < 0)
                        {
                            _whammyRest = (whammyRaw >= 10 && whammyRaw <= 18) ? whammyRaw : 15;
                            _whammyMax = _whammyRest + 10;
                        }
                        else
                        {
                            if (whammyRaw >= 10 && whammyRaw < _whammyRest)
                                _whammyRest = whammyRaw;
                            if (whammyRaw > _whammyMax && whammyRaw <= 31)
                                _whammyMax = whammyRaw;
                        }

                        float span = Math.Max(6f, _whammyMax - (_whammyRest + 1));
                        _state.WhammyRest = _whammyRest;
                        _state.WhammyMax = _whammyMax;
                        _state.Whammy = Math.Max(0f, Math.Min(1f, (whammyRaw - (_whammyRest + 1)) / span));

                        _state.Start     = (b[10] & 0x04) == 0;
                        _state.Select    = (b[10] & 0x10) == 0;
                        _state.StrumDown = (b[10] & 0x40) == 0;

                        _state.StrumUp   = (b[11] & 0x01) == 0;
                        _state.Yellow    = (b[11] & 0x08) == 0;
                        _state.Green     = (b[11] & 0x10) == 0;
                        _state.Blue      = (b[11] & 0x20) == 0;
                        _state.Red       = (b[11] & 0x40) == 0;
                        _state.Orange    = (b[11] & 0x80) == 0;
                    }

                    snapshot = _state;
                }

                StateUpdated?.Invoke(snapshot);
            }
        }

        private static float NormalizeStick(int raw)
        {
            int d = raw - 32;
            if (Math.Abs(d) <= 4) return 0f;
            float n = (d - Math.Sign(d) * 4) / 22f;
            return Math.Max(-1f, Math.Min(1f, n));
        }

        private bool SendReport(byte[] payload, int timeoutMs = 250, bool allowFallback = true)
        {
            if (!_running || _handle == null || _handle.IsInvalid || _handle.IsClosed) return false;

            lock (_writeLock)
            {
                if (!_running || _handle.IsInvalid || _handle.IsClosed) return false;
                byte[] buf = new byte[_outputLen];
                Array.Copy(payload, buf, Math.Min(payload.Length, buf.Length));

                if (_useOutputReportFallback)
                {
                    return allowFallback && Native.HidD_SetOutputReport(_handle, buf, (uint)buf.Length);
                }

                GCHandle pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
                try
                {
                    _writeEvent.Reset();
                    var ov = new NativeOverlapped { EventHandle = _writeEvent.SafeWaitHandle.DangerousGetHandle() };
                    uint written;
                    bool ok = Native.WriteFile(_handle, pin.AddrOfPinnedObject(), (uint)buf.Length, out written, ref ov);
                    int err = ok ? 0 : Marshal.GetLastWin32Error();
                    if (!ok && err == 997)
                    {
                        if (_writeEvent.WaitOne(timeoutMs))
                        {
                            ok = Native.GetOverlappedResult(_handle, ref ov, out written, false);
                        }
                        else
                        {
                            Native.CancelIoEx(_handle, ref ov);
                            ok = Native.GetOverlappedResult(_handle, ref ov, out written, true);
                        }
                        if (!ok) err = Marshal.GetLastWin32Error();
                    }
                    if (!ok && allowFallback)
                    {
                        ok = Native.HidD_SetOutputReport(_handle, buf, (uint)buf.Length);
                        if (ok)
                        {
                            _useOutputReportFallback = true;
                            _writeMode = "HidD_SetOutputReport";
                            if (!_loggedFallback)
                            {
                                _loggedFallback = true;
                                AppLog.Warn("WriteFile failed (err=" + err + "); switched to HidD_SetOutputReport.");
                            }
                        }
                        else
                        {
                            AppLog.Error(string.Format("SendReport 0x{0:X2} failed (WriteFile err={1}, SetOutputReport err={2})",
                                payload[0], err, Marshal.GetLastWin32Error()));
                        }
                    }
                    return ok;
                }
                catch { return false; }
                finally { pin.Free(); }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            if (!_deviceLost)
            {
                try
                {
                    SendReport(new byte[] { 0x12, 0x00, 0x30 }, 40, allowFallback: false);
                    SendReport(new byte[] { 0x11, 0x00 }, 40, allowFallback: false);
                }
                catch { }
            }

            _running = false;
            _stopEvent.Set();
            bool joined = false;
            try { joined = !_readThread.IsAlive || _readThread.Join(500); } catch { }

            lock (_writeLock)
            {
                try { _handle.Dispose(); } catch { }
                try { _writeEvent.Dispose(); } catch { }
            }

            if (joined)
            {
                try { _stopEvent.Dispose(); } catch { }
            }
        }
    }

    internal static class HidHelper
    {
        public static List<string> FindWiimotePaths()
        {
            var result = new List<string>();
            Guid hidGuid;
            Native.HidD_GetHidGuid(out hidGuid);

            var devInfo = Native.SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, 0x12);
            if (devInfo.IsInvalid) return result;

            try
            {
                var iface = new Native.SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(Native.SP_DEVICE_INTERFACE_DATA)) };
                for (int i = 0; Native.SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, i, ref iface); i++)
                {
                    uint reqSize;
                    Native.SetupDiGetDeviceInterfaceDetail(devInfo, ref iface, IntPtr.Zero, 0, out reqSize, IntPtr.Zero);
                    if (reqSize <= 4) continue;

                    IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                    try
                    {
                        Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : (4 + Marshal.SystemDefaultCharSize));
                        if (Native.SetupDiGetDeviceInterfaceDetail(devInfo, ref iface, detailBuf, reqSize, out reqSize, IntPtr.Zero))
                        {
                            string path = Marshal.PtrToStringAuto(IntPtr.Add(detailBuf, 4));
                            using (var h = Native.CreateFile(path, (FileAccess)0, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero))
                            {
                                if (!h.IsInvalid)
                                {
                                    var attr = new Native.HIDD_ATTRIBUTES { Size = Marshal.SizeOf(typeof(Native.HIDD_ATTRIBUTES)) };
                                    if (Native.HidD_GetAttributes(h, out attr) && attr.VendorID == 0x057E && (attr.ProductID == 0x0306 || attr.ProductID == 0x0330))
                                        result.Add(path);
                                }
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(detailBuf); }
                }
            }
            finally { devInfo.Dispose(); }

            return result;
        }
    }

    internal static class BluetoothHelper
    {
        private static readonly Guid HidServiceGuid = new Guid("00001124-0000-1000-8000-00805F9B34FB");

        public static bool PairFirstWiimote(CancellationToken token, Action<string> log)
        {
            var radios = FindRadios();
            if (radios.Count == 0)
            {
                AppLog.Error("No Bluetooth radio found.");
                log("Error: No Bluetooth radio found. Make sure Bluetooth is ON.");
                return false;
            }

            AppLog.Info("Bluetooth scan active on " + radios.Count + " radio(s).");
            try
            {
                while (!token.IsCancellationRequested)
                {
                    foreach (var radio in radios)
                    {
                        var rInfo = Native.BLUETOOTH_RADIO_INFO.Create();
                        if (Native.BluetoothGetRadioInfo(radio, ref rInfo) != 0) continue;

                        var search = Native.BLUETOOTH_DEVICE_SEARCH_PARAMS.Create();
                        search.hRadio = radio.DangerousGetHandle();
                        search.fIssueInquiry = true;
                        search.fReturnUnknown = true;
                        search.fReturnConnected = true;
                        search.fReturnAuthenticated = true;
                        search.fReturnRemembered = false;
                        search.cTimeoutMultiplier = 2;

                        var dev = Native.BLUETOOTH_DEVICE_INFO.Create();
                        using (var find = Native.BluetoothFindFirstDevice(ref search, ref dev))
                        {
                            bool more = !find.IsInvalid;
                            while (more && !token.IsCancellationRequested)
                            {
                                if (!string.IsNullOrEmpty(dev.szName) && dev.szName.StartsWith("Nintendo RVL-CNT-01"))
                                {
                                    AppLog.Info("BT discovered: " + dev.szName);
                                    log("Found " + dev.szName + "! Authenticating...");

                                    uint auth = AuthenticateWithPin(radio, ref dev, rInfo.address);
                                    if (auth != 0 && !token.IsCancellationRequested)
                                        auth = AuthenticateWithPin(radio, ref dev, dev.Address);

                                    Guid hidGuid = HidServiceGuid;
                                    uint hid = Native.BluetoothSetServiceState(radio, ref dev, ref hidGuid, 1);
                                    if (hid == 87)
                                        hid = Native.BluetoothSetServiceState(IntPtr.Zero, ref dev, ref hidGuid, 1);

                                    AppLog.Info(string.Format("BT Pair result: auth=0x{0:X}, hid=0x{1:X}", auth, hid));
                                    if ((auth == 0 && (hid == 0 || hid == 87)) || hid == 0)
                                    {
                                        log("Paired with " + dev.szName + "! Connecting...");
                                        return true;
                                    }
                                    log(string.Format("Auth failed (0x{0:X}). Keep pressing Sync / 1+2...", auth));
                                }
                                more = Native.BluetoothFindNextDevice(find, ref dev);
                            }
                        }
                    }
                    Thread.Sleep(500);
                }
            }
            finally
            {
                foreach (var r in radios) r.Dispose();
            }

            AppLog.Info("Bluetooth pairing cancelled.");
            log("Sync cancelled.");
            return false;
        }

        private static uint AuthenticateWithPin(SafeObjectHandle radio, ref Native.BLUETOOTH_DEVICE_INFO dev, ulong pinAddress)
        {
            byte[] macBytes = BitConverter.GetBytes(pinAddress);
            byte[] pinBuf = new byte[16];
            for (int i = 0; i < 6; i++)
                pinBuf[i] = macBytes[BitConverter.IsLittleEndian ? i : (7 - i)];

            ulong devAddress = dev.Address;
            Native.PfnAuthenticationCallbackEx callback = (pvParam, pParams) =>
            {
                ulong remoteAddr = devAddress;
                if (pParams != IntPtr.Zero)
                    remoteAddr = (ulong)Marshal.ReadInt64(pParams, 8);

                var resp = new Native.BLUETOOTH_AUTHENTICATE_RESPONSE
                {
                    bthAddressRemote = remoteAddr,
                    authMethod = 1,
                    pin = pinBuf,
                    pinLength = 6,
                    unionPadding = new byte[15],
                    negativeResponse = 0
                };
                uint res = Native.BluetoothSendAuthenticationResponseEx(radio, ref resp);
                AppLog.Info(string.Format("BT SendAuthResponseEx: 0x{0:X}", res));
                return true;
            };

            SafeBtAuthRegHandle regHandle;
            uint regRes = Native.BluetoothRegisterForAuthenticationEx(ref dev, out regHandle, callback, IntPtr.Zero);
            if (regRes != 0)
            {
                AppLog.Warn(string.Format("BluetoothRegisterForAuthenticationEx failed: 0x{0:X}", regRes));
                regHandle?.Dispose();
                return regRes;
            }

            try
            {
                return Native.BluetoothAuthenticateDeviceEx(IntPtr.Zero, radio, ref dev, IntPtr.Zero, 0);
            }
            finally
            {
                regHandle.Dispose();
                GC.KeepAlive(callback);
            }
        }

        public static int RemoveAllWiimotes()
        {
            int removed = 0;
            var radios = FindRadios();
            try
            {
                foreach (var radio in radios)
                {
                    var search = Native.BLUETOOTH_DEVICE_SEARCH_PARAMS.Create();
                    search.hRadio = radio.DangerousGetHandle();
                    search.fReturnUnknown = true;
                    search.fReturnConnected = true;
                    search.fReturnRemembered = true;
                    search.fReturnAuthenticated = true;

                    var dev = Native.BLUETOOTH_DEVICE_INFO.Create();
                    using (var find = Native.BluetoothFindFirstDevice(ref search, ref dev))
                    {
                        bool more = !find.IsInvalid;
                        while (more)
                        {
                            if (!string.IsNullOrEmpty(dev.szName) && dev.szName.StartsWith("Nintendo RVL-CNT-01"))
                            {
                                uint res = Native.BluetoothRemoveDevice(ref dev.Address);
                                AppLog.Info(string.Format("Remove BT '{0}': 0x{1:X}", dev.szName, res));
                                if (res == 0) removed++;
                            }
                            more = Native.BluetoothFindNextDevice(find, ref dev);
                        }
                    }
                }
            }
            finally
            {
                foreach (var r in radios) r.Dispose();
            }
            return removed;
        }

        private static List<SafeObjectHandle> FindRadios()
        {
            var list = new List<SafeObjectHandle>();
            var p = Native.BLUETOOTH_FIND_RADIO_PARAMS.Create();
            SafeObjectHandle radio;
            using (var find = Native.BluetoothFindFirstRadio(ref p, out radio))
            {
                bool more = !find.IsInvalid && radio != null && !radio.IsInvalid;
                while (more)
                {
                    if (radio != null && !radio.IsInvalid) list.Add(radio);
                    more = Native.BluetoothFindNextRadio(find, out radio);
                }
                if (radio != null && !radio.IsInvalid) radio.Dispose();
            }
            return list;
        }
    }

    internal class SafeObjectHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeObjectHandle() : base(true) { }
        protected override bool ReleaseHandle() => Native.CloseHandle(handle);
    }

    internal class SafeDevInfoHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeDevInfoHandle() : base(true) { }
        protected override bool ReleaseHandle() => Native.SetupDiDestroyDeviceInfoList(handle);
    }

    internal class SafeBtRadioFindHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeBtRadioFindHandle() : base(true) { }
        protected override bool ReleaseHandle() => Native.BluetoothFindRadioClose(handle);
    }

    internal class SafeBtDeviceFindHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeBtDeviceFindHandle() : base(true) { }
        protected override bool ReleaseHandle() => Native.BluetoothFindDeviceClose(handle);
    }

    internal class SafeBtAuthRegHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeBtAuthRegHandle() : base(true) { }
        protected override bool ReleaseHandle() => Native.BluetoothUnregisterAuthentication(handle);
    }

    internal static class Native
    {
        public const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern SafeFileHandle CreateFile(string name, FileAccess access, FileShare share, IntPtr sec, FileMode mode, uint flags, IntPtr tmpl);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle hFile, IntPtr buf, uint toRead, out uint read, ref NativeOverlapped ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(SafeFileHandle hFile, IntPtr buf, uint toWrite, out uint written, ref NativeOverlapped ov);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetOverlappedResult(SafeFileHandle hFile, ref NativeOverlapped ov, out uint transferred, bool wait);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CancelIoEx(SafeFileHandle hFile, ref NativeOverlapped ov);

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid interfaceClassGuid;
            public int flags;
            public IntPtr reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern SafeDevInfoHandle SetupDiGetClassDevs(ref Guid classGuid, string enumerator, IntPtr hwnd, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInterfaces(SafeDevInfoHandle set, IntPtr devData, ref Guid guid, int idx, ref SP_DEVICE_INTERFACE_DATA ifaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInterfaceDetail(SafeDevInfoHandle set, ref SP_DEVICE_INTERFACE_DATA ifaceData, IntPtr detail, uint size, out uint reqSize, IntPtr devInfo);

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID; public ushort ProductID; public ushort VersionNumber; }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 27)] private ushort[] unused;
        }

        [DllImport("hid.dll", SetLastError = true)] public static extern void HidD_GetHidGuid(out Guid gHid);
        [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_GetAttributes(SafeFileHandle h, out HIDD_ATTRIBUTES attr);
        [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_SetOutputReport(SafeFileHandle h, byte[] buf, uint len);
        [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr ppd);
        [DllImport("hid.dll", SetLastError = true)] public static extern bool HidD_FreePreparsedData(IntPtr ppd);
        [DllImport("hid.dll")] public static extern int HidP_GetCaps(IntPtr ppd, out HIDP_CAPS caps);

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEMTIME { public short Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds; }

        [StructLayout(LayoutKind.Sequential)]
        public struct BLUETOOTH_FIND_RADIO_PARAMS
        {
            public uint dwSize;
            public static BLUETOOTH_FIND_RADIO_PARAMS Create() => new BLUETOOTH_FIND_RADIO_PARAMS { dwSize = (uint)Marshal.SizeOf(typeof(BLUETOOTH_FIND_RADIO_PARAMS)) };
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct BLUETOOTH_RADIO_INFO
        {
            public uint dwSize;
            public ulong address;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
            public uint ulClassOfDevice;
            public ushort lmpSubversion;
            public ushort manufacturer;
            public static BLUETOOTH_RADIO_INFO Create() => new BLUETOOTH_RADIO_INFO { dwSize = (uint)Marshal.SizeOf(typeof(BLUETOOTH_RADIO_INFO)) };
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            public uint dwSize;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
            [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
            public byte cTimeoutMultiplier;
            public IntPtr hRadio;
            public static BLUETOOTH_DEVICE_SEARCH_PARAMS Create() => new BLUETOOTH_DEVICE_SEARCH_PARAMS { dwSize = (uint)Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_SEARCH_PARAMS)) };
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct BLUETOOTH_DEVICE_INFO
        {
            public uint dwSize;
            public ulong Address;
            public uint ulClassofDevice;
            [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
            [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
            [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
            public SYSTEMTIME stLastSeen, stLastUsed;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
            public static BLUETOOTH_DEVICE_INFO Create() => new BLUETOOTH_DEVICE_INFO { dwSize = (uint)Marshal.SizeOf(typeof(BLUETOOTH_DEVICE_INFO)) };
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BLUETOOTH_AUTHENTICATE_RESPONSE
        {
            public ulong bthAddressRemote;
            public uint authMethod;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] pin;
            public byte pinLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 15)] public byte[] unionPadding;
            public byte negativeResponse;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate bool PfnAuthenticationCallbackEx(IntPtr pvParam, IntPtr pAuthCallbackParams);

        [DllImport("bthprops.cpl", SetLastError = true)] public static extern SafeBtRadioFindHandle BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS p, out SafeObjectHandle hRadio);
        [DllImport("bthprops.cpl", SetLastError = true)] public static extern bool BluetoothFindNextRadio(SafeBtRadioFindHandle hFind, out SafeObjectHandle hRadio);
        [DllImport("bthprops.cpl", SetLastError = true)] public static extern bool BluetoothFindRadioClose(IntPtr hFind);
        [DllImport("bthprops.cpl")] public static extern uint BluetoothGetRadioInfo(SafeObjectHandle hRadio, ref BLUETOOTH_RADIO_INFO pInfo);
        [DllImport("bthprops.cpl", SetLastError = true)] public static extern SafeBtDeviceFindHandle BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS p, ref BLUETOOTH_DEVICE_INFO dev);
        [DllImport("bthprops.cpl", SetLastError = true)] public static extern bool BluetoothFindNextDevice(SafeBtDeviceFindHandle hFind, ref BLUETOOTH_DEVICE_INFO dev);
        [DllImport("bthprops.cpl", SetLastError = true)] public static extern bool BluetoothFindDeviceClose(IntPtr hFind);

        [DllImport("bthprops.cpl", SetLastError = true)] public static extern uint BluetoothRegisterForAuthenticationEx(ref BLUETOOTH_DEVICE_INFO pbtdiIn, out SafeBtAuthRegHandle phRegHandle, PfnAuthenticationCallbackEx pfnCallback, IntPtr pvParam);
        [DllImport("bthprops.cpl", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool BluetoothUnregisterAuthentication(IntPtr hRegHandle);
        [DllImport("bthprops.cpl", SetLastError = true)] public static extern uint BluetoothAuthenticateDeviceEx(IntPtr hwndParentIn, SafeObjectHandle hRadioIn, ref BLUETOOTH_DEVICE_INFO pbtdiInout, IntPtr pbtOobData, uint authenticationRequirement);
        [DllImport("bthprops.cpl", SetLastError = true)] public static extern uint BluetoothSendAuthenticationResponseEx(SafeObjectHandle hRadioIn, ref BLUETOOTH_AUTHENTICATE_RESPONSE pauthResponse);

        [DllImport("bthprops.cpl")] public static extern uint BluetoothSetServiceState(SafeObjectHandle hRadio, ref BLUETOOTH_DEVICE_INFO dev, ref Guid guid, uint flags);
        [DllImport("bthprops.cpl")] public static extern uint BluetoothSetServiceState(IntPtr hRadio, ref BLUETOOTH_DEVICE_INFO dev, ref Guid guid, uint flags);
        [DllImport("bthprops.cpl")] public static extern uint BluetoothRemoveDevice(ref ulong addr);
    }
}