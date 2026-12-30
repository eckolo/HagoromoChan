#!/usr/bin/env python3
"""Product atlas + reflected timeline verification; Pillow display approximation, not WPF."""
from pathlib import Path
import json, hashlib, math, sys
import numpy as np
from PIL import Image, ImageDraw, ImageFont
D=Path(__file__).resolve().parent; ROOT=D.parents[2]; A=ROOT/'src/HagoromoChan.Desktop/Assets'; OUT=D/'production-candidate'
sys.path.insert(0,str(D.parent/'product-path-review'))
from display_geometry import render
m=json.loads((OUT/'manifest.json').read_text())
for name,h in m['source_sha256'].items(): assert hashlib.sha256((D/name).read_bytes()).hexdigest()==h
images=[Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,288,368))]; names=['idle']
for key,group in m['atlases'].items():
    p=A/'WorkActivity'/(key+'.png')
    assert hashlib.sha256(p.read_bytes()).hexdigest()==m['atlas_sha256'][key]
    im=Image.open(p).convert('RGBA')
    assert im.size==(len(group)*288,368)
    for i,name in enumerate(group):
        cell=im.crop((i*288,0,(i+1)*288,368))
        assert hashlib.sha256(cell.tobytes()).hexdigest()==m['cel_rgba_sha256'][name]
        images.append(cell);names.append(name)
def landmarks(im,idx):
    a=np.asarray(im); mask=a[:,:,3]>=128
    assert not mask[[0,-1],:].any() and not mask[:,[0,-1]].any()
    yy,xx=np.nonzero(mask[:180]); fy,fx=np.nonzero(mask[350:])
    assert len(fx) and 357<=350+fy.max()<=361 and abs(fx.mean()-144)<=3
    assert 23800<=len(xx)<=26500 and 216<=xx.max()-xx.min()+1<=240
    rgba=(a.astype(np.uint16)*a[:,:,3:4].astype(np.uint16)+127)//255
    r,g,b=rgba[:,:,:3].transpose(2,0,1).astype(int)
    ring=((r<190)&(g>180)&(b>190)&(g-r>30)&mask)[225:267,65:120].sum()
    assert ring>=24 if idx in list(range(13,28))+[31] else ring==0,(idx,ring)
    return {'head_x':float(xx.mean()),'head_y':float(yy.mean()),'head_area':int(len(xx)),'foot_bottom':int(fy.max()+350),'foot_x':float(fx.mean()),'ring_pixels':int(ring)}
l=[landmarks(im,i) for i,im in enumerate(images)]
def adjacent(a,b):
    assert abs(a['head_x']-b['head_x'])<=13 and abs(a['head_y']-b['head_y'])<=5 and abs(a['head_area']-b['head_area'])<=1600
def expect_failure(fn):
    try: fn()
    except AssertionError: return True
    raise AssertionError('negative fixture accepted')
fixture=images[17].copy(); small=fixture.crop((0,0,288,180)).resize((288,198))
fixture.paste((0,0,0,0),(0,0,288,180));fixture.paste(small,(0,0))
# A one-step head jump (same geometry, translated) and a detached foot root.
headjump=dict(l[17],head_x=l[17]['head_x']+18)
foot=Image.new('RGBA',(288,368));foot.paste(images[8],(0,-8))
ring=images[15].copy();rp=np.asarray(ring).copy();r,g,b=rp[:,:,:3].transpose(2,0,1).astype(int); px=(r<190)&(g>180)&(b>190)&(g-r>30);px[:225]=False;px[267:]=False;px[:,:65]=False;px[:,120:]=False;rp[px,:3]=(153,120,64)
neg={'head_jump':expect_failure(lambda:adjacent(l[17],headjump)),
     'foot_shift':expect_failure(lambda:landmarks(foot,8)),
     'missing_support':expect_failure(lambda:landmarks(Image.fromarray(rp),15))}
a=np.asarray(images[8]);b=np.asarray(images[12]);ys,xs=np.nonzero(np.any(a!=b,axis=2));assert len(xs)>0 and xs.min()>=90 and xs.max()<206 and ys.min()>=150 and ys.max()<193
# Real body and gaze differences: old pixel-frozen implementation must not pass this intent check.
def moving(a,b,rect):return int(np.count_nonzero(np.any((np.asarray(a.crop(rect))!=np.asarray(b.crop(rect))),axis=2)))
assert moving(images[1],images[2],(0,201,288,330))>300
assert moving(images[7],images[8],(0,0,288,190))>1000
t=json.loads((D/'product-timing.json').read_text()); report={}; font=ImageFont.truetype('/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf',11)
for key,obj in t.items():
    frames=[];ms=[];prior=0;maxdelta=0
    for step in obj['sequence']:
        idx=step['cell'];adjacent(l[prior],l[idx]);maxdelta=max(maxdelta,abs(l[prior]['head_x']-l[idx]['head_x']));prior=idx
        panel=Image.new('RGB',(352,280),'#20242a')
        panel.paste(render(images[idx],260,'#eeeeee'),(0,0));panel.paste(render(images[idx],260,'#20242a'),(176,0))
        ImageDraw.Draw(panel).text((4,262),f"{step['start_ms']}ms {names[idx]} {step['duration_ms']}ms",font=font,fill='#eee')
        frames.append(panel);ms.append(step['duration_ms'])
    dest=OUT/(key+'.apng.png')
    frames[0].save(dest,format='PNG',save_all=True,append_images=frames[1:],duration=ms,loop=0,disposal=0,blend=0)
    assert sum(ms)==obj['duration_ms']
    with Image.open(dest) as q:
        assert q.n_frames==len(frames)
        for i,f in enumerate(frames):q.seek(i);assert q.info['duration']==ms[i] and np.array_equal(np.array(q.convert('RGB')),np.array(f))
    for page in range(math.ceil(len(frames)/12)):
        batch=frames[page*12:(page+1)*12];can=Image.new('RGB',(352*4,280*math.ceil(len(batch)/4)),'#20242a')
        for i,f in enumerate(batch):can.paste(f,(i%4*352,i//4*280))
        can.save(OUT/f'{key}-{page+1:02}.jpg',quality=84)
    report[key]={'frames':len(frames),'duration_ms':sum(ms),'decode_exact':True,'max_adjacent_head_x':maxdelta}
(OUT/'candidate-review.json').write_text(json.dumps({'landmarks':dict(zip(names,l)),'negative_fixtures':neg,'product_paths':report},indent=2)+'\n')
print(report,neg)
