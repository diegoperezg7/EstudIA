#!/bin/zsh
# Flujo OAuth del conector de ChatGPT de punta a punta (ver scripts/test-oauth.py), con la cuenta de prueba 1 y una
# clase inventada. Registra y borra un cliente OAuth de prueba; al acabar borra lo que subió.
#
#   scripts/test-oauth.sh
#
# La cuenta de prueba entra con un código pedido a la API de administración, sin enviar correos y sin escribirlo en
# ningún sitio. La clave de servicio solo vive en una variable de este proceso.
set -euo pipefail
cd "$(dirname "$0")/.."
REF=xuljtabikqukpsgflmuj
export URL="https://$REF.supabase.co"
EMAIL1=prueba1.estudia@example.com
export PUB="$(grep -o 'sb_publishable_[A-Za-z0-9_]*' Sources/StudyAI/Cloud/CloudClient.swift)"
export KEY="$(supabase projects api-keys --project-ref $REF -o json 2>/dev/null \
  | python3 -c "import json,sys; print([k['api_key'] for k in json.load(sys.stdin) if k['name']=='service_role'][0])")"
export FIXTURE="$PWD/shared/fixtures/cloud-lecture-1.input.json"

admin() { curl -s -X POST "$URL/auth/v1/admin/$1" -H "apikey: $KEY" -H "Authorization: Bearer $KEY" \
  -H "Content-Type: application/json" -d "$2"; }
admin users "{\"email\":\"$EMAIL1\",\"email_confirm\":true}" > /dev/null
supabase db query --linked "insert into estudia.members (user_id) select id from auth.users where email = '$EMAIL1'
  on conflict do nothing" > /dev/null 2>&1 \
  || { echo "No se pudo dar de alta a la cuenta de prueba: ¿está enlazado el proyecto (supabase link)?"; exit 1; }

cleanup() {
  supabase db query --linked "delete from estudia.lectures where user_id in (select id from auth.users where email = '$EMAIL1');
    delete from estudia.subjects where user_id in (select id from auth.users where email = '$EMAIL1')" > /dev/null 2>&1 \
    || echo "Aviso: no se pudieron borrar los datos de prueba"
}
trap cleanup EXIT

export T1="$(admin generate_link "{\"type\":\"magiclink\",\"email\":\"$EMAIL1\"}" \
  | python3 -c "import json,sys; print(json.load(sys.stdin)['email_otp'])" \
  | { read -r otp; curl -s -X POST "$URL/auth/v1/verify" -H "apikey: $PUB" -H "Content-Type: application/json" \
      -d "{\"type\":\"email\",\"email\":\"$EMAIL1\",\"token\":\"$otp\"}"; } \
  | python3 -c "import json,sys; print(json.load(sys.stdin)['access_token'])")"
python3 -I scripts/test-oauth.py
