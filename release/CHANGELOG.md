# Changelog

## 0.1.0
- First version.
- Frees the textures of modded monsters while they are not around (in orbit and in the lobby) and brings them back when a moon that lists them loads, or when one appears.
- Two ways to bring a texture back: by its name from the mod's open bundle, and (setting `Use bundle files`, off by default) by reading it from the bundle file on disk.
- Starts in `Report only` mode: it looks at every monster once in the lobby, writes `BepInEx/LazyMonsters/monsters.tsv`, and frees nothing until you switch `Report only` off.
- `Which monsters` defaults to the tested list: Lethal Playtime, Beacon Anglers and Siren Head. The last two also need `Use bundle files` on.
- Measured on a 379-mod pack with the texture cap of 978's Performance Fixes at Half, host alone: freeing 57.5 MB of textures lowered the game's memory use by 59 to 60 MB.
- For other mods: `LazyMonsters.Api.EnsureLoaded`, `Api.IsHollow`, `Api.Keep`.
- Tested with one player, and in one automated two-player run on one PC. Not tested in a long session or with most monster mods.
