"""Review actual production atlas and compiler-extracted preview/event phases.
The approved three native drawings are independently read from the fixed Git
commit and compared pixel-for-pixel. Run assemble.py before this review."""
from pathlib import Path
from io import BytesIO
import json, hashlib, subprocess
import numpy as np
from PIL import Image, ImageDraw

D=Path(__file__).resolve().parent; ROOT=D.parents[1]
A=ROOT/'src/HagoromoChan.Desktop/Assets'
BASE='5016b03c075eee1cc4fce5400d139d43e6582b1e'
W,H=288,368
neutral=Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,W,H))
def geom(im):
    a=np.asarray(im.convert('RGBA')); y,x=np.where(a[:180,:,3]>=128)
    f=a[103:172,40:251]; r,g,b=f[:,:,:3].transpose(2,0,1).astype(float)
    ey,ex=np.nonzero((f[:,:,3]>210)&(g>1.04*r)&(g>1.2*b)&(g>58)&(r>40));ex+=40;ey+=103
    l=ex<146
    assert l.sum()>=40 and (~l).sum()>=40
    dx=ex[~l].mean()-ex[l].mean();dy=ey[~l].mean()-ey[l].mean()
    return dict(width=int(x.max()-x.min()+1),area=len(x),eye_separation=float(np.hypot(dx,dy)),
        iris_center_x=float(ex.mean()),head_center_x=float(x.mean()))
def render(im):
    v=Image.new('RGBA',(176,260)); v.paste(im.resize((176,225),Image.Resampling.LANCZOS),(0,35))
    return v
def raster_geom(im):
    y,x=np.where(np.asarray(render(im))[:145,:,3]>=128)
    return int(x.max()-x.min()+1),len(x)
base=geom(neutral); raster=raster_geom(neutral)
def model(g):
    return abs(g['width']/base['width']-1)<=.035 and abs(g['area']/base['area']-1)<=.035 and abs(g['eye_separation']/base['eye_separation']-1)<=.06
def hash_pixels(im):return hashlib.sha256(im.tobytes()).hexdigest()
report={'fixed_base':BASE,'original':base,'original_260_raster':raster,'candidate':{}}
expected=[(0,130,False),(3,115,False),(1,480,False),(4,135,False),(2,120,False),(-1,500,True)]
T=json.loads((D/'product-timing.json').read_text())
frames={}
for side in ('left','right'):
    p=A/f'LocalActions/peek-{side}.png'
    assert p.read_bytes()==(D/f'peek-{side}.png').read_bytes()
    atlas=Image.open(p).convert('RGBA')
    old=Image.open(BytesIO(subprocess.check_output(['git','show',BASE+':'+str(p.relative_to(ROOT))],cwd=ROOT))).convert('RGBA')
    assert atlas.size==(W*5,H) and old.size==(W*3,H)
    # The approved frames survive with all RGBA pixels exact, not merely
    # approximately matching their former head proportions.
    assert atlas.crop((0,0,W*3,H)).tobytes()==old.tobytes()
    info={'atlas_sha256':hashlib.sha256(p.read_bytes()).hexdigest(),'accepted_three_unchanged':True,'cells':{}}
    all_cells=[atlas.crop((i*W,0,(i+1)*W,H)) for i in range(5)]
    assert len(set(hash_pixels(f) for f in all_cells))==5, 'duplicate/held frame is not an intermediate pose'
    sign=-1 if side=='left' else 1
    for i,f in enumerate(all_cells):
        g=geom(f);rg=raster_geom(f)
        assert model(g) and abs(rg[0]/raster[0]-1)<=.05 and abs(rg[1]/raster[1]-1)<=.05,(side,i,g,rg)
        foot=326 if i in (1,4) else 222
        assert f.crop((0,foot,W,H)).tobytes()==neutral.crop((0,foot,W,H)).tobytes(),(side,i,'anchor')
        shift=sign*(g['iris_center_x']-base['iris_center_x'])
        assert 1<shift<12 if i in (0,1,3) else abs(shift)<(4 if i==4 else 3),(side,i,shift)
        info['cells'][str(i)]=g|{'rendered_width_area':rg,'rgba_sha256':hash_pixels(f)}
    angle=[sign*(geom(all_cells[i])['head_center_x']-base['head_center_x']) for i in (0,3,1,4,2)]
    assert angle[0]<angle[1]<angle[2] and angle[2]>angle[3]>angle[4]>0,(side,angle)
    # Gaze leads the returning lean independently: compare the actual
    # release drawing's iris shift with both apex and final return.
    gaze=[abs(geom(all_cells[i])['iris_center_x']-base['iris_center_x']) for i in (1,4,2)]
    assert gaze[0]>gaze[1]>gaze[2],(side,gaze)
    info['head_center_progress']=angle;info['gaze_release_progress']=gaze
    t=T[f'peek-{side}']
    assert t['artwork']==f'peek-{side}' and t['preview_ms']==980 and t['event_ms']==1480
    assert [(x['cell'],x['duration_ms'],x['can_yield']) for x in t['sequence']]==expected
    frames[side]=[neutral]+[all_cells[c] if c>=0 else neutral for c,_,_ in expected]
    report['candidate'][side]=info
# Old three-cell sequence and a uniform time multiplier must fail the timing
# signature at the two new purposeful stages. Exact geometry remains separate.
report['negative_controls']={'old_three_cell_signature_rejected':[(0,115,False),(1,400,False),(2,120,False),(-1,500,True)]!=expected,
    'uniform_retimming_rejected':[(0,178,False),(1,617,False),(2,185,False),(-1,500,True)]!=expected}
report['product_timing']=T
durs=[500]+[d for _,d,_ in expected]
for tag,bg in [('dark','#20242a'),('light','#eef0f3')]:
    panels=[];board=Image.new('RGB',(176*7,280*2),bg);draw=ImageDraw.Draw(board)
    labels=('front 500','gaze 130','follow 115','hold 480','release 135','return 120','front 500')
    for i,label in enumerate(labels):
        p=Image.new('RGB',(352,260),bg)
        for j,side in enumerate(('left','right')):
            im=render(frames[side][i]);p.paste(im,(j*176,0),im)
            board.paste(im,(i*176,j*280),im)
            draw.text((i*176+4,j*280+264),label,fill='#fff' if tag=='dark' else '#222')
        panels.append(p)
    assert panels[0].tobytes()==panels[-1].tobytes()
    dest=D/f'playback-{tag}.png'
    panels[0].save(dest,save_all=True,append_images=panels[1:],duration=durs,loop=0,disposal=0,blend=0)
    with Image.open(dest) as q:
        assert q.n_frames==7
        for i,d in enumerate(durs):
            q.seek(i);assert q.info['duration']==d and q.convert('RGB').tobytes()==panels[i].tobytes()
    board.save(D/f'compare-{tag}.jpg',quality=93)
report['review']={'native_wpf_executed':False,'method':'Pillow standard 176x260 geometry plus compiled preview durations','decoded_exact':True}
(D/'qa.json').write_text(json.dumps(report,indent=2)+'\n')
print('PASS exact accepted cells, additional distinct poses and geometry, both compiled timelines, exact decoded APNG')
