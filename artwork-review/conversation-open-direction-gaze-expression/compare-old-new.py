"""Pillow comparison of BOTH old and new exact fixed atlases at original
exposures; no common time stretching or interpolation. Not WPF playback."""
from pathlib import Path
from io import BytesIO
from PIL import Image,ImageDraw
import json,subprocess
D=Path(__file__).resolve().parent;ROOT=D.parents[1];A=ROOT/'src/HagoromoChan.Desktop/Assets'
BASE='e13209cce20db64bf752f9109f70df0a8504c537'
W,H=288,368
neutral=Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,W,H))
timing_old=json.loads(subprocess.check_output(['git','show',BASE+':artwork-review/conversation-open-curiosity-two-actions/product-timing.json'],cwd=ROOT))
timing_new=json.loads((D/'product-timing.json').read_text())
tracks=[];edges={0,500}
for label,timing in [('OLD',timing_old),('NEW',timing_new)]:
 for side in ['left','right']:
  p=f'src/HagoromoChan.Desktop/Assets/LocalActions/peek-{side}.png'
  im=Image.open(BytesIO(subprocess.check_output(['git','show',BASE+':'+p],cwd=ROOT)) if label=='OLD' else ROOT/p).convert('RGBA')
  seq=timing['peek-'+side]['sequence'];cells=[im.crop((i*W,0,(i+1)*W,H)) for i in range(im.width//W)]
  tracks.append((label,side,seq,cells,timing['peek-'+side]['preview_ms']))
  for f in seq:edges.add(500+f['start_ms']);edges.add(500+f['start_ms']+f['duration_ms'])
edges=sorted(edges|{500+max(t[4] for t in tracks)+500})
# Keep exactly actual old/new durations. Earlier finishing track stays neutral.
for tag,bg,fg in [('dark','#20242a','white'),('light','#eef0f3','#20242a')]:
 frames=[];dur=[]
 for lo,hi in zip(edges,edges[1:]):
  out=Image.new('RGB',(704,282),bg);draw=ImageDraw.Draw(out)
  for j,(label,side,seq,cells,preview) in enumerate(tracks):
   pose=neutral
   for f in seq:
    if f['start_ms']<=lo-500<f['start_ms']+f['duration_ms'] and f['cell']>=0:pose=cells[f['cell']];break
   v=Image.new('RGBA',(176,260));v.paste(pose.resize((176,225),Image.Resampling.LANCZOS),(0,35))
   out.paste(v,(j*176,0),v);draw.text((j*176+5,264),f'{label} {side}  {preview}ms',fill=fg)
  ms=hi-lo
  if frames and out.tobytes()==frames[-1].tobytes():dur[-1]+=ms
  else:frames.append(out);dur.append(ms)
 file=D/f'comparison-old-new-{tag}.png'
 frames[0].save(file,save_all=True,append_images=frames[1:],duration=dur,loop=0,disposal=0,blend=0)
 with Image.open(file) as q:
  assert q.n_frames==len(frames)
  for i,ms in enumerate(dur):q.seek(i);assert q.info['duration']==ms and q.convert('RGB').tobytes()==frames[i].tobytes()
 print(tag,len(frames),sum(dur),dur)
