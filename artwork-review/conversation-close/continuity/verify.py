"""Verify the original shallow-nod registration and independent product sequence."""
from pathlib import Path
from PIL import Image,ImageDraw
import numpy as np,json,hashlib
from register import make_cells
P=Path(__file__).resolve().parent;ROOT=P.parents[2];A=ROOT/'src/HagoromoChan.Desktop/Assets'
base=Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,288,368));b=np.array(base)
o=np.array(Image.open(P/'source.png').convert('RGBA'))
assert hashlib.sha256(o.tobytes()).hexdigest()=='b49e6d1a93eb88271dd6dba32c8a61317e3f686684a367cfb0972e63a46b979c'
sheet=Image.open(A/'LocalActions/conversation-close.png').convert('RGBA');assert sheet.size==(4*288,368)
cells=[sheet.crop((i*288,0,(i+1)*288,368)) for i in range(4)];raw=[np.array(c) for c in cells]
assert all(np.array_equal(a,np.array(c)) for a,c in zip(raw,make_cells()))
TOPS=[13,16,19,12];ORDER=[0,1,2,1,3];MS=[60,60,390,65,60];assert sum(MS)==635

def geometry(a):
    r,g,bl,al=a.transpose(2,0,1).astype(int);Y,X=np.indices(r.shape)
    skin=(al>=128)&(r>195)&(g>165)&(bl>130)&(r-g<75)&(g-bl<55)&(r>g)&(Y>=115)&(Y<220)&(X>90)&(X<204)
    fy,fx=np.where(skin);hair=(al>=128)&(r>1.2*g)&(g>1.06*bl)&(r>1.35*bl)&(Y<216);y,x=np.where(hair)
    return dict(top=int(y.min()),width=int(x.max()-x.min()+1),faceCenter=[float(fx.mean()),float(fy.mean())],hairCenter=float((x.min()+x.max())/2),collarAlphaBelow230=int((al[190:219,120:178]<230).sum()),lowerDiff=int(np.any(a[222:]!=b[222:],axis=2).sum()))

def passes(frames):
    if len(frames)!=4:return False
    g=[geometry(a) for a in frames];anchor=geometry(b)
    if [m['top'] for m in g]!=TOPS:return False
    if any(not 231<=m['width']<=237 or abs(m['faceCenter'][0]-anchor['faceCenter'][0])>1.5 or m['collarAlphaBelow230'] or m['lowerDiff'] for m in g):return False
    tops=[anchor['top']]+[g[i]['top'] for i in ORDER]+[anchor['top']]
    if max(tops)-min(tops)!=8 or max(abs(x-y) for x,y in zip(tops,tops[1:]))>4:return False
    # Independent source patches of facial and collar interiors. The 2-value
    # tolerance only covers spatial underlay composition rounding at y208+.
    for i,(src,dx,dy) in enumerate([(0,-2,0),(0,-2,3),(1,-3,0),(2,-2,0)]):
        a=frames[i];old=o[:,src*288:(src+1)*288]
        for x0,y0,x1,y1 in [(101,130,190,180),(125,196,162,207),(135,187,155,194)]:
            expected=old[y0:y1,x0:x1];actual=a[y0+dy:y1+dy,x0+dx:x1+dx]
            if np.abs(expected.astype(int)-actual.astype(int)).max()>2:return False
    return True
assert passes(raw)
assert not passes(raw[:3])
wrong=raw.copy();wrong[1],wrong[2]=wrong[2],wrong[1];assert not passes(wrong)
wrong=[z.copy() for z in raw];wrong[1][190:201,133:140]=0;assert not passes(wrong)
wrong=[z.copy() for z in raw];wrong[1][198:203,130:137,:3]=220;assert not passes(wrong)
wrong=[z.copy() for z in raw];wrong[2][198:204,132:137]=raw[2][198:204,133:138];assert not passes(wrong)
wrong=[z.copy() for z in raw];wrong[3][145:150,134:139,0]=180;assert not passes(wrong)
wrong=[z.copy() for z in raw];wrong[3][350,140,0]^=1;assert not passes(wrong)
wrong=[z.copy() for z in raw];wrong[2][:216]=0;wrong[2][:216,5:]=raw[2][:216,:-5];assert not passes(wrong)
seq=[base]+[cells[i] for i in ORDER]+[base];duration=[1000]+MS+[1000]
def display(c,bg):
    out=Image.new('RGB',(177,260),bg);z=c.resize((177,226),Image.Resampling.LANCZOS);out.paste(z,(0,34),z);return out

def apng(path,frames):
    frames[0].save(path,save_all=True,append_images=frames[1:],duration=duration,loop=0,disposal=0,blend=0)
    q=Image.open(path);assert q.n_frames==len(frames)
    for i,(f,ms) in enumerate(zip(frames,duration)):
        q.seek(i);assert int(q.info['duration'])==ms and np.array_equal(np.array(q.convert(f.mode)),np.array(f))
apng(P/'playback-native.png',seq)
for name,bg in [('light',(245,245,243)),('dark',(45,48,55))]:
    fs=[display(c,bg) for c in seq];apng(P/f'playback-260-{name}.png',fs)
    contact=Image.new('RGB',(177*len(fs),284),bg);d=ImageDraw.Draw(contact)
    for i,(c,ms) in enumerate(zip(fs,duration)):
        contact.paste(c,(i*177,24));d.text((i*177+5,3),f'{i} / {ms} ms',fill='black' if name=='light' else 'white')
    contact.save(P/f'compare-260-{name}.png')
report=dict(sourceSha256=hashlib.sha256((P/'source.png').read_bytes()).hexdigest(),spriteSha256=hashlib.sha256((A/'LocalActions/conversation-close.png').read_bytes()).hexdigest(),old=[geometry(o[:,i*288:(i+1)*288]) for i in range(3)],new=[geometry(a) for a in raw],order=ORDER,exposure=MS,negativeControls=8,apngDecoded='native/dark/light exact pixels and duration')
(P/'verification.json').write_text(json.dumps(report,indent=2),encoding='utf-8');print(json.dumps(report))
