#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
: "${ANDROID_SERIAL:?set ANDROID_SERIAL to the device to test}"
sdk=${ANDROID_HOME:-$HOME/Library/Android/sdk}
export ADB="$sdk/platform-tools/adb"
[ -x "$ADB" ] || export ADB=adb
ndk=${ANDROID_NDK_HOME:-$sdk/ndk/27.1.12297006}
for bin in "$ndk"/toolchains/llvm/prebuilt/*/bin; do
    if [ -x "$bin/llvm-readelf" ] && [ -x "$bin/llvm-symbolizer" ]; then
        export LLVM_BIN="$bin"
        break
    fi
done
: "${LLVM_BIN:?missing NDK tools}"
scratch=$(mktemp -d "${TMPDIR:-/tmp}/duckpanel.XXXXXXXX")
trap 'rm -rf "$scratch"' EXIT
trap 'exit 1' INT TERM HUP
"$ADB" -s "$ANDROID_SERIAL" shell settings put secure immersive_mode_confirmations confirmed
dotnet build src/Duckpanel -c Release
# Leave out Tests so the probe can use the existing PlayTests friend assembly.
package="$scratch/io.duckpanel.unity"
mkdir "$package"
for part in Editor Runtime Plugins package.json; do
    cp -R "unity/io.duckpanel.unity/$part" "$package/"
done
package="$package/Plugins"
cp src/Duckpanel/bin/Release/netstandard2.1/Duckpanel.dll "$package/"
cp native/duckpanel_native.c "$package/Android/"
assets="$scratch/project/Assets"
mkdir -p "$assets/Plugins/Android"
cp unity/PlayerTest/PlayerTest.cs "$assets/"
echo '{"name":"Duckpanel.Unity.PlayTests","references":["Duckpanel.Unity"]}' > "$assets/PlayerTest.asmdef"
cp unity/PlayerTest/fault.c "$assets/Plugins/Android/"
cat > "$assets/Plugins/Android/Crash.java" <<'JAVA'
package unity.probe;

public final class Crash implements Runnable {
    public void run() { throw new RuntimeException("player probe"); }
}
JAVA
python3 -EBu unity/PlayerTest/android.py "$scratch" "$@"
