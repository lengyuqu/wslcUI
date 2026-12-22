#!/usr/bin/env python3
"""verify-container-isolation.ps1 的安全边界 / 身份复核 / 清理 / 结果分类测试。

全部使用隔离临时目录与 Fake wslc.exe（scripts/tests/fake_wslc/FakeWslc.cs），
不调用真实 wslc，不接触任何容器、镜像、卷或网络。
运行：python -m unittest discover -s scripts/tests -p "test_*.py" -v
"""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "scripts" / "verify-container-isolation.ps1"
FAKE_SRC = ROOT / "scripts" / "tests" / "fake_wslc" / "FakeWslc.cs"
CSC = Path(r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe")


def find_report(reports: Path) -> dict:
    candidates = sorted(reports.glob("*/summary.json"))
    if len(candidates) != 1:
        raise AssertionError(f"expected exactly one summary.json under {reports}, got {candidates}")
    return json.loads(candidates[0].read_text(encoding="utf-8"))


def read_calls(state: Path) -> list[list[str]]:
    path = state / "calls.log"
    if not path.exists():
        return []
    return [line.split("\t") for line in path.read_text(encoding="utf-8").splitlines() if line.strip()]


def result_map(report: dict) -> dict[str, dict]:
    return {item["id"]: item for item in report["results"]}


class IsolationToolTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        if not CSC.exists():
            raise RuntimeError(f"csc.exe not found: {CSC}")
        cls._build_dir = Path(tempfile.mkdtemp(prefix="fake-wslc-build-"))
        cls.fake_exe = cls._build_dir / "fake-wslc.exe"
        proc = subprocess.run(
            [str(CSC), "/nologo", f"/out:{cls.fake_exe}", str(FAKE_SRC)],
            capture_output=True, text=True, timeout=120,
        )
        if proc.returncode != 0:
            raise RuntimeError(f"fake wslc compile failed: {proc.stdout}\n{proc.stderr}")

    @classmethod
    def tearDownClass(cls) -> None:
        shutil.rmtree(cls._build_dir, ignore_errors=True)

    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory(prefix="wslcui-iso-test-")
        self.tmp_path = Path(self._tmp.name)
        self.state = self.tmp_path / "state"
        self.state.mkdir()
        self.reports = self.tmp_path / "reports"
        self.reports.mkdir()

    def tearDown(self) -> None:
        # 清理脚本按设计留在系统临时目录中的本轮目录（例如 -KeepResources 测试），
        # 只删除名称带本轮 runId 的隔离目录，不触碰其他临时文件。
        try:
            for report_file in self.reports.glob("*/summary.json"):
                run_id = json.loads(report_file.read_text(encoding="utf-8")).get("runId", "")
                if re.fullmatch(r"v200-[0-9a-f]{8}", run_id):
                    for prefix in ("wslcui-iso-tmp-", "wslcui-iso-host-"):
                        target = Path(tempfile.gettempdir()) / (prefix + run_id)
                        if target.is_dir():
                            shutil.rmtree(target, ignore_errors=True)
        finally:
            self._tmp.cleanup()

    def run_tool(self, extra: list[str] | None = None, behavior: dict[str, str] | None = None,
                 timeout: int = 120, include_defaults: bool = True) -> tuple[subprocess.CompletedProcess, dict | None]:
        if behavior:
            (self.state / "behavior.txt").write_text(
                "".join(f"{k}={v}\n" for k, v in behavior.items()), encoding="utf-8")
        args = ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(SCRIPT),
                "-WslcExe", str(self.fake_exe), "-ReportDir", str(self.reports)]
        if include_defaults:
            args += ["-TestImage", "alpine:latest", "-IsolationScope", "unit-test-isolated-env",
                     "-ConfirmIsolatedEnvironment"]
        if extra:
            args += extra
        env = os.environ.copy()
        env["FAKE_WSLC_STATE"] = str(self.state)
        env.pop("WSLCUI_WSLC_EXE", None)
        proc = subprocess.run(args, cwd=str(ROOT), env=env, capture_output=True, timeout=timeout)
        report = None
        if list(self.reports.glob("*/summary.json")):
            report = find_report(self.reports)
        return proc, report

    def test_refuses_without_confirmation_scope_or_image(self) -> None:
        cases = [
            ["-TestImage", "alpine:latest", "-IsolationScope", "x"],
            ["-TestImage", "alpine:latest", "-ConfirmIsolatedEnvironment"],
            ["-IsolationScope", "x", "-ConfirmIsolatedEnvironment"],
            ["-TestImage", "-rf", "-IsolationScope", "x", "-ConfirmIsolatedEnvironment"],
            ["-TestImage", "alpine latest", "-IsolationScope", "x", "-ConfirmIsolatedEnvironment"],
        ]
        for args in cases:
            proc, report = self.run_tool(extra=args, include_defaults=False)
            self.assertEqual(proc.returncode, 2, f"args={args} stdout={proc.stdout!r} stderr={proc.stderr!r}")
            self.assertIsNone(report)
            self.assertEqual(read_calls(self.state), [], f"refusal must not invoke wslc: {args}")

    def test_happy_path_core_items_pass_and_cleans_up(self) -> None:
        proc, report = self.run_tool()
        self.assertIsNotNone(report, proc.stdout.decode("utf-8", "replace") + proc.stderr.decode("utf-8", "replace"))
        self.assertEqual(proc.returncode, 0, json.dumps(report, ensure_ascii=False, indent=2))
        self.assertEqual(report["summary"]["overall"], "PASS")
        self.assertEqual(report["summary"]["fail"], 0)
        self.assertEqual(report["summary"]["notRun"], 0)
        st = {k: v["status"] for k, v in result_map(report).items()}
        for item in ["env.version", "image.preflight", "preflight.names", "create.cidfile",
                     "create.list", "create.identity", "lifecycle.start", "logs.history",
                     "logs.tail", "logs.range", "logs.follow-active", "logs.follow-stop",
                     "lifecycle.stop", "lifecycle.start-again", "lifecycle.restart",
                     "lifecycle.stop-final", "lifecycle.remove", "run.cidfile", "run.identity",
                     "run.running", "run.logs-history", "diagnostics.inspect", "diagnostics.fields",
                     "logs.exited-history", "run.remove", "cleanup.containers", "cleanup.tempfiles"]:
            self.assertEqual(st[item], "PASS", f"{item}: {result_map(report)[item]}")
        for item in ["resources.volume", "resources.network", "resources.hostdir", "resources.port",
                     "lifecycle.exec", "lifecycle.cp", "lifecycle.attach", "run.resources",
                     "cleanup.volume", "cleanup.network", "cleanup.hostdir"]:
            self.assertEqual(st[item], "SKIP", f"{item}: {result_map(report)[item]}")

        calls = read_calls(self.state)
        flat = [" ".join(c) for c in calls]
        self.assertTrue(any(c.startswith("create ") for c in flat))
        self.assertTrue(any(c.startswith("run -d ") for c in flat))
        self.assertTrue(any(c.startswith("rm ") for c in flat))
        self.assertFalse(any("prune" in c for c in flat), "must never call prune")
        self.assertFalse(any(c.startswith("pull") or c.startswith("push") or "image\trm" in c for c in flat),
                         "must never pull/push/remove images")
        # 清理后 Fake 状态应为空
        self.assertFalse((self.state / "containers.txt").exists() and (self.state / "containers.txt").read_text().strip())
        cleanup = report["cleanup"]
        self.assertEqual(cleanup["overall"], "PASS")
        self.assertEqual(cleanup["manualRecovery"], [])
        self.assertEqual(cleanup["items"], [], "main flow already removed both containers")
        # 报告不得包含 inspect 的敏感原文或环境变量值
        raw = json.dumps(report, ensure_ascii=False)
        for sentinel in ["FAKE_SECRET", "DO_NOT_REPORT", "FAKE_HEALTH_OUTPUT_SENTINEL",
                         "FAKE_CMD_SENTINEL", "FAKE_LABEL_SENTINEL", "HostConfig\":{"]:
            self.assertNotIn(sentinel, raw, f"report leaked {sentinel}")

    def test_optional_resources_exec_cp_and_cleanup_pass(self) -> None:
        proc, report = self.run_tool(extra=[
            "-UseTemporaryVolume", "-UseTemporaryNetwork", "-UseTemporaryHostDir",
            "-UsePortMapping", "-UseExec", "-UseCp",
        ])
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 0, json.dumps(report, ensure_ascii=False, indent=2))
        st = {k: v["status"] for k, v in result_map(report).items()}
        for item in ["resources.volume", "resources.network", "resources.hostdir", "resources.port",
                     "run.resources", "lifecycle.exec", "lifecycle.cp", "cleanup.volume",
                     "cleanup.network", "cleanup.hostdir", "cleanup.containers", "cleanup.tempfiles"]:
            self.assertEqual(st[item], "PASS", f"{item}: {result_map(report)[item]}")
        calls = [" ".join(c) for c in read_calls(self.state)]
        self.assertTrue(any(c.startswith("volume create") for c in calls))
        self.assertTrue(any(c.startswith("volume remove") for c in calls))
        self.assertTrue(any(c.startswith("network create") for c in calls))
        self.assertTrue(any(c.startswith("network remove") for c in calls))
        self.assertTrue(any(c.startswith("container cp") for c in calls))
        self.assertEqual(report["cleanup"]["overall"], "PASS")
        self.assertTrue(all(i["status"] == "Cleaned" for i in report["cleanup"]["items"]))
        # 宿主目录/临时目录都被清理，但报告目录保留
        leftovers = [p.name for p in Path(tempfile.gettempdir()).glob(f"wslcui-iso-*-{report['runId']}")]
        self.assertEqual(leftovers, [])
        self.assertTrue(list(self.reports.glob("*/summary.json")))

    def test_name_conflict_aborts_before_any_write(self) -> None:
        proc, report = self.run_tool(behavior={"name_conflict": "1"})
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1)
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["preflight.names"], "FAIL")
        self.assertEqual(st["create.cidfile"], "NOT RUN")
        calls = [" ".join(c) for c in read_calls(self.state)]
        self.assertFalse(any(c.startswith("create") or c.startswith("run") or c.startswith("rm") for c in calls))
        self.assertEqual(report["cleanup"]["items"], [])

    def test_list_failure_aborts_without_writes(self) -> None:
        proc, report = self.run_tool(behavior={"fail_list": "1"})
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1)
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["preflight.names"], "FAIL")
        calls = [" ".join(c) for c in read_calls(self.state)]
        self.assertFalse(any(c.startswith("create") or c.startswith("run") for c in calls))

    def test_unknown_test_image_rejected_without_writes(self) -> None:
        proc, report = self.run_tool(extra=["-TestImage", "missing:latest", "-IsolationScope", "x", "-ConfirmIsolatedEnvironment"],
                                     include_defaults=False)
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1)
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["image.preflight"], "FAIL")
        self.assertEqual(st["create.cidfile"], "NOT RUN")
        calls = [" ".join(c) for c in read_calls(self.state)]
        self.assertFalse(any(c.startswith("create") or c.startswith("run") for c in calls))

    def test_create_failure_is_not_retried_and_not_deleted(self) -> None:
        proc, report = self.run_tool(behavior={"fail_create": "1"})
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1)
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["create.cidfile"], "FAIL")
        self.assertEqual(st["lifecycle.start"], "NOT RUN")
        calls = [" ".join(c) for c in read_calls(self.state)]
        self.assertEqual(sum(1 for c in calls if c.startswith("create")), 1, "create must not be retried")
        self.assertFalse(any(c.startswith("rm") for c in calls), "must not auto-delete on failure")
        self.assertEqual(st["cleanup.containers"], "PASS")
        self.assertEqual(report["cleanup"]["items"][0]["status"], "NotCreated")

    def test_timeout_marks_not_run_and_cleans_up(self) -> None:
        proc, report = self.run_tool(behavior={"hang_create": "1"}, extra=["-TimeoutSeconds", "10"], timeout=60)
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1)
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["create.cidfile"], "FAIL")
        self.assertIn("超时", result_map(report)["create.cidfile"]["detail"])
        self.assertEqual(st["lifecycle.start"], "NOT RUN")
        self.assertGreaterEqual(report["summary"]["notRun"], 1)
        self.assertIn("超时", report["abortReason"])
        calls = [" ".join(c) for c in read_calls(self.state)]
        self.assertFalse(any(c.startswith("rm") for c in calls))

    def test_missing_cidfile_keeps_container_and_gives_manual_recovery(self) -> None:
        proc, report = self.run_tool(behavior={"cidfile_missing": "1"})
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1)
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["create.cidfile"], "FAIL")
        self.assertEqual(st["cleanup.containers"], "FAIL")
        calls = [" ".join(c) for c in read_calls(self.state)]
        self.assertFalse(any(c.startswith("rm") for c in calls), "must not delete by name without trusted id")
        self.assertEqual(report["cleanup"]["overall"], "FAIL")
        items = report["cleanup"]["items"]
        self.assertTrue(any(i["status"] == "IdentityUncertain" and "manualRecovery" in i for i in items))
        self.assertTrue(report["cleanup"]["manualRecovery"])
        # Fake 状态里容器仍在（未被盲删）
        self.assertTrue((self.state / "containers.txt").read_text().strip())

    def test_inspect_identity_mismatch_blocks_mutations_and_keeps_resource(self) -> None:
        proc, report = self.run_tool(behavior={"inspect_mismatch": "1"})
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1)
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["create.identity"], "FAIL")
        self.assertEqual(st["lifecycle.start"], "NOT RUN")
        calls = [" ".join(c) for c in read_calls(self.state)]
        self.assertFalse(any(c.startswith("start") or c.startswith("stop") or c.startswith("rm") for c in calls))
        self.assertEqual(st["cleanup.containers"], "FAIL")
        self.assertEqual(report["cleanup"]["overall"], "FAIL")

    def test_inspect_minimal_with_name_only_is_accepted(self) -> None:
        proc, report = self.run_tool(behavior={"inspect_minimal": "1"})
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1, json.dumps(report, ensure_ascii=False, indent=2))
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["create.identity"], "PASS")
        self.assertEqual(st["diagnostics.fields"], "FAIL")

    def test_inspect_without_identity_is_fail(self) -> None:
        proc, report = self.run_tool(behavior={"inspect_no_identity": "1"})
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1)
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["create.identity"], "FAIL")
        self.assertEqual(st["lifecycle.start"], "NOT RUN")
        calls = [" ".join(c) for c in read_calls(self.state)]
        self.assertFalse(any(c.startswith("rm") for c in calls))

    def test_logs_failure_is_classified_fail(self) -> None:
        proc, report = self.run_tool(behavior={"fail_logs": "1"})
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1)
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["logs.history"], "FAIL")
        self.assertEqual(st["logs.tail"], "FAIL")
        self.assertEqual(st["logs.range"], "FAIL")
        self.assertEqual(st["logs.follow-active"], "PASS")
        self.assertEqual(st["lifecycle.remove"], "PASS")

    def test_missing_optional_diagnostics_fields_are_skip_not_pass(self) -> None:
        proc, report = self.run_tool(behavior={"inspect_missing_optional": "1"})
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 0, json.dumps(report, ensure_ascii=False, indent=2))
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["diagnostics.fields"], "SKIP")
        fields = report["diagnostics"]["fields"]
        self.assertEqual(fields["State.Status"], "Present")
        self.assertEqual(fields["HostConfig.ShmSize"], "Missing")
        self.assertEqual(fields["HostConfig.PidsLimit"], "Missing")
        self.assertEqual(st["run.remove"], "PASS")

    def test_rm_failure_is_fail_and_reports_manual_recovery(self) -> None:
        proc, report = self.run_tool(behavior={"fail_rm": "1"})
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 1)
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["lifecycle.remove"], "FAIL")
        self.assertEqual(st["run.remove"], "FAIL")
        self.assertEqual(st["cleanup.containers"], "FAIL")
        self.assertEqual(report["cleanup"]["overall"], "FAIL")
        self.assertTrue(report["cleanup"]["manualRecovery"])
        self.assertTrue(any(i["status"] == "CleanupFailed" for i in report["cleanup"]["items"]))

    def test_keep_resources_skips_cleanup_and_preserves_manual_info(self) -> None:
        proc, report = self.run_tool(extra=["-KeepResources"])
        self.assertIsNotNone(report)
        self.assertEqual(proc.returncode, 0, json.dumps(report, ensure_ascii=False, indent=2))
        st = {k: v["status"] for k, v in result_map(report).items()}
        self.assertEqual(st["cleanup.containers"], "SKIP")
        calls = [" ".join(c) for c in read_calls(self.state)]
        self.assertFalse(any(c.startswith("rm") for c in calls), "KeepResources must not delete")
        self.assertTrue(report["cleanup"]["manualRecovery"])
        self.assertTrue(any(i["status"] == "Retained" for i in report["cleanup"]["items"]))

    def test_report_and_unrelated_temp_directories_are_never_deleted(self) -> None:
        sentinel_report = self.reports / "keep-me.txt"
        sentinel_report.write_text("keep", encoding="utf-8")
        sibling = Path(tempfile.gettempdir()) / "wslcui-iso-host-unrelated-sentinel"
        sibling.mkdir(exist_ok=True)
        try:
            proc, report = self.run_tool()
            self.assertEqual(proc.returncode, 0)
            self.assertTrue(sentinel_report.exists())
            self.assertEqual(sentinel_report.read_text(encoding="utf-8"), "keep")
            self.assertTrue(sibling.exists(), "unrelated temp directory must not be touched")
            self.assertTrue(list(self.reports.glob("*/summary.json")))
        finally:
            shutil.rmtree(sibling, ignore_errors=True)


if __name__ == "__main__":
    unittest.main()
