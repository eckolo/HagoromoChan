"""Verify review uses the exact down-facing standard art, independent timing
fixtures for neutral entry and inherited left pose, and old direct comparison."""
from pathlib import Path
from PIL import Image
import numpy as np,json
P=Path(__file__).resolve().parent;A=P.parents[1]/'src/HagoromoChan.Desktop/Assets'
W,H=288,368
s=Image.open(A/'LocalActions/look-continuity.png').convert('RGBA');assert s.size==(3744,368)
atlas=Image.open(A/'MascotReactions.png').convert('RGBA');base=atlas.crop((0,0,W,H))
frames=[s.crop((i*W,0,(i+1)*W,H)) for i in range(13)]
assert frames[0].tobytes()==base.tobytes()
# Standard review shares actual down poses and original stance. Independent
# expected direction and body anchors use actual original pixel geometry.
b=np.array(base);Y,X=np.indices((H,W))
def canonical(a):
 a=a.copy();a[a[:,:,3]==0]=0;return a
def inspect(z):
 a=np.array(z);r,g,bl,al=a.transpose(2,0,1).astype(int)
 iy,ix=np.where((al>=200)&(g>r*1.04)&(g>bl*1.2)&(g>58)&(r>40)&(Y>90)&(Y<205)&(X>40)&(X<240))
 dif=(canonical(a)!=canonical(b)).any(2)
 return {'iris_x':round(float(ix.mean()),3),'iris_y':round(float(iy.mean()),3),'fixed_lower_diff':int(dif[222:].sum())}
def valid(f):
 if len(f)!=4:return False
 q=[inspect(a) for a in f]
 return q[0]['iris_y']<q[1]['iris_y']<q[2]['iris_y']<q[3]['iris_y'] and q[3]['iris_y']-q[0]['iris_y']>15 and all(a['fixed_lower_diff']==0 for a in q) and f[0].tobytes()==base.tobytes()
assert valid([frames[i] for i in (0,10,11,12)])
old=atlas.crop((2*W,0,3*W,H))
neg={'old_direct':[base,old,old,old],'missing_mid':[base,frames[10],frames[12],frames[12]],
 'wrong_direction':[base,frames[7],frames[8],frames[9]],'wrong_return':[base,frames[10],frames[12],frames[11]]}
assert all(not valid(v) for v in neg.values())
def panel(z,bg,small):
 if not small:
  a=Image.new('RGBA',(W,H),bg);a.alpha_composite(z);return a
 a=Image.new('RGBA',(176,260),bg);q=z.resize((176,round(H*176/W)),Image.Resampling.LANCZOS);a.alpha_composite(q,(0,260-q.height));return a
def mix(z):
 a=Image.new('RGBA',(W+352,H),(45,48,55,255));x=0
 for p in [panel(z,(45,48,55,255),False),panel(z,(45,48,55,255),True),panel(z,(240,237,228,255),True)]:
  a.alpha_composite(p,(x,H-p.height));x+=p.width
 return a
def apng(name,images,ms):
 seq=[];t=[]
 for a,d in zip(images,ms):
  if seq and seq[-1].tobytes()==a.tobytes():t[-1]+=d
  else:seq.append(a);t.append(d)
 seq[0].save(P/name,save_all=True,append_images=seq[1:],duration=t,loop=0,disposal=0,blend=0)
 f=Image.open(P/name);assert f.n_frames==len(seq)
 for i,a in enumerate(seq):
  f.seek(i);assert f.convert('RGBA').tobytes()==a.tobytes() and f.info['duration']==t[i]
 return {'frames':len(seq),'durations':t}
normal=[0,10,11,12,11,10,0];ms=[60,60,60,440,45,45,90]
handoff=[3,2,1,0,10,11,12,11,10,0];hm=[25,45,45,45,45,45,370,45,45,90]
assert sum(ms)==sum(hm)==800
r={}
r['normal']=apng('review-normal.png',[mix(frames[i]) for i in normal],ms)
r['handoff']=apng('review-from-look.png',[mix(frames[i]) for i in handoff],hm)
r['old']=apng('old-review.png',[mix(a) for a in [base,old,base]],[72,664,64])
for bg,name in [((45,48,55,255),'dark'),((240,237,228,255),'light')]:
 out=Image.new('RGBA',(176*10,260*2),bg)
 for row,seq in enumerate((normal,handoff)):
  for i,j in enumerate(seq):out.alpha_composite(panel(frames[j],bg,True),(i*176,row*260))
 out.save(P/f'compare-260-{name}.png')
(P/'verification.json').write_text(json.dumps(dict(down=[inspect(frames[i]) for i in (0,10,11,12)],negative_controls={k:not valid(v) for k,v in neg.items()},
 normal_cells=normal,normal_ms=ms,handoff_cells=handoff,handoff_ms=hm,apng=r),indent=2)+'\n')
print('PASS shared down art; four negative controls; decoded',sum(a['frames'] for a in r.values()),'frames')
