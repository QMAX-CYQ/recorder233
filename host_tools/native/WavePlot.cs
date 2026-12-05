using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace RecorderViewer
{
    internal sealed class Curve
    {
        internal string Name;
        internal Color Color;
        internal double Offset;
        internal List<Sample> Samples;
        internal double X(int index) { return Samples[index].Tick + Offset; }
        internal int LowerBound(double x)
        {
            int first = 0, last = Samples.Count;
            while (first < last)
            {
                int mid = first + (last - first) / 2;
                if (X(mid) < x) first = mid + 1;
                else last = mid;
            }
            return first;
        }
    }

    // Graphite palette, legend layout and cursor presentation adapted from FluxScope
    // (ChengJiaAI, MIT). See FLUXSCOPE-NOTICE.md and the upstream LICENSE.
    internal sealed class WavePlot : Control
    {
        internal static readonly Color[] Palette = {
            Color.FromArgb(56, 189, 248), Color.FromArgb(167, 139, 250), Color.FromArgb(52, 211, 153),
            Color.FromArgb(251, 113, 133), Color.FromArgb(250, 204, 21), Color.FromArgb(129, 140, 248)
        };
        internal static readonly Color CanvasColor = Color.FromArgb(20, 20, 22);
        internal static readonly Color PanelColor = Color.FromArgb(32, 33, 37);
        internal static readonly Color TextColor = Color.FromArgb(230, 231, 235);
        private static readonly Color GridColor = Color.FromArgb(37, 38, 43);
        private static readonly Color ChipColor = Color.FromArgb(27, 28, 32);
        private static readonly Color BorderColor = Color.FromArgb(45, 47, 54);
        private static readonly Color MutedColor = Color.FromArgb(152, 156, 166);
        private static readonly Color CursorOne = Color.FromArgb(6, 182, 212);
        private static readonly Color CursorTwo = Color.FromArgb(245, 158, 11);
        internal const string Hint = "拖动平移 · 滚轮缩放 · 单击标点 · 双击添加游标";
        private const int PaddingLeft = 68, PaddingTop = 52, PaddingRight = 24, PaddingBottom = 44;
        private readonly List<Curve> curves = new List<Curve>();
        private readonly HashSet<List<Sample>> visibleSamples = new HashSet<List<Sample>>();
        private readonly List<Mark> marks = new List<Mark>();
        private readonly List<double> cursors = new List<double>(2);
        private readonly Timer clickDelay;
        private readonly Font axisFont = new Font("Consolas", 9F);
        private double? hoverTime;
        private View view, full, dragView;
        private Point dragStart, pendingPoint;
        private bool dragging, moved, skipClick;
        private int dragCursor = -1;
        private long? clockOrigin;
        internal event Action<string> ReadoutChanged;

        private struct View
        {
            internal double Left, Right, Bottom, Top;
            internal double Width { get { return Right - Left; } }
            internal double Height { get { return Top - Bottom; } }
        }

        private sealed class Mark
        {
            internal double X, Y;
            internal string Label;
            internal List<Sample> Samples;
        }

        internal WavePlot()
        {
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            DoubleBuffered = true;
            BackColor = CanvasColor;
            TabStop = true;
            clickDelay = new Timer { Interval = SystemInformation.DoubleClickTime + 20 };
            clickDelay.Tick += delegate { clickDelay.Stop(); AddSampleMark(pendingPoint); };
            ResetView();
        }

        private Rectangle PlotArea
        {
            get { return new Rectangle(PaddingLeft, PaddingTop,
                Math.Max(1, ClientSize.Width - PaddingLeft - PaddingRight),
                Math.Max(1, ClientSize.Height - PaddingTop - PaddingBottom)); }
        }

        internal void SetCurves(IEnumerable<Curve> next, long? origin, bool preserveView)
        {
            curves.Clear();
            curves.AddRange(next);
            visibleSamples.Clear();
            clockOrigin = origin;
            hoverTime = null;
            clickDelay.Stop();
            if (!preserveView) ClearMarks();
            double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
            double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
            foreach (var curve in curves)
            {
                visibleSamples.Add(curve.Samples);
                minX = Math.Min(minX, curve.X(0));
                maxX = Math.Max(maxX, curve.X(curve.Samples.Count - 1));
                foreach (var sample in curve.Samples)
                {
                    minY = Math.Min(minY, sample.Value);
                    maxY = Math.Max(maxY, sample.Value);
                }
            }
            if (curves.Count == 0)
            {
                full = new View { Left = 0, Right = 1000, Bottom = -1, Top = 1 };
            }
            else
            {
                double xPad = Math.Max(1, (maxX - minX) * 0.025);
                double yPad = maxY == minY ? Math.Max(1e-9, Math.Abs(maxY) * 0.1) : (maxY - minY) * 0.05;
                full = new View { Left = minX - xPad, Right = maxX + xPad, Bottom = minY - yPad, Top = maxY + yPad };
            }
            if (preserveView) Invalidate();
            else ResetView();
        }

        internal void ResetView() { view = full; Invalidate(); }
        internal void ClearMarks()
        {
            clickDelay.Stop();
            marks.Clear();
            cursors.Clear();
            Publish(Hint);
            Invalidate();
        }

        internal int CurveCount { get { return curves.Count; } }
        internal int MarkCount { get { return marks.Count; } }
        internal int CursorCount { get { return cursors.Count; } }
        internal double VisibleLeft { get { return view.Left; } }
        internal double VisibleWidth { get { return view.Width; } }

        private double ToX(int pixel, Rectangle plot)
        {
            return view.Left + (pixel - plot.Left) * view.Width / plot.Width;
        }

        private PointF PointAt(double x, double y, Rectangle plot)
        {
            double px = (x - view.Left) * plot.Width / view.Width;
            double py = (view.Top - y) * plot.Height / view.Height;
            return new PointF((float)(plot.Left + Clamp(px, -100000, 100000)),
                (float)(plot.Top + Clamp(py, -100000, 100000)));
        }

        private static double Clamp(double value, double low, double high)
        {
            return Math.Max(low, Math.Min(value, high));
        }

        private static double Step(double span, int target)
        {
            double desired = span / Math.Max(1, target);
            if (desired <= 0 || double.IsInfinity(desired)) return 1;
            double power = Math.Pow(10, Math.Floor(Math.Log10(desired)));
            double scaled = desired / power;
            return power * (scaled >= 5 ? 5 : scaled >= 2 ? 2 : 1);
        }

        private string FormatX(double value, bool fullText)
        {
            if (!clockOrigin.HasValue) return value.ToString("0.###", CultureInfo.InvariantCulture) + " ms";
            var ticks = (clockOrigin.Value + value) * TimeSpan.TicksPerMillisecond;
            if (ticks < 0 || ticks > DateTime.MaxValue.Ticks) return "–";
            var date = new DateTime((long)ticks);
            return date.ToString(fullText || view.Width >= 86400000 ? "MM-dd HH:mm:ss.fff" : "HH:mm:ss.fff");
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            var plot = PlotArea;
            if (plot.Width < 2 || plot.Height < 2) return;
            using (var grid = new Pen(GridColor))
            using (var border = new Pen(BorderColor))
            using (var ink = new SolidBrush(MutedColor))
            using (var center = new StringFormat { Alignment = StringAlignment.Center })
            using (var right = new StringFormat { Alignment = StringAlignment.Far })
            {
                DrawLegend(g, plot);
                if (view.Width > 0 && view.Height > 0 && !double.IsInfinity(view.Width) && !double.IsInfinity(view.Height))
                {
                    double xStep = Step(view.Width, plot.Width / 115);
                    double yStep = Step(view.Height, plot.Height / 50);
                    double clockPhase = clockOrigin.HasValue ? clockOrigin.Value % xStep : 0;
                    double startX = Math.Ceiling((view.Left + clockPhase) / xStep) * xStep - clockPhase;
                    double startY = Math.Ceiling(view.Bottom / yStep) * yStep;
                    float labelEnd = plot.Left;
                    for (int i = 0; i < 100 && startX + i * xStep <= view.Right; i++)
                    {
                        double tick = startX + i * xStep;
                        float px = PointAt(tick, view.Bottom, plot).X;
                        g.DrawLine(grid, px, plot.Top, px, plot.Bottom);
                        string label = FormatX(tick, false);
                        float half = g.MeasureString(label, axisFont).Width / 2;
                        if (px - half >= labelEnd && px + half <= plot.Right)
                        {
                            g.DrawString(label, axisFont, ink, px, plot.Bottom + 5, center);
                            labelEnd = px + half + 8;
                        }
                    }
                    for (int i = 0; i < 100 && startY + i * yStep <= view.Top; i++)
                    {
                        double tick = startY + i * yStep;
                        float py = PointAt(view.Left, tick, plot).Y;
                        g.DrawLine(Math.Abs(tick) < yStep * 0.001 ? border : grid, plot.Left, py, plot.Right, py);
                        g.DrawString(tick.ToString("G4", CultureInfo.InvariantCulture), axisFont, ink,
                            plot.Left - 6, py - Font.Height / 2, right);
                    }
                    var state = g.Save();
                    g.SetClip(plot);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    if (cursors.Count == 2)
                    {
                        float first = PointAt(Math.Min(cursors[0], cursors[1]), view.Bottom, plot).X;
                        float last = PointAt(Math.Max(cursors[0], cursors[1]), view.Bottom, plot).X;
                        using (var band = new SolidBrush(Color.FromArgb(18, CursorOne)))
                            g.FillRectangle(band, first, plot.Top, last - first, plot.Height);
                    }
                    foreach (var curve in curves) DrawCurve(g, curve, plot);
                    if (hoverTime.HasValue && hoverTime.Value >= view.Left && hoverTime.Value <= view.Right)
                    {
                        float px = PointAt(hoverTime.Value, view.Bottom, plot).X;
                        using (var hover = new Pen(Color.FromArgb(80, TextColor)) { DashPattern = new[] { 4F, 4F } })
                            g.DrawLine(hover, px, plot.Top, px, plot.Bottom);
                    }
                    for (int i = 0; i < cursors.Count; i++) DrawCursor(g, plot, i, center);
                    using (var dot = new SolidBrush(TextColor))
                        foreach (var mark in marks)
                        {
                            if (!visibleSamples.Contains(mark.Samples)) continue;
                            var p = PointAt(mark.X, mark.Y, plot);
                            g.FillEllipse(dot, p.X - 3.5f, p.Y - 3.5f, 7, 7);
                        }
                    g.Restore(state);
                }
                g.DrawRectangle(border, plot);
                if (curves.Count == 0)
                    g.DrawString("打开 TXT 日志，或勾选要显示的通道", Font, ink,
                        plot.Left + plot.Width / 2f, plot.Top + plot.Height / 2f, center);
                g.DrawString(clockOrigin.HasValue ? "估算时间" : "采样 tick", Font, ink,
                    plot.Left + plot.Width / 2f, plot.Bottom + 23, center);
            }
        }

        private void DrawLegend(Graphics graphics, Rectangle plot)
        {
            const int chipHeight = 18, rowHeight = 21, gutter = 6;
            int x = plot.Left, y = 5;
            using (var frame = new Pen(BorderColor))
            using (var background = new SolidBrush(ChipColor))
            using (var primary = new SolidBrush(TextColor))
            using (var secondary = new SolidBrush(MutedColor))
            using (var labelFormat = new StringFormat { Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center })
            {
                var title = new Rectangle(x, y, 58, chipHeight);
                graphics.FillRectangle(background, title);
                graphics.DrawRectangle(frame, title);
                graphics.DrawString("采样值", Font, secondary,
                    new RectangleF(x + 6, y, 50, chipHeight), labelFormat);
                x += title.Width + gutter;
                foreach (var curve in curves)
                {
                    int nameWidth = Math.Min(145, (int)Math.Ceiling(graphics.MeasureString(curve.Name, Font).Width));
                    int width = 17 + nameWidth + 66;
                    if (x + width > plot.Right && x > plot.Left)
                    {
                        x = plot.Left;
                        y += rowHeight;
                    }
                    if (y + chipHeight >= plot.Top || x + width > plot.Right) break;
                    var bounds = new Rectangle(x, y, width, chipHeight);
                    graphics.FillRectangle(background, bounds);
                    graphics.DrawRectangle(frame, bounds);
                    using (var swatch = new SolidBrush(curve.Color))
                        graphics.FillRectangle(swatch, x + 5, y + 8, 9, 2);
                    graphics.DrawString(curve.Name, Font, primary,
                        new RectangleF(x + 17, y, nameWidth, chipHeight), labelFormat);
                    string reading = HoverReading(curve);
                    graphics.DrawString(reading, axisFont, secondary,
                        new RectangleF(x + 18 + nameWidth, y, 63, chipHeight), labelFormat);
                    x += width + gutter;
                }
            }
        }

        private string HoverReading(Curve curve)
        {
            if (!hoverTime.HasValue) return "";
            double x = hoverTime.Value;
            if (x < curve.X(0) || x > curve.X(curve.Samples.Count - 1)) return "";
            int next = curve.LowerBound(x);
            if (next > 0 && (next == curve.Samples.Count ||
                x - curve.X(next - 1) < curve.X(next) - x)) next--;
            return curve.Samples[next].Value.ToString("G5", CultureInfo.InvariantCulture);
        }

        private void DrawCursor(Graphics graphics, Rectangle plot, int index, StringFormat center)
        {
            float px = (float)Math.Round(PointAt(cursors[index], view.Bottom, plot).X) + 0.5f;
            var color = index == 0 ? CursorOne : CursorTwo;
            using (var line = new Pen(color, 1.3F) { DashPattern = new[] { 5F, 3F } })
                graphics.DrawLine(line, px, plot.Top, px, plot.Bottom);
            using (var tag = new SolidBrush(color))
            using (var ink = new SolidBrush(CanvasColor))
            {
                graphics.FillRectangle(tag, px - 11, plot.Top, 22, 14);
                graphics.DrawString("T" + (index + 1), axisFont, ink, px, plot.Top, center);
            }
        }

        private void DrawCurve(Graphics g, Curve curve, Rectangle plot)
        {
            int start = Math.Max(0, curve.LowerBound(view.Left) - 1);
            int end = Math.Min(curve.Samples.Count, curve.LowerBound(view.Right) + 1);
            if (end <= start) return;
            var points = new List<PointF>();
            if (end - start <= plot.Width * 2)
            {
                for (int i = start; i < end; i++)
                    points.Add(PointAt(curve.X(i), curve.Samples[i].Value, plot));
            }
            else
            {
                for (int i = start; i < end;)
                {
                    int bucket = (int)PointAt(curve.X(i), 0, plot).X;
                    int min = i, max = i;
                    do
                    {
                        if (curve.Samples[i].Value < curve.Samples[min].Value) min = i;
                        if (curve.Samples[i].Value > curve.Samples[max].Value) max = i;
                        i++;
                    } while (i < end && (int)PointAt(curve.X(i), 0, plot).X == bucket);
                    int first = Math.Min(min, max), last = Math.Max(min, max);
                    points.Add(PointAt(curve.X(first), curve.Samples[first].Value, plot));
                    if (last != first) points.Add(PointAt(curve.X(last), curve.Samples[last].Value, plot));
                }
            }
            if (points.Count > 1)
            {
                using (var pen = new Pen(curve.Color, 1.55f)) g.DrawLines(pen, points.ToArray());
            }
            else
            {
                var p = points[0];
                using (var brush = new SolidBrush(curve.Color)) g.FillEllipse(brush, p.X - 2, p.Y - 2, 4, 4);
            }
        }

        private void Publish(string text)
        {
            var callback = ReadoutChanged;
            if (callback != null) callback(text);
        }

        private void AddSampleMark(Point point)
        {
            var plot = PlotArea;
            if (!plot.Contains(point)) return;
            const int radius = 12;
            double left = ToX(point.X - radius, plot), right = ToX(point.X + radius, plot);
            double best = radius * radius;
            Mark selected = null;
            foreach (var curve in curves)
                for (int i = curve.LowerBound(left); i < curve.Samples.Count && curve.X(i) <= right; i++)
                {
                    var p = PointAt(curve.X(i), curve.Samples[i].Value, plot);
                    if (!plot.Contains((int)p.X, (int)p.Y)) continue;
                    double distance = (p.X - point.X) * (p.X - point.X) + (p.Y - point.Y) * (p.Y - point.Y);
                    if (distance > best) continue;
                    best = distance;
                    selected = new Mark { X = curve.X(i), Y = curve.Samples[i].Value, Label = curve.Name,
                        Samples = curve.Samples };
                }
            if (selected == null) return;
            marks.Add(selected);
            Publish(selected.Label + "  ·  " + FormatX(selected.X, true) +
                "  ·  Y = " + selected.Y.ToString("G10", CultureInfo.InvariantCulture));
            Invalidate();
        }

        private void PublishCursors()
        {
            if (cursors.Count == 0) return;
            var text = "T1  " + FormatX(cursors[0], true);
            if (cursors.Count > 1)
                text += "   ·   T2  " + FormatX(cursors[1], true) +
                    "   ·   Δt  " + Math.Abs(cursors[1] - cursors[0]).ToString("0.###", CultureInfo.InvariantCulture) + " ms";
            Publish(text);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Focus(); }
        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverTime = null;
            Invalidate();
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            moved = false;
            skipClick = false;
            var plot = PlotArea;
            if (curves.Count == 0 || !plot.Contains(e.Location)) return;
            dragStart = e.Location;
            dragView = view;
            dragging = true;
            dragCursor = cursors.FindIndex(x => Math.Abs(PointAt(x, view.Top, plot).X - e.X) <= 6);
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging || e.Button != MouseButtons.Left)
            {
                var hoverArea = PlotArea;
                bool inside = curves.Count > 0 && hoverArea.Contains(e.Location);
                hoverTime = inside ? (double?)ToX(e.X, hoverArea) : null;
                Cursor = inside ? Cursors.Cross : Cursors.Default;
                if (inside || curves.Count > 0) Invalidate();
                return;
            }
            int dx = e.X - dragStart.X, dy = e.Y - dragStart.Y;
            if (!moved && dx * dx + dy * dy < 16) return;
            moved = true;
            hoverTime = null;
            clickDelay.Stop();
            var plot = PlotArea;
            if (dragCursor >= 0)
            {
                cursors[dragCursor] = ToX(e.X, plot);
                PublishCursors();
            }
            else
            {
                var shiftX = -dx * dragView.Width / plot.Width;
                var shiftY =  dy * dragView.Height / plot.Height;
                view = new View { Left = dragView.Left + shiftX, Right = dragView.Right + shiftX,
                    Bottom = dragView.Bottom + shiftY, Top = dragView.Top + shiftY };
                Cursor = Cursors.SizeAll;
            }
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            dragging = false;
            Capture = false;
            Cursor = Cursors.Default;
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left || moved || skipClick || curves.Count == 0) return;
            pendingPoint = e.Location;
            clickDelay.Stop();
            clickDelay.Start();
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left || curves.Count == 0) return;
            clickDelay.Stop();
            skipClick = true;
            var plot = PlotArea;
            if (e.X < plot.Left || e.X > plot.Right || e.Y < plot.Top) return;
            if (cursors.Count == 2) cursors.RemoveAt(0);
            cursors.Add(ToX(e.X, plot));
            PublishCursors();
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (curves.Count == 0) return;
            var plot = PlotArea;
            bool insideX = e.X >= plot.Left && e.X <= plot.Right;
            bool insideY = e.Y >= plot.Top && e.Y <= plot.Bottom;
            var keys = ModifierKeys;
            double factor = Math.Pow(1.2, -e.Delta / 120.0);
            if (insideX && (keys & Keys.Control) == 0 && view.Width * factor >= 1 && view.Width * factor <= full.Width * 100)
            {
                double pivot = ToX(e.X, plot);
                view.Left = pivot + (view.Left - pivot) * factor;
                view.Right = pivot + (view.Right - pivot) * factor;
            }
            if (insideY && (keys & Keys.Shift) == 0 && view.Height * factor > full.Height * 1e-8 &&
                view.Height * factor <= full.Height * 100)
            {
                double pivot = view.Top - (e.Y - plot.Top) * view.Height / plot.Height;
                view.Bottom = pivot + (view.Bottom - pivot) * factor;
                view.Top = pivot + (view.Top - pivot) * factor;
            }
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                clickDelay.Dispose();
                axisFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
