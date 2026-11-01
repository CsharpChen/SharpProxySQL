# SharpProxySQL.Data

EF Core + SQLite 数据访问层：`DbContext`、迁移、SQLite 并发控制、种子数据与内置路由规则。只依赖 `SharpProxySQL.Core`。

- 项目整体说明：[根 README](../../README.md)
- 权威规格：[后端设计文档](../../docs/backend-design.md)

---

## 目录

```
SharpProxySQL.Data/
├─ AppDbContext.cs            # DbSet、索引、值转换（UTC 时间、字符串列表）
├─ AppDbContextFactory.cs     # dotnet-ef 设计时工厂（临时库，不碰生产数据）
├─ SqliteInfrastructure.cs    # 写串行化、审计时间戳、连接 PRAGMA
├─ DbInitializer.cs           # 幂等种子：设置默认值 + 首个管理员
├─ BuiltinRoutingRules.cs     # 7 条全局内置路由规则
└─ Migrations/                # EF Core 迁移（含模型快照）
```

## 数据表

`AppDbContext` 暴露以下 `DbSet`：

`Projects`、`Connections`、`Users`、`AdminUsers`、`ReplicationRelations`、`ReplicationLinks`、`RoutingConfigs`、`RoutingWeights`、`RoutingRules`、`FailoverConfigs`、`FailoverCandidates`、`SqlLogs`、`GlobalSettings`。

- 项目名使用 `COLLATE NOCASE` + 唯一索引，保证大小写不敏感的唯一性；连接名、代理用户名、管理员名等使用普通唯一索引。
- 时间统一以 UTC ISO 字符串存储（`DateTimeOffset` 转换器），保证 SQLite 中可比较、可排序。
- `ProxyUser.AllowedIps` 通过 `StringListConverter` + `ValueComparer` 存储，变更可被 EF 正确追踪。
- 审计表按项目 + 时间 / 用户 / 目标建立索引，支撑日志页查询。

## SQLite 并发

- `SqliteWriteGate`：进程内 `SemaphoreSlim(1,1)` 串行化所有写事务；遇 `SQLITE_BUSY/LOCKED` 按 50/150/400ms 退避重试。
- `SqliteConnectionInterceptor`：每个物理连接打开时设置 `journal_mode=WAL`、`foreign_keys=ON`、`busy_timeout=5000`、`synchronous=NORMAL`。
- `AuditingInterceptor`：保存时自动填充 `CreatedAt` / `UpdatedAt`（UTC）。

## 迁移与种子

```bash
dotnet tool restore
dotnet ef migrations add <MigrationName> \
  --project src/SharpProxySQL.Data \
  --startup-project src/SharpProxySQL.Api \
  --output-dir Migrations
```

- 迁移由 API 启动时自动执行；已有库会先备份，备份失败中止启动（备份逻辑在 `SharpProxySQL.Api/Infrastructure/DatabaseBackup.cs`）。
- 设计时工厂使用临时库文件（可用 `SPS_Database__Path` 覆盖），迁移命令不会影响运行中的配置库。
- `DbInitializer.InitializeAsync` 幂等：只补齐 `GlobalSettings` 默认值与首个管理员，不创建演示项目 / 连接 / 账号。
- 首个管理员来源优先级：`SPS_ADMIN_USERNAME` / `SPS_ADMIN_PASSWORD` → Development 默认 `admin/admin123` → 随机 20 位密码写入 `secrets/initial-admin.txt`（首次登录后删除）。

## 内置路由规则

`BuiltinRoutingRules.Definitions` 固定 7 条：`SELECT` / `SHOW` / `EXPLAIN` 指向从库，`INSERT` / `UPDATE` / `DELETE` / DDL 指向主库。规则本身定义在代码中、全局共享；数据库只保存项目级“停用内置规则”的覆盖行，`BuiltinKey` 唯一。

## 构建

```bash
dotnet build src/SharpProxySQL.Data/SharpProxySQL.Data.csproj
```

类库，无入口；随 `SharpProxySQL.Api` 一起发布。

## 相关项目

[Api](../SharpProxySQL.Api/README.md) · [Core](../SharpProxySQL.Core/README.md) · [MySql](../SharpProxySQL.MySql/README.md) · [Proxy](../SharpProxySQL.Proxy/README.md)
