using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace LazyMonsters
{
    /// <summary>Lazy Monsters: frees a monster's textures while it is not around and brings them back before it is seen.
    /// Prefabs, network registration, spawn lists and saves are untouched; each machine does this for itself.
    /// Route 1: textures a bundle lists by name, reloaded with bundle.LoadAsset. Route 2 (off unless "Use bundle files"
    /// is on): the other textures, read back from the bundle file itself.</summary>
    [BepInPlugin(Guid, "Lazy Monsters", Version)]
    [BepInDependency(LethalConfigSupport.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "nine78.lazymonsters";
        public const string Version = "0.1.0";
        internal static ManualLogSource Log;

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> ReportOnly;
        internal static ConfigEntry<LoadMode> LoadMonsters;
        internal static ConfigEntry<MonsterChoice> WhichMonsters;
        internal static ConfigEntry<string> ListedMonsters;
        internal static ConfigEntry<string> NeverMonsters;
        internal static ConfigEntry<int> ScanDelay;
        internal static ConfigEntry<int> OrbitDelay;
        internal static ConfigEntry<int> TexturesPerFrame;
        internal static ConfigEntry<bool> SearchEveryBundle;
        internal static ConfigEntry<int> RepairSeconds;
        internal static ConfigEntry<bool> UseBundleFiles;
        internal static ConfigEntry<int> CacheLimit;
        internal static ConfigEntry<bool> FollowTextureCap;

        void Awake()
        {
            Log = Logger;
            Enabled = Config.Bind("General", "Enabled", true,
                "Off: the mod does nothing at all. Takes effect after a restart.");
            ReportOnly = Config.Bind("General", "Report only", true,
                "On: the mod only looks at every monster's textures once in the lobby and writes BepInEx/LazyMonsters/monsters.tsv; nothing is freed. " +
                "Off: textures of monsters that are not around are freed in orbit and brought back before they are seen. Can be changed while playing.");
            UseBundleFiles = Config.Bind("General", "Use bundle files", false,
                "Off: only textures a mod's bundle lists by name can be freed. On: the other textures can be freed too; they are brought back by reading the bundle file under BepInEx/plugins " +
                "(the first time, bundles are indexed in the background and some are unpacked into BepInEx/cache/LazyMonsters). A monster its moon does not list comes back with a short hitch when it appears (0.35 s measured for 22 textures). Nothing is freed while Report only is on. Counts from the next scan.");
            LoadMonsters = Config.Bind("General", "Load monsters", LoadMode.AtLanding,
                "AtLanding: when a moon loads, every monster that can spawn there is brought back, a few textures per frame, during the landing. Nothing can appear untextured. " +
                "WhenOneAppears: a monster is brought back when the game picks it (early, when a vent is chosen; otherwise the moment it spawns, which may cost a short hitch). " +
                "Monsters with a nest always come back at landing. Can be changed while playing; counts from the next landing.");
            WhichMonsters = Config.Bind("Monsters", "Which monsters", MonsterChoice.TestedList,
                "Which monsters may have their textures freed. TestedList: only monsters this mod was tested with (Lethal Playtime, Beacon Anglers and Siren Head in this version). All: every monster whose textures can be brought back. " +
                "Listed: only the names in Listed monsters. Can be changed while playing; counts from the next time the ship is in orbit.");
            ListedMonsters = Config.Bind("Monsters", "Listed monsters", "",
                "Names separated by commas, used when Which monsters is Listed. A name can be a monster name, its mod (the DLL name) or its bundle name, as written in monsters.tsv.");
            NeverMonsters = Config.Bind("Monsters", "Never", "",
                "Names separated by commas (monster, mod or bundle, as written in monsters.tsv) that are never touched, whatever the other settings say.");
            ScanDelay = Config.Bind("Advanced", "Scan delay seconds", 20,
                new ConfigDescription("How long after you reach the ship the mod waits before it looks at the monsters (other mods are still loading and shrinking textures until then).", new AcceptableValueRange<int>(5, 120)));
            OrbitDelay = Config.Bind("Advanced", "Orbit delay seconds", 10,
                new ConfigDescription("How long after the ship is back in orbit the mod waits before freeing textures.", new AcceptableValueRange<int>(2, 120)));
            TexturesPerFrame = Config.Bind("Advanced", "Textures per frame", 4,
                new ConfigDescription("How many textures are brought back per frame during a landing. Lower is smoother, higher is done sooner.", new AcceptableValueRange<int>(1, 32)));
            SearchEveryBundle = Config.Bind("Advanced", "Search every bundle", false,
                "Off: a monster's textures are looked for only in the bundles that hold that monster. On: in every open bundle (finds more, but may load a few textures that were not loaded before). Counts from the next scan.");
            RepairSeconds = Config.Bind("Advanced", "Repair check seconds", 20,
                new ConfigDescription("While any texture is freed, how often the mod looks through all materials for one that is not a monster's and shows a freed texture (it is then brought back and kept). Also done at every landing.", new AcceptableValueRange<int>(5, 300)));

            CacheLimit = Config.Bind("Advanced", "Cache size limit", 2048,
                new ConfigDescription("Megabytes of disk the texture cache in BepInEx/cache/LazyMonsters may use (only bundles packed with LZMA need it). A bundle that does not fit is skipped and its monsters are not freed.", new AcceptableValueRange<int>(0, 65536)));
            FollowTextureCap = Config.Bind("Advanced", "Reloaded textures follow the texture cap", true,
                "On: a texture brought back from a bundle file follows the game's texture quality limit (the texture cap of 978's Performance Fixes at Half or Quarter) like the original did. Off: it comes back at full size.");

            LethalConfigSupport.TryRegister(Config, "Frees the textures of monsters that are not around and brings them back before they are seen.", Logger,
                "General/Report only", "General/Use bundle files", "General/Load monsters", "Monsters/Which monsters", "Monsters/Listed monsters", "Monsters/Never",
                "Advanced/Orbit delay seconds", "Advanced/Textures per frame", "Advanced/Search every bundle", "Advanced/Repair check seconds", "Advanced/Cache size limit", "Advanced/Reloaded textures follow the texture cap");

            if (!Enabled.Value) { Logger.LogInfo("Lazy Monsters is off (General / Enabled)."); return; }
            try
            {
                Patches.Apply(new Harmony(Guid));
                try { Route2.Init(Paths.PluginPath, System.IO.Path.Combine(Paths.CachePath, "LazyMonsters")); }
                catch (Exception e) { Logger.LogWarning("Bundle files: could not start (" + e.Message + "); no texture is read from a file."); }
                StartCoroutine(Hollow.Run());
                Logger.LogInfo("Lazy Monsters " + Version + (ReportOnly.Value ? ": report only, nothing will be freed." : ": on."));
            }
            catch (Exception e) { Logger.LogError("Lazy Monsters could not start and does nothing: " + e); }
        }
    }

    public enum LoadMode { AtLanding, WhenOneAppears }
    public enum MonsterChoice { TestedList, All, Listed }

    /// <summary>For other mods (a bestiary picture, a plush: anything that shows a monster somewhere unusual).
    /// All three are safe to call at any time, also when the mod is off or has not looked at the monsters yet.</summary>
    public static class Api
    {
        /// <summary>Brings this monster's textures back now (blocking) if they were freed, and keeps them until the ship is next in orbit after a landing.</summary>
        public static void EnsureLoaded(EnemyType enemyType)
        {
            try { Hollow.EnsureLoaded(enemyType, "another mod asked"); }
            catch (Exception e) { Plugin.Log?.LogWarning("Api.EnsureLoaded: " + e.Message); }
        }

        /// <summary>True while at least one of this monster's textures is freed.</summary>
        public static bool IsHollow(EnemyType enemyType)
        {
            try { return Hollow.IsHollow(enemyType); }
            catch { return false; }
        }

        /// <summary>Never free this monster's textures (for the rest of the session). Brings them back if they were freed.</summary>
        public static void Keep(EnemyType enemyType)
        {
            try { Hollow.Keep(enemyType); }
            catch (Exception e) { Plugin.Log?.LogWarning("Api.Keep: " + e.Message); }
        }
    }
}
