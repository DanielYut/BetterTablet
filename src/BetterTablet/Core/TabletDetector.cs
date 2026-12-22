using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using OpenTabletDriver.Configurations;
using OpenTabletDriver.Plugin.Tablet;

namespace BetterTablet.Core
{
    /// <summary>One HID top-level collection as Windows enumerates it.</summary>
    public sealed record HidCandidate(string Path, int VendorId, int ProductId, int InputLength, int OutputLength, int FeatureLength)
    {
        private static readonly Regex InterfaceRe = new(@"&mi_([0-9a-f]{2})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>USB interface number from the device path (…&amp;mi_01…), if it is a composite device.</summary>
        public int? InterfaceNumber
        {
            get
            {
                var m = InterfaceRe.Match(Path);
                return m.Success ? int.Parse(m.Groups[1].Value, NumberStyles.HexNumber) : null;
            }
        }
    }

    public sealed record TabletMatch(TabletConfiguration Config, DeviceIdentifier Identifier, HidCandidate Device);

    /// <summary>
    /// Auto-detection using OpenTabletDriver's tablet database (OpenTabletDriver.Configurations, LGPL-3.0):
    /// hundreds of tablets with their identifiers, init sequences and report parsers.
    /// The matching rules mirror OpenTabletDriver's own detection.
    /// </summary>
    public static class TabletDetector
    {
        private static readonly object DatabaseGate = new();
        private static IReadOnlyList<TabletConfiguration> s_configs;
        private static readonly Lazy<ReportParserProvider> ParsersLazy = new(() => new ReportParserProvider());

        /// <summary>
        /// The whole database, parsed on first use. Only a tablet this PC has not used before needs it
        /// (see <see cref="TabletCache"/>), so it is dropped again with <see cref="ReleaseDatabase"/>.
        /// </summary>
        public static IReadOnlyList<TabletConfiguration> Configurations
        {
            get
            {
                lock (DatabaseGate)
                {
                    if (s_configs == null)
                    {
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        s_configs = new DeviceConfigurationProvider().TabletConfigurations.ToList();
                        LoadMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    }
                    return s_configs;
                }
            }
        }

        /// <summary>How long the last database load took.</summary>
        public static double LoadMs { get; private set; }

        public static void ReleaseDatabase()
        {
            lock (DatabaseGate) s_configs = null;
        }

        /// <summary>This exact build of the database (changes whenever the library is replaced).</summary>
        public static string DatabaseId => typeof(DeviceConfigurationProvider).Assembly.ManifestModule.ModuleVersionId.ToString();

        public static IReportParser<IDeviceReport> CreateParser(string name) => ParsersLazy.Value.GetReportParser(name);

        public static TabletConfiguration FindConfiguration(string name) =>
            Configurations.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

        /// <param name="getString">Reads HID string descriptor <c>index</c> of a device (null if unavailable).</param>
        public static IEnumerable<TabletMatch> Match(IEnumerable<TabletConfiguration> configs, IReadOnlyList<HidCandidate> devices,
                                                     Func<HidCandidate, byte, string> getString)
        {
            var strings = new Dictionary<(string, byte), string>();
            string CachedString(HidCandidate d, byte i)
            {
                if (!strings.TryGetValue((d.Path, i), out var s))
                    strings[(d.Path, i)] = s = getString(d, i);
                return s;
            }

            foreach (var config in configs)
            {
                foreach (var id in config.DigitizerIdentifiers ?? Enumerable.Empty<DeviceIdentifier>())
                {
                    foreach (var dev in devices)
                    {
                        if (dev.VendorId != id.VendorID || dev.ProductId != id.ProductID) continue;
                        if (id.InputReportLength is uint input && input != dev.InputLength) continue;
                        if (id.OutputReportLength is uint output && output != dev.OutputLength) continue;
                        if (id.FeatureReportLength is uint feature && feature != dev.FeatureLength) continue;
                        if (!AttributesMatch(dev, id.Attributes, config.Attributes)) continue;
                        if (!StringsMatch(dev, id.DeviceStrings, CachedString)) continue;
                        yield return new TabletMatch(config, id, dev);
                    }
                }
            }
        }

        private static bool StringsMatch(HidCandidate dev, Dictionary<byte, string> wanted, Func<HidCandidate, byte, string> getString)
        {
            if (wanted == null || wanted.Count == 0) return true;
            foreach (var (index, pattern) in wanted)
            {
                var actual = getString(dev, index);
                if (actual == null || !Regex.IsMatch(actual, pattern)) return false;
            }
            return true;
        }

        private static bool AttributesMatch(HidCandidate dev, Dictionary<string, string> idAttributes, Dictionary<string, string> configAttributes)
        {
            var attributes = new Dictionary<string, string>(idAttributes ?? new Dictionary<string, string>());
            if (configAttributes != null)
                foreach (var (k, v) in configAttributes) attributes.TryAdd(k, v);

            // Windows: the HID top-level collection number (…&col02…).
            if (attributes.TryGetValue("WinUsage", out var winUsage) &&
                !Regex.IsMatch(dev.Path, $"&col{winUsage}", RegexOptions.IgnoreCase))
                return false;

            if (attributes.TryGetValue("Interface", out var wantInterface))
            {
                if (dev.InterfaceNumber is not int actual) return false;
                if (!int.TryParse(wantInterface, out var want) || want != actual) return false;
            }
            return true;
        }
    }
}
