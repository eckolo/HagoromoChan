"""Validate the installed half eyelid and generate native/standard review APNGs.
Image composition is an offline approximation of WPF premultiplied conversion;
WPF tests separately use actual BitmapSource conversion and production drawing.
"""
from pathlib import Path
from PIL import Image,ImageDraw
import numpy as np,json,hashlib
P=Path(__file__).resolve().parent;ROOT=P.parents[1];A=ROOT/'src/HagoromoChan.Desktop/Assets'
atlas=Image.open(A/'MascotReactions.png').convert('RGBA');neutral=atlas.crop((0,0,288,368));legacy=atlas.crop((576,368,864,736));unread=Image.open(A/'MascotUnread.png').convert('RGBA');half_resource=Image.open(A/'MascotHalfBlink.png').convert('RGBA');assert half_resource.size==(288,368)
o=np.array(neutral);u=np.array(unread);c=np.array(legacy);h=np.array(half_resource)
RECTS=[(98,127,139,165),(146,124,200,165)];mask=np.zeros(o.shape[:2],bool)
for x0,y0,x1,y1 in RECTS:mask[y0:y1,x0:x1]=True
assert np.array_equal(o[mask],u[mask]);assert np.array_equal(o[~mask],h[~mask])
# Independent anatomical samples of the original eye. Not calculated from the
# eyelid's drawing path, dimensions or pixel changes.
UPPER=[(114,135,126,143),(166,134,178,142)]
LOWER=[(115,151,127,157),(166,151,178,157)]
LASH=[(109,145,129,149),(163,144,184,149)]
def stats(base,q):
    upper=[];lower=[];lash=[]
    for x0,y0,x1,y1 in UPPER:
        a=q[y0:y1,x0:x1];r,g,b,al=a.transpose(2,0,1).astype(int);upper.append(int(((r>205)&(g>165)&(b>128)&(r-g<80)&(g-b<60)&(al>245)).sum()))
    for x0,y0,x1,y1 in LOWER:lower.append(int(np.any(q[y0:y1,x0:x1]!=base[y0:y1,x0:x1],axis=2).sum()))
    for x0,y0,x1,y1 in LASH:
        a=q[y0:y1,x0:x1];r,g,b,al=a.transpose(2,0,1).astype(int);lash.append(int(((r<85)&(g<65)&(b<65)&(al>245)).sum()))
    return dict(upperSkin=upper,lowerIrisDifference=lower,lashDark=lash,outsideDifference=int(np.any(q[~mask]!=base[~mask],axis=1).sum()))
def physical(base,q):
    m=stats(base,q);return min(m['upperSkin'])>=90 and max(m['lowerIrisDifference'])==0 and min(m['lashDark'])>=20 and m['outsideDifference']==0

def premul(a):
    p=a.astype(float);p[:,:,:3]*=p[:,:,3:]/255;return np.rint(p).astype(np.uint8)
def unpremul(a):
    p=a.astype(float);p[:,:,:3]=np.divide(p[:,:,:3]*255,p[:,:,3:],out=np.zeros_like(p[:,:,:3]),where=p[:,:,3:]>0);return np.clip(np.rint(p),0,255).astype(np.uint8)
def old_composite(base,level):
    q=premul(base);cp=premul(c)
    for x0,y0,x1,y1 in RECTS:
        for y in range(y0,y1):
            for x in range(x0,x1):
                a=min(min(x-x0,x1-1-x,y-y0,y1-1-y)/5,1)*level
                q[y,x]=np.rint(q[y,x].astype(float)+(cp[y,x].astype(float)-q[y,x])*a)
    return q

def new_half(base):
    actual=premul(base);actual[mask]=premul(h)[mask];return actual

def display_img(base,actual):
    # Keep exact raw RGB/alpha outside the actual changed eye region instead of
    # introducing an unrelated baseline conversion change into the review.
    a=base.copy();a[mask]=unpremul(actual)[mask];return Image.fromarray(a)

reports={};frames={}
for key,base in [('normal',o),('unread',u)]:
    p=premul(base);actual=new_half(base);old=old_composite(base,.48);closed=old_composite(base,1)
    assert physical(p,actual);assert not physical(p,old);assert not physical(p,closed)
    # Isolate each oracle by injecting one class of observable defect.
    wrong=actual.copy();wrong[0,0,0]^=1;assert not physical(p,wrong)
    wrong=actual.copy();wrong[151:157,115:127]=old[151:157,115:127];assert not physical(p,wrong)
    wrong=actual.copy();wrong[135:143,114:126]=old[135:143,114:126];assert not physical(p,wrong)
    wrong=actual.copy();wrong[145:149,109:129]=p[145:149,109:129];wrong[145:149,109:129,:3]=[240,220,190];assert not physical(p,wrong)
    reports[key]=dict(new=stats(p,actual),old48=stats(p,old),closed=stats(p,closed),negativeControls=6)
    frames[key]=(Image.fromarray(base),display_img(base,actual),display_img(base,closed),display_img(base,old))

def size260(i,bg):
    o=Image.new('RGB',(177,260),bg);q=i.resize((177,226),Image.Resampling.LANCZOS);o.paste(q,(0,34),q);return o

def review_frame(i):
    # Same exact per-frame content in native 288x368 and approximate nominal
    # WPF standard display (260 DIP / 177 px at 96 DPI); dark and light.
    o=Image.new('RGB',(642,368),(45,48,55));o.paste(i,(0,0),i)
    o.paste(size260(i,(45,48,55)),(288,108));o.paste(size260(i,(245,245,243)),(465,108))
    return o

def apng(name,imgs,duration):
    fs=[review_frame(i) for i in imgs];path=P/f'{name}-review.png';fs[0].save(path,save_all=True,append_images=fs[1:],duration=duration,loop=0,disposal=0,blend=0)
    q=Image.open(path);assert q.n_frames==len(fs)
    for n,(i,ms) in enumerate(zip(fs,duration)):
        q.seek(n);assert int(q.info['duration'])==ms;assert np.array_equal(np.array(q.convert('RGB')),np.array(i))
    return dict(frames=len(fs),duration=duration)

n,nh,nc,no=frames['normal'];u0,uh,uc,uo=frames['unread']
results={}
results['single']=apng('single',[n,nh,nc,nh,n],[1000,40,90,50,1000]);results['double']=apng('double',[n,nh,nc,nh,n,nh,nc,nh,n],[1000,40,90,50,130,35,65,45,1000]);
# Example minimum-interval front-facing unread cycle (6000ms + 1000ms glance).
# The production timing/state tests keep the unread cycle independently.
eye=Image.open(A/'MascotUnreadEyes.png').convert('RGBA').crop((0,0,288,368));glance=u0.copy();glance.alpha_composite(eye)
results['unread']=apng('unread',[u0,uh,uc,uh,u0,glance,u0],[5000,40,90,50,820,1000,1000]);results['legacy']=apng('legacy',[n,legacy,n],[1000,150,1000])
# Static visible comparison at standard size on both backgrounds.
for label,bg in [('dark',(45,48,55)),('light',(245,245,243))]:
    out=Image.new('RGB',(177*4,2*284),bg);d=ImageDraw.Draw(out)
    for row,fs in enumerate([[n,no,nh,nc],[u0,uo,uh,uc]]):
        for j,(i,name) in enumerate(zip(fs,['open','old 48%','new half','closed'])):
            out.paste(size260(i,bg),(j*177,row*284+24));d.text((j*177+4,row*284+4),name,fill='white' if label=='dark' else 'black')
    out.save(P/f'compare-260-{label}.png')
report=dict(metrics=reports,apngDecoded=results,halfResourceSha256=hashlib.sha256((A/'MascotHalfBlink.png').read_bytes()).hexdigest())
(P/'verification.json').write_text(json.dumps(report,indent=2),encoding='utf-8');print(json.dumps(report))
