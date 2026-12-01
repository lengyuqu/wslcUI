#!/usr/bin/env bash
# 一键打 Windows 安装包：自包含发布 → 补 WinUI 资源 → Inno Setup 编译。
#
# 用法：
#   bash scripts/build-installer.sh
#
# 产物：bin/installer/wslcUI-<版本>-setup.exe
#
# 为什么需要「补 5 个文件」：dotnet publish 不会输出 WinUI 的 XBF 与应用 .pri，
# 它们只出现在 build 输出目录里。少了这几个文件，安装后 exe 启动即找不到 XAML 资源。
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

TFM="net10.0-windows10.0.26100.0"
PUBLISH="bin/publish/inno"
BUILD_OUT="src/wslcUI/bin/x64/Release/$TFM/win-x64"
XAML_FILES=(App.xbf MainWindow.xbf TerminalWindow.xbf ContainerFilesWindow.xbf wslcUI.pri)

# 宿主会话偶尔会丢这些变量 → dotnet restore 报 NU1301 / InstallerBase NRE
export LOCALAPPDATA="${LOCALAPPDATA:-$USERPROFILE/AppData/Local}"
export ProgramFiles="${ProgramFiles:-C:\\Program Files}"
export ProgramData="${ProgramData:-C:\\ProgramData}"
export ALLUSERSPROFILE="${ALLUSERSPROFILE:-C:\\ProgramData}"

# 只取数字版本：csproj 的注释里还写着一个示例 <Version>X.Y.Z</Version>，
# 直接 `sed 's:.*<Version>\(.*\)</Version>.*'` 会先把注释抓出来。
VERSION="$(sed -n 's:.*<Version>\([0-9][0-9.]*\)</Version>.*:\1:p' src/wslcUI/wslcUI.csproj | head -1)"
if [ -z "$VERSION" ]; then
  echo "错误：没能从 csproj 读到 <Version>" >&2
  exit 1
fi
echo "==> 版本 $VERSION"

echo "==> 清理并发布到 $PUBLISH"
rm -rf "$PUBLISH"

dotnet publish src/wslcUI/wslcUI.csproj \
  -p:Platform=x64 -c Release -r win-x64 \
  --self-contained true -p:WindowsAppSDKSelfContained=true \
  -o "$PUBLISH" >/dev/null

echo "==> 补 WinUI 的 XBF / PRI"
for f in "${XAML_FILES[@]}"; do
  if [ ! -f "$BUILD_OUT/$f" ]; then
    echo "错误：$BUILD_OUT/$f 不存在（先跑一次 Release 构建？）" >&2
    exit 1
  fi
  cp "$BUILD_OUT/$f" "$PUBLISH/"
done

echo "==> 编译安装包"
# 不传 /DPublishDir：iss 里的默认值已经指向 bin/publish/inno。
# 顺带避开 MSYS 的路径转换 —— 它会把 `/DPublishDir=..\bin\...` 当成路径改写成 D:\...，
# iscc 于是认为有两个脚本文件而报错。
iscc installer/wslcUI.iss | tail -3

SETUP="bin/installer/wslcUI-$VERSION-setup.exe"
if [ ! -f "$SETUP" ]; then
  echo "错误：没有产出 $SETUP" >&2
  exit 1
fi
echo
echo "完成：$SETUP  ($(du -h "$SETUP" | cut -f1))"
