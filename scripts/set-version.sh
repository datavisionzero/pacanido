#!/bin/sh
# Replace the release version everywhere it is written out: project file, Compose files,
# scripts, tests and documentation. The running server reads its version from the project file.
# Usage: sh scripts/set-version.sh 0.1.0-rc.10
set -eu
new=${1:?Usage: sh scripts/set-version.sh NEW_VERSION}
old=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Pacanido/Pacanido.csproj)
[ -n "$old" ] || { echo "No <Version> in src/Pacanido/Pacanido.csproj" >&2; exit 1; }
[ "$old" != "$new" ] || { echo "Already at $new"; exit 0; }
escape() { printf '%s' "$1" | sed 's/[.[\*^$/&]/\\&/g'; }
# ACCEPTANCE.md records what was tested for a given candidate and is updated by hand.
git grep -lF -- "$old" -- . ':!ACCEPTANCE.md' ':!*.lock.json' ':!web/package-lock.json' | while IFS= read -r file; do
    sed -i "s/$(escape "$old")/$(escape "$new")/g" "$file"
    echo "updated $file"
done
echo "Version $old -> $new. Review the diff, in particular ACCEPTANCE.md and the SDK compatibility table."
