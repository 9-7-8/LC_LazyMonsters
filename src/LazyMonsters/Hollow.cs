using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace LazyMonsters
{
    /// <summary>Frees and brings back monsters' textures (route 1 here; route 2's own parts are in Route2) and decides when.
    /// Freed: in orbit, a while after the ship got there, and in the lobby after the scan. Never while a moon is loading
    /// or the ship is on one. Brought back: at landing (the moon's monsters, or only those with a nest in the
    /// "when one appears" mode), when a vent picks a monster, when a monster's EnemyAI.Start runs, when one is found in
    /// the scene by the slow check every two seconds, or when another mod asks.
    ///
    /// What keeps something that is not a monster from staying black (review H2):
    /// 1. Right before anything is freed, in the same frame, every material in memory is looked at once: a material
    ///    that is not one of the monsters' own and uses a texture about to be freed keeps that texture (it is not freed,
    ///    now or later). The only exception is a left-over copy of a monster's material that nothing is drawn with
    ///    (made by renderer.material on a monster that is gone): its slot is recorded and re-pointed with the monster's.
    /// 2. While anything is freed (every "Repair check seconds", at each landing, and two seconds after each free), all
    ///    materials are looked at again, a little per frame: one that points at a freed texture gets that texture
    ///    brought back at once and pointed at it, and the texture is kept from then on.
    /// Not covered by either: a texture held only in a script's own field (NOTES.md).</summary>
    internal static class Hollow
    {
        /// <summary>Monsters this mod was tested with (names as in monsters.tsv: monster, mod or bundle). Empty until the first in-game tests pass.</summary>
        // Mods (DLL names, as in monsters.tsv) whose monsters were freed, brought back and looked at in the game:
        // 2026-12-24, cap Half, pictures of Huggy Wuggy and Miss Delight (route 1), Beacon angler and Siren Head (route 2).
        static readonly string[] Tested = { "Nuclear_Fox.LethalPlaytime", "Anglerfish", "LethalSirenHead" };

        static ScanResult cur;
        static readonly HashSet<int> needed = new HashSet<int>();      // EnemyType IDs wanted until the ship is next in orbit
        static readonly HashSet<int> keep = new HashSet<int>();        // Api.Keep
        static readonly Dictionary<int, TexEntry> replaced = new Dictionary<int, TexEntry>();   // instance IDs of freed texture objects
        static readonly Queue<TexEntry> queue = new Queue<TexEntry>();
        static readonly HashSet<int> adoptedMats = new HashSet<int>();  // left-over copies of monster materials whose slots are recorded
        static int hollowCount;
        static int lobbyId;
        static float lobbyAt, freeAt = -1f, pollAt, warnedAt = -100f, repairAt = -1f, repairedAt, beatAt, commitAt = -1f;
        static long commitAtFree; static double freedMb;
        static int beatFrame;
        static bool scanned, sawLanded, landing, rescanWanted, everFreed;
        const long RepairSliceMs = 2;   // work per frame of the repair check
        static int batchCount; static long batchBytes; static double batchMs, batchWorstFrameMs;

        // ---------------------------------------------------------------- the loop

        static void Beat() { beatFrame = Time.frameCount; beatAt = Time.realtimeSinceStartup; }

        /// <summary>The loop has not come round for 600 frames and 5 seconds (it runs at least every 0.25 s): it is gone
        /// (its object was destroyed or disabled). The triggers then load at once instead of queueing.</summary>
        static bool LoopDead => beatFrame > 0 && Time.frameCount - beatFrame > 600 && Time.realtimeSinceStartup - beatAt > 5f;

        static void Warn(Exception e)
        {
            if (Time.realtimeSinceStartup - warnedAt > 10f) { warnedAt = Time.realtimeSinceStartup; Plugin.Log.LogWarning("Lazy Monsters: " + e); }
        }

        /// <summary>The steps that take several frames (the scan, the repair check) are run from here by hand, one
        /// MoveNext at a time inside a try, so an exception in one of them ends that step and not this loop.</summary>
        internal static IEnumerator Run()
        {
            var wait = new WaitForSecondsRealtime(0.25f);
            var stack = new Stack<IEnumerator>();
            while (true)
            {
                Beat();
                if (queue.Count > 0) yield return null; else yield return wait;
                Beat();
                try { Route2.FlushLog(); } catch { }
                IEnumerator sub = null;
                try { sub = Step(); }
                catch (Exception e) { Warn(e); }
                if (sub == null) continue;
                stack.Clear(); stack.Push(sub);
                while (stack.Count > 0)
                {
                    object c = null; bool more = false, broke = false;
                    try { var top = stack.Peek(); more = top.MoveNext(); if (more) c = top.Current; }
                    catch (Exception e)
                    {
                        broke = true;
                        Scanner.Running = false;
                        Plugin.Log.LogWarning("Lazy Monsters: a step was given up, the mod carries on: " + e);
                    }
                    if (broke) { stack.Clear(); break; }
                    if (!more) { stack.Pop(); continue; }
                    if (c is IEnumerator inner) { stack.Push(inner); continue; }
                    Beat();
                    yield return c;
                    Beat();
                }
            }
        }

        static IEnumerator Step()
        {
            var sor = StartOfRound.Instance;
            float now = Time.realtimeSinceStartup;
            if (sor == null) { lobbyId = 0; return null; }
            if (sor.GetInstanceID() != lobbyId)
            {
                // a new lobby: nothing is wanted yet, and whatever is still loaded may be freed once things have settled
                lobbyId = sor.GetInstanceID(); lobbyAt = now;
                needed.Clear(); sawLanded = false; landing = false;
                Scanner.NoteBundles();
                if (scanned && (everFreed || !Plugin.ReportOnly.Value))
                {
                    // the records are keyed by the last lobby's EnemyType objects, and a mod may make new ones per lobby:
                    // everything comes back and the monsters are looked at again in this lobby before anything is freed
                    LoadAll("a new lobby");
                    scanned = false; freeAt = -1f;
                }
                else freeAt = scanned ? now + Plugin.ScanDelay.Value : -1f;
            }
            if (sor.localPlayerController == null) { lobbyAt = now; return null; }
            if (Scanner.Running) return null;

            if (queue.Count > 0) Drain();

            if (!scanned)
            {
                // late enough that the other mods have registered their monsters and the texture cap has made its smaller copies
                if (now - lobbyAt < Plugin.ScanDelay.Value) return null;
                scanned = true;
                return ScanNow("first time in the ship");
            }
            if (cur == null) return null;

            if (Route2.Poll(cur))
            {
                // the background indexing for this scan is done: the report can say which monsters have a file, and they may be freed
                try { Report.Write(cur, Allowed); }
                catch (Exception e) { Plugin.Log.LogWarning("Scan: the report could not be written: " + e.Message); }
                if (sor.inShipPhase && !landing && !sawLanded && freeAt < 0f) freeAt = now + 1f;
            }

            if (Plugin.ReportOnly.Value && hollowCount > 0) LoadAll("Report only was switched on");

            if (!sor.inShipPhase) sawLanded = true;
            else if (sawLanded)
            {
                // back in orbit: the moon is gone, nothing is wanted any more
                sawLanded = false; landing = false;
                needed.Clear(); queue.Clear();
                Route2.CancelAll(cur);
                foreach (var e in cur.byTexture.Values) e.queued = false;
                freeAt = now + Plugin.OrbitDelay.Value;
            }

            if (freeAt >= 0f && now >= freeAt && sor.inShipPhase && !landing && queue.Count == 0)
            {
                freeAt = -1f;
                if (!Plugin.ReportOnly.Value)
                {
                    if (rescanWanted)
                    {
                        // something changed the monsters' materials since the scan (the texture cap swapping in smaller copies,
                        // most likely): bring everything back, look again, then free
                        rescanWanted = false;
                        LoadAll("looking at the monsters again");
                        return ScanNow("materials changed since the last scan");
                    }
                    FreePass();
                }
            }

            if (hollowCount > 0 && now - pollAt > 2f) { pollAt = now; PollScene(); }

            if (replaced.Count > 0)
            {
                // the repair check: asked for (a landing, a free pass), or its turn while anything is freed
                // Unity may hand freed texture memory back some frames later: read the process again 8 s after freeing
                if (commitAt >= 0f && now >= commitAt)
                {
                    commitAt = -1f;
                    long later = Memory.PrivateBytes();
                    Plugin.Log.LogInfo($"8 s after freeing {freedMb:0.0} MB: process commit {Memory.Mb(later)} MB, it was {Memory.Mb(commitAtFree)} MB just before ({(later - commitAtFree) / 1048576.0:+0;-0} MB).");
                }
                bool due = repairAt >= 0f ? now >= repairAt : hollowCount > 0 && now - repairedAt > Plugin.RepairSeconds.Value;
                if (due) { repairAt = -1f; repairedAt = now; return Repair(); }
            }
            return null;
        }

        static IEnumerator ScanNow(string why)
        {
            Plugin.Log.LogInfo("Scan: looking at the monsters (" + why + ").");
            yield return Scanner.Run();
            var r = Scanner.Last;
            if (r == null) yield break;
            try
            {
                Route2.CancelAll(cur);
                // what was freed and brought back before this scan is still known afterwards: the old texture objects'
                // IDs now lead to the new records (everything was brought back before a second scan)
                var keys = new List<int>(replaced.Keys);
                foreach (int k in keys)
                {
                    var oe = replaced[k];
                    if (oe != null && !oe.hollow && oe.tex != null && r.byTexture.TryGetValue(oe.id, out var ne)) replaced[k] = ne;
                    else replaced.Remove(k);
                }
                cur = r;
                adoptedMats.Clear(); queue.Clear(); hollowCount = 0;
                Route2.Begin(r);
                var sor = StartOfRound.Instance;
                if (sor != null && sor.inShipPhase && !landing) freeAt = Time.realtimeSinceStartup + 1f;
            }
            catch (Exception e) { Plugin.Log.LogWarning("Scan: " + e.Message); }
            try { Report.Write(r, Allowed); }
            catch (Exception e) { Plugin.Log.LogWarning("Scan: the report could not be written: " + e.Message); }
        }

        // ---------------------------------------------------------------- who may be freed

        static bool Matches(Monster m, string list)
        {
            if (string.IsNullOrWhiteSpace(list)) return false;
            foreach (string raw in list.Split(','))
            {
                string s = raw.Trim();
                if (s.Length == 0) continue;
                if (Same(s, m.name) || Same(s, m.asset) || Same(s, m.mod) || Same(s, m.bundleName)) return true;
            }
            return false;
        }

        static bool Same(string a, string b) => b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        internal static bool Allowed(Monster m)
        {
            if (keep.Contains(m.typeId)) return false;
            if (Matches(m, Plugin.NeverMonsters.Value)) return false;
            switch (Plugin.WhichMonsters.Value)
            {
                case MonsterChoice.All: return true;
                case MonsterChoice.Listed: return Matches(m, Plugin.ListedMonsters.Value);
                default:
                    foreach (string s in Tested) if (Same(s, m.name) || Same(s, m.asset) || Same(s, m.mod) || Same(s, m.bundleName)) return true;
                    return false;
            }
        }

        // ---------------------------------------------------------------- freeing

        /// <summary>A recorded texture is still what the scan saw: the object exists, its bundle is open, and every recorded
        /// slot still points at it. Anything else (the texture cap replaced it, a mod changed the material) means the
        /// records are stale: the texture is left alone and the monsters are looked at again at the next orbit.
        /// A slot of a left-over material copy that is gone or changed is just dropped.</summary>
        static bool Valid(TexEntry e)
        {
            if (e.tex == null || (e.bundle == null && !e.ByFile)) return false;
            for (int i = e.slots.Count - 1; i >= 0; i--)
            {
                var s = e.slots[i];
                bool ok = s.mat != null && s.mat.HasTexture(s.prop) && s.mat.GetTexture(s.prop) == e.tex;
                if (ok) continue;
                if (!s.adopted) return false;
                e.slots.RemoveAt(i);
            }
            return true;
        }

        static void FreePass()
        {
            if (cur == null) return;
            var sw = Stopwatch.StartNew();
            long commitBefore = Memory.PrivateBytes();

            // monsters with an instance, a body or a nest in the scene
            var alive = new HashSet<int>();
            foreach (var ai in UnityEngine.Object.FindObjectsOfType<EnemyAI>(true))
            {
                if (ai == null || ai.enemyType == null) continue;
                if (cur.byType.TryGetValue(ai.enemyType.GetInstanceID(), out var m) && m.prefabObjects.Contains(ai.gameObject.GetInstanceID())) continue;   // the prefab itself, kept in the scene by its mod
                alive.Add(ai.enemyType.GetInstanceID());
            }
            foreach (var nest in UnityEngine.Object.FindObjectsOfType<EnemyAINestSpawnObject>(true))
            {
                if (nest == null || nest.enemyType == null) continue;
                if (cur.byType.TryGetValue(nest.enemyType.GetInstanceID(), out var m) && m.prefabObjects.Contains(nest.gameObject.GetInstanceID())) continue;
                alive.Add(nest.enemyType.GetInstanceID());
            }
            // every material that anything in memory is drawn with, the monsters' own prefabs aside: scene objects and
            // prefabs alike (a prefab loaded since the scan counts too)
            var used = new HashSet<int>();
            var mats = new List<Material>();
            foreach (var rend in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (rend == null || cur.prefabRenderers.Contains(rend.GetInstanceID())) continue;
                rend.GetSharedMaterials(mats);
                for (int i = 0; i < mats.Count; i++) if (mats[i] != null) used.Add(mats[i].GetInstanceID());
            }

            var freeable = new HashSet<Monster>();
            foreach (var m in cur.monsters)
            {
                try
                {
                    if (!Allowed(m) || needed.Contains(m.typeId) || alive.Contains(m.typeId) || m.materialIds.Overlaps(used)) continue;
                    freeable.Add(m);
                }
                catch (Exception e) { Plugin.Log.LogWarning(m.name + " is left alone: " + e.Message); }
            }
            if (freeable.Count == 0) return;

            // what would be freed
            var cand = new Dictionary<int, TexEntry>();
            foreach (var m in freeable)
                foreach (var e in m.textures)
                {
                    try
                    {
                        if (e.hollow || !e.CanFree || cand.ContainsKey(e.id)) continue;
                        bool allFree = true;
                        for (int i = 0; i < e.owners.Count; i++) if (!freeable.Contains(e.owners[i])) { allFree = false; break; }
                        if (!allFree) continue;
                        // route 2: only while the setting is on and the bytes can still be read (the file is unchanged, the cache is there)
                        if (e.ByFile && (!Plugin.UseBundleFiles.Value || !Route2.CanFreeNow(e))) continue;
                        cand[e.id] = e;
                    }
                    catch (Exception x) { Plugin.Log.LogWarning(m.name + ": a texture is left alone: " + x.Message); }
                }
            if (cand.Count == 0) return;

            // The check right before freeing (review H2), in this same frame: the scan's keep set is only as fresh as the
            // scan. Any material in memory now that is not one of the monsters' own and uses one of these textures keeps
            // it. One exception: a left-over copy of a monster's material (made at run time by renderer.material, so its
            // name ends in " (Instance)", and nothing in memory is drawn with it): the game never unloads those, so they
            // would end every monster's freeing after its first spawn. Their slots are recorded instead and re-pointed
            // with the monster's own whenever the texture comes back.
            int keptNow = 0, adopted = 0, swept = 0; string keptFirst = null; double checkMs;
            try
            {
                var csw = Stopwatch.StartNew();
                foreach (var mat in Resources.FindObjectsOfTypeAll<Material>())
                {
                    try
                    {
                        if (mat == null) continue;
                        int mid = mat.GetInstanceID();
                        if (cur.monsterMaterials.Contains(mid)) continue;
                        swept++;
                        string matName = null;
                        foreach (int prop in Scanner.TexProps(mat))
                        {
                            var t = mat.GetTexture(prop);
                            if (ReferenceEquals(t, null)) continue;
                            if (!cand.TryGetValue(t.GetInstanceID(), out var e) || e.external) continue;
                            if (matName == null) matName = mat.name ?? "";
                            if (mid < 0 && !used.Contains(mid) && matName.EndsWith(" (Instance)", StringComparison.Ordinal))
                            {
                                long key = ((long)mid << 32) | (uint)prop;
                                if (e.slotKeys.Add(key)) { e.slots.Add(new Slot { mat = mat, prop = prop, adopted = true }); adopted++; }
                                adoptedMats.Add(mid);
                            }
                            else
                            {
                                e.external = true; e.externalBy = matName + " (found right before freeing)"; keptNow++;
                                if (keptFirst == null) keptFirst = e.name + " on material " + matName;
                            }
                        }
                    }
                    catch { }
                }
                checkMs = csw.Elapsed.TotalMilliseconds;
            }
            catch (Exception x)
            {
                Plugin.Log.LogWarning("The check before freeing could not be made, so nothing is freed this time: " + x.Message);
                return;
            }

            int monsters = 0, textures = 0, stale = 0; long total = 0;
            foreach (var m in freeable)
            {
                int n = 0, byFile = 0; long bytes = 0;
                foreach (var e in m.textures)
                {
                    try
                    {
                        if (e.hollow || !e.CanFree) continue;                       // CanFree is false for what the check just kept
                        if (!cand.TryGetValue(e.id, out var c) || !ReferenceEquals(c, e)) continue;
                        if (!Valid(e)) { stale++; rescanWanted = true; continue; }
                        replaced[e.id] = e;                 // slots, bundle and name are already recorded in the entry
                        if (e.ByFile)
                        {
                            int stand = Route2.Free(e);     // a copy of ours: the slots now hold a small stand-in texture
                            if (stand != 0) replaced[stand] = e;
                            byFile++;
                        }
                        else Resources.UnloadAsset(e.tex);
                        e.hollow = true; e.queued = false; hollowCount++; everFreed = true;
                        for (int i = 0; i < e.owners.Count; i++) e.owners[i].everHollow = true;
                        n++; bytes += e.bytes;
                    }
                    catch (Exception x) { Plugin.Log.LogWarning(m.name + ": a texture is left alone: " + x.Message); }
                }
                if (n > 0)
                {
                    monsters++; textures += n; total += bytes;
                    Plugin.Log.LogInfo($"Freed {m.name}: {bytes / 1048576.0:0.0} MB, {n} textures ({RouteText(n - byFile, byFile)}).");
                }
            }
            if (textures > 0) repairAt = Time.realtimeSinceStartup + 2f;
            if (textures > 0) { commitAt = Time.realtimeSinceStartup + 8f; commitAtFree = commitBefore; freedMb = total / 1048576.0; }
            if (monsters > 0 || stale > 0 || keptNow > 0)
                Plugin.Log.LogInfo($"Freed {total / 1048576.0:0.0} MB in all: {textures} textures of {monsters} monsters in {sw.Elapsed.TotalSeconds:0.00} s " +
                    $"(the check before freeing: {checkMs:0} ms for {swept} materials, {adopted} slots of left-over material copies recorded). " +
                    $"Process commit {Memory.Mb(commitBefore)} MB before, {Memory.Mb(Memory.PrivateBytes())} MB right after." +
                    (keptNow > 0 ? $" {keptNow} textures are used by something that is not a monster and are kept from now on (first: {keptFirst})." : "") +
                    (stale > 0 ? $" {stale} textures had changed since the scan and were left alone; the monsters are looked at again next time in orbit." : ""));
        }

        // ---------------------------------------------------------------- bringing back

        static string RouteText(int byName, int byFile)
        {
            return byFile == 0 ? "route 1" : byName == 0 ? "route 2" : $"route 1: {byName}, route 2: {byFile}";
        }

        /// <summary>Route 1: the bundle gives a new texture object for the name; every recorded slot is pointed at it.
        /// Route 2: Route2.Create makes a new texture from the bundle file's bytes; the rest is the same.</summary>
        static bool Load(TexEntry e)
        {
            if (!e.hollow) return true;
            if (e.failed) return false;
            try
            {
                Texture2D t; int oldId = e.id; bool byName = !e.ByFile;
                if (e.ByFile) t = Route2.Create(e);
                else
                {
                    if (e.bundle == null) throw new Exception("its bundle " + e.bundleName + " was closed");
                    t = e.bundle.LoadAsset<Texture2D>(e.assetName);
                    if (t == null) throw new Exception("the bundle returned nothing for " + e.assetName);
                }
                // every recorded slot is pointed at what came back, whether Unity gave a new object or made the old one
                // again under its old instance ID (review M1: never skipped; setting the same texture again costs nothing)
                for (int i = 0; i < e.slots.Count; i++)
                {
                    var s = e.slots[i];
                    if (s.mat != null) s.mat.SetTexture(s.prop, t);
                }
                int newId = t.GetInstanceID();
                cur?.byTexture.Remove(e.id);
                e.tex = t; e.id = newId;
                if (cur != null) cur.byTexture[e.id] = e;
                e.hollow = false; e.queued = false; hollowCount--;
                if (byName)
                {
                    try
                    {
                        Scanner.Remember(e.bundle, e.assetName, newId);
                        for (int i = 0; i < e.owners.Count; i++)
                        {
                            var o = e.owners[i];
                            if (newId == oldId) o.accSameId++; else o.accNewId++;
                            if (o.idLogged) continue;
                            o.idLogged = true;
                            Plugin.Log.LogDebug($"{o.name}: texture {e.name} came back from its bundle with instance ID {newId}; it was {oldId} when it was freed (" +
                                (newId == oldId ? "the same ID: Unity made the object again in place" : "a new object") + ").");
                        }
                    }
                    catch { }
                }
                return true;
            }
            catch (Exception x)
            {
                e.failed = true;
                Plugin.Log.LogError($"Texture {e.name} could not be brought back ({x.Message}). Its monster may look black until the game is restarted; it will not be freed again.");
                return false;
            }
        }

        static void LoadTimed(TexEntry e)
        {
            var sw = Stopwatch.StartNew();
            bool ok = Load(e);
            double ms = sw.Elapsed.TotalMilliseconds;
            if (!ok) return;
            for (int i = 0; i < e.owners.Count; i++)
            {
                var m = e.owners[i];
                m.accMs += ms; m.accBytes += e.bytes; m.accCount++; if (e.ByFile) m.accByFile++;
                if (!m.AnyHollow)
                {
                    Plugin.Log.LogInfo($"Brought back {m.name}: {m.accBytes / 1048576.0:0.0} MB, {m.accCount} textures in {m.accMs / 1000.0:0.000} s ({RouteText(m.accCount - m.accByFile, m.accByFile)}; {m.why ?? "wanted"}" +
                        (m.accSameId + m.accNewId > 0 ? $"; by name: {m.accSameId} came back under the same instance ID, {m.accNewId} as a new object" : "") + ").");
                    m.accMs = 0; m.accBytes = 0; m.accCount = 0; m.accByFile = 0; m.accSameId = 0; m.accNewId = 0; m.why = null;
                }
            }
        }

        static void LoadNow(Monster m, string why)
        {
            if (m.why == null) m.why = why;
            for (int i = 0; i < m.textures.Count; i++)
            {
                var e = m.textures[i];
                if (e.hollow && !e.failed) LoadTimed(e);
            }
        }

        static void LoadAll(string why)
        {
            if (cur == null) return;
            foreach (var m in cur.monsters)
            {
                try { if (m.AnyHollow) LoadNow(m, why); }
                catch (Exception e) { Plugin.Log.LogWarning(m.name + ": " + e.Message); }
            }
            queue.Clear();
            Route2.CancelAll(cur);
        }

        static int Enqueue(Monster m, string why, ref long bytes)
        {
            int n = 0;
            if (m.why == null) m.why = why;
            for (int i = 0; i < m.textures.Count; i++)
            {
                var e = m.textures[i];
                if (!e.hollow || e.failed || e.queued) continue;
                e.queued = true; queue.Enqueue(e); n++; bytes += e.bytes;
                if (e.ByFile) Route2.Request(e);       // its bytes are read in the background while it waits its turn
            }
            return n;
        }

        /// <summary>A few textures per frame, so a landing never has one long frame.</summary>
        static void Drain()
        {
            var sw = Stopwatch.StartNew();
            int n = Mathf.Max(1, Plugin.TexturesPerFrame.Value);
            while (n > 0 && queue.Count > 0)
            {
                var e = queue.Peek();
                if (e.hollow && !e.failed && e.ByFile && !Route2.Ready(e)) break;      // route 2: its bytes are still being read; next frame
                queue.Dequeue();
                e.queued = false;
                if (!e.hollow || e.failed) continue;
                LoadTimed(e);
                if (!e.hollow) { batchCount++; batchBytes += e.bytes; }
                n--;
            }
            double ms = sw.Elapsed.TotalMilliseconds;
            batchMs += ms; if (ms > batchWorstFrameMs) batchWorstFrameMs = ms;
            if (queue.Count == 0 && batchCount > 0)
            {
                Plugin.Log.LogInfo($"Brought back {batchBytes / 1048576.0:0.0} MB in all: {batchCount} textures in {batchMs / 1000.0:0.000} s of work, longest frame {batchWorstFrameMs:0} ms.");
                batchCount = 0; batchBytes = 0; batchMs = 0; batchWorstFrameMs = 0;
            }
        }

        // ---------------------------------------------------------------- triggers

        /// <summary>A moon starts loading (RoundManager.GenerateNewLevelClientRpc, on every machine; twice on the host, which is harmless).</summary>
        internal static void OnLevel(SelectableLevel level)
        {
            landing = true;
            freeAt = -1f;
            if (replaced.Count > 0) repairAt = Time.realtimeSinceStartup;      // the repair check runs with every landing
            if (cur == null || level == null) return;
            bool all = Plugin.LoadMonsters.Value == LoadMode.AtLanding;
            var nests = new List<Monster>(); var rest = new List<Monster>();
            void Take(List<SpawnableEnemyWithRarity> list)
            {
                if (list == null) return;
                foreach (var s in list)
                {
                    if (s == null || s.enemyType == null || s.rarity <= 0) continue;
                    if (!cur.byType.TryGetValue(s.enemyType.GetInstanceID(), out var m)) continue;
                    if (!all && !m.hasNest) continue;       // nests appear at landing, so those monsters always come back with the moon
                    needed.Add(m.typeId);
                    if (m.hasNest) { if (!nests.Contains(m)) nests.Add(m); } else if (!rest.Contains(m)) rest.Add(m);
                }
            }
            // A moon where the game spawns nothing (the Company) needs none of them, whatever its lists say: in the first
            // freeing run all 12 freed monsters came back at 71 Gordion. One that appears anyway is brought back then.
            if (level.spawnEnemiesAndScrap) { Take(level.OutsideEnemies); Take(level.DaytimeEnemies); Take(level.Enemies); }
            else Plugin.Log.LogInfo($"Landing on {level.PlanetName}: the game spawns no monsters here, so none is brought back.");
            if (hollowCount == 0) return;
            if (LoopDead)
            {
                // nobody would empty the queue: load now, in one go
                foreach (var m in nests) { try { if (m.AnyHollow) LoadNow(m, "landing on " + level.PlanetName); } catch (Exception e) { Plugin.Log.LogWarning(m.name + ": " + e.Message); } }
                foreach (var m in rest) { try { if (m.AnyHollow) LoadNow(m, "landing on " + level.PlanetName); } catch (Exception e) { Plugin.Log.LogWarning(m.name + ": " + e.Message); } }
                return;
            }
            int n = 0, count = 0; long bytes = 0;
            foreach (var m in nests) { int k = Enqueue(m, "landing on " + level.PlanetName, ref bytes); if (k > 0) { n += k; count++; } }
            foreach (var m in rest) { int k = Enqueue(m, "landing on " + level.PlanetName, ref bytes); if (k > 0) { n += k; count++; } }
            if (n > 0) Plugin.Log.LogInfo($"Landing on {level.PlanetName}: bringing back {count} monsters, {n} textures, {bytes / 1048576.0:0.0} MB, {Mathf.Max(1, Plugin.TexturesPerFrame.Value)} textures per frame.");
        }

        /// <summary>A vent picked a monster (EnemyVent.SyncVentSpawnTimeClientRpc): well before it comes out, so it is queued, not loaded at once.</summary>
        internal static void OnVent(int enemyIndex)
        {
            if (cur == null) return;
            var rm = RoundManager.Instance;
            var level = rm != null ? rm.currentLevel : null;
            if (level == null || level.Enemies == null || enemyIndex < 0 || enemyIndex >= level.Enemies.Count) return;
            var s = level.Enemies[enemyIndex];
            if (s == null || s.enemyType == null) return;
            if (!cur.byType.TryGetValue(s.enemyType.GetInstanceID(), out var m)) return;
            needed.Add(m.typeId);
            if (hollowCount == 0 || !m.AnyHollow) return;
            if (LoopDead) { LoadNow(m, "a vent picked it"); return; }
            long bytes = 0;
            int n = Enqueue(m, "a vent picked it", ref bytes);
            if (n > 0) Plugin.Log.LogInfo($"A vent picked {m.name}: bringing back {n} textures, {bytes / 1048576.0:0.0} MB.");
        }

        /// <summary>A monster starts existing (EnemyAI.Start, every machine, however it was spawned): loaded at once.</summary>
        internal static void OnEnemyStart(EnemyAI ai)
        {
            if (cur == null || ai == null || ai.enemyType == null) return;
            if (!cur.byType.TryGetValue(ai.enemyType.GetInstanceID(), out var m)) return;
            needed.Add(m.typeId);
            if (hollowCount > 0 && m.AnyHollow) LoadNow(m, "it appeared");
            FixInstance(m, ai.gameObject);
        }

        /// <summary>If something gave this instance its own copies of the materials while the textures were freed, those
        /// copies still point at the freed texture objects (or at route 2's stand-in): point them at what came back.
        /// Done whenever the slot holds an instance ID that was ever freed, also when the texture came back under that
        /// same ID (review M1). Best effort.</summary>
        static void FixInstance(Monster m, GameObject go)
        {
            if (replaced.Count == 0 || go == null) return;
            try
            {
                var mats = new List<Material>();
                foreach (var rend in go.GetComponentsInChildren<Renderer>(true))
                {
                    if (rend == null) continue;
                    rend.GetSharedMaterials(mats);
                    foreach (var mat in mats)
                    {
                        if (mat == null || m.materialIds.Contains(mat.GetInstanceID())) continue;
                        foreach (int prop in Scanner.TexProps(mat))
                        {
                            var t = mat.GetTexture(prop);
                            if (ReferenceEquals(t, null)) continue;
                            if (!replaced.TryGetValue(t.GetInstanceID(), out var e)) continue;
                            if (e.hollow && !e.failed) LoadTimed(e);
                            if (!e.hollow && e.tex != null) mat.SetTexture(prop, e.tex);
                        }
                    }
                }
            }
            catch (Exception e) { Plugin.Log.LogDebug("FixInstance " + m.name + ": " + e.Message); }
        }

        // ---------------------------------------------------------------- the repair check

        static int repairFixed, repairKept;

        /// <summary>Looks at every material in memory, a little per frame (the queue of a landing keeps being emptied
        /// meanwhile). A material that is not a monster's own and points at a texture that is freed right now: the
        /// texture is brought back at once, the material is pointed at it, and the texture is kept from now on. A
        /// material that still points at an old texture object of something that has come back is pointed at the new
        /// one. So nothing that is not a monster stays black for longer than one round of this check.</summary>
        static IEnumerator Repair()
        {
            if (cur == null || replaced.Count == 0) yield break;
            var scan = cur;
            Material[] all = null;
            try
            {
                PollScene();        // spawned monsters first, so their own material copies are not taken for something else
                all = Resources.FindObjectsOfTypeAll<Material>();
            }
            catch (Exception e) { Plugin.Log.LogDebug("Repair check: " + e.Message); }
            if (all == null) yield break;
            repairFixed = 0; repairKept = 0;
            var slice = Stopwatch.StartNew(); var work = new Stopwatch();
            for (int i = 0; i < all.Length; i++)
            {
                if (!ReferenceEquals(scan, cur)) yield break;
                work.Start();
                try { RepairOne(all[i]); } catch { }
                work.Stop();
                if ((i & 15) == 0 && slice.ElapsedMilliseconds >= RepairSliceMs)
                {
                    yield return null;
                    try { if (queue.Count > 0) Drain(); } catch (Exception e) { Warn(e); }
                    slice.Restart();
                }
            }
            if (repairKept > 0 || repairFixed > 0)
                Plugin.Log.LogInfo($"Repair check: {repairKept} freed textures were in use by something that is not a monster (brought back, kept from now on); {repairFixed} material slots pointed at the new texture objects.");
            Plugin.Log.LogDebug($"Repair check: {all.Length} materials in {work.Elapsed.TotalMilliseconds:0} ms of work.");
        }

        static void RepairOne(Material mat)
        {
            if (mat == null) return;
            int mid = mat.GetInstanceID();
            if (cur.monsterMaterials.Contains(mid)) return;      // the monsters' own: handled by Load
            bool leftOver = adoptedMats.Contains(mid);           // recorded copies: handled by Load too
            foreach (int prop in Scanner.TexProps(mat))
            {
                var t = mat.GetTexture(prop);
                if (ReferenceEquals(t, null)) continue;
                int id = t.GetInstanceID();
                if (!replaced.TryGetValue(id, out var e)) continue;
                if (e.hollow)
                {
                    if (e.failed || leftOver) continue;
                    LoadTimed(e);
                    if (e.hollow) continue;
                    e.external = true; e.externalBy = mat.name + " (found using it while it was freed)";
                    for (int i = 0; i < e.owners.Count; i++) needed.Add(e.owners[i].typeId);
                    repairKept++;
                    Plugin.Log.LogInfo($"Texture {e.name} was freed but material {mat.name}, which is not a monster's, uses it: brought back, and kept from now on.");
                }
                if (e.tex == null) continue;
                if (id != e.id) repairFixed++;
                mat.SetTexture(prop, e.tex);
            }
        }

        /// <summary>The slow catch-all: any monster or nest in the scene whose textures are freed (a mod whose monster never runs EnemyAI.Start).</summary>
        static void PollScene()
        {
            if (cur == null) return;
            foreach (var ai in UnityEngine.Object.FindObjectsOfType<EnemyAI>())
            {
                if (ai == null || ai.enemyType == null) continue;
                if (!cur.byType.TryGetValue(ai.enemyType.GetInstanceID(), out var m) || !m.AnyHollow) continue;
                if (m.prefabObjects.Contains(ai.gameObject.GetInstanceID())) continue;
                needed.Add(m.typeId);
                try { LoadNow(m, "found in the scene"); FixInstance(m, ai.gameObject); } catch (Exception e) { Plugin.Log.LogWarning(m.name + ": " + e.Message); }
            }
            foreach (var nest in UnityEngine.Object.FindObjectsOfType<EnemyAINestSpawnObject>())
            {
                if (nest == null || nest.enemyType == null) continue;
                if (!cur.byType.TryGetValue(nest.enemyType.GetInstanceID(), out var m) || !m.AnyHollow) continue;
                if (m.prefabObjects.Contains(nest.gameObject.GetInstanceID())) continue;
                needed.Add(m.typeId);
                try { LoadNow(m, "its nest was found in the scene"); } catch (Exception e) { Plugin.Log.LogWarning(m.name + ": " + e.Message); }
            }
        }

        // ---------------------------------------------------------------- for the Api

        internal static void EnsureLoaded(EnemyType t, string why)
        {
            if (t == null) return;
            needed.Add(t.GetInstanceID());
            if (cur == null || hollowCount == 0) return;
            if (cur.byType.TryGetValue(t.GetInstanceID(), out var m) && m.AnyHollow) LoadNow(m, why);
        }

        internal static bool IsHollow(EnemyType t)
        {
            if (t == null || cur == null || hollowCount == 0) return false;
            return cur.byType.TryGetValue(t.GetInstanceID(), out var m) && m.AnyHollowAtAll;
        }

        internal static void Keep(EnemyType t)
        {
            if (t == null) return;
            keep.Add(t.GetInstanceID());
            if (cur == null || hollowCount == 0) return;
            if (cur.byType.TryGetValue(t.GetInstanceID(), out var m) && m.AnyHollow) LoadNow(m, "another mod keeps it");
        }
    }
}
