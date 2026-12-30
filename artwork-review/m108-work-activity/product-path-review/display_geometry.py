"""Software approximation of BundledReactionDrawing + 530x780 Uniform WPF Image.
WPF sampling remains covered by the native Windows layout test, not Pillow."""
from PIL import Image
import math
def render(cell, height, background):
    width=math.floor(height*530/780)
    scale=min(width/530,height/780)
    # BundledReactionDrawing uses the common 288x368 cel rectangle, width-limited.
    local_scale=min(1/scale,530/288,780/368)
    sw=round(288*local_scale*scale);sh=round(368*local_scale*scale)
    top=round((height-780*scale)/2+(780-368*local_scale)*scale)
    pic=cell.resize((sw,sh),Image.Resampling.LANCZOS)
    pane=Image.new('RGB',(width,height),background)
    pane.paste(pic,((width-sw)//2,top),pic)
    return pane
