"""Compare the actual compiled probe records from three separate fixed builds."""
from pathlib import Path
import hashlib,json,sys
P=Path(sys.argv[1])
def previews(name):
 d={}
 for line in (P/(name+'-preview.txt')).read_text().splitlines():
  if len(line.split('|'))==8:k=line.split('|')[0];d[k]=[line]
  else:d[k].append(line)
 return d
def res(n):return dict(l.split() for l in (P/(n+'-resource.txt')).read_text().splitlines())
a,b,c=map(previews,['m126','m108','joint'])
assert set(c)==set(a)|set(b)
for k,v in c.items(): assert v==(b[k] if k.startswith('work-') else a[k]),k
ra,rb,rc=map(res,['m126','m108','joint'])
expected=dict(ra);expected.update({k:v for k,v in rb.items() if k.startswith('assets/workactivity/')})
assert rc==expected,(set(rc)^set(expected),[k for k in rc if rc.get(k)!=expected.get(k)])
report={
 'independentM126':'146d8701ed673db63227c9fb1705fe3027d7d2ea',
 'independentM108':'8bfa0a2427e59f514668f629f3a2615860f543f3',
 'commonMain':'6e78966755c0e97dd582b7bd3f252b43012bc86b',
 'preview':{k:{'source':'M108' if k.startswith('work-') else 'M126','samples':len(v)-1,'sha256':hashlib.sha256(('\n'.join(v)+'\n').encode()).hexdigest()} for k,v in sorted(c.items())},
 'resourceSha256':rc,
 'result':'all actual compiled samples and raw resource bytes match parent union'
}
print(json.dumps(report,ensure_ascii=False,indent=2))
