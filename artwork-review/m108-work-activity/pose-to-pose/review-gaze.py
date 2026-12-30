"""Compare gaze-corrected product cels against the user-reviewed whole-body candidate.
Markers represent storyboard targets, not geometrically reconstructed optical rays.
"""
from pathlib import Path
import io, json, math, subprocess, sys
import numpy as np
from PIL import Image, ImageDraw
from gaze_targets import CUES
D=Path(__file__).resolve().parent; ROOT=D.parents[2]; OUT=D/'production-candidate'
manifest=json.loads((OUT/'manifest.json').read_text())
OLD='d89c42dcc8f4e99d1cb3227969792ebf55efc4ec'
A='src/HagoromoChan.Desktop/Assets/WorkActivity/'
expected=['reach_start','reach_sleeve','extract','lift_scroll','closed_scroll','half_open','open_scroll','read_down','gaze_left','gaze_right','gaze_up','blink','release_start','release_extend','point','think_entry','think_apex','think_return','brush_reach','brush_lift','brush_ready','brush_touch','brush_stroke','spell_hand','spell_form','spell_hold','spell_disperse','center_scroll','glance_left_bridge','glance_right_bridge','spell_raise_bridge']
assert set(expected)==set(CUES)==set(manifest['plan'])
def cue_checks(cues):
    assert {k for k,c in cues.items() if c[0] is None}=={'gaze_up','blink','think_apex'}
    for k,c in cues.items():
        assert c[1]==manifest['plan'][k][0],k
        assert all(abs(v)<=3 for pair in c[2:4] for v in pair),k
    # The meaningful target stays inside the horizontal extent of the open
    # paper. Eyes change first at the head-down bridge rather than moving
    # straight to an outward-facing head with no target.
    paper=['gaze_left','glance_left_bridge','read_down','glance_right_bridge','gaze_right']
    x=[cues[k][0][0] for k in paper]
    assert x==sorted(x) and all(100<=v<=185 for v in x)
    assert all(220<=cues[k][0][1]<=240 for k in paper)
    assert cues['glance_left_bridge'][1]==cues['glance_right_bridge'][1]==cues['read_down'][1]=='pitch_down'
    assert sum(v[0] for v in cues['glance_left_bridge'][2:4])<sum(v[0] for v in cues['read_down'][2:4])<sum(v[0] for v in cues['glance_right_bridge'][2:4])
    assert cues['brush_touch'][1]==cues['brush_stroke'][1]=='pitch_down'
    assert all(cues[k][0][0]<90 and cues[k][1]=='pitch_left' for k in ['spell_hand','spell_form','spell_hold','spell_disperse'])
cue_checks(CUES)
swap=CUES.copy();a=list(swap['gaze_left']);a[0]=CUES['gaze_right'][0];swap['gaze_left']=a
try:cue_checks(swap)
except AssertionError:pass
else:raise AssertionError('misdirected storyboard target accepted')
before={};after={};report={}
head_changes={'gaze_right','brush_lift','brush_touch','brush_stroke','spell_hand','spell_disperse'}
no_changes={'gaze_up','blink','think_apex'}
for key,group in manifest['atlases'].items():
    orig=Image.open(io.BytesIO(subprocess.check_output(['git','show',OLD+':'+A+key+'.png'],cwd=ROOT))).convert('RGBA')
    new=Image.open(ROOT/(A+key+'.png')).convert('RGBA')
    for i,name in enumerate(group):
        rect=(i*288,0,(i+1)*288,368); a=orig.crop(rect);b=new.crop(rect)
        before[name]=a;after[name]=b
        px=np.any(np.asarray(a)!=np.asarray(b),axis=2)
        ys,xs=np.where(px)
        assert not px[219:,:].any(),name  # scope of this revision, not general motion rule
        if name in no_changes:assert not len(xs),name
        else:assert len(xs)>0,name
        if name not in head_changes|no_changes:
            assert 95<=xs.min()<=xs.max()<=215 and 120<=ys.min()<=ys.max()<=185,name
        report[name]={'target':CUES[name][0],'reason':CUES[name][4],'head':CUES[name][1],'left_offset':CUES[name][2],'right_offset':CUES[name][3],
            'pixel_difference':len(xs),'changed_box':[int(xs.min()),int(ys.min()),int(xs.max()),int(ys.max())] if len(xs) else None}
# Draw target crosses on copies only; no markers in delivered transparent assets.
def tile(name):
    pane=Image.new('RGB',(576,274),'#20242a');draw=ImageDraw.Draw(pane)
    for j,img in enumerate((before[name],after[name])):
        crop=img.crop((0,0,288,245));pane.paste(crop,(j*288,0),crop)
    target=CUES[name][0]
    if target:
        x,y=target;x+=288
        draw.ellipse((x-5,y-5,x+5,y+5),outline='#66eafd',width=2)
        draw.line((x-8,y,x+8,y),fill='#66eafd',width=1);draw.line((x,y-8,x,y+8),fill='#66eafd',width=1)
    draw.text((4,245),name+'    old / adjusted',fill='#eee');draw.text((4,258),CUES[name][4],fill='#eee')
    return pane
for page in range(math.ceil(len(expected)/8)):
    batch=expected[page*8:(page+1)*8];sheet=Image.new('RGB',(1152,274*math.ceil(len(batch)/2)),'#20242a')
    for i,name in enumerate(batch):sheet.paste(tile(name),(i%2*576,i//2*274))
    sheet.save(OUT/f'gaze-targets-{page+1:02}.jpg',quality=83,optimize=True)
# Sequential visual comparison shows actual cels plus semantic target markers,
# including eye-first breakdowns, not a claim of 3-D optical precision.
trajectory=['read_down','glance_left_bridge','gaze_left','glance_left_bridge','read_down','glance_right_bridge','gaze_right','glance_right_bridge','read_down','open_scroll','gaze_up','open_scroll']
sheet=Image.new('RGB',(288*6,274*2),'#20242a');draw=ImageDraw.Draw(sheet)
for i,k in enumerate(trajectory):
    x,y=i%6*288,i//6*274; a=after[k].crop((0,0,288,245));sheet.paste(a,(x,y),a);target=CUES[k][0]
    if target:
        tx,ty=x+target[0],y+target[1]
        draw.ellipse((tx-5,ty-5,tx+5,ty+5),outline='#66eafd',width=2)
    draw.text((x+4,y+247),f'{i+1} {k}',fill='#eee')
sheet.save(OUT/'gaze-sequence.jpg',quality=88,optimize=True)
(OUT/'gaze-review.json').write_text(json.dumps({'previous_product':OLD,'method':'storyboard cues, original eye texture; target markers are not inferred rays','negative_fixture_wrong_target':True,'unchanged_cels':sorted(no_changes),'head_direction_changes':sorted(head_changes),'preserved_region_y_219_through_367':True,'cells':report},indent=2)+'\n')
print('PASS all 31 action cel scopes, 3 exact deliberate exceptions; incorrect-target negative fixture rejected')
