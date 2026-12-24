#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
[[ $(uname) == Darwin ]] || { echo "SKIP native tests require macOS"; exit 0; }
mkdir -p .cache/native
flags=(-arch arm64 -arch x86_64 -std=c11 -Wall -Wextra -Werror -O2 -fno-omit-frame-pointer -g -DDP_TEST)
xcrun clang "${flags[@]}" -dynamiclib -install_name @loader_path/libtest.dylib native/duckpanel_native.c -o .cache/native/libtest.dylib
xcrun clang "${flags[@]}" native/test/native_test.c .cache/native/libtest.dylib -o .cache/native/native_test
status=0
for cpu in arm64 x86_64; do
    if ! arch -"$cpu" /usr/bin/true 2>/dev/null; then
        echo "SKIP $cpu unavailable"
        continue
    fi
    echo "$cpu"
    arch -"$cpu" .cache/native/native_test || status=1
done
exit "$status"
