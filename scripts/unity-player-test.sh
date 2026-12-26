#!/bin/sh
set -eu
case ${TEST_BACKEND-mono} in
    mono|il2cpp) ;;
    *) echo "TEST_BACKEND must be mono or il2cpp" >&2; exit 1 ;;
esac
export TEST_STRIPPING=${TEST_STRIPPING-default}
case $TEST_STRIPPING in
    default|disabled|minimal|low|medium|high) ;;
    *) echo "Invalid TEST_STRIPPING" >&2; exit 1 ;;
esac
cd "$(dirname "$0")/.."
scratch=$(mktemp -d "${TMPDIR:-/tmp}/duckpanel.XXXXXXXX")
trap 'rm -rf "$scratch"' EXIT
trap 'exit 1' INT TERM HUP
./scripts/build-native.sh
dotnet build src/Duckpanel -c Release
cp src/Duckpanel/bin/Release/netstandard2.1/Duckpanel.dll unity/io.duckpanel.unity/Plugins/
assets=$scratch/project/Assets
mkdir -p "$assets/Plugins"
cp unity/PlayerTest/PlayerTest.cs "$assets"
lib=$assets/Plugins/libplayerfault.dylib
xcrun clang -arch arm64 -arch x86_64 -std=c11 -Wall -Wextra -Werror -O2 -fno-omit-frame-pointer \
    -g -c unity/PlayerTest/fault.c -o "$scratch/fault.o"
xcrun clang -arch arm64 -arch x86_64 -dynamiclib -install_name @rpath/libplayerfault.dylib "$scratch/fault.o" -o "$lib"
xcrun dsymutil "$lib" -o "$scratch/fault.dSYM"
export DUCKPANEL_UPLOAD_SYMBOLS=false
unset DUCKPANEL_UPLOAD_TOKEN
python3 -Eu unity/PlayerTest/run.py "$scratch"
