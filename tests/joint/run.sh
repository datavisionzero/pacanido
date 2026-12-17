#!/bin/bash
set -euo pipefail
umask 077
if [[ $# != 3 ]]; then
    echo "Usage: $0 SERVER_SRC METASHARE_SRC EDITOR_SRC" >&2
    exit 2
fi
modes=0
for flag in "${NATIVE:-0}" "${ALIAS_UI:-0}" "${MEDIA:-0}" "${PREVIEWS:-0}" "${CONTEXTS:-0}" "${BASELINE_ONLY:-0}" "${SYNTHETIC_ONLY:-0}"; do
    case "$flag" in
        0) ;;
        1) modes=$((modes + 1)) ;;
        *) echo "Use 0 or 1 for mode switches" >&2; exit 2 ;;
    esac
done
case "${LEGACY:-}" in
    "") ;;
    server|share|mac) modes=$((modes + 1)) ;;
    *) echo "LEGACY expects server, share or mac" >&2; exit 2 ;;
esac
if (( modes > 1 )); then echo "Choose one mode per run" >&2; exit 2; fi
here=$(cd "$(dirname "$0")" && pwd)
root=$(mktemp -d /tmp/pacanido-joint.XXXXXXXX)
project="joint-$(openssl rand -hex 10)"
fixture_bundle=""
cleanup() {
    for name in pg s3; do
        docker rm -fv "$project-$name" >/dev/null 2>&1 || true
    done
    if [[ -n ${fixture_bundle:-} ]]; then
        security delete-generic-password -s "$fixture_bundle" >/dev/null 2>&1 || true
        rm -rf "$HOME/Library/Containers/$fixture_bundle/Data" || echo 'Check fixture sandbox cleanup' >&2
    fi
    rm -rf "$root"
}
trap cleanup EXIT
trap 'exit 130' INT TERM
snapshot() {
    local commit
    commit=$(git -C "$2" rev-parse --verify "${3:-HEAD}^{commit}")
    echo "$1 $commit"
    mkdir "$root/$1"
    git -C "$2" archive "$commit" | tar -xf - -C "$root/$1"
}
snapshot server "$1" "${SERVER_REV:-}"
snapshot share "$2" "${METASHARE_REV:-}"
snapshot editor "$3" "${EDITOR_REV:-}"
cd "$root"
unset APP AX EDITOR_DRIVER_BUILD EDITOR_DRIVER_SKIP_BUILD
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
echo '<configuration><packageSources><clear/></packageSources></configuration>' >NuGet.Config
if [[ ${SYNTHETIC_ONLY:-0} == 1 ]]; then
    dotnet test server/tests/Pacanido.Tests -m:1 --disable-build-servers --filter 'FullyQualifiedName~MetashareTests'
    exit 0
fi
if [[ ${BASELINE_ONLY:-0} == 1 ]]; then
    # The upstream fixture creates its own scratch project outside this directory.
    export EDITOR_OFFLINE_BUILD=1 RestoreSources="$root/empty" NuGetAudit=false
    mkdir empty
    if ! python3 editor/Scripts/integration.py server >editor.log 2>&1; then
        echo 'FAIL Editor baseline' >&2
        grep -Eo '[A-Za-z]+Tests?\.swift:[0-9]+|Integration\.swift:[0-9]+' editor.log | sort -u >&2 || true
        grep -Eo "Test [A-Za-z0-9_]+\(\) failed" editor.log >&2 || true
        exit 1
    fi
    grep 'Test run with' editor.log
    grep -F 'Test reviewedStudioSuggestionsExcludeRacesAndKeepUndoAcrossBatches() passed' editor.log
    grep -E 'Test (aliasesAndStudioLogo|studioCreationResumes|studioVerificationRejects|studioNameTaken)[A-Za-z]*\(\) passed' editor.log || true
    grep " skipped" editor.log || true
    exit 0
fi
# Only the disposable test host sets the socket factory. Leave both products untouched.
python3 - <<'PY'
from pathlib import Path
p = Path('share/tests/Metashare.TestHost/Program.cs')
s = p.read_text()
marker = 'var app = MetashareHost.Build(builder);'
assert s.count(marker) == 1
p.write_text(s.replace(marker, """
builder.WebHost.UseSockets(options => options.CreateBoundListenSocket = endpoint =>
    Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.SocketTransportOptions.CreateDefaultBoundListenSocket(
        new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, ((System.Net.IPEndPoint)endpoint).Port)));
""" + marker))
PY
dotnet build server/src/Pacanido -o bin -v:q -m:1 --disable-build-servers
(cd share && dotnet build tests/Metashare.TestHost -o ../host -v:q -m:1 --disable-build-servers)
for dir in share/web share/tests/e2e; do
    npm --prefix "$dir" ci --offline --no-fund --no-audit --loglevel=error
done
(cd share/web && node_modules/.bin/vite build --logLevel error)
cp "$here"/*.mjs share/tests/e2e/
if [[ ${NATIVE:-0} == 1 || ${ALIAS_UI:-0} == 1 || ${LEGACY:-} == mac ]]; then
    bundle="app.pacanido.editor.fixture.$(uuidgen | tr '[:upper:]' '[:lower:]')"
    [[ ! -e "$HOME/Library/Containers/$bundle" ]]
    fixture_bundle=$bundle
    (cd editor && xcodebuild -quiet -project PacanidoEditor.xcodeproj -scheme PacanidoEditor \
        -configuration Debug -destination "platform=macOS,arch=$(uname -m)" -derivedDataPath "$root/app" \
        PRODUCT_BUNDLE_IDENTIFIER="$bundle" build)
    app="$root/app/Build/Products/Debug/pacanido Editor.app"
    [[ $(plutil -extract CFBundleIdentifier raw "$app/Contents/Info.plist") == "$bundle" ]]
    swiftc "$here/native.swift" -o native
    export APP="$app/Contents/MacOS/pacanido Editor" AX="$root/native"
fi
node share/tests/e2e/joint.mjs "$project"
