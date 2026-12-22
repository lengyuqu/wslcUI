// 测试专用 Fake wslc.exe：仅用于验证 scripts/verify-container-isolation.ps1 的安全边界、
// 身份复核、失败清理与结果分类。状态保存在 FAKE_WSLC_STATE 指定的隔离临时目录中，
// 不接触任何真实 wslc/WSL/容器资源。由 test_verify_container_isolation.py 用系统 csc 编译。
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

internal static class FakeWslc
{
    private static string _stateDir;
    private static string _containersFile;
    private static string _volumesFile;
    private static string _networksFile;
    private static string _behaviorFile;
    private static string _callsFile;
    private static string _counterFile;
    private static readonly string ImageId = new string('a', 64);
    private static readonly string Digest = "sha256:" + new string('b', 64);

    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        _stateDir = Environment.GetEnvironmentVariable("FAKE_WSLC_STATE");
        if (string.IsNullOrEmpty(_stateDir))
        {
            Console.Error.WriteLine("FAKE_WSLC_STATE is not set");
            return 90;
        }
        Directory.CreateDirectory(_stateDir);
        _containersFile = Path.Combine(_stateDir, "containers.txt");
        _volumesFile = Path.Combine(_stateDir, "volumes.txt");
        _networksFile = Path.Combine(_stateDir, "networks.txt");
        _behaviorFile = Path.Combine(_stateDir, "behavior.txt");
        _callsFile = Path.Combine(_stateDir, "calls.log");
        _counterFile = Path.Combine(_stateDir, "counter.txt");

        try
        {
            File.AppendAllText(_callsFile, string.Join("\t", args) + "\n", new UTF8Encoding(false));
            return Dispatch(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("fake wslc error: " + ex.GetType().Name);
            return 91;
        }
    }

    private static Dictionary<string, string> ReadBehavior()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(_behaviorFile)) return d;
        foreach (var raw in File.ReadAllLines(_behaviorFile))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            d[line.Substring(0, idx).Trim()] = line.Substring(idx + 1).Trim();
        }
        return d;
    }

    private static bool Flag(Dictionary<string, string> b, string key)
    {
        string v;
        return b.TryGetValue(key, out v) && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
    }

    private static string LastPositional(string[] args)
    {
        string target = null;
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--format" || a == "-f" || a == "--type" || a == "-t" || a == "-l" || a == "--label" || a == "-p" || a == "--mount" || a == "--network" || a == "--name" || a == "--cidfile" || a == "-n" || a == "--tail" || a == "--since" || a == "--until")
            {
                i++;
                continue;
            }
            if (a.StartsWith("-")) continue;
            target = a;
        }
        return target;
    }

    private static string Pad(string s, int width)
    {
        if (s == null) s = "";
        if (s.Length >= width) return s + "  ";
        return s + new string(' ', width - s.Length);
    }

    private static string Esc(string v)
    {
        if (v == null) return "";
        return v.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    private static string NextId()
    {
        int n = 0;
        if (File.Exists(_counterFile))
        {
            int.TryParse(File.ReadAllText(_counterFile).Trim(), out n);
        }
        n++;
        File.WriteAllText(_counterFile, n.ToString(CultureInfo.InvariantCulture), new UTF8Encoding(false));
        return n.ToString("x64");
    }

    private static List<string[]> ReadRows(string file)
    {
        var rows = new List<string[]>();
        if (!File.Exists(file)) return rows;
        foreach (var raw in File.ReadAllLines(file))
        {
            if (raw.Trim().Length == 0) continue;
            rows.Add(raw.Split('|'));
        }
        return rows;
    }

    private static void WriteRows(string file, List<string[]> rows)
    {
        var sb = new StringBuilder();
        foreach (var r in rows) sb.Append(string.Join("|", r)).Append('\n');
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
    }

    private static string Cell(string[] row, int idx)
    {
        return row.Length > idx ? row[idx] : "";
    }

    private static string FindContainerName(string target)
    {
        foreach (var r in ReadRows(_containersFile))
        {
            if (string.Equals(Cell(r, 0), target, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Cell(r, 1), target, StringComparison.Ordinal))
                return Cell(r, 1);
        }
        return null;
    }

    private static string FindContainerStatus(string target)
    {
        foreach (var r in ReadRows(_containersFile))
        {
            if (string.Equals(Cell(r, 0), target, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Cell(r, 1), target, StringComparison.Ordinal))
                return Cell(r, 2);
        }
        return null;
    }

    private static int Dispatch(string[] args)
    {
        if (args.Length == 0) return 2;
        var b = ReadBehavior();
        var cmd = args[0];
        if (cmd == "--version" || cmd == "-v" || cmd == "version")
        {
            Console.WriteLine("wslc 3.1.0.0-fake");
            return 0;
        }
        if (cmd == "images") return Images(b);
        if (cmd == "list" || cmd == "ps") return ListContainers(b);
        if (cmd == "inspect") return Inspect(args, b);
        if (cmd == "create") return CreateOrRun(args, false, b);
        if (cmd == "run") return CreateOrRun(args, true, b);
        if (cmd == "start" || cmd == "stop" || cmd == "restart") return Lifecycle(cmd, args, b);
        if (cmd == "rm") return RemoveContainer(args, b);
        if (cmd == "logs") return Logs(args, b);
        if (cmd == "exec") return Exec(args, b);
        if (cmd == "container" && args.Length >= 2 && args[1] == "cp") return Copy(args, b);
        if (cmd == "volume") return Volume(args, b);
        if (cmd == "network") return Network(args, b);
        Console.Error.WriteLine("unsupported fake command: " + cmd);
        return 1;
    }

    private static int Images(Dictionary<string, string> b)
    {
        if (Flag(b, "fail_images")) { Console.Error.WriteLine("synthetic images failure"); return 1; }
        Console.WriteLine(Pad("存储库", 36) + Pad("标记", 10) + Pad("摘要", 80) + Pad("图像 ID", 80) + Pad("已创建", 12) + "大小");
        Console.WriteLine(Pad("alpine", 36) + Pad("latest", 10) + Pad(Digest, 80) + Pad("sha256:" + ImageId, 80) + Pad("1 天前", 12) + "8 MB");
        if (Flag(b, "multi_tag"))
        {
            Console.WriteLine(Pad("alpine", 36) + Pad("3.20", 10) + Pad(Digest, 80) + Pad("sha256:" + ImageId, 80) + Pad("1 天前", 12) + "8 MB");
        }
        return 0;
    }

    private static int ListContainers(Dictionary<string, string> b)
    {
        if (Flag(b, "fail_list")) { Console.Error.WriteLine("synthetic list failure"); return 1; }
        Console.WriteLine(Pad("容器 ID", 70) + Pad("映像", 20) + Pad("命令", 40) + Pad("已创建", 16) + Pad("状态", 28) + Pad("端口", 44) + "名称");
        foreach (var r in ReadRows(_containersFile))
        {
            var id = Cell(r, 0);
            var name = Cell(r, 1);
            var status = Cell(r, 2);
            var image = Cell(r, 3);
            var ports = Cell(r, 4);
            Console.WriteLine(Pad(id, 70) + Pad(image, 20) + Pad("sh -c ...", 40) + Pad("1 秒前", 16) + Pad(status, 28) + Pad(ports, 44) + name);
        }
        return 0;
    }

    private static int Inspect(string[] args, Dictionary<string, string> b)
    {
        string target = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--format" || args[i] == "-f" || args[i] == "--type" || args[i] == "-t") { i++; continue; }
            if (args[i].StartsWith("-")) continue;
            target = args[i];
        }
        if (string.IsNullOrEmpty(target)) return 1;

        // 冲突模拟：脚本在写前按名称 inspect 检查同名对象。
        if (Flag(b, "name_conflict") && target.StartsWith("wslcui-iso-", StringComparison.OrdinalIgnoreCase) && target.EndsWith("-a", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("[{\"Id\":\"" + new string('c', 64) + "\",\"Name\":\"/" + target + "\",\"Mounts\":[]}]");
            return 0;
        }
        if (Flag(b, "volume_conflict") && target.EndsWith("-vol", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("[{\"Name\":\"" + target + "\",\"Labels\":{\"wslcui.isolation.run\":\"other\"}}]");
            return 0;
        }
        if (Flag(b, "network_conflict") && target.EndsWith("-net", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("[{\"Id\":\"" + new string('d', 64) + "\",\"Name\":\"" + target + "\",\"Labels\":{\"wslcui.isolation.run\":\"other\"}}]");
            return 0;
        }

        if (target.EndsWith("-vol", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var v in ReadRows(_volumesFile))
            {
                if (string.Equals(Cell(v, 0), target, StringComparison.Ordinal)) return InspectVolume(Cell(v, 0), Cell(v, 1));
            }
            Console.Error.WriteLine("volume not found");
            return 1;
        }
        if (target.EndsWith("-net", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var n in ReadRows(_networksFile))
            {
                if (Cell(n, 0).StartsWith(target, StringComparison.OrdinalIgnoreCase) || string.Equals(Cell(n, 1), target, StringComparison.Ordinal))
                    return InspectNetwork(Cell(n, 0), Cell(n, 1), Cell(n, 2));
            }
            Console.Error.WriteLine("network not found");
            return 1;
        }

        string[] found = null;
        foreach (var r in ReadRows(_containersFile))
        {
            if (string.Equals(Cell(r, 0), target, StringComparison.OrdinalIgnoreCase) || string.Equals(Cell(r, 1), target, StringComparison.Ordinal))
            {
                found = r;
                break;
            }
        }
        if (found == null)
        {
            Console.Error.WriteLine("container not found");
            return 1;
        }
        var id = Cell(found, 0);
        var name = Cell(found, 1);
        var status = Cell(found, 2);
        var ports = Cell(found, 4);
        var mounts = Cell(found, 6);
        var network = Cell(found, 7);
        bool running = status.StartsWith("Up", StringComparison.OrdinalIgnoreCase);
        string stateStatus = running ? "running" : (status.StartsWith("Exited", StringComparison.OrdinalIgnoreCase) ? "exited" : "created");

        if (Flag(b, "inspect_minimal"))
        {
            Console.WriteLine("[{\"Name\":\"/" + name + "\",\"Mounts\":[]}]");
            return 0;
        }
        if (Flag(b, "inspect_no_identity"))
        {
            Console.WriteLine("[{\"Mounts\":[]}]");
            return 0;
        }
        if (Flag(b, "inspect_mismatch"))
        {
            Console.WriteLine("[{\"Id\":\"" + new string('e', 64) + "\",\"Name\":\"/" + name + "\",\"State\":{\"Status\":\"running\",\"Running\":true,\"ExitCode\":0}}]");
            return 0;
        }

        var sb = new StringBuilder();
        sb.Append("[{\"Id\":\"").Append(id).Append("\",\"Name\":\"/").Append(name).Append("\",\"Image\":\"alpine:latest\"");
        if (!Flag(b, "inspect_missing_optional")) sb.Append(",\"RestartCount\":0");
        sb.Append(",\"State\":{\"Status\":\"").Append(stateStatus).Append("\",\"Running\":").Append(running ? "true" : "false").Append(",\"ExitCode\":0");
        if (!Flag(b, "inspect_missing_optional"))
        {
            sb.Append(",\"StartedAt\":\"2026-12-23T01:00:00Z\",\"FinishedAt\":\"0001-01-01T00:00:00Z\"");
        }
        sb.Append(",\"Health\":{\"Status\":\"none\",\"FailingStreak\":0,\"Log\":[{\"ExitCode\":0,\"Start\":\"2026-12-23T01:00:00Z\",\"End\":\"2026-12-23T01:00:01Z\",\"Output\":\"FAKE_HEALTH_OUTPUT_SENTINEL\"}]}");
        sb.Append("},\"Config\":{\"Image\":\"alpine:latest\",\"Env\":[\"FAKE_SECRET=DO_NOT_REPORT\"],\"Cmd\":[\"sh\",\"-c\",\"FAKE_CMD_SENTINEL\"],\"Labels\":{\"fake\":\"FAKE_LABEL_SENTINEL\"},\"Healthcheck\":{\"Test\":[\"NONE\"]}}");
        sb.Append(",\"HostConfig\":{\"Memory\":536870912,\"NanoCpus\":1000000000,\"NetworkMode\":\"bridge\",\"RestartPolicy\":{\"Name\":\"no\",\"MaximumRetryCount\":0}");
        if (!Flag(b, "inspect_missing_optional")) sb.Append(",\"ShmSize\":67108864,\"PidsLimit\":256,\"CpusetCpus\":\"0\"");
        sb.Append("},\"NetworkSettings\":{\"Networks\":{\"bridge\":{\"IPAddress\":\"172.17.0.2\",\"Gateway\":\"172.17.0.1\"}");
        if (!string.IsNullOrEmpty(network)) sb.Append(",\"").Append(network).Append("\":{\"IPAddress\":\"172.18.0.2\",\"Gateway\":\"172.18.0.1\"}");
        sb.Append("},\"Ports\":{");
        if (!string.IsNullOrEmpty(ports))
        {
            // 形如 127.0.0.1:12345:80/tcp
            var parts = ports.Split(':');
            var hostIp = parts.Length >= 3 ? parts[0] : "127.0.0.1";
            var hostPort = parts.Length >= 3 ? parts[1] : "8080";
            var proto = parts.Length >= 3 ? parts[2] : "80/tcp";
            sb.Append("\"").Append(proto).Append("\":[{\"HostIp\":\"").Append(hostIp).Append("\",\"HostPort\":\"").Append(hostPort).Append("\"}]");
        }
        sb.Append("}},\"Mounts\":[");
        bool firstMount = true;
        if (!string.IsNullOrEmpty(mounts))
        {
            foreach (var spec in mounts.Split(';'))
            {
                var type = "volume"; var source = ""; var dest = ""; bool ro = false;
                foreach (var kv in spec.Split(','))
                {
                    var eq = kv.IndexOf('=');
                    if (eq <= 0) { if (kv == "readonly") ro = true; continue; }
                    var k = kv.Substring(0, eq); var v = kv.Substring(eq + 1);
                    if (k == "type") type = v; else if (k == "source") source = v; else if (k == "target") dest = v;
                }
                if (!firstMount) sb.Append(",");
                firstMount = false;
                sb.Append("{\"Type\":\"").Append(type).Append("\",\"Name\":\"").Append(type == "volume" ? Esc(source) : "").Append("\",\"Source\":\"").Append(Esc(source)).Append("\",\"Destination\":\"").Append(Esc(dest)).Append("\",\"ReadWrite\":").Append(ro ? "false" : "true").Append("}");
            }
        }
        sb.Append("]}]");
        Console.WriteLine(sb.ToString());
        return 0;
    }

    private static int InspectVolume(string name, string labels)
    {
        Console.WriteLine("[{\"Name\":\"" + name + "\",\"Labels\":{\"wslcui.isolation.run\":\"" + LabelValue(labels) + "\"}}]");
        return 0;
    }

    private static int InspectNetwork(string id, string name, string labels)
    {
        Console.WriteLine("[{\"Id\":\"" + id + "\",\"Name\":\"" + name + "\",\"Labels\":{\"wslcui.isolation.run\":\"" + LabelValue(labels) + "\"}}]");
        return 0;
    }

    private static string LabelValue(string labels)
    {
        var idx = labels.IndexOf("wslcui.isolation.run=", StringComparison.Ordinal);
        if (idx < 0) return "";
        return labels.Substring(idx + "wslcui.isolation.run=".Length);
    }

    private static int CreateOrRun(string[] args, bool run, Dictionary<string, string> b)
    {
        if (!run && Flag(b, "hang_create")) { Thread.Sleep(60000); Console.Error.WriteLine("synthetic create timeout"); return 1; }
        if (run && Flag(b, "fail_run")) { Console.Error.WriteLine("synthetic run failure"); return 1; }
        if (!run && Flag(b, "fail_create")) { Console.Error.WriteLine("synthetic create failure"); return 1; }
        string name = "", label = "", cidfile = "", ports = "", mounts = "", network = "";
        for (int i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "-d") continue;
            if (a == "--name" && i + 1 < args.Length) { name = args[++i]; continue; }
            if (a == "--label" && i + 1 < args.Length) { label = args[++i]; continue; }
            if (a == "--cidfile" && i + 1 < args.Length) { cidfile = args[++i]; continue; }
            if (a == "-p" && i + 1 < args.Length) { ports = args[++i]; continue; }
            if (a == "--mount" && i + 1 < args.Length) { var m = args[++i]; mounts = mounts.Length == 0 ? m : mounts + ";" + m; continue; }
            if (a == "--network" && i + 1 < args.Length) { network = args[++i]; continue; }
            if (!a.StartsWith("-")) break; // image
        }
        var id = NextId();
        var status = run ? "Up 1 second" : "Created";
        var rows = ReadRows(_containersFile);
        rows.Add(new[] { id, name, status, "alpine:latest", ports, label, mounts, network });
        WriteRows(_containersFile, rows);
        if (!Flag(b, "cidfile_missing") && cidfile.Length > 0)
        {
            File.WriteAllText(cidfile, id + "\n", new UTF8Encoding(false));
        }
        Console.WriteLine(id);
        return 0;
    }

    private static int Lifecycle(string cmd, string[] args, Dictionary<string, string> b)
    {
        var target = args[args.Length - 1];
        var rows = ReadRows(_containersFile);
        var idx = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            if (string.Equals(Cell(rows[i], 0), target, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
        }
        if (idx < 0) { Console.Error.WriteLine("container not found"); return 1; }
        if (cmd == "start")
        {
            if (Flag(b, "fail_start")) { Console.Error.WriteLine("synthetic start failure"); return 1; }
            rows[idx][2] = "Up 1 second";
        }
        else if (cmd == "stop")
        {
            rows[idx][2] = "Exited (0) 1 second ago";
        }
        else
        {
            rows[idx][2] = "Up 1 second";
        }
        WriteRows(_containersFile, rows);
        Console.WriteLine(target);
        return 0;
    }

    private static int RemoveContainer(string[] args, Dictionary<string, string> b)
    {
        if (Flag(b, "fail_rm")) { Console.Error.WriteLine("synthetic rm failure"); return 1; }
        var target = args[args.Length - 1];
        var rows = ReadRows(_containersFile);
        int removed = 0;
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            if (string.Equals(Cell(rows[i], 0), target, StringComparison.OrdinalIgnoreCase)) { rows.RemoveAt(i); removed++; }
        }
        if (removed == 0) { Console.Error.WriteLine("container not found"); return 1; }
        WriteRows(_containersFile, rows);
        Console.WriteLine(target);
        return 0;
    }

    private static int Logs(string[] args, Dictionary<string, string> b)
    {
        bool follow = false;
        int tail = 5;
        string target = "";
        for (int i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "-f" || a == "--follow") { follow = true; continue; }
            if ((a == "-n" || a == "--tail") && i + 1 < args.Length) { int.TryParse(args[++i], out tail); continue; }
            if ((a == "--since" || a == "--until") && i + 1 < args.Length) { i++; continue; }
            if (!a.StartsWith("-")) target = a;
        }
        if (tail < 1) tail = 1;
        if (follow && Flag(b, "fail_follow")) { Console.Error.WriteLine("synthetic follow failure"); return 1; }
        if (!follow && Flag(b, "fail_logs")) { Console.Error.WriteLine("synthetic logs failure"); return 1; }
        var name = FindContainerName(target);
        var marker = (name != null && name.EndsWith("-b", StringComparison.OrdinalIgnoreCase)) ? "wslcui-probe-run" : "wslcui-probe-alive";
        if (follow)
        {
            if (Flag(b, "fail_follow")) { Console.Error.WriteLine("synthetic follow failure"); return 1; }
            Console.WriteLine(marker + " 1");
            Console.Out.Flush();
            for (int i = 2; i < 100000; i++)
            {
                Thread.Sleep(80);
                var st = FindContainerStatus(target);
                if (st == null || !st.StartsWith("Up", StringComparison.OrdinalIgnoreCase))
                {
                    // 容器停止/删除后 logs -f 自然结束（测试用行为）
                    return 0;
                }
                Console.WriteLine(marker + " " + i);
                Console.Out.Flush();
            }
            return 0;
        }
        for (int i = 1; i <= tail; i++)
        {
            Console.WriteLine(marker + " " + i);
        }
        return 0;
    }

    private static int Exec(string[] args, Dictionary<string, string> b)
    {
        if (Flag(b, "fail_exec")) { Console.Error.WriteLine("synthetic exec failure"); return 1; }
        Console.WriteLine("wslcui-probe-exec");
        return 0;
    }

    private static int Copy(string[] args, Dictionary<string, string> b)
    {
        if (args.Length < 4) return 1;
        var src = args[2];
        var dst = args[3];
        var store = Path.Combine(_stateDir, "copied.txt");
        if (dst.Contains(":/"))
        {
            if (!File.Exists(src)) { Console.Error.WriteLine("source not found"); return 1; }
            File.Copy(src, store, true);
            return 0;
        }
        if (!File.Exists(store)) { Console.Error.WriteLine("copied file not found"); return 1; }
        File.Copy(store, dst, true);
        return 0;
    }

    private static int Volume(string[] args, Dictionary<string, string> b)
    {
        if (args.Length < 2) return 2;
        var sub = args[1];
        if (sub == "ls" || sub == "list")
        {
            if (Flag(b, "fail_volume_ls")) { Console.Error.WriteLine("synthetic volume ls failure"); return 1; }
            Console.WriteLine(Pad("驱动程序", 12) + "卷名称");
            foreach (var v in ReadRows(_volumesFile)) Console.WriteLine(Pad("guest", 12) + Cell(v, 0));
            return 0;
        }
        if (sub == "create")
        {
            if (Flag(b, "fail_volume_create")) { Console.Error.WriteLine("synthetic volume create failure"); return 1; }
            string label = "", name = "";
            for (int i = 2; i < args.Length; i++)
            {
                if ((args[i] == "-l" || args[i] == "--label") && i + 1 < args.Length) { label = args[++i]; continue; }
                if (!args[i].StartsWith("-")) name = args[i];
            }
            var rows = ReadRows(_volumesFile);
            rows.Add(new[] { name, label });
            WriteRows(_volumesFile, rows);
            Console.WriteLine(name);
            return 0;
        }
        if (sub == "remove" || sub == "rm")
        {
            if (Flag(b, "fail_volume_remove")) { Console.Error.WriteLine("synthetic volume remove failure"); return 1; }
            var target = args[args.Length - 1];
            var rows = ReadRows(_volumesFile);
            int removed = 0;
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                if (string.Equals(Cell(rows[i], 0), target, StringComparison.Ordinal)) { rows.RemoveAt(i); removed++; }
            }
            if (removed == 0) { Console.Error.WriteLine("volume not found"); return 1; }
            WriteRows(_volumesFile, rows);
            return 0;
        }
        if (sub == "inspect")
        {
            var target = LastPositional(args);
            foreach (var v in ReadRows(_volumesFile))
            {
                if (string.Equals(Cell(v, 0), target, StringComparison.Ordinal)) return InspectVolume(Cell(v, 0), Cell(v, 1));
            }
            Console.Error.WriteLine("volume not found");
            return 1;
        }
        return 2;
    }

    private static int Network(string[] args, Dictionary<string, string> b)
    {
        if (args.Length < 2) return 2;
        var sub = args[1];
        if (sub == "ls" || sub == "list")
        {
            if (Flag(b, "fail_network_ls")) { Console.Error.WriteLine("synthetic network ls failure"); return 1; }
            Console.WriteLine(Pad("网络 ID", 20) + Pad("名称", 40) + Pad("驱动程序", 12) + "范围");
            Console.WriteLine(Pad("6521c2a7d1d3", 20) + Pad("bridge", 40) + Pad("bridge", 12) + "local");
            Console.WriteLine(Pad("a108496fa403", 20) + Pad("host", 40) + Pad("host", 12) + "local");
            Console.WriteLine(Pad("e4245251477d", 20) + Pad("none", 40) + Pad("null", 12) + "local");
            foreach (var n in ReadRows(_networksFile))
            {
                var nid = Cell(n, 0);
                if (nid.Length > 12) nid = nid.Substring(0, 12);
                Console.WriteLine(Pad(nid, 20) + Pad(Cell(n, 1), 40) + Pad("bridge", 12) + "local");
            }
            return 0;
        }
        if (sub == "create")
        {
            if (Flag(b, "fail_network_create")) { Console.Error.WriteLine("synthetic network create failure"); return 1; }
            string label = "", name = "";
            for (int i = 2; i < args.Length; i++)
            {
                if ((args[i] == "-l" || args[i] == "--label") && i + 1 < args.Length) { label = args[++i]; continue; }
                if (!args[i].StartsWith("-")) name = args[i];
            }
            var id = NextId();
            var rows = ReadRows(_networksFile);
            rows.Add(new[] { id, name, label });
            WriteRows(_networksFile, rows);
            Console.WriteLine(id);
            return 0;
        }
        if (sub == "remove" || sub == "rm")
        {
            if (Flag(b, "fail_network_remove")) { Console.Error.WriteLine("synthetic network remove failure"); return 1; }
            var target = args[args.Length - 1];
            var rows = ReadRows(_networksFile);
            int removed = 0;
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                if (Cell(rows[i], 0).StartsWith(target, StringComparison.OrdinalIgnoreCase) || string.Equals(Cell(rows[i], 1), target, StringComparison.Ordinal)) { rows.RemoveAt(i); removed++; }
            }
            if (removed == 0) { Console.Error.WriteLine("network not found"); return 1; }
            WriteRows(_networksFile, rows);
            return 0;
        }
        if (sub == "inspect")
        {
            var target = LastPositional(args);
            foreach (var n in ReadRows(_networksFile))
            {
                if (Cell(n, 0).StartsWith(target, StringComparison.OrdinalIgnoreCase) || string.Equals(Cell(n, 1), target, StringComparison.Ordinal))
                    return InspectNetwork(Cell(n, 0), Cell(n, 1), Cell(n, 2));
            }
            Console.Error.WriteLine("network not found");
            return 1;
        }
        return 2;
    }
}
