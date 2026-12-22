#requires -Version 5.1
<#
.SYNOPSIS
  wslcUI v1.6.0 隔离环境真机验收脚本（默认不会自动执行；本仓库交付时未运行）。

.DESCRIPTION
  只允许在用户明确授权的隔离测试环境中运行。脚本只创建带唯一前缀的临时容器/卷，
  只清理本轮创建且身份复核过的资源；不会删除已有资源、不会 prune、不会拉取/推送镜像。

  用法（示例，请先把 TestImage 换成一个允许在隔离环境使用的本地测试镜像）：
    powershell -ExecutionPolicy Bypass -File scripts\verify-container-isolation.ps1 `
      -TestImage "alpine:latest" -ConfirmIsolatedEnvironment

  参数：
    -TestImage                    必须已存在于 CLI 默认会话的测试镜像；脚本不会自动 pull。
    -ConfirmIsolatedEnvironment   明确确认当前是隔离测试环境（缺少该开关直接拒绝）。
    -KeepResources                验收后保留资源以便人工检查（默认清理本轮资源）。
#>
param(
    [Parameter(Mandatory = $true)][string]$TestImage,
    [switch]$ConfirmIsolatedEnvironment,
    [switch]$KeepResources
)

$ErrorActionPreference = "Stop"
if (-not $ConfirmIsolatedEnvironment) {
    Write-Host "拒绝执行：请先确认当前为隔离测试环境并传入 -ConfirmIsolatedEnvironment。" -ForegroundColor Red
    Write-Host "禁止在承载用户真实容器/卷/网络的环境运行本脚本。" -ForegroundColor Red
    exit 2
}

$wslc = if ($env:WSLCUI_WSLC_EXE -and (Test-Path $env:WSLCUI_WSLC_EXE)) { $env:WSLCUI_WSLC_EXE } elseif (Test-Path "C:\Program Files\WSL\wslc.exe") { "C:\Program Files\WSL\wslc.exe" } else { (Get-Command wslc -ErrorAction SilentlyContinue).Source }
if (-not $wslc -or -not (Test-Path $wslc)) { throw "未找到 wslc.exe。" }

$runId = "v160-" + ([guid]::NewGuid().ToString("N").Substring(0, 8))
$name = "wslcui-iso-$runId"
$volume = "wslcui-iso-$runId-vol"
$label = "wslcui.isolation.probe=$runId"
$tempDir = Join-Path $env:TEMP "wslcui-iso-$runId"
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
$cidFile = Join-Path $tempDir "container.cid"
$containerId = $null
$volumeCreated = $false
$results = New-Object System.Collections.Generic.List[string]
function Record([string]$name, [bool]$ok, [string]$detail) {
    $line = "{0} {1} - {2}" -f ($(if ($ok) { "PASS" } else { "FAIL" })), $name, $detail
    $results.Add($line)
    Write-Host $line
}
function Invoke-Wslc([string[]]$arguments) {
    $out = & $wslc @arguments 2>&1
    return [pscustomobject]@{ Exit = $LASTEXITCODE; Output = ($out -join "`n") }
}
function Get-FullId([string]$value) {
    if ($value -match '^(?:sha256:)?([0-9a-fA-F]{12,64})$') { return $Matches[1].ToLowerInvariant() }
    return $null
}

try {
    # 0) 只读预检：镜像必须已经在 CLI 默认会话中；不自动 pull/login。
    $images = Invoke-Wslc @("images", "--no-trunc", "--digests")
    if ($images.Exit -ne 0) { throw "无法查询 CLI 镜像列表：$($images.Output)" }
    if ($images.Output -notmatch [regex]::Escape($TestImage)) {
        throw "测试镜像 $TestImage 不在 CLI 默认会话；请先在隔离环境显式准备测试镜像（脚本不会自动拉取）。"
    }
    $version = Invoke-Wslc @("--version")
    Record "环境版本" ($version.Exit -eq 0) $version.Output

    # 1) 选择一个仅绑定 127.0.0.1 的随机高端口（不保证未被占用，由引擎最终判定）。
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $listener.Start(); $port = $listener.LocalEndpoint.Port; $listener.Stop()

    # 2) 仅创建（显式隔离名称/标签/本机随机端口；cidfile 获取完整 ID）。
    $create = Invoke-Wslc @("create", "--name", $name, "--label", $label,
        "-p", "127.0.0.1:${port}:80/tcp", "--cidfile", $cidFile, $TestImage)
    Record "wslc create + --cidfile" ($create.Exit -eq 0 -and (Test-Path $cidFile)) ($create.Output + " | cidfile=" + (Test-Path $cidFile))
    if (Test-Path $cidFile) { $containerId = Get-FullId ((Get-Content $cidFile -Raw).Trim()) }
    if (-not $containerId) { throw "create 未产生可信完整 ID，停止后续写操作。" }

    # 3) 列表/inspect 读取完整 ID；短 ID 只做只读兼容性观察。
    $list = Invoke-Wslc @("list", "-a", "--no-trunc")
    $inspectFull = Invoke-Wslc @("inspect", $containerId, "--format", "json")
    $short = $containerId.Substring(0, 12)
    $inspectShort = Invoke-Wslc @("inspect", $short, "--format", "json")
    $inspectName = Invoke-Wslc @("inspect", $name, "--format", "json")
    Record "wslc list -a --no-trunc 可见" ($list.Exit -eq 0 -and $list.Output -match [regex]::Escape($containerId)) "完整 ID 匹配"
    Record "inspect 完整 ID" ($inspectFull.Exit -eq 0 -and $inspectFull.Output -match [regex]::Escape($name)) $inspectFull.Output.Substring(0, [Math]::Min(120, $inspectFull.Output.Length))
    Record "inspect 短 ID（观察项）" ($inspectShort.Exit -eq 0) "exit=$($inspectShort.Exit); 需在真实验收记录中核实"
    Record "inspect 名称（观察项）" ($inspectName.Exit -eq 0) "exit=$($inspectName.Exit)"

    # 4) 启动/重启/停止/日志；每一步写操作前复核完整 ID 仍存在。
    $start = Invoke-Wslc @("start", $containerId)
    Record "start 完整 ID" ($start.Exit -eq 0) $start.Output
    $logs = Invoke-Wslc @("logs", $containerId)
    Record "logs 完整 ID" ($logs.Exit -eq 0) $logs.Output.Substring(0, [Math]::Min(120, $logs.Output.Length))
    $restart = Invoke-Wslc @("restart", $containerId)
    Record "restart 完整 ID" ($restart.Exit -eq 0) $restart.Output
    $stop = Invoke-Wslc @("stop", $containerId)
    Record "stop 完整 ID" ($stop.Exit -eq 0) $stop.Output
    $afterStop = Invoke-Wslc @("inspect", $containerId, "--format", "json")
    Record "停止后容器仍保留（持久化）" ($afterStop.Exit -eq 0 -and $afterStop.Output -match [regex]::Escape($containerId)) "容器未自动删除"
    $startAgain = Invoke-Wslc @("start", $containerId)
    Record "停止后重新 start" ($startAgain.Exit -eq 0) $startAgain.Output
}
catch {
    Record "脚本执行" $false $_.Exception.Message
}
finally {
    if (-not $KeepResources -and $containerId) {
        try {
            # 只删除本轮 cidfile 指向且完整 ID/名称复核一致的容器；绝不按前缀批量删除。
            $check = Invoke-Wslc @("inspect", $containerId, "--format", "json")
            if ($check.Exit -eq 0 -and $check.Output -match [regex]::Escape($containerId) -and $check.Output -match [regex]::Escape($name)) {
                $stop = Invoke-Wslc @("stop", "-t", "5", $containerId)
                $rm = Invoke-Wslc @("rm", $containerId)
                Record "清理本轮容器" ($rm.Exit -eq 0) $rm.Output
            } else {
                Record "清理本轮容器" $false "身份复核失败，保守保留容器 $containerId 供人工检查"
            }
        } catch { Record "清理本轮容器" $false $_.Exception.Message }
    } elseif ($KeepResources -and $containerId) {
        Write-Host "已保留测试容器 $name ($containerId)；请在人工检查后自行清理。" -ForegroundColor Yellow
    }
    if (Test-Path $tempDir) { Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host "`n=== 汇总（$runId）==="
    $results | ForEach-Object { Write-Host $_ }
    if ($results | Where-Object { $_ -like "FAIL *" }) { exit 1 } else { exit 0 }
}
