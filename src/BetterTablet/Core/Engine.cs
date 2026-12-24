using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using HidSharp;

namespace BetterTablet.Core
{
    public enum EngineStatus { Searching, Connected, BlockedByOtd, Error }

    public readonly record struct EngineStats(double ReportHz, double EmitHz, double ProcessUs, double ArrivalJitterMs, long DroppedReports, double SamplePeriodMs);

    /// <summary>What has been measured about the connected tablet (for auto-tuning).</summary>
    public readonly record struct TabletMeasurement(double PeriodMs, bool PeriodReady, double NoiseMm, bool NoiseReady);

    /// <summary>
    /// The whole driver pipeline: HID read thread -> sample clock / stabilizer / prediction -> area mapping -> SendInput,
    /// plus a high-resolution upsampling thread that fills the gaps between the tablet's ~133 Hz reports.
    /// </summary>
    public sealed unsafe class Engine : IDisposable
    {
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        private readonly object _lock = new();
        private readonly LowLatencyCore _core = new();
        private readonly NoiseMeter _noise = new();
        private readonly ManualResetEventSlim _upsampleWake = new(false);
        private readonly AutoResetEvent _devicesChanged = new(false);
        private Thread _readThread, _upsampleThread;
        private volatile bool _running;
        private TabletDevice _device;

        // ---- applied settings (copied under _lock) ----
        private double _areaW = 1, _areaH = 1, _areaX, _areaY, _cos = 1, _sin;
        private double _dispL, _dispT, _dispW = 1, _dispH = 1;
        private bool _clip, _ignoreOutside, _upsample;
        private double _upsampleIntervalMs = 1;
        private double _tipFraction = 0.01;
        private uint _tipPress, _tipRelease;
        private double _mmPerUnitX = 0.01, _mmPerUnitY = 0.01, _maxPressure = 1023;
        private int _unknownStreak, _reinitAttempts;
        private double _unknownStreakStartMs;
        private volatile bool _redetect;

        /// <summary>The connected tablet (null while searching).</summary>
        public TabletInfo Tablet { get; private set; }
        /// <summary>Raised on the read thread when a tablet is connected (or null when it is lost).</summary>
        public event Action<TabletInfo> TabletChanged;
        private Binding _tip, _pen1, _pen2;
        private ScreenAxis _axisX = new(0, 1, 0, 1, false), _axisY = new(0, 1, 0, 1, false);

        // ---- pipeline state ----
        private bool _inRange;
        private int _lastNx = -1, _lastNy = -1;
        private bool _tipDown, _b1Down, _b2Down;
        private double _lastReinitMs = double.NegativeInfinity;
        private readonly Native.INPUT[] _batch = new Native.INPUT[8];
        private int _batchCount;

        // ---- live info for the UI (read without locking; may tear harmlessly) ----
        public volatile EngineStatus Status = EngineStatus.Searching;
        public volatile string StatusText = "正在尋找板子…";
        public volatile bool PenInRange;
        private long _penSeenTicks;

        /// <summary>Milliseconds since the pen was last over the tablet (large if never).</summary>
        public double MsSincePen => PenInRange ? 0 : (Stopwatch.GetTimestamp() - Interlocked.Read(ref _penSeenTicks)) * MsPerTick;
        public volatile bool TipDown;
        public volatile float PressureFraction;
        public double PenMmX, PenMmY, OutMmX, OutMmY;
        private long _reportCount, _emitCount, _procTicks;

        private volatile bool _pause;
        public bool PauseOutput
        {
            get => _pause;
            set { lock (_lock) { _pause = value; if (value) { ReleaseAll(); Flush(); } } }
        }

        private readonly record struct Binding(ButtonAction Action, ushort Vk, ushort Scan, int Slot);

        // What we are holding down right now, kept statically so a crash handler can still release it
        // (otherwise Windows would keep e.g. the left button pressed after a crash).
        private static int s_heldMouse;                    // bit 0 left, 1 right, 2 middle
        private static readonly int[] s_heldKeys = new int[3]; // virtual-key per binding slot (tip, pen1, pen2)

        /// <summary>Release every button and key BetterTablet is holding. Safe to call from any thread, even while crashing.</summary>
        public static void EmergencyRelease()
        {
            try
            {
                var inputs = stackalloc Native.INPUT[6];
                int n = 0;
                int mouse = Interlocked.Exchange(ref s_heldMouse, 0);
                if ((mouse & 1) != 0) inputs[n++] = MouseInput(Native.MOUSEEVENTF_LEFTUP);
                if ((mouse & 2) != 0) inputs[n++] = MouseInput(Native.MOUSEEVENTF_RIGHTUP);
                if ((mouse & 4) != 0) inputs[n++] = MouseInput(Native.MOUSEEVENTF_MIDDLEUP);
                for (int i = 0; i < s_heldKeys.Length; i++)
                {
                    int vk = Interlocked.Exchange(ref s_heldKeys[i], 0);
                    if (vk == 0) continue;
                    var key = new Native.INPUT { type = Native.INPUT_KEYBOARD };
                    key.u.ki.wVk = (ushort)vk;
                    key.u.ki.dwFlags = Native.KEYEVENTF_KEYUP;
                    inputs[n++] = key;
                }
                if (n > 0) Native.SendInput((uint)n, inputs, sizeof(Native.INPUT));
            }
            catch
            {
                // last-chance path: never throw
            }
        }

        private static Native.INPUT MouseInput(uint flags)
        {
            var input = new Native.INPUT { type = Native.INPUT_MOUSE };
            input.u.mi.dwFlags = flags;
            return input;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double NowMs() => Stopwatch.GetTimestamp() * MsPerTick;

        public void Start()
        {
            if (_running) return;
            _running = true;
            try { DeviceList.Local.Changed += OnDevicesChanged; } catch { }
            _readThread = new Thread(ReadLoop) { IsBackground = true, Name = "BetterTablet HID", Priority = ThreadPriority.Highest };
            _upsampleThread = new Thread(UpsampleLoop) { IsBackground = true, Name = "BetterTablet Upsample", Priority = ThreadPriority.Highest };
            _readThread.Start();
            _upsampleThread.Start();
        }

        private void OnDevicesChanged(object sender, DeviceListChangedEventArgs e)
        {
            TabletDevice.ForgetNotTablets();
            _devicesChanged.Set();
        }

        public void Apply(AppSettings s)
        {
            lock (_lock)
            {
                _areaW = Math.Max(1, s.Area.Width); _areaH = Math.Max(1, s.Area.Height);
                _areaX = s.Area.X; _areaY = s.Area.Y;
                double rad = s.Area.Rotation * Math.PI / 180;
                _cos = Math.Cos(rad); _sin = Math.Sin(rad);
                _dispL = s.Display.Left; _dispT = s.Display.Top;
                _dispW = Math.Max(1, s.Display.Width); _dispH = Math.Max(1, s.Display.Height);
                _clip = s.Clip; _ignoreOutside = s.IgnoreOutsideArea;

                var f = s.Filter;
                _upsample = f.Upsample;
                _upsampleIntervalMs = 1000.0 / Math.Clamp(f.UpsampleHz, 125, 2000);
                f.ApplyTo(_core);
                // The filter ignores speed that is just sensor noise: use this tablet's measured noise.
                double storedNoise = s.ActiveProfile?.MeasuredNoiseMm ?? 0;
                if (storedNoise > 0) _core.NoiseMm = (float)storedNoise;

                // Tip with hysteresis: press above the threshold, release only well below it
                // (pressure noise right at the threshold can no longer cause double clicks).
                _tipFraction = Math.Clamp(s.Bindings.TipThresholdPercent, 0, 100) / 100.0;
                RecomputeTipLocked();

                var tip = ToBinding(s.Bindings.Tip, 0);
                var pen1 = ToBinding(s.Bindings.Pen1, 1);
                var pen2 = ToBinding(s.Bindings.Pen2, 2);
                if (tip != _tip || pen1 != _pen1 || pen2 != _pen2)
                {
                    // Only when the bindings themselves change: releasing on every setting change would
                    // break dragging sliders with the pen (the pen IS the mouse).
                    ReleaseAll();
                    Flush();
                    _tip = tip; _pen1 = pen1; _pen2 = pen2;
                }
                RefreshVirtualScreenLocked();
                UpdateWakeLocked();
            }
        }

        private void RecomputeTipLocked()
        {
            _tipPress = (uint)Math.Round(_tipFraction * _maxPressure);
            _tipRelease = (uint)(_tipPress * 0.6);
        }

        /// <summary>Drop the current tablet and run detection again (e.g. after plugging in a different tablet).</summary>
        public void Redetect()
        {
            _redetect = true;
            TabletDevice.ForgetNotTablets();
            _device?.Dispose(); // unblocks the read thread, which then reconnects
            _devicesChanged.Set();
        }

        public void RefreshVirtualScreen()
        {
            lock (_lock) RefreshVirtualScreenLocked();
        }

        private void RefreshVirtualScreenLocked()
        {
            var vs = Native.VirtualScreen();
            _axisX = new ScreenAxis(vs.X, vs.W, _dispL, _dispW, _clip);
            _axisY = new ScreenAxis(vs.Y, vs.H, _dispT, _dispH, _clip);
            _lastNx = _lastNy = -1;
        }

        private static Binding ToBinding(ButtonBinding b, int slot)
        {
            var action = b?.Action ?? ButtonAction.None;
            if (action != ButtonAction.Key)
                return new Binding(action, 0, 0, slot);
            if (Enum.TryParse<System.Windows.Input.Key>(b.Key, true, out var key) && key != System.Windows.Input.Key.None)
            {
                ushort vk = (ushort)System.Windows.Input.KeyInterop.VirtualKeyFromKey(key);
                return new Binding(action, vk, (ushort)Native.MapVirtualKeyW(vk, 0), slot);
            }
            return new Binding(ButtonAction.None, 0, 0, slot);
        }

        public TabletMeasurement GetMeasurement()
        {
            lock (_lock)
                return new TabletMeasurement(_core.SamplePeriodMs, _core.PeriodLearned && Tablet != null, _noise.NoiseMm, _noise.Ready && Tablet != null);
        }

        public EngineStats TakeStats(double seconds)
        {
            long r = Interlocked.Exchange(ref _reportCount, 0);
            long e = Interlocked.Exchange(ref _emitCount, 0);
            long t = Interlocked.Exchange(ref _procTicks, 0);
            double jitter, period; long dropped;
            lock (_lock) { jitter = _core.ArrivalJitterMs; dropped = _core.DroppedReports; period = _core.SamplePeriodMs; }
            return new EngineStats(r / seconds, e / seconds, r > 0 ? t * MsPerTick * 1000 / r : 0, jitter, dropped, period);
        }

        // =====================================================================================
        //  HID read thread
        // =====================================================================================
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void ReadLoop()
        {
            var mm = Native.SetupLatencyCriticalThread();
            int searches = 0;
            try
            {
                while (_running)
                {
                    if (_device == null && !Connect())
                    {
                        // Plugged in -> reconnect immediately. Otherwise retry every second, and after a while only every
                        // 5 s: each try lists every process. While OTD holds the tablet, keep looking for it to close.
                        bool often = Status == EngineStatus.BlockedByOtd || ++searches < 15;
                        if (_devicesChanged.WaitOne(often ? 1000 : 5000)) searches = 0;
                        continue;
                    }
                    searches = 0;

                    try
                    {
                        var kind = _device.Read(out var report);
                        long t0 = Stopwatch.GetTimestamp();
                        if (kind == ReportKind.Pen)
                        {
                            _unknownStreak = 0;
                            _reinitAttempts = 0;
                            HandleReport(report, t0 * MsPerTick);
                            Interlocked.Add(ref _procTicks, Stopwatch.GetTimestamp() - t0);
                            Interlocked.Increment(ref _reportCount);
                        }
                        else if (kind == ReportKind.Unknown)
                        {
                            double now = t0 * MsPerTick;
                            if (_unknownStreak == 0) _unknownStreakStartMs = now;
                            if (++_unknownStreak >= 30)
                            {
                                // A fast stream (>= 50/s, like a moving pen) of reports the parser does not understand:
                                // the tablet most likely fell back to its generic mouse mode (sleep/resume, USB reset),
                                // so re-run its init sequence. Slow streams are status reports (the CTL-480 sends one
                                // 20x/s while the pen is away) and are simply ignored.
                                if (now - _unknownStreakStartMs <= 600) ReinitializeIfNeeded(now);
                                _unknownStreak = 0;
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        if (!_running) break; // shutting down: Dispose() cancelled the pending read
                        bool redetect = _redetect;
                        _redetect = false;
                        if (!redetect) Log.Write("板子讀取中斷：" + e.Message);
                        lock (_lock)
                        {
                            ReleaseAll();
                            Flush();
                            _inRange = false;
                            PenInRange = false;
                            _core.Reset();
                            UpdateWakeLocked();
                        }
                        _device?.Dispose();
                        _device = null;
                        Tablet = null;
                        TabletChanged?.Invoke(null);
                        Status = EngineStatus.Searching;
                        StatusText = redetect ? "重新偵測中…" : "板子已拔除，正在重新尋找…";
                    }
                }
            }
            catch (Exception e)
            {
                Log.Write("讀取執行緒錯誤：" + e);
                Status = EngineStatus.Error;
                StatusText = "驅動發生錯誤，請重新啟動 BetterTablet";
            }
            finally
            {
                Native.RevertLatencyCriticalThread(mm);
            }
        }

        private bool Connect()
        {
            if (IsOtdRunning())
            {
                Status = EngineStatus.BlockedByOtd;
                StatusText = "OpenTabletDriver 正在執行，會跟本程式搶板子";
                return false;
            }
            TabletDevice dev;
            string error;
            try { dev = TabletDevice.Detect(out error); }
            catch (Exception e) { dev = null; error = "偵測失敗：" + e.Message; Log.Write(e.ToString()); }
            if (dev == null)
            {
                Status = EngineStatus.Searching;
                StatusText = error + "，持續尋找中…";
                return false;
            }

            var info = dev.Info;
            lock (_lock)
            {
                _mmPerUnitX = info.WidthMm / info.MaxX;
                _mmPerUnitY = info.HeightMm / info.MaxY;
                _maxPressure = info.MaxPressure;
                RecomputeTipLocked();
                _core.InitialPeriodMs = 7.5;
                _core.ResetAll();
                _core.NoiseMm = 0; // until this tablet's profile (or a fresh measurement) provides it
                _noise.Reset();
            }
            _device = dev;
            _unknownStreak = 0;
            _reinitAttempts = 0;
            Tablet = info;
            Status = EngineStatus.Connected;
            StatusText = "已連線：" + info.Name;
            Log.Write($"已連線 {info.Name}（{info.Parser}），輸入佇列{(dev.SmallQueue ? " 2" : "無法縮小")}");
            TabletChanged?.Invoke(info);
            return true;
        }

        private void ReinitializeIfNeeded(double nowMs)
        {
            // Rate-limited, and only a few tries until pen reports come back: some tablets also send reports
            // the parser does not know while the pen is away, and those must not cause endless re-inits.
            if (nowMs - _lastReinitMs < 2000 || _reinitAttempts >= 3) return;
            _lastReinitMs = nowMs;
            _reinitAttempts++;
            var sample = _device.LastReport;
            bool ok = _device.Initialize();
            Log.Write("板子似乎回到了滑鼠模式，重新初始化：" + (ok ? "成功" : "部分失敗") +
                      (sample != null ? "（無法解析的回報：" + BitConverter.ToString(sample) + "）" : ""));
        }

        public static bool IsOtdRunning()
        {
            var p = Process.GetProcessesByName("OpenTabletDriver.Daemon");
            foreach (var x in p) x.Dispose();
            return p.Length > 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void HandleReport(in PenReport r, double nowMs)
        {
            PressureFraction = r.InRange ? (float)(r.Pressure / _maxPressure) : 0f;
            lock (_lock)
            {
                if (!r.InRange || r.Eraser)
                {
                    _noise.Break();
                    if (_inRange) { ReleaseAll(); Flush(); _core.Reset(); Interlocked.Exchange(ref _penSeenTicks, Stopwatch.GetTimestamp()); }
                    _inRange = false;
                    PenInRange = false;
                    UpdateWakeLocked();
                    return;
                }

                if (!_inRange)
                {
                    _inRange = true;
                    PenInRange = true;
                    UpdateWakeLocked();
                }

                double mx = r.X * _mmPerUnitX;
                double my = r.Y * _mmPerUnitY;
                PenMmX = mx; PenMmY = my;

                var raw = new Vector2((float)mx, (float)my);
                _noise.Add(raw);
                if (_core.NoiseMm <= 0f && _noise.Ready) _core.NoiseMm = (float)_noise.NoiseMm; // first measurement of a new tablet
                _core.Push(raw, nowMs);

                if (_ignoreOutside && !InsideArea(mx, my))
                {
                    ReleaseAll();
                    Flush();
                    return;
                }

                // One SendInput per report: the move and any button changes are delivered atomically, in order.
                QueueMove(_core.Output(nowMs));
                bool tip = r.Pressure > (_tipDown ? _tipRelease : _tipPress);
                SetButton(ref _tipDown, tip, _tip);
                SetButton(ref _b1Down, r.Button1, _pen1);
                SetButton(ref _b2Down, r.Button2, _pen2);
                TipDown = _tipDown;
                Flush();
            }
        }

        // =====================================================================================
        //  Upsampling thread
        // =====================================================================================
        private void UpdateWakeLocked()
        {
            if (_inRange && _upsample) _upsampleWake.Set();
            else _upsampleWake.Reset();
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void UpsampleLoop()
        {
            var mm = Native.SetupLatencyCriticalThread();
            var timer = Native.CreateWaitableTimerExW(IntPtr.Zero, null, Native.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, Native.TIMER_ALL_ACCESS);
            bool coarse = timer == IntPtr.Zero;
            if (coarse)
            {
                // Pre-1803 Windows: fall back to a normal timer + 1 ms system timer resolution.
                timer = Native.CreateWaitableTimerExW(IntPtr.Zero, null, 0, Native.TIMER_ALL_ACCESS);
                Native.timeBeginPeriod(1);
                Log.Write("高精度計時器不可用，改用 1ms 系統計時器");
            }
            try
            {
                while (_running)
                {
                    // Pen away or upsampling off: sleep instead of waking 1000x/s (saves battery, frees the CPU).
                    if (!_upsampleWake.IsSet)
                    {
                        _upsampleWake.Wait(5000); // set when the pen arrives and on exit
                        continue;
                    }

                    // Tick on the tablet's own sample phase: report, +1 ms, +2 ms, ... (not an unrelated free-running grid).
                    double interval, anchor;
                    lock (_lock) { interval = _upsampleIntervalMs; anchor = _core.SampleTimeMs; }
                    double now = NowMs();
                    double due = anchor + (Math.Floor((now - anchor) / interval) + 1) * interval;
                    WaitUntil(timer, due);

                    lock (_lock)
                    {
                        if (!_upsample || !_inRange || !_core.HasState) continue;
                        double t = NowMs();
                        if (t - _core.SampleTimeMs > _core.SamplePeriodMs * 1.5) continue; // report overdue: hold, don't guess
                        if (_ignoreOutside && !InsideArea(PenMmX, PenMmY)) continue;
                        QueueMove(_core.Output(t));
                        Flush();
                    }
                }
            }
            catch (Exception e)
            {
                Log.Write("升頻執行緒錯誤：" + e);
            }
            finally
            {
                if (timer != IntPtr.Zero) Native.CloseHandle(timer);
                if (coarse) Native.timeEndPeriod(1);
                Native.RevertLatencyCriticalThread(mm);
            }
        }

        private static void WaitUntil(IntPtr timer, double dueMs)
        {
            long wait100ns = (long)((dueMs - NowMs()) * 10_000);
            if (wait100ns <= 0) return;
            long due = -wait100ns;
            if (timer != IntPtr.Zero && Native.SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                Native.WaitForSingleObject(timer, 0xFFFFFFFF);
            else
                Thread.Sleep(1);
        }

        // =====================================================================================
        //  Mapping and output (caller holds _lock)
        // =====================================================================================
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private (double u, double v) ToArea(double mx, double my)
        {
            double dx = mx - _areaX, dy = my - _areaY;
            double rx = dx * _cos + dy * _sin;   // rotate by -rotation into the area's own frame
            double ry = -dx * _sin + dy * _cos;
            return (rx / _areaW + 0.5, ry / _areaH + 0.5);
        }

        private bool InsideArea(double mx, double my)
        {
            var (u, v) = ToArea(mx, my);
            return u >= 0 && u <= 1 && v >= 0 && v <= 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void QueueMove(Vector2 mmPos)
        {
            OutMmX = mmPos.X; OutMmY = mmPos.Y;
            var (u, v) = ToArea(mmPos.X, mmPos.Y);
            if (_clip)
            {
                u = Math.Clamp(u, 0, 1);
                v = Math.Clamp(v, 0, 1);
            }

            double px = _dispL + u * _dispW, py = _dispT + v * _dispH;
            int nx = _axisX.ToAbsolute(px), ny = _axisY.ToAbsolute(py);
            if ((nx == _lastNx && ny == _lastNy) || _pause)
                return;
            _lastNx = nx; _lastNy = ny;

            if (_batchCount >= _batch.Length) Flush();
            ref var input = ref _batch[_batchCount++];
            input = default;
            input.type = Native.INPUT_MOUSE;
            input.u.mi.dx = nx;
            input.u.mi.dy = ny;
            input.u.mi.dwFlags = Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK;
            Interlocked.Increment(ref _emitCount);
        }

        private void SetButton(ref bool state, bool pressed, in Binding b)
        {
            if (state == pressed) return;
            if (pressed && _pause) return; // paused: never start a press
            state = pressed;
            QueueButton(b, pressed);
        }

        private void ReleaseAll()
        {
            if (_tipDown) QueueButton(_tip, false);
            if (_b1Down) QueueButton(_pen1, false);
            if (_b2Down) QueueButton(_pen2, false);
            _tipDown = _b1Down = _b2Down = false;
            TipDown = false;
        }

        private void QueueButton(in Binding b, bool down)
        {
            if (_batchCount >= _batch.Length) Flush();
            ref var input = ref _batch[_batchCount];
            input = default;
            switch (b.Action)
            {
                case ButtonAction.LeftClick:
                    input.type = Native.INPUT_MOUSE;
                    input.u.mi.dwFlags = down ? Native.MOUSEEVENTF_LEFTDOWN : Native.MOUSEEVENTF_LEFTUP;
                    TrackMouse(1, down);
                    break;
                case ButtonAction.RightClick:
                    input.type = Native.INPUT_MOUSE;
                    input.u.mi.dwFlags = down ? Native.MOUSEEVENTF_RIGHTDOWN : Native.MOUSEEVENTF_RIGHTUP;
                    TrackMouse(2, down);
                    break;
                case ButtonAction.MiddleClick:
                    input.type = Native.INPUT_MOUSE;
                    input.u.mi.dwFlags = down ? Native.MOUSEEVENTF_MIDDLEDOWN : Native.MOUSEEVENTF_MIDDLEUP;
                    TrackMouse(4, down);
                    break;
                case ButtonAction.Key:
                    input.type = Native.INPUT_KEYBOARD;
                    input.u.ki.wVk = b.Vk;
                    input.u.ki.wScan = b.Scan;
                    input.u.ki.dwFlags = down ? 0 : Native.KEYEVENTF_KEYUP;
                    Volatile.Write(ref s_heldKeys[b.Slot], down ? b.Vk : 0);
                    break;
                default:
                    return;
            }
            _batchCount++;
        }

        private static void TrackMouse(int bit, bool down)
        {
            int seen, next;
            do
            {
                seen = Volatile.Read(ref s_heldMouse);
                next = down ? seen | bit : seen & ~bit;
            } while (Interlocked.CompareExchange(ref s_heldMouse, next, seen) != seen);
        }

        private void Flush()
        {
            if (_batchCount == 0) return;
            fixed (Native.INPUT* p = _batch)
                Native.SendInput((uint)_batchCount, p, sizeof(Native.INPUT));
            _batchCount = 0;
        }

        public void Dispose()
        {
            _running = false;
            try { DeviceList.Local.Changed -= OnDevicesChanged; } catch { }
            lock (_lock) { ReleaseAll(); Flush(); }
            _upsampleWake.Set();
            _devicesChanged.Set();
            _device?.Dispose(); // cancels the pending ReadFile on the read thread
            _readThread?.Join(500);
            _upsampleThread?.Join(500);
        }
    }
}
