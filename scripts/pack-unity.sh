#!/bin/sh
set -eu
cd "$(dirname "$0")/.."

package=unity/io.duckpanel.unity
mkdir -p dist "$package/Plugins/iOS"
cp native/duckpanel_native.c "$package/Plugins/iOS/"
cp native/duckpanel_native.c "$package/Plugins/Android/"
./scripts/build-native.sh
if [ ! -f "$package/Plugins/macOS/libduckpanel.dylib" ]; then
    echo "libduckpanel.dylib missing; pack on macOS with clang" >&2
    exit 1
fi
dotnet build src/Duckpanel -c Release
cp src/Duckpanel/bin/Release/netstandard2.1/Duckpanel.dll "$package/Plugins/"
cd "$package"
npm pack --pack-destination ../../dist
