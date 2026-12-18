#!/bin/sh
set -eu
CFG=$(docker inspect --format '{{range .Mounts}}{{if eq .Destination "/config"}}{{.Source}}{{end}}{{end}}' jellyfin)
[ -n "$CFG" ] || { echo "Jellyfin config mount not found"; exit 1; }
OLD="$CFG/plugins/RTÉ Live TV_0.1.0.2"
NEW="$CFG/plugins/RTÉ Live TV_0.1.0.3"
BACKUP="$CFG/rte-backup-$(date +%Y%m%d-%H%M%S)"
[ -f "$OLD/meta.json" ] || { echo "Expected 0.1.0.2 folder missing: $OLD"; exit 1; }
[ ! -e "$NEW" ] && [ ! -e "$BACKUP" ] || { echo "Target or backup already exists"; exit 1; }
TMP=$(mktemp -d "$CFG/rte-stage.XXXXXX")
curl -fsSL https://raw.githubusercontent.com/gwilsonmail/jellyfin-rte-live-tv/main/rte-live-tv-jellyfin-12-0.1.0.3.zip -o "$TMP/plugin.zip"
echo "bb3e4b929fd42f19c4d08a61669005ef  $TMP/plugin.zip" | md5sum -c -
mkdir "$TMP/plugin"
docker run --rm --network none --pull=never -v "$TMP:/work" alpine:latest sh -ec 'unzip -q /work/plugin.zip -d /work/plugin'
[ -f "$TMP/plugin/Jellyfin.Plugin.RteLiveTv.dll" ] || { echo "Plugin DLL missing"; exit 1; }
docker stop jellyfin
trap 'if [ ! -d "$NEW" ] && [ -d "$BACKUP" ]; then mv "$BACKUP" "$OLD"; fi; docker start jellyfin' EXIT
mv "$OLD" "$BACKUP"
mv "$TMP/plugin" "$NEW"
echo "RTÉ 0.1.0.3 installed. Previous version backed up to $BACKUP"
