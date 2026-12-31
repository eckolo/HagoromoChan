"""Add two transitional poses to the accepted M124 artwork, with no change to
its existing gaze, apex or return drawings. Input is the fixed accepted atlas
and the same canonical source head, layered body and chest-arm artwork."""
from pathlib import Path
from io import BytesIO
import importlib.util
import subprocess
from PIL import Image

D=Path(__file__).resolve().parent
ROOT=D.parents[1]; A=ROOT/'src/HagoromoChan.Desktop/Assets'
BASE='5016b03c075eee1cc4fce5400d139d43e6582b1e'
spec=importlib.util.spec_from_file_location('scale',D.parent/'conversation-open-curiosity-scale/assemble.py')
scale=importlib.util.module_from_spec(spec);spec.loader.exec_module(scale)
W,H=scale.W,scale.H
for side in ('left','right'):
    p=A/f'LocalActions/peek-{side}.png'
    old=Image.open(BytesIO(subprocess.check_output(['git','show',BASE+':'+str(p.relative_to(ROOT))],cwd=ROOT))).convert('RGBA')
    assert old.size==(3*W,H)
    # First the head begins to follow the gaze, while the shoulders and hand
    # remain in their original standing pose. This is not an image crossfade.
    s=1 if side=='left' else -1
    x=0 if side=='left' else W
    gaze=Image.alpha_composite(scale.canonical,scale.eyelayers.crop((x,0,x+W,H)))
    approach=scale.normalize(Image.alpha_composite(scale.body0,scale.angle(gaze,s*2.0)))
    approach.paste(scale.neutral.crop((0,222,W,H)),(0,222))
    # After the smile/lean hold, the eyes return to the front first, and the
    # tilted head begins to straighten before the hand drops and smile recedes.
    body,arm=scale.apex_body(side)
    depart=scale.normalize(Image.alpha_composite(Image.alpha_composite(body,scale.angle(scale.smile(scale.canonical,side),s*3.0)),scale.foreground(side,arm)))
    depart.paste(scale.neutral.crop((0,326,W,H)),(0,326))
    sheet=Image.new('RGBA',(W*5,H));sheet.paste(old,(0,0))
    sheet.paste(approach,(W*3,0));sheet.paste(depart,(W*4,0))
    out=D/f'peek-{side}.png';sheet.save(out,optimize=True)
