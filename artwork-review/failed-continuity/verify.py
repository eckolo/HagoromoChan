"""Independent product-cell geometry, contact and exposure checks."""
from pathlib import Path
from PIL import Image
import numpy as np,json
from scipy import ndimage as ndi
P=Path(__file__).resolve().parent;A=P.parents[1]/'src/HagoromoChan.Desktop/Assets'
W,H=288,368;Y,X=np.indices((H,W))
atlas=Image.open(A/'MascotReactions.png').convert('RGBA');base=atlas.crop((0,0,W,H));b=np.array(base)
sheet=Image.open(A/'LocalActions/failed.png').convert('RGBA');assert sheet.size==(2880,368)
frames=[sheet.crop((i*W,0,(i+1)*W,H)) for i in range(10)]
durations=[60,60,60,70,70,230,65,65,60,60];assert sum(durations)==800
LX=[77.5,85.8,97.6,115.2,122.0,144.1,125.4,110.8,87.4,77.5]
RX=[209.4,198.2,189.4,169.9,161.9,144.1,163.6,177.2,198.7,209.4]
LY=[267.8,276.1,275.5,262.1,259.5,266.2,269.5,270.2,278.7,267.8]
RY=[267.4,277.7,276.9,263.6,260.1,266.2,269.7,271.3,280.6,267.4]
def canonical(a):
 a=a.copy();a[a[:,:,3]==0]=0;return a
def metrics(fs):
 if len(fs)!=10:return None
 out=[]
 for i,f in enumerate(fs):
  a=np.array(f)
  if a.shape!=b.shape:return None
  r,g,bl,al=a.transpose(2,0,1).astype(int)
  skin=(r>188)&(g>145)&(bl>112)&(r-g<85)&(g-bl<65)&(r-bl>20)&(r-g>4)&(al>130)&(Y>=240)&(Y<306)&(X>43)&(X<245)
  labs,_=ndi.label(skin);sz=np.bincount(labs.ravel());sz[0]=0
  hands=[]
  for k in np.where(sz>=150)[0]:
   y,x=np.where(labs==k);hands.append(dict(x=round(float(x.mean()),3),y=round(float(y.mean()),3),area=int(sz[k])))
  hands.sort(key=lambda k:k['x'])
  dif=(canonical(a)!=canonical(b)).any(2)
  out.append(dict(cell=i,hands=hands,crown_diff=int(dif[:105].sum()),support_diff=int(dif[326:].sum()),
   body_diff=int(dif[190:].sum()),shoulder_diff=int(dif[199:237,40:248].sum()),
   sleeve_diff=int(dif[237:310,40:248].sum()),mouth_diff=int(dif[160:182,130:160].sum())))
 return out
def valid(fs):
 q=metrics(fs)
 if q is None:return False
 for i,m in enumerate(q):
  h=m['hands']
  if m['crown_diff'] or m['support_diff'] or len(h)!=(1 if i==5 else 2):return False
  if abs(h[0]['x']-LX[i])>3 or abs(h[-1]['x']-RX[i])>3 or abs(h[0]['y']-LY[i])>4 or abs(h[-1]['y']-RY[i])>4:return False
  if i==5 and h[0]['area']<300:return False
  if 0<i<9 and (m['shoulder_diff']<600 or m['sleeve_diff']<1500):return False
 return q[0]['body_diff']==0 and q[0]['mouth_diff']>20 and np.array_equal(canonical(np.array(fs[9])),canonical(b))
assert valid(frames)
old=atlas.crop((2*W,2*H,3*W,3*H))
nc=frames.copy();nc[5]=nc[4]
reorder=frames.copy();reorder[2],reorder[4]=reorder[4],reorder[2]
slip=frames.copy();a=np.array(slip[5]);a[326:]=np.roll(a[326:],1,axis=1);slip[5]=Image.fromarray(a)
frozen=frames.copy();a=np.array(frozen[4]);a[199:237]=b[199:237];frozen[4]=Image.fromarray(a)
noLead=frames.copy();noLead[0]=base
neg={'missing':frames[:5],'old_direct':[old]*9+[base],'missing_contact':nc,'reversed_approach':reorder,'foot_slip':slip,'shoulder_fixed':frozen,'lost_expression_lead':noLead}
assert all(not valid(a) for a in neg.values())
# Approximate native full canvas and standard 260DIP. All three panels share
# the actual product source cells; no in-between synthesized by rendering.
def panel(z,bg,small):
 if not small:
  a=Image.new('RGBA',(W,H),bg);a.alpha_composite(z);return a
 a=Image.new('RGBA',(176,260),bg);q=z.resize((176,round(H*176/W)),Image.Resampling.LANCZOS);a.alpha_composite(q,(0,260-q.height));return a
def mix(z):
 a=Image.new('RGBA',(W+352,H),(45,48,55,255));x=0
 for p in [panel(z,(45,48,55,255),False),panel(z,(45,48,55,255),True),panel(z,(240,237,228,255),True)]:
  a.alpha_composite(p,(x,H-p.height));x+=p.width
 return a
def apng(name,images,times):
 seq=[];d=[]
 for im,ms in zip(images,times):
  if seq and seq[-1].tobytes()==im.tobytes():d[-1]+=ms
  else:seq.append(im);d.append(ms)
 seq[0].save(P/name,save_all=True,append_images=seq[1:],duration=d,loop=0,disposal=0,blend=0)
 f=Image.open(P/name);assert f.n_frames==len(seq)
 for i,im in enumerate(seq):
  f.seek(i);assert f.convert('RGBA').tobytes()==im.tobytes() and f.info['duration']==d[i]
 return dict(frames=len(seq),durations=d)
play=[base]+frames
new=apng('failed-review.png',[mix(a) for a in play],[1000]+durations)
oldr=apng('old-failed-review.png',[mix(a) for a in [base,old,base]],[1072,664,64])
for bg,name in [((45,48,55,255),'dark'),((240,237,228,255),'light')]:
 out=Image.new('RGBA',(176*len(play),260),bg)
 for i,a in enumerate(play):out.alpha_composite(panel(a,bg,True),(176*i,0))
 out.save(P/f'compare-260-{name}.png')
# All exposures are observable with ideal 30ms sampling, even one skipped.
for off in range(30):
 for omit in range(-1,27):
  ticks=[off+30*i for i in range(27) if i!=omit and off+30*i<800];t=0
  for ms in durations:
   assert any(t<=q<t+ms for q in ticks)
   t+=ms
(P/'verification.json').write_text(json.dumps(dict(metrics=metrics(frames),negative_controls={k:not valid(v) for k,v in neg.items()},durations=durations,apng={'new':new,'old':oldr}),indent=2)+'\n')
print('PASS ten cells, seven negative controls, decoded',new['frames']+oldr['frames'],'frames')
