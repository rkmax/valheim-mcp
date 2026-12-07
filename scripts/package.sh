#!/usr/bin/env bash
# Build ValheimMCP in Release and assemble a Thunderstore-ready zip in dist/.
#
# Run this locally — compiling requires Valheim's managed assemblies (referenced
# from your Steam install via the .csproj), which are NOT redistributable and so
# are not available on a stock CI runner.
#
# The version is read from the .csproj <Version> (the single source of truth) and
# injected into the packaged manifest.json, so you only ever bump it in one place.
set -euo pipefail

command -v zip >/dev/null || { echo "error: zip is required" >&2; exit 1; }

cd "$(dirname "$0")/.."
ROOT="$(pwd)"

CSPROJ="ValheimMCP.csproj"
VERSION="$(sed -n 's|.*<Version>\([^<]*\)</Version>.*|\1|p' "${CSPROJ}" | head -1)"
if [[ -z "${VERSION}" ]]; then
  echo "error: could not read <Version> from ${CSPROJ}" >&2
  exit 1
fi
echo "Packaging ValheimMCP v${VERSION}"

# 1. Build Release into out/ so the build never deploys into a game install
#    (the .csproj default OutputPath points into your BepInEx plugins dir).
dotnet build ${CSPROJ} -c Release -p:OutputPath="${ROOT}/out/"
DLL="${ROOT}/out/ValheimMCP.dll"
if [[ ! -f "${DLL}" ]]; then
  echo "error: could not locate built ValheimMCP.dll in out/" >&2
  exit 1
fi
echo "Using DLL: ${DLL}"

# 2. Assemble the Thunderstore package layout in a staging dir.
STAGE="$(mktemp -d)"
trap 'rm -rf "${STAGE}"' EXIT
cp Thunderstore/icon.png README.md CHANGELOG.md LICENSE "${STAGE}/"
# Sync the manifest's version_number to the .csproj <Version> as we stage it.
sed -E "s/(\"version_number\"[[:space:]]*:[[:space:]]*\")[^\"]*\"/\1${VERSION}\"/" \
  Thunderstore/manifest.json > "${STAGE}/manifest.json"
mkdir -p "${STAGE}/plugins/ValheimMCP"
cp "${DLL}" "${STAGE}/plugins/ValheimMCP/"

# 3. Zip it.
mkdir -p dist
OUT="${ROOT}/dist/ValheimMCP-v${VERSION}.zip"
rm -f "${OUT}"
( cd "${STAGE}" && zip -r -q "${OUT}" . )
echo "Wrote ${OUT}"
