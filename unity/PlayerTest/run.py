import gzip
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, HTTPServer

root = Path(sys.argv[1]).resolve()
project = root / "project"
product = "DuckpanelPlayerTest" + str(os.getpid())
app = root / (product + ".app")
bundle = "unity.DuckpanelTests." + product
library = Path.home() / "Library"
storage = library / "Application Support/DuckpanelTests" / product
reports = library / "Logs/DiagnosticReports"
events = root / "events.jsonl"
plugin = project / "Assets/Plugins/libplayerfault.dylib"
started = time.time()
il2cpp = os.environ.get("TEST_BACKEND", "mono") == "il2cpp"
game_symbols = root / (product + "_BackUpThisFolder_ButDontShipItWithYourGame/GameAssembly.dSYM")


def clear(directory):
    if directory.exists():
        shutil.rmtree(directory)


def reset_storage():
    # Unity can select either the bundle ID or the legacy company/product path.
    clear(storage)
    clear(library / "Application Support" / bundle)


def cleanup():
    reset_storage()
    for plist in (library / "Application Support/CrashReporter").glob(product + "_*.plist"):
        if plist.stat().st_birthtime >= started:
            plist.unlink()
    clear(library / "Caches" / bundle)
    clear(library / "Caches/DuckpanelTests" / product)
    (library / "Preferences" / (bundle + ".plist")).unlink(missing_ok=True)
    for file in reports.glob(product + "-*.ips"):
        if file.stat().st_birthtime >= started:
            with file.open() as stream:
                if json.loads(stream.readline()).get("app_name") == product:
                    file.unlink()


def prepare_project(package=Path("unity/io.duckpanel.unity")):
    source = Path("unity/TestProject")
    settings = project / "ProjectSettings"
    settings.mkdir()
    shutil.copy(source / "ProjectSettings/ProjectVersion.txt", settings)
    packages = project / "Packages"
    packages.mkdir()
    manifest = json.loads((source / "Packages/manifest.json").read_text())
    manifest.pop("testables")
    manifest["dependencies"]["io.duckpanel.unity"] = "file:" + str(package.resolve())
    (packages / "manifest.json").write_text(json.dumps(manifest))


def build(output=app, *extra):
    editor = "/Applications/Unity/Hub/Editor/6000.7.1f1/Unity.app/Contents/MacOS/Unity"
    log = root / "build.log"
    os.environ.update(TEST_PRODUCT=product, TEST_APP=str(output))
    try:
        subprocess.run([editor, "-batchmode", "-nographics", "-quit", "-projectPath", project, *extra,
                        "-executeMethod", "PlayerTest.Build", "-logFile", log], check=True, timeout=600)
        for line in log.read_text(errors="replace").splitlines():
            if line.startswith("INFO standalone stripping"):
                print(line)
    except Exception:
        print("FAIL build", log.read_text(errors="replace")[-2200:])
        raise


class Ingest(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        if self.path != "/v1/batch?key=probe":
            return self.send_error(404)
        batch = json.loads(gzip.decompress(self.rfile.read(int(self.headers["Content-Length"]))))
        if "events" not in batch:
            self.server.invalid_batch = True
            print("FAIL missing events in batch", json.dumps(batch))
            return self.send_error(400)
        with events.open("a") as stream:
            for event in batch["events"]:
                print(json.dumps(event), file=stream)
        self.send_response(200)
        self.end_headers()


def launch(case):
    log = root / (case + ".log")
    log.unlink(missing_ok=True)
    marker = "Running " + case
    with subprocess.Popen([app / "Contents/MacOS" / product, "-batchmode", "-nographics",
                           "-logFile", log, "-probe", case, endpoint],
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as child:
        try:
            if case == "kill":
                deadline = time.monotonic() + 20
                while not log.exists() or marker not in log.read_text(errors="replace"):
                    assert child.poll() is None and time.monotonic() < deadline, "freeze never started"
                    time.sleep(.02)
                time.sleep(3)
                child.kill()
            status = child.wait(timeout=30)
        finally:
            if child.poll() is None:
                child.kill()
    output = log.read_text(errors="replace")
    assert marker in output, output[-400:]
    return status


def symbols(error, dsym, image, first_only=True):
    frames = error["$frames"]
    assert frames and all(f["kind"] == "native" for f in frames)
    app_frames = [f for f in frames if f["in_app"]]
    modules = error["$modules"]
    if first_only:
        app_frames = app_frames[:1]
    matches = [f for f in app_frames if modules[f["module"]]["name"] == image]
    assert matches, [modules[f["module"]]["name"] for f in app_frames]
    module = modules[matches[0]["module"]]
    arch = module["arch"]
    uuids = subprocess.check_output(["xcrun", "dwarfdump", "--uuid", dsym], text=True)
    assert (module["debug_id"] + " (" + arch + ")").lower() in uuids.lower(), module
    dwarf, = (dsym / "Contents/Resources/DWARF").iterdir()
    addresses = [f["addr"] for f in matches if f["module"] == matches[0]["module"]]
    return subprocess.check_output(["xcrun", "atos", "-arch", arch, "-o", dwarf,
                                    "-l", module["base"], *addresses], text=True).splitlines()


def check(case):
    if case == "managed-stack" and il2cpp:
        print("INFO managed-stack n/a under IL2CPP")
        return
    reset_storage()
    events.write_text("")
    status = launch(case)
    if case not in ("hang", "disabled", "deliver"):
        assert launch("recover") == 0, "relaunch failed"
    batch = [json.loads(line) for line in events.read_text().splitlines()]
    names = [e["event"] for e in batch]
    errors = [e["props"] for e in batch if e["event"] == "$error"]
    summary = [(e["$error_type"], e["$mechanism"], e["$fatal"]) for e in errors]
    detail = f"exit={status} errors={summary} hangs={names.count('$hang')}"
    if case == "deliver":
        assert status == 0, detail
        assert any(e["event"] == "deliver_check" and e["props"].get("n") == 1 for e in batch), detail + " missing deliver_check with n=1"
        print("PASS deliver_check n=1")
        releases = [e["props"].get("$release") for e in batch if e["event"] == "deliver_check"]
        assert releases and all(r == "1.2 (34)" for r in releases), f"deliver_check releases: {releases}"
        print("PASS deliver_check $release=1.2 (34)")
        anon = [e["props"].get("a") for e in batch if e["event"] == "deliver_anon"]
        assert 2 in anon, f"deliver_anon a values: {anon}"
        print("PASS deliver_anon a=2")
        levels = [e["props"].get("difficulty") for e in batch if e["event"] == "deliver_enum"]
        assert "Hard" in levels, f"deliver_enum difficulty values: {levels}"
        print("PASS deliver deliver_enum difficulty=Hard", detail)
        return
    assert "ready" in names, detail + " no ready event"
    if case in ("churn", "caught", "uncaught"):
        assert names.count("ready") == 2, detail + " missing launch"
    if case == "marshal" and not il2cpp and status == 0:
        assert names.count("ready") == 2 and not any(e["$fatal"] for e in errors), detail
        print("INFO", case, detail)
        return
    if case.endswith("-stack"):
        print("INFO", case, detail)
        return
    expected = {
        "main": ("SIGSEGV", "signal", True),
        "marshal": ("SIGSEGV", "signal", True),
        "worker": ("SIGSEGV", "signal", True),
        "abort": ("SIGABRT", "signal", True),
        "uncaught": ("NullReferenceException", "exception", False),
        "hang": ("Hang", "hang", False),
        "kill": ("Hang", "hang", True),
    }
    assert summary == ([expected[case]] if case in expected else []), detail
    if case == "main":
        assert status == -signal.SIGSEGV, detail
        assert errors[0]["$screen_name"] == "Probe"
        name, = symbols(errors[0], root / "fault.dSYM", plugin.name)
        assert "fault_write" in name, name
    elif case == "marshal":
        assert status == -signal.SIGSEGV, detail
        if il2cpp:
            name, = symbols(errors[0], game_symbols, "GameAssembly.dylib")
            assert " (in GameAssembly" in name and not name.startswith("0x"), name
    elif case == "kill":
        assert status == -signal.SIGKILL, detail
    elif case == "abort":
        assert status == -signal.SIGABRT, detail
    elif case == "worker":
        assert status == -signal.SIGSEGV, detail
    else:
        assert status == 0, detail
    if case in ("hang", "disabled"):
        assert names.count("$hang") == 1, detail
    if case == "hang":
        if il2cpp:
            functions = symbols(errors[0], game_symbols, "GameAssembly.dylib", first_only=False)
        else:
            functions = [f["function"] for f in errors[0]["$frames"] if f.get("kind", "text") == "text"]
        for method in ("SpinInner", "SpinOuter"):
            assert any(method in name for name in functions), functions[:6]
    print("PASS", case, detail)


def stop(*args):
    raise SystemExit(1)


if __name__ == "__main__":
    for sig in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(sig, stop)
    all_cases = ("marshal main churn caught uncaught worker abort native-stack managed-stack "
                 "hang kill disabled deliver")
    cases = os.environ.get("TEST_CASES", all_cases).split()
    if not cases or set(cases) - set(all_cases.split()):
        sys.exit("TEST_CASES must be a subset of " + all_cases)
    failed = False
    try:
        before = time.monotonic()
        prepare_project()
        build()
        print(f"Build took {time.monotonic() - before:.1f}s")
        if il2cpp:
            assert subprocess.check_output(["xcrun", "lipo", "-archs", app / "Contents/MacOS" / product],
                                           text=True).strip() == "arm64"
        with HTTPServer(("127.0.0.1", 0), Ingest) as server:
            endpoint = f"http://127.0.0.1:{server.server_port}"
            threading.Thread(target=server.serve_forever, daemon=True).start()
            try:
                for case in cases:
                    try:
                        check(case)
                    except Exception as exc:
                        failed = True
                        print("FAIL", case, repr(exc)[:500])
            finally:
                server.shutdown()
            failed |= getattr(server, "invalid_batch", False)
    finally:
        cleanup()
    sys.exit(int(failed))
