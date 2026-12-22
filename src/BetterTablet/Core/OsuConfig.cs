using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BetterTablet.Core
{
    public enum CheckLevel { Ok, Warn, Bad }

    public sealed class CheckItem
    {
        public string Label { get; init; }
        public string Value { get; init; }
        public CheckLevel Level { get; init; }
        /// <summary>cfg key + value to write when fixing (null = not a cfg fix).</summary>
        public string FixKey { get; init; }
        public string FixValue { get; init; }
        /// <summary>For the display check: the monitor osu! uses.</summary>
        public MonitorInfo OsuMonitor { get; init; }
        public string Icon => Level switch { CheckLevel.Ok => "✓", CheckLevel.Warn => "!", _ => "✗" };
        public bool NeedsFix => Level != CheckLevel.Ok && (FixKey != null || OsuMonitor != null);
    }

    /// <summary>Reads (and carefully patches) osu!stable's per-user config: osu!.&lt;user&gt;.cfg.</summary>
    public static class OsuConfig
    {
        public static bool IsOsuRunning()
        {
            var p = Process.GetProcessesByName("osu!");
            foreach (var x in p) x.Dispose();
            return p.Length > 0;
        }

        public static string FindConfig(string osuExePath)
        {
            string dir = !string.IsNullOrEmpty(osuExePath) && File.Exists(osuExePath)
                ? Path.GetDirectoryName(osuExePath)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "osu!");
            if (!Directory.Exists(dir)) return null;

            var mine = Path.Combine(dir, $"osu!.{Environment.UserName}.cfg");
            if (File.Exists(mine)) return mine;
            return Directory.GetFiles(dir, "osu!.*.cfg")
                .Where(f => !Path.GetFileName(f).Equals("osu!.cfg", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }

        public static Dictionary<string, string> Read(string path)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in File.ReadAllLines(path, new UTF8Encoding(false)))
            {
                if (line.StartsWith("#")) continue;
                int eq = line.IndexOf(" = ", StringComparison.Ordinal);
                if (eq > 0) map[line[..eq].Trim()] = line[(eq + 3)..].Trim();
            }
            return map;
        }

        public static List<CheckItem> Check(string cfgPath, DisplaySettings mapped, IList<MonitorInfo> monitors)
        {
            var cfg = Read(cfgPath);
            string Get(string k) => cfg.TryGetValue(k, out var v) ? v : null;
            var items = new List<CheckItem>();

            var speed = Get("MouseSpeed");
            bool speedOk = double.TryParse(speed, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && Math.Abs(s - 1) < 0.001;
            items.Add(new CheckItem
            {
                Label = "靈敏度 1.0x（範圍由驅動決定）",
                Value = speed == null ? "未設定" : $"目前 {speed}x",
                Level = speedOk ? CheckLevel.Ok : CheckLevel.Bad,
                FixKey = "MouseSpeed", FixValue = "1",
            });

            var abs = Get("AbsoluteToOsuWindow");
            items.Add(new CheckItem
            {
                Label = "關閉「絕對輸入對應到 osu! 視窗」",
                Value = abs == "1" ? "目前開啟" : "已關閉",
                Level = abs == "1" ? CheckLevel.Bad : CheckLevel.Ok,
                FixKey = "AbsoluteToOsuWindow", FixValue = "0",
            });

            var sync = Get("FrameSync");
            items.Add(new CheckItem
            {
                Label = "幀數無上限（輸入延遲最低）",
                Value = sync ?? "未設定",
                Level = sync == "Unlimited" ? CheckLevel.Ok : CheckLevel.Warn,
                FixKey = "FrameSync", FixValue = "Unlimited",
            });

            var full = Get("Fullscreen");
            items.Add(new CheckItem
            {
                Label = "全螢幕模式（比無邊框視窗延遲低）",
                Value = full == "1" ? "全螢幕" : "視窗／無邊框",
                Level = full == "1" ? CheckLevel.Ok : CheckLevel.Warn,
                FixKey = "Fullscreen", FixValue = "1",
            });

            // osu! stores the monitor as the Windows display number (\\.\DISPLAYn).
            var display = Get("Display");
            var monitor = int.TryParse(display, out var n)
                ? monitors.FirstOrDefault(m => m.Device.Equals($@"\\.\DISPLAY{n}", StringComparison.OrdinalIgnoreCase))
                : null;
            if (monitor != null)
            {
                bool same = Math.Abs(mapped.Left - monitor.Left) < 1 && Math.Abs(mapped.Top - monitor.Top) < 1
                         && Math.Abs(mapped.Width - monitor.Width) < 1 && Math.Abs(mapped.Height - monitor.Height) < 1;
                items.Add(new CheckItem
                {
                    Label = "板子對應到 osu! 所在的螢幕",
                    Value = $"osu! 在螢幕 {monitor.Index}",
                    Level = same ? CheckLevel.Ok : CheckLevel.Bad,
                    OsuMonitor = monitor,
                });
            }
            return items;
        }

        /// <summary>
        /// Rewrites only the given keys, preserving everything else byte-for-byte (encoding, BOM, CRLF, other lines).
        /// osu! must not be running (it rewrites the file on exit). Keeps a one-time backup.
        /// </summary>
        public static void Apply(string path, IReadOnlyDictionary<string, string> changes)
        {
            var bytes = File.ReadAllBytes(path);
            bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            var text = new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
            string newline = text.Contains("\r\n") ? "\r\n" : "\n";

            foreach (var (key, value) in changes)
            {
                var re = new Regex($@"(?m)^{Regex.Escape(key)}[ \t]*=[^\r\n]*");
                if (re.IsMatch(text))
                    text = re.Replace(text, $"{key} = {value}", 1);
                else
                    text = text.TrimEnd('\r', '\n') + newline + $"{key} = {value}" + newline;
            }

            var backup = path + ".bak-bettertablet";
            if (!File.Exists(backup)) File.Copy(path, backup);

            var output = new UTF8Encoding(bom).GetPreamble().Concat(new UTF8Encoding(false).GetBytes(text)).ToArray();
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, output);
            File.Move(tmp, path, true);
        }
    }
}
