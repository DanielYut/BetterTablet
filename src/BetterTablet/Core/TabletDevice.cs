using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HidSharp;
using Microsoft.Win32.SafeHandles;
using OpenTabletDriver.Plugin.Tablet;

namespace BetterTablet.Core
{
    public enum ReportKind
    {
        /// <summary>Aux/touch/other report: ignore.</summary>
        Other,
        /// <summary>Pen report (in range, or leaving range).</summary>
        Pen,
        /// <summary>A report the parser does not understand. A long streak means the tablet left its driver mode (e.g. after sleep).</summary>
        Unknown,
    }

    /// <summary>A pen report in raw tablet units.</summary>
    public struct PenReport
    {
        public bool InRange;
        public float X, Y;
        public uint Pressure;
        public bool Button1, Button2, Eraser;
    }

    /// <summary>What the UI and the mapping need to know about the connected tablet.</summary>
    public sealed record TabletInfo(string Name, double WidthMm, double HeightMm, double MaxX, double MaxY, double MaxPressure, string Parser)
    {
        /// <summary>Reported resolution (lines per millimetre).</summary>
        public double LinesPerMm => MaxX / Math.Max(WidthMm, 1);

        public static TabletInfo FromConfig(TabletConfiguration c, DeviceIdentifier id)
        {
            var d = c.Specifications.Digitizer;
            return new TabletInfo(c.Name, d.Width, d.Height, Math.Max(1, d.MaxX), Math.Max(1, d.MaxY),
                                  Math.Max(1, c.Specifications.Pen?.MaxPressure ?? 1), id.ReportParser);
        }
    }

    /// <summary>
    /// Any tablet from the OpenTabletDriver database, read through our own low-latency HID path.
    /// </summary>
    public sealed unsafe class TabletDevice : IDisposable
    {
        private readonly SafeFileHandle _handle;
        private readonly byte[] _buffer;
        private readonly IReportParser<IDeviceReport> _parser;
        private readonly TabletMatch _match;

        public TabletInfo Info { get; }
        public bool SmallQueue { get; }
        /// <summary>The most recent raw report (for diagnostics; overwritten by the next read).</summary>
        public byte[] LastReport { get; private set; }

        private TabletDevice(SafeFileHandle handle, TabletMatch match, IReportParser<IDeviceReport> parser, bool smallQueue)
        {
            _handle = handle;
            _match = match;
            _parser = parser;
            _buffer = GC.AllocateArray<byte>(Math.Max(1, match.Device.InputLength), pinned: true);
            Info = TabletInfo.FromConfig(match.Config, match.Identifier);
            SmallQueue = smallQueue;
        }

        /// <summary>Enumerate HID devices, match them against the tablet database and open the first tablet found.</summary>
        public static TabletDevice Detect(out string error)
        {
            error = null;
            List<HidCandidate> devices;
            try
            {
                devices = DeviceList.Local.GetHidDevices().Select(d =>
                {
                    try
                    {
                        return new HidCandidate(d.DevicePath, d.VendorID, d.ProductID,
                            d.GetMaxInputReportLength(), d.GetMaxOutputReportLength(), d.GetMaxFeatureReportLength());
                    }
                    catch { return null; }
                }).Where(d => d != null).ToList();
            }
            catch (Exception e)
            {
                error = "列舉裝置失敗：" + e.Message;
                return null;
            }

            // Only devices with a USB id from the tablet database are worth opening for string descriptors.
            var cache = TabletCache.Get();
            devices = devices.Where(d => cache.Knows(d.VendorId, d.ProductId)).ToList();

            var handles = new Dictionary<string, SafeFileHandle>();
            try
            {
                if (devices.Count == 0)
                {
                    error = "找不到支援的繪圖板";
                    return null;
                }

                string GetString(HidCandidate d, byte index)
                {
                    if (!handles.TryGetValue(d.Path, out var h))
                        handles[d.Path] = h = Hid.Open(d.Path, out _);
                    return h == null ? null : Hid.GetIndexedString(h, index);
                }

                // A tablet this PC has used before: no database needed.
                bool known = false;
                foreach (var match in TabletDetector.Match(cache.Configurations, devices, GetString))
                {
                    known = true;
                    var dev = TryOpen(match, out error);
                    if (dev != null) return dev;
                }
                if (known) return null; // it cannot be opened right now; the database would match it the same way

                // Something new: look it up in the database, once per device and run.
                List<HidCandidate> fresh;
                lock (NotTablets) fresh = devices.Where(d => !NotTablets.Contains(d.Path)).ToList();
                if (fresh.Count > 0)
                {
                    var configs = TabletDetector.Configurations;
                    var matches = TabletDetector.Match(configs, fresh, GetString).ToList();
                    Log.Write($"查詢板子資料庫（{configs.Count} 款，載入 {TabletDetector.LoadMs:0} ms）：" +
                              (matches.Count > 0 ? string.Join("、", matches.Select(m => m.Config.Name).Distinct()) : "沒有符合的板子"));
                    lock (NotTablets)
                        foreach (var d in fresh)
                            if (!matches.Any(m => m.Device == d)) NotTablets.Add(d.Path);
                    foreach (var match in matches) cache.Remember(match);
                    foreach (var match in matches)
                    {
                        var dev = TryOpen(match, out error);
                        if (dev != null) return dev;
                    }
                }
            }
            finally
            {
                foreach (var h in handles.Values) h?.Dispose();
                cache.SaveIfChanged();
                TabletDetector.ReleaseDatabase();
            }

            error ??= "找到繪圖板，但不在支援清單裡";
            return null;
        }

        /// <summary>Devices the database did not recognise in this run, so it is not loaded again for them every second.</summary>
        private static readonly HashSet<string> NotTablets = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Look at every device again (after a plug/unplug, or when re-detecting by hand).</summary>
        public static void ForgetNotTablets()
        {
            lock (NotTablets) NotTablets.Clear();
        }

        private static TabletDevice TryOpen(TabletMatch match, out string error)
        {
            error = null;
            IReportParser<IDeviceReport> parser;
            try { parser = TabletDetector.CreateParser(match.Identifier.ReportParser); }
            catch (Exception e)
            {
                error = $"{match.Config.Name}：找不到解析器 {match.Identifier.ReportParser}（{e.Message}）";
                return null;
            }

            var handle = Hid.Open(match.Device.Path, out int err);
            if (handle == null)
            {
                error = $"{match.Config.Name}：無法開啟（錯誤碼 {err}）";
                return null;
            }

            bool small = Hid.HidD_SetNumInputBuffers(handle, Hid.SmallInputQueue);
            var dev = new TabletDevice(handle, match, parser, small);
            dev.Initialize();
            return dev;
        }

        /// <summary>Same order as OpenTabletDriver: init strings, feature reports (optional delay), output reports.</summary>
        public bool Initialize()
        {
            var id = _match.Identifier;
            foreach (byte index in id.InitializationStrings ?? new List<byte>())
                Hid.GetIndexedString(_handle, index);

            int delay = 0;
            if (_match.Config.Attributes?.TryGetValue("FeatureInitDelayMs", out var d) == true)
                int.TryParse(d, out delay);

            bool ok = true;
            foreach (var report in id.FeatureInitReport ?? new List<byte[]>())
            {
                if (report == null || report.Length == 0) continue;
                if (delay > 0) Thread.Sleep(delay);
                if (!Hid.SetFeature(_handle, report, _match.Device.FeatureLength))
                {
                    ok = false;
                    Log.Write($"{Info.Name}：初始化 feature report 失敗 {BitConverter.ToString(report)}");
                }
            }
            foreach (var report in id.OutputInitReport ?? new List<byte[]>())
            {
                if (report == null || report.Length == 0) continue;
                if (!Hid.WriteOutput(_handle, report, _match.Device.OutputLength))
                {
                    ok = false;
                    Log.Write($"{Info.Name}：初始化 output report 失敗 {BitConverter.ToString(report)}");
                }
            }
            Hid.HidD_FlushQueue(_handle);
            return ok;
        }

        /// <summary>Blocks until the next report arrives.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public ReportKind Read(out PenReport report)
        {
            int n;
            fixed (byte* p = _buffer)
            {
                if (!Hid.ReadFile(_handle, p, _buffer.Length, out n, IntPtr.Zero))
                    throw new IOException("HID 讀取失敗（錯誤碼 " + Marshal.GetLastWin32Error() + "）");
            }
            // The parsed report is fully consumed (Classify) before the next read, so the pinned read buffer can be
            // handed to the parser directly: no per-report copy.
            var data = n == _buffer.Length ? _buffer : _buffer.AsSpan(0, n).ToArray();
            LastReport = data;
            return Classify(SafeParse(_parser, data), out report);
        }

        /// <summary>Parsers index into the report directly; a short or unexpected report must not end the read loop.</summary>
        public static IDeviceReport SafeParse(IReportParser<IDeviceReport> parser, byte[] data)
        {
            try { return parser.Parse(data); }
            catch { return null; }
        }

        /// <summary>Turn any OpenTabletDriver report type into our pen report.</summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static ReportKind Classify(IDeviceReport parsed, out PenReport report)
        {
            report = default;
            switch (parsed)
            {
                case ITabletReport t:
                    report.InRange = true;
                    report.X = t.Position.X;
                    report.Y = t.Position.Y;
                    report.Pressure = t.Pressure;
                    var buttons = t.PenButtons;
                    report.Button1 = buttons is { Length: > 0 } && buttons[0];
                    report.Button2 = buttons is { Length: > 1 } && buttons[1];
                    report.Eraser = parsed is IEraserReport { Eraser: true };
                    return ReportKind.Pen;
                case OutOfRangeReport:
                    report.InRange = false;
                    return ReportKind.Pen;
                case null:
                    return ReportKind.Unknown;
                default:
                    // A plain DeviceReport is what parsers return for bytes they do not recognise.
                    return parsed.GetType() == typeof(DeviceReport) ? ReportKind.Unknown : ReportKind.Other;
            }
        }

        public void Dispose()
        {
            if (_handle == null || _handle.IsClosed) return;
            Hid.CancelIoEx(_handle, IntPtr.Zero); // unblock a ReadFile pending on the read thread
            _handle.Dispose();
        }
    }
}
