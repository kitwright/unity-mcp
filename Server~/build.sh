#!/usr/bin/env bash
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="${1:-$here/bin}"
cd "$here/KitWright.PatchServer"
dotnet restore >/dev/null
dotnet build --no-restore -c Release -o "$out" | grep -E " error |Build succeeded" | sort -u
LC_ALL=C cat *.cs *.csproj | tr -d '\r' | sha256sum | cut -d' ' -f1 > "$out/source.sha"
rm -f "$out"/Microsoft.CodeAnalysis*.dll "$out"/Mono.Cecil.Mdb.dll "$out"/Mono.Cecil.Pdb.dll
