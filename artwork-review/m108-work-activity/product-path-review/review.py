#!/usr/bin/env python3
"""Repeat fixed M108 artwork path QA from a directory containing the five atlases,
frames.json, qa.json, layers.png, and the fixed neutral atlas from the repository.
Optional --apng stores preview files; default decodes all of them in memory.
"""
from pathlib import Path
import argparse, hashlib, io, json, numpy as np
from PIL import Image, ImageDraw, ImageFont
from display_geometry import render
pa=argparse.ArgumentParser();pa.add_argument('--source',type=Path,default=Path(__file__).resolve().parent.parent);pa.add_argument('--out',type=Path,default=Path(__file__).parent);pa.add_argument('--neutral',type=Path,default=Path(__file__).resolve().parents[3]/'src/HagoromoChan.Desktop/Assets/MascotReactions.png');pa.add_argument('--apng',action='store_true');args=pa.parse_args()
src,out=args.source,args.out;out.mkdir(exist_ok=True,parents=True)
fixed={
 'frames.json':'7e83cac759bfd3935258f38a39ced4243fb3e914',
 'qa.json':'f2b6cc3b8aa808f19702e38fc4cd3b1ca0d23bcc',
 'layers.png':'cb3eee3dece2292080861f7b96110f775fe2e248',
 'magic.png':'a55f7dde889025b74054a61fe72f6f0cc2f1d170',
 'onehand.png':'b91cd8e54effa31e77a98f758e59f12251abff8d',
 'reading.png':'62e6ad26124aa0cb5826df60adeab453f7a0d01f',
 'takeout.png':'a4694d731a5b2206ee25322da74b09138f287ca3',
 'writing.png':'1c1356daa731de250182d771991f232d7fa3dc6f'}
for k,v in fixed.items():
 b=(src/k).read_bytes();assert hashlib.sha1(b'blob '+str(len(b)).encode()+b'\0'+b).hexdigest()==v,k
F=json.loads((src/'frames.json').read_text());Q=json.loads((src/'qa.json').read_text())
A={f:Image.open(src/f).convert('RGBA') for f in {a['file'] for a in F['atlas'].values()}|{'layers.png'}}
neutral=args.neutral.read_bytes()
assert hashlib.sha1(b'blob '+str(len(neutral)).encode()+b'\0'+neutral).hexdigest()=='7d19bc5be95ea1f796d057370ae47c362b62ead9'
idle=np.array(Image.open(io.BytesIO(neutral)).convert('RGBA').crop((0,0,288,368)))
idle[idle[:,:,3]==0,:3]=0
frames={'idle':Image.fromarray(idle)}
assert frames['idle'].size==(288,368)
for k,v in F['atlas'].items():
 x,y,w,h=v['rect'];frames[k]=A[v['file']].crop((x,y,x+w,y+h))
assert len(frames)==28
for k,g in F['groups'].items():assert A[k+'.png'].size==(288*len(g),368)
assert len(F['layers'])==34 and A['layers.png'].size==(1440,2576)
layer_cells=[]
for k,v in F['layers'].items():
 x,y,w,h=v['rect'];arr=np.array(A['layers.png'].crop((x,y,x+w,y+h)));assert arr[:,:,3].any() and arr.shape==(368,288,4);layer_cells.append((x,y))
assert len(set(layer_cells))==34
def metric(im,base,bbox):
 x0,y0,x1,y1=bbox;a=np.array(im)[y0:y1,x0:x1];b=np.array(base)[y0:y1,x0:x1]
 return int((a!=b).any(-1).sum())
base=frames['idle'];rows=[]
for k,im in frames.items():
 a=np.array(im);b=a[:,:,3];change={name:metric(im,base,r) for name,r in Q['fixed_rectangles'].items()}
 assert sum(change.values())==0
 assert metric(im,base,(0,0,288,123))==0
 assert metric(im,base,(0,0,90,180))==0 and metric(im,base,(200,0,288,180))==0
 assert np.nonzero(b>=128)[0].max()==359 and np.nonzero(b)[0].max()==362
 assert np.count_nonzero(b[0,:])+np.count_nonzero(b[-1,:])+np.count_nonzero(b[:,0])+np.count_nonzero(b[:,-1])==0
 assert np.count_nonzero(a[b==0,:3])==0
 old=next(x for x in Q['checks'] if x['frame']==k);assert change==old['anchor_differences']
 row={'frame':k,'sha256_rgba':hashlib.sha256(a.tobytes()).hexdigest(),'anchor_differences':change,'opaque_bottom_y':359,'nonzero_alpha_bottom_y':362,'nontransparent_border':0,'zero_alpha_nonzero_RGB':0}
 if k in set(x['frame'] for x in Q['common_prop_and_left_arm']):
  row['fixed_left_grip_and_sleeve_diff']=metric(im,frames['open_scroll'],(181,217,220,282));assert row['fixed_left_grip_and_sleeve_diff']==0
 rows.append(row)
 # Verify every released cell against independently visible, opaque central paper.
 # Check that the persistent cyan support is visible in an expected spatial region.
 if k in set(F['groups']['onehand'] + F['groups']['writing'] + F['groups']['magic']):
  assert metric(im,frames['open_scroll'],(120,213,178,237))==0,(k,'outward paper must hide action')
  support=a[231:254,82:119];cyan=(support[:,:,0]<185)&(support[:,:,1]>185)&(support[:,:,2]>200)&(support[:,:,1].astype(int)-support[:,:,0].astype(int)>40)
  assert int(cyan.sum())>=24,(k,'free roller support')
  row['paper_occlusion_exact']=True;row['support_visible_pixels']=int(cyan.sum())
  if k!='brush_reach':
   layername=k+'-raised-hand';v=F['layers'][layername];x,y,w,h=v['rect'];hand=np.array(A['layers.png'].crop((x,y,x+w,y+h)))
   assert (hand[:205,:,3]>127).sum()>=20,(k,'visible raised hand asset')
 # Every bimanual reading frame has no cyan support.
 elif k in set(F['groups']['reading']+['open_scroll']):
  support=a[231:254,82:119]
  assert not ((support[:,:,0]<185)&(support[:,:,1]>185)&(support[:,:,2]>200)&(support[:,:,1].astype(int)-support[:,:,0].astype(int)>40)).any()
# Independent negative controls for paper and magic support.
mut=np.array(frames['point']);mut[223,132,0]^=1;assert metric(Image.fromarray(mut),frames['open_scroll'],(120,213,178,237))==1
mut=np.array(frames['point']);mut[231:254,82:119]=np.array(frames['open_scroll'])[231:254,82:119];assert not ((mut[231:254,82:119,0]<185)&(mut[231:254,82:119,1]>185)&(mut[231:254,82:119,2]>200)&(mut[231:254,82:119,1].astype(int)-mut[231:254,82:119,0].astype(int)>40)).any()
mut=np.array(base);mut[300,145,0]^=1;assert metric(Image.fromarray(mut),base,Q['fixed_rectangles']['lower_crane_front'])==1
mut=np.array(base);mut[0,0,3]=255;assert np.count_nonzero(mut[0,:,3])==1
take=[('idle',500),('reach_start',105),('reach_sleeve',115),('extract',140),('lift_scroll',130),('closed_scroll',140),('half_open',140),('open_scroll',160),('read_down',850)]
read_start=[('read_down',550),('open_scroll',180),('release_start',120)]
read_back=[('release_start',120),('open_scroll',180),('read_down',550)]
brush_start=[('brush_reach',120),('brush_lift',130),('brush_ready',180),('brush_touch',140),('brush_stroke',180),('brush_ready',500)]
brush_stow=[('brush_lift',130),('brush_reach',120),('release_start',220)]
spell_start=[('spell_hand',160),('spell_form',200),('spell_hold',550)]
spell_stow=[('spell_disperse',200),('spell_hand',150),('release_start',220)]
scroll_stow=[('open_scroll',180),('half_open',140),('closed_scroll',140),('lift_scroll',130),('extract',140),('reach_sleeve',115),('reach_start',105),('idle',800)]
paths={}
paths['01_read_write_read']=read_start+brush_start+brush_stow+read_back[1:]
paths['02_magic_read']=[('spell_form',200),('spell_hold',550)]+spell_stow+read_back[1:]
paths['03_write_magic']=[('brush_touch',140),('brush_stroke',180),('brush_ready',450)]+brush_stow+spell_start+spell_stow
paths['04_magic_write']=spell_start+spell_stow+brush_start+brush_stow
paths['05_arrival_brush_contact']=[('brush_touch',140),('brush_stroke',180),('brush_ready',180)]+brush_stow+[('open_scroll',180),('gaze_up',220)]+scroll_stow
paths['06_arrival_spell_form']=[('spell_form',200),('spell_hold',120)]+spell_stow+[('open_scroll',180),('gaze_up',220)]+scroll_stow
paths['07_read_stow_and_start']=take+[('open_scroll',180),('gaze_up',220)]+scroll_stow
paths['08_write_stow']=[('brush_ready',180)]+brush_stow+scroll_stow
paths['09_magic_stow']=[('spell_hold',550)]+spell_stow+scroll_stow
paths['10_point_think_stow']=[('open_scroll',200),('release_start',120),('release_extend',120),('point',380),('release_start',220),('think_entry',120),('think_apex',260),('think_return',140),('release_start',300)]+scroll_stow
font=ImageFont.truetype('/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf',12)
def sprite(k,h,bg):
 if h==260:return render(frames[k],h,bg)
 w=round(288*h/368);canvas=Image.new('RGB',(w,h),bg);pic=frames[k].resize((w,h),Image.Resampling.LANCZOS);canvas.paste(pic,(0,0),pic);return canvas
# Missing two directions, exact native pixels on both light and dark.
directions=[('read_down',550),('open_scroll',180),('gaze_up',220)]
diffs=[]
for (src_key,_),(dst_key,_) in zip(directions,directions[1:]):
 a,b=np.array(frames[src_key]),np.array(frames[dst_key])
 m=(a!=b).any(-1);yx=np.argwhere(m);bds=[int(yx[:,1].min()),int(yx[:,0].min()),int(yx[:,1].max()),int(yx[:,0].max())]
 assert bds==[107,134,184,159]
 max_alpha=int(np.abs(a[:,:,3].astype(int)-b[:,:,3]).max());assert max_alpha==2
 diffs.append(dict(source=src_key,destination=dst_key,changed_pixels=int(m.sum()),inclusive_bbox_xyxy=bds,max_alpha_delta=max_alpha))
for bg,name in [('#eeeeee','light'),('#20242a','dark')]:
 fg='#eeeeee' if name=='dark' else '#20242a'
 im=Image.new('RGB',(864,421),bg);d=ImageDraw.Draw(im);d.text((5,3),'M108  native transition review',font=font,fill=fg)
 t=0
 for i,(k,ms) in enumerate(directions):
  im.paste(sprite(k,368,bg),(288*i,21));d.text((288*i+3,389),f'{k}  {ms}ms',font=font,fill=fg);d.text((288*i+3,404),f't={t}ms',font=font,fill=fg);t+=ms
 im.save(out/f'new-directions-native-{name}.jpg',quality=95)
 keys=['open_scroll','release_start','brush_reach','brush_lift','brush_ready','brush_touch','brush_stroke','spell_hand','spell_form','spell_hold','spell_disperse']
 im=Image.new('RGB',(4*330,3*320),bg);d=ImageDraw.Draw(im)
 for i,k in enumerate(keys):
  pic=frames[k].crop((65,180,220,316)).resize((310,272),Image.Resampling.LANCZOS);x=i%4*330;y=i//4*320;im.paste(pic,(x,y),pic);d.text((x+5,y+280),k,fill=fg,font=font)
 im.save(out/f'hand-tool-closeup-{name}.jpg',quality=95)
# Exact path previews: render both backgrounds, encode then independently decode.
apngstats={}
for key,items in paths.items():
 pics=[];times=[]
 for frame,ms in items:
  pic=Image.new('RGB',(352,280),'#20242a');pic.paste(sprite(frame,260,'#eeeeee'),(0,0));pic.paste(sprite(frame,260,'#20242a'),(176,0))
  ImageDraw.Draw(pic).text((5,262),f'{key[:2]}  {frame}  {ms} ms',font=font,fill='#eeeeee');pics.append(pic);times.append(ms)
 target=io.BytesIO();pics[0].save(target,format='PNG',save_all=True,append_images=pics[1:],duration=times,loop=0,disposal=0,blend=0);target.seek(0)
 reopened=Image.open(target);assert reopened.n_frames==len(items)
 for i,(pic,ms) in enumerate(zip(pics,times)):
  reopened.seek(i);assert reopened.info['duration']==ms and np.array_equal(np.array(reopened.convert('RGB')),np.array(pic))
 if args.apng:(out/(key+'.png')).write_bytes(target.getvalue())
 apngstats[key]={'frames':len(items),'duration_ms':sum(times),'decoded_frames_and_durations_exact':True}
results={'recomposition_base_commit':'ea885e2c6664aaf1b18937d588a3e67850d35317','recomposition_base_tree':'bab9fadd61f1077f5b206ab925af1c5b4634641b','neutral_atlas_blob':'7d19bc5be95ea1f796d057370ae47c362b62ead9','fixed_source_blobs':fixed,'frames':rows,'atlas_group_sizes':{k:list(A[k+'.png'].size)for k in F['groups']},'layers':34,'layer_nonempty_distinct_rectangles':34,'fixed_pixels_negative_control':True,'border_alpha_negative_control':True,'additional_directions':diffs,'paths':paths,'apng':apngstats,'total_preview_frames':sum(v['frames']for v in apngstats.values()),'note':'Independent actual-cell visual review paths, not measured runtime nor final safety-boundary implementation.'}
(out/'path-review.json').write_text(json.dumps(results,indent=2)+'\n')
print('PASS',len(frames),'cells; shared left grip',sum('fixed_left_grip_and_sleeve_diff'in x for x in rows),'cells; layers',len(F['layers']),'preview frames',results['total_preview_frames'])
for k,v in apngstats.items():print(k,v)
