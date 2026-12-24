#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $(uname) == Darwin ]] || { echo "SKIP native build requires macOS"; exit 0; }
plugin=unity/io.duckpanel.unity/Plugins/macOS
lib=libduckpanel.dylib
mkdir -p .cache/native "$plugin"
xcrun clang -arch arm64 -arch x86_64 -std=c11 -Wall -Wextra -Werror -O2 -fno-omit-frame-pointer \
    -g -dynamiclib -install_name "@rpath/$lib" native/duckpanel_native.c -o ".cache/native/$lib"
xcrun strip -x -o "$plugin/$lib" ".cache/native/$lib"
archs=$(xcrun lipo -archs "$plugin/$lib")
echo "$lib $archs"
[[ " $archs " == *" arm64 "* && " $archs " == *" x86_64 "* ]]
