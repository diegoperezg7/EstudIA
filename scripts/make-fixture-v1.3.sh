#!/bin/zsh
# Regenera Tests/Fixtures/library-v1.3: biblioteca ficticia con el esquema de EstudIA 1.3, audio, material
# y expected.json con lo que una versión nueva tiene que encontrar al abrirla. Solo hace falta si cambia el fixture.
set -euo pipefail
cd "$(dirname "$0")/.."
out="$PWD/Tests/Fixtures/library-v1.3"
[[ -e "$out" ]] && { echo "Ya existe $out: bórralo antes si quieres regenerarlo."; exit 1; }
swift run --package-path scripts/fixture-v1.3 -c release FixtureV13 "$out"
# Todo dentro de StudyAI.store: sin -wal ni -shm, para que el fixture sea un solo fichero estable.
sqlite3 "$out/StudyAI.store" "PRAGMA integrity_check; PRAGMA wal_checkpoint(TRUNCATE);" >/dev/null
rm -f "$out/StudyAI.store-wal" "$out/StudyAI.store-shm" # el SQLite de macOS los deja aunque estén vacíos
