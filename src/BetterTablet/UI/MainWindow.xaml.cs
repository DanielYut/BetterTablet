using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BetterTablet.Core;

namespace BetterTablet.UI
{
    public sealed class ActionIsKeyConverter : IValueConverter
    {
        public object Convert(object value, Type t, object p, CultureInfo c)
        {
            bool key = value is ButtonAction a && a == ButtonAction.Key;
            return t == typeof(Visibility) ? (key ? Visibility.Visible : Visibility.Collapsed) : key;
        }
        public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
    }

    /// <summary>
    /// The settings window. It only views the <see cref="AppHost"/>: the driver keeps running without it, and everything
    /// it subscribes to is released on close so the whole window can be collected.
    /// </summary>
    public partial class MainWindow : Window
    {
        private static readonly Brush ConnectedBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x5C, 0xE0, 0x8A)));

        private readonly AppHost _host;
        private readonly Engine _engine;
        private readonly MainViewModel _vm;
        private readonly DispatcherTimer _statsTimer;
        private readonly DispatcherTimer _slowLiveTimer;
        private readonly Stopwatch _statsWatch = Stopwatch.StartNew();
        private int _statsTicks;
        private bool _closed;

        private static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }

        public MainWindow(AppHost host)
        {
            InitializeComponent();
            _host = host;
            _engine = host.Engine;
            _vm = host.Vm;

            DataContext = _vm;
            AreaEditorControl.Vm = _vm;
            AreaEditorControl.Engine = _engine;
            DisplayMapControl.Vm = _vm;
            _vm.AreaChanged += OnAreaChanged;

            // Live pen view: every frame while the window is in front, ~30 fps while it is visible behind the game,
            // nothing at all while minimized (the driver itself never depends on the UI).
            _slowLiveTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _slowLiveTimer.Tick += (_, _) => LiveTick();
            Activated += (_, _) => { UpdateLiveMode(); RefreshChecks(); };
            Deactivated += (_, _) => UpdateLiveMode();
            StateChanged += (_, _) => UpdateLiveMode();
            IsVisibleChanged += (_, _) => UpdateLiveMode();

            _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _statsTimer.Tick += (_, _) => OnStats();
            _statsTimer.Start();

            AdvancedToggle.Checked += (_, _) => ShowAdvanced(true);
            AdvancedToggle.Unchecked += (_, _) => ShowAdvanced(false);
            _toastTimer.Tick += (_, _) => HideToast();
            SourceInitialized += (_, _) => UseDarkTitleBar();
            Closed += (_, _) => Release();
            RefreshChecks();
            OnStats();
        }

        private void OnAreaChanged()
        {
            AreaEditorControl.InvalidateVisual();
            DisplayMapControl.InvalidateVisual();
        }

        // ---------------- live updates ----------------
        private enum LiveMode { Off, Slow, EveryFrame }
        private LiveMode _live;
        private TimeSpan _lastRender;

        private void UpdateLiveMode()
        {
            bool shown = !_closed && IsVisible && WindowState != WindowState.Minimized;
            _vm.TuneInfoVisible = _advanced && shown;
            var want = !shown ? LiveMode.Off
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

        private int _penState = int.MinValue;

        private void LiveTick()
        {
            if (_advanced) return; // nothing live on the advanced page except the 0.5 s stats
            AreaEditorControl.Tick();
            bool inRange = _engine.PenInRange;
            float pressure = inRange ? _engine.PressureFraction : 0f;
            PressureScale.ScaleX = Math.Clamp(pressure / 0.30, 0, 1); // a transform: no layout pass per frame
            int pct = (int)MathF.Round(pressure * 100);
            int state = !inRange ? -1 : _engine.TipDown ? 1000 + pct : pct;
            if (state != _penState) // format only when it changes (no per-frame strings)
            {
                _penState = state;
                PenStateText.Text = !inRange ? "筆不在板子上" : $"{(state >= 1000 ? "按下" : "懸停")} · 筆壓 {pct}%";
            }
        }

        private bool _advanced;

        private void ShowAdvanced(bool on)
        {
            _advanced = on;
            AdvancedToggle.Content = on ? "完成" : "進階設定";
            MainPanel.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            AdvancedPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            UpdateLiveMode();
            if (on) OnStats();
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

            if (StatusText.Text != _engine.StatusText)
                StatusText.ToolTip = StatusText.Text = _engine.StatusText; // the line may be cut off: full text on hover
            StatusDot.Fill = _engine.Status switch
            {
                EngineStatus.Connected => ConnectedBrush,
                EngineStatus.BlockedByOtd => (Brush)FindResource("Accent"),
                _ => Brushes.Orange,
            };
            OtdBanner.Visibility = _engine.Status == EngineStatus.BlockedByOtd ? Visibility.Visible : Visibility.Collapsed;
            PauseBanner.Visibility = _engine.PauseOutput ? Visibility.Visible : Visibility.Collapsed;

            if (_advanced)
            {
                bool active = st.ReportHz > 1;
                SetText(ReportRateText, active ? $"{st.ReportHz:0} Hz" : "—");
                SetText(EmitRateText, st.EmitHz > 1 ? $"{st.EmitHz:0} Hz" : "—");
                SetText(ProcText, active ? $"{st.ProcessUs:0.0} µs" : "—");
                SetText(JitterText, active ? $"±{st.ArrivalJitterMs:0.00} ms" : "—");
            }

            if (++_statsTicks % 10 == 0) RefreshChecks(); // every 5 s: power state, osu! config
        }

        public void RefreshChecks()
        {
            if (_closed) return;
            _vm.RefreshPcChecks();
            _vm.RefreshOsuChecks(DisplayMapControl.Monitors);
            ScanDrivers();
        }

        private bool _scanningDrivers;

        /// <summary>Listing every process takes a few ms: do it off the UI thread so the live pen view never stutters.</summary>
        private async void ScanDrivers()
        {
            if (_scanningDrivers) return;
            _scanningDrivers = true;
            try
            {
                var (found, blocked, osuDevice) = await Task.Run(() => (DriverConflicts.FindRunning(), OsuConfig.BlocksOurInput(), OsuConfig.WindowMonitor()));
                if (_vm.SetDriverConflicts(found) | _vm.SetOsuBlocksInput(blocked))
                    _vm.RefreshPcChecks();
                if (osuDevice != _vm.OsuDevice)
                {
                    _vm.OsuDevice = osuDevice;
                    _vm.RefreshOsuChecks(DisplayMapControl.Monitors);
                }
            }
            catch (Exception ex) { Log.Write("掃描其他程式失敗：" + ex.Message); }
            finally { _scanningDrivers = false; }
        }

        /// <summary>Monitors were added, removed or rearranged (the host already updated the mapping).</summary>
        public void OnDisplaysChanged()
        {
            DisplayMapControl.Reload();
            DisplayMapControl.InvalidateVisual();
            RefreshChecks();
        }

        // ---------------- buttons ----------------
        private void Preset_Click(object sender, RoutedEventArgs e) => _vm.ApplyPreset((string)((FrameworkElement)sender).Tag);

        private void Resume_Click(object sender, RoutedEventArgs e)
        {
            _engine.PauseOutput = false;
            PauseBanner.Visibility = Visibility.Collapsed;
        }

        private void Redetect_Click(object sender, RoutedEventArgs e)
        {
            _engine.Redetect();
            ShowToast("重新偵測板子中…");
        }

        private void UndoArea_Click(object sender, RoutedEventArgs e) => _vm.UndoArea();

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

        private void FixOsu_Click(object sender, RoutedEventArgs e)
        {
            ShowToast(_vm.FixOsu(DisplayMapControl.Monitors));
            DisplayMapControl.InvalidateVisual();
        }

        private async void CloseOtd_Click(object sender, RoutedEventArgs e)
        {
            ShowToast("正在關閉 OpenTabletDriver…");
            await Task.Run(CloseOtd); // waits for it to exit
            _engine.Redetect();
            ShowToast("已關閉 OpenTabletDriver，正在接管板子…");
        }

        private static void CloseOtd()
        {
            foreach (var name in new[] { "OpenTabletDriver.UX.Wpf", "OpenTabletDriver.Daemon", "OpenTabletDriver.Console" })
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(2000); } catch { }
                    p.Dispose();
                }
            }
        }

        private void LaunchOsu_Click(object sender, RoutedEventArgs e) => _host.LaunchOsu(quiet: false);

        /// <summary>Enter applies a number box right away (otherwise it waits until the box loses focus).</summary>
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Enter && e.OriginalSource is TextBox { IsReadOnly: false } box)
            {
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                box.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && !_advanced)
            {
                _vm.UndoArea(); // a text box with something of its own to undo has handled the key already
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        private void KeyCapture(object sender, KeyEventArgs e)
        {
            // Alt combinations, input methods (e.g. Zhuyin) and dead keys hide the real key behind a placeholder.
            var key = e.Key switch
            {
                Key.System => e.SystemKey,
                Key.ImeProcessed => e.ImeProcessedKey,
                Key.DeadCharProcessed => e.DeadCharProcessedKey,
                _ => e.Key,
            };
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

        private readonly DispatcherTimer _toastTimer = new();

        /// <summary>Show a short notice at the bottom of the window; longer texts stay longer. A click closes it.</summary>
        public void ShowToast(string text)
        {
            if (string.IsNullOrEmpty(text) || _closed) return;
            ToastText.Text = text;
            ToastBox.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(2 + text.Length * 0.12, 4, 12));
            _toastTimer.Start();
        }

        private void HideToast()
        {
            _toastTimer.Stop();
            ToastBox.Visibility = Visibility.Collapsed;
        }

        private void Toast_Click(object sender, MouseButtonEventArgs e) => HideToast();

        // ---------------- lifecycle ----------------
        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (!_host.Exiting && !_vm.MinimizeToTray)
            {
                // Not kept in the tray: closing the window ends BetterTablet.
                e.Cancel = true;
                Dispatcher.BeginInvoke(_host.Exit);
            }
        }

        /// <summary>Drop every link from long-lived objects (view-model, timers, static events) so the window is collectable.</summary>
        private void Release()
        {
            _closed = true;
            UpdateLiveMode();
            _slowLiveTimer.Stop();
            _statsTimer.Stop();
            _toastTimer.Stop();
            _vm.AreaChanged -= OnAreaChanged;
            AreaEditorControl.Vm = null;
            AreaEditorControl.Engine = null;
            DisplayMapControl.Vm = null;
            DataContext = null;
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
    }
}
