using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterTablet.Core
{
    public enum ButtonAction { None, LeftClick, RightClick, MiddleClick, Key }

    public sealed class AreaSettings
    {
        /// <summary>Tablet area in millimetres, centred at (X, Y) from the tablet's top-left.</summary>
        public double Width { get; set; } = 58.3333;
        public double Height { get; set; } = 32.8125;
        public double X { get; set; } = 74.24324;
        public double Y { get; set; } = 36.5625;
        public double Rotation { get; set; }

        public const double MinWidth = 5, MinHeight = 3;

        /// <summary>
        /// Size with exactly the aspect ratio <paramref name="ratio"/> (width / height), as close to
        /// <paramref name="width"/> as the tablet allows: both sides shrink together, so the ratio always holds.
        /// </summary>
        public static (double Width, double Height) FitAspect(double width, double ratio, double maxWidth, double maxHeight)
        {
            double w = Math.Max(width, Math.Max(MinWidth, MinHeight * ratio));
            w = Math.Min(w, Math.Min(maxWidth, maxHeight * ratio));
            return (w, w / ratio);
        }

        /// <summary>Move the area back onto the tablet (its rotated bounding box); centred along a side it is too big for.</summary>
        public void KeepOnTablet(double tabletWidth, double tabletHeight)
        {
            var (halfW, halfH) = HalfBounds();
            X = KeepInside(X, halfW, tabletWidth);
            Y = KeepInside(Y, halfH, tabletHeight);
        }

        /// <summary>Half the size of the rotated area's bounding box.</summary>
        public (double Width, double Height) HalfBounds()
        {
            double rad = Rotation * Math.PI / 180, cos = Math.Abs(Math.Cos(rad)), sin = Math.Abs(Math.Sin(rad));
            return ((Width * cos + Height * sin) / 2, (Width * sin + Height * cos) / 2);
        }

        private static double KeepInside(double centre, double half, double size) =>
            half * 2 >= size ? size / 2 : Math.Clamp(centre, half, size - half);
    }

    public sealed class DisplaySettings
    {
        /// <summary>Target rectangle in Windows virtual-desktop pixels (primary monitor top-left = 0,0).</summary>
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; } = 1920;
        public double Height { get; set; } = 1080;
        /// <summary>Device name (\\.\DISPLAYn) when mapped to a whole monitor, so the mapping can follow it.</summary>
        public string Monitor { get; set; }

        public DisplaySettings Copy() => (DisplaySettings)MemberwiseClone();

        public bool SameRect(MonitorInfo m) =>
            Math.Abs(Left - m.Left) < 1 && Math.Abs(Top - m.Top) < 1 && Math.Abs(Width - m.Width) < 1 && Math.Abs(Height - m.Height) < 1;

        public bool Intersects(MonitorInfo m) =>
            Left < m.Left + m.Width && Left + Width > m.Left && Top < m.Top + m.Height && Top + Height > m.Top;
    }

    public sealed class FilterSettings
    {
        public bool Upsample { get; set; } = true;
        public double UpsampleHz { get; set; } = 1000;
        public double PredictionMs { get; set; } = 3;
        public double PredictionMaxMm { get; set; } = 2;
        public double PredictionResponse { get; set; } = 0.6;
        public bool DynamicPrediction { get; set; } = true;
        public bool Stabilizer { get; set; } = true;
        public double MinCutoff { get; set; } = 10;
        public double Beta { get; set; } = 5;
        /// <summary>Values come from <see cref="AutoTune"/> and keep adapting; false once the user tunes by hand.</summary>
        public bool AutoTuned { get; set; }
        /// <summary>Which auto-tuned feel: raw, stable, balanced or fast (null = balanced, as in older settings files).</summary>
        public string Preset { get; set; }

        public void ApplyTo(LowLatencyCore core)
        {
            core.PredictionMs = (float)PredictionMs;
            core.PredictionMaxMm = (float)PredictionMaxMm;
            core.PredictionResponse = (float)PredictionResponse;
            core.DynamicPrediction = DynamicPrediction;
            core.StabilizerEnabled = Stabilizer;
            core.MinCutoff = (float)MinCutoff;
            core.Beta = (float)Beta;
        }

        /// <summary>Copy values in place (the object is shared with the tablet's profile).</summary>
        public void CopyFrom(FilterSettings o)
        {
            Upsample = o.Upsample; UpsampleHz = o.UpsampleHz; PredictionMs = o.PredictionMs; PredictionMaxMm = o.PredictionMaxMm;
            PredictionResponse = o.PredictionResponse; DynamicPrediction = o.DynamicPrediction; Stabilizer = o.Stabilizer;
            MinCutoff = o.MinCutoff; Beta = o.Beta; AutoTuned = o.AutoTuned; Preset = o.Preset;
        }
    }

    public sealed class ButtonBinding
    {
        public ButtonAction Action { get; set; }
        /// <summary>WPF Key name (e.g. "Z") when Action == Key.</summary>
        public string Key { get; set; } = "";
    }

    public sealed class BindingSettings
    {
        public double TipThresholdPercent { get; set; } = 1;
        public ButtonBinding Tip { get; set; } = new() { Action = ButtonAction.LeftClick };
        public ButtonBinding Pen1 { get; set; } = new();
        public ButtonBinding Pen2 { get; set; } = new();
    }

    /// <summary>Everything that belongs to one tablet model: its area, feel and buttons, plus what we measured about it.</summary>
    public sealed class TabletProfile
    {
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }
        public AreaSettings Area { get; set; } = new();
        public FilterSettings Filter { get; set; } = new();
        public BindingSettings Bindings { get; set; } = new();
        /// <summary>Last measured report period (ms) and sensor noise (σ, mm); 0 = not measured yet.</summary>
        public double MeasuredPeriodMs { get; set; }
        public double MeasuredNoiseMm { get; set; }

        /// <summary>A fresh profile: the whole tablet (cropped to the display's aspect ratio), default buttons.</summary>
        public static TabletProfile CreateDefault(TabletInfo t, DisplaySettings d)
        {
            double w = t.WidthMm, h = t.HeightMm;
            double ratio = d.Width / Math.Max(1, d.Height);
            if (w / h > ratio) w = h * ratio; else h = w / ratio;
            return new TabletProfile
            {
                WidthMm = t.WidthMm,
                HeightMm = t.HeightMm,
                Area = new AreaSettings { Width = Math.Round(w, 3), Height = Math.Round(h, 3), X = Math.Round(t.WidthMm / 2, 3), Y = Math.Round(t.HeightMm / 2, 3) },
                Filter = new FilterSettings { AutoTuned = true },
                Bindings = new BindingSettings(),
            };
        }
    }

    public sealed class AppSettings
    {
        public const int CurrentVersion = 2;

        /// <summary>0 = file from the single-tablet build (no profiles yet).</summary>
        public int Version { get; set; }

        // The active tablet's profile. These objects are shared with Tablets[LastTablet].
        public AreaSettings Area { get; set; } = new();
        public FilterSettings Filter { get; set; } = new();
        public BindingSettings Bindings { get; set; } = new();

        public DisplaySettings Display { get; set; } = new();
        public bool LockAspect { get; set; } = true;
        public bool Clip { get; set; } = true;
        public bool IgnoreOutsideArea { get; set; }
        /// <summary>
        /// High priority class for the whole process. Off by default: the input threads get their priority from MMCSS
        /// either way, so this only lifts the UI and background threads above the game. Stored under a new name
        /// because older versions saved "HighPriority": true for everyone.
        /// </summary>
        [JsonPropertyName("HighPriorityProcess")]
        public bool HighPriority { get; set; }
        public bool MinimizeToTray { get; set; } = true;
        public bool LaunchOsuOnStart { get; set; }
        /// <summary>Show the tablet and feel as a Discord status (opt-in).</summary>
        public bool DiscordPresence { get; set; }
        /// <summary>The "still running in the tray" balloon was shown once already.</summary>
        public bool TrayHintShown { get; set; }
        public string OsuPath { get; set; } = "";

        /// <summary>Tablet profiles by tablet name, and the one in use.</summary>
        public string LastTablet { get; set; }
        public Dictionary<string, TabletProfile> Tablets { get; set; } = new();

        /// <summary>Display mapping per monitor arrangement (docked, laptop only, projector…).</summary>
        public Dictionary<string, DisplaySettings> DisplayByLayout { get; set; } = new();

        [JsonIgnore]
        public TabletProfile ActiveProfile => LastTablet != null && Tablets.TryGetValue(LastTablet, out var p) ? p : null;

        private void Activate(TabletProfile p)
        {
            p.Area ??= new AreaSettings();
            p.Filter ??= new FilterSettings();
            p.Bindings ??= new BindingSettings();
            Area = p.Area;
            Filter = p.Filter;
            Bindings = p.Bindings;
        }

        /// <summary>Make <paramref name="t"/> the active tablet. Returns true if a new profile had to be created.</summary>
        public bool SwitchTablet(TabletInfo t)
        {
            bool created = false;
            TabletProfile p;
            if (Version < CurrentVersion && LastTablet == null)
            {
                // Settings from the single-tablet build were tuned on this tablet: keep its feel and buttons
                // (and its area, unless an area was just imported from OpenTabletDriver for it).
                if (!Tablets.TryGetValue(t.Name, out p))
                    Tablets[t.Name] = p = new TabletProfile { Area = Area };
                p.Filter = Filter;
                p.Bindings = Bindings;
            }
            else if (!Tablets.TryGetValue(t.Name, out p))
            {
                Tablets[t.Name] = p = TabletProfile.CreateDefault(t, Display);
                created = true;
            }
            p.WidthMm = t.WidthMm;
            p.HeightMm = t.HeightMm;
            Version = CurrentVersion;
            LastTablet = t.Name;
            Activate(p);
            return created;
        }

        // ---------------- persistence ----------------
        private static readonly JsonSerializerOptions Json = new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };

        public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BetterTablet");
        public static string FilePath => Path.Combine(Folder, "settings.json");

        public static AppSettings Load(out string note)
        {
            note = null;
            try
            {
                if (File.Exists(FilePath))
                {
                    var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new AppSettings { Version = CurrentVersion };
                    loaded.Tablets ??= new();
                    loaded.DisplayByLayout ??= new();
                    loaded.Display ??= new();
                    if (loaded.ActiveProfile is { } active) loaded.Activate(active);
                    return loaded;
                }
            }
            catch (Exception e)
            {
                // Keep the unreadable file: the defaults are saved over settings.json right after this.
                string kept = FilePath + ".broken";
                try { File.Copy(FilePath, kept, true); } catch { kept = null; }
                note = "設定檔讀取失敗，已使用預設值" + (kept != null ? "（原檔保留為 settings.json.broken）" : "") + "：" + e.Message;
                Log.Write(note);
                return new AppSettings { Version = CurrentVersion };
            }

            var s = new AppSettings { Version = CurrentVersion };
            var imported = s.TryImportOtd();
            if (imported.Count > 0)
                note = "已從 OpenTabletDriver 匯入範圍設定：" + string.Join("、", imported);
            s.OsuPath = DefaultOsuPath();
            return s;
        }

        public void Save()
        {
            Directory.CreateDirectory(Folder);
            var tmp = FilePath + ".tmp";
            using (var file = File.Create(tmp))
            {
                file.Write(JsonSerializer.SerializeToUtf8Bytes(this, Json));
                file.Flush(flushToDisk: true); // on disk before it replaces the old file: a power cut leaves one or the other
            }
            File.Move(tmp, FilePath, true);
        }

        public static string DefaultOsuPath()
        {
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "osu!", "osu!.exe");
            return File.Exists(p) ? p : "";
        }

        /// <summary>
        /// Import every tablet's area from OpenTabletDriver's settings.json into its profile, plus the display mapping
        /// (OTD display coordinates are centred, relative to the virtual desktop's top-left). Returns the tablet names.
        /// </summary>
        public List<string> TryImportOtd()
        {
            var names = new List<string>();
            try
            {
                var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenTabletDriver", "settings.json");
                if (!File.Exists(path)) return names;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var vs = Native.VirtualScreen();
                foreach (var profile in doc.RootElement.GetProperty("Profiles").EnumerateArray())
                {
                    try
                    {
                        string name = profile.GetProperty("Tablet").GetString();
                        if (string.IsNullOrEmpty(name) || !profile.TryGetProperty("AbsoluteModeSettings", out var abs)) continue;
                        var t = abs.GetProperty("Tablet");
                        var area = new AreaSettings
                        {
                            Width = t.GetProperty("Width").GetDouble(),
                            Height = t.GetProperty("Height").GetDouble(),
                            X = t.GetProperty("X").GetDouble(),
                            Y = t.GetProperty("Y").GetDouble(),
                            Rotation = t.GetProperty("Rotation").GetDouble(),
                        };
                        if (area.Width <= 0 || area.Height <= 0) continue;

                        if (!Tablets.TryGetValue(name, out var p))
                        {
                            Tablets[name] = p = new TabletProfile { Filter = new FilterSettings { AutoTuned = true } };
                            var config = TabletDetector.FindConfiguration(name);
                            if (config != null)
                            {
                                p.WidthMm = config.Specifications.Digitizer.Width;
                                p.HeightMm = config.Specifications.Digitizer.Height;
                            }
                        }
                        p.Area ??= new AreaSettings();
                        p.Area.Width = area.Width; p.Area.Height = area.Height; p.Area.X = area.X; p.Area.Y = area.Y; p.Area.Rotation = area.Rotation;

                        if (names.Count == 0 || name == LastTablet)
                        {
                            var d = abs.GetProperty("Display");
                            double w = d.GetProperty("Width").GetDouble(), h = d.GetProperty("Height").GetDouble();
                            if (w > 0 && h > 0)
                            {
                                Display.Width = w;
                                Display.Height = h;
                                Display.Left = d.GetProperty("X").GetDouble() - w / 2 + vs.X;
                                Display.Top = d.GetProperty("Y").GetDouble() - h / 2 + vs.Y;
                                Display.Monitor = Native.GetMonitors().FirstOrDefault(Display.SameRect)?.Device;
                            }
                            Clip = abs.GetProperty("EnableClipping").GetBoolean();
                            IgnoreOutsideArea = abs.GetProperty("EnableAreaLimiting").GetBoolean();
                            LockAspect = abs.GetProperty("LockAspectRatio").GetBoolean();
                        }
                        names.Add(name);
                    }
                    catch (Exception e)
                    {
                        Log.Write("匯入 OTD 設定的一個板子失敗：" + e.Message);
                    }
                }
                if (LastTablet == null && names.Count > 0 && Version >= CurrentVersion)
                    LastTablet = names[0];
                if (ActiveProfile is { } active) Activate(active);
            }
            catch (Exception e)
            {
                Log.Write("匯入 OTD 設定失敗：" + e.Message);
            }
            return names;
        }
    }
}
