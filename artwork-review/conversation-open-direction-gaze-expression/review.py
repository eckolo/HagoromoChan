"""Independent visual, exact-source and product timing check.
Pillow raster/APNG, not a native WPF or human real-time playtest."""
from pathlib import Path
from io import BytesIO
import json, hashlib, subprocess
import numpy as np
from PIL import Image, ImageDraw
D=Path(__file__).resolve().parent;ROOT=D.parents[1];A=ROOT/'src/HagoromoChan.Desktop/Assets'
BASE='e13209cce20db64bf752f9109f70df0a8504c537';W,H=288,368
neutral=Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,W,H));n=np.asarray(neutral)
def geom(im):
 a=np.asarray(im.convert('RGBA'));y,x=np.where(a[:180,:,3]>=128)
 f=a[103:172,40:251];r,g,b=f[:,:,:3].transpose(2,0,1).astype(float)
 ey,ex=np.nonzero((f[:,:,3]>210)&(g>1.04*r)&(g>1.2*b)&(g>58)&(r>40));ex+=40;ey+=103
 l=ex<146;assert l.sum()>=40 and (~l).sum()>=40
 dx=ex[~l].mean()-ex[l].mean();dy=ey[~l].mean()-ey[l].mean()
 return dict(width=int(x.max()-x.min()+1),area=int(len(x)),eye_separation=float(np.hypot(dx,dy)),
  iris_center_x=float(ex.mean()),head_center_x=float(x.mean()),eye_angle=float(np.degrees(np.arctan2(dy,dx))))
def raster(im):
 v=Image.new('RGBA',(176,260));v.paste(im.resize((176,225),Image.Resampling.LANCZOS),(0,35));return v
def raster_geom(im):
 y,x=np.where(np.asarray(raster(im))[:145,:,3]>=128);return int(x.max()-x.min()+1),len(x)
base=geom(neutral);br=raster_geom(neutral)
def model(g):
 return abs(g['width']/base['width']-1)<=.035 and abs(g['area']/base['area']-1)<=.035 and abs(g['eye_separation']/base['eye_separation']-1)<=.06
def mouth(im,angle):
 a=np.asarray(im.rotate(-angle,Image.Resampling.BICUBIC,center=(145,188)))[160:179,132:162]
 r,g,b=a[:,:,:3].transpose(2,0,1).astype(int);y,x=np.where((r-g>36)&(r-b>40)&(r>100)&(a[:,:,3]>200))
 return [len(x),int(np.ptp(x)+1) if len(x) else 0,int(np.ptp(y)+1) if len(y) else 0]
def digest(im):return hashlib.sha256(im.tobytes()).hexdigest()
def hand_up(f):return bool(np.count_nonzero(np.any(np.asarray(f)[222:326]!=n[222:326],axis=2))>2000)
def hand_down(f):return np.array_equal(np.asarray(f)[222:],n[222:])
def collar(f):return not np.any(np.asarray(f)[190:219,120:168,3]<230)
def meaning(f,side):
 if len(f)!=4:return False
 try:g=[geom(x) for x in f]
 except (AssertionError,ValueError):return False
 sign=-1 if side=='left' else 1
 dx=[x['iris_center_x']-base['iris_center_x'] for x in g]
 head=[x['head_center_x']-base['head_center_x'] for x in g]
 ang=[x['eye_angle']-base['eye_angle'] for x in g]
 mouth_sizes=[mouth(x,a) for x,a in zip(f,[0,0,5.5,0])]
 question=lambda m:20<=m[0]<=50 and 5<=m[1]<=10 and 4<=m[2]<=8
 smile=lambda m:55<=m[0]<=100 and 12<=m[1]<=18 and 5<=m[2]<=10
 return (all(model(x) for x in g) and all(collar(x) for x in f)
  and all(hand_down(f[i]) for i in [0,1,3]) and hand_up(f[2])
  and sign*dx[0]>4 and abs(dx[1])<.5 and abs(dx[3])<.5
  and all(abs(ang[i])<1 and abs(head[i])<.5 for i in (0,1,3))
  and -7<ang[2]<-4 and abs(dx[2]-head[2])<1.5 and abs(head[2])<6
  and all(question(m) for m in mouth_sizes[:2]) and all(smile(m) for m in mouth_sizes[2:]))
expected=[(0,420,False),(2,100,False),(1,640,False),(3,140,False),(-1,500,True)]
T=json.loads((D/'product-timing.json').read_text())
report={'fixed_base':BASE,'original':base,'original_260_raster':br,'candidate':{},'negative_controls':{}}
frames={}; favored=None
def prior_cells(side):
 path=f'src/HagoromoChan.Desktop/Assets/LocalActions/peek-{side}.png'
 im=Image.open(BytesIO(subprocess.check_output(['git','show',BASE+':'+path],cwd=ROOT))).convert('RGBA')
 assert im.size==(W*5,H)
 return [im.crop((i*W,0,(i+1)*W,H)) for i in range(5)]
old={s:prior_cells(s) for s in ('left','right')}
approved=old['right'][1];released=old['right'][4]
for side in ('left','right'):
 p=A/f'LocalActions/peek-{side}.png'; atlas=Image.open(p).convert('RGBA'); prior=old[side]
 assert atlas.size==(W*4,H) and p.read_bytes()==(D/f'peek-{side}.png').read_bytes()
 cells=[atlas.crop((i*W,0,(i+1)*W,H)) for i in range(4)]
 assert cells[0].tobytes()==prior[0].tobytes() and cells[2].tobytes()==prior[2].tobytes()
 assert cells[1].crop((0,222,W,H)).tobytes()==prior[1].crop((0,222,W,H)).tobytes()
 assert cells[1].crop((0,0,W,180)).tobytes()==approved.crop((0,0,W,180)).tobytes()
 assert cells[3].tobytes()==released.tobytes()
 if side=='right':assert cells[1].tobytes()==approved.tobytes()
 assert len({digest(f) for f in cells})==4
 info={'atlas_sha256':hashlib.sha256(p.read_bytes()).hexdigest(),'straight_question_and_return_exact':True,
  'same_favored_head_rgba_0_180':hashlib.sha256(approved.crop((0,0,W,180)).tobytes()).hexdigest(),
  'favored_full_greeting_exact':side=='right','chest_body_below_222_unchanged':True,'release_exact':True,'cells':{}}
 for i,f in enumerate(cells):
  g=geom(f);rg=raster_geom(f);assert model(g)
  assert abs(rg[0]/br[0]-1)<=.05 and abs(rg[1]/br[1]-1)<=.05
  assert f.crop((0,326 if i==1 else 222,W,H)).tobytes()==neutral.crop((0,326 if i==1 else 222,W,H)).tobytes()
  assert collar(f)
  info['cells'][str(i)]=g|{'rendered_width_area':rg,'rgba_sha256':digest(f),'mouth':mouth(f,5.5 if i==1 else 0),'chest_body':hand_up(f),'interior_alpha_below_230':0}
 poses=[cells[i] for i in (0,2,1,3)];assert meaning(poses,side),(side,'intended performance not visible')
 opposite='right' if side=='left' else 'left'
 other=old[opposite][0];hole=np.array(cells[1]);hole[202,145,3]=0
 negatives={
   'reintroduced_question_head_tilt':[prior[3],cells[2],cells[1],cells[3]],
   'old_right_inclined_expression':[cells[0],cells[2],old['left'][1],cells[3]],
   'wrong_window_side':[other,cells[2],cells[1],cells[3]],
   'chest_before_eyes_return':[cells[0],cells[1],cells[2],cells[3]],
   'no_distinct_question':[cells[3],cells[2],cells[1],cells[3]],
   'no_chest_greeting':[cells[0],cells[2],cells[3],cells[3]],
   'new_collar_hole':[cells[0],cells[2],Image.fromarray(hole),cells[3]]
 }
 report['negative_controls'][side]={k:not meaning(v,side) for k,v in negatives.items()};assert all(report['negative_controls'][side].values())
 t=T[f'peek-{side}'];assert t['artwork']==f'peek-{side}' and t['preview_ms']==1300 and t['event_ms']==1800
 assert [(x['cell'],x['duration_ms'],x['can_yield']) for x in t['sequence']]==expected
 frames[side]=[neutral]+poses+[neutral];report['candidate'][side]=info
report['product_timing']=T
durs=[500]+[d for _,d,_ in expected]
labels=['front','question eyes hold','eyes back','left tilt + smile','hand down','front rest']
for tag,bg in [('native','#20242a'),('dark','#20242a'),('light','#eef0f3')]:
 w,h=(W,H) if tag=='native' else (176,260)
 panels=[];board=Image.new('RGB',(w*6,(h+20)*2),bg);draw=ImageDraw.Draw(board)
 for i,label in enumerate(labels):
  panel=Image.new('RGB',(w*2,h),bg)
  for j,side in enumerate(('left','right')):
   f=frames[side][i];im=f if tag=='native' else raster(f);panel.paste(im,(j*w,0),im);board.paste(im,(i*w,j*(h+20)),im)
   draw.text((i*w+4,j*(h+20)+h+3),label+' '+str(durs[i])+'ms',fill='#222' if tag=='light' else '#fff')
  panels.append(panel)
 assert panels[0].tobytes()==panels[-1].tobytes()
 dest=D/f'playback-{tag}.png';panels[0].save(dest,save_all=True,append_images=panels[1:],duration=durs,loop=0,disposal=0,blend=0)
 with Image.open(dest) as q:
  assert q.n_frames==6
  for i,d in enumerate(durs):q.seek(i);assert q.info['duration']==d and q.convert('RGB').tobytes()==panels[i].tobytes()
 board.save(D/f'compare-{tag}.jpg',quality=93)
report['review']={'native_wpf_executed':False,'method':'Pillow native and 176x260 dark/light with compiled timeline','decoded_exact':True,'frames_each':6}
(D/'qa.json').write_text(json.dumps(report,indent=2)+'\n')
print('PASS straight question, identical favored left-inclined head expression and release, independent original hand poses, collar, 14 negative controls, APNG exact native/dark/light')
