using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LazyMonsters.BundleReading;
using UnityEngine;

namespace LazyMonsters
{
    /// <summary>Route 2 for one texture: where its bytes are, and how the texture the game loaded was set up.</summary>
    internal sealed class FileTex
    {
        public FileSource src;
        public TextureEntry te;
        public FilterMode filter; public TextureWrapMode wrapU, wrapV, wrapW; public int aniso; public float bias;
        /// <summary>True while the entry's texture is a copy this mod made from the file (freed with Destroy), false
        /// while it is still the bundle's own object (freed with Resources.UnloadAsset, once).</summary>
        public bool own;
        /// <summary>A 4 x 4 texture of this mod's that the material slots hold while a copy of ours is destroyed, so that
        /// a slot (or a copy of the material made meanwhile) can still be traced back to this texture by instance ID.</summary>
        public Texture2D standIn;
        // a read ahead on the background thread; all four under lock(this)
        public bool wanted; public byte[] bytes; public string error; public long askedAt;
    }

    /// <summary>Route 2 (DESIGN.md): textures a bundle does not list by name are brought back from the bundle file
    /// itself. Off unless "Use bundle files" is on.
    ///
    /// Who owns what. The first time such a texture is freed it is the bundle's object and is unloaded like route 1
    /// (Resources.UnloadAsset). It cannot be loaded again through Unity, so bringing it back makes a new Texture2D
    /// from the file's bytes; that copy belongs to this mod, and the next time it is freed it is destroyed
    /// (Object.Destroy), not unloaded: UnloadAsset is only for assets, and a destroyed copy leaves nothing behind.
    ///
    /// Threads. Unity is only touched on the main thread. Two kinds of background work, both plain data only:
    /// (1) one indexing job per scan, on its own low-priority thread, one bundle at a time (BundleCache.Process);
    /// its results come back through a queue that <see cref="Poll"/> empties on the main thread; (2) the reads for
    /// bringing textures back (<see cref="Request"/>), one at a time on a pool thread, with at most
    /// <see cref="ReadAheadBytes"/> waiting to be used. Log lines from either go through a queue as well.</summary>
    internal static class Route2
    {
        const long ReadAheadBytes = 64L * 1024 * 1024;

        sealed class Snap
        {
            public TexEntry e;
            public FilterMode filter; public TextureWrapMode wrapU, wrapV, wrapW; public int aniso; public float bias;
        }

        sealed class Done { public int gen; public BundleWork work; public bool end; public double seconds; }

        static string pluginDir, cacheDir;
        static readonly ConcurrentQueue<string> lines = new ConcurrentQueue<string>();
        static readonly ConcurrentQueue<Done> results = new ConcurrentQueue<Done>();
        static readonly ConcurrentQueue<FileTex> reads = new ConcurrentQueue<FileTex>();
        static readonly Dictionary<int, FileTex> own = new Dictionary<int, FileTex>();     // our copies, by instance ID
        static readonly Dictionary<int, bool> formatOk = new Dictionary<int, bool>();
        static Task chain = Task.CompletedTask;
        static volatile int gen;
        static ScanResult target;
        static int pumping;
        static long readyBytes;
        static bool dirty;

        /// <summary>Called on the indexing and reading threads: the line is written by the main thread later.</summary>
        static void Say(string s) { lines.Enqueue(s); }

        internal static void Init(string plugins, string cache)
        {
            pluginDir = plugins; cacheDir = cache;
            if (Plugin.UseBundleFiles.Value) BundleMap.Start(pluginDir, cacheDir, Say);
        }

        /// <summary>Main thread, every turn of the mod's loop.</summary>
        internal static void FlushLog()
        {
            while (lines.TryDequeue(out string s)) Plugin.Log.LogInfo(s);
        }

        // ---------------------------------------------------------------- after a scan

        /// <summary>Main thread, right after a scan: notes what the game says about every unnamed texture of the
        /// hollow set and starts the indexing job for the bundles they are in. Textures that are this mod's own
        /// copies from before (a second scan) are tied to their file again at once.</summary>
        internal static void Begin(ScanResult r)
        {
            gen++;
            target = r;
            if (r == null || pluginDir == null || !Plugin.UseBundleFiles.Value) return;
            try
            {
                // our own copies have negative instance IDs like everything made at run time; they are not "kept"
                foreach (var e in r.byTexture.Values)
                    if (e.runtime && e.isTex2D && own.TryGetValue(e.id, out var mine)) { e.runtime = false; e.file = mine; r.fileBound++; }

                var works = new Dictionary<int, BundleWork>();
                var list = new List<BundleWork>();
                foreach (var e in r.byTexture.Values)
                {
                    try
                    {
                        if (!e.InHollowSet || e.Named || e.failed || e.file != null) continue;
                        var t = e.tex as Texture2D;
                        if (t == null) continue;
                        int format = (int)t.format;
                        if (!formatOk.TryGetValue(format, out bool ok))
                        {
                            ok = Enum.IsDefined(typeof(TextureFormat), format) && !TextureFormats.IsCrunched(format) && SystemInfo.SupportsTextureFormat((TextureFormat)format);
                            formatOk[format] = ok;
                        }
                        if (!ok) { r.fileNotLoadable++; continue; }
                        Snap snap = null;
                        foreach (var m in e.owners)
                        {
                            if (m.bundle == null) continue;
                            int id = m.bundle.GetInstanceID();
                            if (!works.TryGetValue(id, out var w))
                            {
                                works[id] = w = new BundleWork { bundleName = m.bundle.name };
                                list.Add(w);
                            }
                            if (snap == null)
                                snap = new Snap { e = e, filter = t.filterMode, wrapU = t.wrapModeU, wrapV = t.wrapModeV, wrapW = t.wrapModeW, aniso = t.anisoLevel, bias = t.mipMapBias };
                            bool there = false;
                            foreach (var x in w.wants) if (ReferenceEquals(x.tag, snap)) { there = true; break; }
                            if (!there) w.wants.Add(new Want { tag = snap, name = t.name, width = t.width, height = t.height, format = format, mips = t.mipmapCount });
                        }
                    }
                    catch (Exception x) { Plugin.Log.LogDebug("Bundle files: " + e.name + " is left out: " + x.Message); }
                }
                if (list.Count == 0) { r.fileState = "done"; return; }

                r.fileState = "indexing";
                int my = gen;
                long limit = Math.Max(0, Plugin.CacheLimit.Value) * 1048576L;
                string dir = cacheDir;
                var map = BundleMap.Start(pluginDir, cacheDir, Say);
                // after any earlier job: one bundle at a time, ever
                chain = chain.ContinueWith(_ => RunJob(my, list, map, dir, limit), CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default);
                Plugin.Log.LogInfo($"Bundle files: looking for the unnamed textures of {list.Count} bundles in their files, in the background.");
            }
            catch (Exception e) { Plugin.Log.LogWarning("Bundle files: could not start (" + e.Message + "); no texture is read from a file."); r.fileState = "failed"; }
        }

        /// <summary>The indexing thread. Plain data only.</summary>
        static void RunJob(int my, List<BundleWork> list, Task<List<BundleFileInfo>> map, string dir, long limit)
        {
            var sw = Stopwatch.StartNew();
            var me = Thread.CurrentThread;
            var before = System.Threading.ThreadPriority.Normal;
            try { before = me.Priority; me.Priority = System.Threading.ThreadPriority.BelowNormal; } catch { }
            try
            {
                var files = map.Result;       // waits for the list of bundle files
                foreach (var w in list)
                {
                    if (my != gen) break;     // a newer scan replaced this one
                    BundleCache.Process(w, files, dir, limit, Say);
                    results.Enqueue(new Done { gen = my, work = w });
                }
            }
            catch (Exception e) { Say("Bundle files: the indexing stopped (" + e.Message + ")."); }
            finally
            {
                try { me.Priority = before; } catch { }
                results.Enqueue(new Done { gen = my, end = true, seconds = sw.Elapsed.TotalSeconds });
            }
        }

        /// <summary>Main thread. Takes what the indexing job finished and ties the textures to their files. True once,
        /// when the job for this scan is done (the caller then writes the report again and may free).</summary>
        internal static bool Poll(ScanResult cur)
        {
            bool finished = false;
            while (results.TryDequeue(out var d))
            {
                if (d.gen != gen || cur == null || !ReferenceEquals(cur, target)) continue;
                if (d.end)
                {
                    cur.fileState = "done"; cur.fileSeconds = d.seconds; finished = true;
                    Plugin.Log.LogInfo($"Bundle files: done in {d.seconds:0.0} s: {cur.fileBound} textures in {cur.fileBundles} bundles can be read from their files; " +
                        $"{cur.fileAmbiguous} ambiguous, {cur.fileMissing} not found, {cur.fileNotLoadable} in a format that can't be loaded, {cur.fileNoData} without cache data or unreadable.");
                    continue;
                }
                try { Bind(cur, d.work); }
                catch (Exception e) { Plugin.Log.LogWarning("Bundle files: " + d.work.bundleName + " is left alone: " + e.Message); }
            }
            if (dirty && Volatile.Read(ref pumping) == 0 && reads.IsEmpty && Interlocked.Read(ref readyBytes) == 0)
            {
                // nothing is being read: let go of the files and the buffers
                dirty = false;
                try { FileSource.CloseAll(); BufferPool.Clear(); } catch { }
            }
            return finished;
        }

        static void Bind(ScanResult cur, BundleWork w)
        {
            int bound = 0;
            foreach (var x in w.wants)
            {
                var s = (Snap)x.tag; var e = s.e;
                switch (x.state)
                {
                    case WantState.Matched:
                        if (e.fileAmbiguous || w.source == null) break;
                        if (e.file != null)
                        {
                            // two different files both have it: no telling which one the game loaded
                            if (!ReferenceEquals(e.file.src, w.source) && !e.file.own && !e.hollow) { e.file = null; e.fileAmbiguous = true; cur.fileAmbiguous++; cur.fileBound--; }
                            break;
                        }
                        e.file = new FileTex { src = w.source, te = x.entry, filter = s.filter, wrapU = s.wrapU, wrapV = s.wrapV, wrapW = s.wrapW, aniso = s.aniso, bias = s.bias };
                        bound++; cur.fileBound++;
                        break;
                    case WantState.Ambiguous:
                        if (!e.fileAmbiguous && e.file == null) { e.fileAmbiguous = true; cur.fileAmbiguous++; }
                        break;
                    case WantState.NotLoadable: cur.fileNotLoadable++; break;
                    case WantState.NoData: case WantState.Unreadable: cur.fileNoData++; break;
                    default: cur.fileMissing++; break;
                }
            }
            if (bound > 0) cur.fileBundles++;
            string how = w.source == null ? "" : w.source.lzma ? " (LZMA: from the cache)" : " (read straight from the bundle)";
            Plugin.Log.LogInfo($"Bundle files: {w.bundleName}: {bound} of {w.wants.Count} unnamed textures can be read from its file{how}, {w.seconds:0.00} s" +
                (w.unpacked ? ", unpacked once" : "") + (w.note != null ? "; " + w.note : "") + ".");
        }

        // ---------------------------------------------------------------- freeing

        /// <summary>Asked before a texture is freed: can its bytes still be read?</summary>
        internal static bool CanFreeNow(TexEntry e)
        {
            var ft = e.file;
            return ft != null && ft.src != null && ft.src.StillThere();
        }

        /// <summary>The bundle's own object is unloaded; a copy this mod made is destroyed. A destroyed texture leaves
        /// nothing to look up in a material slot, so before the copy is destroyed every recorded slot is pointed at a
        /// tiny stand-in texture (one per texture, kept for the session). A material copied while the texture is freed
        /// then carries the stand-in, and the caller can trace it: the stand-in's instance ID is returned (0 when the
        /// bundle's own object was unloaded, which keeps its ID). The caller has checked in this same frame that no
        /// material outside the recorded slots uses the copy.</summary>
        internal static int Free(TexEntry e)
        {
            var ft = e.file;
            if (!ft.own) { Resources.UnloadAsset(e.tex); return 0; }
            if (ft.standIn == null)
            {
                ft.standIn = new Texture2D(4, 4, TextureFormat.RGBA32, false) { name = e.name, hideFlags = HideFlags.HideAndDontSave };
            }
            for (int i = 0; i < e.slots.Count; i++)
            {
                var s = e.slots[i];
                if (s.mat != null) s.mat.SetTexture(s.prop, ft.standIn);
            }
            own.Remove(e.id);
            ft.own = false;
            UnityEngine.Object.Destroy(e.tex);
            return ft.standIn.GetInstanceID();
        }

        // ---------------------------------------------------------------- bringing back

        /// <summary>Main thread: start reading this texture's bytes in the background (it is in the queue for the next frames).</summary>
        internal static void Request(TexEntry e)
        {
            var ft = e.file;
            if (ft == null) return;
            lock (ft)
            {
                if (ft.wanted || ft.bytes != null) return;
                ft.wanted = true; ft.error = null; ft.askedAt = Stopwatch.GetTimestamp();
            }
            dirty = true;
            reads.Enqueue(ft);
            if (Interlocked.CompareExchange(ref pumping, 1, 0) == 0) Task.Run((Action)Pump);
        }

        /// <summary>The reading thread: one texture at a time, and it waits while enough bytes are ready and unused.</summary>
        static void Pump()
        {
            while (true)
            {
                try
                {
                    while (reads.TryDequeue(out var ft))
                    {
                        lock (ft) { if (!ft.wanted || ft.bytes != null) continue; }
                        long waited = Stopwatch.GetTimestamp();
                        while (Interlocked.Read(ref readyBytes) > ReadAheadBytes && Stopwatch.GetTimestamp() - waited < 10 * Stopwatch.Frequency)
                        {
                            lock (ft) { if (!ft.wanted) break; }
                            Thread.Sleep(2);
                        }
                        int size = (int)ft.te.DataSize;
                        byte[] buf = null;
                        try
                        {
                            buf = BufferPool.Rent(size);
                            ft.src.Read(ft.te, buf);
                        }
                        catch (Exception e)
                        {
                            BufferPool.Return(buf);
                            lock (ft) { if (ft.wanted) ft.error = e.Message; }
                            continue;
                        }
                        bool kept = false;
                        lock (ft)
                        {
                            if (ft.wanted && ft.bytes == null) { ft.bytes = buf; kept = true; Interlocked.Add(ref readyBytes, size); }
                        }
                        if (!kept) BufferPool.Return(buf);
                    }
                }
                catch (Exception e) { Say("Bundle files: a read failed (" + e.Message + ")."); }
                Volatile.Write(ref pumping, 0);
                // something queued between the last look and the line above would wait for ever otherwise
                if (reads.IsEmpty || Interlocked.CompareExchange(ref pumping, 1, 0) != 0) return;
            }
        }

        /// <summary>For the per-frame queue: false while the background read of this texture is still going (the queue
        /// then waits a frame). True when the bytes are there, the read failed, nothing was asked, or five seconds
        /// passed (the main thread then reads them itself).</summary>
        internal static bool Ready(TexEntry e)
        {
            var ft = e.file;
            if (ft == null) return true;
            lock (ft)
            {
                if (!ft.wanted || ft.bytes != null || ft.error != null) return true;
                return Stopwatch.GetTimestamp() - ft.askedAt > 5 * Stopwatch.Frequency;
            }
        }

        /// <summary>Gives up a read ahead that is no longer needed (the queue was emptied).</summary>
        internal static void Cancel(TexEntry e)
        {
            var ft = e.file;
            if (ft == null) return;
            byte[] buf;
            lock (ft) { buf = ft.bytes; ft.bytes = null; ft.wanted = false; ft.error = null; }
            if (buf != null) { Interlocked.Add(ref readyBytes, -(int)ft.te.DataSize); BufferPool.Return(buf); }
        }

        internal static void CancelAll(ScanResult r)
        {
            if (r == null) return;
            try { foreach (var e in r.byTexture.Values) if (e.file != null) Cancel(e); }
            catch (Exception e) { Plugin.Log.LogDebug("Bundle files: " + e.Message); }
        }

        /// <summary>Main thread. A new texture like the one the bundle had, filled with the file's bytes: no decoding,
        /// the bytes are already in the graphics card's format. Uses the bytes read ahead when they are there, else
        /// reads them now (a hitch). Throws when it can't; the caller marks the texture as failed.</summary>
        internal static Texture2D Create(TexEntry e)
        {
            var ft = e.file; var te = ft.te;
            int size = (int)te.DataSize;
            byte[] buf;
            lock (ft) { buf = ft.bytes; ft.bytes = null; ft.wanted = false; ft.error = null; }
            if (buf != null) Interlocked.Add(ref readyBytes, -size);
            dirty = true;
            Texture2D t = null;
            try
            {
                if (buf == null) { buf = BufferPool.Rent(size); ft.src.Read(te, buf); }
                t = NewTexture(te);
                t.name = e.name;
                t.filterMode = ft.filter; t.wrapModeU = ft.wrapU; t.wrapModeV = ft.wrapV; t.wrapModeW = ft.wrapW; t.anisoLevel = ft.aniso; t.mipMapBias = ft.bias;
                var pin = GCHandle.Alloc(buf, GCHandleType.Pinned);
                try { t.LoadRawTextureData(pin.AddrOfPinnedObject(), size); }
                finally { pin.Free(); }
                t.Apply(false, true);       // no new mips (the file has them all), and no copy kept in memory
            }
            catch
            {
                if (t != null) { try { UnityEngine.Object.Destroy(t); } catch { } }
                throw;
            }
            finally { BufferPool.Return(buf); }
            own[t.GetInstanceID()] = ft;
            ft.own = true;
            return t;
        }

        /// <summary>Unity's serialized format number is UnityEngine.TextureFormat's value. In this Unity (2022.3) a
        /// texture made by script follows the game's texture quality limit unless it is made with ignoreMipmapLimit,
        /// so with the setting on the copy is capped like the original was; off, it is full size.</summary>
        static Texture2D NewTexture(TextureEntry te)
        {
            return new Texture2D(te.Width, te.Height, (TextureFormat)te.Format, te.MipCount, te.IsLinear, true, !Plugin.FollowTextureCap.Value, null);
        }
    }
}
