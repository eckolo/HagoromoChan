"""Register independently drawn, generated shrug arms on the original sprite.

Run from the repo root with Pillow; never called by the product at runtime.
"""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFilter
import zipfile

root = Path(__file__).resolve().parents[2]
review = Path(__file__).resolve().parent
art = root / "src/HagoromoChan.Desktop/Assets/LocalActions/context-confusion.png"

def face_pose(name):
    with zipfile.ZipFile(review / f"{name}.ora") as z:
        return Image.open(z.open("mergedimage.png")).convert("RGBA")

def clear_transparent(im):
    im.putdata([(0,0,0,0) if a == 0 else (r,g,b,a) for r,g,b,a in im.getdata()])
    return im

atlas = Image.new("RGBA", (864, 368))
for j, name in enumerate(["entry", "mid", "hold"]):
    source = Image.open(review / f"{name}-shrug-generated.png").convert("RGBA")
    x,y,x1,y1 = source.getchannel("A").point(lambda c: 255 if c >= 128 else 0).getbbox()
    crop = source.crop((x-5,y-5,x1+5,min(source.height,y1+5)))
    w,h = round(crop.width*349/(y1-y)),round(crop.height*349/(y1-y))
    registered = Image.new("RGBA",(288,368))
    registered.alpha_composite(crop.resize((w,h),Image.Resampling.LANCZOS),((288-w)//2,10))

    top = [218,195,177][j]
    poly = [(0,215),(30,211),(49,max(205,top)),(59,top+3),(91,top),(109,top+9),
            (114,218),(113,249),(114,278),(104,303),(98,324),(0,324)]
    mask = Image.new("L",(288,368))
    draw = ImageDraw.Draw(mask)
    draw.polygon(poly,fill=255)
    draw.polygon([(288-x,y) for x,y in poly],fill=255)
    mask = mask.filter(ImageFilter.GaussianBlur(2))
    original = face_pose("transition" if j == 0 else "hold")
    frame = clear_transparent(Image.composite(registered,original,mask))
    atlas.paste(frame,(j*288,0))
atlas.save(art)
