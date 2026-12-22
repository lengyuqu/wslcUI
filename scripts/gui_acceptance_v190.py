#!/usr/bin/env python3
"""Fake 隔离 GUI 验收脚本（v1.9.0 容器详情与健康诊断）。

仅使用内存 Fake 后端与合成诊断数据，不连接真实 wslc、不读取真实容器 inspect。
设置/日志/模板目录全部隔离到临时目录；退出时校验未新增 wslc.exe 且应用诊断日志
不含合成敏感标记。

用法：
    python scripts/gui_acceptance_v190.py --exe <wslcUI.exe> --out docs/screenshots/v1.9.0 --scenario all
    python scripts/gui_acceptance_v190.py --exe <wslcUI.exe> --out <dir> --scenario main
"""
from __future__ import annotations

import argparse
import csv
import ctypes
import io
import os
import shutil
import subprocess
import tempfile
import time
from ctypes import wintypes
from pathlib import Path

try:
    ctypes.windll.shcore.SetProcessDpiAwareness(2)
except Exception:
    pass

from PIL import ImageGrab
from pywinauto import Application


def wslc_pids() -> set[int]:
    """只观察 wslc.exe 进程，不启动或操作真实容器。"""
    try:
        out = subprocess.check_output(
            ["tasklist", "/FI", "IMAGENAME eq wslc.exe", "/FO", "CSV", "/NH"],
            stderr=subprocess.DEVNULL, timeout=5,
        ).decode("mbcs", errors="replace")
        pids: set[int] = set()
        for row in csv.reader(io.StringIO(out)):
            if len(row) >= 2 and row[0].strip().lower() == "wslc.exe":
                try:
                    pids.add(int(row[1]))
                except ValueError:
                    pass
        return pids
    except Exception:
        return set()


class Session:
    def __init__(self, exe: str, env_extra: dict[str, str] | None = None,
                 theme: str | None = None, width: int = 1500, height: int = 1000):
        self.tmp = Path(tempfile.mkdtemp(prefix="wslcui-gui-v190-"))
        (self.tmp / "logs").mkdir()
        settings = self.tmp / "settings.json"
        if theme:
            settings.write_text('{"theme": "%s"}' % theme, encoding="utf-8")
        env = os.environ.copy()
        env.update({
            "WSLCUI_BACKEND": "fake",
            "WSLCUI_LOG_DIR": str(self.tmp / "logs"),
            "WSLCUI_SETTINGS_PATH": str(settings),
            "WSLCUI_TEMPLATES_DIR": str(self.tmp / "templates"),
            "WSLCUI_FAKE_LOG_AUTOPLAY": "0",
        })
        if env_extra:
            env.update(env_extra)
        self.wslc_before = wslc_pids()
        self.proc = subprocess.Popen([exe], env=env)
        self.pid = self.proc.pid
        self.app = None
        self.main = None
        deadline = time.time() + 25
        while time.time() < deadline:
            try:
                app = Application(backend="uia").connect(process=self.pid)
                wins = [w for w in app.windows() if w.window_text() == "wslcUI"]
                if wins:
                    self.app = app
                    self.main = wins[0]
                    break
            except Exception:
                pass
            time.sleep(0.3)
        if self.main is None:
            raise RuntimeError("主窗口未出现")
        self.resize(width, height)
        self.wait(lambda: any("已加载" in t for t in self.texts(self.main)), 25)

    def resize(self, width: int, height: int):
        user32 = ctypes.windll.user32
        user32.MoveWindow.argtypes = [
            wintypes.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.BOOL,
        ]
        r = self.main.rectangle()
        user32.MoveWindow(wintypes.HWND(int(self.main.handle)), r.left, r.top, width, height, True)
        time.sleep(0.8)

    def wait(self, cond, timeout=10.0, interval=0.15):
        deadline = time.time() + timeout
        last = None
        while time.time() < deadline:
            try:
                if cond():
                    return
            except Exception as ex:
                last = ex
            time.sleep(interval)
        raise TimeoutError(f"等待超时: {last}")

    @staticmethod
    def descendants(win, control_type=None):
        return win.descendants(control_type=control_type) if control_type else win.descendants()

    @classmethod
    def texts(cls, win):
        out = []
        for c in cls.descendants(win):
            try:
                if c.element_info.control_type in ("Text", "Edit", "Button", "TabItem", "ListItem", "CheckBox", "ComboBox"):
                    t = c.window_text()
                    if t:
                        out.append(t)
            except Exception:
                pass
        return out

    @classmethod
    def buttons(cls, win):
        result = []
        for c in cls.descendants(win, "Button"):
            try:
                r = c.rectangle()
                if r.width() > 0 and r.height() > 0:
                    result.append(c)
            except Exception:
                pass
        return result

    def click(self, win, text: str, *, enabled_only=True, index=0):
        found = []
        for b in self.buttons(win):
            if b.window_text() == text and (not enabled_only or b.is_enabled()):
                found.append(b)
        if len(found) <= index:
            raise RuntimeError(f"找不到按钮 {text!r}（找到 {len(found)} 个）")
        target = found[index]
        try:
            target.invoke()
        except Exception:
            try:
                target.click_input()
            except Exception:
                target.toggle()
        time.sleep(0.35)

    def click_auto(self, win, automation_id: str):
        control = self.control_by_auto_id(win, automation_id)
        if not control.is_enabled():
            raise RuntimeError(f"控件被禁用: {automation_id}")
        try:
            control.invoke()
        except Exception:
            control.click_input()
        time.sleep(0.35)

    def control_by_auto_id(self, win, automation_id: str):
        for c in self.descendants(win):
            try:
                if c.element_info.automation_id == automation_id and c.rectangle().width() > 0:
                    return c
            except Exception:
                pass
        raise RuntimeError(f"找不到 AutomationId={automation_id!r}")

    def auto_text(self, win, automation_id: str) -> str:
        try:
            return self.control_by_auto_id(win, automation_id).window_text()
        except Exception:
            return ""

    def wait_auto_text(self, win, automation_id: str, needle: str, timeout=10.0):
        self.wait(lambda: needle in self.auto_text(win, automation_id), timeout)

    def auto_exists(self, win, automation_id: str) -> bool:
        try:
            self.control_by_auto_id(win, automation_id)
            return True
        except Exception:
            return False

    def screenshot(self, win, path: Path):
        hwnd = int(win.handle)
        user32 = ctypes.windll.user32
        user32.SetWindowPos.argtypes = [
            wintypes.HWND, wintypes.HWND, ctypes.c_int, ctypes.c_int,
            ctypes.c_int, ctypes.c_int, ctypes.c_uint,
        ]
        user32.SetWindowPos.restype = wintypes.BOOL
        user32.BringWindowToTop.argtypes = [wintypes.HWND]
        user32.BringWindowToTop.restype = wintypes.BOOL
        user32.SetWindowPos(wintypes.HWND(hwnd), wintypes.HWND(-1), 0, 0, 0, 0,
                            0x0001 | 0x0002 | 0x0040)
        user32.BringWindowToTop(wintypes.HWND(hwnd))
        time.sleep(0.45)
        r = win.rectangle()
        ImageGrab.grab(bbox=(r.left, r.top, r.right, r.bottom), all_screens=True).save(path)
        user32.SetWindowPos(wintypes.HWND(hwnd), wintypes.HWND(-2), 0, 0, 0, 0,
                            0x0001 | 0x0002 | 0x0040)
        time.sleep(0.15)

    def open_containers(self):
        nav = [c for c in self.descendants(self.main, "ListItem") if c.window_text() == "容器"]
        if not nav:
            raise RuntimeError("找不到容器导航项")
        nav[0].select()
        time.sleep(0.6)

    def select_row(self, needle: str):
        for item in self.descendants(self.main, "ListItem"):
            try:
                if item.rectangle().width() < 300:
                    continue
                texts = [t.window_text() for t in item.descendants(control_type="Text")]
                if any(needle == t or needle in t for t in texts) or needle in item.window_text():
                    item.select()
                    time.sleep(0.55)
                    return True
            except Exception:
                pass
        return False

    def open_diagnostics_for(self, row_name: str):
        if not self.select_row(row_name):
            raise RuntimeError(f"找不到容器行 {row_name!r}")
        tabs = [c for c in self.descendants(self.main, "ListItem") if c.window_text() == "诊断"]
        if not tabs:
            raise RuntimeError("找不到详情分区「诊断」")
        try:
            tabs[0].select()
        except Exception:
            tabs[0].click_input()
        time.sleep(0.4)
        self.wait(lambda: self.auto_exists(self.main, "DiagStateTitle"), 8)

    def close_logs_if_open(self):
        if not self.auto_exists(self.main, "LogTargetText"):
            return
        # 日志抽屉全宽把手：WinUI 的 Run 内容让按钮 UIA 文本为空，按宽度/高度识别。
        wr = self.main.rectangle()
        for b in self.buttons(self.main):
            try:
                r = b.rectangle()
                if r.width() > wr.width() - 120 and r.height() < 80:
                    try:
                        b.invoke()
                    except Exception:
                        b.click_input()
                    time.sleep(0.4)
                    if not self.auto_exists(self.main, "LogTargetText"):
                        return
            except Exception:
                pass

    def scroll_detail_down(self):
        if self.auto_exists(self.main, "DiagViewLogsButton"):
            return
        refresh = self.control_by_auto_id(self.main, "DiagRefreshButton")
        refresh.set_focus()
        time.sleep(0.15)
        for _ in range(5):
            refresh.type_keys("{PGDN}")
            time.sleep(0.35)
            if self.auto_exists(self.main, "DiagViewLogsButton"):
                return
        raise RuntimeError("无法滚动到诊断底部")

    def scroll_detail_top(self):
        for _ in range(5):
            if self.auto_exists(self.main, "DiagRefreshButton"):
                r = self.control_by_auto_id(self.main, "DiagRefreshButton").rectangle()
                wr = self.main.rectangle()
                if r.top >= wr.top - 4 and r.bottom <= wr.bottom + 4:
                    return
            if self.auto_exists(self.main, "DiagViewLogsButton"):
                self.control_by_auto_id(self.main, "DiagViewLogsButton").set_focus()
                time.sleep(0.1)
            self.main.type_keys("{PGUP}")
            time.sleep(0.4)

    def scroll_until_visible(self, aid: str, max_pages: int = 6):
        for _ in range(max_pages):
            try:
                c = self.control_by_auto_id(self.main, aid)
                r = c.rectangle()
                wr = self.main.rectangle()
                if r.width() > 0 and r.top >= wr.top - 4 and r.bottom <= wr.bottom + 4:
                    return
            except Exception:
                pass
            try:
                focus = self.control_by_auto_id(self.main, "DiagRefreshButton")
                focus.set_focus()
            except Exception:
                if self.auto_exists(self.main, "DiagViewLogsButton"):
                    self.control_by_auto_id(self.main, "DiagViewLogsButton").set_focus()
            self.main.type_keys("{PGDN}")
            time.sleep(0.4)
        raise RuntimeError(f"无法滚动到 {aid}")

    def assert_within_window(self, aids, tolerance=6):
        wr = self.main.rectangle()
        for aid in aids:
            c = self.control_by_auto_id(self.main, aid)
            cr = c.rectangle()
            assert cr.left >= wr.left - tolerance and cr.right <= wr.right + tolerance and \
                   cr.top >= wr.top - tolerance and cr.bottom <= wr.bottom + tolerance, \
                f"{aid} 超出窗口: {cr} vs {wr}"

    def assert_kv_no_overlap(self, pairs):
        """标签和值必须是不同列且不重叠；值右边缘不能超出窗口。"""
        wr = self.main.rectangle()
        texts = []
        for c in self.descendants(self.main, "Text"):
            try:
                r = c.rectangle()
                if r.width() > 0 and r.height() > 0:
                    texts.append((c.window_text(), r))
            except Exception:
                pass
        for label, aid in pairs:
            value = self.control_by_auto_id(self.main, aid)
            vr = value.rectangle()
            candidates = []
            for text, r in texts:
                if text != label:
                    continue
                if r.top <= vr.bottom and r.bottom >= vr.top and r.left < vr.left:
                    candidates.append(r)
            assert candidates, f"找不到与 {aid} 同行的标签 {label!r}"
            lr = max(candidates, key=lambda r: r.right)
            assert lr.right <= vr.left + 2, f"标签 {label!r} 与值 {aid} 重叠: label={lr} value={vr}"
            assert vr.right <= wr.right + 4, f"{aid} 值超出窗口: {vr} vs {wr}"

    def close(self):
        try:
            if self.main is not None:
                closed = False
                for b in self.buttons(self.main):
                    try:
                        if b.element_info.automation_id == "Close":
                            b.invoke()
                            closed = True
                            break
                    except Exception:
                        pass
                if not closed:
                    self.main.close()
        except Exception:
            pass
        try:
            self.proc.wait(timeout=8)
        except Exception:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=3)
            except Exception:
                self.proc.kill()
        new_wslc = wslc_pids() - self.wslc_before
        if new_wslc:
            raise AssertionError(f"Fake 验收期间出现新的 wslc.exe 进程: {sorted(new_wslc)}")
        for p in (self.tmp / "logs").glob("*"):
            if p.is_file():
                content = p.read_text(encoding="utf-8", errors="replace")
                for marker in ("HEALTH_OUTPUT_SENTINEL", "TOKEN_SECRET_SENTINEL",
                               "PRIVATE_PATH_SENTINEL", "合成实时日志", "合成缓存日志"):
                    if marker in content:
                        raise AssertionError(f"应用诊断日志包含合成敏感标记 {marker!r}: {p.name}")
        shutil.rmtree(self.tmp, ignore_errors=True)


KV_TOP = [
    ("可信身份", "DiagIdentity"), ("运行状态", "DiagSummaryStatus"),
    ("退出码", "DiagExitCode"), ("开始时间", "DiagStartedAt"),
    ("结束时间", "DiagFinishedAt"), ("重启次数", "DiagRestartCount"),
    ("健康状态", "DiagHealthStatus"), ("最近检查", "DiagHealthSummary"),
    ("镜像", "DiagImage"), ("网络", "DiagNetworks"), ("端口", "DiagPorts"),
]
KV_BOTTOM = [("挂载", "DiagMounts"), ("资源限制", "DiagResourceLimits")]


def open_default_diag(exe: str, out: Path, env_extra: dict[str, str] | None, theme: str = "Dark"):
    s = Session(exe, env_extra=env_extra, theme=theme)
    s.open_containers()
    s.open_diagnostics_for("web")
    return s


def run_main(exe: str, out: Path):
    s = open_default_diag(exe, out, None)
    try:
        s.wait_auto_text(s.main, "DiagStateTitle", "诊断可用", 8)
        assert s.auto_text(s.main, "DiagSummaryStatus") == "运行中"
        assert s.auto_text(s.main, "DiagHealthStatus") == "健康"
        assert "退出码 0" in s.auto_text(s.main, "DiagHealthSummary")
        assert "输出原文已隐藏" in s.auto_text(s.main, "DiagHealthSummary")
        assert "nginx:latest" == s.auto_text(s.main, "DiagImage")
        assert "bridge" in s.auto_text(s.main, "DiagNetworks")
        assert "127.0.0.1:8080" in s.auto_text(s.main, "DiagPorts")
        assert "web" in s.auto_text(s.main, "DiagTargetDisplay")
        assert "尚未采集" not in s.auto_text(s.main, "DiagCollectedAt")
        s.assert_kv_no_overlap(KV_TOP)
        s.scroll_detail_down()
        assert "卷 web-data" in s.auto_text(s.main, "DiagMounts")
        assert "内存限制：512 MiB" in s.auto_text(s.main, "DiagResourceLimits")
        s.assert_kv_no_overlap(KV_BOTTOM)
        s.screenshot(s.main, out / "01-diagnostics-running-healthy-dark.png")

        # 从诊断进入已有日志抽屉
        s.click_auto(s.main, "DiagViewLogsButton")
        s.wait(lambda: s.auto_exists(s.main, "LogTargetText"), 8)
        s.wait_auto_text(s.main, "LogStatusText", "历史日志已加载", 8)
        assert "web" in s.auto_text(s.main, "LogTargetText")
        assert "请求示例 GET" in "\n".join(s.texts(s.main))
        s.screenshot(s.main, out / "02-diagnostics-to-logs-dark.png")
        s.close_logs_if_open()
        s.scroll_detail_top()

        # 主动刷新：旧值先清空，随后重新采集
        before = s.auto_text(s.main, "DiagCollectedAt")
        time.sleep(1.05)
        s.click_auto(s.main, "DiagRefreshButton")
        s.wait_auto_text(s.main, "DiagStateTitle", "诊断可用", 8)
        s.wait(lambda: s.auto_text(s.main, "DiagCollectedAt") != before, 5)
        s.scroll_detail_top()
        s.wait_auto_text(s.main, "DiagHealthStatus", "健康", 5)

        # A/B 切换：db 默认无健康检查、正常退出
        if not s.select_row("db"):
            raise RuntimeError("找不到 db 行")
        s.wait_auto_text(s.main, "DiagStateTitle", "未配置健康检查", 8)
        assert "db" in s.auto_text(s.main, "DiagTargetDisplay")
        assert s.auto_text(s.main, "DiagSummaryStatus") == "已停止（正常退出）"
        assert s.auto_text(s.main, "DiagExitCode") == "0"
        assert s.auto_text(s.main, "DiagHealthStatus") == "未配置健康检查"
        assert "未配置健康检查" in s.auto_text(s.main, "DiagHealthSummary")
        assert s.auto_text(s.main, "DiagFinishedAt") != "不可用"
        s.scroll_detail_down()
        assert "宿主路径已隐藏" in s.auto_text(s.main, "DiagMounts")
        s.screenshot(s.main, out / "03-diagnostics-stopped-nohealth-dark.png")

        # 查看挂载入口回到已有挂载分区
        s.click_auto(s.main, "DiagMountsButton")
        s.wait(lambda: not s.auto_exists(s.main, "DiagStateTitle"), 5)
        s.screenshot(s.main, out / "03b-diagnostics-to-mounts-dark.png")
        print("MAIN_GUI_OK")
    finally:
        s.close()


def run_loading(exe: str, out: Path):
    s = Session(exe, env_extra={"WSLCUI_FAKE_DIAGNOSTIC_DELAY_MS": "1400"}, theme="Dark")
    try:
        s.open_containers()
        if not s.select_row("web"):
            raise RuntimeError("找不到 web 行")
        tabs = [c for c in s.descendants(s.main, "ListItem") if c.window_text() == "诊断"]
        tabs[0].select()
        s.wait_auto_text(s.main, "DiagStateTitle", "加载中", 3)
        assert "正在读取" in s.auto_text(s.main, "DiagStateMessage")
        assert not s.auto_exists(s.main, "DiagExitCode")
        s.screenshot(s.main, out / "04-diagnostics-loading-dark.png")
        s.wait_auto_text(s.main, "DiagStateTitle", "诊断可用", 8)
        assert s.auto_text(s.main, "DiagHealthStatus") == "健康"
        print("LOADING_GUI_OK")
    finally:
        s.close()


def run_unhealthy(exe: str, out: Path):
    s = open_default_diag(exe, out, {"WSLCUI_FAKE_DIAGNOSTIC_SCENARIO": "UnhealthyRunning"})
    try:
        s.wait_auto_text(s.main, "DiagStateTitle", "诊断可用", 8)
        assert s.auto_text(s.main, "DiagHealthStatus") == "不健康"
        assert "退出码 1" in s.auto_text(s.main, "DiagHealthSummary")
        assert "连续失败 2 次" in s.auto_text(s.main, "DiagHealthSummary")
        s.assert_kv_no_overlap(KV_TOP)
        s.scroll_detail_down()
        assert "不代表已确认根因" in s.auto_text(s.main, "DiagSuggestions")
        assert "查看日志" in s.auto_text(s.main, "DiagSuggestions")
        s.assert_kv_no_overlap(KV_BOTTOM)
        s.screenshot(s.main, out / "05-diagnostics-unhealthy-dark.png")
        print("UNHEALTHY_GUI_OK")
    finally:
        s.close()


def run_abnormal(exe: str, out: Path):
    s = Session(exe, env_extra={"WSLCUI_FAKE_DIAGNOSTIC_DB_SCENARIO": "AbnormalExit"}, theme="Dark")
    try:
        s.open_containers()
        s.open_diagnostics_for("db")
        s.wait_auto_text(s.main, "DiagStateTitle", "诊断可用", 8)
        assert s.auto_text(s.main, "DiagSummaryStatus") == "异常退出（退出码 137）"
        assert s.auto_text(s.main, "DiagExitCode") == "137"
        assert s.auto_text(s.main, "DiagRestartCount") == "2"
        assert s.auto_text(s.main, "DiagHealthStatus") == "不健康"
        s.assert_kv_no_overlap(KV_TOP)
        s.scroll_detail_down()
        assert "不代表已确认根因" in s.auto_text(s.main, "DiagSuggestions")
        s.assert_kv_no_overlap(KV_BOTTOM)
        s.screenshot(s.main, out / "06-diagnostics-abnormal-exit-dark.png")
        print("ABNORMAL_GUI_OK")
    finally:
        s.close()


def run_nohealth(exe: str, out: Path):
    s = open_default_diag(exe, out, {"WSLCUI_FAKE_DIAGNOSTIC_SCENARIO": "NoHealthCheck"})
    try:
        s.wait_auto_text(s.main, "DiagStateTitle", "未配置健康检查", 8)
        assert s.auto_text(s.main, "DiagHealthStatus") == "未配置健康检查"
        assert "未配置健康检查" in s.auto_text(s.main, "DiagHealthSummary")
        assert s.auto_text(s.main, "DiagSummaryStatus") == "运行中"
        s.screenshot(s.main, out / "07-diagnostics-nohealth-dark.png")
        print("NOHEALTH_GUI_OK")
    finally:
        s.close()


def run_partial(exe: str, out: Path):
    s = open_default_diag(exe, out, {"WSLCUI_FAKE_DIAGNOSTIC_SCENARIO": "PartialFailure"})
    try:
        s.wait_auto_text(s.main, "DiagStateTitle", "部分可用", 8)
        assert s.auto_text(s.main, "DiagExitCode") == "137"
        assert s.auto_text(s.main, "DiagFinishedAt") == "数据无效"
        assert s.auto_text(s.main, "DiagRestartCount") == "数据无效"
        assert s.auto_text(s.main, "DiagHealthStatus") == "不可用"
        assert s.auto_text(s.main, "DiagPorts") == "不可用"
        s.scroll_detail_down()
        assert "无效字段" in s.auto_text(s.main, "DiagPartialNotice")
        assert "不可用字段" in s.auto_text(s.main, "DiagPartialNotice")
        s.assert_kv_no_overlap(KV_BOTTOM)
        s.screenshot(s.main, out / "08-diagnostics-partial-dark.png")
        print("PARTIAL_GUI_OK")
    finally:
        s.close()


def run_missing(exe: str, out: Path):
    s = open_default_diag(exe, out, {"WSLCUI_FAKE_DIAGNOSTIC_SCENARIO": "MissingFields"})
    try:
        s.wait_auto_text(s.main, "DiagStateTitle", "部分可用", 8)
        for aid in ("DiagImage", "DiagNetworks", "DiagPorts"):
            assert s.auto_text(s.main, aid) == "不可用", f"{aid}={s.auto_text(s.main, aid)!r}"
        s.scroll_detail_down()
        for aid in ("DiagMounts", "DiagResourceLimits"):
            assert s.auto_text(s.main, aid) == "不可用", f"{aid}={s.auto_text(s.main, aid)!r}"
        assert "不可用字段" in s.auto_text(s.main, "DiagPartialNotice")
        s.screenshot(s.main, out / "09-diagnostics-missing-fields-dark.png")
        print("MISSING_GUI_OK")
    finally:
        s.close()


def run_error(exe: str, out: Path):
    s = open_default_diag(exe, out, {"WSLCUI_FAKE_DIAGNOSTIC_FAIL_ONCE": "1"})
    try:
        s.wait_auto_text(s.main, "DiagStateTitle", "查询失败", 8)
        assert "读取诊断信息失败" in s.auto_text(s.main, "DiagStateMessage")
        assert not s.auto_exists(s.main, "DiagExitCode")
        assert not s.auto_exists(s.main, "DiagHealthStatus")
        s.screenshot(s.main, out / "10-diagnostics-query-failed-dark.png")
        s.click_auto(s.main, "DiagRefreshButton")
        s.wait_auto_text(s.main, "DiagStateTitle", "诊断可用", 8)
        assert s.auto_text(s.main, "DiagExitCode") == "运行中（尚未退出）"
        assert s.auto_text(s.main, "DiagHealthStatus") == "健康"
        s.screenshot(s.main, out / "11-diagnostics-recovered-dark.png")
        print("ERROR_GUI_OK")
    finally:
        s.close()


def run_target(exe: str, out: Path):
    s = open_default_diag(exe, out, {"WSLCUI_FAKE_DIAGNOSTIC_REPLACE_WEB": "1"})
    try:
        s.wait_auto_text(s.main, "DiagStateTitle", "目标已失效", 8)
        assert "不存在或已被同名重建" in s.auto_text(s.main, "DiagStateMessage")
        assert not s.auto_exists(s.main, "DiagExitCode")
        assert not s.auto_exists(s.main, "DiagViewLogsButton")
        s.screenshot(s.main, out / "12-diagnostics-target-invalid-dark.png")
        print("TARGET_GUI_OK")
    finally:
        s.close()


def run_unsupported(exe: str, out: Path):
    s = open_default_diag(exe, out, {"WSLCUI_FAKE_DIAGNOSTIC_UNSUPPORTED": "1"})
    try:
        s.wait_auto_text(s.main, "DiagStateTitle", "后端不支持", 8)
        assert "当前后端不支持容器诊断" in s.auto_text(s.main, "DiagStateMessage")
        assert not s.auto_exists(s.main, "DiagExitCode")
        assert s.auto_exists(s.main, "DiagViewLogsButton")
        s.click_auto(s.main, "DiagViewLogsButton")
        s.wait_auto_text(s.main, "LogStatusText", "历史日志已加载", 8)
        s.screenshot(s.main, out / "13-diagnostics-unsupported-dark.png")
        print("UNSUPPORTED_GUI_OK")
    finally:
        s.close()


def run_light(exe: str, out: Path):
    s = open_default_diag(exe, out, {"WSLCUI_FAKE_DIAGNOSTIC_SCENARIO": "UnhealthyRunning"}, theme="Light")
    try:
        s.wait_auto_text(s.main, "DiagStateTitle", "诊断可用", 8)
        assert s.auto_text(s.main, "DiagHealthStatus") == "不健康"
        s.assert_kv_no_overlap(KV_TOP)
        s.scroll_detail_down()
        assert "不代表已确认根因" in s.auto_text(s.main, "DiagSuggestions")
        s.assert_kv_no_overlap(KV_BOTTOM)
        s.screenshot(s.main, out / "14-diagnostics-light.png")
        print("LIGHT_GUI_OK")
    finally:
        s.close()


def run_compact(exe: str, out: Path):
    s = open_default_diag(exe, out, {"WSLCUI_FAKE_DIAGNOSTIC_SCENARIO": "UnhealthyRunning"}, theme="Dark")
    try:
        s.wait_auto_text(s.main, "DiagStateTitle", "诊断可用", 8)
        for width, height, name in [(800, 688, "15-compact-800x688.png"),
                                    (667, 573, "16-compact-667x573.png")]:
            s.resize(width, height)
            wr = s.main.rectangle()
            assert wr.width() <= width + 20 and wr.height() <= height + 20, f"窗口未缩放: {wr}"
            s.scroll_detail_top()
            top_aids = ["DiagTargetDisplay", "DiagRefreshButton", "DiagStateTitle",
                        "DiagStateMessage", "DiagCollectedAt", "DiagIdentity", "DiagSummaryStatus"]
            if width >= 800:
                top_aids += ["DiagExitCode", "DiagStartedAt", "DiagFinishedAt"]
            s.assert_within_window(top_aids)
            pairs = [("可信身份", "DiagIdentity"), ("运行状态", "DiagSummaryStatus")]
            if width >= 800:
                pairs += [("退出码", "DiagExitCode"), ("开始时间", "DiagStartedAt")]
            s.assert_kv_no_overlap(pairs)
            assert "运行中" == s.auto_text(s.main, "DiagSummaryStatus")
            s.screenshot(s.main, out / name)
            s.scroll_until_visible("DiagHealthStatus")
            assert "不健康" == s.auto_text(s.main, "DiagHealthStatus")
            s.assert_within_window(["DiagHealthStatus"])
            s.screenshot(s.main, out / name.replace(".png", "-bottom.png"))
            s.scroll_detail_top()
        print("COMPACT_GUI_OK")
    finally:
        s.close()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", required=True)
    ap.add_argument("--out", default="docs/screenshots/v1.9.0")
    ap.add_argument("--scenario", default="all",
                    choices=["all", "main", "loading", "unhealthy", "abnormal", "nohealth",
                             "partial", "missing", "error", "target", "unsupported", "light", "compact"])
    args = ap.parse_args()
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    exe = str(Path(args.exe).resolve())
    runs = {
        "main": run_main, "loading": run_loading, "unhealthy": run_unhealthy,
        "abnormal": run_abnormal, "nohealth": run_nohealth, "partial": run_partial,
        "missing": run_missing, "error": run_error, "target": run_target,
        "unsupported": run_unsupported, "light": run_light, "compact": run_compact,
    }
    selected = list(runs) if args.scenario == "all" else [args.scenario]
    for name in selected:
        print(f"--- scenario {name} ---", flush=True)
        runs[name](exe, out)


if __name__ == "__main__":
    main()
