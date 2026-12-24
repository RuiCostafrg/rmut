#!/bin/bash
# One end-to-end prototype run: original build and test, then emit and warm runs (at the same time, or one after the other).
set -eu
S=$1 MODE=$2 STOP=$3; W=$S/smart; T=$W/test/SmartEnum.UnitTests; export RMUT_DLLS=$S/dlls-$MODE; mkdir -p "$RMUT_DLLS"
t() { echo "phase $1 $(date +%s.%N)"; }
t start; find "$W" -name bin -o -name obj | xargs rm -rf
dotnet build "$T/SmartEnum.UnitTests.csproj" --nologo --disable-build-servers -v:detailed > "$S/build.log"; t built
dotnet test "$T/SmartEnum.UnitTests.csproj" --no-build --no-restore > "$S/baseline.log"; t tested
python3 - "$S" <<'P'
import sys; S=sys.argv[1]
line=[l.strip() for l in open(S+'/build.log') if '/out:obj' in l and 'Ardalis' in l][0]
open(S+'/args.rsp','w').write(line.split(' /noconfig ',1)[1])
P
emit() { dotnet "$S/emit/proto.dll" "$S/args.rsp" "$W/src/SmartEnum" "$W" "$S/mutants.json" "$RMUT_DLLS" | cut -c1-500; t emitted; }
if [ "$MODE" = overlap ]; then emit & else emit; fi
dotnet "$S/host/rmut-testhost.dll" "$T/bin/Debug/net10.0/SmartEnum.UnitTests.dll" RMUT_M $(cat "$S/ids.txt") $STOP > "$S/warm-$MODE$STOP.txt" 2>&1; t ran
wait; tail -1 "$S/warm-$MODE$STOP.txt"
