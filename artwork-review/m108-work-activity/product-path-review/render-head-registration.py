#!/usr/bin/env python3
"""Review every unique cell and the complete 53-cell authored preview."""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont
from display_geometry import render
import json,io,subprocess, numpy as np
here=Path(__file__).resolve().parent;p=here.parent;repo=here.parents[2]
F=json.loads((p/'frames.json').read_text());Q=json.loads((p/'qa.json').read_text())
old=Q['head_registration']['base_commit']
def get(path,rev=None):
    data=path.read_bytes() if rev is None else subprocess.check_output(['git','-C',str(repo),'show',f'{rev}:{path.relative_to(repo)}'])
    return Image.open(io.BytesIO(data)).convert('RGBA')
def load(rev=None):
    frames={'idle':get(repo/'src/HagoromoChan.Desktop/Assets/MascotReactions.png',rev).crop((0,0,288,368))}
    for k,v in F['atlas'].items():
        x,y,w,h=v['rect'];frames[k]=get(p/v['file'],rev).crop((x,y,x+w,y+h))
    return frames
before,after=load(old),load()
font=ImageFont.truetype('DejaVuSans.ttf',12)
for bg,label in [('#eeeeee','light'),('#20242a','dark')]:
    fg='#20242a' if label=='light' else '#eee'
    grid=Image.new('RGB',(7*176,4*282),bg);d=ImageDraw.Draw(grid)
    for i,(name,cell) in enumerate(after.items()):
        x,y=i%7*176,i//7*282;grid.paste(render(cell,260,bg),(x,y));d.text((x+3,y+262),f'{i:02d} {name}',font=font,fill=fg)
    grid.save(p/'preview'/f'contact-260-{label}.jpg',quality=91,optimize=True)
    # Exact WPF-sized comparison in chronological order, plus native crops for
    # all four changed poses to check linework and hand/head overlaps.
    items=('release_start','think_entry','think_apex','think_return','release_start','open_scroll','blink','read_down')
    comparison=Image.new('RGB',(4*176,4*282),bg);draw=ImageDraw.Draw(comparison)
    for i,name in enumerate(items):
        for j,(tag,frames) in enumerate((('old',before),('new',after))):
            x,y=i%4*176,(i//4*2+j)*282;comparison.paste(render(frames[name],260,bg),(x,y))
            draw.text((x+3,y+262),f'{tag} {name}',font=font,fill=fg)
    comparison.save(here/f'head-registration-260-{label}.jpg',quality=94,optimize=True)
    native=Image.new('RGB',(4*288,2*230),bg);d=ImageDraw.Draw(native)
    for i,k in enumerate(('think_entry','think_apex','think_return','blink')):
        for j,(tag,frames) in enumerate((('old',before),('new',after))):
            cell=frames[k].crop((0,0,288,213));x,y=i*288,j*230
            native.paste(cell,(x,y),cell);d.text((x+3,y+214),f'{tag} {k}',font=font,fill=fg)
    native.save(here/f'head-registration-native-{label}.jpg',quality=94,optimize=True)
items=[]
for k,t in [p for g in F['sequence_ms'].values() for p in g]:
    if items and items[-1][0]==k: items[-1]=(k,items[-1][1]+t)
    else: items.append((k,t))
imgs=[];times=[]
for k,t in items:
    im=Image.new('RGB',(352,260),'#20242a')
    im.paste(render(after[k],260,'#eeeeee'),(0,0))
    im.paste(render(after[k],260,'#20242a'),(176,0))
    imgs.append(im);times.append(t)
target=p/'preview'/'M108-motion-preview.png'
imgs[0].save(target,save_all=True,append_images=imgs[1:],duration=times,loop=0,disposal=0,blend=0,optimize=True)
decoded=Image.open(target)
assert decoded.n_frames==len(imgs)==53 and sum(times)==14300
for i,(im,t) in enumerate(zip(imgs,times)):
    decoded.seek(i);assert decoded.info['duration']==t and np.array_equal(np.array(decoded.convert('RGB')),np.array(im))
print('PASS 53 authored preview frames /14300ms; exact decoded pixel/duration; light/dark fixed 176×260 geometry')
