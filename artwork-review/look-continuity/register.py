"""Preserve original body and actual eye-leading art, then register drawn head
turns at one uniform source sheet scale. No between-pose blending/deformation.
"""
from pathlib import Path
from PIL import Image
import numpy as np
from scipy import ndimage as ndi
P=Path(__file__).resolve().parent;ROOT=P.parents[1];A=ROOT/'src/HagoromoChan.Desktop/Assets'
W,H=288,368;Y,X=np.indices((H,W))
atlas=Image.open(A/'MascotReactions.png').convert('RGBA');base=atlas.crop((0,0,W,H));b=np.array(base)
eyes=Image.open(A/'MascotUnreadEyes.png').convert('RGBA')
horiz=Image.open(P/'horizontal-source.png').convert('RGBA')
vert=Image.open(P/'vertical-source.png').convert('RGBA')
def body_mask(a):
 r,g,bl,al=a.transpose(2,0,1).astype(int)
 cold=(bl>=r*.99)&(bl>=g*.98)&(al>20)&(Y>=178)
 cold[225:]=al[225:]>0
 cold=ndi.binary_fill_holes(ndi.binary_closing(cold,iterations=1))
 labs,_=ndi.label(cold);ids=np.unique(labs[225:]);ids=ids[ids!=0]
 cold=np.isin(labs,ids);top=np.full(W,225)
 for x in range(W):
  ys=np.where(cold[:,x])[0]
  if len(ys):top[x]=ys.min()
 return Y>=ndi.median_filter(np.minimum(top,225),size=5)[None,:]
def mask(a,m):
 a=a.copy();a[:,:,3]=np.rint(a[:,:,3]*ndi.gaussian_filter(m.astype(float),.45)).astype(np.uint8)
 a[a[:,:,3]==0]=0;return Image.fromarray(a)
def register(s,i,scale,dx=0,dy=0):
 z=s.crop((i%3*512,i//3*512,(i%3+1)*512,(i//3+1)*512));a=np.array(z)
 a[a[:,:,3]<8]=0;a[:,:,3]=np.minimum(255,np.rint(a[:,:,3].astype(float)*255/254)).astype(np.uint8)
 labs,_=ndi.label(a[:,:,3]>0);sizes=np.bincount(labs.ravel());sizes[0]=0;a[labs!=sizes.argmax()]=0
 y,x=np.where(a[:,:,3]>=128);head=(a[:,:,3]>=128)&(np.indices(a.shape[:2])[0]<y.min()+240)
 yy,xx=np.where(head);cx=(xx.min()+xx.max())/2;cy=y.min()
 inv=1/scale
 z=Image.fromarray(a).transform((W,H),Image.Transform.AFFINE,(inv,0,cx-(137.5+dx)*inv,0,inv,cy-(11+dy)*inv),Image.Resampling.BICUBIC)
 return np.array(z)
def make():
 body=mask(b,body_mask(b));frames=[base]
 for s,first,scale,d in [(horiz,0,.792,0),(horiz,3,.792,1),(vert,0,.841,2),(vert,3,.841,3)]:
  # The actual prior eye-direction art is aligned to the same original face.
  # It produces an independent eye lead without changing hair, body or position.
  lead=base.copy();lead.alpha_composite(eyes.crop((d%2*W,d//2*H,(d%2+1)*W,(d//2+1)*H)));frames.append(lead)
  for i in ((0,1) if d==2 else (3,4) if d==3 else (first+1,first+2)):
   dx=3 if d>=2 else 0
   dy=-3 if d==2 and i==0 else 0
   a=register(s,i,scale,dx,dy);m=~body_mask(a);m[222:]=False
   # preserve source hair/face and collar junction; original body visible beneath.
   z=body.copy();z.alpha_composite(mask(a,m));z.paste(base.crop((0,222,W,H)),(0,222));frames.append(z)
 return frames
if __name__=='__main__':
 frames=make();z=Image.new('RGBA',(W*len(frames),H))
 for i,f in enumerate(frames):z.paste(f,(W*i,0))
 z.save(P/'candidate.png')
 out=Image.new('RGB',(W*4,H*4),(45,48,55))
 for d in range(4):
  for j,f in enumerate([frames[0]]+frames[1+3*d:4+3*d]):out.paste(f,(j*W,d*H),f)
 out.save(P/'registered-composite.png')
