"""Explicit one-shot local GUI and online check. No identity or private records logged."""
import json
from pathlib import Path
import sys
import time

if __package__:
    from . import checks
else:
    import checks

ROOT = Path(__file__).resolve().parents[1]


def main(args):
    if args != ["--online"]:
        raise SystemExit("Usage: python qa/measure_live.py --online")

    app = checks.local_path(ROOT / "run" / "codex-usage.exe")
    checks.local_path(ROOT / "run" / "data")
    checks.require(app.is_file(), "Missing executable in this build's run directory")
    with checks.scratch(ROOT) as folder:
        parent = child_max = total_max = rss = 0
        seen = set()
        names = set()

        def sample(proc):
            nonlocal parent, child_max, total_max, rss
            private = proc.memory_info().private
            parent = max(parent, private)
            kids = proc.children(recursive=True)
            seen.update(kids)
            names.update(c.name() for c in kids)
            children = sum(c.memory_info().private for c in kids)
            child_max = max(child_max, children)
            rss = max(rss, sum(c.memory_info().rss for c in kids))
            total_max = max(total_max, children + private)

        wall_ms = checks.measure_process([app, "--live-check", folder], sample, 0.015)
        timings = checks.timing(folder)
        result = checks.outcome(folder)
        time.sleep(0.25)
        remaining = sum(c.is_running() for c in seen)
        checks.require(seen and not remaining, "Could not verify online helper cleanup")
        stats = dict(timings, wall_ms=wall_ms,
                     highest_private_mib=round(parent / 1048576, 2),
                     helper_highest_mib=round(child_max / 1048576, 2),
                     combined_highest_mib=round(total_max / 1048576, 2),
                     helper_resident_mib=round(rss / 1048576, 2),
                     helper_count=len(seen), helpers=sorted(names), remaining_helpers=remaining)
        print(json.dumps(stats))
        print(json.dumps(result, ensure_ascii=True))


if __name__ == "__main__":
    main(sys.argv[1:])
