#!/bin/bash
set -e
p=$1; m=$2; O=/tmp/diag-out; mkdir -p $O; W=$RUNNER_TEMP/w; HERE=$PWD
dotnet build src/Rmut.Cli -c Release --nologo -v q 2>&1 | tail -3
T="dotnet $HERE/src/Rmut.Cli/bin/Release/net10.0/Rmut.Cli.dll"
if [ $p = noda ]; then
  git clone -q https://github.com/nodatime/nodatime.git $W; git -C $W checkout -q 603c8b95ba2502a1f68ff66482124b3f1665ccdf
  A=(--project src/NodaTime/NodaTime.csproj --test-project src/NodaTime.Test/NodaTime.Test.csproj --test-framework net10.0 --mutate-file src/NodaTime/Period.cs)
else
  git clone -q https://github.com/FluentValidation/FluentValidation.git $W; git -C $W checkout -q 5903fa65863ec66dabf10646b9c09b33130a03e8
  git -C $W apply $HERE/benchmarks/patches/fluent-validation.patch
  A=(--project src/FluentValidation/FluentValidation.csproj --test-project src/FluentValidation.Tests/FluentValidation.Tests.csproj --mutate-file src/FluentValidation/DefaultValidatorExtensions.cs)
fi
cd $W; grep -m1 "model name" /proc/cpuinfo; export DOTNET_ROOT=${DOTNET_ROOT:-/usr/share/dotnet}
case $m in mem) B=(--mutant-build method-copies --test-host warm --coverage all);; normal) B=();; esac
s=$(date +%s.%N)
taskset -c 0,1 $T run "${A[@]}" --discovery stryker "${B[@]}" --json $O/$p-$m.json 2>&1 | while IFS= read -r l; do printf '%7.2f %s\n' "$(echo "$(date +%s.%N)-$s" | bc)" "$l"; done > $O/$p-$m.log || true
echo "TOTAL $(echo "$(date +%s.%N)-$s" | bc)"
grep -vE "^ *[0-9.]+ +(at|[0-9]+\)) " $O/$p-$m.log | cut -c1-330 | head -250
python3 -c "
import json,sys
for x in json.load(open(sys.argv[1]))['mutants']: print('OUT',x['id'][:12],x['outcome'],x.get('line'),x.get('original'),x.get('replacement'))" $O/$p-$m.json
