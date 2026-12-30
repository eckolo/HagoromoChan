#!/usr/bin/env python3
"""Rebuild the coordinated work-action candidate from authored body/head cels.
Sources were drawn as key poses and breakdowns. Registration uses one uniform
scale per source sheet and a planted foot/neck geometry, never per-cel fit.
Actor posture uses small rigid joint rotation, not stretch or morph. The
complete original idle remains the boundary; generated drafts not in the
selected source sheets are not used. This script produces review and six atlases
in production-candidate without writing the product directory.
"""
from pathlib import Path
import json, math, sys
import numpy as np
from PIL import Image, ImageDraw, ImageFont
from scipy.ndimage import binary_dilation
D=Path(__file__).resolve().parent;P=D.parent;ROOT=D.parents[2]
A=ROOT/'src/HagoromoChan.Desktop/Assets';W,H=288,368
sys.path.insert(0,str(P/'product-path-review'))
from display_geometry import render
from gaze_targets import CUES, aim_head
from scipy.ndimage import label
old=Image.open(A/'MascotReactions.png').convert('RGBA')
normal=old.crop((0,0,W,H))
head_ref=Image.open(A/'MascotThinkingHead.png').convert('RGBA')
under_body=Image.open(A/'MascotThinkingBody.png').convert('RGBA')
headmask=np.array(head_ref)[:,:,3]>0
def normalized(im):
    a=np.array(im);a[a[:,:,3]==0,:3]=0;return Image.fromarray(a)
neutral=np.array(normal)
# use the actual, already-authored separated head silhouette, with baseline
# normal face pixels where inside the independent layer; no face retouch.
a=neutral.copy();a[~headmask]=0
heads={'front':normalized(Image.fromarray(a))}
# Other existing full-body head poses: segment the actual colored hair, jaw and
# neck from body with manually verified boundary guides and warm silhouette.
# At y<=176 everything visible belongs to head. Below, exclude cloth by warm
# color mask and choose a 2px margin to keep dark linework around hair.
def extract_head(im,neck_min,neck_max,neck_end):
    a=np.array(im);r,g,b=a[:,:,:3].transpose(2,0,1).astype(int)
    yy,xx=np.indices((H,W))
    warm=((r>b+10)&(r>=g-4)&(a[:,:,3]>0))
    # Fill contiguous dark warm edges and jaw line; collar gold is excluded
    # with the explicit central neckline contour.
    m=binary_dilation(warm,iterations=1)&(a[:,:,3]>0)
    lim=(yy<=176)|((yy<214)&m)
    # neck inside the model's neckline pocket only; collar is not part of head.
    lim&=~((yy>=neck_end)&(xx>=neck_min)&(xx<=neck_max))
    lim|=(yy<176)&(a[:,:,3]>0)
    a[~lim]=0
    return normalized(Image.fromarray(a))
for key,idx,args in [('up',1,(112,179,191)),('pitch_down',2,(114,178,197)),('left',3,(110,174,194)),('right',4,(114,184,194)),('closed',5,(116,174,194))]:
    img=old.crop((idx%3*W,idx//3*H,(idx%3+1)*W,(idx//3+1)*H))
    heads[key]=extract_head(img,*args)
# A second candidate is built from the new head-only direction sheet. One
# scale is fixed for this source sheet; y=11 crown reference, neck registration
# follows the common body anchor rather than re-fitting each head to the frame.
from scipy.ndimage import find_objects
raw=np.array(Image.open(D/'draft-head-only.png').convert('RGBA'))
labs,_=label(raw[:,:,3]>40);counts=np.bincount(labs.ravel());counts[0]=0
rects=[];obs=find_objects(labs)
for i in np.argsort(counts)[-6:]:
    y,x=obs[i-1];rects.append((x.start,y.start,x.stop,y.stop))
rects.sort(key=lambda r:(r[1]+r[3])/2)
rects=[r for j in range(2) for r in sorted(rects[j*3:j*3+3],key=lambda r:r[0]+r[2])]
for n,(l,t,r,b) in zip(('pitch_start','pitch_mid','pitch_down','pitch_left','pitch_right','pitch_return'),rects):
    # Art is independently drawn, not a mathematically distorted face.
    margin=7;ll,tt,rr,bb=max(0,l-margin),max(0,t-margin),min(raw.shape[1],r+margin),min(raw.shape[0],b+margin)
    a=raw[tt:bb,ll:rr].copy();mask=a[:,:,3]>16;lab,_=label(mask);c=np.bincount(lab.ravel());c[0]=0
    a[~binary_dilation(lab==c.argmax(),iterations=3)]=0;a[a[:,:,3]==0,:3]=0
    image=Image.fromarray(a).resize((round(a.shape[1]*.480),round(a.shape[0]*.480)),Image.Resampling.LANCZOS)
    layer=Image.new('RGBA',(W,H))
    # pivot centered in source main component. Keep relative y from row top,
    # allowing intentional pitch geometry rather than force-fit the outline.
    dx=round(144-((l+r)/2-ll)*.480);dy=round(7+(t%512-23)*.480-(t-tt)*.480)
    layer.paste(image,(dx,dy));heads[n]=normalized(layer)
# Local blink drawing: same downward pose, only the actual eyelid artwork
# from the generated localized edit is registered into the two eye regions.
from PIL import ImageFilter
blink_src=Image.open(D/'draft-pitch-blink.png').convert('RGBA')
scaled=blink_src.resize((round(blink_src.width*.247),round(blink_src.height*.247)),Image.Resampling.LANCZOS)
closed=Image.new('RGBA',(W,H));closed.paste(scaled,(6,-3))
m=Image.new('L',(W,H));d=ImageDraw.Draw(m)
# Both eyes remain on the forward part of the downward face. The soft edge is
# confined to the eye skin, not hair/jaw or silhouette.
d.rounded_rectangle((101,159,145,183),radius=5,fill=255)
d.rounded_rectangle((156,158,197,183),radius=5,fill=255)
m=m.filter(ImageFilter.GaussianBlur(1))
heads['pitch_blink']=normalized(Image.composite(closed,heads['pitch_down'],m))
# body cels keep arm+scroll+occlusion painting from the previously reviewed old
# atlas. Replace the region hidden by the head with its existing layered torso.
F=json.loads((P/'frames.json').read_text())
groups={k:Image.open(P/(k+'.png')).convert('RGBA') for k in F['groups']}
def get_old(name):
    if name=='idle':return normal
    info=F['atlas'][name];x,y,w,h=info['rect']
    return groups[info['file'][:-4]].crop((x,y,x+w,y+h))
def body_layer(im):
    a=np.array(im);y,x=np.indices((H,W))
    # Old head geometry is shared across all cells, so remove the old hair and
    # use the canonical already-authored torso underneath in covered pixels.
    mask=(y<177)|headmask
    a[mask]=0
    u=np.array(under_body);u[~mask]=0
    # use old rendered body in all visible pixels, rebuilt torso in its head
    # overlap only; excludes under_body's unrelated hand/sleeve.
    return normalized(Image.alpha_composite(Image.fromarray(u),Image.fromarray(a)))
# Storyboard: signed body lean is rotation around planted feet. Head follows
# torso, independently rotates around its neck; lag is encoded in adjacent cels.
# Full degree values are conservative at a 260px desktop size.
PLAN={
 'reach_start':('front',-0.8,-0.7,0,0),
 'reach_sleeve':('pitch_right',-2.0,-1.2,0,0),
 'extract':('pitch_right',-1.8,0.5,0,0),
 'lift_scroll':('pitch_mid',-1.1,0.5,0,0),
 'closed_scroll':('pitch_mid',-0.2,0.0,0,0),
 'half_open':('pitch_mid',0.3,0.0,0,0),
 'open_scroll':('pitch_mid',0.0,0.0,0,0),
 'read_down':('pitch_down',0.4,0.0,0,0),
 'gaze_left':('pitch_left',0.8,1.3,-1,0),
 'gaze_right':('pitch_down',-0.2,-3.0,2,0),
 'gaze_up':('pitch_return',0.0,0,0,0),
 'blink':('pitch_blink',0.4,0,0,0),
 'release_start':('pitch_down',0.0,0.3,0,0),
 'release_extend':('pitch_down',0.8,1.0,-1,0),
 'point':('pitch_down',1.3,1.8,-1,0),
 'think_entry':('pitch_mid',0.6,2.0,-1,0),
 'think_apex':('pitch_return',0.2,4.0,-1,0),
 'think_return':('pitch_mid',0.1,1.0,0,0),
 'brush_reach':('pitch_down',1.8,1.5,-1,0),
 'brush_lift':('pitch_left',1.2,0.8,4,-3),
 'brush_ready':('pitch_mid',0.6,0.5,3,-3),
 'brush_touch':('pitch_down',0.9,1.2,3,-2),
 'brush_stroke':('pitch_down',0.7,-0.4,3,-2),
 'spell_hand':('pitch_left',1.0,2.0,-1,0),
 'spell_form':('pitch_left',1.4,1.2,1,0),
 'spell_hold':('pitch_left',1.1,0.8,1,0),
 'spell_disperse':('pitch_left',0.5,0.8,0,1),
 'spell_raise_bridge':('pitch_mid',0.7,1.2,0,0),
 'center_scroll':('pitch_mid',-0.6,0.25,0,0),
 'glance_left_bridge':('pitch_down',0.6,0.7,0,0),
 'glance_right_bridge':('pitch_down',0.0,-0.7,0,0)
}
def rotate(img,angle,pivot):
    if not angle:return img.copy()
    return img.rotate(angle,Image.Resampling.BICUBIC,center=pivot,expand=False)
def translate(im,dx,dy):
    if dx==dy==0:return im.copy()
    ret=Image.new('RGBA',(W,H));ret.paste(im,(dx,dy));return ret

layer_atlas=Image.open(P/'layers.png').convert('RGBA')
def part(name):
    info=F['layers'][name];x,y,w,h=info['rect'];return layer_atlas.crop((x,y,x+w,y+h))
# All active body drawings, including both hands, pointing and writing, are
# independently authored as connected shoulder/arm/cloth/scroll shapes. Three
# sheets use the same costume model and retain a common uniform sheet scale,
# chosen from model feet width and neck-to-sole height. No individual scaling.
def register_body_sheet(filename,rows,cols,scale,names):
    raw=np.array(Image.open(D/filename).convert('RGBA'))
    labels,_=label(raw[:,:,3]>40);counts=np.bincount(labels.ravel());counts[0]=0
    rects=[];obs=find_objects(labels)
    for i in np.argsort(counts)[-rows*cols:]:
        y,x=obs[i-1];rects.append((x.start,y.start,x.stop,y.stop))
    rects.sort(key=lambda r:r[1]+r[3])
    rects=[r for j in range(rows) for r in sorted(rects[j*cols:j*cols+cols],key=lambda r:r[0]+r[2])]
    poses={};meta={}
    for name,(l,t,r,b) in zip(names,rects):
        # A detached spell ring or light particle belongs to the same source
        # cel and must not be stripped by largest-component-only selection.
        is_magic=name in ('spell_form','spell_hold','spell_disperse')
        padtop=48 if is_magic else 8;padleft=24 if is_magic else 8
        ll,tt,rr,bb=max(0,l-padleft),max(0,t-padtop),min(raw.shape[1],r+8),min(raw.shape[0],b+8)
        a=raw[tt:bb,ll:rr].copy();m=a[:,:,3]>16;labs,_=label(m);cnt=np.bincount(labs.ravel());cnt[0]=0;mask=labs==cnt.argmax()
        near=binary_dilation(mask,iterations=8);mask|=np.isin(labs,np.nonzero(cnt>=8)[0])&near
        if is_magic:
            yy,xx=np.indices(mask.shape);red,g,blue=a[:,:,:3].transpose(2,0,1).astype(int)
            cyan=(red<210)&(g>red+20)&(blue>red+30)&(yy<round(a.shape[0]*.40))&(xx<round(a.shape[1]*.37))&(a[:,:,3]>9)
            mask|=binary_dilation(cyan,iterations=3)
        a[~binary_dilation(mask,iterations=3)]=0;a[a[:,:,3]==0,:3]=0
        ys,xs=np.nonzero(a[:,:,3]>=128);fx=float(xs[ys>ys.max()-round(11/scale)].mean());fy=int(ys.max())
        im=Image.fromarray(a).resize((round(a.shape[1]*scale),round(a.shape[0]*scale)),Image.Resampling.LANCZOS)
        dx,dy=round(144-fx*scale),round(359-fy*scale);c=Image.new('RGBA',(W,H));c.paste(im,(dx,dy));poses[name]=normalized(c)
        meta[name]={'source':filename,'crop':[ll,tt,rr,bb],'scale':scale,'translation':[dx,dy],'foot_source':[fx,fy]}
    return poses,meta
body_pose={};body_registration={}
for filename,rows,cols,scale,names in [
 ('draft-body-takeout.png',2,3,.475,['reach_start','reach_sleeve','lift_scroll','closed_scroll','half_open','unused_open_takeout']),
 ('draft-body-bridges.png',1,2,.245,['extract','center_scroll']),
 ('draft-body-spell-bridge.png',1,1,.250,['spell_raise_bridge']),
 ('draft-body-reading.png',3,3,.600,['read_down','gaze_left','gaze_right','release_start','release_extend','point','think_entry','think_apex','think_return']),
 ('draft-body-gestures.png',3,3,.600,['brush_reach','brush_lift','brush_ready','brush_touch','brush_stroke','spell_hand','spell_form','spell_hold','spell_disperse'])]:
    a,m=register_body_sheet(filename,rows,cols,scale,names);body_pose.update(a);body_registration.update(m)
# Extract remains provisional until the specifically-authored intermediate is
# available. Preserve the actual original extraction artwork, rather than
# falsely presenting the lifted scroll as newly drawn.
for name,src in [('open_scroll','read_down'),('gaze_up','read_down'),('blink','read_down'),('glance_left_bridge','read_down'),('glance_right_bridge','read_down')]:
    body_pose[name]=body_pose[src].copy();body_registration[name]=body_registration[src].copy()
# The viewer must never see the working fingertip over the blank back of the
# paper. In the source point drawing the finger crosses the top edge. Restore
# the continuous small upper paper patch from the neighbouring identical
# shared-scroll body. Actual landmarks are recorded below after registration.
# This patch is a local redraw of the visible prop occlusion, not body warping.
pr=body_pose['point'].copy()
body_pose['point_raw']=pr
paper=body_pose['release_extend'].crop((119,217,135,227))
pr.paste(paper,(119,217))
body_pose['point']=pr
# exact foreground portions (review coordinates). Do not overdraw the collar
# or hair with entire upper body.
def foreground(name,body):
    a=np.array(body);yy,xx=np.indices((H,W));r,g,b=a[:,:,:3].transpose(2,0,1).astype(int)
    # the hand holding the scroll and working hand below the top edge remain
    # behind the head. Restore the raised parts that are on top of hair/face.
    polygons={
      'release_start':[(89,200),(93,193),(103,190),(113,191),(122,196),(124,200),(118,205),(110,208),(94,208)],
      'think_entry':[(92,200),(96,193),(105,185),(113,180),(120,177),(126,177),(130,181),(128,187),(120,190),(112,196),(103,204),(94,205)],
      'think_apex':[(112,188),(116,182),(123,176),(131,173),(141,171),(144,173),(139,177),(135,183),(136,191),(129,197),(121,202),(115,203)],
      'brush_ready':[(107,180),(115,180),(119,189),(125,197),(124,205),(119,212),(104,212),(102,205),(106,195),(112,192)],
      'brush_touch':[(113,190),(120,189),(126,195),(137,200),(141,208),(136,214),(119,214),(116,205),(119,199)],
      'brush_stroke':[(118,189),(126,190),(133,198),(141,202),(142,210),(136,215),(120,214),(116,207),(119,199)],
      'brush_lift':[(68,149),(76,149),(86,157),(91,167),(101,176),(101,186),(93,199),(81,201),(77,193),(78,182),(75,169)],
      'spell_raise_bridge':[(70,196),(77,192),(88,194),(97,199),(99,206),(92,212),(82,207),(73,202)],
      'spell_hand':[(31,182),(46,180),(61,186),(75,191),(80,200),(68,206),(47,197),(31,190)],
      'spell_form':[(31,182),(46,180),(61,186),(75,191),(80,200),(68,206),(47,197),(31,190)],
      'spell_hold':[(31,182),(46,180),(61,186),(75,191),(80,200),(68,206),(47,197),(31,190)],
      'spell_disperse':[(31,182),(46,180),(61,186),(75,191),(80,200),(68,206),(47,197),(31,190)]}
    mask=Image.new('L',(W,H));points=polygons.get(name)
    if points:ImageDraw.Draw(mask).polygon(points,fill=255)
    mask=np.array(mask)>0
    if name.startswith('spell'):
        cyan=(yy<188)&(yy>115)&(xx<90)&(g>r+20)&(b>r+30)
        mask|=binary_dilation(cyan,iterations=2)&(yy<196)&(xx<93)
    a[~mask]=0;return Image.fromarray(a)
def rig(name):
    key,bangle,hangle,hx,hy=PLAN[name]
    body=body_pose[name]
    h=translate(rotate(aim_head(name,heads[key]),hangle,(145,188)),hx,hy)
    whole=Image.alpha_composite(body,h)
    # Restore foreground hand (currently hidden by the newly lowered head),
    # with the actual open scroll's back mask occluding it as before.
    whole=Image.alpha_composite(whole,foreground(name,body))
    whole=rotate(whole,bangle,(144,360))
    # Layered originals are retained for review before atlas packing.
    return normalized(whole),body,h
if __name__=='__main__':
    out=D/'production-candidate';out.mkdir(exist_ok=True)
    atlas_groups={
        'takeout':['reach_start','reach_sleeve','extract','lift_scroll','closed_scroll','half_open','open_scroll'],
        'reading':['read_down','gaze_left','gaze_right','gaze_up','blink'],
        'onehand':['release_start','release_extend','point','think_entry','think_apex','think_return'],
        'writing':['brush_reach','brush_lift','brush_ready','brush_touch','brush_stroke'],
        'magic':['spell_hand','spell_form','spell_hold','spell_disperse'],
        'bridges':['center_scroll','glance_left_bridge','glance_right_bridge','spell_raise_bridge']}
    order=[name for items in atlas_groups.values() for name in items]
    assert set(order)==set(PLAN)==set(CUES) and len(order)==31
    assert all(CUES[k][1]==PLAN[k][0] for k in order)
    frames={'idle':normal}
    for k,h in heads.items():h.save(out/f'head-{k}.png')
    for k in order:
        f,b,h=rig(k);frames[k]=f;f.save(out/f'{k}.png')
        b.save(out/f'{k}-body-layer.png');h.save(out/f'{k}-head-layer.png')
    for key,items in atlas_groups.items():
        image=Image.new('RGBA',(W*len(items),H))
        for idx,name in enumerate(items):image.paste(frames[name],(idx*W,0))
        image.save(out/(key+'.png'),optimize=True)
    # contact in WPF-sized geometry and native
    for height in (260,368):
      for dark in (False,True):
        bg='#20242a' if dark else '#eeeeee';fg='#eee' if dark else '#222'
        w=176 if height==260 else 288;screen=Image.new('RGB',(w*7,(height+30)*math.ceil(len(frames)/7)),bg);d=ImageDraw.Draw(screen)
        for i,(name,im) in enumerate(frames.items()):
            x,y=i%7*w,i//7*(height+30)
            if height==260:screen.paste(render(im,height,bg),(x,y))
            else:screen.paste(im,(x,y),im)
            d.text((x+4,y+height+2),str(i)+' '+name,fill=fg)
        screen.save(out/f'rig-contact-{height}-{"dark" if dark else "light"}.jpg',quality=96)
    (out/'body-registration.json').write_text(json.dumps(body_registration,indent=2)+'\n')
    import hashlib
    inputs=['gaze_targets.py','draft-head-only.png','draft-pitch-blink.png','draft-body-takeout.png','draft-body-bridges.png','draft-body-reading.png','draft-body-gestures.png','draft-body-spell-bridge.png']
    manifest={'schema':1,'cell':[W,H],'foot_anchor':[144,360],'neck_anchor':[145,188],
       'atlases':atlas_groups,'plan':PLAN,'gaze_cues':CUES,'body_registration':body_registration,
       'source_sha256':{n:hashlib.sha256((D/n).read_bytes()).hexdigest() for n in inputs},
       'atlas_sha256':{k:hashlib.sha256((out/(k+'.png')).read_bytes()).hexdigest() for k in atlas_groups},
       'cel_rgba_sha256':{k:hashlib.sha256(v.tobytes()).hexdigest() for k,v in frames.items()}}
    (out/'manifest.json').write_text(json.dumps(manifest,indent=2)+'\n')
    print('candidate cels:',len(frames))
