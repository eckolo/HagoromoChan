"""Verify exact delivered sprite, independent geometry and product exposure review.
Python/Pillow rendition is not WPF or native real-time playback.
"""
from pathlib import Path
from PIL import Image, ImageDraw
import numpy as np, json, hashlib
from register import make_cells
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
# Compare against the exact old source registration. The old product hash
# is fixed independently of the corrected registration, not inferred from
# the revised artwork. The new atlas must reproduce byte-identical pixels.
legacy=[np.array(c) for c in make_cells(legacy=True)]
assert hashlib.sha256(np.concatenate(legacy,axis=1).tobytes()).hexdigest()=="3996889bf0ce73ce12eac3b5eb4858b3ada9696adf62278c5bcd333dcedf10c9"
assert all(np.array_equal(a,np.array(c)) for a,c in zip(raw,make_cells()))
# These authored samples bracket the navy lapel, gold line, inner crease,
# and right lapel before/after the bow. The same visible cloth should not
# become a light hole or an unrelated colored crease. During deep bow the
# face really covers those samples: deliberately test that, too.
PATCHES=[(130,203),(135,208),(132,207),(138,213),(149,206),(155,204)]
EXPOSED=[0,1,4,5]
CHIN_ROWS=[188,194,203,211,194,188]
def collar_pass(frames):
    if len(frames)!=6:return False
    for i,a in enumerate(frames):
        # Interior garment/neck and face are opaque. Two edge samples may
        # have slight alpha taper; a transparent opening is never intended.
        if np.any(a[190:219,120:178,3]<230):return False
        if not np.array_equal(a[:186],legacy[i][:186]) or not np.array_equal(a[222:],legacy[i][222:]):return False
        y=CHIN_ROWS[i]
        original=legacy[i][y-2:y+3,139:150]
        if np.abs(a[y-2:y+3,139:150].astype(int)-original.astype(int)).max()>3:return False
        if i in EXPOSED:
            for x,y in PATCHES:
                if not np.array_equal(a[y-1:y+2,x-1:x+2],b[y-1:y+2,x-1:x+2]):return False
        else:
            # Occlusion, not an artificially stationary collar in front of
            # the face: at the first two samples the cheek/chin is visible.
            for x,y in PATCHES[:2]:
                if np.abs(a[y-1:y+2,x-1:x+2].astype(int)-b[y-1:y+2,x-1:x+2]).max()<100:return False
    return True
assert collar_pass(raw)
assert not collar_pass(legacy) # reproduce previously observed background-colored openings
wrong=[a.copy() for a in raw];wrong[0][202:205,129:132,0:3]=220;assert not collar_pass(wrong)
wrong=[a.copy() for a in raw];wrong[4][206:209,131:134]=raw[4][206:209,132:135];assert not collar_pass(wrong)
wrong=[a.copy() for a in raw];wrong[1][207:210,133:136]=0;assert not collar_pass(wrong)
wrong=[a.copy() for a in raw];wrong[2][202:205,140:149,0]=160;assert not collar_pass(wrong)
wrong=[a.copy() for a in raw];wrong[3][202:210,127:138]=b[202:210,127:138];assert not collar_pass(wrong)
collar_report=[]
for i,(a,o) in enumerate(zip(raw,legacy)):
    diff=np.any(a!=o,axis=2); ys,xs=np.where(diff)
    assert xs.min()>=111 and xs.max()<=184 and ys.min()>=186 and ys.max()<222
    collar_report.append(dict(cell=i,changedPixels=int(diff.sum()),changedBounds=[int(xs.min()),int(ys.min()),int(xs.max()),int(ys.max())],oldInteriorAlphaBelow230=int((o[190:219,120:178,3]<230).sum()),newInteriorAlphaBelow230=int((a[190:219,120:178,3]<230).sum()),chinMaxChannelDelta=int(np.abs(a[CHIN_ROWS[i]-2:CHIN_ROWS[i]+3,139:150].astype(int)-o[CHIN_ROWS[i]-2:CHIN_ROWS[i]+3,139:150].astype(int)).max())))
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
# Show the original holes and corrected lapel at integer enlarged scale.
comparison=Image.new('RGB',(7*360,520),(237,237,237));d=ImageDraw.Draw(comparison)
for row,frames in enumerate([legacy,raw]):
    for col,a in enumerate([b]+frames):
        crop=Image.fromarray(a).crop((84,160,204,235)).resize((360,225),Image.Resampling.NEAREST)
        comparison.paste(crop,(col*360,32+row*260),crop)
        d.text((col*360+5,8+row*260),f'{"old" if row==0 else "new"} / {"neutral" if col==0 else f"cell {col-1}"}',fill='black')
comparison.save(P/'collar-comparison.png')
report=dict(geometry=[geometry(b)]+[geometry(z) for z in raw],order=ORDER,exposure=EXPOSURE,negativeControls=11,collarContinuity=collar_report,apngDecoded='native/dark/light exact pixels and duration',spriteSha256=hashlib.sha256((A/'LocalActions/startup-bow.png').read_bytes()).hexdigest())
(P/'verification.json').write_text(json.dumps(report,indent=2),encoding='utf-8')
print(json.dumps(report,ensure_ascii=False))
