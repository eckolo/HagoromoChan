"""M124 model-continuity candidate. Same native canonical head on both sides.

Existing separately authored head/eye layers furnish the original model.
The prior A upper-body gesture and smile are retained as local authored
artwork; only layer registration and rigid head rotation change. No scaling of
head, no mirror, no whole-body pose warping, no fixed-pixel rule across motions.
"""
from pathlib import Path
from io import BytesIO
import hashlib, json, subprocess, math
import numpy as np
from PIL import Image, ImageDraw, ImageFilter
ROOT=Path(__file__).resolve().parents[2]; OUT=Path(__file__).resolve().parent
A=ROOT/'src/HagoromoChan.Desktop/Assets'; W,H=288,368
BASE='9578cb507790a86b5441283f4b66d29e095f67da'
def read_old(side):
    p=f'src/HagoromoChan.Desktop/Assets/LocalActions/peek-{side}.png'
    return Image.open(BytesIO(subprocess.check_output(['git','show',BASE+':'+p],cwd=ROOT))).convert('RGBA')
def normalize(im):
    arr=np.asarray(im).copy();arr[arr[:,:,3]==0,:3]=0;return Image.fromarray(arr)
neutral=Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,W,H))
head_template=Image.open(A/'MascotThinkingHead.png').convert('RGBA')
body_template=Image.open(A/'MascotThinkingBody.png').convert('RGBA')
n=np.asarray(neutral).copy(); mask=np.asarray(head_template)[:,:,3]>0
# Above the neckline all original neutral pixels belong to the model; exact
# original alpha is retained wherever the head is opaque.
mask[:180]|=n[:180,:,3]>0
nh=n.copy();nh[~mask]=0;canonical=normalize(Image.fromarray(nh))
eyelayers=Image.open(A/'MascotUnreadEyes.png').convert('RGBA')
mouthlayers=Image.open(ROOT/'artwork-review/conversation-open-curiosity/mouth-layers.png').convert('RGBA')
def neutral_body():
    # Original standing body, with the canonical existing shirt/neck underlay
    # only behind the separated hair. No replacement of lower arms/cloth.
    a=n.copy();a[mask]=0
    under=np.asarray(body_template).copy();under[~mask]=0
    return normalize(Image.alpha_composite(Image.fromarray(under),Image.fromarray(a)))
body0=neutral_body()
def angle(im,degrees):
    return im.rotate(degrees,Image.Resampling.BICUBIC,center=(145,188),expand=False)
def smile(head,side):
    # Existing transparent smile from earlier review, straighten its native
    # tilt, reduce only mouth size to the canonical face's mouth design.
    row=0 if side=='left' else 1
    layer=mouthlayers.crop((288,row*H,576,(row+1)*H));mouth=layer.crop(layer.getbbox())
    mouth=mouth.rotate(-16 if side=='left' else 16,Image.Resampling.BICUBIC,expand=True)
    mouth=mouth.crop(mouth.getbbox()).resize((16,9),Image.Resampling.LANCZOS)
    # Lift the small neutral mouth line from the existing face texture, not
    # the chin/eyes. Duplicate neighboring skin color with a soft edge.
    out=head.copy();skin=head.crop((132,158,161,171));skin=skin.resize((29,13))
    patch=Image.new('L',(29,13));ImageDraw.Draw(patch).rounded_rectangle((5,3,24,10),radius=3,fill=255)
    patch=patch.filter(ImageFilter.GaussianBlur(1.3));out.paste(skin,(132,164),patch)
    p=Image.new('RGBA',(W,H));p.paste(mouth,(138,166));return Image.alpha_composite(out,p)
def head_pose(side,phase):
    h=canonical.copy()
    if phase in (0,1):
        x=0 if side=='left' else W
        h=Image.alpha_composite(h,eyelayers.crop((x,0,x+W,H)))
    if phase==1:h=smile(h,side)
    deg=(1 if side=='left' else -1)*[0,4.5,1.3][phase]
    return normalize(angle(h,deg)),deg
def apex_body(side):
    old=read_old(side).crop((W,0,2*W,H))
    if side=='left':
        # The already-authored unread body has the same canonical left chest
        # gesture and the same full-size torso/ornaments as neutral.
        a=np.asarray(Image.open(A/'MascotUnread.png').convert('RGBA')).copy()
        a[mask]=0
        under=np.asarray(body_template).copy();under[~mask]=0
        body=normalize(Image.alpha_composite(Image.fromarray(under),Image.fromarray(a)))
        # Actual chest hand of this source is restored as foreground.
        return body,Image.open(A/'MascotUnread.png').convert('RGBA')
    # Right side: use the actual independently authored A right chest arm and
    # shoulder / sleeve, preserving neutral center bodice, waist and feet.
    ar=np.asarray(old).copy(); yy,xx=np.indices((H,W))
    r,g,b=ar[:,:,:3].transpose(2,0,1).astype(int)
    warm=(r>b+18)&(r>g+5)&(ar[:,:,3]>0)
    removed=(yy<180)|((yy<215)&warm&(xx>173))
    ar[removed]=0
    # Polygon follows the right shoulder/arm overlap and the lateral front
    # panel seam, not the body midline. The belt bow and pendant remain.
    p=Image.new('L',(W,H));ImageDraw.Draw(p).polygon(
        [(152,183),(288,183),(288,321),(180,321),(177,297),(181,274),
         (185,254),(184,238),(178,224),(166,207),(150,199)],fill=255)
    patch=p.filter(ImageFilter.GaussianBlur(.7))
    body=Image.composite(Image.fromarray(ar),body0,patch)
    return normalize(body),old
def foreground(side,old):
    # Retain the actual chest fingertip on top of hair/neck as it rises.
    poly={'left':[(105,211),(113,203),(132,196),(145,196),(153,201),(151,209),(143,219),(129,225),(116,223),(109,219)],
          'right':[(152,188),(158,186),(167,189),(175,198),(181,210),(176,215),(169,208),(162,201),(155,198)]}[side]
    mask=Image.new('L',(W,H));ImageDraw.Draw(mask).polygon(poly,fill=255)
    a=np.asarray(old).copy();a[np.asarray(mask)==0]=0;return Image.fromarray(a)
def build(side,phase):
    h,deg=head_pose(side,phase)
    if phase==0:
        # Eye-first anticipation; exact original standing body. Compositing
        # the eye layer directly gives an exact normal-model boundary.
        x=0 if side=='left' else W
        return normalize(Image.alpha_composite(neutral,eyelayers.crop((x,0,x+W,H)))),h,body0,deg
    if phase==1:
        body,old=apex_body(side)
        f=Image.alpha_composite(Image.alpha_composite(body,h),foreground(side,old))
        f.paste(neutral.crop((0,326,W,H)),(0,326))
    else:
        body=body0
        f=Image.alpha_composite(body,h)
    return normalize(f),h,body,deg
if __name__=='__main__':
    out=OUT/'candidate';out.mkdir(exist_ok=True)
    canonical.save(out/'canonical-head.png');body0.save(out/'normal-body.png')
    frames={};qa={'base':BASE,'head_uniform_scale':1,'neck_pivot':[145,188],'phases_ms':[115,400,120,500],'sides':{},'atlas_sha256':{}}
    inputs=[A/n for n in ('MascotReactions.png','MascotThinkingHead.png','MascotThinkingBody.png','MascotUnreadEyes.png','MascotUnread.png')]+[ROOT/'artwork-review/conversation-open-curiosity/mouth-layers.png']
    qa['source_sha256']={str(p.relative_to(ROOT)):hashlib.sha256(p.read_bytes()).hexdigest() for p in inputs}
    qa['old_atlas_rgba_sha256']={s:hashlib.sha256(read_old(s).tobytes()).hexdigest() for s in ('left','right')}
    for side in ('left','right'):
        sheet=Image.new('RGBA',(W*3,H));frames[side]=[neutral];qa['sides'][side]=[]
        for i in range(3):
            f,h,b,deg=build(side,i);sheet.paste(f,(W*i,0));frames[side].append(f)
            f.save(out/f'{side}-{i}.png');h.save(out/f'{side}-{i}-head.png');b.save(out/f'{side}-{i}-body.png')
            qa['sides'][side].append({'angle':deg,'head_rgba_sha256':hashlib.sha256(h.tobytes()).hexdigest(),'rgba_sha256':hashlib.sha256(f.tobytes()).hexdigest()})
        frames[side].append(neutral);sheet.save(out/f'peek-{side}.png',optimize=True)
        qa['atlas_sha256'][side]=hashlib.sha256((out/f'peek-{side}.png').read_bytes()).hexdigest()
    for bg in ('#20242a','#eef0f3'):
        name='dark' if bg=='#20242a' else 'light'
        board=Image.new('RGB',(W*5,H*2),bg)
        for j,side in enumerate(('left','right')):
            for i,f in enumerate(frames[side]): board.paste(f,(i*W,j*H),f)
        board.save(out/f'compare-native-{name}.jpg',quality=91)
    (out/'manifest.json').write_text(json.dumps(qa,indent=2)+'\n')
