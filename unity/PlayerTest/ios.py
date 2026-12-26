import hashlib
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import threading
import time
from http.server import HTTPServer
from urllib.parse import parse_qs, urlsplit
import zlib

import run
from run import root, product, bundle, events

xcode = root / "xcode"
dd = root / "dd"
products = dd / "Build/Products/Release-iphonesimulator"
dsym = products / "UnityFramework.framework.dSYM"
token = "test-token"
checks = set()
uploads = []


class Fake(run.Ingest):
    def do_GET(self):
        url = urlsplit(self.path)
        if url.path == "/v1/symbols/check":
            checks.add(parse_qs(url.query)["fingerprint"][0])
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
        # curl streams gzip with chunked transfer encoding.
        decoder = zlib.decompressobj(31)
        digest = hashlib.sha256()
        while True:
            size = int(self.rfile.readline(), 16)
            if not size:
                break
            digest.update(decoder.decompress(self.rfile.read(size)))
            assert self.rfile.read(2) == b"\r\n"
        assert decoder.eof
        uploads.append((params["name"][0], params["fingerprint"][0], digest.hexdigest()))
        self.send_response(202)
        self.end_headers()


def disk():
    free = int(subprocess.check_output(["df", "-g", "/"]).splitlines()[-1].split()[3])
    print("INFO disk", free, "GB available")
    assert free >= 40, "disk below 40 GB"


def build(reporter):
    disk()
    checks.clear()
    uploads.clear()
    os.environ["TEST_REPORTER"] = str(int(reporter))
    start = time.monotonic()
    run.build(xcode, "-buildTarget", "iOS")
    print(next(line for line in (root / "build.log").read_text(errors="replace").splitlines()
               if line.startswith("INFO iOS stripping ")))
    print(f"INFO Unity {time.monotonic()-start:.1f}s reporter={reporter}")
    disk()
    start = time.monotonic()
    log = root / "xcode.log"
    with log.open("w") as stream:
        result = subprocess.run(["xcodebuild", "-project", xcode / "Unity-iPhone.xcodeproj",
                                 "-scheme", "Unity-iPhone", "-configuration", "Release",
                                 "-sdk", "iphonesimulator", "-arch", "arm64", "-derivedDataPath", dd,
                                 "CODE_SIGNING_ALLOWED=NO"], stdout=stream, stderr=subprocess.STDOUT, timeout=1200)
    print(f"INFO Xcode {time.monotonic()-start:.1f}s")
    output = log.read_text(errors="replace")
    assert token not in output and token not in (root / "build.log").read_text(errors="replace"), "token in log"
    assert not result.returncode, [line[:300] for line in output.splitlines() if "error:" in line][:5]
    script = xcode / "Duckpanel/upload-symbols.sh"
    assert script.is_file(), "missing upload script"
    for file in [*(xcode / "Unity-iPhone.xcodeproj").rglob("*"), script]:
        if file.is_file():
            assert token.encode() not in file.read_bytes(), f"token in {file.name}"
    assert any("PhaseScriptExecution Upload dSYMs to duckpanel" in line.replace("\\", "")
               for line in output.splitlines()), "upload phase missing"
    dwarf = dsym / "Contents/Resources/DWARF/UnityFramework"
    with dwarf.open("rb") as stream:
        digest = hashlib.sha256()
        for block in iter(lambda: stream.read(1048576), b""):
            digest.update(block)
    sha = digest.hexdigest()
    assert sha in checks and ("UnityFramework", sha, sha) in uploads, [
        line for line in output.splitlines() if "duckpanel:" in line][-5:]
    print("PASS dsym-upload phase ran, logs/project/script clean, UnityFramework PUT SHA-256", sha)
    app, = products.glob("*.app")
    return app


def sim(*args):
    return subprocess.check_output(["xcrun", "simctl", *args], text=True, timeout=150).strip()


def launch(case):
    for attempt in range(3):
        output = launch_once(case)
        if "Running " + case in output:
            return
        if "NSPOSIXErrorDomain, code=3" not in output or attempt == 2:
            raise AssertionError(output[-500:])
        print("INFO retrying", case, "after simctl launch ESRCH")
        time.sleep(2)


def launch_once(case):
    log = root / "player.log"
    env = dict(os.environ, SIMCTL_CHILD_DP_CASE=case, SIMCTL_CHILD_DP_ENDPOINT=endpoint)
    with log.open("w") as stream, subprocess.Popen(
            ["xcrun", "simctl", "launch", "--console-pty", device, bundle],
            env=env, stdout=stream, stderr=subprocess.STDOUT) as child:
        try:
            if case == "kill":
                deadline = time.monotonic() + 30
                while "Running kill" not in log.read_text(errors="replace"):
                    assert child.poll() is None and time.monotonic() < deadline, "freeze never started"
                    time.sleep(.02)
                time.sleep(3)
                sim("terminate", device, bundle)
            child.wait(timeout=60)
        finally:
            if child.poll() is None:
                child.kill()
                sim("terminate", device, bundle)
    return log.read_text(errors="replace")


def check(case):
    data = Path(sim("get_app_container", device, bundle, "data"))
    run.clear(data / "Documents/duckpanel")
    events.write_text("")
    scenario = "main" if case == "crashreporter" else case
    launch(scenario)
    if case == "crashreporter":
        for line in (root / "player.log").read_text(errors="replace").splitlines():
            if "Handlers " in line:
                print("INFO", line)
    recovery = scenario not in ("hang", "disabled")
    if recovery:
        if scenario in ("main", "worker", "kill"):
            assert '"$error"' not in events.read_text(), "error arrived before recovery"
        launch("recover")
    batch = [json.loads(line) for line in events.read_text().splitlines()]
    names = [e["event"] for e in batch]
    errors = [e["props"] for e in batch if e["event"] == "$error"]
    summary = [(e["$error_type"], e["$mechanism"], e["$fatal"]) for e in errors]
    detail = f"errors={summary} hangs={names.count('$hang')} ready={names.count('ready')}"
    assert names.count("ready") == 1 + recovery, detail
    if case == "abort" and not errors:
        print("INFO abort", detail)
        return
    expected = {
        "main": ("SIGSEGV", "signal", True),
        "worker": ("SIGSEGV", "signal", True),
        "abort": ("SIGABRT", "signal", True),
        "uncaught": ("NullReferenceException", "exception", False),
        "hang": ("Hang", "hang", False),
        "kill": ("Hang", "hang", True),
    }
    assert summary == ([expected[scenario]] if scenario in expected else []), detail
    if case in ("hang", "disabled"):
        assert names.count("$hang") == 1, detail
    if scenario in ("main", "hang"):
        functions = run.symbols(errors[0], dsym, "UnityFramework", first_only=scenario == "main")
        for method in (["fault_write"] if scenario == "main" else ["SpinInner", "SpinOuter"]):
            assert any(method in name for name in functions), functions[:6]
            detail += " " + method
        detail += " UUID matched"
    print("PASS", case, detail)


for sig in (signal.SIGTERM, signal.SIGHUP):
    signal.signal(sig, run.stop)
failed = False
device = None
last_fault = None
try:
    run.prepare_project()
    with HTTPServer(("127.0.0.1", 0), Fake) as server:
        endpoint = f"http://127.0.0.1:{server.server_port}"
        os.environ.update(DUCKPANEL_URL=endpoint, DUCKPANEL_UPLOAD_TOKEN=token, DUCKPANEL_UPLOAD_SYMBOLS="true")
        threading.Thread(target=server.serve_forever, daemon=True).start()
        device = sim("create", f"dp-test-{os.getpid()}", "iPhone 18 Pro")
        print("INFO device", device, product)
        sim("boot", device)
        sim("bootstatus", device, "-b")
        main_only = sys.argv[2:] == ["--main-only"]
        for reporter in ((False,) if main_only else (False, True)):
            app = build(reporter)
            sim("install", device, app)
            cases = ("crashreporter",) if reporter else (
                "main", "worker", "abort", "caught", "churn", "uncaught", "hang", "kill", "disabled")
            for case in (("main",) if main_only else cases):
                try:
                    check(case)
                except Exception as exc:
                    failed = True
                    print("FAIL", case, repr(exc)[:600])
                finally:
                    if case in ("main", "worker", "abort", "crashreporter"):
                        last_fault = time.monotonic()
            sim("uninstall", device, bundle)
            run.clear(xcode)
            run.clear(dd)
        server.shutdown()
        failed |= getattr(server, "invalid_batch", False)
except Exception as exc:
    print("FAIL simulator", repr(exc)[:1000])
    raise
finally:
    if device:
        sim("delete", device)
    # ReportCrash can finish writing .ips well after simctl deletes the device.
    if last_fault is not None:
        time.sleep(max(0, last_fault + 45 - time.monotonic()))
    for report in run.reports.glob(product + "-*.ips"):
        if report.stat().st_birthtime >= run.started:
            with report.open() as stream:
                if json.loads(stream.readline()).get("app_name") == product:
                    report.unlink()
sys.exit(int(failed))
