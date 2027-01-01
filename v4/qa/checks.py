"""Checks shared by packaging and the opt-in measurement scripts."""
from contextlib import contextmanager
import json
from pathlib import Path
import subprocess
import tempfile
import time


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def local_path(path):
    require(path.is_absolute() and path.resolve() == path, f"Refusing redirected path: {path}")
    return path


@contextmanager
def scratch(root, prefix="smoke-"):
    qa = local_path(root / "qa")
    with tempfile.TemporaryDirectory(dir=qa, prefix=prefix) as tmp:
        folder = local_path(Path(tmp))
        require(folder.parent == qa and not any(folder.iterdir()), "Invalid temporary directory")
        yield folder


def read_result(folder, filename):
    # Every run gets a fresh, private directory, including each local iteration.
    path = local_path(folder / filename)
    require(path.is_file() and path.stat().st_nlink == 1, f"Missing new {filename} or linked file")
    result = json.loads(path.read_text(encoding="utf8"))
    require(isinstance(result, dict), f"Invalid {filename}")
    return result


def timing(folder):
    result = read_result(folder, "timing.json")
    keys = ("first_paint_ms", "first_data_ms", "ready_ms", "confirmed_ms")
    require(all(type(result.get(k)) is int and result[k] >= 0 for k in keys), "Invalid timing.json")
    return {key: result[key] for key in keys}


def outcome(folder):
    result = read_result(folder, "outcome.json")
    require(result.get("identified") is True and result.get("error") is False
            and type(result.get("windows")) is int and result["windows"] > 0,
            "Online check did not produce a verified result")
    return result


def measure_process(args, sample, interval):
    # Import after the explicit opt-in. Invalid arguments must never start the app.
    import psutil

    start = time.monotonic()
    proc = subprocess.Popen(args, creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        try:
            info = psutil.Process(proc.pid)
        except psutil.NoSuchProcess:
            info = None
        while proc.poll() is None:
            if time.monotonic() - start > 170:
                raise TimeoutError("Measurement timed out")
            if info is not None:
                try:
                    sample(info)
                except psutil.NoSuchProcess:
                    pass
            try:
                proc.wait(timeout=interval)
            except subprocess.TimeoutExpired:
                pass
        require(proc.returncode == 0, f"Measurement failed (exit {proc.returncode})")
        return round((time.monotonic() - start) * 1000)
    finally:
        if proc.poll() is None:
            proc.kill()
            proc.wait()
