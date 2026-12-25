# Lazy Monsters

A Lethal Company (v81, BepInEx 5) mod that frees the textures of modded monsters while they are not around and brings them
back before they are seen. Every monster mod's textures sit in memory for the whole session, whether the monster is ever
met or not. Lazy Monsters unloads them in orbit and in the lobby, and reloads them when a moon that lists the monster
loads, or when the monster appears.

Prefabs, network registration, spawn lists and saves are not touched. Each machine does this for itself, so it is
client-side: a lobby can mix players with and without the mod.

Status: 0.1.0, GitHub pre-release. Not on Thunderstore. Tested with one player only (see "How it was tested").

**With the default settings the mod frees nothing.** `Report only` is on: the mod looks at every monster once in the lobby
and writes a report. Freeing starts when the player switches `Report only` off.

## What to expect

The saving is modest. In the 379-mod test pack, with the texture cap of 978's Performance Fixes at Half, all monster
textures together are 140 MB, and the mod can reach 63 MB of that. Without a texture cap the sizes are about four times
larger (computed from the texture formats, not measured). See "Measured results" and "Known limits".

## How it works

### The scan
About 20 s after the player reaches the ship (`Scan delay seconds`), the mod looks at every `EnemyType` the game knows:
all moons' inside, outside and daytime lists plus `Resources.FindObjectsOfTypeAll`. For each one it collects the
materials of every renderer in `enemyPrefab` and `nestSpawnPrefab`, and every texture slot of those materials. The work is
spread over frames in 8 ms slices.

A texture is left alone (the keep set) when:
- a material that belongs to no monster uses it too (items, the ship, props),
- one of the monster materials using it is also on a renderer that is not part of a monster prefab,
- it was made at run time (negative instance ID),
- it is not a `Texture2D`.

What is left is that monster's set of textures that may be freed. Sizes are computed from width, height, format and mip
count, and follow the game's texture quality limit (`Profiler.GetRuntimeMemorySizeLong` returns 0 in the released game).
The game's own monsters are never freed: their textures are in no mod bundle, so there is no way to bring them back.

The scan writes `BepInEx/LazyMonsters/monsters.tsv`: a row per monster (size, route, bundle, mod), a row per moon, and a
totals row. The names in that file are the names the `Listed monsters` and `Never` settings take.

### Route 1: textures a bundle lists by name
Some bundles list their textures by name (`AssetBundle.GetAllAssetNames`). For those, the scan remembers texture to asset
name by calling `LoadAsset<Texture2D>` once for each image whose file name equals a wanted texture's name, only in the
bundles that hold that monster. The object returned is the one the materials already use, so nothing new is loaded. No
prefab is loaded by the scan.

- Free: `Resources.UnloadAsset(texture)`.
- Bring back: `bundle.LoadAsset<Texture2D>(name)`, then the result is set on every recorded material slot.

The bundle has to be open still. LethalLib, LethalLevelLoader and most loaders keep it open.

### Route 2: textures read from the bundle file (`Use bundle files`, off by default)
Many bundles hold textures without a name of their own, so Unity cannot load them one at a time. The data is still in the
file. For those the mod reads the file itself:

1. **List.** On a background thread, every file under `BepInEx/plugins` that starts with `UnityFS` is listed with the
   names of the files inside it. The list is kept in `BepInEx/cache/LazyMonsters/bundles.tsv`, by path, size and time. A
   loaded bundle is matched to its file by `"CAB-" + MD4(AssetBundle.name)`, else by file name.
2. **Index.** For each bundle that holds a monster with unnamed textures, the mod reads the bundle header, the block
   table and the asset file's object table, and for each `Texture2D` its width, height, format, mip count, colour space
   and where its image bytes are. A loaded texture is matched to an index entry by name, width, height, format and mip
   count. A match that is not unique is left alone and counted in the report.
3. **Cache.** Bundles packed with LZ4 are read in place. Bundles packed with LZMA have to be unpacked whole, so the
   matched textures' bytes are copied once into `BepInEx/cache/LazyMonsters/` (limit: `Cache size limit`). One test read
   per bundle goes through the same code the game will use; if it fails, nothing of that bundle is freed.
4. **Free.** The first time, the texture is the bundle's own object: `Resources.UnloadAsset`.
5. **Bring back.** A new `Texture2D` with the same size, format, mip count, name and sampler settings,
   `LoadRawTextureData(bytes)`, `Apply(false, true)`, then set on every recorded slot. There is no decoding: the bytes
   are already in the graphics card's format. This copy is the mod's own, so the next free is `Object.Destroy`; before
   that, every recorded slot is pointed at a 4 x 4 stand-in texture so a material copied meanwhile can be found and
   repaired.

The bundle reader (UnityFS, LZ4 and LZMA blocks, the object table, the `Texture2D` record for Unity 2022.3) is in
`bundle-reader/` and has no Unity references. Its output was compared byte for byte with UnityPy on two bundles.

Unity is touched on the main thread only. Background threads handle strings, numbers and files.

### When textures are freed
In orbit, `Orbit delay seconds` after the ship is back, and in the lobby after the scan. A monster is skipped when it is
not allowed by the settings, is wanted for the current moon, has an `EnemyAI` or nest in the scene, or when any scene
renderer uses its materials. A texture shared by several monsters is freed only when all of them can be.

In the same frame as the free, the mod goes through every material in memory once. A material that is not a monster's and
uses a texture about to be freed makes that texture kept for the rest of the session. Before each unload, every recorded
slot is checked to still point at the recorded texture.

### When textures are brought back
- `Load monsters = AtLanding` (default): when a moon starts loading, every monster in that moon's three lists with a
  spawn chance above zero is queued and loaded a few textures per frame (`Textures per frame`). Nothing is brought back
  on a moon where the game spawns no monsters (the Company).
- `Load monsters = WhenOneAppears`: a monster is loaded when a vent picks it, or at once when it spawns. Monsters with a
  nest still come back at landing.
- In both modes `EnemyAI.Start` is the catch-all for a monster the moon does not list (spawned by another mod, a dice
  roll, a command): its textures are loaded at once, in that frame.
- While anything is freed, the mod looks for `EnemyAI` and `EnemyAINestSpawnObject` in the scene every 2 s, and every
  `Repair check seconds` it goes through all materials (2 ms per frame) for one that shows a freed texture. Such a
  texture is brought back at once and kept from then on.

## Methods it patches

Three Harmony prefixes, each applied on its own; one that fails is logged and the others still work. None changes what
the game does.

| Method | Patch | Why |
|---|---|---|
| `RoundManager.GenerateNewLevelClientRpc(int randomSeed, int levelID, int moldIterations, int moldStartPosition, int[] syncDestroyedMold)` | prefix | A moon starts loading on every machine. The moon is `StartOfRound.levels[levelID]`; its monsters are queued. |
| `EnemyVent.SyncVentSpawnTimeClientRpc(int time, int enemyIndex)` | prefix | A vent picked a monster (`currentLevel.Enemies[enemyIndex]`), well before it comes out. It is queued. |
| `EnemyAI.Start()` | prefix | Catch-all: runs on every machine for every monster, however it was spawned. Its textures are loaded at once. |

Without a patch the mod reads `StartOfRound.Instance` (`inShipPhase`, `localPlayerController`, `levels`) from a coroutine
that runs four times a second, and every frame while textures are queued.

Process memory is read with `K32GetProcessMemoryInfo` (`PrivateUsage`) for the log lines.

## Settings (`BepInEx/config/nine78.lazymonsters.cfg`)

| Section / key | Default | Values |
|---|---|---|
| General / Enabled | true | true, false (needs a restart). Off: the mod does nothing at all. |
| General / Report only | true | true: scan and report, nothing is freed. false: textures are freed and brought back. |
| General / Use bundle files | false | true turns route 2 on. Counts from the next scan. |
| General / Load monsters | AtLanding | AtLanding, WhenOneAppears. Counts from the next landing. |
| Monsters / Which monsters | TestedList | TestedList, All, Listed. Counts from the next time the ship is in orbit. |
| Monsters / Listed monsters | (empty) | Names separated by commas, used with Listed: a monster, its mod (DLL name) or its bundle, as written in `monsters.tsv`. |
| Monsters / Never | (empty) | Names that are never touched, whatever the other settings say. |
| Advanced / Scan delay seconds | 20 | 5 to 120 |
| Advanced / Orbit delay seconds | 10 | 2 to 120 |
| Advanced / Textures per frame | 4 | 1 to 32 |
| Advanced / Search every bundle | false | true looks for a monster's textures in every open bundle. It finds more and may load a few textures that were not loaded before. |
| Advanced / Repair check seconds | 20 | 5 to 300 |
| Advanced / Cache size limit | 2048 | 0 to 65536 MB of disk for the route 2 cache. A bundle that does not fit is skipped. |
| Advanced / Reloaded textures follow the texture cap | true | true: a texture brought back by route 2 follows the game's texture quality limit as the original did. |

The tested list in this version is Lethal Playtime, Beacon Anglers and Siren Head. Lethal Playtime's textures have names
(route 1). Beacon Anglers and Siren Head have none, so they are only freed with `Use bundle files` on.

All settings are registered with LethalConfig (soft dependency). `Enabled` and `Scan delay seconds` are marked as
needing a restart there.

The description of `Use bundle files` in the settings file still says "Not tested in the game yet". That text is older
than the runs below.

## For other mods

```csharp
LazyMonsters.Api.EnsureLoaded(EnemyType enemyType);  // bring its textures back now (blocking); kept until the ship is next in orbit after a landing
bool hollow = LazyMonsters.Api.IsHollow(enemyType);  // true while at least one of its textures is freed
LazyMonsters.Api.Keep(enemyType);                    // never free this monster for the rest of the session; brings it back if freed
```

All three are safe to call at any time, also when the mod is off or has not scanned yet. A mod that shows a monster
somewhere unusual (a bestiary picture, a plush, a copy of its material) should call `EnsureLoaded` first. Plugin GUID:
`nine78.lazymonsters`.

## Measured results

Measured on 2026-12-24 on Lethal Company v81 in a 379-mod pack, host alone, with the texture cap of 978's Performance
Fixes at Half. Memory is process commit (private bytes from Windows).

| What | Result |
|---|---|
| All monster textures together | 140 MB |
| Of it reachable by name (route 1) | 29 MB |
| Of it reachable from bundle files (route 2) | 34 MB |
| Freed in orbit, both routes, `Which monsters = All` | 57.5 MB by the mod's count; process commit 59 to 60 MB lower 8 s later (two runs) |
| Landing on Vow | 82 textures of 22 monsters brought back in 0.08 s of work, longest frame 8 ms |
| A monster the moon does not list (a Beacon angler on Vow) | 22 textures back from the bundle file in 0.35 s when it appeared, in one frame |
| Listing the bundle files | 3.4 s on the first launch, 0.4 s after (2,243 bundles) |
| Cache folder | 40 MB |
| The scan | 0.2 s of work; commit the same before and after |

Without a texture cap the sizes are about four times larger. That figure is computed, not measured.

The saving holds in orbit and in the lobby. On a moon, that moon's monsters are loaded again, so the saving there is
smaller: on Vow, 82 of the 107 freed textures came back.

Commit does not drop in the frame of the free. It had dropped by the reading 8 s later.

## How it was tested

One player (the host, alone), scripted runs on a test profile of the 379-mod pack with Blame Finder and a local probe
plugin recording commit, all on 2026-12-24:

- Report only: two runs. The scan changed nothing and loaded no new texture.
- Route 1 only, Smiling Critters and Lethal Playtime listed: two runs with three free and bring-back cycles (Vow, the
  Company, Vow again). No error or warning from the mod.
- Both routes, `Which monsters = All`: three runs with a landing on Vow. 107 textures of 25 monsters freed. Pictures
  taken in the game after a free and bring-back showed Huggy Wuggy and Miss Delight (Lethal Playtime, route 1) and a
  Beacon angler and Siren Head (route 2) fully textured: no white, black or pink surface. There was no picture without
  the mod to compare against.
- One run landing at the Company: nothing was brought back there, as intended.
- Blame Finder named this mod for no error in any run.
- Outside the game: the bundle reader against UnityPy on one LZ4 and one LZMA bundle (all fields and bytes equal), and
  the file list and cache on the pack's plugins folder (2,244 bundles; every matched texture read back byte for byte).

Not tested:

- **Two players: one run of two game copies on one PC over LAN (2026-12-24; Lethal Playtime, Beacon Anglers and Siren Head, both routes on). Host and guest each freed 17 textures in orbit and brought 13 back on Vow, no error or warning from the mod, and the test's host and guest facts matched (0 differences). Not looked at: how the monsters appear on the guest's screen.**
- A long session (many landings, many free and bring-back cycles).
- Most monster mods. Only the three on the tested list were looked at in the game after a bring-back, and only once
  each.
- The default settings as shipped with `Report only` switched off and nothing else changed (the tested list was filled
  after the last run).
- `Load monsters = WhenOneAppears`, apart from the one Beacon angler above.
- The texture cap at Max1024 or Off.
- Leaving to the main menu and hosting again.

## Known limits

- **Mods that close their bundle cannot be freed.** The report shows them as `bundle closed`. In the test pack that was
  Blood Witch, SCP-1507, Biodiversity, Surfaced, Moonswept and SCP-682.
- **Crunch-compressed textures cannot be freed**, nor textures in a format the graphics card does not take as raw bytes
  (78 textures in the test pack).
- Bundles embedded in a DLL or loaded from memory have no file to read, so route 2 does not cover them.
- The game's own monsters are never freed.
- More than half of the monster texture memory in the test pack (81 of 140 MB) was shared with something else or
  otherwise kept.
- A texture a monster's script holds in its own field and assigns later (a second skin, a phase change) is not seen by
  the scan. If it also sits in a material slot at scan time it can be freed, and the script's reference goes stale.
- A sprite or UI image that holds a monster texture directly, not through a material, is not seen either.
- A monster whose class does not call `base.Start()` is only caught by the 2-second scene check, so with
  `WhenOneAppears` it can be untextured for up to 2 s.
- A monster the moon does not list costs one long frame when it appears (0.35 s measured for 22 textures by route 2).
- If a route 2 texture cannot be brought back (Unity refuses the bytes), the monster stays untextured until a restart.
  The error is logged and that texture is never freed again. This did not happen in the test runs.
- With the texture cap at Max1024, textures over 1024 px are replaced by run-time copies, which the scan keeps. Those
  are not freed.
- Cache files of mods that were removed are not deleted.
- With `Report only` on and `Use bundle files` on, the index and the cache are still made, because the report needs
  them.

## Files

- `src/LazyMonsters/Plugin.cs`: settings, start-up and the public `Api`.
- `src/LazyMonsters/Scanner.cs`: the scan. `Report.cs`: `monsters.tsv`.
- `src/LazyMonsters/Hollow.cs`: the loop, who may be freed, freeing, bringing back, the repair check.
- `src/LazyMonsters/Patches.cs`: the three Harmony patches.
- `src/LazyMonsters/Route2.cs`, `BundleMap.cs`, `BundleCache.cs`: route 2.
- `src/LazyMonsters/Memory.cs`: texture sizes and process commit. `LethalConfigSupport.cs`: LethalConfig registration.
- `bundle-reader/`: the bundle file reader, its console test and the comparison scripts. Compiled into the mod's DLL.
- `src/OfflineTest/`: console test of the file list and cache on real files. Not part of the mod.
- `tools/package_release.py`: builds the release zip and refuses test code or private names; `tools/check_private.py`;
  `tools/make_icon.py`.
- `bundle-reader/NOTES.md`: working notes on the offline bundle reader, kept as written.

## Build

`dotnet build -c Release src/LazyMonsters`. The project file points at a local game install and a mod manager profile for
its references; override with `-p:GameManaged=<...\Lethal Company_Data\Managed> -p:Profile=<profile folder>`.
`python -I tools/package_release.py` makes `release/Lazy_Monsters-<version>.zip`; it takes the same two paths from the
environment variables `LAZYMONSTERS_GAME_MANAGED` and `LAZYMONSTERS_PROFILE`.

## Licence

GPL-3.0. The LZMA decoder in `bundle-reader/` is a C# port of the reference decoder in the LZMA specification (LZMA SDK
by Igor Pavlov, public domain). Made with AI assistance (Claude).
