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
        private const int PBT_POWERSETTINGCHANGE   = 0x8013;

        private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

        private static readonly Guid GUID_CONSOLE_DISPLAY_STATE = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");
        private static readonly Guid GUID_LIDSWITCH_STATE_CHANGE = new Guid("ba3e0f4d-b817-4094-a2d1-d56379e6a0f3");

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct POWERBROADCAST_SETTING
        {
            public Guid PowerSetting;
            public uint DataLength;
            public byte Data;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string pwszReason);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid PowerSettingGuid, int Flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterPowerSettingNotification(IntPtr Handle);

        private readonly ThinkPadEC _ec;
        private readonly AppConfig _config;
        private readonly System.Windows.Forms.Timer _pollTimer;

        private IntPtr _hNotifyDisplay = IntPtr.Zero;
        private IntPtr _hNotifyLid = IntPtr.Zero;

        private FanControlMode _mode;
        private int _lastSmartLevel = 1;
        private int _pendingSmartLevel = -1;
        private int _pendingSmartTicks = 0;
        private int _biosOverrideCount = 0;
        private int _consecutiveEcErrors = 0;
        private int _workerBusy = 0;

        private volatile bool _batteryLockoutActive = false;
        private volatile bool _isDisplayOff = false;
        private volatile bool _isLidClosed = false;
        private volatile bool _displaySleepPaused = false;
        private volatile bool _reallyExiting = false;
        private readonly bool _startMinimized;
        private bool _allowInitialShow = false;
        private bool _suppressStartupToggle = false;

        // UI Controls
        private Label _lblModelSub;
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
        private Button _btnTurbo;
        private Button _btnAnticheat;
        private Button _btnReconnect;

        private readonly Button[] _levelButtons = new Button[9]; // 0..7 + [8]=TURBO(64)
        private static readonly int[] LevelValues = new int[] { 0, 1, 2, 3, 4, 5, 6, 7, 64 };

        private FanCurveControl _curveChart;
        private Button _btnPresetSilent;
        private Button _btnPresetBalanced;
        private Button _btnPresetGaming;
        private Button _btnHystCycle;
        private CheckBox _chkPauseLitssvc;
        private CheckBox _chkBiosOnDisplayOff;
        private CheckBox _chkStartWithWindows;

        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private ToolStripMenuItem _trayItemSmart;
        private ToolStripMenuItem _trayItemMan7;
        private ToolStripMenuItem _trayItemTurbo;
        private EventWaitHandle _shutdownSignal;

        // Palette
        private static readonly Color BgDark = Color.FromArgb(18, 18, 22);
        private static readonly Color CardDark = Color.FromArgb(30, 31, 37);
        private static readonly Color BorderDark = Color.FromArgb(52, 55, 65);
        private static readonly Color TextLight = Color.FromArgb(242, 242, 246);
        private static readonly Color TextMuted = Color.FromArgb(158, 163, 176);
        private static readonly Color ThinkRed = Color.FromArgb(226, 35, 26);
        private static readonly Color TurboOrange = Color.FromArgb(255, 69, 0);
        private static readonly Color AccentGreen = Color.FromArgb(38, 182, 98);
        private static readonly Color AccentAmber = Color.FromArgb(232, 158, 28);
        private static readonly Color AccentBlue = Color.FromArgb(52, 130, 226);

        public MainForm(ThinkPadEC ec, AppConfig config, bool startMinimized)
        {
            _ec = ec;
            _config = config;
            _startMinimized = startMinimized;
            _allowInitialShow = !startMinimized;
            _mode = _config.DefaultMode;

            if (!_ec.Profile.AllowThinkPadEcWrite)
            {
                _mode = FanControlMode.Bios;
            }

            InitializeUi();
            InitializeTray();
            StartShutdownListener();

            // Force HWND creation early & register Modern Standby display/lid notifications
            IntPtr hwnd = Handle;
            RegisterModernStandbyNotifications(hwnd);

            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            _pollTimer = new System.Windows.Forms.Timer();
            _pollTimer.Interval = _config.PollIntervalMs;
            _pollTimer.Tick += OnPollTimerTick;

            EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), true);
            UpdateModeAndLevelButtons();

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

        private void RegisterModernStandbyNotifications(IntPtr hwnd)
        {
            try
            {
                Guid gDisp = GUID_CONSOLE_DISPLAY_STATE;
                _hNotifyDisplay = RegisterPowerSettingNotification(hwnd, ref gDisp, DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            catch { }

            try
            {
                Guid gLid = GUID_LIDSWITCH_STATE_CHANGE;
                _hNotifyLid = RegisterPowerSettingNotification(hwnd, ref gLid, DEVICE_NOTIFY_WINDOW_HANDLE);
            }
            catch { }
        }

        private void UnregisterModernStandbyNotifications()
        {
            if (_hNotifyDisplay != IntPtr.Zero)
            {
                try { UnregisterPowerSettingNotification(_hNotifyDisplay); } catch { }
                _hNotifyDisplay = IntPtr.Zero;
            }
            if (_hNotifyLid != IntPtr.Zero)
            {
                try { UnregisterPowerSettingNotification(_hNotifyLid); } catch { }
                _hNotifyLid = IntPtr.Zero;
            }
        }

        private void InitializeUi()
        {
            Text = "qFan - Multi-Laptop EC Controller (PawnIO)";
            ClientSize = new Size(520, 724);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgDark;
            ForeColor = TextLight;
            Font = new Font("Segoe UI", 9.2f);

            // Header
            Panel header = new Panel();
            header.SetBounds(0, 0, 520, 56);
            header.BackColor = Color.FromArgb(25, 25, 30);
            Controls.Add(header);

            Panel redBar = new Panel();
            redBar.SetBounds(0, 0, 5, 56);
            redBar.BackColor = ThinkRed;
            header.Controls.Add(redBar);

            Label lblTitle = new Label();
            lblTitle.Text = "qFan";
            lblTitle.Font = new Font("Segoe UI Bold", 14f);
            lblTitle.ForeColor = TextLight;
            lblTitle.SetBounds(16, 5, 56, 26);
            header.Controls.Add(lblTitle);

            _lblModelSub = new Label();
            _lblModelSub.Text = _ec.Profile.DisplayModel;
            _lblModelSub.Font = new Font("Segoe UI Semibold", 8.5f);
            _lblModelSub.ForeColor = _ec.Profile.AllowThinkPadEcWrite ? TextMuted : AccentAmber;
            _lblModelSub.SetBounds(74, 11, 160, 18);
            header.Controls.Add(_lblModelSub);

            _lblPowerBadge = new Label();
            _lblPowerBadge.Text = "Energia: --";
            _lblPowerBadge.Font = new Font("Segoe UI Semibold", 8.2f);
            _lblPowerBadge.ForeColor = AccentGreen;
            _lblPowerBadge.TextAlign = ContentAlignment.MiddleRight;
            _lblPowerBadge.SetBounds(234, 11, 164, 18);
            header.Controls.Add(_lblPowerBadge);

            _lblBackend = new Label();
            _lblBackend.Text = "Backend: Conectando...";
            _lblBackend.Font = new Font("Segoe UI Semibold", 8.4f);
            _lblBackend.ForeColor = TextMuted;
            _lblBackend.SetBounds(17, 32, 382, 18);
            header.Controls.Add(_lblBackend);

            _btnReconnect = CreateFlatButton("Reconectar", 406, 13, 98, 30, CardDark);
            _btnReconnect.Click += delegate { ReconnectAsync(true); };
            header.Controls.Add(_btnReconnect);

            // Telemetry cards
            Panel cardTemp = CreateCard(16, 68, 156, 86);
            Controls.Add(cardTemp);
            AddCardHeader(cardTemp, "TEMP MAX");
            _lblTempBig = AddCardValue(cardTemp, "-- °C", ThinkRed);
            _lblTempSub = new Label();
            _lblTempSub.Text = "";
            _lblTempSub.Font = new Font("Segoe UI", 7.8f);
            _lblTempSub.ForeColor = TextMuted;
            _lblTempSub.SetBounds(12, 66, 132, 16);
            cardTemp.Controls.Add(_lblTempSub);

            Panel cardRpm = CreateCard(182, 68, 156, 86);
            Controls.Add(cardRpm);
            AddCardHeader(cardRpm, "VENTILADOR");
            _lblRpmBig = AddCardValue(cardRpm, "-- RPM", TextLight);

            Panel cardState = CreateCard(348, 68, 156, 86);
            Controls.Add(cardState);
            AddCardHeader(cardState, "REGISTRO EC 0x2F");
            _lblStateBig = AddCardValue(cardState, "--", AccentGreen);
            _lblStateBig.Font = new Font("Segoe UI Bold", 12.2f);

            // Mode & Direct Manual Level Buttons Card
            Panel cardMode = CreateCard(16, 164, 488, 124);
            Controls.Add(cardMode);
            AddCardHeader(cardMode, "MODOS DE CONTROL (BIOS / SMART / MANUAL / TURBO / ANTICHEAT)");

            _btnBios = CreateFlatButton("BIOS Auto", 12, 28, 88, 34, CardDark);
            _btnSmart = CreateFlatButton("Smart Curva", 106, 28, 98, 34, CardDark);
            _btnManual = CreateFlatButton("Manual", 210, 28, 82, 34, CardDark);
            _btnTurbo = CreateFlatButton("TURBO", 298, 28, 82, 34, CardDark);
            _btnTurbo.Font = new Font("Segoe UI Bold", 9.2f);
            _btnAnticheat = CreateFlatButton("Anticheat", 386, 28, 90, 34, CardDark);

            _btnBios.Click += delegate { SwitchModeUser(FanControlMode.Bios); };
            _btnSmart.Click += delegate { SwitchModeUser(FanControlMode.Smart); };
            _btnManual.Click += delegate { SwitchModeUser(FanControlMode.Manual); };
            _btnTurbo.Click += delegate { SwitchModeUser(FanControlMode.Turbo); };
            _btnAnticheat.Click += delegate { SwitchModeUser(FanControlMode.Anticheat); };

            cardMode.Controls.Add(_btnBios);
            cardMode.Controls.Add(_btnSmart);
            cardMode.Controls.Add(_btnManual);
            cardMode.Controls.Add(_btnTurbo);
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
                int bw = isMax ? 64 : 40;
                string txt = isMax ? "TURBO" : lvlVal.ToString();

                Button b = CreateFlatButton(txt, bx, 75, bw, 33, CardDark);
                b.Font = new Font("Segoe UI Bold", isMax ? 8.3f : 9f);
                b.Click += delegate(object s, EventArgs e)
                {
                    if (lvlVal == 64)
                    {
                        SwitchModeUser(FanControlMode.Turbo);
                    }
                    else
                    {
                        SelectManualLevelDirect(lvlVal);
                    }
                };
                _levelButtons[i] = b;
                cardMode.Controls.Add(b);
                bx += bw + 5;
            }

            // Interactive Smart Fan Curve Card
            Panel cardCurve = CreateCard(16, 298, 488, 222);
            Controls.Add(cardCurve);
            AddCardHeader(cardCurve, "CURVA SMART INTERACTIVA (ARRASTRA PUNTOS | CLIC DER: + / -)");

            _btnPresetSilent = CreateMiniButton("Silencioso", 12, 26, 84, 24);
            _btnPresetBalanced = CreateMiniButton("Equilibrado L490", 101, 26, 114, 24);
            _btnPresetGaming = CreateMiniButton("Gaming / Turbo", 220, 26, 108, 24);
            _btnHystCycle = CreateMiniButton("Histeresis: " + _config.HysteresisC + " °C", 360, 26, 116, 24);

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
            _curveChart.SetBounds(10, 54, 468, 160);
            _curveChart.SetCurve(_config.SmartCurve, _config.HysteresisC);
            _curveChart.CurveChanged += delegate
            {
                _config.Save();
                _pendingSmartLevel = -1;
                _pendingSmartTicks = 0;
                _lblStatus.ForeColor = TextMuted;
                _lblStatus.Text = "Curva Smart guardada en qFan.ini.";
                if (_mode == FanControlMode.Smart) TriggerImmediatePoll();
            };
            cardCurve.Controls.Add(_curveChart);

            // Sensors Card
            Panel cardSensors = CreateCard(16, 528, 488, 102);
            Controls.Add(cardSensors);
            AddCardHeader(cardSensors, "SENSORES TERMICOS Y PROTECCION BIOS");

            _txtSensors = new TextBox();
            _txtSensors.Multiline = true;
            _txtSensors.ReadOnly = true;
            _txtSensors.BorderStyle = BorderStyle.None;
            _txtSensors.BackColor = CardDark;
            _txtSensors.ForeColor = TextLight;
            _txtSensors.Font = new Font("Consolas", 8.9f);
            _txtSensors.SetBounds(12, 24, 464, 72);
            _txtSensors.Text = "Inicializando perfil de hardware y Embedded Controller...";
            cardSensors.Controls.Add(_txtSensors);

            // Footer status + protection toggles
            _lblStatus = new Label();
            _lblStatus.Text = "Listo.";
            _lblStatus.ForeColor = TextMuted;
            _lblStatus.Font = new Font("Segoe UI", 8.4f);
            _lblStatus.SetBounds(16, 634, 488, 20);
            Controls.Add(_lblStatus);

            _chkPauseLitssvc = new CheckBox();
            _chkPauseLitssvc.Text = "Pausar Lenovo Thermal (LITSSVC)";
            _chkPauseLitssvc.Checked = _config.PauseLenovoThermalService;
            _chkPauseLitssvc.Font = new Font("Segoe UI", 8.1f);
            _chkPauseLitssvc.ForeColor = TextMuted;
            _chkPauseLitssvc.SetBounds(16, 656, 205, 20);
            _chkPauseLitssvc.CheckedChanged += delegate
            {
                _config.PauseLenovoThermalService = _chkPauseLitssvc.Checked;
                _config.Save();
                ThreadPool.QueueUserWorkItem(delegate { SyncLitssvcState(); });
            };
            Controls.Add(_chkPauseLitssvc);

            _chkBiosOnDisplayOff = new CheckBox();
            _chkBiosOnDisplayOff.Text = "BIOS Auto al apagar pantalla/tapa";
            _chkBiosOnDisplayOff.Checked = _config.BiosOnDisplayOff;
            _chkBiosOnDisplayOff.Font = new Font("Segoe UI", 8.1f);
            _chkBiosOnDisplayOff.ForeColor = TextMuted;
            _chkBiosOnDisplayOff.SetBounds(226, 656, 205, 20);
            _chkBiosOnDisplayOff.CheckedChanged += delegate
            {
                _config.BiosOnDisplayOff = _chkBiosOnDisplayOff.Checked;
                _config.Save();
            };
            Controls.Add(_chkBiosOnDisplayOff);

            _chkStartWithWindows = new CheckBox();
            _chkStartWithWindows.Text = "Iniciar con Windows (en bandeja, sin ventana UAC)";
            _chkStartWithWindows.Font = new Font("Segoe UI", 8.1f);
            _chkStartWithWindows.ForeColor = TextMuted;
            _chkStartWithWindows.SetBounds(16, 678, 360, 20);
            _suppressStartupToggle = true;
            _chkStartWithWindows.Checked = StartupManager.IsAutoStartEnabled();
            _suppressStartupToggle = false;
            _chkStartWithWindows.CheckedChanged += delegate
            {
                if (_suppressStartupToggle) return;
                bool wantEnable = _chkStartWithWindows.Checked;
                string err;
                if (StartupManager.SetAutoStart(wantEnable, out err))
                {
                    _lblStatus.ForeColor = AccentGreen;
                    _lblStatus.Text = wantEnable
                        ? "Inicio automatico activado (arrancara en bandeja con el modo guardado)."
                        : "Inicio automatico con Windows desactivado.";
                }
                else
                {
                    _suppressStartupToggle = true;
                    _chkStartWithWindows.Checked = !wantEnable;
                    _suppressStartupToggle = false;
                    _lblStatus.ForeColor = ThinkRed;
                    _lblStatus.Text = "Error inicio automatico: " + (err ?? "desconocido");
                }
            };
            Controls.Add(_chkStartWithWindows);

            LinkLabel lnkPawnIO = new LinkLabel();
            lnkPawnIO.Text = "pawnio.eu";
            lnkPawnIO.LinkColor = AccentBlue;
            lnkPawnIO.ActiveLinkColor = ThinkRed;
            lnkPawnIO.Font = new Font("Segoe UI", 8.2f);
            lnkPawnIO.TextAlign = ContentAlignment.MiddleRight;
            lnkPawnIO.SetBounds(434, 679, 70, 18);
            lnkPawnIO.LinkClicked += delegate
            {
                try { Process.Start("https://pawnio.eu/"); } catch { }
            };
            Controls.Add(lnkPawnIO);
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
            _trayItemTurbo = new ToolStripMenuItem("Modo TURBO (Max 0x40)", null, delegate { SwitchModeUser(FanControlMode.Turbo); });
            _trayMenu.Items.Add(_trayItemSmart);
            _trayMenu.Items.Add(_trayItemMan7);
            _trayMenu.Items.Add(_trayItemTurbo);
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

        protected override void SetVisibleCore(bool value)
        {
            if (_startMinimized && !_allowInitialShow)
            {
                if (!IsHandleCreated) CreateHandle();
                value = false;
            }
            base.SetVisibleCore(value);
        }

        private void RestoreFromTray()
        {
            _allowInitialShow = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private bool IsCustomControlAllowed
        {
            get { return _ec.Profile.AllowThinkPadEcWrite && !_batteryLockoutActive; }
        }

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
                if (_mode == FanControlMode.Manual || _mode == FanControlMode.Smart || _mode == FanControlMode.Turbo)
                {
                    _mode = FanControlMode.Bios;
                }
                UpdateModeAndLevelButtons();

                string pctStr = (pwr != null && pwr.BatteryPercent >= 0) ? (pwr.BatteryPercent + "%") : "critica";
                string msg = string.Format(
                    "FAIL-SAFE BATERIA BAJA ({0} sin AC): Ventilador forzado a BIOS Auto (0x80). Conecta cargador o supera {1}%.",
                    pctStr, _config.LowBatteryRecoveryPercent);
                ShowFailSafeAlert("qFan - Fail-Safe de Bateria Baja", msg, ToolTipIcon.Warning);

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
                        "Cargador conectado o bateria segura: modos Smart, Manual y Turbo habilitados.",
                        ToolTipIcon.Info);
                }
            }

            return _batteryLockoutActive;
        }

        private void HandleDisplayOrLidStateChanged()
        {
            bool shouldPauseForScreen = _config.BiosOnDisplayOff && (_isDisplayOff || _isLidClosed);

            if (shouldPauseForScreen && !_displaySleepPaused)
            {
                _displaySleepPaused = true;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    _ec.EmergencyRestoreBiosFast(false);
                    RestoreLitssvcIfStopped();
                });
                _lblStatus.ForeColor = AccentBlue;
                _lblStatus.Text = "Pantalla apagada / tapa cerrada: ventilador en BIOS Auto (0x80) y bus EC en reposo.";
            }
            else if (!shouldPauseForScreen && _displaySleepPaused)
            {
                _displaySleepPaused = false;
                EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), false);
                _lblStatus.ForeColor = TextMuted;
                _lblStatus.Text = "Pantalla activa: reanudando modo " + _mode + "...";
                if (_mode != FanControlMode.Anticheat)
                {
                    TriggerImmediatePoll();
                }
            }
        }

        private void ApplyPreset(List<FanCurveStep> preset, string msg)
        {
            if (!IsCustomControlAllowed)
            {
                ShowBlockedReasonAlert();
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

        private void ShowBlockedReasonAlert()
        {
            if (!_ec.Profile.AllowThinkPadEcWrite)
            {
                ShowFailSafeAlert(
                    "qFan - Proteccion BIOS Multi-Marca",
                    _ec.Profile.ProfileSummary,
                    ToolTipIcon.Warning);
            }
            else
            {
                ShowFailSafeAlert(
                    "qFan - Bloqueado por Bateria Baja",
                    "Bateria <= " + _config.LowBatteryThresholdPercent + "% sin cargador. Conecta AC o supera " + _config.LowBatteryRecoveryPercent + "%.",
                    ToolTipIcon.Warning);
            }
        }

        private void SelectManualLevelDirect(int level)
        {
            EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), false);
            if (!IsCustomControlAllowed)
            {
                ShowBlockedReasonAlert();
                return;
            }

            _config.ManualLevel = level;
            _mode = FanControlMode.Manual;
            _config.DefaultMode = FanControlMode.Manual;
            _config.Save();
            UpdateModeAndLevelButtons();

            string desc = "Nivel " + level;
            _lblStatus.ForeColor = TextMuted;
            _lblStatus.Text = "Aplicando Manual " + desc + "...";

            ApplyImmediateLevelAsync(level, "Manual fijado en " + desc + " (sin reescrituras periodicas).");
        }

        private void ApplyImmediateLevelAsync(int level, string successMessage)
        {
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
                    Thread.Sleep(25);
                    EcSnapshot snap = _ec.ReadSnapshot();
                    BeginInvokeUi(delegate
                    {
                        _lblBackend.Text = "Backend: " + _ec.ActiveBackend;
                        _lblBackend.ForeColor = AccentGreen;
                        if (ok)
                        {
                            _lblStatus.ForeColor = TextMuted;
                            _lblStatus.Text = successMessage;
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
            if (newMode == FanControlMode.Manual || newMode == FanControlMode.Smart || newMode == FanControlMode.Turbo)
            {
                EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), false);
                if (!IsCustomControlAllowed)
                {
                    ShowBlockedReasonAlert();
                    return;
                }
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

            if (newMode == FanControlMode.Turbo)
            {
                _lblStatus.Text = "Activando modo TURBO (0x40 Disengaged - maxima potencia)...";
                ApplyImmediateLevelAsync(64, "Modo TURBO activo (0x40 Disengaged - toma ~8-15s alcanzar RPM tope).");
                return;
            }

            if (newMode == FanControlMode.Manual)
            {
                int manLvl = (_config.ManualLevel >= 64) ? 7 : _config.ManualLevel;
                _config.ManualLevel = manLvl;
                UpdateModeAndLevelButtons();
                ApplyImmediateLevelAsync(manLvl, "Manual fijado en Nivel " + manLvl + ".");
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
            bool allowCustom = IsCustomControlAllowed;

            _btnSmart.Enabled = allowCustom;
            _btnManual.Enabled = allowCustom;
            _btnTurbo.Enabled = allowCustom;
            _btnPresetSilent.Enabled = allowCustom;
            _btnPresetBalanced.Enabled = allowCustom;
            _btnPresetGaming.Enabled = allowCustom;
            _chkPauseLitssvc.Enabled = (_ec.Profile.Vendor == HardwareVendor.LenovoThinkPad);

            if (_trayItemSmart != null) _trayItemSmart.Enabled = allowCustom;
            if (_trayItemMan7 != null) _trayItemMan7.Enabled = allowCustom;
            if (_trayItemTurbo != null) _trayItemTurbo.Enabled = allowCustom;

            _btnBios.BackColor = (_mode == FanControlMode.Bios) ? AccentGreen : CardDark;
            _btnSmart.BackColor = (_mode == FanControlMode.Smart && allowCustom) ? ThinkRed : CardDark;
            _btnManual.BackColor = (_mode == FanControlMode.Manual && allowCustom) ? AccentAmber : CardDark;
            _btnTurbo.BackColor = (_mode == FanControlMode.Turbo && allowCustom) ? TurboOrange : CardDark;
            _btnAnticheat.BackColor = (_mode == FanControlMode.Anticheat) ? AccentBlue : CardDark;

            for (int i = 0; i < _levelButtons.Length; i++)
            {
                if (_levelButtons[i] == null) continue;
                _levelButtons[i].Enabled = allowCustom;
                bool isMaxBtn = (LevelValues[i] == 64);
                bool sel = allowCustom && (
                    (isMaxBtn && _mode == FanControlMode.Turbo) ||
                    (!isMaxBtn && _mode == FanControlMode.Manual && _config.ManualLevel == LevelValues[i])
                );

                if (sel)
                {
                    _levelButtons[i].BackColor = isMaxBtn ? TurboOrange : AccentAmber;
                    _levelButtons[i].ForeColor = isMaxBtn ? Color.White : Color.Black;
                }
                else
                {
                    _levelButtons[i].BackColor = isMaxBtn ? Color.FromArgb(68, 24, 18) : Color.FromArgb(40, 42, 50);
                    _levelButtons[i].ForeColor = allowCustom ? TextLight : Color.FromArgb(100, 100, 110);
                }
            }
        }

        private void ReconnectAsync(bool autoStartDriver)
        {
            if (!_ec.Profile.AllowThinkPadEcWrite && !_ec.Profile.AllowAcpiEcRead)
            {
                ShowUnsupportedHardwareState();
                return;
            }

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
                    if (ok && !_batteryLockoutActive && _ec.Profile.AllowThinkPadEcWrite)
                    {
                        if (_mode == FanControlMode.Manual)
                        {
                            _ec.SetManualLevelImmediate(_config.ManualLevel);
                            Thread.Sleep(25);
                        }
                        else if (_mode == FanControlMode.Turbo)
                        {
                            _ec.SetManualLevelImmediate(64);
                            Thread.Sleep(25);
                        }
                    }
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
                                _lblStatus.Text = "Conectado correctamente (" + _ec.Profile.DisplayModel + ") - Modo " + _mode + ".";
                            }
                            if (snap.Valid)
                            {
                                RenderSnapshot(snap);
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

        private void ShowUnsupportedHardwareState()
        {
            _lblBackend.Text = _ec.Profile.ProfileSummary;
            _lblBackend.ForeColor = AccentAmber;
            _lblTempBig.Text = "-- °C";
            _lblRpmBig.Text = "-- RPM";
            _lblStateBig.Text = "Protegido";
            _lblStateBig.ForeColor = AccentGreen;
            _txtSensors.Text =
                "PROTECCION MULTI-MARCA DE BIOS ACTIVA\r\n" +
                "- Equipo detectado: " + _ec.Profile.DisplayModel + " (" + _ec.Profile.Manufacturer + ")\r\n" +
                "- Por seguridad de BIOS, qFan NO escribe el registro 0x2F de ThinkPad en este modelo.\r\n" +
                "- Arquitectura lista para perfiles EC especificos de HP / otros fabricantes.";
            _lblStatus.ForeColor = AccentAmber;
            _lblStatus.Text = _ec.Profile.ProfileSummary;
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
                            "- Al elegir 'Smart Curva', 'Manual' o 'TURBO', qFan reiniciara PawnIO solo.";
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
            PowerSnapshot pwr = PowerMonitor.ReadStatus();
            EvaluateBatteryLockoutOnUi(pwr, false);

            if (_mode == FanControlMode.Anticheat) return;
            if (_displaySleepPaused) return;
            if (!_ec.Profile.AllowThinkPadEcWrite && !_ec.Profile.AllowAcpiEcRead) return;
            if (Interlocked.CompareExchange(ref _workerBusy, 1, 0) != 0) return;

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    PollWorkerCycle();
                }
                catch (Exception ex)
                {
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
            if (_ec.Profile.Vendor != HardwareVendor.LenovoThinkPad) return;

            bool shouldPause = !_batteryLockoutActive &&
                               !_displaySleepPaused &&
                               _config.PauseLenovoThermalService &&
                               (_mode == FanControlMode.Smart || _mode == FanControlMode.Manual || _mode == FanControlMode.Turbo);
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
            if (_displaySleepPaused) return;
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

            // Single low-duty-cycle snapshot read per 2.5s tick!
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
                    (_mode == FanControlMode.Manual || _mode == FanControlMode.Smart || _mode == FanControlMode.Turbo))
                {
                    TriggerConsecutiveEcErrorFailSafe(readErr);
                }
                else if (_consecutiveEcErrors >= 2)
                {
                    BeginInvokeUi(delegate
                    {
                        _lblStatus.ForeColor = AccentAmber;
                        _lblStatus.Text = readErr;
                    });
                }
                return;
            }

            _consecutiveEcErrors = 0;

            if (_batteryLockoutActive && _mode != FanControlMode.Bios)
            {
                _mode = FanControlMode.Bios;
            }

            string statusWarn = null;
            string thermalFailSafeMsg = null;
            bool biosOverrode = false;
            bool wroteNewByte = false;
            bool writeSucceeded = true;

            // Critical thermal cutoffs:
            // - Smart/Manual global critical at EmergencyBiosTempC (90 C)
            // - Turbo critical safety ceiling at EmergencyBiosTempC + 4 C (94 C) so Turbo can cool 85-92 C gaming spikes
            int effectiveCritTemp = (_mode == FanControlMode.Turbo)
                ? Math.Min(96, _config.EmergencyBiosTempC + 4)
                : _config.EmergencyBiosTempC;

            if ((_mode == FanControlMode.Manual || _mode == FanControlMode.Smart || _mode == FanControlMode.Turbo) &&
                snap.MaxTempC >= effectiveCritTemp)
            {
                _mode = FanControlMode.Bios;
                _ec.SetBiosAuto();
                RestoreLitssvcIfStopped();
                wroteNewByte = true;
                thermalFailSafeMsg = string.Format(
                    "FAIL-SAFE TERMICO CRITICO ({0} °C >= {1} °C): Control devuelto permanentemente a BIOS Auto (0x80).",
                    snap.MaxTempC, effectiveCritTemp);
            }
            else if (_mode == FanControlMode.Manual &&
                     _config.ManualLevel < 7 &&
                     snap.MaxTempC >= _config.ManualSafeTempC)
            {
                int prevManLvl = _config.ManualLevel;
                _mode = FanControlMode.Bios;
                _ec.SetBiosAuto();
                RestoreLitssvcIfStopped();
                wroteNewByte = true;
                thermalFailSafeMsg = string.Format(
                    "FAIL-SAFE TERMICO MANUAL ({0} °C >= {1} °C en Nivel {2}): Modo Manual cancelado -> BIOS Auto (0x80).",
                    snap.MaxTempC, _config.ManualSafeTempC, prevManLvl);
            }
            else if (_mode == FanControlMode.Bios)
            {
                if ((snap.FanControlByte & 0x80) == 0)
                {
                    writeSucceeded = _ec.SetBiosAuto();
                    wroteNewByte = true;
                }
            }
            else if (_mode == FanControlMode.Turbo)
            {
                writeSucceeded = _ec.EnsureFanLevel(64, snap.FanControlByte, out wroteNewByte, out biosOverrode);
            }
            else if (_mode == FanControlMode.Manual)
            {
                writeSucceeded = _ec.EnsureFanLevel(_config.ManualLevel, snap.FanControlByte, out wroteNewByte, out biosOverrode);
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

                writeSucceeded = _ec.EnsureFanLevel(_lastSmartLevel, snap.FanControlByte, out wroteNewByte, out biosOverrode);
            }

            // ONLY take a second snapshot if we actually wrote a new byte to 0x2F (keeps EC bus idle 99.95% of time!)
            if (wroteNewByte && writeSucceeded)
            {
                EcSnapshot updated = _ec.ReadSnapshot();
                if (updated.Valid) snap = updated;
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
                    statusWarn = "Aviso: el firmware/servicio Lenovo reinicio 0x2F; qFan lo reaplico.";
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
                else if (snap.Valid && thermalFailSafeMsg == null && !_batteryLockoutActive && !_displaySleepPaused &&
                         (_lblStatus.ForeColor == AccentAmber ||
                          (_lblStatus.Text != null && _lblStatus.Text.IndexOf("sin lectura", StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    _lblStatus.ForeColor = TextMuted;
                    _lblStatus.Text = "Monitoreo activo (" + _ec.Profile.DisplayModel + ") - Modo " + _mode + ".";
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
            _lblStateBig.ForeColor = ((snap.FanControlByte & 0x80) != 0)
                ? AccentGreen
                : (((snap.FanControlByte & 0x40) != 0) ? TurboOrange : TextLight);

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
            sb.AppendFormat("0x2F = 0x{0:X2} ({1}) | Modo: {2} | Proteccion: Man {3}°C / Crit {4}°C / Bat {5}%",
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

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_QUERYENDSESSION)
            {
                try { ShutdownBlockReasonCreate(Handle, "Restaurando ventilador a BIOS Auto (0x80)..."); } catch { }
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
                    _displaySleepPaused = false;
                    EvaluateBatteryLockoutOnUi(PowerMonitor.ReadStatus(), false);
                    if (_pollTimer != null && !_pollTimer.Enabled) _pollTimer.Start();
                    if (_mode != FanControlMode.Anticheat)
                    {
                        ReconnectAsync(true);
                    }
                }
                else if (evt == PBT_POWERSETTINGCHANGE && m.LParam != IntPtr.Zero)
                {
                    try
                    {
                        POWERBROADCAST_SETTING pbs = (POWERBROADCAST_SETTING)Marshal.PtrToStructure(
                            m.LParam, typeof(POWERBROADCAST_SETTING));

                        if (pbs.PowerSetting == GUID_CONSOLE_DISPLAY_STATE)
                        {
                            // 0 = Off, 1 = On, 2 = Dimmed
                            _isDisplayOff = (pbs.Data == 0);
                            HandleDisplayOrLidStateChanged();
                        }
                        else if (pbs.PowerSetting == GUID_LIDSWITCH_STATE_CHANGE)
                        {
                            // 0 = Closed, 1 = Open
                            _isLidClosed = (pbs.Data == 0);
                            HandleDisplayOrLidStateChanged();
                        }
                    }
                    catch { }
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
                _displaySleepPaused = false;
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
            UnregisterModernStandbyNotifications();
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
