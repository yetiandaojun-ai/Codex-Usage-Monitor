"""Offline regression tests. No application, cargo, installed profile or network required."""
from contextlib import redirect_stdout
from io import StringIO
import json
import os
from pathlib import Path
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import package
from qa import measure, measure_live

TIMING = dict(first_paint_ms=1, first_data_ms=2, ready_ms=3, confirmed_ms=2)
OUTCOME = dict(identified=True, windows=1, error=False)


class ScriptChecks(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.qa = self.root / "qa"
        self.qa.mkdir()
        self.data = self.root / "run/data/test"
        self.data.mkdir(parents=True)
        (self.data / "usage.sqlite").touch()
        (self.root / "run/codex-usage.exe").touch()
        self.enterContext(patch.dict(os.environ, {"CODEX_HOME": str(self.qa / "synthetic")}))
        self.enterContext(patch.object(measure, "ROOT", self.root))
        self.enterContext(patch.object(measure_live, "ROOT", self.root))
        child = Mock()
        child.is_running.return_value = False
        child.name.return_value = "synthetic.exe"
        child.memory_info.return_value = SimpleNamespace(private=1, rss=1)
        parent = Mock()
        parent.memory_info.return_value = SimpleNamespace(private=1, peak_pagefile=1)
        parent.children.return_value = [child]
        fake_psutil = SimpleNamespace(Process=Mock(return_value=parent), NoSuchProcess=ProcessLookupError)
        self.enterContext(patch.dict(sys.modules, psutil=fake_psutil))
        self.popen = self.enterContext(patch("subprocess.Popen", side_effect=self.fake_app))
        self.enterContext(patch("time.sleep"))
        self.enterContext(redirect_stdout(StringIO()))
        self.status = 0
        self.results = {"timing.json": TIMING, "outcome.json": OUTCOME}

    def fake_app(self, args, **kwargs):
        self.assertEqual(args[0], self.root / "run/codex-usage.exe")
        dest = Path(args[-1])
        self.assertEqual(dest.parent, self.qa)
        self.assertEqual(list(dest.iterdir()), [])
        for name, obj in self.results.items():
            (dest / name).write_text(json.dumps(obj), encoding="utf8")
        proc = Mock(pid=123, returncode=self.status)
        proc.poll.side_effect = [None, self.status, self.status]
        return proc

    def test_opt_in_required_at_all_optimization_levels(self):
        for level in (0, 1, 2):
            for module, wrong in ((measure_live, "--local"), (measure, "--online")):
                script = Path(module.__file__)
                code = compile(script.read_text(encoding="utf8"), script.name, "exec", optimize=level)
                for args in ([], [wrong], ["--on"], ["--online", "--local"]):
                    with self.subTest(level=level, script=script.name, args=args):
                        with patch.object(sys, "argv", [script.name, *args]):
                            with self.assertRaises(SystemExit) as error:
                                exec(code, dict(__name__="__main__", __package__="qa",
                                                __file__=str(self.qa / script.name)))
                            self.assertNotEqual(error.exception.code, 0)
                            self.popen.assert_not_called()

    def test_exit_conflict_even_with_outputs(self):
        self.status = 1
        for module, flag in ((measure_live, "--online"), (measure, "--local")):
            with self.assertRaisesRegex(RuntimeError, "exit 1"):
                module.main([flag])

    def test_zero_exit_without_fresh_outputs(self):
        for name, obj in self.results.items():
            (self.qa / name).write_text(json.dumps(obj), encoding="utf8")
        self.results = {"outcome.json": OUTCOME}
        with self.assertRaisesRegex(RuntimeError, "timing.json"):
            measure.main(["--local"])
        with self.assertRaisesRegex(RuntimeError, "timing.json"):
            measure_live.main(["--online"])
        self.results = {"timing.json": TIMING}
        with self.assertRaisesRegex(RuntimeError, "outcome.json"):
            measure_live.main(["--online"])

    def test_malformed_or_unsuccessful_results(self):
        self.results["timing.json"] = {"ready_ms": 5}
        with self.assertRaisesRegex(RuntimeError, "timing.json"):
            measure.main(["--local"])
        self.results["timing.json"] = TIMING
        for changed in (dict(error=True), dict(identified=False), dict(windows=0)):
            self.results["outcome.json"] = OUTCOME | changed
            with self.assertRaisesRegex(RuntimeError, "verified result"):
                measure_live.main(["--online"])

    def test_valid_fake_runs_and_dedicated_local_profile(self):
        measure_live.main(["--online"])
        self.assertEqual(self.popen.call_args.args[0][1], "--live-check")
        self.results.pop("outcome.json")
        measure.main(["--local"])
        self.assertEqual(self.popen.call_count, 11)
        args = self.popen.call_args.args[0]
        self.assertEqual(args[args.index("--data") + 1], self.root / "run/data")
        (self.data / "usage.sqlite").unlink()
        with self.assertRaisesRegex(RuntimeError, "Missing local profile"):
            measure.main(["--local"])
        self.assertEqual(self.popen.call_count, 11)

    def test_release_allowlist(self):
        included = {"src/sub/ui.rs", "core/src/db/parser.rs", "core/src/db/table.sql",
                    "core/src/forecast.sql", "core/tests/detail/cases.rs", "examples/sub/check.rs",
                    "tests/app.rs", "qa/test_other.py", "core/tests/fixture.sql"}
        excluded = {"run/data/test/usage.sqlite", "qa/fixture/sessions/sample.jsonl",
                    "core/target/debug/example.rs", "qa/online-check/outcome.json", "src/data.json"}
        for name in included | excluded:
            path = self.root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.touch()
        names = package.source_files(self.root).keys()
        self.assertTrue(included <= names)
        self.assertFalse(names & excluded)
        self.assertCountEqual(package.RUNTIME, ["codex-usage.exe", "使用说明.md", "THIRD-PARTY.txt"])

    def test_missing_license_is_fatal(self):
        meta = {"packages": [dict(source="registry", name="synthetic", version="1",
                                 license="MIT", manifest_path=str(self.qa / "Cargo.toml"))]}
        with patch("subprocess.check_output", return_value=json.dumps(meta)):
            with self.assertRaisesRegex(RuntimeError, "Missing licenses"):
                package.notices(self.root, self.qa / "notices.txt")

    def test_preview_check_uses_isolated_fixtures_and_requires_timing(self):
        with patch("subprocess.run") as run, patch("zipfile.ZipFile") as archive:
            archive.return_value.__enter__.return_value.namelist.return_value = list(package.RUNTIME)
            with self.assertRaisesRegex(RuntimeError, "timing.json"):
                package.smoke_test(self.qa, "runtime.zip", "source.zip")
            self.assertEqual(run.call_count, 2)
            for invocation in run.call_args_list:
                self.assertEqual(invocation.kwargs["cwd"], self.qa / "source")
                self.assertTrue(invocation.kwargs["check"])
            self.assertEqual(run.call_args_list[0].args[0][-1], "qa/fixture.py")
            self.assertEqual(run.call_args.args[0][1:],
                             ["--home", "qa/fixture", "--data", "qa/db", "--preview", "previews"])
            self.assertEqual(len(package.PREVIEWS), 16)
            self.assertTrue({"sessions", "session-detail"}.issubset(package.PREVIEWS))

    def test_zip_checks_detect_content_and_name_changes(self):
        source = self.root / "README.md"
        source.write_bytes(b"original")
        archive = MagicMock()
        archive.__enter__.return_value = archive
        archive.namelist.return_value = [source.name]
        archive.testzip.return_value = None
        archive.read.return_value = b"changed"
        with patch("zipfile.ZipFile", return_value=archive):
            with self.assertRaisesRegex(RuntimeError, "Hash mismatch"):
                package.verify_zip(self.root / "fake.zip", {source.name: source})
            archive.namelist.return_value = [source.name, source.name]
            with self.assertRaisesRegex(RuntimeError, "Unexpected file list"):
                package.verify_zip(self.root / "fake.zip", {source.name: source})

    def test_failed_replacement_rolls_back(self):
        updates = {}
        for name in ("a", "b", "c"):
            dest = self.root / "dist" / name
            dest.parent.mkdir(exist_ok=True)
            if name != "b":
                dest.write_bytes(b"verified")
            stage = self.qa / name
            stage.write_bytes(b"new")
            updates[dest] = stage
        replace = os.replace

        def fail_last(src, dest):
            if dest.name == "c":
                raise PermissionError("locked")
            replace(src, dest)

        with patch("os.replace", side_effect=fail_last):
            with self.assertRaisesRegex(PermissionError, "locked"):
                package.publish(self.root, updates)
        for name in ("a", "c"):
            self.assertEqual((self.root / "dist" / name).read_bytes(), b"verified")
        self.assertFalse((self.root / "dist/b").exists())


if __name__ == "__main__":
    unittest.main()
