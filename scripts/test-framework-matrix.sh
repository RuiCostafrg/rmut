#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 5 ]]; then
  echo "Usage: $0 LOCAL_FEED PACKAGE_VERSION MSTEST|XUNIT|NUNIT SDK_VERSION ARTIFACT_DIRECTORY" >&2
  exit 2
fi

repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
feed=$(cd -- "$1" && pwd -P)
version=$2
framework=$3
sdk=$4
case "$framework" in MSTEST|XUNIT|NUNIT) ;; *) exit 2 ;; esac
case "$sdk" in 10.0.*|11.0.*) ;; *) exit 2 ;; esac
target="net${sdk%%.*}.0"
runner=${RMUT_MATRIX_RUNNER:-direct}
case "$runner" in direct|assembly) ;; *) exit 2 ;; esac

mkdir -p -- "$5"
artifacts=$(cd -- "$5" && pwd -P)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
work=$(cd -- "$work" && pwd -P)

cp -R -- "$repo/fixtures/FrameworkMatrix" "$work/consumer"
# The pin applies to both the input and temporary copies. Keep it outside the
# workspace for the direct-console case so the workspace SDK override guard stays active.
mkdir "$work/tmp" "$work/consumer/.git"
export TMPDIR="$work/tmp"
sdk_pin="$work/global.json"
if [[ "$runner" == assembly ]]; then
  sdk_pin="$work/consumer/global.json"
fi
cd -- "$work/consumer"
jq -n --arg sdk "$sdk" '{sdk: {version: $sdk, rollForward: "disable", allowPrerelease: true}}' > "$sdk_pin"
cat > Directory.Build.props <<PROPS
<Project>
  <PropertyGroup>
    <TargetFramework>$target</TargetFramework>
    <MatrixFramework>$framework</MatrixFramework>
  </PropertyGroup>
</Project>
PROPS
test "$(dotnet --version)" = "$sdk"
export NUGET_PACKAGES="$work/packages"
ln -s -- "$feed" "$work/feed"
cat > "$work/tool-nuget.config" <<'CONFIG'
<configuration>
  <packageSources>
    <clear />
    <add key="matrix" value="./feed" />
  </packageSources>
</configuration>
CONFIG
dotnet tool install Rmut --version "$version" --tool-path "$work/tools" \
  --configfile "$work/tool-nuget.config" --no-http-cache
printf 'Rmut %s\n' "$version" > "$artifacts/rmut-package-version.txt"
dotnet --info | tee "$artifacts/dotnet-info.txt"
dotnet msbuild Calculator.Tests/Calculator.Tests.csproj -nologo -getItem:PackageReference |
  jq -r '.Items.PackageReference[] | "\(.Identity) \(.Version)"' |
  tee "$artifacts/package-versions.txt"

status=0
for mode in off on; do
  collector=()
  if [[ "$mode" == on ]]; then
    collector=(--collect 'XPlat Code Coverage')
  fi
  if ! "$work/tools/rmut" run --project Calculator/Calculator.csproj \
    --test-project Calculator.Tests/Calculator.Tests.csproj --execution switched-incremental --switched-workers 2 \
    --switched-test-assembly "bin/Debug/$target/Calculator.Tests.dll" \
    --baseline-results "$artifacts/$mode" --json "$artifacts/$mode.json" \
    "${collector[@]}" 2>&1 | tee "$artifacts/$mode.log"; then
    status=1
  fi

done
if ((status)); then
  exit "$status"
fi

python3 "$repo/scripts/verify-framework-matrix.py" "$artifacts" "$framework" "$target" "$sdk" "$runner" \
  | tee "$artifacts/verified.txt"
