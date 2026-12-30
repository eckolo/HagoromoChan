"""Report line profile comparisons; advisory visual QA, not an image filter.
Every sample is a horizontal inward ray from a stable outer silhouette edge.
No pixel is changed. Use neutral and before refs at the same 288x368 cell scale.
Width is the distance to 65% recovery from first opaque edge pixel to local
interior high-luminance sample; only rays with a clear contrast are included.
"""
from pathlib import Path
import argparse,json
from PIL import Image
import numpy as np
r=Path(__file__).resolve().parent;asset=r.parents[1]/'src/HagoromoChan.Desktop/Assets'
p=argparse.ArgumentParser();p.add_argument('--before',type=Path);p.add_argument('--after',type=Path,default=asset/'LocalActions/context-confusion.png');p.add_argument('--out',type=Path);args=p.parse_args()
neutral=np.array(Image.open(asset/'MascotReactions.png').convert('RGBA').crop((0,0,288,368)))
# Stable unoccluded hair-right upper silhouette, and cape side silhouettes.
# The approved motion changes arm/face positions, so do not sample from their
# silhouette for stroke width. Internal edges are also visually compared.
regions={'hair-right':(range(66,111),'right'), 'cape-left':(range(235,306),'left'), 'cape-right':(range(235,306),'right')}
def measure(im,rows,side):
    opaque=im[:,:,3]>=180;lum=im[:,:,:3].astype(float)@np.array([.2126,.7152,.0722]);samples=[];colors=[];widths=[]
    def edge(y):
        q=np.flatnonzero(opaque[y]);return (int(q[0] if side=='left' else q[-1])) if len(q)>0 else None
    for y in rows:
        xs=[edge(k) for k in (y-2,y-1,y,y+1,y+2)];
        if None in xs or max(xs)-min(xs)>5:continue
        x=xs[2];d=1 if side=='left' else -1;ix=x+np.arange(8)*d
        if ix.min()<0 or ix.max()>=288 or not np.all(opaque[y,ix]):continue
        v=lum[y,ix];start=v[0];inside=float(np.max(v[3:8]));
        if inside-start<20:continue
        target=start+.65*(inside-start);cross=np.flatnonzero(v>=target)
        if not len(cross):continue
        j=int(cross[0]);w=j-1+(target-v[j-1])/max(v[j]-v[j-1],1e-6) if j else 0
        widths.append(w);samples.append(start);colors.append(im[y,x,:3]);
    if not samples:return {'samples':0}
    return {'samples':len(samples),'edge_luma':round(float(np.median(samples)),2),'width_px':round(float(np.median(widths)),2),'edge_rgb':[int(round(z)) for z in np.median(colors,axis=0)]}
def internal(im,kind):
    # Read-only dark-valley measurements through the lower face and gold hem.
    # Select first dark band following a bright adjoining fill; reject rays
    # where the expected color transition cannot be observed (e.g. fringe).
    lum=im[:,:,:3].astype(float)@np.array([.2126,.7152,.0722]);components=[]
    for x in (range(132,157) if kind=='jaw' else range(116,175)):
        candidates=range(178,191) if kind=='jaw' else range(316,331)
        for y in candidates:
            if im[y,x,3]<180 or lum[y,x]>=110:continue
            above=float(np.max(lum[max(0,y-4):y,x]));below=float(np.max(lum[y+1:y+5,x]));
            if above<190 or (kind=='hem' and below<130):continue
            # one contiguous low-value band; nearest full-pixel width
            stop=y
            while stop+1<368 and im[stop+1,x,3]>=180 and lum[stop+1,x]<110:stop+=1
            rgb=im[y:stop+1,x,:3][np.argmin(lum[y:stop+1,x])];components.append((stop-y+1,float(np.min(lum[y:stop+1,x])),rgb));break
    if not components:return {'samples':0}
    return {'samples':len(components),'width_px':round(float(np.median([v[0] for v in components])),2),'edge_luma':round(float(np.median([v[1] for v in components])),2),'edge_rgb':[int(round(z)) for z in np.median([v[2] for v in components],axis=0)]}
def measures(im):
    result={k:measure(im,*v) for k,v in regions.items()}
    result.update({k:internal(im,k) for k in ['jaw','hem']});return result

def inspect(path):
    im=np.array(Image.open(path).convert('RGBA'));assert im.shape[:2]==(368,1728)
    return [measures(im[:,288*i:288*(i+1)]) for i in range(6)]
result={'neutral':measures(neutral),'after':inspect(args.after)}
if args.before:result['before']=inspect(args.before)
print(json.dumps(result,indent=2,ensure_ascii=False));
if args.out:args.out.write_text(json.dumps(result,indent=2,ensure_ascii=False)+'\n')
