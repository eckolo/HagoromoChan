"""Register the three existing shallow-nod drawings and a short mid-nod pose.
No startup-bow drawings, live transforms, pose blending or head rescaling.
"""
from pathlib import Path
from PIL import Image
import numpy as np
HERE=Path(__file__).resolve().parent
ROOT=HERE.parents[2]
A=ROOT/'src/HagoromoChan.Desktop/Assets'
source=Image.open(HERE/'source.png').convert('RGBA');assert source.size==(864,368)
base=np.array(Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,288,368)))
# Registration by cheek center (not hair's asymmetrical outline). The added
# cell is a distinct 3-pixel deeper position of the half-lidded upper unit,
# still shallower than closed-eye apex. Reuse that half-lidded intermediate
# on rising before the original open-eye recovery. No rescaling.
POSES=[(0,-2,0),(0,-2,3),(1,-3,0),(2,-2,0)]

def make_cells():
    # Preserve the source's complete head/neck/upper collar unit, including
    # the actual contact, instead of cutting at the hair/neck boundary.
    # The four-pixel spatial feather is on the fixed lower scarf seam only.
    Y=np.arange(368)[:,None]
    under=base.copy();under[:208]=0
    cells=[]
    for i,dx,dy in POSES:
        a=np.array(source.crop((i*288,0,(i+1)*288,368)))
        coverage=np.clip((221-(Y+dy))/4,0,1)
        a[:,:,3]=np.round(a[:,:,3]*coverage).astype(np.uint8)
        a[a[:,:,3]==0]=0
        z=Image.fromarray(under);z.alpha_composite(Image.fromarray(a),(dx,dy))
        out=np.array(z);out[222:]=base[222:];out[out[:,:,3]==0]=0
        cells.append(Image.fromarray(out))
    return cells
if __name__=='__main__':
    frames=make_cells();out=Image.new('RGBA',(288*len(frames),368))
    for i,c in enumerate(frames):out.paste(c,(i*288,0))
    out.save(HERE/'candidate.png')
