"""Compares what bundle-reader-test extracted with what UnityPy reads from the same bundle.

usage: python -I check_unitypy.py <bundle file> <bundle offset> <extract dir>

<extract dir> holds index.tsv and one <cab>__<pathId>.raw per texture, as written by
`bundle-reader-test <bundle> --extract <dir>`. For every Texture2D UnityPy finds, the index fields
(name, width, height, format, mip count, colour space, data size, inline or stream) and the raw image
bytes are compared; the bytes byte for byte. Exit code 0 only when everything matches.
"""
import os
import re
import sys


def unescape(s):
    out, i = [], 0
    while i < len(s):
        c = s[i]
        if c == "\\" and i + 1 < len(s):
            i += 1
            out.append({"t": "\t", "n": "\n", "r": "\r", "h": "#"}.get(s[i], s[i]))
        else:
            out.append(c)
        i += 1
    return "".join(out)


def raw_name(cab, path_id):
    return re.sub(r"[^0-9A-Za-z\-._]", "_", cab) + "__" + str(path_id) + ".raw"


def main():
    if len(sys.argv) != 4:
        print(__doc__)
        return 2
    bundle, offset, out_dir = sys.argv[1], int(sys.argv[2]), sys.argv[3]
    try:
        import UnityPy
    except ImportError:
        print("  check: UnityPy is not installed; nothing compared")
        return 3

    index = {}
    with open(os.path.join(out_dir, "index.tsv"), encoding="utf-8", newline="") as f:
        lines = f.read().split("\n")
    for line in lines[1:]:
        if not line or line.startswith("#"):
            continue
        c = line.split("\t")
        index[(unescape(c[0]), int(c[1]))] = {
            "name": unescape(c[2]), "w": int(c[3]), "h": int(c[4]), "fmt": int(c[5]), "mips": int(c[6]),
            "cs": int(c[7]), "inline": c[11] == "1", "size": int(c[14]),
        }

    if offset:
        with open(bundle, "rb") as f:
            f.seek(offset)
            env = UnityPy.load(f.read())
    else:
        env = UnityPy.load(bundle)

    seen = meta_ok = bytes_ok = bytes_bad = meta_bad = missing = no_data = 0
    total = 0
    for obj in env.objects:
        if True:
            if obj.type.name != "Texture2D":
                continue
            cab_name = obj.assets_file.name
            path_id = obj.path_id
            seen += 1
            d = obj.read()
            inline = len(d.image_data) > 0
            if inline:
                raw = bytes(d.image_data)
            elif d.m_StreamData.size == 0:
                raw = b""  # an empty texture: nothing to fetch
            else:
                raw = bytes(d.get_image_data() or b"")
            key = None
            for k in index:
                if k[1] == path_id and k[0].lower() == str(cab_name).lower():
                    key = k
                    break
            if key is None:
                missing += 1
                print("  check: not in the index:", cab_name, path_id, d.m_Name)
                continue
            e = index.pop(key)
            theirs = {"name": d.m_Name, "w": d.m_Width, "h": d.m_Height, "fmt": int(d.m_TextureFormat),
                      "mips": d.m_MipCount, "cs": int(d.m_ColorSpace), "inline": inline, "size": len(raw)}
            if theirs == e:
                meta_ok += 1
            else:
                meta_bad += 1
                print("  check: fields differ for", d.m_Name, "\n    ours  ", e, "\n    theirs", theirs)
            if not raw:
                no_data += 1
                continue
            p = os.path.join(out_dir, raw_name(key[0], path_id))
            if not os.path.exists(p):
                bytes_bad += 1
                print("  check: no extracted file for", d.m_Name)
                continue
            with open(p, "rb") as f:
                ours = f.read()
            if ours == raw:
                bytes_ok += 1
                total += len(raw)
            else:
                bytes_bad += 1
                print("  check: BYTES DIFFER for", d.m_Name, len(ours), "vs", len(raw))
    extra = len(index)
    for k in index:
        print("  check: in the index but not found by UnityPy:", k)
    print("  check (UnityPy %s): %d Texture2D; fields equal %d, differ %d; image bytes equal %d (%d bytes), differ %d, "
          "no data %d; missing from the index %d, only in the index %d"
          % (UnityPy.__version__, seen, meta_ok, meta_bad, bytes_ok, total, bytes_bad, no_data, missing, extra))
    ok = seen > 0 and not (meta_bad or bytes_bad or missing or extra)
    print("  check: " + ("PASS" if ok else ("nothing to compare" if seen == 0 and not extra else "FAIL")))
    return 0 if ok or (seen == 0 and not extra) else 1


if __name__ == "__main__":
    sys.exit(main())
