#!/bin/sh
# Build a plugin project into an installable package: plugin.json at the root and the plugin's
# assemblies beside it. The server provides the plugin API, so its assembly is left out.
# Usage: sh scripts/package-plugin.sh plugins/HashLookup OUTPUT_DIRECTORY
set -eu
project=${1:?Usage: sh scripts/package-plugin.sh PROJECT_DIRECTORY OUTPUT_DIRECTORY}
output=${2:?Usage: sh scripts/package-plugin.sh PROJECT_DIRECTORY OUTPUT_DIRECTORY}
build=$(mktemp -d)
trap 'rm -rf "$build"' EXIT
dotnet publish "$project" -c Release -o "$build/out" >&2
rm -f "$build/out/Pacanido.Plugins.Abstractions.dll" "$build/out/Pacanido.Plugins.Abstractions.xml" "$build/out"/*.pdb
mkdir -p "$output"
python3 - "$build/out" "$output" <<'PY'
import hashlib, json, pathlib, sys, zipfile
root, output = pathlib.Path(sys.argv[1]), pathlib.Path(sys.argv[2])
manifest = json.loads((root / "plugin.json").read_text())
package = output / f"{manifest['id']}-{manifest['version']}.zip"
# Fixed timestamps and order make the package reproducible for the same build output.
with zipfile.ZipFile(package, "w", zipfile.ZIP_DEFLATED) as archive:
    for path in sorted(p for p in root.rglob("*") if p.is_file()):
        info = zipfile.ZipInfo(path.relative_to(root).as_posix(), date_time=(2026, 1, 1, 0, 0, 0))
        info.external_attr = 0o644 << 16
        archive.writestr(info, path.read_bytes(), zipfile.ZIP_DEFLATED)
print(json.dumps({"id": manifest["id"], "version": manifest["version"], "file": package.name,
                  "sha256": hashlib.sha256(package.read_bytes()).hexdigest()}))
PY
