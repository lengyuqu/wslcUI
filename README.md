# wslcUI

Windows 原生 UI 的 **WSL 容器 (wslc)** 管理工具。v1.6.0 起**镜像来源显式分离**：SDK Session 镜像继续可见、可删除，但普通用户的默认拉取与**持久化容器创建/运行**统一走 `wslc` CLI 默认会话（方案 A），解决 SDK 与 CLI 命名空间互相不可见导致“拉取的镜像不能直接运行”的问题。容器列举/生命周期、网络/卷 CRUD、stats、镜像构建、交互式终端继续桥接 `wslc` CLI；SDK 保留镜像查询与一次性 `RunAndCaptureAsync`。v1.7.0 在创建容器窗口加入**配置模板**（保存/加载/查看/重命名/删除），模板只保存可复用非敏感配置：**环境变量值永不写入模板**，命令/参数/Entrypoint/标签/健康检查配置默认不保存，加载后重新复验当前镜像并要求确认，不会自动创建容器。**v1.8.0 增加单容器日志查看与实时跟踪**：现有日志抽屉支持最近行数、历史加载、开始/停止跟踪、缓冲区搜索、自动滚动与暂停滚动、清空显示缓冲、容量/丢弃/截断提示；日志目标使用捕获并复验的可信 ID，重试跟踪必须由用户显式触发。**v1.9.0 增加容器详情诊断摘要**：详情面板新增「诊断」分区，展示可信身份、运行状态、退出码/起止时间/重启次数/健康检查安全摘要、镜像/网络/端口/挂载/资源限制，区分加载中、成功、部分可用、未配置、后端不支持、目标失效和查询失败，并提供刷新、查看日志、浏览文件与挂载/概览入口。**v2.0.0 为发布准备版本（开发分支版本 `2.0.0`，尚未正式发布）**：重写隔离环境真实后端验收脚本（默认拒绝写入、唯一资源身份、写前/写后复验、失败/超时清理、PASS/FAIL/SKIP/NOT RUN 报告与手动恢复信息）并新增 Fake wslc 工具测试；诊断解析补充顶层 `Ports` / `HostConfig.Healthcheck` 兼容回退；完成构建、单测、只读 Verify、Fake GUI 与自包含发布/安装包文件检查。**真实后端写入、真实日志/诊断、真实 GUI 与安装升级卸载未获授权，均未执行** —— 详见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)、[docs/CLI-COMPATIBILITY.md](docs/CLI-COMPATIBILITY.md)、[docs/ACCEPTANCE-v2.0.0.md](docs/ACCEPTANCE-v2.0.0.md) 与 [docs/RELEASE-READINESS-v2.0.0.md](docs/RELEASE-READINESS-v2.0.0.md)。

## 定位

> **wslcUI 是 `wslc` 的原生 Windows GUI —— 补上 Docker Desktop 里 Docker 帮不上忙的那一层。**

`wslc`（WSL Containers，3.1.0）已经把 Docker Desktop 的**下面三层收进了操作系统**：
独立 VM（每会话一个，含独立 VHD）、`dockerd` + `containerd` 引擎、`wslc.exe` / `container.exe` CLI。
**唯一没有人替它做的是最上面的 Dashboard 层** —— 这正是 wslcUI 存在的理由：

| 层 | Docker Desktop | Windows 现状 |
|----|----------------|--------------|
| Dashboard（GUI） | Docker Desktop | **wslcUI ← 本仓库** |
| Compose / K8s / 扩展 | Docker Desktop | ⚠️ 缺口（wslc 本身没有 `compose`） |
| CLI | `docker` | `wslc.exe` / `container.exe`（wslc 提供） |
| 引擎 | `dockerd` | `dockerd` + `containerd`（wslc 提供，VM 内） |
| VM | Docker Desktop 自带 | 每会话独立 VM + VHD（wslc 提供） |

**边界说明（不吹）**：wslcUI 提供的是 **Docker Desktop Dashboard 那一层的等价物**，
不是 Docker Desktop 的对等替代 —— 后者还打包了 Compose 多容器编排、单节点 Kubernetes、
Extensions 市场、Scout 漏洞扫描与镜像仓库集成，这些 wslc 侧没有，GUI 也变不出来。
wslcUI 的差异化在于**走 SDK + CLI 双通道**（对 SDK/CLI 命名空间分裂有针对性处理；v1.6.0 增加**来源标识、镜像多标签保留、完整 ID/摘要身份**与**独立创建容器窗口**，支持端口/网络、卷与目录挂载、环境变量/标签、资源限制、重启策略、参数校验、实时命令预览与脱敏；v1.7.0 增加**容器创建配置模板**与更严格的预览脱敏）、
**真 TTY 终端**（ConPTY + XTerm.NET cell 渲染，非日志尾巴）、**容器内文件浏览**、
**实时 CPU / 内存曲线**、**挂载关联双向视图**、**端点面板**、**容器事件实时流**
（带过滤 / 暂停显示，事件驱动自动刷新列表）、以及**占用统计 + 一键清理**。
卷 / 网络创建支持**标签**（`wslc -l`），镜像支持**多选批量删除**；拉取 / 推送 / 构建可请求取消（默认拉取走 CLI 时会尽力终止进程树，SDK 会话拉取能力不再作为普通用户默认入口），
应用自身带**系统日志**（`%LOCALAPPDATA%\wslcUI\logs`，按天分文件、自动清理），排障有据可查。

### 对标社区同行的取舍（2026-10-02 核实）

wslc 3.0.x GA 公告点名的社区项目里有两个同构 GUI 客户端。逐条核实后的结论：

| 能力 | wslcUI | 备注 |
|------|--------|------|
| 容器/镜像/网络/卷生命周期 | ✅ | 已追平 |
| 真 TTY 终端（ConPTY + XTerm.NET + 真键盘转发） | ✅ **独有** | 社区两款都没有 |
| 容器内文件浏览 | ✅ **独有** | 同上 |
| 挂载关联双向视图 | ✅ **独有** | 同上 |
| 端点面板 | ✅ | 社区竞品有对标功能 |
| 容器事件实时流 | ✅ | 竞品用 `wslc events` 做了活动流 |
| 活动流过滤 / 暂停显示 + 事件驱动自动刷新 | ✅ | 交互对齐 wslstack 事件面板 |
| 单容器日志查看 / 实时跟踪 | ✅（Fake + 单测；真实日志跟踪未执行） | 最近行数、搜索当前缓冲区、暂停滚动≠停止跟踪、容量上限与丢弃提示、手动重试 |
| 容器详情与健康诊断摘要 | ✅（Fake + 单测；真实 inspect 新字段未验证） | 可信 ID 复验、生命周期/健康/配置白名单摘要、状态区分、隐私脱敏、共享一次 inspect |
| 批量操作（Select 模式） | ✅ | 容器 + **镜像批量删除** |
| 卷 / 网络创建标签（`wslc -l`） | ✅ | 每行 `KEY=VALUE`，带校验 |
| 拉取 / 推送 / 构建任务取消 | ✅/⚠️ | 默认 CLI 拉取、推送、构建尝试结束进程树；SDK 会话内旧拉取路径不再作为默认入口 |
| 镜像出向（push / tag / save / load / import） | ✅ | 竞品亦具备 |
| 容器仓库登录 | ✅ | `--password-stdin`，不落盘 |
| `container export` / `kill`、`network connect`/`disconnect` | ✅ | — |
| **Compose 编排** | ❌ **不做** | wslc 自身无 `compose`（官方称「呼声最高、无时间表」）。竞品是**自己写编排层**（读 yaml → 依赖排序 → 健康门控），属另写一个产品 |
| **k3s 单节点集群** | ❌ **不做** | wslc 无任何编排/K8s 命令，结构性缺口 |
| **WSL 引擎控制**（重启会话/装更新/改存储位置） | ❌ **不做** | wslc 只有 `system session {enter,list,run,shell,terminate}` + `settings`（打开 yaml），无「重启引擎/检查更新」命令；硬做等于自己拼 `wsl.exe` |
| **Intune 企业策略感知** | ❌ **不做** | 需企业环境才有意义，个人开发机永远走不到该分支 |
| **AI 助手 / 诊断** | ❌ **不做** | 与「纯本地、无账号无 API Key」的定位冲突 |
| 镜像更新徽章（digest 比对 registry） | ❌ | 需要访问外部 registry，与定位冲突 |

## 技术栈

| 层 | 选型 |
|----|------|
| UI 框架 | WinUI 3 (Windows App SDK 2.4) · Fluent Design |
| 语言 / 运行时 | C# · .NET 10 (net10.0-windows10.0.26100) |
| 模式 | MVVM — CommunityToolkit.Mvvm (源生成器) |
| 依赖注入 | Microsoft.Extensions.DependencyInjection |
| 容器后端 | `Microsoft.WSL.Containers` 3.1.0 (wslc SDK) + `wslc` CLI 桥接（对齐 wslc 3.1.0） |

## 下载即用（预编译包）

> 说明：仓库当前**尚未正式发布 v1.6.0–v2.0.0**；下面说明发布形态与构建方式。v2.0.0 发布准备已合并 `main` `bcb9f9c` 并推送 origin，本地生成 2.0.0 自包含发布目录与 Inno 安装包（未上传、未签名），未打 tag/建 release。

到 [Releases](https://github.com/lengyuqu/wslcUI/releases) 下载，两种形态任选：

| 形态 | 大小 | 说明 |
|---|---|---|
| `wslcUI-<版本>-setup.exe` | 约 62 MB | **安装版**：双击安装，自动建开始菜单与桌面快捷方式（带图标），可从「应用和功能」卸载。装到 `%LOCALAPPDATA%\Programs\wslcUI`，**不弹 UAC** |
| `wslcUI-v<版本>-win-x64.zip` | 约 88 MB | **绿色版**：解压到任意目录双击 `wslcUI.exe`，快捷方式需自己建 |

两者都**不需要安装 .NET 运行时，也不需要安装 Windows App SDK 运行时**
（自包含发布：.NET 10 与 Windows App SDK 2.4 都随包分发；解压后约 235 MB）。

唯一前置：**WSL2 + `wslc` ≥ 2.9.9**（推荐 3.1.0），见下方「环境前置」第 3 条。

> ⚠️ 安装包**未做代码签名**，Windows SmartScreen 会提示「未知发布者」，点「更多信息 → 仍要运行」即可。

自己构建自包含包：

```bash
dotnet publish src/wslcUI/wslcUI.csproj -p:Platform=x64 -c Release -r win-x64 \
  --self-contained true -p:WindowsAppSDKSelfContained=true -o bin/publish/win-x64
```

⚠️ `dotnet publish` 对 WinUI 3 有已知遗漏：**不产出** `*.xbf` 与 `wslcUI.pri`，需从 Release 构建输出补齐后才能运行。
v1.6.0 使用 `bash scripts/sync-winui-resources.sh <build-root> <publish-dir>` 自动同步**全部 XBF**（含 `Views/*.xbf` 与 `ContainerCreateWindow.xbf`）和**合并后的 `wslcUI.pri`**（取自 `win-x64/wslcUI.pri`，约 2.2 MB；构建根目录同名的几十 KB 项目级 PRI 会导致 `themeresources.xaml` 找不到），并校验必需资源清单；`scripts/build-installer.sh` 已调用该脚本，未来新增独立窗口不再漏资源。脚本会先把构建/发布目录规范为绝对路径（否则 `cd` 后相对发布目录会被解析到构建目录）。
且自包含部署下**不能**调用 Windows App SDK bootstrapper（详见 [AGENTS.md](AGENTS.md) 第 3 节——两者都会导致启动即崩）。

自己构建安装包（需要 [Inno Setup 7](https://jrsoftware.org/isinfo.php)，`scoop install inno-setup`）：

```bash
bash scripts/build-installer.sh     # 产物：bin/installer/wslcUI-<版本>-setup.exe
```

## 环境前置

1. **Visual Studio 2026 (18.x) / 2022 17.6+**，勾选工作负载 *使用 C# 的桌面开发* 与
   *Windows App SDK* (WinUI 3)。
2. **.NET 10 SDK**。
3. **WSL2 + wslc 3.1.0**（≥ 2.9.9 均可；2.9.11+、3.0.1 英文表头与 **3.0.4~3.1.0 中文表头**均已兼容）：
   ```powershell
   wsl --install --no-distribution
   wsl --update
   & "C:\Program Files\WSL\wslc.exe" --version   # 期望 3.1.0.0
   ```
4. WinUI 3 **unpackaged** 运行时：安装
   [Windows App SDK 2.4 运行时](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)
   ，或在 `wslcUI.csproj` 中设 `<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>`。

## 运行

用 Visual Studio 打开 `wslcUI.sln`，目标平台选 `x64`，`F5` 启动。

- 默认接入真实 wslc(`WslcSdkClient`)。
- 没有 WSL 也想跑界面：设置环境变量 `WSLCUI_BACKEND=fake` 启动即可使用内存 Fake 后端（`FakeWslcClient` 现为实例状态化，支持创建/运行/状态变化/名称与端口冲突/立即退出/失败/延迟取消与 SDK 独有镜像）；Fake 模式不启动真实 `wslc events` 流，并在 `ContainerActions` 禁用真实终端/附加/文件浏览入口。
- 完全隔离的 GUI 验收还可设置 `WSLCUI_SETTINGS_PATH`、`WSLCUI_LOG_DIR` 与 `WSLCUI_TEMPLATES_DIR` 指向临时目录。Fake 验收钩子 `WSLCUI_FAKE_FAIL_NEXT_CREATE=1`、`WSLCUI_FAKE_CREATE_DELAY_MS`、`WSLCUI_FAKE_CREATE_SURVIVES_CANCEL=1`、`WSLCUI_FAKE_EMPTY=1`、日志钩子 `WSLCUI_FAKE_LOG_AUTOPLAY=1`、`WSLCUI_FAKE_LOG_INTERVAL_MS`、`WSLCUI_FAKE_LOG_MAX_LINES`、`WSLCUI_FAKE_LOG_SEED_LINES`、`WSLCUI_FAKE_LOG_EMPTY=1`、`WSLCUI_FAKE_LOG_FAIL_FOLLOW=1`，以及诊断钩子 `WSLCUI_FAKE_DIAGNOSTIC_SCENARIO`（web）、`WSLCUI_FAKE_DIAGNOSTIC_DB_SCENARIO`（db）、`WSLCUI_FAKE_DIAGNOSTIC_FAIL_ONCE=1`、`WSLCUI_FAKE_DIAGNOSTIC_UNSUPPORTED=1`、`WSLCUI_FAKE_DIAGNOSTIC_REPLACE_WEB=1`、`WSLCUI_FAKE_DIAGNOSTIC_DELAY_MS` 仅影响内存 Fake，不连接真实后端，也不会启动真实 `wslc logs` / `wslc inspect`。

### 配置模板（v1.7.0）

- 入口：创建容器窗口顶部“保存为模板”/“从模板加载”打开模板管理面板；可保存当前配置、查看列表与摘要、加载、重命名、删除（删除前明确确认）。加载会先刷新当前资源并复验镜像来源，表单有未保存输入时先询问“替换当前表单”或取消。
- 保存位置：`%LOCALAPPDATA%\wslcUI\templates\<模板ID>.json`（独立于 `settings.json`，可用 `WSLCUI_TEMPLATES_DIR` 覆盖）。每个模板一个文件，使用临时文件 + `Flush(true)` + 同目录 Move 原子/等效可靠写入；损坏、字段无效或版本过高的单个文件只跳过并提示，不删除也不覆盖，其他有效模板照常加载。
- 敏感策略：**环境变量始终只保存键名与敏感标记，永不保存值**；加载后必须逐项重新输入，值确应为空时需显式点击“使用空值”。**命令、参数、Entrypoint、标签与健康检查配置默认不保存**；保存时需逐次勾选“同时保存…”才会写入。模板不加密，不是凭据管理器，也不做秘密同步。
- 预览脱敏：命令预览始终隐藏全部环境变量值（不依赖变量名判断敏感）；命令/参数/Entrypoint/标签/健康检查命令默认以 `••••••` 隐藏，需在预览区显式勾选“在预览中显示命令/参数等自由文本”才显示原文。实际执行只消费结构化参数，不解析预览字符串。
- 资源依赖：模板不是容器快照、镜像备份、Compose 或容器克隆。加载后只恢复配置；镜像必须仍存在于 CLI 默认会话且完整 ID/摘要与保存时一致，网络/命名卷/宿主机目录需在当前环境存在；容器名称、固定宿主机端口等需用户核对确认。镜像被替换、仅剩 SDK 同名镜像、同引用歧义、查询失败都会阻断提交并给出可操作提示，不会把旧模板 ID 当作授权，也不会自动创建容器。

### 身份与统计限制

容器操作、日志和挂载查询优先使用捕获并复核的完整容器 ID（`list -a --no-trunc`），避免同名重建时误用旧选择；
统计行必须与当前容器列表中的名称和 ID 唯一匹配才会显示或计入汇总。后端未提供可靠 ID、
出现歧义或列表尚未刷新时，相关统计和采样会保守隐藏，而不是按名称猜测。
短 ID 是前缀匹配，不能排除不同时刻的前缀碰撞；名称型网络操作也无法消除后端同名替换竞态。
镜像业务身份包含来源、会话、Repository、Tag、完整 ID/摘要，不再按短 ID 合并；CLI 与 SDK 同名同标签不视为同一内容。
真实后端对各容器命令的短 ID/完整 ID 兼容性应在隔离测试资源上验证（见 [docs/CLI-COMPATIBILITY.md](docs/CLI-COMPATIBILITY.md)）。

### 容器日志查看与实时跟踪（v1.8.0）

- **入口**：容器页工具栏「日志」与详情面板「查看日志」继续打开现有日志抽屉（`Views/LogDrawerView`）。抽屉显示目标名称 + 短 ID（完整 ID 在悬停提示中）及连接状态；底部固定说明“清空仅影响显示缓冲区、搜索仅作用于已加载缓冲区”。
- **历史日志**：`wslc logs -n <N> <可信容器 ID>`，默认最近 **500** 行，可选 100/500/1000/5000 行，上限 **5000** 行；查询模型也支持真实帮助已声明的 `--since`/`--until`（当前 UI 只暴露最近行数）。历史进程异常退出或取消时按结构化参数启动、并发排空 stdout/stderr、取消时终止进程树并等待回收。
- **实时跟踪**：`wslc logs -n <N> -f <可信容器 ID>`（全部经 `ProcessStartInfo.ArgumentList`，不经 shell）。开始/重试跟踪会清空当前显示缓冲并重新载入最近 N 行后追加，避免与历史重复；**没有自动重连**，异常退出后显示退出码与 stderr 诊断原因，用户手动点击「重试跟踪」。主动停止会关闭日志进程并等待回收，保留当前显示缓冲。
- **来源与编码**：`wslc logs` 不提供可靠的逐行 stdout/stderr 来源标记，因此日志行不标注来源；stderr 只作为 CLI 诊断单独展示。有状态 UTF-8 解码器处理跨块中文/emoji、CRLF/LF/单独 CR、不完整末行和超长行。
- **目标身份与并发**：打开目标时捕获可信 ID；开始历史/跟踪前与历史返回后再次通过容器列表按 ID 唯一匹配复验（同时要求名称一致、列表无不可用 ID）。列表查询失败显示“身份验证失败”而不是“不存在”；同名重建、目标删除、ID 缺失/歧义会停止日志任务并提示，不按名称回退。日志使用独立取消源，不占全局刷新忙碌锁；A/B 快速切换时旧代次的输出、错误、结束事件全部丢弃，旧任务先取消回收再启动新目标。
- **暂停滚动 ≠ 停止跟踪**：向上阅读旧日志或关闭“自动滚动”只暂停界面滚动；实时跟踪仍继续读取并写入有界队列/缓冲。恢复时不会声称没有丢失数据，容量提示会保留已丢弃/截断计数。
- **搜索 / 清空**：搜索只对已加载缓冲区做不区分大小写子串过滤并显示“匹配 X / Y 行（仅当前缓冲区）”；清空显示缓冲会同时丢弃尚未刷到界面的待显示行，但不会停止跟踪、不会删除容器后端日志；跟踪中清空后新日志继续出现。
- **容量与更新策略**：显示缓冲上限 **5000 行 / 1,000,000 字符**，单行上限 **4096 字符**（超出标记截断）；后台到 UI 有界队列上限 **2000 行 / 500,000 字符**，满时**丢弃最旧**日志并累计提示；UI 以约 **100ms** 合并刷新，每次最多 **250 行 / 128K 字符**；CLI 读取到 VM 之间有界通道（512 事件）施加背压。丢弃/截断/队列溢出在抽屉内显式提示。压测条件见 `LogsViewModelTests.Follow_HighVolumeBurstIsBatchedBoundedAndReportsDropsAndTruncation`（10,000 条合成高频行 + 5,000 字符单行）。
- **资源回收**：主动停止等待日志任务结束（子进程已退出）；切换容器/抽屉关闭/容器删除/应用关闭（`MainViewModel.Dispose → LogsViewModel.Dispose`）取消并等待日志进程回收，回收失败时 fail-closed 禁止后续启动并提示重启应用。
- **隐私**：日志内容只存在于当前 UI 缓冲，默认不写入 AppLog、设置、模板、剪贴板或导出文件；不自动生成真实日志截图。Fake GUI 验收仅使用合成日志并检查诊断日志不含日志内容。
- **真实验收状态**：仅只读核实本机 `wslc 3.1.0.0` 与 `logs --help`；**未执行**真实 `wslc logs` / `-f`（运行中/已退出容器、完整 ID、`-n`/`--since`/`--until`、删除容器、高速 UTF-8 长行、UI 关闭后真实进程回收均未实测）。详见 [docs/CLI-COMPATIBILITY.md](docs/CLI-COMPATIBILITY.md)。

### 容器详情与健康诊断（v1.9.0）

- **入口与布局**：保留三栏布局，在现有容器详情面板新增第 5 个分区「诊断」（`SelectorBar`：概览 / 诊断 / 资源 / 挂载 / 操作）。这样不打断列表选中与日志抽屉，又能直接复用已有容器身份与相关功能入口。诊断区包含状态卡（显式显示采集时间）、身份与状态、运行与健康、配置摘要、部分可用说明、排查建议、相关功能（查看日志 / 浏览文件 / 查看挂载 / 查看概览）与隐私/验证范围说明。
- **数据来源**：选中容器时通过独立 `IContainerDiagnosticsClient.InspectContainerDetailsAsync` 只发起一次 `wslc inspect <可信 ID> --format json`，同时产出旧 `Mounts` 关联所需挂载列表和 v1.9.0 诊断摘要，不再为诊断额外发起 N+1 查询。旧 `IWslcClient.InspectContainerAsync` 保留兼容；未实现新接口的旧后端在诊断区显示“后端不支持”，挂载兼容路径仍可用。
- **可用字段**：运行状态、可信名称与完整 ID、退出码、开始/结束时间、重启次数、健康检查状态（未配置/检查中/健康/不健康/未知/不可用）及安全摘要（最近检查退出码、时间、连续失败次数，**不含输出原文**）、镜像、网络与 IP/网关、端口映射、挂载摘要（bind 宿主路径默认隐藏）、资源限制（内存/CPU/共享内存/PID/重启策略）。缺失、null、错误类型、未知字段或未知版本不会使页面崩溃；不可用、无效、未配置、不支持、查询失败分别显示。
- **刷新与缓存**：`采集时间` 明确标注最近一次成功 inspect 的时间；点击「刷新诊断」会取消旧请求、清空旧摘要后重新采集。主列表刷新后，仅在当前选中容器状态变化时自动刷新一次诊断；身份变化/删除/同名重建则立即清除旧值。手动刷新与自动刷新重叠时按代次/取消令牌保证旧结果不会覆盖新结果。
- **身份与异步安全**：查询前捕获可信完整 ID 并校验列表唯一匹配；查询返回后再次复验列表身份，且校验 inspect 返回的 `Id`/`Name`（若存在）与目标一致。A/B 快速切换、同名重建、目标删除、列表查询失败、inspect 失败、取消或关闭均不会回填旧值；不按名称回退，不把查询失败当作资源不存在。
- **只读与建议边界**：本版本只读诊断，不自动重启、修复、重建或删除容器。非零退出码或健康检查失败时只展示可操作的排查方向（查看日志、核对挂载/端口/资源限制配置），明确标注“不代表已确认根因”。
- **隐私策略**：解析器按白名单读取字段，环境变量、命令参数、标签、`State.Error`、完整命令行、健康检查输出原文与原始 JSON **不进入诊断模型、UI、AppLog、异常消息或持久化文件**；不提供原文查看、自动复制或导出。解析失败异常消息固定且不带原始输出片段；健康检查只展示退出码/时间/失败次数等安全摘要。测试夹具全部为合成数据，不记录真实用户路径或容器敏感 inspect。
- **字段证据与真实验收**：真实输出/已有可靠夹具只确认 `Name` 与 `Mounts[]`（wslc 2.9.9 实测）；v1.9.0 新增的 `State`/`RestartCount`/`Config`/`NetworkSettings`/`HostConfig` 字段按 Docker 风格兼容映射与合成夹具实现，**尚未在真实 wslc 3.1.0 容器上逐项验证**。本机只读核实 `wslc 3.1.0.0` 与 `inspect --help`；当前 `list -a --no-trunc` 为 0 个容器，未执行真实 inspect，也未创建/修改/删除任何真实容器。缺失或格式变化时界面保守显示不可用/部分可用，不猜测数值或状态。详见 [docs/CLI-COMPATIBILITY.md](docs/CLI-COMPATIBILITY.md)。
- **Fake 与验收**：`FakeWslcClient` 实现诊断接口，提供运行/停止/异常退出、健康/不健康/检查中、无健康检查、缺字段、部分失败、查询失败、不支持、目标替换等可控场景，全部为内存合成数据，不启动真实 `wslc`、事件流或终端。`scripts/gui_acceptance_v190.py` 在隔离 Fake 环境中覆盖各状态、目标切换、错误恢复、亮/暗主题、窄窗口与相关功能入口，并检查无新增 `wslc.exe` 与 AppLog 无合成敏感标记。

### v2.0.0 发布准备（未正式发布）

- **隔离验收工具**：`scripts/verify-container-isolation.ps1` 默认拒绝写入（必须显式 `-ConfirmIsolatedEnvironment`、`-IsolationScope` 与已存在于 CLI 默认会话的 `-TestImage`）；生成唯一 `runId`/资源名/标签，写前检查名称冲突，`create`/`run -d` 用 `--cidfile` 获取并复核 64 位完整 ID，每次写操作前后按完整 ID 复验；不 `prune`、不 `pull`/`push`/`image rm`；可选卷/网络/宿主目录/端口/exec/cp 仅在显式开关下使用；失败/超时清理并区分 `PASS`/`FAIL`/`SKIP`/`NOT RUN`；报告不含环境变量值、凭据、完整 inspect 原文或真实日志。安全边界与手动恢复见 [docs/ACCEPTANCE-v2.0.0.md](docs/ACCEPTANCE-v2.0.0.md)。
- **工具测试**：`scripts/tests/fake_wslc/FakeWslc.cs` + `scripts/tests/test_verify_container_isolation.py` 用 Fake wslc.exe 与隔离临时目录覆盖参数拒绝、名称冲突、身份不一致、create 失败/超时/缺 cidfile、日志失败、诊断可选字段、rm 失败、`-KeepResources`、路径边界与可选资源清理，**17 项全部通过**（不接触真实资源）。
- **诊断兼容回退**：根据 `wslc 3.1.0.0` 二进制静态字段名线索，在 `ContainerInspectParser` 补充顶层 `Ports` 与 `HostConfig.Healthcheck` 回退（仍标注待真机确认，新增 2 个合成测试，单测 1150 项）。
- **验证结果（本轮实际执行）**：Debug / x64 Release 构建 0 错误 0 警告；单测 **1150** 通过；只读 Verify **11 PASS / 0 FAIL / 7 NA**（ConPTY 仍 `0xC0000142`）；发布 exe Fake GUI v190 12/12、v180 5/5、v170 3/3 通过；`bin/installer/wslcUI-2.0.0-setup.exe` 已生成（未签名）；**真实后端写入/真实日志/真实 inspect/真实 GUI/安装升级卸载均 NOT RUN**（未获隔离授权），是正式发布阻塞项。详见 [docs/RELEASE-READINESS-v2.0.0.md](docs/RELEASE-READINESS-v2.0.0.md)。

## 已知缺口

- `WslcSdkClient` 中**容器列举 / 启停 / 删除 / 日志 / inspect**、**网络 / 卷整套 CRUD**、**资源监控 stats**、**镜像构建**、**交互式终端**
  均桥接 `wslc` CLI（`WslcCli.cs` / `Services/ConPty.cs`）。**3.1.0 SDK 已补上一批投影**（`Session.OpenContainer` /
  `Container.Inspect` / `Container.Connect|DisconnectNetwork` / `Session.GetNetworks|CreateNetwork|DeleteNetwork` /
  `Session.CreateVhdVolume|DeleteVhdVolume` / `Session.Authenticate` / `Tag|Push|Import|LoadImage`），
  但**这些新投影落在 SDK 自己的命名空间**（`%LOCALAPPDATA%\wslcUI\session`），与 `wslc` CLI 的 WSL2 命名空间
  **互不可见**（SDK 建的容器 CLI 看不到，CLI 的容器 `OpenContainer` 也打不开）—— 本 UI 的容器、网络和卷管理针对 CLI 命名空间，
  相应 SDK 投影不能用于这些 CLI 资源；SDK 仍无 `Session.GetContainers()` 全量列举、无 stats / logs / build 投影。
  因此 CLI 桥继续保留，SDK 原生化**不是**待办（见 AGENTS.md 第 6 节「命名空间隔离」）。
  **v1.8.0 日志**：新增独立 `IContainerLogsClient`（历史/跟踪），`WslcSdkClient` 与 `FakeWslcClient` 实现；旧 `GetLogsAsync` 一次性路径保留兼容。历史/跟踪真实行为未在隔离环境验收，不能把 Fake/帮助文本当作真实后端通过。
  **v1.6.0 方案 A**：普通用户默认拉取（`wslc pull`）与持久化容器创建/运行（`wslc create` / `wslc run -d`）统一走 CLI 默认会话；SDK 保留镜像查看/删除与一次性 `RunAndCaptureAsync`。**镜像列举不再按短 ID 合并**：`ListImagesDetailedAsync` 分别返回 CLI 与 SDK 来源镜像，保留同 ID 多标签；单个来源查询失败时保留另一来源并显示来源警告，两个来源都失败才报错。
  GUI 删除/推送/打标签使用 `ImageInfo` 来源感知重载：CLI 来源严格复验完整身份后操作 CLI，SDK 来源只在 SDK 会话精确匹配后删除，SDK 独有镜像禁用运行/推送/打标签并提供显式确认的“在默认会话重新拉取”。检查与实际操作之间仍有引用级竞态（CLI `create` 按镜像引用解析）；详细限制与真实验收状态见 [docs/CLI-COMPATIBILITY.md](docs/CLI-COMPATIBILITY.md)。
- **v1.6.0/v1.7.0 容器创建窗口**：容器页“创建容器”/空态“创建第一个容器”、镜像页“运行”、镜像详情“运行此镜像”、构建页“运行此镜像”均可打开独立 `ContainerCreateWindow`。支持基本配置、端口与网络（多映射、TCP/UDP、本机绑定、随机端口语法）、命名卷与目录挂载（原生 FolderPicker）、环境变量（Key/Value 表 + 批量粘贴、敏感值遮罩/显式显示/预览脱敏）、标签、CPU/内存/共享内存/GPU、重启策略、停止超时、自动删除（默认关）、拉取策略、DNS、tmpfs、健康检查；v1.7.0 增加配置模板保存/加载/查看/重命名/删除与加载确认、环境变量值重新输入提示；实时字段校验、命令预览（PowerShell 引用展示）、取消与失败重试；创建后刷新资源并按可信 ID 自动定位容器。模板加载后仍走现有校验器、命令构建/预览、全局操作互斥与结果分类/刷新定位链路。高级参数与模板的真实后端兼容性待隔离验收。
- **发布资源**：`scripts/sync-winui-resources.sh` 自动同步全部 XBF + `wslcUI.pri`；`scripts/build-installer.sh` 与自包含发布检查共用该脚本。
- 资源监控（`wslc stats` + `WslcCli.ParseStats`，表格解析）已实现，列表为单次快照、「刷新统计」按钮独立触发。wslc 3.1.0 仍不接受 docker 的 `--no-stream` 标志——默认就是一次性快照。
  ⚠️ **必须带 `-a`**（2026-10-02 实测修正）：`wslc stats` **不带参数时只返回一个容器**，统计页此前因此永远只显示 1 行 —— 存量 bug，已改为 `stats -a`（返回全部容器，含已停止的，其值为真实的 0）。
- **统计页实时曲线（2026-10-02 新增）**：wslc 的 stats 不流式，所以「开始采样」按钮每 3 秒轮询一次 `wslc stats -a --format json` 并自己攒历史（每容器最多 60 点）。详情面板按选中容器画 **CPU / 内存两条独立曲线**（刻意不叠在一张图里 —— 各自按本批最大值缩放，叠起来会诱使人跨曲线比高度）。曲线逻辑是纯函数 `Services/SparklineGeometry.cs`（不依赖任何 UI 类型，可单测）。离开统计页自动停采样。
- **活动流页（2026-10-02 新增）**：`wslc events` 实时流。事件行格式
  `<ISO8601纳秒> <类别> <动作> <ID> (key=value, …)`，解析器
  `Services/EventLineParser.cs`（纯函数）。实测动作集：`container create|start|kill|stop|destroy`、
  `network connect|disconnect`。`value` 内可含逗号与尖括号（`maintainer=NGINX Docker Maintainers <…>`），
  故按「合法 `key=` 前缀」定位边界而非简单 split 逗号。
  ⚠️ **两个实测坑**：
  ① **事件流永不退出** —— 即使带 `--since` 也继续挂在 stdout 等新事件
  （`timeout` 杀它得到退出码 124），所以**绝不能 `ReadToEndAsync`**；
  历史回读用 `ListEventsAsync` 的「逐行异步读 + 空闲 400ms 即止」；
  页面离开时 `Stop()`，否则留下常驻 `wslc.exe`。
  ② `timeout N wslc events > file` **读到 0 行**（管道缓冲），但同一命令用
  `OutputDataReceived` 逐行读立刻拿到数据 —— **不是 wslc 缺陷**，别据此误判。
  纳秒时间戳超出 `DateTimeOffset` 分辨率：低 2 位另存 `SubTickNanoseconds`
  参与 `SortKey` 全序比较，否则同一 100ns 内的事件排序不稳定。
- **端点面板（2026-10-02 新增）**：聚合全部**运行中**容器已发布到宿主的端口，
  一键复制 `ip:port` / 打开浏览器。数据来自容器行的 Ports 列，经
  `Services/EndpointParser.cs` 纯函数解析（不额外调 CLI）。真实列形态
  `127.0.0.1:18096->80/tcp, 127.0.0.1:18095->443/tcp`；绑定 `0.0.0.0` 的端点
  会给出「局域网可访问」警告。
  打开外部程序走 `Process.Start` + `UseShellExecute=true` 而非 WinRT
  `Launcher.LaunchUri` —— 本项目是 **unpackaged**（无包身份），后者默认处理器解析不可靠。
- **批量操作 Select 模式（2026-10-02 新增）**：容器页「多选」进入多选态，
  批量启动/停止/删除。`SelectionMode` 在 `SelectionChanged` 里切（单选时与原行为一致），
  选中项名字经 `SetBulkSelection` 汇成唯一事实源；批量动作**逐个容错**——
  单个失败不中断其余，结束后汇总成功/失败计数。
- **镜像出向与容器强杀（2026-10-02 新增）**：`image push [-a] / tag / save / load / import`、
  `registry login --password-stdin / logout`、`container export / kill`、
  `network connect / disconnect`、`system info` 全部桥接。
  ⚠️ 与 docker 的参数形态有实质差异（已逐条 `--help` 核实）：
  `push` 只有**一个**位置参数（无「源+目标」双参形态）；`save` 的 `<image>...` 必填且
  **没有「导出全部」**；`load` 用 `-i`；`import` 的 tar 是**必填位置参数**且**没有 `-o`**。
  **登录必须走 `--password-stdin`** —— `-p` 会把密码暴露在进程命令行上；
  密码只经管道进子进程，不落盘、不进日志、不进异常消息。
- **容器内文件浏览（2026-10-02 新增）**：独立窗口 `ContainerFilesWindow`（对标 Docker Desktop 的 Container File Explorer 的**子集**：浏览 / 上传 / 下载 / 删除，不含在线编辑）。列目录走 `wslc exec <id> ls -la <path>`，搬文件走 `wslc container cp`；目标身份在异步边界复验。仅对**运行中**容器可用，ID 参数的真实后端兼容性仍待隔离环境验证。
  ⚠️ **wslc 的 `container cp` 与 docker 语义不同**（实测 2026-10-02）：上传目标**必须是容器内已存在的目录**且**不能指定目标文件名**；`cp file ctr:/tmp/new.txt` 会报 `ERROR_PATH_NOT_FOUND`，`cp - ctr:/tmp/new.txt`（stdin 形态）同理。因此 UI 只提供「上传到当前目录」，文件名沿用本地文件名。
- 镜像构建（`wslc build -t <tag> <context>`，`WslcCli.BuildImageAsync`，逐行流式回传日志）已实现，「构建」页含上下文目录选择 + 标签 + 滚动日志。
- 容器挂载关联与 v1.9.0 诊断（`wslc inspect <可信 ID> --format json`，`WslcCli.InspectContainerDetailsAsync` / `InspectContainerAsync`）已实现：容器列表「卷」列 + 详情面板「挂载」区块 + 卷页的反向被引清单 + 「诊断」分区；选中容器时只按需异步 inspect 一次并共享结果，不并入主刷新（避免 N+1），有独立取消源、前后身份复验与代次隔离防止陈旧回填。部分字段/挂载解析失败时保留旧 Mounts 列表但标记失败/未复核；诊断摘要清空旧值，不把旧结果当当前有效数据。新增诊断字段的真实后端证据边界见 [docs/CLI-COMPATIBILITY.md](docs/CLI-COMPATIBILITY.md)。
- **维护页（磁盘占用 + 一键清理，2026-10-02 新增）**已实现：4 张占用卡片 + 5 条清理命令（已停止容器 / 悬空镜像 / 全部未用镜像 / 未使用网络 / 未使用卷）+ CLI 原始输出区，破坏性操作全部走确认对话框。
  ⚠️ **占用合计只覆盖镜像** —— wslc **没有** `system df` 之类的总占用命令；`wslc volume list --format json` 的 `Size` 恒为 `"N/A"`；容器大小只以 `0B (虚拟 451MB)` 这种混合形态出现在 `list -a --size`（解析脆弱，刻意不采）。因此容器/卷只显示**数量**而非体积；若某个镜像 SIZE 解析失败，合计前缀加 `≥` 明示是下界。
- 交互式终端：`wslc exec -it <id> /bin/sh`（容器内起新进程）与 `wslc attach <id>`（附加到运行中容器的现有前台进程），经 Windows Pseudoconsole（`Services/ConPty.cs`）给容器真 TTY；渲染走 **XTerm.NET（VT 解析 + cell 缓冲）+ 自研 WinUI 渲染层**（`Terminal/TerminalView.cs`，256 色 / 真彩色 / bold / inverse / CJK 双宽），选型见 [docs/TERMINAL-RENDER-DECISION.md](docs/TERMINAL-RENDER-DECISION.md)。输入侧为**真键盘转发**（`Terminal/TerminalInputMapper.cs`：KeyDown / 字符 / 粘贴直达 PTY stdin，Ctrl/Alt 组合键自合成），非 InputBox 整行发送。名称参数曾真机联调；改用 ID 后的真实后端兼容性仍待验证。
  ⚠️ 开发机（Win11 26200.9278 insider）存在**机器级 ConPTY 故障**：任何 PTY 子进程 `0xC0000142` 启动即死（三重实验定责系统，与 wslcUI 无关）。开窗前的 `PseudoConsole.ProbeHealth()` 预检会拦下并弹诊断，不会开出一个黑屏死窗口。
- **SDK 锁 `Microsoft.WSL.Containers` 3.1.0，对齐 wslc 3.1.0 CLI**（2026-12-13 升级）。
  nuget.org 的发布序列是 `2.9.3 / 2.9.9 / 3.0.1 / 3.0.3 / 3.0.5 / 3.1.0` —— 3.1.0 起 SDK 不再滞后于 runtime 补丁号。
  3.0.3 → 3.1.0 的 winmd 差异经字符串级比对为**纯增量、无删除**（+40 个公开标识符，全部是 network 相关），
  升包唯一需要处理的是**类型撞名**：SDK 新增 `Microsoft.WSL.Containers.NetworkInfo`，与 `wslcUI.Models.NetworkInfo`
  冲突（表现为 `CS0738` 接口未实现 + 连锁 `WMC0001/WMC0909/WMC9999` 假象）→ `WslcSdkClient.cs` 加别名 `UiNetworkInfo`。
  升包后全套质量门复跑通过（sln Debug 0/0、x64 Release 0/0、401 单测、verify 13 PASS / 0 FAIL / 4 NA）。
  ⚠️ **3.0.4 起的 CLI 表头本地化仍然生效**：`images` / `network ls` / `volume ls` 的表头是
  **中文**（`存储库 / 标记 / 图像 ID / 已创建 / 大小`、`网络 ID / 名称 / 驱动程序 / 范围`、`驱动程序 / 卷名称`），
  且实测**与 `LC_ALL` / `LANG` 无关**（恒为中文，不能靠切 locale 规避）。3.1.0 实测表头与 3.0.4 完全一致，
  `list -a` / `stats` 表头也未变。
  解析器已改为**中英双语 caption 匹配**（`WslcCli.ParseImageList` / `ParseNetworkList`），两代输出都认。
  **仍无 `compose` 命令**（官方列为最想要的待办，无时间表）。

## 验证与测试

```bash
# 1) 构建（含 tools 下的诊断/验收工具）
dotnet build wslcUI.sln -c Debug

# 2) 单元测试
dotnet test tests/wslcUI.Tests/wslcUI.Tests.csproj -p:Platform=x64 -c Debug

# 3) 只读真机验证（不修改容器/镜像；写探针需授权的隔离环境）
dotnet run --project tools/wslcUI.Verify -p:Platform=x64 -c Debug -- --read-only
```

v2.0.0 开发基线（未正式发布）：单测 **1150** 项全部通过（v1.9.0 为 1148 项，v1.8.0 为 1110 项，v1.7.0 为 1052 项，v1.6.0 为 1029 项，v1.5.1 为 972 项）；Debug / x64 Release 构建均 0 错误 0 警告；只读 Verify **11 通过 / 0 失败 / 7 跳过**（ConPTY 预检仍为 `0xC0000142`，V5–V7 记 NA）；隔离验收工具 Fake 测试 17 项全部通过。发布 exe 在隔离 Fake 环境通过 `scripts/gui_acceptance_v190.py` 全部 12 个场景、`gui_acceptance_v180.py` 5/5 场景、`gui_acceptance_v170.py` 3/3 场景；`gui_acceptance_v160.py` 的 failure/cancel/empty/light/compact 通过，main 场景旧 UIA 健康字段断言在当前布局下失败（脚本过旧，未计为通过）。自包含 publish 后同步 **17 个 XBF**（含 `Views/DetailPaneView.xbf`、`Views/LogDrawerView.xbf`）与 **2,272,408 字节**合并 PRI，并已生成 `bin/installer/wslcUI-2.0.0-setup.exe`（64,628,844 bytes，SHA-256 `ace406d539ddd9074a5915d06e6f03a303f2ef585f0c4e510a54531daecd1096`，未签名）。**真实容器创建/生命周期/日志跟踪/真实 inspect 新字段/真实 GUI/安装升级卸载均未执行**（无明确隔离环境授权；当前环境 0 容器）。独立真实后端验收脚本仍为 `scripts/verify-container-isolation.ps1`（默认拒绝运行），本轮只读 Verify 不写容器/镜像。

环境前置自检：`powershell -ExecutionPolicy Bypass -File scripts\verify-env.ps1`。
质量门与覆盖范围详见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) 第 7 节。

## 项目结构

```
wslcUI/
├── wslcUI.sln                    # 4 个项目：src/wslcUI、tests、tools/ConPtyProbe、tools/wslcUI.Verify
├── README.md
├── AGENTS.md                     # 给接手 agent 的速查/防坑指引
├── Directory.Build.props         # dotnet CLI 构建 WinUI 3 所需的 AppxMSBuildToolsPath 修正
├── docs/
│   ├── ARCHITECTURE.md           # 分层、镜像来源/创建架构决策、SDK 缺口与桥接策略、质量门
│   ├── CLI-COMPATIBILITY.md      # CLI 选项/目标 ID 兼容性矩阵与真实验收状态
│   ├── ACCEPTANCE-v2.0.0.md      # 隔离验收工具安全边界、手动恢复与安装验收运行手册
│   ├── RELEASE-READINESS-v2.0.0.md # v2.0.0 发布准备报告（真实后端/安装未执行项与阻塞）
│   ├── TERMINAL-RENDER-DECISION.md
│   └── ui-design/                # 设计方案与可交互原型
├── scripts/
│   ├── verify-env.ps1            # 环境前置检查
│   ├── verify-container-isolation.ps1 # 隔离环境真实后端验收（默认拒绝；唯一资源/身份复验/清理报告）
│   ├── tests/                    # 隔离验收工具 Fake wslc 与 17 项自测（不接触真实资源）
│   ├── sync-winui-resources.sh   # 自动同步全部 XBF + PRI（发布/安装包共用）
│   ├── build-installer.sh        # 自包含发布 → 同步资源 → Inno Setup
│   ├── gui_acceptance_v160.py    # Fake 隔离 GUI 验收（需 pywinauto/Pillow）
│   ├── gui_acceptance_v170.py    # v1.7.0 模板主流程/亮暗主题/窄窗口 Fake GUI 验收
│   ├── gui_acceptance_v180.py    # v1.8.0 日志抽屉 Fake GUI 验收（合成日志/隔离环境）
│   └── gui_acceptance_v190.py    # v1.9.0 诊断分区/各状态/错误恢复/亮暗/窄窗口 Fake GUI 验收（合成数据）
├── src/wslcUI/
│   ├── wslcUI.csproj
│   ├── App.xaml(.cs)             # DI 容器 + 启动
│   ├── MainWindow.xaml(.cs)      # 主窗口外壳：Mica + WinUI TitleBar + NavigationView（侧栏 + 内容 + 详情面板三档宽度 + 日志抽屉 + 状态栏；10 page：概览/容器/镜像/网络/卷/统计/构建/维护/端点/活动）
│   ├── ContainerCreateWindow.xaml(.cs) # 独立创建容器窗口（5 配置页 + 命令预览 + 提交/取消/自动定位）
│   ├── Views/                    # 10 个页面 + 详情面板 + 日志抽屉各自成 UserControl（x:Bind，壳只剩外壳）
│   │   ├── DashboardView.xaml(.cs)   # 概览（默认首屏：计数卡 + 引擎健康 + 性能表）
│   │   ├── ContainersView / ImagesView / NetworksView / VolumesView / StatsView
│   │   ├── BuildView / MaintenanceView / EndpointsView / EventsView
│   │   ├── DetailPaneView.xaml(.cs)  # 详情面板（容器五 Tab：概览/诊断/资源/挂载/操作）
│   │   └── LogDrawerView.xaml(.cs)   # 日志抽屉（历史/跟踪/搜索/暂停滚动/清空/容量提示）
│   ├── TerminalWindow.xaml(.cs)  # 交互式终端窗口（exec / attach）
│   ├── ContainerFilesWindow.xaml(.cs) # 容器内文件浏览窗口（浏览/上传/下载/删除）
│   ├── Program.cs                # WinUI 3 入口（Windows App SDK 2.4 bootstrap）
│   ├── app.manifest
│   ├── Models/                   # ContainerInfo / ContainerCreateOptions / ContainerCreateResult / ContainerTemplate（v1.7.0，仅保存环境变量键名） / ContainerLogQuery/LogLine/日志事件（v1.8.0） / ContainerDiagnostics/ContainerInspectSnapshot/诊断状态枚举（v1.9.0） / ContainerPortMapping / ContainerVolumeMapping / ContainerEnvironmentVariable / ImageInfo (+SourceKind/Session/完整Id/Digest/Identity) / ImageSourceKind / ImageListResult / 其它既有模型
│   ├── Converters/
│   ├── Services/
│   │   ├── IWslcClient.cs        # 后端抽象（适配器接口）
│   │   ├── IResourceAccess.cs    # 资源集合只读访问 + 局部刷新（页面级子 VM 的依赖入口）
│   │   ├── WslcSdkClient.cs      # 真实后端：来源分离镜像查询/删除 + SDK 一次性执行 + 转发 WslcCli
│   │   ├── WslcCli.cs            # CLI 桥接 + 表格/JSON 解析器 + 错误码中文映射
│   │   ├── WslcCli.Logs.cs       # v1.8.0 日志结构化参数/历史读取/并发 stdout+stderr 实时跟踪/回收
│   │   ├── WslcCli.ContainerRun.cs # CLI 默认拉取 + create/run -d + cidfile/结果核对
│   │   ├── ContainerInspectParser.cs # v1.9.0 inspect 白名单解析（单对象/数组、缺字段/坏类型容错、隐私过滤）
│   │   ├── IContainerLogsClient.cs # 独立日志能力接口（不破坏既有 IWslcClient 实现）
│   │   ├── IContainerDiagnosticsClient.cs # 独立诊断能力接口（共享一次 inspect 返回 Mounts + 安全诊断模型）
│   │   ├── LogLineDecoder.cs     # 有状态 UTF-8/换行/不完整末行/超长行解码器
│   │   ├── LogBuffer.cs          # 有界 LogBuffer + BoundedLogQueue（丢最旧并计数）
│   │   ├── LogUiScheduler.cs     # UI 批量刷新调度（100ms 合并；测试可手动）
│   │   ├── ImageIdentity.cs      # 镜像来源/会话/内容身份与严格匹配
│   │   ├── ContainerCommandBuilder.cs / ContainerCommandPreview.cs # 结构化 argv + 脱敏 PowerShell 预览
│   │   ├── ContainerOptionsValidator.cs # 纯逻辑字段校验
│   │   ├── ContainerTemplateStore.cs / ContainerTemplateSchemaMigrator.cs / ContainerTemplateNameValidator.cs # 模板持久化、schemaVersion 迁移、名称校验
│   │   ├── ContainerTemplateImageResolver.cs # 模板镜像快照 vs 当前 CLI 镜像的严格复验
│   │   ├── EventStreamService.cs  # `wslc events` 长驻流（异步逐行读 + 优雅停止）
│   │   ├── EventLineParser.cs    # 事件行 → ContainerEvent（纯函数，含纳秒时间戳与全序 SortKey）
│   │   ├── EndpointParser.cs     # 端口列 → 端点行（纯函数）
│   │   ├── SizeParser.cs         # 镜像 SIZE 字符串 ⇄ 字节数（纯函数，维护页占用合计用）
│   │   ├── SparklineGeometry.cs  # 采样值 → 折线坐标（纯函数，不依赖 UI 类型）
│   │   ├── ConPty.cs             # Windows Pseudoconsole P/Invoke（真 TTY，零依赖）+ 健康预检
│   │   ├── UserSettings.cs       # 主题持久化（%LOCALAPPDATA%\wslcUI\settings.json）
│   │   ├── VtStripper.cs         # R1 转义剥离（已退位，保留作回退种子）
│   │   └── FakeWslcClient.cs     # 状态化内存 Fake（含创建/运行/冲突/取消/立即退出/来源镜像/可控制日志历史与实时流）
│   ├── Terminal/
│   │   ├── TerminalView.cs       # XTerm.NET cell 渲染层（行级 TextBlock + 同属性 run 合并）
│   │   └── TerminalInputMapper.cs # 键盘 → 终端输入序列（纯函数，可单测）
│   └── ViewModels/
│       ├── MainViewModel.cs        # 壳：容器 + 导航 + 面板 + 概览 + 批量（IResourceAccess 实现）
│       ├── FilteredListViewModel.cs # 列表页基类：搜索/排序/差量同步/选中按业务键保持
│       ├── ImagesViewModel.cs      # 镜像列表 + pull/delete/login/logout/tag/push
│       ├── ContainerCreateViewModel.cs # 创建窗口表单/校验/预览/提交/取消/定位
│       ├── NetworksViewModel.cs    # 网络列表 + 创建/删除
│       ├── VolumesViewModel.cs     # 卷列表 + 反向挂载映射
│       ├── StatsViewModel.cs       # 统计快照表格
│       ├── StatsSamplingViewModel.cs # 实时采样定时器 + 曲线历史
│       ├── MaintenanceViewModel.cs # 占用汇总 + 五条 prune
│       ├── EndpointsViewModel.cs   # 端点聚合 + 复制/打开
│       ├── BuildViewModel.cs       # 构建（目录选择 + 输出流）
│       ├── ActivityViewModel.cs    # events 实时流
│       ├── LogsViewModel.cs        # v1.8.0 日志状态机/身份复验/搜索/暂停滚动/容量/取消回收
│       ├── ContainerDiagnosticsViewModel.cs # v1.9.0 诊断状态机/刷新与过期/身份复验/安全展示文本
│       └── VolumeReverseMapping.cs # 卷 → 容器反转映射（纯函数，可单测）
├── tests/wslcUI.Tests/           # xUnit 单测；TestData/*.vt 为真实 VT 流夹具
└── tools/
    ├── wslcUI.Verify/            # 真机验证程序 + VT 夹具采集/清洗脚本
    ├── ConPtyProbe/              # ConPTY 诊断探针
    └── XTermNetSpike/            # P4-R2 选型 spike（已完成，未纳入 sln）
```

> `bin/`、`obj/`、`.vs/`、`.workbuddy/`（本地 AI 状态）与构建产物均已在 `.gitignore` 中排除。

## 开源协议

[MIT](LICENSE) © 2026 lengyuqu

可自由使用、修改、商用、再分发，只需保留版权声明与本许可声明；软件按「现状」提供，不含任何担保。

第三方依赖各自遵循其原有许可：Windows App SDK / CommunityToolkit.Mvvm / Microsoft.WSL.Containers（MIT）、
XTerm.NET（MIT）、Wcwidth（MIT）。
