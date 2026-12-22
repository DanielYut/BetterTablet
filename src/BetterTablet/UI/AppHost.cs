using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using BetterTablet.Core;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace BetterTablet.UI
{
    /// <summary>
    /// Everything that keeps running while BetterTablet sits in the tray: the driver, settings and auto-tuning, the tray
    /// icon and system events. The settings window is created only when opened and released completely when closed, so
    /// its renderer memory (tens of MB) is not held while you play.
    /// </summary>
    public sealed class AppHost
    {
        public Engine Engine { get; } = new();
        public MainViewModel Vm { get; }

        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly DispatcherTimer _measureTimer;
        private MainWindow _window;
        private Forms.NotifyIcon _tray;
        private bool _exiting;

        /// <param name="recycled">Restarted as a fresh tray process after the window closed (not a real start).</param>
        public AppHost(bool showWindow, bool recycled = false)
        {
            var settings = AppSettings.Load(out var note);
            Vm = new MainViewModel(settings, Engine);
            Vm.Save();
            Vm.Toast += Notify;
            Engine.TabletChanged += info => _dispatcher.BeginInvoke(() => Vm.OnTabletChanged(info));

            App.SetHighPriority(settings.HighPriority);
            SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
            SystemEvents.PowerModeChanged += OnPowerChanged;
            Engine.Start();

            // Measurements keep feeding auto-tuning whether or not the window is open.
            _measureTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _measureTimer.Tick += (_, _) =>
            {
                Vm.UpdateMeasurement(Engine.GetMeasurement());
                if (_tray != null) _tray.Text = Truncate("BetterTablet - " + Engine.StatusText, 63);
            };
            _measureTimer.Start();

            SetupTray();

            // One memory snapshot once things have settled (in the log, for bug reports).
            var memTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            memTimer.Tick += (_, _) => { memTimer.Stop(); Log.Memory("啟動 30 秒後"); };
            memTimer.Start();

            if (showWindow) ShowWindow();
            if (note != null) Notify(note);
            if (settings.LaunchOsuOnStart && !recycled) LaunchOsu(quiet: true);
        }

        private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

        // ---------------- window ----------------
        public void ShowWindow()
        {
            if (_exiting) return;
            if (_window == null)
            {
                _window = new MainWindow(this);
                _window.Closed += (_, _) => OnWindowClosed();
            }
            _window.Show();
            if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
            _window.Activate();
        }

        public bool Exiting => _exiting;

        private DispatcherTimer _recycleTimer;

        private void OnWindowClosed()
        {
            _window = null;
            if (_exiting) return;
            if (!Vm.S.TrayHintShown)
            {
                Vm.S.TrayHintShown = true;
                Vm.Save();
                _tray?.ShowBalloonTip(2000, "BetterTablet", "驅動仍在背景執行，右鍵系統匣圖示可以結束。", Forms.ToolTipIcon.Info);
            }
            // Once WPF has drawn a window it keeps its renderer (tens of MB) for the life of the process. So when the
            // window is closed, continue as a fresh tray-only process (≈25 MB): only once the pen has been away for a
            // moment, never while it is in use.
            _recycleTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _recycleTimer.Tick -= OnRecycleTick;
            _recycleTimer.Tick += OnRecycleTick;
            _recycleTimer.Start();
        }

        private void OnRecycleTick(object sender, EventArgs e)
        {
            if (_window != null || _exiting) { _recycleTimer.Stop(); return; }
            if (Engine.MsSincePen < 2000 || Engine.PauseOutput) return;
            _recycleTimer.Stop();

            Vm.Save();
            try
            {
                var exe = Environment.ProcessPath;
                Process.Start(new ProcessStartInfo(exe, $"--minimized --after {Environment.ProcessId}") { UseShellExecute = false });
            }
            catch (Exception ex)
            {
                Log.Write("無法以背景模式重新啟動（繼續使用目前的程序）：" + ex.Message);
                return;
            }
            Log.Write("設定視窗已關閉：改用新的背景程序以釋放介面記憶體");
            Exit();
        }

        // ---------------- notices ----------------
        /// <summary>Short notice: in the window's status line when it is open, otherwise as a tray balloon.</summary>
        public void Notify(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (_window != null && _window.IsVisible) _window.ShowToast(text);
            else _tray?.ShowBalloonTip(2500, "BetterTablet", text, Forms.ToolTipIcon.Info);
        }

        // ---------------- system events ----------------
        private void OnDisplaysChanged(object sender, EventArgs e)
        {
            _dispatcher.BeginInvoke(() =>
            {
                Engine.RefreshVirtualScreen();
                var note = Vm.UseMonitorLayout(Native.GetMonitors());
                _window?.OnDisplaysChanged();
                if (note != null) Notify(note);
            });
        }

        private void OnPowerChanged(object sender, PowerModeChangedEventArgs e) =>
            _dispatcher.BeginInvoke(() => _window?.RefreshChecks());

        // ---------------- osu! ----------------
        public void LaunchOsu(bool quiet)
        {
            if (OsuConfig.IsOsuRunning()) { if (!quiet) Notify("osu! 已經在執行了"); return; }

            var path = Vm.S.OsuPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                path = AppSettings.DefaultOsuPath();
            if (string.IsNullOrEmpty(path))
            {
                if (quiet) return;
                var dlg = new OpenFileDialog { Filter = "osu!.exe|osu!.exe", Title = "找到 osu!.exe" };
                if ((_window != null ? dlg.ShowDialog(_window) : dlg.ShowDialog()) != true) return;
                path = dlg.FileName;
            }
            Vm.S.OsuPath = path;
            Vm.Save();
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) }); }
            catch (Exception ex) { Notify("無法開啟 osu!：" + ex.Message); }
        }

        // ---------------- tray ----------------
        private void SetupTray()
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("開啟 BetterTablet", null, (_, _) => _dispatcher.BeginInvoke(ShowWindow));
            menu.Items.Add("開啟 osu!", null, (_, _) => _dispatcher.BeginInvoke(() => LaunchOsu(false)));
            menu.Items.Add("重新偵測板子", null, (_, _) => Engine.Redetect());
            var pause = new Forms.ToolStripMenuItem("暫停游標輸出") { CheckOnClick = true };
            pause.CheckedChanged += (_, _) => Engine.PauseOutput = pause.Checked;
            menu.Items.Add(pause);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("結束", null, (_, _) => _dispatcher.BeginInvoke(Exit));

            _tray = new Forms.NotifyIcon
            {
                Icon = MakeTrayIcon(),
                Text = "BetterTablet",
                Visible = true,
                ContextMenuStrip = menu,
            };
            _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) _dispatcher.BeginInvoke(ShowWindow); };
        }

        /// <summary>The multi-size app icon at the tray's own size (crisp at any DPI).</summary>
        private static System.Drawing.Icon MakeTrayIcon()
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/app.ico")).Stream;
            return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        }

        // ---------------- exit ----------------
        public void Exit()
        {
            if (_exiting) return;
            _exiting = true;
            Vm.Save();
            _measureTimer.Stop();
            SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
            SystemEvents.PowerModeChanged -= OnPowerChanged;
            _window?.Close();
            Engine.Dispose();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
            Application.Current.Shutdown();
        }
    }
}
