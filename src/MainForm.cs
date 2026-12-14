using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ThinkFanControl
{
    public sealed class MainForm : Form
    {
        // Win32 Shutdown & Power Broadcast messages
        private const int WM_QUERYENDSESSION = 0x0011;
        private const int WM_ENDSESSION      = 0x0016;
        private const int WM_POWERBROADCAST  = 0x0218;

        private const int PBT_APMSUSPEND           = 0x0004;
        private const int PBT_APMSTANDBY           = 0x0005;
        private const int PBT_APMRESUMESUSPEND     = 0x0007;
        private const int PBT_APMPOWERSTATUSCHANGE = 0x000A;
        private const int PBT_APMRESUMEAUTOMATIC   = 0x0012;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string pwszReason);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);

        private readonly ThinkPadEC _ec;
        private readonly AppConfig _config;
        private readonly System.Windows.Forms.Timer _pollTimer;

        private FanControlMode _mode;
        private int _lastSmartLevel = 1;
        private int _pendingSmartLevel = -1;
        private int _pendingSmartTicks = 0;
        private int _biosOverrideCount = 0;
        private int _consecutiveEcErrors = 0;
        private int _workerBusy = 0;
        private volatile bool _batteryLockoutActive = false;
        private volatile bool _reallyExiting = false;

        // UI Controls
        private Label _lblTempBig;
        private Label _lblTempSub;
        private Label _lblRpmBig;
        private Label _lblStateBig;
        private Label _lblBackend;
        private Label _lblPowerBadge;
        private Label _lblStatus;
        private TextBox _txtSensors;

        private Button _btnBios;
        private Button _btnSmart;
        private Button _btnManual;
        private Button _btnAnticheat;
        private Button _btnReconnect;

        private readonly Button[] _levelButtons = new Button[9]; // 0..7 + [8]=MAX(64)
        private static readonly int[] LevelValues = new int[] { 0, 1, 2, 3, 4, 5, 6, 7, 64 };

        private FanCurveControl _curveChart;
        private Button _btnPresetSilent;
        private Button _btnPresetBalanced;
        private Button _btnPresetGaming;
        private Button _btnHystCycle;
        private CheckBox _chkPauseLitssvc;

        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private ToolStripMenuItem _trayItemSmart;
        private ToolStripMenuItem _trayItemMan7;
        private ToolStripMenuItem _trayItemManMax;
        private EventWaitHandle _shutdownSignal;

        // ThinkPad Dark Palette
        private static readonly Color BgDark = Color.FromArgb(18, 18, 22);
        private static readonly Color CardDark = Color.FromArgb(30, 31, 37);
        private static readonly Color BorderDark = Color.FromArgb(52, 55, 65);
        private static readonly Color TextLight = Color.FromArgb(242, 242, 246);
        private static readonly Color TextMuted = Color.FromArgb(158, 163, 176);
        private static readonly Color ThinkRed = Color.FromArgb(226, 35, 26);
        private static readonly Color AccentGreen = Color.FromArgb(38, 182, 98);
        private static readonly Color AccentAmber = Color.FromArgb(232, 158, 28);
        private static readonly Color AccentBlue = Color.FromArgb(52, 130, 226);

        public MainForm(ThinkPadEC ec, AppConfig config)
        {
            _ec = ec;
            _config = config;
            _mode = _config.DefaultMode;

            InitializeUi();
            InitializeTray();
            StartShutdownListener();

            // Force handle creation early so WndProc always receives WM_QUERYENDSESSION / WM_POWERBROADCAST
            // even if minimized to System Tray.
            IntPtr forceHandle = Handle;

            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            _pollTimer = new System.Windows.Forms.Timer();
            _pollTimer.Interval = _config.PollIntervalMs;
            _pollTimer.Tick += OnPollTimerTick;

            // Initial immediate battery safety check before connecting
            EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), true);

            if (_mode == FanControlMode.Anticheat)
            {
                EnterAnticheatModeAsync();
            }
            else
            {
                ReconnectAsync(true);
            }
            _pollTimer.Start();
        }

        private void InitializeUi()
        {
            Text = "qFan (PawnIO)";
            ClientSize = new Size(510, 680);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgDark;
            ForeColor = TextLight;
            Font = new Font("Segoe UI", 9.2f);

            // Header
            Panel header = new Panel();
            header.SetBounds(0, 0, 510, 54);
            header.BackColor = Color.FromArgb(25, 25, 30);
            Controls.Add(header);

            Panel redBar = new Panel();
            redBar.SetBounds(0, 0, 5, 54);
            redBar.BackColor = ThinkRed;
            header.Controls.Add(redBar);

            Label lblTitle = new Label();
            lblTitle.Text = "qFan";
            lblTitle.Font = new Font("Segoe UI Bold", 14f);
            lblTitle.ForeColor = TextLight;
            lblTitle.SetBounds(16, 5, 58, 26);
            header.Controls.Add(lblTitle);

            Label lblSub = new Label();
            lblSub.Text = "ThinkPad Fan Controller";
            lblSub.Font = new Font("Segoe UI", 8.5f);
            lblSub.ForeColor = TextMuted;
            lblSub.SetBounds(76, 11, 145, 18);
            header.Controls.Add(lblSub);

            _lblPowerBadge = new Label();
            _lblPowerBadge.Text = "Energia: --";
            _lblPowerBadge.Font = new Font("Segoe UI Semibold", 8.2f);
            _lblPowerBadge.ForeColor = AccentGreen;
            _lblPowerBadge.TextAlign = ContentAlignment.MiddleRight;
            _lblPowerBadge.SetBounds(222, 11, 166, 18);
            header.Controls.Add(_lblPowerBadge);

            _lblBackend = new Label();
            _lblBackend.Text = "Backend: Conectando...";
            _lblBackend.Font = new Font("Segoe UI Semibold", 8.5f);
            _lblBackend.ForeColor = TextMuted;
            _lblBackend.SetBounds(17, 31, 372, 18);
            header.Controls.Add(_lblBackend);

            _btnReconnect = CreateFlatButton("Reconectar", 396, 12, 98, 30, CardDark);
            _btnReconnect.Click += delegate { ReconnectAsync(true); };
            header.Controls.Add(_btnReconnect);

            // Telemetry cards
            Panel cardTemp = CreateCard(16, 66, 152, 86);
            Controls.Add(cardTemp);
            AddCardHeader(cardTemp, "TEMP MAX");
            _lblTempBig = AddCardValue(cardTemp, "-- °C", ThinkRed);
            _lblTempSub = new Label();
            _lblTempSub.Text = "";
            _lblTempSub.Font = new Font("Segoe UI", 7.8f);
            _lblTempSub.ForeColor = TextMuted;
            _lblTempSub.SetBounds(12, 66, 128, 16);
            cardTemp.Controls.Add(_lblTempSub);

            Panel cardRpm = CreateCard(179, 66, 152, 86);
            Controls.Add(cardRpm);
            AddCardHeader(cardRpm, "VENTILADOR");
            _lblRpmBig = AddCardValue(cardRpm, "-- RPM", TextLight);

            Panel cardState = CreateCard(342, 66, 152, 86);
            Controls.Add(cardState);
            AddCardHeader(cardState, "REGISTRO 0x2F");
            _lblStateBig = AddCardValue(cardState, "--", AccentGreen);
            _lblStateBig.Font = new Font("Segoe UI Bold", 12.5f);

            // Mode & Direct Manual Level Buttons Card
            Panel cardMode = CreateCard(16, 162, 478, 124);
            Controls.Add(cardMode);
            AddCardHeader(cardMode, "MODO DE CONTROL Y NIVELES MANUALES DIRECTOS");

            _btnBios = CreateFlatButton("BIOS Auto", 12, 28, 106, 34, CardDark);
            _btnSmart = CreateFlatButton("Smart Curva", 125, 28, 112, 34, CardDark);
            _btnManual = CreateFlatButton("Manual", 244, 28, 100, 34, CardDark);
            _btnAnticheat = CreateFlatButton("Anticheat", 351, 28, 115, 34, CardDark);

            _btnBios.Click += delegate { SwitchModeUser(FanControlMode.Bios); };
            _btnSmart.Click += delegate { SwitchModeUser(FanControlMode.Smart); };
            _btnManual.Click += delegate { SwitchModeUser(FanControlMode.Manual); };
            _btnAnticheat.Click += delegate { SwitchModeUser(FanControlMode.Anticheat); };

            cardMode.Controls.Add(_btnBios);
            cardMode.Controls.Add(_btnSmart);
            cardMode.Controls.Add(_btnManual);
            cardMode.Controls.Add(_btnAnticheat);

            Label lblDirect = new Label();
            lblDirect.Text = "Nivel:";
            lblDirect.Font = new Font("Segoe UI Semibold", 8.8f);
            lblDirect.ForeColor = TextMuted;
            lblDirect.SetBounds(12, 81, 44, 22);
            cardMode.Controls.Add(lblDirect);

            int bx = 58;
            for (int i = 0; i < 9; i++)
            {
                int lvlVal = LevelValues[i];
                bool isMax = (lvlVal == 64);
                int bw = isMax ? 58 : 39;
                string txt = isMax ? "MAX" : lvlVal.ToString();

                Button b = CreateFlatButton(txt, bx, 75, bw, 33, CardDark);
                b.Font = new Font("Segoe UI Bold", 9f);
                b.Click += delegate(object s, EventArgs e)
                {
                    SelectManualLevelDirect(lvlVal);
                };
                _levelButtons[i] = b;
                cardMode.Controls.Add(b);
                bx += bw + 5;
            }

            // Interactive Smart Fan Curve Card
            Panel cardCurve = CreateCard(16, 296, 478, 222);
            Controls.Add(cardCurve);
            AddCardHeader(cardCurve, "CURVA SMART INTERACTIVA (ARRASTRA PUNTOS | CLIC DER: + / -)");

            _btnPresetSilent = CreateMiniButton("Silencioso", 12, 26, 82, 24);
            _btnPresetBalanced = CreateMiniButton("Equilibrado L490", 99, 26, 112, 24);
            _btnPresetGaming = CreateMiniButton("Gaming / Turbo", 216, 26, 106, 24);
            _btnHystCycle = CreateMiniButton("Histeresis: " + _config.HysteresisC + " °C", 352, 26, 114, 24);

            _btnPresetSilent.Click += delegate { ApplyPreset(AppConfig.CreateSilentPreset(), "Perfil Silencioso aplicado."); };
            _btnPresetBalanced.Click += delegate { ApplyPreset(AppConfig.CreateBalancedL490Preset(), "Perfil Equilibrado L490 aplicado."); };
            _btnPresetGaming.Click += delegate { ApplyPreset(AppConfig.CreateGamingTurboPreset(), "Perfil Gaming / Turbo aplicado."); };
            _btnHystCycle.Click += delegate
            {
                int nextH = (_config.HysteresisC == 2) ? 4 : ((_config.HysteresisC == 4) ? 6 : 2);
                _config.HysteresisC = nextH;
                _config.Save();
                _btnHystCycle.Text = "Histeresis: " + nextH + " °C";
                _curveChart.SetHysteresis(nextH);
            };

            cardCurve.Controls.Add(_btnPresetSilent);
            cardCurve.Controls.Add(_btnPresetBalanced);
            cardCurve.Controls.Add(_btnPresetGaming);
            cardCurve.Controls.Add(_btnHystCycle);

            _curveChart = new FanCurveControl();
            _curveChart.BackColor = CardDark;
            _curveChart.SetBounds(10, 54, 458, 160);
            _curveChart.SetCurve(_config.SmartCurve, _config.HysteresisC);
            _curveChart.CurveChanged += delegate
            {
                _config.Save();
                _pendingSmartLevel = -1;
                _pendingSmartTicks = 0;
                _lblStatus.Text = "Curva Smart guardada en qFan.ini.";
                if (_mode == FanControlMode.Smart) TriggerImmediatePoll();
            };
            cardCurve.Controls.Add(_curveChart);

            // Sensors Card
            Panel cardSensors = CreateCard(16, 526, 478, 102);
            Controls.Add(cardSensors);
            AddCardHeader(cardSensors, "SENSORES TERMICOS ACTIVOS DEL EC");

            _txtSensors = new TextBox();
            _txtSensors.Multiline = true;
            _txtSensors.ReadOnly = true;
            _txtSensors.BorderStyle = BorderStyle.None;
            _txtSensors.BackColor = CardDark;
            _txtSensors.ForeColor = TextLight;
            _txtSensors.Font = new Font("Consolas", 9.0f);
            _txtSensors.SetBounds(12, 24, 454, 72);
            _txtSensors.Text = "Conectando al Embedded Controller...";
            cardSensors.Controls.Add(_txtSensors);

            // Footer status + link
            _lblStatus = new Label();
            _lblStatus.Text = "Listo.";
            _lblStatus.ForeColor = TextMuted;
            _lblStatus.Font = new Font("Segoe UI", 8.5f);
            _lblStatus.SetBounds(16, 632, 478, 22);
            Controls.Add(_lblStatus);

            LinkLabel lnkPawnIO = new LinkLabel();
            lnkPawnIO.Text = "Driver PawnIO: pawnio.eu";
            lnkPawnIO.LinkColor = AccentBlue;
            lnkPawnIO.ActiveLinkColor = ThinkRed;
            lnkPawnIO.Font = new Font("Segoe UI", 8.3f);
            lnkPawnIO.SetBounds(16, 655, 175, 18);
            lnkPawnIO.LinkClicked += delegate
            {
                try { Process.Start("https://pawnio.eu/"); } catch { }
            };
            Controls.Add(lnkPawnIO);

            _chkPauseLitssvc = new CheckBox();
            _chkPauseLitssvc.Text = "Pausar Lenovo Thermal (LITSSVC) en Smart/Manual";
            _chkPauseLitssvc.Checked = _config.PauseLenovoThermalService;
            _chkPauseLitssvc.Font = new Font("Segoe UI", 8.2f);
            _chkPauseLitssvc.ForeColor = TextMuted;
            _chkPauseLitssvc.SetBounds(200, 653, 298, 20);
            _chkPauseLitssvc.CheckedChanged += delegate
            {
                _config.PauseLenovoThermalService = _chkPauseLitssvc.Checked;
                _config.Save();
                ThreadPool.QueueUserWorkItem(delegate { SyncLitssvcState(); });
            };
            Controls.Add(_chkPauseLitssvc);

            UpdateModeAndLevelButtons();
        }

        private Panel CreateCard(int x, int y, int w, int h)
        {
            Panel p = new Panel();
            p.SetBounds(x, y, w, h);
            p.BackColor = CardDark;
            p.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen pen = new Pen(BorderDark))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            return p;
        }

        private void AddCardHeader(Panel p, string text)
        {
            Label lbl = new Label();
            lbl.Text = text;
            lbl.Font = new Font("Segoe UI Semibold", 7.8f);
            lbl.ForeColor = TextMuted;
            lbl.SetBounds(12, 7, p.Width - 24, 15);
            p.Controls.Add(lbl);
        }

        private Label AddCardValue(Panel p, string text, Color color)
        {
            Label lbl = new Label();
            lbl.Text = text;
            lbl.Font = new Font("Segoe UI Bold", 16.5f);
            lbl.ForeColor = color;
            lbl.SetBounds(12, 26, p.Width - 24, 36);
            p.Controls.Add(lbl);
            return lbl;
        }

        private Button CreateFlatButton(string text, int x, int y, int w, int h, Color bg)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = BorderDark;
            b.FlatAppearance.BorderSize = 1;
            b.BackColor = bg;
            b.ForeColor = TextLight;
            b.Cursor = Cursors.Hand;
            return b;
        }

        private Button CreateMiniButton(string text, int x, int y, int w, int h)
        {
            Button b = CreateFlatButton(text, x, y, w, h, Color.FromArgb(40, 42, 50));
            b.Font = new Font("Segoe UI", 8f);
            return b;
        }

        private void InitializeTray()
        {
            _trayMenu = new ContextMenuStrip();
            _trayMenu.Items.Add("Mostrar qFan", null, delegate { RestoreFromTray(); });
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("Modo BIOS Auto", null, delegate { SwitchModeUser(FanControlMode.Bios); });
            _trayItemSmart = new ToolStripMenuItem("Modo Smart Curva", null, delegate { SwitchModeUser(FanControlMode.Smart); });
            _trayItemMan7 = new ToolStripMenuItem("Manual Nivel 7", null, delegate { SelectManualLevelDirect(7); });
            _trayItemManMax = new ToolStripMenuItem("Manual MAX (64)", null, delegate { SelectManualLevelDirect(64); });
            _trayMenu.Items.Add(_trayItemSmart);
            _trayMenu.Items.Add(_trayItemMan7);
            _trayMenu.Items.Add(_trayItemManMax);
            _trayMenu.Items.Add("Modo Anticheat (Descargar PawnIO)", null, delegate { SwitchModeUser(FanControlMode.Anticheat); });
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("Salir (Restaurar BIOS)", null, delegate
            {
                _reallyExiting = true;
                Close();
            });

            _trayIcon = new NotifyIcon();
            _trayIcon.Icon = SystemIcons.Application;
            _trayIcon.Text = "qFan (PawnIO)";
            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.Visible = true;
            _trayIcon.DoubleClick += delegate { RestoreFromTray(); };
        }

        private void ShowFailSafeAlert(string title, string message, ToolTipIcon icon)
        {
            _lblStatus.Text = message;
            _lblStatus.ForeColor = (icon == ToolTipIcon.Info) ? AccentGreen : ThinkRed;
            if (_trayIcon != null && _trayIcon.Visible)
            {
                try { _trayIcon.ShowBalloonTip(5000, title, message, icon); } catch { }
            }
        }

        private void StartShutdownListener()
        {
            try
            {
                bool created;
                _shutdownSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\qFan_Shutdown_Signal", out created);
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        if (_shutdownSignal != null && _shutdownSignal.WaitOne())
                        {
                            BeginInvokeUi(delegate
                            {
                                _reallyExiting = true;
                                Close();
                            });
                        }
                    }
                    catch { }
                });
            }
            catch { }
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        /// <summary>
        /// Evaluates battery & AC power state, locking/unlocking Manual & Smart controls
        /// and forcing BIOS Auto (0x80) immediately when battery <= LowBatteryThresholdPercent on DC power.
        /// </summary>
        private bool EvaluateBatteryLockoutOnUi(PowerSnapshot pwr, bool isStartup)
        {
            bool shouldLock = PowerMonitor.EvaluateBatteryLockout(
                pwr,
                _batteryLockoutActive,
                _config.LowBatteryThresholdPercent,
                _config.LowBatteryRecoveryPercent);

            if (pwr != null && pwr.QuerySucceeded)
            {
                if (shouldLock)
                {
                    _lblPowerBadge.Text = pwr.FormatSummary() + " [BLOQUEO]";
                    _lblPowerBadge.ForeColor = ThinkRed;
                }
                else
                {
                    _lblPowerBadge.Text = pwr.FormatSummary();
                    _lblPowerBadge.ForeColor = pwr.OnAcPower ? AccentGreen : AccentAmber;
                }
            }

            if (shouldLock && !_batteryLockoutActive)
            {
                _batteryLockoutActive = true;
                if (_mode == FanControlMode.Manual || _mode == FanControlMode.Smart)
                {
                    _mode = FanControlMode.Bios;
                }
                UpdateModeAndLevelButtons();

                string pctStr = (pwr != null && pwr.BatteryPercent >= 0) ? (pwr.BatteryPercent + "%") : "critica";
                string msg = string.Format(
                    "FAIL-SAFE BATERIA BAJA ({0} sin AC): Ventilador forzado a BIOS Auto (0x80). Conecta el cargador o supera {1}%.",
                    pctStr, _config.LowBatteryRecoveryPercent);
                ShowFailSafeAlert("qFan - Fail-Safe de Bateria Baja", msg, ToolTipIcon.Warning);

                // Immediately push 0x80 to EC in background/fast path
                ThreadPool.QueueUserWorkItem(delegate
                {
                    _ec.EmergencyRestoreBiosFast(false);
                    RestoreLitssvcIfStopped();
                });
            }
            else if (!shouldLock && _batteryLockoutActive)
            {
                _batteryLockoutActive = false;
                UpdateModeAndLevelButtons();
                if (!isStartup)
                {
                    ShowFailSafeAlert(
                        "qFan - Energia Segura",
                        "Cargador conectado o bateria sobre umbral seguro: modos Smart y Manual habilitados.",
                        ToolTipIcon.Info);
                }
            }

            return _batteryLockoutActive;
        }

        private void ApplyPreset(List<FanCurveStep> preset, string msg)
        {
            if (_batteryLockoutActive)
            {
                ShowFailSafeAlert(
                    "qFan - Bloqueado por Bateria Baja",
                    "Conecta el cargador o supera " + _config.LowBatteryRecoveryPercent + "% para activar curvas personalizadas.",
                    ToolTipIcon.Warning);
                return;
            }

            _config.SmartCurve = preset;
            _config.Save();
            _curveChart.SetCurve(_config.SmartCurve, _config.HysteresisC);
            _pendingSmartLevel = -1;
            _pendingSmartTicks = 0;
            _lblStatus.ForeColor = TextMuted;
            _lblStatus.Text = msg;
            if (_mode != FanControlMode.Smart)
            {
                SwitchModeUser(FanControlMode.Smart);
            }
            else
            {
                TriggerImmediatePoll();
            }
        }

        private void SelectManualLevelDirect(int level)
        {
            if (EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), false))
            {
                ShowFailSafeAlert(
                    "qFan - Bloqueado por Bateria Baja",
                    "Modo Manual deshabilitado con bateria <= " + _config.LowBatteryThresholdPercent + "% sin cargador.",
                    ToolTipIcon.Warning);
                return;
            }

            _config.ManualLevel = level;
            _mode = FanControlMode.Manual;
            _config.DefaultMode = FanControlMode.Manual;
            _config.Save();
            UpdateModeAndLevelButtons();

            string desc = (level == 64) ? "MAX (64 Disengaged)" : ("Nivel " + level);
            _lblStatus.ForeColor = TextMuted;
            _lblStatus.Text = "Aplicando Manual " + desc + "...";

            ThreadPool.QueueUserWorkItem(delegate
            {
                while (Interlocked.CompareExchange(ref _workerBusy, 1, 0) != 0)
                {
                    Thread.Sleep(20);
                }
                try
                {
                    if (!_ec.IsConnected)
                    {
                        if (!_ec.Connect(true))
                        {
                            BeginInvokeUi(delegate { ShowDisconnectedState(_ec.LastError); });
                            return;
                        }
                    }
                    SyncLitssvcState();
                    bool ok = _ec.SetManualLevelImmediate(level);
                    EcSnapshot snap = _ec.ReadSnapshot();
                    BeginInvokeUi(delegate
                    {
                        _lblBackend.Text = "Backend: " + _ec.ActiveBackend;
                        _lblBackend.ForeColor = AccentGreen;
                        if (ok)
                        {
                            _lblStatus.ForeColor = TextMuted;
                            _lblStatus.Text = "Manual fijado en " + desc + (level == 64 ? " (0x40 Disengaged - toma ~5-15s acelerar al 100%)." : ".");
                        }
                        else
                        {
                            _lblStatus.ForeColor = ThinkRed;
                            _lblStatus.Text = _ec.LastError ?? "No se pudo confirmar escritura en 0x2F.";
                        }
                        if (snap.Valid) RenderSnapshot(snap);
                    });
                }
                catch
                {
                    _ec.EmergencyRestoreBiosFast(false);
                    RestoreLitssvcIfStopped();
                }
                finally
                {
                    Interlocked.Exchange(ref _workerBusy, 0);
                }
            });
        }

        private void SwitchModeUser(FanControlMode newMode)
        {
            if ((newMode == FanControlMode.Manual || newMode == FanControlMode.Smart) &&
                EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), false))
            {
                ShowFailSafeAlert(
                    "qFan - Bloqueado por Bateria Baja",
                    "No se permite salir de BIOS Auto con bateria baja sin cargador AC.",
                    ToolTipIcon.Warning);
                return;
            }

            _mode = newMode;
            _config.DefaultMode = newMode;
            _config.Save();
            _pendingSmartLevel = -1;
            _pendingSmartTicks = 0;
            _lblStatus.ForeColor = TextMuted;
            UpdateModeAndLevelButtons();

            if (newMode == FanControlMode.Anticheat)
            {
                EnterAnticheatModeAsync();
                return;
            }

            if (!_ec.IsConnected)
            {
                ReconnectAsync(true);
                return;
            }

            TriggerImmediatePoll();
        }

        private void UpdateModeAndLevelButtons()
        {
            bool allowCustom = !_batteryLockoutActive;

            _btnSmart.Enabled = allowCustom;
            _btnManual.Enabled = allowCustom;
            _btnPresetSilent.Enabled = allowCustom;
            _btnPresetBalanced.Enabled = allowCustom;
            _btnPresetGaming.Enabled = allowCustom;

            if (_trayItemSmart != null) _trayItemSmart.Enabled = allowCustom;
            if (_trayItemMan7 != null) _trayItemMan7.Enabled = allowCustom;
            if (_trayItemManMax != null) _trayItemManMax.Enabled = allowCustom;

            _btnBios.BackColor = (_mode == FanControlMode.Bios) ? AccentGreen : CardDark;
            _btnSmart.BackColor = (_mode == FanControlMode.Smart && allowCustom) ? ThinkRed : CardDark;
            _btnManual.BackColor = (_mode == FanControlMode.Manual && allowCustom) ? AccentAmber : CardDark;
            _btnAnticheat.BackColor = (_mode == FanControlMode.Anticheat) ? AccentBlue : CardDark;

            for (int i = 0; i < _levelButtons.Length; i++)
            {
                if (_levelButtons[i] == null) continue;
                _levelButtons[i].Enabled = allowCustom;
                bool sel = (allowCustom && _mode == FanControlMode.Manual && _config.ManualLevel == LevelValues[i]);
                if (sel)
                {
                    _levelButtons[i].BackColor = (LevelValues[i] == 64) ? ThinkRed : AccentAmber;
                    _levelButtons[i].ForeColor = Color.Black;
                }
                else
                {
                    _levelButtons[i].BackColor = (LevelValues[i] == 64) ? Color.FromArgb(65, 22, 22) : Color.FromArgb(40, 42, 50);
                    _levelButtons[i].ForeColor = allowCustom ? TextLight : Color.FromArgb(100, 100, 110);
                }
            }
        }

        private void ReconnectAsync(bool autoStartDriver)
        {
            _lblBackend.Text = "Backend: Conectando...";
            _lblBackend.ForeColor = TextMuted;

            ThreadPool.QueueUserWorkItem(delegate
            {
                while (Interlocked.CompareExchange(ref _workerBusy, 1, 0) != 0)
                {
                    Thread.Sleep(20);
                }
                try
                {
                    SyncLitssvcState();
                    bool ok = _ec.Connect(autoStartDriver);
                    EcSnapshot snap = ok ? _ec.ReadSnapshot() : new EcSnapshot();
                    BeginInvokeUi(delegate
                    {
                        if (ok)
                        {
                            _consecutiveEcErrors = 0;
                            _lblBackend.Text = "Backend: " + _ec.ActiveBackend;
                            _lblBackend.ForeColor = AccentGreen;
                            _txtSensors.Text = "Conectado a " + _ec.ActiveBackend + ". Leyendo sensores del EC...";
                            if (!_batteryLockoutActive)
                            {
                                _lblStatus.ForeColor = TextMuted;
                                _lblStatus.Text = "Conectado al EC de ThinkPad correctamente.";
                            }
                            if (snap.Valid)
                            {
                                RenderSnapshot(snap);
                            }
                            else if (_ec.LastError != null)
                            {
                                _lblStatus.Text = _ec.LastError;
                            }
                        }
                        else
                        {
                            ShowDisconnectedState(_ec.LastError);
                        }
                    });
                }
                finally
                {
                    Interlocked.Exchange(ref _workerBusy, 0);
                }
            });
        }

        private void EnterAnticheatModeAsync()
        {
            _lblBackend.Text = "Backend: Descargando PawnIO...";
            _lblBackend.ForeColor = AccentBlue;

            ThreadPool.QueueUserWorkItem(delegate
            {
                while (Interlocked.CompareExchange(ref _workerBusy, 1, 0) != 0)
                {
                    Thread.Sleep(20);
                }
                try
                {
                    _ec.Disconnect(true, true);
                    RestoreLitssvcIfStopped();
                    bool stillRunning = PawnIODriver.IsDriverRunning();

                    BeginInvokeUi(delegate
                    {
                        _lblBackend.Text = stillRunning
                            ? "Backend: Handle cerrado (otro programa usa PawnIO)"
                            : "Backend: PawnIO detenido / descargado (Modo Anticheat)";
                        _lblBackend.ForeColor = AccentBlue;
                        _lblTempBig.Text = "-- °C";
                        _lblTempSub.Text = "";
                        _lblRpmBig.Text = "-- RPM";
                        _lblStateBig.Text = "BIOS Auto";
                        _lblStateBig.ForeColor = AccentBlue;
                        _curveChart.UpdateLiveTelemetry(0, 0x80);
                        _lblStatus.ForeColor = TextMuted;
                        _lblStatus.Text = "Modo Anticheat activo: ventilador en BIOS Auto y driver PawnIO detenido.";
                        _txtSensors.Text =
                            "MODO ANTICHEAT (VANGUARD / FACEIT) ACTIVO\r\n" +
                            "- Ventilador devuelto a BIOS Auto (0x80) y servicio PawnIO detenido.\r\n" +
                            "- Al elegir 'Smart Curva' o 'Manual', qFan reiniciara PawnIO solo.";
                        _trayIcon.Text = "qFan - Modo Anticheat (BIOS Auto)";
                    });
                }
                finally
                {
                    Interlocked.Exchange(ref _workerBusy, 0);
                }
            });
        }

        private void ShowDisconnectedState(string errorMsg)
        {
            _lblBackend.Text = "Backend: Desconectado (PawnIO no activo)";
            _lblBackend.ForeColor = AccentAmber;
            _lblTempBig.Text = "-- °C";
            _lblTempSub.Text = "";
            _lblRpmBig.Text = "-- RPM";
            _lblStateBig.Text = "--";
            _curveChart.UpdateLiveTelemetry(0, 0x80);
            _lblStatus.ForeColor = AccentAmber;
            _lblStatus.Text = errorMsg ?? "Driver PawnIO no detectado. Se reconectara automaticamente cuando este activo.";
            _txtSensors.Text =
                "Driver PawnIO detenido o no instalado.\r\n" +
                "- Pulsa 'Reconectar' para iniciar el servicio PawnIO, o ejecuta Instalar_qFan.bat.\r\n" +
                "- qFan detectara automaticamente apenas el driver vuelva a estar activo.";
        }

        private void TriggerImmediatePoll()
        {
            OnPollTimerTick(this, EventArgs.Empty);
        }

        private void OnPollTimerTick(object sender, EventArgs e)
        {
            // Always refresh battery status & lockout on UI timer even if EC is busy/disconnected
            PowerSnapshot pwr = PowerMonitor.ReadStatus();
            EvaluateBatteryLockoutOnUi(pwr, false);

            if (_mode == FanControlMode.Anticheat) return;
            if (Interlocked.CompareExchange(ref _workerBusy, 1, 0) != 0) return;

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    PollWorkerCycle();
                }
                catch (Exception ex)
                {
                    // Emergency fail-safe on any unexpected worker exception
                    _ec.EmergencyRestoreBiosFast(false);
                    RestoreLitssvcIfStopped();
                    BeginInvokeUi(delegate
                    {
                        _mode = FanControlMode.Bios;
                        UpdateModeAndLevelButtons();
                        ShowFailSafeAlert(
                            "qFan - Fail-Safe por Excepcion",
                            "Excepcion en hilo EC (ventilador devuelto a BIOS Auto 0x80): " + ex.Message,
                            ToolTipIcon.Error);
                    });
                }
                finally
                {
                    Interlocked.Exchange(ref _workerBusy, 0);
                }
            });
        }

        private void SyncLitssvcState()
        {
            bool shouldPause = !_batteryLockoutActive &&
                               _config.PauseLenovoThermalService &&
                               (_mode == FanControlMode.Smart || _mode == FanControlMode.Manual);
            if (shouldPause)
            {
                if (PawnIODriver.GetNamedServiceState("LITSSVC") == 4)
                {
                    if (PawnIODriver.TryStopNamedService("LITSSVC"))
                    {
                        Program.LitssvcStoppedByQFan = true;
                    }
                }
            }
            else
            {
                RestoreLitssvcIfStopped();
            }
        }

        private void RestoreLitssvcIfStopped()
        {
            if (Program.LitssvcStoppedByQFan)
            {
                PawnIODriver.TryStartNamedService("LITSSVC");
                Program.LitssvcStoppedByQFan = false;
            }
        }

        private void TriggerConsecutiveEcErrorFailSafe(string detail)
        {
            _ec.EmergencyRestoreBiosFast(false);
            RestoreLitssvcIfStopped();
            _consecutiveEcErrors = 0;

            BeginInvokeUi(delegate
            {
                if (_mode != FanControlMode.Bios)
                {
                    _mode = FanControlMode.Bios;
                    UpdateModeAndLevelButtons();
                }
                ShowFailSafeAlert(
                    "qFan - Fail-Safe de Comunicacion EC",
                    "Errores consecutivos en EC (" + detail + "). Ventilador restaurado a BIOS Auto (0x80).",
                    ToolTipIcon.Error);
            });
        }

        private void PollWorkerCycle()
        {
            SyncLitssvcState();

            if (!_ec.IsConnected)
            {
                if (PawnIODriver.IsDriverInstalled())
                {
                    if (_ec.Connect(true))
                    {
                        _consecutiveEcErrors = 0;
                        EcSnapshot firstSnap = _ec.ReadSnapshot();
                        BeginInvokeUi(delegate
                        {
                            _lblBackend.Text = "Backend: " + _ec.ActiveBackend;
                            _lblBackend.ForeColor = AccentGreen;
                            if (!_batteryLockoutActive)
                            {
                                _lblStatus.ForeColor = TextMuted;
                                _lblStatus.Text = "Driver PawnIO detectado y reconectado automaticamente.";
                            }
                            if (firstSnap.Valid) RenderSnapshot(firstSnap);
                        });
                    }
                }
                return;
            }

            EcSnapshot snap = _ec.ReadSnapshot();
            if (snap.DriverLost || !_ec.IsConnected)
            {
                string err = _ec.LastError;
                RestoreLitssvcIfStopped();
                BeginInvokeUi(delegate { ShowDisconnectedState(err); });
                return;
            }

            if (!snap.Valid)
            {
                _consecutiveEcErrors++;
                string readErr = _ec.LastError ?? "Error de lectura EC";
                if (_consecutiveEcErrors >= _config.MaxConsecutiveEcErrors &&
                    (_mode == FanControlMode.Manual || _mode == FanControlMode.Smart))
                {
                    TriggerConsecutiveEcErrorFailSafe(readErr);
                }
                else
                {
                    BeginInvokeUi(delegate { _lblStatus.Text = readErr; });
                }
                return;
            }

            _consecutiveEcErrors = 0;

            // Enforce battery lockout at worker level as defense-in-depth
            if (_batteryLockoutActive && _mode != FanControlMode.Bios)
            {
                _mode = FanControlMode.Bios;
            }

            string statusWarn = null;
            string thermalFailSafeMsg = null;
            bool biosOverrode = false;
            bool writeSucceeded = true;

            // 1. Two-stage permanent Thermal Fail-Safe (exits Manual/Smart permanently -> BIOS Auto 0x80!)
            if ((_mode == FanControlMode.Manual || _mode == FanControlMode.Smart) &&
                snap.MaxTempC >= _config.EmergencyBiosTempC)
            {
                _mode = FanControlMode.Bios;
                _ec.SetBiosAuto();
                RestoreLitssvcIfStopped();
                snap = _ec.ReadSnapshot();
                thermalFailSafeMsg = string.Format(
                    "FAIL-SAFE TERMICO CRITICO ({0} °C >= {1} °C): Control devuelto permanentemente a BIOS Auto (0x80).",
                    snap.MaxTempC, _config.EmergencyBiosTempC);
            }
            else if (_mode == FanControlMode.Manual &&
                     _config.ManualLevel < 7 &&
                     snap.MaxTempC >= _config.ManualSafeTempC)
            {
                int prevManLvl = _config.ManualLevel;
                _mode = FanControlMode.Bios;
                _ec.SetBiosAuto();
                RestoreLitssvcIfStopped();
                snap = _ec.ReadSnapshot();
                thermalFailSafeMsg = string.Format(
                    "FAIL-SAFE TERMICO MANUAL ({0} °C >= {1} °C en Nivel {2}): Modo Manual cancelado -> BIOS Auto (0x80).",
                    snap.MaxTempC, _config.ManualSafeTempC, prevManLvl);
            }
            else if (_mode == FanControlMode.Bios)
            {
                if ((snap.FanControlByte & 0x80) == 0)
                {
                    writeSucceeded = _ec.SetBiosAuto();
                    snap = _ec.ReadSnapshot();
                }
            }
            else if (_mode == FanControlMode.Manual)
            {
                writeSucceeded = _ec.EnsureFanLevel(_config.ManualLevel, snap.FanControlByte, out biosOverrode);
                snap = _ec.ReadSnapshot();
            }
            else if (_mode == FanControlMode.Smart && snap.MaxTempC > 0)
            {
                int target = _config.EvaluateSmartLevel(snap.MaxTempC, _lastSmartLevel);
                if (target != _lastSmartLevel)
                {
                    if (target == _pendingSmartLevel)
                    {
                        _pendingSmartTicks++;
                    }
                    else
                    {
                        _pendingSmartLevel = target;
                        _pendingSmartTicks = 1;
                    }

                    int needed = (AppConfig.LevelToOrder(target) > AppConfig.LevelToOrder(_lastSmartLevel)) ? 1 : 2;
                    if (_pendingSmartTicks >= needed)
                    {
                        _lastSmartLevel = target;
                        _pendingSmartLevel = -1;
                        _pendingSmartTicks = 0;
                    }
                }
                else
                {
                    _pendingSmartLevel = -1;
                    _pendingSmartTicks = 0;
                }

                writeSucceeded = _ec.EnsureFanLevel(_lastSmartLevel, snap.FanControlByte, out biosOverrode);
                snap = _ec.ReadSnapshot();
            }

            if (!writeSucceeded)
            {
                _consecutiveEcErrors++;
                if (_consecutiveEcErrors >= _config.MaxConsecutiveEcErrors)
                {
                    TriggerConsecutiveEcErrorFailSafe(_ec.LastError ?? "Fallo escritura 0x2F");
                    return;
                }
            }

            if (biosOverrode)
            {
                _biosOverrideCount++;
                if (_biosOverrideCount >= 2)
                {
                    statusWarn = "Aviso: Lenovo Thermal Service (LITSSVC) intento reiniciar 0x2F; qFan lo reaplico.";
                }
            }
            else
            {
                _biosOverrideCount = 0;
            }

            BeginInvokeUi(delegate
            {
                if (thermalFailSafeMsg != null)
                {
                    UpdateModeAndLevelButtons();
                    ShowFailSafeAlert("qFan - Proteccion Termica Activada", thermalFailSafeMsg, ToolTipIcon.Warning);
                }
                if (snap.Valid) RenderSnapshot(snap);
                if (statusWarn != null && thermalFailSafeMsg == null && !_batteryLockoutActive)
                {
                    _lblStatus.ForeColor = AccentAmber;
                    _lblStatus.Text = statusWarn;
                }
            });
        }

        private void RenderSnapshot(EcSnapshot snap)
        {
            _lblTempBig.Text = snap.MaxTempC + " °C";
            _lblTempBig.ForeColor = (snap.MaxTempC >= 80) ? ThinkRed : ((snap.MaxTempC >= 65) ? AccentAmber : AccentGreen);
            _lblTempSub.Text = string.IsNullOrEmpty(snap.MaxSensorName) ? "" : ("Sensor max: " + snap.MaxSensorName + " | EC rev " + snap.EcRevision);

            _lblRpmBig.Text = snap.FanRpm + " RPM";
            _lblStateBig.Text = ThinkPadEC.DescribeFanByte(snap.FanControlByte);
            _lblStateBig.ForeColor = ((snap.FanControlByte & 0x80) != 0) ? AccentGreen : TextLight;

            _curveChart.UpdateLiveTelemetry(snap.MaxTempC, snap.FanControlByte);

            StringBuilder sb = new StringBuilder();
            int col = 0;
            foreach (KeyValuePair<string, int> kv in snap.Sensors)
            {
                sb.AppendFormat("{0,-5}: {1,3} °C    ", kv.Key, kv.Value);
                col++;
                if (col % 4 == 0) sb.AppendLine();
            }
            if (col % 4 != 0) sb.AppendLine();
            sb.AppendFormat("0x2F = 0x{0:X2} ({1}) | Modo: {2} | Limites: Man {3}°C / Crit {4}°C / Bat {5}%",
                snap.FanControlByte,
                ThinkPadEC.DescribeFanByte(snap.FanControlByte),
                _mode,
                _config.ManualSafeTempC,
                _config.EmergencyBiosTempC,
                _config.LowBatteryThresholdPercent);
            _txtSensors.Text = sb.ToString();

            string trayText = string.Format("qFan: {0} C | {1} RPM ({2})",
                snap.MaxTempC, snap.FanRpm, ThinkPadEC.DescribeFanByte(snap.FanControlByte));
            _trayIcon.Text = trayText.Length > 63 ? trayText.Substring(0, 63) : trayText;
        }

        private void BeginInvokeUi(MethodInvoker action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); } catch { }
        }

        /// <summary>
        /// Direct Win32 message interception for guaranteed BIOS Auto (0x80) restoration
        /// on shutdown, logoff, reboot, suspend, hibernate, and instant AC/battery transitions.
        /// </summary>
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_QUERYENDSESSION)
            {
                try { ShutdownBlockReasonCreate(Handle, "Restaurando ventilador ThinkPad a BIOS Auto (0x80)..."); } catch { }
                try
                {
                    _reallyExiting = true;
                    if (_pollTimer != null) _pollTimer.Stop();
                    _ec.EmergencyRestoreBiosFast(false);
                    RestoreLitssvcIfStopped();
                }
                finally
                {
                    try { ShutdownBlockReasonDestroy(Handle); } catch { }
                }
                base.WndProc(ref m);
                return;
            }

            if (m.Msg == WM_ENDSESSION)
            {
                if (m.WParam != IntPtr.Zero)
                {
                    _reallyExiting = true;
                    if (_pollTimer != null) _pollTimer.Stop();
                    _ec.EmergencyRestoreBiosFast(true);
                    RestoreLitssvcIfStopped();
                    try { ShutdownBlockReasonDestroy(Handle); } catch { }
                }
                base.WndProc(ref m);
                return;
            }

            if (m.Msg == WM_POWERBROADCAST)
            {
                int evt = m.WParam.ToInt32();
                if (evt == PBT_APMSUSPEND || evt == PBT_APMSTANDBY)
                {
                    if (_pollTimer != null) _pollTimer.Stop();
                    _ec.EmergencyRestoreBiosFast(false);
                    RestoreLitssvcIfStopped();
                }
                else if (evt == PBT_APMPOWERSTATUSCHANGE)
                {
                    EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), false);
                }
                else if (evt == PBT_APMRESUMEAUTOMATIC || evt == PBT_APMRESUMESUSPEND)
                {
                    EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), false);
                    if (_pollTimer != null && !_pollTimer.Enabled) _pollTimer.Start();
                    if (_mode != FanControlMode.Anticheat)
                    {
                        ReconnectAsync(true);
                    }
                }
            }

            base.WndProc(ref m);
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                _ec.EmergencyRestoreBiosFast(false);
                RestoreLitssvcIfStopped();
            }
            else if (e.Mode == PowerModes.StatusChange)
            {
                EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), false);
            }
            else if (e.Mode == PowerModes.Resume)
            {
                EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), false);
                if (_mode != FanControlMode.Anticheat)
                {
                    ReconnectAsync(true);
                }
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized)
            {
                Hide();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            bool isOsShutdownOrKill =
                (e.CloseReason == CloseReason.WindowsShutDown) ||
                (e.CloseReason == CloseReason.TaskManagerClosing) ||
                (e.CloseReason == CloseReason.ApplicationExitCall);

            if (!_reallyExiting && !isOsShutdownOrKill && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }

            _pollTimer.Stop();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            if (_shutdownSignal != null)
            {
                try { _shutdownSignal.Set(); _shutdownSignal.Dispose(); } catch { }
                _shutdownSignal = null;
            }

            if (isOsShutdownOrKill)
            {
                _ec.EmergencyRestoreBiosFast(true);
            }
            else
            {
                _ec.Disconnect(true, false);
            }
            RestoreLitssvcIfStopped();
            base.OnFormClosing(e);
        }
    }
}
