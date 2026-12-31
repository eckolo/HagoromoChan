"""Draw the standard partially closed eyelid and preserve the closed expression.
Uses the existing product art: the lower visible eye is not scaled, moved, or
faded; an actual opaque eyelid covers the upper eye and a new lash is drawn.
The only fractional coverage is the antialiasing of its spatial contour.
"""
from pathlib import Path
from PIL import Image,ImageDraw
import numpy as np
from scipy.ndimage import distance_transform_edt
P=Path(__file__).resolve().parent;ROOT=P.parents[1];A=ROOT/'src/HagoromoChan.Desktop/Assets'
atlas=Image.open(A/'MascotReactions.png').convert('RGBA'); open_eye=atlas.crop((0,0,288,368)); close_eye=atlas.crop((576,368,864,736));o=np.array(open_eye);c=np.array(close_eye)
RECTS=[(98,127,139,165),(146,124,200,165)];S=8
# Each upper boundary describes the current real eye silhouette, not a rectangle.
# The bottom edge is the newly drawn moving eyelid; the lower part remains the
# original iris/eye white, including its own lighting and outline.
EYES=[
    dict(plate=[(98,142),(100,137),(105,132),(111,129),(119,129),(126,129),(131,131),(135,135),(137,140),(137,145),(131,148),(122,149),(113,149),(105,147),(98,144)],
         lash=[(98,142.8),(103,144.2),(108,145.2),(114,145.8),(121,145.7),(129,144.7),(136,142.3),(135.5,145.2),(130,147.1),(123,148.1),(115,148.4),(108,147.8),(102,146.3),(98,144.3)],
         accent=[(100,141.2),(103,143.9),(110,145.4),(119,145.7),(128,144.9),(135,142.6)]),
    dict(plate=[(153,140),(156,134),(162,130),(170,128),(179,128),(186,131),(191,136),(195,141),(195,144),(190,147),(182,148),(173,148),(165,147),(158,145),(153,143)],
         lash=[(153.1,140.9),(158,143.2),(165,144.6),(173,145.2),(182,145.0),(189,144.0),(195,141.2),(195,143.6),(190,146.2),(182,147.7),(174,148),(166,147.3),(158,145.4),(153,143.3)],
         accent=[(154.5,140.7),(158,142.7),(165,144.5),(173,145.1),(182,144.9),(190,143.4),(194,141.5)])]

def mask_poly(points):
    a=Image.new('L',(288*S,368*S));d=ImageDraw.Draw(a);d.polygon([(round(x*S),round(y*S)) for x,y in points],fill=255)
    return np.array(a.resize((288,368),Image.Resampling.LANCZOS),dtype=float)/255

def mask_line(points,width):
    a=Image.new('L',(288*S,368*S));d=ImageDraw.Draw(a);d.line([(round(x*S),round(y*S)) for x,y in points],fill=255,width=round(width*S),joint='curve')
    return np.array(a.resize((288,368),Image.Resampling.LANCZOS),dtype=float)/255

def blend(dst,src,m):
    return dst*(1-m[:,:,None])+src*m[:,:,None]
# Sample intact closed eyelid skin, not the legacy closed lash or fringe.
r,g,b,al=c.transpose(2,0,1).astype(int);Y,X=np.indices(r.shape)
skin=(al>=245)&(r>215)&(g>175)&(b>135)&(r-g<85)&(g-b<55)&(Y>=119)&(Y<151)&(X>95)&(X<198)
inds=distance_transform_edt(~skin,return_distances=False,return_indices=True)
plate=c[tuple(inds)].astype(float);half=o.astype(float)
ro,go,bo,ao=o.transpose(2,0,1).astype(int)
# Retain foreground orange hair and hairline from the exact open model;
# it occludes the eyelid and must not be replaced by skin from the old sheet.
hair=(ro>100)&(ro>go*1.16)&(go>bo*1.06)&(ro>bo*1.30)&(go<190)&(ao>0)
# Guard only the actual fringe boundaries, not isolated warm pixels of the
# old lash. A broad color-key mask would leave freckles from the former lid.
fringe=np.zeros((368,288),bool)
for polygon in [[(98,127),(111,127),(106,134),(100,141),(98,141)],
                [(129,127),(139,127),(139,139),(135,139),(130,134)],
                [(146,124),(158,124),(155,131),(152,140),(146,142)],
                [(185,124),(200,124),(200,143),(195,142),(191,135),(187,131)]]:
    fringe |= mask_poly(polygon)>.5
hair &= fringe
# Reuse actual darker tones of the original illustration; no open-vs-closed
# pose opacity crossfade. Spatial antialiasing only at the new drawn edge.
for eye,rect in zip(EYES,RECTS):
    x0,y0,x1,y1=rect;limit=np.zeros((368,288));limit[y0:y1,x0:x1]=1
    p=mask_poly(eye['plate'])*limit*~hair
    half=blend(half,plate,p)
    line=mask_poly(eye['lash'])*limit*~hair
    rgba=np.zeros_like(half);rgba[:]=[49,28,30,255]
    half=blend(half,rgba,line)
    upper=mask_line(eye['accent'],.75)*limit*~hair
    rgba[:]=[101,56,49,255];half=blend(half,rgba,upper*.52)
half=np.clip(np.rint(half),0,255).astype(np.uint8)
# The actual new lash ends above this row. Do not let supersampling's filter
# footprint perturb the visible lower iris; its original pixels are retained.
half[151:]=o[151:]
Image.fromarray(half).save(P/'half.png')
# Keep the previously accepted closed drawing exactly as it was composited.
closed=o.astype(float)
for x0,y0,x1,y1 in RECTS:
    for y in range(y0,y1):
        for x in range(x0,x1):
            m=min(min(x-x0,x1-1-x,y-y0,y1-1-y)/5,1)
            closed[y,x]=o[y,x].astype(float)+(c[y,x].astype(float)-o[y,x])*m
closed=np.clip(np.rint(closed),0,255).astype(np.uint8)
frames=[Image.fromarray(half),Image.fromarray(closed)];sheet=Image.new('RGBA',(576,368))
for i,f in enumerate(frames):sheet.paste(f,(288*i,0))
sheet.save(P/'candidate.png')
# Visual reference including the old 48% translucent level, retained as a
# counterexample only (do not install it in runtime assets).
old=o.astype(float)
for x0,y0,x1,y1 in RECTS:
    for y in range(y0,y1):
        for x in range(x0,x1):
            m=.48*min(min(x-x0,x1-1-x,y-y0,y1-1-y)/5,1)
            old[y,x]=o[y,x].astype(float)+(c[y,x].astype(float)-o[y,x])*m
old=Image.fromarray(np.clip(np.rint(old),0,255).astype(np.uint8));box=(88,118,205,168);w,h=117,50
out=Image.new('RGB',(w*6,h*6*4),(245,245,245))
for i,f in enumerate([open_eye,old,frames[0],frames[1]]):
    z=f.crop(box).resize((w*6,h*6),Image.Resampling.NEAREST);out.paste(z,(0,i*h*6),z)
out.save(P/'eye-detail.png')
