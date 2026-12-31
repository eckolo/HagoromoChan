"""Experimental rigid registration of independently drawn jump anatomy.
Source drawings are never stretched, interpolated into one another, or reused
as transformed whole-body poses. Preserve the original head with rigid movement.
"""
from PIL import Image, ImageDraw
import numpy as np
from scipy import ndimage as ndi
from pathlib import Path
ROOT=Path(__file__).resolve().parents[2]
HERE=Path(__file__).resolve().parent
ATLAS=Image.open(ROOT/'src/HagoromoChan.Desktop/Assets/MascotReactions.png').convert('RGBA')
BASE=ATLAS.crop((0,0,288,368));W=288;PAD=40;H=408
SOURCES=[Image.open(HERE/f'{p}.png').convert('RGBA') for p in ('source','inbetween-source')]
S=.68
# file, quadrant, actual body neckline source y, feet target y relative to old canvas
# Rigid body shift on grounded cells brings the drawn knee/sock overlap
# to the actual planted soles. No source leg is stretched.
POSES=[(1,3,358,359,6,True),(0,0,310,359,0,True),(0,1,281,359,5,True),
       (1,1,286,344,0,False),(0,2,313,334,0,False),(1,2,315,347,0,False),
       (0,3,355,359,0,True)]
# Anatomical registration uses the real skin/head-to-collar junction and soles,
# not arbitrary per-frame scaling. Source cell body alpha segmentation only.
def bodymask(a,dy):
    r,g,b,al=a.transpose(2,0,1).astype(int)
    y=np.indices(al.shape)[0];cut=225+dy
    cold=(b>=r*.99)&(b>=g*.98)&(al>20)&(y>=178+dy)
    cold[cut:]=al[cut:]>0
    cold=ndi.binary_fill_holes(ndi.binary_closing(cold,iterations=1))
    labels,_=ndi.label(cold);ids=np.unique(labels[cut:]);ids=ids[ids!=0]
    cold=np.isin(labels,ids);top=np.full(W,cut)
    for x in range(W):
        ys=np.where(cold[:,x])[0]
        if len(ys):top[x]=ys.min()
    return y>=ndi.median_filter(np.minimum(top,cut),size=5)[None,:]
def cleaned(z):
    a=np.array(z);a[:,:,3]=np.minimum(255,np.rint(a[:,:,3].astype(float)*255/254)).astype(np.uint8)
    a[a[:,:,3]<8]=0
    # Remove disconnected low-alpha fragments, never cut the connected contour.
    labs,_=ndi.label(a[:,:,3]>0);sizes=np.bincount(labs.ravel());sizes[0]=0
    a[labs!=sizes.argmax()]=0
    return a
def feather(a,m):
    a=a.copy();a[:,:,3]=np.rint(a[:,:,3]*ndi.gaussian_filter(m.astype(float),.45)).astype(np.uint8)
    a[a[:,:,3]==0]=0;return Image.fromarray(a)
ba=np.array(BASE)
hm=~bodymask(ba,0)
hm[:205,:95]=True;hm[:205,190:]=True
head=feather(ba,hm)
# Mouth is the existing separately drawn happy expression from the old atlas;
# preserve all face and hair other than an antialiased small mouth region.
legacy=ATLAS.crop((288,736,576,1104)); ma=np.zeros((368,288),dtype=np.uint8)
# actual mouth source center near x144/y151, neutral x146/y171 
m=Image.new('L',(288,368));ImageDraw.Draw(m).polygon([(130,139),(155,139),(158,147),(154,158),(144,160),(133,157),(129,147)],fill=255)
mouth=legacy.copy();mouth.putalpha(Image.fromarray(np.rint(np.array(legacy)[:,:,3]*ndi.gaussian_filter(np.array(m,dtype=float)/255,.6)).astype(np.uint8)))
happy=head.copy();happy.alpha_composite(mouth,(1,17))
def transform_source(source,i,neck,foot,body_offset,planted):
    x=i%2*623;y=0 if i<2 else 570
    z=Image.fromarray(cleaned(source.crop((x,y,x+623,570 if i<2 else source.height))))
    a=np.array(z); yy,xx=np.where(a[:,:,3]>=128);fy=yy.max()
    feet=xx[yy>=fy-12];fx=(feet.min()+feet.max())/2
    inv=1/S;ddy=foot+PAD-fy*S+body_offset
    dy=round(neck*S+ddy-190)
    z=z.transform((W,H),Image.Transform.AFFINE,(inv,0,fx-143*inv,0,inv,-ddy*inv),Image.Resampling.BICUBIC)
    a=np.array(z); m=bodymask(a,dy);r,g,b,al=a.transpose(2,0,1).astype(int)
    Y,X=np.indices(al.shape)
    # Remove source hair remnants outside the collar, where the original
    # head is registered independently. Keep the gold neckline.
    m&=~((r>g*1.08)&(r>b*1.12)&(Y<dy+225)&((X<110)|(X>178)))
    if planted: m[Y>=PAD+339]=False
    return feather(a,m),dy,fy
def make():
    frames=[];shifts=[]
    for k,p in enumerate(POSES):
        body,dy,fy=transform_source(SOURCES[p[0]],*p[1:])
        body.alpha_composite(happy if k in (2,3,4,5) else head,(0,dy))
        if p[-1]:
            # Same planted sole footprint and shoes; legs are independently
            # drawn and occluded by skirt as knee flexes, not resized.
            body.paste(BASE.crop((0,339,W,368)),(0,PAD+339))
        frames.append(body);shifts.append(dy-PAD)
    normal=Image.new('RGBA',(W,H));normal.paste(BASE,(0,PAD));frames.append(normal)
    return frames,shifts
if __name__=='__main__':
    frames,shifts=make();print('head shifts',shifts)
    sheet=Image.new('RGBA',(len(frames)*W,H))
    for i,f in enumerate(frames):sheet.paste(f,(i*W,0))
    sheet.save(HERE/'candidate.png')
    out=Image.new('RGB',(W*4,H*2),(45,48,55))
    for i,z in enumerate(frames):out.paste(z,(i%4*W,i//4*H),z)
    out.save(HERE/'registered-composite.png')
