"""Independent pixel and timing proof of standard directional look artwork."""
from pathlib import Path
from PIL import Image
import numpy as np,json
P=Path(__file__).resolve().parent;A=P.parents[1]/'src/HagoromoChan.Desktop/Assets'
W,H=288,368
atlas=Image.open(A/'MascotReactions.png').convert('RGBA')
base=atlas.crop((0,0,W,H));sheet=Image.open(A/'LocalActions/look-continuity.png').convert('RGBA')
assert sheet.size==(13*W,H)
frames=[sheet.crop((i*W,0,(i+1)*W,H)) for i in range(13)]
b=np.array(base);Y,X=np.indices((H,W))
EX=[146.1,140,130.8,127,151.3,154.1,156.6,144.6,144,147.3,146.7,144.8,142.8]
EY=[144.7,144.7,145.4,144.7,144.7,144,143.7,141.3,140.3,134.9,147.4,151.8,164.2]
def canonical(a):
 a=a.copy();a[a[:,:,3]==0]=0;return a
def metrics(fs):
 if len(fs)!=13:return None
 out=[]
 for i,f in enumerate(fs):
  a=np.array(f)
  if a.shape!=b.shape:return None
  r,g,bl,al=a.transpose(2,0,1).astype(int)
  hy,hx=np.where((al>=128)&(Y<180));iy,ix=np.where((al>=200)&(g>1.04*r)&(g>1.2*bl)&(g>58)&(r>40)&(Y>90)&(Y<205)&(X>40)&(X<240))
  if not len(hx) or not len(ix):return None
  dif=(canonical(a)!=canonical(b)).any(2)
  outside=int((dif&~((X>=105)&(X<=186)&(Y>=134)&(Y<=159))).sum())
  out.append(dict(cell=i,head_top=int(hy.min()),head_width=int(hx.max()-hx.min()+1),head_center_x=(int(hx.min())+int(hx.max()))/2,
   eye_x=round(float(ix.mean()),3),eye_y=round(float(iy.mean()),3),iris_pixels=len(ix),
   body_difference=int(dif[222:].sum()),outside_eye_difference=outside))
 return out
def valid(fs):
 q=metrics(fs)
 return q is not None and all(8<=a['head_top']<=12 and 229<=a['head_width']<=238 and a['iris_pixels']>=80 and
  abs(a['eye_x']-EX[i])<=2 and abs(a['eye_y']-EY[i])<=2 and a['body_difference']==0 and
  (i not in (1,4,7,10) or a['outside_eye_difference']==0) for i,a in enumerate(q)) and np.array_equal(canonical(np.array(fs[0])),canonical(b))
assert valid(frames)
direct=frames.copy();direct[1]=direct[2]=direct[3]
old=frames.copy();old[1]=old[2]=old[3]=atlas.crop((0,H,W,2*H))
wrong=frames.copy();wrong[3],wrong[6]=wrong[6],wrong[3]
slip=frames.copy();a=np.array(slip[11]);a[350:]=np.roll(a[350:],1,axis=1);slip[11]=Image.fromarray(a)
leak=frames.copy();a=np.array(leak[1]);a[85,140,0]^=1;leak[1]=Image.fromarray(a)
negative={'missing':frames[:7],'same_apex':direct,'old_independent_pose':old,'opposite':wrong,'foot_slip':slip,'eye_lead_hair':leak}
assert all(not valid(v) for v in negative.values())
# Pillow approximation of original image canvas, width-limited standard 260DIP.
def panel(z,bg,standard):
 if not standard:
  a=Image.new('RGBA',(W,H),bg);a.alpha_composite(z);return a
 a=Image.new('RGBA',(176,260),bg)
 q=z.resize((176,round(176*H/W)),Image.Resampling.LANCZOS);a.alpha_composite(q,(0,260-q.height));return a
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
results={}
for d,apex in [('left',3),('right',6),('up',9),('down',12)]:
 order=[0,apex-2,apex-1,apex,apex-1,apex-2,0];ms=[60,60,60,240,60,60,60]
 results[d]=apng(f'look-{d}.png',[mix(frames[i]) for i in order],ms)
# Actual state transition time boundaries independently specified in Core fixture.
times=[0,60,120,180,225,270,315,360,405,450,500,550,595,640,685,730,775,820,865,925]
order=[0,4,5,6,5,4,0,1,2,3,2,1,0,10,11,12,11,10,0]
assert len(times)==len(order)+1
results['retarget']=apng('retarget-review.png',[mix(frames[i]) for i in order],np.diff(times).tolist())
# Old direct whole-body cells, for comparison of the prior direct switch.
oldseq=[base]+[atlas.crop((x*W,y*H,(x+1)*W,(y+1)*H)) for x,y in [(1,1),(0,1),(1,0),(2,0)]]+[base]
results['old']=apng('old-direction-review.png',[mix(z) for z in oldseq],[120,240,240,240,240,120])
for bg,name in [((45,48,55,255),'dark'),((240,237,228,255),'light')]:
 out=Image.new('RGBA',(176*4,260*4),bg)
 for d in range(4):
  for i,j in enumerate([0,1+d*3,2+d*3,3+d*3]):out.alpha_composite(panel(frames[j],bg,True),(i*176,d*260))
 out.save(P/f'compare-260-{name}.png')
(P/'verification.json').write_text(json.dumps(dict(metrics=metrics(frames),negatives={k:not valid(v) for k,v in negative.items()},apng=results,retarget_times_ms=times,retarget_cells=order),indent=2)+'\n')
print('PASS 13 authored cells, 6 geometry negative controls and',sum(x['frames'] for x in results.values()),'decoded frames')
