using System;
using System.Diagnostics;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using BetterTablet.Core;

namespace BetterTablet
{
    public partial class App : Application
    {
        private Mutex _singleInstance;
        private EventWaitHandle _showSignal;
        private UI.AppHost _host;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Restarted as a fresh tray process (after the settings window closed): wait for the old one to let go first.
            int after = Array.FindIndex(e.Args, a => a.Equals("--after", StringComparison.OrdinalIgnoreCase));
            if (after >= 0 && after + 1 < e.Args.Length && int.TryParse(e.Args[after + 1], out int previous))
            {
                try { using var old = Process.GetProcessById(previous); old.WaitForExit(10000); }
                catch (ArgumentException) { /* already gone */ }
            }

            _singleInstance = new Mutex(true, "BetterTablet.SingleInstance", out bool first);
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "BetterTablet.ShowWindow");
            if (!first)
            {
                _showSignal.Set(); // the running copy opens its window
                Shutdown();
                return;
            }

            // No blocking full GCs while running: the input threads must never be paused for a collection.
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            // Hybrid CPUs: never let Windows treat the driver as a background process (EcoQoS / E-cores).
            Native.DisableProcessThrottling();

            DispatcherUnhandledException += (_, ex) =>
            {
                Log.Write("UI 錯誤：" + ex.Exception);
                MessageBox.Show(ex.Exception.Message, "BetterTablet 錯誤", MessageBoxButton.OK, MessageBoxImage.Error);
                ex.Handled = true;
            };
            AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
            {
                Engine.EmergencyRelease(); // never leave a mouse button or key stuck down
                Log.Write("未處理的例外：" + ex.ExceptionObject);
            };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Engine.EmergencyRelease();
            TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Write("背景工作例外：" + ex.Exception); ex.SetObserved(); };

            var cpu = Native.Cpu;
            Log.Write($"啟動 BetterTablet {typeof(App).Assembly.GetName().Version} · {cpu.Name} · " +
                      (cpu.Hybrid ? $"混合架構 {cpu.PerformanceCores}P+{cpu.EfficiencyCores}E" : $"{cpu.PerformanceCores} 核") +
                      $" · 高精度計時器 {(Native.HighResTimerSupported ? "可用" : "不可用")}");

            bool minimized = Array.Exists(e.Args, a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            // Started when? Kept across the restart after the window closes, so Discord's elapsed time does not reset.
            int sinceArg = Array.FindIndex(e.Args, a => a.Equals("--since", StringComparison.OrdinalIgnoreCase));
            long since = sinceArg >= 0 && sinceArg + 1 < e.Args.Length && long.TryParse(e.Args[sinceArg + 1], out long s) && s > 0
                ? s : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _host = new UI.AppHost(showWindow: !minimized, recycled: after >= 0, startedUnix: since);

            // Starting BetterTablet again while it runs (e.g. from the Start menu) just brings its window up.
            ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => Dispatcher.BeginInvoke(_host.ShowWindow), null, -1, false);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _singleInstance?.Dispose();
            _showSignal?.Dispose();
            base.OnExit(e);
        }

        public static void SetHighPriority(bool high)
        {
            try
            {
                using var p = Process.GetCurrentProcess();
                p.PriorityClass = high ? ProcessPriorityClass.High : ProcessPriorityClass.Normal;
            }
            catch { }
        }
    }
}
