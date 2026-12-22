using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace BetterTablet.Core
{
    /// <summary>
    /// Other tablet drivers read the same tablet and move the cursor too: with two drivers the cursor jumps between
    /// two positions and clicks double. OpenTabletDriver blocks BetterTablet (it can be closed with one click);
    /// vendor drivers are services, so we only warn about them.
    /// </summary>
    public static class DriverConflicts
    {
        private static readonly (string Process, string Name)[] Known =
        {
            ("WTabletServicePro", "Wacom 官方驅動"),
            ("WTabletServiceCon", "Wacom 官方驅動"),
            ("Wacom_TabletUser", "Wacom 官方驅動"),
            ("Wacom_Tablet", "Wacom 官方驅動"),
            ("PentabletService", "XP-Pen 官方驅動"),
            ("PenTablet", "XP-Pen 官方驅動"),
            ("HuionTablet", "Huion 官方驅動"),
            ("GaomonTablet", "Gaomon 官方驅動"),
            ("TabletDriverCore", "Huion／Gaomon 系列官方驅動"),
            ("TabletDriverService", "TabletDriver（Hawku）"),
            ("TabletDriverGUI", "TabletDriver（Hawku）"),
        };

        /// <summary>Names of vendor / third-party tablet drivers that are running right now (OpenTabletDriver excluded).</summary>
        public static List<string> FindRunning()
        {
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses())
            {
                try { running.Add(p.ProcessName); }
                catch { }
                finally { p.Dispose(); }
            }
            return Known.Where(k => running.Contains(k.Process)).Select(k => k.Name).Distinct().ToList();
        }
    }
}
