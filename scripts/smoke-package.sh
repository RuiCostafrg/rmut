#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "Usage: $0 LOCAL_FEED PACKAGE_VERSION" >&2
  exit 2
fi

repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
feed=$(cd -- "$1" && pwd -P)
version=$2
# Some checks print nothing when they fail.
trap 'echo "$0: line $LINENO failed. Exit codes: ${PIPESTATUS[*]}" >&2' ERR
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
work=$(cd -- "$work" && pwd -P)

work_for_dotnet=$work
tool="$work/tools/rmut"
if [[ ${OSTYPE:-} == msys* ]]; then
  # .NET reads NUGET_PACKAGES directly from the environment.
  work_for_dotnet=$(cygpath -am "$work")
  tool="$tool.exe"
fi

fixture="$repo/fixtures/Consumer"
mkdir -p "$work/consumer/Calculator" "$work/consumer/Calculator.Tests"
cp -- "$fixture"/Calculator/*.{cs,csproj} "$work/consumer/Calculator/"
cp -- "$fixture"/Calculator.Tests/*.{cs,csproj} "$work/consumer/Calculator.Tests/"

mkdir "$work/feed"
cp -- "$feed/Rmut.$version.nupkg" "$work/feed/"
cat > "$work/tool.NuGet.Config" <<'EOF_CONFIG'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="smoke-test" value="./feed" />
  </packageSources>
</configuration>
EOF_CONFIG

cd -- "$work/consumer"
NUGET_PACKAGES="$work_for_dotnet/packages" dotnet tool install Rmut --version "$version" \
  --tool-path "$work_for_dotnet/tools" --configfile "$work_for_dotnet/tool.NuGet.Config" --no-http-cache
"$tool" run --project Calculator/Calculator.csproj \
  --test-project Calculator.Tests/Calculator.Tests.csproj --json "$work_for_dotnet/report.json"
"$tool" run --project Calculator/Calculator.csproj \
  --test-project Calculator.Tests/Calculator.Tests.csproj --execution switched \
  --json "$work_for_dotnet/switched.json" | tee "$work/switched.log"
test "$(grep -c '^Switched execution ' "$work/switched.log")" -eq 3
"$tool" run --project Calculator/Calculator.csproj \
  --test-project Calculator.Tests/Calculator.Tests.csproj --execution switched \
  --switched-test-assembly bin/Debug/net10.0/Calculator.Tests.dll --switched-test-host warm \
  --json "$work_for_dotnet/warm.json" | tee "$work/warm.log"
test "$(grep -c '^Switched execution ' "$work/warm.log")" -eq 3
# Other systems may start a new process for each mutant, but must say why.
if [[ $(uname -s) == Linux ]] || ! grep -Eq '^Warm execution (unavailable|refused)' "$work/warm.log"; then
  test "$(grep -Ec '^Warm execution [0-9A-Fa-f]{64}' "$work/warm.log")" -eq 3
fi

"$tool" run --project Calculator/Calculator.csproj \
  --test-project Calculator.Tests/Calculator.Tests.csproj --mutant-build in-memory \
  --json "$work_for_dotnet/in-memory.json" | tee "$work/in-memory.log"
test "$(grep -Ec '^In-memory build [0-9A-Fa-f]{64}' "$work/in-memory.log")" -eq 3
"$tool" run --project Calculator/Calculator.csproj \
  --test-project Calculator.Tests/Calculator.Tests.csproj --mutant-build in-memory --test-host warm \
  --json "$work_for_dotnet/in-memory-warm.json" | tee "$work/in-memory-warm.log"
test "$(grep -Ec '^In-memory build [0-9A-Fa-f]{64}' "$work/in-memory-warm.log")" -eq 3
if [[ $(uname -s) == Linux ]] || ! grep -Eq '^Warm execution (unavailable|refused)' "$work/in-memory-warm.log"; then
  test "$(grep -Ec '^Warm execution [0-9A-Fa-f]{64}' "$work/in-memory-warm.log")" -eq 3
fi

for report in report switched warm in-memory in-memory-warm; do
  jq -S '.mutants |= map(del(.details))' "$work/$report.json" > "$work/$report.normalized"
done
diff -u "$work/report.normalized" "$work/switched.normalized"
diff -u "$work/report.normalized" "$work/warm.normalized"
diff -u "$work/report.normalized" "$work/in-memory.normalized"
diff -u "$work/report.normalized" "$work/in-memory-warm.normalized"

if ! jq -e '
  .baseline.outcome == "passed" and
  ([.mutants[] | [.original, .replacement, .outcome]] | sort) ==
    [["+", "-", "killed"], [">", "<", "survived"], [">", ">=", "survived"]]
' "$work/report.json" >/dev/null; then
  cat "$work/report.json" >&2
  exit 1
fi
echo "Package smoke test passed (one killed mutant and two survivors)."
