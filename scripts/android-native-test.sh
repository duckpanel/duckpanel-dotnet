#!/usr/bin/env bash
# Builds the Android crash handler test with the NDK and runs it on the device named by
# ANDROID_SERIAL. --build-only stops after the build and needs no device.
set -euo pipefail
cd "$(dirname "$0")/.."
ndk=${ANDROID_NDK_HOME:-$HOME/Library/Android/sdk/ndk/27.1.12297006}
clang=
for candidate in "$ndk"/toolchains/llvm/prebuilt/*/bin/clang; do
    [[ -x $candidate ]] && clang=$candidate
done
[[ -n $clang ]] || { echo "no NDK clang under $ndk" >&2; exit 1; }
mkdir -p .cache/android
"$clang" --target=aarch64-linux-android24 -std=c11 -Wall -Wextra -Werror -O2 -fno-omit-frame-pointer \
    -fno-optimize-sibling-calls -fno-delete-null-pointer-checks -mbranch-protection=pac-ret -DDP_TEST \
    -Wl,--export-dynamic native/test/android_test.c native/duckpanel_native.c -ldl -o .cache/android/android_test
[[ ${1:-} == --build-only ]] && { echo "built .cache/android/android_test"; exit 0; }

: "${ANDROID_SERIAL:?set ANDROID_SERIAL to the device to test}"
adb=${ANDROID_HOME:-$HOME/Library/Android/sdk}/platform-tools/adb
[[ -x $adb ]] || adb=adb
[[ $("$adb" -s "$ANDROID_SERIAL" get-state) == device ]] || { echo "$ANDROID_SERIAL is not ready" >&2; exit 1; }
dir=$("$adb" -s "$ANDROID_SERIAL" shell mktemp -d /data/local/tmp/duckpanel.XXXXXX | tr -d '\r')
[[ $dir =~ ^/data/local/tmp/duckpanel\.[A-Za-z0-9]{6}$ ]] || { echo "unexpected directory: $dir" >&2; exit 1; }
cleanup() { "$adb" -s "$ANDROID_SERIAL" shell rm -rf "$dir"; }
trap cleanup EXIT
"$adb" -s "$ANDROID_SERIAL" push .cache/android/android_test "$dir/android_test" >/dev/null
status=0
output=$("$adb" -s "$ANDROID_SERIAL" shell "cd $dir && chmod 700 android_test && ./android_test" | tr -d '\r') || status=$?
printf '%s\n' "$output"
grep -q '^PASS ' <<<"$output" || status=1
grep -q '^FAIL ' <<<"$output" && status=1
exit "$status"
