#!/bin/zsh
# Inspecciona una biblioteca de EstudIA sin modificarla: esquema, recuentos y ficheros.
# Trabaja sobre una copia temporal (clonada, no ocupa disco) y no escribe nada en la biblioteca.
#
#   scripts/inspect-library.sh                      la del usuario actual (~/Library/Application Support/StudyAI)
#   scripts/inspect-library.sh /ruta/a/StudyAI      otra carpeta
#
# Sirve para revisar el Mac de Ana antes de instalar una versión nueva: si su base de datos tiene columnas que la
# versión nueva no conoce (por ejemplo de una build de la rama fix/copia-primera-version), avisa.
# Las clases no se imprimen: solo recuentos.
set -euo pipefail
lib="${1:-$HOME/Library/Application Support/StudyAI}"
store="$lib/StudyAI.store"
[[ -f "$store" ]] || { echo "No hay biblioteca en $lib"; exit 1; }
if pgrep -x StudyAI >/dev/null; then
  echo "EstudIA está abierto. Ciérralo antes, para que la copia sea consistente."; exit 1
fi

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
for f in "$store" "$store-wal" "$store-shm"; do [[ -f "$f" ]] && cp -c "$f" "$tmp/"; done
db="$tmp/StudyAI.store"
q() { sqlite3 "$db" "$1"; }

echo "Biblioteca: $lib"
echo "Integridad: $(q 'PRAGMA integrity_check;')"
echo
echo "Clases:              $(q 'SELECT count(*) FROM ZLECTURE;')"
echo "  con resumen:       $(q "SELECT count(*) FROM ZLECTURE WHERE ZSUMMARY IS NOT NULL AND ZSUMMARY != '';")"
echo "  resumen editado:   $(q 'SELECT count(*) FROM ZLECTURE WHERE ZSUMMARYEDITED = 1;')"
echo "  con notas propias: $(q "SELECT count(*) FROM ZLECTURE WHERE ZUSERNOTES != '';")"
echo "  con audio anotado: $(q 'SELECT count(*) FROM ZLECTURE WHERE ZAUDIOFILE IS NOT NULL;' 2>/dev/null || echo 'sin columna (anterior a 1.3)')"
echo "  grabando ahora:    $(q "SELECT count(*) FROM ZLECTURE WHERE ZSTATUSRAW = 'recording';")"
echo "Asignaturas:         $(q 'SELECT count(*) FROM ZSUBJECT;')"
echo "Segmentos:           $(q 'SELECT count(*) FROM ZTRANSCRIPTSEGMENT;')  (cortes: $(q 'SELECT count(*) FROM ZTRANSCRIPTSEGMENT WHERE ZISGAP = 1;'))"
echo "Materiales:          $(q 'SELECT count(*) FROM ZMATERIAL;')"
echo

# Columnas de una clase en la 1.3. Cualquier otra es de una versión que no ha llegado a main.
known=(Z_PK Z_ENT Z_OPT ZSUBJECT ZDURATION ZCREATEDAT ZTITLE ZSTATUSRAW ZSUMMARY ZNOTESMARKDOWN ZREVIEWQUESTIONS
       ZPROCESSINGERROR ZUSERNOTES ZLANGUAGERAW ZLIVEDRAFT ZSUMMARYEDITED ZAUDIOFILE ZUUID)
extra=()
for col in $(q "SELECT name FROM pragma_table_info('ZLECTURE');"); do
  (( ${known[(Ie)$col]} )) || extra+=("$col")
done
if (( ${#extra} )); then
  echo "AVISO: columnas que la versión nueva no conoce en ZLECTURE: ${extra[*]}"
  echo "       Sus datos se perderían al abrir con ella. No instalar hasta revisarlo."
  for col in $extra; do echo "       $col con datos: $(q "SELECT count(*) FROM ZLECTURE WHERE $col IS NOT NULL;")"; done
else
  echo "Esquema de clases: conocido (1.3 o posterior)."
fi
echo

files() { [[ -d "$1" ]] && find "$1" -type f | wc -l | tr -d ' ' || echo 0; }
size() { [[ -d "$1" ]] && du -sh "$1" | cut -f1 || echo 0; }
echo "Audio/:      $(files "$lib/Audio") ficheros, $(size "$lib/Audio")"
echo "Materiales/: $(files "$lib/Materiales") ficheros, $(size "$lib/Materiales")"
echo "Copias/:     $(ls "$lib/Copias" 2>/dev/null | tr '\n' ',' | sed 's/,$//')"
missing=0
for f in $(q 'SELECT ZAUDIOFILE FROM ZLECTURE WHERE ZAUDIOFILE IS NOT NULL;' 2>/dev/null); do
  [[ -f "$lib/Audio/$f" ]] || missing=$((missing + 1))
done
echo "Clases con audio anotado sin fichero: $missing (normal si la clase no llegó a recibir sonido)"
