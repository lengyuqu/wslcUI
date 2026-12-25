# wslcUI v2.0.0 发布准备报告

> 本文记录发布准备阶段的检查结果，实际发行文件与校验值见 [GitHub v2.0.0](https://github.com/lengyuqu/wslcUI/releases/tag/v2.0.0)。
> 日期：2026-12-23（Asia/Shanghai）  
> 分支：`codex/v2.0.0-release-readiness`（从 `origin/main` `dbd4dc8` 创建）  
> 状态：**发布准备完成一部分；真实后端验收与安装/升级/卸载验收未执行，v2.0.0 尚未正式发布，也未打 tag / 建 PR / 建 release。** 后续：功能分支 `c8cd914` 已推送 origin，已合入 `main` `bcb9f9c` 并推送 `origin/main`。  
> 版本号 `src/wslcUI/wslcUI.csproj` 已设为 `2.0.0`，仅代表开发分支版本。

## 1. 基线、分支与工作区

### 1.1 起始核对（`git fetch origin --tags` 后）

| 项目 | 实际值 |
|---|---|
| `origin` | git233 `workbuddy/wslcUI`（`https://git233.phynews.com:18443/workbuddy/wslcUI.git`） |
| `origin/main` | `dbd4dc8`（`docs: 更新 v1.9.0 合并状态`） |
| 已知功能提交 | `944a09a`（v1.9.0）为 `origin/main` 祖先；v1.8.0 日志、v1.7.0 模板均已包含在 main 历史中 |
| 远程标签 | 仅 `v1.2.0`–`v1.5.0`；最高 `v1.5.0`（未补建/修改任何标签） |
| 新建分支 | `codex/v2.0.0-release-readiness`（指向 `dbd4dc8`，本轮本地提交见 `git log`） |

### 1.2 相关 worktree / 分支状态（开始与结束时核对）

| worktree | 分支 / 提交 | 工作区状态 |
|---|---|---|
| `D:\vibercodeing\wslcUI` | `feature/v1.6.0-container-run` / `fa01b5b` | 干净，未改动 |
| `...\.agents\worktrees\dsh-6f1231e9-073e` | `codex/v1.8.0-container-logs` / `b169a4e` | 干净，未改动 |
| `...\.agents\worktrees\dsh-8042d25a-1aba` | `codex/v1.9.0-container-diagnostics` / `944a09a` | 干净，未改动 |
| `...\.agents\worktrees\dsh-ee961bf6-ce7a` | `main` / `dbd4dc8` | 干净，未改动 |
| `...\.agents\worktrees\dsh-f9c34978-ec7e`（本轮） | `codex/v2.0.0-release-readiness`（基于 `dbd4dc8`） | 本轮修改与新增文件见第 8 节 |

未覆盖、切换或清理其他 agent 的 worktree / 未提交改动；其他 worktree 起始即无未提交改动。

## 2. 验收环境与授权范围

### 2.1 实际环境（只读核实）

| 项目 | 实际值 |
|---|---|
| 设备 / 用户 | `machenikeR9` / `Administrator`（WinR9） |
| 操作系统 | Windows `10.0.26300.10253`（Verify V12b 输出） |
| WSL | `3.1.0.0`，内核 `6.18.64.2-1`，会话 1 个 |
| `wslc` | `3.1.0.0`（`C:\Program Files\WSL\wslc.exe`） |
| .NET SDK | 系统 `dotnet` 命令在本会话不可用（缺少系统变量导致）；使用 `~/.dotnet10/dotnet.exe` = **10.0.405**，未修改 `global.json` 或项目配置 |
| Inno Setup | `iscc` 可用（Scoop shim），成功产出安装包 |
| 本机安装现状 | `%LOCALAPPDATA%\Programs\wslcUI` 不存在；无运行中 `wslcUI.exe`；`%LOCALAPPDATA%\wslcUI` 存在既有 `settings.json` / `session` / `logs`（未改动） |
| CLI 默认会话镜像（只读） | 5 个：`lscr.io/linuxserver/openssh-server:latest`、`nginx:latest`、`postgres:16`、`alpine:latest`、`busybox:latest`；每行有完整 ID 与摘要；当前环境未观察到同 ID 多标签行 |
| CLI 容器（只读） | **0 个**（`list -a --no-trunc` 仅表头） |
| CLI 卷（只读） | **0 个**（`volume ls` 仅表头） |
| CLI 网络（只读） | 3 个默认网络：`bridge`、`host`、`none` |
| 环境变量 / 凭据 | 未读取、未写入任何环境变量值或凭据到报告 |

### 2.2 授权范围与结论

本轮用户请求中**没有给出明确授权的隔离环境范围、指定可丢弃测试镜像/卷/网络/宿主目录/端口，也没有安装/升级/卸载授权**。因此按任务第三节边界：

- **已执行**：源码审查、隔离验收工具强化与 Fake 测试、单元测试、Debug/Release 构建、只读 `Verify --read-only`、Fake GUI 回归、数据隔离的自包含发布/安装包构建与文件/版本检查、只读 `wslc` 列表检查。
- **未执行**：任何真实 `wslc` 写操作（create/run/start/stop/restart/rm/exec/cp/logs/inspect 容器/镜像/卷/网络写操作）、默认破坏性 Verify、prune、真实 GUI 端到端、安装/升级/卸载。
- **结论**：`scripts/verify-container-isolation.ps1` 的 Fake 测试通过不等于真实后端验收通过；本报告中的真实后端/安装项均为 `NOT RUN`，是正式发布阻塞项。

## 3. 版本与发布产物核对

| 项目 | 结果 |
|---|---|
| `src/wslcUI/wslcUI.csproj` `<Version>` | `2.0.0` |
| 自包含发布目录 | `bin/publish/inno`（由 `bash scripts/build-installer.sh` 生成） |
| 发布 exe | `bin/publish/inno/wslcUI.exe`，323,584 bytes，FileVersion `2.0.0.0`，ProductVersion `2.0.0+dbd4dc80f03d4b2213eeef96c5f771fe35438be2` |
| 安装包 | `bin/installer/wslcUI-2.0.0-setup.exe`，64,628,844 bytes，FileVersion `2.0.0.0`，ProductVersion `2.0.0` |
| 安装包 SHA-256 | `ace406d539ddd9074a5915d06e6f03a303f2ef585f0c4e510a54531daecd1096` |
| 发布 exe SHA-256 | `6338eba82ddad066896013dafa5f96f6bbcf42d484fceee4aaa59f6705abd16b` |
| 发布 PRI | `bin/publish/inno/wslcUI.pri`，**2,272,408 bytes**（合并 PRI），SHA-256 `bddb3d32da70e698e92f77965dd11b8ecf53bc0d0232ef6969bc6e51319ba24e` |
| XBF 数量 | **17 个**，含 `App.xbf`、`MainWindow.xbf`、`ContainerCreateWindow.xbf`、`ContainerFilesWindow.xbf`、`TerminalWindow.xbf`、`Views/DetailPaneView.xbf`、`Views/LogDrawerView.xbf` 等全部视图 |
| 代码签名 | 发布 exe 与安装包均为 **NotSigned**（v2.0.0 不解决代码签名；SmartScreen 未知发布者提示属预期） |
| 绿色 zip | 本轮未生成（任务只要求自包含发布目录与 Inno 安装包；未上传任何产物） |

说明：安装包在本地提交之前从工作树构建，因此发布 exe 的 `SourceRevisionId` 仍是基线 `dbd4dc8`；正式发布流程应在最终提交/tag 后重新构建并核对校验值。产物校验值仅对应上述本地生成文件，未上传/发布。

## 4. 测试与验证证据

### 4.1 自动化质量门（本轮实际执行）

| 检查 | 实际结果 |
|---|---|
| `dotnet build wslcUI.sln -c Debug` | **0 错误 0 警告**（最终工作树） |
| `dotnet build src/wslcUI/wslcUI.csproj -p:Platform=x64 -c Release` | **0 错误 0 警告** |
| `dotnet test tests/wslcUI.Tests/wslcUI.Tests.csproj -p:Platform=x64 -c Debug` | **1150 通过 / 0 失败 / 0 跳过**（基线 1148 + 新增 2 个诊断解析回退测试；未引用历史 1148 数字作为本轮结果） |
| `dotnet run --project tools/wslcUI.Verify -p:Platform=x64 -c Debug -- --read-only` | **11 PASS / 0 FAIL / 7 NA**；V3/V4/V13 只读跳过；V5/V5b/V6/V7 ConPTY 记 NA |
| 隔离验收工具 Fake 测试 | `python -m unittest discover -s scripts/tests -p "test_*.py" -v` → **17 项全部通过**（约 74 秒；仅临时目录 + Fake wslc.exe，不接触真实资源） |
| Fake GUI v1.9.0（发布 exe） | `gui_acceptance_v190.py --scenario all` → **12/12 场景通过**（main/loading/unhealthy/abnormal/nohealth/partial/missing/error/target/unsupported/light/compact；合成数据，输出到 `bin/gui-out/v190`） |
| Fake GUI v1.8.0（发布 exe） | **5/5 场景通过**（main/light/compact/error/empty；输出到 `bin/gui-out/v180`） |
| Fake GUI v1.7.0（发布 exe） | **3/3 场景通过**（main/light/compact；输出到 `bin/gui-out/v170`） |
| Fake GUI v1.6.0（发布 exe） | failure/cancel/empty/light/compact **5 场景通过**；`main` 场景在旧脚本断言“滚动后健康检查字段不足”处失败（当前创建窗口字段更多/更高，旧 UIA 滚动假设已过期；v170 模板/创建主流程通过，非产品回归）。已还原对 v160 脚本的实验性修改，未把该脚本失败写成通过。 |

### 4.2 ConPTY 状态

- 只读 Verify 的 ConPTY 预检仍返回 **`0xC0000142`**；V5/V5b/V6/V7 记 **NA**，未标记通过。
- 交互式 `exec -it` / `attach` 真实后端与视觉验收均未执行；验收脚本把 `lifecycle.attach` 固定记 `SKIP`，不得与 `logs -f` 混为一谈。

### 4.3 真实后端 CLI/GUI 验收逐项状态

| 验收项 | 状态 | 实际执行范围 / 说明 |
|---|---|---|
| CLI 默认会话镜像列表（完整 ID/摘要/标签/同 ID 多标签） | **只读已核实（非写入验收）** | 5 个镜像，完整 ID 与摘要可读；当前无同 ID 多标签样本；未拉取/删除镜像 |
| `create --cidfile` / `run -d --cidfile`、list 核对、持久化状态 | **NOT RUN** | 未获隔离授权；仅 Fake 验收工具测试覆盖 |
| GUI 从镜像入口创建 / 模板加载后创建 | **NOT RUN** | 仅 Fake GUI v170/v190 通过，不等于真实后端 |
| 镜像来源分离 / 创建前身份复验 / 引用变动行为 | **NOT RUN（真实）**；单测/Fake 覆盖 | 真实镜像表只读解析通过；真实创建未执行 |
| 至少一个端口映射与一种卷或 bind 挂载 | **NOT RUN** | 端口/卷/网络/宿主目录均需显式开关且未授权；Fake 工具测试通过 |
| 取消、CLI 失败、创建后刷新失败分类 | **NOT RUN（真实）**；单测/Fake 覆盖 | 真实 `wslc` 失败路径未触发 |
| 完整 ID `start`/`stop`/`restart`/`logs`/`inspect`/`rm` | **NOT RUN** | 无真实容器；仅帮助文本与只读 Verify 解析通过；脚本已准备写前/写后复验 |
| 命令帮助、完整 ID、短 ID、名称分别记录 | **帮助文本已核实；真实结果 NOT RUN** | `inspect`/`create` 等帮助只读核对；短 ID/名称真实兼容性未执行 |
| 同名重建、目标删除、列表查询失败时旧操作不落到新容器 | **NOT RUN（真实）**；VM/Fake 单测覆盖 | 未真实构造场景 |
| `exec` / `attach` / `cp` | **NOT RUN** | ConPTY `0xC0000142`；脚本默认 SKIP（exec/cp 需显式开关，attach 固定 SKIP） |
| 日志：运行中/已退出/空日志历史、`-n`、`--since`/`--until` | **NOT RUN（真实）**；Fake/单测覆盖 | 无真实容器；脚本已含对应探针（未运行） |
| 日志 `-f`：新增输出、主动停止、容器退出/删除、关界面后进程回收 | **NOT RUN（真实）** | Fake 工具测试覆盖 stop 后跟踪退出；真实 `wslc logs -f` 未执行 |
| 日志 UTF-8 跨块/长行/高速/无末尾换行 | **NOT RUN（真实）**；解码器单测/Fake 覆盖 | 未保存任何真实业务日志 |
| 诊断：真实 `inspect` 身份/状态/退出码/时间/重启/健康/镜像/端口/网络/挂载/资源限制 | **NOT RUN（真实）**；历史仅 `Name`/`Mounts[]`（2.9.9 夹具） | 本机 0 容器，未执行真实容器 inspect；其余字段仍是合成兼容夹具，新增回退仅基于二进制静态字段名线索 |
| 诊断隐私白名单 / 不自动重启修复 | **代码审查 + 单测通过；真实输出 NOT RUN** | 未保存原始 inspect；`Env`/`Cmd`/`Args`/`Labels`/`Path`/`State.Error`/`Health.Log.Output` 不进模型/报告 |
| 真实 GUI 端到端链路（选镜像→模板→创建→诊断→日志→停止→删除） | **NOT RUN** | 无真实后端授权；不得用 Fake 结果拼成真实通过链 |
| 安装 / 升级 / 卸载 / 用户数据保留 | **NOT RUN** | 无安装授权；仅完成数据隔离构建与文件/版本检查（见第 3 节） |
| 代码签名 | **未签名（已知限制）** | 本版本不解决；安装包与 exe 均 NotSigned |

### 4.4 诊断解析补充与静态证据边界

- 审查 `wslc.exe 3.1.0.0` 二进制中的 inspect 字段名时发现：容器 inspect 结构可能出现顶层 `Ports`，`HostConfig` 可能包含 `Healthcheck`；同时二进制中未出现 `ShmSize`/`PidsLimit`/`CpusetCpus`/`CpuQuota` 字段名（可能由其他结构承载或后端不支持）。
- 已在 `ContainerInspectParser` 增加低风险兼容回退：`NetworkSettings.Ports` / `HostConfig.PortBindings` 都不可用时读取顶层 `Ports`；`Config.Healthcheck` 缺失时读取 `HostConfig.Healthcheck`。新增 2 个合成夹具测试（1150 项）。
- **这属于静态线索与合成测试，不是真实容器 inspect 证据**；真实字段是否存在、类型与取值仍须在授权隔离环境逐项验证。

## 5. 发现并修复的问题

1. **隔离验收脚本安全边界不足（重写）**：旧 `scripts/verify-container-isolation.ps1` 仅有确认开关和固定资源清理，缺少名称冲突预检、完整 ID 严格校验、写前/写后身份复验、超时/失败清理分类、临时路径边界、可选资源显式授权、机器可读报告、`SKIP`/`NOT RUN` 区分与手动恢复信息，也没有工具测试。本轮重写为：
   - 参数/隔离确认校验，默认拒绝且不调用 `wslc`；
   - 唯一 `runId`、资源名与标签；列表/按名 inspect 名称冲突检查；
   - `cidfile` 64 位完整 ID + list/inspect 身份复核；每次写操作前后复验；无可信 ID 不按名称删除；
   - 失败/超时/取消清理与 `PASS`/`FAIL`/`SKIP`/`NOT RUN` 分类、非零退出码；
   - 可选卷/网络/宿主目录/端口/exec/cp 仅在显式开关下使用；
   - 临时目录严格路径边界（只删本轮系统临时目录子目录），`ReportDir` 只写不删；
   - 白名单报告，不写环境变量值、凭据、完整 inspect 原文、stderr/stdout 原文或日志内容；
   - 手动恢复信息与 `docs/ACCEPTANCE-v2.0.0.md` 运行手册。
2. **诊断解析器缺少静态线索对应的回退**：补充顶层 `Ports` 与 `HostConfig.Healthcheck` 回退，新增 2 个合成测试；标注仍待真机验证（见 4.4）。
3. **测试资产问题（已处理）**：新增隔离工具 Fake 测试（17 项）并在测试 teardown 清理脚本按设计保留在系统临时目录中的本轮目录；清理了本轮测试产生的 `%TEMP%\wslcui-iso-*` 残留（清理前按系统临时目录 + `wslcui-iso-(tmp|host)-v200-<8hex>` 边界校验）。
4. **未修复但记录**：`scripts/gui_acceptance_v160.py` 的 `main` 场景仍使用旧版 UIA 滚动/健康字段数量断言，在当前创建窗口布局下失败；`failure`/`cancel`/`empty`/`light`/`compact` 通过，v1.7/v1.8/v1.9 主流程均通过。实验性修改已还原，未把该失败写成通过。

## 6. 资源清理结果

| 资源类型 | 本轮真实后端创建/清理 | 说明 |
|---|---|---|
| 容器 | 无 | 未调用真实 `wslc create/run/rm`；只读列表仍为 0 容器 |
| 卷 / 网络 | 无 | 未调用真实 `wslc volume/network create/remove`；只读列表与起始一致（0 卷、3 个默认网络） |
| 镜像 | 无 | 未 pull/push/tag/rm；只读列表仍为 5 个镜像 |
| 宿主目录 / 端口 | 无真实资源 | 隔离工具测试仅在系统临时目录创建 Fake 状态/临时目录并已清理；未分配真实测试端口 |
| 安装 / 用户数据 | 无改动 | 未运行安装/升级/卸载；未修改 `%LOCALAPPDATA%\wslcUI` 现有设置/日志/会话；Fake GUI 使用独立临时设置/日志/模板目录 |
| 报告/截图产物 | 仓库 `bin/` 下 | 自包含发布、安装包、Fake GUI 临时截图位于被 `.gitignore` 忽略的 `bin/`；不提交到 git |

> 隔离验收工具自身在真实授权运行时若清理失败，会保留资源并输出 `manualRecovery`；手动恢复步骤见 `docs/ACCEPTANCE-v2.0.0.md` 第 5 节。

## 7. 正式发布阻塞项与已知限制

**正式发布前必须完成（阻塞）：**

1. **真实后端验收授权与环境**：明确授权的隔离环境/设备、预先准备的测试镜像、可丢弃的容器/卷/网络/宿主目录/端口与清理授权；运行 `scripts/verify-container-isolation.ps1`（按需加可选开关）并逐项记录真实结果。
2. **真实核心路径**：`create` / `run -d` / 完整 ID `list` / `inspect` / 生命周期 / `logs`（含 `-f`）/ 失败与取消分类；真实 GUI 端到端（选镜像→模板→创建→诊断→日志→停止→仅删本轮容器）。
3. **诊断字段一致性**：在真实隔离容器上核对 `wslc inspect` 实际结构与白名单解析/UI；若与合成 Docker 风格夹具不符，补最小严格脱敏真实结构夹具并修复解析/UI；不得提交原始 inspect。
4. **安装/升级/卸载**：在隔离用户配置下验证全新安装、从可信旧版安装包升级（无旧包则保持 NOT RUN 并按官方历史资产补齐）、设置/模板保留、正常关闭后卸载与卸载后用户数据保留。
5. **代码签名**：当前未签名；如正式分发需要消除 SmartScreen 未知发布者提示，需另行解决（本版本明确不处理）。
6. **正式发布流程**：最终提交后重新构建发布产物与校验值、按 `csproj` 版本打 `v2.0.0` tag（本轮不执行）、推送/PR/Release 均由后续明确任务处理。

**已知限制：**

- ConPTY 本机 `0xC0000142` 未修复，交互式终端/attach 无法在本机验收。
- `scripts/gui_acceptance_v160.py` main 场景脚本过旧（见第 5 节）；v1.7/v1.8/v1.9 主流程已通过。
- 真实短 ID/名称兼容性、Windows bind 路径语法、健康检查/重启策略等高级参数取值、随机端口语法仍未真机验证（见 `docs/CLI-COMPATIBILITY.md`）。
- 发布 exe `ProductVersion` 的 SourceRevisionId 仍为基线 `dbd4dc8`（在最终提交前构建）。

## 8. 主要修改文件

- `scripts/verify-container-isolation.ps1`：重写隔离验收工具（安全边界、身份复核、可选资源、清理与报告）。
- `scripts/tests/fake_wslc/FakeWslc.cs`、`scripts/tests/test_verify_container_isolation.py`：Fake wslc 与 17 项工具测试。
- `src/wslcUI/Services/ContainerInspectParser.cs`：顶层 `Ports` / `HostConfig.Healthcheck` 兼容回退。
- `tests/wslcUI.Tests/Services/ContainerInspectDiagnosticsTests.cs`：新增 2 个合成回退测试。
- `src/wslcUI/wslcUI.csproj`：`<Version>` 更新为 `2.0.0`。
- `docs/ACCEPTANCE-v2.0.0.md`：v2.0.0 隔离验收/安装验收说明与手动恢复步骤。
- `docs/RELEASE-READINESS-v2.0.0.md`：本报告。
- `docs/CLI-COMPATIBILITY.md`、`docs/ARCHITECTURE.md`、`README.md`、`AGENTS.md`：版本/验收状态、兼容性矩阵与质量门说明更新。
- mybook：`D:\WPSCloud\mybook\Projects\wslcUI\wslcUI.md`（见交付报告中的 wikilink）。
