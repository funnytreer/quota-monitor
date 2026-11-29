#!/bin/bash
set -euo pipefail

# Create a signed-bundle-preserving image, or check a previously uploaded one.
mode=${1:?expected create or verify}
app=${2:?expected QuotaMonitor.app}
image=${3:?expected DMG path}
widget=Contents/PlugIns/QuotaWidget.appex
verify_app() {
    codesign --verify --strict "$1/$widget"
    codesign --verify --deep --strict "$1"
}

verify_app "$app"
scratch=$(mktemp -d "${TMPDIR:-/tmp}/quota-disk.XXXXXXXX")
mountpoint="$scratch/mounted"
mounted=false
cleanup() {
    if [[ "$mounted" == true ]]; then
        hdiutil detach "$mountpoint" || return
    fi
    rm -rf "$scratch"
}
trap cleanup EXIT

case "$mode" in
    create)
        volume="$scratch/volume"
        mkdir "$volume"
        ditto --norsrc --noextattr --noqtn "$app" "$volume/QuotaMonitor.app"
        verify_app "$volume/QuotaMonitor.app"
        ln -s /Applications "$volume/Applications"
        target="$scratch/QuotaMonitor.dmg"
        hdiutil create -fs APFS -volname '额度监控器' -srcfolder "$volume" -format UDZO "$target"
        ;;
    verify)
        target="$image"
        ;;
    *)
        exit 2
        ;;
esac

hdiutil verify "$target"
mkdir "$mountpoint"
hdiutil attach -readonly -nobrowse -noautoopen -mountpoint "$mountpoint" "$target"
mounted=true
[[ -L "$mountpoint/Applications" && "$(readlink "$mountpoint/Applications")" == /Applications ]]
diff -qr "$app/Contents" "$mountpoint/QuotaMonitor.app/Contents"
verify_app "$mountpoint/QuotaMonitor.app"
hdiutil detach "$mountpoint"
mounted=false
if [[ "$mode" == create ]]; then
    mv "$target" "$image"
fi
