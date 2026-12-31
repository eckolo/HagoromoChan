from PIL import Image,ImageDraw
from pathlib import Path
import numpy as np
import io,subprocess,hashlib,json
P=Path(__file__).resolve().parent; ROOT=P.parents[1]
A=ROOT/'src/HagoromoChan.Desktop/Assets/MascotReactions.png'
OLD='48c8f763bfb6179aaaf91d0e18437310e6b04722'
# Always use the old immutable Git source, never the already-composited atlas.
old_bytes=subprocess.check_output(['git','show',OLD+':src/HagoromoChan.Desktop/Assets/MascotReactions.png'],cwd=ROOT)
S=Image.open(io.BytesIO(old_bytes)).convert('RGBA'); C=[S.crop((i%3*288,i//3*368,(i%3+1)*288,(i//3+1)*368)) for i in range(5)]
# Paths trace just below hair and along neck/upper collar, keeping hair and skin, no waist.
paths=[
[(0,218),(73,218),(98,210),(113,202),(119,195),(130,189),(139,191),(145,194),(153,190),(162,190),(173,194),(184,202),(196,211),(216,218),(287,218)],
[(0,219),(70,219),(95,216),(115,204),(126,193),(138,187),(144,190),(152,190),(161,187),(174,194),(184,207),(197,215),(220,219),(287,219)],
[(0,222),(75,222),(101,213),(113,205),(126,199),(138,196),(148,198),(157,196),(168,197),(181,203),(192,211),(218,220),(287,222)],
[(0,219),(72,219),(95,211),(107,195),(122,189),(133,188),(140,190),(146,193),(157,191),(166,194),(178,201),(192,213),(218,220),(287,220)],
[(0,220),(72,220),(100,216),(114,205),(128,193),(139,188),(148,191),(159,189),(167,186),(178,190),(188,199),(205,213),(219,219),(287,220)]
]
def mask(poly):
 m=Image.new('L',(288*4,368*4)); d=ImageDraw.Draw(m); d.polygon([(x*4,y*4) for x,y in [(0,0),(287,0)]+list(reversed(poly))],fill=255);return m.resize((288,368),Image.Resampling.LANCZOS)
ms=[]
for i,poly in enumerate(paths):
 m=np.array(mask(poly)).astype(float)
 c=np.array(C[i]).astype(float);r,g,b=c[:,:,:3].transpose(2,0,1)
 # In the neck/shoulder area exclude navy, white scarf and yellow
 # embroidery accidentally intersected by the coarse tracing. Warm skin
 # and hair edges survive; above y180 the original face is untouched.
 y,x=np.indices(r.shape)
 warm=np.clip((r-b-1)/10,0,1)*np.clip((r-g+2)/7,0,1)
 # Gold embroidery has high G-B relative to R-G; keep skin at neck.
 gold=np.clip((g-b-(r-g)*2-10)/12,0,1)
 skin=(y<198)&(x>124)&(x<166)&(r>165)&(b>100)
 warm*=1-gold*(~skin)
 strength=np.clip((y-180)/5,0,1)
 m=m*(1-strength+strength*warm)
 ms.append(Image.fromarray(m.round().astype('uint8')))
def apply(im,m):
 im=im.copy(); a=np.array(im);a[:,:,3]=(a[:,:,3].astype(np.uint16)*np.array(m)//255).astype('uint8');return Image.fromarray(a)
body=apply(C[0],Image.fromarray(255-np.array(ms[0])))
shifts=[0,0,0,5,-8]
new=S.copy(); frames=[C[0]]
for i in range(1,5):
 h=apply(C[i],ms[i]);backing=body.copy();backing.alpha_composite(h,(shifts[i],0))
 # Exact upper source (only rigid translation for neck registration) and
 # exact neutral lower body, including RGB bytes in transparent areas.
 top=Image.new('RGBA',(288,368));top.paste(C[i],(shifts[i],0))
 backing.paste(top.crop((0,0,288,178)),(0,0))
 backing.paste(C[0].crop((0,222,288,368)),(0,222))
 new.paste(backing,(i%3*288,i//3*368));frames.append(backing)
new.save(A)
# Independent old-vs-new checks; geometry uses actual delivered RGBA.
old=[np.array(c) for c in C]; after=[np.array(c) for c in frames]
def differences(a,b):return int(np.any(a!=b,axis=2).sum())
def anchored(seq):
 return all(np.array_equal(c[222:],seq[0][222:]) for c in seq[1:])
assert anchored(after) and not anchored(old)
# Intentional old gesture entry/exit accepted; negative one-frame drift of
# the lower body and wrong registered head in a sustained target rejected.
bad=[c.copy() for c in after];bad[2][350,140,0]^=1;assert not anchored(bad)
def head_exact(seq):
 for i in range(1,5):
  placed=Image.new('RGBA',(288,368));placed.paste(C[i],(shifts[i],0))
  if not np.array_equal(np.array(placed)[:178],seq[i][:178]):return False
 return True
assert head_exact(after)
bad=[c.copy() for c in after];bad[3][:178]=np.roll(bad[3][:178],1,axis=1);assert not head_exact(bad)
# No edits to Neutral, Blink, Wave, Jump or Concerned (including hidden RGB).
for i in [0,5,6,7,8]:
 box=(i%3*288,i//3*368,(i%3+1)*288,(i//3+1)*368)
 assert S.crop(box).tobytes()==new.crop(box).tobytes()
report={'oldSha256':hashlib.sha256(old_bytes).hexdigest(),'newPixelSha256':hashlib.sha256(new.tobytes()).hexdigest(),
 'shifts':shifts,'lowerDiffOldVsNeutral':[differences(c[222:],old[0][222:]) for c in old],
 'lowerDiffNewVsNeutral':[differences(c[222:],after[0][222:]) for c in after],
 'footDiffOldVsNeutral':[differences(c[326:],old[0][326:]) for c in old],
 'headUpperExactRigid':True,'unchangedCells':[0,5,6,7,8],'negativeControls':3}
# Contact sheets and abrupt direction changes, no extra neutral intermediate;
# variable directional dwell is illustrative, not an alteration of event logic.
for label,bg in [('dark',(45,48,55)),('light',(245,245,243))]:
 sheet=Image.new('RGB',(177*5,520),bg)
 for j,seq in enumerate([C,frames]):
  for i,c in enumerate(seq):
   z=c.resize((177,226),Image.Resampling.LANCZOS);sheet.paste(z,(i*177,j*260+34),z)
 sheet.save(P/f'compare-260-{label}.png')
order=[0,3,4,1,2,4,3,2,0];ms=[700,400,400,400,400,200,200,400,700]
def panels(c):
 x=Image.new('RGB',(642,368),(80,80,80));x.paste(c,(0,0),c)
 for at,bg in [(288,(45,48,55)),(465,(245,245,243))]:
  z=Image.new('RGB',(177,260),bg);q=c.resize((177,226),Image.Resampling.LANCZOS);z.paste(q,(0,34),q);x.paste(z,(at,108))
 return x
for name,seq in [('old',C),('registered',frames)]:
 fs=[panels(seq[i]) for i in order]; p=P/f'{name}.png'
 fs[0].save(p,save_all=True,append_images=fs[1:],duration=ms,loop=0,disposal=0,blend=0)
 with Image.open(p) as q:
  assert q.n_frames==len(fs)
  for i,(f,t) in enumerate(zip(fs,ms)):
   q.seek(i);assert round(q.info['duration'])==t and q.convert('RGB').tobytes()==f.tobytes()
report['APNG']='2 x 9, decoded exact RGB/exposure; illustrative input order'
(P/'verification.json').write_text(json.dumps(report,indent=2)+'\n')
print(report)
