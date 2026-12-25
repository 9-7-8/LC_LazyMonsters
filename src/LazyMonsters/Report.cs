using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;

namespace LazyMonsters
{
    /// <summary>Writes BepInEx/LazyMonsters/monsters.tsv: one row per monster, then one row per moon.</summary>
    internal static class Report
    {
        internal static string FilePath => Path.Combine(Paths.BepInExRootPath, "LazyMonsters", "monsters.tsv");

        static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);
        static string Clean(string s) => string.IsNullOrEmpty(s) ? "" : s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');

        /// <summary>named: at least one texture can be reloaded by name (route 1). file: none by name, but at least one
        /// was found in the bundle's file and can be read from it (route 2; "Use bundle files" on). named+file: both.
        /// unnamed: its bundle is open but neither works. bundle unclear: several open bundles list a prefab of that
        /// name and none of its textures settled which. bundle closed: no open bundle lists its prefab. game: the
        /// monster runs on one of the game's own classes and no bundle was proved to hold it, so it is most likely the
        /// game's own monster.</summary>
        internal static string Route(Monster m, int named, int byFile)
        {
            if (named > 0) return byFile > 0 ? "named+file" : "named";
            if (byFile > 0) return "file";
            if (m.bundleName != null) return "unnamed";
            if (m.vanillaClass) return "game";
            return m.candidates > 1 ? "bundle unclear" : "bundle closed";
        }

        internal static void Write(ScanResult r, Func<Monster, bool> allowed)
        {
            var sb = new StringBuilder();
            sb.Append("monster\tenemy type\tmod\tbundle\troute\tmay be freed (settings)\tmaterials\ttextures\thollow set textures\thollow set MB\tnamed textures\tnamed MB\tkept textures\tkept MB\tshared with another monster MB\tmoons\tkept because\tfile textures\tfile MB\tfile ambiguous textures\n");
            var moons = MoonsOf(r);
            long allNamed = 0, allHollow = 0, allKept = 0, allFile = 0;
            var counted = new HashSet<TexEntry>();
            foreach (var m in r.monsters)
            {
                int hollowN = 0, namedN = 0, keptN = 0, fileN = 0, ambN = 0; long hollowB = 0, namedB = 0, keptB = 0, sharedB = 0, fileB = 0; string because = null;
                foreach (var e in m.textures)
                {
                    if (e.InHollowSet)
                    {
                        hollowN++; hollowB += e.bytes;
                        if (e.Named) { namedN++; namedB += e.bytes; }
                        else if (e.ByFile) { fileN++; fileB += e.bytes; }
                        else if (e.fileAmbiguous) ambN++;
                        if (e.owners.Count > 1) sharedB += e.bytes;
                    }
                    else
                    {
                        keptN++; keptB += e.bytes;
                        if (because == null) because = e.external ? "used by material " + e.externalBy : e.runtime ? "made at run time (" + e.name + ")" : "not a 2D texture (" + e.name + ")";
                    }
                    if (counted.Add(e))
                    {
                        if (e.InHollowSet) { allHollow += e.bytes; if (e.Named) allNamed += e.bytes; else if (e.ByFile) allFile += e.bytes; } else allKept += e.bytes;
                    }
                }
                moons.TryGetValue(m, out int moonCount);
                sb.Append(Clean(m.name)).Append('\t').Append(Clean(m.asset)).Append('\t').Append(Clean(m.mod)).Append('\t').Append(Clean(m.bundleName)).Append('\t')
                  .Append(Route(m, namedN, fileN)).Append('\t').Append(allowed(m) ? "yes" : "no").Append('\t')
                  .Append(m.materials.Count).Append('\t').Append(m.textures.Count).Append('\t')
                  .Append(hollowN).Append('\t').Append(Mb(hollowB)).Append('\t').Append(namedN).Append('\t').Append(Mb(namedB)).Append('\t')
                  .Append(keptN).Append('\t').Append(Mb(keptB)).Append('\t').Append(Mb(sharedB)).Append('\t').Append(moonCount).Append('\t').Append(Clean(because)).Append('\t')
                  .Append(fileN).Append('\t').Append(Mb(fileB)).Append('\t').Append(ambN).Append('\n');
            }

            sb.Append('\n');
            sb.Append("moon\tmonsters with a spawn chance\thollow set MB of those\tnamed MB of those (loaded at landing)\tnamed MB of all monsters\tnamed MB not loaded on this moon\n");
            var sor = StartOfRound.Instance;
            if (sor != null && sor.levels != null)
                foreach (var lv in sor.levels)
                {
                    if (lv == null) continue;
                    try
                    {
                        var here = new HashSet<Monster>();
                        Collect(r, lv.Enemies, here); Collect(r, lv.OutsideEnemies, here); Collect(r, lv.DaytimeEnemies, here);
                        var tex = new HashSet<TexEntry>(); long h = 0, n = 0;
                        foreach (var m in here) foreach (var e in m.textures)
                            if (e.InHollowSet && tex.Add(e)) { h += e.bytes; if (e.Named) n += e.bytes; }
                        sb.Append(Clean(lv.PlanetName)).Append('\t').Append(here.Count).Append('\t').Append(Mb(h)).Append('\t').Append(Mb(n)).Append('\t')
                          .Append(Mb(allNamed)).Append('\t').Append(Mb(allNamed - n)).Append('\n');
                    }
                    catch (Exception e) { Plugin.Log.LogWarning("Report: a moon was skipped: " + e.Message); }
                }

            sb.Append('\n');
            sb.Append("total\tmonsters\thollow set MB\tnamed MB\tkept MB\tmaterials checked\tbundles open\tbundles searched\tLoadAsset calls\tLoadAsset seconds\ttextures the scan loaded\tMB the scan loaded\tscan seconds\tfile MB\tno route MB\tbundle files\tbundles with file textures\tfile textures\tfile ambiguous\tfile not found\tfile format not loadable\tfile no cache data\tfile indexing seconds\tcommit before scan MB\tcommit after scan MB\tcommit change MB\tscan seconds start to end\tbundles listed this scan\tbundles too new\tnames known from before\tnames not asked again\tnames left for next scan\tslowest LoadAsset ms\n");
            sb.Append("total\t").Append(r.monsters.Count).Append('\t').Append(Mb(allHollow)).Append('\t').Append(Mb(allNamed)).Append('\t').Append(Mb(allKept)).Append('\t')
              .Append(r.materialsSwept).Append('\t').Append(r.bundlesSeen).Append('\t').Append(r.bundlesSearched).Append('\t').Append(r.loadAssetCalls).Append('\t')
              .Append(r.loadAssetSeconds.ToString("0.00", CultureInfo.InvariantCulture)).Append('\t').Append(r.newlyLoaded).Append('\t').Append(Mb(r.newlyLoadedBytes)).Append('\t')
              .Append(r.workSeconds.ToString("0.00", CultureInfo.InvariantCulture)).Append('\t')
              .Append(Mb(allFile)).Append('\t').Append(Mb(allHollow - allNamed - allFile)).Append('\t').Append(r.fileState).Append('\t').Append(r.fileBundles).Append('\t')
              .Append(r.fileBound).Append('\t').Append(r.fileAmbiguous).Append('\t').Append(r.fileMissing).Append('\t').Append(r.fileNotLoadable).Append('\t').Append(r.fileNoData).Append('\t')
              .Append(r.fileSeconds.ToString("0.00", CultureInfo.InvariantCulture)).Append('\t')
              .Append(Memory.Mb(r.commitBefore)).Append('\t').Append(Memory.Mb(r.commitAfter)).Append('\t')
              .Append(r.commitBefore < 0 || r.commitAfter < 0 ? "n/a" : ((r.commitAfter - r.commitBefore) / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture)).Append('\t')
              .Append(r.wallSeconds.ToString("0.00", CultureInfo.InvariantCulture)).Append('\t').Append(r.bundlesListed).Append('\t').Append(r.bundlesTooNew).Append('\t')
              .Append(r.loadAssetKnown).Append('\t').Append(r.loadAssetSkipped).Append('\t').Append(r.loadAssetNotAsked).Append('\t')
              .Append(r.loadAssetWorstMs.ToString("0", CultureInfo.InvariantCulture)).Append('\n');

            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, sb.ToString());
            Plugin.Log.LogInfo($"Scan: {r.monsters.Count} monsters, hollow set {Mb(allHollow)} MB, of it {Mb(allNamed)} MB loadable by name" +
                (r.fileState == "off" ? "" : r.fileState == "done" ? $" and {Mb(allFile)} MB from bundle files" : $" (bundle files: {r.fileState})") + $", {Mb(allKept)} MB shared or kept. " +
                $"{r.bundlesSearched} of {r.bundlesSeen} open bundles hold a monster by name, {r.loadAssetCalls} LoadAsset calls (single images only) in {r.loadAssetSeconds:0.00} s, slowest {r.loadAssetWorstMs:0} ms" +
                (r.loadAssetCalls > 0 ? (r.newlyLoaded > 0 ? $", which loaded {r.newlyLoaded} textures that were not in memory ({Mb(r.newlyLoadedBytes)} MB)" : ", which loaded nothing that was not in memory") : "") +
                (r.loadAssetKnown + r.loadAssetSkipped > 0 ? $"; {r.loadAssetKnown} names known from an earlier scan, {r.loadAssetSkipped} not asked again" : "") +
                (r.loadStopped ? $"; the calls were stopped after a slow one, {r.loadAssetNotAsked} names left for the next scan" : "") +
                (r.bundlesTooNew > 0 ? $"; {r.bundlesTooNew} bundles were opened in the last seconds and left alone" : "") +
                $"; {r.workSeconds:0.00} s of work over {r.wallSeconds:0.0} s. Process commit {Memory.Mb(r.commitBefore)} MB just before the scan, {Memory.Mb(r.commitAfter)} MB just after. Report: BepInEx/LazyMonsters/monsters.tsv");
        }

        static void Collect(ScanResult r, List<SpawnableEnemyWithRarity> list, HashSet<Monster> into)
        {
            if (list == null) return;
            foreach (var s in list)
                if (s != null && s.enemyType != null && s.rarity > 0 && r.byType.TryGetValue(s.enemyType.GetInstanceID(), out var m)) into.Add(m);
        }

        /// <summary>On how many moons each monster has a spawn chance above zero.</summary>
        static Dictionary<Monster, int> MoonsOf(ScanResult r)
        {
            var d = new Dictionary<Monster, int>();
            var sor = StartOfRound.Instance;
            if (sor == null || sor.levels == null) return d;
            foreach (var lv in sor.levels)
            {
                if (lv == null) continue;
                var here = new HashSet<Monster>();
                Collect(r, lv.Enemies, here); Collect(r, lv.OutsideEnemies, here); Collect(r, lv.DaytimeEnemies, here);
                foreach (var m in here) { d.TryGetValue(m, out int c); d[m] = c + 1; }
            }
            return d;
        }
    }
}
