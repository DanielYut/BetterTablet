using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BetterTablet.Core
{
    /// <summary>
    /// Reads osu!stable's own beatmap database (osu!.db, a plain file in the osu! folder) to find a map's star rating.
    /// Streamed once per map change and nothing is kept, so it costs no memory while you play. osu! itself is not touched.
    /// </summary>
    public static class OsuDb
    {
        public sealed record Entry(string Artist, string Title, string Difficulty, byte Mode, float Stars)
        {
            /// <summary>How osu!'s window title names the map while it is played.</summary>
            public string Key => $"{Artist} - {Title} [{Difficulty}]";
        }

        /// <summary>No-mod star rating of the map osu!'s window title shows ("Artist - Title [Difficulty]"), or null.</summary>
        public static float? FindStars(string osuFolder, string map)
        {
            try
            {
                foreach (var e in Read(Path.Combine(osuFolder, "osu!.db")))
                    if (e.Key == map) return e.Stars > 0 ? e.Stars : null;
            }
            catch (Exception ex)
            {
                Log.Write("讀取 osu!.db 失敗：" + ex.Message);
            }
            return null;
        }

        /// <summary>Every beatmap in osu!.db, streamed (the file is opened shared: osu! may be running).</summary>
        public static IEnumerable<Entry> Read(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var r = new BinaryReader(fs, Encoding.UTF8);
            int version = r.ReadInt32();
            r.ReadInt32();          // folder count
            r.ReadBoolean();        // account unlocked
            r.ReadInt64();          // unlock date
            ReadString(r);          // player name
            int count = r.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                if (version < 20191106) r.ReadInt32(); // entry size
                string artist = ReadString(r);
                ReadString(r);      // artist (unicode)
                string title = ReadString(r);
                ReadString(r);      // title (unicode)
                ReadString(r);      // creator
                string difficulty = ReadString(r);
                ReadString(r);      // audio file
                ReadString(r);      // MD5
                ReadString(r);      // .osu file
                r.ReadByte();       // ranked status
                r.ReadInt16(); r.ReadInt16(); r.ReadInt16(); // circles, sliders, spinners
                r.ReadInt64();      // last modified
                if (version < 20140609) r.ReadBytes(4); else r.ReadBytes(16); // AR CS HP OD
                r.ReadDouble();     // slider velocity

                var noMod = new float[4];
                for (int mode = 0; mode < 4; mode++)
                {
                    if (version < 20140609) continue;
                    int pairs = r.ReadInt32();
                    for (int p = 0; p < pairs; p++)
                    {
                        r.ReadByte();                         // 0x08
                        int mods = r.ReadInt32();
                        byte type = r.ReadByte();             // 0x0d double (older files), 0x0c float (newer)
                        float stars = type == 0x0c ? r.ReadSingle() : (float)r.ReadDouble();
                        if (mods == 0) noMod[mode] = stars;
                    }
                }

                r.ReadInt32(); r.ReadInt32(); r.ReadInt32(); // drain, total, preview time
                int timingPoints = r.ReadInt32();
                r.ReadBytes(timingPoints * 17);               // BPM double, offset double, inherited bool
                r.ReadInt32(); r.ReadInt32(); r.ReadInt32(); // difficulty id, beatmap id, thread id
                r.ReadBytes(4);     // grades
                r.ReadInt16();      // local offset
                r.ReadSingle();     // stack leniency
                byte gameMode = r.ReadByte();
                ReadString(r);      // source
                ReadString(r);      // tags
                r.ReadInt16();      // online offset
                ReadString(r);      // title font
                r.ReadBoolean();    // unplayed
                r.ReadInt64();      // last played
                r.ReadBoolean();    // osz2
                ReadString(r);      // folder
                r.ReadInt64();      // last checked online
                r.ReadBytes(5);     // ignore sound/skin, disable storyboard/video, visual override
                if (version < 20140609) r.ReadInt16();
                r.ReadInt32();      // last modification
                r.ReadByte();       // mania scroll speed

                yield return new Entry(artist, title, difficulty, gameMode, gameMode < 4 ? noMod[gameMode] : 0);
            }
        }

        private static string ReadString(BinaryReader r)
        {
            byte tag = r.ReadByte();
            if (tag == 0x00) return "";
            if (tag != 0x0b) throw new InvalidDataException("osu!.db 格式不符");
            int length = 0, shift = 0;
            byte b;
            do { b = r.ReadByte(); length |= (b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0);
            return Encoding.UTF8.GetString(r.ReadBytes(length));
        }
    }
}
