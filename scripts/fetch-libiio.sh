#!/bin/sh
# usage: scripts/fetch-libiio.sh linux-x64|linux-arm64   (needs podman or docker)
# Extracts libiio.so.0 and its license notice from Ubuntu 24.04 packages into native/<rid>.
set -e
rid=${1:?usage: fetch-libiio.sh linux-x64|linux-arm64}
case $rid in
    linux-x64) arch=amd64 ;;
    linux-arm64) arch=arm64 ;;
    *) echo "unsupported runtime: $rid" >&2; exit 2 ;;
esac
root=$(cd "$(dirname "$0")/.." && { pwd -W 2>/dev/null || pwd; })
engine=$(command -v podman || command -v docker)
mkdir -p "$root/native/$rid"
MSYS_NO_PATHCONV=1 "$engine" run --rm --platform linux/amd64 -v "$root/native/$rid:/out" docker.io/library/ubuntu:24.04 bash -c "
    set -e
    if [ $arch = arm64 ]; then
        dpkg --add-architecture arm64
        sed -i '/^Types:/a Architectures: amd64' /etc/apt/sources.list.d/ubuntu.sources
        printf 'Types: deb\nURIs: http://ports.ubuntu.com/ubuntu-ports\nSuites: noble noble-updates\nComponents: main universe\nArchitectures: arm64\nSigned-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg\n' > /etc/apt/sources.list.d/ports.sources
    fi
    apt-get update -qq
    cd /tmp && apt-get download -qq libiio0:$arch && dpkg-deb -x libiio0_*.deb x
    cp -L x/usr/lib/*-linux-gnu/libiio.so.0 /out/
    cp x/usr/share/doc/libiio0/copyright /out/libiio-copyright.txt
"
ls "$root/native/$rid"
