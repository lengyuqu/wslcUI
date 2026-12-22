#!/usr/bin/env bash
# 把 WinUI 构建输出里的全部 XBF（含 Views/ 与独立 Window）和 wslcUI.pri 同步到发布目录。
# 用法：bash scripts/sync-winui-resources.sh <build-root> <publish-dir>
# 之所以需要：dotnet publish 会漏掉 WinUI 的 XBF 与应用 PRI；按构建结果自动发现可避免
# 新增窗口（如 v1.6.0 的 ContainerCreateWindow）时遗漏资源。
set -euo pipefail

if [ "$#" -ne 2 ]; then
  echo "用法：bash scripts/sync-winui-resources.sh <build-root> <publish-dir>" >&2
  exit 2
fi

if [ ! -d "$1" ]; then
  echo "错误：构建目录 $1 不存在" >&2
  exit 1
fi
if [ ! -d "$2" ]; then
  echo "错误：发布目录 $2 不存在" >&2
  exit 1
fi
# 统一转成绝对路径：脚本后面会 cd 到构建目录，相对 DST 否则会被解析到构建目录下。
SRC="$(cd "$1" && pwd)"
DST="$(cd "$2" && pwd)"
if [ ! -f "$SRC/App.xbf" ] || [ ! -f "$SRC/wslcUI.pri" ]; then
  echo "错误：$SRC 缺少 App.xbf / wslcUI.pri（先跑一次 x64 Release 构建）" >&2
  exit 1
fi

# 只取构建根目录与 Views/ 等真实 XAML 输出；排除 RID 子目录（win-x64/win-arm64 等），
# 那里可能残留上次 publish 的旧 XBF，不能带进发布包。
(cd "$SRC" && find . -type f -name '*.xbf' ! -path './win-*' ! -path './bin/*' -print0 | while IFS= read -r -d '' f; do
  mkdir -p "$DST/$(dirname "$f")"
  cp "$f" "$DST/$f"
done)
# 构建根目录的 wslcUI.pri 只是项目级小 PRI（几十 KB），真正合并了 WinUI 主题与
# Views/独立窗口资源的 PRI 在 RID 子目录（win-x64/wslcUI.pri，约 2 MB）。
# 旧脚本从 win-x64 取 PRI；这里保留该行为并加体积兜底，避免发布后报
# "Cannot locate resource from ms-appx:///Microsoft.UI.Xaml/Themes/themeresources.xaml"。
MERGED_PRI="$SRC/win-x64/wslcUI.pri"
if [ -f "$MERGED_PRI" ] && [ "$(stat -c '%s' "$MERGED_PRI")" -gt "$(stat -c '%s' "$SRC/wslcUI.pri")" ]; then
  cp "$MERGED_PRI" "$DST/wslcUI.pri"
else
  cp "$SRC/wslcUI.pri" "$DST/wslcUI.pri"
fi

REQUIRED=(App.xbf MainWindow.xbf ContainerCreateWindow.xbf wslcUI.pri)
for f in "${REQUIRED[@]}"; do
  if [ ! -f "$DST/$f" ]; then
    echo "错误：发布目录缺少必需 WinUI 资源 $DST/$f" >&2
    exit 1
  fi
done
echo "已同步 $(find "$DST" -type f -name '*.xbf' | wc -l) 个 XBF + wslcUI.pri -> $DST"
