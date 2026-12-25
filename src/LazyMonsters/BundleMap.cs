using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using LazyMonsters.BundleReading;

namespace LazyMonsters
{
    /// <summary>One bundle file found under BepInEx/plugins.</summary>
    internal sealed class BundleFileInfo
    {
        public string path, fileName;
        public long size, ticks;
        /// <summary>The names of the files inside the bundle ("CAB-..." and its .resS / .resource).</summary>
        public string[] nodes = new string[0];
    }

    /// <summary>Route 2, part 1: which file on disk a loaded AssetBundle came from. Unity does not say, so every file
    /// under BepInEx/plugins that starts with the UnityFS signature is listed once, on a background thread, with the
    /// names of the files inside it. A bundle built the usual way holds a file named "CAB-" + MD4(asset bundle name)
    /// (checked offline on the Beacon Anglers bundle), which is how AssetBundle.name finds its file; the file's own
    /// name is the second try. Bundles embedded in a DLL or loaded from memory are not found.
    /// Nothing in this file touches Unity or BepInEx, so it can run on any thread and outside the game.</summary>
    internal static class BundleMap
    {
        static readonly HashSet<string> Skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".dll", ".png", ".ogg", ".cfg", ".json", ".txt", ".md", ".wav", ".mp3", ".mp4", ".jpg", ".jpeg", ".xml", ".pdb",
            ".meta", ".manifest", ".zip", ".old", ".yml", ".yaml", ".toml", ".ini", ".csv", ".tsv", ".log", ".html", ".lang"
        };

        static readonly object gate = new object();
        static Task<List<BundleFileInfo>> task;

        /// <summary>Starts the scan once; later calls return the same task. <paramref name="log"/> may be called from the background thread.</summary>
        internal static Task<List<BundleFileInfo>> Start(string pluginDir, string cacheDir, Action<string> log)
        {
            lock (gate)
            {
                if (task == null)
                    task = Task.Run(() =>
                    {
                        try { return Scan(pluginDir, cacheDir, log); }
                        catch (Exception e) { log("Bundle files: the plugins folder could not be listed (" + e.Message + "); no texture is read from a file."); return new List<BundleFileInfo>(); }
                    });
                return task;
            }
        }

        internal static List<BundleFileInfo> Scan(string pluginDir, string cacheDir, Action<string> log)
        {
            var sw = Stopwatch.StartNew();
            string cacheFile = Path.Combine(cacheDir, "bundles.tsv");
            var known = LoadCache(cacheFile);
            var list = new List<BundleFileInfo>();
            int looked = 0, reused = 0, opened = 0, failed = 0;
            foreach (string path in Directory.EnumerateFiles(pluginDir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (Skip.Contains(Path.GetExtension(path))) continue;
                    var fi = new FileInfo(path);
                    if (fi.Length < 64) continue;
                    looked++;
                    long ticks = fi.LastWriteTimeUtc.Ticks;
                    if (known.TryGetValue(path, out var k) && k.size == fi.Length && k.ticks == ticks) { list.Add(k); reused++; continue; }
                    if (!BundleFile.IsBundle(path)) continue;       // reads 8 bytes
                    var info = new BundleFileInfo { path = path, fileName = fi.Name, size = fi.Length, ticks = ticks };
                    using (var b = BundleFile.Open(path))             // header and directory only
                    {
                        var names = new List<string>();
                        foreach (var n in b.Nodes) if (!string.IsNullOrEmpty(n.Path)) names.Add(n.Path);
                        info.nodes = names.ToArray();
                    }
                    list.Add(info); opened++;
                }
                catch { failed++; }
            }
            if (opened > 0 || reused != known.Count)
            {
                try { Directory.CreateDirectory(cacheDir); SaveCache(cacheFile, list); }
                catch (Exception e) { log("Bundle files: the list could not be saved (" + e.Message + "); it is made again next time."); }
            }
            log($"Bundle files: {list.Count} bundles among {looked} files under plugins in {sw.Elapsed.TotalSeconds:0.00} s ({opened} read, {reused} known from last time" +
                (failed > 0 ? $", {failed} could not be read" : "") + ").");
            return list;
        }

        /// <summary>The name of the asset file inside a bundle built with this asset bundle name.</summary>
        internal static string CabName(string bundleName)
        {
            return "CAB-" + Md4Hex(Encoding.UTF8.GetBytes(bundleName ?? ""));
        }

        /// <summary>The files a loaded bundle with this name can have come from: those that hold its CAB file; when
        /// there is none, those whose file name is the bundle's name. More than one is possible (two mods shipping a
        /// bundle of the same name); the caller then compares the textures.</summary>
        internal static List<BundleFileInfo> Candidates(List<BundleFileInfo> all, string bundleName)
        {
            var hits = new List<BundleFileInfo>();
            if (all == null || string.IsNullOrEmpty(bundleName)) return hits;
            string cab = CabName(bundleName);
            foreach (var f in all)
                foreach (string n in f.nodes)
                    if (string.Equals(n, cab, StringComparison.OrdinalIgnoreCase)) { hits.Add(f); break; }
            if (hits.Count > 0) return hits;
            foreach (var f in all)
                if (string.Equals(f.fileName, bundleName, StringComparison.OrdinalIgnoreCase)) hits.Add(f);
            return hits;
        }

        // ---- the list as a file: one line per bundle ----

        const string Magic = "LMBM\t1";

        static Dictionary<string, BundleFileInfo> LoadCache(string file)
        {
            var d = new Dictionary<string, BundleFileInfo>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(file)) return d;
                string[] lines = File.ReadAllLines(file, Encoding.UTF8);
                if (lines.Length == 0 || lines[0] != Magic) return d;
                var ci = CultureInfo.InvariantCulture;
                for (int i = 1; i < lines.Length; i++)
                {
                    string[] f = lines[i].Split('\t');
                    if (f.Length < 4) continue;
                    var info = new BundleFileInfo { path = f[0], fileName = Path.GetFileName(f[0]), size = long.Parse(f[1], ci), ticks = long.Parse(f[2], ci) };
                    info.nodes = f[3].Length == 0 ? new string[0] : f[3].Split('|');
                    d[info.path] = info;
                }
            }
            catch { d.Clear(); }
            return d;
        }

        static void SaveCache(string file, List<BundleFileInfo> list)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append(Magic).Append('\n');
            foreach (var f in list)
            {
                if (f.path.IndexOf('\t') >= 0 || f.path.IndexOf('\n') >= 0) continue;
                sb.Append(f.path).Append('\t').Append(f.size.ToString(ci)).Append('\t').Append(f.ticks.ToString(ci)).Append('\t');
                bool first = true;
                foreach (string n in f.nodes)
                {
                    if (n.IndexOf('|') >= 0 || n.IndexOf('\t') >= 0 || n.IndexOf('\n') >= 0) continue;
                    if (!first) sb.Append('|');
                    sb.Append(n); first = false;
                }
                sb.Append('\n');
            }
            string tmp = file + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            if (File.Exists(file)) File.Delete(file);
            File.Move(tmp, file);
        }

        // ---- MD4 (RFC 1320), only for the CAB name ----

        internal static string Md4Hex(byte[] input)
        {
            int padded = ((input.Length + 8) / 64 + 1) * 64;
            var m = new byte[padded];
            Buffer.BlockCopy(input, 0, m, 0, input.Length);
            m[input.Length] = 0x80;
            ulong bits = (ulong)input.Length * 8;
            for (int i = 0; i < 8; i++) m[padded - 8 + i] = (byte)(bits >> (8 * i));

            uint a = 0x67452301, b = 0xefcdab89, c = 0x98badcfe, d = 0x10325476;
            var x = new uint[16];
            int[] s1 = { 3, 7, 11, 19 }, s2 = { 3, 5, 9, 13 }, s3 = { 3, 9, 11, 15 };
            int[] o3 = { 0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15 };
            for (int off = 0; off < padded; off += 64)
            {
                for (int i = 0; i < 16; i++)
                    x[i] = (uint)(m[off + i * 4] | (m[off + i * 4 + 1] << 8) | (m[off + i * 4 + 2] << 16) | (m[off + i * 4 + 3] << 24));
                uint aa = a, bb = b, cc = c, dd = d;
                for (int i = 0; i < 16; i++)
                {
                    uint t = Rol(a + ((b & c) | (~b & d)) + x[i], s1[i & 3]);
                    a = d; d = c; c = b; b = t;
                }
                for (int i = 0; i < 16; i++)
                {
                    uint t = Rol(a + ((b & c) | (b & d) | (c & d)) + x[(i & 3) * 4 + (i >> 2)] + 0x5a827999u, s2[i & 3]);
                    a = d; d = c; c = b; b = t;
                }
                for (int i = 0; i < 16; i++)
                {
                    uint t = Rol(a + (b ^ c ^ d) + x[o3[i]] + 0x6ed9eba1u, s3[i & 3]);
                    a = d; d = c; c = b; b = t;
                }
                a += aa; b += bb; c += cc; d += dd;
            }
            var sb = new StringBuilder(32);
            foreach (uint v in new[] { a, b, c, d })
                for (int i = 0; i < 4; i++) sb.Append(((byte)(v >> (8 * i))).ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        static uint Rol(uint v, int n) { return (v << n) | (v >> (32 - n)); }
    }
}
