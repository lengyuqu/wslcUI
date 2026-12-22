using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using wslcUI.Models;

namespace wslcUI.Services;

/// <summary>
/// 白名单式解析 <c>wslc inspect &lt;id&gt; --format json</c>。
///
/// <para>
/// 真实证据：wslc 2.9.9 实测夹具只确认了 <c>Name</c> 与 <c>Mounts[]</c>
/// （Destination / Name / ReadWrite / Source / Type）。v1.9.0 新增的生命周期、健康、
/// 网络、端口与资源字段按兼容性映射解析，**尚未在真实 wslc 3.1.0 容器上逐项验证**；
/// 缺失、null、错误类型或未知字段只导致对应字段“不可用/无效”，不会抛到 UI 或编造值。
/// </para>
/// <para>
/// 隐私：只读取白名单字段。Env / Cmd / Args / Labels / Path / State.Error /
/// Health.Log.Output 等敏感原文既不进入模型，也不进入异常或日志。JSON 解析失败时
/// 异常消息固定，不带输出片段。
/// </para>
/// </summary>
internal static class ContainerInspectParser
{
    private const int MaxTextLength = 256;
    private const int MaxPathLength = 1024;

    internal static ContainerInspectSnapshot ParseSnapshot(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            throw new InvalidOperationException("wslc inspect 返回空输出，未取得可验证的诊断数据。");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(output);
        }
        catch (JsonException)
        {
            // 不携带原始输出片段，也不包装含片段的底层异常消息。
            throw new InvalidOperationException("wslc inspect 的输出不是有效 JSON，未取得可验证的诊断数据。");
        }

        using (doc)
        {
            var root = doc.RootElement;
            JsonElement container;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var length = root.GetArrayLength();
                if (length != 1)
                    throw new InvalidOperationException("wslc inspect 未返回唯一容器对象，无法确认诊断目标。");
                container = root[0];
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                container = root;
            }
            else
            {
                throw new InvalidOperationException("wslc inspect 输出根不是容器对象或单元素数组，无法解析诊断数据。");
            }

            if (container.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("wslc inspect 返回的容器对象格式无效，无法解析诊断数据。");

            return ParseContainer(container);
        }
    }

    /// <summary>兼容旧挂载解析：空输出/非对象根返回空列表；单个对象与数组都接受。</summary>
    internal static IReadOnlyList<ContainerMount> ParseMountsLenient(string output)
    {
        var result = new List<ContainerMount>();
        if (string.IsNullOrWhiteSpace(output)) return result;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(output);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("wslc inspect 的输出不是有效 JSON，无法读取挂载信息。");
        }

        using (doc)
        {
            var root = doc.RootElement;
            IEnumerable<JsonElement> objects;
            if (root.ValueKind == JsonValueKind.Array) objects = root.EnumerateArray();
            else if (root.ValueKind == JsonValueKind.Object) objects = new[] { root };
            else objects = Array.Empty<JsonElement>();

            foreach (var c in objects)
            {
                if (c.ValueKind != JsonValueKind.Object) continue;
                var mounts = ParseMountsFromContainer(c, out _, out _);
                result.AddRange(mounts);
            }
        }
        return result;
    }

    private static ContainerInspectSnapshot ParseContainer(JsonElement c)
    {
        var missing = new List<string>();
        var invalid = new List<string>();
        var notes = new List<string>();
        void Miss(string field) { if (!missing.Contains(field)) missing.Add(field); }
        void Bad(string field) { if (!invalid.Contains(field)) invalid.Add(field); }

        var hasState = ReadObjectField(c, "State", out var state, Miss, Bad);
        var hasConfig = ReadObjectField(c, "Config", out var config, Miss, Bad);
        var hasHost = ReadObjectField(c, "HostConfig", out var host, Miss, Bad);
        var hasNet = ReadObjectField(c, "NetworkSettings", out var net, Miss, Bad);

        var inspectId = TryTopString(c, "Id", out var idBad) ? NormalizeId(GetTopString(c, "Id")) : null;
        if (idBad) Bad("Id");
        var inspectName = TryTopString(c, "Name", out var nameBad) ? NormalizeName(GetTopString(c, "Name")) : null;
        if (nameBad) Bad("Name");

        // ---- State / 生命周期 ----
        bool? running = null;
        var stateStatus = "";
        var exitAvail = DiagnosticFieldAvailability.Unavailable;
        int? exitCode = null;
        var startedAvail = DiagnosticFieldAvailability.Unavailable;
        DateTimeOffset? startedAt = null;
        var finishedAvail = DiagnosticFieldAvailability.Unavailable;
        DateTimeOffset? finishedAt = null;
        int? restartCount = null;
        var restartAvail = DiagnosticFieldAvailability.Unavailable;

        if (hasState)
        {
            if (state.TryGetProperty("Running", out var rv) && rv.ValueKind != JsonValueKind.Null)
            {
                if (rv.ValueKind is JsonValueKind.True or JsonValueKind.False) running = rv.GetBoolean();
                else Bad("State.Running");
            }
            if (state.TryGetProperty("Status", out var stv) && stv.ValueKind != JsonValueKind.Null)
            {
                if (stv.ValueKind == JsonValueKind.String)
                {
                    var raw = (stv.GetString() ?? "").Trim().ToLowerInvariant();
                    stateStatus = raw switch
                    {
                        "running" or "exited" or "created" or "paused" or "restarting" or "dead" or "removing" => raw,
                        _ => "unknown",
                    };
                }
                else Bad("State.Status");
            }
            if (state.TryGetProperty("ExitCode", out var ecv))
            {
                if (ecv.ValueKind == JsonValueKind.Null) { }
                else if (TryInt(ecv, out var ec, min: 0))
                {
                    exitCode = ec;
                    exitAvail = DiagnosticFieldAvailability.Available;
                }
                else { Bad("ExitCode"); exitAvail = DiagnosticFieldAvailability.Invalid; }
            }
            if (exitAvail == DiagnosticFieldAvailability.Unavailable) Miss("ExitCode");

            startedAvail = ReadDate(state, "StartedAt", out startedAt, out var startBad);
            if (startBad) Bad("StartedAt");
            else if (startedAvail == DiagnosticFieldAvailability.Unavailable) Miss("StartedAt");

            finishedAvail = ReadDate(state, "FinishedAt", out finishedAt, out var finishBad);
            if (finishBad) { Bad("FinishedAt"); finishedAvail = DiagnosticFieldAvailability.Invalid; }
            else if (finishedAvail == DiagnosticFieldAvailability.Unavailable && running != true)
                Miss("FinishedAt");
            // 运行中容器的 FinishedAt 常见为零值：这是“尚未结束”，不是数据缺失。

            // RestartCount 优先顶层；缺失时兼容 State.RestartCount。
            if (TryReadRestartCount(c, state, out var rc, out var rcBad, out var rcMissing))
            {
                restartCount = rc;
                restartAvail = DiagnosticFieldAvailability.Available;
            }
            else if (rcBad) { Bad("RestartCount"); restartAvail = DiagnosticFieldAvailability.Invalid; }
            else if (rcMissing) Miss("RestartCount");
        }
        else
        {
            Miss("ExitCode");
            Miss("StartedAt");
            Miss("FinishedAt");
            Miss("RestartCount");
        }

        // ---- 健康检查 ----
        var (healthStatus, healthExit, healthCheckedAt, healthStreak, healthMissing, healthInvalid) =
            ParseHealth(state, hasState, config, hasConfig, host, hasHost);
        if (healthMissing) Miss("Health");
        if (healthInvalid) Bad("Health");

        // ---- 镜像 ----
        string? image = null;
        if (hasConfig && config.TryGetProperty("Image", out var civ) && civ.ValueKind != JsonValueKind.Null)
        {
            if (civ.ValueKind == JsonValueKind.String) image = CleanText(civ.GetString(), MaxTextLength);
            else Bad("Config.Image");
        }
        if (string.IsNullOrWhiteSpace(image) && c.TryGetProperty("Image", out var topImg) && topImg.ValueKind != JsonValueKind.Null)
        {
            if (topImg.ValueKind == JsonValueKind.String) image = CleanText(topImg.GetString(), MaxTextLength);
            else Bad("Image");
        }
        if (string.IsNullOrWhiteSpace(image)) { image = null; Miss("Image"); }

        // ---- 网络 ----
        var networks = new List<ContainerNetworkSummary>();
        var networksAvailable = false;
        var networkMode = "";
        if (hasHost && host.TryGetProperty("NetworkMode", out var nmv) && nmv.ValueKind == JsonValueKind.String)
            networkMode = CleanText(nmv.GetString(), MaxTextLength) ?? "";

        if (hasNet && net.TryGetProperty("Networks", out var nw) && nw.ValueKind != JsonValueKind.Null)
        {
            if (nw.ValueKind == JsonValueKind.Object)
            {
                networksAvailable = true;
                foreach (var prop in nw.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    var name = CleanText(prop.Name, MaxTextLength) ?? "";
                    var ip = CleanText(GetString(prop.Value, "IPAddress"), MaxTextLength) ?? "";
                    var gw = CleanText(GetString(prop.Value, "Gateway"), MaxTextLength) ?? "";
                    if (name.Length == 0) continue;
                    networks.Add(new ContainerNetworkSummary { Name = name, IpAddress = ip, Gateway = gw });
                }
            }
            else Bad("Networks");
        }
        if (!networksAvailable)
        {
            if (hasNet) Miss("Networks");
            else Miss("Networks");
        }

        // ---- 端口 ----
        var ports = new List<ContainerPortSummary>();
        var portsAvailable = false;
        var portsInvalid = 0;
        if (TryGetObject(hasNet ? net : default, "Ports", out var portsObj))
        {
            portsAvailable = true;
            ParsePorts(portsObj, ports, ref portsInvalid);
        }
        else if (hasNet && net.TryGetProperty("Ports", out var pv) && pv.ValueKind != JsonValueKind.Null)
        {
            Bad("Ports");
        }
        else if (hasHost && TryGetObject(host, "PortBindings", out var bindings))
        {
            portsAvailable = true;
            ParsePorts(bindings, ports, ref portsInvalid);
        }
        else if (TryGetObject(c, "Ports", out var topPorts))
        {
            // 静态线索（wslc 3.1.0.0 二进制字段名）显示容器 inspect 可能含顶层 Ports；
            // 仅在 NetworkSettings.Ports 与 HostConfig.PortBindings 都不可用时回退（待真机确认）。
            portsAvailable = true;
            ParsePorts(topPorts, ports, ref portsInvalid);
        }
        if (!portsAvailable) Miss("Ports");
        if (portsInvalid > 0) Bad("Ports");

        // ---- 挂载 ----
        var mounts = ParseMountsFromContainer(c, out var mountsAvailable, out var mountsInvalid);
        if (!mountsAvailable) Miss("Mounts");
        if (mountsInvalid > 0) Bad("Mounts");
        var mountSummaries = BuildMountSummaries(mounts);

        // ---- 资源限制 ----
        var resourceLines = new List<string>();
        var resourceAvailable = false;
        if (hasHost)
        {
            resourceAvailable = true;
            ParseResourceLines(host, resourceLines, Miss, Bad);
        }

        // ---- 结果状态 ----
        var hasRecognized = hasState || hasConfig || hasHost || hasNet || mountsAvailable;
        if (!hasRecognized)
            notes.Add("inspect 输出缺少可识别的诊断字段，可能来自未验证的后端版本。");
        if (invalid.Count > 0)
            notes.Add("部分字段类型或取值无效，已忽略，未据此猜测状态。");
        if (mountsInvalid > 0)
            notes.Add($"有 {mountsInvalid} 条挂载项格式无效，已跳过。");

        var partial = missing.Count > 0 || invalid.Count > 0;
        var parsedState = partial
            ? ContainerDiagnosticsState.Partial
            : healthStatus == ContainerHealthStatus.NotConfigured
                ? ContainerDiagnosticsState.NotConfigured
                : ContainerDiagnosticsState.Success;

        var diagnostics = new ContainerDiagnosticsSnapshot
        {
            InspectId = string.IsNullOrEmpty(inspectId) ? null : inspectId,
            InspectName = string.IsNullOrEmpty(inspectName) ? null : inspectName,
            IsRunning = running,
            StateStatus = stateStatus,
            ExitCodeAvailability = exitAvail,
            ExitCode = exitCode,
            StartedAtAvailability = startedAvail,
            StartedAt = startedAt,
            FinishedAtAvailability = finishedAvail,
            FinishedAt = finishedAt,
            RestartCountAvailability = restartAvail,
            RestartCount = restartCount,
            HealthStatus = healthStatus,
            LastHealthExitCode = healthExit,
            LastHealthCheckedAt = healthCheckedAt,
            HealthFailingStreak = healthStreak,
            Image = image,
            NetworksAvailable = networksAvailable,
            Networks = networks,
            NetworkMode = networkMode,
            PortsAvailable = portsAvailable,
            Ports = ports,
            MountsAvailable = mountsAvailable,
            MountsInvalidCount = mountsInvalid,
            Mounts = mounts,
            MountSummaries = mountSummaries,
            ResourceConfigAvailable = resourceAvailable,
            ResourceLimitLines = resourceLines,
            MissingFields = missing,
            InvalidFields = invalid,
            Notes = notes,
            HasRecognizedFields = hasRecognized,
            ParsedState = parsedState,
        };
        return new ContainerInspectSnapshot { Diagnostics = diagnostics };
    }

    private static (ContainerHealthStatus Status, int? LastExit, DateTimeOffset? CheckedAt, int? Streak,
        bool Missing, bool Invalid) ParseHealth(
        JsonElement state, bool hasState, JsonElement config, bool hasConfig,
        JsonElement host, bool hasHost)
    {
        var invalid = false;
        if (hasState && TryGetObject(state, "Health", out var health))
        {
            var status = ContainerHealthStatus.Unknown;
            var hasStatus = false;
            if (health.TryGetProperty("Status", out var sv) && sv.ValueKind != JsonValueKind.Null)
            {
                if (sv.ValueKind == JsonValueKind.String)
                {
                    var raw = (sv.GetString() ?? "").Trim().ToLowerInvariant();
                    status = raw switch
                    {
                        "healthy" => ContainerHealthStatus.Healthy,
                        "unhealthy" => ContainerHealthStatus.Unhealthy,
                        "starting" => ContainerHealthStatus.Starting,
                        "none" => ContainerHealthStatus.NotConfigured,
                        _ => ContainerHealthStatus.Unknown,
                    };
                    hasStatus = true;
                }
                else invalid = true;
            }

            int? streak = null;
            if (health.TryGetProperty("FailingStreak", out var fsv) && fsv.ValueKind != JsonValueKind.Null)
            {
                if (TryInt(fsv, out var fs, min: 0)) streak = fs;
                else invalid = true;
            }

            int? lastExit = null;
            DateTimeOffset? checkedAt = null;
            if (health.TryGetProperty("Log", out var log) && log.ValueKind != JsonValueKind.Null)
            {
                if (log.ValueKind == JsonValueKind.Array)
                {
                    var len = log.GetArrayLength();
                    if (len > 0)
                    {
                        var last = log[len - 1];
                        if (last.ValueKind == JsonValueKind.Object)
                        {
                            if (last.TryGetProperty("ExitCode", out var lev) && lev.ValueKind != JsonValueKind.Null)
                            {
                                if (TryInt(lev, out var lec, min: 0)) lastExit = lec;
                                else invalid = true;
                            }
                            // 只读时间；Output 原文被明确忽略，不进入模型。
                            var endAvail = ReadDate(last, "End", out var end, out var endBad);
                            if (endBad) invalid = true;
                            else if (endAvail == DiagnosticFieldAvailability.Available) checkedAt = end;
                            else
                            {
                                var startAvail = ReadDate(last, "Start", out var start, out var startBad);
                                if (startBad) invalid = true;
                                else if (startAvail == DiagnosticFieldAvailability.Available) checkedAt = start;
                            }
                        }
                    }
                }
                else invalid = true;
            }

            if (hasStatus)
                return (status, lastExit, checkedAt, streak, false, invalid);
            return (ContainerHealthStatus.Unknown, lastExit, checkedAt, streak, true, invalid);
        }

        // State.Health 缺失或 null：结合 Config.Healthcheck 判断“明确未配置”还是“拿不到”。
        // 静态线索（wslc 3.1.0.0 二进制字段名）显示 HostConfig 可能也携带 Healthcheck；
        // Config.Healthcheck 缺失时回退读取 HostConfig.Healthcheck（仍待真实容器确认）。
        JsonElement hc = default;
        var hasHealthcheck = false;
        if (hasConfig && config.TryGetProperty("Healthcheck", out var configHc) && configHc.ValueKind != JsonValueKind.Null)
        {
            hc = configHc;
            hasHealthcheck = true;
        }
        else if (hasHost && host.TryGetProperty("Healthcheck", out var hostHc) && hostHc.ValueKind != JsonValueKind.Null)
        {
            hc = hostHc;
            hasHealthcheck = true;
        }
        if (hasHealthcheck)
        {
            if (hc.ValueKind != JsonValueKind.Object) return (ContainerHealthStatus.Unavailable, null, null, null, false, true);
            if (!hc.TryGetProperty("Test", out var test) || test.ValueKind == JsonValueKind.Null)
            {
                if (hasState) return (ContainerHealthStatus.NotConfigured, null, null, null, false, false);
                return (ContainerHealthStatus.Unknown, null, null, null, false, false);
            }
            if (test.ValueKind != JsonValueKind.Array) return (ContainerHealthStatus.Unavailable, null, null, null, false, true);
            var len = test.GetArrayLength();
            if (len == 0) return (ContainerHealthStatus.NotConfigured, null, null, null, false, false);
            var first = test[0];
            if (first.ValueKind != JsonValueKind.String) return (ContainerHealthStatus.Unavailable, null, null, null, false, true);
            var head = (first.GetString() ?? "").Trim();
            if (string.Equals(head, "NONE", StringComparison.OrdinalIgnoreCase))
                return (ContainerHealthStatus.NotConfigured, null, null, null, false, false);
            return (ContainerHealthStatus.Unknown, null, null, null, false, false);
        }

        // Config.Healthcheck 缺失/null：只有 State 与 Config 都存在时，才视为完整 inspect 中“未配置”。
        if (hasState && hasConfig)
            return (ContainerHealthStatus.NotConfigured, null, null, null, false, false);
        if (hasConfig && !hasState)
            return (ContainerHealthStatus.NotConfigured, null, null, null, false, false);
        return (ContainerHealthStatus.Unavailable, null, null, null, true, false);
    }

    private static List<ContainerMount> ParseMountsFromContainer(
        JsonElement container, out bool available, out int invalidCount)
    {
        available = false;
        invalidCount = 0;
        var result = new List<ContainerMount>();
        if (!container.TryGetProperty("Mounts", out var mounts) || mounts.ValueKind == JsonValueKind.Null)
            return result;
        if (mounts.ValueKind != JsonValueKind.Array)
        {
            invalidCount = 1;
            return result;
        }
        available = true;
        foreach (var m in mounts.EnumerateArray())
        {
            if (m.ValueKind != JsonValueKind.Object) { invalidCount++; continue; }
            var dest = CleanText(GetString(m, "Destination"), MaxPathLength) ?? "";
            if (dest.Length == 0) { invalidCount++; continue; }
            var rw = true;
            if (m.TryGetProperty("ReadWrite", out var rv) && rv.ValueKind != JsonValueKind.Null)
            {
                if (rv.ValueKind is JsonValueKind.True or JsonValueKind.False) rw = rv.GetBoolean();
                else invalidCount++;
            }
            result.Add(new ContainerMount
            {
                Name = CleanText(GetString(m, "Name"), MaxTextLength) ?? "",
                Destination = dest,
                Source = CleanText(GetString(m, "Source"), MaxPathLength) ?? "",
                Type = CleanText(GetString(m, "Type"), 64) ?? "",
                ReadWrite = rw,
            });
        }
        return result;
    }

    private static string SafeMountSummary(ContainerMount mount)
    {
        var dest = string.IsNullOrWhiteSpace(mount.Destination) ? "（未知目标）" : mount.Destination;
        var mode = mount.ReadWrite ? "RW" : "RO";
        var type = string.IsNullOrWhiteSpace(mount.Type) ? "未知类型" : mount.Type.ToLowerInvariant();
        return type switch
        {
            "volume" when !string.IsNullOrWhiteSpace(mount.Name) =>
                $"卷 {mount.Name} → {dest}（{type}，{mode}）",
            "bind" => $"{dest}（bind，{mode}，宿主路径已隐藏）",
            "tmpfs" => $"{dest}（tmpfs，{mode}）",
            _ => $"{dest}（{type}，{mode}）",
        };
    }

    internal static IReadOnlyList<string> BuildMountSummaries(IEnumerable<ContainerMount> mounts) =>
        mounts.Select(SafeMountSummary).ToList();

    private static void ParsePorts(JsonElement portsObj, List<ContainerPortSummary> output, ref int invalidCount)
    {
        foreach (var prop in portsObj.EnumerateObject())
        {
            var containerSpec = CleanText(prop.Name, 64) ?? "";
            if (!TryValidateContainerPort(containerSpec, out var normalizedSpec))
            {
                invalidCount++;
                continue;
            }
            if (prop.Value.ValueKind == JsonValueKind.Null)
            {
                output.Add(new ContainerPortSummary { ContainerPort = normalizedSpec });
                continue;
            }
            if (prop.Value.ValueKind != JsonValueKind.Array)
            {
                invalidCount++;
                continue;
            }
            var added = false;
            foreach (var binding in prop.Value.EnumerateArray())
            {
                if (binding.ValueKind != JsonValueKind.Object) { invalidCount++; continue; }
                var hostIp = CleanText(GetString(binding, "HostIp"), 128) ?? "";
                var hostPort = "";
                if (binding.TryGetProperty("HostPort", out var hpv) && hpv.ValueKind != JsonValueKind.Null)
                {
                    if (hpv.ValueKind == JsonValueKind.String) hostPort = (hpv.GetString() ?? "").Trim();
                    else if (hpv.ValueKind == JsonValueKind.Number) hostPort = hpv.GetRawText();
                }
                if (hostPort.Length == 0)
                {
                    // 空绑定视为未发布；不编造宿主端口。
                    continue;
                }
                if (!int.TryParse(hostPort, NumberStyles.None, CultureInfo.InvariantCulture, out var hp) ||
                    hp is < 1 or > 65535)
                {
                    invalidCount++;
                    continue;
                }
                output.Add(new ContainerPortSummary
                {
                    ContainerPort = normalizedSpec,
                    HostIp = hostIp,
                    HostPort = hp.ToString(CultureInfo.InvariantCulture),
                });
                added = true;
            }
            if (!added && prop.Value.GetArrayLength() == 0)
                output.Add(new ContainerPortSummary { ContainerPort = normalizedSpec });
        }
    }

    private static bool TryValidateContainerPort(string spec, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(spec) || spec.Length > 32) return false;
        var parts = spec.Split('/', 2, StringSplitOptions.TrimEntries);
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535) return false;
        var proto = parts.Length == 2 ? parts[1].ToLowerInvariant() : "tcp";
        if (proto is not ("tcp" or "udp" or "sctp")) return false;
        normalized = $"{port}/{proto}";
        return true;
    }

    private static void ParseResourceLines(
        JsonElement host, List<string> lines, Action<string> miss, Action<string> bad)
    {
        // 内存
        if (host.TryGetProperty("Memory", out var mem) && mem.ValueKind != JsonValueKind.Null)
        {
            if (TryLong(mem, out var mb, min: -1))
                lines.Add("内存限制：" + ContainerDiagnosticsFormat.FormatBytes(mb));
            else { bad("HostConfig.Memory"); lines.Add("内存限制：数据无效"); }
        }
        else { miss("HostConfig.Memory"); lines.Add("内存限制：不可用"); }

        // CPU：NanoCpus 优先，其次 CpuQuota/CpuPeriod。
        double? cpuCores = null;
        var cpuKnown = false;
        var cpuBad = false;
        if (host.TryGetProperty("NanoCpus", out var nano) && nano.ValueKind != JsonValueKind.Null)
        {
            if (TryLong(nano, out var nv, min: 0))
            {
                cpuKnown = true;
                if (nv > 0) cpuCores = nv / 1_000_000_000d;
            }
            else cpuBad = true;
        }
        if (!cpuKnown && !cpuBad &&
            host.TryGetProperty("CpuQuota", out var quota) && quota.ValueKind != JsonValueKind.Null &&
            host.TryGetProperty("CpuPeriod", out var period) && period.ValueKind != JsonValueKind.Null)
        {
            if (TryLong(quota, out var qv, min: 0) && TryLong(period, out var pv, min: 0))
            {
                cpuKnown = true;
                if (qv > 0 && pv > 0) cpuCores = (double)qv / pv;
            }
            else cpuBad = true;
        }
        if (cpuBad) { bad("HostConfig.NanoCpus"); lines.Add("CPU 限制：数据无效"); }
        else if (!cpuKnown) { miss("HostConfig.NanoCpus"); lines.Add("CPU 限制：不可用"); }
        else lines.Add("CPU 限制：" + ContainerDiagnosticsFormat.FormatCpu(cpuCores));

        if (host.TryGetProperty("CpusetCpus", out var cpuset) && cpuset.ValueKind == JsonValueKind.String)
        {
            var cs = CleanText(cpuset.GetString(), 128) ?? "";
            if (cs.Length > 0) lines.Add("CPU 绑核：" + cs);
        }

        // 共享内存
        if (host.TryGetProperty("ShmSize", out var shm) && shm.ValueKind != JsonValueKind.Null)
        {
            if (TryLong(shm, out var sv, min: -1))
                lines.Add("共享内存：" + ContainerDiagnosticsFormat.FormatBytes(sv));
            else { bad("HostConfig.ShmSize"); lines.Add("共享内存：数据无效"); }
        }
        else { miss("HostConfig.ShmSize"); lines.Add("共享内存：不可用"); }

        // PIDs 上限（null / 0 / -1 表示未设置）
        if (host.TryGetProperty("PidsLimit", out var pids))
        {
            if (pids.ValueKind == JsonValueKind.Null)
                lines.Add("PID 上限：未设置");
            else if (TryLong(pids, out var pl, min: -1))
                lines.Add("PID 上限：" + (pl > 0 ? pl.ToString(CultureInfo.InvariantCulture) : "未设置"));
            else { bad("HostConfig.PidsLimit"); lines.Add("PID 上限：数据无效"); }
        }
        else { miss("HostConfig.PidsLimit"); lines.Add("PID 上限：不可用"); }

        // 重启策略
        if (TryGetObject(host, "RestartPolicy", out var rp))
        {
            var name = CleanText(GetString(rp, "Name"), 64)?.Trim().ToLowerInvariant() ?? "";
            var max = 0;
            if (rp.TryGetProperty("MaximumRetryCount", out var mrv) && mrv.ValueKind != JsonValueKind.Null)
            {
                if (TryInt(mrv, out var m, min: 0)) max = m;
                else bad("HostConfig.RestartPolicy.MaximumRetryCount");
            }
            var policy = name switch
            {
                "no" or "" => "不自动重启",
                "always" => "始终重启",
                "unless-stopped" => "除非手动停止，否则重启",
                "on-failure" => max > 0 ? $"失败时重启（最多 {max} 次）" : "失败时重启",
                _ => "未知策略",
            };
            lines.Add("重启策略：" + policy);
        }
        else if (host.TryGetProperty("RestartPolicy", out var rpRaw) && rpRaw.ValueKind != JsonValueKind.Null)
        {
            bad("HostConfig.RestartPolicy");
            lines.Add("重启策略：数据无效");
        }
        else
        {
            miss("HostConfig.RestartPolicy");
            lines.Add("重启策略：不可用");
        }
    }

    private static bool TryReadRestartCount(
        JsonElement container, JsonElement state, out int count, out bool bad, out bool missing)
    {
        count = 0;
        bad = false;
        missing = false;
        JsonElement value;
        if (container.TryGetProperty("RestartCount", out value) ||
            (state.ValueKind == JsonValueKind.Object && state.TryGetProperty("RestartCount", out value)))
        {
            if (value.ValueKind == JsonValueKind.Null) { missing = true; return false; }
            if (TryInt(value, out var parsed, min: 0)) { count = parsed; return true; }
            bad = true;
            return false;
        }
        missing = true;
        return false;
    }

    private static DiagnosticFieldAvailability ReadDate(
        JsonElement parent, string property, out DateTimeOffset? value, out bool invalid)
    {
        value = null;
        invalid = false;
        if (!parent.TryGetProperty(property, out var p)) return DiagnosticFieldAvailability.Unavailable;
        if (p.ValueKind == JsonValueKind.Null) return DiagnosticFieldAvailability.Unavailable;
        if (p.ValueKind != JsonValueKind.String) { invalid = true; return DiagnosticFieldAvailability.Invalid; }
        var raw = (p.GetString() ?? "").Trim();
        if (raw.Length == 0) return DiagnosticFieldAvailability.Unavailable;
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var parsed))
        {
            invalid = true;
            return DiagnosticFieldAvailability.Invalid;
        }
        // Docker 用 0001-01-01T00:00:00Z 表示“尚未设置”，不能当成真实时间展示。
        if (parsed == DateTimeOffset.MinValue || parsed.Year <= 1) return DiagnosticFieldAvailability.Unavailable;
        value = parsed;
        return DiagnosticFieldAvailability.Available;
    }

    /// <summary>
    /// 读取对象字段：缺失/null 记入 missing；存在但类型不是对象记入 invalid。
    /// 字段类型错误不会抛异常，其他字段继续解析。
    /// </summary>
    private static bool ReadObjectField(
        JsonElement parent, string name, out JsonElement value, Action<string> miss, Action<string> bad)
    {
        value = default;
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var prop))
        {
            miss(name);
            return false;
        }
        if (prop.ValueKind == JsonValueKind.Object)
        {
            value = prop;
            return true;
        }
        if (prop.ValueKind != JsonValueKind.Null) bad(name);
        miss(name);
        return false;
    }

    private static bool TryGetObject(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var prop)) return false;
        if (prop.ValueKind != JsonValueKind.Object) return false;
        value = prop;
        return true;
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) &&
        p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool TryTopString(JsonElement c, string name, out bool invalid)
    {
        invalid = false;
        if (!c.TryGetProperty(name, out var p) || p.ValueKind == JsonValueKind.Null) return false;
        if (p.ValueKind != JsonValueKind.String) { invalid = true; return false; }
        return true;
    }

    private static string GetTopString(JsonElement c, string name) =>
        c.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

    private static string NormalizeId(string? raw)
    {
        var v = (raw ?? "").Trim();
        if (v.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) v = v[7..];
        if (v.Length == 0) return "";
        foreach (var ch in v)
            if (!Uri.IsHexDigit(ch)) return "";
        return v.Length > 64 ? "" : v;
    }

    private static string NormalizeName(string? raw)
    {
        var v = (raw ?? "").Trim();
        if (v.StartsWith('/')) v = v[1..];
        return CleanText(v, MaxTextLength) ?? "";
    }

    private static bool TryInt(JsonElement e, out int value, int min)
    {
        value = 0;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n) && n >= min)
        {
            value = n;
            return true;
        }
        if (e.ValueKind == JsonValueKind.String &&
            int.TryParse((e.GetString() ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) &&
            s >= min)
        {
            value = s;
            return true;
        }
        return false;
    }

    private static bool TryLong(JsonElement e, out long value, long min)
    {
        value = 0;
        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n) && n >= min)
        {
            value = n;
            return true;
        }
        if (e.ValueKind == JsonValueKind.String &&
            long.TryParse((e.GetString() ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) &&
            s >= min)
        {
            value = s;
            return true;
        }
        return false;
    }

    private static string? CleanText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var chars = new char[Math.Min(value.Length, maxLength)];
        var n = 0;
        foreach (var ch in value)
        {
            if (n >= chars.Length) break;
            chars[n++] = char.IsControl(ch) ? ' ' : ch;
        }
        return new string(chars, 0, n).Trim();
    }
}
