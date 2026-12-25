using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Profiling;

namespace LazyMonsters
{
    /// <summary>One place a texture is used: a material and one of its texture properties.</summary>
    internal struct Slot
    {
        public Material mat; public int prop;
        /// <summary>Not one of the monster's own materials: a left-over copy of one (see Hollow.FreePass). Dropped when the copy is gone.</summary>
        public bool adopted;
    }

    /// <summary>One texture found in a monster's materials.</summary>
    internal sealed class TexEntry
    {
        public Texture tex;            // the object the materials use now (a new one after each reload)
        public int id;                 // its instance ID
        public string name;
        public long bytes;
        public bool isTex2D;           // only Texture2D can be reloaded by name
        public bool runtime;           // made at run time (negative instance ID): kept
        public bool external;          // a material that is not a monster's uses it too: kept
        public string externalBy;
        public AssetBundle bundle;     // route 1: where it can be loaded from by name
        public string bundleName, assetName;
        public bool hollow;            // freed right now
        public bool failed;            // could not be brought back; never tried again, never freed again
        public bool queued;
        public FileTex file;           // route 2: where its bytes are in the bundle file (null: not found there)
        public bool fileAmbiguous;     // route 2: more than one texture fits; left alone
        public readonly List<Slot> slots = new List<Slot>();
        public readonly HashSet<long> slotKeys = new HashSet<long>();
        public readonly List<Monster> owners = new List<Monster>();

        /// <summary>The design's hollow set: what is left after the keep set.</summary>
        public bool InHollowSet => isTex2D && !runtime && !external;
        public bool Named => assetName != null;
        /// <summary>Route 2 is how this one comes back: no asset name, but its bytes were found in the bundle file.</summary>
        public bool ByFile => assetName == null && file != null;
        public bool CanFree => InHollowSet && (Named || ByFile) && !failed;
    }

    internal sealed class Monster
    {
        public EnemyType type;
        public int typeId;
        public string name, asset, mod, bundleName;
        public AssetBundle bundle;                  // the open bundle it is in (route 2 looks for this bundle's file)
        public bool bundleSure;                     // one of its textures is that bundle's very object; false: by asset names only
        public int candidates;                      // open bundles that list a prefab with its prefab's name
        public bool vanillaClass, hasNest, everHollow;
        public string why;                          // why it was last asked for (for the log)
        public double accMs; public long accBytes; public int accCount, accByFile, accSameId, accNewId;
        public bool idLogged;
        public readonly List<Material> materials = new List<Material>();
        public readonly HashSet<int> materialIds = new HashSet<int>();
        public readonly HashSet<int> prefabRenderers = new HashSet<int>();
        public readonly HashSet<int> prefabObjects = new HashSet<int>();
        public readonly List<TexEntry> textures = new List<TexEntry>();

        public bool AnyHollow { get { for (int i = 0; i < textures.Count; i++) if (textures[i].hollow && !textures[i].failed) return true; return false; } }
        public bool AnyHollowAtAll { get { for (int i = 0; i < textures.Count; i++) if (textures[i].hollow) return true; return false; } }
    }

    internal sealed class ScanResult
    {
        public readonly List<Monster> monsters = new List<Monster>();
        public readonly Dictionary<int, Monster> byType = new Dictionary<int, Monster>();
        public readonly Dictionary<int, TexEntry> byTexture = new Dictionary<int, TexEntry>();
        public readonly HashSet<int> monsterMaterials = new HashSet<int>();
        public readonly HashSet<int> prefabRenderers = new HashSet<int>();
        public readonly Dictionary<int, string> materialsUsedElsewhere = new Dictionary<int, string>();
        public int renderersSwept;
        public int materialsSwept, bundlesSeen, bundlesSearched, loadAssetCalls, newlyLoaded;
        public long newlyLoadedBytes;
        public double loadAssetSeconds, workSeconds;
        public int bundlesListed;          // bundles whose asset names were asked for in this scan (the others were remembered)
        public int bundlesTooNew;          // open for less than a few seconds: not touched by this scan
        public int loadAssetKnown;         // names answered from an earlier scan's LoadAsset, found again without a call
        public int loadAssetSkipped;       // names an earlier scan asked that did not fit: not asked again
        public int loadAssetNotAsked;      // names left for the next scan because a call was slow
        public int loadErrors;
        public double loadAssetWorstMs;
        public bool loadStopped;
        public long commitBefore = -1, commitAfter = -1;   // the process's private bytes just before and just after the scan
        public double wallSeconds;
        // route 2 (filled in by Route2 after the scan, as the background indexing finishes)
        public string fileState = "off";            // off / indexing / done / failed
        public int fileBound, fileBundles, fileAmbiguous, fileMissing, fileNotLoadable, fileNoData;
        public double fileSeconds;
    }

    /// <summary>Step 1 of the design: which textures belong to which monster, which of them are shared with something
    /// else (the keep set), and which can be loaded by name from an open bundle (route 1). Changes nothing in the game
    /// except what bundle.LoadAsset&lt;Texture2D&gt; of a single image does (see <see cref="Ask"/>): the scan never loads a
    /// prefab or anything that has dependencies. Spread over frames, <see cref="SliceMs"/> of work per frame.</summary>
    internal static class Scanner
    {
        const long SliceMs = 8;   // work per frame before the scan lets the game draw

        internal static bool Running;
        /// <summary>The finished scan, or null when it failed. Read by the caller after the coroutine ends.</summary>
        internal static ScanResult Last;

        internal static IEnumerator Run()
        {
            Running = true; Last = null;
            var r = new ScanResult();
            r.commitBefore = Memory.PrivateBytes();
            var work = new Stopwatch(); var slice = Stopwatch.StartNew(); var wall = Stopwatch.StartNew();
            bool ok = true;

            // 1. every EnemyType the game knows
            List<EnemyType> types = null;
            work.Start();
            try { types = Gather(); } catch (Exception e) { Plugin.Log.LogWarning("Scan: could not list the monsters, nothing is done. " + e.Message); ok = false; }
            work.Stop();
            if (!ok) { Running = false; yield break; }

            // 2. their materials and texture slots
            foreach (var t in types)
            {
                work.Start();
                try { AddMonster(r, t); }
                catch (Exception e) { Plugin.Log.LogWarning("Scan: " + SafeName(t) + " is left alone: " + e.Message); }
                work.Stop();
                if (slice.ElapsedMilliseconds > SliceMs) { yield return null; slice.Restart(); }
            }

            // 3. the keep set: any other material that uses one of those textures
            Material[] all = null;
            work.Start();
            try { all = Resources.FindObjectsOfTypeAll<Material>(); }
            catch (Exception e) { Plugin.Log.LogWarning("Scan: could not list the materials, nothing is done. " + e.Message); ok = false; }
            work.Stop();
            if (!ok) { Running = false; yield break; }
            yield return null; slice.Restart();
            for (int i = 0; i < all.Length; i++)
            {
                work.Start();
                try { Sweep(r, all[i]); } catch { }
                work.Stop();
                if ((i & 63) == 0 && slice.ElapsedMilliseconds > SliceMs) { yield return null; slice.Restart(); }
            }

            // 3b. the keep set, second half: a monster's material that something else is drawn with too (an item, a plush,
            // a prop: any renderer in memory, prefabs included, that is not part of a monster's prefab). Its textures are kept.
            Renderer[] rends = null;
            work.Start();
            try { rends = Resources.FindObjectsOfTypeAll<Renderer>(); }
            catch (Exception e) { Plugin.Log.LogWarning("Scan: could not list the renderers, nothing is done. " + e.Message); ok = false; }
            work.Stop();
            if (!ok) { Running = false; yield break; }
            yield return null; slice.Restart();
            var shared = new List<Material>();
            for (int i = 0; i < rends.Length; i++)
            {
                work.Start();
                try { SweepRenderer(r, rends[i], shared); } catch { }
                work.Stop();
                if ((i & 63) == 0 && slice.ElapsedMilliseconds > SliceMs) { yield return null; slice.Restart(); }
            }
            work.Start();
            try
            {
                if (r.materialsUsedElsewhere.Count > 0)
                    foreach (var e in r.byTexture.Values)
                    {
                        if (e.external) continue;
                        foreach (var s in e.slots)
                            if (s.mat != null && r.materialsUsedElsewhere.TryGetValue(s.mat.GetInstanceID(), out string by)) { e.external = true; e.externalBy = s.mat.name + " (also on " + by + ")"; break; }
                    }
            }
            catch (Exception e) { Plugin.Log.LogWarning("Scan: could not finish the keep set, nothing is done. " + e.Message); ok = false; }
            work.Stop();
            if (!ok) { Running = false; yield break; }

            // 4. route 1: which of the remaining textures an open bundle lists by name. Names first (strings only, nothing
            // is loaded), then LoadAsset for single images only (see the notes above LookAt and Ask).
            var wanted = new Dictionary<string, List<TexEntry>>(StringComparer.OrdinalIgnoreCase);
            var prefabNames = new Dictionary<string, List<Monster>>(StringComparer.OrdinalIgnoreCase);
            var typeNames = new Dictionary<string, List<Monster>>(StringComparer.OrdinalIgnoreCase);
            var cands = new Dictionary<Monster, List<Cand>>();
            var wide = new List<Cand>();
            bool everywhere = Plugin.SearchEveryBundle.Value;
            List<AssetBundle> bundles = null;
            work.Start();
            try
            {
                foreach (var e in r.byTexture.Values)
                {
                    if (!e.InHollowSet || string.IsNullOrEmpty(e.name)) continue;
                    if (!wanted.TryGetValue(e.name, out var l)) wanted[e.name] = l = new List<TexEntry>();
                    l.Add(e);
                }
                foreach (var m in r.monsters)
                {
                    if (!string.IsNullOrEmpty(m.asset))
                    {
                        if (!typeNames.TryGetValue(m.asset, out var tl)) typeNames[m.asset] = tl = new List<Monster>();
                        tl.Add(m);
                    }
                    if (m.type.enemyPrefab == null) continue;
                    string n = m.type.enemyPrefab.name;
                    if (string.IsNullOrEmpty(n)) continue;
                    if (!prefabNames.TryGetValue(n, out var l)) prefabNames[n] = l = new List<Monster>();
                    l.Add(m);
                }
                CheckInterest(prefabNames, typeNames);
                NoteBundles();
                bundles = new List<AssetBundle>(AssetBundle.GetAllLoadedAssetBundles());
            }
            catch (Exception e) { Plugin.Log.LogWarning("Scan: could not list the open bundles; no monster can be freed. " + e.Message); bundles = null; }
            work.Stop();
            if (bundles != null)
            {
                yield return null; slice.Restart();
                float now = Time.realtimeSinceStartup;
                foreach (var b in bundles)
                {
                    work.Start();
                    try { LookAt(r, b, now, prefabNames, typeNames, everywhere, cands, wide); }
                    catch (Exception e) { Plugin.Log.LogWarning("Scan: a bundle was skipped: " + e.Message); }
                    work.Stop();
                    if (slice.ElapsedMilliseconds > SliceMs) { yield return null; slice.Restart(); }
                }

                List<Call> plan = null;
                work.Start();
                try { plan = MakePlan(cands, wide, wanted, everywhere); }
                catch (Exception e) { Plugin.Log.LogWarning("Scan: could not match the texture names; no monster can be freed by name. " + e.Message); }
                work.Stop();
                if (plan != null)
                {
                    HashSet<int> before = null; bool snapped = false;
                    for (int i = 0; i < plan.Count; i++)
                    {
                        bool pause = false;
                        work.Start();
                        try
                        {
                            if (NeedsCall(r, plan[i], cands))
                            {
                                if (!snapped)
                                {
                                    // only now, and only if at least one LoadAsset is really made: what is in memory before
                                    // the first call, so anything a call loads can be counted
                                    snapped = true; pause = true;
                                    try
                                    {
                                        before = new HashSet<int>();
                                        foreach (var t in Resources.FindObjectsOfTypeAll<Texture2D>()) if (t != null) before.Add(t.GetInstanceID());
                                    }
                                    catch { before = null; }
                                }
                                Ask(r, plan[i], before, cands);
                            }
                        }
                        catch (Exception e) { r.loadErrors++; Plugin.Log.LogDebug("Scan: " + plan[i].path + " was skipped: " + e.Message); }
                        work.Stop();
                        if (pause || slice.ElapsedMilliseconds > SliceMs) { yield return null; slice.Restart(); }
                    }
                    work.Start();
                    try { Decide(cands); }
                    catch (Exception e) { Plugin.Log.LogWarning("Scan: could not tell which bundle each monster is in. " + e.Message); }
                    work.Stop();
                }
            }

            r.workSeconds = work.Elapsed.TotalSeconds;
            r.commitAfter = Memory.PrivateBytes();
            r.wallSeconds = wall.Elapsed.TotalSeconds;
            Last = r;
            Running = false;
        }

        static string SafeName(EnemyType t) { try { return t != null ? (string.IsNullOrWhiteSpace(t.enemyName) ? t.name : t.enemyName) : "a monster"; } catch { return "a monster"; } }

        /// <summary>All moons' three lists plus every EnemyType in memory (monsters registered but on no moon).</summary>
        static List<EnemyType> Gather()
        {
            var seen = new HashSet<int>(); var list = new List<EnemyType>();
            void Add(EnemyType t) { if (t != null && seen.Add(t.GetInstanceID())) list.Add(t); }
            void AddList(List<SpawnableEnemyWithRarity> l) { if (l == null) return; foreach (var s in l) if (s != null) Add(s.enemyType); }
            var sor = StartOfRound.Instance;
            if (sor != null && sor.levels != null)
                foreach (var lv in sor.levels)
                {
                    if (lv == null) continue;
                    AddList(lv.Enemies); AddList(lv.OutsideEnemies); AddList(lv.DaytimeEnemies);
                }
            foreach (var t in Resources.FindObjectsOfTypeAll<EnemyType>()) Add(t);
            return list;
        }

        static void AddMonster(ScanResult r, EnemyType t)
        {
            var m = new Monster { type = t, typeId = t.GetInstanceID(), asset = t.name, name = string.IsNullOrWhiteSpace(t.enemyName) ? t.name : t.enemyName, hasNest = t.nestSpawnPrefab != null };
            if (t.enemyPrefab != null)
            {
                var ai = t.enemyPrefab.GetComponentInChildren<EnemyAI>(true);
                if (ai != null) { m.mod = ai.GetType().Assembly.GetName().Name; m.vanillaClass = m.mod == "Assembly-CSharp"; }
            }
            AddPrefab(r, m, t.enemyPrefab);
            AddPrefab(r, m, t.nestSpawnPrefab);
            r.monsters.Add(m);
            r.byType[m.typeId] = m;
        }

        static void AddPrefab(ScanResult r, Monster m, GameObject prefab)
        {
            if (prefab == null) return;
            m.prefabObjects.Add(prefab.GetInstanceID());
            // every Renderer: mesh, skinned mesh, particle (its trail material is in sharedMaterials too), line, trail
            foreach (var rend in prefab.GetComponentsInChildren<Renderer>(true))
            {
                if (rend == null) continue;
                m.prefabRenderers.Add(rend.GetInstanceID());
                r.prefabRenderers.Add(rend.GetInstanceID());
                foreach (var mat in rend.sharedMaterials)
                {
                    if (mat == null || !m.materialIds.Add(mat.GetInstanceID())) continue;
                    m.materials.Add(mat);
                    r.monsterMaterials.Add(mat.GetInstanceID());
                    foreach (int prop in TexProps(mat))
                    {
                        var tex = mat.GetTexture(prop);
                        if (tex == null) continue;
                        int id = tex.GetInstanceID();
                        if (!r.byTexture.TryGetValue(id, out var e))
                        {
                            e = new TexEntry { tex = tex, id = id, name = tex.name, isTex2D = tex is Texture2D, runtime = id < 0 };
                            try { e.bytes = Memory.TextureBytes(tex); } catch { }
                            r.byTexture[id] = e;
                        }
                        long key = ((long)mat.GetInstanceID() << 32) | (uint)prop;
                        if (e.slotKeys.Add(key)) e.slots.Add(new Slot { mat = mat, prop = prop });
                        if (!e.owners.Contains(m)) { e.owners.Add(m); m.textures.Add(e); }
                    }
                }
            }
        }

        /// <summary>A material that is not a monster's: every monster texture it uses goes to the keep set.</summary>
        static void Sweep(ScanResult r, Material mat)
        {
            if (mat == null || r.monsterMaterials.Contains(mat.GetInstanceID())) return;
            r.materialsSwept++;
            foreach (int prop in TexProps(mat))
            {
                var tex = mat.GetTexture(prop);
                if (tex == null) continue;
                if (r.byTexture.TryGetValue(tex.GetInstanceID(), out var e) && !e.external) { e.external = true; e.externalBy = mat.name; }
            }
        }

        static void SweepRenderer(ScanResult r, Renderer rend, List<Material> mats)
        {
            if (rend == null || r.prefabRenderers.Contains(rend.GetInstanceID())) return;
            r.renderersSwept++;
            rend.GetSharedMaterials(mats);
            for (int i = 0; i < mats.Count; i++)
            {
                var mat = mats[i];
                if (mat == null) continue;
                int id = mat.GetInstanceID();
                if (r.monsterMaterials.Contains(id) && !r.materialsUsedElsewhere.ContainsKey(id)) r.materialsUsedElsewhere[id] = rend.name;
            }
        }

        // ---------------------------------------------------------------- texture properties

        static readonly Dictionary<int, int[]> shaderTex = new Dictionary<int, int[]>();
        static readonly int[] NoProps = new int[0];

        /// <summary>The texture properties of a material's shader, remembered per shader (one list for all materials of
        /// that shader, no array and no shader-name string per material). Unity's own internal shaders ("Hidden/...") give
        /// an empty list: some of their materials lack a texture their shader declares, and asking for it logs an error
        /// (seen in the first game run, 2026-12-24). No monster uses those shaders.
        /// A texture left in a material from an earlier shader is not looked at; it is not drawn either.</summary>
        internal static int[] TexProps(Material mat)
        {
            var sh = mat.shader;
            if (sh == null) return NoProps;
            int id = sh.GetInstanceID();
            if (shaderTex.TryGetValue(id, out var a)) return a;
            var l = new List<int>();
            try
            {
                int n = sh.name.StartsWith("Hidden/", System.StringComparison.Ordinal) ? 0 : sh.GetPropertyCount();
                for (int i = 0; i < n; i++)
                    if (sh.GetPropertyType(i) == UnityEngine.Rendering.ShaderPropertyType.Texture) l.Add(sh.GetPropertyNameId(i));
            }
            catch { }
            a = l.Count == 0 ? NoProps : l.ToArray();
            shaderTex[id] = a;
            return a;
        }

        // ---------------------------------------------------------------- bundles (route 1)

        const float MinBundleAge = 5f;      // seconds a bundle must have been open before the scan asks it anything
        const long SlowCallMs = 250;        // one LoadAsset that takes longer ends the LoadAsset calls of this scan

        /// <summary>One open bundle that lists a prefab named like a monster's prefab.</summary>
        sealed class Cand { public AssetBundle b; public string[] names; public bool asset; }
        /// <summary>One LoadAsset the scan may make: an image in a bundle whose file name is the name of a texture looked for.</summary>
        struct Call { public Monster m; public Cand c; public string path; public List<TexEntry> es; }

        static readonly string[] ImageExts = { ".png", ".jpg", ".jpeg", ".tga", ".psd", ".tif", ".tiff", ".bmp", ".exr", ".hdr" };
        static readonly Dictionary<int, float> bundleSeen = new Dictionary<int, float>();       // bundle -> when this mod first saw it open
        static readonly Dictionary<int, string[]> namesCache = new Dictionary<int, string[]>();  // bundles that hold a monster: their asset names
        static readonly HashSet<int> boring = new HashSet<int>();                                // bundles that hold no monster: not listed again
        /// <summary>Every LoadAsset the scan ever made: "bundle|path" -> the instance ID it returned (0: nothing).
        /// A name is never asked twice in a session; a later scan uses the remembered answer.</summary>
        static readonly Dictionary<string, int> memo = new Dictionary<string, int>();
        static int interest;

        static string Key(AssetBundle b, string path) { return b.GetInstanceID().ToString() + "|" + path; }

        /// <summary>After a texture was brought back by name: the bundle's object for that name may have a new instance ID.</summary>
        internal static void Remember(AssetBundle b, string path, int id)
        {
            try { if (b != null && path != null) memo[Key(b, path)] = id; } catch { }
        }

        /// <summary>Notes which bundles are open now. A bundle the scan has not seen open for a few seconds is not asked
        /// anything by that scan (it may still be loading).</summary>
        internal static void NoteBundles()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                foreach (var b in AssetBundle.GetAllLoadedAssetBundles())
                {
                    if (b == null) continue;
                    int id = b.GetInstanceID();
                    if (!bundleSeen.ContainsKey(id)) bundleSeen[id] = now;
                }
            }
            catch { }
        }

        /// <summary>The remembered "holds no monster" answers are only good for the same set of monster names.</summary>
        static void CheckInterest(Dictionary<string, List<Monster>> prefabNames, Dictionary<string, List<Monster>> typeNames)
        {
            int h = prefabNames.Count * 31 + typeNames.Count;
            unchecked
            {
                foreach (string k in prefabNames.Keys) h += StringComparer.OrdinalIgnoreCase.GetHashCode(k);
                foreach (string k in typeNames.Keys) h += 7 * StringComparer.OrdinalIgnoreCase.GetHashCode(k);
            }
            if (h == interest) return;
            interest = h; boring.Clear(); namesCache.Clear();
        }

        /// <summary>The file name without folder and extension, cut by hand (System.IO.Path throws on some characters).</summary>
        static string FileOf(string path)
        {
            int slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
            int dot = path.LastIndexOf('.');
            return dot > slash ? path.Substring(slash + 1, dot - slash - 1) : path.Substring(slash + 1);
        }

        static bool IsImage(string path)
        {
            for (int i = 0; i < ImageExts.Length; i++) if (path.EndsWith(ImageExts[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>One open bundle, by its list of asset names only: nothing is loaded here. A bundle is a monster's
        /// candidate when it lists a .prefab whose file name is the name of the monster's prefab; "asset" says it also
        /// lists an .asset named like the monster's EnemyType. Bundles that hold no monster are remembered and not
        /// listed again by later scans.</summary>
        static void LookAt(ScanResult r, AssetBundle b, float now, Dictionary<string, List<Monster>> prefabNames,
            Dictionary<string, List<Monster>> typeNames, bool everywhere, Dictionary<Monster, List<Cand>> cands, List<Cand> wide)
        {
            if (b == null) return;
            int id = b.GetInstanceID();
            r.bundlesSeen++;
            if (!bundleSeen.TryGetValue(id, out float seen) || now - seen < MinBundleAge) { r.bundlesTooNew++; return; }
            if (!everywhere && boring.Contains(id)) return;
            if (b.isStreamedSceneAssetBundle) { boring.Add(id); return; }
            if (!namesCache.TryGetValue(id, out string[] names)) { names = b.GetAllAssetNames(); r.bundlesListed++; }
            if (names == null || names.Length == 0) { boring.Add(id); return; }
            HashSet<Monster> byPrefab = null, byAsset = null;
            foreach (string n in names)
            {
                if (string.IsNullOrEmpty(n)) continue;
                if (n.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    if (prefabNames.TryGetValue(FileOf(n), out var ms)) { if (byPrefab == null) byPrefab = new HashSet<Monster>(); byPrefab.UnionWith(ms); }
                }
                else if (n.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                {
                    if (typeNames.TryGetValue(FileOf(n), out var ms)) { if (byAsset == null) byAsset = new HashSet<Monster>(); byAsset.UnionWith(ms); }
                }
            }
            if (byPrefab != null)
            {
                namesCache[id] = names; r.bundlesSearched++;
                foreach (var m in byPrefab)
                {
                    if (!cands.TryGetValue(m, out var l)) cands[m] = l = new List<Cand>();
                    l.Add(new Cand { b = b, names = names, asset = byAsset != null && byAsset.Contains(m) });
                }
            }
            else if (!everywhere) boring.Add(id);
            if (everywhere) { wide.Add(new Cand { b = b, names = names }); if (byPrefab == null) r.bundlesSearched++; }
        }

        /// <summary>Which LoadAsset calls the scan may make. Per monster: only in its candidate bundles, and only for an
        /// image whose file name is the name of a texture that monster uses and that is in the hollow set. A monster that
        /// runs on one of the game's own classes (the game's own monsters, whose assets are in no bundle) needs a bundle
        /// that lists both its prefab's name and its EnemyType's name, so a skin or model replacement that only holds a
        /// prefab called "Flowerman" is never asked. With "Search every bundle" the names still open are also looked
        /// for in every other open bundle.</summary>
        static List<Call> MakePlan(Dictionary<Monster, List<Cand>> cands, List<Cand> wide, Dictionary<string, List<TexEntry>> wanted, bool everywhere)
        {
            var plan = new List<Call>();
            foreach (var kv in cands)
            {
                var m = kv.Key; var list = kv.Value;
                if (m.vanillaClass) list.RemoveAll(c => !c.asset);
                m.candidates = list.Count;
                if (list.Count == 0) continue;
                Dictionary<string, List<TexEntry>> mine = null;
                foreach (var e in m.textures)
                {
                    if (!e.InHollowSet || string.IsNullOrEmpty(e.name)) continue;
                    if (mine == null) mine = new Dictionary<string, List<TexEntry>>(StringComparer.OrdinalIgnoreCase);
                    if (!mine.TryGetValue(e.name, out var l)) mine[e.name] = l = new List<TexEntry>();
                    l.Add(e);
                }
                if (mine == null) continue;
                for (int pass = 0; pass < 2; pass++)        // bundles that also list the EnemyType first
                    foreach (var c in list)
                    {
                        if (c.asset != (pass == 0)) continue;
                        foreach (string n in c.names)
                            if (!string.IsNullOrEmpty(n) && IsImage(n) && mine.TryGetValue(FileOf(n), out var es)) plan.Add(new Call { m = m, c = c, path = n, es = es });
                    }
            }
            if (everywhere)
                foreach (var c in wide)
                    foreach (string n in c.names)
                        if (!string.IsNullOrEmpty(n) && IsImage(n) && wanted.TryGetValue(FileOf(n), out var es)) plan.Add(new Call { m = null, c = c, path = n, es = es });
            return plan;
        }

        static void Bind(TexEntry hit, Call c, Dictionary<Monster, List<Cand>> cands)
        {
            if (hit.assetName == null) { hit.bundle = c.c.b; hit.bundleName = c.c.b.name; hit.assetName = c.path; }
            // the texture is this bundle's very object: its monsters are in this bundle for certain
            foreach (var o in hit.owners)
            {
                if (o.bundleSure) continue;
                bool mine = ReferenceEquals(o, c.m);
                if (!mine && cands.TryGetValue(o, out var l)) foreach (var x in l) if (ReferenceEquals(x.b, c.c.b)) { mine = true; break; }
                if (mine) { o.bundle = c.c.b; o.bundleName = c.c.b.name; o.bundleSure = true; }
            }
        }

        /// <summary>True when LoadAsset has to be called for this name. False when no texture of that name is still
        /// looked for, when the name was asked before in this session (the remembered answer is used: never a second
        /// call, also for names that did not fit), or when the calls were stopped for this scan.</summary>
        static bool NeedsCall(ScanResult r, Call c, Dictionary<Monster, List<Cand>> cands)
        {
            bool open = false;
            foreach (var e in c.es) if (e.assetName == null && !e.hollow) { open = true; break; }
            if (!open) return false;
            if (memo.TryGetValue(Key(c.c.b, c.path), out int known))
            {
                if (known != 0 && r.byTexture.TryGetValue(known, out var hit) && !hit.hollow) { Bind(hit, c, cands); r.loadAssetKnown++; }
                else r.loadAssetSkipped++;
                return false;
            }
            if (r.loadStopped) { r.loadAssetNotAsked++; return false; }
            return true;
        }

        /// <summary>The one place the scan calls LoadAsset: bundle.LoadAsset&lt;Texture2D&gt;(path) for a single image.
        /// For an image that is in memory this returns the existing object, the very one the materials use, which is how
        /// a loaded texture is matched to its bundle and name. A texture asset has no dependencies, so the call can load
        /// at most that one image (when it was not in memory: a different texture with the same file name; counted).
        /// Never a prefab, a material or anything else. Every call is counted and timed; one slow call (a bundle that
        /// is busy loading something makes Unity finish that first) stops the calls for this scan.</summary>
        static void Ask(ScanResult r, Call c, HashSet<int> before, Dictionary<Monster, List<Cand>> cands)
        {
            var sw = Stopwatch.StartNew();
            var t = c.c.b.LoadAsset<Texture2D>(c.path);
            sw.Stop();
            r.loadAssetCalls++; r.loadAssetSeconds += sw.Elapsed.TotalSeconds;
            if (sw.Elapsed.TotalMilliseconds > r.loadAssetWorstMs) r.loadAssetWorstMs = sw.Elapsed.TotalMilliseconds;
            if (sw.ElapsedMilliseconds > SlowCallMs)
            {
                r.loadStopped = true;
                Plugin.Log.LogWarning($"Scan: asking bundle {c.c.b.name} for {c.path} took {sw.ElapsedMilliseconds} ms (the bundle was probably still loading something). No more textures are asked for in this scan; the rest is tried at the next one.");
            }
            int id = t == null ? 0 : t.GetInstanceID();
            memo[Key(c.c.b, c.path)] = id;
            if (id == 0) return;
            if (r.byTexture.TryGetValue(id, out var hit)) Bind(hit, c, cands);
            else if (before != null && before.Add(id))
            {
                // a different texture with the same file name that was not in memory: the scan loaded it. It is left
                // loaded (unloading it could break whatever loads it later); the log says how much this was.
                r.newlyLoaded++;
                try { r.newlyLoadedBytes += Memory.TextureBytes(t); } catch { }
            }
        }

        /// <summary>Which bundle a monster is in when no texture proved it: the only candidate, or the only candidate that
        /// also lists its EnemyType. By names alone, so only for monsters with a class of their own (a mod's); one of the
        /// game's own classes needs the proof. Route 2 looks for this bundle's file.</summary>
        static void Decide(Dictionary<Monster, List<Cand>> cands)
        {
            foreach (var kv in cands)
            {
                var m = kv.Key; var list = kv.Value;
                if (m.bundle != null || m.vanillaClass || list.Count == 0) continue;
                Cand pick = null;
                if (list.Count == 1) pick = list[0];
                else
                {
                    int strong = 0;
                    foreach (var c in list) if (c.asset) { strong++; pick = c; }
                    if (strong != 1) pick = null;
                }
                if (pick != null) { m.bundle = pick.b; m.bundleName = pick.b.name; }
            }
        }
    }
}
