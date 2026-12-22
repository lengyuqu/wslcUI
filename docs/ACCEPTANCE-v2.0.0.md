# wslcUI v2.0.0 隔离环境真实验收说明

> 状态：**开发分支工具与流程说明；本轮未获真实后端写入/安装授权，真实验收项均未执行。**
> 本文说明如何安全地执行真实 `wslc` 后端验收，以及工具的默认拒绝边界、报告格式和手动恢复步骤。

## 1. 授权前置条件（缺一不可）

开始任何真实写入、安装/升级/卸载或清理前，必须先确认并记录：

| 项目 | 必须明确的内容 |
|---|---|
| 隔离环境范围与设备 | 哪台机器/哪个 Windows 用户或 WSL 会话；不会影响承载真实业务容器的会话 |
| 测试镜像 | 预先存在于 **CLI 默认会话**、允许丢弃的镜像引用（如 `alpine:latest`）；脚本绝不自动 `pull` |
| 可丢弃资源 | 本轮允许创建/删除的容器、卷、网络、宿主目录与测试端口 |
| 安装/升级/卸载 | 是否允许在隔离用户配置下测试安装包、从哪个可信旧版升级、是否允许卸载 |
| 清理授权 | 授权清理**本轮创建且身份复核一致**的资源；不授权 prune、不授权删除用户已有镜像/容器/卷/网络 |

**未获明确授权或无法确认隔离环境时：**

- 只做源码审查、验收工具改进、Fake/单元测试、构建、发布文件检查与只读验证（如 `Verify --read-only`、`wslc images`/`list` 只读）。
- **不得**创建、停止、修改、删除真实容器/镜像/卷/网络；**不得**运行默认破坏性 Verify；**不得**运行 prune。
- **不得**执行可能覆盖用户现有安装或设置的安装/升级/卸载测试。
- 报告必须明确写“未完成真实后端/安装验收”及阻塞条件，不得把 2.0 描述为已通过正式发布验收。

## 2. 隔离后端验收脚本

脚本：`scripts/verify-container-isolation.ps1`（PowerShell 5.1+，兼容 PowerShell 7）。

### 2.1 最小用法（仅在获得授权后）

```powershell
powershell -ExecutionPolicy Bypass -File scripts\verify-container-isolation.ps1 `
  -TestImage "alpine:latest" `
  -IsolationScope "isolated-wsl-session-2026-12-23" `
  -ConfirmIsolatedEnvironment `
  -ReportDir "bin\acceptance"
```

- 缺少 `-ConfirmIsolatedEnvironment`、`-IsolationScope` 或合法 `-TestImage` 时直接以退出码 `2` 拒绝，不调用 `wslc`、不写任何资源。
- 脚本只使用传入的测试镜像引用（必须已在 CLI 默认会话的镜像表中找到完整 ID/摘要），绝不 `pull`/`push`/`image rm`，绝不调用 `prune`。
- 默认只创建两个本轮唯一命名的容器（A：`create`；B：`run -d`），结束时只清理本轮创建且身份复核一致的资源。

### 2.2 可选能力（每一项必须显式传入开关）

| 开关 | 行为 | 未传入时 |
|---|---|---|
| `-UseTemporaryVolume` | 创建 `wslcui-iso-<runId>-vol` 临时卷并挂载到容器 B | 记 `SKIP` |
| `-UseTemporaryNetwork` | 创建 `wslcui-iso-<runId>-net` 临时网络并连接容器 B | 记 `SKIP` |
| `-UseTemporaryHostDir` | 在系统临时目录创建 `wslcui-iso-host-<runId>` 并只读 bind 到容器 B | 记 `SKIP` |
| `-UsePortMapping` | 分配 `127.0.0.1` 临时端口并映射到容器 B 的 `80/tcp` | 记 `SKIP` |
| `-UseExec` | 在运行中的容器 A 上执行非交互 `exec <完整ID> /bin/echo wslcui-probe-exec` | 记 `SKIP` |
| `-UseCp` | 在容器 A 与临时目录之间做 `container cp` 往返探针 | 记 `SKIP` |
| `-SkipLogsFollow` | 显式跳过 `logs -f` 探针 | 默认执行 |
| `-KeepResources` | 不删除本轮资源，保留供人工检查并输出人工处理命令 | 默认清理 |
| `-TimeoutSeconds <N>` | 整体验收超时（默认 180 秒，范围 10–3600） | 超时后剩余项记 `NOT RUN` 并清理 |
| `-ReportDir <dir>` | 报告根目录；脚本只在其中创建 `<runId>` 子目录 | 默认 `bin\acceptance` |
| `-WslcExe <path>` | 覆盖 `wslc.exe` 路径（测试用；默认 `WSLCUI_WSLC_EXE` → 安装路径 → PATH） | — |

`attach` 是交互式 ConPTY 功能，脚本固定记 `SKIP`，需在授权环境单独验证；本机 ConPTY 预检仍为 `0xC0000142` 时必须单独记为未通过/跳过，不能与 `logs -f` 混为一谈。

### 2.3 验收项与结果分类

脚本按顺序执行并在 `summary.json` / `summary.txt` 中逐项输出：

- **PASS**：实际执行且断言通过（含退出码、状态/身份复核）。
- **FAIL**：实际执行且断言失败、清理失败或结果不确定。
- **SKIP**：未授权/未启用的可选能力（如未传 `-UseTemporaryVolume`），或诊断可选字段后端未返回；交互式 attach 固定 SKIP。
- **NOT RUN**：因前置失败、身份不确定或整体超时未执行的计划项；不会被当作通过。

覆盖的 CLI 级验收项：`env.version`、`image.preflight`、`preflight.names`、`resources.*`、`create.cidfile`、`create.list`、`create.identity`、`lifecycle.start`、`logs.history`、`logs.tail`、`logs.range`、`logs.follow-active`、`logs.follow-stop`、`lifecycle.stop`、`lifecycle.start-again`、`lifecycle.restart`、`lifecycle.exec`、`lifecycle.cp`、`lifecycle.attach`、`lifecycle.stop-final`、`lifecycle.remove`、`run.cidfile`、`run.identity`、`run.running`、`run.logs-history`、`run.resources`、`diagnostics.inspect`、`diagnostics.fields`、`logs.exited-history`、`run.remove`、`cleanup.containers`、`cleanup.volume`、`cleanup.network`、`cleanup.hostdir`、`cleanup.tempfiles`。

**退出码**：

| 退出码 | 含义 |
|---|---|
| `0` | 所有已声明项为 `PASS` 或显式 `SKIP`，无 `FAIL`/`NOT RUN`/清理失败 |
| `1` | 存在 `FAIL`、`NOT RUN`、超时或清理失败（不能因部分失败返回成功） |
| `2` | 参数校验失败或未确认隔离环境（未执行任何 `wslc` 写操作） |

### 2.4 安全边界实现要点

- **唯一身份**：每次运行生成 `runId = v200-<8位十六进制>`；资源名 `wslcui-iso-<runId>-a` / `-b` / `-vol` / `-net`，标签 `wslcui.isolation.run=<runId>`。
- **写前名称冲突检查**：`list -a --no-trunc` 与按名 `inspect` 检查计划容器名；启用可选资源时同时检查 `volume ls` / `network ls` 与宿主目录是否已存在。查询失败直接中止，不假定不存在。
- **完整 ID**：`create` / `run -d` 使用唯一临时 `--cidfile`，要求 cidfile 内容为 64 位十六进制完整 ID；随后用 `list -a --no-trunc` 精确匹配 ID+名称，再用 `inspect <完整ID> --format json` 复核 `Id`/`Name`（至少一项存在且全部一致）。不满足时停止后续写操作。
- **每次写操作前后复验**：`start` / `stop` / `restart` / `rm` 等写操作前用 `list + inspect` 复验；写后复验状态与身份。`rm` 前若在运行先 `stop -t 5`，并在 stop 后再次复验身份再 `rm`；`rm` 后列表复核已不可见。
- **不按名称盲删**：没有可信完整 ID（如 create 退出 0 但未写 cidfile）时只查询，不删除；在清理报告中标记 `IdentityUncertain` 并给出人工处理信息。
- **不自动重试副作用**：`create` / `run -d` 失败、超时、取消均不重试、不自动删除；超时/异常后进入清理并输出资源状态。
- **不 prune / 不动镜像**：脚本没有 `prune`、`pull`、`push`、`image rm` 代码路径；镜像仅只读列举。
- **临时路径边界**：脚本只创建 `系统临时目录\wslcui-iso-tmp-<runId>` 与 `系统临时目录\wslcui-iso-host-<runId>`；删除前校验完整路径位于系统临时目录下、叶子目录名与本轮 runId 完全匹配，且只删除本轮创建的目录。`-ReportDir` 只写不删，绝不递归清理用户指定目录。
- **隐私**：报告只写白名单信息（版本、镜像引用/完整 ID/摘要、资源名/ID、退出码、行数/计数、诊断白名单字段可用性与安全枚举值）；不写环境变量值、凭据、完整 inspect 原文、stderr/stdout 原文或日志内容；`logs` 只统计合成探针标记与行数。
- **清理失败保留资源**：任何清理失败或身份不确定都会保留资源、在 `cleanup.items` 标记 `CleanupFailed` / `IdentityUncertain` 并输出 `manualRecovery`；整体结果记 `FAIL`，退出码非 0。

### 2.5 报告

每次运行写入：

- `<ReportDir>\<runId>\summary.txt`：人可读逐项摘要、清理结果、人工处理信息。
- `<ReportDir>\<runId>\summary.json`：机器可读（`schemaVersion`、`runId`、`isolationScope`、`environment`、`testImage`、`options`、`summary`、`results[]`、`diagnostics`、`cleanup`）。

## 3. 工具自测（Fake wslc，不接触真实资源）

```bash
python -m unittest discover -s scripts/tests -p "test_*.py" -v
```

- `scripts/tests/fake_wslc/FakeWslc.cs` 在测试临时目录用系统 `csc.exe` 编译为 Fake `wslc.exe`，状态保存在 `FAKE_WSLC_STATE` 指定的隔离临时目录。
- 17 项测试覆盖：参数校验/默认拒绝（不调用 wslc）、正常核心流程与清理、可选卷/网络/宿主目录/端口/exec/cp、名称冲突中止、列表失败中止、未知镜像拒绝、create 失败不重试不删除、整体超时（10 秒场景）记 `NOT RUN` 并清理、缺 cidfile 保留资源与人工恢复、inspect 身份不一致阻断写操作、无身份字段拒绝、仅 Name 的最小 inspect 可接受但诊断核心字段 FAIL、日志失败分类、诊断可选字段缺失记 SKIP、rm 失败报告清理失败与人工恢复、`-KeepResources` 跳过清理、报告目录与无关临时目录不被删除。
- 该测试只证明验收工具自身的安全边界/分类逻辑，不证明真实 wslc 后端行为。

## 4. 真实后端验收运行手册（本轮均未执行）

### 4.1 环境记录

运行前记录：`wslc --version`、`wslc images --no-trunc --digests`（完整 ID/摘要/标签/同 ID 多标签）、`wslc list -a --no-trunc`、卷/网络列表、操作系统与用户；只记录必要信息，不写入环境变量值或凭据。

### 4.2 CLI 核心（脚本自动）

在获得授权后运行第 2.1 节命令，并逐项复核报告：

1. 镜像列表与测试镜像身份；不自动 pull。
2. `create --cidfile`、`run -d --cidfile`、`list -a --no-trunc`、`inspect` 身份一致；同名重建/目标删除/列表失败场景不得落到新容器（GUI 与 VM 单测/Fake 另验，真实环境需额外人工构造场景）。
3. 完整 ID 的 `start`/`stop`/`restart`/`logs`/`inspect`/`rm`；短 ID 与名称兼容性需单独记录（脚本不把名称当回退）。
4. 日志：运行中/已停止历史、`-n`、`--since`/`--until`、`-f` 新增输出、主动停止、容器停止后跟踪退出；容器删除后跟踪退出、中文 UTF-8 跨块、长行、高速输出、无末尾换行需补充专项探针/人工验证。
5. 诊断：脚本输出白名单字段可用性与安全值；逐字段与 `ContainerInspectParser`/UI 对照。**不得**把原始 inspect JSON（含 Env/Cmd/Args/Labels/健康输出/宿主路径）提交到仓库或报告；如需夹具必须严格脱敏最小化。
6. 可选端口/卷/网络/宿主目录/exec/cp 需逐项显式开关；未授权的类型保持 `SKIP`，不得写成通过。

### 4.3 真实 GUI 端到端（本轮未执行）

在授权隔离环境中使用发布目录的 `wslcUI.exe`（不设置 `WSLCUI_BACKEND=fake`），并用独立临时目录隔离设置/日志/模板：

```powershell
$env:WSLCUI_SETTINGS_PATH = "<隔离临时目录>\settings.json"
$env:WSLCUI_LOG_DIR      = "<隔离临时目录>\logs"
$env:WSLCUI_TEMPLATES_DIR= "<隔离临时目录>\templates"
# 不要设置 WSLCUI_BACKEND
bin\publish\inno\wslcUI.exe
```

按以下链路逐步记录实际结果（某步不可用则标未执行并说明原因，不得用 Fake 结果拼接真实通过链）：

1. 选择已准备的 CLI 镜像（来源列显示 CLI）。
2. 创建配置（端口/网络/卷或 bind，按授权范围）→ 保存模板 → 重新加载模板 → 确认镜像复验 → 创建容器。
3. 在列表按完整 ID 定位新容器；查看详情与「诊断」分区，核对字段与真实 inspect 白名单输出一致。
4. 打开日志抽屉，读取历史并开始 `-f` 跟踪（仅用合成探针输出）；停止跟踪、关闭抽屉/界面后检查 `wslc.exe` 日志进程退出。
5. 停止容器、仅删除本轮测试容器（禁止批量/按名误删）。
6. 记录真实 GUI 截图/结果时不得包含真实业务日志或敏感 inspect 字段；建议只用合成探针镜像/命令。

### 4.4 安装 / 升级 / 卸载（本轮未执行）

仅在明确授权且隔离用户配置（独立测试 Windows 账户/沙箱，避免覆盖真实 `%LOCALAPPDATA%\Programs\wslcUI` 与 `%LOCALAPPDATA%\wslcUI`）下执行：

1. 先检查现有安装位置、运行中进程、设置与模板目录；不覆盖真实用户安装/数据，不强杀仍持有资源的用户进程。
2. `bash scripts/build-installer.sh` 生成自包含发布目录与 `bin/installer/wslcUI-<版本>-setup.exe`。
3. 核对版本来源：`src/wslcUI/wslcUI.csproj` `<Version>` → 发布 exe `FileVersion/ProductVersion` → 安装包文件名与 VersionInfo 一致；检查全部必需 XBF 与合并 PRI；启动发布 exe 确认 UI 加载。
4. 隔离用户配置下测试：全新安装；从可信旧版安装包升级（若无法获得可信旧版安装包，标 `NOT RUN`，通过官方历史 Release 资产及其校验值补齐，不得模拟为通过）；设置与模板保留/兼容；正常关闭后卸载；卸载后按产品约定保留用户设置与模板。
5. 记录安装路径、版本信息、测试环境、退出方式、残留与签名状态（当前未签名，SmartScreen 未知发布者提示属预期；代码签名不在 v2.0.0 范围）。

## 5. 手动恢复步骤（清理失败/身份不确定时）

报告 `cleanup.items` 会列出保留资源的类型、名称、完整 ID（若已确认）与 `manualRecovery`。只在确认属于本轮（名称前缀 `wslcui-iso-v200-` 且标签 `wslcui.isolation.run=v200-xxxxxxxx`）后人工处理：

```powershell
# 1) 查看并确认身份（不要凭名称盲删；确认 Id/Name/Labels 属于本轮）
wslc inspect <完整ID> --format json
wslc list -a --no-trunc

# 2) 容器（仅完整 ID 复核一致后）
wslc stop -t 5 <完整ID>
wslc rm <完整ID>

# 3) 本轮临时卷 / 临时网络（确认标签后）
wslc volume inspect wslcui-iso-v200-xxxxxxxx-vol --format json
wslc volume remove wslcui-iso-v200-xxxxxxxx-vol
wslc network inspect wslcui-iso-v200-xxxxxxxx-net --format json
wslc network remove wslcui-iso-v200-xxxxxxxx-net

# 4) 临时宿主目录/临时文件目录：先确认路径为
#    %TEMP%\wslcui-iso-host-v200-xxxxxxxx 或 %TEMP%\wslcui-iso-tmp-v200-xxxxxxxx
#    且仅属于本轮后再手动删除；不要删除报告目录或其他目录。
```

- **绝不**用 `wslc prune`、`wslc system prune` 或按名称/前缀批量删除来“清理”。
- 若完整 ID 未能确认（例如 create 超时/缺 cidfile），报告只给名称与标签线索；先只读 `list -a --no-trunc` 与 `inspect <名称>` 确认标签属于本轮，再人工决定是否停止/删除；不确定则保留并上报。
- 若列表查询失败，不要假定资源不存在；待后端恢复后再按报告信息核对。
