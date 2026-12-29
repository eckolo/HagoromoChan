#!/usr/bin/env python3
"""Render/roundtrip the timing exported from the compiled product preview registry."""
from pathlib import Path
import argparse, io, json
from PIL import Image, ImageDraw, ImageFont
import numpy as np
here=Path(__file__).resolve().parent
p=argparse.ArgumentParser()
p.add_argument("--out",type=Path,default=here)
p.add_argument("--apng",action="store_true")
a=p.parse_args();a.out.mkdir(parents=True,exist_ok=True)
root=here.parents[2]
asset=root/"src/HagoromoChan.Desktop/Assets"
f=Image.open(asset/"MascotReactions.png").convert("RGBA").crop((0,0,288,368))
cells=[f]
for name,n in (("takeout",7),("reading",5),("onehand",6),("writing",5),("magic",4)):
    atlas=Image.open(asset/"WorkActivity"/(name+".png")).convert("RGBA")
    assert atlas.size==(288*n,368)
    cells.extend(atlas.crop((288*i,0,288*(i+1),368)) for i in range(n))
assert len(cells)==28
try: font=ImageFont.truetype("DejaVuSans.ttf",12)
except OSError: font=ImageFont.load_default()
data=json.loads((here/"product-timing.json").read_text())
report={}
for key,route in data.items():
    seq=route["sequence"]; assert sum(s["duration_ms"] for s in seq)==route["duration_ms"]
    imgs=[];times=[]
    for i,step in enumerate(seq):
        # 260 physical pixels approximation; WPF geometry is a separate check.
        assert 0<=step["cell"]<28
        assert step["start_ms"]==sum(times)
        im=Image.new("RGB",(408,283),"#20242a")
        sprite=cells[step["cell"]].resize((204,260),Image.Resampling.LANCZOS)
        for x,bg in ((0,"#eeeeee"),(204,"#20242a")):
            pane=Image.new("RGB",(204,260),bg);pane.paste(sprite,(0,0),sprite)
            im.paste(pane,(x,0))
        label=f"{i+1:02d} cell {step['cell']:02d} {step['start_ms']}ms / {step['duration_ms']}ms"
        ImageDraw.Draw(im).text((4,263),label,font=font,fill="white")
        imgs.append(im);times.append(step["duration_ms"])
    bio=io.BytesIO();imgs[0].save(bio,format="PNG",save_all=True,append_images=imgs[1:],duration=times,loop=0,disposal=0,blend=0)
    payload=bio.getvalue()
    decoded=Image.open(io.BytesIO(payload))
    assert decoded.n_frames==len(imgs)
    for i,(im,ms) in enumerate(zip(imgs,times)):
        decoded.seek(i)
        assert decoded.info["duration"]==ms and np.array_equal(np.array(decoded.convert("RGB")),np.array(im))
    if a.apng:(a.out/(key+".png")).write_bytes(payload)
    # Preserve an actual-size contact sheet, one dark-background pane per
    # recorded frame (the light/dark APNG is reproducible above).
    columns=8
    for start in range(0,len(imgs),24):
        page=imgs[start:start+24];rows=(len(page)+columns-1)//columns
        grid=Image.new("RGB",(204*columns,283*rows),"#20242a")
        for j,im in enumerate(page):
            i=start+j
            tile=im.crop((204,0,408,260));x=j%columns*204;y=j//columns*283;grid.paste(tile,(x,y))
            step=seq[i]
            ImageDraw.Draw(grid).text((x+3,y+263),f"{i+1:02d}: {step['cell']:02d} {step['duration_ms']}ms",font=font,fill="white")
        grid.save(a.out/(key+f"-product-contact-{start//24+1:02d}.jpg"),quality=84,optimize=True)
    report[key]={"frames":len(seq),"duration_ms":sum(times),"decoded_pixel_and_duration_exact":True}
print(json.dumps(report,ensure_ascii=False))
(a.out/"product-timing-review.json").write_text(json.dumps(report,indent=2)+"\n")
