"""Assemble ImageGen keyframes with exact lower-body source crops; no drawing."""
from pathlib import Path
from PIL import Image
import json, hashlib, math
ROOT=Path(__file__).resolve().parent.parent.parent
REV=Path(__file__).resolve().parent
ASSETS=ROOT/'src/HagoromoChan.Desktop/Assets'
neutral=Image.open(ASSETS/'MascotReactions.png').convert('RGBA').crop((0,0,288,368))
frames={}; qa={}
def info(img):
    alpha=img.getchannel('A'); assert alpha.getextrema()==(0,255)
    head=alpha.crop((0,35,288,185)); xs=[i%288 for i,x in enumerate(head.getdata()) if x>220]
    face=img.crop((40,103,251,172)); irises=[40+i%211 for i,(r,g,b,a) in enumerate(face.getdata()) if a>210 and g>1.04*r and g>1.2*b and g>58 and r>40]
    assert len(irises)>=100
    return {'head_center_x':round(sum(xs)/len(xs),3),'iris_center_x':round(sum(irises)/len(irises),3),'iris_pixels':len(irises),'alpha_bbox':alpha.point(lambda n:255 if n>200 else 0).getbbox(),'rgba_sha256':hashlib.sha256(img.tobytes()).hexdigest()}
qa['neutral']=info(neutral)
for side,offsets in [('left',[-4,0,-4]),('right',[-1,0,-3])]:
    source=Image.open(REV/f'{side}-generated.png').convert('RGBA'); assert source.size==(2172,724)
    w=source.width//3; sheet=Image.new('RGBA',(864,368)); frames[side]=[neutral]; qa[side]=[]
    for i,dx in enumerate(offsets):
        a=source.crop((w*i,0,w*(i+1),source.height)); alpha=a.getchannel('A')
        feet=alpha.crop((0,640,w,724)).point(lambda n:255 if n>200 else 0).getbbox(); bbox=alpha.point(lambda n:255 if n>200 else 0).getbbox()
        # Same factor for both axes and all six poses, align exact foot anchor;
        # only two small x registrations keep entry/return head center still.
        x=round(144-(feet[0]+feet[2])/4); y=round(360-bbox[3]/2)
        r=a.resize((362,362),Image.Resampling.LANCZOS); c=Image.new('RGBA',(288,368)); c.paste(r,(x,y))
        split=326 if i==1 else 210
        upper=Image.new('RGBA',(288,split)); upper.paste(c.crop((0,0,288,split)),(dx,0)); frame=neutral.copy();frame.paste(upper,(0,0))
        assert frame.crop((0,split,288,368)).tobytes()==neutral.crop((0,split,288,368)).tobytes()
        record=info(frame)|{'source_box':[w*i,0,w*(i+1),source.height],'scaled_size':[362,362],'registration':[x,y],'head_registration_x':dx,'neutral_below':split}
        qa[side].append(record);frames[side].append(frame);sheet.paste(frame,(i*288,0))
    frames[side].append(neutral)
    target=ASSETS/'LocalActions'/f'peek-{side}.png';sheet.save(target)
    qa[side+'_atlas_sha256']=hashlib.sha256(target.read_bytes()).hexdigest()
    first,apex,back=qa[side]; sign=-1 if side=='left' else 1
    assert 1<sign*(first['iris_center_x']-qa['neutral']['iris_center_x'])<12
    assert 1<sign*(apex['iris_center_x']-qa['neutral']['iris_center_x'])<12
    assert abs(back['iris_center_x']-qa['neutral']['iris_center_x'])<3
    assert abs(first['head_center_x']-qa['neutral']['head_center_x'])<3
    assert abs(apex['head_center_x']-qa['neutral']['head_center_x'])<8
    assert abs(back['head_center_x']-qa['neutral']['head_center_x'])<3
    print(side, [round(v['iris_center_x']-qa['neutral']['iris_center_x'],2) for v in qa[side]], [round(v['head_center_x']-qa['neutral']['head_center_x'],2) for v in qa[side]])
# Product's WPF DrawingImage geometry at 260px and DPI=1: 530x780 canvas,
# floor(260*530/780)=176 output pixels wide, 288x368 placed at width 176,
# foot anchor centered and image bottom at viewport bottom. Pillow is visual
# inspection only, not claimed WPF pixel-identical.
width=math.floor(260*530/780); height=260; cell_h=round(width*368/288)
durations=[500,115,400,120,500]; qa['preview']={'width_per_side':width,'height':height,'cell_height':cell_h,'durations_ms':durations,'method':'Pillow approximate WPF geometry; durations match production definitions; Windows WPF not executed'}
for name,bg in [('light',(239,240,244,255)),('dark',(33,35,42,255))]:
    playback=[]
    for i in range(5):
        p=Image.new('RGBA',(width*2,height),bg)
        for j,side in enumerate(('left','right')):
            f=frames[side][i].resize((width,cell_h),Image.Resampling.LANCZOS);p.alpha_composite(f,(j*width,height-cell_h))
        playback.append(p.convert('RGB'))
    assert playback[0].tobytes()==playback[-1].tobytes()
    playback[0].save(REV/f'playback-260-{name}.png',save_all=True,append_images=playback[1:],duration=durations,loop=0,disposal=0,blend=0)
    board=Image.new('RGB',(width*5,height*2),bg[:3]);
    for i,p in enumerate(playback):
        for j in range(2):board.paste(p.crop((j*width,0,(j+1)*width,height)),(i*width,j*height))
    board.save(REV/f'compare-260-{name}.jpg',quality=95)
    check=Image.open(REV/f'playback-260-{name}.png'); assert check.n_frames==5
    for i,d in enumerate(durations):check.seek(i);assert check.info['duration']==d
(REV/'qa.json').write_text(json.dumps(qa,ensure_ascii=False,indent=2)+'\n',encoding='utf-8')
