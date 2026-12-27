#!/usr/bin/env bash
set -euo pipefail
umask 077
target="${1:-deploy/keys}"
mkdir -p "$target"
read -r -s -p "Nova senha longa para PFX: " PFX_PASSWORD; printf '\n'
if [ "${#PFX_PASSWORD}" -lt 20 ]; then echo 'Senha deve ter ao menos 20 caracteres.'; exit 1; fi
export PFX_PASSWORD
for role in signing encryption protection; do
  if [ -e "$target/$role.pfx" ]; then echo "Arquivo existe; não vou sobrescrever: $role"; exit 1; fi
done
for role in signing encryption protection; do
  openssl req -x509 -newkey rsa:3072 -sha256 -days 365 -nodes -subj "/CN=Heimdall $role" \
    -keyout "$target/$role.pem" -out "$target/$role.crt" \
    -addext 'keyUsage=digitalSignature,keyEncipherment' >/dev/null 2>&1
  openssl pkcs12 -export -inkey "$target/$role.pem" -in "$target/$role.crt" -out "$target/$role.pfx" -passout env:PFX_PASSWORD
  openssl base64 -A -in "$target/$role.pfx" -out "$target/$role.pfx.b64"
  rm "$target/$role.pem"
done
echo "Certificados gravados em $target. Não copie segredos para o chat."
