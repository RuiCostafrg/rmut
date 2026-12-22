# usage as split.sh. Starts the compiler server itself once the test project's plan exists, and stops it by signal.
T=Subject.Tests/Subject.Tests.csproj; H="-p:CustomAfterMicrosoftCommonTargets=$1/plan.targets -p:ProvideCommandLineArgs=true"; O=obj/Debug/net10.0
mkdir -p $2; : > $2/server.log
dotnet build $T --nologo -v:q -nodeReuse:false $H -p:RmutPlan=$2 "-t:BuildOnlySettings;Compile" -p:SkipCompilerExecution=true -p:BuildProjectReferences=false & capture=$!
while [ ! -s $2/Subject.Tests.rsp ] && kill -0 $capture 2>/dev/null; do sleep 0.02; done
dotnet exec $3/VBCSCompiler.dll -pipename:$4 > $2/server.log 2>&1 & server=$!
wait $capture || exit 1
(cd Subject; dotnet exec $3/csc.dll /shared:$4 /noconfig @$2/Subject.rsp; mkdir -p $O/ref; cp -p $O/refint/Subject.dll $O/ref/) || exit 1
(cd Subject.Tests; dotnet exec $3/csc.dll /shared:$4 /noconfig @$2/Subject.Tests.rsp) || exit 1
kill $server; wait $server
dotnet build $T --nologo --no-restore -v:q -nodeReuse:false $H -p:RmutCheck=$2 -p:UseSharedCompilation=false
