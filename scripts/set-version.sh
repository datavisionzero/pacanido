#!/bin/sh
# Replace the server release version in the files that carry it: project file, Compose files,
# release scripts, test harness image tags, the Kotlin device workflow and documentation.
# The running server reads its version from the project file. Plugin manifests and the plugin
# catalog, SDK and package versions, unit test data, past release notes and ACCEPTANCE.md are left alone.
# Usage: sh scripts/set-version.sh 0.1.0-rc.11
set -eu
new=${1:?Usage: sh scripts/set-version.sh NEW_VERSION}
old=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Pacanido/Pacanido.csproj)
[ -n "$old" ] || { echo "No <Version> in src/Pacanido/Pacanido.csproj" >&2; exit 1; }
[ "$old" != "$new" ] || { echo "Already at $new"; exit 0; }
tmp=$(mktemp)
trap 'rm -f "$tmp"' EXIT
git ls-files -- src/Pacanido/Pacanido.csproj README.md sdk/README.md 'docs/*.md' 'compose*.yaml' \
    scripts/package-pilot.sh scripts/package-arm64.sh 'tests/*.sh' .github/workflows/kotlin-sdk.yml \
    ':(exclude)docs/releases/**' |
while IFS= read -r file; do
    # Match the version as a whole token: 0.1.0-rc.1 must not match inside 0.1.0-rc.10 or 10.1.0-rc.1.
    awk -v old="$old" -v new="$new" -v file="$file" '
        function part(c) { return c ~ /[0-9A-Za-z+]/ }
        {
            rest = $0; out = ""
            while ((i = index(rest, old)) > 0) {
                before = i > 1 ? substr(rest, i - 1, 1) : substr(out, length(out), 1)
                after = substr(rest, i + length(old), 2)
                whole = before !~ /[0-9.]/ && (before == "v" || !part(before)) && !part(substr(after, 1, 1)) &&
                    !(after ~ (old ~ /-/ ? "^[.]" : "^[.-]") && part(substr(after, 2, 1)))
                out = out substr(rest, 1, i - 1) (whole ? new : old)
                rest = substr(rest, i + length(old))
            }
            if (out rest != $0) printf "%s:%d: %s\n", file, NR, out rest > "/dev/stderr"
            print out rest
        }' "$file" > "$tmp"
    cmp -s "$tmp" "$file" || cat "$tmp" > "$file"
done
echo "Version $old -> $new. Review the diff, in particular ACCEPTANCE.md, the SDK compatibility table, PLUGINS.md and plugins/." >&2
