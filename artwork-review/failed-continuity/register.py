"""Register genuine concerned-expression/hand/sleeve drawings to fixed normal model."""
from pathlib import Path
from PIL import Image,ImageDraw
import numpy as np
from scipy import ndimage as ndi
P=Path(__file__).resolve().parent;A=P.parents[1]/'src/HagoromoChan.Desktop/Assets'
W,H=288,368;Y,X=np.indices((H,W))
atlas=Image.open(A/'MascotReactions.png').convert('RGBA');base=atlas.crop((0,0,W,H));b=np.array(base)
source=Image.open(P/'source.png').convert('RGBA')
middle=Image.open(P/'inbetween-source.png').convert('RGBA')
def src(i,alternate=False):
 if alternate:
  z=middle.crop((i%2*609,0 if i<2 else 600,(i%2+1)*609,600 if i<2 else middle.height))
 else:z=source.crop((i%3*512,i//3*512,(i%3+1)*512,(i//3+1)*512))
 a=np.array(z)
 a[a[:,:,3]<8]=0;a[:,:,3]=np.minimum(255,np.rint(a[:,:,3].astype(float)*255/254)).astype(np.uint8)
 labs,_=ndi.label(a[:,:,3]>0);sizes=np.bincount(labs.ravel());sizes[0]=0;a[labs!=sizes.argmax()]=0
 return Image.fromarray(a)
def rigid(z,scale,cx,cy,tx,ty):
 inv=1/scale
 return np.array(z.transform((W,H),Image.Transform.AFFINE,(inv,0,cx-tx*inv,0,inv,cy-ty*inv),Image.Resampling.BICUBIC))
# Two distinct drawn anatomy regions, each source sheet uses a uniform scale
# shared across all poses. Never deform source part or interpolate poses.
oldheads=[rigid(src(i),.863,261,13,137.5,14) for i in range(6)]
oldbodies=[rigid(src(i),.72,267,216,144,190) for i in range(6)]
# Alternate source is a different native resolution, so it uses its own
# common scale and per-cell canvas registration (translation only).
neck=[273,273,304,304]
midbodies=[rigid(src(i,True),.58,[337,297,338,297.5][i],neck[i],144,190) for i in range(4)]
heads=[oldheads[0],oldheads[1],oldheads[1],oldheads[2],oldheads[2],oldheads[3],oldheads[4],oldheads[4],oldheads[5]]
bodies=[oldbodies[0],midbodies[0],oldbodies[1],midbodies[1],oldbodies[2],oldbodies[3],oldbodies[4],midbodies[2],midbodies[3]]
def poly(points):
 m=Image.new('L',(W*4,H*4));ImageDraw.Draw(m).polygon([(round(x*4),round(y*4)) for x,y in points],fill=255)
 return np.array(m.resize((W,H),Image.Resampling.LANCZOS),dtype=float)/255
def replace(dst,src,m):
 d=dst.astype(float);s=src.astype(float);d[:,:,:3]*=d[:,:,3:]/255;s[:,:,:3]*=s[:,:,3:]/255
 q=d*(1-m[:,:,None])+s*m[:,:,None];q[:,:,:3]=np.divide(q[:,:,:3]*255,q[:,:,3:],out=np.zeros_like(q[:,:,:3]),where=q[:,:,3:]>0)
 a=np.clip(np.rint(q),0,255).astype(np.uint8);a[m==0]=dst[m==0];return a
# Face only, preserving hair/crown/ornament and original head outline. The
# actual drawings include a concerned mouth, eyes and brows, not a crossfade.
# Preserve face contour/chin and fringe. The two actual eye+brow patches
# cover the entire dark lash edges, with only a spatial AA seam through skin.
eye1=poly([(94,117),(105,110),(125,110),(139,123),(141,142),(136,157),(125,164),(105,162),(96,152),(92,136)])
eye2=poly([(149,115),(162,108),(181,109),(194,122),(196,140),(191,155),(180,162),(157,160),(148,151),(146,134)])
face=np.maximum(eye1,eye2)
mouth_mask=poly([(133,159),(157,159),(160,171),(157,180),(134,182),(130,173)])
r,g,bl,al=b.transpose(2,0,1).astype(int)
# Full sleeve + shoulder region on both sides; reserve central bird/obi
# unless actual authored hands/sleeves cross in front of it.
left=poly([(0,201),(72,201),(100,205),(116,213),(120,230),(116,247),(112,266),(108,285),(112,303),(106,336),(0,336)])
right=poly([(288,201),(218,201),(185,205),(173,214),(170,232),(173,248),(180,266),(182,286),(180,303),(184,336),(288,336)])
outer=np.maximum(left,right)
outer[(r>g*1.10)&(r>bl*1.20)&(Y<218)&(al>0)]=0
# Per-pose moving contact region authored in the source; covers sleeves and
# fingers together where they cross original belt/skirt in the foreground.
near=[(102,236),(183,236),(196,253),(195,278),(171,292),(113,290),(96,274)]
hold=[(100,236),(186,236),(198,257),(186,287),(151,296),(117,290),(98,276)]
contacts=[None,None,None,near,near,hold,near,near,None]
def make():
 frames=[]
 for i in range(9):
  z=b.copy()
  if i<8:
   z=replace(z,heads[i],face)
   # The separately drawn small concerned mouth is registered onto the
   # original mouth position by rigid translation.
   mouth=np.zeros_like(heads[i]);mouth[:-3]=heads[i][3:]
   z=replace(z,mouth,mouth_mask)
  if i>0:
   m=outer.copy()
   if contacts[i]:m=np.maximum(m,poly(contacts[i]))
   z=replace(z,bodies[i],m)
  z[326:]=b[326:]
  frames.append(Image.fromarray(z))
 frames.append(base)
 return frames
if __name__=='__main__':
 fs=make();z=Image.new('RGBA',(W*len(fs),H))
 for i,f in enumerate(fs):z.paste(f,(i*W,0))
 z.save(P/'candidate.png')
 out=Image.new('RGB',(W*4,H*3),(45,48,55))
 for i,f in enumerate([base]+fs):out.paste(f,(i%4*W,i//4*H),f)
 out.save(P/'registered-composite.png')
 for i,f in enumerate(bodies):Image.fromarray(f).save(P/f'trial-body-{i}.png')
