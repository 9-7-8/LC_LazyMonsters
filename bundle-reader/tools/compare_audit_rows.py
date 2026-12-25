import csv, sys, collections
audit = sys.argv[1]
want = {}
for a in sys.argv[2:]:
    tsv, key = a.split('=', 1)
    want[key] = tsv
ref = collections.defaultdict(list)
with open(audit, encoding='utf-8', newline='') as f:
    for r in csv.DictReader(f):
        if r['type'] == 'Texture2D' and r['file'] in want:
            ref[r['file']].append((r['path_id'], r['name'], r['w'], r['h'], r['fmt'], r['mips'], r['data_size']))
FM = {1:'Alpha8',3:'RGB24',4:'RGBA32',5:'ARGB32',10:'DXT1',12:'DXT5',25:'BC7',24:'BC6H',26:'BC4',27:'BC5',28:'DXT1Crunched',29:'DXT5Crunched',17:'RGBAHalf',20:'RGBAFloat',63:'R8'}
for key, tsv in want.items():
    ours = []
    for line in open(tsv, encoding='utf-8', newline='').read().split('\n')[1:]:
        if not line or line.startswith('#'): continue
        c = line.split('\t')
        ours.append((c[1], c[2], c[3], c[4], FM.get(int(c[5]), c[5]), c[6], c[14]))
    a, b = sorted(ours), sorted(ref[key])
    print(key, 'ours', len(a), 'audit', len(b), 'identical rows (pathId,name,w,h,format,mips,data size):', len(set(a) & set(b)), 'only ours', len(set(a) - set(b)), 'only audit', len(set(b) - set(a)))
    for x in sorted(set(a) - set(b))[:3]: print('   ours ', x)
    for x in sorted(set(b) - set(a))[:3]: print('   audit', x)
