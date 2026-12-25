using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace LazyMonsters.BundleReading.Test
{
    internal static class Program
    {
        private const string Usage =
@"bundle-reader-test <file> [options]
  <file>               a Unity AssetBundle (UnityFS), a file with one embedded, or a loose .assets file
  --offset <n>         the bundle starts at this byte of the file
  --scan               look for embedded bundles in the file and use the first one found
  --quiet              totals only, no line per texture
  --index-out <file>   save the index as a cache file, load it again and compare
  --extract <dir>      write each texture's raw image bytes to <dir>/<cab>__<pathId>.raw
  --temp <dir>         unpack large LZMA blocks to a temporary file here instead of into memory
  --time-one           open the bundle again and time the extraction of one texture (the largest)
  --compare-fixed      read every Texture2D both through its type tree and with the fixed 2022.3 layout; report differences
  --fixed              use the fixed 2022.3 layout even when the file has type trees
  --check              compare the extracted files and the index with UnityPy (needs --extract and Python with UnityPy)
  --python <exe>       the Python to use for --check (default: python)
  --check-script <py>  the comparison script (default: tools/check_unitypy.py found above the program)";

        private static int Main(string[] args)
        {
            string file = null, extractDir = null, indexOut = null, temp = null, python = "python", checkScript = null;
            long offset = 0;
            bool scan = false, quiet = false, timeOne = false, compareFixed = false, forceFixed = false, check = false;
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    switch (args[i])
                    {
                        case "--offset": offset = long.Parse(args[++i], CultureInfo.InvariantCulture); break;
                        case "--scan": scan = true; break;
                        case "--quiet": quiet = true; break;
                        case "--index-out": indexOut = args[++i]; break;
                        case "--extract": extractDir = args[++i]; break;
                        case "--temp": temp = args[++i]; break;
                        case "--time-one": timeOne = true; break;
                        case "--compare-fixed": compareFixed = true; break;
                        case "--fixed": forceFixed = true; break;
                        case "--check": check = true; break;
                        case "--python": python = args[++i]; break;
                        case "--check-script": checkScript = args[++i]; break;
                        case "-h": case "--help": Console.WriteLine(Usage); return 0;
                        default:
                            if (args[i].StartsWith("--", StringComparison.Ordinal) || file != null) throw new ArgumentException("unknown argument " + args[i]);
                            file = args[i];
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine(Usage);
                return 2;
            }
            if (file == null) { Console.Error.WriteLine(Usage); return 2; }
            if (check && extractDir == null) { Console.Error.WriteLine("--check needs --extract <dir>"); return 2; }
            Console.OutputEncoding = new UTF8Encoding(false);

            try
            {
                if (scan)
                {
                    var sw0 = Stopwatch.StartNew();
                    var found = BundleFile.FindEmbedded(file);
                    Console.WriteLine("scan: " + found.Count + " bundle(s) at " + string.Join(", ", found) + " (" + Ms(sw0) + ")");
                    if (found.Count == 0) return 1;
                    offset = found[0];
                }
                bool isBundle = BundleFile.IsBundle(file, offset);
                int rc = isBundle
                    ? RunBundle(file, offset, quiet, indexOut, extractDir, temp, timeOne, compareFixed, forceFixed)
                    : RunLoose(file, quiet, indexOut, extractDir, compareFixed, forceFixed);
                if (rc != 0) return rc;
                if (check) return RunCheck(python, checkScript, file, offset, extractDir, isBundle);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FAILED: " + ex);
                return 1;
            }
        }

        private static int RunBundle(string file, long offset, bool quiet, string indexOut, string extractDir, string temp,
            bool timeOne, bool compareFixed, bool forceFixed)
        {
            var options = new BundleOptions { SpillDirectory = temp };
            BundleIndex index;
            var sw = Stopwatch.StartNew();
            using (var bundle = BundleFile.Open(file, offset, options))
            {
                string openMs = Ms(sw);
                Console.WriteLine("bundle: " + Path.GetFileName(file) + (offset != 0 ? " @" + offset : ""));
                Console.WriteLine("  UnityFS " + bundle.FormatVersion + ", engine " + bundle.EngineVersion + ", flags 0x" + bundle.Flags.ToString("X")
                    + ", size on disk " + bundle.BundleSize + ", unpacked " + bundle.Length);
                var kinds = bundle.Blocks.GroupBy(b => b.Compression).Select(g => g.Count() + " " + g.Key);
                Console.WriteLine("  blocks: " + bundle.Blocks.Length + " (" + string.Join(", ", kinds) + "), largest "
                    + (bundle.Blocks.Length > 0 ? bundle.Blocks.Max(b => b.UncompressedSize) : 0) + " bytes unpacked");
                foreach (var n in bundle.Nodes)
                    Console.WriteLine("  file: " + n.Path + "  offset " + n.Offset + "  size " + n.Size + "  flags " + n.Flags);

                sw.Restart();
                index = BundleIndex.Build(bundle, forceFixed);
                Console.WriteLine("  open " + openMs + ", index " + Ms(sw) + " (" + bundle.BlocksUnpacked + " of " + bundle.Blocks.Length
                    + " blocks unpacked, " + bundle.PackedBytesRead + " packed bytes read, " + bundle.BytesUnpacked + " bytes unpacked)");

                PrintIndex(index, quiet);

                if (compareFixed)
                {
                    var fixedIndex = BundleIndex.Build(bundle, true);
                    CompareIndexes("type tree", index, "fixed layout", fixedIndex);
                }

                if (extractDir != null)
                {
                    Directory.CreateDirectory(extractDir);
                    sw.Restart();
                    long bytes = 0;
                    int n = 0, skipped = 0;
                    foreach (var e in index.Textures)
                    {
                        if (e.DataOffset < 0 || e.DataSize <= 0) { skipped++; continue; }
                        byte[] data = BundleIndex.Extract(bundle, e);
                        File.WriteAllBytes(Path.Combine(extractDir, RawName(e)), data);
                        bytes += data.Length;
                        n++;
                    }
                    index.Save(Path.Combine(extractDir, "index.tsv"));
                    Console.WriteLine("  extracted " + n + " textures, " + bytes + " bytes, in " + Ms(sw) + (skipped > 0 ? " (" + skipped + " without data skipped)" : ""));
                }
            }

            if (indexOut != null) SaveLoadCompare(index, indexOut, file, offset);

            if (timeOne && index.Textures.Count > 0)
            {
                var candidates = index.Textures.Where(t => t.DataOffset >= 0 && t.DataSize > 0).ToList();
                if (candidates.Count > 0)
                {
                    var largest = candidates.OrderByDescending(t => t.DataSize).First();
                    var smallest = candidates.OrderBy(t => t.DataSize).First();
                    foreach (var e in new[] { largest, smallest })
                    {
                        GC.Collect();
                        sw.Restart();
                        using (var bundle = BundleFile.Open(file, offset, options))
                        {
                            byte[] data = BundleIndex.Extract(bundle, e);
                            Console.WriteLine("  one texture, fresh open: '" + e.Name + "' " + data.Length + " bytes in " + Ms(sw) + " ("
                                + bundle.BlocksUnpacked + " of " + bundle.Blocks.Length + " blocks unpacked, " + bundle.PackedBytesRead + " packed bytes read)");
                        }
                    }
                }
            }
            return 0;
        }

        private static int RunLoose(string file, bool quiet, string indexOut, string extractDir, bool compareFixed, bool forceFixed)
        {
            var sw = Stopwatch.StartNew();
            var index = BundleIndex.BuildLoose(file, forceFixed);
            Console.WriteLine("loose serialized file: " + Path.GetFileName(file) + ", engine " + index.EngineVersion + ", index " + Ms(sw));
            PrintIndex(index, quiet);
            if (compareFixed) CompareIndexes("as read", index, "fixed layout", BundleIndex.BuildLoose(file, true));
            if (extractDir != null)
            {
                Directory.CreateDirectory(extractDir);
                sw.Restart();
                string dir = Path.GetDirectoryName(Path.GetFullPath(file)) ?? "";
                var sources = new Dictionary<string, FileDataSource>(StringComparer.OrdinalIgnoreCase);
                long bytes = 0;
                int n = 0;
                try
                {
                    foreach (var e in index.Textures)
                    {
                        if (e.DataOffset < 0 || e.DataSize <= 0) continue;
                        FileDataSource src;
                        if (!sources.TryGetValue(e.DataFile, out src)) sources[e.DataFile] = src = new FileDataSource(Path.Combine(dir, e.DataFile));
                        byte[] data = BundleIndex.Extract(src, e);
                        File.WriteAllBytes(Path.Combine(extractDir, RawName(e)), data);
                        bytes += data.Length;
                        n++;
                    }
                }
                finally
                {
                    foreach (var s in sources.Values) s.Dispose();
                }
                index.Save(Path.Combine(extractDir, "index.tsv"));
                Console.WriteLine("  extracted " + n + " textures, " + bytes + " bytes, in " + Ms(sw));
            }
            if (indexOut != null) SaveLoadCompare(index, indexOut, file, 0);
            return 0;
        }

        private static void PrintIndex(BundleIndex index, bool quiet)
        {
            if (!quiet)
            {
                Console.WriteLine("  {0,-44} {1,11} {2,-13} {3,4} {4,10} {5,-6} {6,-6} {7}", "name", "size", "format", "mips", "bytes", "where", "colour", "notes");
                foreach (var e in index.Textures.OrderBy(t => t.CabPath, StringComparer.Ordinal).ThenBy(t => t.PathId))
                {
                    var notes = new List<string>();
                    if (e.IsCrunched) notes.Add("crunched");
                    if (e.ImageCount != 1) notes.Add("images=" + e.ImageCount);
                    if (e.Dimension != 2) notes.Add("dimension=" + e.Dimension);
                    if (e.IsReadable) notes.Add("readable");
                    if (e.MipsStripped != 0) notes.Add("mipsStripped=" + e.MipsStripped);
                    if (e.DataOffset < 0) notes.Add("NO DATA");
                    long exp = e.ExpectedSize;
                    if (exp >= 0 && exp != e.DataSize && e.DataSize > 0) notes.Add("size differs from expected " + exp);
                    if (!e.UsedTypeTree) notes.Add("fixed layout");
                    Console.WriteLine("  {0,-44} {1,11} {2,-13} {3,4} {4,10} {5,-6} {6,-6} {7}",
                        Trunc(e.Name, 44), e.Width + "x" + e.Height, e.FormatName, e.MipCount, e.DataSize, e.IsInline ? "inline" : (e.DataSize > 0 ? "stream" : "-"),
                        e.IsLinear ? "linear" : "sRGB", string.Join(", ", notes));
                }
            }
            long total = index.Textures.Sum(t => t.DataSize);
            int inline = index.Textures.Count(t => t.IsInline);
            int noData = index.Textures.Count(t => t.DataOffset < 0);
            int crunched = index.Textures.Count(t => t.IsCrunched);
            int loadable = index.Textures.Count(t => t.IsLoadable);
            int sizeOdd = index.Textures.Count(t => t.ExpectedSize >= 0 && t.DataSize > 0 && t.ExpectedSize != t.DataSize);
            int named = index.Textures.Count(t => !string.IsNullOrEmpty(t.Name));
            int tree = index.Textures.Count(t => t.UsedTypeTree);
            Console.WriteLine("  totals: " + index.Textures.Count + " textures of " + index.ObjectCount + " objects, " + total + " bytes ("
                + (total / 1048576.0).ToString("F1", CultureInfo.InvariantCulture) + " MB); " + inline + " inline, " + (index.Textures.Count - inline - noData)
                + " stream, " + noData + " without data; " + crunched + " crunched; " + loadable + " loadable as raw; " + sizeOdd
                + " with a size other than expected; " + named + " with a name; " + tree + " read through a type tree");
            var formats = index.Textures.GroupBy(t => t.FormatName).OrderByDescending(g => g.Sum(t => t.DataSize))
                .Select(g => g.Key + " x" + g.Count());
            Console.WriteLine("  formats: " + string.Join(", ", formats));
            foreach (string p in index.Problems) Console.WriteLine("  PROBLEM: " + p);
        }

        private static void CompareIndexes(string nameA, BundleIndex a, string nameB, BundleIndex b)
        {
            int diffs = 0;
            if (a.Textures.Count != b.Textures.Count) { Console.WriteLine("  COMPARE: " + nameA + " has " + a.Textures.Count + " textures, " + nameB + " " + b.Textures.Count); diffs++; }
            var map = b.Textures.ToDictionary(t => t.CabPath + "\n" + t.PathId);
            foreach (var x in a.Textures)
            {
                TextureEntry y;
                if (!map.TryGetValue(x.CabPath + "\n" + x.PathId, out y)) { diffs++; Console.WriteLine("  COMPARE: " + x.Name + " missing in " + nameB); continue; }
                if (Line(x) != Line(y)) { diffs++; Console.WriteLine("  COMPARE differs:\n    " + Line(x) + "\n    " + Line(y)); }
            }
            foreach (string p in b.Problems) Console.WriteLine("  PROBLEM (" + nameB + "): " + p);
            Console.WriteLine("  compare " + nameA + " with " + nameB + ": " + a.Textures.Count + " textures, " + diffs + " differences, " + b.Problems.Count + " problems");
        }

        private static string Line(TextureEntry e)
        {
            return string.Join("|", e.Name, e.Width, e.Height, e.Format, e.MipCount, e.ColorSpace, e.ImageCount, e.Dimension, e.IsReadable, e.IsInline,
                e.DataFile, e.DataOffset, e.DataSize, e.StreamPath, e.StreamOffset, e.CompleteImageSize);
        }

        private static void SaveLoadCompare(BundleIndex index, string path, string bundlePath, long offset)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var sw = Stopwatch.StartNew();
            index.Save(path);
            string saveMs = Ms(sw);
            sw.Restart();
            var loaded = BundleIndex.Load(path);
            string loadMs = Ms(sw);
            if (loaded == null) { Console.WriteLine("  CACHE: could not load what was just saved"); return; }
            Console.WriteLine("  cache file: " + new FileInfo(path).Length + " bytes, save " + saveMs + ", load " + loadMs + ", matches the bundle file: " + loaded.Matches(bundlePath, offset));
            CompareIndexes("built", index, "loaded from cache", loaded);
        }

        private static int RunCheck(string python, string script, string file, long offset, string extractDir, bool isBundle)
        {
            if (!isBundle) { Console.WriteLine("  --check is for bundles only"); return 0; }
            if (script == null)
            {
                var d = new DirectoryInfo(AppContext.BaseDirectory);
                while (d != null && script == null)
                {
                    string p = Path.Combine(d.FullName, "tools", "check_unitypy.py");
                    if (File.Exists(p)) script = p;
                    d = d.Parent;
                }
                if (script == null) { Console.WriteLine("  --check: tools/check_unitypy.py not found; give --check-script"); return 1; }
            }
            var psi = new ProcessStartInfo(python) { UseShellExecute = false };
            psi.ArgumentList.Add("-I");
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add(file);
            psi.ArgumentList.Add(offset.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(extractDir);
            try
            {
                GC.Collect();
                using (var p = Process.Start(psi))
                {
                    p.WaitForExit();
                    return p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("  --check: could not run Python (" + ex.Message + ")");
                return 1;
            }
        }

        internal static string RawName(TextureEntry e)
        {
            var sb = new StringBuilder();
            foreach (char c in e.CabPath ?? "") sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '.' || c == '_' ? c : '_');
            return sb + "__" + e.PathId.ToString(CultureInfo.InvariantCulture) + ".raw";
        }

        private static string Trunc(string s, int n)
        {
            if (s == null) return "";
            return s.Length <= n ? s : s.Substring(0, n - 1) + "~";
        }

        private static string Ms(Stopwatch sw)
        {
            return sw.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture) + " ms";
        }
    }
}
