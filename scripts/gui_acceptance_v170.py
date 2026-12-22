#!/usr/bin/env python3
"""Fake 隔离 GUI 验收脚本（v1.7.0 配置模板主流程）。

仅用于本地验证，不连接真实 wslc 资源。依赖 pywinauto、Pillow。
所有场景均以 WSLCUI_BACKEND=fake 启动，并将设置、日志与模板目录隔离到临时目录。

用法：
    python scripts/gui_acceptance_v170.py --exe <wslcUI.exe> --out docs/screenshots/v1.7.0
    python scripts/gui_acceptance_v170.py --exe <wslcUI.exe> --out <dir> --scenario light
    python scripts/gui_acceptance_v170.py --exe <wslcUI.exe> --out <dir> --scenario compact
"""
from __future__ import annotations

import argparse
import ctypes
import json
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


class Session:
    def __init__(self, exe: str, env_extra: dict[str, str] | None = None, theme: str | None = None):
        self.tmp = Path(tempfile.mkdtemp(prefix="wslcui-gui-v170-"))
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

    def control_by_auto_id(self, win, automation_id: str):
        for c in self.descendants(win):
            try:
                if c.element_info.automation_id == automation_id and c.rectangle().width() > 0:
                    return c
            except Exception:
                pass
        raise RuntimeError(f"找不到 AutomationId={automation_id!r}")

    def set_auto_edit(self, win, automation_id: str, value: str):
        self.control_by_auto_id(win, automation_id).set_edit_text(value)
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


def template_json(s: Session) -> str:
    if not s.templates.exists():
        return ""
    return "\n".join(p.read_text(encoding="utf-8") for p in sorted(s.templates.glob("*.json")))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", required=True)
    ap.add_argument("--out", default="docs/screenshots/v1.7.0")
    ap.add_argument("--scenario", default="main", choices=["main", "light", "compact"])
    args = ap.parse_args()
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    exe = str(Path(args.exe).resolve())
    if args.scenario == "light":
        run_light(exe, out)
    elif args.scenario == "compact":
        run_compact(exe, out)
    else:
        run_main(exe, out)


def run_main(exe: str, out: Path):
    s = Session(exe, theme="Dark")
    try:
        win = s.open_create_from_containers()
        # 基本配置
        s.set_edit(win, 0, "nginx:latest")
        s.set_edit(win, 1, "v170-template")
        s.wait(lambda: s.button_enabled(win, "创建并启动"), 5)

        # 端口与网络
        s.select_tab(win, "端口与网络")
        combos = [c for c in s.descendants(win, "ComboBox") if c.rectangle().width() > 0]
        combos[0].select("wslcUI-net")
        s.click(win, "+ 添加端口映射")
        s.set_edit(win, 5, "18080")
        s.wait(lambda: s.button_enabled(win, "创建并启动"), 5)

        # 存储挂载
        s.select_tab(win, "存储挂载")
        combos = [c for c in s.descendants(win, "ComboBox") if c.rectangle().width() > 0]
        combos[0].select("data-vol")
        s.click(win, "添加命名卷挂载")
        assert any(e.window_text() == "data-vol" for e in s.edits(win)), "应添加命名卷 data-vol"

        # 环境变量：敏感值只存在窗口内存；普通变量值也用于验证预览脱敏
        s.select_tab(win, "环境变量")
        s.click(win, "+ 添加环境变量")
        s.set_edit(win, 2, "API_TOKEN")
        s.set_edit(win, 3, "fake-secret-value-170")
        chk = [c for c in s.descendants(win, "CheckBox")
               if c.window_text() == "敏感" and c.rectangle().width() > 0][0]
        chk.toggle()
        time.sleep(0.4)
        assert any(e.window_text() == "••••••••" for e in s.edits(win)), "敏感值应默认遮罩"
        multiline = [e for e in s.edits(win) if e.rectangle().height() >= 55]
        multiline[0].set_edit_text("APP_MODE=prod")
        time.sleep(0.35)
        s.click(win, "解析并添加")
        s.wait(lambda: any(e.window_text() == "APP_MODE" for e in s.edits(win)), 4)

        # 高级配置：CPU 限制进入模板
        s.select_tab(win, "高级配置")
        s.set_edit(win, 2, "0.5")
        s.select_tab(win, "基本配置")
        s.screenshot(win, out / "01-create-form-dark.png")

        # 打开模板面板并保存
        s.click(win, "保存为模板")
        s.wait(lambda: wait_text(win, "配置模板", 2), 5)
        s.set_auto_edit(win, "TemplateNameBox", "Web 基础模板")
        s.screenshot(win, out / "02-template-panel-save.png")
        s.click(win, "保存当前配置为模板")
        s.wait(lambda: wait_text(win, "已保存模板", 2), 6)
        assert any("Web 基础模板" in t for t in s.texts(win)), "保存后模板列表应出现名称"
        saved = template_json(s)
        assert saved, "应写入模板文件"
        assert "fake-secret-value-170" not in saved, "模板文件不得包含环境变量值"
        assert "\"value\"" not in saved, "模板模型不应写入环境变量值字段"
        assert "API_TOKEN" in saved and "APP_MODE" in saved, "应保存环境变量键名"
        assert "18080" in saved and "wslcUI-net" in saved and "data-vol" in saved, "应保存端口/网络/挂载"
        assert "\"cpuLimit\": \"0.5\"" in saved, "应保存资源限制"
        s.screenshot(win, out / "03-template-saved.png")

        # 重命名
        s.click(win, "重命名")
        s.wait(lambda: wait_text(win, "重命名模板", 2), 4)
        s.set_auto_edit(win, "RenameTemplateBox", "Web 生产模板")
        s.click(win, "保存名称")
        s.wait(lambda: wait_text(win, "已重命名", 2), 5)
        assert any("Web 生产模板" in t for t in s.texts(win)), "重命名后应显示新名称"

        # 加载：当前表单有未保存输入，先取消，再确认替换
        s.click(win, "加载")
        s.wait(lambda: wait_text(win, "当前表单有未保存的输入", 2), 5)
        s.screenshot(win, out / "04-template-replace-confirm.png")
        s.click(win, "取消加载")
        time.sleep(0.4)
        assert any(e.window_text() == "v170-template" for e in s.edits(win)), "取消加载不应覆盖表单"
        s.click(win, "加载")
        s.wait(lambda: s.button_enabled(win, "替换当前表单"), 5)
        s.click(win, "替换当前表单")
        s.wait(lambda: wait_text(win, "模板已加载", 2), 10)
        assert s.button_enabled(win, "确认模板配置"), "加载后应显示确认模板配置按钮"
        assert not s.button_enabled(win, "创建并启动"), "确认模板配置前不得创建"
        assert any("已匹配当前 CLI 默认会话镜像" in t for t in s.texts(win)), "应显示当前镜像复验结果"
        s.screenshot(win, out / "05-template-loaded-confirmation.png")

        # 环境变量页：显示重新输入提示
        s.select_tab(win, "环境变量")
        s.wait(lambda: any("模板未保存该环境变量的值" in t for t in s.texts(win)), 5)
        s.screenshot(win, out / "06-env-reentry-prompt.png")
        # API_TOKEN 行输入新值；APP_MODE 行显式确认空值
        env_edits = s.edits(win)
        assert len(env_edits) >= 6, f"环境变量页编辑框数量异常: {len(env_edits)}"
        s.set_edit(win, 3, "new-secret-170")
        s.click(win, "隐藏")
        s.click(win, "使用空值")
        s.wait(lambda: s.button_enabled(win, "确认模板配置"), 4)
        s.click(win, "确认模板配置")
        s.wait(lambda: s.button_enabled(win, "创建并启动"), 5)
        s.screenshot(win, out / "07-template-ready.png")

        # 预览：环境变量值不泄露，默认隐藏自由文本
        s.click(win, "命令预览")
        s.wait(lambda: any("wslc run -d" in t for t in s.texts(win)), 5)
        all_texts = "\n".join(s.texts(win))
        assert "new-secret-170" not in all_texts and "fake-secret-value-170" not in all_texts
        assert "prod" not in all_texts.replace("production", ""), "预览不应显示环境变量值"
        assert any("API_TOKEN=••••••" in t for t in s.texts(win)), "预览应脱敏环境变量"
        s.screenshot(win, out / "08-command-preview-redacted.png")

        # 创建并自动定位
        s.click(win, "创建并启动")
        s.wait(lambda: s.create_window() is None, 10)
        s.wait(lambda: "v170-template" in s.texts(s.main), 8)
        s.wait(lambda: "运行中" in s.texts(s.main), 6)
        s.screenshot(s.main, out / "09-created-from-template.png")

        # 重新打开创建窗口 -> 模板面板 -> 删除确认
        win2 = s.open_create_from_containers()
        s.click(win2, "从模板加载")
        s.wait(lambda: wait_text(win2, "配置模板", 2), 5)
        s.click(win2, "删除")
        s.wait(lambda: wait_text(win2, "确定删除模板", 2), 4)
        s.screenshot(win2, out / "10-template-delete-confirm.png")
        s.click(win2, "确认删除")
        s.wait(lambda: wait_text(win2, "已删除模板", 2), 5)
        assert not list(s.templates.glob("*.json")), "删除后模板文件应移除"
        assert any("暂无模板" in t for t in s.texts(win2)), "删除后列表应为空态"
        s.screenshot(win2, out / "11-template-deleted.png")
        s.close_create()
        print("MAIN_GUI_OK")
    finally:
        s.close()


def run_light(exe: str, out: Path):
    s = Session(exe, theme="Light")
    try:
        win = s.open_create_from_containers()
        s.set_edit(win, 0, "nginx:latest")
        s.set_edit(win, 1, "v170-light")
        s.wait(lambda: s.button_enabled(win, "创建并启动"), 5)
        s.click(win, "保存为模板")
        s.wait(lambda: wait_text(win, "配置模板", 2), 5)
        s.set_auto_edit(win, "TemplateNameBox", "亮色模板")
        s.click(win, "保存当前配置为模板")
        s.wait(lambda: wait_text(win, "已保存模板", 2), 5)
        s.screenshot(win, out / "12-light-template-panel.png")
        s.click(win, "加载")
        s.wait(lambda: s.button_enabled(win, "替换当前表单"), 5)
        s.click(win, "替换当前表单")
        s.wait(lambda: wait_text(win, "模板已加载", 2), 8)
        assert s.button_enabled(win, "确认模板配置"), "亮色主题下应显示模板确认"
        s.screenshot(win, out / "13-light-template-loaded.png")
        s.close_create()
        print("LIGHT_GUI_OK")
    finally:
        s.close()


def run_compact(exe: str, out: Path):
    s = Session(exe, theme="Dark")
    try:
        win = s.open_create_from_containers()
        s.set_edit(win, 0, "nginx:latest")
        s.set_edit(win, 1, "v170-compact")
        s.wait(lambda: s.button_enabled(win, "创建并启动"), 5)
        s.click(win, "保存为模板")
        s.wait(lambda: wait_text(win, "配置模板", 2), 5)
        s.set_auto_edit(win, "TemplateNameBox", "窄窗口模板")
        s.click(win, "保存当前配置为模板")
        s.wait(lambda: wait_text(win, "已保存模板", 2), 5)
        user32 = ctypes.windll.user32
        user32.MoveWindow.argtypes = [
            wintypes.HWND, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, wintypes.BOOL,
        ]
        hwnd = wintypes.HWND(int(win.handle))
        for width, height, name in [(800, 688, "14-compact-template-panel.png"),
                                    (667, 573, "15-compact-template-panel-150.png")]:
            r = win.rectangle()
            user32.MoveWindow(hwnd, r.left, r.top, width, height, True)
            time.sleep(0.8)
            wr = win.rectangle()
            assert wr.width() <= width + 20 and wr.height() <= height + 20, f"窗口未缩放到 {width}x{height}: {wr}"
            for label in ("关闭模板面板", "保存当前配置为模板"):
                btns = [b for b in s.buttons(win) if b.window_text() == label and b.rectangle().width() > 0]
                assert btns, f"{width}x{height} 下找不到按钮 {label}"
                br = btns[-1].rectangle()
                assert br.left >= wr.left - 2 and br.right <= wr.right + 2 and br.bottom <= wr.bottom + 2, (
                    f"{width}x{height} 下按钮 {label} 超出窗口: {br} vs {wr}")
            s.screenshot(win, out / name)
        s.click(win, "加载")
        s.wait(lambda: s.button_enabled(win, "替换当前表单"), 5)
        s.click(win, "替换当前表单")
        s.wait(lambda: wait_text(win, "模板已加载", 2), 10)
        time.sleep(0.4)
        wr = win.rectangle()
        for label in ("确认模板配置", "关闭", "仅创建", "创建并启动"):
            btns = [b for b in s.buttons(win) if b.window_text() == label and b.rectangle().width() > 0]
            assert btns, f"窄窗口下找不到按钮 {label}"
            br = btns[-1].rectangle()
            assert br.left >= wr.left - 2 and br.right <= wr.right + 2 and br.bottom <= wr.bottom + 2, (
                f"窄窗口下按钮 {label} 超出窗口: {br} vs {wr}")
        s.screenshot(win, out / "16-compact-template-loaded.png")
        print("COMPACT_GUI_OK")
    finally:
        s.close()


if __name__ == "__main__":
    main()
