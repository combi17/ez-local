import sys
from PIL import Image, ImageDraw
out = sys.argv[1]
S=1024
im=Image.new('RGBA',(S,S),(0,0,0,0)); d=ImageDraw.Draw(im)
d.rounded_rectangle([32,32,S-32,S-32],radius=220,fill=(28,27,25,255),outline=(54,51,46,255),width=20)
o=(217,119,87,255); w=104; r=w/2
def seg(a,b):
    d.line([a,b],fill=o,width=w)
    for x,y in (a,b): d.ellipse([x-r,y-r,x+r,y+r],fill=o)
top,mid,bot=300,512,724
# E
L,R=232,452
seg((L,top),(L,bot)); seg((L,top),(R,top)); seg((L,mid),(R-40,mid)); seg((L,bot),(R,bot))
# Z
zl,zr=572,792
seg((zl,top),(zr,top)); seg((zr,top),(zl,bot)); seg((zl,bot),(zr,bot))
big=im.resize((256,256),Image.LANCZOS)
big.save(out+'/app.png')
big.save(out+'/app.ico',sizes=[(16,16),(20,20),(24,24),(32,32),(40,40),(48,48),(64,64),(128,128),(256,256)])
im.resize((32,32),Image.LANCZOS).resize((128,128),Image.NEAREST).save(out+'/app-32-preview.png')
