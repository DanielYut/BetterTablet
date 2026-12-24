using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using BetterTablet.Core;

namespace BetterTablet.UI
{
    public sealed record ActionOption(ButtonAction Value, string Label) { public override string ToString() => Label; }

    public sealed class MainViewModel : INotifyPropertyChanged
    {
        public AppSettings S { get; }
        private readonly Engine _engine;
        private readonly DispatcherTimer _saveTimer;
        private bool _suppress, _retunePending, _sessionTuned, _tuneInfoDirty;
        private TabletMeasurement _measure;
        private string _layout;

        public event PropertyChangedEventHandler PropertyChanged;
        public event Action AreaChanged;
        /// <summary>Short user-facing notices (profile switched, auto-tuned, …).</summary>
        public event Action<string> Toast;

        public static IReadOnlyList<ActionOption> ActionOptions { get; } = new[]
        {
            new ActionOption(ButtonAction.None, "無"),
            new ActionOption(ButtonAction.LeftClick, "滑鼠左鍵"),
            new ActionOption(ButtonAction.RightClick, "滑鼠右鍵"),
            new ActionOption(ButtonAction.MiddleClick, "滑鼠中鍵"),
            new ActionOption(ButtonAction.Key, "鍵盤按鍵"),
        };

        public MainViewModel(AppSettings settings, Engine engine)
        {
            S = settings;
            _engine = engine;
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _saveTimer.Tick += (_, _) =>
            {
                _saveTimer.Stop();
                if (_retunePending) Retune();
                if (_tuneInfoDirty) RefreshTuneInfo();
                Save();
            };
            UseMonitorLayout(Native.GetMonitors(), startup: true);
            ForgetAreaHistory();
            _engine.Apply(S);
            RefreshTuneInfo();
        }

        public void Save()
        {
            try { S.Save(); }
            catch (Exception e) { Log.Write("儲存設定失敗：" + e.Message); }
        }

        private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        private void Changed([CallerMemberName] string name = null)
        {
            Notify(name);
            if (_suppress) return;
            _engine.Apply(S);
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        /// <summary>Raise change notifications for everything (after bulk edits).</summary>
        public void RefreshAll()
        {
            _suppress = true;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
            _suppress = false;
            RecordArea();
            _engine.Apply(S);
            _saveTimer.Stop(); _saveTimer.Start();
            AreaChanged?.Invoke();
        }

        private static double R(double v, int digits = 3) => Math.Round(v, digits);

        // =====================================================================================
        //  Tablet and its profile
        // =====================================================================================
        public TabletInfo Tablet { get; private set; }

        public string TabletName => Tablet?.Name ?? (S.LastTablet != null ? S.LastTablet + "（未連線）" : "尚未偵測到板子");
        public double TabletWidthMm => Tablet?.WidthMm ?? (S.ActiveProfile?.WidthMm > 0 ? S.ActiveProfile.WidthMm : 152);
        public double TabletHeightMm => Tablet?.HeightMm ?? (S.ActiveProfile?.HeightMm > 0 ? S.ActiveProfile.HeightMm : 95);

        /// <summary>Called on the UI thread when the engine connects a tablet (or loses it: null).</summary>
        public void OnTabletChanged(TabletInfo info)
        {
            Tablet = info;
            if (info != null)
            {
                bool switching = info.Name != S.LastTablet;
                bool created = S.SwitchTablet(info);
                _measure = default;
                if (switching || created) _sessionTuned = false;
                if (created)
                {
                    Follow("balanced", Target("balanced"));
                    Toast?.Invoke($"偵測到新板子 {info.Name}：已建立專屬設定並自動調整");
                }
                else if (switching)
                {
                    Toast?.Invoke($"偵測到 {info.Name}：已切換到它的專屬設定");
                }
                ClampAreaToTablet();
                RefreshAll();
                ForgetAreaHistory();
            }
            else
            {
                Notify(nameof(TabletName));
            }
            RefreshTuneInfo();
        }

        /// <summary>A profile made on another tablet (or before detection) may not fit this one.</summary>
        private void ClampAreaToTablet()
        {
            var a = S.Area;
            a.Width = Math.Clamp(a.Width, 5, TabletWidthMm);
            a.Height = Math.Clamp(a.Height, 3, TabletHeightMm);
            a.X = Math.Clamp(a.X, 0, TabletWidthMm);
            a.Y = Math.Clamp(a.Y, 0, TabletHeightMm);
        }

        // =====================================================================================
        //  Feel presets (each computed for this tablet and kept tuned to its measurements)
        // =====================================================================================
        /// <summary>The preset the filter follows, or null once it was tuned by hand.</summary>
        public string ActivePreset => S.Filter.AutoTuned ? (S.Filter.Preset ?? "balanced") : null;
        public bool IsRaw => ActivePreset == "raw";
        public bool IsStable => ActivePreset == "stable";
        public bool IsBalanced => ActivePreset == "balanced";
        public bool IsFast => ActivePreset == "fast";
        public string PresetHint => ActivePreset switch
        {
            "raw" => "不做任何處理：游標完全照板子的回報移動",
            "stable" => "防抖較強、預測較輕：游標最穩，適合精準型的圖",
            "balanced" => "推薦：依這塊板子的實測自動調整，跟手又不抖",
            "fast" => "預測較強：最跟手，急停時會稍微衝過頭",
            _ => "自訂：已在進階設定手動調整，點上面任一個可改回自動",
        };

        private void NotifyPreset()
        {
            Notify(nameof(ActivePreset)); Notify(nameof(IsRaw)); Notify(nameof(IsStable));
            Notify(nameof(IsBalanced)); Notify(nameof(IsFast)); Notify(nameof(PresetHint));
        }

        public string TuneTablet { get; private set; } = "—";
        public string TuneRate { get; private set; } = "—";
        public string TuneNoise { get; private set; } = "—";
        public string TuneScale { get; private set; } = "—";
        public string TuneRecommend { get; private set; } = "—";

        private double PxPerMm => Math.Max(S.Display.Width / Math.Max(S.Area.Width, 1), S.Display.Height / Math.Max(S.Area.Height, 1));

        private double PriorNoiseMm => Tablet != null ? Math.Max(0.008, 1 / Tablet.LinesPerMm / Math.Sqrt(12)) : 0.01;

        public AutoTune.Input CurrentTuneInput()
        {
            var p = S.ActiveProfile;
            double period = _measure.PeriodReady ? _measure.PeriodMs : p?.MeasuredPeriodMs > 0 ? p.MeasuredPeriodMs : 7.5;
            double noise = _measure.NoiseReady ? _measure.NoiseMm : p?.MeasuredNoiseMm > 0 ? p.MeasuredNoiseMm : PriorNoiseMm;
            return new AutoTune.Input(period, noise, PxPerMm, Native.HighResTimerSupported);
        }

        private readonly Dictionary<string, (AutoTune.Input In, FilterSettings Out)> _targets = new();

        /// <summary>What a preset gives for the current measurements (cached: each one runs a few small filter simulations).</summary>
        private FilterSettings Target(string preset)
        {
            var x = CurrentTuneInput();
            x = new AutoTune.Input(Math.Round(x.PeriodMs, 2), Math.Round(x.NoiseMm, 4), Math.Round(x.PxPerMm, 1), x.HighResTimer);
            if (!_targets.TryGetValue(preset, out var c) || c.In != x)
                _targets[preset] = c = (x, AutoTune.Preset(preset, x));
            return c.Out;
        }

        private void Follow(string preset, FilterSettings values)
        {
            S.Filter.CopyFrom(values);
            S.Filter.AutoTuned = true;
            S.Filter.Preset = preset;
        }

        public void ApplyPreset(string name)
        {
            Follow(name, Target(name));
            RefreshAll();
            RefreshTuneInfo();
        }

        /// <summary>Re-tune after the area or display changed (the same noise is more or fewer pixels now).</summary>
        private void Retune()
        {
            _retunePending = false;
            if (ActivePreset is not { } preset || S.ActiveProfile == null) return;
            var target = Target(preset);
            if (AutoTune.Differs(target, S.Filter))
            {
                Follow(preset, target);
                RefreshAll();
            }
            RefreshTuneInfo();
        }

        /// <summary>Called regularly (twice a second while the window is open) with the engine's measurements.</summary>
        public void UpdateMeasurement(TabletMeasurement m)
        {
            _measure = m;
            var p = S.ActiveProfile;
            if (Tablet != null && p != null)
            {
                if (m.PeriodReady) p.MeasuredPeriodMs = Math.Round(m.PeriodMs, 3);
                if (m.NoiseReady) p.MeasuredNoiseMm = Math.Round(m.NoiseMm, 5);

                // Once per session, as soon as both are known: tune to the real numbers. Never again mid-session,
                // so the feel does not drift while playing.
                if (!_sessionTuned && ActivePreset is { } preset && m.PeriodReady && p.MeasuredNoiseMm > 0)
                {
                    _sessionTuned = true;
                    var target = Target(preset);
                    if (AutoTune.Differs(target, S.Filter))
                    {
                        Follow(preset, target);
                        RefreshAll();
                        Toast?.Invoke("已依這塊板子的實測自動調整手感");
                    }
                }
            }
            RefreshTuneInfo();
        }

        /// <summary>
        /// The advanced page is on screen. Only then are its texts kept up to date: they need filter simulations,
        /// which would otherwise run in the tray while playing.
        /// </summary>
        public bool TuneInfoVisible
        {
            get => _tuneInfoVisible;
            set
            {
                if (value == _tuneInfoVisible) return;
                _tuneInfoVisible = value;
                RefreshTuneInfo();
            }
        }
        private bool _tuneInfoVisible;

        private void RefreshTuneInfo()
        {
            if (!_tuneInfoVisible) return;
            var t = Tablet;
            var p = S.ActiveProfile;
            SetInfo(nameof(TuneTablet), t != null
                ? $"{t.Name} · {t.WidthMm:0.#} × {t.HeightMm:0.#} mm · {t.LinesPerMm:0} 線/mm · {t.MaxPressure + 1:0} 階壓力"
                : "尚未連線", v => TuneTablet = v, TuneTablet);

            string rate = _measure.PeriodReady ? $"{1000 / _measure.PeriodMs:0.#} Hz（實測）"
                : p?.MeasuredPeriodMs > 0 ? $"{1000 / p.MeasuredPeriodMs:0.#} Hz（上次實測）"
                : t != null ? "測量中…（把筆移到板子上）" : "—";
            SetInfo(nameof(TuneRate), rate, v => TuneRate = v, TuneRate);

            double px = PxPerMm;
            double noise = _measure.NoiseReady ? _measure.NoiseMm : p?.MeasuredNoiseMm ?? 0;
            string noiseText = noise > 0
                ? $"{noise * 1000:0.#} µm ≈ {noise * px:0.00} px{(_measure.NoiseReady ? "（實測）" : "（上次實測）")}"
                : t != null ? "測量中…（筆停在板子上方幾秒）" : "—";
            SetInfo(nameof(TuneNoise), noiseText, v => TuneNoise = v, TuneNoise);
            SetInfo(nameof(TuneScale), $"板子 1 mm = 螢幕 {px:0.#} px", v => TuneScale = v, TuneScale);

            _tuneInfoDirty = false;
            var rec = Target(ActivePreset ?? "balanced");
            SetInfo(nameof(TuneRecommend), rec.Stabilizer || rec.PredictionMs > 0
                ? $"預測 {rec.PredictionMs:0.0} ms · 上限 {rec.PredictionMaxMm:0.0} mm · 平滑 {rec.MinCutoff:0.#} Hz · β {rec.Beta:0.#} · 輸出 {rec.UpsampleHz:0} Hz"
                : "全部關閉（原始）",
                v => TuneRecommend = v, TuneRecommend);
        }

        private void SetInfo(string name, string value, Action<string> set, string current)
        {
            if (value == current) return;
            set(value);
            Notify(name);
        }

        // =====================================================================================
        //  Monitor layouts
        // =====================================================================================
        private static string LayoutSignature(IEnumerable<MonitorInfo> monitors) =>
            string.Join("|", monitors.OrderBy(m => m.Device, StringComparer.OrdinalIgnoreCase)
                                     .Select(m => $"{m.Device}={m.Left},{m.Top},{m.Width}x{m.Height}"));

        /// <summary>
        /// Every monitor arrangement (docked, laptop only, projector…) keeps its own mapping. A new arrangement follows the
        /// mapped monitor if it still exists, otherwise falls back to the primary monitor. Returns a notice, or null.
        /// </summary>
        public string UseMonitorLayout(IList<MonitorInfo> monitors, bool startup = false)
        {
            if (monitors.Count == 0) return null;
            string sig = LayoutSignature(monitors);
            if (sig == _layout) return null;
            _layout = sig;
            var d = S.Display;
            d.Monitor ??= monitors.FirstOrDefault(d.SameRect)?.Device;

            string note = null;
            if (S.DisplayByLayout.TryGetValue(sig, out var saved))
            {
                if (!saved.SameRect(new MonitorInfo { Left = (int)d.Left, Top = (int)d.Top, Width = (int)d.Width, Height = (int)d.Height }))
                    note = "偵測到螢幕配置改變：已套用這個配置上次的對應";
                CopyDisplay(saved);
            }
            else
            {
                var follow = d.Monitor != null ? monitors.FirstOrDefault(m => string.Equals(m.Device, d.Monitor, StringComparison.OrdinalIgnoreCase)) : null;
                if (follow != null)
                {
                    if (!d.SameRect(follow))
                    {
                        SetDisplayRect(follow);
                        note = $"螢幕 {follow.Index} 的位置或解析度改變：已跟著更新對應";
                    }
                }
                else if (d.Monitor != null || !monitors.Any(d.Intersects))
                {
                    var primary = monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
                    SetDisplayRect(primary);
                    note = "原本對應的螢幕不在了：已改對應到主螢幕";
                }
                RememberLayout();
            }

            if (!startup)
            {
                NotifyDisplay();
                KeepAspect();
                Changed(nameof(DispLeft));
            }
            return startup ? null : note;
        }

        private void CopyDisplay(DisplaySettings from)
        {
            var d = S.Display;
            d.Left = from.Left; d.Top = from.Top; d.Width = from.Width; d.Height = from.Height; d.Monitor = from.Monitor;
        }

        private void SetDisplayRect(MonitorInfo m)
        {
            var d = S.Display;
            d.Left = m.Left; d.Top = m.Top; d.Width = m.Width; d.Height = m.Height; d.Monitor = m.Device;
        }

        private void RememberLayout()
        {
            if (_layout == null) return;
            if (S.DisplayByLayout.Count > 24 && !S.DisplayByLayout.ContainsKey(_layout))
                S.DisplayByLayout.Clear();
            S.DisplayByLayout[_layout] = S.Display.Copy();
        }

        private void NotifyDisplay()
        {
            Notify(nameof(DispLeft)); Notify(nameof(DispTop)); Notify(nameof(DispWidth)); Notify(nameof(DispHeight));
        }

        // =====================================================================================
        //  Tablet area
        // =====================================================================================
        private void AreaEdited([CallerMemberName] string name = null)
        {
            if (S.Filter.AutoTuned) _retunePending = true;
            _tuneInfoDirty = true;
            if (!_undoing) S.Area.KeepOnTablet(TabletWidthMm, TabletHeightMm);
            RecordArea();
            // One value can move the others (aspect ratio, tablet edges).
            Notify(nameof(AreaX)); Notify(nameof(AreaY)); Notify(nameof(AreaWidth)); Notify(nameof(AreaHeight)); Notify(nameof(AreaRotation));
            Changed(name);
            AreaChanged?.Invoke();
        }

        // ---- undo ----
        private const int UndoLimit = 50, UndoPauseMs = 700;
        private readonly List<AreaState> _undo = new();
        private AreaState _lastArea;
        private long _lastAreaEdit;
        private bool _undoing;

        private readonly record struct AreaState(double X, double Y, double Width, double Height, double Rotation);
        private AreaState AreaNow => new(S.Area.X, S.Area.Y, S.Area.Width, S.Area.Height, S.Area.Rotation);

        public bool CanUndoArea => _undo.Count > 0;

        /// <summary>Remember the area before this edit. A drag (edits in quick succession) counts as one step.</summary>
        private void RecordArea()
        {
            var now = AreaNow;
            if (now == _lastArea) return;
            long t = Environment.TickCount64;
            if (!_undoing && (_undo.Count == 0 || t - _lastAreaEdit > UndoPauseMs))
            {
                if (_undo.Count == UndoLimit) _undo.RemoveAt(0);
                _undo.Add(_lastArea);
                Notify(nameof(CanUndoArea));
            }
            _lastArea = now;
            _lastAreaEdit = t;
        }

        /// <summary>Another tablet or display: areas from before do not belong to it.</summary>
        private void ForgetAreaHistory()
        {
            _lastArea = AreaNow;
            _undo.Clear();
            Notify(nameof(CanUndoArea));
        }

        public void UndoArea()
        {
            if (_undo.Count == 0) return;
            var a = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            _undoing = true;
            S.Area.Rotation = a.Rotation;
            SetArea(a.X, a.Y, a.Width, a.Height);
            _undoing = false;
            _lastAreaEdit = 0; // the next edit is a step of its own
            Notify(nameof(CanUndoArea));
        }

        public double AreaWidth
        {
            get => R(S.Area.Width);
            set
            {
                if (LockAspect) (S.Area.Width, S.Area.Height) = FitAspect(value);
                else S.Area.Width = Math.Clamp(value, AreaSettings.MinWidth, TabletWidthMm);
                AreaEdited();
            }
        }
        public double AreaHeight
        {
            get => R(S.Area.Height);
            set
            {
                if (LockAspect) (S.Area.Width, S.Area.Height) = FitAspect(value * S.Display.Width / S.Display.Height);
                else S.Area.Height = Math.Clamp(value, AreaSettings.MinHeight, TabletHeightMm);
                AreaEdited();
            }
        }

        /// <summary>The display's aspect ratio at about this width, within the tablet.</summary>
        public (double Width, double Height) FitAspect(double width) =>
            AreaSettings.FitAspect(width, S.Display.Width / S.Display.Height, TabletWidthMm, TabletHeightMm);

        public double AreaX { get => R(S.Area.X); set { S.Area.X = value; AreaEdited(); } }
        public double AreaY { get => R(S.Area.Y); set { S.Area.Y = value; AreaEdited(); } }
        public double AreaRotation { get => R(S.Area.Rotation, 1); set { S.Area.Rotation = ((value % 360) + 360) % 360; AreaEdited(); } }

        /// <summary>Set the whole area at once (used by the drag editor).</summary>
        public void SetArea(double x, double y, double w, double h)
        {
            S.Area.X = x; S.Area.Y = y; S.Area.Width = w; S.Area.Height = h;
            AreaEdited(nameof(AreaX));
        }

        public bool LockAspect
        {
            get => S.LockAspect;
            set { S.LockAspect = value; Changed(); if (value) AreaWidth = S.Area.Width; }
        }
        public bool Clip { get => S.Clip; set { S.Clip = value; Changed(); } }
        public bool IgnoreOutside { get => S.IgnoreOutsideArea; set { S.IgnoreOutsideArea = value; Changed(); } }

        // =====================================================================================
        //  Display
        // =====================================================================================
        private void DisplayEdited([CallerMemberName] string name = null)
        {
            S.Display.Monitor = Native.GetMonitors().FirstOrDefault(S.Display.SameRect)?.Device;
            RememberLayout();
            Changed(name);
            KeepAspect();
        }

        public double DispLeft { get => S.Display.Left; set { S.Display.Left = Math.Round(value); DisplayEdited(); } }
        public double DispTop { get => S.Display.Top; set { S.Display.Top = Math.Round(value); DisplayEdited(); } }
        public double DispWidth { get => S.Display.Width; set { S.Display.Width = Math.Max(16, Math.Round(value)); DisplayEdited(); } }
        public double DispHeight { get => S.Display.Height; set { S.Display.Height = Math.Max(16, Math.Round(value)); DisplayEdited(); } }

        public void SetDisplay(MonitorInfo m)
        {
            SetDisplayRect(m);
            RememberLayout();
            NotifyDisplay();
            Changed(nameof(DispLeft));
            KeepAspect();
        }

        private (AreaSettings Area, AreaState Before, AreaState After)? _displayFit;

        /// <summary>
        /// Match the area to the display's shape. A portrait monitor may need a smaller, moved area: going back to the
        /// previous monitor starts from the original one again, unless the area was edited in between.
        /// </summary>
        private void KeepAspect()
        {
            if (!LockAspect) { AreaEdited(nameof(AreaWidth)); ForgetAreaHistory(); return; }
            var a = S.Area;
            var before = AreaNow;
            if (_displayFit is { } fit && ReferenceEquals(fit.Area, a) && fit.After == before)
            {
                before = fit.Before;
                a.X = before.X; a.Y = before.Y;
            }
            AreaWidth = before.Width;
            _displayFit = (a, before, AreaNow);
            ForgetAreaHistory();
        }

        // =====================================================================================
        //  Filter (any manual change switches auto-tuning off for this tablet)
        // =====================================================================================
        private void FilterEdited([CallerMemberName] string name = null)
        {
            S.Filter.AutoTuned = false;
            Changed(name);
            NotifyPreset();
            _tuneInfoDirty = true;
        }

        public bool Upsample { get => S.Filter.Upsample; set { if (value == S.Filter.Upsample) return; S.Filter.Upsample = value; FilterEdited(); } }
        public double UpsampleHz { get => S.Filter.UpsampleHz; set { var v = Math.Round(Math.Clamp(value, 125, 2000)); if (v == S.Filter.UpsampleHz) return; S.Filter.UpsampleHz = v; FilterEdited(); } }
        public double PredictionMs { get => R(S.Filter.PredictionMs, 1); set { var v = Math.Round(Math.Clamp(value, 0, 15), 1); if (v == S.Filter.PredictionMs) return; S.Filter.PredictionMs = v; FilterEdited(); } }
        public double PredictionMaxMm { get => R(S.Filter.PredictionMaxMm, 1); set { var v = Math.Round(Math.Clamp(value, 0, 10), 1); if (v == S.Filter.PredictionMaxMm) return; S.Filter.PredictionMaxMm = v; FilterEdited(); } }
        public double PredictionResponse { get => R(S.Filter.PredictionResponse, 2); set { var v = Math.Round(Math.Clamp(value, 0.1, 1), 2); if (v == S.Filter.PredictionResponse) return; S.Filter.PredictionResponse = v; FilterEdited(); } }
        public bool DynamicPrediction { get => S.Filter.DynamicPrediction; set { if (value == S.Filter.DynamicPrediction) return; S.Filter.DynamicPrediction = value; FilterEdited(); } }
        public bool Stabilizer { get => S.Filter.Stabilizer; set { if (value == S.Filter.Stabilizer) return; S.Filter.Stabilizer = value; FilterEdited(); } }
        public double MinCutoff { get => R(S.Filter.MinCutoff, 1); set { var v = Math.Round(Math.Clamp(value, 0.5, 60), 1); if (v == S.Filter.MinCutoff) return; S.Filter.MinCutoff = v; FilterEdited(); } }
        public double Beta { get => R(S.Filter.Beta, 1); set { var v = Math.Round(Math.Clamp(value, 0, 50), 1); if (v == S.Filter.Beta) return; S.Filter.Beta = v; FilterEdited(); } }

        // =====================================================================================
        //  Bindings
        // =====================================================================================
        public double TipThreshold { get => R(S.Bindings.TipThresholdPercent, 1); set { S.Bindings.TipThresholdPercent = Math.Round(Math.Clamp(value, 0, 100), 1); Changed(); } }
        public ButtonAction TipAction { get => S.Bindings.Tip.Action; set { S.Bindings.Tip.Action = value; Changed(); } }
        public string TipKey { get => S.Bindings.Tip.Key; set { S.Bindings.Tip.Key = value; Changed(); } }
        public ButtonAction Pen1Action { get => S.Bindings.Pen1.Action; set { S.Bindings.Pen1.Action = value; Changed(); } }
        public string Pen1Key { get => S.Bindings.Pen1.Key; set { S.Bindings.Pen1.Key = value; Changed(); } }
        public ButtonAction Pen2Action { get => S.Bindings.Pen2.Action; set { S.Bindings.Pen2.Action = value; Changed(); } }
        public string Pen2Key { get => S.Bindings.Pen2.Key; set { S.Bindings.Pen2.Key = value; Changed(); } }

        // =====================================================================================
        //  System
        // =====================================================================================
        public bool HighPriority { get => S.HighPriority; set { S.HighPriority = value; App.SetHighPriority(value); Changed(); } }
        public bool MinimizeToTray { get => S.MinimizeToTray; set { S.MinimizeToTray = value; Changed(); } }
        public bool LaunchOsuOnStart { get => S.LaunchOsuOnStart; set { S.LaunchOsuOnStart = value; Changed(); } }
        public bool DiscordPresence { get => S.DiscordPresence; set { S.DiscordPresence = value; Changed(); } }
        public bool DiscordAvailable => Core.DiscordPresence.Available;
        public bool Autostart
        {
            get => Core.Autostart.IsEnabled;
            set
            {
                try { Core.Autostart.Set(value); }
                catch (Exception e) { Toast?.Invoke("無法設定開機啟動：" + e.Message); }
                Notify(nameof(Autostart));
            }
        }

        // =====================================================================================
        //  Computer checks
        // =====================================================================================
        public List<CheckItem> PcChecks { get; private set; } = new();
        private string _pcKey;
        private List<string> _conflicts = new();

        /// <summary>Store the other tablet drivers found running (scanned off the UI thread). Returns true when it changed.</summary>
        public bool SetDriverConflicts(List<string> names)
        {
            if (names.SequenceEqual(_conflicts)) return false;
            var added = names.Except(_conflicts).ToList();
            _conflicts = names;
            if (names.Count > 0) Log.Write("偵測到其他板子驅動：" + string.Join("、", names));
            if (added.Count > 0) Toast?.Invoke($"{string.Join("、", added)} 正在執行，會跟 BetterTablet 搶游標");
            return true;
        }

        private bool _osuBlocksInput;

        /// <summary>osu! runs as administrator and we do not (checked off the UI thread). Returns true when it changed.</summary>
        public bool SetOsuBlocksInput(bool blocks)
        {
            if (blocks == _osuBlocksInput) return false;
            _osuBlocksInput = blocks;
            if (blocks) Log.Write("osu! 以系統管理員身分執行：Windows 會擋掉送給它的游標與按鍵");
            return true;
        }

        public void RefreshPcChecks()
        {
            var list = new List<CheckItem>();
            if (_osuBlocksInput)
                list.Add(new CheckItem
                {
                    Label = "osu! 以系統管理員身分執行",
                    Value = "Windows 會擋掉送給它的游標與點擊：請關掉 osu!，改用一般方式開啟（或也用系統管理員身分執行 BetterTablet）",
                    Level = CheckLevel.Bad,
                });
            if (_conflicts.Count > 0)
                list.Add(new CheckItem
                {
                    Label = string.Join("、", _conflicts) + " 正在執行",
                    Value = "兩個驅動會搶游標、點擊重複：請在它的設定裡停用，或從「服務」停止它",
                    Level = CheckLevel.Bad,
                });
            if (!Native.HighResTimerSupported)
                list.Add(new CheckItem
                {
                    Label = "高精度計時器不可用",
                    Value = "Windows 版本太舊：改用 1 ms 計時器，建議輸出 500 Hz",
                    Level = CheckLevel.Warn,
                });
            var battery = Native.OnBattery();
            if (battery != null)
                list.Add(battery == true
                    ? new CheckItem { Label = "使用電池中", Value = "CPU 會降頻、延遲變高，打歌建議插電", Level = CheckLevel.Warn }
                    : new CheckItem { Label = "已插電", Level = CheckLevel.Ok });
            var mode = Native.PowerMode();
            if (mode != null)
                list.Add(mode.Value.Best
                    ? new CheckItem { Label = "電源模式：最佳效能", Level = CheckLevel.Ok }
                    : new CheckItem { Label = $"電源模式：{mode.Value.Name}", Value = "建議到 設定 › 系統 › 電源 改成「最佳效能」", Level = CheckLevel.Warn });

            string key = string.Join("\n", list.Select(c => c.Icon + c.Label + c.Value));
            if (key == _pcKey) return;
            _pcKey = key;
            PcChecks = list;
            Notify(nameof(PcChecks));
            RebuildIssues();
        }

        /// <summary>Only what breaks the cursor or clicks (red items); suggestions stay in 進階設定.</summary>
        public List<CheckItem> Issues { get; private set; } = new();
        public bool HasIssues => Issues.Count > 0;

        private void RebuildIssues()
        {
            Issues = PcChecks.Where(c => c.Level == CheckLevel.Bad)
                .Concat(OsuChecks.Where(c => c.Level == CheckLevel.Bad)
                                 .Select(c => new CheckItem { Label = "osu!：" + c.Label, Value = c.Value, Level = c.Level }))
                .ToList();
            Notify(nameof(Issues)); Notify(nameof(HasIssues));
        }

        // =====================================================================================
        //  osu! checks
        // =====================================================================================
        public List<CheckItem> OsuChecks { get; private set; } = new();
        public string OsuCheckNote { get; private set; } = "";
        public bool OsuNeedsFix => OsuChecks.Any(c => c.Level == CheckLevel.Bad && c.NeedsFix);
        private string _osuKey;

        /// <summary>The monitor osu!'s window is on (looked up off the UI thread); null while osu! is not running.</summary>
        public string OsuDevice { get; set; }

        public void RefreshOsuChecks(IList<MonitorInfo> monitors)
        {
            List<CheckItem> list = new();
            string note;
            var cfg = OsuConfig.FindConfig(S.OsuPath);
            if (cfg == null)
            {
                note = "找不到 osu! 的設定檔（osu!.<使用者名稱>.cfg）。開過一次 osu! 後就會出現。";
            }
            else
            {
                try
                {
                    list = OsuConfig.Check(cfg, S.Display, monitors, OsuDevice);
                    note = "";
                }
                catch (Exception e)
                {
                    note = "讀取 osu! 設定失敗：" + e.Message;
                }
            }

            string key = note + "\n" + string.Join("\n", list.Select(c => c.Icon + c.Label + c.Value));
            if (key == _osuKey) return;
            _osuKey = key;
            OsuChecks = list;
            OsuCheckNote = note;
            Notify(nameof(OsuChecks)); Notify(nameof(OsuCheckNote)); Notify(nameof(OsuNeedsFix)); Notify(nameof(HasOsuNote));
            RebuildIssues();
        }

        public bool HasOsuNote => !string.IsNullOrEmpty(OsuCheckNote);

        /// <summary>Fix the red items: map the tablet to osu!'s monitor (any time) and patch the cfg (only while osu! is closed).</summary>
        public string FixOsu(IList<MonitorInfo> monitors)
        {
            var done = new List<string>();
            var display = OsuChecks.FirstOrDefault(c => c.OsuMonitor != null && c.Level != CheckLevel.Ok);
            if (display != null)
            {
                SetDisplay(display.OsuMonitor);
                done.Add($"板子改對應到螢幕 {display.OsuMonitor.Index}");
            }

            string result;
            var fixes = OsuChecks.Where(c => c.FixKey != null && c.Level == CheckLevel.Bad)
                                 .ToDictionary(c => c.FixKey, c => c.FixValue);
            if (fixes.Count == 0)
            {
                result = done.Count > 0 ? string.Join("，", done) : "沒有需要修正的項目";
            }
            else if (OsuConfig.IsOsuRunning())
            {
                result = (done.Count > 0 ? string.Join("，", done) + "；" : "") + "osu! 執行中（關閉時會覆寫設定檔）：先關掉 osu! 再按一次";
            }
            else
            {
                try
                {
                    var cfg = OsuConfig.FindConfig(S.OsuPath);
                    OsuConfig.Apply(cfg, fixes);
                    done.Add("已修正 osu! 設定：" + string.Join("、", fixes.Keys));
                    result = string.Join("，", done);
                }
                catch (Exception e)
                {
                    result = "修改 osu! 設定失敗：" + e.Message;
                }
            }
            RefreshOsuChecks(monitors);
            return result;
        }
    }
}
