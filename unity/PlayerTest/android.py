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


class Fake(run.Ingest):
    def do_GET(self):
        self.send_response(404)
        self.end_headers()

    def do_PUT(self):
        url = urlsplit(self.path)
        if url.path != "/v1/symbols" or self.headers.get("Authorization") != "Bearer " + token:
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


def build(previous=0):
    free = shutil.disk_usage(root).free >> 30
    print("INFO disk", free, "GiB free")
    assert free >= 40, "disk below 40 GiB"
    uploads.clear()
    print("INFO gradle before", cache(), "KiB")
    started = time.time_ns()
    # run.build prints the editor log tail on failure. Check it before echoing.
    output = io.StringIO()
    try:
        with contextlib.redirect_stdout(output):
            run.build(apk, "-buildTarget", "Android")
    finally:
        print(f"INFO build {(time.time_ns()-started)/1e9:.1f}s gradle after {cache()} KiB")
        for file in root.rglob("*.log"):
            assert token.encode() not in file.read_bytes(), f"token in {file.name}"
        if output.getvalue():
            print(output.getvalue().replace(token, "[redacted]"))
    log = (root / "build.log").read_text(errors="replace")
    assert "no symbols.zip" not in log, "post-build missed symbols.zip"
    archive, = root.glob("*.symbols.zip")
    stamp = archive.stat().st_mtime_ns
    print("INFO sizes APK", apk.stat().st_size, "symbols.zip", archive.stat().st_size, "bytes")
    assert stamp >= started and stamp > previous, "stale symbols.zip"
    ids = {}
    expected = []
    with zipfile.ZipFile(archive) as files:
        for entry in files.namelist():
            if not entry.endswith((".so.dbg", ".so.sym", ".so")):
                continue
            assert entry.startswith("arm64-v8a/"), entry
            path = files.extract(entry, root)
            name = re.sub(r"\.(dbg|sym)$", "", path.name)
            notes = subprocess.check_output([llvm / "llvm-readelf", "-n", path], text=True)
            ids[name] = re.search(r"Build ID: ([0-9a-f]+)", notes)[1]
            digest = hashlib.sha256(path.read_bytes()).hexdigest()
            expected.append((name, digest, digest))
    assert game in ids and "libunity.so" in ids, ids
    # Exact payload equality also proves that the uploaded ELF has the zip's build id.
    assert sorted(uploads) == sorted(expected), (uploads, expected)
    return stamp, ids


def adb(*args, allow_missing=False):
    result = subprocess.run([os.environ["ADB"], "-s", os.environ["ANDROID_SERIAL"], *args],
                            capture_output=True, text=True, errors="replace", timeout=90)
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


def errors(launches=1):
    batch = [json.loads(line) for line in events.read_text().splitlines()]
    assert sum(e["event"] == "ready" for e in batch) == launches, "missing or duplicate ready event"
    return [e["props"] for e in batch if e["event"] == "$error"]


def native(case, report):
    frames, modules = report["$frames"], report["$modules"]
    # AndroidRecord only emits addresses. Named system frames require debuggerd.
    tombstone = any(f.get("function") for f in frames)
    detail = f"{'tombstone' if tombstone else 'handler'} frames={len(frames)}"
    if case != "quick":
        assert tombstone == (case != "fallback"), detail
    if case != "bypass":
        assert report["$screen_name"] == "Probe"
        assert any(c["message"] == "ready" for c in report["$trail"]), report["$trail"]
    if not tombstone:
        assert frames and modules[frames[0]["module"]]["name"] == game
        return detail
    assert len(frames) >= 5, detail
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
        assert report["$error_message"] == "player probe", report["$error_message"]
        # abort itself is in libc. Symbolize the first game caller.
        assert modules[fault["module"]]["name"] == "libc.so", fault
        fault = next(f for f in frames if modules[f["module"]]["name"] == game)
        symbol = "fault_abort"
    image = modules[fault["module"]]
    assert image["name"] == game, image
    pc = int(fault["addr"], 16) - int(image["base"], 16)
    if case == "abort":
        # The core restores the arm64 return address. Look up the call instruction.
        pc -= 4
    symbols = subprocess.check_output([llvm / "llvm-symbolizer", "--obj", root / "arm64-v8a/libil2cpp.so.dbg",
                                       hex(pc)], text=True)
    assert symbol in symbols, (hex(pc), symbols)
    return detail + " " + symbol


def check(case):
    events.write_text("")
    marker = launch(case)
    crash = case not in ("caught", "churn", "uncaught", "disabled")
    if crash:
        wait_for(stopped, "death")
        death = time.monotonic()
        adb("shell", "am", "broadcast", "-a", "android.intent.action.CLOSE_SYSTEM_DIALOGS")
        marker = launch("recover", case, death if case == "quick" else None)
    finish(marker)
    reports = errors(2 if crash else 1)
    if crash or case == "uncaught":
        events.write_text("")
        finish(launch("recover"))
        assert not errors(), "duplicate report on relaunch"
    summary = [(e["$mechanism"], e["$error_type"]) for e in reports]
    expected = {"java": ("exit", "CRASH"), "uncaught": ("exception", "NullReferenceException")}
    if not crash and case != "uncaught":
        assert not reports, summary
        return "no reports"
    assert summary == [expected.get(case, ("signal", "SIGABRT" if case == "abort" else "SIGSEGV"))], summary
    return str(summary) if case in expected else native(case, reports[0])


def exercise(port):
    failed = False
    try:
        assert "Success" in adb("install", "-r", apk), "install failed"
        adb("reverse", "--no-rebind", port, port)
        try:
            for case in "main worker abort fallback bypass quick java caught churn uncaught disabled".split():
                try:
                    print("PASS", case, check(case))
                except Exception as exc:
                    failed = True
                    print("FAIL", case, repr(exc)[:800])
                    adb("shell", "am", "force-stop", bundle)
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
    item = "symbols"
    try:
        stamp, ids = build()
        print("PASS symbols", ids)
        item = "rebuild"
        stamp, ids = build(stamp)
        print("PASS rebuild", ids)
        if sys.argv[2:] == ["--build-only"]:
            sys.exit(0)
        item = "device"
        failed = exercise(f"tcp:{server.server_port}")
        print("INFO ANR not provable here")
        print("INFO OOM not provable here")
        sys.exit(int(failed or getattr(server, "invalid_batch", False)))
    except Exception as exc:
        print("FAIL", item, repr(exc).replace(token, "[redacted]")[:800])
        sys.exit(1)
    finally:
        server.shutdown()
