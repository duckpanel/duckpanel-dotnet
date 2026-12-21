#!/bin/sh
set -eu
cd "$(dirname "$0")/.."

./scripts/format-check.sh
./scripts/lint.sh
./scripts/test.sh
./scripts/audit.sh
./scripts/conformance.sh
./scripts/pack-unity.sh
version=$(node -p "require('./unity/io.duckpanel.unity/package.json').version")
tar -xOf "dist/io.duckpanel.unity-$version.tgz" package/Plugins/Duckpanel.dll | cmp - src/Duckpanel/bin/Release/netstandard2.1/Duckpanel.dll
./scripts/unity-test.sh
