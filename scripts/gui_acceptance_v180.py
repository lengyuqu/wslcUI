#!/usr/bin/env python3
"""Fake 隔离 GUI 验收脚本（v1.8.0 容器日志查看与实时跟踪）。

仅使用内存 Fake 后端与合成日志，不连接真实 wslc 资源，不读取真实用户日志。
依赖 pywinauto、Pillow。设置/日志/模板目录全部隔离到临时目录，退出时校验
应用诊断日志中没有写入合成日志内容。

用法：
    python scripts/gui_acceptance_v180.py --exe <wslcUI.exe> --out docs/screenshots/v1.8.0 --scenario main
    python scripts/gui_acceptance_v180.py --exe <wslcUI.exe> --out <dir> --scenario light
    python scripts/gui_acceptance_v180.py --exe <wslcUI.exe> --out <dir> --scenario compact
    python scripts/gui_acceptance_v180.py --exe <wslcUI.exe> --out <dir> --scenario error
    python scripts/gui_acceptance_v180.py --exe <wslcUI.exe> --out <dir> --scenario empty
"""
from __future__ import annotations

import argparse
import ctypes
import csv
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
    def __init__(self, exe: str, env_extra: dict[str, str] | None = None, theme: str | None = None):
        self.tmp = Path(tempfile.mkdtemp(prefix="wslcui-gui-v180-"))
        (self.tmp / "logs").mkdir()
        self.templates = self.tmp / "templates"
        settings = self.tmp / "settings.json"
        if theme:
            settings.write_text('{"theme": "%s"}' % theme, encoding="utf-8")
        env = os.environ.copy()
        env.update({
            "WSLCUI_BACKEND": "fake",
            "WSLCUI_LOG_DIR": str(self.tmp / "logs"),
            "WSLCUI_SETTINGS_PATH": str(settings),
            "WSLCUI_TEMPLATES_DIR": str(self.templates),
            "WSLCUI_FAKE_LOG_SEED_LINES": "40",
            "WSLCUI_FAKE_LOG_AUTOPLAY": "1",
            "WSLCUI_FAKE_LOG_INTERVAL_MS": "260",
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
        self.wait(lambda: any("已加载" in t for t in self.texts(self.main)), 25)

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
                if c.element_info.control_type in ("Text", "Edit", "Button", "TabItem", "CheckBox", "ComboBox"):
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
        try:
            control.invoke()
        except Exception:
            control.click_input()
        time.sleep(0.35)

    def button_enabled(self, win, text: str) -> bool:
        for b in self.buttons(win):
            if b.window_text() == text and b.is_enabled():
                return True
        return False

    def edits(self, win):
        result = []
        for c in self.descendants(win, "Edit"):
            try:
                r = c.rectangle()
                if r.width() > 0 and r.height() > 0:
                    result.append(c)
            except Exception:
                pass
        result.sort(key=lambda c: (c.rectangle().top, c.rectangle().left))
        return result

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

    def select_row(self, win, needle: str):
        for item in self.descendants(win, "ListItem"):
            try:
                if item.rectangle().width() < 300:
                    continue
                texts = [t.window_text() for t in item.descendants(control_type="Text")]
                if any(needle in t for t in texts) or needle in item.window_text():
                    item.select()
                    time.sleep(0.55)
                    return True
            except Exception:
                pass
        return False

    def open_logs_for(self, row_name: str):
        if not self.select_row(self.main, row_name):
            raise RuntimeError(f"找不到容器行 {row_name!r}")
        # 工具栏“日志”按钮（精确文本，避免命中抽屉把手）
        self.click(self.main, "日志")
        self.wait(lambda: self.control_by_auto_id(self.main, "LogTargetText") is not None, 6)
        self.wait(lambda: row_name in self.auto_text(self.main, "LogTargetText"), 6)

    def scroll_log(self, percent: int):
        target = self.control_by_auto_id(self.main, "LogList")
        candidates = [target] + list(target.descendants())
        for c in candidates:
            try:
                if c.rectangle().height() < 40:
                    continue
                c.iface_scroll.SetScrollPercent(horizontalPercent=-1, verticalPercent=percent)
                time.sleep(0.5)
                return c
            except Exception:
                continue
        raise RuntimeError("找不到支持 ScrollPattern 的日志列表")

    def log_scroll_percent(self) -> float:
        target = self.control_by_auto_id(self.main, "LogList")
        for c in [target] + list(target.descendants()):
            try:
                return float(c.iface_scroll.CurrentVerticalScrollPercent)
            except Exception:
                continue
        return -1.0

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
        # Fake 模式下不应新起真实 wslc.exe。
        new_wslc = wslc_pids() - self.wslc_before
        if new_wslc:
            raise AssertionError(f"Fake 验收期间出现新的 wslc.exe 进程: {sorted(new_wslc)}")
        # 合成日志默认不得写入应用诊断日志。
        for p in (self.tmp / "logs").glob("*"):
            if p.is_file():
                content = p.read_text(encoding="utf-8", errors="replace")
                for marker in ("请求示例 GET", "合成缓存日志", "合成实时日志"):
                    if marker in content:
                        raise AssertionError(f"应用诊断日志包含合成容器日志标记 {marker!r}: {p.name}")
        shutil.rmtree(self.tmp, ignore_errors=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", required=True)
    ap.add_argument("--out", default="docs/screenshots/v1.8.0")
    ap.add_argument("--scenario", default="main",
                    choices=["main", "light", "compact", "error", "empty"])
    args = ap.parse_args()
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    exe = str(Path(args.exe).resolve())
    if args.scenario == "light":
        run_light(exe, out)
    elif args.scenario == "compact":
        run_compact(exe, out)
    elif args.scenario == "error":
        run_error(exe, out)
    elif args.scenario == "empty":
        run_empty(exe, out)
    else:
        run_main(exe, out)


def run_main(exe: str, out: Path):
    s = Session(exe, theme="Dark")
    try:
        s.open_containers()
        s.open_logs_for("web")
        s.wait_auto_text(s.main, "LogStatusText", "历史日志已加载", 8)
        assert "web" in s.auto_text(s.main, "LogTargetText")
        assert "0f1e2d3c4b5a" in s.auto_text(s.main, "LogTargetText")
        assert "当前缓冲区 40 行" in s.auto_text(s.main, "LogSearchSummary")
        s.screenshot(s.main, out / "01-history-dark.png")

        # 可配置最近行数：选择 1000 行并重新加载（合成历史只有 40 行）。
        combo = s.control_by_auto_id(s.main, "LogTailCombo")
        combo.select("最近 1000 行")
        time.sleep(0.3)
        s.click_auto(s.main, "LogLoadButton")
        s.wait_auto_text(s.main, "LogStatusText", "历史日志已加载（40 行）", 8)

        # 实时跟踪 + 合成追加
        s.click_auto(s.main, "LogStartButton")
        s.wait_auto_text(s.main, "LogStatusText", "正在实时跟踪", 8)
        s.wait(lambda: "合成实时日志" in "\n".join(s.texts(s.main)) or
               "当前缓冲区 4" in s.auto_text(s.main, "LogSearchSummary"), 8)
        time.sleep(0.9)
        s.screenshot(s.main, out / "02-following-dark.png")

        # 搜索只作用于当前缓冲区；清除后恢复全部
        search = s.control_by_auto_id(s.main, "LogSearchBox")
        search.set_edit_text("合成实时日志")
        time.sleep(0.5)
        assert "匹配" in s.auto_text(s.main, "LogSearchSummary")
        assert "仅当前缓冲区" in s.auto_text(s.main, "LogSearchSummary")
        assert "合成实时日志" in "\n".join(s.texts(s.main))
        s.screenshot(s.main, out / "03-search-dark.png")
        s.click_auto(s.main, "LogClearSearchButton")
        s.wait(lambda: "当前缓冲区" in s.auto_text(s.main, "LogSearchSummary"), 5)

        # 键盘焦点与滚动：LogList 可聚焦，Home/End 滚动并触发/恢复自动滚动状态
        time.sleep(0.8)
        log_list = s.control_by_auto_id(s.main, "LogList")
        log_list.set_focus()
        time.sleep(0.25)
        assert log_list.has_keyboard_focus(), "日志列表应可获得键盘焦点"
        log_list.type_keys("{HOME}")
        s.wait_auto_text(s.main, "LogScrollPauseNotice", "已暂停自动滚动", 5)
        assert s.log_scroll_percent() <= 5
        log_list.type_keys("{END}")
        s.wait(lambda: "已暂停自动滚动" not in s.auto_text(s.main, "LogScrollPauseNotice"), 5)

        # 用户向上阅读旧日志：暂停自动滚动但跟踪仍在读取/缓冲
        time.sleep(1.3)
        s.scroll_log(0)
        s.wait_auto_text(s.main, "LogScrollPauseNotice", "已暂停自动滚动", 5)
        assert "仍在读取并缓冲" in s.auto_text(s.main, "LogScrollPauseNotice")
        before = s.log_scroll_percent()
        time.sleep(0.9)
        after = s.log_scroll_percent()
        assert before <= 10 and after <= 10, f"暂停滚动后不应强制跳到底部: {before} -> {after}"
        assert "正在实时跟踪" in s.auto_text(s.main, "LogStatusText")
        s.screenshot(s.main, out / "04-paused-scroll-dark.png")

        # 恢复自动滚动并回到底部
        s.click_auto(s.main, "LogResumeScrollButton")
        s.wait(lambda: "已暂停自动滚动" not in s.auto_text(s.main, "LogScrollPauseNotice"), 5)
        time.sleep(0.5)
        assert "正在实时跟踪" in s.auto_text(s.main, "LogStatusText")

        # 主动停止跟踪：状态明确，可再次开始
        s.click_auto(s.main, "LogStopButton")
        s.wait_auto_text(s.main, "LogStatusText", "已停止跟踪", 8)
        assert s.button_enabled(s.main, "开始跟踪") or s.button_enabled(s.main, "重试跟踪")
        s.screenshot(s.main, out / "05-stopped-dark.png")

        # 切换容器：只显示 db 合成日志
        if not s.select_row(s.main, "db"):
            raise RuntimeError("找不到 db 行")
        s.wait(lambda: "db" in s.auto_text(s.main, "LogTargetText"), 6)
        s.wait_auto_text(s.main, "LogStatusText", "历史日志已加载", 8)
        assert "当前缓冲区 40 行" in s.auto_text(s.main, "LogSearchSummary")
        visible = "\n".join(s.texts(s.main))
        assert "合成缓存日志" in visible
        assert "请求示例 GET" not in visible
        s.screenshot(s.main, out / "06-switched-db-dark.png")

        # 清空仅影响显示缓冲，不删除后端日志；重新加载可恢复
        s.click_auto(s.main, "LogClearBufferButton")
        s.wait(lambda: "当前缓冲区 0 行" in s.auto_text(s.main, "LogSearchSummary"), 5)
        s.wait_auto_text(s.main, "LogEmptyText", "不会删除容器后端日志", 5)
        s.screenshot(s.main, out / "07-cleared-buffer-dark.png")
        s.click_auto(s.main, "LogLoadButton")
        s.wait_auto_text(s.main, "LogStatusText", "历史日志已加载（40 行）", 8)
        assert "当前缓冲区 40 行" in s.auto_text(s.main, "LogSearchSummary")
        print("MAIN_GUI_OK")
    finally:
        s.close()


def run_light(exe: str, out: Path):
    s = Session(exe, theme="Light")
    try:
        s.open_containers()
        s.open_logs_for("web")
        s.wait_auto_text(s.main, "LogStatusText", "历史日志已加载", 8)
        s.click_auto(s.main, "LogStartButton")
        s.wait_auto_text(s.main, "LogStatusText", "正在实时跟踪", 8)
        s.wait(lambda: "当前缓冲区 4" in s.auto_text(s.main, "LogSearchSummary"), 8)
        search = s.control_by_auto_id(s.main, "LogSearchBox")
        search.set_edit_text("中文")
        time.sleep(0.5)
        assert "合成实时日志" in "\n".join(s.texts(s.main))
        s.screenshot(s.main, out / "11-light-logs.png")
        s.click_auto(s.main, "LogStopButton")
        s.wait_auto_text(s.main, "LogStatusText", "已停止跟踪", 8)
        print("LIGHT_GUI_OK")
    finally:
        s.close()


def run_compact(exe: str, out: Path):
    s = Session(exe, theme="Dark")
    try:
        s.open_containers()
        s.open_logs_for("web")
        s.wait_auto_text(s.main, "LogStatusText", "历史日志已加载", 8)
        s.click_auto(s.main, "LogStartButton")
        s.wait_auto_text(s.main, "LogStatusText", "正在实时跟踪", 8)
        time.sleep(0.5)
        user32 = ctypes.windll.user32
        user32.MoveWindow.argtypes = [
            wintypes.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.BOOL,
        ]
        hwnd = wintypes.HWND(int(s.main.handle))
        for width, height, name in [(800, 688, "12-compact-800x688.png"),
                                    (667, 573, "13-compact-667x573.png")]:
            r = s.main.rectangle()
            user32.MoveWindow(hwnd, r.left, r.top, width, height, True)
            time.sleep(0.9)
            wr = s.main.rectangle()
            assert wr.width() <= width + 20 and wr.height() <= height + 20, \
                f"窗口未缩放到 {width}x{height}: {wr}"
            for aid in ("LogTailCombo", "LogLoadButton", "LogStartButton", "LogStopButton",
                        "LogSearchBox", "LogClearBufferButton", "LogTargetText", "LogStatusText", "LogList"):
                c = s.control_by_auto_id(s.main, aid)
                cr = c.rectangle()
                assert cr.left >= wr.left - 4 and cr.right <= wr.right + 4 and \
                       cr.top >= wr.top - 4 and cr.bottom <= wr.bottom + 4, \
                    f"{width}x{height} 下 {aid} 超出窗口: {cr} vs {wr}"
            assert "正在实时跟踪" in s.auto_text(s.main, "LogStatusText")
            s.screenshot(s.main, out / name)
        s.click_auto(s.main, "LogStopButton")
        s.wait_auto_text(s.main, "LogStatusText", "已停止跟踪", 8)
        print("COMPACT_GUI_OK")
    finally:
        s.close()


def run_error(exe: str, out: Path):
    s = Session(exe, theme="Dark", env_extra={
        "WSLCUI_FAKE_LOG_AUTOPLAY": "0",
        "WSLCUI_FAKE_LOG_FAIL_FOLLOW": "1",
        "WSLCUI_FAKE_LOG_INTERVAL_MS": "180",
    })
    try:
        s.open_containers()
        s.open_logs_for("web")
        s.wait_auto_text(s.main, "LogStatusText", "历史日志已加载", 8)
        s.click_auto(s.main, "LogStartButton")
        s.wait_auto_text(s.main, "LogStatusText", "跟踪异常退出（退出码 7）", 10)
        status = s.auto_text(s.main, "LogStatusText")
        assert "模拟实时日志失败" in status
        assert s.button_enabled(s.main, "重试跟踪")
        time.sleep(0.9)
        assert "跟踪异常退出（退出码 7）" in s.auto_text(s.main, "LogStatusText"), "异常退出后不得静默自动重连"
        s.screenshot(s.main, out / "09-follow-error-dark.png")
        print("ERROR_GUI_OK")
    finally:
        s.close()


def run_empty(exe: str, out: Path):
    s = Session(exe, theme="Dark", env_extra={
        "WSLCUI_FAKE_LOG_EMPTY": "1",
        "WSLCUI_FAKE_LOG_AUTOPLAY": "0",
    })
    try:
        s.open_containers()
        s.open_logs_for("web")
        s.wait_auto_text(s.main, "LogStatusText", "历史日志为空", 8)
        s.wait_auto_text(s.main, "LogEmptyText", "没有日志输出", 5)
        assert "容器正在运行" in s.auto_text(s.main, "LogEmptyText")
        s.screenshot(s.main, out / "10a-empty-running-dark.png")
        if not s.select_row(s.main, "db"):
            raise RuntimeError("找不到 db 行")
        s.wait(lambda: "db" in s.auto_text(s.main, "LogTargetText"), 6)
        s.wait_auto_text(s.main, "LogStatusText", "历史日志为空", 8)
        s.wait_auto_text(s.main, "LogEmptyText", "没有可显示的日志", 5)
        assert "已退出或停止" in s.auto_text(s.main, "LogEmptyText")
        s.screenshot(s.main, out / "10b-empty-stopped-dark.png")
        print("EMPTY_GUI_OK")
    finally:
        s.close()


if __name__ == "__main__":
    main()
