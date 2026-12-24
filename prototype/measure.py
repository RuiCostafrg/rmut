import json,os,sys,shutil,collections,re
from pathlib import Path
R=Path(__file__).resolve().parent.parent; sys.path.insert(0,str(R/'benchmarks'))
import run
S=Path(sys.argv[1]); parent=Path(sys.argv[2]); st=sys.argv[3]
def stryker(name,cfg):
    d=S/name; d.mkdir(); shutil.copytree(S/'pristine',d/'src'); c=d/'c.json'; c.write_text(json.dumps({'stryker-config':cfg}))
    return run.execute([st,'--config-file',str(c),'--skip-version-check','--output',str(d)],d/'src/test/SmartEnum.UnitTests',S/(name+'.log'),1200,parent)
def proto(mode,stop=''):
    r=run.execute(['bash',str(R/'prototype/whole.sh'),str(S),mode,stop],S,S/f'proto-{mode}{stop}.log',1200,parent)
    print((S/f'proto-{mode}{stop}.log').read_text()[-3000:])
    exp=json.load(open(R/'prototype/outcomes.json')); bad=[]; n=0; w=collections.Counter()
    for l in (S/f'warm-{mode}{stop}.txt').read_text().splitlines():
        m=re.match(r'\+(\d+) ms (\w+) (\{.*)',l)
        if not m or m[2]=='baseline': continue
        o=json.loads(m[3])['outcome']; w[o]+=1; n+=1
        if {'passed':'survived','failed':'killed'}.get(o)!=exp[m[2]]: bad.append((m[2][:8],o,exp[m[2]]))
    ms=sorted(int(x) for x in re.findall(r'^\+(\d+) ms',(S/f'warm-{mode}{stop}.txt').read_text(),re.M))
    print('warm outcomes',dict(w),'checked',n,'different',bad[:10],'median ms',ms[len(ms)//2],'p90',ms[len(ms)*9//10]); return r
matched={"project":"SmartEnum.csproj","reporters":["json"],"configuration":"Debug","concurrency":1,"coverage-analysis":"off","disable-mix-mutants":True,"disable-bail":True,"break-on-initial-test-failure":True,"test-runner":"vstest","target-framework":"net10.0"}
out={}
for name,f in [('proto-overlap',lambda:proto('overlap','--stop')),('stryker-matched',lambda:stryker('m',matched)),('proto-serial',lambda:proto('serial','--stop')),('stryker-default',lambda:stryker('d',{"reporters":["progress","json"]})),('proto-overlap-nostop',lambda:proto('overlap'))]:
    out[name]=f(); print(name,out[name],flush=True); shutil.rmtree(S/'dlls-overlap',ignore_errors=True)
ref=out['stryker-matched']
for k,v in out.items(): print(k,'vs matched',{x:round(v[x]/ref[x],3) for x in('elapsed_seconds','peak_memory_bytes','cpu_seconds')})
