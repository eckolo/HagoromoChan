"""M124: distinct curious glance, then person-facing tilted greeting.
Use the approved canonical head and prior chest-arm drawings at one scale.
No extra intermediate whole-body artwork or motion-wide deformations.
"""
from pathlib import Path
import importlib.util, subprocess
from io import BytesIO
from PIL import Image, ImageDraw, ImageFilter
import numpy as np
from scipy.ndimage import distance_transform_edt
D=Path(__file__).resolve().parent;ROOT=D.parents[1]; A=ROOT/'src/HagoromoChan.Desktop/Assets'
spec=importlib.util.spec_from_file_location('scale',D.parent/'conversation-open-curiosity-scale/assemble.py')
scale=importlib.util.module_from_spec(spec);spec.loader.exec_module(scale)
W,H=scale.W,scale.H;neutral=scale.neutral
# The already-authored small open questioning mouth from the original
# character's concerned expression. Remove only the original small smile
# from canonical face texture. The source skin patch supplies native color.
original=Image.open(A/'MascotReactions.png').convert('RGBA')
concern=original.crop((576,736,864,1104))
def question(head):
    h=head.copy()
    skin=h.crop((132,155,161,163)).resize((29,15),Image.Resampling.BICUBIC)
    patch=Image.new('L',(29,15));ImageDraw.Draw(patch).rounded_rectangle((2,1,27,13),radius=4,fill=255)
    patch=patch.filter(ImageFilter.GaussianBlur(.8));h.paste(skin,(132,164),patch)
    # Native opening is a small soft oval, not a wide surprised mouth.
    # Extract only pigmented mouth pixels; composite with the canonical skin.
    raw=np.asarray(concern.crop((141,157,154,168))).copy()
    r,g,b=raw[:,:,:3].transpose(2,0,1).astype(float)
    score=np.clip((r-g-24)/52,0,1)
    raw[:,:,3]=(raw[:,:,3]*score).astype('uint8')
    mouth=Image.fromarray(raw);layer=Image.new('RGBA',(W,H));layer.paste(mouth,(140,164))
    return Image.alpha_composite(h,layer)
def complete_shoulder(body):
    # Turning the original head exposes a thin cape margin formerly hidden
    # by hair. Extend the already authored scarf fabric under that occlusion
    # only; preserve all opaque collar, shoulder and body pixels.
    a=np.asarray(body).copy()
    yy,xx=np.indices((H,W));r,g,b=a[:,:,:3].transpose(2,0,1).astype(int)
    cape=(a[:,:,3]>=248)&(r>125)&(g>125)&(b>155)&(b>=r)&(yy>=190)&(yy<=225)
    dist,idx=distance_transform_edt(~cape,return_indices=True)
    # Smooth extension under the prior hair boundary; only existing
    # cape colors are used, with a continuous anti-aliased cap silhouette.
    poly=Image.new('L',(W*4,H*4));d=ImageDraw.Draw(poly)
    paths=[[(89,206),(96,199),(108,192),(118,188),(122,191),(118,200),(110,211),(100,218)],
           [(168,188),(181,192),(193,199),(199,206),(190,218),(178,211),(168,200),(165,191)]]
    for path in paths:d.polygon([(x*4,y*4) for x,y in path],fill=255)
    m=np.asarray(poly.resize((W,H),Image.Resampling.LANCZOS).filter(ImageFilter.GaussianBlur(.55))).copy()
    m[dist>10]=0
    under=a[idx[0],idx[1]].copy();under[:,:,3]=m
    return Image.alpha_composite(Image.fromarray(under),body)
def compose(body,head,fg=None):
    result=Image.alpha_composite(complete_shoulder(body),head)
    if fg is not None:result=Image.alpha_composite(result,fg)
    result.paste(neutral.crop((0,326,W,H)),(0,326))
    return scale.normalize(result)
def make(side):
    sign=1 if side=='left' else -1
    x=0 if side=='left' else W
    q=question(scale.canonical)
    sideq=Image.alpha_composite(q,scale.eyelayers.crop((x,0,x+W,H)))
    # First action: eyes lead from the identical standing body; then the
    # deliberate side tilt holds. Return the eyes/face without raising hands.
    first=scale.normalize(Image.alpha_composite(question(neutral),scale.eyelayers.crop((x,0,x+W,H))))
    turned=compose(scale.body0,scale.angle(sideq,sign*4.5))
    turned.paste(neutral.crop((0,222,W,H)),(0,222))
    returned=scale.normalize(question(neutral))
    # Second action: looking at the person, head gently inclined toward
    # the opposite side of the window-facing lean, soft smile and hand.
    smile=scale.smile(scale.canonical,side)
    tilted=scale.angle(smile,-sign*5.5)
    body,arm=scale.apex_body(side)
    greet=compose(body,tilted,scale.foreground(side,arm))
    # The approved chest body below y222 is exact. Three alpha-edge pixels
    # at the tilted hair tip otherwise leak into that unrelated region.
    prior=Image.open(BytesIO(subprocess.check_output(['git','show',
      '1faea808e205fd01345388c6b6ba2ccf9cc2f4fe:src/HagoromoChan.Desktop/Assets/LocalActions/peek-'+side+'.png'],cwd=ROOT))).convert('RGBA')
    greet.paste(prior.crop((W,222,2*W,H)),(0,222))
    # Release the hand and slight tilt; lingering smile, normal support.
    settle=scale.normalize(scale.smile(neutral,side))
    return [first,greet,returned,turned,settle]
if __name__=='__main__':
    board=Image.new('RGB',(W*5,H*2),'#30343c')
    for j,side in enumerate(('left','right')):
        frames=make(side);sheet=Image.new('RGBA',(W*5,H))
        for i,f in enumerate(frames):sheet.paste(f,(W*i,0))
        sheet.save(D/f'peek-{side}.png',optimize=True)
        for i,k in enumerate((0,3,2,1,4)):
            f=frames[k];board.paste(f,(i*W,j*H),f)
    board.save(D/'native-dark.png')
