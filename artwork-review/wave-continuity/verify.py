"""Independent review of real installed hand-wave poses (offline not WPF).
Checks support, hand landmarks, wrist turn, shoulder/sleeve movement and
actual intended exposure path. The old whole-body arc is checked as negative.
"""
from pathlib import Path
from PIL import Image,ImageDraw
import numpy as np,scipy.ndimage as ndi,math,json,hashlib
P=Path(__file__).resolve().parent;ROOT=P.parents[1];A=ROOT/'src/HagoromoChan.Desktop/Assets'
atlas=Image.open(A/'MascotReactions.png').convert('RGBA');base=atlas.crop((0,0,288,368));old=atlas.crop((0,736,288,1104));b=np.array(base);z=Image.open(A/'LocalActions/waving.png').convert('RGBA');assert z.size==(2304,368)
frames=[z.crop((i*288,0,(i+1)*288,368)) for i in range(8)];raw=[np.array(f) for f in frames];Y,X=np.indices((368,288))
# Independent observed features from review, not computed from the product's
# layer masks, registration transform or runtime timeline data.
BOXES=[(70,232,112,272),(65,174,112,218),(63,150,112,204),(72,153,118,206),(65,179,112,225),(65,235,110,273),(60,200,112,244),(60,246,100,286)]
EXPECTED_X=[89.3,88.9,87.7,97.9,87.8,85.2,85.7,77.4];EXPECTED_Y=[252.4,203.8,184.1,187.,209.1,252.7,219.5,268.]
ORDER=[0,6,1,2,3,2,4,6,5,7]; EXPOSURE=[60]*10;assert sum(EXPOSURE)==600

def hand(a,box):
    x0,y0,x1,y1=box;r,g,bl,al=a.transpose(2,0,1).astype(int)
    m=(r>215)&(g>165)&(bl>132)&(r-g<75)&(g-bl<64)&(al>150)&(X>=x0)&(X<x1)&(Y>=y0)&(Y<y1)
    labels,n=ndi.label(m);sizes=np.bincount(labels.ravel());sizes[0]=0
    if sizes.max()==0:return (float('nan'),float('nan'),0)
    y,x=np.where(labels==sizes.argmax());return (float(x.mean()),float(y.mean()),len(x))
def diff(a,z,x0,y0,x1,y1):return int(np.any(a[y0:y1,x0:x1]!=z[y0:y1,x0:x1],axis=2).sum())
def metric(a,i):
    x,y,n=hand(a,BOXES[i]);return dict(handX=x,handY=y,handSkinArea=n,head=diff(a,b,0,0,288,150),beltRight=diff(a,b,125,222,288,326),feet=diff(a,b,0,326,288,368),shoulder=diff(a,b,40,196,125,235),sleeve=diff(a,b,40,230,115,310))
def passes(fs):
    if len(fs)!=8:return False
    for i,a in enumerate(fs):
        m=metric(a,i)
        if m['head'] or m['feet'] or m['beltRight'] or m['handSkinArea']<150 or not math.isfinite(m['handX']) or abs(m['handX']-EXPECTED_X[i])>4 or abs(m['handY']-EXPECTED_Y[i])>5:return False
        if i<7 and (m['shoulder']<500 or m['sleeve']<500):return False
    ox,oy,_=hand(fs[2],BOXES[2]);ix,iy,_=hand(fs[3],BOXES[3]);return ix-ox>=7 and abs(iy-oy)<=6 and diff(fs[2],fs[3],40,196,125,235)>30 and diff(fs[2],fs[3],40,230,115,310)>30 and np.array_equal(fs[7],b)
assert passes(raw)
assert not passes(raw[:3]);wrong=[np.array(old)]*7+[b];assert not passes(wrong)
wrong=[a.copy() for a in raw];wrong[2][:-1]=raw[2][1:];wrong[2][-1]=0;assert not passes(wrong)
wrong=raw.copy();wrong[3]=wrong[2];assert not passes(wrong)
wrong=raw.copy();wrong[0],wrong[1]=wrong[1],wrong[0];assert not passes(wrong)
wrong=[a.copy() for a in raw];wrong[2][196:235,40:125]=b[196:235,40:125];assert not passes(wrong)

# Complete waveform from actual nominal time; standard panel approximates
# WPF 96 DPI at 260 DIP and uses exactly the existing original frame ratio.
def standard(f,bg,lift=0):
    o=Image.new('RGB',(177,260),bg);q=f.resize((177,226),Image.Resampling.LANCZOS);o.paste(q,(0,34-round(lift)),q);return o

def review(f,lift=0):
    o=Image.new('RGB',(642,368),(45,48,55));o.paste(f,(0,-round(lift/(177/288))),f);o.paste(standard(f,(45,48,55),lift),(288,108));o.paste(standard(f,(245,245,243),lift),(465,108));return o

def write_apng(path,fs,d):
    fs[0].save(path,save_all=True,append_images=fs[1:],duration=d,loop=0,disposal=0,blend=0);q=Image.open(path);assert q.n_frames==len(fs)
    for i,(im,ms) in enumerate(zip(fs,d)):
        q.seek(i);assert int(q.info['duration'])==ms;assert np.array_equal(np.array(q.convert('RGB')),np.array(im))

seq=[base]+[frames[i] for i in ORDER];d=[1000]+EXPOSURE;dest=[review(f) for f in seq];write_apng(P/'wave-review.png',dest,d)
for label,bg in [('dark',(45,48,55)),('light',(245,245,243))]:
    img=Image.new('RGB',(177*len(seq),284),bg);p=ImageDraw.Draw(img)
    for i,(f,ms) in enumerate(zip(seq,d)):
        img.paste(standard(f,bg),(i*177,24));p.text((i*177+3,2),f'{i} / {ms} ms',fill='white' if label=='dark' else 'black')
    img.save(P/f'compare-260-{label}.png')
# Reconstruct the old whole-body frame and vertical 0..2 steps at 30ms.
# Preserve merged identical samples, which APNG encoders optimize anyway.
oldfs=[review(base)];oldd=[1000]
for t in range(0,600,30):
    p=t/600
    if p<.09 or p>=.92:f=review(base)
    else:
        arc=math.sin((p-.09)/.83*math.pi);step=round(2*arc);f=review(old,step*1.3)
    if np.array_equal(np.array(f),np.array(oldfs[-1])):oldd[-1]+=30
    else:oldfs.append(f);oldd.append(30)
write_apng(P/'old-wave-review.png',oldfs,oldd)
report=dict(cells=[metric(a,i) for i,a in enumerate(raw)],order=ORDER,exposure=EXPOSURE,negativeControls=6,
    oldReviewDurations=oldd,apngDecoded={'new':len(dest),'old':len(oldfs)},
    spriteSha256=hashlib.sha256((A/'LocalActions/waving.png').read_bytes()).hexdigest())
(P/'verification.json').write_text(json.dumps(report,indent=2),encoding='utf-8');print(json.dumps(report))
