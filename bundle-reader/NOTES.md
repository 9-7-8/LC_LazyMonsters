---
by: claude
reviewed: no
date: 2026-12-24
---

# Bundle reader: notes on the offline part of route 2

Claude's draft. Everything here was run outside the game, on .NET 8, on the pack's own bundle files (read only).

## What is here

| Path | What |
|---|---|
| `BundleReader/` | The library, `LazyMonsters.BundleReader.dll` (netstandard2.1, no Unity or other references, about 40 KB). |
| `BundleReaderTest/` | The console test, `bundle-reader-test` (net8.0). `--help` lists the options. |
| `tools/check_unitypy.py` | Run by `--check`: compares the index fields and every extracted file with UnityPy, byte for byte. |
| `tools/sweep_audit.py`, `tools/compare_audit_rows.py` | Run the test over every bundle listed in the audit's `bundles.csv`, one at a time, and compare with `rows.csv`. |
| `work/` | Scratch (ignored by git): index files and the sweep logs from these runs. |

Build: `dotnet build -c Release` in this folder (0 warnings, 0 errors).

Library parts: `Lz4.cs` (own LZ4 block decoder), `LzmaDecoder.cs` (a port of the reference decoder in the LZMA
specification, LZMA SDK, public domain; origin noted in the file), `BundleFile.cs` (UnityFS header, block table,
file list, random-access reads), `SerializedFile.cs` (asset file header, types, object table, the Texture2D record),
`BundleIndex.cs` (the index, the cache file, extraction).

## What works

- UnityFS versions 6 to 8: header, block and file directory (uncompressed, LZ4/LZ4HC or LZMA directory), blocks that are
  uncompressed, LZ4, LZ4HC or LZMA, bundles that start at an offset inside another file (a DLL resource; `--offset`,
  or `--scan` to find it).
- Serialized files of format 17 to 22 (2022.3 writes 22): object table, type trees. A Texture2D is read through its
  type tree when the file has one (any field order, so other Unity versions work), else with the fixed 2022.3 layout.
  The fixed layout refuses files that are not 2022.3 unless forced.
- Per Texture2D: name, width, height, format, mip count, colour space, image count, dimension, readable, crunched or
  not, inline or stream, and the offset and size of the bytes in the bundle's unpacked data.
- Extraction of one texture reads only the LZ4 blocks it covers. An LZMA block is unpacked whole on first touch, into
  memory or (`BundleOptions.SpillDirectory`, `--temp`) into a temporary file that is deleted on close, so a 478 MB
  bundle does not have to sit in memory.
- Index cache file: tab-separated text, a header line with file size, file time, bundle offset, engine version and
  compression, then one line per texture. `BundleIndex.Matches` tells whether the bundle file is still the same.
- Loose `.assets` files (no bundle) can be indexed and extracted too; that is how the no-type-tree path was tested.

## What was verified, and how

**Against UnityPy 1.25.4, byte for byte** (`--extract <dir> --check`; UnityPy's `image_data` for inline data,
`get_image_data()` for stream data):

| Bundle | Kind | Textures | Fields equal | Image bytes equal | Bytes compared |
|---|---|---|---|---|---|
| BeaconAnglers `anglerfish` | LZ4HC, 829 blocks | 25 | 25 | 25 | 104,596,120 |
| DinguPet `DinguPet.dll` at 51524 | LZ4HC, embedded in a DLL | 15 | 15 | 15 | 67,109,264 |
| SmilingCritters `smilingcritters` | LZMA, named textures | 111 | 111 | 111 | 102,084,760 |
| Surfaced `seamineassets` | LZMA, 4 crunched | 14 | 14 | 14 | 39,651,154 |
| SCPFoundationDungeonFork `scpcb_dungeon` | LZMA, 2022.3.62f2, 1 inline | 435 | 435 | 435 | 144,273,264 |
| LethalCasino `lethalcasinoassets` | LZMA, large (158 MB, 478 MB unpacked) | 275 | 275 | 275 | 374,016,440 |
| GoodItemScan `GoodItemScan.AssetBundle` | LZMA, 1 inline, 1 empty texture | 5 | 5 | 4 (1 has no data) | 2,621,440 |
| Atomics_Cosmetics `niko_scarf.cosmetics` | LZMA, Unity 2022.1.23f1 | 1 | 1 | 1 | 334,044 |
| **Total** | | **881** | **881** | **880** | **834,686,486** |

No differences in any of them. Fields compared: name, width, height, format, mip count, colour space, inline or
stream, data size.

**Against the audit (`rows.csv`), fields only, no bytes:**

- The first six bundles of the table plus vanilla `sharedassets1.assets`: every row identical on path ID, name, width, height,
  format, mip count and data size (25, 15, 111, 14, 435, 275 and 370 rows).
- Sweep of every non-vanilla bundle in `bundles.csv` up to 20 MB on disk: **2,227 bundles, 2,227 read without error,
  0 problems, 7,700 textures (4,127,913,418 bytes), 2,227 of 2,227 bundles identical to the audit** on path ID, width,
  height, mip count and data size. 2,216 LZMA, 8 LZ4HC, 3 uncompressed; 17 engine versions from 2021.3.3f1 to
  2022.3.62f3; 461 inline textures. 441 s for the whole sweep, one bundle at a time.
- With the five bundles over 20 MB from the table that is 2,232 of the 2,261 non-vanilla bundles in the audit.
  **Not run: 29 bundles over 20 MB** (moon scenes, two large cosmetics, `lethalplaytime` and others).

**The fixed 2022.3 layout (no type tree):**

- In the sweep each bundle was read twice, through the type tree and with the fixed layout. The other 2,183 bundles (2022.3.x, and two
  from 2021.3.3f1) showed no disagreement; how many of those hold no texture at all, and so agree trivially, was not
  counted. All 44 bundles made by 2022.1.23f1 failed the fixed layout
  with an error (never a silently wrong record), which is what the version gate is for.
- `sharedassets1.assets` (2022.3.62f2, no type trees) read with the fixed layout: 370 textures, all 370 rows equal to
  the audit. Its bytes were not compared with UnityPy.

**The cache file:** for the first six bundles of the table and `sharedassets1.assets`, saved, loaded and compared
field by field: no differences. In the sweep the audit comparison was made on the saved cache file itself.

## Timings

.NET 8, Release, this laptop, one run each, other programs running. Mono in the game will be slower; not measured.

| Bundle | On disk | Unpacked | Open | Index | One texture after a fresh open | All textures to files |
|---|---|---|---|---|---|---|
| `anglerfish` (LZ4HC) | 62.1 MB | 108.5 MB | 4.0 ms | 29.7 ms (10 of 829 blocks) | 5.6 MB: 6.5 ms (44 blocks); 87 KB: 0.4 ms (1 block) | 25 in 454 ms |
| `DinguPet.dll` (LZ4HC) | 27.3 MB | 73.6 MB | 2.9 ms | 20.2 ms (8 of 562 blocks) | 5.6 MB: 5.8 ms; 1.4 MB: 1.8 ms | 15 in 166 ms |
| `seamineassets` (LZMA) | 19.8 MB | 40.5 MB | 2.6 ms | 1,587 ms | 1,297 ms and 1,349 ms | 14 in 85 ms after the unpack |
| `scpcb_dungeon` (LZMA, temp file) | 44.5 MB | 168.0 MB | 3.5 ms | 3,430 ms | 3,330 ms and 3,267 ms | 435 in 1,720 ms after the unpack |
| `smilingcritters` (LZMA, in memory) | 83.8 MB | 190.4 MB | 3.5 ms | 6,084 ms | 6,380 ms and 5,784 ms | 111 in 610 ms after the unpack |
| `lethalcasinoassets` (LZMA, temp file) | 158.4 MB | 477.7 MB | 2.9 ms | 11,542 ms | 10,719 ms and 12,902 ms | 275 in 1,414 ms after the unpack |

LZ4: a texture costs a file read plus about 1 ms per MB. LZMA: every first touch costs the whole bundle, 25 to 50 MB
of unpacked data per second here, whatever the texture's size; after that reads are copies. So for LZMA the index
and the extraction must happen in the same pass (one unpack), as the design already says.

## Formats seen

DXT1, DXT5, BC7, RGBA32, RGB24, Alpha8, ARGB32, ARGB4444, DXT1Crunched, DXT5Crunched (841 crunched textures in the
sweep), and two numbers that are not in `UnityEngine.TextureFormat`: 11 (DXT3, 5 textures) and 8 (BGR24, 1 texture).
`TextureEntry.IsLoadable` is false for crunched textures, for 8 and 11, for anything that is not a single 2D image,
and when the data size is not what format, size and mip count predict. In all bundles run, no texture with a known
format had an unexpected size.

## What failed or is not handled

- Nothing failed in the runs above. One bug was found and fixed on the way: an empty texture (0x0, no data; five
  bundles have a "Font Texture" like that) was rejected; it is now listed as "without data".
- The 29 bundles over 20 MB that were not run (see above).
- No type tree and not Unity 2022.3: refused. All mod bundles seen carry type trees, so this only matters for the
  game's own files.
- UnityFS before version 6, the old `UnityRaw`/`UnityWeb` formats, encrypted bundles, the 2019.4 header padding
  quirk: not handled.
- Texture2DArray, Cubemap, Texture3D, Sprite atlases as such: not listed (only class 28, Texture2D). A Texture2D with
  more than one image or stripped mips is listed but not marked loadable. None with stripped mips were seen.
- Crunched textures: found and their raw bytes extracted (and equal to UnityPy's), but nothing decodes them.
- LZMA speed: plain port, not tuned. One bundle at a time, one thread.
- The byte comparison used UnityPy as the only reference. Nothing here was loaded by Unity itself.

## What the in-game part will need

- Matching: a loaded `Texture2D` has no path ID. Match by name + width + height + format + mip count; names repeat
  inside a bundle, so duplicates with identical fields need a rule (skip them, or compare a hash of the top mip).
- `new Texture2D(width, height, format, mipCount, linear: entry.IsLinear)`, `LoadRawTextureData(bytes)`,
  `Apply(false, true)`: **assumed, not tested**. In particular that the bundle's byte order of mips and the sRGB flag
  give the same picture, and that the texture cap (Performance Fixes) is applied to our copy as well.
- Unity keeps the bundle file open. The reader opens it read-only with sharing allowed; **assumed** to work while the
  game holds it, not tested.
- LZMA bundles: one unpack per bundle version, in the background, index and extraction in the same pass, with
  `SpillDirectory` set so memory stays flat; then the per-texture cache files are what the game reads. Expect the
  unpack to be slower on Mono than the numbers above.
- Embedded bundles (a DLL resource) need the offset: `BundleFile.FindEmbedded` gives it (32 ms for a 27 MB DLL).
- Bundles loaded from memory or a stream by a mod have no file path; those cannot be indexed this way.
- `BundleFile` is not thread safe: one instance per thread, or a lock.
- Cache key today: file size, file time, bundle offset. The index holds offsets into the unpacked data, so it is only
  valid for that exact file.
