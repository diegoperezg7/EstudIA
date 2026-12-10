#!/bin/zsh
# Prueba de aislamiento de EstudIA contra el proyecto enlazado (supabase link), sin dejar nada en la base:
# todo va dentro de una transacción que termina en ROLLBACK.
#
#   scripts/test-supabase.sh            prueba sobre el esquema ya aplicado
#   scripts/test-supabase.sh --dry-run  aplica también las migraciones dentro de la transacción (para probarlas
#                                       antes de `supabase db push`); al terminar no queda nada aplicado
set -euo pipefail
cd "$(dirname "$0")/.."
sql="$(mktemp -t estudia-test).sql"
trap 'rm -f "$sql"' EXIT
{
  echo "begin;"
  [[ "${1:-}" == "--dry-run" ]] && cat supabase/migrations/*_estudia_*.sql
  cat supabase/tests/aislamiento.sql
  echo "rollback;"
} > "$sql"
out="$(supabase db query --linked -f "$sql" 2>&1 | grep -v -e 'new version' -e 'recommend updating' -e 'Initialising login role')" || true
if print -r -- "$out" | grep -q 'AISLAMIENTO OK'; then
  echo "AISLAMIENTO OK"
else
  print -r -- "$out"
  exit 1
fi
