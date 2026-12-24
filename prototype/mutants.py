import json,subprocess,sys,glob,collections,os
S,B=sys.argv[1:3]; W=S+'/smart/'
rec={i:dict(outcome=o) for i,o in json.load(open(os.path.dirname(os.path.abspath(__file__))+'/outcomes.json')).items()}
ms={}
def run(sel):
    p=subprocess.Popen([B],stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding='utf-8')
    paths=sorted(x for x in glob.glob(W+'src/SmartEnum/**/*.cs',recursive=True) if '/obj/' not in x and '/bin/' not in x)
    src=[dict(path=os.path.relpath(x,W),content=open(x,encoding='utf-8-sig',newline='').read(),activeContent=None) for x in paths]
    files=None; kind={}; unknown=0
    raw={'killed':'testFailed','survived':'passed'}
    def rep(o): p.stdin.write(json.dumps(o)+'\n'); p.stdin.flush()
    for l in p.stdout:
        r=json.loads(l); c=r['command']
        if c=='baseline': rep(dict(result=dict(outcome='passed',details=None),deferred=False))
        elif c=='sources': rep(dict(result=dict(outcome='passed',details=None),paths=src,selector=sel,switchedCache=False,switchedWorkers=1,strykerDiscovery=True))
        elif c=='prepare': files=r['files']; rep(True)
        elif c in('evaluate','evaluateSwitched'):
            i=r['id']; m=rec.get(i); unknown+=m is None; kind[i]=c
            o=(m or {}).get('outcome','survived'); ms[i]=dict(index=r.get('index'),src=r.get('mutatedSource')); rep(dict(outcome=raw.get(o,o),details=None))
        elif c=='finish': rpt=r['report']; break
        elif c!='log': raise SystemExit(l[:300])
    return rpt,kind,files,unknown,src
rpt,kind,files,unk,src=run(None)
print('mutants',len(rpt['mutants']),'unknown ids',unk,'files instrumented',files and len(files))
c=collections.Counter((kind.get(m['id'],'skipped'),m['outcome']) for m in rpt['mutants']); 
for k,v in sorted(c.items()): print(k,v)
json.dump([dict(id=m['id'],path=src[ms[m['id']]['index']]['path'],line=m['line'],original=m['original'],replacement=m['replacement'],offset=m['offset'],outcome=m['outcome'],src=ms[m['id']]['src']) for m in rpt['mutants'] if m['id'] in ms],open(S+'/mutants.json','w'))
open(S+'/ids.txt','w').write('\n'.join(['baseline']+[m['id'] for m in rpt['mutants'] if m['id'] in ms and m['outcome']!='buildFailed']))
