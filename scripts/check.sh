#!/bin/sh
set -eu
cd "$(dirname "$0")/.."

DUCKPANEL_CONTRACT=${DUCKPANEL_CONTRACT:-$PWD/$(./scripts/contract.sh)}
export DUCKPANEL_CONTRACT

./scripts/format-check.sh
./scripts/lint.sh
ndk=${ANDROID_NDK_HOME:-$HOME/Library/Android/sdk/ndk/27.1.12297006}
set -- "$ndk"/toolchains/llvm/prebuilt/*/bin/clang
if [ -x "$1" ]; then
    for target in aarch64-linux-android24 armv7a-linux-androideabi24 x86_64-linux-android24; do
        "$1" --target="$target" -std=c11 -Wall -Wextra -Werror -O2 -fno-omit-frame-pointer \
            -c native/duckpanel_native.c -o /dev/null
    done
    echo "android compile: ok"
else
    echo "SKIP android compile: no NDK"
fi
./scripts/test.sh
./scripts/audit.sh
./scripts/conformance.sh
./scripts/pack-unity.sh
version=$(node -p "require('./unity/io.duckpanel.unity/package.json').version")
tar -xOf "dist/io.duckpanel.unity-$version.tgz" package/Plugins/Duckpanel.dll | cmp - src/Duckpanel/bin/Release/netstandard2.1/Duckpanel.dll
dylib=Plugins/macOS/libduckpanel.dylib
tar -xOf "dist/io.duckpanel.unity-$version.tgz" "package/$dylib" | cmp - "unity/io.duckpanel.unity/$dylib"
tar -xOf "dist/io.duckpanel.unity-$version.tgz" package/Plugins/iOS/duckpanel_native.c | cmp - native/duckpanel_native.c
tar -xOf "dist/io.duckpanel.unity-$version.tgz" package/Plugins/Android/duckpanel_native.c | cmp - native/duckpanel_native.c
archs=$(xcrun lipo -archs "unity/io.duckpanel.unity/$dylib")
for arch in arm64 x86_64; do
    case " $archs " in *" $arch "*) ;; *) exit 1 ;; esac
done
./scripts/unity-test.sh
TEST_BACKEND=mono TEST_STRIPPING=medium TEST_CASES=deliver ./scripts/unity-player-test.sh
if [ -n "${ANDROID_SERIAL:-}" ] && [ "${TEST_UNITY_ANDROID:-}" = 1 ]; then
    ./scripts/unity-android-test.sh
else
    echo "SKIP Unity Android: set TEST_UNITY_ANDROID=1 and ANDROID_SERIAL"
fi
