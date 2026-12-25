using System;
using HarmonyLib;

namespace LazyMonsters
{
    /// <summary>The three game methods the mod listens to. Each is patched on its own; one that can't be patched is
    /// logged and the rest still work (the slow scene check in <see cref="Hollow"/> covers a missing one, later).
    /// None of the patches changes what the game does: they only bring textures back.</summary>
    internal static class Patches
    {
        internal static void Apply(Harmony h)
        {
            var me = typeof(Patches);
            // public void RoundManager.GenerateNewLevelClientRpc(int randomSeed, int levelID, int moldIterations, int moldStartPosition, int[] syncDestroyedMold)
            Try(h, "RoundManager.GenerateNewLevelClientRpc", () =>
                h.Patch(AccessTools.Method(typeof(RoundManager), "GenerateNewLevelClientRpc") ?? throw new MissingMethodException("not found"),
                    prefix: new HarmonyMethod(me, nameof(LevelPrefix))));
            // public void EnemyVent.SyncVentSpawnTimeClientRpc(int time, int enemyIndex)
            Try(h, "EnemyVent.SyncVentSpawnTimeClientRpc", () =>
                h.Patch(AccessTools.Method(typeof(EnemyVent), "SyncVentSpawnTimeClientRpc", new[] { typeof(int), typeof(int) }) ?? throw new MissingMethodException("not found"),
                    prefix: new HarmonyMethod(me, nameof(VentPrefix))));
            // public virtual void EnemyAI.Start()   (monsters that override it and call base.Start() get here too)
            Try(h, "EnemyAI.Start", () =>
                h.Patch(AccessTools.Method(typeof(EnemyAI), "Start", Type.EmptyTypes) ?? throw new MissingMethodException("not found"),
                    prefix: new HarmonyMethod(me, nameof(EnemyStartPrefix))));
        }

        static void Try(Harmony h, string what, Action patch)
        {
            try { patch(); }
            catch (Exception e) { Plugin.Log.LogWarning("Could not listen to " + what + ": " + e.Message); }
        }

        /// <summary>A prefix, so it also runs on a machine where the game's own method throws part-way; the moon is
        /// taken from the levelID argument, as the game's method does (StartOfRound.levels[levelID]).</summary>
        static void LevelPrefix(RoundManager __instance, int levelID)
        {
            try
            {
                SelectableLevel level = null;
                var sor = StartOfRound.Instance;
                if (sor != null && sor.levels != null && levelID >= 0 && levelID < sor.levels.Length) level = sor.levels[levelID];
                if (level == null && __instance != null) level = __instance.currentLevel;
                Hollow.OnLevel(level);
            }
            catch (Exception e) { Plugin.Log.LogWarning("Landing: " + e.Message); }
        }

        static void VentPrefix(int enemyIndex)
        {
            try { Hollow.OnVent(enemyIndex); }
            catch (Exception e) { Plugin.Log.LogWarning("Vent: " + e.Message); }
        }

        static void EnemyStartPrefix(EnemyAI __instance)
        {
            try { Hollow.OnEnemyStart(__instance); }
            catch (Exception e) { Plugin.Log.LogWarning("Monster start: " + e.Message); }
        }
    }
}
