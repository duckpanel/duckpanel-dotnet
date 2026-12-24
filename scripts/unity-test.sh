#!/bin/sh
set -eu
cd "$(dirname "$0")/.."

editor=/Applications/Unity/Hub/Editor/6000.7.1f1/Unity.app/Contents/MacOS/Unity
plugins=unity/io.duckpanel.unity/Plugins
logs=${UNITY_LOG_DIR:-"$PWD/.cache/unity"}
mkdir -p "$plugins/iOS" unity/TestProject/Assets "$logs"
cp native/duckpanel_native.c "$plugins/iOS/"
cp native/duckpanel_native.c "$plugins/Android/"
./scripts/build-native.sh
dotnet build src/Duckpanel -c Release
cp src/Duckpanel/bin/Release/netstandard2.1/Duckpanel.dll "$plugins/"
python3 - "$editor" "$logs" <<'PY'
import re
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from pathlib import Path

editor, logs = sys.argv[1:]
for mode in ("EditMode", "PlayMode"):
    results = Path(logs, mode + ".xml")
    log = Path(logs, mode + ".log")
    results.unlink(missing_ok=True)
    log.unlink(missing_ok=True)
    with subprocess.Popen([
        editor, "-batchmode", *(["-nographics"] if mode == "PlayMode" else []), "-projectPath", str(Path.cwd() / "unity/TestProject"),
        "-runTests", "-testPlatform", mode, "-testResults", str(results), "-logFile", str(log)
    ]) as process:
        try:
            deadline = time.monotonic() + 600
            while process.poll() is None and not results.exists() and time.monotonic() < deadline:
                time.sleep(1)
            timed_out = not results.exists() and process.poll() is None
            if timed_out:
                sys.exit(f"Unity {mode}: timed out waiting for results")
            try:
                status = process.wait(timeout=60)
            except subprocess.TimeoutExpired:
                status = 0
        finally:
            if process.poll() is None:
                print(f"Unity {mode}: killing hung editor pid {process.pid}", flush=True)
                process.kill()

    if not results.exists() or not results.stat().st_size:
        output = log.read_text(errors="replace") if log.exists() else ""
        if re.search(r"no valid unity (editor )?license|no valid license|license activation failed", output, re.I):
            print(f"SKIP Unity {mode}: Editor licence unavailable (see {log})")
            sys.exit(1 if mode == "EditMode" else 0)
        sys.exit("\n".join(output.splitlines()[-60:]) or f"Unity {mode}: missing results")

    run = ET.parse(results).getroot()
    print(f"Unity {mode}:", run.attrib)
    if mode == "EditMode" and run.find(".//test-case[@name='MasksRealPixels'][@result='Passed']") is None:
        sys.exit("Unity EditMode: MasksRealPixels did not pass")
    if status or run.get("result") != "Passed" or not int(run.get("passed", 0)) or int(run.get("failed", 0)):
        sys.exit(1)
PY
