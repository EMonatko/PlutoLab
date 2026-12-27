#!/bin/sh
# usage: scripts/publish-linux.sh linux-x64|linux-arm64
set -e
rid=${1:?usage: publish-linux.sh linux-x64|linux-arm64}
case $rid in linux-x64|linux-arm64) ;; *) echo "unsupported runtime: $rid" >&2; exit 2 ;; esac
root=$(cd "$(dirname "$0")/.." && pwd)
out="$root/artifacts/$rid"
for project in PlutoLab.App PlutoInstrument.Host; do
    dotnet publish "$root/src/$project" -c Release -r "$rid" --self-contained -o "$out"
done
if [ -d "$root/native/$rid" ]; then
    cp "$root/native/$rid/"* "$out/"
    echo "Bundled libiio. Its own dependencies still come from the system."
fi
echo "Target needs: apt install libiio0 libx11-6 libice6 libsm6 libfontconfig1"
