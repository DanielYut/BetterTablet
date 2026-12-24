using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BetterTablet.Core
{
    internal static unsafe class Native
    {
        // ---------------- SendInput ----------------
        public const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
        public const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
            MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020,
            MOUSEEVENTF_MIDDLEUP = 0x0040, MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
        public const uint KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_SCANCODE = 0x0008, KEYEVENTF_EXTENDEDKEY = 0x0001;

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT { public uint type; public InputUnion u; }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT* pInputs, int cbSize);

        [DllImport("user32.dll")]
        public static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

        /// <summary>
        /// A key's scan code and the matching KEYEVENTF_EXTENDEDKEY flag. Arrows, Insert/Delete, right Ctrl/Alt… share
        /// their scan codes with the numpad and left-hand keys: only the flag tells a game which one it is.
        /// </summary>
        public static (ushort Scan, uint Flag) KeyCode(ushort vk)
        {
            uint code = MapVirtualKeyW(vk, 4 /* MAPVK_VK_TO_VSC_EX */);
            // Page Up … Down arrow, Insert, Delete: Windows answers with the numpad's key, without the E0 prefix.
            bool navigation = vk is >= 0x21 and <= 0x28 or 0x2D or 0x2E;
            return ((ushort)(code & 0xFF), navigation || (code & 0xFF00) == 0xE000 ? KEYEVENTF_EXTENDEDKEY : 0);
        }

        // ---------------- Elevation ----------------
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int needed);

        /// <summary>Does the process run as administrator? Null if that cannot be told (e.g. it has just exited).</summary>
        public static bool? IsElevated(int pid)
        {
            const int AccessDenied = 5;
            var process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (process == IntPtr.Zero) return null;
            try
            {
                // Windows does not let a normal process look at an administrator's token: that is an answer too.
                if (!OpenProcessToken(process, 0x8 /* TOKEN_QUERY */, out var token))
                    return Marshal.GetLastWin32Error() == AccessDenied ? true : null;
                try { return GetTokenInformation(token, 20 /* TokenElevation */, out int elevated, sizeof(int), out _) ? elevated != 0 : null; }
                finally { CloseHandle(token); }
            }
            finally
            {
                CloseHandle(process);
            }
        }

        // ---------------- Metrics ----------------
        public const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int index);

        // ---------------- Timing ----------------
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);

        public const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
        public const uint TIMER_ALL_ACCESS = 0x1F0003;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateWaitableTimerExW(IntPtr attrs, string name, uint flags, uint access);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetWaitableTimer(IntPtr hTimer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr handle, uint ms);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint taskIndex);

        [DllImport("avrt.dll")]
        public static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

        [DllImport("avrt.dll")]
        private static extern bool AvSetMmThreadPriority(IntPtr handle, int priority);
        private const int AVRT_PRIORITY_HIGH = 1;

        // ---------------- Power throttling (EcoQoS) ----------------
        // On hybrid CPUs (P-cores + E-cores) Windows 11 throttles background processes onto E-cores at low clocks.
        // A tablet driver is always "background" while the game is focused, so opt out explicitly.
        [StructLayout(LayoutKind.Sequential)]
        private struct POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }

        private const int ProcessPowerThrottling = 4, ThreadPowerThrottling = 3;
        private const uint THROTTLE_EXECUTION_SPEED = 0x1, THROTTLE_IGNORE_TIMER_RESOLUTION = 0x4;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref POWER_THROTTLING_STATE info, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetThreadInformation(IntPtr thread, int infoClass, ref POWER_THROTTLING_STATE info, int size);

        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet")]
        private static extern bool EmptyWorkingSet(IntPtr process);

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_MEMORY_COUNTERS_EX2
        {
            public uint cb, PageFaultCount;
            public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                         QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage,
                         PrivateUsage, PrivateWorkingSetSize;
            public ulong SharedCommitUsage;
        }

        [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
        private static extern bool GetProcessMemoryInfo(IntPtr process, ref PROCESS_MEMORY_COUNTERS_EX2 counters, uint size);

        /// <summary>
        /// Give pages back to Windows that only startup touched (database, JSON, JIT). Whatever the driver still uses
        /// comes back on first touch, so this is done once after startup, while the pen is away.
        /// </summary>
        public static void TrimWorkingSet() => EmptyWorkingSet(GetCurrentProcess());

        /// <summary>Private working set (what Task Manager shows as memory) and commit charge, in bytes; 0 where unknown.</summary>
        public static (long PrivateWorkingSet, long Commit) MemoryCounters()
        {
            var c = new PROCESS_MEMORY_COUNTERS_EX2 { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX2>() };
            return GetProcessMemoryInfo(GetCurrentProcess(), ref c, c.cb) ? ((long)c.PrivateWorkingSetSize, (long)c.PrivateUsage) : (0, 0);
        }

        /// <summary>Always run at full speed (HighQoS) and keep timer precision even when our window is hidden.</summary>
        public static bool DisableProcessThrottling()
        {
            var s = new POWER_THROTTLING_STATE { Version = 1, ControlMask = THROTTLE_EXECUTION_SPEED | THROTTLE_IGNORE_TIMER_RESOLUTION };
            if (SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref s, Marshal.SizeOf<POWER_THROTTLING_STATE>()))
                return true;
            s.ControlMask = THROTTLE_EXECUTION_SPEED; // older Windows 10: timer-resolution flag unknown
            return SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref s, Marshal.SizeOf<POWER_THROTTLING_STATE>());
        }

        /// <summary>
        /// Prepare the calling thread for input processing: MMCSS "Games" class at high priority (so the
        /// scheduler wakes it ahead of normal work) and no power throttling. Returns the MMCSS handle.
        /// </summary>
        public static IntPtr SetupLatencyCriticalThread()
        {
            var t = new POWER_THROTTLING_STATE { Version = 1, ControlMask = THROTTLE_EXECUTION_SPEED };
            SetThreadInformation(GetCurrentThread(), ThreadPowerThrottling, ref t, Marshal.SizeOf<POWER_THROTTLING_STATE>());
            PreferPerformanceCores();
            uint task = 0;
            var mm = AvSetMmThreadCharacteristicsW("Games", ref task);
            if (mm != IntPtr.Zero)
                AvSetMmThreadPriority(mm, AVRT_PRIORITY_HIGH);
            return mm;
        }

        public static void RevertLatencyCriticalThread(IntPtr mm)
        {
            if (mm != IntPtr.Zero) AvRevertMmThreadCharacteristics(mm);
        }

        // ---------------- CPU topology (hybrid P/E cores) ----------------
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemCpuSetInformation(byte* information, uint bufferLength, out uint returnedLength, IntPtr process, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetThreadSelectedCpuSets(IntPtr thread, uint* cpuSetIds, uint cpuSetIdCount);

        private static readonly Lazy<CpuTopology> CpuLazy = new(ReadCpuTopology);
        public static CpuTopology Cpu => CpuLazy.Value;

        private static CpuTopology ReadCpuTopology()
        {
            string name = null;
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                name = (key?.GetValue("ProcessorNameString") as string)?.Trim();
            }
            catch { }

            try
            {
                GetSystemCpuSetInformation(null, 0, out uint length, IntPtr.Zero, 0);
                if (length > 0)
                {
                    var buffer = new byte[length];
                    fixed (byte* p = buffer)
                    {
                        if (GetSystemCpuSetInformation(p, length, out length, IntPtr.Zero, 0))
                        {
                            // SYSTEM_CPU_SET_INFORMATION: Size, Type, then Id @8, Group @12, CoreIndex @15, EfficiencyClass @18.
                            var sets = new List<(uint Id, int Core, byte Efficiency)>();
                            for (uint offset = 0; offset + 24 <= length;)
                            {
                                uint size = *(uint*)(p + offset);
                                if (size == 0) break;
                                if (*(int*)(p + offset + 4) == 0)
                                    sets.Add((*(uint*)(p + offset + 8), (*(ushort*)(p + offset + 12) << 8) | p[offset + 15], p[offset + 18]));
                                offset += size;
                            }
                            if (sets.Count > 0)
                            {
                                byte best = 0, worst = 255;
                                foreach (var s in sets) { if (s.Efficiency > best) best = s.Efficiency; if (s.Efficiency < worst) worst = s.Efficiency; }
                                var pCores = new HashSet<int>();
                                var eCores = new HashSet<int>();
                                var pIds = new List<uint>();
                                foreach (var s in sets)
                                {
                                    if (s.Efficiency == best) { pCores.Add(s.Core); pIds.Add(s.Id); }
                                    else eCores.Add(s.Core);
                                }
                                bool hybrid = best != worst;
                                return new CpuTopology(name, pCores.Count, eCores.Count, hybrid ? pIds.ToArray() : Array.Empty<uint>());
                            }
                        }
                    }
                }
            }
            catch { }
            return new CpuTopology(name, Environment.ProcessorCount, 0, Array.Empty<uint>());
        }

        /// <summary>
        /// On hybrid CPUs, ask the scheduler to run the calling thread on performance cores (a soft preference via
        /// CPU sets, not a hard affinity). E-cores clock lower and sit in deeper sleep states, which adds wake-up latency.
        /// </summary>
        public static bool PreferPerformanceCores()
        {
            var ids = Cpu.PerformanceSetIds;
            if (ids.Length == 0) return false;
            fixed (uint* p = ids)
                return SetThreadSelectedCpuSets(GetCurrentThread(), p, (uint)ids.Length);
        }

        // ---------------- Timer support ----------------
        private static readonly Lazy<bool> HighResTimerLazy = new(() =>
        {
            var h = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (h == IntPtr.Zero) return false;
            CloseHandle(h);
            return true;
        });

        /// <summary>Windows 10 1803+: waitable timers with sub-millisecond precision, no global timer-resolution change.</summary>
        public static bool HighResTimerSupported => HighResTimerLazy.Value;

        // ---------------- Power ----------------
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public uint BatteryLifeTime, BatteryFullLifeTime; }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        /// <summary>true = running on battery, false = plugged in, null = no battery / unknown.</summary>
        public static bool? OnBattery()
        {
            if (!GetSystemPowerStatus(out var s) || (s.BatteryFlag & 128) != 0) return null;
            return s.ACLineStatus switch { 0 => true, 1 => false, _ => null };
        }

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetEffectiveOverlayScheme(out Guid overlay);

        private static readonly Guid BestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");
        private static readonly Guid BestEfficiency = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
        private static readonly Guid BetterBattery = new("3af9b8d9-7c97-431d-ad78-34a8bfea439f");

        /// <summary>Windows "power mode" slider (Settings › System › Power). Null if unavailable.</summary>
        public static (string Name, bool Best)? PowerMode()
        {
            try
            {
                if (PowerGetEffectiveOverlayScheme(out var g) != 0) return null;
                if (g == BestPerformance) return ("最佳效能", true);
                if (g == Guid.Empty) return ("平衡", false);
                if (g == BestEfficiency) return ("最佳電源效率", false);
                if (g == BetterBattery) return ("較佳電池", false);
                return ("自訂", false);
            }
            catch
            {
                return null; // older Windows without power modes
            }
        }

        // ---------------- Display modes ----------------
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODEW
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public uint dmFields;
            public int dmPositionX, dmPositionY;
            public uint dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public ushort dmLogPixels;
            public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettingsW(string deviceName, int modeNum, ref DEVMODEW mode);

        private static int RefreshRate(string device)
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            return EnumDisplaySettingsW(device, -1 /* ENUM_CURRENT_SETTINGS */, ref dm) ? (int)dm.dmDisplayFrequency : 0;
        }

        // ---------------- Monitors ----------------
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFOEX
        {
            public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
        }

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEX info);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        /// <summary>Device name of the monitor a window is on (for a minimized one: where it was before). Null if none.</summary>
        public static string MonitorOfWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return null;
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            var monitor = MonitorFromWindow(hwnd, 0 /* MONITOR_DEFAULTTONULL */);
            return monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref mi) ? mi.szDevice : null;
        }

        public static List<MonitorInfo> GetMonitors()
        {
            var list = new List<MonitorInfo>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr dc, ref RECT r, IntPtr d) =>
            {
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfoW(h, ref mi))
                {
                    list.Add(new MonitorInfo
                    {
                        Device = mi.szDevice,
                        Left = mi.rcMonitor.Left,
                        Top = mi.rcMonitor.Top,
                        Width = mi.rcMonitor.Right - mi.rcMonitor.Left,
                        Height = mi.rcMonitor.Bottom - mi.rcMonitor.Top,
                        Primary = (mi.dwFlags & 1) != 0,
                        RefreshHz = RefreshRate(mi.szDevice),
                    });
                }
                return true;
            }, IntPtr.Zero);
            list.Sort((a, b) => a.Left != b.Left ? a.Left.CompareTo(b.Left) : a.Top.CompareTo(b.Top));
            for (int i = 0; i < list.Count; i++) list[i].Index = i + 1;
            return list;
        }

        public static (int X, int Y, int W, int H) VirtualScreen() =>
            (GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN),
             GetSystemMetrics(SM_CXVIRTUALSCREEN), GetSystemMetrics(SM_CYVIRTUALSCREEN));
    }

    public sealed record CpuTopology(string Name, int PerformanceCores, int EfficiencyCores, uint[] PerformanceSetIds)
    {
        public bool Hybrid => PerformanceSetIds.Length > 0;
    }

    public sealed class MonitorInfo
    {
        public int Index { get; set; }
        public string Device { get; set; }
        public int Left { get; set; }
        public int Top { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool Primary { get; set; }
        public int RefreshHz { get; set; }
        public override string ToString() => $"螢幕 {Index}{(Primary ? "（主）" : "")}  {Width}×{Height}";
    }
}
