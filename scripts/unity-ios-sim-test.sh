#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
export TEST_STRIPPING=${TEST_STRIPPING-default}
case $TEST_STRIPPING in
    default|low|medium|high) ;;
    *) echo "FAIL TEST_STRIPPING must be default, low, medium or high" >&2; exit 1 ;;
esac
export DEVELOPER_DIR=/Applications/Xcode.app/Contents/Developer
scratch=$(mktemp -d "${TMPDIR:-/tmp}/duckpanel.XXXXXXXX")
trap 'rm -rf "$scratch"' EXIT
trap 'exit 1' INT TERM HUP
df -g /
[ "$(df -g / | awk 'END {print $4}')" -ge 40 ] || { echo "FAIL disk below 40 GB"; exit 1; }
dotnet build src/Duckpanel -c Release
cp src/Duckpanel/bin/Release/netstandard2.1/Duckpanel.dll unity/io.duckpanel.unity/Plugins/
mkdir -p "$scratch/project/Assets/Plugins/iOS"
cp unity/PlayerTest/PlayerTest.cs "$scratch/project/Assets/"
cp unity/PlayerTest/fault.c "$scratch/project/Assets/Plugins/iOS/"
python3 -EBu unity/PlayerTest/ios.py "$scratch" "$@"
