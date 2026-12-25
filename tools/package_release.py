"""python -I tools/package_release.py
Builds the mod in Release, checks the DLL has no test code, then makes the Thunderstore-format package
release/Lazy_Monsters-<version>.zip. It never posts anything. With --check it stops after the checks.

The build needs BepInEx, Harmony and LethalConfig from a mod manager profile and the game's Managed folder. The project
file has defaults for both; to use others set the environment variables LAZYMONSTERS_PROFILE (a profile folder, the one
that holds BepInEx) and LAZYMONSTERS_GAME_MANAGED (...\\Lethal Company_Data\\Managed)."""
import glob, json, os, re, struct, subprocess, sys, zipfile

R = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
at = lambda *p: os.path.join(R, *p)
src = at("src", "LazyMonsters")
read = lambda p: open(p, encoding="utf-8").read()
version = re.search(r"<Version>([0-9.]+)</Version>", read(os.path.join(src, "LazyMonsters.csproj"))).group(1)
assert int(version.split(".")[0]) == 0, "no 1.0.0 without explicit permission"
plugin = read(os.path.join(src, "Plugin.cs"))
assert f'Version = "{version}"' in plugin, "Plugin.cs has another version"
assert re.search(rf"^## {re.escape(version)}$", read(at("release", "CHANGELOG.md")), re.M), "no changelog entry for " + version

manifest = {
    "name": "Lazy_Monsters",
    "version_number": version,
    "website_url": "https://github.com/9-7-8/LC_LazyMonsters",
    "description": "Frees the textures of modded monsters while they aren't around and brings them back before you see them. Client-side. Starts in report-only mode: it frees nothing until you switch that off.",
    "dependencies": ["BepInEx-BepInExPack-5.4.2305"],
}
assert len(manifest["description"]) < 250, len(manifest["description"])
with open(at("release", "icon.png"), "rb") as f:
    assert struct.unpack(">II", f.read(24)[16:24]) == (256, 256), "the icon must be 256x256"

# The defaults the documents describe: nothing is freed until the player switches Report only off.
assert '"Report only", true' in plugin, "Report only is no longer on by default: the READMEs say it is"
assert '"Use bundle files", false' in plugin, "Use bundle files is no longer off by default: the READMEs say it is"
assert '"Which monsters", MonsterChoice.TestedList' in plugin, "Which monsters is no longer TestedList by default"

build = ["dotnet", "build", "-c", "Release", src, "-v", "q", "-nologo"]
for env, prop in (("LAZYMONSTERS_PROFILE", "Profile"), ("LAZYMONSTERS_GAME_MANAGED", "GameManaged")):
    if os.environ.get(env): build.append(f"-p:{prop}={os.environ[env]}")
subprocess.run(build, check=True)
dll = os.path.join(src, "bin", "Release", "netstandard2.1", "LazyMonsters.dll")
sources = glob.glob(os.path.join(src, "*.cs")) + glob.glob(at("bundle-reader", "BundleReader", "*.cs")) + [os.path.join(src, "LazyMonsters.csproj")]
for s in sources:
    assert os.path.getmtime(dll) >= os.path.getmtime(s), "build again: " + os.path.basename(s) + " is newer than the DLL"

# No test harness in a release build.
ilspy = os.path.join(os.path.expanduser("~"), ".dotnet", "tools", "ilspycmd")
listing = subprocess.run([ilspy, "-l", "c", dll], capture_output=True, text=True, check=True).stdout
classes = [l.split(None, 1)[1] for l in listing.splitlines() if l.startswith("Class ")]
assert "LazyMonsters.Plugin" in classes, "ilspycmd listed no classes: " + listing
test_code = [c for c in classes if any(w in c for w in ("SelfTest", "TestLog", "Smoke", "Probe", "OfflineTest", "BundleReaderTest"))]
assert not test_code, "the release DLL has test code: " + ", ".join(test_code)
code = subprocess.run([ilspy, dll], capture_output=True, text=True, encoding="utf-8", errors="replace")
assert code.returncode == 0 and "class Plugin" in code.stdout, "ilspycmd could not decompile the DLL: " + code.stderr[-300:]
found = sorted(set(re.findall(r"--ram-|--lm-|SelfTest|RamProbe|GetCommandLineArgs", code.stdout)))
assert not found, "the release DLL has test code in it: " + ", ".join(found)
print("no test code in the release DLL (" + str(len(classes)) + " classes)")
if "--check" in sys.argv: sys.exit(0)

out = at("release", f"Lazy_Monsters-{version}.zip")
inner = "BepInEx/plugins/LazyMonsters/LazyMonsters.dll"
with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as z:
    z.writestr("manifest.json", json.dumps(manifest, indent=2))
    for name in ("icon.png", "README.md", "CHANGELOG.md"): z.write(at("release", name), name)
    z.write(at("LICENSE"), "LICENSE")
    z.write(dll, inner)
with zipfile.ZipFile(out) as z:
    assert set(z.namelist()) == {"manifest.json", "icon.png", "README.md", "CHANGELOG.md", "LICENSE", inner}, z.namelist()
    for i in z.infolist(): print("  ", i.filename, i.file_size)
# private names, user paths, session ids: in the DLL, the icon and every packaged or published text
r = subprocess.run([sys.executable, "-I", at("tools", "check_private.py"), dll, at("release", "icon.png"), at("release", "README.md"), at("release", "CHANGELOG.md"), at("README.md"), at("DEVELOPERS.md")])
assert r.returncode == 0, "check_private found something"
print("PACKAGE", os.path.relpath(out, R), os.path.getsize(out) // 1024, "KB")
