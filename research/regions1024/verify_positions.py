"""verify_positions.py <map.hex> <state.txt>: compare what the game says with the map.
state.txt is written from the game's Lua, one line per character and region (tab separated):
  C  logical x  logical y  region name or -  is_at_sea  has_military_force
  R  settlement x  settlement y  region name  owner  adjacent region names (comma separated)"""
import os,sys;sys.path.insert(0,os.path.join(os.path.dirname(os.path.abspath(__file__)),'..','test512','lib'))
import numpy as np,hexmap
m=hexmap.load(sys.argv[1]);W,H=m['w'],m['h'];N=W*H;L=m['lists'];land=L['land_regions'];print({k:len(v) for k,v in L.items() if hasattr(v,'__len__')})
sea=next((v for k,v in L.items() if 'sea' in k),[])
rec=m['rec'].reshape(N,4);reg=((rec[:,0]>>3)&0x1fff).astype(int)-1
al=list(land)+list(sea);idx={k:i for i,k in enumerate(al)}
rows=[l.rstrip('\n').split('\t') for l in open(sys.argv[2],encoding='utf8')]
C=[r for r in rows if r[0]=='C'];R=[r for r in rows if r[0]=='R']
def at(x,y,f): 
    y=H-1-y if f else y
    return reg[y*W+x] if 0<=x<W and 0<=y<H else -1
for f in(0,1):
    print('flip',f,'towns ok',sum(al[at(int(r[1]),int(r[2]),f)]==r[3] for r in R),len(R))
f=max((0,1),key=lambda f:sum(al[at(int(r[1]),int(r[2]),f)]==r[3] for r in R))
ok=bad=hi=ext=nr=0;ex=[]
for r in C:
    x,y=int(r[1]),int(r[2])
    if x<0 or y<0 or (x==0 and y==0): continue
    g=al[at(x,y,f)]
    if r[3]=='-':
        nr+=1
        if g.startswith('3k_aaa') or idx[g]>=len(land): ext+=1
        else: ex.append((x,y,g,r[3:]))
    elif r[3]==g: ok+=1;hi+=idx[g]>=511
    else: bad+=1;ex.append((x,y,g,r[3:]))
print('characters: region right',ok,'(slot>=511:',hi,') wrong',bad,'| no region',nr,'explained by townless/sea',ext);print(ex[:8])
# adjacency from the map
A={}
c=np.arange(N)%W;rr=np.arange(N)//W
import itertools
for dx,dy in((1,0),(0,1),(1,1),(1,-1)):
    par=[0,1] if dy in(1,-1) and dx else [0,1]
    x,y=c+dx,rr+dy;o=(x<W)&(y>=0)&(y<H);j=(y*W+x)[o];i=np.arange(N)[o];k=reg[i]!=reg[j]
    for a,b in set(zip(reg[i][k].tolist(),reg[j][k].tolist())): A.setdefault(a,set()).add(b);A.setdefault(b,set()).add(a)
g=w=0
for r in R:
    for k in filter(None,r[5].split(',')):
        if idx[k] in A.get(idx[r[3]],()): g+=1
        else: w+=1
print('adjacent pairs that touch on the map',g,'not touching',w)
