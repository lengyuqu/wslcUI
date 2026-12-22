# wslc CLI 兼容性与目标身份矩阵（v1.7.0）

> 本机核实版本：`wslc 3.1.0.0`（2026-12-22，Windows）。**本表严格区分“帮助文本已核实 / 只读命令已核实 / 真实写入未执行”**。
> v1.6.0 与 v1.7.0 均未获得在用户环境进行真实容器/镜像写入测试的明确授权，因此所有 `create` / `run` / `start` / `stop` / `restart` / `rm` 等写操作均**未在真实后端执行**；不得把 Fake、命令帮助或只读 Verify 当作真实写入兼容性证据。
> 可独立执行的隔离环境验收脚本见 `scripts/verify-container-isolation.ps1`（需用户明确授权并传入测试镜像；默认不运行）。

## 1. 实际使用的 CLI 命令与选项

下列选项名均通过本机 `wslc <command> --help` 核实：

| 用途 | 实际命令形态 | 已核实选项 | 真实测试情况 |
|---|---|---|---|
| 仅创建持久化容器 | `wslc create --cidfile <tmp> ... <image> [command] [args...]` | `--cidfile`、`--name`、`--hostname`、`-w`、`-u`、`--entrypoint`、`--network`、`--network-alias`、`--ip`、`-p`、`-P`、`--mount`、`--tmpfs`、`-e`、`--env-file`、`-l`、`--cpus`、`--memory`、`--shm-size`、`--gpus`、`--restart`、`--stop-timeout`、`--rm`、`--pull`、`--dns`、`--health-*`、`--no-healthcheck` | 帮助已核实；参数构建有单测；**真实写入待隔离验收** |
| 创建并后台启动 | `wslc run -d --cidfile <tmp> ... <image> [command] [args...]` | 同 create + `-d` | 帮助已核实；Fake 工作流已测；**真实写入待隔离验收** |
| 默认拉取 | `wslc pull <image>` | `-a/--all-tags`、`-q/--quiet` | 帮助已核实；进度流/取消 Fake 与单测已测；**真实拉取未执行** |
| 镜像列表 | `wslc images --no-trunc --digests` | `--no-trunc`、`--digests` | **只读真机已核实**：3.1.0.0 输出中文 7 列（含完整 Digest 与 64 位 ID），多条同 ID 标签保留 |
| 容器列表 | `wslc list -a --no-trunc` | `-a/--all`、`--no-trunc` | 命令只读执行成功；当前环境无容器，完整容器 ID 列的真机行形态待隔离验收 |
| 启动/停止/重启 | `wslc start|stop|restart <target>` | `start`: `-a/-i`；`stop`: `-s/-t`；`restart`: `-s/-t` | 帮助已核实；v1.5.1 原有代码走名称，v1.6.0 GUI 改为捕获/传递完整 ID；**真实 ID 目标待隔离验收** |
| 日志 | `wslc logs <target>` | `--details`、`-f`、`-n`、`-t`、`--since`、`--until` | 帮助已核实；**完整 ID 待隔离验收** |
| inspect | `wslc inspect <object-id> --format json` | `-t/--type`、`-s/--size`、`-f/--format` | 帮助已核实；`Mounts` 解析有单测/历史真机记录；**完整 ID 待隔离验收** |
| exec / attach | `wslc exec -it <target> /bin/sh`、`wslc attach <target>` | `exec`: `-d/-e/--env-file/-i/-t/-u/-w`；`attach`: 无额外选项 | 帮助已核实；本机 ConPTY 0xC0000142 问题仍待复验；**完整 ID 待隔离验收** |
| export / kill / rm | `wslc export -o <file> <target>`、`wslc kill [-s] <target>`、`wslc rm [-f/-v] <target>` | `-o`、`-s`、`-f/-v` | 帮助已核实；**完整 ID 待隔离验收** |
| cp | `wslc container cp <source> <target>` | `-a/-L/-q`；`<ctr>:<path>` 形式 | 帮助与历史 cp 语义已记录（上传目标必须是已存在目录）；**ID 目标待隔离验收** |
| 网络/卷 | `wslc network ls/create/remove/inspect`、`wslc volume ls/create/remove/inspect` | 现有 v1.5.1 用法保持 | 只读列表真机已核实；创建/删除历史已有联调；本轮未改语义 |

## 2. 目标 ID 兼容性矩阵

| 命令 | 名称 | 短 ID | 完整 ID | 推荐目标方式 | 真实测试情况 / 限制 |
|---|---|---|---|---|---|
| `create` | `--name` 仅命名新容器（冲突由引擎/校验器拦截） | 不适用（目标尚未存在） | 不适用 | 用唯一 `--name` + `--cidfile` 获取可信完整 ID | 帮助已核实；**真实写入待隔离验收**；Fake 测试通过 |
| `run -d` | 同上 | 不适用 | 不适用 | `run -d` + 唯一 `--name` + `--cidfile` | 帮助已核实；**真实写入待隔离验收**；Fake 测试通过 |
| `start` | 历史实现与 Fake 支持名称；帮助写 `<container-id>` | 未实测 | 推荐；帮助称 container ID | 完整 ID（来自 `list -a --no-trunc` / `cidfile`） | **短 ID/名称真实行为待验证**；v1.6.0 GUI 传完整 ID |
| `stop` | 同上 | 未实测 | 推荐 | 完整 ID | 同上 |
| `restart` | 同上 | 未实测 | 推荐 | 完整 ID | 同上 |
| `logs` | 历史实现与 Fake 支持名称 | 未实测 | 推荐 | 完整 ID | 同上 |
| `inspect` | 帮助称名称或 ID（历史名称路径已用） | 未实测 | 推荐 | 完整 ID；`--format json` | 同上 |
| `exec` | 历史实现与 Fake 支持名称 | 未实测 | 推荐 | 完整 ID + 独立 argv | 本机 ConPTY 故障另记；**待隔离验收** |
| `attach` | 历史实现与 Fake 支持名称 | 未实测 | 推荐 | 完整 ID | **待隔离验收** |
| `export` | 历史实现与 Fake 支持名称 | 未实测 | 推荐 | 完整 ID | **待隔离验收** |
| `kill` | 历史实现与 Fake 支持名称 | 未实测 | 推荐 | 完整 ID | **待隔离验收** |
| `remove` | 历史实现与 Fake 支持名称 | 未实测 | 推荐 | 完整 ID | **待隔离验收** |
| `cp` | 历史实现与 Fake 支持名称 | 未实测 | 推荐 | `<完整 ID>:<path>`；上传目标必须是已存在目录 | **待隔离验收** |

**限制与保守策略：**

1. 帮助文本只说明参数形状，不能证明短 ID、名称、JSON 输出或写操作的实际语义；上表所有“未实测/待验证”均不得在验收报告里写成通过。
2. v1.6.0 的 `ListContainersAsync` 使用 `list -a --no-trunc`，GUI 操作优先传捕获并复验的完整 ID；`FindTrustedContainer` 只按完整 ID 精确匹配（旧版仅短 ID 输出时仅在唯一前缀且长度 ≥12 时接受，并保持保守）。
3. 创建/运行使用 `--cidfile` 的唯一临时路径；退出码非 0 或被取消后会重新查询列表核实最终状态；**不会在 ID 操作失败后盲目回退到名称重试，也不会自动重复已发出副作用的 create/run**。
4. 使用名称或引用仍存在查询与操作之间的竞态：CLI 的 `create <image>` 按镜像引用解析（非已复验的镜像 ID），`start/stop/...` 帮助写的是 container-id，本版本未能真实验证完整 ID 是否全部命令都接受；若完整 ID 某命令不接受，需要重新设计并记录剩余竞态，不能盲目回退。
5. `--restart` 的具体取值、`--gpus` 除 `all` 外的设备语法、`--mount type=bind,source=<Windows 路径>` 在 wslc 下的实际路径接受形式、随机宿主机端口语法、健康检查选项组合目前**仅按帮助/标准语法实现并有单测**，真实兼容性待隔离验收；GUI 默认不启用 GPU、自动删除或高权限选项。
6. `wslc pull` 输出无稳定百分比字段时，GUI 使用不确定进度（`Current=Total=0`）；取消 CLI 会尽力终止进程树，但仍需重新查询确认最终资源状态。
7. 验证环境没有执行 `scripts/verify-container-isolation.ps1`；该脚本用于获得授权后的独立隔离验收，只清理本轮创建并复核过 ID/名称的资源。

## 3. v1.7.0 模板与真实后端可靠性说明

- **未新增 CLI 子命令或选项**：容器配置模板最终仍通过 `wslc create` / `wslc run -d` 与现有 `--cidfile`、结构化 `ArgumentList` 链路提交；模板本身不调用任何 `wslc` 写命令。
- **镜像复验**：模板加载时先刷新当前镜像列表，使用当前 CLI 默认会话镜像的完整 ID/摘要与模板快照做严格比较；查询失败不等同于不存在，仅 SDK 同名镜像、同引用内容变化、短 ID 前缀碰撞/多同引用歧义均会阻断并要求重新选择或确认。模板中的旧 ID/摘要不作为当前授权；提交前 `WslcCli`/Fake 仍再次严格复验当前镜像身份。
- **不自动创建/删除**：加载模板后必须由用户确认模板配置并点击创建；取消/失败/结果不确定时重新核对后端状态，不自动重试、不自动删除已创建容器；创建成功但后续列表刷新失败仍保留成功结论并提示手动刷新。
- **v1.7.0 真实验收状态**：本轮仅执行 `wslc --version`、`wslc list -a --no-trunc`、`wslc images --no-trunc --digests` 与 `Verify --read-only`；**未执行**默认拉取、`create`/`run -d`、`start/stop/restart/logs/inspect/rm/exec/attach/cp`、端口映射/卷挂载真实写入或“模板加载后真实创建”主流程。完成这些验收需要：用户明确授权的隔离环境、事先准备的隔离测试镜像（或授权默认会话拉取）、可丢弃的测试网络/卷/宿主机目录，以及允许清理本轮创建且已复核身份资源的授权。未执行项不得写成通过。
