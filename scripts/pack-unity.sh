#!/bin/sh
set -eu
cd "$(dirname "$0")/.."

package=unity/io.duckpanel.unity
mkdir -p dist "$package/Plugins"
./scripts/build-native.sh
dotnet build src/Duckpanel -c Release
cp src/Duckpanel/bin/Release/netstandard2.1/Duckpanel.dll "$package/Plugins/"
cd "$package"
npm pack --pack-destination ../../dist
