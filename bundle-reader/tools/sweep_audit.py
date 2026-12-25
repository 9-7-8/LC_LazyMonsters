import csv, os, subprocess, sys, time, re, collections
audit, plugins, exe, maxdisk = sys.argv[1], sys.argv[2], sys.argv[3], int(sys.argv[4])
mindisk = int(sys.argv[5]) if len(sys.argv) > 5 else 0
ref = collections.defaultdict(lambda: [0, 0, []])
with open(os.path.join(audit, 'rows.csv'), encoding='utf-8', newline='') as f:
    for r in csv.DictReader(f):
        if r['type'] == 'Texture2D' and r['group'] != 'vanilla':
            k = (r['file'], r['emb_off'])
            ref[k][0] += 1
            ref[k][1] += int(r['data_size'] or 0)
            ref[k][2].append((r['path_id'], r['name'], r['w'], r['h'], r['mips'], r['data_size']))
bundles = []
with open(os.path.join(audit, 'bundles.csv'), encoding='utf-8', newline='') as f:
    for r in csv.DictReader(f):
        if r['group'] == 'vanilla': continue
        if mindisk <= int(r['disk']) <= maxdisk: bundles.append(r)
print(len(bundles), 'bundles to do')
st = collections.Counter(); t0 = time.time(); comp = collections.Counter(); fmts = collections.Counter(); eng = collections.Counter()
fixeng = collections.Counter(); tex = 0; texbytes = 0; inline = 0; crunched = 0; fixeddiff = 0; rowmatch = 0; rowdiff = 0
tmp = os.path.join(sys.argv[6] if len(sys.argv) > 6 else '.', 'sweep-idx.tsv')
for r in bundles:
    p = os.path.join(plugins, r['file'])
    if not os.path.exists(p): st['file gone'] += 1; continue
    if r['emb_off'] == '0' and os.path.getsize(p) != int(r['disk']): st['file changed since audit'] += 1; continue
    if os.path.exists(tmp): os.remove(tmp)
    out = subprocess.run([exe, p, '--offset', r['emb_off'], '--compare-fixed', '--index-out', tmp], capture_output=True, text=True, encoding='utf-8', errors='replace')
    o = out.stdout + out.stderr
    if out.returncode != 0:
        st['FAILED'] += 1; print('FAILED', r['file'], r['emb_off'], o.strip().splitlines()[-1][:300] if o.strip() else ''); continue
    st['ok'] += 1; comp[r['comp']] += 1
    m = re.search(r'engine (\S+),', o); eng[m.group(1) if m else '?'] += 1
    for l in o.splitlines():
        if ('PROBLEM' in l or 'COMPARE' in l) and 'fixed layout' not in l and 'differs' not in l: print(r['file'], l)
    m = re.search(r'compare type tree with fixed layout: (\d+) textures, (\d+) differences, (\d+) problems', o)
    if m and (m.group(2) != '0' or m.group(3) != '0'): fixeddiff += 1; fixeng[r['engine']] += 1
    ours = []
    with open(tmp, encoding='utf-8', newline='') as f:
        for line in f.read().split('\n')[1:]:
            if not line or line.startswith('#'): continue
            c = line.split('\t')
            ours.append(c)
    tex += len(ours)
    for c in ours:
        texbytes += int(c[14]); inline += c[11] == '1'; fmts[int(c[5])] += 1
    k = (r['file'], r['emb_off'])
    rn, rb, rrows = ref.get(k, [0, 0, []])
    a = sorted((c[1], c[3], c[4], c[6], c[14]) for c in ours)
    b = sorted((x[0], x[2], x[3], x[4], x[5]) for x in rrows)
    if a == b: rowmatch += 1
    else:
        rowdiff += 1; print('ROWS DIFFER', r['file'], 'ours', len(ours), sum(int(c[14]) for c in ours), 'audit', rn, rb, 'only ours', sorted(set(a)-set(b))[:3], 'only audit', sorted(set(b)-set(a))[:3])
if os.path.exists(tmp): os.remove(tmp)
print('status', dict(st), 'compression', dict(comp), 'engine', dict(eng))
print('textures', tex, 'bytes', texbytes, 'inline', inline, 'formats', dict(fmts))
print('bundles whose texture rows (pathId,w,h,mips,data size) equal the audit:', rowmatch, 'differ:', rowdiff, '; fixed-layout disagreements:', fixeddiff, dict(fixeng))
print('seconds', round(time.time() - t0, 1))
