"""M124: no head tilt while noticing the window; the positively evaluated
screen-left inclined greeting expression is common to both approaches.
Use prior exact character drawings and non-mirrored sleeve/hand artwork."""
from pathlib import Path
import importlib.util,subprocess
from io import BytesIO
from PIL import Image
D=Path(__file__).resolve().parent;ROOT=D.parents[1];A=ROOT/'src/HagoromoChan.Desktop/Assets'
BASE='e13209cce20db64bf752f9109f70df0a8504c537';W,H=288,368
spec=importlib.util.spec_from_file_location('prior',D.parent/'conversation-open-curiosity-two-actions/assemble.py')
prior=importlib.util.module_from_spec(spec);spec.loader.exec_module(prior)
def load(side):
 p=f'src/HagoromoChan.Desktop/Assets/LocalActions/peek-{side}.png'
 im=Image.open(BytesIO(subprocess.check_output(['git','show',BASE+':'+p],cwd=ROOT))).convert('RGBA')
 assert im.size==(5*W,H)
 return [im.crop((i*W,0,(i+1)*W,H)) for i in range(5)]
old={s:load(s) for s in ('left','right')}
# In the fixed prior 'right window' atlas, the actual head inclines toward
# the screen LEFT; preserve its positive expression, not its filename.
approved=old['right'][1]
released=old['right'][4]
def make(side):
 # The already authored eye-only questioning pose and centered eyes are
 # untouched. Remove the head-tilted questioning pose, not its hold.
 if side=='right':greet=approved
 else:
  scale=prior.scale
  head=scale.angle(scale.smile(scale.canonical,'right'),5.5)
  body,arm=scale.apex_body('left')
  greet=prior.compose(body,head,scale.foreground('left',arm))
  # The other side's original articulated sleeve/hand/body is preserved.
  greet.paste(old['left'][1].crop((0,222,W,H)),(0,222))
 # Two directions still have their own side-specific hands and eye targets,
 # but person-facing head expression and release now use the same original
 # non-mirrored model. Exactly four meaningful authored cells remain.
 return [old[side][0],greet,old[side][2],released]
if __name__=='__main__':
 board=Image.new('RGB',(W*4,H*2),'#30343c')
 for j,side in enumerate(('left','right')):
  cells=make(side);sheet=Image.new('RGBA',(W*4,H))
  for i,f in enumerate(cells):sheet.paste(f,(i*W,0))
  sheet.save(D/f'peek-{side}.png',optimize=True)
  for i,k in enumerate((0,2,1,3)):
   f=cells[k];board.paste(f,(i*W,j*H),f)
 board.save(D/'native-dark.png')
