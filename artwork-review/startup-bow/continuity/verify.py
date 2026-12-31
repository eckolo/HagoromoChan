"""Verify exact delivered sprite, independent geometry and product exposure review.
Python/Pillow rendition is not WPF or native real-time playback.
"""
from pathlib import Path
from PIL import Image, ImageDraw
import numpy as np, json, hashlib
P=Path(__file__).resolve().parent; ROOT=P.parents[2]; A=ROOT/'src/HagoromoChan.Desktop/Assets'
base=Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,288,368)); b=np.array(base)
sheet=Image.open(A/'LocalActions/startup-bow.png').convert('RGBA'); assert sheet.size==(1728,368)
cells=[sheet.crop((i*288,0,(i+1)*288,368)) for i in range(6)]; raw=[np.array(c) for c in cells]
EXPECTED_TOP=[13,23,37,43,22,13] # independent visual registration, tolerate raster-edge threshold variance
ORDER=[0,1,2,3,2,4,5]; EXPOSURE=[60,65,75,600,65,85,70]; assert sum(EXPOSURE)==1020

def geometry(a):
    r,g,bl,al=a.transpose(2,0,1).astype(int);Y,X=np.indices(r.shape)
    mask=(al>=128)&(r>1.2*g)&(g>1.06*bl)&(r>1.35*bl)&(Y<216)
    y,x=np.where(mask)
    skin=(al>=128)&(r>195)&(g>165)&(bl>130)&(r-g<75)&(g-bl<55)&(r>g)&(Y>=115)&(Y<220)&(X>90)&(X<204)
    fy,fx=np.where(skin)
    petal=(al>=128)&(r>224)&(g>220)&(bl>194)&(r-bl<45)&(Y>55)&(Y<165)&(X>45)&(X<105)
    ly,lx=np.where(petal)
    return dict(top=int(y.min()),width=int(x.max()-x.min()+1),hairCenter=float((x.min()+x.max())/2),faceCenter=[float(fx.mean()),float(fy.mean())],petalCenter=[float(lx.mean()),float(ly.mean())],beltDiff=int(np.any(a[222:]!=b[222:],axis=2).sum()),feetDiff=int(np.any(a[326:]!=b[326:],axis=2).sum()))

def passes(frames):
    if len(frames)!=6:return False
    neutral=geometry(b)
    for i,a in enumerate(frames):
        m=geometry(a)
        if abs(m['top']-EXPECTED_TOP[i])>2 or not 228<=m['width']<=240 or abs(m['faceCenter'][0]-neutral['faceCenter'][0])>4 or m['beltDiff'] or m['feetDiff']:return False
    return True
assert passes(raw)
# These are pixel-level mutations, not revised numerical thresholds. They are
# deliberately not the production data used to calculate the independent expectations.
assert not passes(raw[:3])
wrong=raw.copy();wrong[1],wrong[2]=wrong[2],wrong[1];assert not passes(wrong)
wrong=[a.copy() for a in raw];wrong[3][:216]=0;wrong[3][:216,10:]=raw[3][:216,:-10];assert not passes(wrong)
wrong=[a.copy() for a in raw];wrong[3][350,140,0]^=1;assert not passes(wrong)
# One-frame head widening control: duplicate 12 px strip from the right side
# of the head. The image is synthetic and never part of production.
wrong=[a.copy() for a in raw];wrong[3][:216,157:]=raw[3][:216,145:276];assert not passes(wrong)
seq=[base]+[cells[i] for i in ORDER]+[base];duration=[1000]+EXPOSURE+[1000]

def display(c,bg):
    # Review approximation: nominal 96 DPI, 260 DIP, 530x780 original canvas.
    # Rendered width is 177 rounded pixels, height ~226, bottom aligned.
    o=Image.new('RGB',(177,260),bg);z=c.resize((177,226),Image.Resampling.LANCZOS);o.paste(z,(0,34),z);return o

def apng(path,frames):
    frames[0].save(path,save_all=True,append_images=frames[1:],duration=duration,loop=0,disposal=0,blend=0)
    check=Image.open(path); assert check.n_frames==len(frames)
    for i,(f,ms) in enumerate(zip(frames,duration)):
        check.seek(i); assert int(check.info['duration'])==ms
        assert np.array_equal(np.array(check.convert(f.mode)),np.array(f))

apng(P/'playback-native.png',seq)
for label,bg in [('dark',(45,48,55)),('light',(245,245,243))]:
    fs=[display(c,bg) for c in seq];apng(P/f'playback-260-{label}.png',fs)
    contact=Image.new('RGB',(177*len(seq),284),bg);d=ImageDraw.Draw(contact)
    for i,(c,ms) in enumerate(zip(fs,duration)):
        contact.paste(c,(i*177,24));d.text((i*177+5,3),f'{i} / {ms} ms',fill='white' if label=='dark' else 'black')
    contact.save(P/f'compare-260-{label}.png')
report=dict(geometry=[geometry(b)]+[geometry(z) for z in raw],order=ORDER,exposure=EXPOSURE,negativeControls=5,apngDecoded='native/dark/light exact pixels and duration',spriteSha256=hashlib.sha256((A/'LocalActions/startup-bow.png').read_bytes()).hexdigest())
(P/'verification.json').write_text(json.dumps(report,indent=2),encoding='utf-8')
print(json.dumps(report,ensure_ascii=False))
