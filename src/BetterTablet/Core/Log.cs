using System;
using System.IO;

namespace BetterTablet.Core
{
    /// <summary>Tiny append-only log in %APPDATA%\BetterTablet\log.txt (errors and connection events only).</summary>
    public static class Log
    {
        private static readonly object Gate = new();
        public static string FilePath => Path.Combine(AppSettings.Folder, "log.txt");

        public static void Write(string message)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(AppSettings.Folder);
                    var info = new FileInfo(FilePath);
                    if (info.Exists && info.Length > 512 * 1024)
                        File.Move(FilePath, FilePath + ".old", true);
                    File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
                }
            }
            catch
            {
                // logging must never take the driver down
            }
        }

        /// <summary>One line with where the memory goes (managed heap vs. the rest), for diagnosing memory reports.</summary>
        public static void Memory(string when)
        {
            try
            {
                using var p = System.Diagnostics.Process.GetCurrentProcess();
                var (privateWs, _) = Native.MemoryCounters();
                const double MB = 1024 * 1024;
                Write($"記憶體（{when}）：工作管理員 {privateWs / MB:0.0} MB（私有工作集）· 認可 {p.PrivateMemorySize64 / MB:0.0} MB · " +
                      $"工作集 {p.WorkingSet64 / MB:0.0} MB · GC 堆積 {GC.GetTotalMemory(false) / MB:0.0} MB · " +
                      $"GC {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} 次，暫停合計 {GC.GetTotalPauseDuration().TotalMilliseconds:0} ms");
            }
            catch
            {
                // diagnostics only
            }
        }
    }
}
