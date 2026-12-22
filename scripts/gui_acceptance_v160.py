#!/usr/bin/env python3
"""Fake 隔离 GUI 验收辅助脚本（仅用于本地验证，不连接真实 wslc 资源）。

依赖：pywinauto、Pillow。默认以 WSLCUI_BACKEND=fake、隔离设置/日志目录启动 Debug/Release exe。
截图仅包含 Fake 数据。用法：
    python scripts/gui_acceptance_v160.py --exe <wslcUI.exe> --out docs/screenshots/v1.6.0
"""
from __future__ import annotations

import argparse
import ctypes
import os
import shutil
import subprocess
import sys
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


class Session:
    def __init__(self, exe: str, env_extra: dict[str, str] | None = None, theme: str | None = None):
        self.tmp = Path(tempfile.mkdtemp(prefix="wslcui-gui-v160-"))
        (self.tmp / "logs").mkdir()
        templates = self.tmp / "templates"
        settings = self.tmp / "settings.json"
        if theme:
            settings.write_text('{"theme": "%s"}' % theme, encoding="utf-8")
        env = os.environ.copy()
        env.update({
            "WSLCUI_BACKEND": "fake",
            "WSLCUI_LOG_DIR": str(self.tmp / "logs"),
            "WSLCUI_SETTINGS_PATH": str(settings),
            "WSLCUI_TEMPLATES_DIR": str(templates),
        })
        if env_extra:
            env.update(env_extra)
        self.proc = subprocess.Popen([exe], env=env)
        self.pid = self.proc.pid
        self.app = None
        self.main = None
        deadline = time.time() + 20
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
        self.wait(lambda: any("已加载" in t for t in self.texts(self.main)), 20)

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
                if c.element_info.control_type in ("Text", "Edit", "Button", "TabItem", "CheckBox"):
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
                target.toggle()
            except Exception:
                target.click_input()
        time.sleep(0.45)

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

    def set_edit(self, win, index: int, value: str):
        es = self.edits(win)
        es[index].set_edit_text(value)
        time.sleep(0.35)

    def select_tab(self, win, name: str):
        tabs = [c for c in self.descendants(win, "TabItem") if c.window_text() == name]
        if not tabs:
            raise RuntimeError(f"找不到页签 {name!r}")
        tabs[0].select()
        time.sleep(0.55)

    def scroll_content(self, win, percent: int):
        panes = []
        for c in self.descendants(win, "Pane"):
            try:
                r = c.rectangle()
                if r.width() > 500 and r.height() > 150:
                    panes.append(c)
            except Exception:
                pass
        if not panes:
            raise RuntimeError("找不到可滚动内容区")
        for pane in sorted(panes, key=lambda c: c.rectangle().width() * c.rectangle().height(), reverse=True):
            try:
                scroll = pane.iface_scroll
                scroll.SetScrollPercent(horizontalPercent=-1, verticalPercent=percent)
                time.sleep(0.5)
                return
            except Exception:
                continue
        raise RuntimeError("没有支持 ScrollPattern 的内容面板")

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
        # 临时置顶并短暂等待，避免桌面其它窗口遮挡截图（不改窗口位置/大小）。
        user32.SetWindowPos(wintypes.HWND(hwnd), wintypes.HWND(-1), 0, 0, 0, 0,
                            0x0001 | 0x0002 | 0x0040)
        user32.BringWindowToTop(wintypes.HWND(hwnd))
        time.sleep(0.5)
        r = win.rectangle()
        ImageGrab.grab(bbox=(r.left, r.top, r.right, r.bottom), all_screens=True).save(path)
        user32.SetWindowPos(wintypes.HWND(hwnd), wintypes.HWND(-2), 0, 0, 0, 0,
                            0x0001 | 0x0002 | 0x0040)
        time.sleep(0.15)

    def open_create_from_containers(self):
        nav = [c for c in self.descendants(self.main, "ListItem") if c.window_text() == "容器"]
        nav[0].select()
        time.sleep(0.6)
        self.click(self.main, "创建容器")
        self.wait(lambda: self.create_window() is not None, 8)
        return self.create_window()

    def create_window(self):
        try:
            wins = [w for w in self.app.windows() if "创建容器" in w.window_text()]
            return wins[0] if wins else None
        except Exception:
            return None

    def close_create(self):
        win = self.create_window()
        if win is None:
            return
        # 第一个「关闭」是窗口内自定义标题栏按钮，调用 Click 处理器。
        btns = [b for b in self.buttons(win) if b.window_text() == "关闭"]
        if btns:
            btns[0].invoke()
        self.wait(lambda: self.create_window() is None, 8)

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
            self.proc.wait(timeout=5)
        except Exception:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=3)
            except Exception:
                self.proc.kill()
        shutil.rmtree(self.tmp, ignore_errors=True)


def wait_text(win, needle: str, timeout=8.0):
    deadline = time.time() + timeout
    while time.time() < deadline:
        try:
            if any(needle in t for t in Session.texts(win)):
                return True
        except Exception:
            pass
        time.sleep(0.15)
    return False


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", required=True)
    ap.add_argument("--out", default="docs/screenshots/v1.6.0")
    ap.add_argument("--scenario", default="main",
                    choices=["main", "failure", "cancel", "empty", "light", "compact"])
    args = ap.parse_args()
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    exe = str(Path(args.exe).resolve())
    if args.scenario != "main":
        run_scenario(args.scenario, exe, out)
        return
    s = Session(exe)
    try:
        win = s.open_create_from_containers()
        # 基本配置
        s.set_edit(win, 0, "nginx:latest")
        s.set_edit(win, 1, "v160-nginx")
        s.wait(lambda: s.button_enabled(win, "创建并启动"), 5)
        s.set_edit(win, 2, "v160-web")
        s.set_edit(win, 3, "/app")
        s.set_edit(win, 4, "1000:1000")
        s.set_edit(win, 5, "/usr/sbin/nginx")
        s.set_edit(win, 6, "-g\rdaemon off;")
        s.screenshot(win, out / "01-basic-config.png")

        # 端口与网络：添加、校验错误、删除、重新添加
        s.select_tab(win, "端口与网络")
        combos = [c for c in s.descendants(win, "ComboBox") if c.rectangle().width() > 0]
        combos[0].select("wslcUI-net")
        s.click(win, "+ 添加端口映射")
        s.set_edit(win, 5, "99999")
        s.wait(lambda: any("宿主机端口" in t for t in s.texts(win)), 4)
        assert not s.button_enabled(win, "创建并启动"), "端口越界时提交按钮应禁用"
        s.set_edit(win, 5, "18080")
        s.wait(lambda: s.button_enabled(win, "创建并启动"), 4)
        s.screenshot(win, out / "02-ports-network.png")
        s.click(win, "删除")  # 删除唯一端口行
        assert not any(e.window_text() == "18080" for e in s.edits(win)), "端口行未删除"
        s.click(win, "+ 添加端口映射")
        s.set_edit(win, 5, "18080")
        s.wait(lambda: s.button_enabled(win, "创建并启动"), 4)

        # 存储挂载：命名卷添加/删除
        s.select_tab(win, "存储挂载")
        combos = [c for c in s.descendants(win, "ComboBox") if c.rectangle().width() > 0]
        combos[0].select("data-vol")
        s.click(win, "添加命名卷挂载")
        combos = [c for c in s.descendants(win, "ComboBox") if c.rectangle().width() > 0]
        combos[0].select("cache-vol")
        s.click(win, "添加命名卷挂载")
        assert len([e for e in s.edits(win) if e.window_text() in ("data-vol", "cache-vol")]) == 2
        s.click(win, "删除", index=1)  # 删除第二行，保留 data-vol
        assert any(e.window_text() == "data-vol" for e in s.edits(win))
        assert not any(e.window_text() == "cache-vol" for e in s.edits(win))
        s.screenshot(win, out / "03-storage.png")

        # 环境变量：敏感隐藏/显式显示 + 批量粘贴 + 标签
        s.select_tab(win, "环境变量")
        s.click(win, "+ 添加环境变量")
        s.set_edit(win, 2, "APP_MODE")
        s.set_edit(win, 3, "prod=1")
        chk = [c for c in s.descendants(win, "CheckBox") if c.window_text() == "敏感" and c.rectangle().width() > 0][0]
        chk.toggle()
        time.sleep(0.5)
        assert any(e.window_text() == "••••••••" for e in s.edits(win)), "敏感值应默认遮罩"
        s.click(win, "显示")
        assert any(e.window_text() == "prod=1" for e in s.edits(win)), "显式显示后应可查看"
        s.click(win, "隐藏")
        # WinUI 多行 TextBox 换行可能是单独的 \r，这里用真实换行（CR）验证兼容
        multiline = [e for e in s.edits(win) if e.rectangle().height() >= 55]
        batch = multiline[0]
        batch.set_edit_text("TOKEN=abc=def\rEMPTY=\rSPACED=  a b  ")
        time.sleep(0.4)
        s.click(win, "解析并添加")
        s.wait(lambda: any(e.window_text() == "TOKEN" for e in s.edits(win)), 4)
        assert any(e.window_text() == "abc=def" for e in s.edits(win))
        assert any(e.window_text() == "  a b  " for e in s.edits(win)), "批量粘贴应保留值中有效空格"
        assert not any("包含换行" in t for t in s.texts(win)), "CR 换行不应被误判为值内换行"
        assert not any("com.example" in e.window_text() for e in s.edits(win))
        s.scroll_content(win, 100)
        labels = max((e for e in s.edits(win) if e.rectangle().height() >= 55 and e.rectangle().width() > 500),
                     key=lambda e: e.rectangle().top)
        labels.set_edit_text("com.example.role=web")
        time.sleep(0.4)
        s.screenshot(win, out / "04b-env-labels.png")
        s.scroll_content(win, 0)
        s.screenshot(win, out / "04-env.png")

        # 高级配置
        s.select_tab(win, "高级配置")
        s.set_edit(win, 2, "0.5")
        s.set_edit(win, 4, "256")
        s.set_edit(win, 5, "64")
        s.set_edit(win, 6, "3")
        s.set_edit(win, 7, "10")
        s.set_edit(win, 8, "1.1.1.1\r8.8.8.8")
        s.set_edit(win, 9, "/tmp")
        s.set_edit(win, 10, "curl -f http://localhost/ || exit 1")
        combos = [c for c in s.descendants(win, "ComboBox") if c.rectangle().width() > 0]
        # MemoryUnit, ShmUnit, RestartPolicy, PullPolicy
        combos[2].select("on-failure")
        combos[3].select("never")
        time.sleep(0.5)
        s.screenshot(win, out / "05-advanced.png")
        # 滚动到健康检查区域（验证 ScrollViewer 可用，并填写下方字段）
        s.scroll_content(win, 100)
        all_edits = s.edits(win)
        cmd_index = next(i for i, e in enumerate(all_edits) if "curl -f" in e.window_text())
        assert len(all_edits) >= cmd_index + 5, f"滚动后健康检查字段不足: {[(e.window_text(), e.rectangle()) for e in all_edits]}"
        for offset, value in zip(range(1, 5), ["30s", "5s", "3", "10s"]):
            all_edits[cmd_index + offset].set_edit_text(value)
            time.sleep(0.25)
        s.screenshot(win, out / "05b-advanced-health.png")
        s.scroll_content(win, 0)

        # 名称冲突校验与恢复
        s.set_edit(win, 1, "web")
        s.wait(lambda: any("已存在" in t for t in s.texts(win)), 4)
        assert not s.button_enabled(win, "创建并启动")
        s.set_edit(win, 1, "v160-nginx")
        s.wait(lambda: s.button_enabled(win, "创建并启动"), 4)

        # 命令预览（默认创建并启动；再切换仅创建再切回）
        s.click(win, "命令预览")
        s.wait(lambda: any("wslc run -d" in t for t in s.texts(win)), 5)
        assert not any("prod=1" in t for t in s.texts(win)), "预览不应泄露敏感值"
        assert not any("abc=def" in t for t in s.texts(win)), "预览不应泄露环境变量值"
        assert any("APP_MODE=••••••" in t for t in s.texts(win)), "预览应显示脱敏值"
        assert any("TOKEN=••••••" in t for t in s.texts(win)), "普通环境变量值也应脱敏"
        s.screenshot(win, out / "06-command-preview.png")
        # 切换预览模式为仅创建，检查预览命令变化后再切回
        preview_combos = [c for c in s.descendants(win, "ComboBox") if c.rectangle().width() > 0 and c.rectangle().top > 780]
        if preview_combos:
            preview_combos[0].select(0)
            s.wait(lambda: any("wslc create" in t for t in s.texts(win)), 4)
            preview_combos[0].select(1)
            s.wait(lambda: any("wslc run -d" in t for t in s.texts(win)), 4)

        # 创建并启动 -> 自动定位
        s.click(win, "创建并启动")
        s.wait(lambda: s.create_window() is None, 10)
        s.wait(lambda: "v160-nginx" in s.texts(s.main), 8)
        s.wait(lambda: "运行中" in s.texts(s.main), 6)
        s.screenshot(s.main, out / "07-created-located.png")

        # 镜像页入口 + 来源列 + SDK 镜像限制 + 详情面板入口
        nav = [c for c in s.descendants(s.main, "ListItem") if c.window_text() == "镜像"]
        nav[0].select()
        time.sleep(0.8)
        assert any(t in ("CLI", "SDK") for t in s.texts(s.main)), "镜像列表应显示来源标识"
        s.screenshot(s.main, out / "08-images-source.png")
        # 选中 legacy-sdk:dev（SDK 独有）
        assert s.select_row(s.main, "legacy-sdk"), "找不到 SDK 镜像行"
        assert not s.button_enabled(s.main, "运行"), "SDK 镜像运行按钮应禁用"
        assert any("SDK" in t for t in s.texts(s.main)), "详情应说明 SDK 来源限制"
        s.screenshot(s.main, out / "09-sdk-restricted.png")
        # 在默认会话重新拉取（显式确认）
        s.click(s.main, "在默认会话重新拉取")
        time.sleep(0.6)
        # ContentDialog 确认按钮
        dlg = [w for w in s.app.windows() if w.window_text() != "wslcUI" and w != s.main]
        # ContentDialog 是主窗口内控件，找「确定」按钮
        s.click(s.main, "确定")
        s.wait(lambda: any("SDK" in t for t in s.texts(s.main)), 6)
        time.sleep(0.8)
        # 现在 legacy-sdk 有 CLI + SDK 两行；选中 CLI 行，打开详情面板运行入口
        # 通过镜像列表的筛选来定位：在搜索框输入 legacy-sdk，然后找 DataItem
        # 直接按行文本选择：优先找第一个含 CLI 的行（DataTemplate 内多个 TextBlock）
        s.screenshot(s.main, out / "10-sdk-repulled.png")
        # 从镜像页「运行」打开（先筛选并选中 CLI 镜像 nginx）
        search = [e for e in s.edits(s.main) if 90 <= e.rectangle().top <= 170]
        if search:
            search[0].set_edit_text("nginx")
            time.sleep(0.6)
        # 选中第一行（nginx CLI）
        if s.select_row(s.main, "nginx"):
            s.click(s.main, "运行")
            s.wait(lambda: s.create_window() is not None, 6)
            cw = s.create_window()
            assert any(e.window_text() == "nginx:latest" for e in s.edits(cw)), "从镜像页应自动带入镜像"
            s.close_create()
        # 从详情面板打开「运行此镜像」
        s.click(s.main, "运行此镜像")
        s.wait(lambda: s.create_window() is not None, 6)
        s.close_create()

        # 构建页成功后运行入口
        nav = [c for c in s.descendants(s.main, "ListItem") if c.window_text() == "构建"]
        nav[0].select()
        time.sleep(0.7)
        build_edits = s.edits(s.main)
        if len(build_edits) >= 2:
            build_edits[0].set_edit_text(str(s.tmp))
            build_edits[1].set_edit_text("built-demo:latest")
            s.click(s.main, "开始构建")
            s.wait(lambda: s.button_enabled(s.main, "运行此镜像"), 8)
            s.click(s.main, "运行此镜像")
            s.wait(lambda: s.create_window() is not None, 6)
            cw = s.create_window()
            assert any(e.window_text() == "built-demo:latest" for e in s.edits(cw)), "构建后应带入刚构建镜像"
            s.close_create()
            s.screenshot(s.main, out / "11-build-run-entry.png")

        # 从镜像页入口仅创建
        nav = [c for c in s.descendants(s.main, "ListItem") if c.window_text() == "镜像"]
        nav[0].select()
        time.sleep(0.7)
        search = [e for e in s.edits(s.main) if 90 <= e.rectangle().top <= 170]
        if search:
            search[0].set_edit_text("alpine")
            time.sleep(0.6)
        if s.select_row(s.main, "alpine"):
            s.click(s.main, "运行")
            s.wait(lambda: s.create_window() is not None, 6)
            cw = s.create_window()
            s.set_edit(cw, 1, "v160-created-only")
            s.click(cw, "仅创建")
            s.wait(lambda: s.create_window() is None, 10)
            s.wait(lambda: "v160-created-only" in s.texts(s.main), 8)
            s.wait(lambda: "已停止" in s.texts(s.main), 6)
            s.screenshot(s.main, out / "12-created-only-located.png")

        print("MAIN_GUI_OK")
    finally:
        s.close()


def run_scenario(scenario: str, exe: str, out: Path):
    if scenario == "failure":
        s = Session(exe, {"WSLCUI_FAKE_FAIL_NEXT_CREATE": "1"})
        try:
            win = s.open_create_from_containers()
            s.set_edit(win, 0, "nginx:latest")
            s.set_edit(win, 1, "v160-fail")
            s.wait(lambda: s.button_enabled(win, "创建并启动"), 5)
            s.click(win, "创建并启动")
            s.wait(lambda: any("模拟创建失败" in t for t in s.texts(win)), 8)
            assert s.create_window() is not None, "创建失败后窗口应保持打开"
            assert s.button_enabled(win, "创建并启动"), "失败后应可修正参数重试"
            s.screenshot(win, out / "13-failure-feedback.png")
            s.set_edit(win, 1, "v160-retry")
            s.click(win, "创建并启动")
            s.wait(lambda: s.create_window() is None, 10)
            s.wait(lambda: "v160-retry" in s.texts(s.main), 8)
            s.wait(lambda: "运行中" in s.texts(s.main), 6)
            print("FAILURE_GUI_OK")
        finally:
            s.close()
        return

    if scenario == "cancel":
        s = Session(exe, {"WSLCUI_FAKE_CREATE_DELAY_MS": "3000"})
        try:
            win = s.open_create_from_containers()
            s.set_edit(win, 0, "nginx:latest")
            s.set_edit(win, 1, "v160-cancel")
            s.wait(lambda: s.button_enabled(win, "创建并启动"), 5)
            s.click(win, "创建并启动")
            s.wait(lambda: s.button_enabled(win, "取消"), 5)
            s.click(win, "取消")
            s.wait(lambda: any("取消" in t for t in s.texts(win)) and not s.button_enabled(win, "取消"), 8)
            assert s.create_window() is not None, "未创建容器的取消应留在窗口"
            assert s.button_enabled(win, "创建并启动"), "取消后应恢复提交"
            s.screenshot(win, out / "14-cancel-feedback.png")
            s.close_create()
            s.wait(lambda: "v160-cancel" not in s.texts(s.main), 4)
            print("CANCEL_GUI_OK")
        finally:
            s.close()
        return

    if scenario == "empty":
        s = Session(exe, {"WSLCUI_FAKE_EMPTY": "1"})
        try:
            nav = [c for c in s.descendants(s.main, "ListItem") if c.window_text() == "容器"][0]
            nav.select()
            time.sleep(0.6)
            s.wait(lambda: any("创建第一个容器" in t for t in s.texts(s.main)), 6)
            s.screenshot(s.main, out / "15-empty-entry.png")
            s.click(s.main, "创建第一个容器")
            s.wait(lambda: s.create_window() is not None, 6)
            s.close_create()
            print("EMPTY_GUI_OK")
        finally:
            s.close()
        return

    if scenario == "light":
        s = Session(exe, theme="Light")
        try:
            win = s.open_create_from_containers()
            s.set_edit(win, 0, "nginx:latest")
            s.set_edit(win, 1, "v160-light")
            s.wait(lambda: s.button_enabled(win, "创建并启动"), 5)
            s.screenshot(win, out / "16-light-create.png")
            s.close_create()
            nav = [c for c in s.descendants(s.main, "ListItem") if c.window_text() == "镜像"][0]
            nav.select()
            time.sleep(0.7)
            s.screenshot(s.main, out / "17-light-images.png")
            print("LIGHT_GUI_OK")
        finally:
            s.close()
        return

    if scenario == "compact":
        s = Session(exe)
        try:
            win = s.open_create_from_containers()
            s.set_edit(win, 0, "nginx:latest")
            s.set_edit(win, 1, "v160-compact")
            s.wait(lambda: s.button_enabled(win, "创建并启动"), 5)
            user32 = ctypes.windll.user32
            user32.MoveWindow.argtypes = [
                wintypes.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.BOOL,
            ]
            user32.GetDpiForWindow.argtypes = [wintypes.HWND]
            user32.GetDpiForWindow.restype = ctypes.c_uint
            hwnd = wintypes.HWND(int(win.handle))
            dpi = user32.GetDpiForWindow(hwnd)
            for width, height, name in [(800, 688, "18-compact-125.png"), (667, 573, "19-compact-150.png")]:
                r = win.rectangle()
                user32.MoveWindow(hwnd, r.left, r.top, width, height, True)
                time.sleep(0.8)
                wr = win.rectangle()
                assert wr.width() <= width + 20 and wr.height() <= height + 20, f"窗口未缩放到 {width}x{height}: {wr}"
                for label in ("关闭", "仅创建", "创建并启动"):
                    btns = [b for b in s.buttons(win) if b.window_text() == label and b.rectangle().width() > 0]
                    assert btns, f"{width}x{height} 下找不到按钮 {label}"
                    br = btns[-1].rectangle()
                    assert br.left >= wr.left - 2 and br.right <= wr.right + 2 and br.bottom <= wr.bottom + 2, (
                        f"{width}x{height} 下按钮 {label} 超出窗口: {br} vs {wr}")
                s.screenshot(win, out / name)
            print(f"COMPACT_GUI_OK dpi={dpi}")
        finally:
            s.close()
        return


if __name__ == "__main__":
    main()
