#!/usr/bin/env bash
# Requires a disposable migrated database; never run against production.
set -euo pipefail
cd "$(dirname "$0")/.."
if [ "${ASPNETCORE_ENVIRONMENT:-}" != Development ]; then echo "Disposable development DB required"; exit 2; fi
tmp=$(mktemp -d)
trap 'if [ -n "${host_pid:-}" ]; then kill "$host_pid" 2>/dev/null || true; wait "$host_pid" 2>/dev/null || true; fi; rm -rf "$tmp"' EXIT
export Iam__ProtocolTestMode=true Iam__Issuer=https://localhost:7443/ Iam__AllowDevelopmentKeys=true Iam__RegistrationEnabled=true
export Email__DevelopmentPickup=true Email__PickupDirectory="$tmp/mail"
export Bootstrap__LumisCoreSecret="$(openssl rand -hex 32)"
export Bootstrap__AdminEmail="admin-$(openssl rand -hex 6)@example.invalid"
export Bootstrap__AdminPassword="$(openssl rand -hex 24)"
export ASPNETCORE_URLS=https://localhost:7443
export ASPNETCORE_Kestrel__Certificates__Default__Path="$tmp/tls.pfx"
export ASPNETCORE_Kestrel__Certificates__Default__Password="$(openssl rand -hex 24)"
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=localhost -addext 'subjectAltName=DNS:localhost' -keyout "$tmp/tls.key" -out "$tmp/tls.crt" >/dev/null 2>&1
openssl pkcs12 -export -in "$tmp/tls.crt" -inkey "$tmp/tls.key" -out "$tmp/tls.pfx" -passout env:ASPNETCORE_Kestrel__Certificates__Default__Password >/dev/null 2>&1
dotnet run --project src/Heimdall.Host -c Release --no-build --no-launch-profile -- --bootstrap
dotnet run --project src/Heimdall.Host -c Release --no-build --no-launch-profile > "$tmp/host.log" 2>&1 &
host_pid=$!
for i in $(seq 1 45); do
  if curl -fsS --cacert "$tmp/tls.crt" https://localhost:7443/health/ready >/dev/null 2>&1; then break; fi
  sleep 1
done
curl -fsS --cacert "$tmp/tls.crt" https://localhost:7443/health/ready
export TEST_CA="$tmp/tls.crt"
python3 scripts/e2e.py || { tail -n 80 "$tmp/host.log"; exit 1; }
