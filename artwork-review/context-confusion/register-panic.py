"""Register generated panic pose and face studies onto the fixed original sprite."""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter
import numpy as np
r=Path(__file__).resolve().parent
asset=r.parents[1]/'src/HagoromoChan.Desktop/Assets'
base=Image.open(asset/'MascotReactions.png').convert('RGBA').crop((0,0,288,368))
body=Image.open(r/'panic-body-generated.png').convert('RGBA')
faces=Image.open(r/'panic-face-generated.png').convert('RGBA')

def side_mask(i):
    # Tight upper contour around hands touching side hair, broad lower side
    # patches for displaced sleeves. Crown, central face/body, feet untouched.
    left=[
        [(0,215),(42,209),(73,197),(91,176),(110,176),(129,185),(128,204),(122,213),(119,247),(114,280),(101,327),(0,327)],
        [(0,215),(48,205),(60,178),(75,167),(80,145),(82,119),(92,112),(106,115),(113,128),(108,148),(104,168),(108,181),(124,192),(123,216),(114,253),(110,281),(101,327),(0,327)],
        [(0,215),(45,205),(60,184),(71,173),(75,154),(78,132),(91,125),(105,130),(111,143),(108,161),(105,176),(119,190),(123,214),(113,249),(109,281),(101,327),(0,327)]
    ][i]
    right=[
        [(288-x,y) for x,y in left],
        [(288,215),(244,205),(225,190),(214,168),(202,165),(189,173),(178,185),(175,208),(167,224),(175,255),(174,281),(187,327),(288,327)],
        [(288,215),(241,205),(222,183),(223,168),(226,150),(218,128),(207,124),(195,130),(187,144),(190,161),(195,176),(179,189),(166,212),(175,249),(176,281),(187,327),(288,327)]
    ][i]
    m=Image.new('L',base.size);d=ImageDraw.Draw(m);d.polygon(left,fill=255);d.polygon(right,fill=255)
    return m.filter(ImageFilter.GaussianBlur(1.25))

def patch(im,src,box,dest,polygon,feather=.65):
    layer=Image.new('RGBA',base.size);layer.paste(src.crop(box).resize((dest[2]-dest[0],dest[3]-dest[1]),Image.Resampling.LANCZOS),dest[:2]);m=Image.new('L',base.size);ImageDraw.Draw(m).polygon(polygon,fill=255);m=m.filter(ImageFilter.GaussianBlur(feather));return Image.composite(layer,im,m)

atlas=Image.new('RGBA',(864,368))
for i,(a,b) in enumerate([(0,700),(700,1300),(1300,body.width)]):
    im=body.crop((a,0,b,body.height));x,y,x1,y1=im.getchannel('A').point(lambda c:255 if c>=128 else 0).getbbox()
    crop=im.crop((x-5,y-5,x1+5,min(im.height,y1+5)));w,h=round(crop.width*349/(y1-y)),round(crop.height*349/(y1-y));s=Image.new('RGBA',base.size);s.alpha_composite(crop.resize((w,h),Image.Resampling.LANCZOS),((288-w)//2,10))
    out=Image.composite(s,base,side_mask(i))
    # Panic eyes register authored white/pupil interior within original eyelash;
    # peak uses the true spiral eyes from the body pose study.
    pleft=[(102,141),(106,135),(112,132),(123,132),(131,135),(136,143),(136,152),(132,159),(123,162),(112,161),(105,155),(102,149)]
    pright=[(157,142),(162,134),(168,132),(180,133),(187,136),(191,143),(191,151),(186,159),(177,162),(166,160),(160,155),(157,149)]
    if i<2:
        off=[0,724][i]
        out=patch(out,faces,(249+off,406,344+off,500),(102,130,138,165),pleft)
        out=patch(out,faces,(434+off,400,532+off,498),(155,130,193,165),pright)
    else:
        out=patch(out,s,(112,135,146,164),(102,130,138,165),pleft)
        out=patch(out,s,(164,134,194,164),(155,130,193,165),pright)
    out=patch(out,s,(143,159+i*2,163,177+i*2),(133,161,160,182),[(136,167),(142,164),(152,164),(157,167),(157,178),(136,178)])
    out=patch(out,faces,(280+i*724,322,349+i*724,372),(113,104,132,123),[(116,111),(127,107),(130,110),(130,118),(115,121)])
    out=patch(out,faces,(422+i*724,326,492+i*724,371),(160,103,185,123),[(163,106),(173,109),(182,116),(182,121),(163,119)])
    arr=np.array(out);orig=np.array(base)
    # Preserve alpha above the side-body region, including entire head.
    arr[:170,:,3]=orig[:170,:,3]
    arr[arr[:,:,3]==0,:3]=0
    atlas.paste(Image.fromarray(arr,'RGBA'),(i*288,0))
atlas.save(asset/'LocalActions/context-confusion.png')
