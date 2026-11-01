# SharpProxySQL.MySql

控制面 MySQL 操作层：使用 `MySqlConnector` 完成连接测试、主库体检、复制账号管理、复制配置与监控、故障转移相关原子操作。只依赖 `SharpProxySQL.Core` 与 `SharpProxySQL.Data`。

- 项目整体说明：[根 README](../../README.md)
- 权威规格：[后端设计文档](../../docs/backend-design.md)（10、12、13、14 节）

---

## 结构

```
SharpProxySQL.MySql/
└─ MySqlControlPlane.cs   # 全部控制面 MySQL 操作与结果记录
```

`MySqlControlPlane` 以 Singleton 注册，内部按需创建短连接，不持有长连接、不跨调用保留事务。

## 能力

| 方法 | 用途 |
| --- | --- |
| `TestAsync` | 连接测试：版本、延迟、`server_id`、平台（`@@version_compile_os`） |
| `CheckMasterAsync` | 主库体检：`log_bin`、`server_id`、`binlog_format`、GTID 等 |
| `GetMasterStatusAsync` | 主库坐标（File/Position、`Executed_Gtid_Set`） |
| `CreateReplicationAccountAsync` / `EnsureReplicationAccountAsync` | 创建或复用复制账号并授予复制权限 |
| `CheckReplicationAccountAsync` / `TestReplicationCredentialsAsync` | 账号存在性检查、按节点验证凭据 |
| `ConfigureSlaveAsync` | Step 4：`CHANGE REPLICATION SOURCE` / `CHANGE MASTER` 并启动复制 |
| `GetSlaveStatusAsync` | 复制状态：IO/SQL 线程、延迟、GTID、错误 |
| `RestartReplicationAsync` / `SkipReplicationErrorAsync` | 手动重启复制 / 跳过错误 |
| `IsReachableAsync` / `CheckMasterHealthAsync` | 可达性、`SELECT 1` + 可写判断 |
| `SetReadOnlyAsync` / `SetWritableAsync` | fencing 与提升后的读写开关 |
| `PromoteAsync` | 提升从库为主库（`STOP REPLICA` → 清只读 → 重置复制） |
| `RepointSlaveAsync` | 其他从库重指向新主库（`auto_position` 或 File/Position） |
| `ReadServerIdAsync` | 读取 `server_id`，用于实例一致性校验 |

结果以不可变 record 返回（`ConnectionTestResult`、`MasterCheckResult`、`SlaveStatusResult`、`MasterHealthResult` 等），失败原因统一中文描述，供 API 直接返回前端。

## 关键约束

- **短超时**：故障转移关键路径统一使用 `FailoverProbeTimeoutSec = 2s`（连接 + 命令总时长），避免不可达节点拖慢切换；常规管理操作使用配置的 `Proxy:ConnectTimeoutSec`。
- **提升不可中断**：`PromoteAsync` 只限制建连超时，不整体取消，防止已执行部分提升语句时被中断；无法确认结果时抛 `PromotionUncertainException`，由 API 转成人工确认。
- **密码生命周期**：连接密码从 `ConnectionStringProtector` 解密后仅在内存与连接串中使用，不写日志、不返回接口；错误信息经 `MapError` 统一掩码。
- **多语句安全**：复制账号授权、fencing 等固定语句逐条执行；不拼接用户输入。
- **mysql.user 权限降级**：云托管主库的管理账号常无 `mysql` 库读取权限（1142/1143/1044/1227）。账号探测返回可读原因；创建/授权改用 `CREATE USER IF NOT EXISTS` + `GRANT`（已存在时保留原密码），自动回归与故障转移不因该权限中断；无法枚举 Host 时重置密码只作用于配置 Host。
- **建号失败返回业务错误**：创建、授权、重置复制账号的 `MySqlException` 由 `MapAccountOperationError` 按错误号翻译为 `42200` 业务错误（权限不足、主库只读、插件未加载、密码策略等），不冒泡成 `50000`；只记录错误号，绝不记录原始消息、SQL 片段或密码。
- **账号 DDL 可重放**：建号语句会进入主库 binlog；从库本地已有同名账号时，重放普通 `CREATE USER` 会以 1396 停止 SQL 线程。因此新建统一使用 `CREATE USER IF NOT EXISTS`（从库重放为 3163 警告），从库旧密码由提升/回归时的统一凭据重置兜底。
- **版本兼容**：复制语句同时兼容 MySQL 8.0 的 `REPLICATION SOURCE` 与 5.7 的 `MASTER` 语法，具体分支见设计文档 12.5。

## 构建

```bash
dotnet build src/SharpProxySQL.MySql/SharpProxySQL.MySql.csproj
```

类库，无入口；随 `SharpProxySQL.Api` 一起发布。

## 相关项目

[Api](../SharpProxySQL.Api/README.md) · [Core](../SharpProxySQL.Core/README.md) · [Data](../SharpProxySQL.Data/README.md) · [Proxy](../SharpProxySQL.Proxy/README.md)
