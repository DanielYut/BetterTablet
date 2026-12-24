using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Numerics;
using BetterTablet.Core;
using OpenTabletDriver.Plugin.Tablet;

// BetterTablet bench: self-tests + filter simulation under realistic tablet/USB/OS timing.
//   dotnet run -c Release            -> tests + full benchmark
//   dotnet run -c Release -- test    -> tests only (exit code 1 on failure)

if (args.Length > 0 && args[0] == "dump")
{
    Bench.DumpReports(args.Length > 1 ? double.Parse(args[1]) : 5);
    return 0;
}

if (args.Length > 0 && args[0] == "mem")
{
    // What a cached start (only the report parser) and a full database load cost.
    static long Managed() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return GC.GetTotalMemory(true); }
    static string Loaded() => string.Join("、", AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name)
        .Where(n => n.StartsWith("OpenTabletDriver") || n.StartsWith("Newtonsoft")).OrderBy(n => n));
    using var self = Process.GetCurrentProcess();
    long m0 = Managed(); self.Refresh(); long p0 = self.PrivateMemorySize64;
    var sw = Stopwatch.StartNew();
    var parser = TabletDetector.CreateParser("OpenTabletDriver.Configurations.Parsers.Wacom.Intuos.IntuosReportParser");
    TabletDevice.SafeParse(parser, new byte[] { 0x02, 0xE0, 0x10, 0x00, 0x10, 0x00, 0x00, 0x40, 0x00, 0x00 });
    double parserMs = sw.Elapsed.TotalMilliseconds;
    long m1 = Managed(); self.Refresh(); long p1 = self.PrivateMemorySize64;
    Console.WriteLine($"只建立解析器（快取啟動）：{parserMs:0} ms，私有記憶體 +{(p1 - p0) / 1048576.0:0.0} MB；已載入 {Loaded()}");
    sw.Restart();
    int count = TabletDetector.Configurations.Count;
    double loadMs = sw.Elapsed.TotalMilliseconds;
    long m2 = Managed(); self.Refresh(); long p2 = self.PrivateMemorySize64;
    Console.WriteLine($"板子資料庫 {count} 款：載入 {loadMs:0} ms，受管理記憶體 +{(m2 - m1) / 1048576.0:0.00} MB，私有記憶體 +{(p2 - p1) / 1048576.0:0.0} MB；已載入 {Loaded()}");
    return 0;
}

if (args.Length > 0 && args[0] == "osudb")
{
    // Reads a real osu!.db: every entry must parse, and the star ratings must look sane.
    var path = args.Length > 1 ? args[1] : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "osu!", "osu!.db");
    var sw = Stopwatch.StartNew();
    var all = OsuDb.Read(path).ToList();
    Console.WriteLine($"osu!.db：{all.Count} 張圖，{sw.ElapsedMilliseconds} ms");
    foreach (var e in all.Take(4).Concat(all.TakeLast(3)))
        Console.WriteLine($"  {e.Key}  mode {e.Mode}  {e.Stars:0.00}★");
    Console.WriteLine($"  星數合理（0–15）：{all.Count(e => e.Stars > 0 && e.Stars < 15)}/{all.Count}");
    foreach (var e in all.Take(3).Concat(all.TakeLast(2)))
        Console.WriteLine("  → " + OsuDb.ShortName(e.Artist, e.Title, e.Difficulty, e.Stars));
    foreach (var t in new[] { "Our Stolen Theory - United (L.A.O.S Remix) [Infinity]", "ZUTOMAYO - Byoushin wo Kamu (Long Version) [Extra Extra Extra Long Difficulty Name]", "ずっと真夜中でいいのに。 - 秒針を噛む [Insane]" })
    {
        var (a, ti, d) = OsuDb.Split(t);
        Console.WriteLine("  → " + OsuDb.ShortName(a, ti, d, 6.29f));
    }
    return 0;
}

if (args.Length > 0 && args[0] == "sweep")
{
    Bench.SweepPrediction();
    return 0;
}

int failures = Tests.Run();
if (args.Length > 0 && args[0] == "test")
    return failures == 0 ? 0 : 1;

Bench.CompareAlgorithms();
Bench.CompareTuning();
return failures == 0 ? 0 : 1;

static class Tests
{
    private static int _fail;

    private static void Check(string name, bool ok)
    {
        if (ok) return;
        Console.WriteLine("FAIL " + name);
        _fail++;
    }

    public static int Run()
    {
        _fail = 0;
        Database();
        Parsing();
        Core();
        Motion();
        Noise();
        Tuning();
        Profiles();
        Mapping();
        OsuDatabase();
        Keys();
        OsuDisplay();
        Console.WriteLine(_fail == 0 ? "自我測試：全部通過" : $"自我測試：{_fail} 項失敗");
        return _fail;
    }

    // ---------------- tablet database + detection ----------------
    private static void Database()
    {
        var configs = TabletDetector.Configurations;
        Console.WriteLine($"  板子資料庫：{configs.Count} 款（OpenTabletDriver.Configurations {typeof(OpenTabletDriver.Configurations.Parsers.Wacom.Intuos.IntuosReportParser).Assembly.GetName().Version}）");
        Check($"database has hundreds of tablets ({configs.Count})", configs.Count > 200);

        var parserNames = configs.SelectMany(c => c.DigitizerIdentifiers ?? new List<DeviceIdentifier>()).Select(i => i.ReportParser).Distinct().ToList();
        int broken = 0;
        foreach (var name in parserNames)
        {
            try { TabletDetector.CreateParser(name); }
            catch (Exception e) { broken++; Console.WriteLine($"  parser {name}: {e.Message}"); }
        }
        Check($"all {parserNames.Count} parsers can be created", broken == 0);

        var ctl = TabletDetector.FindConfiguration("Wacom CTL-480");
        Check("CTL-480 in database", ctl != null);
        if (ctl == null) return;

        const string Guid = "#{4d1e55b2-f16f-11cf-88cb-001111000030}";
        var pen = new HidCandidate(@"\\?\hid#vid_056a&pid_030e&mi_00#7&2a1b3c4d&0&0000" + Guid, 0x056A, 0x030E, 10, 0, 2);
        var aux = new HidCandidate(@"\\?\hid#vid_056a&pid_030e&mi_01#7&1f2e3d4c&0&0000" + Guid, 0x056A, 0x030E, 64, 0, 2);
        var other = new HidCandidate(@"\\?\hid#vid_1234&pid_5678#6&0&0000" + Guid, 0x1234, 0x5678, 10, 0, 0);
        Check("interface number parsed", pen.InterfaceNumber == 0 && aux.InterfaceNumber == 1 && other.InterfaceNumber == null);

        var matches = TabletDetector.Match(TabletDetector.Configurations, new[] { aux, other, pen }, (_, _) => null).ToList();
        Check("CTL-480 pen interface detected", matches.Any(m => m.Config.Name == "Wacom CTL-480" && m.Device == pen));
        Check("CTL-480 uses the Intuos parser", matches.FirstOrDefault(m => m.Device == pen)?.Identifier.ReportParser.EndsWith(".IntuosReportParser") == true);
        Check("aux interface is not a digitizer", !matches.Any(m => m.Device == aux));
        Check("unknown device ignored", !matches.Any(m => m.Device == other));

        var info = TabletInfo.FromConfig(ctl, ctl.DigitizerIdentifiers[0]);
        Check("CTL-480 size 152x95", info.WidthMm == 152 && info.HeightMm == 95);
        Check("CTL-480 100 lines/mm", Math.Abs(info.LinesPerMm - 100) < 1e-9);
        Check("CTL-480 1024 pressure levels", info.MaxPressure == 1023);

        // Device strings: a config that requires a string must not match when the string cannot be read.
        var stringConfig = configs.FirstOrDefault(c => c.DigitizerIdentifiers?.Any(i => i.DeviceStrings is { Count: > 0 }) == true);
        if (stringConfig != null)
        {
            var id = stringConfig.DigitizerIdentifiers.First(i => i.DeviceStrings is { Count: > 0 });
            var dev = new HidCandidate(@"\\?\hid#vid_x", id.VendorID, id.ProductID, (int)(id.InputReportLength ?? 0), (int)(id.OutputReportLength ?? 0), (int)(id.FeatureReportLength ?? 0));
            bool matchedWithoutStrings = TabletDetector.Match(new[] { stringConfig }, new[] { dev }, (_, _) => null).Any(m => m.Identifier == id);
            Check($"device strings required ({stringConfig.Name})", !matchedWithoutStrings);
        }

        // Tablet cache: every identifier of every tablet, through the cache file's JSON and back, must detect and
        // drive the tablet exactly like the database entry.
        int identifiers = 0, differ = 0;
        foreach (var config in configs)
            foreach (var id in config.DigitizerIdentifiers ?? new List<DeviceIdentifier>())
            {
                identifiers++;
                var json = System.Text.Json.JsonSerializer.Serialize(CachedTablet.From(config, id));
                var back = System.Text.Json.JsonSerializer.Deserialize<CachedTablet>(json).ToConfiguration();
                if (!SameForDriver(config, id, back, back.DigitizerIdentifiers[0]) && differ++ < 3)
                    Console.WriteLine($"  cache differs: {config.Name} ({id.VendorID:X4}:{id.ProductID:X4})");
            }
        Check($"tablet cache reproduces all {identifiers} identifiers", differ == 0);

        var cache = TabletCache.FromDatabase(configs);
        Check("cache knows the database's USB ids only", cache.Knows(0x056A, 0x030E) && !cache.Knows(0x1234, 0x5678));
        var penMatch = matches.First(m => m.Device == pen);
        cache.Remember(penMatch);
        cache.Remember(penMatch);
        var cached = TabletDetector.Match(cache.Configurations, new[] { aux, other, pen }, (_, _) => null).ToList();
        Check("cached tablet remembered once", cache.Tablets.Count == 1);
        Check("cached CTL-480 found on its pen interface only", cached.Count == 1 && cached[0].Device == pen);
        Check("cached CTL-480 same as database", cached.Count == 1 &&
              SameForDriver(penMatch.Config, penMatch.Identifier, cached[0].Config, cached[0].Identifier));
    }

    /// <summary>Everything detection, initialisation and the driver read from a configuration + identifier.</summary>
    private static bool SameForDriver(TabletConfiguration a, DeviceIdentifier ia, TabletConfiguration b, DeviceIdentifier ib)
    {
        static bool SameDict<TK, TV>(Dictionary<TK, TV> x, Dictionary<TK, TV> y) =>
            (x?.Count ?? 0) == (y?.Count ?? 0) && (x == null || x.All(kv => y != null && y.TryGetValue(kv.Key, out var v) && Equals(v, kv.Value)));
        static bool SameReports(List<byte[]> x, List<byte[]> y)
        {
            var xs = x?.Where(r => r is { Length: > 0 }).ToList() ?? new();
            var ys = y?.Where(r => r is { Length: > 0 }).ToList() ?? new();
            return xs.Count == ys.Count && xs.Zip(ys).All(p => p.First.SequenceEqual(p.Second));
        }
        return TabletInfo.FromConfig(a, ia) == TabletInfo.FromConfig(b, ib)
            && ia.VendorID == ib.VendorID && ia.ProductID == ib.ProductID
            && ia.InputReportLength == ib.InputReportLength && ia.OutputReportLength == ib.OutputReportLength
            && ia.FeatureReportLength == ib.FeatureReportLength
            && SameDict(ia.Attributes, ib.Attributes) && SameDict(a.Attributes, b.Attributes)
            && SameDict(ia.DeviceStrings, ib.DeviceStrings)
            && (ia.InitializationStrings ?? new List<byte>()).SequenceEqual(ib.InitializationStrings ?? new List<byte>())
            && SameReports(ia.FeatureInitReport, ib.FeatureInitReport) && SameReports(ia.OutputInitReport, ib.OutputInitReport);
    }

    // ---------------- report parsing through OpenTabletDriver's parsers ----------------
    private static void Parsing()
    {
        var ctl = TabletDetector.FindConfiguration("Wacom CTL-480");
        if (ctl == null) return;
        var parser = TabletDetector.CreateParser(ctl.DigitizerIdentifiers[0].ReportParser);
        ReportKind Parse(byte[] data, out PenReport r) => TabletDevice.Classify(TabletDevice.SafeParse(parser, data), out r);

        var inRange = new byte[] { 0x02, 0xE1, 0x10, 0x27, 0x8C, 0x0A, 0x20, 0x01, 0x0F, 0x00 };
        Check("pen report parsed", Parse(inRange, out var r) == ReportKind.Pen);
        Check("in range", r.InRange);
        Check($"x=10000 (got {r.X})", r.X == 10000);
        Check($"y=2700 (got {r.Y})", r.Y == 2700);
        Check($"pressure=288 (got {r.Pressure})", r.Pressure == 288);
        Check("no buttons", !r.Button1 && !r.Button2 && !r.Eraser);

        var btn = (byte[])inRange.Clone();
        btn[1] = 0xE6;
        Parse(btn, out var b);
        Check("buttons 1+2", b.Button1 && b.Button2);

        Check("out of range", Parse(new byte[] { 0x02, 0x80, 0, 0, 0, 0, 0, 0, 0, 0 }, out var o) == ReportKind.Pen && !o.InRange);
        Check("mouse-mode report is 'unknown' (triggers re-init)", Parse(new byte[] { 0x01, 0x00, 1, 2, 3, 4, 5, 6, 7, 8 }, out _) == ReportKind.Unknown);
        Check("short report does not throw", Parse(new byte[] { 0x02, 0x40 }, out _) != ReportKind.Pen);
        Check("empty report does not throw", Parse(Array.Empty<byte>(), out _) == ReportKind.Unknown);
    }

    // ---------------- filter core ----------------
    private static void Core()
    {
        // Steady report stream (with 1 ms USB-style arrival jitter), constant velocity
        // -> sample clock locks to the true period and velocity is exact despite the jittery arrivals.
        foreach (double period in new[] { 7.5, 5.0, 10.0, 3.75 })
        {
            var core = new LowLatencyCore();
            for (int i = 0; i < 600; i++)
                core.Push(new Vector2(i * 0.3f, 0), i * period + (i % 3 == 0 ? 0.0 : 0.9));
            Check($"period {period} learned", core.PeriodLearned);
            Check($"period {period} converges ({core.SamplePeriodMs:F3})", Math.Abs(core.SamplePeriodMs - period) < 0.05);
            Check($"period {period} velocity exact", Math.Abs(core.Velocity.X - 0.3f / (float)period) < 0.0005f);
            Check($"period {period} no false drops", core.DroppedReports == 0);
            core.Push(new Vector2(0, 0), 600 * period + 100); // long gap -> pen re-entered: state reset
            Check($"period {period} reset after gap", core.Velocity == Vector2.Zero);
            core.ResetAll();
            Check($"period {period} full reset forgets the period", !core.PeriodLearned && core.SamplePeriodMs == core.InitialPeriodMs);
        }
    }

    // ---------------- motion model ----------------
    private static void Motion()
    {
        // Clean samples of a circle: between reports and with prediction the output must stay close to the real path,
        // and catching up the velocity's age must be what makes it so.
        const double Period = 7.5, Radius = 30, Turn = 400;
        double Error(float turnCatchUp)
        {
            var core = new LowLatencyCore { StabilizerEnabled = false, PredictionMs = 5, PredictionMaxMm = 10, TurnCatchUp = turnCatchUp };
            Vector2 At(double t) => new((float)(Radius * Math.Cos(t / Turn * 2 * Math.PI)), (float)(Radius * Math.Sin(t / Turn * 2 * Math.PI)));
            double worst = 0;
            for (int i = 0; i < 200; i++)
            {
                double t = i * Period;
                core.Push(At(t), t);
                for (int k = 0; k < 7 && i > 50; k++)
                    worst = Math.Max(worst, (core.Output(t + k) - At(t + k + 5)).Length());
            }
            return worst;
        }
        double with = Error(1), without = Error(0);
        Check($"circle followed closely ({with:F3} mm, without catch-up {without:F3} mm)", with < 0.1 && with < without / 3);

        // A pen that does not move at all (identical reports), then moves: always a finite position.
        var idle = new LowLatencyCore();
        bool finite = true;
        for (int i = 0; i < 60; i++)
        {
            idle.Push(new Vector2(i < 40 ? 20 : 20 + (i - 40) * 0.5f, 10), i * Period);
            var o = idle.Output(i * Period + 3);
            finite &= float.IsFinite(o.X) && float.IsFinite(o.Y);
        }
        Check("identical reports keep the output finite", finite);

        // Braking to a stop: the output must not end up beyond the stop by more than it did without the catch-up.
        double Overshoot(float brakeCatchUp)
        {
            var core = new LowLatencyCore { StabilizerEnabled = false, PredictionMs = 5, PredictionMaxMm = 10, BrakeCatchUp = brakeCatchUp };
            double worst = 0;
            for (int i = 0; i < 40; i++)
            {
                double t = i * Period, u = Math.Min(t / 130, 1);
                core.Push(new Vector2((float)(40 * u * u * u * (10 - 15 * u + 6 * u * u)), 0), t);
                for (int k = 0; k < 7; k++) worst = Math.Max(worst, core.Output(t + k).X - 40);
            }
            return worst;
        }
        Check($"braking overshoots no more ({Overshoot(0.5f):F3} mm, before {Overshoot(0):F3} mm)", Overshoot(0.5f) <= Overshoot(0) + 1e-4);
    }

    // ---------------- noise measurement ----------------
    private static void Noise()
    {
        var rng = new Random(7);
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());

        foreach (double sigma in new[] { 0.003, 0.01, 0.03 })
        {
            var still = new NoiseMeter();
            for (int i = 0; i < 2000; i++)
                still.Add(new Vector2((float)(40 + sigma * Gauss()), (float)(30 + sigma * Gauss())));
            Check($"still pen noise σ={sigma * 1000}µm → {still.NoiseMm * 1000:F2}µm", still.Ready && Math.Abs(still.NoiseMm / sigma - 1) < 0.15);

            // Slow drawing (10 mm/s circle at 133 Hz) must not inflate the estimate much.
            var slow = new NoiseMeter();
            for (int i = 0; i < 4000; i++)
            {
                double t = i * 7.5 / 1000, a = t * 10 / 15; // 15 mm radius, 10 mm/s
                slow.Add(new Vector2((float)(40 + 15 * Math.Cos(a) + sigma * Gauss()), (float)(30 + 15 * Math.Sin(a) + sigma * Gauss())));
            }
            Check($"slow drawing noise σ={sigma * 1000}µm → {slow.NoiseMm * 1000:F2}µm", slow.Ready && Math.Abs(slow.NoiseMm / sigma - 1) < 0.2);
        }

        var fast = new NoiseMeter();
        for (int i = 0; i < 1000; i++)
            fast.Add(new Vector2(i * 0.5f, 0)); // 66 mm/s: never "still"
        Check("fast strokes are not used for noise", fast.Samples == 0);
    }

    // ---------------- auto-tuning ----------------
    private static void Tuning()
    {
        var nominal = new AutoTune.Input(7.5, 0.01, 1920 / 58.3333, true);
        var rec = AutoTune.Recommend(nominal);
        Check($"CTL-480 prediction 3 ms (got {rec.PredictionMs})", rec.PredictionMs == 3);
        Check($"CTL-480 prediction cap 2 mm (got {rec.PredictionMaxMm})", rec.PredictionMaxMm == 2);
        Check("recommendation is deterministic", !AutoTune.Differs(rec, AutoTune.Recommend(nominal)));
        Check("recommendation marked auto", rec.AutoTuned);
        Check("faster tablet predicts less", AutoTune.Recommend(nominal with { PeriodMs = 3.75 }).PredictionMs < rec.PredictionMs);
        Check("no high-res timer → 500 Hz output", AutoTune.Recommend(nominal with { HighResTimer = false }).UpsampleHz == 500);
        Check("noisier tablet → more smoothing", AutoTune.Recommend(nominal with { NoiseMm = 0.03 }).MinCutoff < rec.MinCutoff);
        Check("smaller area → more smoothing", AutoTune.Recommend(nominal with { PxPerMm = 60 }).MinCutoff <= rec.MinCutoff);

        // The promise: a still pen stays within the target shake (or gets the strongest smoothing available).
        int checkedCases = 0;
        foreach (double period in new[] { 3.75, 5, 7.5, 10 })
        foreach (double noise in new[] { 0.002, 0.01, 0.03, 0.08 })
        foreach (double pxPerMm in new[] { 12.0, 33, 60 })
        {
            var x = new AutoTune.Input(period, noise, pxPerMm, true);
            var f = AutoTune.Recommend(x);
            double jitterPx = AutoTune.StillJitterMm(f, period, noise, f.MinCutoff, f.Beta) * pxPerMm;
            bool maxedOut = f.MinCutoff <= 1 && f.Beta <= 2; // strongest smoothing allowed without lagging slow aim
            Check($"still jitter {period}ms/{noise * 1000}µm/{pxPerMm}px/mm = {jitterPx:F3}px (cutoff {f.MinCutoff}, β {f.Beta})",
                  jitterPx <= AutoTune.BalancedJitterPx * 1.02 || maxedOut);
            checkedCases++;
        }
        Check("tuning grid ran", checkedCases == 48);

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) AutoTune.Recommend(nominal with { NoiseMm = 0.005 + i * 0.002 });
        double ms = sw.Elapsed.TotalMilliseconds / 20;
        Console.WriteLine($"  自動最佳化計算時間：{ms:F1} ms / 次");
        Check("recommendation is fast enough for the UI thread", ms < 30);

        var stable = AutoTune.Preset("stable", nominal);
        var fastPreset = AutoTune.Preset("fast", nominal);
        Check("stable preset is steadier than balanced", stable.MinCutoff <= rec.MinCutoff && stable.PredictionMs < rec.PredictionMs);
        Check("fast preset predicts more than balanced", fastPreset.PredictionMs > rec.PredictionMs);
        Check("raw preset disables processing", AutoTune.Preset("raw", nominal) is { Upsample: false, Stabilizer: false, PredictionMs: 0 });
    }

    // ---------------- per-tablet profiles ----------------
    private static void Profiles()
    {
        var ctl = new TabletInfo("Wacom CTL-480", 152, 95, 15200, 9500, 1023, "p");
        var big = new TabletInfo("XP-Pen Deco 01", 254, 158.75, 50800, 31750, 8191, "p");

        // A settings file from the single-tablet build: its tuning belongs to the first tablet seen.
        var v1 = new AppSettings();
        v1.Filter.MinCutoff = 7;
        v1.Area.Width = 50;
        Check("v1 tablet keeps its tuning", !v1.SwitchTablet(ctl) && v1.Filter.MinCutoff == 7 && v1.Area.Width == 50);
        Check("profile shares the active objects", ReferenceEquals(v1.ActiveProfile.Filter, v1.Filter));

        // A new tablet gets its own profile: whole tablet at the display's aspect ratio.
        Check("new tablet creates a profile", v1.SwitchTablet(big));
        Check("new tablet area fits the tablet", v1.Area.Width <= big.WidthMm && v1.Area.Height <= big.HeightMm);
        Check("new tablet area has the display aspect", Math.Abs(v1.Area.Width / v1.Area.Height - 16.0 / 9) < 0.01);
        Check("new tablet starts auto-tuned", v1.Filter.AutoTuned);
        v1.Filter.MinCutoff = 3;

        // Switching back restores the first tablet's own values.
        Check("switch back: existing profile", !v1.SwitchTablet(ctl));
        Check("switch back restores tuning", v1.Filter.MinCutoff == 7 && v1.Area.Width == 50);
        v1.SwitchTablet(big);
        Check("each tablet keeps its own tuning", v1.Filter.MinCutoff == 3);
        var old = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{\"HighPriority\":true}");
        Check("old default high priority is not carried over", !old.HighPriority);
    }

    // ---------------- osu!'s monitor ----------------
    private static void OsuDisplay()
    {
        var left = new MonitorInfo { Index = 2, Device = @"\\.\DISPLAY5", Width = 1920, Height = 1080, Primary = true };
        var right = new MonitorInfo { Index = 3, Device = @"\\.\DISPLAY1", Left = 1920, Width = 1920, Height = 1080 };
        var mapped = new DisplaySettings { Left = 0, Top = 0, Width = 1920, Height = 1080 };
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "Display = 1\r\nMouseSpeed = 1\r\n");
            CheckItem Item(string device) => OsuConfig.Check(path, mapped, new[] { left, right }, device).Find(c => c.Label.Contains("所在的螢幕"));
            Check("osu! closed: its monitor is not guessed from the cfg", Item(null) == null);
            Check("osu! on the mapped monitor is fine", Item(left.Device) is { Level: CheckLevel.Ok });
            Check("osu! on another monitor is reported", Item(right.Device) is { Level: CheckLevel.Bad } bad && bad.OsuMonitor == right);
        }
        finally { File.Delete(path); }
    }

    // ---------------- key bindings ----------------
    private static void Keys()
    {
        // Same scan code, different key: only the extended flag tells them apart.
        foreach (var (name, vk) in new (string, ushort)[] { ("Left", 0x25), ("Up", 0x26), ("Right", 0x27), ("Down", 0x28), ("Insert", 0x2D), ("Delete", 0x2E), ("Home", 0x24), ("End", 0x23), ("PageUp", 0x21), ("RightCtrl", 0xA3), ("RightAlt", 0xA5) })
            Check($"{name} is sent as an extended key", Native.KeyCode(vk) is { Scan: > 0, Flag: Native.KEYEVENTF_EXTENDEDKEY });
        foreach (var (name, vk) in new (string, ushort)[] { ("Z", 0x5A), ("X", 0x58), ("Space", 0x20), ("Numpad4", 0x64), ("LeftCtrl", 0xA2), ("LeftShift", 0xA0), ("F1", 0x70) })
            Check($"{name} is sent as a normal key", Native.KeyCode(vk) is { Scan: > 0, Flag: 0 });
        Check("own process elevation can be read", Native.IsElevated(Environment.ProcessId) != null);
    }

    // ---------------- osu!.db ----------------
    private static void OsuDatabase()
    {
        // A generated file: names longer than one length byte, timing points and tags larger than the read buffer.
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bettertablet-test-" + Environment.ProcessId);
        System.IO.Directory.CreateDirectory(dir);
        try
        {
            const int Count = 400;
            foreach (int version in new[] { 20191105, 20250108 }) // with entry sizes and double stars / without and float stars
            {
                using (var w = new System.IO.BinaryWriter(System.IO.File.Create(System.IO.Path.Combine(dir, "osu!.db"))))
                {
                    void Str(string s) { if (s == "") w.Write((byte)0); else { w.Write((byte)0x0b); w.Write(s); } }
                    w.Write(version); w.Write(1); w.Write(true); w.Write(0L); Str("player"); w.Write(Count);
                    for (int i = 0; i < Count; i++)
                    {
                        if (version < 20191106) w.Write(0);
                        Str(i == 7 ? "" : "Artist " + i); Str("藝人"); Str("Title " + i + (i % 50 == 0 ? new string('x', 300) : "")); Str("曲名");
                        Str("mapper"); Str(i % 2 == 0 ? "Insane" : "秒針"); Str("a.mp3"); Str("md5"); Str("a.osu");
                        w.Write((byte)4); w.Write(new byte[6 + 8 + 16 + 8]);
                        for (int mode = 0; mode < 4; mode++)
                        {
                            w.Write(2);
                            foreach (int mods in new[] { 64, 0 })
                            {
                                w.Write((byte)8); w.Write(mods);
                                float stars = mods != 0 ? 99 : mode + i / 100f;
                                if (version < 20250107) { w.Write((byte)0x0d); w.Write((double)stars); } else { w.Write((byte)0x0c); w.Write(stars); }
                            }
                        }
                        w.Write(new byte[12]);
                        int points = i % 100 == 3 ? 9000 : i % 5;
                        w.Write(points); w.Write(new byte[points * 17]);
                        w.Write(new byte[12 + 4 + 2 + 4]); w.Write((byte)(i % 4));
                        Str(""); Str(i % 90 == 1 ? new string('t', 70000) : "tags"); w.Write((short)0); Str("");
                        w.Write(new byte[10]); Str("folder"); w.Write(new byte[8 + 5 + 4 + 1]);
                    }
                }

                var all = OsuDb.Read(System.IO.Path.Combine(dir, "osu!.db")).ToList();
                Check($"osu!.db {version}: all maps read", all.Count == Count);
                Check($"osu!.db {version}: stars and mode", all.Select((e, i) => e.Mode == i % 4 && Math.Abs(e.Stars - (i % 4 + i / 100f)) < 1e-4).All(ok => ok));
                Check($"osu!.db {version}: every map is found by its name", all.All(e => OsuDb.Find(dir, e.Key) == e));
                Check($"osu!.db {version}: unknown map", OsuDb.Find(dir, "Artist 1 - Title 1 [Nope]") == null);

                long before = GC.GetAllocatedBytesForCurrentThread();
                OsuDb.Find(dir, "nope");
                long used = GC.GetAllocatedBytesForCurrentThread() - before;
                Check($"osu!.db {version}: a lookup allocates only its buffer ({used / 1024} KB)", used < 100 * 1024);
            }
        }
        finally
        {
            System.IO.Directory.Delete(dir, true);
        }
    }

    // ---------------- screen edges and tablet area ----------------
    private static void Mapping()
    {
        // The pixel Windows puts the cursor on must be the display's own first / last one, on any monitor arrangement.
        foreach (var (origin, size, start, length) in new[] { (-1080, 4920, 0, 1920), (-1080, 4920, 1920, 1920), (-1080, 4920, -1080, 1080), (0, 1920, 0, 1920), (-839, 1920, 0, 1080), (0, 4486, 1920, 2566) })
        {
            var axis = new ScreenAxis(origin, size, start, length, true);
            int Pixel(double px) => (int)Math.Floor(axis.ToAbsolute(px) * (double)size / 65536) + origin;
            Check($"left edge stays on display {start}+{length} (got {Pixel(start)})", Pixel(start) == start && Pixel(start - 500) == start);
            Check($"right edge stays on display {start}+{length} (got {Pixel(start + length)})", Pixel(start + length) == start + length - 1 && Pixel(start + length + 500) == start + length - 1);
        }
        var free = new ScreenAxis(-1080, 4920, 0, 1920, false);
        Check("without clipping the cursor may leave the display", free.ToAbsolute(2500) > free.ToAbsolute(1920));

        foreach (var ratio in new[] { 16.0 / 9, 9.0 / 16, 1, 21.0 / 9 })
            foreach (var width in new[] { 1.0, 20, 58.3333, 500 })
            {
                var (w, h) = AreaSettings.FitAspect(width, ratio, 152, 95);
                Check($"aspect {ratio:F2} at {width} mm holds and fits ({w:F2}x{h:F2})", Math.Abs(w / h - ratio) < 1e-9 && w <= 152 + 1e-9 && h <= 95 + 1e-9 && w >= 5 - 1e-9 && h >= 3 - 1e-9);
            }
        Check("a size that fits is not changed", AreaSettings.FitAspect(58.3333, 16.0 / 9, 152, 95).Width == 58.3333);

        var a = new AreaSettings { Width = 60, Height = 30, X = 0, Y = 200 };
        a.KeepOnTablet(152, 95);
        Check("area moved back onto the tablet", a.X == 30 && a.Y == 80);
        a = new AreaSettings { Width = 60, Height = 30, X = 0, Y = 0, Rotation = 90 };
        a.KeepOnTablet(152, 95);
        Check("rotated area uses its rotated size", Math.Abs(a.X - 15) < 1e-9 && Math.Abs(a.Y - 30) < 1e-9);
        a = new AreaSettings();
        a.KeepOnTablet(152, 95);
        Check("area inside the tablet is not moved", a.X == 74.24324 && a.Y == 36.5625);
    }
}

static class Bench
{
    private const double SamplePeriod = 1000.0 / 133.33;   // CTL-480 sample period
    private const double DeviceLatency = 2.0;              // sensor -> USB endpoint (unknown in reality; constant, so prediction covers it)

    private static readonly (string Name, Func<double, Vector2> Path)[] Paths =
    {
        ("快速圓形 stream", t => new Vector2((float)(30 * Math.Cos(t / 400 * 2 * Math.PI)), (float)(30 * Math.Sin(t / 400 * 2 * Math.PI)))),
        ("來回跳點", t => { double p = (t % 300) / 300; double x = p < 0.5 ? -25 + 50 * Smooth(p * 2) : 25 - 50 * Smooth((p - 0.5) * 2); return new Vector2((float)x, 0); }),
        ("慢速精準圓", t => new Vector2((float)(10 * Math.Cos(t / 2000 * 2 * Math.PI)), (float)(10 * Math.Sin(t / 2000 * 2 * Math.PI)))),
        ("靜止懸停", t => new Vector2(5, 5)),
    };

    public static void CompareAlgorithms()
    {
        var variants = new (string Name, Func<IFilter> Make)[]
        {
            ("舊版（OTD 外掛）", () => new LegacyFilter()),
            ("新版：只開取樣時鐘", () => new NewFilter(c => { c.DynamicPrediction = false; })),
            ("新版：取樣時鐘+煞車（無彎道）", () => new NewFilter(c => { c.CurveGain = 0f; })),
            ("新版：全開（彎道 1.0，預設）", () => new NewFilter(c => { })),
        };

        foreach (var pred in new[] { 3f, 6f })
        {
            Console.WriteLine($"\n================ 演算法比較：預測 {pred} ms（133 Hz，平均 3 個亂數種子）================");
            foreach (var (pname, path) in Paths)
            {
                Console.WriteLine($"-- {pname}");
                foreach (var (vname, make) in variants)
                    Print(vname, pname, Average(seed => Simulate(make(), path, seed, SamplePeriod, DeviceLatency, 0.015, pred)));
            }
        }
    }

    /// <summary>
    /// Fixed defaults (tuned for a 133 Hz CTL-480) vs. auto-tuned settings on tablets with other report rates and noise.
    /// Device latency is modelled as half a scan period + 1 ms (the same assumption auto-tuning makes).
    /// </summary>
    public static void CompareTuning()
    {
        Console.WriteLine("\n================ 自動最佳化 vs 固定預設（不同板子；範圍 58mm → 1920px）================");
        const double PxPerMm = 1920 / 58.3333;
        foreach (var (hz, noise) in new[] { (100.0, 0.02), (133.33, 0.015), (200.0, 0.01), (266.0, 0.03) })
        {
            double period = 1000 / hz, latency = period / 2 + 1;
            var fixedSettings = new FilterSettings();
            var input = new AutoTune.Input(period, noise, PxPerMm, true);
            var tuned = AutoTune.Recommend(input);
            var fast = AutoTune.Preset("fast", input);
            Console.WriteLine($"-- {hz:0} Hz、雜訊 {noise * 1000:0} µm  → 平衡：預測 {tuned.PredictionMs} ms、平滑 {tuned.MinCutoff} Hz、β {tuned.Beta}；極速：預測 {fast.PredictionMs} ms");
            foreach (var (pname, path) in Paths)
            {
                var a = Average(seed => Simulate(new NewFilter(fixedSettings.ApplyTo), path, seed, period, latency, noise, null));
                var b = Average(seed => Simulate(new NewFilter(c => { tuned.ApplyTo(c); c.NoiseMm = (float)noise; }), path, seed, period, latency, noise, null));
                var d = Average(seed => Simulate(new NewFilter(c => { fast.ApplyTo(c); c.NoiseMm = (float)noise; }), path, seed, period, latency, noise, null));
                Console.WriteLine($"   {pname,-10} 固定預設：{Describe(pname, a, PxPerMm)}");
                Console.WriteLine($"   {"",-10} 自動平衡：{Describe(pname, b, PxPerMm)}");
                Console.WriteLine($"   {"",-10} 自動極速：{Describe(pname, d, PxPerMm)}");
            }
        }
    }

    /// <summary>Print raw reports of the first detected tablet with their classification (reads alongside a running driver).</summary>
    public static void DumpReports(double seconds)
    {
        var devices = HidSharp.DeviceList.Local.GetHidDevices().Select(d =>
        {
            try { return (Dev: d, Cand: new HidCandidate(d.DevicePath, d.VendorID, d.ProductID, d.GetMaxInputReportLength(), d.GetMaxOutputReportLength(), d.GetMaxFeatureReportLength())); }
            catch { return (Dev: d, Cand: null); }
        }).Where(x => x.Cand != null).ToList();
        var match = TabletDetector.Match(TabletDetector.Configurations, devices.Select(x => x.Cand).ToList(), (_, _) => null).FirstOrDefault();
        if (match == null) { Console.WriteLine("找不到板子"); return; }
        var dev = devices.First(x => x.Cand == match.Device).Dev;
        var parser = TabletDetector.CreateParser(match.Identifier.ReportParser);
        Console.WriteLine($"{match.Config.Name} · {match.Identifier.ReportParser} · {match.Device.Path}");
        if (!dev.TryOpen(out var stream)) { Console.WriteLine("無法開啟"); return; }
        using (stream)
        {
            stream.ReadTimeout = 500;
            var counts = new Dictionary<string, int>();
            var sw = Stopwatch.StartNew();
            var buffer = new byte[match.Device.InputLength];
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                int n;
                try { n = stream.Read(buffer, 0, buffer.Length); } catch (TimeoutException) { continue; }
                var data = buffer.Take(n).ToArray();
                var parsed = TabletDevice.SafeParse(parser, data);
                var kind = TabletDevice.Classify(parsed, out var r);
                string key = $"{kind,-7} {parsed?.GetType().Name ?? "null",-22} id={data[0]:X2} b1={(n > 1 ? data[1] : 0):X2}";
                counts[key] = counts.GetValueOrDefault(key) + 1;
                if (counts[key] <= 3)
                    Console.WriteLine($"{sw.Elapsed.TotalMilliseconds,8:F1}ms  {key}  {BitConverter.ToString(data)}" + (kind == ReportKind.Pen ? $"  inRange={r.InRange} x={r.X} y={r.Y} p={r.Pressure}" : ""));
            }
            Console.WriteLine("---- 統計");
            foreach (var (k, v) in counts.OrderByDescending(kv => kv.Value)) Console.WriteLine($"{v,6}  {k}");
        }
    }

    /// <summary>How much prediction is best at each report rate (device latency modelled as half a scan + 1 ms)?</summary>
    public static void SweepPrediction()
    {
        Console.WriteLine("預測量掃描：成本 = 快速圓平均誤差 + 跳點平均誤差 + 2×衝過頭（越低越好）");
        foreach (double hz in new[] { 100.0, 133.33, 200, 266, 500 })
        {
            double period = 1000 / hz, latency = period / 2 + 1;
            var line = new System.Text.StringBuilder($"{hz,6:0} Hz (延遲 {latency + 0.65:0.0}ms): ");
            double best = double.MaxValue, bestP = 0;
            for (double pred = 0; pred <= 7.01; pred += 0.5)
            {
                var f = new FilterSettings { PredictionMs = pred, PredictionMaxMm = Math.Max(1, pred * 0.67) };
                var circle = Average(seed => Simulate(new NewFilter(c => { f.ApplyTo(c); c.NoiseMm = 0.015f; }), Paths[0].Path, seed, period, latency, 0.015, null));
                var jumps = Average(seed => Simulate(new NewFilter(c => { f.ApplyTo(c); c.NoiseMm = 0.015f; }), Paths[1].Path, seed, period, latency, 0.015, null));
                double cost = circle.Avg + jumps.Avg + 2 * jumps.Overshoot;
                if (cost < best) { best = cost; bestP = pred; }
                line.Append($"{pred:0.0}:{cost:F2} ");
            }
            Console.WriteLine(line + $" → 最佳 {bestP} ms（{bestP / (latency + 0.65) * 100:0}% 延遲）");
        }
    }

    private static string Describe(string path, Metrics m, double pxPerMm) => path switch
    {
        "來回跳點" => $"平均誤差 {m.Avg:F3}mm  衝過頭 {m.Overshoot:F2}mm",
        "靜止懸停" => $"靜止抖動 {m.Jitter * pxPerMm:F2}px",
        _ => $"平均誤差 {m.Avg:F3}mm  P95 {m.P95:F3}mm  顆粒感 {m.Rough * 1000,5:F1}µm",
    };

    private static void Print(string variant, string path, Metrics m)
    {
        string extra = path == "來回跳點" ? $"  衝過頭 {m.Overshoot:F2}mm" : path == "靜止懸停" ? $"  靜止抖動 {m.Jitter * 1000:F1}µm" : "";
        Console.WriteLine($"   {variant,-22} 平均誤差 {m.Avg:F3}mm  P95 {m.P95:F3}mm  顆粒感 {m.Rough * 1000,5:F1}µm{extra}");
    }

    private static Metrics Average(Func<int, Metrics> run)
    {
        var runs = Enumerable.Range(1, 3).Select(run).ToList();
        return new Metrics(runs.Average(r => r.Avg), runs.Average(r => r.P95), runs.Average(r => r.Rough),
                           runs.Average(r => r.Overshoot), runs.Average(r => r.Jitter));
    }

    private static double Smooth(double u) => u * u * (3 - 2 * u);

    private static Metrics Simulate(IFilter f, Func<double, Vector2> path, int seed, double period, double deviceLatency, double noise, float? predictionMs)
    {
        if (predictionMs is float p) f.Prediction = p;
        var rng = new Random(seed);
        double Gauss() => Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());

        // Pre-compute report arrivals: sample -> device latency -> 1 ms USB poll grid -> OS jitter (+ rare spikes).
        var reports = new List<(double Arrival, Vector2 Pos)>();
        double pollPhase = rng.NextDouble(), lastArrival = 0;
        for (double s = 0; s < 4000; s += period)
        {
            var pos = path(s) + new Vector2((float)(Gauss() * noise), (float)(Gauss() * noise));
            pos = new Vector2(MathF.Round(pos.X * 100) / 100, MathF.Round(pos.Y * 100) / 100); // 0.01 mm resolution
            double a = Math.Ceiling(s + deviceLatency - pollPhase) + pollPhase;                // USB 1 ms polling
            a += -Math.Log(1 - rng.NextDouble()) * 0.15;                                       // OS scheduling jitter
            if (rng.NextDouble() < 0.02) a += 1 + rng.NextDouble() * 3;                        // rare delivery spike
            a = Math.Max(a, lastArrival + 0.05);
            lastArrival = a;
            reports.Add((a, pos));
        }

        var errs = new List<double>();
        var errVecs = new List<Vector2>();
        var outs = new List<Vector2>();
        double overshoot = 0;
        int ri = 0;
        for (double t = 0; t < 4000; t += 1.0) // 1 kHz output clock
        {
            while (ri < reports.Count && reports[ri].Arrival <= t)
            {
                f.Push(reports[ri].Pos, reports[ri].Arrival);
                ri++;
            }
            if (t < 600 || ri == 0) continue; // warm-up
            var o = f.Output(t);
            var truth = path(t);
            errs.Add((o - truth).Length());
            errVecs.Add(o - truth);
            outs.Add(o);
            overshoot = Math.Max(overshoot, Math.Abs(o.X) - 25);
        }

        errs.Sort();
        double rough = 0;
        for (int i = 2; i < errVecs.Count; i++)
            rough += (errVecs[i] - 2 * errVecs[i - 1] + errVecs[i - 2]).LengthSquared();
        var mean = outs.Aggregate(Vector2.Zero, (a, b) => a + b) / outs.Count;
        double jitter = Math.Sqrt(outs.Sum(o => (double)(o - mean).LengthSquared()) / outs.Count / 2); // per axis
        return new Metrics(errs.Average(), errs[(int)(errs.Count * 0.95)], Math.Sqrt(rough / (errVecs.Count - 2)), Math.Max(0, overshoot), jitter);
    }
}

record Metrics(double Avg, double P95, double Rough, double Overshoot, double Jitter);

interface IFilter
{
    float Prediction { set; }
    void Push(Vector2 pos, double arrivalMs);
    Vector2 Output(double nowMs);
}

/// The previous algorithm: raw arrival deltas, fixed-grid upsampling from the last arrival.
sealed class LegacyFilter : IFilter
{
    private readonly Legacy.LowLatencyCore _c = new();
    private double _last = double.NaN;
    public float Prediction { set => _c.PredictionMs = value; }
    public void Push(Vector2 pos, double t) { _c.Push(pos, double.IsNaN(_last) ? 0f : (float)(t - _last)); _last = t; }
    public Vector2 Output(double t) => _c.Output((float)(t - _last));
}

sealed class NewFilter : IFilter
{
    private readonly LowLatencyCore _c = new();
    public NewFilter(Action<LowLatencyCore> cfg) => cfg(_c);
    public float Prediction { set => _c.PredictionMs = value; }
    public void Push(Vector2 pos, double t) => _c.Push(pos, t);
    public Vector2 Output(double t) => _c.Output(t);
}
