#!/usr/bin/env python3
"""M108 head registration correction from independent fixed pre-feedback commit."""
import hashlib, io, json, subprocess
from pathlib import Path
import numpy as np
from PIL import Image
here=Path(__file__).resolve().parent
repo=here.parents[2]
p=here.parent
base_revision='ea885e2c6664aaf1b18937d588a3e67850d35317'
def original(path):
    return subprocess.check_output(['git','-C',str(repo),'show',f'{base_revision}:{path.relative_to(repo)}'])
def load(path): return Image.open(io.BytesIO(original(path))).convert('RGBA')
F=json.loads(original(p/'frames.json')); Q=json.loads(original(p/'qa.json'))
atlases={group:load(p/(group+'.png')) for group in F['groups']}
layers=load(p/'layers.png')
neutral_path=repo/'src/HagoromoChan.Desktop/Assets/MascotReactions.png'
neutral=np.array(load(neutral_path).crop((0,0,288,368)))
neutral[neutral[:,:,3]==0,:3]=0
before={'idle':Image.fromarray(neutral)}
for key,v in F['atlas'].items():
    x,y,w,h=v['rect']; before[key]=atlases[Path(v['file']).stem].crop((x,y,x+w,y+h))
after=before.copy()
# Reuse the fixed front head/neck/shoulders of the supported one-hand pose.
# Use real eye pixels from a separate gaze cell, then add the already authored
# hand layer (paper is already foreground in that independent layer).
# No head rescaling, rotation, whole-face redraw, or modification of other frames.
for key,eye_key in [('think_entry','gaze_left'),('think_apex','gaze_up'),('think_return','open_scroll')]:
    image=before['release_start'].copy()
    # Remove the previous raised hand from the collar/upper paper region.
    # brush_reach is the authored free-hand-below-paper source, so it supplies
    # a clean neck and top paper without leaving a duplicate hand.
    image.paste(before['brush_reach'].crop((80,180,180,215)),(80,180))
    image.paste(before[eye_key].crop((90,123,196,168)),(90,123))
    x,y,w,h=F['layers'][key+'-raised-hand']['rect']
    image=Image.alpha_composite(image,layers.crop((x,y,x+w,y+h)))
    a=np.array(image);a[a[:,:,3]==0,:3]=0
    assert np.array_equal(a[215:],np.array(before[key])[215:])
    after[key]=Image.fromarray(a)
# Keep actual eyelid art but crop to the same two eye regions used by bundled
# blink composition; feather the boundary and preserve standard head alpha.
a=np.array(before['open_scroll']);b=np.array(before['blink']);out=a.copy()
for l,t,r,bot in [(98,127,139,165),(146,124,200,165)]:
    for y in range(t,bot):
        for x in range(l,r):
            edge=min(x-l,r-1-x,y-t,bot-1-y);strength=min(edge/5,1)
            out[y,x,:3]=np.round(a[y,x,:3].astype(float)*(1-strength)+b[y,x,:3].astype(float)*strength)
after['blink']=Image.fromarray(out)
# Head geometry measured relative to the canonical neutral, before and after.
head_rows=[]
def stats(im):
    a=np.array(im);m=(a!=neutral).any(-1)
    # Actual head silhouette below the crown up to y180, independent of hands.
    y,x=np.where(a[:180,:,3]>=128)
    cb=[int(x.min()),int(y.min()),int(x.max())+1,int(y.max())+1]
    return dict(crown_diff=int(m[:123].sum()),outer_diff=int(m[:180,:90].sum()+m[:180,200:].sum()),
                head_upper_diff=int(m[:180].sum()),alpha_bbox_xyxy=cb,
                alpha_silhouette_diff=int(((a[:160,:,3]>=128)!=(neutral[:160,:,3]>=128)).sum()))
for key in before:
    old,new=stats(before[key]),stats(after[key])
    assert new['crown_diff']==new['outer_diff']==new['alpha_silhouette_diff']==0,(key,new)
    assert new['alpha_bbox_xyxy']==stats(before['idle'])['alpha_bbox_xyxy']
    head_rows.append(dict(frame=key,before=old,after=new))
# Reject in-place fake corrections that would leave any scaled/tilted head.
assert all(stats(before[k])['crown_diff']>15000 for k in ('think_entry','think_apex','think_return'))
assert stats(before['blink'])['head_upper_diff']>stats(after['blink'])['head_upper_diff']
# Non-head invariants incl. fixed scroll/paper/grip/support. Preserve other
# atlases byte-for-byte rather than re-encoding unrelated material.
for group in ('onehand','reading'):
    for idx,key in enumerate(F['groups'][group]): atlases[group].paste(after[key],(288*idx,0))
    target=p/(group+'.png');atlases[group].save(target,optimize=True)
    (repo/'src/HagoromoChan.Desktop/Assets/WorkActivity'/target.name).write_bytes(target.read_bytes())
for row in Q['checks']:
    key=row['frame'];a=np.array(after[key]);m=(a!=neutral).any(-1)
    row['anchor_differences']={k:int(m[y0:y1,x0:x1].sum()) for k,(x0,y0,x1,y1) in Q['fixed_rectangles'].items()}
    row['sha256']=hashlib.sha256(a.tobytes()).hexdigest()
    if key.startswith('think_'): row['kind']='fixed-neutral-head-existing-gaze-and-authored-hand'
    if key=='blink': row['kind']='fixed-neutral-head-feathered-eye-only'
Q['intentional_changes']='All crown and outer head pixels anchored to the same neutral artwork. Think uses fixed front head plus existing gaze and independent authored hand; feathered blink patches only eyes. Scroll and effects may legitimately occlude below head. No per-frame scaling.'
Q['head_registration']={'base_commit':base_revision,'neutral_bbox_xyxy':stats(before['idle'])['alpha_bbox_xyxy'],'frames':head_rows}
(p/'qa.json').write_text(json.dumps(Q,ensure_ascii=False,indent=2)+'\n')
F['notes']='Existing runtime rules unchanged. Think frames reuse the fixed neutral head/neck and independent authored hand and eye layers; blink uses two feathered eye regions. All cells retain one head and foot scale.'
(p/'frames.json').write_text(json.dumps(F,ensure_ascii=False,indent=2)+'\n')
print('PASS all 28 fixed head registration rows; altered only blink and three think frames')
