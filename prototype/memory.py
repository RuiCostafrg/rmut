"""Which processes hold the peak. Sampling slows the run, so its times do not count."""
import json,sys,shutil
from pathlib import Path
R=Path(__file__).resolve().parent.parent; sys.path.insert(0,str(R/'benchmarks'))
import run
S=Path(sys.argv[1]); parent=Path(sys.argv[2])
def label(c):
    t=' '.join(c)
    for k,v in(('proto.dll','emit'),('rmut-testhost','warm host' if '--serve' in t else 'warm driver'),('csc','csc'),('VBCSCompiler','compiler server'),('MSBuild.dll','msbuild node'),('testhost','vstest host'),('vstest.console','vstest console'),('dotnet build','dotnet build'),('dotnet test','dotnet test'),('createdump','createdump')):
        if k in t: return v
    return t[:60]
for n,(mode,stop) in enumerate([('overlap','--stop'),('overlap',''),('serial','--stop'),('overlap','--stop'),('overlap',''),('serial','')]):
    log=S/f'mem{n}.log'; r=run.execute(['bash',str(R/'prototype/whole.sh'),str(S),mode,stop],S,log,900,parent,profile=True)
    (S/'memory.jsonl').rename(S/f'mem{n}.jsonl'); shutil.rmtree(S/f'dlls-{mode}')
    rows=[json.loads(l) for l in open(S/f'mem{n}.jsonl')]
    ph=[(l.split()[1],float(l.split()[2])) for l in log.read_text().splitlines() if l.startswith('phase')]
    print(f"\n== {n} {mode} {stop or 'no stop'} peak {r['peak_memory_bytes']/1e6:.0f} MB elapsed {r['elapsed_seconds']:.0f} s phases",[(a,round(b-ph[0][1])) for a,b in ph])
    # memory.peak is a running maximum, so its last increase dates the peak
    last=next(x for x in rows if x['memory_peak_bytes']==rows[-1]['memory_peak_bytes'])
    print('peak reached at %.1f s'%(last['time']-ph[0][1]))
    for title,x in (('at the peak',last),('largest current',max(rows,key=lambda x:x['memory_current_bytes']))):
        print(' ',title,'%.1f s'%(x['time']-ph[0][1]),'current %.0f MB'%(x['memory_current_bytes']/1e6),{k:round(v/1e6) for k,v in x['charge'].items()},sorted(((round((p['pss_kib'] or 0)/1000),label(p['command'])) for p in x['processes']),reverse=True)[:7])
    for (a,s),(b,e) in zip(ph,ph[1:]):
        w=[x for x in rows if s<=x['time']<e]
        if w: m=max(w,key=lambda x:x['memory_current_bytes']); print('  phase',a,'->',b,'max current %.0f MB'%(m['memory_current_bytes']/1e6),{k:round(v/1e6) for k,v in m['charge'].items()})
    sys.stdout.flush()
