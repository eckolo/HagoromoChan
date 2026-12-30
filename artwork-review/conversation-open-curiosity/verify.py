"""Re-run the M124 asset-only regression; requires Python + Pillow and registered base."""
from pathlib import Path
from io import BytesIO
import hashlib
import json
import subprocess
from PIL import Image, ImageChops

base = "8e57a8c939cfd52a952ec617508ec4bfe7166f78"
review = Path(__file__).resolve().parent
root = review.parent.parent
qa = json.loads((review / "qa.json").read_text(encoding="utf-8"))
limits = {
    "left": [(128,156,149,169), (107,166,131,187), (126,159,147,173)],
    "right": [(148,155,170,168), (164,165,188,185), (155,158,177,171)],
}
for side in limits:
    relative = f"src/HagoromoChan.Desktop/Assets/LocalActions/peek-{side}.png"
    product = root / relative
    assert product.read_bytes() == (review / product.name).read_bytes()
    before = Image.open(BytesIO(subprocess.check_output(["git", "-C", str(root), "show", f"{base}:{relative}"]))).convert("RGBA")
    after = Image.open(product).convert("RGBA")
    assert before.size == after.size == (864, 368)
    assert before.getchannel("A").tobytes() == after.getchannel("A").tobytes()
    for cell, (xmin,ymin,xmax,ymax) in enumerate(limits[side]):
        box = (cell * 288, 0, (cell+1)*288, 368)
        a,b = before.crop(box),after.crop(box)
        points = [(i%288,i//288) for i,(p,q) in enumerate(zip(a.getdata(),b.getdata())) if p != q]
        assert 100 < len(points) < 250
        assert all(xmin<=x<xmax and ymin<=y<ymax for x,y in points)
        assert len(points) == qa[side][cell]["changed_pixels"]
        assert hashlib.sha256(b.tobytes()).hexdigest() == qa[side][cell]["sha256"]
    print(side + ": all cells exact alpha and original non-mouth pixels")
for bg in ("light", "dark"):
    im = Image.open(review / f"playback-260-{bg}.png")
    assert im.size == (354,260) and im.n_frames == 5
    frames = []
    for cell,duration in enumerate((500,115,400,120,500)):
        im.seek(cell)
        assert im.info["duration"] == duration
        frames.append(im.convert("RGB").tobytes())
    assert frames[0] == frames[4] and len(set(frames)) == 4
    print(bg + ": 260px paired playback, exact durations and neutral endpoint")
layers = Image.open(review / "mouth-layers.png")
assert layers.mode == "RGBA" and layers.getchannel("A").getextrema() == (0,255)
print("M124 asset regression PASS")
