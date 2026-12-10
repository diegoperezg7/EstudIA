#!/bin/zsh
# Copia a la nube de punta a punta contra Supabase de verdad (proyecto enlazado con `supabase link`), con la
# biblioteca de prueba Tests/Fixtures/library-v1.3 y dos cuentas de prueba. Nunca usa la biblioteca real.
#
#   scripts/test-nube.sh [ruta/a/StudyAI]      por defecto .build/debug/StudyAI
#
# Crea (si no existen) las cuentas de prueba y las hace miembros de EstudIA. Para entrar pide un código de un solo
# uso con la API de administración, sin enviar ningún correo. La clave de servicio solo vive en una variable de este
# proceso; no se escribe ni se muestra. Al acabar, la prueba quita de la nube lo que subió.
set -euo pipefail
cd "$(dirname "$0")/.."
APP="${1:-.build/debug/StudyAI}"
REF=xuljtabikqukpsgflmuj
URL="https://$REF.supabase.co"
EMAIL1=prueba1.estudia@example.com
EMAIL2=prueba2.estudia@example.com

[[ -x "$APP" ]] || { echo "No existe $APP: compila antes (swift build)"; exit 1; }
KEY="$(supabase projects api-keys --project-ref $REF -o json 2>/dev/null \
  | python3 -c "import json,sys; print([k['api_key'] for k in json.load(sys.stdin) if k['name']=='service_role'][0])")"

admin() { curl -s -X POST "$URL/auth/v1/admin/$1" -H "apikey: $KEY" -H "Authorization: Bearer $KEY" \
  -H "Content-Type: application/json" -d "$2"; }

for e in $EMAIL1 $EMAIL2; do
  admin users "{\"email\":\"$e\",\"email_confirm\":true}" > /dev/null
done
supabase db query --linked "insert into estudia.members (user_id) select id from auth.users
  where email in ('$EMAIL1','$EMAIL2') on conflict do nothing" > /dev/null 2>&1 \
  || { echo "No se pudo dar de alta a las cuentas de prueba: ¿está enlazado el proyecto (supabase link)?"; exit 1; }

code() { admin generate_link "{\"type\":\"magiclink\",\"email\":\"$1\"}" \
  | python3 -c "import json,sys; print(json.load(sys.stdin)['email_otp'])"; }

LIB="$(mktemp -d -t estudia-nube)"
# Al acabar, fuera de la base todo lo de las dos cuentas de prueba (y solo de ellas).
cleanup() {
  rm -rf "$LIB"
  supabase db query --linked "delete from estudia.lectures where user_id in (select id from auth.users
    where email in ('$EMAIL1','$EMAIL2')); delete from estudia.subjects where user_id in (select id from auth.users
    where email in ('$EMAIL1','$EMAIL2'))" > /dev/null 2>&1 || echo "Aviso: no se pudieron borrar los datos de prueba"
}
trap cleanup EXIT
cp -R Tests/Fixtures/library-v1.3/ "$LIB/"
rm -f "$LIB/expected.json"

STUDYAI_STORE_DIR="$LIB" \
STUDYAI_CLOUD_EMAIL=$EMAIL1 STUDYAI_CLOUD_CODE="$(code $EMAIL1)" \
STUDYAI_CLOUD_EMAIL2=$EMAIL2 STUDYAI_CLOUD_CODE2="$(code $EMAIL2)" \
  "$APP" --selftest-cloud
