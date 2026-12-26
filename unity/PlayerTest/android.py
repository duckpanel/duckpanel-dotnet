import contextlib
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import threading
import time
import traceback
from http.server import HTTPServer
from urllib.parse import parse_qs, urlsplit
import zipfile

import run
from run import bundle, events, root

token = "test-token"
apk = root / "probe.apk"
llvm = Path(os.environ["LLVM_BIN"])
game = "libil2cpp.so"
uploads = []


def failure(item):
    print("FAIL", item, traceback.format_exc().replace(token, "[redacted]"), flush=True)


class Fake(run.Ingest):
    def do_GET(self):
        self.send_response(404)
        self.end_headers()

    def do_PUT(self):
        url = urlsplit(self.path)
        if self.headers.get("Authorization") != "Bearer " + token:
            return self.send_error(403)
        if url.path.startswith("/v1/releases/"):
            self.rfile.read(int(self.headers["Content-Length"]))
            self.send_response(201)
            return self.end_headers()
        if url.path != "/v1/symbols":
            return self.send_error(403)
        params = parse_qs(url.query)
        body = bytearray()
        if self.headers.get("Transfer-Encoding") == "chunked":
            while True:
                size = int(self.rfile.readline(), 16)
                body.extend(self.rfile.read(size))
                assert self.rfile.read(2) == b"\r\n"
                if not size:
                    break
        else:
            body = self.rfile.read(int(self.headers["Content-Length"]))
        digest = hashlib.sha256(gzip.decompress(body)).hexdigest()
        uploads.append((params["name"][0], params["fingerprint"][0], digest))
        self.send_response(202)
        self.end_headers()


def cache():
    path = Path.home() / ".gradle/caches"
    return subprocess.check_output(["du", "-sk", path], text=True).split()[0] if path.exists() else "0"


def build():
    free = shutil.disk_usage(root).free >> 30
    print("INFO disk", free, "GiB free")
    assert free >= 40, "disk below 40 GiB"
    uploads.clear()
    print("INFO gradle before", cache(), "KiB")
    started = time.time_ns()
    # run.build prints the editor log tail on failure. Redact it before echoing.
    output = io.StringIO()
    try:
        with contextlib.redirect_stdout(output):
            run.build(apk, "-buildTarget", "Android")
    finally:
        print(f"INFO build {(time.time_ns()-started)/1e9:.1f}s gradle after {cache()} KiB")
        if output.getvalue():
            print(output.getvalue().replace(token, "[redacted]"))
    return started


def build_id(path):
    notes = subprocess.check_output([llvm / "llvm-readelf", "-n", path], text=True)
    match = re.search(r"Build ID:\s*([0-9a-f]+)", notes)
    assert match, f"missing build id in {path.name}"
    return match[1]


def verify_symbols(started, previous, directory, rebuild):
    archives = sorted(root.glob("*.symbols.zip"))
    log = (root / "build.log").read_text(errors="replace")
    if rebuild:
        print(f"INFO rebuild start_ns={started} apk_mtime_ns={apk.stat().st_mtime_ns}")
        for archive in archives:
            print(f"INFO rebuild {archive.name} mtime_ns={archive.stat().st_mtime_ns}")
        lines = log.replace(token, "[redacted]").splitlines()
        context = {j for i, line in enumerate(lines) if "symbols" in line.lower()
                   for j in range(max(0, i - 1), min(len(lines), i + 2))}
        for j in sorted(context):
            print(f"INFO rebuild log {j+1} {lines[j]}")

    libraries = (game, "libunity.so")
    with zipfile.ZipFile(apk) as player:
        apk_ids = {name: build_id(Path(player.extract("lib/arm64-v8a/" + name, directory)))
                   for name in libraries}

    expected = []
    found = {}
    for archive in archives:
        with zipfile.ZipFile(archive) as files:
            found = {}
            for entry in files.namelist():
                if not entry.endswith((".so.dbg", ".so.sym", ".so")):
                    continue
                assert entry.startswith("arm64-v8a/"), entry
                path = Path(files.extract(entry, directory))
                name = re.sub(r"\.(dbg|sym)$", "", path.name)
                found[name] = build_id(path)
                digest = hashlib.sha256(path.read_bytes()).hexdigest()
                expected.append((name, digest, digest))
            if rebuild:
                for name, actual in apk_ids.items():
                    print(f"INFO rebuild {archive.name} {name} zip={found.get(name)} "
                          f"apk={actual} match={found.get(name) == actual}")

    assert "no symbols.zip" not in log, "post-build missed symbols.zip"
    for file in root.rglob("*.log"):
        assert token.encode() not in file.read_bytes(), f"token in {file.name}"
    archive, = archives
    stamp = archive.stat().st_mtime_ns
    print("INFO sizes APK", apk.stat().st_size, "symbols.zip", archive.stat().st_size, "bytes")
    # Unity reuses symbols.zip on an unchanged rebuild; there the ids below must match the new APK instead.
    assert rebuild or (stamp >= started and stamp > previous), "stale symbols.zip"
    assert all(found.get(name) == actual for name, actual in apk_ids.items()), (found, apk_ids)
    # Exact payload equality also proves that the uploaded ELF has the zip's build id.
    assert sorted(uploads) == sorted(expected), (uploads, expected)
    return found


def adb(*args, allow_missing=False):
    command = [os.environ["ADB"], "-s", os.environ["ANDROID_SERIAL"], *args]
    serial = os.environ["ANDROID_SERIAL"]
    if args == ("wait-for-device",) and ":" in serial:
        # A restarted adb server forgets a device attached with `adb connect`; attach it again.
        subprocess.run([os.environ["ADB"], "connect", serial], capture_output=True, timeout=30)
    for attempt in range(2):
        result = subprocess.run(command, capture_output=True, text=True, errors="replace", timeout=90)
        if (attempt or not result.returncode or args == ("wait-for-device",)
                or not re.search(r"device(?: \S+)? not found", result.stderr, re.I)):
            break
        adb("wait-for-device")
    assert token not in result.stdout + result.stderr, "token in device log"
    if result.returncode and not (allow_missing and result.returncode == 1 and not result.stderr):
        raise RuntimeError((args, result.stdout[-300:], result.stderr[-300:]))
    return result.stdout.strip()


def wait_for(probe, label):
    deadline = time.monotonic() + 45
    while time.monotonic() < deadline:
        value = probe()
        if value:
            return value
        time.sleep(0.03)
    raise TimeoutError(label)


def launch(case, previous="", death=None):
    marker = str(time.time_ns())
    command = ["shell", "am", "start", "-n", bundle + "/com.unity3d.player.UnityPlayerGameActivity",
               "-e", "probe", case, "-e", "endpoint", endpoint, "-e", "launch", marker,
               "-e", "previous", previous or "none"]
    if death:
        print(f"INFO quick relaunch {(time.monotonic()-death)*1000:.1f} ms")
    adb(*command)

    def ready():
        log = adb("logcat", "-d", "-s", "Unity")
        return re.search("READY " + marker + " lookup=(True|False)", log)

    lookup = wait_for(ready, "READY " + case)[1]
    if case == "disabled" or previous:
        assert lookup == ("False" if case == "disabled" else "True"), (case, lookup)
    if case == "disabled":
        print("INFO disabled lookup=" + lookup)
    return marker


def finish(marker):
    wait_for(lambda: "DONE " + marker in adb("logcat", "-d", "-s", "Unity"), "flush")
    adb("shell", "am", "force-stop", bundle)
    wait_for(stopped, "force-stop")


def stopped():
    return not adb("shell", "pidof", bundle, allow_missing=True)


def print_frames(case, report):
    names = set()
    for i, frame in enumerate(report["$frames"]):
        name = report["$modules"][frame["module"]]["name"]
        if frame["in_app"]:
            names.add(name)
        print(f"INFO {case} frame {i} module={name} in_app={frame['in_app']} addr={frame['addr']}")
    print(f"INFO {case} in_app set={sorted(names)}")


def errors(case, launches=1):
    batch = [json.loads(line) for line in events.read_text().splitlines()]
    reports = [e["props"] for e in batch if e["event"] == "$error"]
    for report in reports:
        if report["$mechanism"] == "signal":
            print_frames(case, report)
    assert sum(e["event"] == "ready" for e in batch) == launches, "missing or duplicate ready event"
    return reports


def native(case, report, api):
    frames, modules = report["$frames"], report["$modules"]
    # AndroidRecord only emits addresses. Named system frames require debuggerd.
    tombstone = any(f.get("function") for f in frames)
    detail = f"{'tombstone' if tombstone else 'handler'} frames={len(frames)}"
    if api < 31 or case != "quick":
        assert tombstone == (api >= 31 and case != "fallback"), detail
    if case != "bypass":
        assert report["$screen_name"] == "Probe"
        assert any(c["message"] == "ready" for c in report["$trail"]), report["$trail"]
    if api >= 31 and not tombstone:
        assert frames and modules[frames[0]["module"]]["name"] == game
        return detail
    # Below API 31 our handler's walk of a worker thread stops at the thread start (3 frames).
    assert len(frames) >= (3 if api < 31 and case == "worker" else 5), detail
    for module in modules:
        name = module["name"]
        assert "/" not in name and int(module["base"], 16) < 2**39, module
        if name in ids:
            assert module["debug_id"] == ids[name], module
        if name == "libunity.so":
            assert len(module["debug_id"]) == 16, module
    for frame in frames:
        assert int(frame["addr"], 16) < 2**39, frame
        assert frame["in_app"] == (modules[frame["module"]]["name"] == game), frame
    fault = frames[0]
    symbol = "fault_write"
    if case == "abort":
        # Only the tombstone (API 31+) carries the abort text; our handler's record says "Abort".
        assert report["$error_message"] == ("player probe" if api >= 31 else "Abort"), report["$error_message"]
        # abort itself is in libc. Symbolize the first game caller.
        assert modules[fault["module"]]["name"] == "libc.so", fault
        fault = next(f for f in frames if modules[f["module"]]["name"] == game)
        symbol = "fault_abort"
    image = modules[fault["module"]]
    assert image["name"] == game, image
    assert game in ids, "missing matching libil2cpp symbols"
    pc = int(fault["addr"], 16) - int(image["base"], 16)
    if case == "abort":
        # The core restores the arm64 return address. Look up the call instruction.
        pc -= 4
    symbols = subprocess.check_output([llvm / "llvm-symbolizer", "--obj", symbol_dir / "arm64-v8a/libil2cpp.so.dbg",
                                       hex(pc)], text=True)
    assert symbol in symbols, (hex(pc), symbols)
    return detail + " " + symbol


def check(case, api):
    events.write_text("")
    marker = launch(case)
    crash = case not in ("caught", "churn", "uncaught", "disabled")
    if crash:
        wait_for(stopped, "death")
        death = time.monotonic()
        adb("shell", "am", "broadcast", "-a", "android.intent.action.CLOSE_SYSTEM_DIALOGS")
        marker = launch("recover", case, death if case == "quick" else None)
    finish(marker)
    reports = errors(case, 2 if crash else 1)
    if crash or case == "uncaught":
        events.write_text("")
        finish(launch("recover"))
        assert not errors(case), "duplicate report on relaunch"
        print("INFO", case, "second relaunch sent nothing")
    summary = [(e["$mechanism"], e["$error_type"]) for e in reports]
    expected = {"java": ("exit", "CRASH"), "uncaught": ("exception", "NullReferenceException")}
    if api < 31 and case == "bypass":
        # No record of ours and no tombstone below API 31: Android's exit record is the one report.
        assert summary == [("exit", "CRASH_NATIVE")], summary
        return str(summary)
    if not crash and case != "uncaught":
        assert not reports, summary
        return "no reports"
    assert summary == [expected.get(case, ("signal", "SIGABRT" if case == "abort" else "SIGSEGV"))], summary
    return str(summary) if case in expected else native(case, reports[0], api)


def hang_frames(case, report):
    frames, modules = report["$frames"], report["$modules"]
    assert len(frames) >= (2 if case in ("hangsleep", "hangwait") else 3), frames
    assert report["$screen_name"] == "Probe"
    assert any(c["message"] == "ready" for c in report["$trail"]), report["$trail"]
    for module in modules:
        if module["name"] in ids:
            assert module["debug_id"] == ids[module["name"]], module
    app = []
    for i, frame in enumerate(frames):
        module = modules[frame["module"]]
        name = module["name"]
        offset = int(frame["addr"], 16) - int(module["base"], 16)
        assert frame["in_app"] is (name == game), frame
        symbol = frame.get("function") or "?"
        if name == game:
            app.append((name, offset))
            pc = offset - (4 if i else 0)
            output = subprocess.check_output([llvm / "llvm-symbolizer", "--obj",
                                              symbol_dir / "arm64-v8a/libil2cpp.so.dbg", hex(pc)], text=True)
            symbol = output.partition("\n")[0].strip()
            assert symbol and symbol != "??", (hex(pc), output)
        print(f"INFO {case} frame {i} module={name} in_app={frame['in_app']} "
              f"addr={frame['addr']} off={offset:#x} sym={symbol}")
    assert app and game in ids, "missing game frames or symbols"
    return (report["$error_type"], *app[:5])


def check_hang(case, fingerprints):
    events.write_text("")
    marker = launch(case)
    killed = case == "hangkill"
    if killed:
        time.sleep(4)
        adb("shell", "am", "force-stop", bundle)
        wait_for(stopped, "force-stop")
        marker = launch("recover", case)
    finish(marker)
    log = adb("logcat", "-d", "-s", "Unity")
    for size in re.findall(r"record " + marker + r" bytes=(\d+)", log):
        print(f"INFO {case} hang.json bytes={size}")
    if case in ("hangsleep", "hangwait"):
        match = re.search(r"elapsed " + marker + r" ms=(\d+)", log)
        assert match, "missing elapsed time"
        print(f"INFO {case} elapsed={match[1]} ms")
        assert int(match[1]) >= 3000, match[1]
    reports = errors(case, 2 if killed else 1)
    hangs = sum(json.loads(line)["event"] == "$hang" for line in events.read_text().splitlines())
    summary = [(r["$mechanism"], r["$error_type"]) for r in reports]
    if killed:
        events.write_text("")
        finish(launch("recover"))
        assert not errors(case), "duplicate report on relaunch"
        print("INFO", case, "second relaunch sent nothing")
    else:
        assert hangs == 1, (hangs, summary)
    if case == "hangoff":
        assert not reports, summary
        return "one $hang, no reports"
    assert summary == [("hang", "Hang")], summary
    report = reports[0]
    assert report["$handled"] is False and report["$fatal"] is killed, summary
    fingerprint = hang_frames(case, report)
    if not killed:
        fingerprints[case] = fingerprint
    return f"Hang fatal={killed} frames={len(report['$frames'])}"


def exercise(port):
    failed = False
    adb("wait-for-device")
    api = int(adb("shell", "getprop", "ro.build.version.sdk"))
    print("INFO Android API", api)
    adb("shell", "settings", "put", "secure", "immersive_mode_confirmations", "confirmed")
    try:
        installed = adb("install", "-r", device_apk)
        assert "Success" in installed, installed
        adb("reverse", "--no-rebind", port, port)
        try:
            fingerprints = {}
            cases = ("main worker abort fallback bypass quick java caught churn uncaught disabled "
                     "hang hangdeep hangsleep hangwait hangkill hangoff")
            for case in cases.split():
                try:
                    detail = check_hang(case, fingerprints) if case.startswith("hang") else check(case, api)
                    print("PASS", case, detail)
                except Exception:
                    failed = True
                    failure(case)
                    try:
                        adb("shell", "am", "force-stop", bundle)
                    except Exception:
                        failure(case + " cleanup")
                if case == "hangwait":
                    for name, fingerprint in fingerprints.items():
                        print("INFO fingerprint", name, fingerprint)
                    if len(fingerprints) == 4:
                        print("INFO distinct issues among busy/deep/sleep/wait:", len(set(fingerprints.values())))
        finally:
            adb("reverse", "--remove", port)
    finally:
        adb("uninstall", bundle)
    return failed


def stop(*args):
    raise SystemExit(1)


for sig in (signal.SIGTERM, signal.SIGHUP):
    signal.signal(sig, stop)
run.prepare_project(root / "io.duckpanel.unity")
with HTTPServer(("127.0.0.1", 0), Fake) as server:
    endpoint = f"http://127.0.0.1:{server.server_port}"
    os.environ.update(DUCKPANEL_URL=endpoint, DUCKPANEL_UPLOAD_TOKEN=token, DUCKPANEL_UPLOAD_SYMBOLS="true")
    threading.Thread(target=server.serve_forever, daemon=True).start()
    failed = False
    try:
        build_only = sys.argv[2:] == ["--build-only"]
        # Keep the first player and its symbols together until a replacement verifies.
        device_apk, symbol_dir, ids = apk, root / "symbols", {}
        for item in ("symbols", "rebuild"):
            rebuild = item == "rebuild"
            try:
                previous = max((f.stat().st_mtime_ns for f in root.glob("*.symbols.zip")), default=0)
                if rebuild and not build_only:
                    device_apk = Path(shutil.copyfile(apk, root / "first.apk"))
                started = build()
            except Exception:
                failed = True
                failure(item)
                if not rebuild or build_only:
                    sys.exit(1)
                break
            try:
                directory = root / item
                verified = verify_symbols(started, previous, directory, rebuild)
                device_apk, symbol_dir, ids = apk, directory, verified
                print("PASS", item, ids)
            except Exception:
                failed = True
                failure(item)
        if not build_only:
            try:
                print("INFO device", device_apk.name, "symbols", symbol_dir.name)
                failed |= exercise(f"tcp:{server.server_port}")
            except Exception:
                failed = True
                failure("device")
            print("INFO ANR not provable here")
            print("INFO OOM not provable here")
    finally:
        server.shutdown()
    sys.exit(int(failed or getattr(server, "invalid_batch", False)))
