#requires -Version 5.1
<#
.SYNOPSIS
  wslcUI v2.0.0 隔离环境真实后端验收脚本（默认拒绝写入；交付时未在真实后端运行）。

.DESCRIPTION
  只允许在用户明确授权且可丢弃的隔离环境中运行。脚本默认不创建/修改/删除任何资源；
  必须同时传入 -ConfirmIsolatedEnvironment、-IsolationScope 与已存在于 CLI 默认会话的
  -TestImage。脚本绝不执行 prune，不拉取/推送/删除镜像，不按名称盲删，不把用户指定的
  任意目录当作可递归删除的目录；所有清理都只针对本轮创建并复核过完整 ID/名称/标签的资源。

  产物：<ReportDir>\<runId>\summary.txt 与 summary.json（只含白名单摘要，不含环境变量值、
  凭据、完整 inspect 原文或真实业务日志）。

  退出码：0 = 所有已声明项 PASS 或显式 SKIP（无 FAIL / NOT RUN / 清理失败）；
          1 = 存在 FAIL / NOT RUN / 清理失败；
          2 = 参数校验失败或未确认隔离环境（未执行任何 wslc 写操作）。

  用法（示例，必须替换为已授权的隔离环境与预先准备的测试镜像）：
    powershell -ExecutionPolicy Bypass -File scripts\verify-container-isolation.ps1 `
      -TestImage "alpine:latest" -IsolationScope "isolated-wsl-session-2026-12-23" `
      -ConfirmIsolatedEnvironment -ReportDir "bin\acceptance"

  可选能力（每一项都必须显式传入开关才启用；未传入记 SKIP）：
    -UseTemporaryVolume   创建本轮唯一命名的临时卷并在容器 B 中挂载
    -UseTemporaryNetwork  创建本轮唯一命名的临时网络并连接容器 B
    -UseTemporaryHostDir  在系统临时目录下创建本轮唯一宿主目录并 bind 挂载到容器 B
    -UsePortMapping       分配 127.0.0.1 临时高端口并映射到容器 B 的 80/tcp
    -UseExec              在运行中的容器 A 上执行非交互 exec 探针
    -UseCp                在容器 A 与临时目录之间做 cp 往返探针
    -SkipLogsFollow       显式跳过 logs -f 探针（记 SKIP）
    -KeepResources        保留本轮资源供人工检查（清理项记 SKIP 并输出人工处理信息）
    -TimeoutSeconds <N>   整体验收超时（默认 180 秒；超时后未执行项记 NOT RUN 并清理）
    -ReportDir <dir>      报告根目录（脚本只创建 <dir>\<runId>，绝不删除该目录）
    -WslcExe <path>       覆盖 wslc.exe 路径（默认依次使用 WSLCUI_WSLC_EXE、安装路径、PATH）

  安全边界与手动恢复步骤见 docs/ACCEPTANCE-v2.0.0.md。
#>
[CmdletBinding()]
param(
    [string]$TestImage = "",
    [string]$IsolationScope = "",
    [switch]$ConfirmIsolatedEnvironment,
    [switch]$UseTemporaryVolume,
    [switch]$UseTemporaryNetwork,
    [switch]$UseTemporaryHostDir,
    [switch]$UsePortMapping,
    [switch]$UseExec,
    [switch]$UseCp,
    [switch]$SkipLogsFollow,
    [switch]$KeepResources,
    [int]$TimeoutSeconds = 180,
    [string]$ReportDir = "",
    [string]$WslcExe = ""
)

$ErrorActionPreference = "Stop"
$script:AbortReason = ""
$script:InCleanup = $false
$script:Results = New-Object System.Collections.Generic.List[object]
$script:ResultIndex = @{}
$script:Containers = @()
$script:Volume = $null
$script:Network = $null
$script:HostDirCreated = $false
$script:TempDir = $null
$script:ReportBase = $null
$script:ReportRunDir = $null
$script:WslcPath = $null
$script:TestImageInfo = $null
$script:DiagnosticsSummary = $null
$script:CleanupItems = New-Object System.Collections.Generic.List[object]
$script:ManualRecovery = New-Object System.Collections.Generic.List[string]
$script:Deadline = (Get-Date)
$script:RunId = ""
$script:StartedAt = (Get-Date).ToString("o")

function Write-Refusal([string]$message) {
    Write-Host ("拒绝执行：" + $message) -ForegroundColor Red
    Write-Host "本脚本只允许在明确授权的隔离环境中运行；未执行任何 wslc 写操作。" -ForegroundColor Red
    exit 2
}

# ---------------------------------------------------------------------------
# 参数与路径校验（任何 wslc 调用之前）
# ---------------------------------------------------------------------------
if (-not $ConfirmIsolatedEnvironment) {
    Write-Refusal "缺少 -ConfirmIsolatedEnvironment。"
}
if ([string]::IsNullOrWhiteSpace($IsolationScope)) {
    Write-Refusal "缺少 -IsolationScope（请描述/标识已授权的隔离环境）。"
}
if ($IsolationScope.Length -gt 200 -or $IsolationScope -match '[\x00-\x1f]') {
    Write-Refusal "-IsolationScope 必须是 1–200 个字符且不含控制字符。"
}
if ([string]::IsNullOrWhiteSpace($TestImage)) {
    Write-Refusal "缺少 -TestImage（必须是 CLI 默认会话中已存在、允许用于隔离测试的镜像）。"
}
$TestImage = $TestImage.Trim()
if ($TestImage.Length -gt 256 -or $TestImage -notmatch '^[A-Za-z0-9][A-Za-z0-9._/:@+-]*$') {
    Write-Refusal "-TestImage 不是受支持的镜像引用格式（不允许空白/控制字符/以 - 开头）。"
}
if ($TimeoutSeconds -lt 10 -or $TimeoutSeconds -gt 3600) {
    Write-Refusal "-TimeoutSeconds 必须在 10–3600 之间。"
}

$script:RunId = "v200-" + ([guid]::NewGuid().ToString("N").Substring(0, 8))
$baseName = "wslcui-iso-$($script:RunId)"
$label = "wslcui.isolation.run=$($script:RunId)"
$nameA = "$baseName-a"
$nameB = "$baseName-b"
$volName = "$baseName-vol"
$netName = "$baseName-net"
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$script:TempDir = Join-Path $tempRoot "wslcui-iso-tmp-$($script:RunId)"
$hostDir = Join-Path $tempRoot "wslcui-iso-host-$($script:RunId)"
$script:HostDir = $hostDir
$script:HostPort = $null

# wslc 路径解析
$candidate = $WslcExe
if ([string]::IsNullOrWhiteSpace($candidate)) {
    if ($env:WSLCUI_WSLC_EXE -and (Test-Path -LiteralPath $env:WSLCUI_WSLC_EXE -PathType Leaf)) {
        $candidate = $env:WSLCUI_WSLC_EXE
    } elseif (Test-Path -LiteralPath "C:\Program Files\WSL\wslc.exe" -PathType Leaf) {
        $candidate = "C:\Program Files\WSL\wslc.exe"
    } else {
        $cmd = Get-Command wslc -ErrorAction SilentlyContinue
        if ($cmd) { $candidate = $cmd.Source }
    }
}
if ([string]::IsNullOrWhiteSpace($candidate) -or -not (Test-Path -LiteralPath $candidate -PathType Leaf)) {
    Write-Host "拒绝执行：未找到可执行的 wslc.exe（可用 -WslcExe 或 WSLCUI_WSLC_EXE 指定）。" -ForegroundColor Red
    exit 2
}
$script:WslcPath = (Resolve-Path -LiteralPath $candidate).Path

# 报告目录：只创建 <ReportDir>\<runId>，绝不删除或覆盖已有目录
$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ReportDir)) {
    $script:ReportBase = Join-Path $repoRoot "bin\acceptance"
} else {
    $script:ReportBase = [IO.Path]::GetFullPath($ReportDir)
}
if (Test-Path -LiteralPath $script:ReportBase -PathType Leaf) {
    Write-Host "拒绝执行：-ReportDir 指向的是文件而不是目录。" -ForegroundColor Red
    exit 2
}
$script:ReportRunDir = Join-Path $script:ReportBase $script:RunId

# 验收项计划：未执行项保持 NOT RUN；可选未授权项记 SKIP
$plan = @(
    @("env.version", "wslc 版本可读取"),
    @("image.preflight", "测试镜像已存在于 CLI 默认会话"),
    @("preflight.names", "本轮资源名称无冲突且列表可查询"),
    @("resources.volume", "临时卷创建与身份复核（可选）"),
    @("resources.network", "临时网络创建与身份复核（可选）"),
    @("resources.hostdir", "临时宿主目录创建与边界检查（可选）"),
    @("resources.port", "临时宿主端口分配（可选）"),
    @("create.cidfile", "create --cidfile 获取 64 位完整 ID"),
    @("create.list", "list -a --no-trunc 可见完整 ID 与名称"),
    @("create.identity", "inspect 身份字段与目标一致"),
    @("lifecycle.start", "start 完整 ID 并核实运行状态"),
    @("logs.history", "logs -n 历史读取（运行中）"),
    @("logs.tail", "logs -n 1 最近行数"),
    @("logs.range", "logs --since/--until 时间范围"),
    @("logs.follow-active", "logs -f 跟踪新增输出并主动终止"),
    @("logs.follow-stop", "容器 stop 后 logs -f 自行退出"),
    @("lifecycle.stop", "stop 完整 ID 并核实停止状态"),
    @("lifecycle.start-again", "停止后再次 start"),
    @("lifecycle.restart", "restart 完整 ID 并核实运行状态"),
    @("lifecycle.stop-final", "最终 stop 完整 ID 并核实停止状态"),
    @("lifecycle.exec", "exec 完整 ID 非交互探针（可选）"),
    @("lifecycle.cp", "container cp 往返探针（可选）"),
    @("lifecycle.attach", "attach 完整 ID（交互式，不自动执行）"),
    @("lifecycle.remove", "rm 容器 A 并核实移除"),
    @("run.cidfile", "run -d --cidfile 获取 64 位完整 ID"),
    @("run.identity", "run -d 容器列表与 inspect 身份一致"),
    @("run.running", "run -d 后容器处于运行状态"),
    @("run.logs-history", "run -d 容器历史日志读取"),
    @("run.resources", "端口/卷/网络/宿主目录映射核对（可选）"),
    @("diagnostics.inspect", "inspect JSON 可解析且身份一致"),
    @("diagnostics.fields", "诊断白名单字段核对"),
    @("logs.exited-history", "已停止容器历史日志读取"),
    @("run.remove", "rm 容器 B 并核实移除"),
    @("cleanup.containers", "清理本轮容器"),
    @("cleanup.volume", "清理本轮临时卷"),
    @("cleanup.network", "清理本轮临时网络"),
    @("cleanup.hostdir", "清理本轮临时宿主目录"),
    @("cleanup.tempfiles", "清理本轮临时文件目录")
)
foreach ($p in $plan) {
    $item = [ordered]@{ id = $p[0]; name = $p[1]; status = "NOT RUN"; detail = "未执行" }
    $script:Results.Add($item)
    $script:ResultIndex[$p[0]] = $item
}

function Set-Result([string]$id, [string]$status, [string]$detail) {
    if (-not $script:ResultIndex.ContainsKey($id)) { return }
    $item = $script:ResultIndex[$id]
    $item.status = $status
    $item.detail = ($detail -replace '[\r\n]+', ' ').Trim()
}

function Get-RemainingMs {
    $left = ($script:Deadline - (Get-Date)).TotalMilliseconds
    if ($left -lt 0) { return 0 }
    return [int]$left
}

function Assert-Continue {
    if ((Get-Date) -ge $script:Deadline) {
        $script:AbortReason = "整体超时（$TimeoutSeconds 秒）"
        throw "ABORT"
    }
}

function Stop-Acceptance([string]$reason) {
    if ([string]::IsNullOrWhiteSpace($script:AbortReason)) { $script:AbortReason = $reason }
    throw "ABORT"
}

# ---------------------------------------------------------------------------
# 结构化进程调用：不使用 shell，逐参数按 Windows 规则引用后交给 CreateProcess
# ---------------------------------------------------------------------------
function ConvertTo-QuotedArg([string]$arg) {
    if ($null -eq $arg) { return '""' }
    if ($arg.Length -eq 0) { return '""' }
    if ($arg -notmatch '[\s"]') { return $arg }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('"')
    $backslashes = 0
    foreach ($ch in $arg.ToCharArray()) {
        if ($ch -eq '\') { $backslashes++; continue }
        if ($ch -eq '"') {
            [void]$sb.Append(('\' * ($backslashes * 2 + 1)))
            [void]$sb.Append('"')
            $backslashes = 0
            continue
        }
        if ($backslashes -gt 0) {
            [void]$sb.Append(('\' * $backslashes))
            $backslashes = 0
        }
        [void]$sb.Append($ch)
    }
    if ($backslashes -gt 0) { [void]$sb.Append(('\' * ($backslashes * 2))) }
    [void]$sb.Append('"')
    return $sb.ToString()
}

function Stop-TreeByPid([int]$processId) {
    try {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = Join-Path $env:SystemRoot "System32\taskkill.exe"
        $psi.Arguments = "/PID $processId /T /F"
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $p = [System.Diagnostics.Process]::Start($psi)
        if ($p) {
            [void]$p.WaitForExit(5000)
            $p.Dispose()
        }
    } catch { }
}

function Invoke-Wslc {
    param([string[]]$Arguments, [int]$TimeoutMs = 30000)
    if (-not $script:InCleanup) {
        $remaining = Get-RemainingMs
        if ($remaining -le 0) {
            return [pscustomobject]@{ Exit = -1; StdOut = ""; StdErr = ""; TimedOut = $true; StartFailed = $false }
        }
        if ($TimeoutMs -gt $remaining) { $TimeoutMs = $remaining }
    }
    if ($TimeoutMs -lt 500) { $TimeoutMs = 500 }
    $quoted = @()
    foreach ($a in $Arguments) { $quoted += (ConvertTo-QuotedArg ([string]$a)) }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $script:WslcPath
    $psi.Arguments = ($quoted -join ' ')
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    $p = New-Object System.Diagnostics.Process
    $p.StartInfo = $psi
    try {
        if (-not $p.Start()) {
            return [pscustomobject]@{ Exit = -1; StdOut = ""; StdErr = ""; TimedOut = $false; StartFailed = $true }
        }
    } catch {
        $p.Dispose()
        return [pscustomobject]@{ Exit = -1; StdOut = ""; StdErr = ""; TimedOut = $false; StartFailed = $true }
    }
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    $timedOut = $false
    if (-not $p.WaitForExit($TimeoutMs)) {
        $timedOut = $true
        Stop-TreeByPid $p.Id
        try { [void]$p.WaitForExit(5000) } catch { }
    } else {
        try { $p.WaitForExit() } catch { }
    }
    $out = ""
    $err = ""
    try { $out = $outTask.Result } catch { }
    try { $err = $errTask.Result } catch { }
    $exit = -1
    if (-not $timedOut) {
        try { $exit = $p.ExitCode } catch { $exit = -1 }
    }
    try { $p.Dispose() } catch { }
    return [pscustomobject]@{ Exit = $exit; StdOut = $out; StdErr = $err; TimedOut = $timedOut; StartFailed = $false }
}

function Get-SafeText([string]$value, [int]$max = 80) {
    if ($null -eq $value) { return "" }
    $s = ($value -replace '[\x00-\x1f]+', ' ').Trim()
    if ($s.Length -gt $max) { $s = $s.Substring(0, $max) + "…" }
    return $s
}

# ---------------------------------------------------------------------------
# 表格解析：按表头 caption 起点切片（与 WslcCli 相同的固定列宽思路）
# ---------------------------------------------------------------------------
function Get-TableColumns([string]$header, [object[]]$captionSets) {
    $cols = @()
    $idx = 0
    foreach ($set in $captionSets) {
        $best = -1
        foreach ($cap in $set) {
            $pos = $header.IndexOf([string]$cap, [System.StringComparison]::Ordinal)
            if ($pos -ge 0 -and ($best -lt 0 -or $pos -lt $best)) { $best = $pos }
        }
        if ($best -lt 0) { return $null }
        $cols += [pscustomobject]@{ Index = $idx; Start = $best; Name = [string]$set[0] }
        $idx++
    }
    return @($cols | Sort-Object Start)
}

function Get-TableRow([string]$line, [object[]]$columns) {
    $row = @{}
    for ($i = 0; $i -lt $columns.Count; $i++) {
        $start = $columns[$i].Start
        $end = if ($i + 1 -lt $columns.Count) { $columns[$i + 1].Start } else { $line.Length }
        if ($start -ge $line.Length) { $row[$columns[$i].Name] = ""; continue }
        if ($end -gt $line.Length) { $end = $line.Length }
        if ($end -lt $start) { $end = $start }
        $row[$columns[$i].Name] = $line.Substring($start, $end - $start).Trim()
    }
    return $row
}

function Get-DataLines([string]$text) {
    $lines = @()
    if ([string]::IsNullOrEmpty($text)) { return $lines }
    foreach ($raw in ($text -split "`r?`n")) {
        $line = $raw.TrimEnd("`r")
        if ($line.Trim().Length -eq 0) { continue }
        $lines += $line
    }
    return $lines
}

$containerCaptionSets = @(
    @("容器 ID", "CONTAINER ID"),
    @("映像", "IMAGE"),
    @("命令", "COMMAND"),
    @("已创建", "CREATED"),
    @("状态", "STATUS"),
    @("端口", "PORTS"),
    @("名称", "NAMES", "NAME")
)
$imageCaptionSets = @(
    @("存储库", "REPOSITORY"),
    @("标记", "TAG"),
    @("摘要", "DIGEST"),
    @("图像 ID", "IMAGE ID"),
    @("已创建", "CREATED"),
    @("大小", "SIZE")
)
$volumeCaptionSets = @(
    @("驱动程序", "DRIVER"),
    @("卷名称", "VOLUME NAME")
)
$networkCaptionSets = @(
    @("网络 ID", "NETWORK ID"),
    @("名称", "NAME"),
    @("驱动程序", "DRIVER"),
    @("范围", "SCOPE")
)

function Parse-ContainerList([string]$text) {
    $lines = @(Get-DataLines $text)
    if ($lines.Count -eq 0) { return @() }
    $cols = Get-TableColumns $lines[0] $containerCaptionSets
    if ($null -eq $cols) { return @() }
    $rows = @()
    for ($i = 1; $i -lt $lines.Count; $i++) {
        $r = Get-TableRow $lines[$i] $cols
        $id = [string]$r["容器 ID"]
        if ($id -match '^(?:sha256:)?([0-9a-fA-F]{12,64})$') { $id = $Matches[1].ToLowerInvariant() } else { continue }
        $rows += [pscustomobject]@{
            Id = $id
            Image = [string]$r["映像"]
            Command = [string]$r["命令"]
            Created = [string]$r["已创建"]
            Status = [string]$r["状态"]
            Ports = [string]$r["端口"]
            Name = [string]$r["名称"]
        }
    }
    return $rows
}

function Parse-ImageList([string]$text) {
    $lines = @(Get-DataLines $text)
    if ($lines.Count -eq 0) { return @() }
    $cols = Get-TableColumns $lines[0] $imageCaptionSets
    if ($null -eq $cols) { return @() }
    $rows = @()
    for ($i = 1; $i -lt $lines.Count; $i++) {
        $r = Get-TableRow $lines[$i] $cols
        $id = [string]$r["图像 ID"]
        if ($id -match '^(?:sha256:)?([0-9a-fA-F]{12,64})$') { $id = $Matches[1].ToLowerInvariant() } else { continue }
        $repo = [string]$r["存储库"]
        $tag = [string]$r["标记"]
        $digest = [string]$r["摘要"]
        if ($digest -eq "<none>" -or $digest -eq "N/A") { $digest = "" }
        $rows += [pscustomobject]@{
            Reference = "$repo`:$tag"
            Repository = $repo
            Tag = $tag
            Digest = $digest
            Id = $id
            Size = [string]$r["大小"]
        }
    }
    return $rows
}

function Parse-VolumeList([string]$text) {
    $lines = @(Get-DataLines $text)
    if ($lines.Count -eq 0) { return @() }
    $cols = Get-TableColumns $lines[0] $volumeCaptionSets
    if ($null -eq $cols) { return @() }
    $names = @()
    for ($i = 1; $i -lt $lines.Count; $i++) {
        $r = Get-TableRow $lines[$i] $cols
        $n = [string]$r["卷名称"]
        if ($n.Length -gt 0) { $names += $n }
    }
    return $names
}

function Parse-NetworkList([string]$text) {
    $lines = @(Get-DataLines $text)
    if ($lines.Count -eq 0) { return @() }
    $cols = Get-TableColumns $lines[0] $networkCaptionSets
    if ($null -eq $cols) { return @() }
    $rows = @()
    for ($i = 1; $i -lt $lines.Count; $i++) {
        $r = Get-TableRow $lines[$i] $cols
        $rows += [pscustomobject]@{
            Id = [string]$r["网络 ID"]
            Name = [string]$r["名称"]
            Driver = [string]$r["驱动程序"]
            Scope = [string]$r["范围"]
        }
    }
    return $rows
}

function Get-ListContainers {
    $r = Invoke-Wslc -Arguments @("list", "-a", "--no-trunc") -TimeoutMs 20000
    if ($r.TimedOut -or $r.StartFailed -or $r.Exit -ne 0) {
        return [pscustomobject]@{ Ok = $false; Rows = @(); Reason = "list-failed"; TimedOut = $r.TimedOut }
    }
    $rows = Parse-ContainerList $r.StdOut
    return [pscustomobject]@{ Ok = $true; Rows = $rows; Reason = ""; TimedOut = $false }
}

function Get-VolumeNames {
    $r = Invoke-Wslc -Arguments @("volume", "ls") -TimeoutMs 20000
    if ($r.TimedOut -or $r.StartFailed -or $r.Exit -ne 0) { return [pscustomobject]@{ Ok = $false; Names = @() } }
    return [pscustomobject]@{ Ok = $true; Names = @(Parse-VolumeList $r.StdOut) }
}

function Get-NetworkRows {
    $r = Invoke-Wslc -Arguments @("network", "ls") -TimeoutMs 20000
    if ($r.TimedOut -or $r.StartFailed -or $r.Exit -ne 0) { return [pscustomobject]@{ Ok = $false; Rows = @() } }
    return [pscustomobject]@{ Ok = $true; Rows = @(Parse-NetworkList $r.StdOut) }
}

# ---------------------------------------------------------------------------
# inspect 白名单投影（不读取 Env/Cmd/Args/Labels/Path/State.Error/Health.Log.Output）
# ---------------------------------------------------------------------------
function Get-JsonObjectFromInspect([string]$text) {
    try {
        $parsed = $text | ConvertFrom-Json
        $arr = @($parsed)
        if ($arr.Count -ne 1) { return $null }
        $obj = $arr[0]
        if ($null -eq $obj) { return $null }
        return $obj
    } catch { return $null }
}

function Get-FieldPresence($obj, [string]$name) {
    if ($null -eq $obj) { return "Missing" }
    $prop = $obj.PSObject.Properties[$name]
    if ($null -eq $prop -or $null -eq $prop.Value) { return "Missing" }
    return "Present"
}

function Get-InspectSummary([string]$text, [string]$expectedId, [string]$expectedName) {
    $c = Get-JsonObjectFromInspect $text
    if ($null -eq $c) { return [pscustomobject]@{ Parsed = $false; Detail = "inspect JSON 无法解析或不是唯一对象" } }
    $summary = [ordered]@{
        Parsed = $true
        IdPresent = $false; IdMatch = $false
        NamePresent = $false; NameMatch = $false
        StatePresent = $false; StatusPresent = $false; RunningPresent = $false; ExitCodePresent = $false
        StateStatus = ""; Running = $null; ExitCode = $null
        Fields = [ordered]@{}
        Safe = [ordered]@{}
        Ports = @(); Networks = @(); Mounts = @()
    }
    $rawId = [string]$c.Id
    if ($rawId.Length -gt 0) {
        $summary.IdPresent = $true
        $norm = $rawId.ToLowerInvariant() -replace '^sha256:', ''
        $summary.IdMatch = ($norm -eq $expectedId.ToLowerInvariant())
        $summary.Safe["Id"] = $norm
    }
    $rawName = [string]$c.Name
    if ($rawName.Length -gt 0) {
        $summary.NamePresent = $true
        $normName = $rawName.TrimStart('/')
        $summary.NameMatch = ($normName -ceq $expectedName)
        $summary.Safe["Name"] = $normName
    }

    $state = $c.State
    if ($null -ne $state -and $state -is [System.Management.Automation.PSCustomObject]) {
        $summary.StatePresent = $true
        if ($null -ne $state.Status) {
            $st = ([string]$state.Status).Trim().ToLowerInvariant()
            if ($st -match '^[a-z]+$') { $summary.StatusPresent = $true; $summary.StateStatus = $st }
        }
        if ($null -ne $state.Running -and $state.Running -is [bool]) {
            $summary.RunningPresent = $true; $summary.Running = [bool]$state.Running
        }
        if ($null -ne $state.ExitCode) {
            $ec = 0
            if ([int]::TryParse([string]$state.ExitCode, [ref]$ec) -and $ec -ge 0) {
                $summary.ExitCodePresent = $true; $summary.ExitCode = $ec
            }
        }
        $summary.Fields["State.Status"] = if ($summary.StatusPresent) { "Present" } elseif ($null -eq $state.Status) { "Missing" } else { "Invalid" }
        $summary.Fields["State.Running"] = if ($summary.RunningPresent) { "Present" } elseif ($null -eq $state.Running) { "Missing" } else { "Invalid" }
        $summary.Fields["State.ExitCode"] = if ($summary.ExitCodePresent) { "Present" } elseif ($null -eq $state.ExitCode) { "Missing" } else { "Invalid" }
        $summary.Fields["State.StartedAt"] = Get-FieldPresence $state "StartedAt"
        $summary.Fields["State.FinishedAt"] = Get-FieldPresence $state "FinishedAt"
        if ($null -ne $state.Health -and $state.Health -is [System.Management.Automation.PSCustomObject]) {
            $summary.Fields["State.Health"] = "Present"
            $hs = ([string]$state.Health.Status).Trim().ToLowerInvariant()
            if ($hs -match '^[a-z]+$') { $summary.Safe["HealthStatus"] = $hs }
        } else { $summary.Fields["State.Health"] = "Missing" }
    } else {
        $summary.Fields["State"] = "Missing"
    }
    $summary.Fields["Id"] = if ($summary.IdPresent) { "Present" } else { "Missing" }
    $summary.Fields["Name"] = if ($summary.NamePresent) { "Present" } else { "Missing" }
    $summary.Fields["RestartCount"] = Get-FieldPresence $c "RestartCount"
    $summary.Fields["Image"] = if ($null -ne $c.Image) { "Present" } elseif ($null -ne $c.Config -and $null -ne $c.Config.Image) { "Present" } else { "Missing" }

    if ($null -ne $c.NetworkSettings -and $c.NetworkSettings -is [System.Management.Automation.PSCustomObject]) {
        $ns = $c.NetworkSettings
        if ($null -ne $ns.Networks -and $ns.Networks -is [System.Management.Automation.PSCustomObject]) {
            $summary.Fields["NetworkSettings.Networks"] = "Present"
            foreach ($p in $ns.Networks.PSObject.Properties) {
                $summary.Networks += [ordered]@{ Name = [string]$p.Name }
            }
        } else { $summary.Fields["NetworkSettings.Networks"] = "Missing" }
        $portSource = $null
        if ($null -ne $ns.Ports -and $ns.Ports -is [System.Management.Automation.PSCustomObject]) { $portSource = $ns.Ports }
        elseif ($null -ne $c.Ports -and $c.Ports -is [System.Management.Automation.PSCustomObject]) { $portSource = $c.Ports }
        elseif ($null -ne $c.HostConfig -and $null -ne $c.HostConfig.PortBindings -and $c.HostConfig.PortBindings -is [System.Management.Automation.PSCustomObject]) { $portSource = $c.HostConfig.PortBindings }
        if ($null -ne $portSource) {
            $summary.Fields["Ports"] = "Present"
            foreach ($p in $portSource.PSObject.Properties) {
                if ($null -eq $p.Value) { continue }
                foreach ($b in @($p.Value)) {
                    if ($null -eq $b) { continue }
                    $hp = [string]$b.HostPort
                    if ($hp.Length -gt 0) {
                        $summary.Ports += [ordered]@{ ContainerPort = [string]$p.Name; HostIp = [string]$b.HostIp; HostPort = $hp }
                    }
                }
            }
        } else { $summary.Fields["Ports"] = "Missing" }
    } else {
        $summary.Fields["NetworkSettings.Networks"] = "Missing"
        $summary.Fields["Ports"] = "Missing"
    }

    if ($null -ne $c.Mounts -and $c.Mounts -is [System.Collections.IEnumerable] -and -not ($c.Mounts -is [string])) {
        $summary.Fields["Mounts"] = "Present"
        foreach ($m in @($c.Mounts)) {
            if ($null -eq $m) { continue }
            $dest = [string]$m.Destination
            $type = [string]$m.Type
            $mname = [string]$m.Name
            if ($dest.Length -gt 0) {
                $summary.Mounts += [ordered]@{ Type = $type; Name = $mname; Destination = $dest }
            }
        }
    } else { $summary.Fields["Mounts"] = "Missing" }

    if ($null -ne $c.HostConfig -and $c.HostConfig -is [System.Management.Automation.PSCustomObject]) {
        $hc = $c.HostConfig
        $summary.Fields["HostConfig.Memory"] = Get-FieldPresence $hc "Memory"
        $summary.Fields["HostConfig.NanoCpus"] = Get-FieldPresence $hc "NanoCpus"
        $summary.Fields["HostConfig.RestartPolicy"] = Get-FieldPresence $hc "RestartPolicy"
        $summary.Fields["HostConfig.ShmSize"] = Get-FieldPresence $hc "ShmSize"
        $summary.Fields["HostConfig.PidsLimit"] = Get-FieldPresence $hc "PidsLimit"
        $summary.Fields["HostConfig.CpusetCpus"] = Get-FieldPresence $hc "CpusetCpus"
        if ($null -ne $hc.Healthcheck) { $summary.Fields["HostConfig.Healthcheck"] = "Present" }
    } else {
        $summary.Fields["HostConfig"] = "Missing"
    }
    return [pscustomobject]$summary
}

function Test-InspectIdentity($summary, [string]$id, [string]$name) {
    if ($null -eq $summary -or -not $summary.Parsed) { return $false }
    if ($summary.IdPresent -and -not $summary.IdMatch) { return $false }
    if ($summary.NamePresent -and -not $summary.NameMatch) { return $false }
    if (-not $summary.IdPresent -and -not $summary.NamePresent) { return $false }
    return $true
}

function Test-StateRunning($row, $summary) {
    if ($null -ne $summary -and $summary.Parsed) {
        if ($summary.RunningPresent) { return [bool]$summary.Running }
        if ($summary.StatusPresent -and $summary.StateStatus.Length -gt 0) {
            return ($summary.StateStatus -eq "running" -or $summary.StateStatus -eq "restarting")
        }
    }
    if ($null -ne $row) {
        return ([string]$row.Status -match '^(Up|Running|运行)')
    }
    return $false
}

function Get-ContainerState([string]$id, [string]$name) {
    $list = Get-ListContainers
    if (-not $list.Ok) { return [pscustomobject]@{ Ok = $false; Reason = "list-failed"; Row = $null; Summary = $null } }
    $rows = @($list.Rows | Where-Object { $_.Id -eq $id -and $_.Name -ceq $name })
    if ($rows.Count -ne 1) { return [pscustomobject]@{ Ok = $false; Reason = "identity-not-in-list"; Row = $null; Summary = $null } }
    $ins = Invoke-Wslc -Arguments @("inspect", $id, "--format", "json") -TimeoutMs 20000
    if ($ins.TimedOut -or $ins.StartFailed -or $ins.Exit -ne 0) {
        return [pscustomobject]@{ Ok = $false; Reason = "inspect-failed"; Row = $rows[0]; Summary = $null }
    }
    $summary = Get-InspectSummary $ins.StdOut $id $name
    if (-not (Test-InspectIdentity $summary $id $name)) {
        return [pscustomobject]@{ Ok = $false; Reason = "inspect-identity-mismatch"; Row = $rows[0]; Summary = $summary }
    }
    return [pscustomobject]@{ Ok = $true; Reason = ""; Row = $rows[0]; Summary = $summary }
}

# ---------------------------------------------------------------------------
# 清理与路径边界
# ---------------------------------------------------------------------------
function Test-OwnedTempDir([string]$path, [string]$expectedLeaf) {
    try {
        $full = [IO.Path]::GetFullPath($path)
        $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
        if (-not $full.StartsWith($temp, [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
        $leaf = Split-Path -Leaf $full
        if ($leaf -ne $expectedLeaf) { return $false }
        return $true
    } catch { return $false }
}

function Add-CleanupItem([string]$kind, [string]$name, [string]$id, [string]$status, [string]$detail, [string]$manual = "") {
    $item = [ordered]@{ kind = $kind; name = $name; id = $id; status = $status; detail = $detail }
    if ($manual.Length -gt 0) {
        $item["manualRecovery"] = $manual
        $script:ManualRecovery.Add($manual)
    }
    $script:CleanupItems.Add($item)
}

function Remove-ContainerVerified($c, [string]$resultId) {
    $state = Get-ContainerState $c.Id $c.Name
    if (-not $state.Ok) {
        Set-Result $resultId "FAIL" "rm 前身份复验失败（$($state.Reason)），未删除"
        return $false
    }
    if (Test-StateRunning $state.Row $state.Summary) {
        $stop = Invoke-Wslc -Arguments @("stop", "-t", "5", $c.Id) -TimeoutMs 30000
        if ($stop.TimedOut -or $stop.Exit -ne 0) {
            Set-Result $resultId "FAIL" "停止容器失败（exit=$($stop.Exit), timeout=$($stop.TimedOut)），未执行 rm"
            return $false
        }
        $afterStop = Get-ContainerState $c.Id $c.Name
        if (-not $afterStop.Ok) {
            Set-Result $resultId "FAIL" "停止后身份复验失败（$($afterStop.Reason)），未执行 rm"
            return $false
        }
    }
    $rm = Invoke-Wslc -Arguments @("rm", $c.Id) -TimeoutMs 30000
    if ($rm.TimedOut -or $rm.Exit -ne 0) {
        Set-Result $resultId "FAIL" "rm 失败（exit=$($rm.Exit), timeout=$($rm.TimedOut)）"
        return $false
    }
    $after = Get-ListContainers
    if (-not $after.Ok) {
        Set-Result $resultId "FAIL" "rm 已返回但列表复核失败"
        return $false
    }
    $still = @($after.Rows | Where-Object { $_.Id -eq $c.Id -or $_.Name -ceq $c.Name })
    if ($still.Count -gt 0) {
        Set-Result $resultId "FAIL" "rm 返回 0 但列表仍可见目标"
        return $false
    }
    $c.Removed = $true
    Set-Result $resultId "PASS" "完整 ID 复核一致，rm 退出 0，列表已不可见"
    return $true
}

function Invoke-Cleanup {
    $script:InCleanup = $true
    $containerProblems = 0
    $keptForUser = 0
    foreach ($c in $script:Containers) {
        if ($c.Removed) { continue }
        if (-not $c.CreateAttempted) { continue }
        if ($KeepResources) {
            $keptForUser++
            $manual = "wslc inspect $($c.Id) --format json；wslc stop -t 5 $($c.Id)；wslc rm $($c.Id)"
            if (-not $c.Id) { $manual = "检查 wslc list -a --no-trunc 中名称 $($c.Name) 与标签 $label；确认属于本轮后再人工处理" }
            Add-CleanupItem "container" $c.Name $c.Id "Retained" "按 -KeepResources 保留" $manual
            continue
        }
        if (-not ($c.Id -match '^[0-9a-f]{64}$')) {
            # 没有 cidfile 可信完整 ID：只查询，不按名称删除。
            $list = Get-ListContainers
            if (-not $list.Ok) {
                $containerProblems++
                Add-CleanupItem "container" $c.Name "" "IdentityUncertain" "列表查询失败，身份不确定，未删除" "待列表可用后检查名称 $($c.Name) 与标签 $label，确认属于本轮再人工处理"
            } else {
                $byName = @($list.Rows | Where-Object { $_.Name -ceq $c.Name })
                if ($byName.Count -eq 0) {
                    Add-CleanupItem "container" $c.Name "" "NotCreated" "列表中不存在该名称，无需清理"
                } else {
                    $containerProblems++
                    Add-CleanupItem "container" $c.Name "" "IdentityUncertain" "无 cidfile 可信完整 ID，未按名称删除" "检查名称 $($c.Name) 与标签 $label，确认属于本轮后再人工处理"
                }
            }
            continue
        }
        $state = Get-ContainerState $c.Id $c.Name
        if (-not $state.Ok) {
            $containerProblems++
            $manual = "wslc inspect $($c.Id) --format json；确认 Id/Name 与标签 $label 后再人工处理"
            Add-CleanupItem "container" $c.Name $c.Id "IdentityUncertain" "清理前身份复验失败（$($state.Reason)），保留" $manual
            continue
        }
        $ok = Remove-ContainerVerified $c "cleanup.containers"
        if ($ok) {
            Add-CleanupItem "container" $c.Name $c.Id "Cleaned" "已停止并 rm，列表已不可见"
        } else {
            $containerProblems++
            Add-CleanupItem "container" $c.Name $c.Id "CleanupFailed" "清理失败，保留供人工处理" "wslc inspect $($c.Id) --format json；确认属于本轮后执行 wslc stop -t 5 $($c.Id) 与 wslc rm $($c.Id)"
        }
    }
    if ($KeepResources -and $keptForUser -gt 0) {
        Set-Result "cleanup.containers" "SKIP" "按 -KeepResources 保留 $keptForUser 个容器"
    } elseif ($containerProblems -eq 0) {
        $created = @($script:Containers | Where-Object { $_.CreateAttempted })
        if ($created.Count -eq 0) { Set-Result "cleanup.containers" "PASS" "未尝试创建容器" }
        else { Set-Result "cleanup.containers" "PASS" "本轮容器均已清理或确认未创建" }
    } else {
        Set-Result "cleanup.containers" "FAIL" "存在 $containerProblems 个未清理/身份不确定的容器，已保留并输出人工处理信息"
    }

    # 临时卷
    if ($null -eq $script:Volume) {
        Set-Result "cleanup.volume" "SKIP" "未请求临时卷"
    } elseif ($KeepResources -and $script:Volume.CreatedByRun) {
        Set-Result "cleanup.volume" "SKIP" "按 -KeepResources 保留"
        Add-CleanupItem "volume" $script:Volume.Name "" "Retained" "按 -KeepResources 保留" "wslc volume inspect $($script:Volume.Name)；wslc volume remove $($script:Volume.Name)"
    } elseif (-not $script:Volume.CreatedByRun) {
        Set-Result "cleanup.volume" "PASS" "未创建临时卷"
    } else {
        $vols = Get-VolumeNames
        if (-not $vols.Ok) {
            Set-Result "cleanup.volume" "FAIL" "volume ls 查询失败，保留临时卷"
            Add-CleanupItem "volume" $script:Volume.Name "" "IdentityUncertain" "列表查询失败" "wslc volume ls；确认名称 $($script:Volume.Name) 与标签 $label 后人工处理"
        } elseif (@($vols.Names | Where-Object { $_ -ceq $script:Volume.Name }).Count -eq 0) {
            Set-Result "cleanup.volume" "PASS" "临时卷已不存在"
            Add-CleanupItem "volume" $script:Volume.Name "" "Cleaned" "列表已不可见"
        } else {
            $ins = Invoke-Wslc -Arguments @("volume", "inspect", $script:Volume.Name, "--format", "json") -TimeoutMs 20000
            $labelOk = $false
            if (-not $ins.TimedOut -and $ins.Exit -eq 0) {
                $obj = Get-JsonObjectFromInspect $ins.StdOut
                if ($null -ne $obj -and $null -ne $obj.Labels -and [string]$obj.Labels.'wslcui.isolation.run' -eq $script:RunId) { $labelOk = $true }
            }
            if (-not $labelOk) {
                Set-Result "cleanup.volume" "FAIL" "临时卷标签身份复核失败，保留"
                Add-CleanupItem "volume" $script:Volume.Name "" "IdentityUncertain" "标签身份复核失败，未删除" "确认 wslc volume inspect $($script:Volume.Name) 的标签后人工处理"
            } else {
                $rmv = Invoke-Wslc -Arguments @("volume", "remove", $script:Volume.Name) -TimeoutMs 20000
                $after = Get-VolumeNames
                if (-not $rmv.TimedOut -and $rmv.Exit -eq 0 -and $after.Ok -and @($after.Names | Where-Object { $_ -ceq $script:Volume.Name }).Count -eq 0) {
                    Set-Result "cleanup.volume" "PASS" "临时卷已移除"
                    Add-CleanupItem "volume" $script:Volume.Name "" "Cleaned" "已移除，列表已不可见"
                } else {
                    Set-Result "cleanup.volume" "FAIL" "临时卷移除失败，保留"
                    Add-CleanupItem "volume" $script:Volume.Name "" "CleanupFailed" "volume remove 失败" "确认标签后执行 wslc volume remove $($script:Volume.Name)"
                }
            }
        }
    }

    # 临时网络
    if ($null -eq $script:Network) {
        Set-Result "cleanup.network" "SKIP" "未请求临时网络"
    } elseif ($KeepResources -and $script:Network.CreatedByRun) {
        Set-Result "cleanup.network" "SKIP" "按 -KeepResources 保留"
        Add-CleanupItem "network" $script:Network.Name $script:Network.Id "Retained" "按 -KeepResources 保留" "wslc network inspect $($script:Network.Name)；wslc network remove $($script:Network.Name)"
    } elseif (-not $script:Network.CreatedByRun) {
        Set-Result "cleanup.network" "PASS" "未创建临时网络"
    } else {
        $nets = Get-NetworkRows
        if (-not $nets.Ok) {
            Set-Result "cleanup.network" "FAIL" "network ls 查询失败，保留临时网络"
            Add-CleanupItem "network" $script:Network.Name $script:Network.Id "IdentityUncertain" "列表查询失败" "wslc network ls；确认名称 $($script:Network.Name) 与标签 $label 后人工处理"
        } else {
            $row = @($nets.Rows | Where-Object { $_.Name -ceq $script:Network.Name })
            if ($row.Count -eq 0) {
                Set-Result "cleanup.network" "PASS" "临时网络已不存在"
                Add-CleanupItem "network" $script:Network.Name $script:Network.Id "Cleaned" "列表已不可见"
            } else {
                $ins = Invoke-Wslc -Arguments @("network", "inspect", $script:Network.Name, "--format", "json") -TimeoutMs 20000
                $labelOk = $false
                if (-not $ins.TimedOut -and $ins.Exit -eq 0) {
                    $obj = Get-JsonObjectFromInspect $ins.StdOut
                    if ($null -ne $obj -and $null -ne $obj.Labels -and [string]$obj.Labels.'wslcui.isolation.run' -eq $script:RunId) { $labelOk = $true }
                }
                if (-not $labelOk) {
                    Set-Result "cleanup.network" "FAIL" "临时网络标签身份复核失败，保留"
                    Add-CleanupItem "network" $script:Network.Name $script:Network.Id "IdentityUncertain" "标签身份复核失败，未删除" "确认 wslc network inspect $($script:Network.Name) 的标签后人工处理"
                } else {
                    $target = if ($script:Network.Id) { $script:Network.Id } else { $script:Network.Name }
                    $rmn = Invoke-Wslc -Arguments @("network", "remove", $target) -TimeoutMs 20000
                    $after = Get-NetworkRows
                    if (-not $rmn.TimedOut -and $rmn.Exit -eq 0 -and $after.Ok -and @($after.Rows | Where-Object { $_.Name -ceq $script:Network.Name }).Count -eq 0) {
                        Set-Result "cleanup.network" "PASS" "临时网络已移除"
                        Add-CleanupItem "network" $script:Network.Name $script:Network.Id "Cleaned" "已移除，列表已不可见"
                    } else {
                        Set-Result "cleanup.network" "FAIL" "临时网络移除失败，保留"
                        Add-CleanupItem "network" $script:Network.Name $script:Network.Id "CleanupFailed" "network remove 失败" "确认标签后执行 wslc network remove $($script:Network.Name)"
                    }
                }
            }
        }
    }

    # 临时宿主目录（严格路径边界 + 仅删除本轮自己的目录）
    if (-not $script:HostDirCreated) {
        Set-Result "cleanup.hostdir" "SKIP" "未创建临时宿主目录"
    } elseif ($KeepResources) {
        Set-Result "cleanup.hostdir" "SKIP" "按 -KeepResources 保留"
        Add-CleanupItem "hostdir" $script:HostDir "" "Retained" "按 -KeepResources 保留" "确认路径属于本轮后人工删除 $($script:HostDir)"
    } else {
        $leaf = "wslcui-iso-host-$($script:RunId)"
        if (-not (Test-OwnedTempDir $script:HostDir $leaf)) {
            Set-Result "cleanup.hostdir" "FAIL" "临时宿主目录路径边界检查失败，未删除"
            Add-CleanupItem "hostdir" $script:HostDir "" "IdentityUncertain" "路径不在系统临时目录或目录名不匹配本轮 ID" "人工检查 $($script:HostDir) 后处理"
        } else {
            try {
                if (Test-Path -LiteralPath $script:HostDir) { Remove-Item -LiteralPath $script:HostDir -Recurse -Force }
                if (-not (Test-Path -LiteralPath $script:HostDir)) {
                    Set-Result "cleanup.hostdir" "PASS" "临时宿主目录已删除"
                    Add-CleanupItem "hostdir" $script:HostDir "" "Cleaned" "已删除本轮临时目录"
                } else {
                    Set-Result "cleanup.hostdir" "FAIL" "临时宿主目录仍存在"
                    Add-CleanupItem "hostdir" $script:HostDir "" "CleanupFailed" "目录仍存在" "人工检查 $($script:HostDir)"
                }
            } catch {
                Set-Result "cleanup.hostdir" "FAIL" "临时宿主目录删除异常"
                Add-CleanupItem "hostdir" $script:HostDir "" "CleanupFailed" "删除异常" "人工检查 $($script:HostDir)"
            }
        }
    }

    # 临时文件目录（cidfile、follow 捕获文件等；只删本轮自己的临时子目录）
    if ($null -eq $script:TempDir) {
        Set-Result "cleanup.tempfiles" "SKIP" "未创建临时目录"
    } elseif ($KeepResources) {
        Set-Result "cleanup.tempfiles" "SKIP" "按 -KeepResources 保留"
    } else {
        $leaf = "wslcui-iso-tmp-$($script:RunId)"
        if (-not (Test-OwnedTempDir $script:TempDir $leaf)) {
            Set-Result "cleanup.tempfiles" "FAIL" "临时目录路径边界检查失败，未删除"
            Add-CleanupItem "tempdir" $script:TempDir "" "IdentityUncertain" "路径不在系统临时目录或目录名不匹配本轮 ID" "人工检查 $($script:TempDir) 后处理"
        } else {
            try {
                if (Test-Path -LiteralPath $script:TempDir) { Remove-Item -LiteralPath $script:TempDir -Recurse -Force }
                if (-not (Test-Path -LiteralPath $script:TempDir)) {
                    Set-Result "cleanup.tempfiles" "PASS" "临时文件目录已删除"
                } else {
                    Set-Result "cleanup.tempfiles" "FAIL" "临时文件目录仍存在"
                }
            } catch {
                Set-Result "cleanup.tempfiles" "FAIL" "临时文件目录删除异常"
            }
        }
    }
}

# ---------------------------------------------------------------------------
# 主流程
# ---------------------------------------------------------------------------
$script:Deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$exitCode = 0
try {
    # 只创建本轮自己的临时目录；不删除任何已有目录
    New-Item -ItemType Directory -Path $script:TempDir -Force | Out-Null
    if (-not (Test-OwnedTempDir $script:TempDir "wslcui-iso-tmp-$($script:RunId)")) {
        throw "临时目录边界校验失败"
    }
    New-Item -ItemType Directory -Path $script:ReportRunDir -Force | Out-Null

    Assert-Continue
    $ver = Invoke-Wslc -Arguments @("--version") -TimeoutMs 10000
    if ($ver.TimedOut -or $ver.StartFailed -or $ver.Exit -ne 0) {
        Set-Result "env.version" "FAIL" "wslc --version 失败（exit=$($ver.Exit), timeout=$($ver.TimedOut)）"
        Stop-Acceptance "wslc 版本读取失败"
    }
    $script:WslcVersion = Get-SafeText ($ver.StdOut -split "`r?`n" | Select-Object -First 1) 80
    Set-Result "env.version" "PASS" $script:WslcVersion

    # 0) 只读预检：镜像必须已经在 CLI 默认会话中，脚本绝不 pull。
    Assert-Continue
    $img = Invoke-Wslc -Arguments @("images", "--no-trunc", "--digests") -TimeoutMs 30000
    if ($img.TimedOut -or $img.StartFailed -or $img.Exit -ne 0) {
        Set-Result "image.preflight" "FAIL" "images 查询失败（exit=$($img.Exit), timeout=$($img.TimedOut)）"
        Stop-Acceptance "镜像列表查询失败"
    }
    $imgRows = @(Parse-ImageList $img.StdOut)
    if ($imgRows.Count -eq 0) {
        Set-Result "image.preflight" "FAIL" "无法解析镜像表头/镜像行为空"
        Stop-Acceptance "镜像表不可用"
    }
    $normTest = $TestImage.ToLowerInvariant() -replace '^sha256:', ''
    $imgMatches = @($imgRows | Where-Object {
        $_.Reference -ieq $TestImage -or $_.Id -eq $normTest -or ($_.Digest.Length -gt 0 -and ($_.Digest.ToLowerInvariant() -replace '^sha256:', '') -eq $normTest)
    })
    if ($imgMatches.Count -eq 0) {
        Set-Result "image.preflight" "FAIL" "测试镜像不在 CLI 默认会话；脚本不会自动拉取"
        Stop-Acceptance "测试镜像不存在"
    }
    $exact = @($imgMatches | Where-Object { $_.Reference -ieq $TestImage })
    $chosen = if ($exact.Count -ge 1) { $exact[0] } else { $imgMatches[0] }
    $sameIdTags = @($imgRows | Where-Object { $_.Id -eq $chosen.Id } | ForEach-Object { $_.Reference })
    $script:TestImageInfo = [ordered]@{
        reference = $chosen.Reference
        id = $chosen.Id
        digest = $chosen.Digest
        sameIdTags = @($sameIdTags)
    }
    Set-Result "image.preflight" "PASS" ("ref={0} id={1}… digest={2}… 同ID标签={3}" -f $chosen.Reference, $chosen.Id.Substring(0, 12), $(if ($chosen.Digest.Length -gt 19) { $chosen.Digest.Substring(0, 19) } else { $chosen.Digest }), $sameIdTags.Count)

    # 1) 名称冲突检查（列表查询失败 → 中止，不假定不存在）
    Assert-Continue
    $list0 = Get-ListContainers
    if (-not $list0.Ok) {
        Set-Result "preflight.names" "FAIL" "list -a --no-trunc 查询失败"
        Stop-Acceptance "容器列表查询失败"
    }
    $conflict = @($list0.Rows | Where-Object { $_.Name -ceq $nameA -or $_.Name -ceq $nameB })
    if ($conflict.Count -gt 0) {
        Set-Result "preflight.names" "FAIL" "计划容器名已存在"
        Stop-Acceptance "名称冲突"
    }
    foreach ($n in @($nameA, $nameB)) {
        $chk = Invoke-Wslc -Arguments @("inspect", $n, "--format", "json") -TimeoutMs 10000
        if (-not $chk.TimedOut -and -not $chk.StartFailed -and $chk.Exit -eq 0) {
            Set-Result "preflight.names" "FAIL" "inspect 发现同名对象"
            Stop-Acceptance "名称冲突"
        }
    }
    if ($UseTemporaryVolume) {
        $vols0 = Get-VolumeNames
        if (-not $vols0.Ok) { Set-Result "preflight.names" "FAIL" "volume ls 查询失败"; Stop-Acceptance "卷列表查询失败" }
        if (@($vols0.Names | Where-Object { $_ -ceq $volName }).Count -gt 0) { Set-Result "preflight.names" "FAIL" "计划卷名已存在"; Stop-Acceptance "卷名冲突" }
    }
    if ($UseTemporaryNetwork) {
        $nets0 = Get-NetworkRows
        if (-not $nets0.Ok) { Set-Result "preflight.names" "FAIL" "network ls 查询失败"; Stop-Acceptance "网络列表查询失败" }
        if (@($nets0.Rows | Where-Object { $_.Name -ceq $netName }).Count -gt 0) { Set-Result "preflight.names" "FAIL" "计划网络名已存在"; Stop-Acceptance "网络名冲突" }
    }
    if ($UseTemporaryHostDir -and (Test-Path -LiteralPath $hostDir)) {
        Set-Result "preflight.names" "FAIL" "计划临时宿主目录已存在"
        Stop-Acceptance "宿主目录冲突"
    }
    Set-Result "preflight.names" "PASS" "本轮唯一名称未被占用，列表查询可用"

    # 2) 可选临时资源（仅在显式开关授权时）
    if (-not $UseTemporaryVolume) {
        Set-Result "resources.volume" "SKIP" "未传入 -UseTemporaryVolume（未授权/未启用）"
    } else {
        Assert-Continue
        $script:Volume = [pscustomobject]@{ Name = $volName; Label = $label; CreatedByRun = $false; IdentityConfirmed = $false }
        $cv = Invoke-Wslc -Arguments @("volume", "create", "-l", $label, $volName) -TimeoutMs 30000
        if ($cv.TimedOut -or $cv.Exit -ne 0) {
            Set-Result "resources.volume" "FAIL" "volume create 失败（exit=$($cv.Exit), timeout=$($cv.TimedOut)）"
            Stop-Acceptance "临时卷创建失败"
        }
        $script:Volume.CreatedByRun = $true
        $vls = Get-VolumeNames
        $insV = Invoke-Wslc -Arguments @("volume", "inspect", $volName, "--format", "json") -TimeoutMs 20000
        $vLabelOk = $false
        if (-not $insV.TimedOut -and $insV.Exit -eq 0) {
            $vo = Get-JsonObjectFromInspect $insV.StdOut
            if ($null -ne $vo -and $null -ne $vo.Labels -and [string]$vo.Labels.'wslcui.isolation.run' -eq $script:RunId) { $vLabelOk = $true }
        }
        if (-not $vls.Ok -or @($vls.Names | Where-Object { $_ -ceq $volName }).Count -ne 1 -or -not $vLabelOk) {
            Set-Result "resources.volume" "FAIL" "临时卷创建后身份/标签复核失败"
            Stop-Acceptance "临时卷身份不确定"
        }
        $script:Volume.IdentityConfirmed = $true
        Set-Result "resources.volume" "PASS" "唯一名称临时卷已创建并复核标签"
    }

    if (-not $UseTemporaryNetwork) {
        Set-Result "resources.network" "SKIP" "未传入 -UseTemporaryNetwork（未授权/未启用）"
    } else {
        Assert-Continue
        $script:Network = [pscustomobject]@{ Name = $netName; Id = ""; Label = $label; CreatedByRun = $false; IdentityConfirmed = $false }
        $cn = Invoke-Wslc -Arguments @("network", "create", "-l", $label, $netName) -TimeoutMs 30000
        if ($cn.TimedOut -or $cn.Exit -ne 0) {
            Set-Result "resources.network" "FAIL" "network create 失败（exit=$($cn.Exit), timeout=$($cn.TimedOut)）"
            Stop-Acceptance "临时网络创建失败"
        }
        $script:Network.CreatedByRun = $true
        $nls = Get-NetworkRows
        $nRow = @($nls.Rows | Where-Object { $_.Name -ceq $netName })
        $insN = Invoke-Wslc -Arguments @("network", "inspect", $netName, "--format", "json") -TimeoutMs 20000
        $nLabelOk = $false
        if (-not $insN.TimedOut -and $insN.Exit -eq 0) {
            $no = Get-JsonObjectFromInspect $insN.StdOut
            if ($null -ne $no -and $null -ne $no.Labels -and [string]$no.Labels.'wslcui.isolation.run' -eq $script:RunId) { $nLabelOk = $true }
        }
        if (-not $nls.Ok -or $nRow.Count -ne 1 -or -not $nLabelOk) {
            Set-Result "resources.network" "FAIL" "临时网络创建后身份/标签复核失败"
            Stop-Acceptance "临时网络身份不确定"
        }
        $script:Network.Id = [string]$nRow[0].Id
        $script:Network.IdentityConfirmed = $true
        Set-Result "resources.network" "PASS" "唯一名称临时网络已创建并复核标签"
    }

    if (-not $UseTemporaryHostDir) {
        Set-Result "resources.hostdir" "SKIP" "未传入 -UseTemporaryHostDir（未授权/未启用）"
    } else {
        Assert-Continue
        $leaf = "wslcui-iso-host-$($script:RunId)"
        if (-not (Test-OwnedTempDir $hostDir $leaf)) {
            Set-Result "resources.hostdir" "FAIL" "临时宿主目录路径边界检查失败"
            Stop-Acceptance "宿主目录边界失败"
        }
        New-Item -ItemType Directory -Path $hostDir -Force | Out-Null
        $script:HostDirCreated = $true
        Set-Content -LiteralPath (Join-Path $hostDir "probe.txt") -Value "wslcui-probe-host" -Encoding ASCII
        Set-Result "resources.hostdir" "PASS" "系统临时目录下本轮唯一宿主目录已创建（边界校验通过）"
    }

    if (-not $UsePortMapping) {
        Set-Result "resources.port" "SKIP" "未传入 -UsePortMapping（未授权/未启用）"
    } else {
        Assert-Continue
        try {
            $listener = New-Object System.Net.Sockets.TcpListener -ArgumentList ([System.Net.IPAddress]::Loopback), 0
            $listener.Start()
            $script:HostPort = $listener.LocalEndpoint.Port
            $listener.Stop()
        } catch {
            Set-Result "resources.port" "FAIL" "无法分配 127.0.0.1 临时端口"
            Stop-Acceptance "端口分配失败"
        }
        Set-Result "resources.port" "PASS" "已分配 127.0.0.1:$($script:HostPort)（由引擎最终判定）"
    }

    # 3) 容器 A：create --cidfile
    Assert-Continue
    $cA = [pscustomobject]@{ Role = "A"; Name = $nameA; Id = ""; Label = $label; CreateAttempted = $false; Removed = $false }
    $script:Containers += $cA
    $cidFileA = Join-Path $script:TempDir "a.cid"
    $cA.CreateAttempted = $true
    $argsA = @("create", "--name", $nameA, "--label", $label, "--cidfile", $cidFileA, $chosen.Reference,
        "sh", "-c", "while true; do echo wslcui-probe-alive; sleep 1; done")
    $cr = Invoke-Wslc -Arguments $argsA -TimeoutMs 60000
    if ($cr.TimedOut) {
        Set-Result "create.cidfile" "FAIL" "create 超时，结果待确认；不重试、不自动删除"
        Stop-Acceptance "create 超时"
    }
    if ($cr.StartFailed -or $cr.Exit -ne 0) {
        Set-Result "create.cidfile" "FAIL" "create 失败（exit=$($cr.Exit)），不重试、不自动删除"
        Stop-Acceptance "create 失败"
    }
    if (-not (Test-Path -LiteralPath $cidFileA -PathType Leaf)) {
        Set-Result "create.cidfile" "FAIL" "create 退出 0 但未生成 cidfile；不按名称删除"
        Stop-Acceptance "缺少 cidfile"
    }
    $rawIdA = (Get-Content -LiteralPath $cidFileA -Raw -ErrorAction SilentlyContinue)
    if ($null -eq $rawIdA) { $rawIdA = "" }
    $idA = $rawIdA.Trim().ToLowerInvariant() -replace '^sha256:', ''
    if ($idA -notmatch '^[0-9a-f]{64}$') {
        Set-Result "create.cidfile" "FAIL" "cidfile 未包含 64 位十六进制完整 ID"
        Stop-Acceptance "cidfile ID 无效"
    }
    $cA.Id = $idA
    Set-Result "create.cidfile" "PASS" "cidfile 含 64 位完整 ID"

    # list 可见性（最多 3 次只读复核）
    $rowA = $null
    for ($i = 0; $i -lt 3 -and $null -eq $rowA; $i++) {
        Assert-Continue
        $lsA = Get-ListContainers
        if ($lsA.Ok) {
            $hit = @($lsA.Rows | Where-Object { $_.Id -eq $idA -and $_.Name -ceq $nameA })
            if ($hit.Count -eq 1) { $rowA = $hit[0] }
        }
        if ($null -eq $rowA -and $i -lt 2) { Start-Sleep -Milliseconds 300 }
    }
    if ($null -eq $rowA) {
        Set-Result "create.list" "FAIL" "list -a --no-trunc 未发现 cidfile 完整 ID 与名称的唯一匹配"
        Stop-Acceptance "创建后列表不可见"
    }
    Set-Result "create.list" "PASS" "完整 ID 与名称在 list -a --no-trunc 中唯一可见"

    $insA = Invoke-Wslc -Arguments @("inspect", $idA, "--format", "json") -TimeoutMs 20000
    if ($insA.TimedOut -or $insA.StartFailed -or $insA.Exit -ne 0) {
        Set-Result "create.identity" "FAIL" "inspect 完整 ID 失败（exit=$($insA.Exit)）"
        Stop-Acceptance "inspect 失败"
    }
    $sumA = Get-InspectSummary $insA.StdOut $idA $nameA
    if (-not (Test-InspectIdentity $sumA $idA $nameA)) {
        Set-Result "create.identity" "FAIL" "inspect 身份字段缺失或不一致，未继续写操作"
        Stop-Acceptance "inspect 身份不一致"
    }
    Set-Result "create.identity" "PASS" "inspect 可解析，身份字段与完整 ID/名称一致"

    # 4) 生命周期：start
    Assert-Continue
    $pre = Get-ContainerState $idA $nameA
    if (-not $pre.Ok) { Set-Result "lifecycle.start" "FAIL" "写前身份复验失败（$($pre.Reason)）"; Stop-Acceptance "写前复验失败" }
    $st = Invoke-Wslc -Arguments @("start", $idA) -TimeoutMs 30000
    if ($st.TimedOut -or $st.StartFailed -or $st.Exit -ne 0) { Set-Result "lifecycle.start" "FAIL" "start 失败（exit=$($st.Exit), timeout=$($st.TimedOut)）"; Stop-Acceptance "start 失败" }
    $post = Get-ContainerState $idA $nameA
    if (-not $post.Ok -or -not (Test-StateRunning $post.Row $post.Summary)) { Set-Result "lifecycle.start" "FAIL" "start 后状态未确认运行"; Stop-Acceptance "start 后状态异常" }
    Set-Result "lifecycle.start" "PASS" "写前/写后身份复验一致；exit=0；状态已运行"

    # 5) 日志历史/最近行数/时间范围
    $logsOk = $false
    $logsCount = 0
    for ($i = 0; $i -lt 8 -and -not $logsOk; $i++) {
        Assert-Continue
        $lg = Invoke-Wslc -Arguments @("logs", "-n", "5", $idA) -TimeoutMs 20000
        if (-not $lg.TimedOut -and -not $lg.StartFailed -and $lg.Exit -eq 0) {
            $lines = @(Get-DataLines $lg.StdOut)
            $logsCount = $lines.Count
            if ($logsCount -gt 0 -and ($lg.StdOut -match 'wslcui-probe-alive')) { $logsOk = $true }
        }
        if (-not $logsOk) { Start-Sleep -Milliseconds 400 }
    }
    if ($logsOk) { Set-Result "logs.history" "PASS" "运行中历史日志读取成功，合成标记可见（$logsCount 行）" }
    else { Set-Result "logs.history" "FAIL" "运行中历史日志读取失败或未观察到合成输出" }

    Assert-Continue
    $lt = Invoke-Wslc -Arguments @("logs", "-n", "1", $idA) -TimeoutMs 20000
    if (-not $lt.TimedOut -and -not $lt.StartFailed -and $lt.Exit -eq 0) {
        $ltCount = @(Get-DataLines $lt.StdOut).Count
        if ($ltCount -eq 1) { Set-Result "logs.tail" "PASS" "-n 1 返回 1 行" }
        else { Set-Result "logs.tail" "FAIL" "-n 1 返回 $ltCount 行（期望 1）" }
    } else { Set-Result "logs.tail" "FAIL" "logs -n 1 失败（exit=$($lt.Exit)）" }

    Assert-Continue
    $until = (Get-Date).ToUniversalTime().AddMinutes(2).ToString("yyyy-MM-ddTHH:mm:ssZ")
    $lr = Invoke-Wslc -Arguments @("logs", "--since", "10m", "--until", $until, "-n", "5", $idA) -TimeoutMs 20000
    if (-not $lr.TimedOut -and -not $lr.StartFailed -and $lr.Exit -eq 0) {
        $lrCount = @(Get-DataLines $lr.StdOut).Count
        if ($lrCount -gt 0) { Set-Result "logs.range" "PASS" "--since/--until 返回 $lrCount 行" }
        else { Set-Result "logs.range" "FAIL" "--since/--until 成功但返回 0 行" }
    } else { Set-Result "logs.range" "FAIL" "logs --since/--until 失败（exit=$($lr.Exit)）" }

    # 6) logs -f 探针
    function Start-FollowToFile([string]$containerId, [string]$tag) {
        $outFile = Join-Path $script:TempDir "$tag.out"
        $errFile = Join-Path $script:TempDir "$tag.err"
        $quoted = @("logs", "-n", "1", "-f", $containerId) | ForEach-Object { ConvertTo-QuotedArg ([string]$_) }
        $p = Start-Process -FilePath $script:WslcPath -ArgumentList ($quoted -join ' ') -PassThru -WindowStyle Hidden -RedirectStandardOutput $outFile -RedirectStandardError $errFile
        return [pscustomobject]@{ Process = $p; OutFile = $outFile; ErrFile = $errFile }
    }

    function Get-FileLineCount([string]$path) {
        try {
            if (-not (Test-Path -LiteralPath $path)) { return 0 }
            $fs = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
            try {
                $sr = New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)
                $content = $sr.ReadToEnd()
                $sr.Dispose()
            } finally { $fs.Dispose() }
            return @(Get-DataLines $content).Count
        } catch { return 0 }
    }

    if ($SkipLogsFollow) {
        Set-Result "logs.follow-active" "SKIP" "按 -SkipLogsFollow 显式跳过"
        Set-Result "logs.follow-stop" "SKIP" "按 -SkipLogsFollow 显式跳过"
    } else {
        Assert-Continue
        $f1 = Start-FollowToFile $idA "follow-active"
        if ($null -eq $f1) { Set-Result "logs.follow-active" "FAIL" "无法启动 logs -f 进程" }
        else {
            $got = $false
            $deadlineF = (Get-Date).AddSeconds(10)
            while ((Get-Date) -lt $deadlineF) {
                Start-Sleep -Milliseconds 250
                if ((Get-FileLineCount $f1.OutFile) -ge 2) { $got = $true; break }
                if ($f1.Process.HasExited) { break }
            }
            $count1 = Get-FileLineCount $f1.OutFile
            if (-not $f1.Process.HasExited) { Stop-TreeByPid $f1.Process.Id; try { [void]$f1.Process.WaitForExit(5000) } catch { } }
            $gone = $false
            try { $gone = $f1.Process.HasExited } catch { $gone = $false }
            try { $f1.Process.Dispose() } catch { }
            if ($got -and $gone) { Set-Result "logs.follow-active" "PASS" "观察到新增输出（共 $count1 行），主动终止后进程已回收" }
            elseif (-not $got) { Set-Result "logs.follow-active" "FAIL" "未在超时内观察到 logs -f 新增输出" }
            else { Set-Result "logs.follow-active" "FAIL" "logs -f 进程终止后仍存活" }
        }

        # stop 期间跟踪进程应自行退出
        Assert-Continue
        $preStop = Get-ContainerState $idA $nameA
        if (-not $preStop.Ok) {
            Set-Result "logs.follow-stop" "FAIL" "stop 前身份复验失败（$($preStop.Reason)）"
            Set-Result "lifecycle.stop" "FAIL" "写前身份复验失败"
        } else {
            $f2 = Start-FollowToFile $idA "follow-stop"
            if ($null -eq $f2) {
                Set-Result "logs.follow-stop" "FAIL" "无法启动 logs -f 进程"
                Set-Result "lifecycle.stop" "NOT RUN" "未执行 stop"
            } else {
                $deadlineF2 = (Get-Date).AddSeconds(8)
                while ((Get-Date) -lt $deadlineF2 -and (Get-FileLineCount $f2.OutFile) -lt 1 -and -not $f2.Process.HasExited) {
                    Start-Sleep -Milliseconds 250
                }
                $sres = Invoke-Wslc -Arguments @("stop", "-t", "5", $idA) -TimeoutMs 30000
                if ($sres.TimedOut -or $sres.StartFailed -or $sres.Exit -ne 0) {
                    Set-Result "lifecycle.stop" "FAIL" "stop 失败（exit=$($sres.Exit), timeout=$($sres.TimedOut)）"
                    Set-Result "logs.follow-stop" "FAIL" "stop 未成功，无法验证跟踪退出"
                    if (-not $f2.Process.HasExited) { Stop-TreeByPid $f2.Process.Id; try { [void]$f2.Process.WaitForExit(5000) } catch { } }
                    try { $f2.Process.Dispose() } catch { }
                } else {
                    $exitedNaturally = $f2.Process.WaitForExit(12000)
                    if (-not $exitedNaturally) { Stop-TreeByPid $f2.Process.Id; try { [void]$f2.Process.WaitForExit(5000) } catch { } }
                    try { $f2.Process.Dispose() } catch { }
                    $postStop = Get-ContainerState $idA $nameA
                    $stopped = $postStop.Ok -and -not (Test-StateRunning $postStop.Row $postStop.Summary)
                    if ($stopped) { Set-Result "lifecycle.stop" "PASS" "stop exit=0；写后身份复验一致；状态已停止" }
                    else { Set-Result "lifecycle.stop" "FAIL" "stop 返回 0 但状态未确认停止" }
                    if ($exitedNaturally -and $stopped) { Set-Result "logs.follow-stop" "PASS" "容器停止后 logs -f 自行退出" }
                    elseif (-not $exitedNaturally) { Set-Result "logs.follow-stop" "FAIL" "容器已停止但 logs -f 进程 12 秒内未退出（已强制终止）" }
                    else { Set-Result "logs.follow-stop" "FAIL" "stop 后状态未确认，无法判定跟踪退出语义" }
                }
            }
        }
    }

    # 7) 停止后再次 start / restart
    Assert-Continue
    $pre = Get-ContainerState $idA $nameA
    if (-not $pre.Ok) { Set-Result "lifecycle.start-again" "FAIL" "写前身份复验失败（$($pre.Reason)）"; Stop-Acceptance "写前复验失败" }
    $sa = Invoke-Wslc -Arguments @("start", $idA) -TimeoutMs 30000
    $post = Get-ContainerState $idA $nameA
    if (-not $sa.TimedOut -and -not $sa.StartFailed -and $sa.Exit -eq 0 -and $post.Ok -and (Test-StateRunning $post.Row $post.Summary)) {
        Set-Result "lifecycle.start-again" "PASS" "停止后再次 start exit=0，状态已运行"
    } else { Set-Result "lifecycle.start-again" "FAIL" "停止后再次 start 失败（exit=$($sa.Exit)）" }

    Assert-Continue
    $preR = Get-ContainerState $idA $nameA
    if (-not $preR.Ok) { Set-Result "lifecycle.restart" "FAIL" "写前身份复验失败（$($preR.Reason)）"; Stop-Acceptance "写前复验失败" }
    $rs = Invoke-Wslc -Arguments @("restart", $idA) -TimeoutMs 30000
    $postR = Get-ContainerState $idA $nameA
    if (-not $rs.TimedOut -and -not $rs.StartFailed -and $rs.Exit -eq 0 -and $postR.Ok -and (Test-StateRunning $postR.Row $postR.Summary)) {
        Set-Result "lifecycle.restart" "PASS" "restart exit=0，写后身份一致且状态运行"
    } else { Set-Result "lifecycle.restart" "FAIL" "restart 失败或状态未确认运行（exit=$($rs.Exit)）" }

    # 8) 可选 exec / cp / attach
    if (-not $UseExec) {
        Set-Result "lifecycle.exec" "SKIP" "未传入 -UseExec（未授权/未启用）"
    } else {
        Assert-Continue
        $preE = Get-ContainerState $idA $nameA
        if (-not $preE.Ok) { Set-Result "lifecycle.exec" "FAIL" "写前身份复验失败（$($preE.Reason)）" }
        else {
            $ex = Invoke-Wslc -Arguments @("exec", $idA, "/bin/echo", "wslcui-probe-exec") -TimeoutMs 20000
            if (-not $ex.TimedOut -and -not $ex.StartFailed -and $ex.Exit -eq 0 -and $ex.StdOut -match 'wslcui-probe-exec') {
                Set-Result "lifecycle.exec" "PASS" "exec 完整 ID 返回 0 且合成标记可见"
            } else { Set-Result "lifecycle.exec" "FAIL" "exec 失败（exit=$($ex.Exit), timeout=$($ex.TimedOut)）" }
        }
    }
    if (-not $UseCp) {
        Set-Result "lifecycle.cp" "SKIP" "未传入 -UseCp（未授权/未启用）"
    } else {
        Assert-Continue
        $preC = Get-ContainerState $idA $nameA
        if (-not $preC.Ok) { Set-Result "lifecycle.cp" "FAIL" "写前身份复验失败（$($preC.Reason)）" }
        else {
            $src = Join-Path $script:TempDir "probe.txt"
            $back = Join-Path $script:TempDir "probe-back.txt"
            Set-Content -LiteralPath $src -Value "wslcui-probe-cp" -Encoding ASCII -NoNewline
            $up = Invoke-Wslc -Arguments @("container", "cp", $src, "${idA}:/tmp/") -TimeoutMs 20000
            if ($up.TimedOut -or $up.StartFailed -or $up.Exit -ne 0) { Set-Result "lifecycle.cp" "FAIL" "上传 cp 失败（exit=$($up.Exit)）" }
            else {
                $down = Invoke-Wslc -Arguments @("container", "cp", "${idA}:/tmp/probe.txt", $back) -TimeoutMs 20000
                if (-not $down.TimedOut -and -not $down.StartFailed -and $down.Exit -eq 0 -and (Test-Path -LiteralPath $back)) {
                    $content = ""
                    try { $content = Get-Content -LiteralPath $back -Raw } catch { }
                    if ($content -eq "wslcui-probe-cp") { Set-Result "lifecycle.cp" "PASS" "cp 上传/下载往返内容一致" }
                    else { Set-Result "lifecycle.cp" "FAIL" "cp 往返内容不一致" }
                } else { Set-Result "lifecycle.cp" "FAIL" "下载 cp 失败（exit=$($down.Exit)）" }
            }
        }
    }
    Set-Result "lifecycle.attach" "SKIP" "交互式 attach/ConPTY 未在本脚本自动化；需在授权环境单独验证（本机 ConPTY 预检见 Verify）"

    # 9) 停止并移除容器 A
    Assert-Continue
    $preF = Get-ContainerState $idA $nameA
    if (-not $preF.Ok) { Set-Result "lifecycle.stop-final" "FAIL" "写前身份复验失败（$($preF.Reason)）" }
    else {
        $sf = Invoke-Wslc -Arguments @("stop", "-t", "5", $idA) -TimeoutMs 30000
        $postF = Get-ContainerState $idA $nameA
        if (-not $sf.TimedOut -and -not $sf.StartFailed -and $sf.Exit -eq 0 -and $postF.Ok -and -not (Test-StateRunning $postF.Row $postF.Summary)) {
            Set-Result "lifecycle.stop-final" "PASS" "stop exit=0，写后身份一致且状态停止"
        } else { Set-Result "lifecycle.stop-final" "FAIL" "最终 stop 失败或状态未确认（exit=$($sf.Exit)）" }
    }
    Assert-Continue
    if ($KeepResources) {
        Set-Result "lifecycle.remove" "SKIP" "按 -KeepResources 保留容器 A"
    } else {
        [void](Remove-ContainerVerified $cA "lifecycle.remove")
    }

    # 10) 容器 B：run -d（可选资源挂载）
    Assert-Continue
    $cB = [pscustomobject]@{ Role = "B"; Name = $nameB; Id = ""; Label = $label; CreateAttempted = $false; Removed = $false }
    $script:Containers += $cB
    $cidFileB = Join-Path $script:TempDir "b.cid"
    $argsB = @("run", "-d", "--name", $nameB, "--label", $label, "--cidfile", $cidFileB)
    if ($UsePortMapping) { $argsB += @("-p", "127.0.0.1:$($script:HostPort):80/tcp") }
    if ($UseTemporaryVolume) { $argsB += @("--mount", "type=volume,source=$volName,target=/wslcui-probe") }
    if ($UseTemporaryNetwork) { $argsB += @("--network", $netName) }
    if ($UseTemporaryHostDir) { $argsB += @("--mount", "type=bind,source=$hostDir,target=/wslcui-probe-host,readonly") }
    $argsB += @($chosen.Reference, "sh", "-c", "while true; do echo wslcui-probe-run; sleep 1; done")
    $cB.CreateAttempted = $true
    $rr = Invoke-Wslc -Arguments $argsB -TimeoutMs 60000
    if ($rr.TimedOut) {
        Set-Result "run.cidfile" "FAIL" "run -d 超时，结果待确认；不重试、不自动删除"
        Stop-Acceptance "run -d 超时"
    }
    if ($rr.StartFailed -or $rr.Exit -ne 0) {
        Set-Result "run.cidfile" "FAIL" "run -d 失败（exit=$($rr.Exit)），不重试、不自动删除"
        Stop-Acceptance "run -d 失败"
    }
    if (-not (Test-Path -LiteralPath $cidFileB -PathType Leaf)) {
        Set-Result "run.cidfile" "FAIL" "run -d 退出 0 但未生成 cidfile；不按名称删除"
        Stop-Acceptance "缺少 cidfile"
    }
    $rawIdB = (Get-Content -LiteralPath $cidFileB -Raw -ErrorAction SilentlyContinue)
    if ($null -eq $rawIdB) { $rawIdB = "" }
    $idB = $rawIdB.Trim().ToLowerInvariant() -replace '^sha256:', ''
    if ($idB -notmatch '^[0-9a-f]{64}$') {
        Set-Result "run.cidfile" "FAIL" "cidfile 未包含 64 位十六进制完整 ID"
        Stop-Acceptance "cidfile ID 无效"
    }
    $cB.Id = $idB
    Set-Result "run.cidfile" "PASS" "run -d cidfile 含 64 位完整 ID"

    $rowB = $null
    for ($i = 0; $i -lt 3 -and $null -eq $rowB; $i++) {
        Assert-Continue
        $lsB = Get-ListContainers
        if ($lsB.Ok) {
            $hit = @($lsB.Rows | Where-Object { $_.Id -eq $idB -and $_.Name -ceq $nameB })
            if ($hit.Count -eq 1) { $rowB = $hit[0] }
        }
        if ($null -eq $rowB -and $i -lt 2) { Start-Sleep -Milliseconds 300 }
    }
    if ($null -eq $rowB) {
        Set-Result "run.identity" "FAIL" "run -d 后列表未发现完整 ID 与名称的唯一匹配"
        Stop-Acceptance "run 后列表不可见"
    }
    $insB = Invoke-Wslc -Arguments @("inspect", $idB, "--format", "json") -TimeoutMs 20000
    if ($insB.TimedOut -or $insB.StartFailed -or $insB.Exit -ne 0) {
        Set-Result "run.identity" "FAIL" "inspect 完整 ID 失败（exit=$($insB.Exit)）"
        Set-Result "diagnostics.inspect" "FAIL" "inspect 失败"
        Stop-Acceptance "inspect 失败"
    }
    $sumB = Get-InspectSummary $insB.StdOut $idB $nameB
    if (-not (Test-InspectIdentity $sumB $idB $nameB)) {
        Set-Result "run.identity" "FAIL" "inspect 身份字段缺失或不一致"
        Set-Result "diagnostics.inspect" "FAIL" "inspect 身份字段缺失或不一致"
        Stop-Acceptance "inspect 身份不一致"
    }
    Set-Result "run.identity" "PASS" "run -d 列表与 inspect 身份一致"
    Set-Result "diagnostics.inspect" "PASS" "inspect JSON 可解析且身份一致"

    if (Test-StateRunning $rowB $sumB) { Set-Result "run.running" "PASS" "run -d 后状态为运行中" }
    else { Set-Result "run.running" "FAIL" "run -d 后状态未确认运行" }

    $runLogsOk = $false
    $runLogsCount = 0
    for ($i = 0; $i -lt 8 -and -not $runLogsOk; $i++) {
        Assert-Continue
        $lgB = Invoke-Wslc -Arguments @("logs", "-n", "5", $idB) -TimeoutMs 20000
        if (-not $lgB.TimedOut -and -not $lgB.StartFailed -and $lgB.Exit -eq 0) {
            $runLogsCount = @(Get-DataLines $lgB.StdOut).Count
            if ($runLogsCount -gt 0 -and ($lgB.StdOut -match 'wslcui-probe-run')) { $runLogsOk = $true }
        }
        if (-not $runLogsOk) { Start-Sleep -Milliseconds 400 }
    }
    if ($runLogsOk) { Set-Result "run.logs-history" "PASS" "run -d 容器历史日志读取成功（$runLogsCount 行）" }
    else { Set-Result "run.logs-history" "FAIL" "run -d 容器历史日志读取失败或未观察到合成输出" }

    # 诊断字段核对（白名单投影）
    $script:DiagnosticsSummary = [ordered]@{
        fields = $sumB.Fields
        safe = $sumB.Safe
        ports = @($sumB.Ports)
        networks = @($sumB.Networks)
        mounts = @($sumB.Mounts)
    }
    $coreProblems = @()
    if (-not $sumB.StatePresent) { $coreProblems += "State" }
    else {
        if (-not $sumB.StatusPresent) { $coreProblems += "State.Status" }
        if (-not $sumB.RunningPresent) { $coreProblems += "State.Running" }
        if (-not $sumB.ExitCodePresent) { $coreProblems += "State.ExitCode" }
    }
    $invalidFields = @()
    $missingFields = @()
    foreach ($key in $sumB.Fields.Keys) {
        $val = [string]$sumB.Fields[$key]
        if ($val -eq "Invalid") { $invalidFields += $key }
        elseif ($val -eq "Missing") { $missingFields += $key }
    }
    if ($coreProblems.Count -gt 0 -or $invalidFields.Count -gt 0) {
        $detail = @()
        if ($coreProblems.Count -gt 0) { $detail += "核心字段缺失/无效: " + ($coreProblems -join ", ") }
        if ($invalidFields.Count -gt 0) { $detail += "无效字段: " + ($invalidFields -join ", ") }
        Set-Result "diagnostics.fields" "FAIL" ($detail -join "；")
    } elseif ($missingFields.Count -gt 0) {
        Set-Result "diagnostics.fields" "SKIP" ("核心字段可用；后端未返回/未配置字段: " + ($missingFields -join ", "))
    } else {
        Set-Result "diagnostics.fields" "PASS" "白名单字段全部可用且类型有效"
    }

    # 可选资源映射核对
    if (-not ($UsePortMapping -or $UseTemporaryVolume -or $UseTemporaryNetwork -or $UseTemporaryHostDir)) {
        Set-Result "run.resources" "SKIP" "未请求临时卷/网络/宿主目录/端口"
    } else {
        $resProblems = @()
        if ($UsePortMapping) {
            if ([string]$sumB.Fields["Ports"] -ne "Present") { $resProblems += "inspect 未返回 Ports，无法核对端口映射" }
            else {
                $hitPort = @($sumB.Ports | Where-Object { $_.HostPort -eq [string]$script:HostPort })
                if ($hitPort.Count -lt 1) { $resProblems += "inspect Ports 未包含已分配宿主端口" }
            }
        }
        if ($UseTemporaryVolume) {
            if ([string]$sumB.Fields["Mounts"] -ne "Present") { $resProblems += "inspect 未返回 Mounts，无法核对卷挂载" }
            else {
                $hitMount = @($sumB.Mounts | Where-Object { $_.Destination -eq "/wslcui-probe" -and $_.Name -eq $volName })
                if ($hitMount.Count -lt 1) { $resProblems += "inspect Mounts 未包含临时卷挂载" }
            }
        }
        if ($UseTemporaryHostDir) {
            if ([string]$sumB.Fields["Mounts"] -ne "Present") { $resProblems += "inspect 未返回 Mounts，无法核对宿主目录挂载" }
            else {
                $hitBind = @($sumB.Mounts | Where-Object { $_.Destination -eq "/wslcui-probe-host" -and $_.Type -eq "bind" })
                if ($hitBind.Count -lt 1) { $resProblems += "inspect Mounts 未包含 bind 宿主目录挂载" }
            }
        }
        if ($UseTemporaryNetwork) {
            if ([string]$sumB.Fields["NetworkSettings.Networks"] -ne "Present") { $resProblems += "inspect 未返回 Networks，无法核对临时网络" }
            else {
                $hitNet = @($sumB.Networks | Where-Object { $_.Name -eq $netName })
                if ($hitNet.Count -lt 1) { $resProblems += "inspect Networks 未包含临时网络" }
            }
        }
        if ($resProblems.Count -eq 0) { Set-Result "run.resources" "PASS" "已授权资源的端口/挂载/网络映射经 inspect 核对一致" }
        else { Set-Result "run.resources" "FAIL" ($resProblems -join "；") }
    }

    # 11) 已停止容器历史日志 + 移除 B
    Assert-Continue
    $preSB = Get-ContainerState $idB $nameB
    if (-not $preSB.Ok) {
        Set-Result "logs.exited-history" "FAIL" "stop 前身份复验失败（$($preSB.Reason)）"
    } else {
        $sB = Invoke-Wslc -Arguments @("stop", "-t", "5", $idB) -TimeoutMs 30000
        $postSB = Get-ContainerState $idB $nameB
        if ($sB.TimedOut -or $sB.StartFailed -or $sB.Exit -ne 0 -or -not $postSB.Ok -or (Test-StateRunning $postSB.Row $postSB.Summary)) {
            Set-Result "logs.exited-history" "FAIL" "run -d 容器停止失败或状态未确认（exit=$($sB.Exit)）"
        } else {
            $lgEx = Invoke-Wslc -Arguments @("logs", "-n", "5", $idB) -TimeoutMs 20000
            if (-not $lgEx.TimedOut -and -not $lgEx.StartFailed -and $lgEx.Exit -eq 0) {
                $exCount = @(Get-DataLines $lgEx.StdOut).Count
                if ($exCount -gt 0 -and ($lgEx.StdOut -match 'wslcui-probe-run')) { Set-Result "logs.exited-history" "PASS" "已停止容器历史日志读取成功（$exCount 行）" }
                else { Set-Result "logs.exited-history" "FAIL" "已停止容器 logs 返回 0 但无合成日志行" }
            } else { Set-Result "logs.exited-history" "FAIL" "已停止容器 logs 失败（exit=$($lgEx.Exit)）" }
        }
    }
    Assert-Continue
    if ($KeepResources) {
        Set-Result "run.remove" "SKIP" "按 -KeepResources 保留容器 B"
    } else {
        [void](Remove-ContainerVerified $cB "run.remove")
    }
}
catch {
    $msg = ""
    try { $msg = [string]$_.Exception.Message } catch { $msg = "" }
    if ($msg -ne "ABORT") {
        if ([string]::IsNullOrWhiteSpace($script:AbortReason)) { $script:AbortReason = "脚本异常中止" }
    }
}
finally {
    try { Invoke-Cleanup } catch {
        foreach ($id in @("cleanup.containers", "cleanup.volume", "cleanup.network", "cleanup.hostdir", "cleanup.tempfiles")) {
            $item = $script:ResultIndex[$id]
            if ($item.status -eq "NOT RUN") { Set-Result $id "FAIL" "清理阶段异常" }
        }
        Add-CleanupItem "internal" "" "" "CleanupFailed" "清理阶段异常" "人工检查本轮资源（运行 ID $($script:RunId)）"
    }

    # 汇总
    $pass = @($script:Results | Where-Object { $_.status -eq "PASS" }).Count
    $fail = @($script:Results | Where-Object { $_.status -eq "FAIL" }).Count
    $skip = @($script:Results | Where-Object { $_.status -eq "SKIP" }).Count
    $notRun = @($script:Results | Where-Object { $_.status -eq "NOT RUN" }).Count
    $cleanupFailed = @($script:CleanupItems | Where-Object { $_.status -in @("CleanupFailed", "IdentityUncertain") }).Count
    $overall = if ($fail -eq 0 -and $notRun -eq 0 -and $cleanupFailed -eq 0) { "PASS" } else { "FAIL" }
    $exitCode = if ($overall -eq "PASS") { 0 } else { 1 }

    $report = [ordered]@{
        schemaVersion = 1
        tool = "scripts/verify-container-isolation.ps1"
        runId = $script:RunId
        startedAt = $script:StartedAt
        finishedAt = (Get-Date).ToString("o")
        isolationScope = $IsolationScope
        abortReason = $script:AbortReason
        environment = [ordered]@{
            os = [System.Environment]::OSVersion.VersionString
            wslcVersion = $(if ($script:WslcVersion) { $script:WslcVersion } else { "" })
        }
        testImage = $script:TestImageInfo
        options = [ordered]@{
            useTemporaryVolume = [bool]$UseTemporaryVolume
            useTemporaryNetwork = [bool]$UseTemporaryNetwork
            useTemporaryHostDir = [bool]$UseTemporaryHostDir
            usePortMapping = [bool]$UsePortMapping
            useExec = [bool]$UseExec
            useCp = [bool]$UseCp
            skipLogsFollow = [bool]$SkipLogsFollow
            keepResources = [bool]$KeepResources
            timeoutSeconds = $TimeoutSeconds
        }
        summary = [ordered]@{
            pass = $pass; fail = $fail; skip = $skip; notRun = $notRun; total = $script:Results.Count; overall = $overall
        }
        results = @($script:Results.ToArray())
        diagnostics = $script:DiagnosticsSummary
        cleanup = [ordered]@{
            overall = $(if ($cleanupFailed -eq 0) { "PASS" } else { "FAIL" })
            items = @($script:CleanupItems.ToArray())
            manualRecovery = @($script:ManualRecovery.ToArray())
        }
    }

    # 写报告（只写本轮唯一子目录，不删除任何已有文件）
    try {
        New-Item -ItemType Directory -Path $script:ReportRunDir -Force | Out-Null
        $jsonText = $report | ConvertTo-Json -Depth 12
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        [IO.File]::WriteAllText((Join-Path $script:ReportRunDir "summary.json"), $jsonText, $utf8)

        $txt = New-Object System.Collections.Generic.List[string]
        $txt.Add("wslcUI 隔离环境验收摘要")
        $txt.Add("runId: $($script:RunId)")
        $txt.Add("scope: $IsolationScope")
        $txt.Add("overall: $overall  (PASS=$pass FAIL=$fail SKIP=$skip NOT RUN=$notRun)")
        if ($script:AbortReason) { $txt.Add("abort: $($script:AbortReason)") }
        $txt.Add("")
        foreach ($r in $script:Results) {
            $txt.Add(("[{0}] {1} - {2}" -f $r.status, $r.id, $r.detail))
        }
        $txt.Add("")
        $txt.Add("清理结果：")
        if ($script:CleanupItems.Count -eq 0) { $txt.Add("  （无本轮资源需要清理）") }
        foreach ($ci in $script:CleanupItems) {
            $txt.Add(("  [{0}] {1} {2} {3} - {4}" -f $ci.status, $ci.kind, $ci.name, $ci.id, $ci.detail))
        }
        if ($script:ManualRecovery.Count -gt 0) {
            $txt.Add("")
            $txt.Add("人工处理信息：")
            foreach ($m in $script:ManualRecovery) { $txt.Add("  - $m") }
        }
        $txt.Add("")
        $txt.Add("报告目录: $($script:ReportRunDir)")
        [IO.File]::WriteAllText((Join-Path $script:ReportRunDir "summary.txt"), (($txt.ToArray()) -join "`r`n"), $utf8)
    } catch { }

    Write-Host ""
    Write-Host "=== wslcUI 隔离验收摘要（$($script:RunId)）==="
    foreach ($r in $script:Results) {
        Write-Host ("[{0}] {1} - {2}" -f $r.status, $r.id, $r.detail)
    }
    Write-Host ("汇总：PASS={0} FAIL={1} SKIP={2} NOT RUN={3} overall={4}" -f $pass, $fail, $skip, $notRun, $overall)
    Write-Host ("报告：{0}" -f $script:ReportRunDir)
}

exit $exitCode
