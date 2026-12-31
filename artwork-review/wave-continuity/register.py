"""Register drawn arm/shoulder wave poses onto the fixed original model.
No inter-pose blending, deforming or per-cell scaling. Color interpolation is
only the antialias of a spatial layer boundary. Each replaced region is made
from the actual pose source, not translations of one waving hand.
"""
from pathlib import Path
from PIL import Image,ImageDraw
import numpy as np
from scipy import ndimage as ndi
P=Path(__file__).resolve().parent;ROOT=P.parents[1];A=ROOT/'src/HagoromoChan.Desktop/Assets'
orig=Image.open(A/'MascotReactions.png').convert('RGBA');base=np.array(orig.crop((0,0,288,368))); H,W=base.shape[:2];Y,X=np.indices((H,W));S=4
source=Image.open(P/'source.png').convert('RGBA');mid=Image.open(P/'mid-source.png').convert('RGBA');assert source.size==(1536,1024) and mid.size==(1774,887)

def register(sheet,i,cols,rows,scale,offset):
    w,h=sheet.width//cols,sheet.height//rows
    z=sheet.crop((i%cols*w,i//cols*h,(i%cols+1)*w,(i//cols+1)*h));a=np.array(z);m=a[:,:,3]>=128;y,x=np.where(m);yy,xx=np.indices(m.shape);fy,fx=np.where(m&(yy>=y.max()-round(h*.045)));cx=(fx.min()+fx.max())/2;cy=fy.max()
    a[a[:,:,3]==0]=0;a[:,:,3]=np.minimum(255,np.rint(a[:,:,3].astype(float)*255/254)).astype(np.uint8)
    dx,dy=offset;inv=1/scale
    z=Image.fromarray(a).transform((W,H),Image.Transform.AFFINE,(inv,0,cx-(143+dx)*inv,0,inv,cy-(359+dy)*inv),Image.Resampling.BICUBIC)
    a=np.array(z);a[a[:,:,3]==0]=0;return a
# 6 source drawings share one registration; the larger mid sheet has a
# different source resolution and therefore one separate common scale.
scale=(359-11)/(456-13);mids=(359-11)/(812-16)
registered=[register(source,i,3,2,scale,(-4,7)) for i in range(6)]
registered.append(register(mid,1,2,1,mids,(-4,7)))

def poly(points):
    a=Image.new('L',(W*S,H*S));ImageDraw.Draw(a).polygon([(round(x*S),round(y*S)) for x,y in points],fill=255)
    return np.array(a.resize((W,H),Image.Resampling.LANCZOS),dtype=float)/255

def replace_layer(dst,src,m):
    # Spatial mask with correct premultiplied alpha. This replaces a region,
    # including transparent portions; it does not stack two sleeves.
    d=dst.astype(float);s=src.astype(float);d[:,:,:3]*=d[:,:,3:]/255;s[:,:,:3]*=s[:,:,3:]/255
    q=d*(1-m[:,:,None])+s*m[:,:,None];q[:,:,:3]=np.divide(q[:,:,:3]*255,q[:,:,3:],out=np.zeros_like(q[:,:,:3]),where=q[:,:,3:]>0)
    result=np.clip(np.rint(q),0,255).astype(np.uint8)
    result[m==0]=dst[m==0]
    return result

def over(dst,src,m):
    s=src.copy();s[:,:,3]=np.rint(s[:,:,3]*m).astype(np.uint8);s[s[:,:,3]==0]=0
    a=Image.fromarray(dst);a.alpha_composite(Image.fromarray(s));return np.array(a)
# Preserve the original exact head, shoulder scarf's upper contour, belt,
# right-side arm, skirt and feet. Replace only moving left-side fabric.
replace=poly([(0,205),(52,205),(79,208),(96,204),(111,202),(123,208),(119,222),(117,245),(115,260),(111,282),(109,299),(103,323),(0,323)])
r,g,b,a=base.transpose(2,0,1).astype(int)
old_foreground=(Y<216)&(r>g*1.10)&(r>b*1.20)&(a>0)
replace[old_foreground]=0
# Actual upper hand/sleeve bounds, in the registered source coordinates.
# Mask upper silhouette only where arm extends in front of original hair;
# lower garment comes from the whole pose's moving-region replacement.
# The wrist/cuff boundary belongs to one authored drawing.
HAND_BOUNDS=[None,(70,172,113,223),(70,151,114,222),(76,153,118,222),(70,179,114,224),None,(65,189,117,234)]

def upper_arm(a,bounds):
    if bounds is None:return np.zeros((H,W))
    x0,y0,x1,y1=bounds;r,g,b,al=a.transpose(2,0,1).astype(int)
    roi=(X>=x0)&(X<x1)&(Y>=y0)&(Y<y1)
    # Skin of the actual hand and the connected navy sleeve/outline. Orange
    # hair surrounding the arm is excluded. Only one connected region is kept.
    skin=(r>188)&(g>145)&(b>112)&(r-g<85)&(g-b<65)&(al>130)
    cloth=(b>=r*.94)&(b>=g*.93)&(al>100)
    # Identify the hand first, avoiding separate face/skin pixels outside ROI.
    labels,n=ndi.label(skin&roi)
    sizes=np.bincount(labels.ravel());sizes[0]=0
    hand=labels==sizes.argmax() if sizes.max()>0 else np.zeros((H,W),bool)
    connected=ndi.binary_dilation(hand,iterations=2)&roi
    # Select cloth adjacent to that hand, limited to the upper-sleeve ROI.
    region=ndi.binary_fill_holes(ndi.binary_closing((cloth&roi)|hand,iterations=2))
    labs,n=ndi.label(region);ids=np.unique(labs[connected]);ids=ids[ids!=0];arm=np.isin(labs,ids)|hand
    arm=ndi.binary_fill_holes(ndi.binary_dilation(arm,iterations=1))&roi
    return ndi.gaussian_filter(arm.astype(float),.45)

def greeting_mouth(z,i):
    # Use the existing hand-wave smile drawing from the original mascot atlas
    # on the two held wrist poses, with the center registered to the same face.
    # The old open mouth is real art; it is not scaled or mixed with the smile.
    if i not in (2,3): return z
    legacy=np.array(orig.crop((0,736,288,1104)))
    mask=poly([(135,147),(159,147),(160,158),(156,165),(150,167),(142,166),(136,162),(134,155)])
    shifted=np.zeros_like(legacy);shifted[14:]=legacy[:-14]
    moved=np.zeros_like(mask);moved[14:]=mask[:-14]
    return replace_layer(z,shifted,moved)

def make_cells():
    frames=[]
    for i,a in enumerate(registered):
        z=replace_layer(base,a,replace)
        z=over(z,a,upper_arm(a,HAND_BOUNDS[i]))
        z=greeting_mouth(z,i)
        # The waving shoulder/arm is above the fixed base; all support pixels
        # and belt/hem below this actual region remain exactly original.
        z[326:]=base[326:]
        z[:150]=base[:150]
        frames.append(Image.fromarray(z))
    return frames
if __name__=='__main__':
    frames=make_cells();sheet=Image.new('RGBA',(W*(len(frames)+1),H))
    for i,frame in enumerate(frames+[Image.fromarray(base)]):sheet.paste(frame,(W*i,0))
    sheet.save(P/'candidate.png')
    views=[Image.fromarray(base)]+frames+[Image.fromarray(base)]
    out=Image.new('RGB',(W*3,H*3),(45,48,55))
    for i,z in enumerate(views):out.paste(z,(i%3*W,i//3*H),z)
    out.save(P/'registered-composite.png')
    for i,a in enumerate(registered):Image.fromarray(a).save(P/f'trial-{i}.png')
