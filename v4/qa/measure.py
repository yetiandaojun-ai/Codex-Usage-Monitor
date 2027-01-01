"""Opt-in measurement of this build's existing local profile. Print durations only."""
import json
import os
from pathlib import Path
import statistics
import sys
import time

if __package__:
    from . import checks
else:
    import checks

ROOT = Path(__file__).resolve().parents[1]


def main(args):
    if args != ["--local"]:
        raise SystemExit("Usage: python qa/measure.py --local")

    exe = checks.local_path(ROOT / "run" / "codex-usage.exe")
    data = checks.local_path(ROOT / "run" / "data")
    checks.require(exe.is_file(), "Missing executable in this build's run directory")
    checks.require(any(checks.local_path(p).is_file() for p in data.glob("*/usage.sqlite")),
                   "Missing local profile in this build's run/data directory")
    home = Path(os.environ.get("CODEX_HOME") or Path.home() / ".codex")
    all_stats = []
    for _ in range(10):
        with checks.scratch(ROOT) as folder:
            peak = 0

            def sample(proc):
                nonlocal peak
                peak = max(peak, proc.memory_info().peak_pagefile)

            start = time.perf_counter()
            checks.measure_process([exe, "--home", home, "--data", data, "--measure", folder],
                                   sample, 0.005)
            result = checks.timing(folder)
            result.update(peak_private_mib=round(peak / 1048576, 2),
                          process_total_ms=round((time.perf_counter() - start) * 1000))
            all_stats.append(result)
    print(json.dumps({k: dict(median=statistics.median(x[k] for x in all_stats),
                              maximum=max(x[k] for x in all_stats)) for k in all_stats[0]}, indent=2))


if __name__ == "__main__":
    main(sys.argv[1:])
