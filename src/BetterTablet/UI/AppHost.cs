using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using BetterTablet.Core;
using Microsoft.Win32;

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
        private static readonly TimeSpan MeasureInTray = TimeSpan.FromSeconds(2), MeasureInWindow = TimeSpan.FromMilliseconds(500);
        private MainWindow _window;
        private TrayIcon _tray;
        private readonly DiscordPresence _discord;
        private readonly long _startedUnix;
        private bool _exiting;

        /// <param name="recycled">Restarted as a fresh tray process after the window closed (not a real start).</param>
        /// <param name="startedUnix">When BetterTablet was first started (survives the restart after the window closes).</param>
        public AppHost(bool showWindow, bool recycled, long startedUnix)
        {
            _startedUnix = startedUnix;
            _discord = new DiscordPresence(startedUnix);
            var settings = AppSettings.Load(out var note);
            Vm = new MainViewModel(settings, Engine);
            Vm.Save();
            Vm.Toast += Notify;
            Engine.TabletChanged += info => _dispatcher.BeginInvoke(() =>
            {
                Vm.OnTabletChanged(info);
                if (info != null) TrimSoon();
            });

            App.SetHighPriority(settings.HighPriority);
            SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
            SystemEvents.PowerModeChanged += OnPowerChanged;
            Engine.Start();

            // Measurements keep feeding auto-tuning whether or not the window is open.
            _measureTimer = new DispatcherTimer { Interval = MeasureInTray };
            _measureTimer.Tick += (_, _) =>
            {
                Vm.UpdateMeasurement(Engine.GetMeasurement());
                if (_tray != null) _tray.Text = "BetterTablet - " + (Engine.PauseOutput ? "游標輸出已暫停" : Engine.StatusText);
                UpdateDiscord();
            };
            _measureTimer.Start();

            SetupTray();
            TrimSoon();

            // One memory snapshot once things have settled (in the log, for bug reports).
            var memTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            memTimer.Tick += (_, _) => { memTimer.Stop(); Log.Memory("啟動 30 秒後"); };
            memTimer.Start();

            if (showWindow) ShowWindow();
            if (note != null) Notify(note);
            if (settings.LaunchOsuOnStart && !recycled) LaunchOsu(quiet: true);
        }

        // ---------------- window ----------------
        public void ShowWindow()
        {
            if (_exiting) return;
            if (_window == null)
            {
                // Draw the settings window on the CPU: the GPU path makes the display driver allocate tens of MB that
                // Windows keeps for the life of the process, and this small UI does not need it. Set here, not at
                // startup, because it loads WPF's renderer, which a tray-only process never needs.
                System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                _window = new MainWindow(this);
                _window.Closed += (_, _) => OnWindowClosed();
                _measureTimer.Interval = MeasureInWindow;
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
            _measureTimer.Interval = MeasureInTray;
            if (!Vm.S.TrayHintShown)
            {
                Vm.S.TrayHintShown = true;
                Vm.Save();
                _tray?.ShowBalloon("BetterTablet", "驅動仍在背景執行，右鍵系統匣圖示可以結束。");
            }
            // Once WPF has drawn a window it keeps its renderer (tens of MB) for the life of the process. So when the
            // window is closed, continue as a fresh tray-only process (≈5 MB in Task Manager): only once the pen has
            // been away for a moment, never while it is in use.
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
                Process.Start(new ProcessStartInfo(exe, $"--minimized --after {Environment.ProcessId} --since {_startedUnix}") { UseShellExecute = false });
            }
            catch (Exception ex)
            {
                Log.Write("無法以背景模式重新啟動（繼續使用目前的程序）：" + ex.Message);
                return;
            }
            Log.Write("設定視窗已關閉：改用新的背景程序以釋放介面記憶體");
            Exit();
        }

        // ---------------- Discord ----------------
        private long _nextSongCheck;
        private bool _checkingSong;
        private string _song;
        private string _songLine;

        /// <summary>The tablet, plus the map being played in osu! (checked only while the status is on).</summary>
        private void UpdateDiscord()
        {
            var tablet = Engine.Tablet;
            bool on = Vm.S.DiscordPresence && tablet != null;
            if (!on)
            {
                _discord.Update(false, null, null);
                _song = null;
                return;
            }
            if (!_checkingSong && Environment.TickCount64 >= _nextSongCheck) CheckSong();
            // Tablet on the first line, the map (if one is being played) under it.
            _discord.Update(true, tablet.Name, _song == null ? null : _songLine ?? Shorten(_song, null));
        }

        /// <summary>Every 2 s while osu! runs, every 10 s while it does not (finding it means listing every process).</summary>
        private void CheckSong()
        {
            _checkingSong = true;
            System.Threading.Tasks.Task.Run(() =>
            {
                var song = OsuConfig.NowPlaying(out bool running);
                _dispatcher.BeginInvoke(() =>
                {
                    _checkingSong = false;
                    _nextSongCheck = Environment.TickCount64 + (running ? 2000 : 10000);
                    if (song == _song || !Vm.S.DiscordPresence) return;
                    _song = song;
                    _songLine = null;
                    if (song != null) LookUpSong(song);
                });
            });
        }

        private static string Shorten(string song, OsuDb.Entry e)
        {
            if (e != null) return OsuDb.ShortName(e.Artist, e.Title, e.Difficulty, e.Stars);
            var (artist, title, difficulty) = OsuDb.Split(song);
            return OsuDb.ShortName(artist, title, difficulty, null);
        }

        /// <summary>The map's star rating from osu!.db, off the UI thread (a few ms).</summary>
        private void LookUpSong(string song)
        {
            var exe = File.Exists(Vm.S.OsuPath) ? Vm.S.OsuPath : AppSettings.DefaultOsuPath();
            if (string.IsNullOrEmpty(exe)) return;
            var folder = Path.GetDirectoryName(exe);
            System.Threading.Tasks.Task.Run(() =>
            {
                var line = Shorten(song, OsuDb.Find(folder, song));
                _dispatcher.BeginInvoke(() => { if (_song == song) _songLine = line; });
            });
        }

        // ---------------- memory ----------------
        private DispatcherTimer _trimTimer;

        /// <summary>
        /// Startup (and finding a tablet) leaves garbage and touched pages the driver never needs again: a few seconds
        /// later, while the pen is away, collect it all and hand the pages back to Windows.
        /// </summary>
        private void TrimSoon()
        {
            if (_trimTimer == null)
            {
                _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _trimTimer.Tick += OnTrimTick;
            }
            _trimTimer.Stop();
            _trimTimer.Start();
        }

        private void OnTrimTick(object sender, EventArgs e)
        {
            if (_window != null || _exiting) { _trimTimer.Stop(); return; } // the window's memory leaves with this process anyway
            if (Engine.MsSincePen < 2000) return; // never while the pen is in use
            _trimTimer.Stop();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            Native.TrimWorkingSet();
        }

        // ---------------- notices ----------------
        /// <summary>Short notice: in the window's status line when it is open, otherwise as a tray balloon.</summary>
        public void Notify(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (_window != null && _window.IsVisible) _window.ShowToast(text);
            else _tray?.ShowBalloon("BetterTablet", text);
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
            _tray = new TrayIcon(new TrayIcon.Item[]
            {
                new("開啟 BetterTablet", () => _dispatcher.BeginInvoke(ShowWindow)),
                new("開啟 osu!", () => _dispatcher.BeginInvoke(() => LaunchOsu(false))),
                new("重新偵測板子", Engine.Redetect),
                new("暫停游標輸出", () => Engine.PauseOutput = !Engine.PauseOutput, () => Engine.PauseOutput),
                new(null),
                new("結束", () => _dispatcher.BeginInvoke(Exit)),
            });
            _tray.Activated += () => _dispatcher.BeginInvoke(ShowWindow);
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
            _tray?.Dispose();
            _discord.Dispose();
            _tray = null;
            Application.Current.Shutdown();
        }
    }
}
