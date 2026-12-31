"""Two-stage M124: see the conversation window, then turn back to the person
and greet with a smile and a hand on the chest.

Preserve the accepted head model, all three side-glance/return cells, the
same chest-hand/body registration, and the original lower support. No
whole-body crossfade or image scale changes."""
from pathlib import Path
from io import BytesIO
import importlib.util
import subprocess
from PIL import Image

D=Path(__file__).resolve().parent
ROOT=D.parents[1]; A=ROOT/'src/HagoromoChan.Desktop/Assets'
BASE='b8e06989da6d89a3540895f022bdc1a2e5a3c575'
spec=importlib.util.spec_from_file_location('scale',D.parent/'conversation-open-curiosity-scale/assemble.py')
scale=importlib.util.module_from_spec(spec);spec.loader.exec_module(scale)
W,H=scale.W,scale.H
for side in ('left','right'):
    p=A/f'LocalActions/peek-{side}.png'
    old=Image.open(BytesIO(subprocess.check_output(['git','show',BASE+':'+str(p.relative_to(ROOT))],cwd=ROOT))).convert('RGBA')
    assert old.size==(5*W,H)
    # Face is now squarely returned, with its original forward-looking irises.
    # The approved arm/torso pose is retained, but it is directed to the person.
    body,arm=scale.apex_body(side)
    smile=scale.smile(scale.canonical,side)
    front=scale.normalize(Image.alpha_composite(Image.alpha_composite(body,smile),scale.foreground(side,arm)))
    front.paste(scale.neutral.crop((0,326,W,H)),(0,326))
    # Hand down, eyes still on the person, with the smile briefly retained.
    # Keep the already-registered normal torso and fully forward-facing head.
    settle=scale.normalize(Image.alpha_composite(scale.body0,smile))
    settle.paste(scale.neutral.crop((0,222,W,H)),(0,222))
    sheet=old.copy()
    sheet.paste(front,(W,0));sheet.paste(settle,(W*4,0))
    sheet.save(D/f'peek-{side}.png',optimize=True)
