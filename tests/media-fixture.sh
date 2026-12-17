#!/bin/sh
set -eu
# Called only on fresh, disposable acceptance containers before any library exists.
# Keep the real scanner, hashing and analysis. The synthetic media is already
# complete, so backdate its observation time, including replacements and rescans.
# Scheduled runs leave the entire stability interval intact.
[ "${PACANIDO_FAST_FIXTURES:-0}" = 1 ] || exit 0
docker exec -i "$1" python3 - <<'PY'
import sqlite3

with sqlite3.connect("file:/data/pacanido.sqlite?mode=rw", uri=True) as db:
    db.execute("BEGIN IMMEDIATE")
    if db.execute("SELECT EXISTS(SELECT 1 FROM libraries)").fetchone()[0]:
        raise RuntimeError("Expected a fresh acceptance database")
    for event, operation in [("added", "INSERT"), ("changed", "UPDATE OF observed")]:
        db.execute(f"""
            CREATE TRIGGER fixture_{event} AFTER {operation} ON files
            WHEN NEW.observed > unixepoch() - 60
            BEGIN
                UPDATE files SET observed=unixepoch()-60 WHERE id=NEW.id;
            END
        """)
PY
