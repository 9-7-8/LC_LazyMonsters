using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using LazyMonsters.BundleReading;

namespace LazyMonsters.OfflineTest
{
    /// <summary>Route 2 without the game: finds the bundle files, then for each bundle name given asks for every
    /// loadable texture the way the mod would and compares what comes back with the reader's own extraction.
    /// The plugins folder is only read; everything written goes to the work folder.</summary>
    internal static class Program
    {
        static int bad;

        static void Check(bool ok, string what) { if (!ok) { bad++; Console.WriteLine("  FAIL: " + what); } }

        static int Main(string[] args)
        {
            if (args.Length < 3) { Console.WriteLine("route2-offline-test <plugins folder> <work folder> <bundle name>..."); return 2; }
            string plugins = args[0], work = args[1];
            Directory.CreateDirectory(work);

            Check(BundleMap.Md4Hex(Encoding.ASCII.GetBytes("abc")) == "a448017aaf21d8525fc10ae87aa6729d", "MD4 of abc");
            Check(BundleMap.Md4Hex(new byte[0]) == "31d6cfe0d16ae931b73c59d7e0c089c0", "MD4 of nothing");
            Check(BundleMap.Md4Hex(Encoding.ASCII.GetBytes("12345678901234567890123456789012345678901234567890123456789012345678901234567890")) == "e33b4ddc9c38f2199c3e7b164fcc0536", "MD4 of 80 digits");

            var files = BundleMap.Scan(plugins, work, Console.WriteLine);
            var again = BundleMap.Scan(plugins, work, Console.WriteLine);
            Check(again.Count == files.Count, "second listing has the same count");
            int cabOk = 0;
            foreach (var f in files) { bool own = false; foreach (string n in f.nodes) if (n.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase)) own = true; if (own) cabOk++; }
            Console.WriteLine($"{cabOk} of {files.Count} bundles hold a CAB- file");

            for (int i = 2; i < args.Length; i++)
            {
                string name = args[i];
                Console.WriteLine("bundle " + name + " (" + BundleMap.CabName(name) + ")");
                var cands = BundleMap.Candidates(files, name);
                Console.WriteLine("  files: " + cands.Count);
                Check(cands.Count == 1, "exactly one file");
                if (cands.Count != 1) continue;
                bool byCab = false; foreach (string n in cands[0].nodes) if (string.Equals(n, BundleMap.CabName(name), StringComparison.OrdinalIgnoreCase)) byCab = true;
                Console.WriteLine("  found by " + (byCab ? "CAB name (MD4 of the bundle name)" : "file name"));

                // what the game would ask for: every loadable texture, by name, size, format and mips
                BundleIndex truth;
                var wants = new List<Want>();
                using (var b = BundleFile.Open(cands[0].path, 0, new BundleOptions { SpillDirectory = Path.Combine(work, "truth-tmp") }))
                {
                    truth = BundleIndex.Build(b);
                    var w1 = NewWork(name, truth);
                    BundleCache.Process(w1, files, work, 4096L * 1048576, Console.WriteLine);
                    Report(w1);
                    int expected = 0; foreach (var x in w1.wants) if (x.state == WantState.Matched) expected++;
                    Check(w1.matched == expected && expected > 0, "matched count");
                    long bytes = 0; int same = 0;
                    var sw = Stopwatch.StartNew();
                    foreach (var x in w1.wants)
                    {
                        if (x.state != WantState.Matched) continue;
                        var mine = new byte[x.entry.DataSize];
                        w1.source.Read(x.entry, mine);
                        TextureEntry t = null;
                        foreach (var te in truth.Textures) if (te.PathId == x.entry.PathId && te.CabPath == x.entry.CabPath) t = te;
                        byte[] theirs = BundleIndex.Extract(b, t);
                        bool eq = mine.Length == theirs.Length;
                        for (int k = 0; eq && k < mine.Length; k++) if (mine[k] != theirs[k]) eq = false;
                        if (eq) same++; else Check(false, "bytes of " + x.name);
                        bytes += mine.Length;
                    }
                    w1.source.Close();
                    Console.WriteLine($"  {same} of {expected} textures byte for byte equal to the reader's extraction, {bytes} bytes ({sw.Elapsed.TotalSeconds:0.00} s with the comparison)");

                    // a second time: everything must come from the cache
                    var w2 = NewWork(name, truth);
                    BundleCache.Process(w2, files, work, 4096L * 1048576, Console.WriteLine);
                    Report(w2);
                    Check(w2.matched == expected, "second time: same matches");
                    Check(!w2.unpacked, "second time: nothing unpacked");

                    // a cache with no room: an LZMA bundle is skipped, others do not care
                    string small = Path.Combine(work, "small-" + i);
                    var w3 = NewWork(name, truth);
                    BundleCache.Process(w3, files, small, 0, Console.WriteLine);
                    Report(w3);
                    if (w1.source.lzma) Check(w3.matched == 0 && w3.note != null && w3.note.StartsWith("skipped"), "no room: skipped");
                    else Check(w3.matched == expected, "no room: not needed");
                }
            }
            Console.WriteLine(bad == 0 ? "ALL OK" : bad + " FAILED");
            return bad == 0 ? 0 : 1;
        }

        static BundleWork NewWork(string name, BundleIndex truth)
        {
            var w = new BundleWork { bundleName = name };
            foreach (var te in truth.Textures) w.wants.Add(new Want { tag = te, name = te.Name, width = te.Width, height = te.Height, format = te.Format, mips = te.MipCount });
            return w;
        }

        static void Report(BundleWork w)
        {
            var c = new Dictionary<WantState, int>();
            foreach (var x in w.wants) { c.TryGetValue(x.state, out int n); c[x.state] = n + 1; }
            var sb = new StringBuilder();
            foreach (var kv in c) sb.Append(kv.Key).Append(' ').Append(kv.Value).Append("  ");
            Console.WriteLine($"  process: {w.matched} readable of {w.wants.Count} in {w.seconds:0.00} s; {sb}" + (w.source != null ? (w.source.lzma ? "LZMA cache" : "direct") : "no source") + (w.unpacked ? ", unpacked" : "") + (w.note != null ? "; " + w.note : ""));
        }
    }
}
