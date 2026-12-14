using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ThinkFanControl
{
    public sealed class MainForm : Form
    {
        private readonly ThinkPadEC _ec;
        private readonly AppConfig _config;
        private readonly Timer _pollTimer;

        private FanControlMode _mode;
        private int _lastSmartLevel = 1;
        private int _pendingSmartLevel = -1;
        private int _pendingSmartTicks = 0;
        private int _biosOverrideCount = 0;
        private bool _reallyExiting = false;

        // UI Controls
        private Label _lblTempBig;
        private Label _lblRpmBig;
        private Label _lblStateBig;
        private Label _lblBackend;
        private Label _lblStatus;
        private TextBox _txtSensors;

        private Button _btnBios;
        private Button _btnSmart;
        private Button _btnManual;
        private Button _btnAnticheat;

        private TrackBar _trkManual;
        private Label _lblManualVal;
        private Button _btnDisengaged;
        private Button _btnReconnect;
        private LinkLabel _lnkPawnIO;

        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;

        // ThinkPad Dark Palette
        private static readonly Color BgDark = Color.FromArgb(20, 20, 22);
        private static readonly Color CardDark = Color.FromArgb(32, 33, 38);
        private static readonly Color BorderDark = Color.FromArgb(52, 54, 62);
        private static readonly Color TextLight = Color.FromArgb(240, 240, 244);
        private static readonly Color TextMuted = Color.FromArgb(160, 164, 175);
        private static readonly Color ThinkRed = Color.FromArgb(226, 35, 26);
        private static readonly Color AccentGreen = Color.FromArgb(38, 178, 96);
        private static readonly Color AccentAmber = Color.FromArgb(230, 162, 30);
        private static readonly Color AccentBlue = Color.FromArgb(52, 130, 226);

        public MainForm(ThinkPadEC ec, AppConfig config)
        {
            _ec = ec;
            _config = config;
            _mode = _config.DefaultMode;

            InitializeUi();
            InitializeTray();

            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            _pollTimer = new Timer();
            _pollTimer.Interval = _config.PollIntervalMs;
            _pollTimer.Tick += OnPollTick;

            if (_mode == FanControlMode.Anticheat)
            {
                EnterAnticheatMode();
            }
            else
            {
                TryConnectAndStart();
            }
        }

        private void InitializeUi()
        {
            Text = "qFan (PawnIO)";
            ClientSize = new Size(470, 520);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgDark;
            ForeColor = TextLight;
            Font = new Font("Segoe UI", 9.5f);

            // Header
            Panel header = new Panel();
            header.SetBounds(0, 0, 470, 52);
            header.BackColor = Color.FromArgb(26, 26, 30);
            Controls.Add(header);

            Panel redBar = new Panel();
            redBar.SetBounds(0, 0, 5, 52);
            redBar.BackColor = ThinkRed;
            header.Controls.Add(redBar);

            Label lblTitle = new Label();
            lblTitle.Text = "qFan";
            lblTitle.Font = new Font("Segoe UI Semibold", 13.5f);
            lblTitle.ForeColor = TextLight;
            lblTitle.SetBounds(16, 6, 220, 24);
            header.Controls.Add(lblTitle);

            _lblBackend = new Label();
            _lblBackend.Text = "Backend: Inicializando...";
            _lblBackend.Font = new Font("Segoe UI", 8.5f);
            _lblBackend.ForeColor = TextMuted;
            _lblBackend.SetBounds(17, 30, 320, 18);
            header.Controls.Add(_lblBackend);

            _btnReconnect = CreateFlatButton("Reconectar", 365, 11, 92, 30, CardDark);
            _btnReconnect.Click += delegate { TryConnectAndStart(); };
            header.Controls.Add(_btnReconnect);

            // Telemetry cards (Temp / RPM / State)
            Panel cardTemp = CreateCard(16, 66, 140, 86);
            Controls.Add(cardTemp);
            AddCardHeader(cardTemp, "TEMP MAX");
            _lblTempBig = AddCardValue(cardTemp, "-- °C", ThinkRed);

            Panel cardRpm = CreateCard(165, 66, 140, 86);
            Controls.Add(cardRpm);
            AddCardHeader(cardRpm, "VENTILADOR");
            _lblRpmBig = AddCardValue(cardRpm, "-- RPM", TextLight);

            Panel cardState = CreateCard(314, 66, 140, 86);
            Controls.Add(cardState);
            AddCardHeader(cardState, "ESTADO EC");
            _lblStateBig = AddCardValue(cardState, "--", AccentGreen);
            _lblStateBig.Font = new Font("Segoe UI Semibold", 11.5f);

            // Mode selector card
            Panel cardMode = CreateCard(16, 164, 438, 128);
            Controls.Add(cardMode);
            AddCardHeader(cardMode, "MODO DE CONTROL");

            _btnBios = CreateFlatButton("BIOS Auto", 12, 32, 98, 36, CardDark);
            _btnSmart = CreateFlatButton("Smart Curva", 117, 32, 102, 36, CardDark);
            _btnManual = CreateFlatButton("Manual", 226, 32, 86, 36, CardDark);
            _btnAnticheat = CreateFlatButton("Anticheat", 319, 32, 107, 36, CardDark);

            _btnBios.Click += delegate { SetMode(FanControlMode.Bios); };
            _btnSmart.Click += delegate { SetMode(FanControlMode.Smart); };
            _btnManual.Click += delegate { SetMode(FanControlMode.Manual); };
            _btnAnticheat.Click += delegate { SetMode(FanControlMode.Anticheat); };

            cardMode.Controls.Add(_btnBios);
            cardMode.Controls.Add(_btnSmart);
            cardMode.Controls.Add(_btnManual);
            cardMode.Controls.Add(_btnAnticheat);

            // Manual slider row
            Label lblMan = new Label();
            lblMan.Text = "Nivel manual:";
            lblMan.ForeColor = TextMuted;
            lblMan.SetBounds(12, 86, 86, 22);
            cardMode.Controls.Add(lblMan);

            _trkManual = new TrackBar();
            _trkManual.Minimum = 0;
            _trkManual.Maximum = 7;
            _trkManual.TickFrequency = 1;
            _trkManual.Value = (_config.ManualLevel >= 0 && _config.ManualLevel <= 7) ? _config.ManualLevel : 3;
            _trkManual.BackColor = CardDark;
            _trkManual.SetBounds(98, 78, 210, 38);
            _trkManual.Scroll += OnManualTrackScroll;
            cardMode.Controls.Add(_trkManual);

            _lblManualVal = new Label();
            _lblManualVal.Text = _config.ManualLevel == 64 ? "MAX" : _trkManual.Value.ToString();
            _lblManualVal.Font = new Font("Segoe UI Semibold", 10.5f);
            _lblManualVal.ForeColor = TextLight;
            _lblManualVal.TextAlign = ContentAlignment.MiddleCenter;
            _lblManualVal.SetBounds(312, 83, 42, 24);
            cardMode.Controls.Add(_lblManualVal);

            _btnDisengaged = CreateFlatButton("MAX (64)", 358, 80, 68, 28, Color.FromArgb(90, 24, 24));
            _btnDisengaged.Font = new Font("Segoe UI Semibold", 8.5f);
            _btnDisengaged.Click += delegate
            {
                _config.ManualLevel = 64;
                _lblManualVal.Text = "MAX";
                SetMode(FanControlMode.Manual);
            };
            cardMode.Controls.Add(_btnDisengaged);

            // Sensors card
            Panel cardSensors = CreateCard(16, 304, 438, 146);
            Controls.Add(cardSensors);
            AddCardHeader(cardSensors, "SENSORES TERMICOS DEL EC (THINKPAD)");

            _txtSensors = new TextBox();
            _txtSensors.Multiline = true;
            _txtSensors.ReadOnly = true;
            _txtSensors.BorderStyle = BorderStyle.None;
            _txtSensors.BackColor = CardDark;
            _txtSensors.ForeColor = TextLight;
            _txtSensors.Font = new Font("Consolas", 9.5f);
            _txtSensors.SetBounds(12, 30, 414, 106);
            _txtSensors.Text = "Esperando lectura del Embedded Controller...";
            cardSensors.Controls.Add(_txtSensors);

            // Footer status + PawnIO link
            _lblStatus = new Label();
            _lblStatus.Text = "Listo. Al cerrar la app, el ventilador vuelve automaticamente a BIOS Auto.";
            _lblStatus.ForeColor = TextMuted;
            _lblStatus.Font = new Font("Segoe UI", 8.5f);
            _lblStatus.SetBounds(16, 460, 438, 30);
            Controls.Add(_lblStatus);

            _lnkPawnIO = new LinkLabel();
            _lnkPawnIO.Text = "Descargar driver oficial PawnIO (WHQL) en pawnio.eu";
            _lnkPawnIO.LinkColor = AccentBlue;
            _lnkPawnIO.ActiveLinkColor = ThinkRed;
            _lnkPawnIO.Font = new Font("Segoe UI", 8.5f);
            _lnkPawnIO.SetBounds(16, 492, 350, 20);
            _lnkPawnIO.LinkClicked += delegate
            {
                try { Process.Start("https://pawnio.eu/"); } catch { }
            };
            Controls.Add(_lnkPawnIO);

            UpdateModeButtons();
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
            lbl.Font = new Font("Segoe UI Semibold", 8f);
            lbl.ForeColor = TextMuted;
            lbl.SetBounds(12, 8, p.Width - 24, 16);
            p.Controls.Add(lbl);
        }

        private Label AddCardValue(Panel p, string text, Color color)
        {
            Label lbl = new Label();
            lbl.Text = text;
            lbl.Font = new Font("Segoe UI Bold", 17f);
            lbl.ForeColor = color;
            lbl.SetBounds(12, 32, p.Width - 24, 38);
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

        private void InitializeTray()
        {
            _trayMenu = new ContextMenuStrip();
            _trayMenu.Items.Add("Mostrar ventana", null, delegate { RestoreFromTray(); });
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("Modo BIOS Auto", null, delegate { SetMode(FanControlMode.Bios); });
            _trayMenu.Items.Add("Modo Smart Curva", null, delegate { SetMode(FanControlMode.Smart); });
            _trayMenu.Items.Add("Modo Manual", null, delegate { SetMode(FanControlMode.Manual); });
            _trayMenu.Items.Add("Modo Anticheat (Vanguard)", null, delegate { SetMode(FanControlMode.Anticheat); });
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

        private void RestoreFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void TryConnectAndStart()
        {
            _pollTimer.Stop();
            if (_ec.Connect())
            {
                _lblBackend.Text = "Backend: " + _ec.ActiveBackend;
                _lblBackend.ForeColor = AccentGreen;
                _lblStatus.Text = "Conectado correctamente al EC de ThinkPad via PawnIO.";
                ApplyCurrentModeToEc(0);
                _pollTimer.Start();
                OnPollTick(this, EventArgs.Empty);
            }
            else
            {
                _lblBackend.Text = "Backend: Desconectado";
                _lblBackend.ForeColor = AccentAmber;
                _lblStatus.Text = _ec.LastError ?? "No se pudo conectar con PawnIO.";
                _txtSensors.Text =
                    "No se detecto el driver PawnIO activo o este equipo no es ThinkPad.\r\n\r\n" +
                    "1. Instala PawnIO_setup.exe desde https://pawnio.eu/\r\n" +
                    "2. Ejecuta qFan.exe como Administrador.\r\n" +
                    "3. Pulsa 'Reconectar'.";
            }
        }

        private void EnterAnticheatMode()
        {
            _pollTimer.Stop();
            _ec.Disconnect(true);
            _lblBackend.Text = "Backend: Desconectado (Modo Anticheat)";
            _lblBackend.ForeColor = AccentBlue;
            _lblTempBig.Text = "-- °C";
            _lblRpmBig.Text = "-- RPM";
            _lblStateBig.Text = "BIOS Auto";
            _lblStateBig.ForeColor = AccentBlue;
            _lblStatus.Text = "Modo Anticheat activo: control devuelto al BIOS y conexion PawnIO cerrada.";
            _txtSensors.Text =
                "MODO ANTICHEAT (VANGUARD / FACEIT) ACTIVO\r\n\r\n" +
                "- Ventilador devuelto a control automatico del BIOS (0x80).\r\n" +
                "- Handle de PawnIO cerrado y sondeo detenido.\r\n" +
                "- Pulsa 'Smart Curva' o 'Manual' cuando termines de jugar.";
            _trayIcon.Text = "qFan - Modo Anticheat (BIOS)";
        }

        private void SetMode(FanControlMode newMode)
        {
            _mode = newMode;
            _config.DefaultMode = newMode;
            _config.Save();
            UpdateModeButtons();

            if (newMode == FanControlMode.Anticheat)
            {
                EnterAnticheatMode();
                return;
            }

            if (!_ec.IsConnected)
            {
                TryConnectAndStart();
                return;
            }

            ApplyCurrentModeToEc(0);
            if (!_pollTimer.Enabled) _pollTimer.Start();
            OnPollTick(this, EventArgs.Empty);
        }

        private void UpdateModeButtons()
        {
            _btnBios.BackColor = (_mode == FanControlMode.Bios) ? AccentGreen : CardDark;
            _btnSmart.BackColor = (_mode == FanControlMode.Smart) ? ThinkRed : CardDark;
            _btnManual.BackColor = (_mode == FanControlMode.Manual) ? AccentAmber : CardDark;
            _btnAnticheat.BackColor = (_mode == FanControlMode.Anticheat) ? AccentBlue : CardDark;
        }

        private void OnManualTrackScroll(object sender, EventArgs e)
        {
            _config.ManualLevel = _trkManual.Value;
            _lblManualVal.Text = _trkManual.Value.ToString();
            if (_mode == FanControlMode.Manual && _ec.IsConnected)
            {
                _ec.SetManualLevel(_config.ManualLevel);
                _config.Save();
            }
        }

        private void ApplyCurrentModeToEc(int currentMaxTemp)
        {
            if (!_ec.IsConnected) return;

            if (_mode == FanControlMode.Bios)
            {
                _ec.SetBiosAuto();
            }
            else if (_mode == FanControlMode.Manual)
            {
                if (currentMaxTemp >= _config.EmergencyBiosTempC)
                {
                    _ec.SetBiosAuto();
                    _lblStatus.Text = "ALERTA TERMICA (>= " + _config.EmergencyBiosTempC + " C): BIOS Auto activado por seguridad.";
                }
                else
                {
                    _ec.SetManualLevel(_config.ManualLevel);
                }
            }
            else if (_mode == FanControlMode.Smart)
            {
                if (currentMaxTemp >= _config.EmergencyBiosTempC)
                {
                    _ec.SetBiosAuto();
                    _lblStatus.Text = "ALERTA TERMICA (>= " + _config.EmergencyBiosTempC + " C): BIOS Auto activado por seguridad.";
                }
                else if (currentMaxTemp > 0)
                {
                    int target = _config.EvaluateSmartLevel(currentMaxTemp, _lastSmartLevel);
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

                        // Debounce: 2 ticks to step UP, 3 ticks to step DOWN (prevents fan hunting)
                        int requiredTicks = (target > _lastSmartLevel) ? 2 : 3;
                        if (_pendingSmartTicks >= requiredTicks)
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
                    _ec.SetManualLevel(_lastSmartLevel);
                }
            }
        }

        private void OnPollTick(object sender, EventArgs e)
        {
            if (!_ec.IsConnected || _mode == FanControlMode.Anticheat) return;

            EcSnapshot snap = _ec.ReadSnapshot();
            if (!snap.Valid)
            {
                _lblStatus.Text = "Lectura EC omitida (reintentando en el siguiente ciclo)...";
                return;
            }

            // Detect if Lenovo Intelligent Thermal Solution (LITSSVC) or BIOS reset 0x2F back to 0x80
            if ((_mode == FanControlMode.Manual || _mode == FanControlMode.Smart) && (snap.FanControlByte & 0x80) != 0)
            {
                _biosOverrideCount++;
                if (_biosOverrideCount >= 2)
                {
                    _lblStatus.Text = "Aviso: el BIOS o Lenovo Thermal Service (LITSSVC) esta reiniciando el ventilador.";
                }
            }
            else
            {
                _biosOverrideCount = 0;
            }

            ApplyCurrentModeToEc(snap.MaxTempC);

            _lblTempBig.Text = snap.MaxTempC + " °C";
            _lblTempBig.ForeColor = (snap.MaxTempC >= 80) ? ThinkRed : ((snap.MaxTempC >= 65) ? AccentAmber : AccentGreen);
            _lblRpmBig.Text = snap.FanRpm + " RPM";
            _lblStateBig.Text = ThinkPadEC.DescribeFanByte(snap.FanControlByte);
            _lblStateBig.ForeColor = TextLight;

            StringBuilder sb = new StringBuilder();
            int col = 0;
            foreach (KeyValuePair<string, int> kv in snap.Sensors)
            {
                sb.AppendFormat("{0,-5}: {1,3} C   ", kv.Key, kv.Value);
                col++;
                if (col % 3 == 0) sb.AppendLine();
            }
            if (snap.Sensors.Count == 0)
            {
                sb.AppendLine("No se leyeron sensores activos en 0x78-0x7F / 0xC0-0xC3.");
            }
            sb.AppendLine();
            sb.AppendFormat("Registro 0x2F: 0x{0:X2} | Modo: {1} | Failsafe BIOS: >= {2} C",
                snap.FanControlByte, _mode.ToString(), _config.EmergencyBiosTempC);
            _txtSensors.Text = sb.ToString();

            string trayText = string.Format("qFan: {0} C | {1} RPM ({2})", snap.MaxTempC, snap.FanRpm, _mode);
            _trayIcon.Text = trayText.Length > 63 ? trayText.Substring(0, 63) : trayText;
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                // Always hand fan back to BIOS before sleep/hibernate
                if (_ec.IsConnected) _ec.SetBiosAuto();
            }
            else if (e.Mode == PowerModes.Resume)
            {
                if (_mode != FanControlMode.Anticheat && _ec.IsConnected)
                {
                    ApplyCurrentModeToEc(0);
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
            _ec.Disconnect(true);
            base.OnFormClosing(e);
        }
    }
}
