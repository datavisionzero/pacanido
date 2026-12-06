#!/bin/sh
# The dotnet new template builds against the packed plugin API and packages into an installable plugin.
set -eu
sdk=mcr.microsoft.com/dotnet/sdk:10.0@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir "$work/api" "$work/template" "$work/home"
tar -C src/Pacanido.Plugins.Abstractions --exclude=bin --exclude=obj -cf - . | tar -C "$work/api" -xf -
tar -C plugins/Template --exclude=bin --exclude=obj -cf - . | tar -C "$work/template" -xf -
docker run --rm --user "$(id -u):$(id -g)" -e HOME=/work/home -e DOTNET_CLI_HOME=/work/home -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 -v "$work:/work" -w /work "$sdk" sh -euc '
    dotnet pack api -c Release -o feed >/dev/null
    dotnet new install ./template >/dev/null
    dotnet new pacanido-plugin -n Acme.Lookup --pluginId org.acme.lookup >/dev/null
    dotnet publish Acme.Lookup -c Release -o out --source /work/feed --source https://api.nuget.org/v3/index.json >/dev/null
    test -f out/Acme.Lookup.dll
    test ! -e out/Pacanido.Plugins.Abstractions.dll
    grep -q "\"id\": \"org.acme.lookup\"" out/plugin.json
    grep -q "\"assembly\": \"Acme.Lookup.dll\"" out/plugin.json
    test ! -e Acme.Lookup/README.md
'
echo "Plugin template: generated project builds against the packed plugin API without shipping it."
