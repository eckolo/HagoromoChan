"""Rigid registration of authored intermediate right-arm drawings into the
approved neutral/chin-support model. No pose interpolation or anatomical warp."""
from pathlib import Path
from PIL import Image,ImageDraw
import numpy as np
from scipy import ndimage as ndi
P=Path(__file__).resolve().parent;A=P.parents[1]/'src/HagoromoChan.Desktop/Assets'; W,H=288,368;Y,X=np.indices((H,W))
def im(n):return Image.open(A/(n+'.png')).convert('RGBA')
base=im('MascotReactions').crop((0,0,W,H))
target=im('MascotThinkingBody');target.alpha_composite(im('MascotThinkingHead'));target.alpha_composite(im('MascotThinkingHand'))
source=Image.open(P/'source.png').convert('RGBA')
def register(i):
 w=554;h=709;x=i%2*w;y=i//2*h
 a=np.array(source.crop((x,y,x+w,y+h)))
 # Reject generated low-opacity backdrop.
 labs,_=ndi.label(a[:,:,3]>=128);sz=np.bincount(labs.ravel());sz[0]=0
 keep=ndi.binary_dilation(labs==sz.argmax(),iterations=2);a[~keep]=0
 a[:,:,3]=np.minimum(255,np.rint(a[:,:,3].astype(float)*255/254)).astype(np.uint8)
 yy,xx=np.where(a[:,:,3]>=128);fy=yy.max();fx=xx[yy>=fy-16];cx=(fx.min()+fx.max())/2
 scale=.58;inv=1/scale
 z=Image.fromarray(a).transform((W,H),Image.Transform.AFFINE,(inv,0,cx-143*inv,0,inv,fy-359*inv),Image.Resampling.BICUBIC)
 return np.array(z)
drawn=[register(i) for i in range(4)]
def poly(points):
 m=Image.new('L',(W*4,H*4));ImageDraw.Draw(m).polygon([(round(x*4),round(y*4)) for x,y in points],fill=255)
 return np.array(m.resize((W,H),Image.Resampling.LANCZOS),dtype=float)/255
def over(dst,src,m):
 s=src.copy();s[:,:,3]=np.rint(s[:,:,3]*m).astype(np.uint8);s[s[:,:,3]==0]=0
 z=Image.fromarray(dst);z.alpha_composite(Image.fromarray(s));return np.array(z)
# The accepted body/head underlay provides stationary torso, shoulder scarf,
# neck and opposite arm. Do not stitch unrelated belt patterns into it.
under=im('MascotThinkingBody');under.alpha_composite(im('MascotThinkingHead'));u=np.array(under)
arm_outline=[
 [(66,238),(78,230),(92,224),(107,220),(115,224),(118,238),(117,249),(112,264),
  (108,279),(99,286),(87,287),(76,282),(68,273),(63,261),(64,247)],
 [(77,226),(94,216),(110,210),(119,205),(130,204),(135,211),(133,221),(125,231),
  (118,238),(113,253),(109,267),(101,275),(88,276),(78,270),(72,257),(73,239)],
 [(86,214),(100,208),(110,196),(121,185),(133,184),(137,190),(130,201),(122,213),
  (118,225),(113,245),(110,255),(102,261),(91,262),(82,256),(80,244),(81,228)]
]
def make():
 frames=[base]
 for i in range(3):
  boundary=poly(arm_outline[i]);a=drawn[i]
  r,g,bl,al=a.transpose(2,0,1).astype(int)
  navy=(bl>=r*.86)&(r<155)&(bl<195)
  gold=(r>135)&(g>90)&(bl<145)&(r-g<125)
  skin=(r>180)&(g>130)&(bl>95)&(r-bl>20)&(r-g<100)
  dark=(r<100)&(g<100)&(bl<100)
  # Keep authored arm, skin, embroidery and outline; the original white
  # scarf surrounds it, not a second copied scarf.
  region=(navy|gold|skin|dark)&(al>=40)&(boundary>.5)
  region=ndi.binary_fill_holes(ndi.binary_closing(region,iterations=1))
  labs,_=ndi.label(region);sz=np.bincount(labs.ravel());sz[0]=0
  region=ndi.binary_dilation(labs==sz.argmax(),iterations=1)
  m=boundary*ndi.gaussian_filter(region.astype(float),.45)
  z=over(u,a,m)
  frames.append(Image.fromarray(z))
 return frames
if __name__=='__main__':
 f=make();s=Image.new('RGBA',(W*len(f),H))
 for i,z in enumerate(f):s.paste(z,(i*W,0))
 s.save(P/'candidate.png')
 out=Image.new('RGB',(W*5,H),(45,48,55))
 for i,z in enumerate(f+[target]):out.paste(z,(i*W,0),z)
 out.save(P/'registered-composite.png')
 for i,a in enumerate(drawn):Image.fromarray(a).save(P/f'trial-{i}.png')
