"""Independently verify the fixed product art, two-stage meaning and compiled
exposures. Native/standard raster review is a Pillow approximation, not WPF."""
from pathlib import Path
from io import BytesIO
import json, hashlib, subprocess
import numpy as np
from PIL import Image, ImageDraw

D=Path(__file__).resolve().parent; ROOT=D.parents[1]; A=ROOT/'src/HagoromoChan.Desktop/Assets'
BASE='b8e06989da6d89a3540895f022bdc1a2e5a3c575'; W,H=288,368
neutral=Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,W,H))
n=np.asarray(neutral)
def geom(im):
    a=np.asarray(im.convert('RGBA')); y,x=np.where(a[:180,:,3]>=128)
    f=a[103:172,40:251];r,g,b=f[:,:,:3].transpose(2,0,1).astype(float)
    ey,ex=np.nonzero((f[:,:,3]>210)&(g>1.04*r)&(g>1.2*b)&(g>58)&(r>40));ex+=40;ey+=103
    l=ex<146;assert l.sum()>=40 and (~l).sum()>=40
    dx=ex[~l].mean()-ex[l].mean();dy=ey[~l].mean()-ey[l].mean()
    return dict(width=int(x.max()-x.min()+1),area=len(x),eye_separation=float(np.hypot(dx,dy)),
        iris_center_x=float(ex.mean()),head_center_x=float(x.mean()))
def raster(im):
    v=Image.new('RGBA',(176,260));v.paste(im.resize((176,225),Image.Resampling.LANCZOS),(0,35));return v
def raster_geom(im):
    y,x=np.where(np.asarray(raster(im))[:145,:,3]>=128);return int(x.max()-x.min()+1),len(x)
base=geom(neutral);br=raster_geom(neutral)
def model(g):
    return abs(g['width']/base['width']-1)<=.035 and abs(g['area']/base['area']-1)<=.035 and abs(g['eye_separation']/base['eye_separation']-1)<=.06
def eyes_front(f):return np.array_equal(np.asarray(f)[120:165,80:206],n[120:165,80:206])
def smile(f):return bool(np.count_nonzero(np.any(np.asarray(f)[166:175,132:160]!=n[166:175,132:160],axis=2))>100)
def hand_up(f):return bool(np.count_nonzero(np.any(np.asarray(f)[222:326]!=n[222:326],axis=2))>2000)
def hand_down(f):return np.array_equal(np.asarray(f)[222:],n[222:])
def gesture_meaning(f,side):
    if len(f)!=5:return False
    signed=-1 if side=='left' else 1
    gaze=[signed*(geom(im)['iris_center_x']-base['iris_center_x']) for im in f]
    # Orient to the window with hands down; unmistakably return to the
    # person before the hand rises and the smile, keep direct eyes afterward.
    return (gaze[0]>4 and gaze[1]>4 and abs(gaze[2])<2 and
        all(hand_down(f[i]) for i in (0,1,2,4)) and
        eyes_front(f[3]) and smile(f[3]) and hand_up(f[3]) and
        eyes_front(f[4]) and smile(f[4]))
def digest(im):return hashlib.sha256(im.tobytes()).hexdigest()
expected=[(0,130,False),(3,115,False),(2,135,False),(1,480,False),(4,120,False),(-1,500,True)]
T=json.loads((D/'product-timing.json').read_text())
report={'fixed_base':BASE,'original':base,'original_260_raster':br,'candidate':{},'negative_controls':{}}
frames={}
for side in ('left','right'):
    p=A/f'LocalActions/peek-{side}.png'
    atlas=Image.open(p).convert('RGBA')
    old=Image.open(BytesIO(subprocess.check_output(['git','show',BASE+':'+str(p.relative_to(ROOT))],cwd=ROOT))).convert('RGBA')
    assert atlas.size==old.size==(W*5,H)
    assert p.read_bytes()==(D/f'peek-{side}.png').read_bytes()
    cells=[atlas.crop((i*W,0,(i+1)*W,H)) for i in range(5)]
    prior=[old.crop((i*W,0,(i+1)*W,H)) for i in range(5)]
    for i in (0,2,3):assert cells[i].tobytes()==prior[i].tobytes()
    # Same approved chest hand and body below the head/neck.
    assert cells[1].crop((0,222,W,H)).tobytes()==prior[1].crop((0,222,W,H)).tobytes()
    assert len({digest(f) for f in cells})==5
    info={'atlas_sha256':hashlib.sha256(p.read_bytes()).hexdigest(),'window_glance_and_turn_cells_unchanged':[0,3,2],
          'chest_body_below_222_unchanged':True,'cells':{}}
    for i,f in enumerate(cells):
        g=geom(f);rg=raster_geom(f);assert model(g)
        assert abs(rg[0]/br[0]-1)<=.05 and abs(rg[1]/br[1]-1)<=.05
        assert f.crop((0,326 if i==1 else 222,W,H)).tobytes()==neutral.crop((0,326 if i==1 else 222,W,H)).tobytes()
        info['cells'][str(i)]=g|{'rendered_width_area':rg,'rgba_sha256':digest(f),'front_eye_pixels_exact':eyes_front(f),'smile':smile(f),'chest_body':hand_up(f)}
    poses=[cells[i] for i in (0,3,2,1,4)]
    assert gesture_meaning(poses,side),(side,'two-stage intention not visible')
    negatives={
      'old_sideways_chest': [cells[0],cells[3],cells[2],prior[1],cells[4]],
      'chest_before_gaze_returns': [cells[i] for i in (0,3,1,2,4)],
      'old_chest_still_held_on_release': [cells[0],cells[3],cells[2],cells[1],prior[4]],
      'no_distinct_chest_greeting': [cells[0],cells[3],cells[2],cells[4],cells[4]],
    }
    report['negative_controls'][side]={k:not gesture_meaning(v,side) for k,v in negatives.items()}
    assert all(report['negative_controls'][side].values())
    t=T[f'peek-{side}']
    assert t['artwork']==f'peek-{side}' and t['preview_ms']==980 and t['event_ms']==1480
    assert [(x['cell'],x['duration_ms'],x['can_yield']) for x in t['sequence']]==expected
    frames[side]=[neutral]+poses+[neutral]
    report['candidate'][side]=info
report['product_timing']=T
durs=[500]+[d for _,d,_ in expected]
labels=['front','window gaze','head follows','face back','smile + hand','hand down','front rest']
for tag,bg in [('native','#20242a'),('dark','#20242a'),('light','#eef0f3')]:
    w,h=(W,H) if tag=='native' else (176,260)
    panels=[];board=Image.new('RGB',(w*7,(h+20)*2),bg);draw=ImageDraw.Draw(board)
    for i,label in enumerate(labels):
        p=Image.new('RGB',(w*2,h),bg)
        for j,side in enumerate(('left','right')):
            f=frames[side][i];im=f if tag=='native' else raster(f);p.paste(im,(j*w,0),im);board.paste(im,(i*w,j*(h+20)),im)
            draw.text((i*w+4,j*(h+20)+h+3),label+' '+str(durs[i])+'ms',fill='#222' if tag=='light' else '#fff')
        panels.append(p)
    assert panels[0].tobytes()==panels[-1].tobytes()
    dest=D/f'playback-{tag}.png'
    panels[0].save(dest,save_all=True,append_images=panels[1:],duration=durs,loop=0,disposal=0,blend=0)
    with Image.open(dest) as q:
        assert q.n_frames==7
        for i,d in enumerate(durs):
            q.seek(i);assert q.info['duration']==d and q.convert('RGB').tobytes()==panels[i].tobytes()
    board.save(D/f'compare-{tag}.jpg',quality=93)
report['review']={'native_wpf_executed':False,'method':'Pillow native + standard 176x260, compiled actual sequence','decoded_exact':True,'native_and_standard_frames_each':7}
(D/'qa.json').write_text(json.dumps(report,indent=2)+'\n')
print('PASS two-stage intention, exact anterior window/turn cells, same chest body/head model, original sideways and sequence negative controls (8), native/standard APNG exposure and pixels')
