"""Independently verify production atlas, model geometry and reflected timing.
Run assemble.py first; checks the actual installed assets, not just review art.
"""
from pathlib import Path
from io import BytesIO
import json, math, hashlib, subprocess
import numpy as np
from PIL import Image,ImageDraw
D=Path(__file__).resolve().parent;ROOT=D.parents[1];OUT=D/'candidate';A=ROOT/'src/HagoromoChan.Desktop/Assets'
OLD='9578cb507790a86b5441283f4b66d29e095f67da'
neutral=Image.open(A/'MascotReactions.png').convert('RGBA').crop((0,0,288,368))
manifest=json.loads((OUT/'manifest.json').read_text())
for path,h in manifest['source_sha256'].items():assert hashlib.sha256((ROOT/path).read_bytes()).hexdigest()==h
def geom(im):
    a=np.asarray(im.convert('RGBA'));m=a[:180,:,3]>=128;y,x=np.where(m)
    f=a[103:172,40:251];r,g,b=f[:,:,:3].transpose(2,0,1).astype(float)
    ey,ex=np.nonzero((f[:,:,3]>210)&(g>1.04*r)&(g>1.2*b)&(g>58)&(r>40));ex+=40;ey+=103
    l=ex<146
    assert l.sum()>=40 and (~l).sum()>=40
    dx=ex[~l].mean()-ex[l].mean();dy=ey[~l].mean()-ey[l].mean()
    return {'width':int(x.max()-x.min()+1),'area':len(x),'eye_separation':float(math.hypot(dx,dy)),
        'iris_center_x':float(ex.mean()),'iris_center_y':float(ey.mean()),'head_center_x':float(x.mean())}
base=geom(neutral)
def model(g):
    return (abs(g['width']/base['width']-1)<=.035 and abs(g['area']/base['area']-1)<=.035 and
        abs(g['eye_separation']/base['eye_separation']-1)<=.06)
def render(im):
    # Match original 530:780 WPF viewport, width floor(530*260/780)
    # and 288x368 width-limited drawing with bottom aligned foot anchor.
    return im.resize((176,225),Image.Resampling.LANCZOS)
def raster_geom(im):
    a=Image.new('RGBA',(176,260));a.paste(render(im),(0,35))
    y,x=np.where(np.asarray(a)[:145,:,3]>=128)
    return int(x.max()-x.min()+1),len(x)
base_raster=raster_geom(neutral)
report={'original':base,'original_260_raster':base_raster,'old_negative_controls':{},'candidate':{}}
frames={};all_old=[]
for side in ('left','right'):
    rel=f'src/HagoromoChan.Desktop/Assets/LocalActions/peek-{side}.png';atlas=Image.open(ROOT/rel).convert('RGBA')
    assert (ROOT/rel).read_bytes()==(OUT/f'peek-{side}.png').read_bytes()
    assert hashlib.sha256((ROOT/rel).read_bytes()).hexdigest()==manifest['atlas_sha256'][side]
    assert atlas.size==(864,368)
    old=Image.open(BytesIO(subprocess.check_output(['git','show',OLD+':'+rel],cwd=ROOT))).convert('RGBA')
    assert hashlib.sha256(old.tobytes()).hexdigest()==manifest['old_atlas_rgba_sha256'][side]
    frames[side]=[neutral];report['candidate'][side]=[];report['old_negative_controls'][side]=[]
    for i in range(3):
        box=(i*288,0,(i+1)*288,368);f=atlas.crop(box);prior=old.crop(box)
        g=geom(f);p=geom(prior);rg=raster_geom(f)
        assert model(g),(side,i,g)
        assert not model(p),(side,i,'old accepted incorrectly',p)
        assert abs(rg[0]/base_raster[0]-1)<=.05 and abs(rg[1]/base_raster[1]-1)<=.05,(side,i,rg)
        assert hashlib.sha256(f.tobytes()).hexdigest()==manifest['sides'][side][i]['rgba_sha256']
        if i==1:
            assert np.count_nonzero(np.any(np.asarray(f)[210:326]!=np.asarray(neutral)[210:326],axis=2))>2000
        assert f.crop((0,326 if i==1 else 222,288,368)).tobytes()==neutral.crop((0,326 if i==1 else 222,288,368)).tobytes()
        sign=-1 if side=='left' else +1
        shift=g['iris_center_x']-base['iris_center_x']
        assert 1<sign*shift<12 if i<2 else abs(shift)<3
        assert abs(g['head_center_x']-base['head_center_x'])<(8 if i==1 else 3)
        # Hair/accessory continuity follows the actual canonical head, with
        # source-model rigidity verified independently using silhouette/eyes.
        h=Image.open(OUT/f'{side}-{i}-head.png').convert('RGBA')
        assert hashlib.sha256(h.tobytes()).hexdigest()==manifest['sides'][side][i]['head_rgba_sha256']
        frames[side].append(f);report['candidate'][side].append(g|{'rendered_width_area':rg})
        report['old_negative_controls'][side].append(p|{'rejected':True})
    frames[side].append(neutral)
# Independent synthetic negative control that scales only the existing head,
# placing its inferior pivot back at y188. Not used as product artwork.
head=Image.open(OUT/'canonical-head.png').convert('RGBA')
scaled=head.resize((round(288*.9),round(368*.9)),Image.Resampling.LANCZOS)
fixture=Image.new('RGBA',(288,368));fixture.paste(scaled,(round(145-145*.9),round(188-188*.9)))
body=Image.open(OUT/'normal-body.png').convert('RGBA')
assert not model(geom(Image.alpha_composite(body,fixture)))
report['synthetic_shrunken_head_rejected']=True
T=json.loads((D/'product-timing.json').read_text())
expected=[(0,115,False),(1,400,False),(2,120,False),(-1,500,True)]
for side in ['left','right']:
    t=T['peek-'+side]
    assert t['artwork']=='peek-'+side and t['preview_ms']==635 and t['event_ms']==1135
    assert [(x['cell'],x['duration_ms'],x['can_yield']) for x in t['sequence']]==expected
report['product_timing']=T
for bg in ('#eef0f3','#20242a'):
    tag='light' if bg=='#eef0f3' else 'dark'
    panels=[];durs=[500]+[d for c,d,y in expected]
    for i in range(5):
        p=Image.new('RGB',(352,260),bg)
        for j,side in enumerate(('left','right')):
            im=render(frames[side][i]);p.paste(im,(j*176,35),im)
        panels.append(p)
    assert panels[0].tobytes()==panels[-1].tobytes()
    dest=OUT/f'playback-260-{tag}.png'
    panels[0].save(dest,save_all=True,append_images=panels[1:],duration=durs,loop=0,disposal=0,blend=0)
    with Image.open(dest) as q:
        assert q.n_frames==5
        for i,d in enumerate(durs):q.seek(i);assert q.info['duration']==d and q.convert('RGB').tobytes()==panels[i].tobytes()
    board=Image.new('RGB',(176*5,280*2),bg);draw=ImageDraw.Draw(board)
    for i,p in enumerate(panels):
        for j in range(2):
            board.paste(p.crop((j*176,0,(j+1)*176,260)),(i*176,j*280))
            draw.text((i*176+4,j*280+263),['front reference 500','gaze 115','tilt 400','return 120','front rest 500'][i]+'ms',fill='#222' if tag=='light' else '#eee')
    board.save(OUT/f'compare-260-{tag}.jpg',quality=91,optimize=True)
report['playback']={'native_wpf_executed':False,'method':'Pillow approximate actual 176x260 geometry plus reflected real exposures','decoded_exact':True,'reference_before_ms':500}
(OUT/'qa.json').write_text(json.dumps(report,indent=2)+'\n')
print('PASS native + standard render, 6 old A failures, shrink fixture rejected, both real previews/events, exact decoded APNG')
