import sys,json,subprocess,shutil,hashlib,os
S,mode=sys.argv[1:]; W=S+'/smart/'; D=W+'src/SmartEnum/'; O=D+'obj/Debug/net10.0/Ardalis.SmartEnum.dll'; B=W+'test/SmartEnum.UnitTests/bin/Debug/net10.0/Ardalis.SmartEnum.dll'
P=json.load(open(S+'/pick.json')); h=lambda p:hashlib.sha256(open(p,'rb').read()).hexdigest()
if mode=='msbuild': P=P[:3]
r=subprocess.run(['dotnet','--version'],capture_output=True,text=True).stdout.strip()
csc=f'{os.environ['DOTNET_ROOT']}/sdk/{r}/Roslyn/bincore/csc.dll'; keep=open(O,'rb').read()
for m in P:
    f=W+m['path']; old=open(f,'rb').read()
    try:
        open(f,'wb').write(m['src'].encode())
        c=['dotnet',csc,'/noconfig','@'+S+'/args.rsp'] if mode=='csc' else ['dotnet','build',W+'test/SmartEnum.UnitTests/SmartEnum.UnitTests.csproj','--no-restore','--nologo','-v:q','-p:UseSharedCompilation=false']
        x=subprocess.run(c,cwd=D,capture_output=True,text=True)
        print(mode,m['path'].split('/')[-1],m['line'],'exit',x.returncode,'identical',h(O)==h(f"{S}/dlls/{m['id']}.dll"),'' if mode=='csc' else 'copy beside tests identical '+str(h(B)==h(O)),flush=True)
        if x.returncode: print(x.stdout[-300:])
    finally: open(f,'wb').write(old)
open(O,'wb').write(keep)
