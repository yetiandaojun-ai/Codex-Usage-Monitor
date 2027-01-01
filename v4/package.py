"""Build local ZIP files in isolation. Never bundle run/data or an existing QA profile."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile

from qa.checks import local_path, require, scratch, timing

ROOT = Path(__file__).resolve().parent
RUNTIME_ZIP = "Codex-Usage-4.0-beta2.1-win-x64.zip"
SOURCE_ZIP = "Codex-Usage-4.0-beta2.1-source.zip"
RUNTIME = ("codex-usage.exe", "使用说明.md", "THIRD-PARTY.txt")
PREVIEWS = {"sessions", "session-detail", "overview", "light", "compact", "narrow", "high-dpi", "forecast", "records", "cost",
            "periods", "detail", "settings", "status", "mini", "mini-light"}


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def notices(root, dest):
    meta = json.loads(subprocess.check_output([
        "cargo", "metadata", "--locked", "--offline", "--format-version", "1",
        "--filter-platform", "x86_64-pc-windows-msvc"
    ], cwd=root))
    parts = ["Third-party notices for the Windows build, including build and test dependencies."]
    for package in meta["packages"]:
        if not package["source"]:
            continue
        directory = Path(package["manifest_path"]).parent
        parts.append(f"{package['name']} {package['version']}  ({package['license']})")
        licenses = sorted(f for f in directory.iterdir() if f.is_file()
                          and f.name.upper().startswith(("LICENSE", "COPYING", "NOTICE")))
        require(licenses, f"Missing licenses for {package['name']}")
        for path in licenses:
            parts.extend([path.name, path.read_text(encoding="utf8")])
    require(len(parts) > 1, "No third-party notices found")
    dest.write_text("\n\n".join(parts), encoding="utf8")


def source_files(root):
    names = {"Cargo.toml", "Cargo.lock", "build.rs", "build-release.ps1", "README.md", "LICENSE", "package.py", ".gitignore",
             "core/Cargo.toml", "core/Cargo.lock", "core/rates.json", "core/src/schema.sql",
             "core/src/forecast.sql", "src/main.rs", "core/src/lib.rs", "core/src/main.rs",
             "qa/idle.py", "qa/checks.py", "qa/fixture.py", "qa/measure.py", "qa/measure_live.py", "qa/test_checks.py"}
    for pattern in ("src/**/*.rs", "src/**/*.sql", "core/src/**/*.rs", "core/src/**/*.sql",
                    "tests/**/*.rs", "tests/**/*.sql", "core/tests/**/*.rs", "core/tests/**/*.sql",
                    "examples/**/*.rs", "core/examples/**/*.rs", "qa/test*.py"):
        names.update(p.relative_to(root).as_posix() for p in root.glob(pattern))
    return {name: root / name for name in sorted(names)}


def verify_zip(dest, files):
    with zipfile.ZipFile(dest) as archive:
        require(sorted(archive.namelist()) == sorted(files), f"Unexpected file list: {dest.name}")
        require(archive.testzip() is None, f"CRC mismatch: {dest.name}")
        for name, src in files.items():
            require(hashlib.sha256(archive.read(name)).hexdigest() == digest(src),
                    f"Hash mismatch: {name}")


def pack(root, dest, files):
    with zipfile.ZipFile(dest, "x", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
        for name, src in files.items():
            require(local_path(src).is_file() and src.is_relative_to(root),
                    f"Missing or external file: {name}")
            parts = src.relative_to(root).parts
            require("data" not in (part.lower() for part in parts)
                    and src.suffix.lower() in (".exe", ".md", ".txt", ".toml", ".lock", ".rs",
                                               ".py", ".sql", ".json", ".ps1", "")
                    and name == src.relative_to(root).as_posix(), f"Unsafe package entry: {name}")
            archive.write(src, name)
    verify_zip(dest, files)


def smoke_test(stage, runtime_zip, source_zip):
    # Exercise the README's relative paths against fresh synthetic input from the source ZIP.
    source = stage / "source"
    runtime = stage / "extracted"
    with zipfile.ZipFile(source_zip) as archive:
        archive.extractall(source)
    with zipfile.ZipFile(runtime_zip) as archive:
        require(sorted(archive.namelist()) == sorted(RUNTIME), "Invalid runtime package")
        archive.extractall(runtime)
    subprocess.run([sys.executable, "-I", "-B", "qa/fixture.py"], cwd=source, check=True, timeout=60)
    subprocess.run([runtime / RUNTIME[0], "--home", "qa/fixture", "--data", "qa/db",
                    "--preview", "previews"], cwd=source, creationflags=subprocess.CREATE_NO_WINDOW,
                   timeout=80, check=True)
    screenshots = source / "previews"
    timing(screenshots)
    images = list(screenshots.glob("*.png"))
    require({p.stem for p in images} == PREVIEWS, "Missing or unexpected preview images")
    for image in images:
        with local_path(image).open("rb") as fp:
            require(fp.read(8) == b"\x89PNG\r\n\x1a\n", f"Invalid preview: {image.name}")


def publish(root, updates):
    """Replace only verified files. Preserve other run files and roll back partial replacements."""
    expected = {dest: digest(src) for dest, src in updates.items()}
    backup = Path(tempfile.mkdtemp(dir=root / "qa", prefix="rollback-check-"))
    changed = []
    try:
        for dest, src in updates.items():
            local_path(dest).parent.mkdir(exist_ok=True)
            old = None
            if dest.exists():
                old = backup / str(len(changed))
                shutil.copy2(dest, old)
            os.replace(src, dest)
            changed.append((dest, old))
        for dest, checksum in expected.items():
            require(digest(dest) == checksum, f"Published file changed: {dest.name}")
    except BaseException:
        # Leave the backup directory intact if Windows also blocks a rollback.
        for dest, old in reversed(changed):
            if old is None:
                dest.unlink(missing_ok=True)
            else:
                os.replace(old, dest)
        shutil.rmtree(backup)
        raise
    shutil.rmtree(backup, ignore_errors=True)


def main(*, side_by_side=False):
    with scratch(ROOT, prefix="package-check-") as stage:
        run = stage / "runtime"
        run.mkdir()
        shutil.copyfile(local_path(ROOT / "target/release/codex-usage.exe"), run / RUNTIME[0])
        shutil.copyfile(local_path(ROOT / "README.md"), run / RUNTIME[1])
        exe = (run / RUNTIME[0]).read_bytes().lower()
        for value in (str(Path.home()), str(ROOT)):
            for prefix in {value.lower(), value.lower().replace(chr(92), "/")}:
                for codec in ("utf-8","utf-16le"):
                    require(prefix.encode(codec) not in exe,
                            "Local build path in executable. Run build-release.ps1 to remap paths.")
        notices(ROOT, run / RUNTIME[2])
        with (run / RUNTIME[2]).open("a", encoding="utf8") as notices_file:
            notices_file.write("\n\nCodex Usage Monitor\n"+(ROOT / "LICENSE").read_text(encoding="utf8"))
        runtime = {name: run / name for name in RUNTIME}
        source = source_files(ROOT)
        runtime_zip = stage / RUNTIME_ZIP
        source_zip = stage / SOURCE_ZIP
        pack(run, runtime_zip, runtime)
        pack(ROOT, source_zip, source)
        artifacts = (runtime_zip, source_zip)
        manifest = stage / "SHA256SUMS.txt"
        manifest.write_text("".join(f"{digest(p)}  {p.name}\n" for p in artifacts), encoding="ascii")

        smoke_test(stage, runtime_zip, source_zip)
        verify_zip(runtime_zip, runtime)
        verify_zip(source_zip, source)
        require(manifest.read_text(encoding="ascii").splitlines()
                == [f"{digest(p)}  {p.name}" for p in artifacts], "Invalid SHA256SUMS.txt")

        out = ROOT / ("run-2.1" if side_by_side else "run")
        updates = {out / name: path for name, path in runtime.items()}
        updates.update({ROOT / "dist" / p.name: p for p in artifacts})
        updates[ROOT / "dist" / ("SHA256SUMS-beta2.1.txt" if side_by_side else manifest.name)] = manifest
        publish(ROOT, updates)
    print(f"Verified {len(runtime)} runtime files, {len(source)} source files "
          f"and {len(PREVIEWS)} offscreen renders.")


if __name__ == "__main__":
    main()
