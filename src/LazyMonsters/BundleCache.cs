using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using LazyMonsters.BundleReading;

namespace LazyMonsters
{
    internal enum WantState { None, Matched, Ambiguous, Missing, NotLoadable, NoData, Unreadable }

    /// <summary>A loaded texture looked for in a bundle file: what the game says about it, and what was found.</summary>
    internal sealed class Want
    {
        /// <summary>Whatever the caller needs to find its own record again; never looked at here.</summary>
        public object tag;
        public string name;
        public int width, height, format, mips;
        public WantState state;
        public TextureEntry entry;

        public string Key { get { return BundleCache.Key(name, width, height, format, mips); } }
    }

    /// <summary>The work for one loaded bundle: find its file, index it, match the textures, and for an LZMA bundle
    /// copy the matched textures' bytes into the cache.</summary>
    internal sealed class BundleWork
    {
        public string bundleName;
        public readonly List<Want> wants = new List<Want>();
        // results
        public FileSource source;
        public string note;            // why nothing (or not everything) can be read, for the log
        public bool unpacked;          // an LZMA bundle was unpacked for this
        public int matched;
        public double seconds;
    }

    /// <summary>One bundle file on disk and how its textures' bytes are read: straight from the bundle (LZ4 or not
    /// packed: only the blocks a texture covers are touched) or from the cache file made from it (LZMA, where any
    /// read needs the whole bundle unpacked). One per file path, shared by the indexing job and the reads; every
    /// use of the open handles is under lock(this). Opened on first read, closed with <see cref="Close"/>.</summary>
    internal sealed class FileSource
    {
        static readonly Dictionary<string, FileSource> all = new Dictionary<string, FileSource>(StringComparer.OrdinalIgnoreCase);

        public readonly string path, indexPath, dataPath, mapPath;
        public long size, ticks;       // the bundle file when it was indexed
        public bool lzma;
        Dictionary<string, long[]> map; // LZMA: texture -> { offset, size } in the data file
        BundleFile bundle;
        FileStream data;
        long checkedAt; bool checkedOk;

        FileSource(string path, string cacheDir)
        {
            this.path = path;
            string stem = Stem(path);
            indexPath = Path.Combine(cacheDir, stem + ".index");
            dataPath = Path.Combine(cacheDir, stem + ".data");
            mapPath = Path.Combine(cacheDir, stem + ".map");
        }

        internal static FileSource Get(string path, string cacheDir)
        {
            lock (all)
            {
                string key = cacheDir + "|" + path;
                if (!all.TryGetValue(key, out var s)) all[key] = s = new FileSource(path, cacheDir);
                return s;
            }
        }

        internal static void CloseAll()
        {
            FileSource[] list;
            lock (all) { list = new FileSource[all.Count]; all.Values.CopyTo(list, 0); }
            foreach (var s in list) s.Close();
        }

        /// <summary>A readable file name for the cache: the bundle's file name and a hash of its whole path.</summary>
        static string Stem(string path)
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in path.ToLowerInvariant()) { h ^= c; h *= 1099511628211UL; }
            var sb = new StringBuilder();
            foreach (char c in Path.GetFileName(path))
            {
                if (sb.Length >= 40) break;
                sb.Append((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' ? c : '_');
            }
            return sb.Append('-').Append(h.ToString("x16", CultureInfo.InvariantCulture)).ToString();
        }

        internal static string EntryKey(TextureEntry te) { return te.CabPath + "|" + te.PathId.ToString(CultureInfo.InvariantCulture); }

        internal bool HasData(TextureEntry te)
        {
            lock (this) return map != null && map.TryGetValue(EntryKey(te), out var loc) && loc[1] == te.DataSize;
        }

        internal List<string> DataKeys()
        {
            lock (this) return map == null ? new List<string>() : new List<string>(map.Keys);
        }

        /// <summary>Reads one texture's image bytes (all mips) into the start of <paramref name="buffer"/>. Throws when it can't.</summary>
        internal void Read(TextureEntry te, byte[] buffer)
        {
            if (te.DataSize <= 0 || te.DataSize > buffer.Length) throw new InvalidOperationException("bad size for " + te.Name);
            lock (this)
            {
                if (lzma)
                {
                    if (map == null || !map.TryGetValue(EntryKey(te), out var loc) || loc[1] != te.DataSize) throw new InvalidOperationException(te.Name + " is not in the cache file");
                    if (data == null) data = new FileStream(dataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
                    data.Position = loc[0];
                    int at = 0, left = (int)te.DataSize;
                    while (left > 0)
                    {
                        int got = data.Read(buffer, at, left);
                        if (got <= 0) throw new EndOfStreamException("the cache file ended early");
                        at += got; left -= got;
                    }
                }
                else
                {
                    if (bundle == null)
                    {
                        var fi = new FileInfo(path);
                        if (!fi.Exists || fi.Length != size || fi.LastWriteTimeUtc.Ticks != ticks) throw new InvalidOperationException("the bundle file changed since it was indexed");
                        bundle = BundleFile.Open(path);
                    }
                    BundleIndex.Extract(bundle, te, buffer, 0);
                }
            }
        }

        internal void Close()
        {
            lock (this)
            {
                try { if (bundle != null) bundle.Dispose(); } catch { }
                try { if (data != null) data.Dispose(); } catch { }
                bundle = null; data = null;
            }
        }

        /// <summary>The bundle file is still the one that was indexed and, for LZMA, the cache file is there. Asked
        /// before a texture is freed; the answer is kept for ten seconds.</summary>
        internal bool StillThere()
        {
            lock (this)
            {
                long now = Stopwatch.GetTimestamp();
                if (checkedAt != 0 && (now - checkedAt) < 10 * Stopwatch.Frequency) return checkedOk;
                checkedAt = now; checkedOk = false;
                try
                {
                    if (lzma) checkedOk = map != null && File.Exists(dataPath);
                    else { var fi = new FileInfo(path); checkedOk = fi.Exists && fi.Length == size && fi.LastWriteTimeUtc.Ticks == ticks; }
                }
                catch { }
                return checkedOk;
            }
        }

        // ---- the LZMA cache: <stem>.data (the textures' bytes one after another) and <stem>.map (where each one is) ----

        const string MapMagic = "LMDC";

        /// <summary>Loads the map written for this exact bundle file, if there is one and its data file is whole.</summary>
        internal void LoadMap(BundleIndex index)
        {
            lock (this)
            {
                if (map != null) return;
                try
                {
                    if (!File.Exists(mapPath) || !File.Exists(dataPath)) return;
                    var ci = CultureInfo.InvariantCulture;
                    string[] lines = File.ReadAllLines(mapPath, Encoding.UTF8);
                    string[] h = lines[0].Split('\t');
                    if (h.Length < 4 || h[0] != MapMagic || h[1] != "1" || long.Parse(h[2], ci) != index.FileSize || long.Parse(h[3], ci) != index.FileTimeUtcTicks) return;
                    var m = new Dictionary<string, long[]>();
                    long end = 0;
                    for (int i = 1; i < lines.Length; i++)
                    {
                        string[] f = lines[i].Split('\t');
                        if (f.Length < 3) continue;
                        long off = long.Parse(f[1], ci), len = long.Parse(f[2], ci);
                        m[f[0]] = new[] { off, len };
                        if (off + len > end) end = off + len;
                    }
                    if (new FileInfo(dataPath).Length != end) return;
                    map = m;
                }
                catch { map = null; }
            }
        }

        /// <summary>Puts a newly written data file and its map in place. Called by the indexing job only.</summary>
        internal void Replace(string tmpData, Dictionary<string, long[]> newMap, BundleIndex index)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append(MapMagic).Append("\t1\t").Append(index.FileSize.ToString(ci)).Append('\t').Append(index.FileTimeUtcTicks.ToString(ci)).Append('\n');
            foreach (var kv in newMap) sb.Append(kv.Key).Append('\t').Append(kv.Value[0].ToString(ci)).Append('\t').Append(kv.Value[1].ToString(ci)).Append('\n');
            lock (this)
            {
                Close();
                map = null; checkedAt = 0;
                if (File.Exists(mapPath)) File.Delete(mapPath);      // without its map the old data file is never used
                if (File.Exists(dataPath)) File.Delete(dataPath);
                File.Move(tmpData, dataPath);
                File.WriteAllText(mapPath, sb.ToString(), new UTF8Encoding(false));
                map = newMap;
            }
        }
    }

    /// <summary>Byte buffers for texture data, reused so that bringing a monster back does not leave tens of
    /// megabytes of garbage each time (most textures of a monster have the same size).</summary>
    internal static class BufferPool
    {
        const int MaxKept = 4;
        static readonly List<byte[]> free = new List<byte[]>();

        internal static byte[] Rent(int size)
        {
            lock (free)
            {
                int best = -1;
                for (int i = 0; i < free.Count; i++)
                    if (free[i].Length >= size && (best < 0 || free[i].Length < free[best].Length)) best = i;
                if (best >= 0 && free[best].Length <= size + size / 4 + 65536) { var b = free[best]; free.RemoveAt(best); return b; }
            }
            return new byte[size];
        }

        internal static void Return(byte[] b)
        {
            if (b == null) return;
            lock (free)
            {
                if (free.Count >= MaxKept) free.RemoveAt(0);
                free.Add(b);
            }
        }

        internal static void Clear() { lock (free) free.Clear(); }
    }

    /// <summary>Route 2, part 2: the index and the cache of one bundle file. Nothing here touches Unity or BepInEx;
    /// it runs on the indexing thread (and in the offline test).</summary>
    internal static class BundleCache
    {
        internal static string Key(string name, int width, int height, int format, int mips)
        {
            var ci = CultureInfo.InvariantCulture;
            return (name ?? "") + "\t" + width.ToString(ci) + "\t" + height.ToString(ci) + "\t" + format.ToString(ci) + "\t" + mips.ToString(ci);
        }

        static bool cleaned;

        /// <summary>Everything for one loaded bundle. Never throws; what went wrong is in <see cref="BundleWork.note"/>.</summary>
        internal static void Process(BundleWork w, List<BundleFileInfo> files, string cacheDir, long limitBytes, Action<string> log)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                Directory.CreateDirectory(cacheDir);
                string tmpDir = Path.Combine(cacheDir, "tmp");
                if (!cleaned)
                {
                    // what a crash in the middle of an unpack left behind (a file another running copy still uses can't be deleted and stays)
                    cleaned = true;
                    try { if (Directory.Exists(tmpDir)) foreach (string f in Directory.GetFiles(tmpDir)) { try { File.Delete(f); } catch { } } } catch { }
                }

                var cands = BundleMap.Candidates(files, w.bundleName);
                if (cands.Count == 0) { w.note = "no bundle file for it was found under plugins"; return; }
                BundleFileInfo chosen = cands[0];
                if (cands.Count > 1)
                {
                    // several files hold a bundle of this name: the one whose textures match is it
                    chosen = null; int best = 0, rivals = 0;
                    foreach (var c in cands)
                    {
                        int n = 0;
                        try { n = Prepare(w, c, cacheDir, tmpDir, limitBytes, false, log); }
                        catch (Exception e) { log("Bundle files: " + c.fileName + " could not be read (" + e.Message + ")."); }
                        if (n > best) { best = n; chosen = c; rivals = 0; }
                        else if (n == best && n > 0 && c.size != chosen.size) rivals++;   // same size: taken as a copy of the same file
                    }
                    foreach (var x in w.wants) { x.state = WantState.None; x.entry = null; }
                    if (chosen == null) { w.note = "none of the " + cands.Count + " files of that name holds its textures"; return; }
                    if (rivals > 0) { w.note = (rivals + 1) + " different files of that name hold its textures equally well; left alone"; return; }
                }

                w.matched = Prepare(w, chosen, cacheDir, tmpDir, limitBytes, true, log);
                if (w.matched == 0) return;

                // one read through the same code the game thread will use, so a file that can't be opened while the
                // game holds it is found out now and not when a monster is waiting for its textures
                Want smallest = null;
                foreach (var x in w.wants) if (x.state == WantState.Matched && (smallest == null || x.entry.DataSize < smallest.entry.DataSize)) smallest = x;
                try { w.source.Read(smallest.entry, new byte[smallest.entry.DataSize]); }
                catch (Exception e)
                {
                    foreach (var x in w.wants) if (x.state == WantState.Matched) x.state = WantState.Unreadable;
                    w.matched = 0;
                    w.note = "a test read failed (" + e.Message + ")";
                }
                finally { w.source.Close(); }
            }
            catch (Exception e)
            {
                foreach (var x in w.wants) { if (x.state == WantState.Matched) x.state = WantState.Unreadable; }
                w.matched = 0;
                w.note = "its file could not be read (" + e.Message + ")";
            }
            finally { w.seconds = sw.Elapsed.TotalSeconds; }
        }

        /// <summary>Index (from the cache or made now), match, and with <paramref name="extract"/> the LZMA data cache.
        /// Sets each want's state and entry and returns how many can be read.</summary>
        static int Prepare(BundleWork w, BundleFileInfo f, string cacheDir, string tmpDir, long limitBytes, bool extract, Action<string> log)
        {
            var src = FileSource.Get(f.path, cacheDir);
            BundleIndex index = null;
            try { index = BundleIndex.Load(src.indexPath); if (index != null && !index.Matches(f.path)) index = null; } catch { index = null; }

            bool lzma = index != null && index.Compression == "Lzma";
            if (index != null) { Match(index, w.wants); if (lzma) src.LoadMap(index); }
            bool open = index == null || (extract && lzma && !Covered(src, w.wants));
            if (open)
            {
                using (var b = BundleFile.Open(f.path, 0, new BundleOptions { SpillDirectory = tmpDir }))
                {
                    bool anyLzma = false;
                    foreach (var blk in b.Blocks) if (blk.Compression == BundleCompression.Lzma) { anyLzma = true; break; }
                    if (anyLzma) w.unpacked = true;
                    if (index == null)
                    {
                        index = BundleIndex.Build(b);
                        if (anyLzma) index.Compression = "Lzma";       // a bundle with any LZMA block is read through the cache
                        if (index.Problems.Count > 0) log("Bundle files: " + f.fileName + ": " + index.Problems.Count + " things could not be read, the first: " + index.Problems[0]);
                        try { index.Save(src.indexPath); }
                        catch (Exception e) { log("Bundle files: the index of " + f.fileName + " could not be saved (" + e.Message + ")."); }
                    }
                    lzma = index.Compression == "Lzma";
                    Match(index, w.wants);
                    if (lzma) src.LoadMap(index);
                    if (extract && lzma && !Covered(src, w.wants)) Extract(w, b, src, index, cacheDir, limitBytes);
                }
            }

            int n = 0;
            foreach (var x in w.wants)
            {
                if (x.state != WantState.Matched) continue;
                if (lzma && extract && !src.HasData(x.entry)) { x.state = WantState.NoData; continue; }
                n++;
            }
            if (extract)
            {
                lock (src) { src.lzma = lzma; src.size = index.FileSize; src.ticks = index.FileTimeUtcTicks; }
                w.source = src;
            }
            return n;
        }

        /// <summary>By name, width, height, format and mip count. A key that more than one texture of the file has, or
        /// that more than one loaded texture asks for, is ambiguous and matches nothing.</summary>
        static void Match(BundleIndex index, List<Want> wants)
        {
            var byKey = new Dictionary<string, TextureEntry>();
            var twice = new HashSet<string>();
            foreach (var te in index.Textures)
            {
                string k = Key(te.Name, te.Width, te.Height, te.Format, te.MipCount);
                if (byKey.ContainsKey(k)) twice.Add(k); else byKey[k] = te;
            }
            var asked = new Dictionary<string, int>();
            foreach (var x in wants) { asked.TryGetValue(x.Key, out int c); asked[x.Key] = c + 1; }
            foreach (var x in wants)
            {
                string k = x.Key;
                x.entry = null;
                if (!byKey.TryGetValue(k, out var te)) x.state = WantState.Missing;
                else if (twice.Contains(k) || asked[k] > 1) x.state = WantState.Ambiguous;
                else if (!te.IsLoadable) x.state = WantState.NotLoadable;
                else { x.state = WantState.Matched; x.entry = te; }
            }
        }

        static bool Covered(FileSource src, List<Want> wants)
        {
            foreach (var x in wants) if (x.state == WantState.Matched && !src.HasData(x.entry)) return false;
            return true;
        }

        /// <summary>Copies the matched textures' bytes (and those already in this bundle's cache file) out of the
        /// unpacked bundle into a new cache file. The bundle is unpacked to a temporary file by the reader, and one
        /// texture at a time goes through memory.</summary>
        static void Extract(BundleWork w, BundleFile b, FileSource src, BundleIndex index, string cacheDir, long limitBytes)
        {
            var set = new Dictionary<string, TextureEntry>();
            foreach (var x in w.wants) if (x.state == WantState.Matched) set[FileSource.EntryKey(x.entry)] = x.entry;
            var old = new HashSet<string>(src.DataKeys());
            if (old.Count > 0)
                foreach (var te in index.Textures) { string k = FileSource.EntryKey(te); if (old.Contains(k) && te.IsLoadable && !set.ContainsKey(k)) set[k] = te; }
            if (set.Count == 0) return;

            long need = 0, max = 0;
            foreach (var te in set.Values) { need += te.DataSize; if (te.DataSize > max) max = te.DataSize; }
            long used = 0;
            try { foreach (string f in Directory.GetFiles(cacheDir, "*.data")) if (!string.Equals(f, src.dataPath, StringComparison.OrdinalIgnoreCase)) used += new FileInfo(f).Length; } catch { }
            if (used + need > limitBytes)
            {
                w.note = $"skipped: its {need / 1048576.0:0} MB do not fit in the cache ({used / 1048576.0:0} MB used, limit {limitBytes / 1048576.0:0} MB)";
                return;
            }

            var order = new List<TextureEntry>(set.Values);
            order.Sort((x, y) => x.DataOffset.CompareTo(y.DataOffset));
            var newMap = new Dictionary<string, long[]>();
            string tmp = src.dataPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var buf = new byte[max];
                long pos = 0;
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    foreach (var te in order)
                    {
                        BundleIndex.Extract(b, te, buf, 0);
                        fs.Write(buf, 0, (int)te.DataSize);
                        newMap[FileSource.EntryKey(te)] = new[] { pos, te.DataSize };
                        pos += te.DataSize;
                    }
                }
                src.Replace(tmp, newMap, index);
            }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
        }
    }
}
