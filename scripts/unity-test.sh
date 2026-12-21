#!/bin/sh
set -eu
cd "$(dirname "$0")/.."

editor=/Applications/Unity/Hub/Editor/6000.7.1f1/Unity.app/Contents/MacOS/Unity
plugins=unity/io.duckpanel.unity/Plugins
logs=${UNITY_LOG_DIR:-"$PWD/.cache/unity"}
mkdir -p "$plugins" unity/TestProject/Assets "$logs"
dotnet build src/Duckpanel -c Release
cp src/Duckpanel/bin/Release/netstandard2.1/Duckpanel.dll "$plugins/"
results="$logs/results.xml"
log="$logs/editor.log"
rm -f "$results" "$log"
status=0
"$editor" -batchmode -nographics -projectPath "$PWD/unity/TestProject" \
    -runTests -testPlatform EditMode -testResults "$results" -logFile "$log" || status=$?
if [ ! -s "$results" ]; then
    if grep -Eiq 'no valid unity (editor )?license|no valid license|license activation failed' "$log"; then
        echo "SKIP Unity EditMode: Editor licence unavailable (see $log)"
        exit 0
    fi
    tail -60 "$log"
    exit 1
fi
python3 - "$results" <<'PY'
import sys
import xml.etree.ElementTree as ET

run = ET.parse(sys.argv[1]).getroot()
print("Unity EditMode:", run.attrib)
if run.get("result") != "Passed" or int(run.get("passed", 0)) == 0 or int(run.get("failed", 0)):
    sys.exit(1)
PY
exit "$status"
