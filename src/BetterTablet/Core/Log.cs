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
    }
}
