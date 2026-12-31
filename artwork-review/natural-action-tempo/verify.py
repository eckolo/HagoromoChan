"""Review model of existing WPF geometry at nominal 50ms, not native WPF execution."""
from pathlib import Path
from PIL import Image,ImageDraw
import math, hashlib,json
P=Path(__file__).resolve().parent
A=P.parents[1]/'src/HagoromoChan.Desktop/Assets'
S=Image.open(A/'MascotReactions.png').convert('RGBA')
C=[S.crop((i%3*288,i//3*368,(i%3+1)*288,(i//3+1)*368)) for i in range(9)]
B=Image.open(A/'MascotFarewellBody.png').convert('RGBA')
H=Image.open(A/'MascotFarewellHand.png').convert('RGBA')
T=Image.open(A/'LocalActions/head-tilt-right.png').convert('RGBA')
T=[T.crop((i*288,0,(i+1)*288,368)) for i in range(3)]
def sha(im):return hashlib.sha256(im.tobytes()).hexdigest()
N={'wave':(600,(60,880,60),6),'jump':(650,(60,780,60),7),'farewell':(700,(60,680,60),None),'failed':(800,(70,860,70),8),'review':(800,(70,760,70),2),'tilt':(740,(140,620,180),None)}
def frame(key,t,old,native):
    orig,ex,idx=N[key]
    if key=='tilt':
        a,b,c=(120,480,140) if old else ex
        return T[0 if t<a else 1 if t<a+b else 2],0
    a,b,c=ex
    p=t/orig if old else (.09*t/a if t<a else .09+.83*(t-a)/b if t<a+b else .92+.08*(t-a-b)/c)
    if p<.09 or p>=.92:return C[0],0
    phase=(p-.09)/.83; arc=math.sin(math.pi*phase)
    if key=='farewell':
        step=round(9*arc*arc); im=B.copy()
        im.alpha_composite(H.rotate(step,resample=Image.Resampling.BICUBIC,center=(90.8,231)))
        return im,0
    k=round((2 if key=='wave' else 12)*arc) if key in ('wave','jump') else 0
    return C[idx], k
def panel(im,k,tag):
    out=Image.new('RGB',(642,444),(65,64,66)); d=ImageDraw.Draw(out);d.text((10,5),tag,fill='white')
    # Native 288px wide unscaled crop with room for the maximum 47px rise.
    raw=Image.new('RGBA',(288,420)); raw.alpha_composite(im,(0,52-round(k*780/200)))
    out.paste(raw,(0,24),raw)
    for x,bg in [(288,(45,48,55)),(465,(245,245,243))]:
        small=Image.new('RGB',(177,260),bg);z=im.resize((177,226),Image.Resampling.LANCZOS)
        small.paste(z,(0,34-round(k*260/200)),z);out.paste(small,(x,184))
    return out
report={}
for key,(old,parts,_) in N.items():
    rows=[];frames=[];dur=[]
    for legacy,total in [(True,old),(False,sum(parts))]:
        tag=f'{key}  OLD {old} ms' if legacy else f'{key}  NEW {total} ms'
        frames.append(panel(C[0],0,tag));dur.append(500)
        for t in range(0,total,50):
            im,k=frame(key,t,legacy,True); rows.append((legacy,t,k,sha(im)))
            f=panel(im,k,tag);ms=min(50,total-t)
            if f.tobytes()==frames[-1].tobytes():dur[-1]+=ms
            else:frames.append(f);dur.append(ms)
        f=panel(C[0],0,tag)
        if f.tobytes()==frames[-1].tobytes():dur[-1]+=500
        else:frames.append(f);dur.append(500)
    path=P/f'{key}.png';frames[0].save(path,save_all=True,append_images=frames[1:],duration=dur,loop=0,disposal=0,blend=0)
    with Image.open(path) as q:
        assert q.n_frames==len(frames)
        for i,(f,ms) in enumerate(zip(frames,dur)):
            q.seek(i);assert round(q.info['duration'])==ms and q.convert('RGB').tobytes()==f.tobytes()
    report[key]={'old':old,'new':sum(parts),'newExposure':parts,'decodedFrames':len(frames),'displayExposure':dur,'nominalSamples':rows}
(P/'verification.json').write_text(json.dumps(report,indent=2)+'\n')
print({k:(v['decodedFrames'],v['old'],v['new']) for k,v in report.items()})
