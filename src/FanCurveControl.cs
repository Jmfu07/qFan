using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ThinkFanControl
{
    /// <summary>
    /// Interactive double-buffered GDI+ Fan Curve Editor:
    /// - Drag nodes with left mouse button (clamped safely between neighbors)
    /// - Right-click empty area to add node, right-click middle node to remove
    /// - Displays hysteresis cool-down band and live CPU/Max temp dot
    /// </summary>
    public sealed class FanCurveControl : Control
    {
        private const int MinTemp = 30;
        private const int MaxTemp = 100;
        private const int MaxOrder = 8; // 0..7 + 8 (=64 MAX)

        private List<FanCurveStep> _steps = new List<FanCurveStep>();
        private int _hysteresisC = 4;
        private int _liveTempC = 0;
        private byte _liveFanByte = 0x80;

        private int _dragIndex = -1;
        private int _hoverIndex = -1;

        public event EventHandler CurveChanged;

        private static readonly Color BgPlot = Color.FromArgb(24, 25, 30);
        private static readonly Color GridLine = Color.FromArgb(46, 48, 56);
        private static readonly Color AxisText = Color.FromArgb(145, 150, 162);
        private static readonly Color ThinkRed = Color.FromArgb(226, 35, 26);
        private static readonly Color CurveFill = Color.FromArgb(42, 226, 35, 26);
        private static readonly Color HystLine = Color.FromArgb(130, 52, 130, 226);
        private static readonly Color LiveGreen = Color.FromArgb(42, 205, 108);

        public FanCurveControl()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint |
                ControlStyles.ResizeRedraw,
                true);
            Cursor = Cursors.Cross;
        }

        public void SetCurve(List<FanCurveStep> steps, int hysteresisC)
        {
            _steps = steps ?? new List<FanCurveStep>();
            _hysteresisC = hysteresisC;
            Invalidate();
        }

        public void SetHysteresis(int hysteresisC)
        {
            _hysteresisC = hysteresisC;
            Invalidate();
        }

        public void UpdateLiveTelemetry(int tempC, byte fanByte)
        {
            _liveTempC = tempC;
            _liveFanByte = fanByte;
            Invalidate();
        }

        private Rectangle PlotRect
        {
            get { return new Rectangle(42, 14, Math.Max(60, Width - 58), Math.Max(50, Height - 40)); }
        }

        private float TempToX(int temp, Rectangle plot)
        {
            float t = Math.Max(MinTemp, Math.Min(MaxTemp, temp));
            return plot.Left + ((t - MinTemp) / (float)(MaxTemp - MinTemp)) * plot.Width;
        }

        private float OrderToY(int order, Rectangle plot)
        {
            float o = Math.Max(0, Math.Min(MaxOrder, order));
            return plot.Bottom - (o / (float)MaxOrder) * plot.Height;
        }

        private int XToTemp(int x, Rectangle plot)
        {
            float ratio = (x - plot.Left) / (float)plot.Width;
            int t = (int)Math.Round(MinTemp + ratio * (MaxTemp - MinTemp));
            return Math.Max(MinTemp, Math.Min(98, t));
        }

        private int YToOrder(int y, Rectangle plot)
        {
            float ratio = (plot.Bottom - y) / (float)plot.Height;
            int o = (int)Math.Round(ratio * MaxOrder);
            return Math.Max(0, Math.Min(MaxOrder, o));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Rectangle plot = PlotRect;
            using (SolidBrush bg = new SolidBrush(BgPlot))
            {
                g.FillRectangle(bg, plot);
            }

            using (Pen gridPen = new Pen(GridLine, 1f))
            using (SolidBrush txtBrush = new SolidBrush(AxisText))
            using (Font axisFont = new Font("Segoe UI", 7.5f))
            {
                // Horizontal level grid (0..7, MAX)
                for (int ord = 0; ord <= MaxOrder; ord++)
                {
                    float y = OrderToY(ord, plot);
                    g.DrawLine(gridPen, plot.Left, y, plot.Right, y);
                    string lbl = (ord == 8) ? "MAX" : ord.ToString();
                    SizeF sz = g.MeasureString(lbl, axisFont);
                    g.DrawString(lbl, axisFont, txtBrush, plot.Left - sz.Width - 5, y - sz.Height / 2f);
                }

                // Vertical temp grid (30..100 step 10)
                for (int t = MinTemp; t <= MaxTemp; t += 10)
                {
                    float x = TempToX(t, plot);
                    g.DrawLine(gridPen, x, plot.Top, x, plot.Bottom);
                    string lbl = t + "°";
                    SizeF sz = g.MeasureString(lbl, axisFont);
                    g.DrawString(lbl, axisFont, txtBrush, x - sz.Width / 2f, plot.Bottom + 4);
                }
            }

            if (_steps != null && _steps.Count > 0)
            {
                // Build step-function polygon & lines
                List<PointF> stepPts = new List<PointF>();
                List<PointF> hystPts = new List<PointF>();

                float startY = OrderToY(0, plot);
                float firstX = TempToX(_steps[0].TempC, plot);
                stepPts.Add(new PointF(plot.Left, startY));
                stepPts.Add(new PointF(firstX, startY));

                float firstHx = TempToX(_steps[0].TempC - _hysteresisC, plot);
                hystPts.Add(new PointF(plot.Left, startY));
                hystPts.Add(new PointF(firstHx, startY));

                for (int i = 0; i < _steps.Count; i++)
                {
                    float x = TempToX(_steps[i].TempC, plot);
                    float y = OrderToY(AppConfig.LevelToOrder(_steps[i].Level), plot);
                    stepPts.Add(new PointF(x, y));
                    if (i + 1 < _steps.Count)
                    {
                        float nextX = TempToX(_steps[i + 1].TempC, plot);
                        stepPts.Add(new PointF(nextX, y));
                    }
                    else
                    {
                        stepPts.Add(new PointF(plot.Right, y));
                    }

                    float hx = TempToX(_steps[i].TempC - _hysteresisC, plot);
                    hystPts.Add(new PointF(hx, y));
                    if (i + 1 < _steps.Count)
                    {
                        float nextHx = TempToX(_steps[i + 1].TempC - _hysteresisC, plot);
                        hystPts.Add(new PointF(nextHx, y));
                    }
                    else
                    {
                        hystPts.Add(new PointF(plot.Right, y));
                    }
                }

                // Shaded area under curve
                List<PointF> poly = new List<PointF>(stepPts);
                poly.Add(new PointF(plot.Right, plot.Bottom));
                poly.Add(new PointF(plot.Left, plot.Bottom));
                using (SolidBrush fillBrush = new SolidBrush(CurveFill))
                {
                    g.FillPolygon(fillBrush, poly.ToArray());
                }

                // Hysteresis dashed cool-down curve
                using (Pen hPen = new Pen(HystLine, 1.3f))
                {
                    hPen.DashStyle = DashStyle.Dash;
                    g.DrawLines(hPen, hystPts.ToArray());
                }

                // Main active step curve
                using (Pen cPen = new Pen(ThinkRed, 2.2f))
                {
                    g.DrawLines(cPen, stepPts.ToArray());
                }

                // Draw draggable nodes
                for (int i = 0; i < _steps.Count; i++)
                {
                    float nx = TempToX(_steps[i].TempC, plot);
                    float ny = OrderToY(AppConfig.LevelToOrder(_steps[i].Level), plot);
                    bool active = (i == _dragIndex || i == _hoverIndex);
                    float r = active ? 6.5f : 4.8f;

                    using (SolidBrush nb = new SolidBrush(active ? Color.FromArgb(255, 230, 0) : ThinkRed))
                    using (Pen np = new Pen(Color.White, 1.3f))
                    {
                        g.FillEllipse(nb, nx - r, ny - r, r * 2, r * 2);
                        g.DrawEllipse(np, nx - r, ny - r, r * 2, r * 2);
                    }
                }

                // Hover/drag tooltip badge inside plot
                int badgeIdx = (_dragIndex >= 0) ? _dragIndex : _hoverIndex;
                if (badgeIdx >= 0 && badgeIdx < _steps.Count)
                {
                    FanCurveStep st = _steps[badgeIdx];
                    string lvlTxt = (st.Level >= 64) ? "MAX (64)" : ("Nivel " + st.Level);
                    string tip = string.Format("Punto #{0}: {1} °C -> {2} (baja a {3} °C)",
                        badgeIdx + 1, st.TempC, lvlTxt, st.TempC - _hysteresisC);
                    using (Font f = new Font("Segoe UI Semibold", 8f))
                    using (SolidBrush bgB = new SolidBrush(Color.FromArgb(215, 18, 18, 22)))
                    using (SolidBrush fgB = new SolidBrush(Color.FromArgb(255, 230, 80)))
                    {
                        SizeF sz = g.MeasureString(tip, f);
                        RectangleF box = new RectangleF(plot.Left + 6, plot.Top + 5, sz.Width + 10, sz.Height + 4);
                        g.FillRectangle(bgB, box);
                        g.DrawString(tip, f, fgB, box.Left + 5, box.Top + 2);
                    }
                }
            }

            // Live current operating point marker
            if (_liveTempC > 0)
            {
                int liveOrd = 0;
                if ((_liveFanByte & 0x80) == 0)
                {
                    liveOrd = ((_liveFanByte & 0x40) != 0) ? 8 : (_liveFanByte & 0x07);
                }
                float lx = TempToX(_liveTempC, plot);
                float ly = OrderToY(liveOrd, plot);

                using (Pen vLine = new Pen(Color.FromArgb(100, 42, 205, 108), 1f))
                {
                    vLine.DashStyle = DashStyle.Dot;
                    g.DrawLine(vLine, lx, plot.Top, lx, plot.Bottom);
                }
                using (SolidBrush glow = new SolidBrush(Color.FromArgb(75, 42, 205, 108)))
                using (SolidBrush dot = new SolidBrush(LiveGreen))
                using (Pen border = new Pen(Color.White, 1.3f))
                {
                    g.FillEllipse(glow, lx - 9, ly - 9, 18, 18);
                    g.FillEllipse(dot, lx - 4.5f, ly - 4.5f, 9, 9);
                    g.DrawEllipse(border, lx - 4.5f, ly - 4.5f, 9, 9);
                }
            }

            using (Pen borderPen = new Pen(Color.FromArgb(62, 65, 75), 1f))
            {
                g.DrawRectangle(borderPen, plot);
            }
        }

        private int HitTestNode(Point pt)
        {
            if (_steps == null) return -1;
            Rectangle plot = PlotRect;
            int best = -1;
            float bestDistSq = 13f * 13f;

            for (int i = 0; i < _steps.Count; i++)
            {
                float nx = TempToX(_steps[i].TempC, plot);
                float ny = OrderToY(AppConfig.LevelToOrder(_steps[i].Level), plot);
                float dx = pt.X - nx;
                float dy = pt.Y - ny;
                float d2 = dx * dx + dy * dy;
                if (d2 <= bestDistSq)
                {
                    bestDistSq = d2;
                    best = i;
                }
            }
            return best;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (_steps == null) return;

            int hit = HitTestNode(e.Location);

            if (e.Button == MouseButtons.Left)
            {
                if (hit >= 0)
                {
                    _dragIndex = hit;
                    Capture = true;
                    Invalidate();
                }
            }
            else if (e.Button == MouseButtons.Right)
            {
                Rectangle plot = PlotRect;
                if (hit >= 0)
                {
                    // Remove node if at least 3 nodes remain
                    if (_steps.Count > 3)
                    {
                        _steps.RemoveAt(hit);
                        _hoverIndex = -1;
                        FireCurveChanged();
                        Invalidate();
                    }
                }
                else if (plot.Contains(e.Location) && _steps.Count < 9)
                {
                    int newTemp = XToTemp(e.X, plot);
                    int newLvl = AppConfig.OrderToLevel(YToOrder(e.Y, plot));
                    // Avoid duplicate temperature
                    foreach (FanCurveStep s in _steps)
                    {
                        if (Math.Abs(s.TempC - newTemp) < 2) return;
                    }
                    _steps.Add(new FanCurveStep(newTemp, newLvl));
                    _steps.Sort(delegate(FanCurveStep a, FanCurveStep b) { return a.TempC.CompareTo(b.TempC); });
                    FireCurveChanged();
                    Invalidate();
                }
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_steps == null) return;

            Rectangle plot = PlotRect;
            if (_dragIndex >= 0 && _dragIndex < _steps.Count)
            {
                int minT = (_dragIndex > 0) ? (_steps[_dragIndex - 1].TempC + 2) : 32;
                int maxT = (_dragIndex + 1 < _steps.Count) ? (_steps[_dragIndex + 1].TempC - 2) : 96;
                if (minT > maxT) minT = maxT;

                int newT = Math.Max(minT, Math.Min(maxT, XToTemp(e.X, plot)));
                int minOrd = (_dragIndex > 0) ? AppConfig.LevelToOrder(_steps[_dragIndex - 1].Level) : 0;
                int maxOrd = (_dragIndex + 1 < _steps.Count) ? AppConfig.LevelToOrder(_steps[_dragIndex + 1].Level) : MaxOrder;
                int newOrd = Math.Max(minOrd, Math.Min(maxOrd, YToOrder(e.Y, plot)));

                _steps[_dragIndex].TempC = newT;
                _steps[_dragIndex].Level = AppConfig.OrderToLevel(newOrd);
                Invalidate();
                return;
            }

            int hit = HitTestNode(e.Location);
            if (hit != _hoverIndex)
            {
                _hoverIndex = hit;
                Cursor = (hit >= 0) ? Cursors.Hand : Cursors.Cross;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragIndex >= 0)
            {
                _dragIndex = -1;
                Capture = false;
                FireCurveChanged();
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_dragIndex < 0 && _hoverIndex != -1)
            {
                _hoverIndex = -1;
                Invalidate();
            }
        }

        private void FireCurveChanged()
        {
            EventHandler h = CurveChanged;
            if (h != null) h(this, EventArgs.Empty);
        }
    }
}
