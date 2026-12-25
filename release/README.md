# Lazy Monsters

**Big modpack with many monster mods?** Every monster mod keeps its textures in memory for the whole session, even for monsters you never meet. Lazy Monsters frees those textures while the monsters are not around and brings them back before you see them.

**This is a proof of concept, and it saves little.** In a 379-mod pack with the texture cap of 978's Performance Fixes at Half, it freed about 58 MB in orbit. Please read "What to expect" before you install it.

## What it does

- **In orbit and in the lobby**, the textures of modded monsters are freed.
- **When a moon loads**, the monsters that can spawn there get their textures back during the landing, a few per frame.
- **A monster the moon doesn't list** (spawned by another mod, for example) gets its textures back the moment it appears.
- Monsters, spawn lists, saves and the network are not changed.

## What it needs

Lethal Company v81 and BepInExPack. Client-side: each player chooses for themselves, and nobody else needs it. LethalConfig is optional.

## It starts in "report only"

With the default settings the mod frees nothing. It looks at every monster once in the lobby and writes `BepInEx/LazyMonsters/monsters.tsv`, which shows how much each monster's textures use and whether they can be freed. Settings are in `BepInEx/config/nine78.lazymonsters.cfg` and in LethalConfig.

1. Set `Report only` to off to let it free memory.
2. Set `Use bundle files` to on to cover more monsters. Many mods pack their textures in a way that needs it.
3. `Which monsters` starts at `TestedList`: Lethal Playtime, Beacon Anglers and Siren Head (the last two also need step 2). `All` tries every monster whose textures can be brought back; `Listed` uses your own list.

If a monster ever looks wrong, add its name to `Never` and tell us on GitHub.

## What to expect

Measured on 2026-12-24 in the 379-mod pack, hosting alone, texture cap at Half:

- All monster textures together used 140 MB. The mod could reach 63 MB of that.
- Freeing 57.5 MB lowered the game's memory use by 59 to 60 MB in orbit. On a moon the saving is smaller, because that moon's monsters are loaded again.
- Landing on Vow brought back 82 textures of 22 monsters in 0.08 seconds of work.
- A monster the moon doesn't list came back in 0.35 seconds when it appeared: one short hitch.

Without a texture cap the sizes are about four times larger. That figure is computed, not measured.

## What it can't do

- Mods that close their bundle after loading can't be freed. In the test pack that included Blood Witch, Biodiversity, Surfaced and Moonswept.
- Crunch-compressed textures can't be freed.
- The game's own monsters are never touched, and textures a monster shares with an item or prop are kept.

## Testing

Tested with scripted one-player runs on Lethal Company v81 in the 379-mod pack, and one run of two game copies on one PC. Only the three mods on the tested list were looked at in the game after their textures came back. Not yet played with a second player, and not tested over a long session.

## Source, licence and credits

[github.com/9-7-8/LC_LazyMonsters](https://github.com/9-7-8/LC_LazyMonsters) (GPL-3.0). For mod authors, the API and how it works: [developer notes](https://github.com/9-7-8/LC_LazyMonsters/blob/main/DEVELOPERS.md). The LZMA decoder is a C# port of the reference decoder in the LZMA specification (LZMA SDK by Igor Pavlov, public domain). Made with AI assistance (Claude).
