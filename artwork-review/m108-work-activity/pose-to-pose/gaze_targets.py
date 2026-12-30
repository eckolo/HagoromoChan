"""Art-authored pupil/eyelid controls for the registered head layers.
Source iris, pupil and highlight move together. Hand-authored opening masks
clip the shifted iris, newly exposed sclera takes the same eye's white tones.
Scene targets are storyboard cues in base cel coordinates, not optical rays.
"""
from PIL import Image, ImageDraw
import numpy as np
CUES={
 'reach_start':((184,241),'front',(2,2),(1,2),'anticipates sleeve reach'),
 'reach_sleeve':((186,218),'pitch_right',(1,2),(-1,2),'sleeve opening'),
 'extract':((178,221),'pitch_right',(1,2),(-2,2),'emerging scroll'),
 'lift_scroll':((160,228),'pitch_mid',(1,2),(-1,2),'raised roller'),
 'center_scroll':((145,223),'pitch_mid',(1,2),(-1,2),'roller brought to center'),
 'closed_scroll':((150,220),'pitch_mid',(1,2),(-1,2),'closed roller'),
 'half_open':((144,231),'pitch_mid',(1,2),(-2,2),'paper opening'),
 'open_scroll':((145,232),'pitch_mid',(1,2),(-1,2),'open paper'),
 'read_down':((144,232),'pitch_down',(1,0),(-1,0),'paper center'),
 'glance_left_bridge':((126,231),'pitch_down',(-1,1),(-2,1),'eyes lead left across paper'),
 'gaze_left':((105,232),'pitch_left',(-1,1),(-2,2),'left area of paper'),
 'glance_right_bridge':((164,232),'pitch_down',(1,1),(0,1),'eyes lead right across paper'),
 'gaze_right':((177,231),'pitch_down',(2,1),(1,1),'right area of paper'),
 'gaze_up':(None,'pitch_return',(0,0),(0,0),'intentional glance above the scroll'),
 'blink':(None,'pitch_blink',(0,0),(0,0),'closed eyelids, same reading posture'),
 'release_start':((108,222),'pitch_down',(-1,0),(-2,1),'free hand near roller'),
 'release_extend':((124,221),'pitch_down',(0,0),(-2,1),'approaching fingertip'),
 'point':((124,224),'pitch_down',(0,1),(-2,1),'indicated paper area'),
 'think_entry':((125,191),'pitch_mid',(0,1),(-2,1),'hand rising toward chin'),
 'think_apex':(None,'pitch_return',(0,0),(0,0),'deliberate upward thought'),
 'think_return':((142,227),'pitch_mid',(1,2),(-1,2),'attention returns to paper'),
 'brush_reach':((100,232),'pitch_down',(-1,1),(-2,1),'reaching for brush'),
 'brush_lift':((80,184),'pitch_left',(-1,0),(-3,0),'lifted brush'),
 'brush_ready':((120,213),'pitch_mid',(0,2),(-2,2),'brush tip over paper'),
 'brush_touch':((131,220),'pitch_down',(1,1),(-1,1),'brush tip contacts paper'),
 'brush_stroke':((143,222),'pitch_down',(1,1),(-1,1),'brush follows stroke'),
 'spell_raise_bridge':((85,202),'pitch_mid',(-2,1),(-3,2),'free palm begins to rise'),
 'spell_hand':((62,195),'pitch_left',(-2,1),(-3,0),'open palm'),
 'spell_form':((61,177),'pitch_left',(-2,0),(-3,0),'forming glyph'),
 'spell_hold':((60,163),'pitch_left',(-2,-1),(-3,-1),'formed glyph'),
 'spell_disperse':((69,183),'pitch_left',(-2,1),(-3,1),'dispersing glyph / palm'),
}
EYES={
 'front':[
  ([(101,144),(104,139),(111,135),(120,133),(127,136),(132,141),(134,148),(131,153),(126,157),(119,158),(111,155),(105,151)],(120,146,10.5,12)),
  ([(161,139),(164,134),(172,132),(180,135),(185,140),(188,147),(184,153),(178,157),(171,158),(164,155),(160,149)],(172,145,10.5,13))],
 'pitch_mid':[
  ([(105,151),(111,148),(119,146),(129,146),(136,150),(140,155),(138,161),(134,164),(127,165),(119,163),(112,159)],(126,156,11,9.8)),
  ([(162,149),(169,145),(176,145),(184,147),(190,152),(191,157),(187,162),(181,165),(174,165),(166,162),(163,156)],(176,155.5,10.5,10))],
 'pitch_down':[
  ([(105,165),(112,163),(120,161),(128,162),(136,164),(139,168),(136,173),(130,176),(122,176),(115,173),(109,170)],(126,168.8,10,8)),
  ([(164,165),(172,163),(180,162),(186,163),(192,167),(189,172),(184,176),(176,176),(169,174),(165,170)],(175.5,168,10,8))],
 'pitch_left':[
  ([(102,157),(108,155),(115,156),(121,160),(126,165),(125,170),(121,172),(114,172),(108,169),(103,164)],(115,163.5,9,9)),
  ([(151,165),(156,162),(166,161),(174,163),(180,167),(178,174),(172,177),(164,178),(157,175),(152,171)],(162,169,10,9))],
 'pitch_right':[
  ([(126,165),(132,161),(139,159),(147,159),(155,163),(158,168),(154,173),(148,175),(140,175),(132,171)],(145,168,11,9)),
  ([(189,148),(194,144),(200,145),(204,149),(204,155),(200,162),(194,166),(189,165),(186,160),(186,154)],(195,155,8,11))],
}
def aa_mask(size,poly=None,box=None):
    mask=Image.new('L',(size[0]*4,size[1]*4))
    d=ImageDraw.Draw(mask)
    if poly:d.polygon([(round(x*4),round(y*4)) for x,y in poly],fill=255)
    if box:d.ellipse(tuple(round(a*4) for a in box),fill=255)
    return mask.resize(size,Image.Resampling.LANCZOS)
def aim_head(name,head):
    target,key,*rest=CUES[name];left,right,_=rest
    if not any((*left,*right)):return head.copy()
    if key not in EYES:raise ValueError(name)
    src=np.asarray(head.convert('RGBA')).astype(float)
    result=src.copy();size=head.size
    for (poly,(cx,cy,rx,ry)),(dx,dy) in zip(EYES[key],(left,right)):
        opening=np.asarray(aa_mask(size,poly=poly))/255.
        iris=np.asarray(aa_mask(size,box=(cx-rx,cy-ry,cx+rx,cy+ry)))/255.
        alpha=np.minimum(iris,opening)
        rr,gg,bb=src[:,:,:3].transpose(2,0,1)
        valid=(opening>.75)&(iris<.10)&(rr>160)&(gg>150)&(np.abs(rr-gg)<25)&(np.abs(gg-bb)<26)
        top=min(y for x,y in poly);bottom=max(y for x,y in poly)
        samples=[]
        for y in range(top,bottom+1):
            hits=src[(valid)&(np.abs(np.indices(valid.shape)[0]-y)<=2),:3]
            samples.append(np.median(hits,axis=0) if len(hits)>=2 else None)
        known=[i for i,v in enumerate(samples) if v is not None]
        if not known:raise ValueError((name,'no sclera samples'))
        fill=np.zeros_like(src)
        for y in range(top,bottom+1):
            i=y-top; color=np.array([np.interp(i,known,[samples[j][c] for j in known]) for c in range(3)])
            fill[y,:,:3]=color;fill[y,:,3]=255
        result=result*(1-alpha[:,:,None])+fill*alpha[:,:,None]
        tex=np.zeros_like(src);tex[:]=src
        for x in range(max(0,int(cx-rx-1)),min(size[0],int(cx+rx+2))):
            rows=np.where(alpha[:,x]>.70)[0]
            if len(rows):
                first=int(rows[0])
                for y in range(max(0,int(cy-ry-1)),first):
                    if iris[y,x]>.02:
                        tex[y,x,:3]=src[first,x,:3]*.72
                        tex[y,x,3]=255
        shifted=np.roll(tex,(dy,dx),axis=(0,1))
        shifted_mask=np.roll(iris,(dy,dx),axis=(0,1))*opening
        result=result*(1-shifted_mask[:,:,None])+shifted*shifted_mask[:,:,None]
    return Image.fromarray(np.uint8(np.clip(np.rint(result),0,255)),'RGBA')
