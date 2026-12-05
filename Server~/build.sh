#!/usr/bin/env bash
# Builds the patch server into Server~/bin, where the Editor looks for it.
# The server runs on the dotnet that ships with the Unity Editor (.NET 6) and loads that Editor's Roslyn,
# so the output must not carry its own Microsoft.CodeAnalysis copies. Mono.Cecil.Mdb/Pdb read symbol formats the server never meets (it writes and reads portable PDBs).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="${1:-$here/bin}"
cd "$here/KitWright.PatchServer"
dotnet restore >/dev/null
dotnet build --no-restore -c Release -o "$out" | grep -E " error |Build succeeded" | sort -u
rm -f "$out"/Microsoft.CodeAnalysis*.dll "$out"/Mono.Cecil.Mdb.dll "$out"/Mono.Cecil.Pdb.dll
