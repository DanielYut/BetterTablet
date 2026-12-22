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

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            _singleInstance = new Mutex(true, "BetterTablet.SingleInstance", out bool first);
            if (!first)
            {
                MessageBox.Show("BetterTablet 已經在執行了（看看右下角的系統匣）。", "BetterTablet", MessageBoxButton.OK, MessageBoxImage.Information);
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

            var window = new UI.MainWindow();
            bool minimized = Array.Exists(e.Args, a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            if (!minimized) window.Show();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _singleInstance?.Dispose();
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
