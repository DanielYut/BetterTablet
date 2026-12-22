using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenTabletDriver.Plugin.Tablet;

namespace BetterTablet.Core
{
    /// <summary>
    /// What detection needs from the tablet database, kept between runs: the USB ids the database knows and the tablets
    /// this PC has used. A normal start then finds its tablet without loading the database (hundreds of configurations,
    /// about 7 MB and 0.1 s), and a PC with no tablet plugged in does not load it either. Tied to the exact build of
    /// the database, so replacing the library simply rebuilds it.
    /// </summary>
    public sealed class TabletCache
    {
        public string Database { get; set; }
        /// <summary><see cref="Id"/> of every digitizer in the database.</summary>
        public List<int> KnownIds { get; set; } = new();
        public List<CachedTablet> Tablets { get; set; } = new();

        private HashSet<int> _ids;
        private List<TabletConfiguration> _configs;
        private bool _dirty;

        public static string FilePath => Path.Combine(AppSettings.Folder, "tablets.json");

        public static int Id(int vendor, int product) => (vendor & 0xFFFF) << 16 | (product & 0xFFFF);

        private static readonly object Gate = new();
        private static TabletCache s_current;
        private static bool s_read;

        /// <summary>The cache for the current database: read from disk once, or built from the database if there is none.</summary>
        public static TabletCache Get()
        {
            lock (Gate)
            {
                if (!s_read)
                {
                    s_read = true;
                    s_current = Read(FilePath);
                }
                if (s_current == null)
                {
                    s_current = FromDatabase(TabletDetector.Configurations);
                    s_current._dirty = true;
                }
                return s_current;
            }
        }

        public static TabletCache FromDatabase(IEnumerable<TabletConfiguration> configs) => new()
        {
            Database = TabletDetector.DatabaseId,
            KnownIds = configs.SelectMany(c => c.DigitizerIdentifiers ?? new List<DeviceIdentifier>())
                              .Select(i => Id(i.VendorID, i.ProductID)).Distinct().OrderBy(i => i).ToList(),
        };

        private static TabletCache Read(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var c = JsonSerializer.Deserialize<TabletCache>(File.ReadAllText(path));
                if (c == null || c.Database != TabletDetector.DatabaseId || c.KnownIds is not { Count: > 0 }) return null;
                c.Tablets ??= new();
                c.Tablets.RemoveAll(t => t == null || string.IsNullOrEmpty(t.Name) || string.IsNullOrEmpty(t.Parser));
                return c;
            }
            catch (Exception e)
            {
                Log.Write("板子快取讀取失敗，改用板子資料庫：" + e.Message);
                return null;
            }
        }

        public bool Knows(int vendor, int product)
        {
            lock (Gate)
                return (_ids ??= new HashSet<int>(KnownIds)).Contains(Id(vendor, product));
        }

        /// <summary>The cached tablets in the database's own form, for <see cref="TabletDetector.Match"/>.</summary>
        [JsonIgnore]
        public IReadOnlyList<TabletConfiguration> Configurations
        {
            get
            {
                lock (Gate)
                    return _configs ??= Tablets.Select(t => t.ToConfiguration()).ToList();
            }
        }

        /// <summary>Keep a tablet the database matched, so the next start finds it without the database.</summary>
        public void Remember(TabletMatch match)
        {
            var entry = CachedTablet.From(match.Config, match.Identifier);
            lock (Gate)
            {
                if (Tablets.Any(t => t.Key == entry.Key)) return;
                Tablets.Add(entry);
                _configs = null;
                _dirty = true;
            }
        }

        public void SaveIfChanged()
        {
            string json;
            lock (Gate)
            {
                if (!_dirty) return;
                _dirty = false;
                json = JsonSerializer.Serialize(this);
            }
            try
            {
                Directory.CreateDirectory(AppSettings.Folder);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, FilePath, true);
            }
            catch (Exception e)
            {
                Log.Write("板子快取寫入失敗：" + e.Message);
            }
        }
    }

    /// <summary>One digitizer as detection and the driver use it: a database configuration reduced to the identifier that matched.</summary>
    public sealed class CachedTablet
    {
        public string Name { get; set; }
        // The database keeps the size as decimal (a float would round it to 7 digits) and the maximums as float.
        public decimal WidthMm { get; set; }
        public decimal HeightMm { get; set; }
        public float MaxX { get; set; }
        public float MaxY { get; set; }
        public uint MaxPressure { get; set; }
        public Dictionary<string, string> Attributes { get; set; }

        public int VendorId { get; set; }
        public int ProductId { get; set; }
        public uint? InputLength { get; set; }
        public uint? OutputLength { get; set; }
        public uint? FeatureLength { get; set; }
        public string Parser { get; set; }
        public Dictionary<string, string> DeviceAttributes { get; set; }
        public Dictionary<byte, string> DeviceStrings { get; set; }
        public List<byte> InitStrings { get; set; }
        public List<byte[]> FeatureInit { get; set; }
        public List<byte[]> OutputInit { get; set; }

        internal string Key => $"{Name}|{VendorId:X4}:{ProductId:X4}|{InputLength}/{OutputLength}/{FeatureLength}|{Parser}";

        private static Dictionary<TK, TV> Copy<TK, TV>(Dictionary<TK, TV> d) => d == null ? null : new Dictionary<TK, TV>(d);
        private static List<byte[]> Copy(List<byte[]> l) => l?.Select(r => r?.ToArray()).ToList();

        public static CachedTablet From(TabletConfiguration c, DeviceIdentifier id)
        {
            var d = c.Specifications?.Digitizer;
            return new CachedTablet
            {
                Name = c.Name,
                WidthMm = d?.WidthAsDecimal ?? 0,
                HeightMm = d?.HeightAsDecimal ?? 0,
                MaxX = d?.MaxX ?? 0,
                MaxY = d?.MaxY ?? 0,
                MaxPressure = c.Specifications?.Pen?.MaxPressure ?? 0,
                Attributes = Copy(c.Attributes),
                VendorId = id.VendorID,
                ProductId = id.ProductID,
                InputLength = id.InputReportLength,
                OutputLength = id.OutputReportLength,
                FeatureLength = id.FeatureReportLength,
                Parser = id.ReportParser,
                DeviceAttributes = Copy(id.Attributes),
                DeviceStrings = Copy(id.DeviceStrings),
                InitStrings = id.InitializationStrings?.ToList(),
                FeatureInit = Copy(id.FeatureInitReport),
                OutputInit = Copy(id.OutputInitReport),
            };
        }

        public TabletConfiguration ToConfiguration() => new()
        {
            Name = Name,
            Specifications = new TabletSpecifications
            {
                Digitizer = new DigitizerSpecifications { WidthAsDecimal = WidthMm, HeightAsDecimal = HeightMm, MaxX = MaxX, MaxY = MaxY },
                Pen = new PenSpecifications { MaxPressure = MaxPressure },
            },
            Attributes = Copy(Attributes) ?? new Dictionary<string, string>(),
            DigitizerIdentifiers = new List<DeviceIdentifier>
            {
                new()
                {
                    VendorID = VendorId,
                    ProductID = ProductId,
                    InputReportLength = InputLength,
                    OutputReportLength = OutputLength,
                    FeatureReportLength = FeatureLength,
                    ReportParser = Parser,
                    Attributes = Copy(DeviceAttributes) ?? new Dictionary<string, string>(),
                    DeviceStrings = Copy(DeviceStrings) ?? new Dictionary<byte, string>(),
                    InitializationStrings = InitStrings?.ToList() ?? new List<byte>(),
                    FeatureInitReport = Copy(FeatureInit) ?? new List<byte[]>(),
                    OutputInitReport = Copy(OutputInit) ?? new List<byte[]>(),
                },
            },
        };
    }
}
