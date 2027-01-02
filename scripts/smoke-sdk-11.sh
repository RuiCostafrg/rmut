#!/usr/bin/env bash
# Installs the packed tool and runs it on a .NET 11 project, with a `dotnet` that has no other runtime.
set -euo pipefail

if [[ $# -ne 2 ]]; then
  echo "Usage: $0 LOCAL_FEED PACKAGE_VERSION" >&2
  exit 2
fi

repo=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
feed=$(cd -- "$1" && pwd -P)
version=$2
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT

cp -R -- "$repo/fixtures/Consumer" "$work/consumer"
sed -i 's/net10\.0/net11.0/' "$work"/consumer/*/*.csproj
cd -- "$work/consumer"

runtimes=$(dotnet --list-runtimes | awk '$1 == "Microsoft.NETCore.App" { print $2 }')
echo "Runtimes: $runtimes"
if [[ -z "$runtimes" ]] || grep -qv '^11\.' <<< "$runtimes"; then
  echo "This check needs a dotnet that has only .NET 11." >&2
  exit 1
fi

NUGET_PACKAGES="$work/packages" dotnet tool install Rmut --version "$version" --tool-path "$work/tools" \
  --source "$feed" --no-http-cache
run() {
  "$work/tools/rmut" run --project Calculator/Calculator.csproj \
    --test-project Calculator.Tests/Calculator.Tests.csproj "$@" | tee "$work/log"
  grep -Fx 'Mutants: 3. Killed: 1. Survived: 2.' "$work/log"
  # The same mutant must be killed in each mode, not only as many.
  sed -nE 's/^[0-9A-F]{64} //p' "$work/log" | LC_ALL=C sort > "$work/outcomes"
  diff - "$work/outcomes" <<'END'
Calculator/Calculator.cs:5 + → -: Killed
Calculator/Calculator.cs:7 > → <: Survived
Calculator/Calculator.cs:7 > → >=: Survived
END
}
run
run --mutant-build in-memory
test "$(grep -Ec '^In-memory build [0-9A-Fa-f]{64}' "$work/log")" -eq 3
