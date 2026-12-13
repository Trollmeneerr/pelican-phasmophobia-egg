#!/bin/bash
# Pelican install script: downloads the server source from GitHub and builds it into /mnt/server/app.
# Runs again on "Reinstall" to update. The access key, certificate, remote-config.json, badges and cloud-code/ stay.
set -euo pipefail

REPO="${GITHUB_REPO:-Trollmeneerr/pelican-phasmophobia-egg}"
BRANCH="${GITHUB_BRANCH:-main}"
SRC=/tmp/phasmo-src

echo "Downloading ${REPO} (${BRANCH})"
rm -rf "$SRC" && mkdir -p "$SRC"
curl -fsSL "https://github.com/${REPO}/archive/refs/heads/${BRANCH}.tar.gz" | tar -xz -C "$SRC" --strip-components=1

echo "Building the server"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
dotnet publish "$SRC/server/PhasmoServer.csproj" -c Release -o "$SRC/out"

rm -rf /mnt/server/app
mkdir -p /mnt/server
mv "$SRC/out" /mnt/server/app
cp "$SRC/remote-config.json" /mnt/server/app/remote-config.json
rm -rf "$SRC"

echo "Installed. The join code is shown in the console after the server starts."
