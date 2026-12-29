#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p .qualitylab
REPORT=.qualitylab/summary.tsv
printf 'step\tresult\tseconds\n' > "$REPORT"
step() {
  local name="$1"; shift
  local start=$SECONDS
  printf '\n== %s ==\n' "$name"
  if "$@" 2>&1 | tee ".qualitylab/$name.log"; then
    printf '%s\tPASS\t%s\n' "$name" "$((SECONDS-start))" >> "$REPORT"
  else
    printf '%s\tFAIL\t%s\n' "$name" "$((SECONDS-start))" >> "$REPORT"
    exit 1
  fi
}
step restore dotnet restore tests/Heimdall.Tests/Heimdall.Tests.csproj --disable-parallel -m:1
step build dotnet build tests/Heimdall.Tests/Heimdall.Tests.csproj -m:1 -c Release --no-restore -warnaserror:NU1903,NU1904
step unit dotnet test tests/Heimdall.Tests/Heimdall.Tests.csproj -m:1 -c Release --no-build --logger "trx;LogFileName=unit.trx" --results-directory "$(pwd)/.qualitylab"
step scan dotnet list src/Heimdall.Host package --vulnerable --include-transitive
if grep -Ei '\|(.*High|.*Critical)|[[:space:]](High|Critical)[[:space:]]+https://' .qualitylab/scan.log; then
  printf 'vulnerability-gate\tFAIL\t0\n' >> "$REPORT"; exit 1
fi
step migration dotnet run --project src/Heimdall.Host -c Release --no-build --no-launch-profile -- --migrate
step e2e bash scripts/e2e.sh
cat "$REPORT"
