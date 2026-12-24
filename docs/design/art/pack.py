# pack.py <frames dir> <scenes dir> : frames -> animated WebP with alpha, plus stills
import sys,glob,os
from PIL import Image
F,SC=sys.argv[1:3]; A='/w/page/art'
for s,ms,loop,st in (('burying',50,0,5),('holding',62,0,3),('stashed',56,1,-1),('stuck',66,0,8)):
    fs=sorted(glob.glob(f'{F}/{s}-*.png'))
    if not fs: continue
    im=[]
    for f in fs:
        i=Image.open(f).convert('RGBA').resize((360,277),Image.LANCZOS); a=i.getchannel('A').point(lambda v:0 if v<7 else v); i.putalpha(a); im.append(i)
    d=[ms]*len(im)
    im[0].save(f'{A}/{s}.webp',save_all=True,append_images=im[1:],duration=d,loop=loop,quality=74,alpha_quality=80,method=6,minimize_size=True)
    k=im[st if abs(st)<len(im) else 0]; k.save(f'{A}/{s}-still.webp',quality=82,method=6)
for d,n,o,w in (('tall','hero_day','hero-day',900),('tall','hero_night','hero-night',900),('pan','pan_day','pan-day',1300),('pan','pan_night','pan-night',1300),('wide','hero_day','wide-day',1440),('wide','hero_night','wide-night',1440)):
    p=f'{SC}/{d}/{n}-000.png'
    if os.path.exists(p):
        i=Image.open(p).convert('RGB'); 
        if i.width>w: i=i.resize((w,i.height*w//i.width),Image.LANCZOS)
        i.save(f'{A}/{o}.webp',quality=80,method=6)
os.system(f'ls -la {A}')
