# AGENTS.md — wslcUI

> 给接手本仓库的编码 agent（CodeBuddy / Claude / Cursor 等）的速查与防坑指引。
> 详细架构见 `docs/ARCHITECTURE.md`，项目说明见 `README.md`。

> **GitHub v2.0.0**：发行标签为 `v2.0.0`，提供 Windows x64 安装包与便携 ZIP。以下为发布准备阶段的验收记录。

> **v2.0.0 发布准备状态（2026-12-23，分支 `codex/v2.0.0-release-readiness`，已合并 `main` `bcb9f9c` 并推送 `origin/main`，版本 `2.0.0`，发布准备阶段）**：本轮未获真实后端写入/安装授权，真实创建/生命周期/日志跟踪/真实 inspect/真实 GUI/安装升级卸载均 **NOT RUN**；已完成隔离验收脚本重写（默认拒绝、唯一资源、写前/写后身份复验、失败/超时清理、PASS/FAIL/SKIP/NOT RUN 报告、手动恢复信息）与 17 项 Fake 测试、诊断解析静态线索回退（顶层 `Ports` / `HostConfig.Healthcheck`，仍待真机确认）、构建/1150 单测/只读 Verify/Fake GUI/自包含发布与安装包文件检查。详见 `docs/RELEASE-READINESS-v2.0.0.md` 与 `docs/ACCEPTANCE-v2.0.0.md`。

## 1. 这是什么

Windows 原生 UI 的 **WSL 容器（wslc）图形管理器**。本质 = 给 `wslc` 套一个 WinUI 3 原生 GUI 外壳。

- 技术栈：**C# + .NET 10 + WinUI 3（Windows App SDK 2.4）+ CommunityToolkit.Mvvm**。
- 后端集成 **API 优先 + CLI 桥接**（v1.6.0 采用方案 A）：`Microsoft.WSL.Containers` **3.1.0** SDK（对齐本机 wslc **3.1.0.0**）保留 `IsReady`、SDK Session 镜像查看/删除与一次性 `RunAndCaptureAsync`；**普通用户默认拉取（`wslc pull`）与持久化容器创建/运行（`wslc create` / `wslc run -d`）统一走 CLI 默认会话**，使拉取/构建的镜像可直接创建可被 `wslc list -a` 管理的容器。容器列举/启停/删除/日志/inspect、网络/卷 CRUD、stats、镜像构建、交互式终端也桥接 `wslc` CLI。**镜像来源显式分离（`SourceKind` + `Session` + 完整 `Id`/`Digest` + `ImageIdentity`），禁止按短 ID 合并**；GUI 操作以可信完整 ID 为目标，真实后端写入与短 ID 兼容性尚未在隔离环境验收（见 `docs/CLI-COMPATIBILITY.md`）。**v1.7.0 增加容器创建配置模板**：独立 JSON 模板、环境变量仅存键名、自由文本默认不保存、加载后复验当前镜像并要求用户确认，模板不自动创建容器。**v1.8.0 增加单容器日志查看与实时跟踪**：现有日志抽屉升级为 `LogsViewModel` + `LogDrawerView`，独立 `IContainerLogsClient`，可信 ID 复验、有界缓冲/队列、批量 UI、暂停滚动≠停止跟踪、清空显示≠删除后端日志、手动重试、容量/丢弃提示；真实 `wslc logs`/`-f` 行为尚未在隔离环境验收。**v1.9.0 增加容器详情诊断摘要**：详情面板第 5 分区「诊断」，独立 `IContainerDiagnosticsClient` + `ContainerInspectParser` + `ContainerDiagnosticsViewModel`，一次 inspect 共享 Mounts 与白名单诊断投影（状态/退出码/时间/重启/健康安全摘要/镜像/网络/端口/挂载/资源限制），区分加载中/成功/部分可用/未配置/后端不支持/目标失效/查询失败；环境变量、命令参数、标签与健康输出原文不进入模型/日志；新诊断字段除已有 2.9.9 `Name`/`Mounts[]` 真机夹具外尚未真机验证。

## 2. 仓库与协作

- 远程：`workbuddy/wslcUI` @ git233
  - HTTPS：`https://git233.phynews.com:18443/workbuddy/wslcUI.git`
  - SSH：`ssh://git@git233.phynews.com:13422/workbuddy/wslcUI.git`
- git233 是 **Gitea** 实例，用官方 `tea` CLI 管理（建仓 / issue / PR / release）。
- **⚠️ Windows 上 `tea` 只能从 PowerShell 调用**（Git Bash 调 `tea.exe` 会启动卡死，连 `--version` 都无输出）；调用前先 `Set-Location C:\`。
  - 登录：`tea logins add --name git233 --url https://git233.phynews.com:18443 --token <TOKEN> --git-credentials --insecure`
    - **只传 `--token`，别带 `--user`**（dev 版 tea 会把 `--user` 当 basic-auth 路径、报 `no password set`）。
    - 自签证书必须带 `--insecure`。
  - 建仓：`tea repos create --name <x> --login git233`（**别带 `--owner`/`--insecure`**，否则报 `not found`）。
- 自签证书：`git` 访问需 `git config http.https://git233.phynews.com:18443/.sslVerify false`（已为仓库配好）。凭据走 `store` helper 读 `~/.git-credentials`（注意文件里 host 是 `%3a` 编码端口，裸 URL push 时 git 按字面匹配；若认证失败请补一条明文 `:18443` 端口的条目）。
- git233 默认主分支：`main`（旧 `master` 保留为 v1.5.0 基线）。

## 3. 如何构建

- **需要 Windows + Visual Studio 2022+（含 "Windows App SDK" / WinUI 3 工作负载）**，目标平台 **x64**。本机（WinR9）装的是 **VS2026 Build Tools**（`C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\`，8月8日装，含 `MSBuild\Microsoft\VisualStudio\v18.0\AppxPackage\Microsoft.Build.Packaging.Pri.Tasks.dll`）。
- **dotnet CLI 也能完整编译 WinUI 3**（无需开 VS IDE）：默认 `dotnet build` 会因 PRI 任务缺失失败（`AppxMSBuildToolsPath` 默认指向 `$(MSBuildExtensionsPath)\Microsoft\VisualStudio\v$(VisualStudioVersion)\AppxPackage\`，dotnet SDK 里没有）。**仓库根目录已常驻 `Directory.Build.props`** 处理这件事：
  ```xml
  <Project>
    <PropertyGroup>
      <!-- 仅当外部未提供时才填，因此在 VS 内正常构建也不受影响 -->
      <AppxMSBuildToolsPath Condition="'$(AppxMSBuildToolsPath)' == ''">C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Microsoft\VisualStudio\v18.0\AppxPackage\</AppxMSBuildToolsPath>
      <VisualStudioVersion Condition="'$(VisualStudioVersion)' == ''">18.0</VisualStudioVersion>
    </PropertyGroup>
  </Project>
  ```
  直接 `dotnet build src/wslcUI/wslcUI.csproj -p:Platform=x64 -c Debug`（已验证 2026-08-28，Debug/Release 均 0 错误 0 警告）。换机器只需改这一个路径。
  ⚠️ 注意：bash/PowerShell 命令文本里出现 `MSBuild` 字样会被 WorkBuddy 命令校验拦截（LOLBin 规则），执行构建用上面这种干净命令或直接在 VS 里跑。
- 目标框架 `net10.0-windows10.0.26100.0`（`WindowsSdkPackageVersion=10.0.26100.87`），unpackaged（`WindowsPackageType=None`）。开发机需装 Windows App SDK **2.4** runtime（csproj 中 `WindowsAppSDKSelfContained=false`）。
  - ⚠️ **TFM 与 `WindowsSdkPackageVersion` 是绑定的**：SDK.Ref `10.0.26100.8x` 起带的 `WinRT.Runtime 2.3.x` 依赖 `System.Runtime 9.0.0.0`，配 `net8.0` 会直接 **CS1705**，并连锁触发 XamlCompiler 的 `WMC1509 / WMC0909 / WMC1111 / WMC9999`（报"Cannot resolve DataType"是假象，根因是 CS1705 没产出 dll）。**要留在 net8.0 就必须把 `WindowsSdkPackageVersion` 降回兼容版本**；当前选择升 TFM 到 net10.0。
  - `TargetPlatformMinVersion` 仍为 `10.0.19041.0`（wslc SDK 3.1.0 的投影要求编译期平台版本 ≥ 26100，但运行期下限可低）。
- **CommunityToolkit.Mvvm 8.4.x 新增诊断 `MVVMTK0045`**：WinRT/WinUI 场景下 `[ObservableProperty]` 必须写在 **partial 属性**上（而非字段），否则 39 条警告。本仓库 `MainViewModel` 已全部改成 `public partial T Name { get; set; }` 形式（C# 13 partial properties，net10 默认开启）。新增属性请沿用该写法。
- **WinAppSDK 2.4 `Pivot` 行为变化**：未显式 `SelectedIndex` 时不再默认选中第一项，启动会落在最后一项。**所有 `Pivot` 都必须显式写 `SelectedIndex="0"`**（即便你"以为"它在 1.6 行为下默认是 0）。本仓库 `MainWindow.xaml` 已显式声明。
- **WinAppSDK 2.x 启动期 P0（unpackaged）**：① `Program.cs` 的 `Bootstrap.Initialize` 必须把 `majorMinor` 与 `minVersion` 同步升到目标版本（如 2.4 → `0x00020004` / `0x0002000400000000UL`），否则即便装上 2.4 runtime 也可能被 back-compat shim 拉到 1.6 跑；② `app.manifest` 必须显式声明 `<compatibility xmlns="urn:schemas-microsoft-com:compatibility.v1"><application><maxversiontested Id="10.0.26100.0"/></application></compatibility>`，否则 OS 会启用旧兼容模式并触发"未为此应用启用必要功能"报错。两项**必须一起改**。
- **`WindowsAppSDKSelfContained=true` 时绝不能调用 bootstrapper（2026-10-06 实测踩坑）**：
  自包含部署把 WASDK 运行时随 exe 一起发，此时再调 `Bootstrap.TryInitialize` 会额外激活**系统安装的**
  WindowsAppRuntime 包 —— 一个进程里混进两套运行时版本，启动即 fail-fast：
  `Application Error` 里出错模块写 `CoreMessagingXP.dll`、异常码 **`0xC0000602`**
  （别跟本机 ConPTY 那个 `0xC0000142` 老毛病混淆）。`Program.cs` 现按「exe 旁是否存在
  `Microsoft.WindowsAppRuntime.dll`」判定自包含并跳过 bootstrap（`Shutdown` 同样跳过）；
  框架依赖路径（默认 `false`）行为不变。崩溃进程会变成僵尸进程并锁住 publish 目录里的 dll，
  `Stop-Process` / `taskkill` 都拒杀 → 直接换输出目录重新 publish。
- **`dotnet publish` 会漏掉 WinUI 的 XBF 与应用 `.pri`**：publish 输出里只有 `Microsoft.*.pri`，没有 `*.xbf` 与 `wslcUI.pri`（它们只出现在 Release 构建输出 `src/wslcUI/bin/x64/Release/<TFM>/`，含 `ContainerCreateWindow.xbf` 与 `Views/*.xbf`）。**v1.6.0 起统一用 `bash scripts/sync-winui-resources.sh <build-root> <publish-dir>` 按构建结果自动同步全部 `*.xbf` + `wslcUI.pri` 并校验必需清单**；`scripts/build-installer.sh` 已调用，未来新增窗口不再维护硬编码 5 文件列表，否则 exe 启动即找不到 XAML 资源。⚠️ **PRI 必须取 `win-x64/wslcUI.pri`（约 2.2 MB 合并资源）**，构建根目录的 `wslcUI.pri` 只有几十 KB（项目级），误拷会让自包含 exe 启动即崩：`Cannot locate resource from 'ms-appx:///Microsoft.UI.Xaml/Themes/themeresources.xaml'`。同步脚本已按体积自动选择合并 PRI 并排除 `win-*` 下可能陈旧的 XBF；v1.7.0 修复了相对发布目录在 `cd` 后被解析到构建目录的问题（先规范为绝对路径），并排除 `bin/` 嵌套副本。
- 首次编译若报 SDK 成员名错误，见第 5 节 TODO 清单，对照 [C# API 参考](https://wsl.dev/api-reference/csharp/) 修正。

### 构建 / 测试 / 验证（每次改动按顺序全过）

| 命令 | 期望 |
|------|------|
| `dotnet build wslcUI.sln -c Debug` | 0 错误 0 警告。sln 含 4 个项目：`src/wslcUI`、`tests/wslcUI.Tests`、`tools/ConPtyProbe`、`tools/wslcUI.Verify` |
| `dotnet build src/wslcUI/wslcUI.csproj -p:Platform=x64 -c Release` | 0 错误 0 警告（Debug 过不代表 Release 过） |
| `dotnet test tests/wslcUI.Tests/wslcUI.Tests.csproj -p:Platform=x64 -c Debug` | 全部通过（v2.0.0：**1150** 项；v1.9.0 为 1148 项；v1.8.0 为 1110 项，v1.7.0 为 1052 项，v1.6.0 为 1029 项，v1.5.1 基线 972 项） |
| `dotnet run --project tools/wslcUI.Verify -p:Platform=x64 -c Debug -- --read-only` | 不修改容器或镜像；V3/V4/V13 记 NA，ConPTY 系统故障项也记 NA |

⚠️ Verify 的**默认模式会删除固定名称容器并创建/删除固定标签镜像**，不可在用户资源上直接运行；只有明确授权的隔离资源环境才能评估非只读探针。`--sdk-cancel` 也会拉取并删除镜像，`--container` 验证生命周期；两者不得与 `--read-only` 同用。

- ⚠️ **本机（WinR9）2026-10-27 起的环境坑：dotnet 命令必须在补齐系统变量的 shell 里跑**。
  某些宿主启动的会话（如 WorkBuddy 更新后的临时环境）会丢掉 `ProgramFiles` / `ProgramData` /
  `ALLUSERSPROFILE` / **`LOCALAPPDATA`**，症状是 `dotnet restore` 报
  `NuGet.targets(...): error : Value cannot be null. (Parameter 'path1')` + `NU1301 无法加载源`，
  `dotnet --info` 还会在 `InstallerBase..cctor` 抛 NullReferenceException ——
  **这是环境问题，不是项目问题**。修复：在命令前补
  `LOCALAPPDATA=%USERPROFILE%\AppData\Local`（关键）+ `ProgramFiles` / `ProgramData` / `ALLUSERSPROFILE`。
  bash 里 `ProgramFiles(x86)` 这类带括号的名字无法 `export`，缺它不影响构建。

- `tools/XTermNetSpike` 是 P4-R2 选型 spike（已完成），**刻意未纳入 sln**，需要时单独 `dotnet run --project`。
- 单测覆盖纯逻辑（CLI 表格/JSON 解析器、错误码映射、反转映射、键盘映射、VT 剥离、设置持久化）；
  真机 verify 经 `InternalsVisibleTo` 直调 `WslcCli` / `PseudoConsole` 走真实代码路径，而非逻辑副本。
- 这两个工具都只依赖 `dotnet`，不需要开 VS——**改完 `WslcCli` 的解析器务必补跑 verify**，
  它是唯一能验证真实 wslc 输出列格式的关卡（单测夹具是人抓的快照，会随 wslc 版本过期）。
- **GUI 改动的自动化验证**（本机 WinR9 实测可行）：`python -m pip install pywinauto` 后用
  `Application(backend='uia').connect(handle=<hwnd>)` 接上窗口，`descendants(control_type='ListItem')`
  取导航项/列表行，调 `.select()` 走 SelectionItemPattern 完成选中，再 `ImageGrab.grab(bbox=...)` 截图。
  UIA 返回的 `rectangle()` 是**物理像素**，截图前先 `shcore.SetProcessDpiAwareness(2)`。
- ⚠️ **别用 `SetCursorPos` + `mouse_event` 模拟点击**：本机 GameViewer（向日葵串流）常驻会接管光标，
  `SetCursorPos(97,277)` 之后 `GetCursorPos()` 读回的是 (756,1255) —— 点击会落到别的窗口上，
  看起来像"代码没生效"。键盘/UIA 不受影响。窗口被别的程序盖住时用
  `SetWindowPos(hwnd, HWND(-1), …, SWP_NOMOVE|SWP_NOSIZE)` 置顶，`-1` 必须包成 `wt.HWND(-1)`，
  否则 64 位下被截断、调用静默失败。

### 版本号（1.2.0 起）

**唯一来源是 `src/wslcUI/wslcUI.csproj` 的 `<Version>`**，SDK 从它推导
`AssemblyVersion` / `FileVersion` / `ProductVersion` / `InformationalVersion`
（`ProductVersion` 还会自动追加 `SourceRevisionId`，即编译时的 commit hash）。

发版时必须两处对齐：

| 位置 | 值 |
|---|---|
| git tag | `vX.Y.Z` |
| `wslcUI.csproj` | `<Version>X.Y.Z</Version>` |

且 **tag 指向的 commit 必须就是产生该二进制的 commit**（否则「tag 源码 = 二进制来源」不成立）。

⚠️ 1.2.0 之前 csproj 没有 `<Version>`，SDK 给的是默认 `1.0.0.0` ——
v1.0.0 之后攒了 14 个 commit 的所有二进制，`FileVersion` 全是 `1.0.0.0`，
**无法从版本号区分**。别再把版本号靠 tag 单独表达了。

### 应用图标（2026-12-01）

三处生效，缺一不可：

| 位置 | 实现 | 说明 |
|---|---|---|
| exe 文件本体 | csproj `<ApplicationIcon>Assets\wslcUI.ico</ApplicationIcon>` | 嵌进 PE 资源；资源管理器 / 桌面快捷方式 / 崩溃弹窗都用它 |
| 任务栏 / Alt-Tab | `MainWindow` 构造里 `AppWindow.SetIcon(<绝对路径>)` | **只认绝对路径**（`AppContext.BaseDirectory` 拼）；`ms-appx:///` 与相对路径在 unpackaged 下不生效，失败是静默的 |
| 标题栏左侧 | `AppTitleBar.IconSource = new ImageIconSource { ImageSource = new BitmapImage(...) }` | TitleBar 是自绘控件，系统不会替你画图标，不设就是空白 |

- 图标由 **`scripts/make-icon.py`**（Pillow）生成：**改图标改脚本重跑**，不要手工拿 png 转 ico。
- 产物 `src/wslcUI/Assets/wslcUI.ico` 含 16/24/32/48/64/128/256 共 7 帧，**每帧独立 PNG 数据**（手写 ICO 容器，不是把 256 缩水 7 次）；`wslcUI-256.png` 供标题栏用。
- 图形是**变宽度描边的 W**：两端最粗（读作鲸尾鳍）、中段收细（尾柄）。W 同时是 Windows 和 WSL 的首字母。
- **全尺寸同一个形状，不做分级降级** —— 这正是选它而不是写实鲸鱼的理由：W 在 16px 依然完整可读，写实鲸鱼缩到 16px 只剩一个白点。`stroke_radii()` 对小尺寸有绝对像素保底（`1.05/size`），改参数时别把中段调细到 16px 断裂。
- ⚠️ 已试过并否决的方案，**别再走回头路**：①「容器箱 + `>_`」——32px 以下框内符号糊成白线；②完整鲸鱼剪影 + W 负空间 —— 小尺寸不可辨，形态调了 9 轮仍偏"海豹"，且尾鳍一加大就顶到画布边；③W 两端各加一片鳍叶 —— 叶片与笔画圆头叠加成"疙瘩"。
- csproj 里的 `<Content Include="Assets\...">` 负责把文件复制到输出目录。`ApplicationIcon` **只嵌 PE、不落盘**，漏了 `Content` 则 `SetIcon` 找不到文件、静默退回默认图标（构建期完全不报错）。
- ⚠️ `BitmapImage` 在 **`Microsoft.UI.Xaml.Media.Imaging`**，不在 `Microsoft.UI.Xaml.Media`。写错报 `CS0246`，并连锁触发 `WMC9999 / WMC0909 / WMC1111 / WMC0001`（「Unknown type 'ContainersView'」等一串）—— **那是 C# 没编过导致程序集没产出的假象，别去追 XAML**。
- 验证手段：`ExtractIconExW(exe, -1, ...)` 返回图标组数 > 0（PE 内嵌）；任务栏与标题栏只能肉眼确认，`AppWindow.SetIcon` 失败不会有任何提示。

### 安装包（Inno Setup 7，2026-12-01）

```bash
bash scripts/build-installer.sh     # 产物 bin/installer/wslcUI-<版本>-setup.exe（约 62 MB）
```

脚本三步走，顺序不能变：**自包含 publish → `sync-winui-resources.sh` 自动同步全部 XBF/PRI → ISCC 编译**。
中间那步是因为 `dotnet publish` 不产出 WinUI 的 XAML 资源（见第 3 节），漏了会安装成功但一启动就找不到资源；`sync-winui-resources.sh` 会按 Release 构建输出同步全部 `*.xbf`（含 `ContainerCreateWindow.xbf` 与 `Views/*.xbf`）及 `wslcUI.pri` 并检查必需清单。

- 脚本 `installer/wslcUI.iss`，版本号**从发布目录 exe 的 VersionInfo 读**（`GetVersionNumbersString`），
  不在 iss 里重复写死，避免和 csproj 漂移。
- 安装到 `{autopf}` + `PrivilegesRequired=lowest` → 实际是 `%LOCALAPPDATA%\Programs\wslcUI`，**不弹 UAC**。
  容器管理不需要管理员权限，没必要提权。
- `AppId` 是固定 GUID，**一旦发布不能再改** —— 它决定升级时是覆盖旧版还是并排装出第二份。
- `[Files]` 里排除 `*.pdb,*.xml`：自包含产物 236 MB，去掉调试符号才压到 62 MB。
- 卸载保留 `%LOCALAPPDATA%\wslcUI\settings.json`（用户主题偏好），只删 `{app}`。

**踩过的坑**：

- ⚠️ 别在 bash 里给 iscc 传 `/DPublishDir=...`：MSYS 会把以 `/` 开头的参数当路径转换改写成 `D:\...`，
  iscc 于是报 `You may not specify more than one script filename`。iss 里的默认值已指向 `..\bin\publish\inno`，不传即可。
- ⚠️ 从 csproj 提取版本号不能用 `s:.*<Version>\(.*\)</Version>.*`：csproj 的**注释里就有一个
  `<Version>X.Y.Z</Version>` 示例**，正则会先抓到它、产出名为 `wslcUI-X.Y.Z-setup.exe` 的包。
  必须限定字符集 `[0-9][0-9.]*`。
- ⚠️ Inno 7 把 `GetFileVersion` 改名为 `GetVersionNumbersString`，旧名仍能用但会告警。
- ⚠️ 测试时**别用 `Stop-Process -Force` 强杀** wslcUI 再卸载：强杀不走 `Closed` 事件，
  `WslcSdkClient.Dispose` 没执行 → `vmmemwslcUI` 会话残留并占着 DLL 句柄 → 卸载删不干净目录。
  真实用户从「应用和功能」卸载时，`CloseApplications=yes` 会走正常关闭流程，不会有这问题。

**未做**：代码签名。所以 SmartScreen 会提示「未知发布者」——MSIX 自签名也解决不了，只能买 OV/EV 证书。

## 4. 架构速览

四层（详见 `docs/ARCHITECTURE.md`）：

```
视图 WinUI 3 ──x:Bind──▶ ViewModel (MVVM) ──▶ IWslcClient 适配器 ──▶ wslc SDK / WSL2 后端
```

- **关键设计：ViewModel 只依赖 `IWslcClient` 接口，不感知后端。**
  - `WslcSdkClient` = 真实后端（调 SDK）。
  - `FakeWslcClient` = 状态化内存假数据；通过环境变量 `WSLCUI_BACKEND=fake` 启动时主数据走 Fake、跳过真实 `wslc events` 流并在 `ContainerActions` 禁用真实终端/附加/文件入口，`WSLCUI_SETTINGS_PATH`/`WSLCUI_LOG_DIR`/`WSLCUI_TEMPLATES_DIR` 可隔离设置/日志/模板（见 `scripts/gui_acceptance_v170.py`）。若只是手工替换 DI 注册行，仍需自行隔离事件/终端/设置/日志/模板。
  - 切换只改 `App.xaml.cs` 一行 DI 注册：`services.AddSingleton<IWslcClient, WslcSdkClient>();`（或 `FakeWslcClient`；v1.6.0 支持 `WSLCUI_BACKEND=fake` 自动选择 Fake）。
- 线程：`Program.Main` 装了 `DispatcherQueueSynchronizationContext`，`[RelayCommand]` 内 `await` 续体回到 UI 线程，可直接更新 `ObservableCollection`。

### UI 布局（三栏）

`MainWindow` 用 `NavigationView` 取代了旧版 `Pivot`：

```
┌────────────────────────────────────────────────────────────────────┐
│ 顶栏 40px：wslcUI · WSL 容器管理                  主题  详情         │ ← 全局按钮（ToggleTheme / ToggleDetail）
├────────────────────────────────────────────────────────────────────┤
│ InfoBar (Auto, 错误/提示)                                           │
│ ProgressBar  (Auto, indeterminate, 非阻塞)                          │
├──────────┬─────────────────────────────────────┬───────────────────┤
│ NavigationView (220px)                         │ 详情面板 340px       │
│  · 容器                                       │ (按 page 切换内容)   │
│  · 镜像                                       │                     │
│  · 网络                                       │                     │
│  · 卷                                         │                     │
│  ─ 分割                                        │                     │
│  · 统计                                       │                     │
│  · 构建                                       │                     │
│  · 维护                                       │                     │
├──────────┴─────────────────────────────────────┴───────────────────┤
│ 内容区：每个 page 一个 Grid（搜索 + 工具栏 + 表头 + ListView + 空态） │ ← 7 个 Grid 用 Visibility 互斥
├────────────────────────────────────────────────────────────────────┤
│ 日志抽屉把手 (Auto, Ctrl+L 切换)                                    │ ← FontIcon E70E/E70D 切
│ 日志抽屉面板 (Auto, 350px) ← LogDrawerView（目标/状态/工具栏/提示/列表） │
├────────────────────────────────────────────────────────────────────┤
│ 状态栏 28px：Status | StatusBarSummary · wslc 3.1.0                 │
└────────────────────────────────────────────────────────────────────┘
```

**ViewModel 与 XAML 配套（10 个 page 互斥切换）**：`MainViewModel` 暴露 `ResourcePage` 枚举 + `CurrentPage` 偏属性；十个 `IsDashboardPage` / `IsContainersPage` / `IsImagesPage` / `IsNetworksPage` / `IsVolumesPage` / `IsStatsPage` / `IsBuildPage` / `IsMaintenancePage` / `IsEndpointsPage` / `IsEventsPage` 派生 `bool` 由 `OnCurrentPageChanged` 同步翻转，XAML 用 `Visibility="{x:Bind conv:BoolConverters.ToVisibility(ViewModel.IsXxxPage), Mode=OneWay}"` 互斥。⚠️ **默认页由 XAML 的 `NavigationViewItem IsSelected="True"` 与 VM 的 `CurrentPage` 初值共同决定，改默认页必须两处同步改**。

**页面级子 VM（2026-10-28 起）**：镜像/网络/卷/统计/维护/端点/构建/活动/采样各自拆成 `XxxViewModel`（见 README 目录树）。规则：
- 列表页继承 **`FilteredListViewModel<T>`**（过滤/排序/差量同步/选中按业务键保持都在基类），子类只回答四问：数据源、匹配规则、排序列映射、业务键。
- 子 VM 依赖 **`IResourceAccess`**（只读集合 + 局部刷新），**集合所有权在壳**，子 VM 不直接改集合。
- 长操作上抛 `BusyChanged` / `StatusRequested` / `Succeeded` / `ErrorRaised`，由壳统一接住；壳把全局忙碌通过 `SetGlobalBusy` 回灌，保证「主刷新期间不并发 prune/pull」。
- `SearchText` / `SortSummary` 已下沉到各列表子 VM —— **切页清空搜索要清壳 + 四个子 VM 共 5 处**（`OnCurrentPageChanged`）。

> 维护页是**唯一没有搜索/排序/详情面板**的页（`HasSelection` 的 `_ => false` 已覆盖）：它不放列表，只放 4 张占用卡片 + 5 条清理命令 + 一块 CLI 原始输出区。
> 进页时 `OnCurrentPageChanged` 会调 `UpdateMaintenanceSummary()` 重算数字 —— 四个数字是 `[ObservableProperty]` 字符串而**不是**派生属性，因为 `Containers` 会被 `UpdateContainersInPlace` 就地改内容（集合实例不变 → 属性通知不触发），派生属性会读到陈旧计数。


### `App.xaml` 资源键

| 资源 | 用途 | 备注 |
|------|------|------|
| `StatusRunning{Bg,Bd,Fg}` / `StatusStopped{...}` / `StatusError{...}` / `StatusBusy{...}` | 状态徽章语义色 | 走 `ResourceDictionary.ThemeDictionaries` 的 `Dark`/`Light` 字典，`RequestedTheme` 切换时自动生效 |
| `LogPaneBg` | 日志抽屉面板底色 | 同上 |
| `HeaderButtonStyle` | 表头排序按钮（透明无边框） | `TargetType="Button"`，点击反馈靠 WinUI 3 内置 |
| `MetricCardStyle` | 统计页指标卡 | `TargetType="Border"`，统一圆角 6 / 描边 1 / Padding 14,10 |
| `KvRowStyle` | 详情面板键值行 | `TargetType="Grid"`，只接管 margin / padding / spacing；**列定义必须在使用处显式声明**（`Style` 的 `Setter` 不能加 `ColumnDefinitions`） |

**WinUI 3 无内置 DataGrid**：数据列表统一用 `ListView` + `DataTemplate` + 内嵌 `Grid`，**表头行和项模板必须使用同一套 `ColumnDefinition` 集合**（例如容器页 7 列 `1.3* / 1.6* / 100 / 1.1* / 92 / 92 / *` = 名称 / 镜像 / 状态 / 端口 / 卷 / CPU / 创建），列才能对齐。本项目刻意不引 CommunityToolkit DataGrid 避免重包与版本耦合。

### 详情面板 kv 行布局（`Views/DetailPaneView.xaml`，42 处）

`<Grid Style="{StaticResource KvRowStyle}">` 内部需要 `<Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/></Grid.ColumnDefinitions>` + 左侧 TextBlock `Grid.Column="0"` + 右侧值 TextBlock（`HorizontalAlignment="Right"`）**必须同时写 `Grid.Column="1"`**。Style **不能**通过 `Setter` 给 `Grid` 注入 `ColumnDefinitions`，必须每处显式。

- **2026-08-28 首次落地**：`MainWindow.xaml` 里 25 个 Grid 一次性 Python 注入，两边列号都补齐，build 0 错 0 警。
- **⚠️ 2026-10-27 视图拆分时回归**：XAML 被重写进 `Views/DetailPaneView.xaml`，只保留了列定义和左列 `Grid.Column="0"`，**值那侧的 `Grid.Column="1"` 全丢**。值默认落 column 0（`Width="Auto"`），该列被值自身撑宽后 `HorizontalAlignment="Right"` 无处可移 → 标签与值在同一格里叠印（「镜像mysql:8.4.13」「状态原文Exited (0) 28 minutes ago」）。**26 行全坏**，对应 GitHub issue #2「详情面板显示BUG」。
- **2026-12-01 已修**：26 行全部补回 `Grid.Column="1"`（脚本按块匹配、倒序插入），复查 26/26 通过。同时修掉**同一处视图里另一类缺陷**：镜像 / 网络 / 卷 / 统计四页的空状态块**根本没写 `Visibility`**，一直挂在详情下方（表现为"已选中却提示未选择 XX"）。空状态必须写 `conv:BoolConverters.InvertToVisibility(ViewModel.XxxPage.HasSelected)`，容器页原本就是对的，这四页是漏抄。
- **2026-12-23（v1.9.0）**：新增诊断分区 13 个 KvRow，总计 42 处；全部保留显式两列与 `Grid.Column="0/1"`，长值 `*` 列换行；`DetailPaneDiagnosticsXamlTests` 静态回归 + Fake GUI 在 380px/窄窗口抽查标签与值不重叠。
- 教训：这类「一次性注入的隐式约定」拆文件时最容易丢，且编译期零警告。**改完详情面板 XAML 必须真跑一次 GUI 抽查一行是否重叠**，不能让 build 通过就收工。

### `ViewModel.Theme` → `Root.RequestedTheme` + 持久化

WinUI 3 的 `Grid`（`FrameworkElement`）有 `RequestedTheme` 属性，`MainWindow` 构造时订阅 `ViewModel.PropertyChanged`，在 `Theme` 变化时同步到 `Root.RequestedTheme`，顶栏「主题」按钮生效。

- **⚠️ 枚举映射坑**：`ElementTheme`（Default=0, Light=1, Dark=2）与 `ApplicationTheme`（Light=0, Dark=1）数值不一致，**禁止强转**（强转会把 Light 存成 Dark、Dark 存成非法值 2）。必须按语义映射（`MainWindow.xaml.cs` 已实现，勿回退）。
- 持久化走 `Services/UserSettings.cs` → `%LOCALAPPDATA%\wslcUI\settings.json`（unpackaged 无包身份，不能用 `ApplicationData.Current.LocalSettings`）；`WSLCUI_SETTINGS_PATH` 可覆盖路径用于隔离 GUI 验收。App 构造期读回设 `Application.RequestedTheme`，MainWindow 再映射到 `ElementTheme`。有 15 个单元测试（`tests/wslcUI.Tests`）。

### 数据刷新与绑定模式约定

- `ContainerInfo` 实现 `INotifyPropertyChanged`：**刷新走就地合并**（`MainViewModel.UpdateContainersInPlace`，仅名称与可信 ID 唯一匹配时复用实例，其他情况差量增删），**不要改回整体替换 `Containers` 集合**——那会让 `SelectedContainer` 脱离列表，触发 ListView 布局期异步清空选中的竞态。
- **视图集合必须保实例**（`MainViewModel.SyncInView`：按引用做 Remove/Insert/Move 差量，**不要改回 `FilteredContainers = new ObservableCollection<…>(…)` 或整组替换子 VM 的 `Items`**）。给视图属性赋新集合 = ListView 的 `ItemsSource` 换实例 → 选中被清空，而 `SelectedItem` 是 TwoWay → null 回写进 ViewModel（详情面板空白、`LogTarget` 清空、inspect 的 `_inspectCts` 取消），上一条精心做的"复用实例保选中"就被这一行抵消，用户每次刷新都要重新点一遍行。容器视图（`FilteredContainers`）仍在壳里；镜像/网络/卷/统计四页的视图在各子 VM 的 `Items` 里，机制相同（基类统一调 `SyncInView`）。
- 选中状态**不依赖**「ListView 在 Remove 时会不会回写 null」这类版本相关行为。容器页由 `ApplyFilter` 收口：对已离开视图的选中**显式置 null**（宁可丢选中，也不能让停止/删除/终端打到已消失的容器）；镜像/网络/卷/统计四页的这段逻辑已下沉到 **`FilteredListViewModel<T>.Refresh()`**——每轮刷新都是**新模型实例**，同步前记下业务键（`Reference` / `Name` / `Container`）、同步后按键重指到新实例，重指不到才清空。`SyncInView` 是纯函数，回归由 `tests/wslcUI.Tests/ViewModels/SyncInViewTests.cs` 钉住（无变化零通知 / 存活项同实例 / 重排不出现 Add+Reset）。
- 因为行不再重建，容器行模板与详情面板的所有可变字段绑定**必须 `Mode=OneWay`**（依赖 INPC）；`OneTime` 只可用于 `Name`/`Id` 这类不可变字段，或镜像/网络/卷页（模型仍是整体替换 + 行重建）。
- `MergeStatsIntoContainers` 对不在 stats 快照里的容器会重置回 `—` + `HasStats=false`，防止显示过期数值。
- NavigationView 选中与 `VM.CurrentPage` 双向同步：用户点击走 `NavView_SelectionChanged` → `NavigateCommand`；非导航入口切页（如空态「去拉取镜像」）由 `SyncNavSelection` 反向同步高亮。`Tag` 值必须与 `ResourcePage` 枚举名一致。

## 5. 当前进度（接手从这里看）

**已真正实现**（`src/wslcUI/Services/WslcSdkClient.cs`）：

- `IsReadyAsync` → `WslcService.GetMissingComponents()` 前置检查。
- `GetSessionAsync` → 建 `SessionSettings` + `Session.Start()`（信号量单例保护）。
- `PullImageAsync` → **v1.6.0 默认委托 `WslcCli.PullImageAsync`**（CLI 默认会话；`IProgress<(Status,Current,Total)>` 流式回传，无稳定百分比时 `Current=Total=0` 不确定进度；取消时尽力终止 CLI 进程树并等待回收）。SDK 会话内旧拉取路径不再是普通用户默认入口。
- `RunAndCaptureAsync` → `CreateContainer` + 订阅 `Process` 的 `OutputReceived/ErrorReceived/Exited` 事件流，捕获 stdout/stderr。
- `ListImagesAsync` / `ListImagesDetailedAsync`（`IImageSourceAwareClient`）→ 分别查询 `Session.GetImages()`（`SdkSession`）与 `wslc images --no-trunc --digests`（`CliDefaultSession`，完整 ID + Digest，保留同 ID 多标签），**不合并/不去重**；单个来源失败时保留另一来源并返回 `ImageSourceWarning`（UI 显示来源警告），两个都失败才抛错。`ImageIdentity` 业务键包含来源/会话/完整ID/摘要/仓库/标签/引用。
- `DeleteImageAsync(ImageInfo)` / `PushImageAsync(ImageInfo)` / `TagImageAsync(ImageInfo)` → 来源感知：CLI 来源先严格复验完整身份；SDK 来源只允许 SDK 会话精确删除，SDK 独有镜像禁用运行/推送/标签并提供显式确认的“在默认会话重新拉取”。旧 `string` 路由与 v1.5.1 严格命名空间检查保留。
- `CreateContainerAsync` / `RunContainerAsync` → `WslcCli.ContainerRun.cs`：结构化 `ContainerCommandBuilder`（`ProcessStartInfo.ArgumentList`，禁止字符串拼接/shell 二次解析）+ `ContainerOptionsValidator`；唯一临时 `--cidfile` 取完整 ID，`list -a --no-trunc` 按可信 ID 核对；区分仅创建/创建并启动/创建成功但启动失败/启动后立即退出/失败/取消/结果待确认；取消或失败后重新查询、不自动删除/不自动重试。`FakeWslcClient` 同步状态化模拟。
- `Dispose` → 终止 Session。

**容器列举 / 操作 —— 已用 `wslc` CLI 桥接实现（`WslcCli.cs`），不是空壳：**

容器页的启停、删除、日志、inspect 等操作使用捕获并复验的可信 ID；缺失或不唯一时拒绝。短 ID 对各真实 CLI 命令的兼容性尚需隔离实测，短前缀也无法排除跨时间碰撞。

- `ListContainersAsync`：调 `wslc list -a --no-trunc`（v1.6.0 起获取完整 ID），用按表头推导列宽的表格解析（`WslcCli.ParseContainerList`）。三种真机表头形状都能正确切片——2.9.9 的中文 locale `容器 ID / 名称 / 映像 / 已创建 / 状态 / 端口`、2.9.11 的 docker 对齐 `容器 ID / 映像 / COMMAND / 已创建 / 状态 / 端口 / NAMES`、**3.0.1~3.1.0 的 `容器 ID / 映像 / 命令 / 已创建 / 状态 / 端口 / 名称`（`名称`回到行尾、`端口`在`状态`之后）**——列按 caption 定位、从不按位置。**默认不要引入 `--format json` 解析**——存量表格路径已覆盖全部页面，且单元测试全是表格夹具；不过 **3.0.4 起 JSON 已统一为 NDJSON 且字段完整**（`list -a` / `images` / `network ls` / `volume ls` / `stats -a` 实测均为一行一个对象，见 2026-10-27 记录），若日后要重构成 JSON 优先，这是唯一可行的时机。
  - ⚠️ **3.0.4 表头本地化（2026-10-27）**：`images` / `network ls` / `volume ls` 的表头由英文改为**中文**——`存储库 / 标记 / 图像 ID / 已创建 / 大小`、`网络 ID / 名称 / 驱动程序 / 范围`、`驱动程序 / 卷名称`；实测与 `LC_ALL` / `LANG` 无关（恒为中文）。`ParseImageList` / `ParseNetworkList` 已改成**中英双语 caption 匹配**（先中文再英文回退），两代输出都认。新增解析器时**务必双语**，否则下次 locale/版本变动就静默返回空列表（本仓库记录过的历史 bug 类）。
  - 解析器已用真机 `wslc list -a` 联调，列对齐✅。若有新需求（新增列、改名）只需在 `ParseContainerList` 里加一行 `FindColumn(...)` 而不动 split。
  - 解析出的 `ContainerInfo` 包含 `Id` / `Name` / `Image` / `Status` / `Ports` / `CreatedAt` 和派生状态。统计只在名称及可信 ID 与当前容器唯一匹配时回填，缺失、歧义或重建时保守丢弃；挂载在选中时按 ID 异步读取，并在完成时重新核验引用、身份与请求代次。
- `StartAsync(name)` / `StopAsync(name)`：分别调 `wslc start <target>` / `wslc stop <target>`，非零退出抛 `InvalidOperationException`。参数名沿用历史 `name`，v1.6.0 的 GUI 传捕获并复验的完整 ID（`list -a --no-trunc`）；完整/短 ID/名称的真实兼容性待隔离环境验收（`docs/CLI-COMPATIBILITY.md`）。
- `RestartAsync(name)`：调 `wslc restart <name>`（wslc 2.9.12+ 新增 CLI 命令 #41435；运行中的重启、未运行的直接启动），非零退出抛 `InvalidOperationException`。**3.1.0 SDK 仍无 `Restart()` C# 投影**（有 `Container.Start` / `Stop`，无 restart），纯 CLI 桥接。UI 已接：容器页工具栏与详情面板的「重启」按钮（`RestartCommand`）。
- `DeleteContainerAsync(name)`：`wslc rm <name>`，非零退出抛异常。
- `WslcCli.DeleteImageAsync(reference)`：`wslc image rm <reference>`；`WslcSdkClient` 会先检查 SDK 会话镜像并按命名空间分流，见第 6 节。
- `GetLogsAsync(name)`：历史一次性兼容路径，`wslc logs <name>`，返回 stdout（非 `-f` 跟随）；旧 `IWslcClient` 实现未提供新日志能力时，`MainViewModel` 仍保留该路径兼容。
- **v1.8.0 日志能力（`IContainerLogsClient` / `WslcCli.Logs.cs` / `LogsViewModel` / `LogDrawerView`）**：
  - 历史 `wslc logs --since? --until? -n <N> <可信 ID>`：默认 500 行、上限 5000 行；`ProcessStartInfo.ArgumentList` 结构化参数，并发读取原始字节 stdout/stderr，有状态 UTF-8/换行/不完整末行/单行 4096 字符截断；历史缓冲同时受限 5000 行 / 1,000,000 字符。旧 `GetLogsAsync` 保留不删。
  - 实时 `wslc logs -n <N> -f <可信 ID>`：`FollowContainerLogsAsync` 经有界通道（512 事件）背压；stdout 解码为日志行（**不虚构 stdout/stderr 来源标记**），stderr 仅作诊断（上限 16,384 字符）并在异常退出时展示；取消/主动停止/提前退出时 `Kill(entireProcessTree:true)` 并等待父进程退出、三个读取/退出任务结束。**不自动重连**；开始/重试会清空显示缓冲并重放最近 N 行+新增，避免重复历史；异常退出显示退出码+原因，用户手动重试。
  - `LogsViewModel`：状态机 `Idle/LoadingHistory/Ready/Starting/Following/Stopping/Stopped/Completed/Failed/TargetInvalid/VerificationFailed/Unsupported`；每次打开/加载/开始跟踪前及历史返回后通过 `ListContainersAsync` 按可信 ID 唯一匹配并校验名称、列表无不可用 ID；列表查询失败显示 VerificationFailed 而非不存在；同名重建/删除/ID 歧义停止并提示，不按名称回退；A/B 切换/关闭时旧代次输出与结果全部丢弃，旧任务回收后再启动新任务；独立取消源不占全局刷新锁。
  - 容量/批处理：显示缓冲 5000 行 / 1,000,000 字符；后台→UI 有界队列 2000 行 / 500,000 字符，满时丢最旧并累计 `QueueDroppedLineCount`；UI 合并刷新约 100ms/批，最多 250 行 / 128K 字符；`CapacityNotice` 明确丢弃条数、队列溢出与单行截断。暂停滚动/关闭自动滚动只暂停界面滚动，后台继续读取/缓冲；恢复不声称未丢数据。搜索只作用于当前缓冲；清空显示缓冲同时丢弃未显示队列，但不停止跟踪、不删除后端日志。
  - 隐私/生命周期：日志内容不写 AppLog/设置/模板/剪贴板/导出；`Dispose` 取消并最多等待日志任务/清理链 5 秒（正常回收时任务仅在进程退出后完成）；回收失败 fail-closed 禁用后续启动并提示重启。Fake 日志完全内存实现，支持历史/实时追加/完成/失败/取消与 `WSLCUI_FAKE_LOG_*` 钩子，不启动真实 `wslc`。
- **v1.9.0 诊断能力（`IContainerDiagnosticsClient` / `ContainerInspectParser` / `ContainerDiagnosticsViewModel` / `DetailPaneView` 诊断分区）**：
  - `Models/ContainerDiagnostics.cs` 定义与 UI 解耦的 `ContainerDiagnosticsState`（Idle/Loading/Success/Partial/NotConfigured/Unsupported/TargetInvalid/QueryFailed）、`ContainerHealthStatus`（Unavailable/NotConfigured/Starting/Healthy/Unhealthy/Unknown）、字段可用性、网络/端口摘要和白名单 `ContainerDiagnosticsSnapshot`。`ContainerDiagnosticsFormat` 提供安全显示文本；不持有原始 JSON。
  - `WslcCli.InspectContainerDetailsAsync` 执行一次 `wslc inspect <可信 ID> --format json`（`ArgumentList`），返回同时含 `Mounts` 与诊断投影的 `ContainerInspectSnapshot`；`MainViewModel` 选中容器只调用一次并回填旧挂载关联，避免 N+1。旧 `InspectContainerAsync` / `ParseContainerInspect` 保留；旧后端未实现 `IContainerDiagnosticsClient` 时诊断显示“后端不支持”，挂载旧路径仍可用。
  - 白名单解析：接受单对象/单元素数组、缺字段/null/错误类型/未知字段；坏字段只标 Invalid/Unavailable。除 2.9.9 真机夹具确认的 `Name`/`Mounts[]` 外，`State`/`RestartCount`/`Config.Image`/`Health`/`NetworkSettings`/`HostConfig` 等均为合成兼容夹具，**尚未真机验证**；不要把它们写成真实输出已验证。`Health.Log[].Output`、Env/Cmd/Args/Labels/Path/State.Error 不进入模型；诊断解析异常消息固定且不带原文片段。
  - 刷新/身份：`ContainerDiagnosticsViewModel` 捕获可信名称+ID，查询前后均通过 `ListContainersAsync` 复验并校验 inspect 自带 Id/Name；列表失败是 QueryFailed，删除/同名重建/歧义/名称变化是 TargetInvalid，不按名称回退。每次打开/刷新递增代次并取消旧 CTS；A/B 迟到结果与错误丢弃；刷新开始清空旧摘要并显示 Loading，失败保持清空；成功后记录 `CollectedAt`。主列表刷新仅在选中容器状态变化时自动刷新一次诊断；主动刷新按钮同时更新共享 Mounts。
  - 共享 Mounts：`MountsAvailable=true` 才替换并 loaded；缺失/无效/查询失败时保留旧 Mounts 列表但 `MountsLoaded=false`/`MountsFailed=true`（挂载页明确“若下方仍有条目，为上次读取结果，可能已过期”），卷反向映射计入未检查；诊断字段解析失败不会误删已有挂载，反之亦然。
  - UI：容器详情 `SelectorBar` 现为 5 分区（概览/诊断/资源/挂载/操作）；诊断区状态卡+采集时间、身份/状态、运行与健康、配置摘要、部分可用说明、排查建议（仅非零退出码/健康不健康时出现，明确不是已确认根因）、2×2 相关按钮（查看日志/浏览文件/查看挂载/查看概览）和隐私/验证范围说明；值列显式 `Grid.Column="1"` + `*` 列换行，亮暗主题与 380px 窄侧栏可用。只读，不自动重启/修复/重建/删除；不提供健康输出原文查看。
  - Fake/验证：`FakeWslcClient` 实现诊断接口，提供运行/停止/异常退出、健康/不健康/检查中、无健康检查、缺字段、部分失败、查询失败、不支持、目标替换等内存场景；钩子 `WSLCUI_FAKE_DIAGNOSTIC_SCENARIO` / `WSLCUI_FAKE_DIAGNOSTIC_DB_SCENARIO` / `WSLCUI_FAKE_DIAGNOSTIC_FAIL_ONCE` / `WSLCUI_FAKE_DIAGNOSTIC_UNSUPPORTED` / `WSLCUI_FAKE_DIAGNOSTIC_REPLACE_WEB` / `WSLCUI_FAKE_DIAGNOSTIC_DELAY_MS` 仅影响 Fake。`scripts/gui_acceptance_v190.py` 覆盖所有诊断状态、目标切换/替换、错误恢复、亮暗主题与窄窗口，截图 `docs/screenshots/v1.9.0/`（全部合成数据）；检查无新增 `wslc.exe` 与 AppLog 无合成敏感标记。真实 `wslc inspect` 新字段/完整 ID 未执行（无隔离授权，当前 0 容器）。
- **v2.0.0 发布准备（隔离验收工具 + 诊断回退 + 发布产物检查）**：
  - `scripts/verify-container-isolation.ps1` 已重写：默认拒绝写入（必须 `-ConfirmIsolatedEnvironment` + `-IsolationScope` + 已存在测试镜像 `-TestImage`）；唯一 `runId = v200-<8hex>`、资源名与标签 `wslcui.isolation.run=<runId>`；写前名称冲突检查；`create`/`run -d` 用 `--cidfile` 校验 64 位完整 ID 并经 `list`/`inspect` 复验；每次写操作前后复验；无可信 ID 不按名称删除；不 `prune`/不 `pull`/`push`/`image rm`；可选卷/网络/宿主目录/端口/exec/cp 仅在显式开关下使用；失败/超时清理、PASS/FAIL/SKIP/NOT RUN 分类、非零退出、人工恢复信息；报告不含环境变量值/凭据/完整 inspect/真实日志。安全边界与手动恢复见 `docs/ACCEPTANCE-v2.0.0.md`。
  - 工具测试：`scripts/tests/fake_wslc/FakeWslc.cs` + `scripts/tests/test_verify_container_isolation.py`（17 项 Fake wslc 测试全部通过，不接触真实资源）；运行命令 `python -m unittest discover -s scripts/tests -p "test_*.py" -v`。
  - `ContainerInspectParser` 新增顶层 `Ports` 回退与 `HostConfig.Healthcheck` 回退（依据 wslc 3.1.0.0 二进制静态字段名线索，**非真实容器证据**；2 个合成测试；单测 1148 → 1150）。
  - 版本 `src/wslcUI/wslcUI.csproj` = `2.0.0`；自包含 publish 同步 17 个 XBF + 2,272,408 字节合并 PRI；本地已生成 `bin/installer/wslcUI-2.0.0-setup.exe`（64,628,844 bytes，未签名、未上传）；exe/安装包版本核对通过；功能分支与 `main` 已推送 origin（合并提交 `bcb9f9c`）；未打 tag/未建 PR/Release。真实后端/真实 GUI/安装升级卸载 **NOT RUN**，详见 `docs/RELEASE-READINESS-v2.0.0.md`。
- **为什么不用 SDK**：**3.1.0 的 C# 投影仍然没有 `Session.GetContainers()`**（全量列举，见 [Known Gaps](https://wsl.dev/api-reference/csharp/known-gaps/)）。但更根本的原因是**命名空间隔离**（见第 6 节）：SDK `Session` 用的是自己的存储路径（`%LOCALAPPDATA%\wslcUI\session`），与 `wslc` CLI 的 WSL2 命名空间互不可见 —— 本 UI 管理的是 CLI 命名空间的容器，SDK 的 `Session.OpenContainer` 只能打开 SDK 自己 `CreateContainer` 的容器。因此 **3.1.0 新增的 `OpenContainer` / `Inspect` / `ConnectNetwork` 等投影对本仓库目前不可用**，CLI 桥接不是"临时凑合"，而是唯一正确路径。这是对"API 优先"原则的务实例外，已在 `WslcSdkClient.cs` 顶部注释标明。

**网络 / 卷（network / volume）—— 已实现，整组走 `wslc` CLI 桥接（`WslcCli.cs`）：**

- 3.0.3 时代 C# 投影**完全没有** network / volume 资源类型，因此这组与容器列举/启停一样属于"SDK 无投影 → CLI 桥接"的路径。
  ⚠️ **3.1.0 已补上这块投影**：`Session.GetNetworks()` / `CreateNetwork(NetworkSettings)` / `DeleteNetwork(nameOrId)`、
  `Container.ConnectNetwork(ContainerNetwork)` / `DisconnectNetwork(nameOrId)`、`Session.CreateVhdVolume` / `DeleteVhdVolume`，
  类型 `NetworkInfo`（`Id/Name/Driver/CreatedTimestamp/Flags/IPv4(6)Subnet/IPv4(6)SubnetPrefixLength/IPv4(6)Gateway`）、
  `NetworkSettings`（`Name/Flags/Subnet/SubnetPrefixLength/Gateway`）、`ContainerNetwork`（`Name/Aliases/IPv4Address/IPv6Address`）、
  枚举 `NetworkFlags`（`None/EnableIPv4/EnableIPv6/Internal`）。**本仓库不切换**——受**命名空间隔离**限制：这些
  `Session.GetNetworks()` 返回的是 SDK 会话自己的网络，`wslc network ls` 看不到、也不对应（同容器/镜像结论，见第 6 节）。
  另：`NetworkInfo` 与 `wslcUI.Models.NetworkInfo` **撞名**，`WslcSdkClient.cs` 已用别名 `UiNetworkInfo` 隔离（升包时必须保留）。
- `ListNetworksAsync`：`wslc network ls`（走**表格解析**，非 JSON：表头 `NETWORK ID | NAME | DRIVER | SCOPE` 取 NAME/DRIVER/SCOPE）。
- `CreateNetworkAsync(name)`：`wslc network create <name>`，空名抛 `ArgumentException`，非零退出抛 `InvalidOperationException`。
- `RemoveNetworkAsync(name)`：`wslc network remove <name>`，非零退出抛异常。
- `ListVolumesAsync`：`wslc volume ls --format json`（**必须走 JSON**，无表格回退：Mountpoint 列只在 JSON 里存在）。
- `CreateVolumeAsync(name)`：`wslc volume create <name>`，空名抛 `ArgumentException`，非零退出抛异常。
- `RemoveVolumeAsync(name)`：`wslc volume remove <name>`，非零退出抛异常。
- 解析器已在真实 wslc 上联调（verify V2.1~V2.5，2026-09-10 复验 PASS），并有夹具驱动的回归测试：`tests/wslcUI.Tests/Services/TableParserTests.cs`（真机输出原文 + 构造对齐行，覆盖列宽推导 / 中英文表头 / 短行补空 / 末列溢出折叠 / 缺列降级 / 大小写敏感）。
- UI 已接：MainWindow 用 `NavigationView` 三栏布局（侧栏 220px 容器/镜像/网络/卷/分隔/统计/构建 / 内容 `*` / 详情面板 340px 可关），网络页与卷页各含"名称输入框 + 创建 + 删除"面板，绑定 `NewNetworkName`/`NewVolumeName` 与对应命令。

**资源监控 stats —— 已实现，走 `wslc` CLI 桥接（`WslcCli.cs`）：**

- 3.0.3 / 3.1.0 的 C# 投影**没有** stats / 资源监控端点（SDK 对象模型 `WslcService`/`Session`/`Container`/`Process` 均无对应成员），因此与容器列举/启停、网络/卷同属"SDK 无投影 → CLI 桥接"路径。
- ⚠️ **必须带 `-a`**（2026-10-02 实测修正的存量 bug）：`wslc stats` **不带参数时只返回一个容器**（最近的那个），统计页此前因此永远只显示 1 行。`stats -a` 才返回全部容器（含已停止的，其值为真实的 `0B`/`0.00%`，不是解析失败）。
  另注：位置参数只认**容器名**；短 ID 与完整 ID 都报 `WSLC_E_CONTAINER_NOT_FOUND`。
- `GetStatsAsync`：`wslc stats -a` + `ParseStats`（**表格路径**，给人看的字符串）。wslc 默认就是一次性快照，**不接受** docker 的 `--no-stream` 标志（报"选项名称未被识别"）。
  `WslcCli.RunAsync` 取消时会尽力终止进程树并等待回收；系统拒绝终止时不能保证立即结束。stats 也**不**进主 `RefreshCommand` 而是独立的 `RefreshStatsCommand`，避免任何潜在卡顿波及主刷新。
- `GetStatsSnapshotAsync`：`wslc stats -a --format json` + `ParseStatsJson`（**JSON 路径**，只为拿可计算的数值）。形态是 **NDJSON：一行一个容器** —— 单容器时看起来像"单对象"，这正是本仓库早期误判"stats 是单对象"、进而全盘弃用 JSON 的原因。数组包裹形态一并兼容；坏行只丢该行。数值解析失败时 `StatInfo.HasNumbers=false`，曲线上**跳过**该点而不是画成 0。
- `ParseStats`：表格优先，按表头推导列宽解析；列名定位而非硬编码下标，新增列只需补一个 `Idx(...)`。
- **实时曲线（2026-10-02）**：stats 不流式，所以曲线靠**轮询自己攒历史**。`DispatcherQueueTimer` 每 3 秒调一次 `GetStatsSnapshotAsync`；历史桶除名称外还核验可信 ID 身份，重建或歧义时清除/丢弃，每桶上限 `MaxSamples=60`（超出丢最旧）。`Services/SparklineGeometry.cs` 把采样值折成纯坐标；`StatsSamplingViewModel` 发布无 UI 对象的 `SparklineData` 快照，视图 `x:Bind` 再转换为 `PointCollection`。附着视图时必须在 UI 线程发布属性通知，绑定不会自动跨线程派发。
  两条曲线（CPU / 内存）**各自独立成图**：都按本批最大值自动缩放，叠在一张图里会诱使人跨曲线比高度。因此峰值数字写进 `SparkSummary` 文案，读图不会误判。
  离开统计页自动 `StopSampling()` —— 后台每 3 秒起一个 wslc 进程没有意义。构造 `DispatcherQueueTimer` 前先取 `DispatcherQueue.GetForCurrentThread()`，拿不到就明确报错而不是假装在采样。
- UI 已接：MainWindow 的 `NavigationView` "统计" 页：搜索 + 「刷新快照」按钮 + 「开始/停止采样」按钮 + 4 个指标卡（运行中 / 已停止或异常 / 快照数 / 镜像网络卷）+ 列表（容器 / CPU% / 内存·限制 / 内存% / 网络 I/O / 块 I/O / PID）；详情面板含 CPU / 内存两张 sparkline。绑定 `Stats` / `RefreshStatsCommand` / `ToggleSamplingCommand`。

**容器内文件浏览 —— 已实现（独立窗口，`ContainerFilesWindow`，2026-10-02）**

- 对标 Docker Desktop 的 Container File Explorer 的**子集**：浏览 / 上传 / 下载 / 删除，**不含在线编辑**。
- 独立窗口而不是嵌进主窗口：文件浏览有自己的导航状态与生命周期，塞进三栏布局会把"选中容器"和"选中文件"两套选择纠缠在一起（同 `TerminalWindow` 的理由）。
- 列目录：`wslc exec <ctr> ls -la <path>` → `WslcCli.ParseDirectoryListing`（纯函数）。解析用 `Split(separators, 9, RemoveEmptyEntries)` 而非正则：前 8 列都是无空格单 token，第 9 段就是文件名整体（**保留内部空格**）。三重校验（恰好 9 段 + 首段是权限串 + 第 5 段是数字）把 `total 16`、错误行、空行全挡掉。
  真机夹具见 `tests/wslcUI.Tests/Services/DirectoryListingTests.cs`（含 `total` 首行、`Mar 24  2026` 年月替代时刻、`link1 -> /etc/hostname`、含空格文件名四种形态）。
- ⚠️ **`wslc container cp` 与 docker 语义不同**（实测 2026-10-02，**改这块前必读**）：
  | 写法 | 结果 |
  |------|------|
  | `cp <ctr>:/etc/hostname ./x.txt` | ✅ 容器 → 宿主，目标可不存在 |
  | `cp ./a.txt <ctr>:/tmp/a.txt`（目标不存在） | ❌ `ERROR_PATH_NOT_FOUND` |
  | `cp ./a.txt <ctr>:/tmp/a.txt`（目标已存在） | ❌ `E_FAIL`「extraction point is not a directory」 |
  | `cp ./a.txt <ctr>:/tmp/`（已存在的目录） | ✅ 落在 `/tmp/a.txt` |
  | `cp - <ctr>:/tmp/x.txt`（stdin 形态） | ❌ 同样 `ERROR_PATH_NOT_FOUND` |
  即上传**必须有已存在的目标目录**且**不能指定目标文件名**。因此 UI 只提供「上传到当前目录」，`CopyToContainerAsync` 的第三参是**目录**（末尾斜杠由方法补齐）。
- 仅对**运行中**容器可用（`exec` 需要容器在跑），按钮与「附加到容器」共用 `CanAttachContainer` 守门。
- 对话框与文件选择器都**必须挂本窗口**：unpackaged WinUI 3 里 ContentDialog 不设 XamlRoot 会直接抛，FileOpenPicker/FileSavePicker 不 `InitializeWithWindow` 也是。**不能用 `DialogService`** —— 它取的是 `App.MainWindow` 的 XamlRoot，会弹到主窗口上。改由窗口构造时注入 `ConfirmAsync` 回调。
- 纯路径函数（`ParentOf` / `Combine` / `NormalizeInputPath`）是 `internal static`，24 例单测见 `tests/wslcUI.Tests/ViewModels/ContainerFilesPathTests.cs`。
- 文件窗口使用主窗口传入的 `IWslcClient` 和身份租约；异步边界复验容器身份，CLI 是否接受 ID 作为 exec/cp 目标仍需隔离实测。

**镜像构建 build —— 已实现，走 `wslc` CLI 桥接（`WslcCli.cs`）：**

- 3.0.3 / 3.1.0 SDK **没有** Dockerfile 构建的投影（只有运行期 `CreateContainer`）；镜像构建走 `wslc build -t <tag> <context>`（从目录里的 `Dockerfile`/`Containerfile` 构建）。
- `BuildImageAsync(contextDir, tag, progress)`：`wslc build -t <tag> "<contextDir>"`，并发读取 stdout/stderr，分块解析并有界回传构建日志，非零退出抛 `InvalidOperationException`。空标签抛 `ArgumentException`；目录 / Dockerfile 缺失抛 `DirectoryNotFoundException`/`FileNotFoundException`。
- UI 已接：MainWindow 的 `NavigationView` "构建" 页，含"上下文目录输入框 + 浏览(FolderPicker) + 标签输入框 + 构建按钮 + 只读滚动日志"，绑定 `BuildContext`/`PickBuildContextCommand`/`BuildTag`/`BuildImageCommand`/`BuildOutput`。`FolderPicker` 经 `InitializeWithWindow` 挂到 MainWindow 句柄（`MainViewModel.OwnerHandle`，由 `MainWindow` 构造时设置）。

**维护页（磁盘占用 + 一键清理）—— 已实现，走 `wslc` CLI 桥接（2026-10-02）：**

- 定位：对标 Docker Desktop 的 Disk usage 面板 + 「Clean up」按钮。**这是 wslc 侧数据受限最明显的一块，不要过度承诺**：
  - `wslc` **没有** `system df` 之类的总占用命令（实测 `wslc system df` → 「无法识别的命令」）。
  - 只有镜像有可用大小（`wslc images` 的 `SIZE` 列）；`wslc volume list --format json` 的 `Size` 恒为 **`"N/A"`**；容器大小只在 `wslc list -a --size` 里以 `0B (虚拟 451MB)` 这种混合形态出现，解析脆弱、**刻意不采**。
  - 所以卡片只给「镜像总占用」，容器/卷显示**数量**而非体积。若某个 SIZE 解析失败，合计前缀加 **`≥`** 明示是下界（不许静默当 0）。
- `Services/SizeParser.cs`：`size 字符串 ⇄ 字节数` 纯函数（`TryParseBytes` / `Format`），`internal static`，32 例单测见 `tests/wslcUI.Tests/Services/SizeParserTests.cs`。容忍无空格（真机 `451MB`）与带空格（`187 MB`）两种形态、大小写不敏感、接受 `KiB/MiB` 写法；**不可识别时返回 `false` 而不是 0**。
- `IWslcClient` 新增 4 个 prune 方法：`PruneContainersAsync` / `PruneImagesAsync(bool all)` / `PruneNetworksAsync` / `PruneVolumesAsync`。全部桥接 CLI，**一律带 `-f`** —— wslc 自 2.9.12 起 prune 默认弹交互式确认，不加 `-f` 会让子进程永久等 stdin（我们不给它 stdin），UI 就卡在"清理中"。
- **返回值是 CLI 原始 stdout，UI 原样展示、不做解析**：回收量文案（`Total reclaimed space: …`）随版本与语言变化，解析必然漂移；原样透传永不过期。输出区**最新一条在最上面**（不滚动也能看到本次结果）。
- UI：`MainWindow` 「维护」页 = 4 张占用卡片 + 5 条清理命令（容器 / 悬空镜像 / 全部未用镜像 / 网络 / 卷）+ CLI 原始输出区。所有破坏性操作都过 `IDialogService.ConfirmAsync`，高风险的（全部未用镜像、卷）文案里带 ⚠ 并写清后果。
- **命名空间限制**：prune 只作用于 **CLI 命名空间**（wslc 会话的 dockerd），碰不到 `WslcSdkClient` 自己 storagePath 下的 SDK session 资源 —— 与容器列举同源限制，已在 `WslcSdkClient.cs` 注释标明。

**交互式终端 exec/attach —— 已实现（ConPTY + XTerm.NET cell 渲染）**

- 走 `wslc exec -it <id> /bin/sh`，但**不是**普通管道：用 Windows Pseudoconsole（ConPTY）P/Invoke 封装（`Services/ConPty.cs`，零外部 NuGet 依赖）给容器 shell 一个**真 TTY**，使行编辑 / 颜色 / 全屏程序正常；ID 参数的真实后端兼容性仍待验证。
- **渲染（R3，2026-09-01）**：`TerminalWindow` 是独立窗口（容器页"终端"按钮 / 行双击打开，经 `ProbeHealth` 预检兜底）；PTY 字节流 → UI 线程 → `XTerm.Terminal.Write`（nuget `XTerm.NET` 1.1.2，MIT，headless），`Terminal/TerminalView.cs` 订阅 `BufferChanged` 把 cell 矩阵渲染为行级 TextBlock（连续同属性合并 run，256 色/真彩色/bold/inverse/CJK 双宽）。**Resize 三级联动**：窗口 SizeChanged → `Terminal.Resize` → `PseudoConsole.Resize`。选型依据见 `docs/TERMINAL-RENDER-DECISION.md`（双盲 spike：自研原型踩中 VT100 延迟换行坑 vs XTerm.NET 4/4 真实流零修改）。R1 的 `VtStripper`+RichTextBlock 路径已退位（保留在 `Services/VtStripper.cs` 作回退种子）。
- ⚠️ **本机（Win11 26200.9278 insider）存在机器级 ConPTY attach 故障**：任何 PTY 子进程 `0xC0000142` 启动即死（三重实验定责系统，与 wslcUI 无关）。产品侧 `PseudoConsole.ProbeHealth()`（cmd /c exit 0 探测，5 分钟缓存）在开窗前拦截并弹诊断。Windows 更新后以 `dotnet run --project tools/wslcUI.Verify -p:Platform=x64 -c Debug -- --read-only` 复验（预检行恢复 + V5-V7 PASS 即闭环）。
- ✅ **P/Invoke 自检史**：2026-07-20 对照官方 ConptyExample 修正 STARTUPINFOW 结构错位与 `ref IntPtr`；2026-08-31 真机验证抓到致命 bug——`UpdateProcThreadAttribute` 的 `lpValue` 直接传了 `_hPC` 值（应为指向 HPCON 的指针，`AllocHGlobal`+`WriteIntPtr` 构造），此前 PTY 属性从未生效、子进程一直继承父控制台（commit `aa35cac`）。

**路线图（剩余可选增强）**：

- ~~完整 VT 终端渲染~~ ✅ 已完成（R1 SGR → R2 选型 → R3 XTerm.NET cell 渲染，见 `docs/TERMINAL-RENDER-DECISION.md`）；视觉真机验收待本机 ConPTY 故障修复（见上）。
- 镜像自动构建改为 SDK 的 `<WslcImage>` MSBuild 集成（CI 打包用，适合把 wslcUI 自身打包成镜像）。
- ~~真键盘事件转发~~ ✅ 已完成（R4）：`TerminalInputMapper`（纯函数可单测）+ `TerminalView` 聚焦/KeyDown/CharacterReceived/粘贴（Shift+Insert、Ctrl+Shift+V）→ `InputData` 事件 → PTY stdin；InputBox 已收起（仅 PTY 启动失败时作错误横幅）。注意：WinRT 的 Alt 是 `VirtualKeyModifiers.Menu`；`Key` 枚举无字母键，Ctrl/Alt+字母由映射器自合成。
- ~~attach 到已运行进程~~ ✅ 已实现：UI 现以捕获并复验的 ID 构造 `wslc attach <id>`；此前名称参数路径曾联调，ID 参数仍待隔离实测。`TerminalWindow` 加 `Mode { Exec, Attach }` 枚举 + `BuildCommand(exe, container, mode)`（`internal static`、有单测）→ Exec 拼 `exec -it /bin/sh`、Attach 拼 `attach`（无 -it 无 shell：目标是容器内现有 PID 1 / 前台进程）。`CanAttachContainer` = 选中且 Running（停掉的容器无前台进程可附加，按钮自动隐藏）；`MainWindow.xaml` 容器详情 StackPanel 加 "附加到容器" 按钮（仅 Running 时可见），`Attach_Click` 复用 `EnsureConPtyHealthyAsync` 预检。启动失败时 InputBox 横幅给差异化建议。视觉验收仍待 P1a。
- ~~容器详情面板关联数据卷~~ ✅ 已完成（`InspectContainerAsync`）：`wslc inspect <id> --format json` → `Mounts[]` → `ContainerMount`（Name / Destination / Source / Type / ReadWrite → `Display` 串 "src → dest"），详情区分读取中、失败和无挂载。按需拉取而非 N+1 入 Refresh，并在回填前复验实例身份和请求代次；短 ID 的真实后端兼容性尚未验证。

## 6. 关键约束与坑

- **v1.6.0 方案 A（不要退回旧行为）**：普通用户默认拉取走 CLI 默认会话（`wslc pull`），持久化容器创建/运行走 CLI（`wslc create` / `wslc run -d`），**不得复用 `RunAndCaptureAsync` 的执行后自动删除容器逻辑**；SDK 保留 `Session.GetImages()`、SDK 镜像删除和一次性 `RunAndCaptureAsync`。镜像**来源显式分离**，禁止按短 ID 合并/去重，禁止把 SDK 同名镜像当 CLI 镜像运行/推送/标签。`ImageSourceKind=Unknown` 仅兼容旧测试对象，真实后端必须填写来源。SDK/CLI 查询失败不得当作资源不存在；`ListImagesDetailedAsync` 单来源失败保留另一来源并警告。来源感知镜像删除/推送/标签先复验完整身份，SDK 独有镜像禁用并提供显式确认的“在默认会话重新拉取”。
- **容器创建窗口（v1.6.0）**：`ContainerCreateWindow.xaml(.cs)` + `ContainerCreateViewModel`；入口在容器页工具栏/空态、镜像页/详情、构建成功后；5 个配置页 + 命令预览；参数校验/命令构建在 `Services/ContainerOptionsValidator.cs` / `ContainerCommandBuilder.cs` / `ContainerCommandPreview.cs`。预览只展示/复制，执行只用 `ContainerCommandPlan.Arguments` + `ArgumentList`。敏感环境变量只在窗口内存，预览/日志脱敏；不得自动保存值到设置。提交占用主壳 `TryBeginCreateOperation` 全局锁，取消调用 `CancelCreateOperation`，完成后 `RefreshAfterContainerCreationAsync` 刷新资源并按可信 ID 定位；刷新失败不得改判创建失败，事件刷新与主动刷新共享互斥。环境变量/参数/标签多行输入需归一化 `\r\n` 与 WinUI 单 `\r`。
- **容器配置模板（v1.7.0，不要回退安全策略）**：`Models/ContainerTemplate.cs` + `Services/ContainerTemplateStore.cs`（`%LOCALAPPDATA%\wslcUI\templates`，`WSLCUI_TEMPLATES_DIR` 可覆盖，单模板单 JSON、临时文件+Flush(true)+Move 原子写、损坏/未知版本跳过且不覆盖、`[JsonExtensionData]` 保留未知字段、schemaVersion 迁移）+ `ContainerTemplateImageResolver.cs`（仅按当前 CLI 镜像完整 ID/摘要严格复验，查询失败≠不存在，短 ID 碰撞不匹配，镜像替换/仅 SDK 来源/歧义均要求重新选择）+ `ContainerTemplateNameValidator.cs`。**环境变量只存键名与敏感标记，值永不落盘**，加载后必须重新输入或显式“使用空值”；**命令/参数/Entrypoint/标签/健康检查配置默认不保存**，仅保存时逐次勾选才写入。预览始终隐藏全部环境变量值；自由文本默认以 `••••••` 隐藏，需显式勾选才显示。加载模板先刷新资源、要求“确认模板配置”，有未保存输入时先确认“替换当前表单”或取消；不自动创建，旧模板 ID 不作为授权，创建前后端仍严格复验。
- **容器日志（v1.8.0，不要回退边界）**：日志内容属于可能含密码/业务数据的敏感数据，**绝不写入 AppLog/设置/模板/剪贴板/导出或自动截图**；Fake GUI 验收只用合成日志并校验应用诊断日志无合成日志内容。`wslc logs` 不提供可靠逐行来源，UI 不标注 stdout/stderr；stderr 仅作诊断。禁止通过 shell 拼命令（`ArgumentList` 逐参数）。禁止把“暂停自动滚动/关闭自动滚动”实现成停止跟踪或停止读取；禁止静默自动重连（避免重复/漏行却冒充连续）；重试必须显式点击并重置缓冲。禁止按名称回退；列表查询失败≠资源不存在；旧代次 A 的迟到行/错误/结束事件不得污染 B。单条日志和总缓冲/队列/批处理必须有界；高吞吐时丢最旧并提示。`LogsViewModel` 的取消/回收必须等待后台日志任务，`Dispose` 也不得遗留未回收日志进程。
- **容器诊断（v1.9.0，不要回退隐私/只读边界）**：诊断解析必须是白名单，**不读取/不展示/不落盘** Env、Cmd、Args、Labels、Path、`State.Error`、`Health.Log[].Output` 与原始 JSON；健康输出无原文查看功能，只显示退出码/时间/连续失败次数等安全摘要。异常/失败消息不得拼原始 inspect 输出、stderr 或后端异常原文，不写 AppLog。bind 宿主 Source 路径在诊断摘要中隐藏（旧挂载页保留原有 Source 兼容行为）。不要用列表旧值冒充 inspect 实时结果；缺失/错误类型/未知字段不得猜测数值或状态，不得崩溃。刷新/切换/删除/重建必须前后复验可信 ID 与代次，旧结果/错误不得回填；刷新开始/失败后不得继续把旧摘要当当前有效。共享 inspect 的 Mounts 解析失败不得误删已有挂载，诊断字段失败不得抹掉已解析挂载。诊断只读，不自动重启/修复/重建/删除；排查建议必须标注为方向而非已确认根因。真实诊断字段除 `Name`/`Mounts[]` 历史真机夹具外尚未验证，不要用 Fake/单测冒充真机输出。v2.0.0 的顶层 `Ports` / `HostConfig.Healthcheck` 回退仅来自二进制静态字段名线索 + 合成测试，真实结构仍待授权隔离环境核实。
- **隔离验收脚本（v2.0.0，不要放宽边界）**：`scripts/verify-container-isolation.ps1` 默认拒绝写入；不得移除 `-ConfirmIsolatedEnvironment`/`-IsolationScope`/`-TestImage` 校验；不得加入 `prune`/`pull`/`push`/`image rm`；不得按名称盲删或跳过写前/写后身份复验；报告不得写环境变量值、凭据、完整 inspect 原文、stderr/stdout 原文或日志内容；删除临时目录前必须校验系统临时目录边界与本轮 `runId` 叶子名，绝不递归删除 `-ReportDir` 或用户任意目录。工具改动必须跑 Fake 测试 `python -m unittest discover -s scripts/tests -p "test_*.py" -v`。真实验收需用户明确授权隔离环境；未授权时保持 NOT RUN 并在报告写明阻塞。
- **Fake 隔离 GUI 验收**：`WSLCUI_BACKEND=fake` 切换内存状态化 `FakeWslcClient`，同时跳过真实 `wslc events` 流并在 `ContainerActions` 禁用真实终端/附加/文件浏览；`WSLCUI_SETTINGS_PATH` / `WSLCUI_LOG_DIR` / `WSLCUI_TEMPLATES_DIR` 隔离设置/日志/模板；验收钩子环境变量（`WSLCUI_FAKE_FAIL_NEXT_CREATE` / `WSLCUI_FAKE_CREATE_DELAY_MS` / `WSLCUI_FAKE_CREATE_SURVIVES_CANCEL` / `WSLCUI_FAKE_EMPTY` / `WSLCUI_FAKE_LOG_AUTOPLAY` / `WSLCUI_FAKE_LOG_INTERVAL_MS` / `WSLCUI_FAKE_LOG_MAX_LINES` / `WSLCUI_FAKE_LOG_SEED_LINES` / `WSLCUI_FAKE_LOG_EMPTY` / `WSLCUI_FAKE_LOG_FAIL_FOLLOW` / `WSLCUI_FAKE_DIAGNOSTIC_SCENARIO` / `WSLCUI_FAKE_DIAGNOSTIC_DB_SCENARIO` / `WSLCUI_FAKE_DIAGNOSTIC_FAIL_ONCE` / `WSLCUI_FAKE_DIAGNOSTIC_UNSUPPORTED` / `WSLCUI_FAKE_DIAGNOSTIC_REPLACE_WEB` / `WSLCUI_FAKE_DIAGNOSTIC_DELAY_MS`）仅影响 Fake。`scripts/gui_acceptance_v190.py` 覆盖诊断各状态、目标切换/替换、错误恢复、亮暗主题、窄窗口与日志/挂载入口（合成数据、隔离设置/日志/模板，并检查无新增 `wslc.exe` 与 AppLog 无合成敏感标记）；`scripts/gui_acceptance_v180.py` 覆盖日志历史/追加/搜索/暂停滚动/停止/切换/清空/错误/空状态/亮暗主题与窄窗口；`scripts/gui_acceptance_v170.py` 覆盖模板保存/加载/创建/重命名/删除、亮暗主题与窄窗口；`scripts/gui_acceptance_v160.py` 保留并适配预览脱敏。真实验收须用户授权隔离环境；`scripts/verify-container-isolation.ps1` 默认拒绝运行。
- **API 优先，但容器列举/启停/删除/日志/inspect + 网络/卷整套 CRUD + 资源监控 stats + 镜像构建 + 交互式终端(exec / attach) 是已知 SDK 缺口，已用 CLI 桥接（不是"封装 CLI 一切"）**：除 v1.6.0 方案 A 明确统一到 CLI 默认会话的默认拉取与持久化创建/运行外，SDK 仍负责 Session 镜像查询/删除与一次性执行；容器列举/`start`/`stop`/`rm`/`logs`/`inspect`、`network`/`volume` 全部子命令、`stats`、`build -t`、`exec -it` / `attach` 走 CLI。不要为其他本可用 SDK 的操作也加 CLI 封装。
- **CLI 必然支持所有已桥接的子命令**（`wslc list/start/stop/restart/rm/logs/inspect`、`image rm`、`network`/`volume` 全套、`stats`、`build`、`exec -it`、`attach`）。CLI 是原生事实来源、永远先于 SDK；滞后的只是 `Microsoft.WSL.Containers` SDK 投影（3.1.0 仍缺容器列举 / stats / logs / build，且新投影受命名空间隔离限制）。**不要再把"子命令是否存在"列为风险** —— 联调时只需核对输出**列格式**，退出码语义（非零抛异常）已就位。
- **`--format json` 的形态在 3.0.4 已统一（2026-10-27 实测）**：`list -a` / `images` / `network ls` / `volume ls` / `stats -a` **全部是 NDJSON**（一行一个对象，字段完整，含 `CreatedAt` / `Size` / `Mountpoint` 等表格里没有的列）。历史包袱：2.9.9 时代 list/images/stats 是单对象、network 是 NDJSON，早期"JSON 优先回退表格"的代码因此在真实环境静默返回空列表 —— 现在这个障碍**已消失**，但仓库**仍统一走按表头推导列宽的表格解析**（`WslcCli.SplitByColumns` / `ComputeColumnBoundaries` / `FindColumn`），因为全部单测夹具与 verify 探针都建立在表格形态上，重构收益不抵风险。**现存的 JSON 例外**：`volume ls --format json`（Mountpoint 只在 JSON 里）、`inspect <id> --format json`（Mounts 嵌套数组表格不可见）、`stats -a --format json`（实时曲线采样）。
- **wslc stats 不接受 docker 标志**：`--no-stream` / `-f` 之类都会报"选项名称未被识别"——wslc 默认就是一次性快照，**不要**在 stats 里传 `--no-stream`。
- **SDK 版本已锁定 `Microsoft.WSL.Containers` 3.1.0（2026-12-13 升包，对齐 wslc 3.1.0.0）**。nuget.org 发布序列 `2.9.3 / 2.9.9 / 3.0.1 / 3.0.3 / 3.0.5 / 3.1.0`（3.1.0 起 SDK 不再滞后于 runtime 补丁号）。**winmd 3.0.3 → 3.1.0 差异经字符串级比对为纯增量、无删除**（+40 个公开标识符，全部 network 相关 + `Container.Inspect` / `OpenContainer` 配套），全套质量门复跑通过（sln Debug 0/0、x64 Release 0/0、401 单测、verify 13 PASS / 0 FAIL / 4 NA）。
  ⚠️ **升 3.1.0 必踩的坑：类型撞名**。SDK 新增 `Microsoft.WSL.Containers.NetworkInfo`，与 `wslcUI.Models.NetworkInfo` 同名 → `WslcSdkClient.cs`（`using Microsoft.WSL.Containers;`）里 `ListNetworksAsync` 的返回类型被解析到 SDK 类型，报 **`CS0738` 不实现接口成员**，并连锁触发 `WMC0909`（Cannot resolve DataType）/ `WMC0001`（Unknown type 各种 View）/ `WMC9999`（Xaml Internal Error NRE）—— **这些 XAML 错误全是假象，根因只有 CS0738**。修法：加别名 `using UiNetworkInfo = wslcUI.Models.NetworkInfo;`（与既有的 `UiImageInfo` 同套路）。新增 SDK 包前先跑一次 `winmd` 字符串 diff，专挑 `NetworkInfo` / `VolumeInfo` / `ImageInfo` 这类会跟 `wslcUI.Models` 撞名的泛化名词。
  ⚠️ **3.0.4 CLI 的表头本地化（升级必读）**：`images` / `network ls` / `volume ls` 表头改为**中文**，且**与 `LC_ALL` / `LANG` 无关**（实测三种 locale 输出一致，不能靠切英文规避）：`存储库 / 标记 / 图像 ID / 已创建 / 大小`、`网络 ID / 名称 / 驱动程序 / 范围`、`驱动程序 / 卷名称`。`ParseImageList` / `ParseNetworkList` 已改**双语 caption**（先中文后英文回退）；`list -a` / `stats` 表头未变。**3.1.0 实测与之完全一致 —— 解析器零改动**（2026-12-13 verify 复验 13 PASS）。
  历史：wslc runtime 2.9.12 时代 NuGet 上 SDK 只有 2.9.3/2.9.9 → 版本偏移存在但 2.9.x 内 COM 向后兼容。**2026-09-29 WSL Containers GA（3.0.1）后 NuGet 同步发了 3.0.1 包**（列表 `2.9.3 / 2.9.9 / 3.0.1`）。**2.9.9 → 3.0.1 的 winmd 差异为纯增量、无删除**：`IProcessSettings.EnableStandardInput`（bool，对应官方 "Support STDIN through SDK"）+ `ErrorCode.ContainerDeleted`；本项目零引用二者，源兼容。升包后全套质量门复跑通过（sln Debug 0/0、x64 Release 0/0、135 单测、verify 9 PASS / 0 FAIL / 4 NA）。**后续可评估的 `EnableStandardInput`（已核实语义，勿高估）**：它是**进程级 stdin 开关**（默认 `false` → 进程 stdin 立即关闭，读到的永远是 EOF；置 `true` → stdin 变可写管道，经 `Process.GetInputStream()` 返回的 `IOutputStream` 写入；必须在 `Process.Start()` / `Session.CreateContainer()` 之前设置）。C 侧对应 `WSLC_PROCESS_FLAG_STDIN`。**它是管道不是 TTY**——无行编辑、`isatty()` 为假、无全屏、颜色不输出，因此**不能替代 `Services/ConPty.cs`**；P1a 长期不修时最多作为「降级终端」，且它是否绕开本机 ConPTY `0xC0000142` 故障**需实测**。CLI 侧兼容：`wslc list -a` 3.0.1 表头为 `容器 ID / 映像 / 命令 / 已创建 / 状态 / 端口 / 名称`（`名称`在行尾、`端口`在`状态`后），已被 `ParseContainerList` 按 caption 兼容；3.0.1 新增全局 `--session`、`system`（events/info/session）、`container cp`/`prune`/`restart`、`attach`、`export`/`import`、`save`/`load`、`tag`、`login`/`logout`/`registry`、`settings`，**仍无 `compose`**（官方列为最想要的待办，无时间表）。
- **已核对过的关键 SDK 成员名（2026-09-30 在 3.0.1 包上复验：升包后编译 0 错 0 警，签名未变；成员名最初对照 [C# API 参考](https://wsl.dev/api-reference/csharp/) 并用独立控制台项目对 2.9.9 包编译验证）**：`GetMissingComponents()` 返回 `IReadOnlyList<Component>`（判空用 `.Count == 0`，**不是** `ComponentFlags.None`）；`ProcessSettings.CommandLine`（**不是** `CmdLine`）；`Session.GetImages()` 返回 `IReadOnlyList<ImageInfo>`（`Name`/`Sha256`(IBuffer)/`Size`(ulong)/`CreatedTimestamp`）；`Container.Delete(DeleteContainerOption.None|Force)`；`Signal.SIGTERM`。`EnableAutoRemove` 官方示例未出现，已移除（改显式 `Delete`）。**⚠️ `InitProcess.OutputReceived`/`ErrorReceived` 回调参数是 `byte[]`（2.9.3/2.9.4 是 `IBuffer`）**：`WslcSdkClient.cs` 里的 `data.ToArray()` 写法两态兼容（`IBuffer` 走 WinRT 扩展、`byte[]` 走 LINQ），无需改；若日后清理可改为直接 `Encoding.UTF8.GetString(data)`。
- **⚠️ 命名空间隔离（2.9.9 实测结论，改代码前必读）**：SDK `Session`（storagePath，如 `%LOCALAPPDATA%\wslcUI\session`）与 `wslc` CLI（WSL2 rootfs / 默认会话）**互不可见**。实测：SDK 拉的镜像、建的容器，`wslc list -a` / `wslc images` 都看不到；反之 CLI 的容器 `Session.OpenContainer` 也打不开。因此：容器列举/启停/删除/日志的 CLI 桥接**不可**迁移到 SDK（UI 管理的是 CLI 命名空间容器）；`Session.OpenContainer(name, mode)` 只能操作 SDK 会话自己 `CreateContainer` 的容器（2.9.9 新增，已实测：可打开、`Stop(Signal, TimeSpan)`、`Delete(Force)` 可用，但 **Stop 后不能 Start**，抛 `InvalidOperationException`）。
- **2.9.9 SDK 相对 2.9.3 的新 API（反射 diff + 实测）**：`Session.OpenContainer(name, mode)`、`Session.DeleteImage(nameOrId)`、`PushImage(Async)`+`PushImageOptions`、`TagImage`+`TagImageOptions`、`ImportImage(Async)(path, name)`、`LoadImage(Async)(path)`、`CreateVhdVolume`/`DeleteVhdVolume`、`Authenticate(Uri,user,pass)`、事件 `Terminated`/`ProcessCrashed`。**其中只有镜像删除被 wslcUI 采用**：删除前检查未经合并的 SDK 原始列表及 CLI 严格表解析结果；引用在两侧合计唯一且与所选显示引用一致才分流，SDK 删除使用原始名称。大小写、默认标签和常见 Docker Hub 别名按潜在冲突保守判定。Tag/Push 仍走 CLI，也先检查两侧并拒绝 SDK 同引用（全标签推送检查整个 SDK 仓库）。未知表头、不可识别行或无法查询时拒绝变更，可能牺牲可用性；这仍不是端到端来源及 ID 绑定，查询与操作之间存在竞态。其余新 API 因命名空间分裂暂未接入。
- **CLI 解析器已联调并有回归保护**：`WslcCli` 各解析器（`ParseContainerList` / `ParseNetworkList` / `ParseVolumeListJson` / `ParseStats` / `ParseImageList`）的真机输出列格式已核对（verify V2.1~V2.5），且 `TableParserTests` 以真机输出原文为夹具做单元回归；`wslc start/stop <name>` 非零退出抛异常已就位。
- **`WslcCli` 的三条约定不要回退**：① `RunAsync` 必须**并发**排空 stdout/stderr（两个 `ReadToEndAsync` 先启动再 `Task.WhenAll`）——串行 `await` 会在子进程写满 stderr 管道缓冲（4 KB）时双向等待死锁；② `ExePath` 走三级解析（环境变量 `WSLCUI_WSLC_EXE` → `C:\Program Files\WSL\wslc.exe` → PATH 扫描），**不要改回硬编码常量**，否则 wslc 装在非默认位置时整组 CLI 桥接失效、且报错文案误导成「请先安装 WSL」。`BuildImageAsync` 与 `RunAsync` 共用 `EnsureExe()` 前置守卫；③ 进程创建点要注册取消时尽力终止进程树并做好回收；`using var proc` 只 Dispose 不 Kill。普通及流式命令应等待父进程退出并排空双流；系统拒绝终止、子进程逃逸或父进程已退出时，不能保证整棵树已终止。`wslc events` 永不自行退出，尤其不能漏掉取消清理。
- MainWindow 当前用 `IWslcClient`，切换 Fake/SDK 时 UI 代码不应改动。
- **⚠️ `wslc events` 永不退出（2026-10-02 实测，两个坑一起记）**：
  ① **带 `--since` 也不自行退出** —— 它只是「先补历史再继续挂在 stdout 等新事件」，
  `timeout` 杀它得到退出码 124。**绝不能 `ReadToEndAsync`**（永久挂死；本项目第一次跑
  verify 就因此挂了 3 分 44 秒）。历史回读用 `WslcCli.ListEventsAsync` 的
  「逐行异步读 + 空闲 400ms 即止」；长驻监听用 `EventStreamService`
  （`OutputDataReceived` + `BeginOutputReadLine`），首次激活后全局监听、切页不停止，用户显式停止或关闭窗口时 `Stop()`。
  ② `timeout N wslc events > file` **读到 0 行**（管道缓冲），同一命令用
  `OutputDataReceived` 逐行读立刻拿到数据 —— **这是 shell 管道问题，不是 wslc 缺陷**，
  别据此误判「事件流是坏的」。
- **⚠️ 事件行的 `value` 里含逗号**：`(image=nginx, maintainer=NGINX Docker Maintainers <docker-maint@nginx.com>, name=x)`
  —— 不能按逗号 split。`EventLineParser` 按「行首或逗号后紧跟的合法 `key=`」正则定位边界。
  另：时间戳是 **9 位纳秒**，`DateTimeOffset.Parse` 会静默截断到 100ns、
  `ParseExact("o")` 直接抛 —— 低 2 位另存 `SubTickNanoseconds` 参与 `SortKey` 全序比较。
- **⚠️ DataTemplate 内不能用 `ViewModel.` 前缀**：`x:Bind` 有 `x:DataType` 作用域，
  模板里写 `Visibility="{x:Bind conv:BoolConverters.ToVisibility(ViewModel.IsSelectMode)}"`
  会让 XAML 编译器报 **WMC9999「找不到 ErrorMessages 资源」**（错误信息被误报成资源问题，
  极具迷惑性）。行内要用 ViewModel 的东西，就把状态**放进模型**
  或改用 ListView 原生 `SelectionMode` + `SelectionChanged` 回调。
  同理 `CommandParameter="{x:Bind}"`（整体绑定）不受支持 —— 改用 `Click` 处理器 +
  `((FrameworkElement)sender).DataContext` 取行。
- **unpackaged 下打开外部程序用 `Process.Start` + `UseShellExecute=true`**，不要用 WinRT
  `Launcher.LaunchUri`（无包身份时默认处理器解析不可靠）。本项目
  `WindowsPackageType=None`，这是硬约束。
- **⚠️ UI 线程绝不能同步等 ContentDialog / FilePicker（2026-10-09 审计抓到两处死锁）**：
  `Program.Main` 装了 `DispatcherQueueSynchronizationContext`，`[RelayCommand]` 的 await 续体
  就在 UI 线程上；此时 `dialog.ShowAsync().GetAwaiter().GetResult()` 或
  `picker.PickSaveFileAsync()?.GetAwaiter().GetResult()` 是一边占着 UI 线程、一边等只有 UI
  线程 pumping 才能完成的对话框/选择器 → **整个窗口永久冻死，无异常、无日志，只能强杀进程**。
  命中过的两条路径：镜像仓库登录的密码框（`MainWindow.PromptPasswordDialog`，经
  `ViewModel.PromptPassword` 回调）、容器导出的保存框（`MainViewModel.PickSavePathAsync`，
  原名 `PickSavePath` 就是同步形态）。
  正确形态是异步一路 `await`，回调签名用 `Func<Task<string?>>`（参照
  `MainViewModel.PickBuildContextAsync`）。同理 `.Wait()` / `.Result` 也不许出现在命令链路上
  —— 唯一例外是 `Task.WhenAll` 之后读已完成任务的 `.Result`（`WslcCli.RunAsync` 就靠这个）。
- **⚠️ `TerminalView` 的 `BufferChanged` 回调必须 `InvalidateMeasure()`**：`Render()` 的调用点
  只有 `Loaded` 和 `MeasureOverride`，回调里只置 `_dirty` 就再没有第二次重绘 —— 终端停在开窗
  那一帧，直到用户拖动窗口尺寸才突然出内容。布局系统会合并同一渲染周期内的多次
  `InvalidateMeasure`，所以逐行 `BufferChanged` 不会放大开销，别为了"优化"把它去掉。
  这个坑藏得极深：终端视觉验收长期被本机 ConPTY 机器级故障挡住（verify V5~V7 记 NA），
  而单测只覆盖 XTerm.NET 的数据层、不碰这块 Panel。
- **⚠️ NTFS 目录索引的文件大小会滞后数秒（2026-12-17 AppLog 测试炸出的系统级坑）**：
  写入句柄仍打开时，`DirectoryInfo.GetFiles(pattern)` / `FindFirstFile` 一族返回的
  `Length` 可能是**滞后的旧值（甚至 0）**——目录索引的更新与 `WriteFile` 完成不是同步的，
  全量测试/杀软扫描的高 IO 负载下滞后会拉长。**任何「枚举拿长度」的逻辑都要改成
  打开句柄读 `stream.Length`**（`AppLog.ReadTail` / `GetLogFiles` 已照此修复，
  commit 前曾让 4 个单测在全量跑下必现假失败、单跑又消失，极具迷惑性）。
  另：`FileMode.Append` 会**先创建文件**，新文件会瞬间被 Defender 实时扫描短暂独占，
  追加打开需带退避重试（`AppLog.OpenWriterLocked`）。
- **系统日志 `Services/AppLog.cs`（2026-12-17 自 wslstack 移植）**：按天写
  `%LOCALAPPDATA%\wslcUI\logs\wslcUI-YYYYMMDD.log`，5MB 分卷、保留 14 天/30 文件、
  线程安全、异常全吞（`LastError` 留观测口）、`WSLCUI_LOG_DIR` 环境变量可覆盖目录（测试用）。
  记录范围刻意收窄：启动/关闭、未处理异常（App.xaml.cs 两处钩子）、CLI 失败
  （`MainViewModel.ShowError`）——不是行为审计。

## 7. 实现进度与剩余项

> 下方 1~6 是主功能的历史实现记录，不代表本轮改动均已完成真机验收。本机 ConPTY 故障仍待复验，ID 参数兼容及 GUI 验收状态以当前验证报告为准。

1. ✅ 容器全生命周期已实现：列表（`wslc list -a --no-trunc`）/ 启停 / 删除（`wslc rm`）/ 日志（`wslc logs`）走 CLI 桥接；v1.6.0 镜像来源分离（SDK + CLI 分别查询，不合并），默认拉取走 CLI，持久化创建/运行走 CLI + `--cidfile`；来源感知镜像删除/推送/标签。UI 已含镜像来源列、创建容器窗口及入口、镜像页/详情/构建页运行入口、日志抽屉。`start/stop/rm/logs/image rm` 退出码语义（非零抛异常）已就位，`list` 输出列格式已用真机原文固化为单测夹具；真实容器创建/持久化与完整 ID 目标仍待隔离验收（见 `docs/CLI-COMPATIBILITY.md`）。
2. ✅ `MainViewModel` 的 `Containers` / `Images` / `Networks` / `Volumes` / `Stats` 集合均已接真实数据，MVVM 链路（列表 + 选中启停/删除 + 详情面板 + 日志抽屉）已接通；`IWslcClient` 的 Fake / SDK 实现可一行切换（`App.xaml.cs`）。
3. ✅ network / volume CRUD 已实现，整组走 `wslc` CLI 桥接（同 `IWslcClient`）。真机联调已通过：`wslc network create/remove` 退出码 0/非零语义正常，`network ls` 表头 `NETWORK ID / NAME / DRIVER / SCOPE` 与代码期望一致（按列宽解析）；`volume ls` **走 `--format json`**（Mountpoint 列只在 JSON 里，无表格回退），解析器 `ParseVolumeListJson`。
4. ✅ 资源监控 stats 已实现，走 `wslc stats` CLI 桥接（`WslcCli.ParseStats` + 取消时尽力终止进程 + 独立 `RefreshStatsCommand`）。真机联调已通过：表头 `容器 ID / 名称 / CPU 百分比 / 最大用量/限制 / 内存百分比 / 网络 I/O / 块 I/O / PIDS` 8 列按列宽正确切片。**注意**：wslc 不接受 `--no-stream`，默认就是一次性快照。
5. ✅ 镜像构建 + 交互式终端均已实现（`wslc build -t` CLI 桥接 / `wslc exec -it` + ConPTY + XTerm.NET cell 渲染）。CLI 侧已真机验证（verify 工具 9/9，见 `tools/wslcUI.Verify`）；ConPTY 侧 lpValue bug 已修（`aa35cac`），**视觉验收卡在本机系统级 ConPTY 故障**（见第 5 节交互式终端段），待 Windows 更新后复验。
6. ~~attach 到已运行进程~~ ✅ 已完成（见第 5 节路线图）；~~错误码映射表~~ ✅ 官方码全集已核对入库（2026-09-04）：`WslcCli.ErrorHints` 现覆盖 wslcsdk.h 全部 15 个 `WSLC_E_*`（0x8004_0601..060F，经 docs.rs/wslc-sys 与 wsl.dev C# `Error` 枚举双重核对）+ 4 个 WinRT/COM 标准 HRESULT；**修正过一处码名 bug**（`WSLC_E_CONTAINER_RUNNING` → 官方名 `WSLC_E_CONTAINER_IS_RUNNING`，旧条目永不命中）。`TranslateCliError` 未命中码会 `Debug.WriteLine` 留痕——H2 之后的"随用随补"以此信号为准。`*_IN_USE` 三码官方清单未收录（惯例预置，真机观测后校正）；~~真键盘事件转发~~ ✅ 已完成（R4，见第 5 节）。
   历史遗留 P1a：本机 ConPTY 机器级故障仍待 Windows 更新后复验；本轮 GUI 与 ID 参数的验收状态另见实际验证报告，不以历史结论代替。
7. **v1.6.0（2026-12-22，版本 1.6.0）**：完成镜像来源/身份重构、CLI 默认拉取、独立参数模型/校验/命令构建、CLI `create`/`run -d`（`--cidfile`、结果分类/取消复核/不自动删除重试）、状态化 Fake、独立 `ContainerCreateWindow`（5 配置页/命令预览/脱敏/入口/创建后刷新定位）、测试增至 1029 项、Fake GUI 验收与自包含资源同步脚本。v1.5.1 修复及 v1.6.0 已通过 git233 PR #1 合并到 `main`；未打 tag/发版。**未做/待验收**：真实后端容器创建、持久化、完整/短 ID 命令矩阵与 Windows bind 路径等需隔离环境授权；本机 ConPTY 故障仍待复验。
8. **v1.7.0（版本 1.7.0，已合入 main 基线 80bd620，未发版）**：增加容器创建配置模板（保存/加载/查看/重命名/删除、替换当前表单与删除确认、环境变量值重新输入/显式空值确认）、独立模板存储与版本迁移/损坏隔离/原子写、敏感字段默认不落盘、预览环境变量与自由文本默认脱敏、模板镜像来源/完整身份复验与加载确认；修复结果不确定的取消/失败在刷新资源后可被解除提交锁的问题。单测增至 1052 项；Fake GUI 验收覆盖主流程、亮/暗主题与窄窗口，截图 `docs/screenshots/v1.7.0/`。**未做/待验收**：真实后端模板后创建与完整/短 ID 命令矩阵仍需明确授权和隔离环境，本轮只执行只读 Verify；未打 tag/发版。
9. **v1.8.0（版本 1.8.0，已合入 main 06b4f6b，未发版）**：功能提交 `b169a4e` 位于 `codex/v1.8.0-container-logs`（已推送 origin），在本地 `main` 以 `--no-ff` 合并为 `06b4f6b` 并推送 `origin/main`。新增 `IContainerLogsClient`、`WslcCli.Logs.cs`、`LogLineDecoder`、`LogBuffer`/`BoundedLogQueue`、`LogsViewModel`、`LogDrawerView`，扩展 Fake 日志历史/实时流与验收钩子；日志抽屉支持最近行数/历史、开始/停止/重试跟踪、当前缓冲搜索、自动滚动与暂停滚动、清空显示、目标/状态/容量/丢弃/截断提示。单测 1110 项全部通过（新增 58）；Debug/x64 Release 0 错误 0 警告；只读 Verify 11 PASS / 0 FAIL / 7 NA（ConPTY 仍 `0xC0000142`）；Fake GUI `scripts/gui_acceptance_v180.py` 五个场景通过，截图 `docs/screenshots/v1.8.0/`（合成日志）；自包含 publish 同步 17 XBF + 2,267,464 字节合并 PRI 并用发布 exe 跑通 Fake 主流程。**未做/待验收**：真实 `wslc logs`/`-f`（运行中/退出容器、完整 ID、`-n`/`--since`/`--until`、删除容器、高速 UTF-8 长行、UI 关闭后真实进程回收）未执行，需明确授权的隔离环境；未构建安装包、未打 tag、未发版、未推 GitHub。
10. **v1.9.0（版本 1.9.0，已合入 main `164e642`，未发版）**：从最新 `origin/main`（`08db991`，已包含 v1.8.0 `b169a4e`）创建独立分支 `codex/v1.9.0-container-diagnostics`，功能提交 `944a09a` 已推送 `origin/codex/v1.9.0-container-diagnostics`；在本地 `main` 以 `--no-ff` 合并为 `164e642` 并推送 `origin/main`。新增独立 `IContainerDiagnosticsClient`、`Models/ContainerDiagnostics.cs`、`ContainerInspectParser`、`ContainerDiagnosticsViewModel` 与详情第 5 分区「诊断」，共享一次 inspect 返回 Mounts + 白名单诊断投影；支持运行/停止/异常退出、健康/不健康/检查中、无健康检查、缺字段、部分可用、后端不支持、目标失效与查询失败，主动刷新/状态变化自动刷新、前后可信 ID 复验、A/B 迟到结果隔离、Mounts 部分失败保留旧列表并标记过期。隐私：Env/Cmd/Args/Labels/Path/State.Error/Health.Log.Output/原始 JSON 不进模型/UI/AppLog/异常；不提供原文查看。Fake 提供可控内存场景与 `WSLCUI_FAKE_DIAGNOSTIC_*` 钩子。单测 1148 项（新增 38）全部通过；Debug/x64 Release 0 错误 0 警告；只读 Verify 11 PASS / 0 FAIL / 7 NA；Fake GUI `scripts/gui_acceptance_v190.py` 12 个场景（各状态/目标切换/错误恢复/亮暗/窄窗口）通过，截图 `docs/screenshots/v1.9.0/` 19 张（合成数据）；自包含 publish 同步 17 个 XBF（含 `Views/DetailPaneView.xbf`）+ 2,272,408 字节合并 PRI，发布 exe 跑通全部 12 场景。**未做/待验收**：真实 `wslc inspect` 新字段与完整 ID（本机 0 容器、无隔离授权）、真实日志/跟踪、真实创建/持久化、Inno 安装包、tag/PR/release；除 `Name`/`Mounts[]` 已有 2.9.9 真机夹具外，其余诊断字段仍为合成兼容夹具，未真机验证。
11. **v2.0.0 发布准备（版本 2.0.0，分支 `codex/v2.0.0-release-readiness` 提交 `c8cd914` 已推送 origin，已合入 `main` `bcb9f9c` 并推送 `origin/main`，未发布）**：重写 `scripts/verify-container-isolation.ps1`（默认拒绝、唯一资源/标签、名称冲突预检、cidfile 64 位完整 ID + list/inspect 复验、写前/写后复验、无可信 ID 不按名删除、不 prune/不动镜像、可选卷/网络/宿主目录/端口/exec/cp 显式开关、失败/超时清理、PASS/FAIL/SKIP/NOT RUN 报告、人工恢复信息、严格临时路径边界）并新增 Fake wslc 测试 17 项全过；`ContainerInspectParser` 增加顶层 `Ports` 与 `HostConfig.Healthcheck` 回退（静态线索，非真机证据）+2 合成测试；单测 1150 全过；Debug/Release 0/0；只读 Verify 11 PASS / 0 FAIL / 7 NA（ConPTY 仍 `0xC0000142`）；发布 exe Fake GUI v190 12/12、v180 5/5、v170 3/3 通过，v160 main 旧脚本断言失败（已记录、未计通过）；自包含发布 17 XBF + 2,272,408 字节 PRI；本地生成 `bin/installer/wslcUI-2.0.0-setup.exe`（64,628,844 bytes，未签名、未上传）。**发布准备阶段未执行项**：无隔离授权 → 真实创建/生命周期/日志/跟踪/真实 inspect/真实 GUI 端到端/安装升级卸载均 NOT RUN；未打 tag/未建 PR/Release；代码签名未做。详见 `docs/RELEASE-READINESS-v2.0.0.md`。
