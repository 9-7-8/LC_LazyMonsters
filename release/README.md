# Lazy Monsters

**Big modpack with many monster mods?** Every monster mod keeps its textures in memory for the whole session, even for monsters you never meet. Lazy Monsters frees those textures while the monsters are not around and brings them back before you see them.

This is an early version, and the saving is modest. Please read "What to expect" before you install it.

## What it does

- **In orbit and in the lobby**, the textures of modded monsters are freed.
- **When a moon loads**, the monsters that can spawn there get their textures back during the landing, a few per frame, so none appears untextured.
- **A monster the moon doesn't list** (spawned by another mod, for example) gets its textures back the moment it appears.
- Monsters, spawn lists, saves and the network are not changed. It is client-side: each player chooses for themselves, and nobody else needs it.

## It starts switched to "report only"

With the default settings the mod frees nothing. It looks at every monster once in the lobby and writes `BepInEx/LazyMonsters/monsters.tsv`, which shows how much each monster's textures use and whether they can be freed.

To let it free memory:

1. Set `Report only` to off (in LethalConfig or the settings file).
2. To cover more monsters, set `Use bundle files` to on. Many mods pack their textures in a way that needs it.
3. `Which monsters` starts at `TestedList`: Lethal Playtime, Beacon Anglers and Siren Head. Beacon Anglers and Siren Head also need step 2. Set it to `All` to try every monster whose textures can be brought back, or `Listed` to name your own.

If a monster ever looks wrong, add its name to `Never` and tell us on GitHub.

## What to expect

Measured on 2026-12-24 in a 379-mod pack, with the texture cap of 978's Performance Fixes at Half, hosting alone:

- All monster textures together used 140 MB. The mod could reach 63 MB of that: 29 MB by the first method and 34 MB by reading bundle files.
- Freeing 57.5 MB lowered the game's memory use by 59 to 60 MB.
- Landing on Vow brought back 82 textures of 22 monsters in 0.08 seconds of work. The longest frame was 8 milliseconds.
- A monster the moon doesn't list came back from its bundle file in 0.35 seconds when it appeared. That is one short hitch.
- With `Use bundle files` on, the first launch spends 3.4 seconds listing bundle files in the background (0.4 seconds after that), and the cache folder took 40 MB of disk.

Without a texture cap, textures are about four times larger, so the saving should be about four times larger too. That is computed, not measured.

On a moon, that moon's monsters are loaded again, so the saving there is smaller than in orbit.

## What it can't do

- Mods that close their bundle after loading can't be freed. In the test pack that included Blood Witch, Biodiversity, Surfaced and Moonswept.
- Crunch-compressed textures can't be freed.
- The game's own monsters are never touched.
- Textures a monster shares with an item or prop are kept.

## Settings (`BepInEx/config/nine78.lazymonsters.cfg`, also in LethalConfig)

| Setting | Default | What it does |
|---|---|---|
| General / Enabled | true | Off: the mod does nothing. Takes effect after a restart. |
| General / Report only | true | On: only the report, nothing is freed. Off: textures are freed and brought back. |
| General / Use bundle files | false | On: textures without a name of their own can be freed too, and are read back from the mod's bundle file. |
| General / Load monsters | AtLanding | AtLanding: a moon's monsters come back during the landing. WhenOneAppears: a monster comes back when the game picks it, which saves more and may cost a short hitch. |
| Monsters / Which monsters | TestedList | TestedList, All or Listed. |
| Monsters / Listed monsters | (empty) | Names separated by commas, as written in `monsters.tsv`. Used with Listed. |
| Monsters / Never | (empty) | Names that are never touched. |

The Advanced section has delays, the number of textures loaded per frame and the cache size limit.

## For mod authors

If your mod shows a monster somewhere unusual (a bestiary picture, a plush), call `LazyMonsters.Api.EnsureLoaded(enemyType)` first. `Api.IsHollow` and `Api.Keep` are there too. Details are on GitHub.

## Testing

Tested on Lethal Company v81 with a 379-mod pack, hosting alone, on 2026-12-24. Huggy Wuggy and Miss Delight (Lethal Playtime), a Beacon angler and Siren Head were looked at in the game after their textures were freed and brought back, and all were fully textured.

Not tested:

- **Two players: one automated run only** (two game copies on one PC, 2026-12-24): both sides freed and brought back their textures with no errors. How the monsters look on the guest's screen was not checked.
- A long session with many landings.
- Most monster mods. Only the three on the tested list were looked at in the game.

Made with AI assistance (Claude).
