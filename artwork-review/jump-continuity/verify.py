"""Independent geometry and product-order APNG checks (Pillow approximation, not WPF)."""
from pathlib import Path
from PIL import Image
import numpy as np, json, math
P=Path(__file__).resolve().parent;ROOT=P.parents[1]
A=ROOT/'src/HagoromoChan.Desktop/Assets'
base=Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,288,368))
sheet=Image.open(A/'LocalActions/jumping.png').convert('RGBA')
assert sheet.size==(2304,408)
W,H=288,408;PAD=40
normal=Image.new('RGBA',(W,H));normal.paste(base,(0,PAD))
frames=[sheet.crop((i*W,0,(i+1)*W,H)) for i in range(8)]
order=[0,1,2,3,4,5,6,1,0,7]
durations=[60,65,60,60,80,60,60,65,60,80];assert sum(durations)==650
shifts=[4,9,-6,-15,-30,-23,-6,0];soles=[399,399,399,384,373,387,399,399]
b=np.array(base)
def canonical(a):
 a=a.copy();a[a[:,:,3]==0]=0;return a
def metrics(images):
 if len(images)!=8:return None
 result=[]
 for i,img in enumerate(images):
  a=np.array(img)
  if a.shape!=(H,W,4):return None
  y,x=np.where(a[:,:,3]>=128); d=shifts[i];k=PAD+d
  if not len(y):return None
  aligned=canonical(a[k:k+150]);bf=canonical(b[:150])
  hd=int((aligned!=bf).any(2).sum())
  planted=int((canonical(a[379:])!=canonical(b[339:])).any(2).sum())
  torso=int((canonical(a[k+225:k+325,30:258])!=canonical(b[225:325,30:258])).any(2).sum())
  headmask=(a[:,:,3]>=128)&(np.indices(a.shape[:2])[0]<int(y.min())+180); hx=np.where(headmask)[1]
  result.append(dict(cell=i,head_top=int(y.min()),head_width=int(hx.max()-hx.min()+1),foot_bottom=int(y.max()),head_difference=hd,planted_difference=planted,torso_articulation_difference=torso))
 return result
def valid(images):
 q=metrics(images)
 return q is not None and all(m['head_top']==51+shifts[i] and m['head_width']==234 and
    m['foot_bottom']==soles[i] and m['head_difference']==0 and
    (soles[i]!=399 or m['planted_difference']==0) and (i==7 or m['torso_articulation_difference']>1000)
    for i,m in enumerate(q)) and np.array_equal(canonical(np.array(images[7])),canonical(np.array(normal)))
assert valid(frames)
old=Image.open(A/'MascotReactions.png').convert('RGBA').crop((288,736,576,1104))
oldp=Image.new('RGBA',(W,H));oldp.paste(old,(0,PAD))
def translate(img,dx,dy):
 z=Image.new('RGBA',img.size);z.paste(img,(dx,dy));return z
slip=frames.copy();a=np.array(slip[1]);a[379:]=np.roll(a[379:],1,axis=1);slip[1]=Image.fromarray(a)
head=frames.copy();a=np.array(head[4]);a[:180]=np.roll(a[:180],2,axis=1);head[4]=Image.fromarray(a)
rigid=frames.copy();rigid[4]=translate(normal,0,-30)
reordered=frames.copy();reordered[3],reordered[5]=reordered[5],reordered[3]
neg={'missing':frames[:4],'old_direct':[oldp]*7+[normal],'foot_slip':slip,'head_shift':head,'rigid_bounce':rigid,'air_order':reordered}
assert all(not valid(v) for v in neg.values())
# fixed intrinsic WPF canvas is 530x780; width-limited scale 530/288 and
# bottom aligned. Standard output width=floor(260*530/780)=176.
def render(img,bg,standard):
 if not standard:
  out=Image.new('RGBA',(W,H),bg);out.alpha_composite(img);return out
 out=Image.new('RGBA',(176,260),bg)
 z=img.resize((176,round(H*176/W)),Image.Resampling.LANCZOS);out.alpha_composite(z,(0,260-z.height))
 return out
def combined(z):
 parts=[render(z,(45,48,55,255),False),render(z,(45,48,55,255),True),render(z,(240,237,228,255),True)]
 o=Image.new('RGBA',(W+352,H),(45,48,55,255))
 x=0
 for a in parts:o.alpha_composite(a,(x,H-a.height));x+=a.width
 return o
def apng(name,images,times):
 seq=[];d=[]
 for im,ms in zip(images,times):
  if seq and seq[-1].tobytes()==im.tobytes():d[-1]+=ms
  else:seq.append(im);d.append(ms)
 seq[0].save(P/name,save_all=True,append_images=seq[1:],duration=d,loop=0,disposal=0,blend=0)
 f=Image.open(P/name);assert f.n_frames==len(seq)
 for i,im in enumerate(seq):
  f.seek(i);assert f.convert('RGBA').tobytes()==im.tobytes() and f.info['duration']==d[i],(i,f.info)
 return dict(frames=len(seq),durations=d)
play=[normal]+[frames[i] for i in order]
new=apng('jump-review.png',[combined(a) for a in play],[1000]+durations)
oldseq=[];oldt=[]
for start in range(0,650,50):
 p=start/650;ms=min(50,650-start)
 if p<.09 or p>=.92:a=normal
 else:
  arc=math.sin((p-.09)/.83*math.pi);step=round(12*arc)
  lift=round(step*780/200/(530/288))
  a=translate(oldp,0,-lift)
 oldseq.append(a);oldt.append(ms)
oldreview=apng('old-jump-review.png',[combined(a) for a in [normal]+oldseq],[1000]+oldt)
for color,name in [((45,48,55,255),'dark'),((240,237,228,255),'light')]:
 out=Image.new('RGBA',(176*len(play),260),color)
 for i,a in enumerate(play):out.alpha_composite(render(a,color,True),(176*i,0))
 out.save(P/f'compare-260-{name}.png')
# Independently verify every 30ms offset with one omitted nominal tick.
for off in range(30):
 for omit in range(-1,22):
  ticks=[off+30*i for i in range(22) if i!=omit and off+30*i<650]
  t=0
  for ms in durations:
   assert any(t<=tick<t+ms for tick in ticks)
   t+=ms
out=dict(metrics=metrics(frames),negative_controls={key:not valid(val) for key,val in neg.items()},
 head_shift=shifts,sequence=order,exposure_ms=durations,nominal_samples='all offsets 0..29 with zero or one skipped tick',new_apng=new,old_apng=oldreview)
(P/'verification.json').write_text(json.dumps(out,indent=2)+'\n')
print(json.dumps(out))
