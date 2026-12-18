#!/usr/bin/env bash
# Run in a new scratch directory with the pair-01/rmut evidence directory as $1.
set -euo pipefail
probe=$(cd "$(dirname "$0")" && pwd)
test "$(dotnet --version)" = 10.0.404
test ! -e source
manifest="$probe/../workloads.json"
revision=$(jq -r '.["smart-enum-matched-incremental"].revision' "$manifest")
git clone --quiet https://github.com/ardalis/SmartEnum.git source
git -C source checkout --quiet --detach "$revision"
git -C source apply "$probe/../patches/smart-enum.patch" "$probe/../patches/smart-enum-production-edit.patch"
cat >capture.targets <<'XML'
<Project>
  <Target Name="CaptureProbe" AfterTargets="CoreCompile" Condition="'$(MSBuildProjectName)' == 'SmartEnum'">
    <WriteLinesToFile File="$(MSBuildThisFileDirectory)arguments.rsp" Lines="@(CscCommandLineArgs)" Overwrite="true" />
  </Target>
</Project>
XML
dotnet build source/src/SmartEnum/SmartEnum.csproj -c Debug -p:ProvideCommandLineArgs=true \
    -p:CustomAfterMicrosoftCommonTargets="$PWD/capture.targets" -p:UseSharedCompilation=false
cp source/src/SmartEnum/obj/Debug/net10.0/refint/Ardalis.SmartEnum.dll baseline.dll
dotnet build "$probe/probe.csproj" -c Release -p:UseSharedCompilation=false
python3 "$probe/compare.py" "$1" "$DOTNET_ROOT/sdk/10.0.404/Roslyn/bincore/csc.dll"
dotnet "$probe/bin/Release/net10.0/probe.dll"
dotnet "$probe/bin/Release/net10.0/probe.dll" --method
dotnet "$probe/bin/Release/net10.0/probe.dll" --lanes
dotnet "$probe/bin/Release/net10.0/probe.dll" --delta
dotnet "$probe/bin/Release/net10.0/probe.dll" --lane-emit
dotnet "$probe/bin/Release/net10.0/probe.dll" --delta-reference
dotnet "$probe/bin/Release/net10.0/probe.dll" --analyzer-cost
dotnet "$probe/bin/Release/net10.0/probe.dll" --file-delta
