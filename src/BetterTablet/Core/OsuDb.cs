using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BetterTablet.Core
{
    /// <summary>
    /// Reads osu!stable's own beatmap database (osu!.db, a plain file in the osu! folder) to find a map's star rating.
    /// Streamed once per map change through one small buffer, comparing bytes: no text is created for the maps that do
    /// not match, so even a huge library causes no garbage collections while you play. osu! itself is not touched.
    /// </summary>
    public static class OsuDb
    {
        public sealed record Entry(string Artist, string Title, string Difficulty, byte Mode, float Stars)
        {
            /// <summary>How osu!'s window title names the map while it is played.</summary>
            public string Key => $"{Artist} - {Title} [{Difficulty}]";
        }

        /// <summary>The map osu!'s window title shows ("Artist - Title [Difficulty]"), or null if osu!.db does not have it (yet).</summary>
        public static Entry Find(string osuFolder, string map)
        {
            try
            {
                using var db = new Reader(Path.Combine(osuFolder, "osu!.db"));
                var wanted = Encoding.UTF8.GetBytes(map);
                while (db.Next())
                    if (db.KeyIs(wanted)) return db.Current();
            }
            catch (Exception ex)
            {
                Log.Write("讀取 osu!.db 失敗：" + ex.Message);
            }
            return null;
        }

        /// <summary>
        /// "Artist - Title [Difficulty] 6.29★" short enough for one line of Discord's status card: without the artist
        /// if needed, then with the title cut. The difficulty and stars always stay.
        /// </summary>
        public static string ShortName(string artist, string title, string difficulty, float? stars, int maxWidth = 44)
        {
            string starText = stars is float s && s > 0 ? $" {s:0.00}★" : "";
            string tail = $" [{difficulty}]" + starText;
            string full = string.IsNullOrEmpty(artist) ? title + tail : $"{artist} - {title}{tail}";
            if (Width(full) <= maxWidth) return full;
            if (Width(title + tail) <= maxWidth) return title + tail;
            // A long difficulty name gets at most half the line, so some of the title always shows.
            if (Width(tail) > maxWidth / 2)
                tail = $" [{Cut(difficulty, maxWidth / 2 - Width(starText) - 3)}]" + starText;
            return Cut(title, maxWidth - Width(tail)) + tail;
        }

        /// <summary><paramref name="s"/> itself if it fits in <paramref name="maxWidth"/>, else as much as fits plus "…".</summary>
        private static string Cut(string s, int maxWidth)
        {
            if (Width(s) <= maxWidth) return s;
            maxWidth -= 1; // the "…"
            var cut = new StringBuilder();
            int w = 0;
            foreach (char c in s)
            {
                int cw = Wide(c) ? 2 : 1;
                if (w + cw > maxWidth) break;
                cut.Append(c);
                w += cw;
            }
            return cut.ToString().TrimEnd() + "…";
        }

        /// <summary>Splits osu!'s "Artist - Title [Difficulty]" when the map is not in osu!.db.</summary>
        public static (string Artist, string Title, string Difficulty) Split(string map)
        {
            string difficulty = "";
            int open = map.LastIndexOf(" [", StringComparison.Ordinal);
            if (open > 0 && map.EndsWith("]"))
            {
                difficulty = map[(open + 2)..^1];
                map = map[..open];
            }
            int dash = map.IndexOf(" - ", StringComparison.Ordinal);
            return dash > 0 ? (map[..dash], map[(dash + 3)..], difficulty) : ("", map, difficulty);
        }

        private static int Width(string s)
        {
            int w = 0;
            foreach (char c in s) w += Wide(c) ? 2 : 1;
            return w;
        }

        /// <summary>CJK, kana, hangul and full-width forms take about two Latin letters of width.</summary>
        private static bool Wide(char c) =>
            c >= 0x1100 && (c <= 0x115F || (c >= 0x2E80 && c <= 0xA4CF) || (c >= 0xAC00 && c <= 0xD7A3) ||
                            (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFE30 && c <= 0xFE4F) || (c >= 0xFF00 && c <= 0xFF60) ||
                            (c >= 0xFFE0 && c <= 0xFFE6));

        /// <summary>Every beatmap in osu!.db, streamed (the file is opened shared: osu! may be running).</summary>
        public static IEnumerable<Entry> Read(string path)
        {
            using var db = new Reader(path);
            while (db.Next()) yield return db.Current();
        }

        /// <summary>Walks the file entry by entry. Only the fields we need are kept, as raw bytes in reused buffers.</summary>
        private sealed class Reader : IDisposable
        {
            /// <summary>A reused UTF-8 string.</summary>
            private sealed class Utf8
            {
                public byte[] Bytes = new byte[256];
                public int Length;
                public ReadOnlySpan<byte> Span => Bytes.AsSpan(0, Length);
                public override string ToString() => Encoding.UTF8.GetString(Bytes, 0, Length);
            }

            private readonly FileStream _file;
            private readonly byte[] _buffer = new byte[1 << 16];
            private int _pos, _end;
            private readonly int _version;
            private int _left;
            private readonly Utf8 _artist = new(), _title = new(), _difficulty = new();
            private readonly float[] _noMod = new float[4];
            private byte _mode;

            public Reader(string path)
            {
                _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0);
                try
                {
                    _version = Int32();
                    Skip(4 + 1 + 8);    // folder count, account unlocked, unlock date
                    SkipString();       // player name
                    _left = Int32();
                }
                catch
                {
                    _file.Dispose();
                    throw;
                }
            }

            public void Dispose() => _file.Dispose();

            public Entry Current() =>
                new(_artist.ToString(), _title.ToString(), _difficulty.ToString(), _mode, _mode < 4 ? _noMod[_mode] : 0);

            /// <summary>Is the current map <see cref="Entry.Key"/> equal to this UTF-8 text ("Artist - Title [Difficulty]")?</summary>
            public bool KeyIs(ReadOnlySpan<byte> key)
            {
                if (key.Length != _artist.Length + 3 + _title.Length + 2 + _difficulty.Length + 1) return false;
                return Eat(ref key, _artist.Span) && Eat(ref key, " - "u8) && Eat(ref key, _title.Span) &&
                       Eat(ref key, " ["u8) && Eat(ref key, _difficulty.Span) && Eat(ref key, "]"u8);
            }

            private static bool Eat(ref ReadOnlySpan<byte> text, ReadOnlySpan<byte> part)
            {
                if (!text.StartsWith(part)) return false;
                text = text[part.Length..];
                return true;
            }

            public bool Next()
            {
                if (_left <= 0) return false;
                _left--;
                if (_version < 20191106) Skip(4); // entry size
                ReadString(_artist);
                SkipString();           // artist (unicode)
                ReadString(_title);
                SkipString();           // title (unicode)
                SkipString();           // creator
                ReadString(_difficulty);
                SkipString();           // audio file
                SkipString();           // MD5
                SkipString();           // .osu file
                Skip(1 + 3 * 2 + 8);    // ranked status; circles, sliders, spinners; last modified
                Skip(_version < 20140609 ? 4 : 16); // AR CS HP OD
                Skip(8);                // slider velocity

                Array.Clear(_noMod);
                for (int mode = 0; mode < 4 && _version >= 20140609; mode++)
                {
                    int pairs = Int32();
                    for (int p = 0; p < pairs; p++)
                    {
                        Skip(1);                    // 0x08
                        int mods = Int32();
                        byte type = Byte();         // 0x0d double (older files), 0x0c float (newer)
                        float stars = type == 0x0c ? BinaryPrimitives.ReadSingleLittleEndian(Take(4))
                                                   : (float)BinaryPrimitives.ReadDoubleLittleEndian(Take(8));
                        if (mods == 0) _noMod[mode] = stars;
                    }
                }

                Skip(3 * 4);            // drain, total, preview time
                Skip(Int32() * 17L);    // timing points: BPM double, offset double, inherited bool
                Skip(3 * 4 + 4 + 2 + 4); // difficulty, beatmap and thread id; grades; local offset; stack leniency
                _mode = Byte();
                SkipString();           // source
                SkipString();           // tags
                Skip(2);                // online offset
                SkipString();           // title font
                Skip(1 + 8 + 1);        // unplayed, last played, osz2
                SkipString();           // folder
                Skip(8 + 5);            // last checked online; ignore sound/skin, disable storyboard/video, visual override
                if (_version < 20140609) Skip(2);
                Skip(4 + 1);            // last modification, mania scroll speed
                return true;
            }

            // ---------------- buffered primitives ----------------
            /// <summary>The next <paramref name="n"/> bytes (small: always fits the buffer).</summary>
            private ReadOnlySpan<byte> Take(int n)
            {
                if (_end - _pos < n)
                {
                    Buffer.BlockCopy(_buffer, _pos, _buffer, 0, _end - _pos);
                    _end -= _pos;
                    _pos = 0;
                    while (_end < n) Fill(_end);
                }
                var span = _buffer.AsSpan(_pos, n);
                _pos += n;
                return span;
            }

            private void Fill(int at)
            {
                int read = _file.Read(_buffer, at, _buffer.Length - at);
                if (read == 0) throw new EndOfStreamException("osu!.db 不完整");
                _end = at + read;
            }

            private byte Byte() => Take(1)[0];
            private int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

            private void Skip(long n)
            {
                if (n < 0) throw new InvalidDataException("osu!.db 格式不符");
                while (n > _end - _pos)
                {
                    n -= _end - _pos;
                    _pos = _end = 0;
                    Fill(0);
                }
                _pos += (int)n;
            }

            private int StringLength()
            {
                byte tag = Byte();
                if (tag == 0x00) return 0;
                if (tag != 0x0b) throw new InvalidDataException("osu!.db 格式不符");
                int length = 0, shift = 0;
                byte b;
                do { b = Byte(); length |= (b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0 && shift < 32);
                return length;
            }

            private void SkipString() => Skip(StringLength());

            private void ReadString(Utf8 into)
            {
                int length = StringLength();
                if (length < 0 || length > _buffer.Length) throw new InvalidDataException("osu!.db 格式不符");
                if (into.Bytes.Length < length) into.Bytes = new byte[length * 2];
                Take(length).CopyTo(into.Bytes);
                into.Length = length;
            }
        }
    }
}
