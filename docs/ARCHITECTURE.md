# wslcUI 架构

## 1. 为什么 API 优先,而不是封装 CLI

`wslc` 同时提供了 **CLI (`wslc.exe`)** 与 **编程 SDK
(`Microsoft.WSL.Containers`)**。WSL Containers 已于 2026-09-29 **GA**，
本仓库 SDK 锁 **3.1.0**（对齐 `wslc 3.1.0.0`，见第 6 节）。选择 SDK 直接调用,可**省掉整层「进程封装 + stdout 解析 + 重试 + 流式读取」**,
且接口变更在编译期即可发现,而非运行时崩在字符串解析上。

> ⚠️ **例外（容器列举 / 按名启停 / 删除 / 日志 / inspect，网络 / 卷整套 CRUD，资源监控 stats，镜像构建，交互式终端）**：3.1.0 的 C# 投影**仍然没有**
> `Session.GetContainers()` 全量列举（见 [Known Gaps](https://wsl.dev/api-reference/csharp/known-gaps/)），
> 也没有 stats / logs / Dockerfile 构建投影。更关键的是 **SDK `Session` 与 `wslc` CLI 是两个互不可见的命名空间**
> （SDK 用 `%LOCALAPPDATA%\wslcUI\session`，UI 管理的是 CLI 的 WSL2 命名空间资源）——
> 3.1.0 新增的 `Session.OpenContainer` / `Container.Inspect` / `ConnectNetwork` / `GetNetworks` 等投影
> **只能看到 SDK 自己创建的容器与网络**，对本 UI 无用。因此"列出所有容器 / 按名取回引用 / 删除 / 取日志 / 读挂载"、
> 以及"网络/卷的创建、列举、删除"，还有"资源使用快照 / 镜像构建 / 交互式终端"在纯 SDK 下都做不到。这部分在 `WslcCli.cs` 里桥接
> `wslc list -a` / `wslc start` / `wslc stop` / `wslc rm` / `wslc image rm` / `wslc logs` / `wslc inspect <name> --format json`
> 以及 `wslc network create|ls|remove` / `wslc volume create|ls|remove` / `wslc stats`
> 以及 `wslc build -t <tag> <context>`（镜像构建）/ `wslc exec -it <name> /bin/sh` 与 `wslc attach <name>`（交互式终端，经 ConPTY 真 TTY）。
> 属于对"API 优先"的有据例外，不是退回到"用 CLI 封装一切"。

## 1.1 v1.6.0 架构决策：镜像来源与持久化容器创建

### 决策：方案 A（默认会话统一到 wslc CLI）

SDK `Session` 使用自己的 `storagePath`（`%LOCALAPPDATA%\wslcUI\session`），与 CLI 默认会话（WSL2 命名空间）**互不可见**。v1.5.1 的“SDK 镜像 + CLI 容器管理”组合导致普通用户拉取的镜像无法直接用于 GUI 创建容器。v1.6.0 明确采用 **方案 A**：

- **CLI 默认会话**：普通用户的默认镜像拉取（`wslc pull`，流式输出、不确定进度、取消时终止进程树）、已有 CLI 镜像 / 构建镜像的运行，以及**持久化容器创建与运行**（`wslc create` / `wslc run -d`）。创建的容器可被 `wslc list -a --no-trunc` 查看，关闭 wslcUI 后仍然存在（CLI 进程与容器归 WSL 引擎管理，不由应用 Dispose 停止）。
- **SDK 会话**：保留 `Session.GetImages()` 的镜像列举、`Session.DeleteImage` 的 SDK 命名空间删除，以及 `RunAndCaptureAsync` 的**一次性执行**能力（执行后自动删除，仅用于原语义，不复用来创建持久化容器）。不自动修改或迁移 SDK Session 已有镜像/存储。
- **不合并镜像命名空间**：`ImageInfo` 增加 `SourceKind`（`CliDefaultSession` / `SdkSession`）、`Session`、完整 `Id`、完整 `Digest`；`ImageIdentity` 以 `来源|会话|完整ID|摘要|Repository|Tag|Reference` 作为业务键。CLI 用 `wslc images --no-trunc --digests` 获取完整 ID/摘要，SDK 用 `Sha256` 获取完整摘要；同一 ID 的多标签完整保留，不再按短 ID 去重合并。
- **来源查询失败**：`WslcSdkClient.ListImagesDetailedAsync` 分别查询两个来源，单个来源失败时保留另一来源并返回 `ImageSourceWarning`，镜像页显示警告；两个来源都失败才抛错（不把失败当作资源不存在）。
- **SDK 独有镜像**：UI 标明 `SDK 会话` 及不可直接创建持久化容器的原因，禁用“运行/推送/打标签”；提供显式确认的“在默认会话重新拉取”（`PullToDefaultSessionCommand`），说明需要重新下载及额外磁盘占用，绝不自动重新下载，也不将同名镜像当作同一份内容。
- **来源感知操作**：真实镜像的删除/推送/打标签走 `ImageInfo` 重载；CLI 来源先严格查询 CLI 镜像表并复验完整身份；SDK 来源只在 SDK 会话按完整 ID/摘要/引用精确匹配后删除；不跨命名空间回退。v1.5.1 的严格路由静态方法与测试保留，`SourceKind=Unknown` 的旧测试对象保留兼容路径。

### 容器创建参数、校验与命令构建

- `Models/ContainerCreateOptions.cs` 及端口/卷/环境变量/重启策略模型保存结构化参数；未设置的可选项不传给 CLI（`--rm` 默认关闭，`--restart` 默认不传，`--pull missing` 默认不传，GPU 默认不使用）。
- `Services/ContainerCommandBuilder.cs` 是独立纯逻辑组件：输出 `ContainerCommandPlan.Arguments`（`IReadOnlyList<string>`）；执行层只用 `ProcessStartInfo.ArgumentList` 逐参数传递，禁止字符串拼接/`cmd.exe`/PowerShell 二次解析。每个参数独立传递，保留空格、中文、引号、盘符、反斜杠、`=` 和特殊字符；不会自动添加 `/bin/sh -c`。
- `Services/ContainerCommandPreview.cs` 只负责 PowerShell 风格展示/复制；敏感环境变量默认替换为 `KEY=••••••` 并附“不可直接执行”提示；实际执行不解析预览字符串。
- `Services/ContainerOptionsValidator.cs` 是独立纯逻辑校验器：区分 Error / Warning / Info 并定位字段；覆盖镜像来源、名称冲突、端口范围/重复/协议区分、网络、IPv4、卷/目录、容器 Linux 路径、环境变量/标签、CPU/内存/共享内存、重启与自动删除互斥、健康检查完整性等。错误阻断提交；警告/提示不阻断。
- **持久化 create/run**：`Services/WslcCli.ContainerRun.cs` 使用唯一临时 `--cidfile` 获取可信 ID（退出/取消后读文件并清理临时文件），并查询 `wslc list -a --no-trunc` 按可信 ID 精确核对（仅在用户显式填写名称且无 ID 时按精确名称核对；不猜最新/第一行）。区分：仅创建成功、创建并启动成功、已创建但启动失败、已启动但立即退出、失败、取消、结果待确认；`--rm` 不默认启用；取消时尽力终止进程树并**等待回收后重新查询**，已创建容器保留且不自动删除，不自动重试结果不确定的 create/run。CLI 成功但后续列表刷新失败时保持“创建成功”的结论并提示手动刷新。

### 创建窗口与主壳协作

- `ContainerCreateWindow.xaml(.cs)` + `ViewModels/ContainerCreateViewModel.cs`：独立 WinUI 3 窗口（1000×860，可缩放），5 个配置页（基本配置 / 端口与网络 / 存储挂载 / 环境变量 / 高级配置）+ 底部可展开命令预览 + 固定可见主操作按钮。ViewModel 不直接启动 wslc；复杂校验/命令构建/参数模型在 Services。
- 入口：容器页工具栏“创建容器”、容器空态“创建第一个容器”、镜像页“运行”、镜像详情“运行此镜像”、构建成功后“运行此镜像”；从镜像/构建入口进入自动带入镜像并校验来源，SDK 独有镜像会被阻断并给出原因。
- 提交时通过 `MainViewModel.TryBeginCreateOperation` 占用与主刷新/其他页相同的全局操作锁（`IsBusy`、进度条、各页按钮禁用），窗口自己的 `CancelCommand` 调用主壳取消令牌；关闭窗口时若仍在提交则先请求取消并等待后端复核/忙碌释放后再关闭。窗口 ViewModel 只依赖 `IWslcClient` 与主壳接口，不访问控件。
- 完成后调用 `MainViewModel.RefreshAfterContainerCreationAsync`：刷新容器（按可信 ID 有限次只读查询，不重新提交创建）、镜像、网络、卷、统计快照、维护/端点/概览；按完整 ID 定位容器，清除搜索/退出多选、切到容器页、选中并滚动（`ContainerRevealRequested` 事件由 `ContainersView` 接住 `ScrollIntoView`），展示详情与主窗口 InfoBar 反馈。刷新失败只追加警告，不把创建成功改判失败；事件驱动刷新与主动刷新共享主壳互斥/协调器。
- 镜像页布局改为两行工具栏并保留来源列（CLI/SDK）与详情来源/会话/完整摘要/可运行状态；容器页、镜像页、构建页工具栏采用换行/横向滚动避免三栏布局时裁切。环境变量敏感值仅存在窗口内存，默认遮罩；WinUI TextBox 可能以单独 `\r` 表示换行，所有多行输入均归一化 `\r\n`/`\r`。

### 安装包与发布资源

`dotnet publish` 仍会遗漏 WinUI XBF 与应用 PRI。v1.6.0 新增 `scripts/sync-winui-resources.sh`：从 Release 构建输出按相对路径同步**全部 `*.xbf`**（含 `ContainerCreateWindow.xbf` 与 `Views/*.xbf`，排除 `win-*` 下可能陈旧的副本）以及**合并后的 `wslcUI.pri`**（优先取 `win-x64/wslcUI.pri`，约 2.2 MB；构建根目录几十 KB 的项目级 PRI 会让自包含 exe 启动时报 `Cannot locate resource from 'ms-appx:///Microsoft.UI.Xaml/Themes/themeresources.xaml'`），并校验必需清单（`App.xbf` / `MainWindow.xbf` / `ContainerCreateWindow.xbf` / `wslcUI.pri`）。`scripts/build-installer.sh` 调用该共享脚本；`installer/wslcUI.iss` 的 `[Files]` 递归收集发布目录全部文件（排除 pdb/xml），无需维护硬编码 XBF 清单。已在临时自包含发布目录用 `WSLCUI_BACKEND=fake` 启动并通过 GUI 主流程验收。

### 测试与隔离

- 新增纯逻辑/后端/工作流测试覆盖：镜像来源与身份、同 ID 多标签、同引用不同来源/内容、短 ID 前缀冲突、单来源失败、SDK 镜像禁用/重拉、命令构建各选项/整体性/脱敏、校验各字段、Fake 状态化创建/运行/取消/失败/立即退出/端口/名称冲突、创建窗口 ViewModel 工作流（成功/部分成功/刷新失败/取消/取消后已创建/重复提交/镜像变化/异常不确定/忙碌释放/定位/CR 换行）。
- Fake 隔离 GUI：`WSLCUI_BACKEND=fake` 让主数据走 `FakeWslcClient`；同时不启动真实 `wslc events` 流，并在 `ContainerActions` 禁用真实终端/附加/文件浏览入口；`WSLCUI_SETTINGS_PATH` 与 `WSLCUI_LOG_DIR` 可隔离设置与日志。`scripts/gui_acceptance_v160.py` 为本地 Fake GUI 验收脚本（不连接真实后端），截图位于 `docs/screenshots/v1.6.0/`。
- 真实后端写入未获授权，兼容性矩阵见 `docs/CLI-COMPATIBILITY.md`；独立隔离验收脚本 `scripts/verify-container-isolation.ps1` 默认拒绝运行，必须显式确认隔离环境并指定已有测试镜像。

SDK 对象模型(Microsoft.WSL.Containers):

| 类型 | 职责 |
|------|------|
| `WslcService` | 静态入口: `GetMissingComponents()` 前置检查、版本、安装 |
| `Session` | WSL 后端主机:镜像拉取(带进度)、导入、创建容器 |
| `Container` | 启停、检查、删除、在其中运行进程 |
| `Process` | 读取 `stdout`/`stderr`、写 `stdin`、发信号、观察退出码(事件) |

典型流: `WslcService.GetMissingComponents()` → `new Session().Start()` →
`PullImageAsync` → `CreateContainer` → `Container.Start()` → 通过
`Process` 的事件流交互。

## 1.2 v1.7.0 架构决策：容器创建配置模板

### 独立模型、版本迁移与原子持久化

- `Models/ContainerTemplate.cs` 定义独立于普通设置的 `ContainerTemplate`（`schemaVersion`、`id`、`name`、创建/更新时间、镜像快照、基本/端口网络/存储/环境/资源/生命周期/健康检查字段）及嵌套端口、挂载、环境变量键模型；带 `[JsonExtensionData]` 保留未知字段。`IncludeFreeText` 记录保存时是否明确包含自由文本。
- `Services/ContainerTemplateStore.cs` 位于用户应用数据目录 `%LOCALAPPDATA%\wslcUI\templates`（`WSLCUI_TEMPLATES_DIR` 可覆盖），**每个模板一个 JSON 文件**，与 `settings.json` 分离；构造函数可注入目录与时钟，测试不触碰真实用户目录。写入使用同目录临时文件 + `Flush(flushToDisk: true)` + `File.Move`，失败时保留原文件并清理临时文件。
- `Services/ContainerTemplateSchemaMigrator.cs`：当前 `schemaVersion=1`；v0（缺少版本、镜像可能为 `imageReference` 字符串、环境变量可能为 `environmentVariables`）迁移到 v1 时只保留环境变量键名/敏感标记并丢弃旧值；版本高于当前支持值时拒绝读取且不覆盖原文件。
- `LoadAll` 对每个文件独立解析：损坏 JSON、无效名称、重复名称、无效 ID、未知版本只形成 `ContainerTemplateLoadIssue` 并跳过，不影响其他有效模板，也不删除/覆盖原文件。`Delete` 在删除前确认文件可解析，损坏/未知版本文件保守保留。
- `Services/ContainerTemplateNameValidator.cs` 校验空值、长度（1～64）、控制字符与 `< > : " / \ | ? *`，并按不区分大小写判重。

### 敏感字段策略与预览脱敏

- **环境变量**：模板模型只有 `EnvironmentKeys`（`Key` + `IsSensitive`），没有值字段；`ContainerCreateViewModel.BuildTemplateFromForm` 也只映射键名与敏感标记。加载模板后 `ContainerEnvironmentVariable.RequiresValueEntry=true`、`ValueEntryConfirmed=false`，必须重新输入值或显式点击“使用空值”；未确认时阻止提交并显示逐行提示。`IsMasked` 在未确认前不显示成已有隐藏值。
- **自由文本**：命令、参数、Entrypoint、标签、健康检查命令/时间参数默认不保存；保存面板提供逐次复选框“同时保存…（可能含敏感值）”，默认关闭。未勾选时存储层也会清理这些字段；加载时若 `IncludeFreeText=false` 会忽略文件中可能残留的对应字段。
- **预览**：`ContainerCommandBuilder` 始终把全部环境变量值替换为 `KEY=••••••`（不依赖变量名猜测敏感）；命令/参数/Entrypoint/标签/健康检查命令默认替换为 `••••••`，需在预览区显式勾选“在预览中显示命令/参数等自由文本”才展示原文。实际执行始终只用 `ContainerCommandPlan.Arguments` + `ProcessStartInfo.ArgumentList`，预览字符串不回流执行。模板文件、错误消息、日志均不写入敏感值。
- 不实现凭据管理器、秘密同步或“加密保存”；模板名称/路径/标签等字段也提示不要写凭据。

### 加载复验、确认与创建链路

- `Services/ContainerTemplateImageResolver.cs` 是纯逻辑复验器：模板镜像快照只作历史比较，绝不直接作为当前可信身份。加载时先刷新镜像/网络/卷/容器列表，再用当前 CLI 默认会话镜像的完整 ID/摘要做 `ImageIdentity.MatchesStrict` 复验。结果区分：匹配、未找到、仅 SDK 同名镜像/来源不可用、同引用内容身份变化、多同引用歧义、刷新查询失败；查询失败不等同于不存在。短 ID 碰撞不会被当作匹配；镜像被替换时要求用户重新选择当前镜像，后端创建前仍会再次严格复验，模板旧 ID 不构成授权。
- 加载只恢复配置，不自动创建容器；容器名称、固定宿主机端口、网络、卷、宿主机路径须由用户点击“确认模板配置”。`CanSubmit` 同时要求：现有 `ContainerOptionsValidator` 无错误、镜像复验通过、模板来自环境变量的值已重新输入/确认、模板配置已确认、主壳不忙且未处于“结果待确认”提交锁。
- 表单已有未保存输入（含从镜像/构建入口预填的镜像，或已加载过的模板表单）时，加载先询问“替换当前表单”或取消；取消不改动任何字段。加载后仍走现有校验器、命令预览、`TryBeginCreateOperation` 全局互斥、`ContainerCreateResult` 分类与 `RefreshAfterContainerCreationAsync` 刷新定位。
- 后端可靠性补充：取消/失败且需要结果核对时，`_forceBlockSubmit` 阻止立即重复提交；仅刷新资源不再解除该提交锁，也不把表单误标为有未保存输入。创建成功但刷新失败仍保持成功结论并追加警告，不自动删除/不自动重试。

### 模板 UI 与测试

- `ContainerCreateWindow.xaml(.cs)` 顶部提供“保存为模板”/“从模板加载”入口与覆盖式模板管理面板：保存当前配置、模板列表与摘要（镜像/端口/挂载/环境变量/标签/策略/更新时间）、加载、重命名、删除（二次确认）、替换当前表单确认、错误/加载问题提示；亮/暗主题使用 `ThemeResource`，窄窗口自适应并支持 Esc 关闭/取消当前确认。加载后的模板提示、确认按钮与逐行环境变量重新输入提示位于表单醒目位置。
- 自动化测试新增模板存储/迁移/损坏隔离/写入失败恢复/名称校验、敏感值与自由文本策略、镜像复验各状态（含短 ID 碰撞、查询失败、同引用替换、仅 SDK 来源）、加载取消/替换/修改/校验失败/正常创建、旧模板 ID 不作授权、结果不确定取消后刷新不解除提交锁；Fake GUI 脚本 `scripts/gui_acceptance_v170.py` 覆盖保存、加载、创建、重命名、删除、亮/暗主题与窄窗口，截图位于 `docs/screenshots/v1.7.0/`。

## 1.3 v1.8.0 架构决策：单容器日志查看与实时跟踪

### 独立能力接口与结构化 CLI

- 新增 `Services/IContainerLogsClient.cs`（`GetContainerLogsAsync` 历史 + `FollowContainerLogsAsync` 实时流），`WslcSdkClient` 与 `FakeWslcClient` 实现；**不修改既有 `IWslcClient` 成员**，一次性 `GetLogsAsync` 保留给兼容路径。旧后端未实现新能力时 `LogsViewModel` 显示“当前后端不支持”，`MainViewModel` 仍保留旧一次性路径兼容既有测试/调用。
- `Models/ContainerLogs.cs` 定义 `ContainerLogQuery`（可信 `ContainerId`、`TailLines` 1–5000、默认 500、可选 `Since`/`Until`）、`LogLine`、`ContainerLogReadResult`、`ContainerLogStreamEvent`（Line / Diagnostic / Completed）与统一容量常量 `ContainerLogLimits`。
- `Services/WslcCli.Logs.cs` 仅使用本机 `wslc 3.1.0.0 logs --help` 已声明的 `--since` / `--until` / `-n` / `-f` 与容器目标；全部通过 `ProcessStartInfo.ArgumentList` 逐参数传递，不经 shell。历史与跟踪进程都重定向原始字节 stdout/stderr（不设编码，避免无状态解码破坏跨块 UTF-8）。

### 解码、并发读取与生命周期

- `Services/LogLineDecoder.cs`：有状态 UTF-8 `Decoder` + 行状态机，处理跨块多字节字符、CRLF/LF/单独 CR（含 CRLF 跨块）、不完整末行与超长行；单行超过 `ContainerLogLimits.MaxLineChars=4096` 时只保留前缀并标记截断，不无限积累。`wslc logs` 不提供可靠逐行来源标记，因此日志行**不标注 stdout/stderr**；stderr 只作为 CLI 诊断（上限 16,384 字符）在异常退出时展示。
- `WslcCli.FollowLogProcessAsync` 用有界 `Channel`（512 事件，Wait 背压）连接并发 stdout/stderr 读取任务、父进程退出任务与事件消费；取消/主动停止/消费者提前退出时取消通道、尽力 `Kill(entireProcessTree:true)` 并等待父进程退出及三个任务结束后才结束迭代，`finally` 释放 Process。历史读取同样并发排空双流、取消时终止进程树并等待回收。
- **无自动重连**：异常退出返回 `Completed` 退出码与非零诊断，VM 置 Failed 并显示原因；重试必须用户点击。开始/重试跟踪会重置显示缓冲并执行 `logs -n N -f`（重放最近 N 行 + 新增），避免与已加载历史重复；主动停止保留当前缓冲。

### 有界缓冲、队列与批量 UI

- `Services/LogBuffer.cs`：`LogBuffer` 同时限制行数（5000）与总字符（1,000,000），单行再受 4096 字符限制；超限淘汰最旧行并统计 `DroppedLines/DroppedChars`、`TruncatedLines`。`BoundedLogQueue` 位于后台读取与 UI 之间，上限 2000 行 / 500,000 字符，满时**丢最旧**并累计 `DroppedLines/DroppedChars`（不阻塞读取）。
- `Services/LogUiScheduler.cs`：生产环境 UI 线程使用 `DispatcherLogUiScheduler`，约 100ms 合并刷新；`LogsViewModel` 每次最多应用 250 行 / 128K 字符，超出留待下次刷新。测试用 `ManualLogUiScheduler` 手动触发；无 UI 环境回退 `ImmediateLogUiScheduler`。`LogsViewModel` 通过捕获的调度器投递状态/批量刷新，后台任务本身使用 `ConfigureAwait(false)`，`Dispose` 同步等待任务回收不会等待 UI 线程回调。
- `CapacityNotice` 在抽屉内显示丢弃总条数/字符数、队列溢出条数及单行截断数；搜索/清空只作用于当前缓冲区，不暗示搜索了容器全部历史，清空不删除后端日志也不停止跟踪。

### 目标身份、异步安全与 UI 状态

- `ViewModels/LogsViewModel.cs`：`LogTargetLease` 捕获名称 + 规范化 ID；`VerifyTargetAsync` 每次通过 `IWslcClient.ListContainersAsync` 读取当前列表，要求 ID 合法、列表无不可用 ID、按可信 ID 前缀/精确匹配唯一、名称匹配且无同名歧义；列表查询失败返回 `VerificationFailed` 而非资源不存在。打开/加载/开始跟踪前与历史结果返回后均复验；同名重建、删除、歧义置 `TargetInvalid` 并禁用后续日志操作，绝不按名称回退。
- 每次目标/操作递增 `_generation`；旧代次的输出（每会话独立 `BoundedLogQueue`）、错误、结束事件全部丢弃。目标切换/关闭/删除时取消旧任务并等待清理链（旧日志进程退出）后才启动新任务；回收失败 fail-closed 禁止后续启动。日志使用独立取消源，不占全局刷新忙碌锁，普通查看不阻塞资源刷新；`_follow`/`_historyCts` 保证重复开始/停止与历史/跟踪互斥。
- `LogDrawerView`（现有抽屉）提供目标名称+短 ID（完整 ID 在提示）、连接状态、最近行数 ComboBox（100/500/1000/5000）、加载历史、开始/重试跟踪、停止跟踪、自动滚动、回到底部、清空显示、当前缓冲搜索/清除、搜索匹配数、容量/暂停/诊断提示与空/错误状态。滚动由 code-behind 监听 ListView ScrollViewer：程序化滚动抑制误判；用户向上滚动或关闭自动滚动只暂停界面滚动并提示后台仍在读取/缓冲，恢复时保留容量丢弃提示；PageUp/PageDown/Home/End 键盘滚动。全部使用 `ThemeResource` 支持亮/暗主题，两行工具栏水平滚动适配窄窗口。
- 隐私：日志内容只存在当前 UI 缓冲，默认不写入 AppLog/设置/模板/剪贴板/导出；Fake GUI 使用合成日志并检查诊断日志不含合成日志标记。

## 1.4 v1.9.0 架构决策：容器详情与健康诊断

### 独立诊断接口与共享 inspect

- 新增 `Services/IContainerDiagnosticsClient.cs`（`InspectContainerDetailsAsync(string containerId, CancellationToken)`），不修改既有 `IWslcClient` 成员；`WslcSdkClient` 与 `FakeWslcClient` 实现，旧测试/旧后端仍走 `InspectContainerAsync` 兼容路径。未实现新接口的旧后端在诊断区显示“后端不支持”，但原有挂载关联、日志与容器操作不受影响。
- `WslcCli.InspectContainerDetailsAsync` 只执行一次 `wslc inspect <可信 ID> --format json`（`ArgumentList` 逐参数传递），返回 `ContainerInspectSnapshot`（同时包含 `Mounts` 与安全诊断投影）。`MainViewModel` 选中容器时调用一次，通过 `InspectApplied` 事件把同一结果的 Mounts 回填旧关联；不再为诊断额外起一次 inspect，避免 N+1。旧 `WslcCli.InspectContainerAsync` / `ParseContainerInspect` 保留兼容，并补上单对象根支持。
- `Models/ContainerDiagnostics.cs` 与 UI 解耦：`ContainerDiagnosticsState`（Idle/Loading/Success/Partial/NotConfigured/Unsupported/TargetInvalid/QueryFailed）、`ContainerHealthStatus`（Unavailable/NotConfigured/Starting/Healthy/Unhealthy/Unknown）、`DiagnosticFieldAvailability`（Available/Unavailable/Invalid）及白名单投影 `ContainerDiagnosticsSnapshot`。摘要文本/格式化在 `ContainerDiagnosticsFormat` 中，不依赖 WinUI 控件。

### 白名单解析、字段证据与容错

- `Services/ContainerInspectParser.cs` 接受单对象、单元素数组、缺字段、null、错误类型与未知字段；错误类型只把对应字段标为 Invalid/Unavailable，未知字段忽略，不使详情页崩溃。空输出/坏 JSON/多对象根在诊断路径抛出固定安全消息，**不携带原始输出片段**；旧挂载解析保留空输出返回空列表的宽松语义。
- **证据边界**：真实 wslc 2.9.9 夹具只确认 `Name` 与 `Mounts[]`（Destination/Name/ReadWrite/Source/Type）；v1.9.0 新增的 `Id`、`State`（Status/Running/ExitCode/StartedAt/FinishedAt/Health）、`RestartCount`、`Config.Image`、`Config.Healthcheck.Test`、`NetworkSettings.Networks/Ports`、`HostConfig`（Memory/NanoCpus/CpuQuota/CpuPeriod/CpusetCpus/ShmSize/PidsLimit/RestartPolicy/NetworkMode）属于按 Docker 风格兼容映射的合成夹具，**尚未在真实 wslc 3.1.0 容器上逐项验证**；缺失/格式变化保守显示不可用/部分可用，不猜测数值或状态。真实只读核实只有 `wslc --version`、`inspect --help` 与空 `list -a --no-trunc`（0 容器）。
- 健康检查区分：显式 `Config.Healthcheck.Test=["NONE"]` / `State.Health.Status="none"` 才判“未配置”；`healthy`/`unhealthy`/`starting` 映射健康/不健康/检查中；未知字符串为未知；最小夹具没有 State/Config 时为不可用。最近检查摘要只包含退出码、时间、连续失败次数与“输出原文已隐藏”，**绝不读取/存储 `Health.Log[].Output`、`State.Error`、Env、Cmd、Args、Labels、Path**。
- 挂载摘要默认隐藏 bind 宿主 Source 路径（显示“宿主路径已隐藏”），旧挂载页仍保留原有 `ContainerMount.Source` 兼容行为；网络只取名称/IP/网关，端口只取校验过的容器端口与宿主绑定，资源限制从 HostConfig 白名单字段格式化；镜像/文本有长度上限并清理控制字符。

### 刷新、缓存有效性与异步安全

- `ViewModels/ContainerDiagnosticsViewModel.cs` 是独立状态机：选择容器时捕获名称 + 可信 ID，先 `ListContainersAsync` 复验唯一匹配，再 inspect，返回后再次复验；同时校验 inspect 自带 Id/Name（若存在）与目标一致。列表查询失败显示 QueryFailed（不当作不存在），目标删除/同名重建/ID 歧义/名称变化显示 TargetInvalid；不按名称回退。
- 每次打开/刷新递增代次并取消旧 CTS；旧代次迟到结果/错误全部丢弃。手动刷新与自动刷新重叠时同样按代次有序；`ClearTarget`/`MarkTargetRemoved`/`Dispose` 取消并防止错误回填。刷新开始时清空旧诊断摘要并显示 Loading；失败后保持清空，不把旧值当当前有效。成功后记录 `CollectedAt`（显式采集时间）。
- 缓存策略：一次选中只共享一次 inspect；主列表刷新仅在选中容器状态变化时自动刷新一次诊断（身份变化/删除则清空），其余主刷新不重复起 inspect。用户点击“刷新诊断”或挂载页“重试”时主动重新 inspect 并同时更新 Mounts。
- 共享结果的 Mounts 处理：`MountsAvailable=true` 才替换并标记 loaded；缺失/无效/查询失败时**保留已有 Mounts 列表**但设 `MountsLoaded=false`、`MountsFailed=true`（UI 明确“若下方仍有条目，为上次读取结果，可能已过期”），卷反向映射计入未检查，不把旧挂载当当前有效。诊断字段解析失败不会抹掉已解析的 Mounts，Mounts 解析失败也不会抹掉诊断摘要。

### UI 布局、隐私与测试

- 沿用三栏布局，在 `Views/DetailPaneView.xaml` 现有容器详情 `SelectorBar` 增加第 5 个分区「诊断」（概览/诊断/资源/挂载/操作）：不改变列表选中/日志抽屉，直接复用身份与相关功能入口。内容为状态卡（状态标题/说明/采集时间）、身份与状态、运行与健康、配置摘要、部分可用说明、排查建议、2×2 相关功能按钮（查看日志/浏览文件/查看挂载/查看概览）与隐私/验证范围说明；所有值列显式 `Grid.Column="1"` 并使用 `*` 列 + 换行，窄侧栏不叠印；全部 `ThemeResource` 支持亮/暗主题。状态加载/错误/不支持时旧数据区隐藏；无选中容器时整个已选内容隐藏，只显示原有空态。
- 排查建议只在确实有非零退出码或健康检查不健康时出现，文案明确“方向，不是已确认根因”，建议查看日志并核对挂载/端口/资源配置；只读，不自动重启/修复/重建/删除。
- 隐私：诊断内容只存在于内存模型/VM；不写 AppLog、设置、模板、剪贴板、导出或自动截图；解析异常与后端失败消息固定，不含原始输出/stderr/异常原文；不提供原文查看功能。Fake GUI 使用合成数据并检查隔离 AppLog 无合成敏感标记。
- 测试：`ContainerInspectDiagnosticsTests` 覆盖单对象/数组、缺字段/null/未知字段/坏类型、空/坏 JSON、健康各状态、退出码/时间、端口/网络/资源、敏感字段与长度边界；`ContainerDiagnosticsViewModelTests` 覆盖所有 UI 状态、加载清空、主动刷新/失败恢复、共享 Mounts 保留、A/B 迟到结果/错误、同名重建/删除/前后列表失败、刷新乱序、Clear/Dispose、状态变化自动刷新/身份失效、旧后端 Unsupported、隐私；`FakeDiagnosticsTests` 覆盖 Fake 场景/替换/日志与模板回归/环境钩子；`DetailPaneDiagnosticsXamlTests` 静态验证五分区、42 个 KvRow 双列显式列号、空态互斥、换行与无固定宽列。

## 1.5 v2.0.0 发布准备：可审计的隔离验收与诊断兼容回退

### 隔离验收工具（`scripts/verify-container-isolation.ps1`）

- **定位**：不叠加新的大型产品功能；核心是建立可复现、可审计的真实 `wslc` 后端隔离验收流程，并核实发布产物。默认拒绝写入，必须显式传入 `-ConfirmIsolatedEnvironment`、`-IsolationScope` 与已存在于 CLI 默认会话的 `-TestImage`；不执行 `prune`、不拉取/推送/删除镜像。
- **资源身份**：每次运行生成唯一 `runId = v200-<8hex>`，资源名 `wslcui-iso-<runId>-a`/`-b`/`-vol`/`-net` 与标签 `wslcui.isolation.run=<runId>`；写前用 `list -a --no-trunc` 与按名 `inspect` 检查名称冲突；`create`/`run -d` 用唯一 `--cidfile` 读取并严格校验 64 位完整 ID，再用 `list` + `inspect` 复核 Id/Name；每次写操作前后复验；没有可信完整 ID 时只查询、不按名称删除。
- **结果与清理**：逐项区分 `PASS`/`FAIL`/`SKIP`/`NOT RUN`（未授权可选能力为 SKIP，前置失败/超时未执行项为 NOT RUN），存在 `FAIL`/`NOT RUN`/清理失败即非零退出；失败、超时、取消均进入清理并输出资源状态与人工恢复信息；清理失败或身份不确定时保留资源并给出手动处理命令。可选临时卷/网络/宿主目录/端口/exec/cp 仅在显式开关下使用；`attach` 固定 SKIP（交互式 ConPTY 不自动化）。
- **路径与隐私**：只创建并删除系统临时目录下带本轮 `runId` 的 `wslcui-iso-tmp-*`/`wslcui-iso-host-*` 子目录（删除前校验完整路径与叶子名）；`-ReportDir` 只创建 `<runId>` 子目录、绝不递归删除。报告仅含白名单信息（版本、镜像身份、资源名/ID、退出码、行数/计数、诊断字段可用性与安全值），不含环境变量值、凭据、完整 inspect 原文、stderr/stdout 原文或日志内容。安全边界、手动恢复步骤与安装/升级/卸载隔离流程见 `docs/ACCEPTANCE-v2.0.0.md`。
- **工具测试**：`scripts/tests/fake_wslc/FakeWslc.cs`（测试专用 Fake wslc.exe，状态仅保存在隔离临时目录）与 `scripts/tests/test_verify_container_isolation.py`（17 项，覆盖参数拒绝、名称冲突、身份不一致、create 失败/超时/缺 cidfile、日志失败、诊断可选字段、rm 失败、KeepResources、路径边界与可选资源清理）；测试不接触真实 `wslc` 资源。

### 诊断解析的静态线索兼容回退

- `wslc 3.1.0.0` 二进制字段名列表提示容器 inspect 可能含顶层 `Ports`，且 `HostConfig` 可能携带 `Healthcheck`。`ContainerInspectParser` 在 `NetworkSettings.Ports`/`HostConfig.PortBindings` 都不可用时回退读取顶层 `Ports`，在 `Config.Healthcheck` 缺失/null 时回退读取 `HostConfig.Healthcheck`；新增 2 个合成夹具测试（单测 1148 → 1150）。
- **证据边界**：二进制字符串只是静态线索，不是真实容器输出；其余诊断字段仍为合成兼容夹具，真实结构须在授权隔离环境用真实 `inspect` 白名单核对，不得提交原始 inspect。

### v2.0.0 状态与阻塞

- 版本 `src/wslcUI/wslcUI.csproj` = `2.0.0`（开发分支版本，未打 tag/未发布）；自包含发布同步 17 个 XBF + 2,272,408 字节合并 PRI，Inno 安装包 `bin/installer/wslcUI-2.0.0-setup.exe` 已生成（未签名、未上传）。
- 本轮**未获真实后端写入/安装授权**：真实创建/生命周期/日志/跟踪/真实 inspect/真实 GUI 端到端/安装升级卸载均 **NOT RUN**；仅完成只读环境核实、隔离工具 Fake 测试、构建/单测/只读 Verify/Fake GUI/发布文件检查。完整结果与正式发布阻塞项见 `docs/RELEASE-READINESS-v2.0.0.md`。

## 2. 分层

```
┌─────────────────────────────────────────────┐
│ 视图层  WinUI 3 (Fluent)                    │  XAML + x:Bind
│   - MainWindow: Mica + TitleBar 外壳        │
│     NavigationView（侧栏 + 内容 + 详情面板  │
│     三档宽度 + 日志抽屉 + 状态栏）           │
│     10 page：概览/容器/镜像/网络/卷/统计/    │
│     构建/维护/端点/活动（各自成 UserControl）│
├─────────────────────────────────────────────┤
│ ViewModel  MVVM (CommunityToolkit.Mvvm)      │  ObservableObject / RelayCommand
│   - MainViewModel: 壳（容器 + 导航 + 概览    │
│     + 批量），实现 IResourceAccess           │
│   - LogsViewModel / ContainerDiagnosticsViewModel：独立状态机/身份复验/取消回收 │
│   - FilteredListViewModel<T> + 8 个页面级    │
│     子 VM（镜像/网络/卷/统计/采样/维护/      │
│     端点/构建/活动）                         │
├─────────────────────────────────────────────┤
│ 集成层  IWslcClient 适配器                    │  与 UI 解耦的契约
│   - WslcSdkClient  → Microsoft.WSL.Containers │  真实后端
│   - FakeWslcClient → 内存假数据              │  离线开发
├─────────────────────────────────────────────┤
│ 后端   wslc.exe + WSL2 (SDK 内部驱动)        │  OCI 容器/镜像/网络/卷
└─────────────────────────────────────────────┘
```

## 3. 适配器模式 (关键设计)

ViewModel **只依赖 `IWslcClient` 接口**,不感知具体后端。好处:

- 真实后端用 `WslcSdkClient`(生产)。
- 没装 WSL 时用 `FakeWslcClient` 跑通整个 XAML/ViewModel 流程。
- SDK 无投影的能力（容器列举 / 启停 / 删除 / 日志 / inspect，network / volume CRUD，
  stats，build，exec / attach）统一由 `WslcCli.cs` 这一个 CLI 适配器补齐同一接口，
  UI 完全无感——后续新增缺口只需在 `WslcCli` 加方法、在 `WslcSdkClient` 转发。

切换只改 `App.xaml.cs` 一行注册:
```csharp
services.AddSingleton<IWslcClient, WslcSdkClient>();   // 或 FakeWslcClient
```

## 4. 线程模型

`Program.Main` 启动时为当前线程安装 `DispatcherQueueSynchronizationContext`,
因此 `[RelayCommand]` 内的 `await` 续体回到 UI 线程,可直接更新
`ObservableCollection` / `[ObservableProperty]`,无需手动 marshal。

## 5. 已知缺口与后续

| 项 | 状态 | 说明 |
|----|------|------|
| 镜像列举 | ✅ 来源分离（v1.6.0） | `Session.GetImages()`（SDK 自身命名空间）+ `wslc images --no-trunc --digests`（CLI 默认会话）；**不按短 ID 合并**，保留所有标签/来源/完整摘要；单来源失败保留另一来源并警告（`WslcSdkClient.ListImagesDetailedAsync` / `IImageSourceAwareClient`） |
| 默认镜像拉取 | ✅ CLI 默认会话（v1.6.0 方案 A） | `wslc pull <image>`，流式输出/不确定进度/取消终止进程树；拉取结果可直接被 GUI 创建持久化容器使用；SDK 会话镜像保留查看/删除，不自动迁移 |
| 持久化容器创建/运行 | ✅ CLI 实现 + Fake 工作流；真实写入待隔离验收 | `wslc create` / `wslc run -d` + 唯一 `--cidfile` 获取完整 ID，`ContainerCommandBuilder` 结构化 argv，`ContainerOptionsValidator` 校验；失败/取消后重新查询，不自动删除/不自动重试；v1.7.0 增加配置模板与加载复验确认 |
| 容器创建配置模板 | ✅ 实现 + 单测 + Fake GUI；真实模板后创建待隔离验收 | 独立 `%LOCALAPPDATA%\wslcUI\templates` 单文件 JSON（可 `WSLCUI_TEMPLATES_DIR` 隔离），原子写入/迁移/损坏隔离；环境变量仅存键名，自由文本默认不存；镜像按当前 CLI 完整身份复验，不自动创建 |
| 容器列举 | ✅ 已用 CLI 桥接 | 3.1.0 SDK 仍无 `Session.GetContainers()`，改走 `wslc list -a`（`WslcCli.cs`） |
| 启停(按名) | ✅ 已用 CLI 桥接 | 3.1.0 有 `Session.OpenContainer` 但只能开 SDK 命名空间的容器，走 `wslc start/stop <name>` |
| 删除容器 | ✅ 已用 CLI 桥接 | 走 `wslc rm <name>` |
| 删除镜像 | ✅ 来源感知（v1.6.0 加强） | GUI 传 `ImageInfo`：CLI 来源先严格复验 CLI 完整身份再 `wslc image rm`；SDK 来源只在 SDK 会话精确匹配后 `Session.DeleteImage`；旧 `string` 路由保留兼容并继续 fail-closed |
| 容器日志 | ✅ 实现（Fake/单测/命令行进程接缝）；真实 `wslc logs`/`-f` 未验收 | v1.8.0：`IContainerLogsClient` + `WslcCli.Logs.cs`；历史 `logs -n N [--since/--until] <可信 ID>`，跟踪 `logs -n N -f <可信 ID>`；旧 `GetLogsAsync` 保留兼容。有界缓冲/队列、UTF-8 解码、无自动重连、容量提示、目标复验与回收见 1.3；真实运行中/退出容器/完整 ID/删除容器/高速输出等项未执行（见 CLI 兼容矩阵） |
| 网络列举 | ✅ 已用 CLI 桥接 | 3.1.0 有 `Session.GetNetworks()` 但属 SDK 命名空间，UI 走 `wslc network ls`（`WslcCli.ParseNetworkList`，**中英双语表头** —— 3.0.4 起表头为中文） |
| 网络创建/删除 | ✅ 已用 CLI 桥接 | 走 `wslc network create/remove <name>`（3.1.0 的 `CreateNetwork/DeleteNetwork` 同属 SDK 命名空间，不可用于 CLI 网络） |
| 卷列举 | ✅ 已用 CLI 桥接 | 3.1.0 的 `CreateVhdVolume/DeleteVhdVolume` 是 SDK VHD 卷、与 CLI 卷无关；UI 走 `wslc volume ls --format json`（`WslcCli.ParseVolumeListJson`）。**此路径刻意不做表格回退**——Mountpoint 列只存在于 JSON 输出里 |
| 卷创建/删除 | ✅ 已用 CLI 桥接 | 走 `wslc volume create/remove <name>` |
| 资源监控 (stats) | ✅ 已用 CLI 桥接 | 走 `wslc stats -a`（`WslcCli.ParseStats`，按表头推导列宽解析；取消即杀进程安全网 + 独立 `RefreshStatsCommand`）。**必须带 `-a`** —— 不带时 wslc 只返回一个容器（2026-10-02 实测修正的存量 bug） |
| 实时资源曲线 (sparkline) | ✅ 轮询自采样 | stats 不流式 → `MainViewModel` 用 `DispatcherQueueTimer` 每 3 秒取 `wslc stats -a --format json`（NDJSON，`ParseStatsJson`），按容器名攒最多 60 点；坐标换算见纯函数 `Services/SparklineGeometry.cs`。CPU / 内存各自独立成图（都按本批最大值缩放，叠加会误导读图） |
| 容器内文件浏览 | ✅ 已用 CLI 桥接 | 列目录 `wslc exec <ctr> ls -la <path>`（`ParseDirectoryListing` 纯函数）；搬迁 `wslc container cp`。**wslc 的 cp 语义与 docker 不同**：上传目标必须是容器内已存在的目录、且不能指定目标文件名 —— 详见 AGENTS.md 第 5 节 |
| 镜像构建 (wslc build -t) | ✅ 已用 CLI 桥接 | 走 `wslc build -t <tag> <context>`，`OutputDataReceived` 流式回传（3.1.0 SDK 仍无 Dockerfile 构建投影） |
| 容器 inspect（挂载关联 + v1.9.0 诊断） | ✅ 已用 CLI 桥接；新诊断字段真实输出未验证 | `wslc inspect <可信 ID> --format json` 一次共享结果：旧 `Mounts[]`（2.9.9 真机夹具确认） + v1.9.0 白名单诊断投影（其余字段为合成兼容夹具，未在真实 3.1.0 容器逐项验证）。3.1.0 的 `Container.Inspect()` 只能作用于 SDK 命名空间容器。选中时按需异步拉取而非并入 Refresh，避免 N+1；独立取消源、前后身份复验与代次防陈旧回填 |
| 容器诊断摘要 | ✅ 实现 + 单测 + Fake GUI；真实 inspect 新字段未验收 | 详情面板第 5 分区「诊断」：状态/退出码/时间/重启/健康安全摘要/镜像/网络/端口/挂载/资源限制；区分加载中/成功/部分可用/未配置/后端不支持/目标失效/查询失败；白名单隐私策略、主动刷新与状态变化自动刷新、共享 Mounts 保留策略见 1.4 |
| 清理（prune 容器/镜像/网络/卷） | ✅ 已用 CLI 桥接 | `wslc container\|image\|network\|volume prune -f`（**必须带 `-f`**：wslc 自 2.9.12 起默认弹交互确认，不加会让子进程永久等 stdin → UI 卡住）。**输出原样展示不解析**（回收量文案随版本/语言漂移）。只作用于 CLI 命名空间，碰不到 SDK session 资源 |
| 磁盘占用合计 | ⚠️ 只有镜像可用 | wslc **无** `system df`；`volume list` 的 `Size` 恒为 `N/A`；容器大小只在 `list -a --size` 里以 `0B (虚拟 451MB)` 混合形态出现（刻意不采）。故卡片只给「镜像总占用」（`Services/SizeParser.cs`），容器/卷只给数量；有 SIZE 解析失败时合计前加 `≥` 表示下界 |
| 交互式终端 (exec / attach + ConPTY) | ✅ 已实现 | `wslc exec -it <name> /bin/sh`（在容器内起新进程）或 `wslc attach <name>`（附加到运行中容器的现有前台进程），经 `Services/ConPty.cs` 的 Windows Pseudoconsole P/Invoke 给容器真 TTY。渲染是 **XTerm.NET（VT 解析 + cell 缓冲）+ 自研 WinUI 渲染层**（`Terminal/TerminalView.cs`），输入是真键盘转发（`Terminal/TerminalInputMapper.cs`），**不是** R1 的「去 ANSI 转义文本」MVP；选型依据见 `docs/TERMINAL-RENDER-DECISION.md` |

## 6. 版本对齐

本仓库锁 `Microsoft.WSL.Containers` **3.1.0**，对齐本机 `wslc 3.1.0.0`
（2026-12-13 升级；nuget.org 发布序列 `2.9.3 / 2.9.9 / 3.0.1 / 3.0.3 / 3.0.5 / 3.1.0`，
3.1.0 起 SDK 不再滞后于 runtime 补丁号）。
GA 后仍可能有破坏性变更,升级时先比对
[wsl.dev/api-reference/csharp](https://wsl.dev/api-reference/csharp/)，并补跑第 7 节全套质量门。

3.0.3 → 3.1.0 的 winmd diff 经字符串级比对为**纯增量、无删除**（+40 个公开标识符，全部 network 相关）：
`Session.GetNetworks` / `CreateNetwork` / `DeleteNetwork`、`Container.ConnectNetwork` / `DisconnectNetwork` / `Inspect`、
类型 `NetworkInfo`（`Id/Name/Driver/CreatedTimestamp/Flags/IPv4(6)Subnet/IPv4(6)SubnetPrefixLength/IPv4(6)Gateway`）、
`NetworkSettings`（`Name/Flags/Subnet/SubnetPrefixLength/Gateway`）、`ContainerNetwork`（`Name/Aliases/IPv4(6)Address`）、
`NetworkFlags`（`None/EnableIPv4/EnableIPv6/Internal`），
新增错误码 `NetworkNotFound` / `NetworkPrefixAmbiguous` / `CapabilityAdditionsDisabled` / `RuntimeUpdateNeeded` / `VolumeNotAvailable`。
⚠️ 其中 `NetworkInfo` **与 `wslcUI.Models.NetworkInfo` 同名**，`WslcSdkClient.cs` 必须保留 `using UiNetworkInfo = wslcUI.Models.NetworkInfo;`
（否则 `CS0738` + 一串假象 XAML 错误，详见 AGENTS.md 第 6 节）。

2.9.9 → 3.0.1 的 diff 为**纯增量、无删除**：
`IProcessSettings.EnableStandardInput`（bool，对应 "Support STDIN through SDK"）
与 `ErrorCode.ContainerDeleted`；本项目未引用二者，升包源兼容。

⚠️ **wslc 3.0.4 CLI 的表头本地化（3.1.0 未变）**：`images` / `network ls` / `volume ls`
的表头由英文改为**中文**，且与 `LC_ALL` / `LANG` 无关（实测恒为中文）。
`WslcCli.ParseImageList` / `ParseNetworkList` 已改为**中英双语 caption 匹配**。
`list -a` / `stats` 表头未变。

## 7. 质量门与验证

每次改动按顺序全过才算完成：

| 命令 | 期望 |
|------|------|
| `dotnet build wslcUI.sln -c Debug` | 0 错误 0 警告（含 tools 下的 ConPtyProbe / wslcUI.Verify） |
| `dotnet build src/wslcUI/wslcUI.csproj -p:Platform=x64 -c Release` | 0 错误 0 警告 |
| `dotnet test tests/wslcUI.Tests/wslcUI.Tests.csproj -p:Platform=x64 -c Debug` | 全部通过（v2.0.0 开发分支：**1150** 项；v1.9.0 为 1148 项；v1.8.0 为 1110 项，v1.7.0 为 1052 项，v1.6.0 为 1029 项，v1.5.1 基线 972 项） |
| `dotnet run --project tools/wslcUI.Verify -p:Platform=x64 -c Debug -- --read-only` | 只读探针通过；写探针/需要授权的项记 NA；不得在用户资源上运行默认 Verify |

- **单元测试**覆盖：CLI 表格与 JSON 解析器（`Services/TableParserTests.cs`，以真机
  `wslc` 输出原文为夹具）、错误码中文映射、用户设置持久化、卷→容器反转映射、
  终端键盘映射、VT 转义剥离、XTerm 集成、ConPTY 健康预检。
- **真机 verify** 覆盖：CLI 输出编码与五个表格解析器（行数零偏差）、失败上浮、
  `ArgumentList` 参数整体性、ConPTY 创建/交互/跨块 UTF-8、SDK 取消清理链。
  它经 `InternalsVisibleTo` 直接调用仓库内真实代码路径，而非逻辑副本。
- **环境前置检查**：`powershell -ExecutionPolicy Bypass -File scripts\verify-env.ps1`。
- **隔离验收**：真实容器创建/生命周期/模板后创建/日志历史与跟踪/真实 inspect 新字段需用户明确授权的隔离环境；v2.0.0 脚本用法为 `powershell -ExecutionPolicy Bypass -File scripts\verify-container-isolation.ps1 -TestImage <测试镜像> -IsolationScope <隔离环境标识> -ConfirmIsolatedEnvironment -ReportDir <报告目录>`，可选资源/exec/cp 需额外显式开关；工具自测为 `python -m unittest discover -s scripts/tests -p "test_*.py" -v`（Fake wslc，17 项通过）。（v1.7.0/v1.8.0/v1.9.0/v2.0.0 交付均未执行真实写入、真实日志或真实 inspect 容器验收）。真实验收前不得将“Fake GUI / 只读 Verify / 帮助文本”写成真实后端通过。安全边界、手动恢复与安装/升级/卸载隔离流程见 `docs/ACCEPTANCE-v2.0.0.md`，本轮结果与阻塞见 `docs/RELEASE-READINESS-v2.0.0.md`。Fake GUI 验收：v1.9.0 使用 `scripts/gui_acceptance_v190.py`（合成诊断数据、隔离设置/日志/模板、覆盖各状态/目标切换/错误恢复/亮暗/窄窗口），截图 `docs/screenshots/v1.9.0/`；v1.8.0 使用 `scripts/gui_acceptance_v180.py`，截图 `docs/screenshots/v1.8.0/`；v1.7.0 使用 `scripts/gui_acceptance_v170.py`，截图 `docs/screenshots/v1.7.0/`。
- **发布资源检查**：自包含 publish 后用 `bash scripts/sync-winui-resources.sh <build-root> <publish-dir>` 同步全部 XBF/PRI；`scripts/build-installer.sh` 已自动调用并校验必需清单。
- **v1.9.0 发布资源实测**：自包含 publish 后同步 **17 个 XBF**（含 `Views/DetailPaneView.xbf`）与 **2,272,408 字节**合并 PRI；发布 exe 在隔离 Fake 环境通过 `scripts/gui_acceptance_v190.py` 全部 12 个场景。**未构建 Inno 安装包**。
- **v2.0.0 发布准备实测**：自包含 publish 同步 17 个 XBF + 2,272,408 字节合并 PRI；`bin/installer/wslcUI-2.0.0-setup.exe` 已生成（64,628,844 bytes，exe/安装包版本 2.0.0，均 NotSigned）；发布 exe 通过 Fake GUI v190 12/12、v180 5/5、v170 3/3；单测 1150 全过；只读 Verify 11 PASS / 0 FAIL / 7 NA（ConPTY 仍 `0xC0000142`）。真实后端/真实 GUI/安装升级卸载均 **NOT RUN**（无授权），不得视为正式发布验收通过。
