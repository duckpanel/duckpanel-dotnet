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
dylib=Plugins/macOS/libduckpanel.dylib
tar -xOf "dist/io.duckpanel.unity-$version.tgz" "package/$dylib" | cmp - "unity/io.duckpanel.unity/$dylib"
tar -xOf "dist/io.duckpanel.unity-$version.tgz" package/Plugins/iOS/duckpanel_native.c | cmp - native/duckpanel_native.c
archs=$(xcrun lipo -archs "unity/io.duckpanel.unity/$dylib")
for arch in arm64 x86_64; do
    case " $archs " in *" $arch "*) ;; *) exit 1 ;; esac
done
./scripts/unity-test.sh
TEST_BACKEND=mono TEST_STRIPPING=medium TEST_CASES=deliver ./scripts/unity-player-test.sh
