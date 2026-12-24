using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BetterTablet.Core;

namespace BetterTablet.UI
{
    /// <summary>
    /// Draws the whole tablet, the active area (drag to move, drag the corner to resize) and the live pen. The pen and its
    /// trail live on their own layer: per frame only that layer is redrawn, so WPF re-renders just the small region the
    /// trail covers instead of the whole tablet (a big saving with the CPU renderer).
    /// </summary>
    public sealed class AreaEditor : FrameworkElement
    {
        public MainViewModel Vm { get; set; }
        public Engine Engine { get; set; }

        private readonly DrawingVisual _penLayer = new();
        private bool _penDrawn, _penWasInRange;

        public AreaEditor()
        {
            AddVisualChild(_penLayer);
            Focusable = true; // arrow keys
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => _penLayer;

        private static readonly Brush TabletFill = Frozen(new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x33)));
        private static readonly Pen TabletPen = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x4C))), 1));
        private static readonly Pen GridPen = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromArgb(0x30, 0x94, 0x94, 0xA8))), 1));
        private static readonly Brush AreaFill = Frozen(new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0x66, 0xAA)));
        private static readonly Pen AreaPen = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x66, 0xAA))), 1.6));
        private static readonly Brush Accent = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x66, 0xAA)));
        private static readonly Pen OutputPen = Frozen(new Pen(Accent, 2));
        private static readonly Brush Blue = Frozen(new SolidColorBrush(Color.FromRgb(0x66, 0xCC, 0xFF)));
        private static readonly Brush Sub = Frozen(new SolidColorBrush(Color.FromRgb(0x94, 0x94, 0xA8)));
        private static readonly Brush Text = Frozen(new SolidColorBrush(Color.FromRgb(0xED, 0xED, 0xF3)));
        private static readonly Typeface Font = new("Segoe UI");

        // The trail fades out: one frozen pen per alpha step instead of a new pen per segment per frame.
        private const int FadeSteps = 32;
        private static readonly Pen[] TrailPens = Enumerable.Range(0, FadeSteps)
            .Select(i => Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromArgb((byte)(200 * (1 - (double)i / FadeSteps)), 0x66, 0xCC, 0xFF))), 2)))
            .ToArray();

        private const int TrailLen = 90; // ~0.5 s at 180 Hz
        private readonly Point[] _trail = new Point[TrailLen];
        private int _trailHead, _trailCount;

        private enum Drag { None, Move, Resize }
        private Drag _drag;
        private Vector _grabOffset;
        private Point _resizeCentre; // fixed while resizing: the area itself may be pushed back from the tablet's edge

        private string _areaText, _hintText;
        private FormattedText _areaLabel, _hintLabel;
        private double _labelDpi;

        private static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

        private double TabletW => Vm?.TabletWidthMm ?? 152;
        private double TabletH => Vm?.TabletHeightMm ?? 95;

        private (double k, double ox, double oy) Fit()
        {
            const double pad = 14;
            double k = Math.Min((ActualWidth - 2 * pad) / TabletW, (ActualHeight - 2 * pad) / TabletH);
            k = Math.Max(k, 0.1);
            double ox = (ActualWidth - TabletW * k) / 2, oy = (ActualHeight - TabletH * k) / 2;
            return (k, ox, oy);
        }

        private Point ToScreen(double mx, double my) { var (k, ox, oy) = Fit(); return new Point(ox + mx * k, oy + my * k); }
        private Point ToMm(Point p) { var (k, ox, oy) = Fit(); return new Point((p.X - ox) / k, (p.Y - oy) / k); }

        /// <summary>Called once per frame by the window: sample the pen for the trail and redraw the pen layer if anything moves.</summary>
        public void Tick()
        {
            bool pen = Engine != null && Engine.PenInRange;
            if (pen != _penWasInRange)
            {
                _penWasInRange = pen;
                if (IsMouseOver) InvalidateVisual(); // the how-to hint hides while the pen is in use
            }
            if (pen)
            {
                _trail[_trailHead] = new Point(Engine.PenMmX, Engine.PenMmY);
                _trailHead = (_trailHead + 1) % TrailLen;
                _trailCount = Math.Min(_trailCount + 1, TrailLen);
            }
            else if (_trailCount > 0) _trailCount--;
            else if (!_penDrawn) return; // layer already empty
            DrawPenLayer(pen);
        }

        private void DrawPenLayer(bool pen)
        {
            using var dc = _penLayer.RenderOpen();
            _penDrawn = false;
            if (Vm == null) return;
            // Pen trail + raw (blue) and output (pink) positions
            for (int i = 1; i < _trailCount; i++)
            {
                var p0 = _trail[(_trailHead - i + TrailLen) % TrailLen];
                var p1 = _trail[(_trailHead - i - 1 + TrailLen) % TrailLen];
                dc.DrawLine(TrailPens[i * FadeSteps / _trailCount], ToScreen(p0.X, p0.Y), ToScreen(p1.X, p1.Y));
            }
            if (pen)
            {
                dc.DrawEllipse(Blue, null, ToScreen(Engine.PenMmX, Engine.PenMmY), 4, 4);
                dc.DrawEllipse(null, OutputPen, ToScreen(Engine.OutMmX, Engine.OutMmY), 6, 6);
            }
            _penDrawn = pen || _trailCount > 1;
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (Vm == null) return;
            var (k, ox, oy) = Fit();
            double tw = TabletW, th = TabletH;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

            dc.DrawRoundedRectangle(TabletFill, TabletPen, new Rect(ox, oy, tw * k, th * k), 6, 6);
            for (int x = 10; x < tw; x += 10)
                dc.DrawLine(GridPen, new Point(ox + x * k, oy), new Point(ox + x * k, oy + th * k));
            for (int y = 10; y < th; y += 10)
                dc.DrawLine(GridPen, new Point(ox, oy + y * k), new Point(ox + tw * k, oy + y * k));

            // Area (rotated around its centre)
            var a = Vm.S.Area;
            var c = ToScreen(a.X, a.Y);
            bool rotated = Math.Abs(a.Rotation) > 1e-6;
            if (rotated) dc.PushTransform(new RotateTransform(a.Rotation, c.X, c.Y));
            var areaRect = new Rect(c.X - a.Width * k / 2, c.Y - a.Height * k / 2, a.Width * k, a.Height * k);
            dc.DrawRectangle(AreaFill, AreaPen, areaRect);
            foreach (var corner in new[] { areaRect.TopLeft, areaRect.TopRight, areaRect.BottomLeft, areaRect.BottomRight })
                dc.DrawRectangle(Accent, null, new Rect(corner.X - 4, corner.Y - 4, 8, 8));
            dc.DrawEllipse(Accent, null, c, 2.5, 2.5);
            var label = Label(ref _areaText, ref _areaLabel, $"{a.Width:0.#} × {a.Height:0.#} mm", 12, Text);
            dc.DrawText(label, new Point(c.X - label.Width / 2, areaRect.Top + 6));
            if (rotated) dc.Pop();

            if (IsMouseOver && !_penWasInRange) // how-to only while the mouse is over the editor
            {
                var hint = Label(ref _hintText, ref _hintLabel, "拖曳移動（會吸附邊緣與中央，按 Alt 取消）· 拖四角縮放 · 方向鍵微調（Shift 更細）", 11, Sub);
                dc.DrawText(hint, new Point(ox + 6, oy + th * k - hint.Height - 4));
            }
        }

        protected override void OnMouseEnter(MouseEventArgs e) { base.OnMouseEnter(e); InvalidateVisual(); }
        protected override void OnMouseLeave(MouseEventArgs e) { base.OnMouseLeave(e); InvalidateVisual(); }

        /// <summary>Re-create text only when it (or the DPI) changes.</summary>
        private FormattedText Label(ref string cachedText, ref FormattedText cached, string s, double size, Brush brush)
        {
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            if (cached == null || cachedText != s || dpi != _labelDpi)
            {
                cachedText = s;
                _labelDpi = dpi;
                cached = new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Font, size, brush, dpi);
            }
            return cached;
        }

        // ---------------- interaction ----------------
        private Point ToAreaLocal(Point mm) => ToAreaLocal(mm, new Point(Vm.S.Area.X, Vm.S.Area.Y));

        private Point ToAreaLocal(Point mm, Point centre)
        {
            var a = Vm.S.Area;
            double rad = -a.Rotation * Math.PI / 180;
            double dx = mm.X - centre.X, dy = mm.Y - centre.Y;
            return new Point(dx * Math.Cos(rad) - dy * Math.Sin(rad), dx * Math.Sin(rad) + dy * Math.Cos(rad));
        }

        /// <summary>On one of the four corner handles? (<paramref name="local"/>: mm from the centre, in the area's own frame.)</summary>
        private bool OnCorner(Point local)
        {
            var a = Vm.S.Area;
            double tol = 10 / Fit().k;
            return Math.Abs(Math.Abs(local.X) - a.Width / 2) < tol && Math.Abs(Math.Abs(local.Y) - a.Height / 2) < tol;
        }

        /// <summary>Pull a centre onto the tablet's middle or against one of its edges when it is close.</summary>
        internal static double Snap(double centre, double half, double size, double reach)
        {
            if (Math.Abs(centre - size / 2) < reach) return size / 2;
            if (Math.Abs(centre - half) < reach) return half;
            if (Math.Abs(centre - (size - half)) < reach) return size - half;
            return centre;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            var (dx, dy) = e.Key switch
            {
                Key.Left => (-1.0, 0.0),
                Key.Right => (1.0, 0.0),
                Key.Up => (0.0, -1.0),
                Key.Down => (0.0, 1.0),
                _ => (0.0, 0.0),
            };
            if (Vm != null && _drag == Drag.None && (dx != 0 || dy != 0))
            {
                double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 0.1 : 1; // mm
                var a = Vm.S.Area;
                Vm.SetArea(Math.Round(a.X + dx * step, 3), Math.Round(a.Y + dy * step, 3), a.Width, a.Height);
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (Vm == null) return;
            var mm = ToMm(e.GetPosition(this));
            var local = ToAreaLocal(mm);
            var a = Vm.S.Area;
            Focus();
            if (OnCorner(local))
            {
                _drag = Drag.Resize;
                _resizeCentre = new Point(a.X, a.Y);
            }
            else if (Math.Abs(local.X) <= a.Width / 2 && Math.Abs(local.Y) <= a.Height / 2)
            {
                _drag = Drag.Move;
                _grabOffset = new Vector(a.X - mm.X, a.Y - mm.Y);
            }
            else return;
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Vm == null) return;
            var mm = ToMm(e.GetPosition(this));
            if (_drag == Drag.None)
            {
                var local = ToAreaLocal(mm);
                var a0 = Vm.S.Area;
                Cursor = OnCorner(local) ? (local.X > 0 == local.Y > 0 ? Cursors.SizeNWSE : Cursors.SizeNESW)
                    : Math.Abs(local.X) <= a0.Width / 2 && Math.Abs(local.Y) <= a0.Height / 2 ? Cursors.SizeAll : Cursors.Arrow;
                return;
            }

            var a = Vm.S.Area;
            if (_drag == Drag.Move)
            {
                double x = mm.X + _grabOffset.X, y = mm.Y + _grabOffset.Y;
                if ((Keyboard.Modifiers & ModifierKeys.Alt) == 0)
                {
                    var (halfW, halfH) = a.HalfBounds();
                    double reach = 6 / Fit().k; // 6 px on screen
                    x = Snap(x, halfW, TabletW, reach);
                    y = Snap(y, halfH, TabletH, reach);
                }
                Vm.SetArea(Math.Round(x, 3), Math.Round(y, 3), a.Width, a.Height);
            }
            else
            {
                var local = ToAreaLocal(mm, _resizeCentre);
                double w = Math.Clamp(Math.Abs(local.X) * 2, AreaSettings.MinWidth, TabletW);
                double h = Math.Clamp(Math.Abs(local.Y) * 2, AreaSettings.MinHeight, TabletH);
                if (Vm.LockAspect) (w, h) = Vm.FitAspect(w);
                Vm.SetArea(_resizeCentre.X, _resizeCentre.Y, Math.Round(w, 3), Math.Round(h, 3));
            }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            _drag = Drag.None;
            ReleaseMouseCapture();
        }
    }
}
