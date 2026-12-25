"""A real map.hex with extra (townless) land regions, to test past 511. split_regions.py <in> <out> <new regions> [first|last]
Also writes <out>.json (keys, colours) for kit_regions.py. Each real region keeps the ground nearest its town; the farthest passable ground is cut off into new regions, each one piece.
'first': the new keys sort before every real one, so the map's towns and seas move to high region numbers."""
import sys,heapq,json,struct
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parents[1]/'test512'/'lib'))
import numpy as np, hexmap
src,dst,want,where=sys.argv[1],sys.argv[2],int(sys.argv[3]),(sys.argv[4] if len(sys.argv)>4 else 'first')
m=hexmap.load(src); W,H=m['w'],m['h']; N=W*H; nl=len(m['lists']['land_regions']); names=m['lists']['land_regions']
rec=m['rec'].reshape(N,4).copy(); by=rec.view(np.uint8).reshape(N,16)
reg=((rec[:,0]>>3)&0x1fff).astype(int)-1; imp=(by[:,2]>>3)&1; slot=(by[:,2]>>4).astype(int)-1; terr=by[:,0]&7
c=np.arange(N)%W; r=np.arange(N)//W
D=[[(0,1),(1,0),(1,-1),(0,-1),(-1,-1),(-1,0)],[(0,1),(1,1),(1,0),(0,-1),(-1,0),(-1,1)]]
nb=np.full((N,6),-1)
for d in range(6):
    dx=np.where(c&1,D[1][d][0],D[0][d][0]); dy=np.where(c&1,D[1][d][1],D[0][d][1]); x,y=c+dx,r+dy; ok=(x>=0)&(x<W)&(y>=0)&(y<H)
    nb[ok,d]=(y*W+x)[ok]
nbl=nb.tolist(); np_id=names.index('3k_main_reg_non_playable')
land=(reg>=0)&(reg<nl); print('terr values',np.bincount(terr),'towns',len(set(reg[slot>=0])))
new=np.full(N,-1); added=[]                       # new region number per hex
# 1. non-playable: at most 60 pieces of one kind per region
kind=np.where(imp>0,9,terr); seen=np.zeros(N,bool); comps=[]
for i in np.nonzero(reg==np_id)[0].tolist():
    if seen[i]: continue
    st=[i]; seen[i]=True; q=[]
    while st:
        a=st.pop(); q.append(a)
        for b in nbl[a]:
            if b>=0 and not seen[b] and reg[b]==np_id and kind[b]==kind[a]: seen[b]=True; st.append(b)
    comps.append(q)
comps.sort(key=len,reverse=True); print('non-playable pieces',len(comps))
for k in range(1,(len(comps)-1)//50+1):
    for q in comps[50*k:50*k+50]: new[q]=len(added)
    added.append('np')
# 2. towns' regions
town=slot>=0; dist=np.full(N,10**6); 
def grow(seeds,rg,lab=None):
    from collections import deque
    dq=deque()
    for s in seeds:
        dist[s]=0
        if lab is not None: new[s]=lab
        dq.append(s)
    while dq:
        a=dq.popleft(); d=dist[a]+1
        for b in nbl[a]:
            if b>=0 and reg[b]==rg and dist[b]>d:
                dist[b]=d
                if lab is not None: new[b]=lab
                dq.append(b)
hexes=[np.nonzero(reg==k)[0] for k in range(nl)]; pq=[]
def push(k):
    h=hexes[k]; ok=h[(dist[h]<10**6)&(imp[h]==0)&(terr[h]==0)]
    if len(ok):
        j=ok[np.argmax(dist[ok])]; heapq.heappush(pq,(-int(dist[j]),k,int(j)))
for k in range(nl):
    if k==np_id: continue
    s=hexes[k][town[hexes[k]]]
    if len(s): grow(s.tolist(),k); push(k)
while len(added)<want and pq:
    d,k,j=heapq.heappop(pq)
    if -d<7: break
    grow([j],k,len(added)); added.append(names[k]); push(k)
print('added',len(added),'last distance',-d)
assert not (town&(new>=0)).any()
n=len(added); keys=[('3k_aaa_ext_%04d' if where=='first' else 'zzz_ext_%04d')%i for i in range(n)]
out=np.where(new>=0,new if where=='first' else nl+new, np.where(reg<0,-1,np.where(reg<nl,reg+(n if where=='first' else 0),reg+n)))
rec[:,0]=(rec[:,0]&~np.uint32(0x1fff<<3))|((out+1).astype(np.uint32)<<3)
rng=np.random.default_rng(7); used={tuple(x[:3]) for t in m['tables'] for x in t.tolist()}; cols=[]
while len(cols)<n:
    q=rng.integers(20,236,3).tolist()
    if tuple(q) not in used: used.add(tuple(q)); cols.append(q)
t0=m['tables'][0]; add=np.array([q+[int(t0[0][3])] for q in cols],np.uint8)
lands=keys+names if where=='first' else names+keys
t0=np.vstack([add,t0]) if where=='first' else np.vstack([t0[:nl],add,t0[nl:]])
b=bytearray(struct.pack('<4I',*m['hdr']))
def s(x): e=x.encode(); b.extend(struct.pack('<I',len(e))+e)
s(m['game']); s(m['map'])
for k in hexmap.LIST_NAMES:
    l=lands if k=='land_regions' else m['lists'][k]; b.extend(struct.pack('<I',len(l))); [s(x) for x in l]
for t in (t0,m['tables'][1]): b.extend(struct.pack('<I',len(t))+t.tobytes())
b.extend(struct.pack('<2I',W,H)); b.extend(rec.tobytes()); b.extend(m['trailer'])
open(dst,'wb').write(b)
num=lambda k: int(out[np.nonzero(reg==k)[0][0]])
json.dump(dict(keys=keys,colours=[('%02X%02X%02X'%tuple(q)) for q in cols],parents=added,total=len(lands)+len(m['lists']['sea_regions'])),open(dst+'.json','w'))
sz=np.bincount(new[new>=0]); print('total regions',len(lands)+len(m['lists']['sea_regions']),'new size min/median/max',sz.min(),np.median(sz),sz.max(),'towns past 511:',sum(num(k)>511 for k in range(nl) if town[hexes[k]].any()))
