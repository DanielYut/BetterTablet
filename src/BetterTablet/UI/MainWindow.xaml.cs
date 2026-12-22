using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BetterTablet.Core;
using Forms = System.Windows.Forms;

namespace BetterTablet.UI
{
    public sealed class ActionIsKeyConverter : IValueConverter
    {
        public object Convert(object value, Type t, object p, CultureInfo c) => value is ButtonAction a && a == ButtonAction.Key;
        public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
    }

    public partial class MainWindow : Window
    {
        private static readonly Brush ConnectedBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x5C, 0xE0, 0x8A)));

        private readonly Engine _engine = new();
        private readonly MainViewModel _vm;
        private readonly DispatcherTimer _statsTimer;
        private readonly DispatcherTimer _slowLiveTimer;
        private readonly Stopwatch _statsWatch = Stopwatch.StartNew();
        private Forms.NotifyIcon _tray;
        private bool _exiting;
        private int _statsTicks;

        private static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public MainWindow()
        {
            InitializeComponent();

            var settings = AppSettings.Load(out var note);
            _vm = new MainViewModel(settings, _engine);
            _vm.Save();
            DataContext = _vm;
            AreaEditorControl.Vm = _vm;
            AreaEditorControl.Engine = _engine;
            DisplayMapControl.Vm = _vm;
            _vm.AreaChanged += () => { AreaEditorControl.InvalidateVisual(); DisplayMapControl.InvalidateVisual(); };
            _vm.Toast += ShowToast;
            _engine.TabletChanged += info => Dispatcher.BeginInvoke(() => _vm.OnTabletChanged(info));

            App.SetHighPriority(settings.HighPriority);
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerChanged;
            _engine.Start();

            // Live pen view: every frame while the window is in front, ~30 fps while it is visible behind the game,
            // nothing at all while hidden (the driver itself never depends on the UI).
            _slowLiveTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _slowLiveTimer.Tick += (_, _) => LiveTick();
            Activated += (_, _) => { UpdateLiveMode(); RefreshChecks(); };
            Deactivated += (_, _) => UpdateLiveMode();
            StateChanged += (_, _) => UpdateLiveMode();
            IsVisibleChanged += (_, _) => UpdateLiveMode();

            _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _statsTimer.Tick += (_, _) => OnStats();
            _statsTimer.Start();

            SetupTray();
            SourceInitialized += (_, _) => UseDarkTitleBar();
            Icon = MakeIconImage();
            RefreshChecks();

            if (note != null)
                Loaded += (_, _) => ShowToast(note);
            if (settings.LaunchOsuOnStart)
                Loaded += (_, _) => LaunchOsu(quiet: true);
        }

        // ---------------- live updates ----------------
        private enum LiveMode { Off, Slow, EveryFrame }
        private LiveMode _live;
        private TimeSpan _lastRender;

        private void UpdateLiveMode()
        {
            var want = !IsVisible || WindowState == WindowState.Minimized ? LiveMode.Off
                     : IsActive ? LiveMode.EveryFrame : LiveMode.Slow;
            if (want == _live) return;
            if (_live == LiveMode.EveryFrame) CompositionTarget.Rendering -= OnRendering;
            if (_live == LiveMode.Slow) _slowLiveTimer.Stop();
            _live = want;
            if (want == LiveMode.EveryFrame) CompositionTarget.Rendering += OnRendering;
            if (want == LiveMode.Slow) _slowLiveTimer.Start();
        }

        private void OnRendering(object sender, EventArgs e)
        {
            // Rendering can fire more than once per frame; only act on a new frame.
            var t = ((RenderingEventArgs)e).RenderingTime;
            if (t == _lastRender) return;
            _lastRender = t;
            LiveTick();
        }

        private void LiveTick()
        {
            AreaEditorControl.Tick();
            bool inRange = _engine.PenInRange;
            float pressure = inRange ? _engine.PressureFraction : 0f;
            PressureBar.Width = Math.Clamp(pressure / 0.30, 0, 1) * TipSlider.ActualWidth;
            SetText(PenText, !inRange ? "離開" : _engine.TipDown ? "按下" : "懸停");
            SetText(PressureText, inRange ? $"{pressure * 100:0}%" : "—");
        }

        private static void SetText(TextBlock tb, string s)
        {
            if (!string.Equals(tb.Text, s, StringComparison.Ordinal)) tb.Text = s;
        }

        private void OnStats()
        {
            double secs = _statsWatch.Elapsed.TotalSeconds;
            _statsWatch.Restart();
            var st = _engine.TakeStats(Math.Max(secs, 0.001));

            if (!_toastActive || DateTime.UtcNow > _toastUntil)
            {
                _toastActive = false;
                SetText(StatusText, _engine.StatusText);
            }
            StatusDot.Fill = _engine.Status switch
            {
                EngineStatus.Connected => ConnectedBrush,
                EngineStatus.BlockedByOtd => (Brush)FindResource("Accent"),
                _ => Brushes.Orange,
            };
            OtdBanner.Visibility = _engine.Status == EngineStatus.BlockedByOtd ? Visibility.Visible : Visibility.Collapsed;

            bool active = st.ReportHz > 1;
            SetText(ReportRateText, active ? $"{st.ReportHz:0} Hz" : "—");
            SetText(EmitRateText, st.EmitHz > 1 ? $"{st.EmitHz:0} Hz" : "—");
            SetText(ProcText, active ? $"{st.ProcessUs:0.0} µs" : "—");
            SetText(JitterText, active ? $"±{st.ArrivalJitterMs:0.00} ms" : "—");
            if (_live == LiveMode.Off) LiveTick();

            _vm.UpdateMeasurement(_engine.GetMeasurement());
            if (++_statsTicks % 10 == 0) RefreshChecks(); // every 5 s: power state, osu! config

            if (_tray != null)
                _tray.Text = "BetterTablet - " + Truncate(_engine.StatusText, 50);
        }

        private void RefreshChecks()
        {
            var monitors = DisplayMapControl.Monitors;
            _vm.RefreshPcChecks(monitors);
            _vm.RefreshOsuChecks(monitors);
        }

        private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

        private void OnDisplaysChanged(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _engine.RefreshVirtualScreen();
                DisplayMapControl.Reload();
                var note = _vm.UseMonitorLayout(DisplayMapControl.Monitors);
                DisplayMapControl.InvalidateVisual();
                RefreshChecks();
                if (note != null) ShowToast(note);
            });
        }

        private void OnPowerChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            Dispatcher.BeginInvoke(RefreshChecks);
        }

        // ---------------- buttons ----------------
        private void Preset_Click(object sender, RoutedEventArgs e) => _vm.ApplyPreset((string)((Button)sender).Tag);

        private void ApplyRecommended_Click(object sender, RoutedEventArgs e)
        {
            _vm.ApplyRecommended();
            ShowToast("已套用這塊板子的建議值（自動最佳化）");
        }

        private void Redetect_Click(object sender, RoutedEventArgs e)
        {
            _engine.Redetect();
            ShowToast("重新偵測板子中…");
        }

        private void CenterArea_Click(object sender, RoutedEventArgs e)
        {
            var a = _vm.S.Area;
            _vm.SetArea(_vm.TabletWidthMm / 2, _vm.TabletHeightMm / 2, a.Width, a.Height);
        }

        private void FullArea_Click(object sender, RoutedEventArgs e)
        {
            double w = _vm.TabletWidthMm, h = _vm.TabletHeightMm;
            if (_vm.LockAspect)
            {
                double ratio = _vm.S.Display.Width / _vm.S.Display.Height;
                if (w / h > ratio) w = h * ratio; else h = w / ratio;
            }
            _vm.SetArea(_vm.TabletWidthMm / 2, _vm.TabletHeightMm / 2, Math.Round(w, 3), Math.Round(h, 3));
        }

        private void ImportOtd_Click(object sender, RoutedEventArgs e)
        {
            var names = _vm.S.TryImportOtd();
            if (names.Count > 0)
            {
                _vm.RefreshAll();
                ShowToast("已從 OpenTabletDriver 匯入：" + string.Join("、", names));
            }
            else ShowToast("找不到 OpenTabletDriver 的範圍設定");
        }

        private void RecheckOsu_Click(object sender, RoutedEventArgs e)
        {
            RefreshChecks();
            ShowToast("已重新檢查 osu! 設定");
        }

        private void FixOsu_Click(object sender, RoutedEventArgs e)
        {
            ShowToast(_vm.FixOsu(DisplayMapControl.Monitors));
            DisplayMapControl.InvalidateVisual();
        }

        private void CloseOtd_Click(object sender, RoutedEventArgs e)
        {
            foreach (var name in new[] { "OpenTabletDriver.UX.Wpf", "OpenTabletDriver.Daemon", "OpenTabletDriver.Console" })
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(2000); } catch { }
                    p.Dispose();
                }
            }
            ShowToast("已關閉 OpenTabletDriver，正在接管板子…");
        }

        private void LaunchOsu_Click(object sender, RoutedEventArgs e) => LaunchOsu(quiet: false);

        private void LaunchOsu(bool quiet)
        {
            if (OsuConfig.IsOsuRunning()) { if (!quiet) ShowToast("osu! 已經在執行了"); return; }

            var path = _vm.S.OsuPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                path = AppSettings.DefaultOsuPath();
            if (string.IsNullOrEmpty(path))
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "osu!.exe|osu!.exe", Title = "找到 osu!.exe" };
                if (dlg.ShowDialog(this) != true) return;
                path = dlg.FileName;
            }
            _vm.S.OsuPath = path;
            _vm.Save();
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) }); }
            catch (Exception ex) { ShowToast("無法開啟 osu!：" + ex.Message); }
        }

        private void KeyCapture(object sender, KeyEventArgs e)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Tab) return;
            e.Handled = true;
            if (key == Key.Escape || key == Key.Back) key = Key.None;
            string name = key == Key.None ? "" : key.ToString();
            switch ((string)((TextBox)sender).Tag)
            {
                case "tip": _vm.TipKey = name; break;
                case "pen1": _vm.Pen1Key = name; break;
                case "pen2": _vm.Pen2Key = name; break;
            }
        }

        private bool _toastActive;
        private DateTime _toastUntil;

        private void ShowToast(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (_tray != null && !IsVisible)
            {
                _tray.ShowBalloonTip(2500, "BetterTablet", text, Forms.ToolTipIcon.Info);
                return;
            }
            // Keep the message up for a few seconds before the live status takes over again.
            StatusText.Text = text;
            StatusText.ToolTip = text;
            _toastActive = true;
            _toastUntil = DateTime.UtcNow.AddSeconds(4);
        }

        // ---------------- tray / window lifecycle ----------------
        private void SetupTray()
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("開啟 BetterTablet", null, (_, _) => ShowFromTray());
            menu.Items.Add("開啟 osu!", null, (_, _) => Dispatcher.Invoke(() => LaunchOsu(false)));
            menu.Items.Add("重新偵測板子", null, (_, _) => _engine.Redetect());
            var pause = new Forms.ToolStripMenuItem("暫停游標輸出") { CheckOnClick = true };
            pause.CheckedChanged += (_, _) => _engine.PauseOutput = pause.Checked;
            menu.Items.Add(pause);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("結束", null, (_, _) => Dispatcher.Invoke(ExitApp));

            _tray = new Forms.NotifyIcon
            {
                Icon = MakeTrayIcon(),
                Text = "BetterTablet",
                Visible = true,
                ContextMenuStrip = menu,
            };
            _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowFromTray(); };
        }

        private void ShowFromTray()
        {
            Dispatcher.Invoke(() =>
            {
                Show();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
            });
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_exiting && _vm.MinimizeToTray)
            {
                e.Cancel = true;
                Hide();
                _tray?.ShowBalloonTip(2000, "BetterTablet", "驅動仍在背景執行，右鍵系統匣圖示可以結束。", Forms.ToolTipIcon.Info);
                return;
            }
            ExitApp();
        }

        private void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            _vm.Save();
            if (_live == LiveMode.EveryFrame) CompositionTarget.Rendering -= OnRendering;
            _slowLiveTimer.Stop();
            _statsTimer.Stop();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerChanged;
            _engine.Dispose();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
            Close();
            Application.Current.Shutdown();
        }

        // ---------------- cosmetics ----------------
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private void UseDarkTitleBar()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int on = 1;
            DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));          // immersive dark mode
            int caption = 0x001B1414;                                      // COLORREF (BGR) of #14141B
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));     // caption colour (Win11)
        }

        private static System.Drawing.Bitmap DrawLogo(int size)
        {
            var bmp = new System.Drawing.Bitmap(size, size);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var pink = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0xFF, 0x66, 0xAA));
            g.FillEllipse(pink, 1, 1, size - 2, size - 2);
            using var ring = new System.Drawing.Pen(System.Drawing.Color.FromArgb(0x14, 0x14, 0x1B), size / 10f);
            float r = size * 0.22f;
            g.DrawEllipse(ring, size / 2f - r, size / 2f - r, r * 2, r * 2);
            return bmp;
        }

        private static System.Drawing.Icon MakeTrayIcon()
        {
            using var bmp = DrawLogo(32);
            return System.Drawing.Icon.FromHandle(bmp.GetHicon());
        }

        private static ImageSource MakeIconImage()
        {
            using var bmp = DrawLogo(64);
            var h = bmp.GetHbitmap();
            try { return Imaging.CreateBitmapSourceFromHBitmap(h, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); }
            finally { DeleteObject(h); }
        }

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr h);
    }
}
