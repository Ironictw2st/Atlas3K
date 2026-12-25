"""kit_regions.py <split map.hex.json> <COPY of the assembly kit> <map name>: adds the new regions to regions / campaign_map_regions
(raw_data/db + EmpireDesignData); can be run again. Never point it at the kit you work with."""
import json,re,sys,uuid
J=json.load(open(sys.argv[1])); M=sys.argv[3]; K=sys.argv[2]+r'\raw_data'
for sub in('db','EmpireDesignData'):
    for t in('regions','campaign_map_regions'):
        p=f'{K}\\{sub}\\{t}.xml'; s=open(p,encoding='utf-8',newline='').read(); nl='\r\n' if '\r\n' in s else '\n'
        recs=[x[0] for x in re.finditer(rf'<{t} record_uuid=.*?</{t}>\r?\n?',s,re.S)]
        for x in recs:
            if '_aaa_ext_' in x or 'zzz_ext_' in x: s=s.replace(x,'')
        T=next(x for x in recs if ('<key>3k_main_reg_non_playable<' in x if t=='regions' else f'>{M}<' in x and '>3k_main_reg_non_playable<' in x)); out=[]
        for k,c in zip(J['keys'],J['colours']):
            x=re.sub(r'record_uuid="[^"]*"',f'record_uuid="{{{uuid.uuid4()}}}"',T,1).replace('3k_main_reg_non_playable',k)
            if t=='regions':
                for ch,v in zip('rgb',(c[0:2],c[2:4],c[4:6])): x=re.sub(rf'<{ch}>\d+</{ch}>',f'<{ch}>{int(v,16)}</{ch}>',x)
            out.append(x.rstrip('\r\n')+nl)
        e=s.rindex('</dataroot>'); open(p,'w',encoding='utf-8',newline='').write(s[:e]+''.join(out)+s[e:]); print(sub,t,len(out))
