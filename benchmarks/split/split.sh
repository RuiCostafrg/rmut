# usage: split.sh <targets dir> <plan dir> <roslyn bincore> <pipe>; run in the workspace root
set -e
T=Subject.Tests/Subject.Tests.csproj; H="-p:CustomAfterMicrosoftCommonTargets=$1/plan.targets -p:ProvideCommandLineArgs=true"; O=obj/Debug/net10.0
mkdir -p $2
dotnet build $T --nologo -v:q -nodeReuse:false $H -p:RmutPlan=$2 "-t:BuildOnlySettings;Compile" -p:SkipCompilerExecution=true -p:BuildProjectReferences=false
(cd Subject; dotnet exec $3/csc.dll /shared:$4 /noconfig @$2/Subject.rsp; mkdir -p $O/ref; cp -p $O/refint/Subject.dll $O/ref/)
(cd Subject.Tests; dotnet exec $3/csc.dll /shared:$4 /noconfig @$2/Subject.Tests.rsp)
dotnet exec $3/VBCSCompiler.dll -pipename:$4 -shutdown
dotnet build $T --nologo --no-restore -v:q -nodeReuse:false $H -p:RmutCheck=$2 -p:UseSharedCompilation=false
