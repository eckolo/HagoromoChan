from pathlib import Path
from PIL import Image, ImageDraw, ImageFont
import numpy as np
r=Path(__file__).resolve().parent;asset=r.parents[1]/'src/HagoromoChan.Desktop/Assets'
neutral=Image.open(asset/'MascotReactions.png').convert('RGBA').crop((0,0,288,368)); atlas=Image.open(asset/'LocalActions/context-confusion.png').convert('RGBA'); cells=[atlas.crop((288*i,0,288*(i+1),368)) for i in range(3)];seq=[neutral,cells[0],cells[1],cells[2],cells[1],cells[0],neutral];times=[300,120,100,260,100,100,60];
font=ImageFont.load_default();bg=['#eeeeee','#303945'];
def tile(im,w,h,c):
    im=im.resize((w,h),Image.Resampling.LANCZOS);t=Image.new('RGB',(w,h),c);t.paste(im,mask=im.getchannel('A'));return t
for h,w,name in [(260,204,'decoded-timing-260.png'),(368,288,'sequence-native.png')]:
    out=Image.new('RGB',(len(seq)*w,2*h+12),'white');d=ImageDraw.Draw(out)
    for i,im in enumerate(seq):
        for j,c in enumerate(bg):out.paste(tile(im,w,h,c),(i*w,j*h))
        d.text((i*w+3,2*h),f'{times[i]}ms',fill='black',font=font)
    out.save(r/name)
frames=[]
for im in seq:
    f=Image.new('RGB',(408,260));f.paste(tile(im,204,260,bg[0]),(0,0));f.paste(tile(im,204,260,bg[1]),(204,0));frames.append(f)
frames[0].save(r/'playback-260.png',save_all=True,append_images=frames[1:],duration=times,loop=0,disposal=0,blend=0)
dec=Image.open(r/'playback-260.png');assert dec.n_frames==7
for i,f in enumerate(frames):
    dec.seek(i);assert dec.info['duration']==times[i] and np.array_equal(np.array(dec.convert('RGB')),np.array(f))
print('7 decoded pixel and duration exact')
