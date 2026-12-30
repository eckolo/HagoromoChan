"""Extract and uniformly register six full-frame ImageGen poses.
No patches, masking, resculpting, rotation, or per-frame scaling.
All pixels and alpha in each cell come from one authored source rectangle.
"""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont
import numpy as np
r=Path(__file__).resolve().parent;asset=r.parents[1]/'src/HagoromoChan.Desktop/Assets'
source=Image.open(r/'scroll-attention-line-edit-generated.png').convert('RGBA')
assert source.size==(1359,1158)
neutral=Image.open(asset/'MascotReactions.png').convert('RGBA').crop((0,0,288,368))
# 453x579 source grid; same scale for all six. The imagegen sheet has
# 551..554px high opaque characters. Align both feet to original y=359.
atlas=Image.new('RGBA',(288*6,368));cells=[]
for i in range(6):
    x0=(i%3)*453;y0=(i//3)*579
    tile=source.crop((x0,y0,x0+453,y0+579)).resize((286,365),Image.Resampling.LANCZOS)
    ys,xs=np.where(np.array(tile)[:,:,3]>=128)
    footx=round(float(np.median(xs[ys>=ys.max()-12])))
    dx,dy=144-footx,359-int(ys.max())
    cell=Image.new('RGBA',(288,368));cell.paste(tile,(dx,dy))
    # Opaque foreground must fit; pasted outside pixels only transparent source margins.
    ys,xs=np.where(np.array(cell)[:,:,3]>=128)
    assert xs.min()>3 and xs.max()<284 and ys.min()>3 and ys.max()==359
    print(i,'translation',dx,dy,'opaque bounds',(xs.min(),ys.min(),xs.max(),ys.max()))
    cells.append(cell);atlas.paste(cell,(i*288,0))
atlas.save(asset/'LocalActions/context-confusion.png')
seq=[neutral,*cells,neutral];times=[300,100,110,110,110,130,120,60]
font=ImageFont.load_default();bg=['#eeeeee','#303945']
def tile(im,w,h,c):
    im=im.resize((w,h),Image.Resampling.LANCZOS);t=Image.new('RGB',(w,h),c);t.paste(im,mask=im.getchannel('A'));return t
for h,w,name in [(260,204,'decoded-timing-260.png'),(368,288,'sequence-native.png')]:
    out=Image.new('RGB',(len(seq)*w,2*h+14),'white');d=ImageDraw.Draw(out)
    for i,im in enumerate(seq):
        for j,c in enumerate(bg):out.paste(tile(im,w,h,c),(i*w,j*h))
        d.text((i*w+3,2*h),f'{times[i]}ms',fill='black',font=font)
    out.save(r/name)
frames=[]
for im in seq:
    f=Image.new('RGB',(408,260));f.paste(tile(im,204,260,bg[0]),(0,0));f.paste(tile(im,204,260,bg[1]),(204,0));frames.append(f)
frames[0].save(r/'playback-260.png',save_all=True,append_images=frames[1:],duration=times,loop=0,disposal=0,blend=0)
dec=Image.open(r/'playback-260.png');assert dec.n_frames==8
for i,f in enumerate(frames):
    dec.seek(i);assert dec.info['duration']==times[i] and np.array_equal(np.array(dec.convert('RGB')),np.array(f))
print('8 preview frames pixel/duration roundtrip exact')
