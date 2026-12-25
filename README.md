# Lazy Monsters

A Lethal Company mod that frees the textures of modded monsters while they are not around and brings them back before
you see them. It is meant for big modpacks with many monster mods that are short on memory.

**This is a proof of concept, and it saves little.** In a 379-mod pack with the texture cap of 978's Performance Fixes
at Half, it freed about 58 MB in orbit. Install it if you want to try the idea, not to fix a memory problem.

**With the default settings it frees nothing.** `Report only` is on: the mod looks at every monster once in the lobby
and writes a report. Freeing starts when you switch `Report only` off.

## What you get

- In orbit and in the lobby, the textures of modded monsters are freed.
- When a moon loads, the monsters that can spawn there get their textures back during the landing, a few per frame.
- A monster the moon doesn't list (spawned by another mod, for example) gets its textures back the moment it appears.
- A report, `BepInEx/LazyMonsters/monsters.tsv`: how much each monster's textures use and whether they can be freed.
- Monsters, spawn lists, saves and the network are not changed.

## What it needs

- Lethal Company v81 and BepInEx 5 (BepInExPack).
- Client-side: each player chooses for themselves, and a lobby can mix players with and without it.
- Optional: LethalConfig to change settings in game.

## Settings

In `BepInEx/config/nine78.lazymonsters.cfg`, or in LethalConfig. The ones that matter:

- `Report only` (on): switch it off to let the mod free textures.
- `Use bundle files` (off): switch it on to cover monsters whose textures have no name of their own. Many mods pack
  their textures that way.
- `Which monsters` (`TestedList`): Lethal Playtime, Beacon Anglers and Siren Head. Beacon Anglers and Siren Head also
  need `Use bundle files`. `All` tries every monster whose textures can be brought back; `Listed` uses your own list.
- `Never`: names of monsters that are never touched. Use it if a monster ever looks wrong.

The full table is in [DEVELOPERS.md](DEVELOPERS.md).

## Install

Unzip a [release](https://github.com/9-7-8/LC_LazyMonsters/releases) into your profile's `BepInEx/plugins` folder.
It is not on Thunderstore.

## What to expect

Measured on 2026-12-24 in the 379-mod pack, hosting alone, texture cap at Half:

- All monster textures together used 140 MB. The mod could reach 63 MB of that.
- Freeing 57.5 MB lowered the game's memory use by 59 to 60 MB in orbit. On a moon the saving is smaller, because that
  moon's monsters are loaded again.
- Landing on Vow brought back 82 textures of 22 monsters in 0.08 seconds of work.
- A monster the moon doesn't list came back in 0.35 seconds when it appeared: one short hitch.

Without a texture cap the sizes are about four times larger. That figure is computed, not measured.

## Known limits

- Mods that close their bundle after loading can't be freed. In the test pack that was Blood Witch, SCP-1507,
  Biodiversity, Surfaced, Moonswept and SCP-682.
- Crunch-compressed textures can't be freed, nor can textures in bundles embedded in a DLL.
- The game's own monsters are never freed, and textures a monster shares with an item or prop are kept.
- With the texture cap at Max1024, textures over 1024 px are not freed.
- If a texture read from a bundle file can't be brought back, the monster stays untextured until a restart. This did
  not happen in the test runs.

## Testing

Tested with scripted one-player runs on Lethal Company v81 in the 379-mod pack, and one run of two game copies on one
PC. Only the three mods on the tested list were looked at in the game after their textures came back. Not yet played
with a second player, and not tested over a long session.

## Licence and credits

GPL-3.0, see [LICENSE](LICENSE). The LZMA decoder in `bundle-reader/` is a C# port of the reference decoder in the
LZMA specification (LZMA SDK by Igor Pavlov, public domain). Made with AI assistance (Claude).

How it works, the game methods it patches, the API for other mods and the full test notes: [DEVELOPERS.md](DEVELOPERS.md).
Changes: [release/CHANGELOG.md](release/CHANGELOG.md).
