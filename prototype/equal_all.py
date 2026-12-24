"""Compare emitted files with clean MSBuild builds, and every other file of the test output with the original build."""
import json,subprocess,sys,hashlib,shutil,re,os,collections
from pathlib import Path
R=Path(__file__).resolve().parent; S=Path(sys.argv[1]); W=S/'smart'; T=W/'test/SmartEnum.UnitTests'; P=W/'src/SmartEnum'
N='Ardalis.SmartEnum'; out=T/'bin/Debug/net10.0'; obj=P/'obj/Debug/net10.0'
h=lambda p:hashlib.sha256(p.read_bytes()).hexdigest() if p.is_file() else None
def build():
    for d in(P,T):
        for x in('bin','obj'): shutil.rmtree(d/x,ignore_errors=True)
    r=subprocess.run(['dotnet','build',str(T/'SmartEnum.UnitTests.csproj'),'--nologo','--disable-build-servers','-v:detailed'],cwd=T,capture_output=True,text=True)
    return r.returncode,r.stdout
def tree(): return {str(f.relative_to(out)):h(f) for f in out.rglob('*') if f.is_file()}
code,log=build(); assert code==0,log[-2000:]
line=[l.strip() for l in log.splitlines() if '/out:obj' in l and N in l][0]; (S/'args.rsp').write_text(line.split(' /noconfig ',1)[1])
base=tree(); code,_=build(); again=tree(); print('two original builds, files that differ:',[k for k in base if base[k]!=again.get(k)])
os.environ['KEEP']=str(S/'keep'); print(subprocess.run(['dotnet',str(S/'emit/proto.dll'),str(S/'args.rsp'),str(P),str(W),str(S/'mutants.json'),str(S/'dlls')],capture_output=True,text=True).stdout[:4000],flush=True)
def kind(m):
    s=m['src']; o=m['original']; t=m['replacement']
    k='statement removed' if t==';' else 'block removed' if o.startswith('{') else 'string' if t in('""','$""') or o in('""',) else 'bool literal' if o in('true','false') else 'negation' if ('!('in t or 'is not' in t or 'is not' in o or o.startswith('!')) else 'operator '+o if len(o)<=2 else 'member '+o if re.fullmatch(r'\w+',o) else 'other'
    before=s[:m['offset']]; decl=re.findall(r'^\s*(public|private|protected|internal)\b[^\n;=]*',before,re.M)
    return k,(decl[-1] if decl else 'none')
ok=[m for m in json.load(open(S/'mutants.json')) if m['outcome']!='buildFailed']
groups=collections.defaultdict(list)
for m in ok: groups[kind(m)].append(m)
print('kinds',len(groups)); pick=[]; i=0
# The first run covered the first 34 kinds in alphabetical order. This one takes the kinds it missed, then more of the common ones.
late=[g for g in sorted(groups)[34:]]; print('late kinds',late)
for g in late: pick+=[(g,m) for m in groups[g][::max(1,len(groups[g])//4)][:4]]
pick+=[(('REJECTED',''),m) for m in json.load(open(S/'mutants.json')) if m['outcome']=='buildFailed'][2:]
good=0; seen=set(); vis=collections.Counter()
for g,m in pick:
    if m['id'] in seen: continue
    seen.add(m['id']); f=W/m['path']; old=f.read_bytes(); f.write_bytes(m['src'].encode())
    try: code,log=build()
    finally: f.write_bytes(old)
    if g[0]=='REJECTED': print(m['path'],m['line'],'rejected by MSBuild:',code!=0); continue
    i=m['id']; now=tree(); res=dict(built=code==0,dll=h(obj/f'{N}.dll')==h(S/'dlls'/f'{i}.dll'),pdb=h(obj/f'{N}.pdb')==h(S/'keep'/f'{i}.pdb'),ref=h(obj/f'refint/{N}.dll')==h(S/'keep'/f'{i}.ref'),beside_tests=now.get(f'{N}.dll')==h(S/'dlls'/f'{i}.dll'))
    other=[k for k in base.keys()|now.keys() if base.get(k)!=now.get(k) and k not in(f'{N}.dll',f'{N}.pdb')]
    all_ok=all(res.values()) and not other; good+=all_ok; vis[g[1]]+=1
    print('OK ' if all_ok else 'BAD',g,m['path'].split('/')[-1],m['line'],'' if all_ok else (res,other),flush=True)
print('identical',good,'of',sum(vis.values()),'by member visibility',dict(vis))
