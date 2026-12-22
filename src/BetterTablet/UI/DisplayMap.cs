using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BetterTablet.Core;

namespace BetterTablet.UI
{
    /// <summary>Shows the monitor layout and the mapped display region. Click a monitor to map the tablet to it.</summary>
    public sealed class DisplayMap : FrameworkElement
    {
        public MainViewModel Vm { get; set; }
        public List<MonitorInfo> Monitors { get; private set; } = new();

        private static readonly Brush MonFill = Frozen(new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x33)));
        private static readonly Brush MonHover = Frozen(new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x40)));
        private static readonly Pen MonPen = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x4C))), 1));
        private static readonly Brush SelFill = Frozen(new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0x66, 0xAA)));
        private static readonly Pen SelPen = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x66, 0xAA))), 1.6));
        private static readonly Brush Text = Frozen(new SolidColorBrush(Color.FromRgb(0xED, 0xED, 0xF3)));
        private static readonly Brush Sub = Frozen(new SolidColorBrush(Color.FromRgb(0x94, 0x94, 0xA8)));

        private static readonly Typeface Bold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        private static readonly Typeface Regular = new("Segoe UI");

        private MonitorInfo _hover;

        public DisplayMap()
        {
            Cursor = Cursors.Hand;
            Reload();
        }

        private static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public void Reload()
        {
            Monitors = Native.GetMonitors();
            InvalidateVisual();
        }

        private (double k, double ox, double oy, double minX, double minY) Fit()
        {
            if (Monitors.Count == 0) return (1, 0, 0, 0, 0);
            double minX = Monitors.Min(m => m.Left), minY = Monitors.Min(m => m.Top);
            double maxX = Monitors.Max(m => m.Left + m.Width), maxY = Monitors.Max(m => m.Top + m.Height);
            const double pad = 8;
            double k = Math.Min((ActualWidth - 2 * pad) / (maxX - minX), (ActualHeight - 2 * pad) / (maxY - minY));
            k = Math.Max(k, 0.001);
            double ox = (ActualWidth - (maxX - minX) * k) / 2, oy = (ActualHeight - (maxY - minY) * k) / 2;
            return (k, ox, oy, minX, minY);
        }

        private Rect ToScreen(double l, double t, double w, double h)
        {
            var (k, ox, oy, minX, minY) = Fit();
            return new Rect(ox + (l - minX) * k, oy + (t - minY) * k, w * k, h * k);
        }

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
            double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            foreach (var m in Monitors)
            {
                var r = ToScreen(m.Left, m.Top, m.Width, m.Height);
                r.Inflate(-1.5, -1.5);
                dc.DrawRoundedRectangle(m == _hover ? MonHover : MonFill, MonPen, r, 4, 4);
                // Name, resolution and refresh rate on separate lines so narrow (portrait) monitors fit too.
                var t1 = new FormattedText($"{m.Index}{(m.Primary ? " 主螢幕" : "")}", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Bold, 13, Text, dip);
                var t2 = new FormattedText($"{m.Width}×{m.Height}", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Regular, 11, Sub, dip);
                var t3 = m.RefreshHz > 1 ? new FormattedText($"{m.RefreshHz} Hz", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Regular, 11, Sub, dip) : null;
                double total = t1.Height + t2.Height + (t3?.Height ?? 0);
                double y = r.Top + (r.Height - total) / 2;
                dc.DrawText(t1, new Point(r.Left + (r.Width - t1.Width) / 2, y)); y += t1.Height;
                dc.DrawText(t2, new Point(r.Left + (r.Width - t2.Width) / 2, y)); y += t2.Height;
                if (t3 != null) dc.DrawText(t3, new Point(r.Left + (r.Width - t3.Width) / 2, y));
            }

            if (Vm != null)
            {
                var d = Vm.S.Display;
                dc.DrawRectangle(SelFill, SelPen, ToScreen(d.Left, d.Top, d.Width, d.Height));
            }
        }

        private MonitorInfo HitTest(Point p)
        {
            foreach (var m in Monitors)
                if (ToScreen(m.Left, m.Top, m.Width, m.Height).Contains(p)) return m;
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var h = HitTest(e.GetPosition(this));
            if (h != _hover) { _hover = h; InvalidateVisual(); }
        }

        protected override void OnMouseLeave(MouseEventArgs e) { _hover = null; InvalidateVisual(); }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            var m = HitTest(e.GetPosition(this));
            if (m != null && Vm != null)
            {
                Vm.SetDisplay(m);
                InvalidateVisual();
            }
        }
    }
}
