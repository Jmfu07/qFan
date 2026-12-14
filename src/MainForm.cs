using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ThinkFanControl
{
    public sealed class MainForm : Form
    {
        private readonly ThinkPadEC _ec;
        private readonly AppConfig _config;
        private readonly System.Windows.Forms.Timer _pollTimer;

        private FanControlMode _mode;
        private int _lastSmartLevel = 1;
        private int _pendingSmartLevel = -1;
        private int _pendingSmartTicks = 0;
        private int _biosOverrideCount = 0;
        private int _workerBusy = 0;
        private bool _litssvcStoppedByUs = false;
        private bool _reallyExiting = false;

        // UI Controls
        private Label _lblTempBig;
        private Label _lblTempSub;
        private Label _lblRpmBig;
        private Label _lblStateBig;
        private Label _lblBackend;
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

            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            _pollTimer = new System.Windows.Forms.Timer();
            _pollTimer.Interval = _config.PollIntervalMs;
            _pollTimer.Tick += OnPollTimerTick;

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
            lblSub.SetBounds(76, 11, 185, 18);
            header.Controls.Add(lblSub);

            _lblBackend = new Label();
            _lblBackend.Text = "Backend: Conectando...";
            _lblBackend.Font = new Font("Segoe UI Semibold", 8.5f);
            _lblBackend.ForeColor = TextMuted;
            _lblBackend.SetBounds(17, 31, 365, 18);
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
            _trayMenu.Items.Add("Modo Smart Curva", null, delegate { SwitchModeUser(FanControlMode.Smart); });
            _trayMenu.Items.Add("Manual Nivel 7", null, delegate { SelectManualLevelDirect(7); });
            _trayMenu.Items.Add("Manual MAX (64)", null, delegate { SelectManualLevelDirect(64); });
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

        private void ApplyPreset(List<FanCurveStep> preset, string msg)
        {
            _config.SmartCurve = preset;
            _config.Save();
            _curveChart.SetCurve(_config.SmartCurve, _config.HysteresisC);
            _pendingSmartLevel = -1;
            _pendingSmartTicks = 0;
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
            _config.ManualLevel = level;
            _mode = FanControlMode.Manual;
            _config.DefaultMode = FanControlMode.Manual;
            _config.Save();
            UpdateModeAndLevelButtons();

            string desc = (level == 64) ? "MAX (64 Disengaged)" : ("Nivel " + level);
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
                    bool ok = _ec.SetManualLevelImmediate(level);
                    EcSnapshot snap = _ec.ReadSnapshot();
                    BeginInvokeUi(delegate
                    {
                        _lblBackend.Text = "Backend: " + _ec.ActiveBackend;
                        _lblBackend.ForeColor = AccentGreen;
                        if (ok)
                        {
                            _lblStatus.Text = "Manual fijado en " + desc + (level == 64 ? " (0x40 Disengaged - toma ~5-15s acelerar al 100%)." : ".");
                        }
                        else
                        {
                            _lblStatus.Text = _ec.LastError ?? "No se pudo confirmar escritura en 0x2F.";
                        }
                        if (snap.Valid) RenderSnapshot(snap);
                    });
                }
                finally
                {
                    Interlocked.Exchange(ref _workerBusy, 0);
                }
            });
        }

        private void SwitchModeUser(FanControlMode newMode)
        {
            _mode = newMode;
            _config.DefaultMode = newMode;
            _config.Save();
            _pendingSmartLevel = -1;
            _pendingSmartTicks = 0;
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
            _btnBios.BackColor = (_mode == FanControlMode.Bios) ? AccentGreen : CardDark;
            _btnSmart.BackColor = (_mode == FanControlMode.Smart) ? ThinkRed : CardDark;
            _btnManual.BackColor = (_mode == FanControlMode.Manual) ? AccentAmber : CardDark;
            _btnAnticheat.BackColor = (_mode == FanControlMode.Anticheat) ? AccentBlue : CardDark;

            for (int i = 0; i < _levelButtons.Length; i++)
            {
                if (_levelButtons[i] == null) continue;
                bool sel = (_mode == FanControlMode.Manual && _config.ManualLevel == LevelValues[i]);
                if (sel)
                {
                    _levelButtons[i].BackColor = (LevelValues[i] == 64) ? ThinkRed : AccentAmber;
                    _levelButtons[i].ForeColor = Color.Black;
                }
                else
                {
                    _levelButtons[i].BackColor = (LevelValues[i] == 64) ? Color.FromArgb(65, 22, 22) : Color.FromArgb(40, 42, 50);
                    _levelButtons[i].ForeColor = TextLight;
                }
            }
        }

        private void ReconnectAsync(bool autoStartDriver)
        {
            _lblBackend.Text = "Backend: Conectando...";
            _lblBackend.ForeColor = TextMuted;

            ThreadPool.QueueUserWorkItem(delegate
            {
                // Serialize with poll worker so PollWorkerCycle never runs mid-connect!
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
                            _lblBackend.Text = "Backend: " + _ec.ActiveBackend;
                            _lblBackend.ForeColor = AccentGreen;
                            _txtSensors.Text = "Conectado a " + _ec.ActiveBackend + ". Leyendo sensores del EC...";
                            _lblStatus.Text = "Conectado al EC de ThinkPad correctamente.";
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
                    // Restores BIOS Auto (0x80), closes device handle, stops PawnIO, AND restores LITSSVC!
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
            if (_mode == FanControlMode.Anticheat) return;
            if (Interlocked.CompareExchange(ref _workerBusy, 1, 0) != 0) return;

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    PollWorkerCycle();
                }
                finally
                {
                    Interlocked.Exchange(ref _workerBusy, 0);
                }
            });
        }

        private void SyncLitssvcState()
        {
            bool shouldPause = _config.PauseLenovoThermalService &&
                               (_mode == FanControlMode.Smart || _mode == FanControlMode.Manual);
            if (shouldPause)
            {
                if (PawnIODriver.GetNamedServiceState("LITSSVC") == 4)
                {
                    if (PawnIODriver.TryStopNamedService("LITSSVC"))
                    {
                        _litssvcStoppedByUs = true;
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
            if (_litssvcStoppedByUs)
            {
                PawnIODriver.TryStartNamedService("LITSSVC");
                _litssvcStoppedByUs = false;
            }
        }

        private void PollWorkerCycle()
        {
            SyncLitssvcState();
            // Auto-reconnect watcher when disconnected: checks if PawnIO is installed (and starts it if stopped!)
            if (!_ec.IsConnected)
            {
                if (PawnIODriver.IsDriverInstalled())
                {
                    if (_ec.Connect(true))
                    {
                        EcSnapshot firstSnap = _ec.ReadSnapshot();
                        BeginInvokeUi(delegate
                        {
                            _lblBackend.Text = "Backend: " + _ec.ActiveBackend;
                            _lblBackend.ForeColor = AccentGreen;
                            _lblStatus.Text = "Driver PawnIO detectado y reconectado automaticamente.";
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
                BeginInvokeUi(delegate { ShowDisconnectedState(err); });
                return;
            }

                if (!snap.Valid)
                {
                    string readErr = _ec.LastError;
                    if (readErr != null)
                    {
                        BeginInvokeUi(delegate { _lblStatus.Text = readErr; });
                    }
                    return;
                }

            // Apply desired fan control logic WITHOUT needless writes when already latched
            string statusWarn = null;
            bool biosOverrode = false;

            if (_mode == FanControlMode.Bios)
            {
                if ((snap.FanControlByte & 0x80) == 0)
                {
                    _ec.SetBiosAuto();
                    snap = _ec.ReadSnapshot();
                }
            }
            else if (_mode == FanControlMode.Manual)
            {
                if (snap.MaxTempC >= _config.EmergencyBiosTempC)
                {
                    _ec.SetBiosAuto();
                    statusWarn = "ALERTA TERMICA (>= " + _config.EmergencyBiosTempC + " °C): BIOS Auto activado por seguridad.";
                }
                else
                {
                    _ec.EnsureFanLevel(_config.ManualLevel, snap.FanControlByte, out biosOverrode);
                    snap = _ec.ReadSnapshot();
                }
            }
            else if (_mode == FanControlMode.Smart)
            {
                if (snap.MaxTempC >= _config.EmergencyBiosTempC)
                {
                    _ec.SetBiosAuto();
                    statusWarn = "ALERTA TERMICA (>= " + _config.EmergencyBiosTempC + " °C): BIOS Auto activado por seguridad.";
                }
                else if (snap.MaxTempC > 0)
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

                        // Step up fast (1-2 ticks), step down smoothly (2 ticks + hysteresis)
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

                    _ec.EnsureFanLevel(_lastSmartLevel, snap.FanControlByte, out biosOverrode);
                    snap = _ec.ReadSnapshot();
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
                if (snap.Valid) RenderSnapshot(snap);
                if (statusWarn != null) _lblStatus.Text = statusWarn;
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
            sb.AppendFormat("0x2F = 0x{0:X2} ({1}) | Modo: {2} | Failsafe: {3} °C",
                snap.FanControlByte, ThinkPadEC.DescribeFanByte(snap.FanControlByte), _mode, _config.EmergencyBiosTempC);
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

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                if (_ec.IsConnected) _ec.SetBiosAuto();
            }
            else if (e.Mode == PowerModes.Resume)
            {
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
            if (!_reallyExiting && e.CloseReason == CloseReason.UserClosing)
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
            _ec.Disconnect(true, false);
            RestoreLitssvcIfStopped();
            base.OnFormClosing(e);
        }
    }
}
