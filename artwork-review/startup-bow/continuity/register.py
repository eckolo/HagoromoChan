"""Reproduce the experimental six-drawing startup bow sheet; not a runtime transform.
Run from repository root: python artwork-review/startup-bow/continuity/register.py
Requires Pillow, numpy, scipy. Generated drawings are preserved as source.
"""
from pathlib import Path
from PIL import Image
import numpy as np
import scipy.ndimage as ndi
ROOT=Path(__file__).resolve().parents[3]
HERE=Path(__file__).resolve().parent
ASSETS=ROOT/'src/HagoromoChan.Desktop/Assets'
source=Image.open(HERE/'source.png').convert('RGBA')
neutral=Image.open(ASSETS/'MascotReactions.png').convert('RGBA').crop((0,0,288,368))
base=np.array(neutral); H,W=base.shape[:2]; Y=np.arange(H)[:,None]
assert source.size==(1536,1024)
scale=234/298
# Common image scale for all drawings. Register translations by the source
# feet first, then the sagittal face landmark. No per-pose scaling or warping.
moves=[(-1,7),(-2,6),(-1,5),(-4,9),(-1,6),(-1,7)]
def color_body_mask(a):
    r,g,b,al=a.transpose(2,0,1).astype(int)
    cold=(b>=r*.99)&(b>=g*.98)&(al>20)&(Y>=178)
    cold[225:]=al[225:]>0
    cold=ndi.binary_fill_holes(ndi.binary_closing(cold,iterations=1))
    labels,_=ndi.label(cold); ids=np.unique(labels[225:]); ids=ids[ids!=0]
    cold=np.isin(labels,ids); top=np.full(W,225)
    for x in range(W):
        ys=np.where(cold[:,x])[0]
        if len(ys):top[x]=ys.min()
    top=ndi.median_filter(np.minimum(top,225),size=5)
    return Y>=top[None,:]
# The cold-color segmentation alone cuts across the gold trim and left
# navy lapel. Trace the actual upper garment edge of each registered source
# in the central collar (x in authored pixel coordinates). Keep source skin
# above this contour and recover the neutral garment below its own contour.
COLLAR_X=[112,120,128,136,144,152,160,168,176,184]
NEUTRAL_COLLAR=[196,190,187,186,186,186,187,189,191,196]
SOURCE_COLLARS=[
    [198,191,183,187,193,186,183,184,192,198],
    [199,195,191,194,197,195,192,191,196,201],
    [202,198,201,204,205,204,201,198,195,203],
    [204,202,206,210,211,210,206,202,200,204],
    [201,193,189,192,196,192,188,188,193,201],
    [198,192,184,187,193,187,183,184,192,199],
]
def head_foreground(a):
    # Work on unshifted source. Face skin is connected to the cheek above
    # the collar, not to the separate gold and white fabric trim. Preserve
    # its dark outline with a one-pixel spatial dilation. The original
    # color mask still controls the rest of the head/hair.
    r,g,b,al=a.transpose(2,0,1).astype(int)
    x=np.arange(W)[None,:]
    skin=(al>128)&(r>=180)&(r-g>=5)&(r-g<=78)&(g-b>=3)&(g-b<=58)&(x>=92)&(x<=205)&(Y>=115)&(Y<222)
    labels,_=ndi.label(skin)
    points=labels[125:172,110:183].ravel(); n=np.bincount(points);n[0]=0
    connected=(labels==n.argmax())
    return ndi.binary_dilation(ndi.binary_fill_holes(connected),iterations=1)

def collar_mask(a,edge,source=False):
    result=color_body_mask(a)
    x=np.arange(W)
    boundary=np.interp(x,COLLAR_X,edge)
    collar=(x[None,:]>=COLLAR_X[0])&(x[None,:]<=COLLAR_X[-1])&(Y>=boundary[None,:])
    return result|(collar&~head_foreground(a) if source else collar)

def feather_mask(a,mask):
    # Antialias only the spatial cut of a drawn layer, not between poses.
    # Blend alpha over one source pixel at the contour; retain interior.
    coverage=ndi.gaussian_filter(mask.astype(float),sigma=.45)
    a=a.copy(); a[:,:,3]=np.rint(a[:,:,3]*coverage).astype(np.uint8)
    a[a[:,:,3]==0]=0
    return a
def rgba_crop(i):
    z=source.crop((i%3*512,i//3*512,(i%3+1)*512,(i//3+1)*512))
    a=np.array(z);m=a[:,:,3]>=128; y,x=np.where(m&(np.indices(m.shape)[0]>=438))
    cx=(x.min()+x.max())/2;cy=y.max()
    a[a[:,:,3]==0]=0; a[:,:,3]=np.minimum(255,np.rint(a[:,:,3].astype(float)*255/254)).astype(np.uint8)
    z=Image.fromarray(a)
    inv=1/scale; dx=cx-143/scale; dy=cy-359/scale
    z=z.transform((W,H),Image.Transform.AFFINE,(inv,0,dx,0,inv,dy),Image.Resampling.BICUBIC)
    a=np.array(z);a[a[:,:,3]==0]=0
    return a
def make_cells(*, legacy=False):
    # The pose-specific face, fringe, eyes, ornament and chin are actual
    # independently drawn cells. Preserve the accepted original outfit/body.
    # Hair is in front of the collar; its changing occlusion is retained.
    body_mask=color_body_mask(base) if legacy else collar_mask(base,NEUTRAL_COLLAR)
    body=feather_mask(base,body_mask);body[225:]=base[225:]
    cells=[]
    for i,(dx,dy) in enumerate(moves):
        a=rgba_crop(i)
        mask=~(color_body_mask(a) if legacy else collar_mask(a,SOURCE_COLLARS[i],source=True));mask[222:]=False
        a=feather_mask(a,mask)
        h=Image.new('RGBA',(W,H));h.alpha_composite(Image.fromarray(a),(dx,dy))
        z=Image.fromarray(body);z.alpha_composite(h)
        zz=np.array(z)
        # This scene is a standing head/upper-body bow; the belt and legs do
        # not move. Remove cut-edge remnants on the fixed lower garment.
        zz[222:]=base[222:]
        zz[zz[:,:,3]==0]=0
        cells.append(Image.fromarray(zz))
    return cells
if __name__=='__main__':
    cells=make_cells()
    out=Image.new('RGBA',(W*len(cells),H))
    for i,c in enumerate(cells):
        out.paste(c,(i*W,0))
    out.save(HERE/'candidate.png')
