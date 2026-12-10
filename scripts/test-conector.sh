#!/bin/zsh
# Conector de ChatGPT de punta a punta contra la función publicada (estudia-mcp), con dos cuentas de prueba y una
# clase inventada (shared/fixtures/cloud-lecture-1.input.json). Nunca toca clases de verdad.
#
#   scripts/test-conector.sh
#
# Las cuentas de prueba entran con un código pedido a la API de administración, sin enviar correos. La clave de
# servicio solo vive en una variable de este proceso. Al acabar se borra lo que subió la prueba.
set -euo pipefail
cd "$(dirname "$0")/.."
REF=xuljtabikqukpsgflmuj
URL="https://$REF.supabase.co"
EMAIL1=prueba1.estudia@example.com
EMAIL2=prueba2.estudia@example.com
PUB="$(grep -o 'sb_publishable_[A-Za-z0-9_]*' Sources/StudyAI/Cloud/CloudClient.swift)"
KEY="$(supabase projects api-keys --project-ref $REF -o json 2>/dev/null \
  | python3 -c "import json,sys; print([k['api_key'] for k in json.load(sys.stdin) if k['name']=='service_role'][0])")"

admin() { curl -s -X POST "$URL/auth/v1/admin/$1" -H "apikey: $KEY" -H "Authorization: Bearer $KEY" \
  -H "Content-Type: application/json" -d "$2"; }
for e in $EMAIL1 $EMAIL2; do admin users "{\"email\":\"$e\",\"email_confirm\":true}" > /dev/null; done
supabase db query --linked "insert into estudia.members (user_id) select id from auth.users
  where email in ('$EMAIL1','$EMAIL2') on conflict do nothing" > /dev/null 2>&1 \
  || { echo "No se pudo dar de alta a las cuentas de prueba: ¿está enlazado el proyecto (supabase link)?"; exit 1; }

token() {
  local otp
  otp="$(admin generate_link "{\"type\":\"magiclink\",\"email\":\"$1\"}" | python3 -c "import json,sys; print(json.load(sys.stdin)['email_otp'])")"
  curl -s -X POST "$URL/auth/v1/verify" -H "apikey: $PUB" -H "Content-Type: application/json" \
    -d "{\"type\":\"email\",\"email\":\"$1\",\"token\":\"$otp\"}" | python3 -c "import json,sys; print(json.load(sys.stdin)['access_token'])"
}

cleanup() {
  supabase db query --linked "delete from estudia.lectures where user_id in (select id from auth.users
    where email in ('$EMAIL1','$EMAIL2')); delete from estudia.subjects where user_id in (select id from auth.users
    where email in ('$EMAIL1','$EMAIL2'))" > /dev/null 2>&1 || echo "Aviso: no se pudieron borrar los datos de prueba"
}
trap cleanup EXIT

URL="$URL" PUB="$PUB" T1="$(token $EMAIL1)" T2="$(token $EMAIL2)" python3 -I scripts/test-conector.py
