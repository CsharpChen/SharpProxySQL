# SharpProxySQL 后端设计文档（.NET 10）

> 版本：1.0  
> 日期：2026-10-28  
> 契约基线：[`docs/frontend-design.md`](./frontend-design.md)（下称“前端文档”）  
> 实现技术：.NET 10 / ASP.NET Core 10 / EF Core 10 / SQLite / MySqlConnector

---

## 0. 文档定位

### 0.1 与前端文档的关系

- **前端文档是外部契约的唯一基线**：接口路径、请求/响应字段、错误码语义、页面交互约束均以它为准。
- **本文档是后端实现设计**：补充前端文档未展开的内部结构、并发模型、协议细节、数据表缺口与运维方案。
- 两者冲突时：
  - 对外契约（API 字段、错误码、页面文案）以**前端文档**为准；
  - 内部实现（模块划分、连接池、加密方式、后台任务）以**本文档**为准；
  - 本文档第 20 节列出前端文档 5.1/第 5 节未覆盖、但前端页面已经依赖的字段与接口，作为**增量补全**，不改变既有契约。

### 0.2 术语

| 术语 | 含义 |
| --- | --- |
| 控制面 | ASP.NET Core 管理 API、SQLite 配置、后台任务、审计与指标 |
| 数据面 | 监听 `33060` 的 MySQL 协议代理，负责客户端握手、鉴权、路由与结果转发 |
| 项目（Project） | 一套主从拓扑的逻辑边界；项目名 = 客户端连接串的 `Database` = 代理路由键 |
| 主库/从库 | `Connections.Role = master / slave`；每项目至多 1 个主库、N 个从库（N ≥ 0 为合法拓扑） |
| 代理连接账号 | `Users` 表，按项目隔离，客户端连代理时使用；与 `AdminUsers` 完全独立 |
| 控制台账号 | `AdminUsers` 表，全局，仅用于登录 Web 控制台 |
| 真实 MySQL 凭据 | `Connections.ConnectionString`，仅后端解密使用，客户端不可见 |
| [FILE] / [GTID] | 复制坐标模式：file+position / `MASTER_AUTO_POSITION=1` |

### 0.3 一期范围

包含：

1. 管理控制台全部 API（登录、项目、连接、向导、监控、故障转移、读写分离、用户、审计、设置、管理员账号）。
2. MySQL 协议代理数据面：握手、代理账号鉴权、读写分离、事务粘主、预处理语句、结果转发、审计采集。
3. 主从复制向导（FILE / GTID 双分支）与复制监控。
4. 手动/自动故障转移（提升从库、切换代理写路由、拓扑落库）、旧主库自动回归（14.9）与自动切回（14.10）。
5. SQLite 配置存储、连接串加密、审计脱敏、后台任务与部署方案。

不包含（一期明确不做）：

- 存量数据自动迁移（向导只给命令，不执行备份/恢复）。
- 控制台登录 IP 白名单、失败锁定（依赖部署层网络隔离与反向代理限流）。
- 多实例/集群部署（SQLite + 单监听端口，按单实例设计）。
- MySQL 5.6 及以下、MariaDB 的完整兼容（最低 MySQL 5.7，MariaDB 仅提示不支持）。
- 代理侧 `caching_sha2_password` **客户端鉴权**（一期代理账号统一按 `mysql_native_password` 校验；真实 MySQL 后端连接支持 `caching_sha2_password`，见 8.5）。
- 读写一致性保证（写后立即读可能落到尚未追平的从库，见 11.7）。
- 故障转移后由控制面 best-effort 自动重建其他从库复制（14.6），并用已存加密凭据自动回归旧主库（14.9）与自动切回（14.10）。仅当 GTID 分歧、缺少已存复制凭据、FILE 模式、binlog 已清理或账号无管理员权限时转人工处理；自动切回失败会把原主库交回 14.9 继续自愈。

---

## 1. 总体架构

### 1.1 进程与边界

```text
┌────────────────────────────── 浏览器 ──────────────────────────────┐
│  Vue 3 控制台（/api，Bearer JWT）                                  │
└───────────────────────────────┬────────────────────────────────────┘
                                │ HTTPS（建议 Nginx 终止）
┌───────────────────────────────▼────────────────────────────────────┐
│ SharpProxySQL.Api（ASP.NET Core 10，Kestrel :5080）                │
│  ├─ Auth / AdminUsers / Projects / Connections / Users             │
│  ├─ Replication Wizard / Monitor / Failover / Routing              │
│  ├─ Dashboard / SqlLogs / Settings                                 │
│  └─ 统一响应包装、异常处理、审计、静态前端托管                     │
│                                                                    │
│  Core Services（单例/作用域）                                      │
│  ├─ ConnectionStringProtector（AES-256-GCM + 本机密钥）            │
│  ├─ MySqlControlPlane（MySqlConnector，体检/建账号/复制/监控）      │
│  ├─ RoutingEngine / GtidSet / SqlClassifier                        │
│  ├─ MetricsCollector / SqlMasker / ProxyRuntimeState               │
│  └─ 后台任务：FailoverMonitor / Rejoin / Failback / 连接健康        │
│                                                                    │
│  EF Core 10 + SQLite（WAL，单写者信号量）                          │
└───────────────┬────────────────────────────────┬───────────────────┘
                │                                │
                │ 配置/审计/指标                  │ 原始 MySQL 协议
┌───────────────▼──────────────┐   ┌─────────────▼───────────────────┐
│ SQLite: config.db            │   │ ProxyServer（TcpListener :33060）│
│ Projects / Connections / ... │   │  ProxySession × N                │
│ SqlLogs / RoutingRules / ... │   │  ├─ 客户端握手 + 代理账号鉴权    │
└──────────────────────────────┘   │  ├─ 项目解析（Database）         │
                                   │  ├─ 路由决策（主/从/事务粘主）   │
                                   │  ├─ BackendSession（真实 MySQL） │
                                   │  └─ 结果转发 + 审计/指标         │
                                   └───────┬───────────────┬─────────┘
                                           │               │
                                    ┌──────▼─────┐   ┌─────▼──────┐
                                    │ MySQL 主库 │   │ MySQL 从库 │
                                    └────────────┘   └────────────┘
```

### 1.2 关键设计决策

| 决策 | 选择 | 理由 |
| --- | --- | --- |
| 控制面框架 | ASP.NET Core 10 Minimal API + 分组扩展 | 端点集中、依赖少、与前端契约直接映射 |
| 配置存储 | SQLite + EF Core 10 | 单机部署、零外部依赖；WAL + 单写者信号量保证并发 |
| 数据面模型 | MySQL 协议**透传代理**，不重编码结果集 | 保留预处理语句、二进制结果、字符集、多结果等语义 |
| 后端连接 | 自实现最小 MySQL 客户端握手 + 原始命令转发 | 需要在任意命令粒度做项目鉴权与路由；控制面另用 MySqlConnector |
| 监听模型 | **全局单监听端口** + **项目级接入开关** | 一个 `33060` 服务所有项目；项目级启停只影响该项目会话，符合项目隔离 |
| 认证 | 控制台 JWT；代理账号 `mysql_native_password` 校验 | 两套凭据链路完全分离，错误码 401 / 1045 分离 |
| 密码存储 | 控制台 bcrypt；代理账号 `MysqlAuthString`；连接串 AES-GCM | 三类凭据不同算法、不同表、不同链路 |
| 后台任务 | `BackgroundService` + `PeriodicTimer` | 复制轮询、主库健康、连接健康探测、自动故障转移、旧主回归、自动切回、审计清理、备份 |
| 单实例 | 文件锁 + 端口独占 | SQLite 与代理端口均不适合多实例无协调运行 |

### 1.3 状态归属

| 状态 | 存放位置 | 生命周期 |
| --- | --- | --- |
| 项目/连接/账号/规则/配置 | SQLite | 持久 |
| 复制关系/候选/权重 | SQLite | 持久 |
| SQL 审计 | SQLite | 按保留天数清理 |
| 代理监听状态、活跃会话 | 内存 | 进程生命周期 |
| 项目代理接入开关 | `Projects.ProxyEnabled` | 持久 |
| QPS / 流量 / TOP5 计数 | 内存环形桶 | 进程生命周期（重启清零） |
| 连接测试票据 | 内存 TTL 10 分钟 | 进程生命周期 |
| 故障转移任务进度 | 内存 + Serilog 审计 | 完成后保留 30 分钟 |
| 向导步骤进度 | **仅前端内存** | 页面会话；后端不持久化 |
| 复制账号密码 | `ReplicationRelations.SyncPasswordCipher`（AES-GCM 密文） | 持久；明文只在请求/执行栈，供旧主库自动回归（12.7 / 14.9）与切回后重建复制（14.10） |

---

## 2. 技术选型

| 组件 | 选型 | 说明 |
| --- | --- | --- |
| 运行时 | .NET 10（LTS） | 长期支持；全异步 I/O，后台任务使用 `BackgroundService` + `Task.Delay`/`CancellationToken` |
| Web | ASP.NET Core 10 Minimal API | `MapGroup("/api")` + `IResult`；`ApiExceptionMiddleware` 统一异常与响应包装 |
| ORM | EF Core 10.0.14 + `Microsoft.EntityFrameworkCore.Sqlite` | 迁移、部分索引、`COLLATE NOCASE`；写操作串行化 |
| SQLite | `Microsoft.Data.Sqlite` + SQLitePCLRaw 2.1.13（SQLite 3.53.3） | WAL、`busy_timeout`、在线备份 API；已避开 SQLite 已知漏洞版本 |
| MySQL 客户端（控制面） | `MySqlConnector` 2.6.2 | 体检、测试连接、建复制账号、复制状态、故障转移 |
| 数据面协议 | 自研 `SharpProxySQL.Proxy` | 直接处理 MySQL 包；不依赖 ORM |
| 认证 | `Microsoft.AspNetCore.Authentication.JwtBearer` 10 | HS256；`sub/name/jti/iat/exp` |
| 控制台密码 | `BCrypt.Net-Next`（cost 12） | 可平滑切换 Argon2id；只存哈希 |
| 代理账号密码 | 自研 `MysqlNativePassword` | `*HEX(SHA1(SHA1(password)))`；握手时校验 |
| 日志 | Serilog + 控制台/滚动文件 | 结构化日志；SQL/密码统一脱敏 |
| 限流 | `System.Threading.RateLimiting` | 登录接口默认按 IP 固定窗口限流（20 次/分钟，无排队），超限 429 + 统一 JSON；其余接口不额外限流 |
| 测试 | xUnit + `WebApplicationFactory` + Testcontainers MySQL（规划） | 单元/集成/协议三层；仓库暂未包含测试项目（见 20） |
| 前端托管 | ASP.NET Core 静态文件 + `MapFallbackToFile` | API 自托管 `wwwroot`，History 路由回退 `index.html`；未匹配的 `/api/**` 不回退 |
| 部署 | Windows Service / systemd / Docker | 单进程；反向代理终止 TLS；一键发布脚本与 Dockerfile 见 19.1 |

> 不使用 Native AOT / trimming：EF Core 动态查询、反射与 SQLite provider 不适合一期 AOT；发布为框架依赖或自包含均可。

---

## 3. 解决方案结构

```text
SharpProxySQL/
├─ src/
│  ├─ SharpProxySQL.Api/                 # Web 宿主、端点、后台服务、JWT、单实例锁
│  │  ├─ Program.cs                      # 启动编排：锁、JWT、DI、迁移、种子、代理
│  │  ├─ Endpoints/                      # Auth/Projects/Connections/复制/故障转移/设置/健康检查
│  │  ├─ Services/                       # 后台服务与业务编排（见 17）
│  │  ├─ Infrastructure/                 # ApiSupport、备份、DTO、入参校验、JWT、单实例锁
│  │  ├─ Contracts/Requests.cs           # 控制面请求 DTO
│  │  ├─ Dockerfile                      # 多阶段镜像（前端 → SDK → ASP.NET 运行时）
│  │  ├─ appsettings.json
│  │  └─ wwwroot/                        # 前端构建产物（npm run build 写入，不入库）
│  ├─ SharpProxySQL.Core/                # 领域实体、契约、路由引擎、安全组件、运行期状态
│  │  ├─ Entities/Entities.cs
│  │  ├─ Contracts/                      # ApiContract、SqlAuditContracts
│  │  ├─ Routing/                        # RoutingEngine、SqlClassifier
│  │  ├─ Runtime/                        # 故障转移任务、指标、代理状态、服务器时间
│  │  └─ Security/                       # 加密、脱敏、GTID、原生密码、IP 匹配
│  ├─ SharpProxySQL.Data/                # EF Core DbContext、迁移、种子、内置路由规则
│  │  ├─ Migrations/
│  │  ├─ AppDbContext.cs
│  │  ├─ DbInitializer.cs
│  │  └─ BuiltinRoutingRules.cs
│  ├─ SharpProxySQL.MySql/               # 控制面 MySQL 操作（MySqlConnector）
│  │  └─ MySqlControlPlane.cs            # 连接测试、向导、复制管理、故障转移原子操作
│  └─ SharpProxySQL.Proxy/               # MySQL 协议代理数据面
│     ├─ ProxyServer.cs                  # TcpListener 与监听生命周期
│     ├─ ProxySession.cs                 # 握手、命令循环、事务状态
│     ├─ MySqlPackets.cs                 # 协议包编解码
│     ├─ BackendPool.cs                  # 后端连接池
│     ├─ BackendConnection.cs            # 单条后端连接
│     └─ ProjectConfigProvider.cs        # 项目/账号/路由配置读取与缓存
├─ frontend/                             # Vue 3 控制台（独立构建，产物写入 Api/wwwroot）
├─ docs/                                 # 前后端设计文档
├─ publish.ps1 / publish.cmd             # 一键发布：前端编译 + 平台选择 + dotnet publish
├─ SharpProxySQL.slnx
└─ dotnet-tools.json                     # dotnet-ef 工具清单
```

依赖方向：`Api → Core/Data/MySql/Proxy`；`Proxy → MySql/Core/Data`；`MySql → Data/Core`；`Data → Core`；`Core` 不依赖任何实现项目。前端不参与 .NET 编译，仅通过 `/api` 与静态文件托管与后端协作。各子项目 README 见 [Api](../src/SharpProxySQL.Api/README.md)、[Core](../src/SharpProxySQL.Core/README.md)、[Data](../src/SharpProxySQL.Data/README.md)、[MySql](../src/SharpProxySQL.MySql/README.md)、[Proxy](../src/SharpProxySQL.Proxy/README.md)。

### 3.1 DI 生命周期

| 类型 | 生命周期 | 说明 |
| --- | --- | --- |
| `IDbContextFactory<AppDbContext>` | Singleton | 代理/后台任务/API 均通过工厂创建短生命周期上下文 |
| `SqliteWriteGate`（`SemaphoreSlim(1,1)`） | Singleton | 所有写事务串行化，避免 SQLite 升级锁冲突 |
| `ProxyServer` / `ProxyRuntimeState` | Singleton | 监听器与全局状态 |
| `RoutingEngine` / `MetricsCollector` | Singleton | 无状态/线程安全计数 |
| `ConnectionStringProtector` | Singleton | 密钥常驻内存 |
| `MySqlControlPlane` | Singleton | 内部按需创建连接；不持有长连接 |
| 端点处理 | Scoped | 通过工厂获取 DbContext |
| `BackgroundService` | Hosted | 单实例运行 |

---

## 4. 配置与启动

### 4.1 配置样例

```json
{
  "Urls": "http://*:5080",
  "Database": {
    "Path": "data/config.db"
  },
  "Jwt": {
    "Issuer": "SharpProxySQL",
    "Audience": "SharpProxySQL.Console",
    "ExpiresMinutes": 480
  },
  "Proxy": {
    "Port": 33060,
    "MaxConnections": 500,
    "ConnectTimeoutSec": 3,
    "HandshakeTimeoutSec": 10,
    "IdleTimeoutSec": 28800,
    "MaxPacketBytes": 16777216,
    "BackendPoolMaxPerConnection": 50
  },
  "Security": {
    "KeyStorePath": "secrets/master.key"
  },
  "Logging": {
    "Level": "Information",
    "AuditRetentionDays": 30,
    "SlowQueryMs": 500
  },
  "Cors": {
    "AllowedOrigins": ["http://localhost:5173", "http://127.0.0.1:5173"]
  },
  "Audit": {
    "QueueCapacity": 10000,
    "BatchSize": 200,
    "FlushIntervalMs": 500
  }
}
```

- 生产环境建议显式注入 `Jwt:SigningKey`；未注入时回退到 `secrets/jwt.key`（7.2）。`Security:KeyStorePath` 指向的主密钥文件**不得提交仓库**。
- 环境变量前缀 `SPS_`，例如 `SPS_Jwt__SigningKey`、`SPS_Database__Path`。
- `Proxy.Port` / `MaxConnections` / `ConnectTimeoutSec` 同时可在控制台“系统设置”修改；DB 中的值覆盖 appsettings 默认值（见 16 节）。
- 控制面另有**固定的故障转移探测超时** `MySqlControlPlane.FailoverProbeTimeoutSec=2s`，不随 `Proxy.ConnectTimeoutSec` 变化：故障转移关键路径（主库探活、候选校验、fencing、提升、坐标读取）统一使用 2s，且为**连接 + 命令总时长**（接受 TCP 但命令挂起的实例同样会在 2s 内判为不可达），避免不可达节点把切换拖到十秒级；常规管理操作仍用 `ConnectTimeoutSec`。`PromoteAsync` 只使用 2s 建连超时，不整体取消，避免已执行部分提升语句时被中断。
- 不存在演示数据开关：初始化只写首个管理员与 `GlobalSettings` 默认值（5.6），业务数据全部由控制台创建。`appsettings.Development.json` 仅覆盖数据库路径、代理端口与日志级别；开发环境首次启动在未设置 `SPS_ADMIN_PASSWORD` 时创建 `admin/admin123`（5.6.2）。

### 4.2 启动顺序

1. 解析并校验 Options（`ValidateOnStart`）；非法端口等配置错误直接启动失败。JWT 密钥未配置时回退到 `secrets/jwt.key`（见 7.2），不阻断启动。
2. 确保数据库目录存在；打开 SQLite，执行 `PRAGMA journal_mode=WAL; foreign_keys=ON; busy_timeout=5000; synchronous=NORMAL;`。
3. 执行 EF Core 迁移；迁移前若数据库文件已存在且非空，先做一次在线备份（失败则中止，避免半迁移）；首次启动（文件不存在或为空库）跳过备份。
4. 初始化（详见 5.6）：
   - 若 `AdminUsers` 为空：按 5.6.2 创建首个管理员；
   - 补齐 `GlobalSettings` 默认值并写入 `seed.version`；
   - 将上次异常中断的 `ReplicationRelations.Status='pending'` 保留，由监控任务刷新。
5. 启动后台任务（审计写入与过期清理、自动故障转移巡检、旧主库回归、自动切回、连接健康探测、配置库自动备份，见 17）。
6. 启动代理监听器；绑定失败时 API 仍启动，代理状态标记为 `stopped`，日志记录 `Critical`，允许在设置页改端口后重启。
7. 输出启动摘要（版本、API 地址、代理端口、DB 路径；**不输出任何密码**）。

### 4.3 优雅关闭

- 收到 `SIGTERM` / Windows Service stop：
  1. 停止接受新连接；
  2. 向所有活跃代理会话发送 `ERROR 2013` 并关闭；
  3. 停止后台任务，等待当前批次落库（最多 5s）；
  4. 刷新审计队列，释放 SQLite 连接。
- 强制超时 15s，避免服务管理器反复重启。

### 4.4 单实例保护

- 启动时对 `config.db.lock` 获取独占文件锁；失败则退出并提示“已有实例在运行”。
- 代理端口绑定失败同样视为实例冲突或端口占用，记录明确日志。

---

## 5. 数据模型

### 5.1 ER 关系

```text
Projects 1 ─── N Connections
    │ 1                │
    │                  ├── 1 ReplicationRelations (ProjectId UNIQUE)
    │                  │        └── N ReplicationLinks ── N Connections(SlaveConnId)
    │                  ├── N RoutingWeights
    │                  ├── N RoutingRules
    │                  ├── N FailoverCandidates
    │                  └── N Users（代理连接账号）
    ├── 1 RoutingConfigs
    ├── 1 FailoverConfigs
    └── N SqlLogs（逻辑关联，无外键）
AdminUsers（全局，无项目外键）
```

### 5.2 基线表

完全采用前端文档 5.1 的 `Projects`、`Connections`、`AdminUsers`、`Users`、`ReplicationRelations`、`ReplicationLinks`、`RoutingConfigs`、`RoutingWeights`、`FailoverConfigs`、`FailoverCandidates`。映射约定：

| 约定 | 实现 |
| --- | --- |
| 主键 | `INTEGER PRIMARY KEY AUTOINCREMENT`；EF `ValueGeneratedOnAdd` |
| 时间 | `TEXT`，UTC ISO 8601（`yyyy-MM-ddTHH:mm:ss.fffZ`）；`DateTimeOffset` 转换器 |
| 布尔 | `INTEGER 0/1`；EF `bool` 转换 |
| 外键 | 全部 `ON DELETE RESTRICT`；EF `DeleteBehavior.Restrict` |
| 项目名唯一 | `Name TEXT NOT NULL UNIQUE COLLATE NOCASE`；EF 列 `UseCollation("NOCASE")` + 唯一索引 |
| 主库唯一 | 部分唯一索引 `ux_conn_master ON Connections(ProjectId) WHERE Role='master'`；EF `HasFilter` |
| 连接串 | 存 AES-GCM 密文；实体字段名为 `ConnectionStringCipher`，映射到 `ConnectionString` 列 |
| `AllowedIps` | JSON 数组文本；EF `ValueConverter<List<string>, string>` + `ValueComparer`（按元素比较，集合原地增删可被识别） |
| 枚举 | `TEXT` 存储（`master/slave`、`manual/auto`、`pending/ok/error`、`roundRobin/weighted`） |

### 5.3 实现补全表与列

> 前端文档 5.1 未列出以下对象，但前端页面/接口已经依赖。它们是**增量补全**，不修改 5.1 既有列；建议下一轮前端文档修订时合并。

说明：下列 SQL 仅表达语义与约束，实际列顺序、默认值、NOT NULL 约束以 EF Core 迁移生成为准；实现时不得手写执行本段 SQL。所有 `UpdatedAt` 列由 `SaveChanges` 拦截器统一维护（新增时等于 `CreatedAt`，更新时刷新），端点代码不得各自赋值。

```sql
-- 项目：代理接入开关（项目级启停，不影响监听器）
ALTER TABLE Projects ADD COLUMN ProxyEnabled INTEGER NOT NULL DEFAULT 1;
ALTER TABLE Projects ADD COLUMN UpdatedAt TEXT;

-- 连接：列表/编辑页字段与“先测试后保存”凭据
ALTER TABLE Connections ADD COLUMN Note TEXT;
ALTER TABLE Connections ADD COLUMN MaxConnections INTEGER NOT NULL DEFAULT 100;
ALTER TABLE Connections ADD COLUMN LastTestedAt TEXT;
ALTER TABLE Connections ADD COLUMN LastTestFingerprint TEXT; -- SHA-256(规范化连接串)
ALTER TABLE Connections ADD COLUMN ServerVersion TEXT;
ALTER TABLE Connections ADD COLUMN ServerPlatform TEXT; -- Windows/Linux/macOS，来自 @@version_compile_os 归一化（10.4 / 12.3）
ALTER TABLE Connections ADD COLUMN LastLatencyMs INTEGER;
ALTER TABLE Connections ADD COLUMN ServerId INTEGER;
ALTER TABLE Connections ADD COLUMN PendingRejoin INTEGER NOT NULL DEFAULT 0; -- 故障转移降级后等待自动回归（14.9）
ALTER TABLE Connections ADD COLUMN RejoinMessage TEXT;                       -- 自动回归进度/阻塞原因（仅展示）
ALTER TABLE Connections ADD COLUMN FailbackPending INTEGER NOT NULL DEFAULT 0; -- 自动回归完成后等待自动切回（14.10）
ALTER TABLE Connections ADD COLUMN UpdatedAt TEXT;

-- 连接名称在项目内唯一，保证手动提升时“输入连接名称”可精确确认
CREATE UNIQUE INDEX ux_conn_name ON Connections(ProjectId, Name);

-- 复制关系：向导/监控所需 GTID 与阈值
ALTER TABLE ReplicationRelations ADD COLUMN GtidMode TEXT;         -- ON / OFF
ALTER TABLE ReplicationRelations ADD COLUMN GtidExecuted TEXT;
ALTER TABLE ReplicationRelations ADD COLUMN LagThresholdSec INTEGER NOT NULL DEFAULT 5;
ALTER TABLE ReplicationRelations ADD COLUMN SyncPasswordCipher TEXT; -- AES-GCM，仅供旧主库自动回归（12.7 / 14.9）

-- 读写分离配置：页面表单字段
ALTER TABLE RoutingConfigs ADD COLUMN RemoveFailedSlave INTEGER NOT NULL DEFAULT 1;
ALTER TABLE RoutingConfigs ADD COLUMN ProbeIntervalSec INTEGER NOT NULL DEFAULT 10;
ALTER TABLE RoutingConfigs ADD COLUMN TransactionForceMaster INTEGER NOT NULL DEFAULT 1;
ALTER TABLE RoutingConfigs ADD COLUMN ForUpdateForceMaster INTEGER NOT NULL DEFAULT 1;

-- 故障转移：提升前后的追平等待与冷却
ALTER TABLE FailoverConfigs ADD COLUMN PromoteMaxLagSec INTEGER NOT NULL DEFAULT 0;
ALTER TABLE FailoverConfigs ADD COLUMN PromoteCatchUpTimeoutSec INTEGER NOT NULL DEFAULT 10;
ALTER TABLE FailoverConfigs ADD COLUMN AutoFailoverCooldownSec INTEGER NOT NULL DEFAULT 60;
ALTER TABLE FailoverConfigs ADD COLUMN AutoFailback INTEGER NOT NULL DEFAULT 1;       -- 旧主回归追平后自动切回（14.10）
ALTER TABLE FailoverConfigs ADD COLUMN FailbackDelaySec INTEGER NOT NULL DEFAULT 120;  -- 切回稳定窗口（秒）

-- 复制链路唯一（防止同一从库重复绑定同一关系）
CREATE UNIQUE INDEX ux_repl_link ON ReplicationLinks(RelationId, SlaveConnId);

-- SQL 路由规则（内置定义在代码中，全局共享；表中只存项目级停用覆盖 + 自定义规则）
CREATE TABLE RoutingRules (
  Id          INTEGER PRIMARY KEY AUTOINCREMENT,
  ProjectId   INTEGER NOT NULL REFERENCES Projects(Id) ON DELETE RESTRICT,
  BuiltinKey  TEXT,                            -- 非空：内置规则的项目级覆盖（select/show/.../ddl）
  Name        TEXT NOT NULL,
  MatchType   TEXT NOT NULL,                 -- prefix / regex
  Pattern     TEXT NOT NULL,
  Target      TEXT NOT NULL,                 -- master / slave
  SqlMode     TEXT NOT NULL DEFAULT 'read',  -- read / write（展示语义）
  Description TEXT,
  Builtin     INTEGER NOT NULL DEFAULT 0,
  Enabled     INTEGER NOT NULL DEFAULT 1,
  CreatedAt   TEXT NOT NULL,
  UpdatedAt   TEXT
);
CREATE INDEX ix_routing_rules_project ON RoutingRules(ProjectId, Id);
-- 每个项目对同一内置规则最多一条覆盖；NULL 不参与唯一性，故自定义规则可有多条
CREATE UNIQUE INDEX ux_routing_rules_project_builtin ON RoutingRules(ProjectId, BuiltinKey);

-- SQL 审计（刻意不建外键：项目删除后仍保留审计记录）
CREATE TABLE SqlLogs (
  Id           INTEGER PRIMARY KEY AUTOINCREMENT,
  ProjectId    INTEGER NOT NULL,
  UserId       INTEGER,
  Username     TEXT NOT NULL,
  SourceIp     TEXT,
  ConnectionId INTEGER,
  TargetRole   TEXT,
  TargetName   TEXT,
  SqlType      TEXT NOT NULL,                -- read / write
  SqlText      TEXT NOT NULL,                -- 落库前已脱敏、截断
  SqlSummary   TEXT,
  DurationMs   INTEGER NOT NULL,
  Success      INTEGER NOT NULL,
  ErrorCode    INTEGER,
  ErrorMessage TEXT,                         -- 已脱敏、截断
  Slow         INTEGER NOT NULL DEFAULT 0,
  CreatedAt    TEXT NOT NULL
);
CREATE INDEX ix_sql_logs_project_time ON SqlLogs(ProjectId, CreatedAt DESC);
CREATE INDEX ix_sql_logs_project_user ON SqlLogs(ProjectId, Username);
CREATE INDEX ix_sql_logs_project_target ON SqlLogs(ProjectId, TargetName);

-- 全局设置（键值）
CREATE TABLE GlobalSettings (
  Key       TEXT PRIMARY KEY,
  Value     TEXT NOT NULL,
  UpdatedAt TEXT NOT NULL
);

-- 迁移对存量行：Note 为 NULL，MaxConnections=100，ProxyEnabled=1，
-- GtidMode 为 NULL，LagThresholdSec=5，其余 NOT NULL 列取 DEFAULT；
-- UpdatedAt 为 NULL，由应用层下次更新时填充。
```

补全理由：

| 补全项 | 前端依赖点 |
| --- | --- |
| `Connections.Note/MaxConnections/ServerVersion/LastTestedAt/LatencyMs` | 4.3 表格与编辑表单 |
| `Connections.ServerPlatform` | 4.3 表格“平台”列；12.3 按平台生成 my.ini/my.cnf 与重启提示 |
| `Connections.LastTestFingerprint` | 后端强制“改连接字段必须先测试成功” |
| `Connections.ServerId` | 向导 Step 4 的 `server_id` 冲突比对与展示 |
| `Projects.ProxyEnabled` | 4.2 项目级“启动/停止代理” |
| `ReplicationRelations.GtidMode/GtidExecuted/LagThresholdSec` | 4.4/4.6 GTID 分支与延迟阈值 |
| `RoutingConfigs` 四个字段 | 4.7 全局策略表单 |
| `RoutingRules` | 4.7 规则表格；5.1 漏建 |
| `SqlLogs` | 4.9 审计页；5.1 漏建 |
| `GlobalSettings` | 4.10 设置页需要持久化 |
| `FailoverConfigs` 三个字段 | 提升时追平等待、自动转移冷却（页面不直接展示） |

### 5.4 删除顺序（事务内，禁止静默级联）

**删除连接**（`DELETE /connections/{id}`）：

1. `RoutingWeights` 中 `ConnectionId = ?`；
2. `FailoverCandidates` 中 `ConnectionId = ?`；
3. 若 `Role='slave'`：删除 `ReplicationLinks` 中 `SlaveConnId = ?`；
4. 若 `Role='master'`：按 `ReplicationLinks`（`RelationId` 属于本项目）→ `ReplicationRelations`（`ProjectId`）顺序删除；
5. 删除 `Connections` 行；
6. 提交后递增该连接的 `ConnectionEpoch`，关闭引用它的数据面会话（下一次命令返回 2013）。

**删除项目**（`DELETE /projects/{projectId}`）：

1. 前置校验：存在 `Connections`、`ReplicationRelations`、`Users` 任一 → 返回业务错误，文案见 9.4；**不做静默清理**；
2. 关闭该项目所有代理会话（发送 2013）；
3. 事务内按顺序：
   `RoutingWeights` / `FailoverCandidates` → `RoutingRules` → `RoutingConfigs` / `FailoverConfigs` → `ReplicationLinks` → `ReplicationRelations` → `Users` → `Connections` → `Projects`；
4. `SqlLogs` 不删除（审计保留，按保留天数自然清理）。

> `RoutingRules` 是本文档补全表，故在前端文档 5.1 删除顺序基础上插入；其余顺序与前端文档一致。外键 `RESTRICT` 作为最后兜底，任何清理失败整事务回滚并返回业务错误。

### 5.5 SQLite 并发

- WAL 模式，读不阻塞写；写仍为单写者。
- 所有写操作通过 `SqliteWriteGate` 串行化；写事务使用 `BEGIN IMMEDIATE` 语义（先获取写锁，避免读→写升级死锁）。
- `busy_timeout=5000`；捕获 `SQLITE_BUSY` 后最多重试 3 次（指数退避 50/150/400ms）。
- 批量审计写入使用独立连接与短事务，避免与业务事务争锁过久；队列满时丢弃并记录计数，绝不阻塞代理。审计批次写入失败时整批丢弃并计数（不做单条重试，避免半批写入与重复），每 60s 汇总一次丢弃数与失败批次数到日志；`busy_timeout` 内重试 2 次（100ms 与 300ms），仍失败则丢弃该批。
- 迁移与在线备份互斥；备份使用 SQLite Online Backup API，不直接复制 WAL 文件。

### 5.6 初始化数据（Seed）

> 目标：全新安装后无需手工改库即可登录控制台；同时保证生产环境不会出现文档写明的弱口令。

#### 5.6.1 内容与开关

| 内容 | 说明 | 执行条件 | 失败处理 |
| --- | --- | --- | --- |
| 首个管理员 | `admin`（或 `SPS_ADMIN_USERNAME`），见 5.6.2 | `AdminUsers` 为空 | 事务回滚并终止启动 |
| `GlobalSettings` 默认值 | 5.6.3 的键，仅插入缺失项 | 每次启动；幂等 | 事务回滚并终止启动 |
| `seed.version` | 基线种子版本号 | 每次启动；幂等 | 事务回滚并终止启动 |

- 没有 `SeedDemoData` 之类的演示数据开关，也没有演示种子；初始化内容仅限上表。
- 空库初始化后 `Projects`、`Users`、`Connections`、`ReplicationRelations`、`ReplicationLinks`、`FailoverCandidates`、`SqlLogs` 全部为空；前端各页面显示空态，属预期行为。

#### 5.6.2 首个管理员（默认账号密码）

`AdminUsers` 为空时，按以下优先级创建唯一一个启用管理员：

| 优先级 | 条件 | 用户名 | 密码 | 用途 |
| --- | --- | --- | --- | --- |
| 1 | 设置了 `SPS_ADMIN_PASSWORD` | `SPS_ADMIN_USERNAME`（默认 `admin`） | `SPS_ADMIN_PASSWORD` | 生产/测试部署 |
| 2 | `Development` 且未设置 `SPS_ADMIN_PASSWORD` | `admin` | `admin123` | 本地联调 |
| 3 | 非 `Development` 且以上都未提供 | `admin` | 20 位随机密码，写入 `secrets/initial-admin.txt`（0600） | 生产首次启动 |

规则：

- **默认登录账号 `admin`，开发环境默认密码 `admin123`**；这是唯一预置账号。弱口令只允许出现在 `Development`，**生产不存在任何文档默认口令**。
- 密码以 bcrypt（work factor 12，随机盐）存储；明文只存在于创建时的环境变量或开发默认常量中，**不写 SQLite、不写日志、不出现在任何 API 响应**。
- `AdminUsers` 非空时不做任何修改：不重建、不重置、不覆盖已有 `admin`。
- `SPS_ADMIN_PASSWORD` 只在首次创建时生效；之后修改环境变量不会改密码，需登录控制台修改（7.3）。只设置用户名不设置密码不视为“已提供”。
- 随机密码文件权限 `0600`；生产首次登录后应删除。日志只打印文件路径，不打印密码。
- 启动摘要只记录管理员用户名与来源（环境变量/开发默认/随机生成）。

登录示例（传输约定见 7.1）：

```http
POST /api/auth/login
Content-Type: application/json

{ "username": "admin", "password": "admin123" }
```

```json
{
  "code": 0,
  "message": "ok",
  "data": {
    "token": "<jwt>",
    "username": "admin"
  }
}
```

失败返回 HTTP 200 + `{ "code": 401, "message": "用户名或密码错误", "data": null }`；受保护接口的未认证仍是 HTTP 401（6.1、7.1）。

本地首次启动：`dotnet run --project src/SharpProxySQL.Api`（`launchSettings.json` 默认 `ASPNETCORE_ENVIRONMENT=Development`），即可用 `admin/admin123` 登录；若手工改为 `Production` 且未设置环境变量，则按优先级 3 生成随机密码。

#### 5.6.3 全局设置默认值

`GlobalSettings` 中缺失的键才插入，已有值不覆盖：

| Key | 默认值 | 说明 |
| --- | --- | --- |
| `proxy.port` | `33060` | 代理监听端口 |
| `proxy.maxConnections` | `500` | 全局最大客户端连接 |
| `proxy.connectTimeoutSec` | `10` | 后端连接超时 |
| `logging.level` | `Information` | Serilog 级别 |
| `logging.auditRetentionDays` | `30` | 审计保留天数 |
| `storage.autoBackup` | `true` | 每日自动备份 |
| `seed.version` | `1` | 基线种子版本，供后续增量迁移判断 |

- `storage.sqlitePath` 不落库，始终来自配置（16.1）。
- 设置页 PUT 写入的就是这些键；读取时按 16.1 合并默认值。
- `seed.*` 是内部键，不出现在 `GET /api/settings`；`PUT /api/settings` 不得覆盖或删除。

#### 5.6.4 不预置业务数据

- 初始化**不写入** `Projects`、`Users`（代理账号）、`RoutingConfigs`/`RoutingRules`/`RoutingWeights`、`FailoverConfigs`/`FailoverCandidates`、`Connections`、`ReplicationRelations`/`ReplicationLinks`、`SqlLogs`，也不创建第二个管理员。
- 原因：
  - 连接必须指向真实 MySQL，且正常入口要求“先测试后保存”（10.5）。伪造主机会让监控、主库健康检查与自动故障转移持续报错，甚至触发无意义的提升流程；
  - 代理账号、路由与故障转移策略依赖真实项目与拓扑，预置值会在首次配置时造成歧义；
  - 审计数据必须来自真实流量，不能伪造。
- 新库首次登录后：仪表盘、项目、连接、复制、故障转移、用户、审计页面均为空态；项目由用户在“项目管理”创建。内置路由规则由代码统一提供，创建项目时不写入任何规则行（11.3）；需要时由用户添加项目自定义规则。
- 本地联调时直接通过控制台添加真实 MySQL 连接并测试，不做任何数据预置。

#### 5.6.5 幂等、顺序与重跑

- 执行时机：迁移完成之后、后台任务与代理监听器启动之前（4.2 第 4 步）。
- 单事务：管理员 → `GlobalSettings` → `seed.version`；任一步失败回滚并终止启动。
- 全部按主键/唯一键判重，只插入缺失行，绝不更新/删除已有行；重复启动不重复、不重置。
- `seed.version` 已存在时不做数据变更，仅补齐缺失的设置键。
- 不提供演示数据重跑入口；需要重新初始化时删除数据库文件后重启（仅在确认无数据时操作）。
- 种子日志只记录对象名与“已创建/已存在”，**不打印任何密码或连接串**。

#### 5.6.6 验收

1. 开发环境（未设置 `SPS_ADMIN_PASSWORD`）用 `admin/admin123` 可登录；生产随机模式下 `secrets/initial-admin.txt` 存在且权限为 `0600`。
2. `POST /api/auth/login` 返回 JWT；错误密码返回 HTTP 200 + `code=401`。
3. `GET /api/projects` 返回 `[]`；`GET /api/admin-users` 只返回 `admin`；`GET /api/sql-logs` 为空。
4. `GET /api/settings` 返回 5.6.3 的默认值。
5. 重启进程后数据不重复、不重置；`admin` 的 `PasswordHash` 保持不变。
6. 数据库文件与运行日志中检索不到任何明文密码；连接串均为密文。

---

## 6. API 通用约定

### 6.1 响应包装

```json
{ "code": 0, "message": "ok", "data": {} }
```

- 成功：HTTP 200，`code = 0`。
- 业务/校验错误：HTTP 200，`code ≠ 0`，`data = null`；前端统一弹 `message`。
- 未认证/Token 失效：HTTP 401，`code = 401`；前端清理 token 并跳转登录。**登录失败是例外**，见 7.1。
- 未处理异常：HTTP 500，`code = 50000`，`message = "服务器内部错误"`；不返回堆栈。
- 限流：HTTP 429，`code = 42900`。

### 6.2 错误码

| code | HTTP | 含义 |
| --- | --- | --- |
| `0` | 200 | 成功 |
| `40001` | 200 | 参数校验失败 |
| `401` | 401 | 未认证或 Token 失效 |
| `401` | 200 | 登录失败（兼容前端拦截器，见 7.1；仅 `/auth/login`） |
| `40400` | 200 | 资源不存在 |
| `40900` | 200 | 唯一约束冲突 |
| `40901` | 200 | 存在关联数据，拒绝删除 |
| `40902` | 200 | 并发操作冲突（如故障转移进行中） |
| `42200` | 200 | 业务规则不满足 |
| `42900` | 429 | 请求过于频繁 |
| `50000` | 500 | 服务器内部错误 |

后端错误消息直接使用前端文档中的中文文案（如“项目名已存在（大小写不敏感）”“主从 server_id 必须不同”），避免前端二次映射。

### 6.3 认证与作用域

- 除 `POST /api/auth/login` 与健康检查外，所有 `/api/**` 要求 `Authorization: Bearer <token>`。
- 项目作用域接口统一为 `/api/projects/{projectId}/...`；处理前校验项目存在，否则 `40400`。
- `GET/PUT /api/settings`、`/api/admin-users` 为全局接口，不带项目作用域。
- 查询参数中的 `projectId` 不参与鉴权（单管理员模型），但路径中的项目必须存在。

### 6.4 分页、时间与校验

- 分页默认 `page=1,size=20`，`size` 上限 `100`；响应 `{ list, total, page, size }`。偏移量按 `long` 计算，超出总数直接返回空页，避免极大页码导致整数溢出或大偏移查询。
- 时间输入（`timeFrom/timeTo`）按**服务器本地时区**解析 `yyyy-MM-dd HH:mm:ss`，查询前转 UTC；输出时间统一 UTC ISO 8601（`yyyy-MM-ddTHH:mm:ss.fffZ`）。SQLite 存储固定 UTC，EF `DateTimeOffset` 转换器统一实现为：写入前 `ToUniversalTime()`，格式 `yyyy-MM-ddTHH:mm:ss.fffZ`；读取时按 UTC 解析。部署时必须设置 `TZ` 环境变量（容器或服务），`/health` 响应中暴露 `timezone` 字段供排查。若 `TZ` 未设置，按 UTC 处理并记录一次 `Warning`。
- 字符串字段 `trim` 后校验；项目名、用户名、连接名长度上限见各模块。
- 所有 ID 为正整数；非法 ID 返回 `40001`。

### 6.5 异常映射

- 自定义 `BusinessException(code, message)` → 200 包装。
- `DbUpdateException` 唯一约束 → 根据索引名映射为具体文案（项目名、用户名、连接名、主库唯一）。
- `MySqlException` 在业务层转换为中文错误，**原始异常只进脱敏日志**（不含密码/SQL 参数）。
- 未捕获异常由 `IExceptionHandler` 记录 `TraceId`，响应只给通用文案。

---

## 7. 控制台认证与管理员账号

### 7.1 登录

`POST /api/auth/login`

```json
{ "username": "admin", "password": "********" }
```

成功：

```json
{ "code": 0, "message": "ok", "data": { "token": "<jwt>", "username": "admin" } }
```

失败（**HTTP 200 + code 401**，兼容现有前端拦截器）：

```json
{ "code": 401, "message": "用户名或密码错误", "data": null }
```

> 前端文档要求“登录失败统一返回 HTTP 401”，但现有 `request.js` 对 HTTP 401 固定提示“登录已过期，请重新登录”并跳登录页，会覆盖“用户名或密码错误”。因此后端对 `/auth/login` 的失败返回 HTTP 200 + body `code=401`；其余受保护接口的 Token 失效仍返回真正的 HTTP 401。若后续前端调整 401 处理为优先展示 `error.response.data.message`，可无缝切回 HTTP 401（见 22.4）。

实现要点：

- 只查 `AdminUsers`，`Enabled=1`；**绝不查 `Users`**。
- 用户名不存在时仍执行一次 bcrypt 校验（固定 dummy hash），降低时序枚举风险。
- 失败原因不区分账号不存在/密码错误/已停用。
- 用户名长度 1–64、密码长度 1–128，超限直接按“用户名或密码错误”处理。
- 成功后更新 `LastLoginAt`（补全列，可选）并记录审计日志（不含密码）。
- **登录限流默认开启**：`/api/auth/login` 按客户端 IP 固定窗口限流（20 次/分钟，无排队），超限返回 HTTP 429 且 body `code=ErrorCodes.TooManyRequests`；反向代理部署时应把真实客户端 IP 透传到 `X-Forwarded-For`（见 19.3）。
- 首次成功登录后自动删除 `secrets/initial-admin.txt`，避免初始密码长期留在磁盘。

### 7.2 JWT

| 项 | 值 |
| --- | --- |
| 算法 | HS256 |
| Claims | `sub`=AdminUsers.Id，`name`=Username，`jti`=Guid，`iat`，`exp` |
| 有效期 | 480 分钟（可配置） |
| 校验 | Issuer/Audience/Lifetime，`ClockSkew=30s` |
| 密钥 | 至少 32 字节；优先配置 `Jwt:SigningKey`（环境变量 `SPS_Jwt__SigningKey`），缺失/过短时回退到 `secrets/jwt.key`（首次启动自动生成，0600）并记录 Warning，不再使用内置默认值 |
| 撤销 | 一期无状态；改密/停用不即时撤销已签发 token（最长 8 小时），后续可加 `SecurityStamp` |

### 7.3 管理员账号 CRUD

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/admin-users` | 列表，返回 `id/username/enabled/createdAt` |
| POST | `/api/admin-users` | `{ username, password, enabled }`；bcrypt 存储 |
| PUT | `/api/admin-users/{adminUserId}` | `{ password?, enabled? }`；`username` 不可改 |
| DELETE | `/api/admin-users/{adminUserId}` | 删除；二次确认由前端完成 |

约束：

- 用户名 `^[A-Za-z0-9._-]{3,32}$`，全局唯一（大小写敏感）。
- 密码非空，建议 ≥ 12；上限 128。响应绝不返回哈希。
- 编辑时若请求体 `username` 与当前不同 → `42200`“用户名不可修改，改名请删除重建”。
- **实现级安全护栏（默认开启）**：不允许停用或删除最后一个启用的管理员账号，返回“不能停用/删除最后一个启用的管理员账号”。前端无需改动；可通过配置关闭。

### 7.4 首次启动管理员

初始化细节见 5.6.2，这里只列不可违反的约束：

- 仅当 `AdminUsers` 为空时创建，创建后永不自动重置；
- 开发环境（未设置 `SPS_ADMIN_PASSWORD`）默认 `admin/admin123`，仅限本地；
- 生产使用 `SPS_ADMIN_USERNAME` / `SPS_ADMIN_PASSWORD`；未提供密码则生成 20 位随机密码写入 `secrets/initial-admin.txt`（0600），日志只打印路径；
- 密码仅存 bcrypt 哈希；明文不入库、不入日志、不出现在响应；
- 不允许停用或删除最后一个启用的管理员（7.3）；
- 首个管理员创建后，后续账号只能通过控制台维护。

---

## 8. 代理数据面（核心）

### 8.1 职责与监听

- 代理只做四件事：**终止客户端协议、校验代理账号、选择后端节点、转发命令与结果**；不执行配置写入。
- 全局单监听端口（默认 `33060`），所有项目共享；项目级“启动/停止代理”只是接入开关：
  - `Projects.Enabled=0` 或 `Projects.ProxyEnabled=0` → 新连接 1049；
  - 已有会话在下一次命令（或停止动作主动推送）返回 2013 并关闭；
  - 监听器本身不因单项目停止而关闭。
- `TcpListener` 设置 `NoDelay=true`，backlog 512；每连接一个 `ProxySession`，受全局 `MaxConnections` 限制（超出返回 1040）。
- 所有网络读写异步；使用 `System.IO.Pipelines` 或带缓冲的 `NetworkStream` 实现背压，避免大结果集占满内存。

### 8.2 包格式与会话状态

- 每个 MySQL 包：3 字节小端长度 + 1 字节序号 + payload；单包最大 `16MB`（可配置），超过直接断开。
- 序号规则：
  - 握手阶段由代理生成；
  - 命令阶段客户端命令序号为 0，后端响应从 1 开始，透传时保持后端序号；
  - 代理主动构造的 ERR/OK 使用当前期望序号。
- `ProxySession` 状态：

```text
Connecting → Handshaking → Authenticated → Ready → CommandLoop → Closing
```

- 关键字段：`ProjectId`、`UserId`、`Username`、`ClientIp`、`ProjectEpoch`、`UserEpoch`、`ConnectionEpochs`、`CurrentDatabase`、`InTransaction`、`AutocommitOff`、`PreparedStatements`、`BackendSessions`、`LastActivityAt`。

### 8.3 握手

1. 客户端连接后，代理发送 `Initial Handshake Packet`：
   - protocol version `10`；
   - server version `8.0.36-SharpProxySQL`（可配置；用于客户端兼容性，不代表真实版本）；
   - connection id（进程内自增）；
   - 20 字节随机 scramble（不含 `0x00`）；
   - capability flags：
     `CLIENT_PROTOCOL_41 | CLIENT_SECURE_CONNECTION | CLIENT_PLUGIN_AUTH | CLIENT_PLUGIN_AUTH_LENENC_CLIENT_DATA | CLIENT_CONNECT_WITH_DB | CLIENT_TRANSACTIONS | CLIENT_MULTI_RESULTS | CLIENT_PS_MULTI_RESULTS | CLIENT_DEPRECATE_EOF | CLIENT_LONG_PASSWORD | CLIENT_LONG_FLAG`；
   - 默认字符集 `utf8mb4`（collation 45）；
   - auth plugin `mysql_native_password`。
2. 读取 `HandshakeResponse41`：客户端 capability、max packet、charset、username、auth response、database、auth plugin、连接属性。
3. 代理只接受自己声明的 capability 交集；不支持压缩、`LOCAL INFILE`、多语句（`CLIENT_MULTI_STATEMENTS` 不宣告）。
4. 若客户端指定 `caching_sha2_password`，代理发送 `AuthSwitchRequest` 切换到 `mysql_native_password`；客户端不支持则 1045。
5. 鉴权通过后发送 OK：`sequence = 客户端响应序号 + 1`，status `SERVER_STATUS_AUTOCOMMIT`。
6. 握手超时 10s；超时直接关闭，不发送错误。

### 8.4 项目解析与代理账号鉴权

**顺序固定：先解析项目，再校验账号。**

1. 从握手包取 `Database`：
   - 空 → `ERROR 1049 (42000): Unknown database ''`，关闭；日志补充中文“未指定 Database（项目名）”。
   - 按 `Projects.Name COLLATE NOCASE` 查询（`lower(Name)=lower(@db)`）。
   - 不存在、`Enabled=0` 或 `ProxyEnabled=0` → `ERROR 1049 (42000): Unknown database '<db>'`，关闭；不暴露“项目已停用”。
2. 在**命中项目内**查 `Users`：
   ```sql
   SELECT * FROM Users
   WHERE ProjectId = @projectId AND Username = @username AND Enabled = 1;
   ```
   **禁止全局按用户名查询。**
3. 校验顺序（任一失败统一 1045）：
   - 账号存在且启用；
   - 来源 IP 匹配 `AllowedIps`（空数组/NULL 表示不限制；支持 `%` 通配；`localhost` 按连接地址处理）；
   - `MysqlAuthString` 校验通过。
4. 失败响应：
   ```
   ERROR 1045 (28000): Access denied for user '<username>'@'<clientIp>' (using password: YES|NO)
   ```
   **不区分**账号不存在、密码错误、IP 不允许；不得在消息或日志中暴露“账号存在但 IP 不允许”。

**`mysql_native_password` 校验算法**：

- 存储：`MysqlAuthString = "*" + UPPER(HEX(stage2))`，其中 `stage2 = SHA1(SHA1(password))`（20 字节）。
- 客户端 token（握手包 auth response）：`token = SHA1(password) XOR SHA1(scramble || stage2)`。
- 服务端校验：
  1. 从 `MysqlAuthString` 解出 `stage2`；
  2. 计算 `salt = SHA1(scramble || stage2)`；
  3. 计算 `stage1' = token XOR salt`；
  4. 计算 `candidate = SHA1(stage1')`；
  5. 常量时间比较 `candidate` 与 `stage2`，相等即通过。
- 空密码：拒绝创建（代理账号密码非空）；若历史数据存在空 `MysqlAuthString`，一律 1045。
- 代理账号密码重置后，新连接使用新 verifier；已有连接不重新鉴权，直到断开（可配合 `UserEpoch` 主动断开，见 8.9）。

### 8.5 后端连接（真实 MySQL）

**控制面**（测试连接、向导、监控、故障转移）使用 `MySqlConnector`：短连接、超时、参数化、结果集小。
除连接测试外，控制面连接串**不指定 `Database`**——健康探测/复制管理只需服务器级权限，若业务库被删除或改名，带库连接会让探活误判主库宕机（进而误触发故障转移）。连接测试仍带 `Database`，以便提前暴露库不存在问题。
**数据面**使用自研最小 MySQL 客户端，以便逐命令转发：

1. 从 `Connections.ConnectionString` 解密，解析出 host/port/database/uid/password/charset/ssl。
2. 建立 TCP（或 TLS），读取真实 MySQL 握手包，发送 `HandshakeResponse41`：
   - 用户名/密码使用连接串中的真实凭据；
   - capability 取客户端与后端支持的**交集**（保留 `CLIENT_DEPRECATE_EOF`、`CLIENT_MULTI_RESULTS`、`CLIENT_PS_MULTI_RESULTS`）；
   - 不启用压缩、不启用 `LOCAL INFILE`；
   - 字符集优先使用客户端协商值，失败回退 `utf8mb4`。
3. 认证插件：
   - `mysql_native_password`：按 8.4 算法生成响应；
   - `caching_sha2_password`：先 fast auth；若服务端要求 full auth：
     - 连接启用 TLS（`SslMode=Required/Preferred`）时发送明文密码；
     - 未启用 TLS 时请求服务端 RSA 公钥（`0x02`），用 `RSA.Encrypt`（OAEP）加密 `password XOR scramble` 后发送；
   - 若后端要求代理不支持的插件 → 关闭并返回业务错误“后端 MySQL 认证插件不受支持”。
4. 连接超时 `ConnectTimeoutSec`（默认 3s）；失败映射为 2003/2013 类错误，记录节点名，不记录密码。
5. 连接建立后按需发送 `COM_INIT_DB` 设置默认库（项目名或连接级 `Database` 覆盖值）。

> 数据面后端连接**不复用**控制面 MySqlConnector 连接；两者隔离，避免控制面长事务/结果集影响代理。

### 8.6 命令循环

| 命令 | 处理 |
| --- | --- |
| `COM_QUIT (0x01)` | 关闭所有后端会话，结束 |
| `COM_INIT_DB (0x02)` | 更新当前库并转发到当前后端会话；**不切换项目**；无后端会话则记录，首次建立后端连接时携带 |
| `COM_QUERY (0x03)` | 分类 SQL → 选节点 → 转发 → 流式回传 |
| `COM_FIELD_LIST (0x04)` | 转发到主库（或当前节点），仅用于兼容旧客户端 |
| `COM_PING (0x0e)` | 直接返回 OK，不触发后端连接 |
| `COM_CHANGE_USER (0x11)` | 一期不支持，返回 1047；客户端需重连 |
| `COM_STMT_PREPARE (0x16)` | 分类 SQL、选节点、后端 prepare、映射语句 ID |
| `COM_STMT_EXECUTE (0x17)` | 查映射、必要时 re-prepare、转发 |
| `COM_STMT_SEND_LONG_DATA (0x18)` | 转发到语句所属后端，不回包 |
| `COM_STMT_CLOSE (0x19)` | 关闭后端语句，不回包 |
| `COM_STMT_RESET (0x1a)` | 转发，返回 OK |
| `COM_SET_OPTION (0x1b)` | 仅接受 `CLIENT_MULTI_STATEMENTS` 关闭；返回 EOF/OK |
| `COM_STMT_FETCH (0x1c)` | 转发（游标） |
| `COM_RESET_CONNECTION (0x1f)` | 清空会话状态、关闭后端会话、返回 OK |
| 其他 | `ERROR 1047 (08S01): Unknown command` |

### 8.7 路由决策

`RoutingEngine.Decide(sql, sessionState, projectConfig) → RoutingDecision`：

```text
1. 会话处于事务中（SERVER_STATUS_IN_TRANS）或 autocommit=0 → 主库
2. 会话状态类语句（SET/USE/BEGIN/COMMIT/ROLLBACK/SAVEPOINT/LOCK/UNLOCK/
   PREPARE/EXECUTE/DEALLOCATE/CALL/LOAD DATA）→ 主库
3. SQL 含 FOR UPDATE / FOR SHARE / LOCK IN SHARE MODE → 主库
4. 写语句 / 多语句 / 无法判定为纯读 → 主库（先于自定义规则，自定义规则不能把写语句导向从库）
5. 纯读语句：自定义规则（按 Id 倒序，先命中先返回）→ 规则目标
6. 内置规则：
   SELECT / SHOW / EXPLAIN / DESC / DESCRIBE → 从库（被项目停用的内置读规则不再生效）
   INSERT / UPDATE / DELETE / REPLACE / DDL → 主库
   其他/无法识别 → 主库
7. 目标为从库但无健康从库 → 主库兜底
```

实现细节：

- **写安全优先**：写语句、多语句在进入自定义规则匹配前直接返回主库；否则一条 `INSERT` 的正则规则会把写流量引到从库，造成主从分叉。
- **停用内置读规则**：`SELECT`/`SHOW`/`EXPLAIN` 等内置规则被项目停用后，读取走主库兜底，而不是绕过停用标记继续路由从库；`DESC`/`DESCRIBE` 视为 `SELECT` 的别名始终可用。
- **SQL 预处理**：去除首尾空白与注释（`-- `、`#`、`/* ... */`），保留原始文本用于审计；取第一个关键字。
- **`WITH` CTE**：一期保守处理——若顶层最终语句可判定为 `SELECT` 且不含写关键字 → 从库，否则主库。
- **`CALL` 后状态**：执行成功后会话标记为 stateful，后续读也走主库（详见 8.8）。
- **`EXPLAIN ANALYZE <DML>`**：实际会执行 DML，按写语句处理走主库。
- **`SELECT ... INTO OUTFILE/DUMPFILE`**：会写服务端文件，按写语句处理走主库。
- **多语句**：一期不宣告 `CLIENT_MULTI_STATEMENTS`；若客户端仍发送分号分隔语句，整条按“含写则主库”处理；分号后的行注释（`-- `、`#`）与块注释不计为“还有语句”。
- **`SET autocommit`**：支持 `SET [SESSION] autocommit=0/1`、`@@session.autocommit`、`:=` 与 `ON/OFF` 简写。
- **规则匹配**：
  - `prefix`：`sql.StartsWith(pattern, OrdinalIgnoreCase)`；
  - `regex`：`Regex` 超时 50ms；保存时编译校验，非法正则拒绝；优先 `RegexOptions.NonBacktracking`（不支持的构造回退普通模式）；编译结果按 pattern 进程内缓存，避免每请求重复编译。
  - 自定义规则优先于内置；内置规则定义在代码中、所有项目共享，只能按项目停用（`RoutingRules.BuiltinKey` 覆盖行），不可编辑或删除。
- **从库选择**：
  - `roundRobin`：每项目 `Interlocked.Increment` 计数器取模；
  - `weighted`：读取 `RoutingWeights.Weight`（缺省 100），按健康节点权重做累积随机；
  - 跳过 `Enabled=0`、熔断打开、复制线程异常的节点；全部不可用 → 主库。
  - 零从库（N=0）是合法拓扑：`PickSlave` 返回空 → 所有读请求回退主库，代理启停/连接管理/路由配置均不强制从库。
- **熔断**：网络/连接类错误（2003/2013/1040/1045 后端）连续 3 次 → 打开 `ProbeIntervalSec`；半开只放行一次探测并立即重新武装窗口，探测失败继续打开、成功清零。SQL 语义错误（1064/1062 等）与连接池容量耗尽（`BackendCapacityException`，节点本身健康）不计入节点失败。
- **从库失败回退**：读请求在建立从库连接或传输阶段失败时，自动改投主库执行并返回主库结果，不向客户端暴露从库故障；回退成功视为主库健康，回退失败只记录健康状态并保留原始错误。该行为受项目开关 `RemoveFailedSlave` 控制，关闭时从库错误直接返回客户端（设计 8.7）。
- **路由测试** `POST /routing/test` 复用同一 `RoutingEngine`，不执行 SQL，只返回 `{ target, node, rule, sqlType }`。

### 8.8 会话状态、事务与预处理语句

**事务粘主**：

- `BEGIN` / `START TRANSACTION` 成功（OK 包 `SERVER_STATUS_IN_TRANS`）→ 会话 `InTransaction=true`，后续所有命令走主库。
- `COMMIT` / `ROLLBACK` 成功后清除；`SAVEPOINT`/`ROLLBACK TO` 保持在主库。
- `SET autocommit=0` → `AutocommitOff=true`，所有命令走主库，直到 `SET autocommit=1` 或连接关闭。
- 事务期间即使 SQL 是 `SELECT` 也不路由从库；这是 4.7“事务内全部走主库”的硬约束。

**会话状态类语句**：

- `SET` 变量、`SET NAMES`、临时表、`LOCK TABLES`、用户变量等会改变会话状态。
- 一期策略：**出现此类语句后将会话标记为 stateful，后续读也走主库**，避免向从库重放状态导致不一致；代价是部分读流量不回从库。
- `SET NAMES`/`SET CHARACTER SET` 同时更新代理记录的字符集，并在新建后端连接时使用。
- `CALL` 执行成功后，会话标记为 stateful（存储过程可能 `SET` 变量、建临时表），后续读也走主库，直到 `COM_RESET_CONNECTION` 或连接关闭。
- 连接释放到池前若为 stateful → 直接关闭，不归还池。

**预处理语句**：

- `COM_STMT_PREPARE`：
  - 分类 SQL；从库读语句在 prepare 时选定从库并建立后端语句；
  - 目标从库建连失败且 `RemoveFailedSlave=1` 时，改在主库 prepare，语句自此固定绑定主库；
  - 代理分配客户端语句 ID，映射 `clientStmtId → { backendSession, backendStmtId, sql, target, sqlType }`；
  - 返回的 prepare OK 包中语句 ID、列数、参数数重写为客户端 ID；列/参数定义原样转发。
- `COM_STMT_EXECUTE`：
  - 查找映射；若后端会话已失效（节点故障/故障转移），按原 SQL 在新节点重新 prepare，重写语句 ID后执行；
  - 读语句在“建立后端会话”阶段失败（尚未向客户端发送任何响应）时，改投主库并重新 prepare 后执行；该语句自此绑定主库；
  - 二进制结果集原样转发；
  - 响应已开始转发后的执行失败不自动重试（避免重复执行与协议错乱）。
- `COM_STMT_CLOSE/RESET/SEND_LONG_DATA` 转发到语句所属后端；`CLOSE` 无响应。
- 每会话语句上限 1024；超出返回 1461。

### 8.9 响应转发与错误

- 结果集：列定义 → 行 → EOF/OK，按后端序号原样转发；若客户端宣告 `CLIENT_DEPRECATE_EOF` 而后端未宣告，代理需将结果集末尾的 EOF 包转换为 OK 包（保留 `SERVER_MORE_RESULTS_EXISTS` 标志），反之亦然；转换时序号保持不变，仅包类型与 payload 结构改变。`SERVER_MORE_RESULTS_EXISTS` 时继续读取下一结果。
- 大结果集：读写缓冲 64KB，边读边写；客户端慢时背压到后端 socket，不无限堆积。
- 多结果/存储过程：透传；`CLIENT_MULTI_RESULTS` 已宣告。
- `LOAD DATA LOCAL INFILE`：代理不宣告 `CLIENT_LOCAL_FILES`；若客户端仍请求，返回 `ERROR 1148 (42000): The used command is not allowed`。
- 后端错误包：原样转发（错误号/SQLSTATE/消息），但**在审计日志中对消息做脱敏与截断**。
- 代理主动错误：

| 场景 | 错误包 |
| --- | --- |
| 项目不存在/停用/代理停止（新连接） | `1049 (42000) Unknown database '<db>'` |
| 未指定 Database | `1049 (42000) Unknown database ''` |
| 代理账号认证失败 | `1045 (28000) Access denied for user '<u>'@'<ip>' (using password: YES/NO)` |
| 项目停用/删除/代理停止（已有连接） | `2013 (HY000) Lost connection to MySQL server during query`，随后关闭 |
| 连接数超限 | `1040 (08004) Too many connections` |
| 不支持的命令 | `1047 (08S01) Unknown command` |
| 数据包过大 | `1153 (08S01) Got a packet bigger than 'max_allowed_packet' bytes` |

**会话失效检查点**：每条命令开始前检查：

- `Project.Enabled && Project.ProxyEnabled`；否则发送 2013 并关闭；
- 项目是否存在；否则 2013；
- `User.Enabled` 且 `UserEpoch` 未变；否则 1045 并关闭；
- 使用的 `ConnectionEpoch` 是否变化（连接被编辑/删除）；变化则关闭对应后端会话并按需重连；连接已删除则 2013。

### 8.10 后端连接池

- Key：`(ConnectionId, Database, CapabilityFlags, Charset)`。
- 每个 `Connections.MaxConnections` 限制该 `ConnectionId` 下所有池 Key 的后端物理会话总数（不是每 Key 上限）；全局上限由 `Proxy.MaxConnections` 控制。获取连接时先检查该 `ConnectionId` 总计数，再检查全局计数，任一超限则等待或返回 1040/2013。
- 获取：优先空闲；无空闲且未达上限则新建；达上限等待（默认 5s），超时返回 2013（`BackendCapacityException`，见 8.11）。
- 归还：
  - 纯读、无事务、无语句、无 `SET` → `COM_RESET_CONNECTION` 后归还；
  - 事务中、stateful、有待关闭语句 → 直接关闭。
- 健康：借出前 `COM_PING`；失败丢弃并重试一次。
- 连接编辑/删除 → `ConnectionEpoch++`；池中该连接的会话全部标记失效并关闭。
- 故障转移 → 主库 `ConnectionEpoch++`，所有会话的写连接失效；新写请求连接新主库。

### 8.11 与故障转移的协作

- `ProxyRuntimeState` 保存每个项目的 `WriteEpoch` 与新主库连接 ID。
- 故障转移切换步骤中：
  1. 项目进入 `Switching`，新写请求短暂排队（最多 5s）；
  2. 原子替换写目标；
  3. 旧主库会话在下一命令收到 2013 或后端错误；
  3a. 排队中的写请求出队后、发往后端前，必须重新读取 `WriteEpoch`：若与入队时不一致，按新目标重放；若目标已切换为新主库，发往新主库；若项目处于 `Switching` 且超时，返回 2013。
  4. 通过 3a 检查且目标已切换为新主库的写请求，发往新主库；3a 判定 Switching 超时的请求返回 2013，不再发往后端；
  5. 读请求不受影响（继续走从库）。
- 切换期间不保证事务连续性；未提交事务会失败，需业务侧重试。风险说明见 14.8。
- 实现约束：`WriteEpoch` 的读取与后端命令发送必须在同一临界区（或使用 `Volatile.Read` 加发送前复核），避免检查后到发送前发生切换。
- 实现约束：写请求 `TryEnterWrite` 成功后，**必须在 `finally` 中 `ExitWrite`**；任何异常路径（含参数错误、发送失败、结果中继失败）都不能遗漏，否则 `WaitForWritesAsync` 会一直等待到超时，切换被无谓拖慢。
- 实现约束：只有“主库真实不可用”才计入写失败信号——已取得后端连接后的后端错误（2013）或建连阶段的连接拒绝/超时/IO 错误；认证/协议错误与连接池容量耗尽（`BackendCapacityException`，2013）不计入，否则池饱和会误触发故障转移（见 14.7）。

### 8.12 限制与防护

| 项 | 默认 | 说明 |
| --- | --- | --- |
| 最大连接数 | 500 | 全局；超出 1040 |
| 握手超时 | 10s | 防慢速握手 |
| 空闲超时 | 8h | 超时关闭（不发送错误） |
| 单包上限 | 16MB | 超出 1153 |
| 每会话预处理语句 | 1024 | 超出 1461 |
| 后端连接获取超时 | 5s | 超时 2013 |
| 查询大小 | 1MB | 超出 1153（可配置） |
| 客户端写缓冲 | 64KB | 背压，不无限增长 |

---

## 9. 项目管理 API

### 9.1 端点

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/projects` | 项目摘要列表（非分页） |
| POST | `/api/projects` | 新建项目 |
| POST | `/api/projects/check-name` | `{name}` → `{available}` |
| GET | `/api/projects/{projectId}` | 项目摘要 |
| PUT | `/api/projects/{projectId}` | 编辑显示名/备注 |
| PATCH | `/api/projects/{projectId}/status` | `{enabled}` 启用/停用 |
| DELETE | `/api/projects/{projectId}` | 删除（前置校验） |

### 9.2 项目摘要

```json
{
  "id": 1,
  "name": "Aproject",
  "displayName": "A 项目",
  "note": "",
  "enabled": true,
  "proxyEnabled": true,
  "createdAt": "2026-10-01T02:00:00.000Z",
  "masterAddress": "192.168.1.10:3306",
  "masterCount": 1,
  "slaveCount": 2,
  "replicationStatus": "ok",
  "gtidMode": "ON",
  "routingConfigured": true,
  "failoverConfigured": true
}
```

- `replicationStatus`：`none | pending | ok | error`，综合规则：
  - 无 `ReplicationRelations` 行，返回 `none`；
  - `Status='pending'`，返回 `pending`；
  - `Status='ok'` 且所有 `ReplicationLinks` 对应从库 IO/SQL 均为 `Yes` 且延迟小于等于 `LagThresholdSec`，返回 `ok`；
  - `Status='ok'` 但任一从库 IO/SQL 非 `Yes` 或延迟超阈值，返回 `error`；
  - `Status='error'`，返回 `error`。
- `masterAddress` 取主库 `Server:Port`；无主库为空串。
- `routingConfigured` / `failoverConfigured` 以配置表是否存在行为准。

### 9.3 新建/编辑校验

- 项目名：
  - `^[A-Za-z_][A-Za-z0-9_]{0,63}$`；
  - 不以数字开头（**产品约束**，MySQL 本身允许）；
  - 大小写不敏感唯一；应用层 `lower(name)` 查重，DB 层 `UNIQUE COLLATE NOCASE` 兜底；
  - 创建后不可修改；`PUT` 请求体中的 `name` 被忽略或返回 `42200`。
- `check-name` 只返回参考结果；并发下仍以唯一索引为准，冲突文案“项目名已存在（大小写不敏感）”。
- 新建项目事务内：
  1. 插入 `Projects`；
  2. **不**写入任何 `RoutingRules` 行（内置规则由代码提供）与 `RoutingConfigs` / `FailoverConfigs`（保持“未配置”状态，但 GET 返回默认值，见 11.2/14.1）。

### 9.4 停用与删除

- `PATCH status`：
  - 停用后新连接 1049；已有会话在下一条命令 2013；后台复制监控仍可运行（用于恢复后观察）。
  - 启用后新连接恢复；已有会话不受影响。
- `DELETE`：
  - 存在连接、复制关系或代理账号 → `40901`，文案：
    **“项目下存在连接、复制关系或代理账号，无法删除。请先清理该项目的数据库连接、复制关系与代理连接账号；代理账号可前往『用户管理』页面删除后重试”**；
  - 否则关闭会话并按 5.4 顺序清理；成功返回 `data:null`。

---

## 10. 数据库连接 API

### 10.1 端点

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/projects/{projectId}/connections` | 连接列表（支持 `role`、`keyword`） |
| POST | `/api/projects/{projectId}/connections` | 新增 |
| PUT | `/api/projects/{projectId}/connections/{id}` | 编辑（角色不可改） |
| DELETE | `/api/projects/{projectId}/connections/{id}` | 删除（按 5.4 顺序） |
| POST | `/api/projects/{projectId}/connections/{id}/retire` | 退役旧主库（仅限待回归 / 待切回的从库，见 14.11） |
| POST | `/api/projects/{projectId}/connections/test` | `{connectionString}` 测试未保存连接 |
| POST | `/api/projects/{projectId}/connections/{id}/test` | 测试已保存连接 |

### 10.2 连接 DTO

```json
{
  "id": 1,
  "projectId": 1,
  "name": "master-primary",
  "role": "master",
  "server": "192.168.1.10",
  "port": 3306,
  "database": "Aproject",
  "uid": "root",
  "charset": "utf8mb4",
  "connectionString": "Server=192.168.1.10;Port=3306;Database=Aproject;Uid=root;Pwd=******;CharSet=utf8mb4;",
  "hasPassword": true,
  "status": "connected",
  "enabled": true,
  "pendingRejoin": false,
  "rejoinMessage": null,
  "failbackPending": false,
  "note": "生产主库",
  "weight": 100,
  "maxConnections": 300,
  "serverVersion": "8.0.36",
  "serverId": 1,
  "platform": "Windows",
  "latencyMs": 3,
  "lastTestedAt": "2026-10-28T02:00:00.000Z"
}
```

- `connectionString` 始终打星，**绝不返回明文**；`hasPassword` 表示是否配置了密码。
- `status`：`connected / disconnected`，取最近一次测试/健康探测结果；未测试为 `disconnected`。
- `weight` 仅从库有效，实际存 `RoutingWeights`；主库返回 100 占位。
- `pendingRejoin/rejoinMessage`：故障转移降级后的旧主库为 `true` + 回归进度文案；该状态下编辑接口拒绝 `enabled=true`（14.9）。
- `failbackPending`：旧主库已完成自动回归、正在等待自动切回为 `true`（14.10）；切回成功后清除。
- `serverId` 在测试成功时读取 `@@server_id` 并保存。
- `platform` 在测试成功时读取 `@@version_compile_os` 并归一化保存：含 `win` → `Windows`，含 `linux` → `Linux`，`mac/osx/darwin` → `macOS`，其他原样截断至 32 字符；未测试过为 `""`。仅用于展示与生成平台化配置片段（12.3），不参与路由。

### 10.3 连接字符串解析与加密

- 使用自定义解析器兼容前端双模式：
  - 键名不区分大小写；
  - 支持 `Server/Host/Data Source`、`Port`、`Database/Initial Catalog`、`Uid/User/User ID/Username`、`Pwd/Password`、`CharSet/Character Set`、`SslMode` 及扩展键；
  - 未知键保留在规范化字符串末尾；拒绝 `AllowLoadLocalInfile=true`（控制面测试强制 false）。
- 保存前：
  1. 解析并校验 `Server` 非空、`Port ∈ [1,65535]`、`Database` 非空（缺省填项目名）、`Uid` 非空；
  2. 生成规范化连接串：仅包含连接相关键（`Server/Host/Data Source`、`Port`、`Database/Initial Catalog`、`Uid/User/User ID/Username`、`Pwd/Password`、`CharSet/Character Set`、`SslMode` 及未知扩展键）；不包含 `Note`、`Weight`、`MaxConnections`、`Enabled` 等非连接字段。键名统一小写，按字典序排列，值去除首尾空白；`SslMode` 缺省时按 `Preferred` 参与规范化。伪代码：

     ```text
     normalize(cs):
       kv = parse(cs)                      # 键名小写，已知键别名归一
       kv = filter(kv, key in CONNECTION_KEYS or key not in KNOWN_NON_CONNECTION_KEYS)
       if "sslmode" not in kv: kv["sslmode"] = "preferred"
       return join_sorted(kv, "=", ";")
     fingerprint = SHA256(normalize(cs))
     ```
  3. 用 `ConnectionStringProtector` 加密整串，存 `Connections.ConnectionString`。
- 加密：
  - AES-256-GCM；随机 12 字节 nonce；16 字节 tag；
  - 存储格式 `enc:v1:<base64(nonce||cipher||tag)>`；
  - AAD 固定 `SharpProxySQL.ConnectionString`；
  - 主密钥：Windows 用 DPAPI 保护后存 `secrets/master.key`；Linux 用 0600 文件密钥；
  - 密钥轮换：离线命令重加密全部连接串；一期不自动轮换；
  - 解密仅在建立后端连接/测试时发生，明文不落日志、不进异常消息。

### 10.4 测试连接

`POST /connections/test`

```json
{ "connectionString": "Server=localhost;Port=3306;Database=Aproject;Uid=root;Pwd=123456;" }
```

成功/失败都返回 `code=0`，由前端展示：

```json
{ "ok": true, "serverVersion": "8.0.36", "latencyMs": 3, "error": "", "platform": "Linux" }
```

```json
{ "ok": false, "serverVersion": "", "latencyMs": null, "error": "Can't connect to MySQL server on '10.0.0.5:3306' (10061)", "platform": null }
```

实现：

- MySqlConnector，`ConnectionTimeout=5`，`AllowUserLocalInfile=false`；
- 执行 `SELECT VERSION(), @@server_id, @@version_compile_os`，记录往返耗时，并归一化 `platform`；
- 错误映射：
  - `1045` → “账号或密码错误”；
  - `1049` → “数据库不存在”；
  - `2003/2013/10061` → “网络不通或 MySQL 未启动”；
  - 超时 → “连接超时”；
  - SSL → “SSL 证书/握手失败”。
- 测试成功时写入内存测试票据（见 10.5）。

后台自动探测（`ConnectionHealthService`）：

- 每 15 秒对“已启用项目中的启用连接 + 待回归旧主（`PendingRejoin=1`，系统停用但需展示在线状态）”执行一次 `SELECT VERSION(), @@server_id, @@version_compile_os`，并发上限 8，只读探测、不改动目标实例；纯人工停用的连接不探测；
- 单轮结果在 `SqliteWriteGate` 内一次落库：成功写 `LastTestedAt/LastLatencyMs/ServerVersion/ServerId/ServerPlatform`；失败写 `LastTestedAt` 并置 `LastLatencyMs=NULL`（保留上次成功版本与平台）；
- 连接列表的 `status` 据此推导，节点宕机后最多一个探测周期即显示为断开，无需人工点“测试”；
- 手动测试行为不变，成功时仍写入 10.5 的测试票据。

### 10.5 先测试后保存（后端强制）

前端文档要求“新建或修改连接字段后必须先测试成功才能保存”。后端以**指纹票据**兜底：

- 内存 `ConnectionTestTicketStore`：Key = `(ProjectId, Fingerprint)`，Value = `{ testedAt, serverVersion, serverId, latencyMs }`，TTL 10 分钟。
- 新建：
  - 计算提交连接串的 fingerprint；
  - 无有效票据 → `42200`“请先测试连接，测试成功后才能保存”；
  - 有票据 → 保存，并写入 `LastTestedAt/LastTestFingerprint/ServerVersion/ServerId/LastLatencyMs`。
- 编辑：
  - 若 fingerprint 与 `LastTestFingerprint` 相同（只改名称/备注/权重/最大连接数）→ 直接保存；
  - `MaxConnections`、`Note`、`Weight` 不参与 fingerprint，修改这些字段无需重测；修改 `Server/Port/Database/Uid/Pwd/CharSet/SslMode` 任一字段必须重新测试。
  - 若不同 → 必须有新票据，否则拒绝；
  - 角色字段不可改；若请求体 `role` 与当前不同 → `42200`“角色不可修改，请删除后重建”。
- 已保存连接测试成功 → 更新 `LastTestedAt` 等字段，并写入票据（用于同串再次保存）。
- 服务重启票据丢失，用户重新测试即可；这是可接受的降级。

### 10.6 新增/编辑/删除规则

- 主库唯一：
  - `role=master` 且项目已有主库 → `40900`“每个项目只允许一个主库”；
  - 并发由 `ux_conn_master` 兜底。
- `Database` 与项目名不一致：允许保存，响应不报错；前端黄色提示。
- 从库权重：保存到 `RoutingWeights`（`Weight` 默认 100）；主库忽略。
- 删除：
  - 按 5.4 顺序事务清理；
  - 删除主库时，关系与所有从库链路一并清理；
  - 清理后 `ConnectionEpoch++`，关闭相关数据面会话；
  - 返回 `data:null`，前端提示由页面完成。
- 退役（`POST .../{id}/retire`）：
  - 仅允许 `Role='slave'` 且带 `PendingRejoin` / `FailbackPending` 的旧主库；当前主库与普通从库走常规删除；
  - 清理顺序与删除一致（14.11），但**不终止**项目会话（节点早已停用，避免打断无关客户端）；
  - 返回 `{ retired, warning }`，候选为空时以 `warning` 提醒自动故障转移不会触发。

---

## 11. 代理连接账号与读写分离

### 11.1 用户 API

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/projects/{projectId}/users` | 列表；支持 `keyword` |
| POST | `/api/projects/{projectId}/users` | 新增 |
| PUT | `/api/projects/{projectId}/users/{userId}` | 编辑（可改用户名/备注/IP/状态） |
| DELETE | `/api/projects/{projectId}/users/{userId}` | 删除 |
| POST | `/api/projects/{projectId}/users/{userId}/reset-password` | `{password}` |
| PATCH | `/api/projects/{projectId}/users/{userId}/status` | `{enabled}` |

DTO：

```json
{
  "id": 1,
  "projectId": 1,
  "username": "app_reader",
  "note": "只读业务账号",
  "allowedIps": ["10.0.0.%", "192.168.1.%"],
  "enabled": true,
  "createdAt": "2026-10-01T02:00:00.000Z",
  "updatedAt": "2026-10-20T02:00:00.000Z"
}
```

- 响应**永不包含** `MysqlAuthString`。
- 前端只传明文密码；后端用 8.4 算法生成 `MysqlAuthString` 存储。
- 同一项目内 `Username` 唯一（大小写敏感，`UNIQUE(ProjectId, Username)`）；不同项目可同名。
- 用户名 `^[A-Za-z0-9._-]{1,32}$`；密码非空、≤128；允许 IP 数组元素支持 `%` 通配，空数组表示不限制。
- 删除/停用后：
  - 新连接 1045；
  - 已有会话在下一条命令返回 1045 并关闭（`UserEpoch++`）。
- 项目删除前置校验包含 `Users`；删除项目时若仍有账号 → 拒绝（9.4）。

### 11.2 读写分离配置

`GET/PUT /api/projects/{projectId}/routing/config`

```json
{
  "strategy": "weighted",
  "removeFailedSlave": true,
  "probeIntervalSec": 10,
  "transactionForceMaster": true,
  "forUpdateForceMaster": true,
  "weights": [
    { "connectionId": 2, "name": "slave-1", "weight": 100 },
    { "connectionId": 3, "name": "slave-2", "weight": 50 }
  ],
  "configured": true
}
```

- 若无配置行：GET 返回默认值（`roundRobin`、`removeFailedSlave=true`、`probeIntervalSec=10`、两个 `ForceMaster=true`），`configured=false`；不弹错误，便于首次保存。
- PUT 为 upsert：
  - `strategy ∈ {roundRobin, weighted}`；
  - `probeIntervalSec ∈ [1,3600]`；
  - `weights` 中连接必须属于当前项目且 `Role='slave'`，权重 `[1,1000]`；PUT 为全量语义：未在 `weights` 中列出的从库，其 `RoutingWeights` 行被删除（等效权重 100）；列出但权重未变的保持原值；
  - 注意：故障转移（14.5 步骤 5）会为旧主库插入权重行；若前端保存时未在 `weights` 中显式列出旧主，该行会被本接口全量语义删除。需保留旧主读流量时，请在前端表单中显式勾选；
  - 事务内更新 `RoutingConfigs` 与 `RoutingWeights`。
- 自动故障转移开关**不在本表**；统一看 `FailoverConfigs.Mode`（前端文档 3.1/4.7）。

### 11.3 SQL 规则

`GET/POST /routing/rules`、`PUT/DELETE /routing/rules/{ruleId}`、`PUT /routing/rules/builtin/{key}`

全局只读接口：`GET /api/routing/builtin-rules`（仅需登录，**不依赖项目**，用于未选择项目时展示通用规则）

```json
[
  {
    "key": "select",
    "name": "SELECT 查询",
    "matchType": "prefix",
    "pattern": "SELECT",
    "target": "slave",
    "sqlMode": "read",
    "description": "内置：SELECT → 从库",
    "builtin": true
  }
]
```

- 返回 `BuiltinRoutingRules.Definitions` 的固定顺序全集，不含 `id`、`projectId`、`enabled`（启用状态是项目级概念，无项目上下文时无从表达）。
- 项目上下文接口（下方 `/rules`）中内置规则条目额外携带 `projectId` 与按项目覆盖计算的 `enabled`。

自定义规则 DTO：

```json
{
  "id": 8,
  "projectId": 1,
  "key": null,
  "name": "报表查询走从库",
  "matchType": "prefix",
  "pattern": "SELECT /*+ REPORT */",
  "target": "slave",
  "sqlMode": "read",
  "description": "报表前缀",
  "builtin": false,
  "enabled": true
}
```

内置规则 DTO：

```json
{
  "id": null,
  "projectId": 1,
  "key": "select",
  "name": "SELECT 查询",
  "matchType": "prefix",
  "pattern": "SELECT",
  "target": "slave",
  "sqlMode": "read",
  "description": "内置：SELECT → 从库",
  "builtin": true,
  "enabled": true
}
```

- 7 条内置规则定义在代码中（`BuiltinRoutingRules`），所有项目共享同一份内容：SELECT/SHOW/EXPLAIN → slave；INSERT/UPDATE/DELETE/DDL → master。启动与创建项目都**不写入**规则行。
- `GET /rules` 返回顺序：内置规则（固定顺序，`id=null`、带 `key`）→ 项目自定义规则（按 `Id` 升序，带真实 `id`）。
- 内置规则只能按项目启用/停用：
  - `PUT /routing/rules/builtin/{key}`，请求体仅允许 `{"enabled": false}`；其他字段非空 → `42200`“内置规则仅支持启用/停用”；
  - 停用时写入（或复用）一条 `BuiltinKey=key` 的覆盖行；重新启用时删除该覆盖行；
  - 每个项目对同一 `key` 最多一条覆盖行（`ux_routing_rules_project_builtin`）；
  - 内置规则没有 `id`，`DELETE /rules/{id}` 不适用；需要恢复时重新启用即可。
- 自定义规则：
  - `matchType ∈ {prefix,regex}`；`target ∈ {master,slave}`；`sqlMode ∈ {read,write}`；
  - `prefix` 长度 ≤ 256；`regex` 长度 ≤ 512，保存时编译校验；
  - 规则按 `Id` 倒序匹配（后添加优先）；一条 SQL 只命中第一条；自定义规则整体优先于内置规则。
- 规则变更即时生效（代理每次决策读内存缓存；规则或覆盖变更后失效项目缓存）。

### 11.4 路由测试

`POST /routing/test` `{sql}` → `{target,node,rule,sqlType}`：

- 复用 `RoutingEngine`，不执行 SQL；
- 无健康从库时 `target` 仍返回 `slave`，`node` 返回 `"无可用从库（将回退主库）"`；或直接返回 `target:"master"` 并说明回退——以引擎实际决策为准，前端只展示。
- 非法正则不会存在（保存时已拦截）。

### 11.5 事务与 `FOR UPDATE`

- 事务内全部走主库；`transactionForceMaster` 默认开，一期**不可关闭**（配置字段保留，关闭也不生效，避免一致性风险）。
- `SELECT ... FOR UPDATE` / `FOR SHARE` / `LOCK IN SHARE MODE` 强制主库；`forUpdateForceMaster` 默认开，同样一期不可关闭。
- 这两项在前端展示为开关，但后端一期按“始终开启”处理；若后续要允许关闭，需先解决锁语义一致性。

### 11.6 权重与故障剔除

- `weighted` 使用 `RoutingWeights`；权重 0 视为不参与（API 校验最小 1，DB 兜底）。
- `removeFailedSlave=true` 时启用熔断；`false` 时仍会在连接失败时临时跳过本次，但不打开长熔断。
- 探测间隔 `probeIntervalSec`：熔断打开后，每隔该时间允许一个半开探测（`COM_PING`）。
- 从库复制线程异常（IO/SQL 非 Yes）不直接剔除读流量，只作为监控告警；读请求仍可成功（可能是旧数据）。是否剔除由运维通过停用连接控制。

### 11.7 一致性说明

- 代理不保证“写后读一致”；同一事务内读走主库，事务外读可能落后。
- 对一致性敏感的查询应由客户端显式走主库（例如自定义规则前缀、或在事务中执行）。
- 不在代理层做 causal consistency/GTID 等待，避免增加延迟与复杂度。

---

## 12. 主从复制向导

### 12.1 端点

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| POST | `/api/projects/{projectId}/replication/wizard/check-master` | `{connectionId}` 主库体检 |
| GET | `/api/projects/{projectId}/replication/wizard/ini-snippet` | 参数 `role=master/slave`、`gtid=true/false`、`platform=Windows/Linux/macOS`；返回 `{role,fileName,content}`，按平台给出 my.ini/my.cnf 与重启提示（FILE 模式不输出 GTID 行） |
| POST | `/api/projects/{projectId}/replication/wizard/check-account` | `{connectionId,user,host?}` 只读探测复制账号是否存在（成功时返回全部 Host；无 `mysql.user` 权限时返回 `checked=false` 与原因） |
| POST | `/api/projects/{projectId}/replication/wizard/create-account` | 创建 / 补授权 / 重置密码（可枚举时覆盖全部 Host），并加密保存统一凭据 |
| GET | `/api/projects/{projectId}/replication/account` | 读取项目统一复制账号（不含密码，供 Step 2 与监控页复用） |
| POST | `/api/projects/{projectId}/replication/account/check` | 与 `wizard/check-account` 同语义；供复制账号管理页探测存在性 |
| POST | `/api/projects/{projectId}/replication/account/attach` | 已有账号接入：验证登录 → 缺权限自动补授权 → 复验 → 加密保存；验证失败不保存 |
| POST | `/api/projects/{projectId}/replication/account/create` | 新建账号：创建 + 授权 + 登录验证 + 加密保存（与 `wizard/create-account` 同处理器） |
| POST | `/api/projects/{projectId}/replication/account/test` | `{connectionId?,user?,host?,password?}` 验证已保存密文或本次输入，返回命中 Host 与复制权限缺口；Step 2 未落库时显式传 `connectionId/user/host` |
| POST | `/api/projects/{projectId}/replication/account/verify-nodes` | 在项目全部节点上验证统一凭据，返回每节点登录结果与复制权限 |
| GET | `/api/projects/{projectId}/replication/wizard/master-status?connectionId=` | 主库坐标 |
| POST | `/api/projects/{projectId}/replication/wizard/configure-slave` | 配置从库 |
| GET | `/api/projects/{projectId}/replication/wizard/slave-status?connectionId=` | 从库状态 |
| POST | `/api/projects/{projectId}/replication/wizard/complete` | 标记关系完成（前端已调用，第 5 节未列出） |

### 12.2 Step 1 主库体检

> 目标从库的选择与主从配对预检（`server_id` 冲突、待回归 / 待切回节点禁选）在前端完成，
> 本接口只体检主库；从库侧的强校验仍由 12.5 的 `configure-slave` 兜底。

请求：

```json
{ "connectionId": 1 }
```

响应：

```json
{
  "connectionOk": true,
  "logBin": "ON",
  "serverId": 1,
  "binlogFormat": "ROW",
  "gtidMode": "ON",
  "gtidExecuted": "3e11fa47-71ca-11e1-9e33-c80aa9429562:1-14820",
  "version": "8.0.36",
  "platform": "Windows",
  "lowerCaseTableNames": 1,
  "issues": []
}
```

说明：上例为无 issue 场景（`issues` 为空数组）。若存在多条问题，`issues` 按判定顺序累积返回，不因某一条 issue 短路后续判定；例如主库同时 `log_bin=OFF` 且 `binlog_format=STATEMENT` 时，返回 `issues: ["log_bin=OFF，请开启二进制日志并重启 MySQL", "binlog_format 必须为 ROW，否则复制数据可能不一致"]`。

实现：

- 校验连接属于当前项目且 `Role='master'`；
- MySqlConnector 执行：
  ```sql
  SHOW VARIABLES WHERE Variable_name IN
    ('log_bin','server_id','binlog_format','binlog_row_image',
     'gtid_mode','enforce_gtid_consistency','log_replica_updates','log_slave_updates',
     'version','version_compile_os','lower_case_table_names');
  SELECT @@GLOBAL.gtid_executed;
  ```
- 判定：
  - `log_bin != ON` → issue“log_bin=OFF，请开启二进制日志并重启 MySQL”；
  - `server_id = 0` → issue“server_id 未设置或为 0”；
  - `binlog_format != ROW` → issue“binlog_format 必须为 ROW，否则复制数据可能不一致”；
  - `binlog_row_image != FULL` → issue“binlog_row_image 建议为 FULL，否则行级复制可能缺少列数据”；
  - `gtid_mode` 仅 `ON` 走 GTID；`ON_PERMISSIVE/OFF_PERMISSIVE` 提示“请设置为 ON”；
  - `gtid_mode=ON` 但 `enforce_gtid_consistency != ON` → issue“enforce_gtid_consistency 必须为 ON”；
  - `log_replica_updates`（5.7 取 `log_slave_updates`）`!= ON` → issue“未开启 log_replica_updates，该节点提升后无法为其他从库提供复制”；
  - 判定顺序：先判 `version` 字符串是否含 `MariaDB`：
    - 若含 `MariaDB`：仍返回 `log_bin/server_id/binlog_format/gtid_mode` 的 issue（MariaDB 同样有这些变量），但不再执行版本号比较；并追加一条 issue“暂不支持 MariaDB，请使用 MySQL”；
    - 若不含 `MariaDB`：再按小于 5.7 判版本，小于 5.7 追加 issue“仅支持 MySQL 5.7 及以上”；
  - 所有 issue 累积返回，不因某一条 issue 短路后续判定（连接失败除外，见下一条）。
  - 连接失败 → `connectionOk=false`，`issues=["无法连接主库：..."]`，仍返回 `code=0` 便于页面展示。
- `gtidExecuted` 仅 GTID 模式返回；允许为空（空库）。
- `platform` 由 `@@version_compile_os` 归一化（Windows/Linux/macOS），供 Step 2 生成平台化片段；`lowerCaseTableNames` 来自 `@@lower_case_table_names`，仅用于展示与 Step 4 跨平台告警（12.5）。
- 注意：体检只做**单机判定**，`server_id` 是否在项目内唯一仍需 Step 4 主从比对；`lower_case_table_names` 跨节点一致性也由 Step 4 检查。

### 12.3 Step 2 ini 片段与复制账号

`GET ini-snippet`（`role=master`、`gtid=true`、`platform=Windows`）返回 `{role,fileName,content}`，其中 `fileName=my.ini`（Windows）/ `my.cnf`（Linux、macOS）；平台未知时 `fileName="my.ini / my.cnf"`：

```ini
# 主库配置片段（Windows my.ini；server_id 必须与项目内所有节点不同）
# 模式：GTID（支持故障转移后旧主库自动回归与自动切回；回归需项目已保存统一复制凭据）
# server_id 与 server-id 在选项文件中等价；SQL 中只能写 @@server_id / SET GLOBAL server_id
[mysqld]
server_id=101
log_bin=mysql-bin
binlog_format=ROW
binlog_row_image=FULL
log_replica_updates=ON
# MySQL 5.7 请改用 log_slave_updates=ON
relay_log=mysql-relay-bin
relay_log_recovery=ON
gtid_mode=ON
enforce_gtid_consistency=ON
read_only=OFF
# 跨平台注意：所有节点 lower_case_table_names 必须一致（Windows 默认 1、Linux 默认 0，初始化后不可改）
# 重启：net stop mysql && net start mysql（服务名以实际安装为准）
```

从库片段差异：`server_id=102`、`read_only=ON`，并追加“提升为主库后 SET GLOBAL 不会持久化，请同步改为 OFF 或删除”的注释。

**片段分两套，与自动回归能力绑定**：`gtid=true` 生成 GTID 片段（上述示例），头部注明这是
旧主库自动回归（14.9）与自动切回（14.10）的前提；`gtid=false` 生成 FILE 片段，不输出
`gtid_mode/enforce_gtid_consistency`，头部注明“FILE 模式仅 file+position 复制，不支持故障转移后的
自动回归 / 自动切回”，并追加“如需自动化请改用上述 GTID 配置后重启并重新执行向导”的注释。
前端 Step 2 同时提供两个页签，默认按体检结果选中，可手动切换。

- **统一使用下划线写法**：Windows 与 Linux 的选项文件都接受 `server_id` / `server-id`，但 SQL 中只能写 `@@server_id` / `SET GLOBAL server_id`；为避免“Windows 必须用 server_id”的误解，片段全部使用下划线。
- **平台化差异**只在文件名（my.ini vs my.cnf）、默认安装路径与重启命令：Windows 用 `net stop mysql && net start mysql`，Linux 用 `systemctl restart mysqld`，macOS 同样使用 `my.cnf` 并以实际 LaunchAgent/服务命令为准。
- **跨平台隐藏坑**：`lower_case_table_names` 在 Windows 默认 1、Linux 默认 0，且 MySQL 8.0 初始化后不可修改；主从跨平台时必须初始化时就统一，否则涉及表名大小写的 DDL/DML 会导致复制中断。Step 4 会比对主从值并在不一致时写入 `warnings`（12.5）。

> 故障转移会在主从角色间互换，因此**每个可提升节点**都必须同时具备 `log_bin`、`binlog_row_image=FULL`、`log_replica_updates=ON` 与 `relay_log_recovery=ON`；否则被提升的从库无法再为其他从库提供复制，或新主库重启后中继日志无法恢复。

`POST check-account`（只读探测，不执行任何变更）

```json
{ "connectionId": 1, "user": "repl", "host": "%" }
```

响应：

```json
{ "checked": true, "exists": true, "error": null, "hosts": ["%", "localhost", "10.0.0.%"] }
```

- 执行 `SELECT Host FROM mysql.user WHERE User=?`，按用户名返回全部 Host；不改账号、不写关系、不接触密码。
- `checked=false` 表示探测失败（无 `mysql` 库读取权限、网络异常等），`error` 为脱敏原因；前端此时降级为手动创建，不阻断向导。
- 主库管理账号无 `mysql` 库读取权限时（MySQL **1142/1143/1044/1227**，云托管实例常见），返回可读原因而非“MySQL 错误 1142”：
  “主库管理账号无 mysql 库读取权限，已跳过自动检测；填写密码后可直接创建或补齐授权”。
  探测本身仍保持只读；创建与授权的兜底见下文 `create-account`。
- 前端据此在 Step 2 提示“账号已存在、无需创建 / 已有 localhost 等更精确账号”，并允许直接采用已有账号（前端文档 4.4）；探测失败不影响 `create-account` 的幂等语义。

`POST create-account`

```json
{ "connectionId": 1, "user": "repl", "password": "********", "host": "%", "resetPassword": false }
```

`password` 仅在**新建账号**或 `resetPassword=true` 时必填；账号已存在且只补授权时可为空（前端在 `check-account` 确认存在后，可不填密码直接“补齐授权”）。
若 `check-account` 因权限不足无法确认存在性，**必须填写密码**：后端无法区分“补授权”和“建号”，不允许凭猜测执行 `GRANT`，也不会创建空密码账号。

`resetPassword` 可选，默认 `false`：`true` 表示按用户名重置**全部 Host** 的密码（“已有主从复制、新增从库但不知道原密码”场景使用）；枚举全部 Host 需要管理账号具备 `mysql` 库读取权限。账号不存在时忽略该字段，按创建处理。

响应：

```json
{
  "replAccountExists": true,
  "executed": true,
  "passwordReset": false,
  "credentialsVerified": true,
  "matchedHost": "%"
}
```

- `passwordReset`：本次密码已按请求生效（账号新建并设密，或 `resetPassword=true` 且已执行 `ALTER USER`）为 `true`；仅补授权未改密码为 `false`。
- `credentialsVerified` / `matchedHost`：请求带密码时，后端用该账号密码**实际登录主库**并执行 `SELECT CURRENT_USER()`；用于提前暴露密码错误与 Host 覆盖问题（见下文 1045 说明）。请求未带密码时这两个字段为 null。

实现：

- 校验主库连接、账号非空；密码按上文规则按需必填；`user` 匹配 `^[A-Za-z0-9._-]{1,32}$`；`host` 匹配 `^[A-Za-z0-9.%:_-]{1,255}$`。
- 在主库执行（先查后建；无 `mysql.user` 读取权限时降级）：
  1. 按用户名查询全部 Host：
     ```sql
     SELECT Host FROM mysql.user WHERE User='repl';
     ```
     - 查询成功：进入第 2、3 步的先查后建流程。
     - 查询因权限不足失败（**1142/1143/1044/1227**，云托管实例常见）：Hosts 视为未知，跳到第 4 步的幂等兜底。
  2. 配置的 Host 不存在则创建并授权（插件显式指定，不依赖服务端默认值）：
     ```sql
     CREATE USER IF NOT EXISTS 'repl'@'%' IDENTIFIED WITH caching_sha2_password BY '<pwd>';
     GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO 'repl'@'%';
     ```
     - 统一使用 `IF NOT EXISTS`：账号 DDL 会写入主库 binlog，复用节点/历史初始化的从库本地已有同名账号时，普通 `CREATE USER` 重放会报 **1396** 并停止 SQL 线程；`IF NOT EXISTS` 在从库重放为 **3163** 警告，不中断复制。
     - 若目标 MySQL 5.7 不支持 `caching_sha2_password`，改用 `IDENTIFIED WITH mysql_native_password BY '<pwd>'`（按版本自动选择）；
     - 不执行 `FLUSH PRIVILEGES`。
  3. 无论是否已存在，先补齐配置 Host 的授权：
     ```sql
     GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO 'repl'@'%';
     ```
     - `resetPassword=false`：不再执行 `ALTER USER`，避免影响已配置从库；返回 `replAccountExists=true`、`passwordReset=false`。
     - `resetPassword=true`：对配置 Host 执行
       ```sql
       ALTER USER 'repl'@'%' IDENTIFIED WITH <plugin> BY '<pwd>';
       ```
       并对该用户名在 `mysql.user` 中的**其他全部 Host**（如 `localhost`、具体网段）逐个执行同样的 `ALTER USER` 与 `GRANT`，返回 `passwordReset=true`。
       **影响**：该账号的全部已有从库在重连时会出现 1045，需同步在从库执行 `CHANGE MASTER` 更新密码；前端 Step 2 必须显式勾选并给出同等警示（前端文档 4.4）。
  4. **兜底（无法枚举 Host）**：密码必填，执行幂等建号与授权：
     ```sql
     CREATE USER IF NOT EXISTS 'repl'@'%' IDENTIFIED WITH <plugin> BY '<pwd>';
     GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO 'repl'@'%';
     ```
     - 账号已存在时 `IF NOT EXISTS` 只产生 **3163** 警告，密码保持不变；据此设置 `replAccountExists`（早期 5.7 对带密码写法仍返回 1396，同样按“已存在”处理）。
     - `resetPassword=true`：账号已存在时对配置 Host 执行 `ALTER USER`；新建账号已带密码则跳过。因无法枚举其他 Host，**只重置配置 Host**，并记录 Warning 日志（前端同步提示该限制）。
     - 旧主自动回归与故障转移重指向复用同一降级路径，不会因 1142 中断；若复制实际命中其他 Host（如 `localhost`）且密码不同，仍需人工在该 Host 上执行 `ALTER USER`。
  - **为什么重置全部 Host**：MySQL 账号按 Host 最具体匹配。复制线程从源库本机或同网段连入时会命中 `<user>@localhost` 等更精确账号；只改 `<user>@%` 时，即使密码正确也会返回 1045（日志常见 `'repl'@'localhost' ... Access denied`）。Step 4 会实际登录验证，仍失败时提示使用本接口重置密码。
- **账号 DDL 重放与 1396**：主库建号/改密语句会进入 binlog。GTID 从库（尤其复用节点）本地已有 `<user>@<host>` 时，重放普通 `CREATE USER` 会以 1396 停止 SQL 线程：`Last_SQL_Error` 只显示 `Coordinator stopped ... Worker 1 failed executing transaction ...`，真实原因在 `performance_schema.replication_applier_status_by_worker` 中为 `Operation CREATE USER failed`。因此主库新建统一使用 `CREATE USER IF NOT EXISTS`；从库已有账号的密码不会随该事务更新，由提升/回归时的统一凭据重置兜底。人工恢复时先在从库确认并删除冲突的本地账号，再 `START REPLICA` 让主库事务重建。
- 密码落库：
  - 明文只在请求与执行栈中使用；`create-account` 在 `passwordReset=true` 或 `credentialsVerified=true` 时，用 AES-GCM 加密写入 `ReplicationRelations.SyncPasswordCipher`（与连接串同一 master key），同时写 `SyncAccount` / `SyncHost`；
  - 验证失败的密码**不落库**，避免污染自动回归；
  - 响应与前端预览一律 `******`，日志禁止输出 SQL 或明文。
- 不传 `resetPassword`（默认）时重复调用 Step 2 不会改变已有账号密码；只有显式 `resetPassword=true` 才执行 `ALTER USER`。
- **失败必须返回可读业务错误**：建号、授权、重置期间的 `MySqlException` 统一映射为 HTTP 200 + `42200`，不得落入全局中间件变成 `50000`：
  1045 管理账号认证失败；1044/1142/1143/1227 管理账号权限不足（需 `CREATE USER` 与 `GRANT OPTION`）；
  1064 版本不支持该建号语法；1290/1836 主库只读；1396 账号/Host 冲突；1410 不允许通过 GRANT 建号；
  1524 认证插件未加载；1819/1820 密码不符合 `validate_password` 策略；网络类沿用 §12.8 文案。
  响应与 Warning 日志只含错误号与固定提示，**不得包含 MySQL 原始消息、SQL 片段或密码**。
- 同一项目“已有复制关系 + 新增从库”不需要新建关系：本接口只维护账号与统一凭据，`configure-slave` 在同一 `ReplicationRelation` 下 upsert `ReplicationLinks`，其他从库不受影响。

项目统一账号管理接口：

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/replication/account` | 返回 `masterConnectionId/masterName/masterAddress/user/host/hasPassword/updatedAt`；`hasPassword` 表示已保存可复用密文 |
| POST | `/replication/account/check` | `{connectionId,user,host?}`；只读探测账号是否存在并返回全部 Host（与 `wizard/check-account` 同一实现） |
| POST | `/replication/account/attach` | `{connectionId,user,host?,password}`；已有账号接入，见下文 |
| POST | `/replication/account/create` | `{connectionId,user,host?,password}`；与 `wizard/create-account` 同一处理器：创建/补授权 + 登录验证 + 加密保存 |
| POST | `/replication/account/test` | `{connectionId?,user?,host?,password?}`；带值验证本次输入，留空验证已保存密文；未传 `user` 时取已保存账号，未传 `connectionId` 时取项目当前主库；返回 `{ok,user,matchedHost,error,source,canReplicate,missingPrivileges}`，`source` 为 `saved/input` |
| POST | `/replication/account/verify-nodes` | 用已保存密文依次登录项目全部节点（主库、从库、待回归旧主），返回每节点 `{ok,matchedHost,error,role,enabled,pendingRejoin,canReplicate,missingPrivileges}` |

`POST account/attach`（已有账号接入，复制账号管理页“已有复制账号”模式）：

- 请求必须带密码；后端先 `SELECT CURRENT_USER()` 实际登录主库，**验证失败直接返回 `{ok:false,error}`，不执行任何 GRANT、不写库**。
- 登录成功后再执行 `SHOW GRANTS` 判断 `REPLICATION SLAVE`（或 `REPLICATION REPLICA`）/ `REPLICATION CLIENT`：
  - 已齐全 → 直接进入保存；
  - 有缺口 → 用主库管理连接对**实际命中的 Host**执行 `GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO 'user'@'host'`，随后再次登录复验；复验仍不齐则返回 `{ok:false,error}`。
- 验证通过才把账号密码写入 `ReplicationRelations.SyncAccount/SyncHost/SyncPasswordCipher`（`SyncHost` 取实际命中 Host），并返回：

  ```json
  {
    "ok": true,
    "saved": true,
    "user": "repl",
    "matchedHost": "%",
    "grantedPrivileges": ["REPLICATION CLIENT"],
    "error": ""
  }
  ```

- 为什么按命中 Host 授权：MySQL 账号按 Host 最具体匹配，只存在 `repl@localhost` 时对 `repl@%` 授权不会生效；保存命中 Host 也能让后续节点提升时按同一 Host 重建账号。
- 密码只在请求与执行栈中存在，响应不回显；页面成功后立即清空输入。

前端账号管理页（独立一级菜单 `/replication-accounts`）：

- 顶部展示当前统一账号、主库地址/平台、是否已保存密码，并提供“测试已保存密码 / 验证全部节点”（结果含复制权限缺口）。
- “添加 / 更换复制账号”提供两种模式：
  - **已有复制账号**：填账号、密码 → 验证并保存（缺权限自动补齐，复验通过才保存）；“检测账号”只读提示是否存在及已有 Host。
  - **新建复制账号**：填账号、允许来源 Host、密码 → 创建并保存；同名账号已存在时只补授权、不重置密码。
- 监控页“复制账号”Tab 只保留概览与跳转入口，避免两处维护同一套表单。
- 前端 Step 2 提供“测试密码”按钮，执行后展示命中 Host；Step 4 在已保存密文时允许密码留空（后端解密复用）。
- 注意：此处的“复制账号”是主库 `mysql.user` 中的 `repl` 用户，与 11.1 的“代理账号”（`Users` 表，客户端连代理时使用）完全无关；11.1 的 `POST /users/{userId}/reset-password` 只重置代理账号，不影响复制账号。

### 12.4 Step 3 主库坐标

`GET master-status?connectionId=`

```json
{
  "file": "mysql-bin.000003",
  "position": 482193,
  "binlogDoDB": "",
  "binlogIgnoreDB": "",
  "gtidMode": "ON",
  "gtidExecuted": "3e11fa47-...:1-14820"
}
```

- [FILE]：`SHOW MASTER STATUS`；无行（未开 binlog）→ `42200`“主库未开启 binlog，无法获取坐标”。
- [GTID]：`SELECT @@GLOBAL.gtid_executed`；同时尽量返回 File/Position 供展示。
- MySQL 8.4 使用 `SHOW BINARY LOG STATUS`，按版本自动降级/升级；两套语句结果列名映射到同一 DTO。
- 存量数据分支仅前端引导，后端不执行备份/恢复；不提供迁移接口。

### 12.5 Step 4 配置从库

请求：

```json
{
  "slaveConnectionId": 2,
  "masterUser": "repl",
  "masterPassword": "********",
  "autoPosition": true
}
```

[FILE] 时传 `file` / `position`；[GTID] 时 `autoPosition=true`。

`masterPassword` 可省略：留空表示复用 `ReplicationRelations.SyncPasswordCipher` 中已保存的项目统一凭据；既未留空也无密文时返回 `42200`“请输入复制账号密码，或先在复制账号管理中保存统一凭据”。

流程：

1. 校验从库连接属于当前项目且 `Role='slave'`；取当前项目主库（`ReplicationRelations.MasterConnId` 或唯一主库）。
   - **待回归 / 待切回节点拒绝**：`Connections.PendingRejoin=1` 或 `FailbackPending=1` 时返回 `40900`，
     文案分别为“该连接是故障转移降级、正在自动回归的原主库，追平后由系统自动启用，请勿手动配置为从库”
     与“该连接已完成自动回归、等待自动切回主库，不能作为从库手动配置；请等待自动切回完成”。
     这两类连接的状态流转只由 14.9 / 14.10 负责，人工重配会打断回归或切回（14.9 第 10 条）。
2. 连接主/从，读取主从 `@@server_id` 与 `@@lower_case_table_names`，并读取从库可切换相关变量：
   - `server_id` 相同 → 返回 `code=0`：
     ```json
     {
       "ok": false,
       "reason": "server_id_conflict",
       "masterServerId": 1,
       "slaveServerId": 1,
       "message": "主从 server_id 必须不同"
     }
     ```
     不执行任何变更。
   - `lower_case_table_names` 不一致 → 不阻断，但写入 `warnings`（如“主从 lower_case_table_names 不一致（主库 1、从库 0）…跨平台复制可能因表名大小写解析不同而中断”）；该值只能在初始化实例时设定，提示规划时统一。
3. 校验坐标与模式：
   - [FILE]：`file` 非空、`position > 0`；
   - [GTID]：`autoPosition=true`；主库 `gtid_mode=ON`；从库 `gtid_mode=OFF` 时直接返回 `{ok:false,reason:"slave_gtid_off","message":"从库未开启 gtid_mode，无法使用 AUTO_POSITION"}`；
   - `gtid_executed` 为空时仅在响应中提示（不阻断，空库合法）；
   - 从库 `log_bin=OFF` 或 `log_replica_updates=OFF` 时不阻断，但写入 `warnings`（该从库提升后无法为其他从库提供复制）。
4. 在从库执行（先 STOP 清理旧复制，幂等）：
   - MySQL < 8.0.23：
     ```sql
     STOP SLAVE;
     RESET SLAVE ALL;   -- 清理旧主库配置与中继日志状态；GTID 模式下不清 gtid_executed，安全
     CHANGE MASTER TO
       MASTER_HOST='<host>', MASTER_PORT=<port>,
       MASTER_USER='repl', MASTER_PASSWORD='<pwd>',
       MASTER_LOG_FILE='<file>', MASTER_LOG_POS=<pos>;
     START SLAVE;
     ```
     GTID：用 `MASTER_AUTO_POSITION=1` 替代 File/Pos。
   - MySQL >= 8.0.23：优先 `STOP REPLICA` / `RESET REPLICA ALL` / `CHANGE REPLICATION SOURCE TO` / `START REPLICA`，字段 `SOURCE_*`；失败回退旧语法。
   - 复制账号为 caching_sha2 且未启用 TLS 时，追加 `GET_MASTER_PUBLIC_KEY=1` / `GET_SOURCE_PUBLIC_KEY=1`。
   - 主库连接串 `SslMode=Required/VerifyCA/VerifyFull` 时，同时下发 `MASTER_SSL=1` / `SOURCE_SSL=1` 及 `*_SSL_CA/CERT/KEY`（来自连接串 `SslCa/SslCert/SslKey`），使复制链路与控制面使用同一 TLS 策略；`Preferred/Disabled` 不加 TLS 参数。未知 `SslMode` 值在连接测试阶段即报错，不再静默忽略。
   - `RESET SLAVE ALL` 在 FILE 模式下会清除 `Relay_Master_Log_File` 等状态，避免新主库坐标与旧中继状态冲突；GTID 模式下保留 `gtid_executed`，不影响已执行事务。若从库上有业务依赖复制过滤规则（`replicate-do-db` 等），`RESET SLAVE ALL` 会清除，需在报告中提示。
5. `STOP` 若因未运行报 1199，忽略；其他错误中止并返回脱敏后的错误。
6. 成功后事务 upsert：
   - `ReplicationRelations`（`ProjectId` 唯一）：`MasterConnId`、`SyncAccount`、`SyncHost`（缺省 `%`）、`GtidMode`、`Status='pending'`、`UpdatedAt`（`BinlogFile/BinlogPosition/GtidExecuted` 由 Step 3 写入，本步不改，见下条）；
   - `ReplicationLinks`：插入/更新 `(RelationId, SlaveConnId)`，`Enabled=1`；
   - 保存复制密码密文：请求显式带 `masterPassword` 时写 `SyncPasswordCipher = AES-GCM(明文)`；留空复用已存密文，**不清空**（12.7 / 14.9）；
   - 本步**不改写** `Connections.PendingRejoin/FailbackPending/Enabled`：这两类标记只由 14.9 / 14.10 的状态机维护。早期版本在此清空 `PendingRejoin` 却不恢复 `Enabled`，会让连接同时不被回归巡检（要求 `PendingRejoin=1`）与切回巡检（要求 `Enabled=1`）选中，永久卡死（14.9 第 10 条）。
   - **已有关系新增从库**：同一 `RelationId` 下为新的 `SlaveConnId` 插入 link，既有 link 不动；
     `Status` 由 `ok` 回到 `pending`，完成后由 `wizard/complete` 重新置 `ok`。
   - **不覆盖 `BinlogFile/BinlogPosition`**：主库位点统一由 Step 3 的 `master-status` 写入（主库当前值）；
     存量数据场景下 Step 4 传入的是备份起点，若回写会让监控页“主库位点”倒退。
7. 配置完成后用请求/已存凭据从控制面实际登录主库验证；失败只追加 `warnings`，不撤销已执行的 `CHANGE MASTER`（最终以从库 IO 线程错误为准）。
8. 返回：

```json
{
  "ok": true,
  "slaveConfigured": true,
  "steps": ["STOP SLAVE", "CHANGE MASTER TO", "START SLAVE", "完成"],
  "warnings": ["从库未开启 log_replica_updates，提升为主库后无法为其他从库提供复制"]
}
```

### 12.6 Step 5 验证

`GET slave-status?connectionId=`

```json
{
  "connectionId": 2,
  "name": "slave-1",
  "slaveIoRunning": "Yes",
  "slaveSqlRunning": "Yes",
  "secondsBehindMaster": 0,
  "retrievedGtidSet": "3e11fa47-...:1-14820",
  "executedGtidSet": "3e11fa47-...:1-14820",
  "gtidAligned": true,
  "lastIoErrno": 0,
  "lastIoError": "",
  "lastSqlErrno": 0,
  "lastSqlError": "",
  "lastCheckedAt": "2026-10-28T02:00:00.000Z"
}
```

- `SHOW SLAVE STATUS`（8.0.23+ 优先 `SHOW REPLICA STATUS`）；无行 → `configured:false`，IO/SQL 返回 `"No"`，并附错误“从库尚未配置复制”。
- GTID 字段仅在项目 `GtidMode='ON'` 时返回；`gtidAligned` 由后端用**与故障转移相同**的 `GtidSet.IsCaughtUp` 计算：
  - 解析 `Retrieved_Gtid_Set` 与 `Executed_Gtid_Set` 为 `uuid`（或 MySQL 8.4 tagged `uuid:tag`）→区间集合；同源相邻/重叠区间先合并，避免 `1-5,6-9` 这类写法被误判为不包含 `1-9`；
  - 任一分片格式非法（未知字符、区间倒置等）时整串按“无法解析”处理（空集合），**不静默忽略坏分片**，宁可不判追平也不误判；
  - `Retrieved` 为空：`Executed` 非空 → true（当前无待应用事务）；两者都空 → false（从库尚无数据，保守判为未追平）；
  - `Retrieved` 非空：`Executed` 完整覆盖 `Retrieved` 全部区间 → true，否则 false；
  - FILE 模式该字段为 null；不再存在“任一为空返回 null”的第三种结果。
- `Seconds_Behind_Master` 可为 null；GTID 模式不据此判红（前端逻辑）。
- 轮询由前端每 3 秒、最多 10 次；后端不缓存该接口结果（实时性优先）。

`POST wizard/complete`

```json
{ "message": "可选" }
```

- 校验存在关系；将 `ReplicationRelations.Status='ok'`、`UpdatedAt=now`；
- 返回 `{status:"ok",message:"复制关系已标记为完成"}`；
- 不改变从库实时状态；`ReplicationRelations.Status` 仅表示建立完成，项目摘要的 `replicationStatus` 按 9.2 结合实时状态综合；追平与否仍由监控接口表达（前端文档 4.4 说明）。

### 12.7 密码生命周期

项目内只维护一套“统一复制凭据”，避免每个从库各用一套密码导致故障转移后 1045 无法自愈。

- 落库：`ReplicationRelations.SyncAccount` / `SyncHost` / `SyncPasswordCipher`；密码使用与连接串相同的 master key 做 AES-GCM 加密，**永不明文落库**。
- 写入时机：
  - `create-account` 显式新建/重置，或实际登录验证通过时写入；
  - `account/attach`（已有账号接入）登录与复制权限全部验证通过后写入；验证失败（含补授权后复验失败）不写入；
  - `configure-slave` 请求显式带 `masterPassword` 时覆盖；
  - 验证失败的密码不写入，避免自动回归使用错误凭据。
- 使用时机：
  - `configure-slave` 密码留空时解密复用；
  - 14.9 旧主库自动回归重建复制；
  - 14.10 自动切回后为降级原主库重建复制；
  - 14.6 其他从库重指向时下发统一账号密码。
- 明文只存在于请求、解密后的执行栈与 MySqlConnector 连接串中；**不写缓存、不写日志、不回显**，接口只返回 `hasPassword`。
- 前端：密码不写入 localStorage；向导刷新后 Step 4 可留空复用后端密文，监控页“复制账号”Tab 可测试密文、重置密码（可枚举时覆盖全部 Host）。Step 2 仅补授权且未验证密码时，输入值只用于本次登录探测，**不会**被前端当作“已保存”带入 Step 4。
- 异常捕获时先脱敏再构造业务错误；禁止把 `MySqlCommand.CommandText` 原样写入日志。
- “重置密码”会波及使用该账号的全部从库：控制面在下一次重指向/自动回归时会使用新密码修复；人工在其他环境维护的从库需同步更新。

### 12.8 错误码映射

| 错误号 | 含义 | 建议 |
| --- | --- | --- |
| 1045 | 复制账号/密码错误 | 重输密码；账号已存在但密码未知时，在 Step 2 勾选「重置该账号密码」后重试（注意同步已有从库凭据） |
| 1236 | 主库坐标失效/无法读取 binlog | 回到 Step 3 重新取坐标，必要时全量同步 |
| 1593 | server_id 冲突 | 修改从库 `server-id` 后重启 |
| 2003/2013 | 网络不通/连接断开 | 检查防火墙 3306、主库地址 |
| 1064 | 语法错误（版本不匹配） | 检查 MySQL 版本与 `CHANGE MASTER/REPLICATION SOURCE` 语法 |
| 1199 | STOP SLAVE 时未运行 | 忽略，继续 CHANGE |
| 1872/1873 | 复制通道/源配置问题 | 检查 `CHANGE REPLICATION SOURCE` 参数 |

---

## 13. 复制监控

### 13.1 状态接口

`GET /api/projects/{projectId}/replication/status`

无关系时：`{ "code": 0, "message": "该项目尚未建立复制关系", "data": null }`。

有关系：

```json
{
  "mode": "ON",
  "threshold": 5,
  "masterHealthEnabled": true,
  "master": {
    "connectionId": 1,
    "name": "master-primary",
    "address": "192.168.1.10:3306",
    "binlogFile": "mysql-bin.000003",
    "binlogPosition": 482193,
    "gtidExecuted": "3e11fa47-...:1-14820",
    "healthEnabled": true,
    "health": { "selectOk": true, "readOnlyOff": true, "writable": true, "checkedAt": "2026-10-28T02:00:00.000Z" },
    "healthy": true
  },
  "slaves": [
    {
      "connectionId": 2,
      "name": "slave-1",
      "address": "192.168.1.11:3306",
      "slaveIoRunning": "Yes",
      "slaveSqlRunning": "Yes",
      "secondsBehindMaster": 0,
      "retrievedGtidSet": "3e11fa47-...:1-14820",
      "executedGtidSet": "3e11fa47-...:1-14820",
      "gtidAligned": true,
      "lastIoErrno": 0,
      "lastIoError": "",
      "lastSqlErrno": 0,
      "lastSqlError": "",
      "lastCheckedAt": "2026-10-28T02:00:00.000Z"
    }
  ],
  "updatedAt": "2026-10-28T02:00:00.000Z"
}
```

- `masterHealthEnabled=0` 时 `health=null`、`healthy=null`，只返回 Binlog 位点（前端文档 4.6）。
- 从库条目始终返回 GTID 字段（GTID 模式），FILE 模式为空/null。
- 后端对同一项目状态做 2 秒 TTL 缓存，避免监控页轮询打爆 MySQL；单从库 `check` 强制实时。

### 13.2 阈值

`PUT /replication/threshold` `{threshold}`：

- `threshold` 为整数，`[0,86400]`；
- 写入 `ReplicationRelations.LagThresholdSec`；
- 无关系 → `42200`“该项目尚未建立复制关系”。

### 13.3 单从库检查

`POST /replication/{connectionId}/check`：

- 校验连接属于项目且 `Role='slave'`；
- 返回与 `slaves[]` 相同的 DTO；
- 跳过项目级缓存读取，且不回写项目缓存（避免破坏 13.1 的 2 秒 TTL 语义）。前端若需最新值，应直接使用本接口结果。

### 13.4 重启复制线程

`POST /replication/{connectionId}/restart`：

- 只允许从库；主库 → `42200`“主库不支持重启复制线程”；
- 执行 `STOP SLAVE; START SLAVE;`（8.0.23+ 用 REPLICA 语法）；
- STOP 报 1199 忽略；
- 返回 `{ok:true,message:"复制线程已重启（STOP SLAVE; START SLAVE;）"}`；
- 失败按 12.8 映射返回中文错误。

### 13.5 跳过中继错误

`POST /replication/{connectionId}/skip-error`：

- 项目 `GtidMode='ON'` → `42200`“GTID 模式下 sql_slave_skip_counter 无效，请使用 SET GTID_NEXT 等专用手段”；
- FILE 模式执行：
  ```sql
  SET GLOBAL sql_slave_skip_counter = 1;
  START SLAVE;
  ```
- 返回 `{ok:true,message:"已跳过 1 个中继错误（会跳过快照一致性，仅临时绕过）"}`；
- 二次确认与红色提示由前端完成。

### 13.6 主库健康检查

- 仅当 `FailoverConfigs.MasterHealthEnabled=1` 时执行；
- 每 `MasterHealthIntervalSec` 秒（默认 3s）：
  ```sql
  SELECT 1;
  SELECT @@GLOBAL.read_only, @@GLOBAL.super_read_only;
  ```
- 探测使用 `FailoverProbeTimeoutSec=2s`；检查失败后不等满间隔，改为 **1s 后复测**，健康恢复后再回到正常间隔。这样单次抖动不会被放大成 3s 的检测延迟，而真实宕机的检测间隔仍受 `FailureThreshold`（默认 2）约束。
- `writable = read_only=0 && super_read_only=0`；`healthy = selectOk && writable`。
- 结果写入内存 `MasterHealthState`（含 `checkedAt`、连续失败次数），供状态接口读取。
- 磁盘满导致 `super_read_only=1` 时 `healthy=false`，监控页红色“主库不可写”。

---

## 14. 故障转移

### 14.1 配置接口

`GET/PUT /api/projects/{projectId}/failover/config`

```json
{
  "mode": "manual",
  "checkIntervalSec": 10,
  "failureThreshold": 2,
  "masterHealthEnabled": true,
  "masterHealthIntervalSec": 3,
  "promoteMaxLagSec": 0,
  "promoteCatchUpTimeoutSec": 10,
  "autoFailoverCooldownSec": 60,
  "autoFailback": true,
  "failbackDelaySec": 120,
  "candidates": [
    { "connectionId": 2, "name": "slave-1", "address": "192.168.1.11:3306", "priority": 1 },
    { "connectionId": 3, "name": "slave-2", "address": "192.168.1.12:3306", "priority": 2 }
  ]
}
```

- 无配置行：GET 返回默认值（`manual`、10s、连续 2 次、健康检查关闭、健康检查间隔 3s、`promoteMaxLagSec=0`、`promoteCatchUpTimeoutSec=10`、`autoFailoverCooldownSec=60`、`autoFailback=true`、`failbackDelaySec=120`、空候选），`configured=false`。已有配置行保持库中原值，升级后如需新默认值请在监控页重新保存一次。
- PUT 校验：
  - `mode ∈ {manual,auto}`；
  - `checkIntervalSec ∈ [1,3600]`；`failureThreshold ∈ [1,100]`；`masterHealthIntervalSec ∈ [1,3600]`；`failbackDelaySec ∈ [0,86400]`（0 表示追平后立即切回）；
  - `promoteMaxLagSec ∈ [0,86400]`（FILE 模式追平容差）；`promoteCatchUpTimeoutSec ∈ [1,600]`（追平等待上限）；`autoFailoverCooldownSec ∈ [0,86400]`（失败冷却，0 表示不冷却）；
  - `candidates` 必须是当前项目从库、去重、最多 64 个；已停用（`Enabled=0`）或待自动回归（`PendingRejoin=1`）的连接拒绝加入候选；按数组顺序重排 `Priority=1..N`；
  - 事务内 upsert `FailoverConfigs` + 全量替换 `FailoverCandidates`；
  - 自动模式无候选允许保存，响应中附加 `warning`：有从库但未配置候选 → “自动故障转移已启用但未配置候选从库，故障时不会自动切换；请补充候选或改用手动模式”；项目零从库 → “当前项目没有从库（零从库拓扑），自动故障转移不会生效，建议改用手动模式”。
  - 自动转移触发时若仍无候选：记录一次 `Critical` 日志（同一原因不重复刷日志），跳过且不进入冷却。
- `MasterHealthEnabled/IntervalSec` 与 5.1 字段一一对应；`AutoFailback/FailbackDelaySec` 控制自动切回（14.10），与 `Mode` 无关，手动模式下同样生效（前提是 GTID 模式且旧主由故障转移降级过）。

### 14.2 手动提升

`POST /failover/promote` `{connectionName}`：

1. `connectionName.Trim()` 后精确匹配当前项目从库 `Connections.Name`（大小写敏感）；不匹配 → `42200`“连接名称不匹配，请重新输入候选从库的连接名称”。
2. 目标必须在 `FailoverCandidates` 中；候选为空 → `42200`“请先配置候选从库”。
3. 目标为 `PendingRejoin=1` 的待回归旧主库 → `42200`“该连接是待自动回归的旧主库，不能提升为新主库”。
4. 同一项目已有进行中的故障转移 → `40902`“已有故障转移任务进行中”。
5. 创建任务，返回 `{jobId}`；后台执行，前端轮询：
   `GET /failover/jobs/{jobId}`。

任务响应：

```json
{
  "jobId": "f7c2...",
  "steps": [
    { "title": "停止旧主库写入", "status": "success" },
    { "title": "校验从库追平", "status": "running" },
    { "title": "提升为新主库", "status": "pending" },
    { "title": "代理写路由切换", "status": "pending" },
    { "title": "完成报告", "status": "pending" }
  ],
  "done": false,
  "success": false,
  "message": "切换进行中"
}
```

- `status ∈ {pending,running,success,failed}`；
- 完成后保留 30 分钟；过期返回 `40400`“任务不存在”；
- 任务状态只存内存，同时写 Serilog 审计；进程重启后进行中任务标记为失败（启动时清理）。

### 14.3 提升前置校验

- 目标从库连接存在、`Enabled=1`。
- `SHOW SLAVE STATUS`（没有结果视为未配置复制，直接失败）：
  - SQL 线程非 `Yes` → 失败“从库复制线程未运行，无法提升”（无法确认已应用位点，不能提升）。
  - IO 线程非 `Yes`（如主库宕机后置为 `Connecting`）时，**先探活旧主库**（`SELECT 1` 健康检查，失败/超时/异常均视为不可达）：
    - 旧主库**可达** → 失败“从库复制线程未运行，无法提升”（属于复制链路故障，不是主库宕机，不应转移）；
    - 旧主库**不可达** → 允许按从库当前已执行位点提升；报告必须记录 `Last_IO_Errno/Last_IO_Error` 与“主库不可达，无法校验从库是否追平（可能丢失未传送到从库的写入）”。
  - IO 线程 `Yes` 时才等待追平：
    - GTID 模式：`Executed` 必须包含 `Retrieved`；未对齐 → 等待追平；
      - `Retrieved_Gtid_Set` 为空表示从库当前没有待拉取/待应用的事务：此时 `Executed_Gtid_Set` 非空即视为已追平（两个都为空说明从库尚无任何数据，保守判为未追平）；
      - 该规则与复制监控、向导 Step 5 的 `gtidAligned` 完全一致（12.6），共用 `GtidSet.IsCaughtUp`。
    - FILE 模式：`Seconds_Behind_Master` ≤ `PromoteMaxLagSec`（默认 0），null 视为未追平。
- 等待追平：每 500ms 检查一次，最多 `PromoteCatchUpTimeoutSec`（默认 10s）；超时失败“从库尚未追平，已取消提升”（旧主库不可达分支不进入等待）。
- 前置校验中的 `SHOW SLAVE STATUS` 与旧主库探活都在故障转移关键路径上，统一使用 `FailoverProbeTimeoutSec=2s`。
- 目标从库 `read_only/super_read_only` 状态记录；提升时关闭。
- 自动与手动提升共用同一套判据；自动选候选时也按此规则过滤（见 14.7）。

### 14.4 五个步骤

1. **停止旧主库写入**
   - 代理层立即阻止新写（`WriteEpoch++`，进入 `Switching`）；
   - 尝试连接旧主库执行 `SET GLOBAL read_only=ON; SET GLOBAL super_read_only=ON;`（2s 探测超时；不可达则记录“旧主库不可达，跳过”）；
   - fencing 失败时再次探测旧主库可达性：
     - **不可达** → 视为网络问题，继续提升；
     - **可达但置只读失败**（权限不足/只读系统变量被锁）→ **中止故障转移**，尽力把旧主库恢复为可写，并返回“旧主库仍可访问但无法设置只读（可能权限不足），已取消故障转移以避免双主”。宁可暂不切换，也不能制造双主。
   - 等待进行中的写事务：fencing 成功（旧主库确认可达）时最多 5s，旧主库不可达时只等 1s（不再为黑洞节点空等 5s）：
     - 超时后不强制 `KILL` 旧主库连接（避免大事务回滚风暴），而是继续执行提升；
     - 旧主库上未提交事务在 `SET read_only=ON` 后仍可能继续执行直到提交或回滚，这是已知风险，写入可能丢失；
     - 代理层在 `WriteEpoch` 自增后不再向旧主库发新写命令，已发出命令的结果按后端实际返回透传；
     - 报告中记录“旧主库存在未提交事务，可能丢失写入”或“旧主库不可达，未等待在途写完成”，并列出相关会话（若能获取）。
2. **校验从库追平**
   - 按 14.3 等待；失败则任务终止。
   - 回滚语义按“是否已提升”区分：
     - 第 3 步**未完成**：回滚 `Switching`（`WriteEpoch` 复位），并且**仅当本次确实执行过**旧主库 `read_only=ON` 时才恢复 `read_only=OFF`；旧主库本就不可达时不做任何恢复动作。
     - 第 3 步**已完成**（包括后续步骤失败）：旧主库**保持只读**，绝不自动恢复可写（否则形成双主）；若第 4 步写路由尚未切换，则继续保持写请求阻断。任务标记失败、记录 `Critical` 日志，报告中列出人工核对项。
3. **提升为新主库**
   - 在目标从库执行（整段受 `FailoverProbeTimeoutSec` 限时，避免目标节点半死时拖住故障转移）：
     ```sql
     STOP SLAVE;
     RESET SLAVE ALL;
     SET GLOBAL super_read_only=OFF;
     SET GLOBAL read_only=OFF;
     ```
   - 校验 `@@GLOBAL.read_only=0 && @@GLOBAL.super_read_only=0`；
   - **提升不确定性**：`SET super_read_only=OFF` 一旦成功，目标节点即已可写；此后若 `read_only=OFF`、复核查询或连接异常，按 `PromotionUncertainException` 处理——**仍视为主库已提升**，继续切换写路由，报告中记录“目标从库已切换为可写，但提升确认失败，请人工核对”，避免因确认失败回滚而制造双主；
   - `SHOW MASTER STATUS` 坐标不属于写恢复关键路径：放到第 4 步写路由切换**之后**读取，只用于落库与其他从库重指向；读取失败不阻断提升。
4. **代理写路由切换**
   - 原子替换项目写目标为新主库连接；
   - 等待写队列（≤5s）发往新主库；
   - 旧主库后端写会话关闭；
   - 随后读取新主库坐标并进入第 5 步。
5. **完成报告**
   - 事务更新拓扑（见 14.5）；
   - 其他从库重指向（见 14.6）；
   - 生成报告：新主库、旧主库、耗时、其他从库重指向结果、需人工处理项；
   - `done=true, success=true`。

### 14.5 拓扑落库

事务内执行，且必须在同一事务中先降级旧主、再提升目标，否则 `ux_conn_master` 部分唯一索引会因两个 `Role='master'` 行而报冲突。顺序如下：

0. 开启事务（`BEGIN IMMEDIATE` 语义，经 `SqliteWriteGate`）；
1. 旧主库 `Connections.Role` 改为 `slave`（先降级），并置 `Enabled=0`、`PendingRejoin=1`、`FailbackPending=1`、`RejoinMessage='故障转移降级，等待旧主库恢复后自动回归'`；
2. 目标从库 `Role` 改为 `master`；
3. 更新 `ReplicationRelations`：
   - `MasterConnId` = 新主库；
   - `BinlogFile/Position` = 新主库坐标；
   - `GtidMode/GtidExecuted` = 新主库；
   - `Status='ok'`（提升成功即关系建立）；`UpdatedAt`；
4. `ReplicationLinks`：
   - 删除目标从库自身的链路；
   - 其他从库链路保留（`RelationId` 不变），`UpdatedAt` 更新；
5. `RoutingWeights`：
   - 删除新主库的从库权重；
   - 为旧主库插入从库权重（默认 100）；旧主库保持 `Enabled=0` + `PendingRejoin=1`，由 14.9 在恢复上线后自动 fencing、重建复制并在追平后启用；
   - 提示：前端 11.2 的 `PUT /routing/config` 为全量语义，未在 `weights` 中列出的从库权重行会被删除；故障转移插入的旧主权重行若未在前端表单中显式列出，下次保存读写分离配置时会被删除。用户如需保留旧主作为读节点，应在前端 `weights` 中显式勾选并设置权重。
6. `FailoverCandidates`：移除新主库；旧主库不立即加入候选（14.9 回归成功后补回末尾）；
   - 同项目其他从库的 `FailbackPending` 一律清零：一次切换只保留本次被降级的旧主为待切回节点，避免多次故障后多个节点同时申请切回（14.10）；
7. `Projects`/代理运行时：`WriteEpoch++`，写目标指向新主库；
8. 关闭旧主库相关后端会话（下一命令 2013）。

> 角色字段在前端编辑时不可改；故障转移是**系统路径**，允许更新角色。前端页面刷新后看到新主从关系。

> 失败回滚边界：落库事务失败或后续步骤（14.6）异常时，若提升已完成，**不得**把旧主库恢复为可写；旧主库保持 `read_only/super_read_only=ON`，任务标记失败并输出 `Critical` 日志与人工处理项。只有“尚未提升”的失败路径允许恢复旧主库可写（且仅限本次确实设置过只读的情况）。

### 14.6 其他从库重指向（best-effort）

- 目标：让其余从库改为从新主库复制，并统一使用项目复制凭据。
- 提升后新主库原本只是从库，未必存在复制账号。重指向前先处理统一凭据（12.7）：
  - 读取 `SyncAccount` + 解密 `SyncPasswordCipher`；
  - 用该凭据实际登录新主库验证；失败或账号缺失时，按 `SyncHost`（缺省 `%`）执行 `EnsureReplicationAccount` 并重置密码（可枚举时覆盖该用户名全部 Host；无 `mysql.user` 权限时仅 `SyncHost`），再复验；
  - 凭据不可用（解密失败 / 无管理员权限 / 验证与重置均失败）时退回旧行为：保留从库既有凭据继续尝试，并在报告中提示需人工处理。
- 对每个其他从库执行 `STOP SLAVE; CHANGE MASTER TO ...; START SLAVE;`：
  - 统一凭据可用时，`CHANGE` 同时下发 `MASTER_USER/MASTER_PASSWORD`（8.0.23+ 为 `SOURCE_USER/SOURCE_PASSWORD`），避免旧密码漂移导致 1045；
  - 未提供统一凭据时，只修改 `MASTER_HOST/MASTER_PORT/MASTER_LOG_FILE/MASTER_LOG_POS`（或 `MASTER_AUTO_POSITION=1`），未指定的用户密码保持原值；
  - 若原连接使用 `GET_MASTER_PUBLIC_KEY=1`（caching_sha2 且无 TLS），必须显式保留，否则认证会因缺少 RSA 公钥而失败（错误 2061）；
  - MySQL 8.0.23 及以上使用 `CHANGE REPLICATION SOURCE TO`，对应 `SOURCE_*` 选项；
  - GTID 模式使用 `MASTER_AUTO_POSITION=1`，FILE 模式使用新主库当前坐标。
- 若服务器拒绝（账号不存在、插件不兼容等）：
  - 不阻断主提升；该从库标记 `ReplicationLinks.Enabled=0`；
  - 报告中列出“需手动重建复制”的从库与建议 SQL（密码占位 `******`）；
  - 在监控页“复制账号”Tab 重置密码或“验证全部节点”后，重新执行重指向。
- 该步骤失败不影响新主库接管写流量，但会影响读扩展；报告必须显式提示。

### 14.7 自动故障转移

- 仅 `FailoverConfigs.Mode='auto'` 时启用。
- 触发信号（满足其一，且连续失败达到 `FailureThreshold`）：
  1. 主库健康检查失败（`MasterHealthEnabled=1`）：`SELECT 1` 失败或 `read_only/super_read_only` 非 0；
  2. 代理到主库的写连接连续网络失败：已取得后端连接后的后端错误（2013）或建连阶段的连接拒绝/超时/IO 错误。**认证/协议类错误（如 1045、握手插件不支持）与连接池容量耗尽（`BackendCapacityException`）不计入**，避免配置错误或池饱和误触发转移。
- 巡检周期 1s；健康探活失败后 1s 复测。默认配置（间隔 3s、阈值 2、探测超时 2s）下，从主库宕机到提交提升通常为 3–5s（连接被拒绝等快速失败路径约 1–2s），提升本身约 20–100ms。
- 选择候选（按“最快”而非固定优先级）：
  - 先按 14.3 的追平与线程判据过滤候选，跳过停用、`PendingRejoin=1`（待自动回归的旧主库）、未配置复制、SQL 线程非 `Yes`、熔断中的从库；
    - IO 线程 `Yes`：GTID/FILE 追平判据同 14.3，未追平则跳过该候选；
    - IO 线程非 `Yes`：仅当旧主库不可达（`SELECT 1` 探活失败）时接受该候选，按当前执行位点提升并在报告中记录数据丢失风险；旧主库可达则跳过（复制链路故障，不转移）。
  - 对通过校验的候选打分并取最小者：① 数据风险（无法确认追平的候选最差）→ ② `Seconds_Behind_Master`（null 记 0）→ ③ 到节点的只读探测耗时 `TestAsync`（失败按最慢）→ ④ 配置的 `Priority` 兜底；
  - 候选**并行**校验（`Task.WhenAll`），全部使用 `FailoverProbeTimeoutSec=2s`；不可达候选不再串行等满建连超时，64 个候选的最坏耗时仍约为 2s 而不是 2s×N；
  - 旧主库可达性每次选主最多探测 **1 次**（`Lazy<Task<bool>>` 共享），仅当候选 IO 线程非 `Yes` 时才真正发起；
  - 探测只执行 `SELECT VERSION(), @@server_id`；同分保留候选顺序。
- 冷却：失败后 `AutoFailoverCooldownSec`（默认 60s）内不重复触发。
- 执行与手动提升相同任务管线；任务来源标记 `auto`，生成 `jobId` 并存入内存任务表（与手动任务同表，保留 30 分钟），审计日志记录触发原因与连续失败次数。前端可通过 `GET /failover/jobs/{jobId}` 查询自动任务进度；若前端未展示，任务仍可通过审计日志追溯。
- 无可用候选 / 追平超时 / 提升失败 → 不切换写路由，记录 `Critical` 日志，等待人工处理。
  - 零从库或未配置候选：同一原因只记录一次 `Critical`（状态变化后才重新记录），不进入冷却；补齐候选后下一轮巡检即可触发。
  - 零从库项目建议使用手动模式；自动模式保存时返回 warning（见 14.1）。
- 自动转移成功后，旧主库降级为停用从库并标记 `PendingRejoin=1` + `FailbackPending=1`；恢复上线后由 14.9 自动 fencing、重建复制并在追平后启用，再由 14.10 自动切回，不再要求人工重建。

### 14.8 风险与限制

- 切换瞬间未提交事务会失败；业务需具备重试能力。
- 旧主库可能仍有未传送到从库的写入（异步复制），提升后这些写入丢失；`PromoteMaxLagSec=0` + GTID 对齐只能降低风险，不能消除。
- 其他从库重指向依赖“保留既有复制凭据”；若失败需人工处理，报告不得隐瞒。
- 旧主库长事务不会被强制终止；提升后这些事务若提交，其写入不会进入新主库，可能丢失。`PromoteCatchUpTimeoutSec` 仅控制等待时长，不保证事务终止。
- 不做 fencing/双主仲裁；故障转移会尝试置只读，14.9 也会在旧主恢复后约 5 秒内再次 fencing。但“恢复上线 → 置只读”之间仍有短窗口，客户端直连写入会产生新主库没有的事务，14.9 会因 GTID 分歧拒绝自动回归并转人工。部署上仍应确保旧主库不被客户端直连写入（read_only 是最后防线）。
- 自动切回会再经历一次主库切换，切换瞬间未提交事务同样会失败；若追平校验期间主库仍有持续写入，切回可能被反复推迟，属于预期行为（宁可多等，不切到落后节点）。
- 自动切回后原主库的复制若重建失败，会退化为“停用 + 待回归”并由 14.9 自愈；期间该节点不参与读路由，读容量可能下降，需监控告警。

### 14.9 旧主库自动回归

目标：故障转移后旧主库重新上线时，不再依赖人工执行 `CHANGE REPLICATION SOURCE`，由控制面自动完成 fencing、一致性校验、复制重建与启用。

- 适用对象：`Connections.PendingRejoin=1` 且 `Role='slave'` 的连接（故障转移降级产生的旧主库）。项目停用或正在切换、或该项目仍有未完成的故障转移任务时跳过。
- 后台巡检：`RejoinService` 每 5 秒扫描一次；单连接维度的退避见下表。
- 凭据：使用复制向导加密落库的 `ReplicationRelations.SyncAccount` + `SyncPasswordCipher`（12.7）。密码只在解密后短暂存在于执行栈，不写日志、不回显。

处理顺序：

1. **fencing（先置只读）**
   - 连接旧主库执行 `SET GLOBAL read_only=ON; SET GLOBAL super_read_only=ON;`；
   - 不可达（连接拒绝/超时）只更新 `RejoinMessage='旧主库当前不可达，等待恢复上线'`，不进入退避，恢复后一个巡检周期内即置只读，缩短双主写入窗口。
2. **模式判定**
   - 仅 `GtidMode='ON'` 支持自动回归；FILE 模式无法用集合判断分歧，置阻塞文案并提示用复制向导人工重建。
3. **已配置且健康**
   - `SHOW REPLICA STATUS` 显示已配置且 IO/SQL 均为 `Yes`（例如进程重启前已由运维手工重建）时，直接进入追平判定，不重复 `CHANGE`。
4. **复制线程异常**
   - `Last_IO_Errno` / `Last_SQL_Errno` 非 0 时先走 1045 自愈：解密已存凭据 → 实际登录新主库验证 → 失败则重置密码并复验（可枚举时覆盖全部 Host；无 `mysql.user` 权限时仅 `SyncHost`）→ 成功后重启复制线程（`STOP/START`）并重置启动宽限；自愈失败才写阻塞文案。
   - 其他错误（如 1236 binlog 缺失）将脱敏、截断后的错误写入 `RejoinMessage`，60 秒后重试，便于人工定位。
   - **自愈重建**：IO/SQL 线程停止后不会自行重连，人工在 MySQL 侧修复（如用 `--set-gtid-purged=ON` 的备份重建）后系统必须能继续推进。同一连接**连续 3 次**检测到非 0 错误号时，重新走第 5–8 步（凭据校验 → GTID 分歧闸门 → 账号验证 → `STOP/RESET/CHANGE/START`）；重建成功记“复制持续异常，已重置并重建复制，等待追平”，失败则按对应分支的退避继续。IO/SQL 恢复为 `Yes` 或回归完成时清零计数。
   - 典型 1045 场景：`'repl'@'localhost' Access denied`——从库从源库本机/同网段连入时命中更精确的 Host 账号；只重置 `repl@%` 无效，必须在有 `mysql.user` 读取权限时按用户名重置全部 Host（12.3）。无该权限时系统只能重置 `SyncHost`，自愈可能仍失败，需人工按从库日志中的实际 Host 执行 `ALTER USER`。
5. **凭据校验**
   - `SyncAccount` 或 `SyncPasswordCipher` 为空、或解密失败 → 阻塞文案“请重新执行一次复制向导以启用自动回归”，5 分钟后重试；已有项目升级后需跑一次向导补存凭据。
6. **GTID 分歧校验（安全闸门）**
   - 读取旧主库与新主库的 `@@GLOBAL.gtid_executed`；
   - 要求 **旧主库 executed ⊆ 新主库 executed**（`GtidSet.IsSubset`）；
   - 不满足说明旧主库存在新主库没有的事务（恢复后短窗口被直连写入、或故障瞬间未传送的提交），复制无法自动消除这些事务 → 保持只读，`Critical` 日志，`RejoinMessage` 提示人工确认数据后重建，5 分钟后重试；
   - 通过后才允许重建复制，避免“自动回归”把分叉数据静默带入新拓扑。
7. **账号验证与补齐**
   - 先用 12.7 密文实际登录新主库；成功则直接重建复制；
   - 失败（账号缺失/密码漂移/Host 覆盖）则按 `SyncHost`（缺省 `%`）创建并授权，并对该用户名执行 `ALTER USER` 重置密码（可枚举时覆盖全部 Host，无 `mysql.user` 权限时仅 `SyncHost`），再次验证通过后才继续；
   - 自动重置失败（无管理员权限等）写 `RejoinMessage` 并 30 秒后重试，提示在监控页“复制账号”Tab 手动重置。
8. **重建复制**
   - 在旧主库执行 `STOP REPLICA`（1199 忽略）/ `RESET REPLICA ALL` / `CHANGE REPLICATION SOURCE TO ... SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1` / `START REPLICA`；
   - `server_id` 冲突等业务失败原样返回机读原因；异常只记录异常类型，避免 MySQL 报错回显带出密码。
9. **追平判定与启用**
   - 追平判据：**新主库 executed ⊆ 旧主库 executed**（旧主库已执行的事务覆盖新主库当前全部事务）；空 `Retrieved_Gtid_Set` 视为无待传事务，不能单独作为未追平依据；
   - 满足后在单写门事务内：`Connections.Enabled=1`、`PendingRejoin=0`、`RejoinMessage=NULL`，并 upsert `ReplicationLinks(Enabled=1)`；
   - 若该项目存在 `FailoverConfigs` 行且该连接不在候选内，按 `max(Priority)+1` 自动补回 `FailoverCandidates`：故障转移成功后会移除被提升的目标，候选列表可能变空，补回可保证下一次自动转移仍有候选（14.7）；**不**自动改写已有的 `FailbackPending`；
   - 随后失效复制状态缓存与项目配置缓存、清空该连接后端池、递增连接/项目 Epoch；
   - 至此旧主库以从库身份重新参与读路由。若它由故障转移降级（`FailbackPending=1`），连接列表显示“待回归 → 待切回”，并由 14.10 在追平稳定后自动切回。
10. **手动覆盖**
    - `PendingRejoin=1` 时连接编辑接口拒绝 `enabled=true`（业务码 40900），避免未追平的旧主提前接收读流量；
    - `PendingRejoin=1` / `FailbackPending=1` 的连接在复制向导 Step 4 中被拒绝（12.5 第 1 步）：它已由本节的回归巡检接管，人工重配会清掉待回归标记却不恢复 `Enabled`，使回归与切回两条巡检都不再处理该连接，形成永久死区；
    - 确实需要人工重建（如 GTID 分歧无法自动消除）时，先在连接管理中删除并重新添加该连接（新连接不带 `PendingRejoin/FailbackPending`），再走向导；
    - 旧主库不再回接（服务器到期 / 换机）时不要手工删除，改用 14.11 的一键退役：它会按同一清理顺序删除并显式提示候选是否为空；
    - `FailbackPending=1` 不阻塞人工操作：人工提升成功或切回成功后该标记被清除，14.10 不再介入。

重试与阻塞矩阵：

| 状态 | 行为 | 退避 |
| --- | --- | --- |
| 旧主库不可达 | 等待恢复上线 | 无（每 5s 探活） |
| 已重建复制、等待追平 | 轮询追平 | 无（每 5s） |
| 复制线程启动宽限 | 等待 IO/SQL 变 `Yes` | 60s 内不重复 `CHANGE` |
| 重建/网络临时失败 | 重试 | 30s |
| 认证失败 1045 | 自愈：验证 → 重置密码（可枚举时全部 Host）→ 重启复制；失败则提示人工 | 自愈成功 30s；失败 5 分钟 |
| 线程 errno 非 0（1236 等） | 展示错误并重试；连续 3 次后重置并重建复制 | 60s；重建成功后 5s |
| GTID 分歧 / 缺少凭据 / 解密失败 / FILE 模式 | 阻塞并提示人工 | 5 分钟 |

展示与审计：

- 连接 DTO 增加 `pendingRejoin` 与 `rejoinMessage`，连接列表以“待回归”标签 + 悬浮文案展示；
- 自动回归完成、阻塞、重建复制各记录一次日志（状态文案变化才记录，避免恢复期间刷屏），不使用 `Critical` 以外的级别承载需人工介入的事件；
- 控制面设置的 `read_only/super_read_only` 是运行时值，不写入 `my.cnf`。旧主库回归完成后若再次重启，只读状态取决于其配置文件；部署时应把降级节点的 `read_only=ON` 写入 `my.cnf`（与普通从库一致），否则重启后到下一次校验前仍可能出现直连写入。
- 与 14.5 / 14.6 的关系：14.5 负责标记 `PendingRejoin`，14.6 继续 best-effort 重指向其他从库，14.9 异步处理旧主库，三者互不阻塞。

### 14.10 自动切回（旧主库回归后交还主库角色）

目标：故障转移后旧主库完成 14.9 自动回归并持续追平，控制面自动把主库角色交还旧主库；临时主库（故障转移时被提升的从库）自动降级为从库，其他从库重新指向旧主库。

- 开关：`FailoverConfigs.AutoFailback`（默认 `1`）+ `FailbackDelaySec`（默认 `120`，范围 0–86400）。与 `Mode` 无关，手动模式下同样生效；`FailbackDelaySec=0` 表示追平后下一个巡检周期即切回。
- 适用范围：仅 `GtidMode='ON'`。FILE 模式无法精确判断“已执行全部事务”，不做自动切回。
- 触发对象：`Role='slave' && Enabled && !PendingRejoin && FailbackPending`。14.5 只给“由故障转移降级的旧主库”置 `FailbackPending=1`；自动切回产生的降级**不**置该标记，并清零同项目其他连接的标记，保证同一项目同一时刻最多一个待切回节点，避免 A↔B 反复切换（乒乓）。
- 后台巡检：`FailbackService` 每 5 秒一轮，`AutoFailback/FailbackDelaySec` 配置缓存 10 秒。
- 进入条件（全部满足才提交）：
  1. 项目启用，存在 `ReplicationRelations` 且 `GtidMode='ON'`；
  2. 当前主库存在且 `Enabled`，主库健康探测 `SelectOk && Writable`——当前主库故障时不能切回，交由 14.7 处理；
  3. 待切回节点 `SHOW REPLICA STATUS` 已配置、IO/SQL 均为 `Yes`、`Last_IO_Errno=0`、`Last_SQL_Errno=0`；
  4. 追平校验：**当前主库 executed ⊆ 待切回节点 executed**（`GtidSet.IsSubset`）；空 `Retrieved_Gtid_Set` 不作为依据；
  5. 条件 1–4 连续满足至少 `FailbackDelaySec` 秒（稳定窗口），任一条件不满足立即清零计时，过滤恢复抖动；
  6. 项目无进行中的切换任务（`ProxyRuntimeState.IsSwitching` / `ActiveForProject`），且不处于失败冷却期。
- 执行：复用 14.4/14.5 的切换管线（`Source='failback'`，与手动提升共用串行入口），差异：
  - **fencing 严格**：无法把当前主库置为只读时立即中止（文案“当前主库不可达或无法置只读，已取消自动切回”），没有 14.4 那种“旧主不可达仍继续”的降级分支，避免切回后形成双写；
  - **追平等待严格**：IO/SQL 未就绪或未追平直接中止，不产生“未校验提升”；
  - 落库（`failback=true`）：新主库（旧主库）`FailbackPending=0`；被降级的临时主库置 `Role='slave', Enabled=1, PendingRejoin=0, FailbackPending=0`，直接以可读从库身份回到拓扑；同项目其余连接的 `FailbackPending` 一律清零；
  - 其他从库按 14.6 重指向新主库；
  - 被降级的原主库单独重建复制（`RepointDemotedMasterAsync`）：读取 `ReplicationRelations` 的 GTID 模式与统一凭据 → 验证新主库复制账号（失败按统一凭据补齐并复验）→ `CHANGE REPLICATION SOURCE ... SOURCE_AUTO_POSITION=1, GET_SOURCE_PUBLIC_KEY=1` → 成功后 upsert `ReplicationLinks(Enabled=1)`、确保读权重存在、若项目有 `FailoverConfigs` 行则按 `max(Priority)+1` 补回 `FailoverCandidates`。
- 失败处理：
  - 切换任务失败/中止：`Critical` 日志记录原因，按 `AutoFailoverCooldownSec` 冷却该项目，冷却结束重新判定；`FailbackPending` 保持，旧主库继续作为待切回节点；
  - 切换成功但原主库重建复制失败（缺复制关系、FILE 模式、缺统一凭据、账号无法修复）：原主库置 `Enabled=0, PendingRejoin=1, FailbackPending=0` 并写 `RejoinMessage`，交回 14.9 继续自愈，不再申请切回；
  - 切回成功后旧主库恢复主库身份、标记全部清除；之后再次故障仍可降级/回归/切回，流程可重复。
- 与 14.7 / 14.9 的关系：14.7 负责故障转移，14.9 负责旧主回归（追平后启用并保留 `FailbackPending`），14.10 只负责“交还角色”。三者共用同一项目级串行任务入口（40902），不会并发切换；14.10 失败不会阻断 14.7 在真正的故障场景下接管。
- 展示与审计：连接 DTO 增加 `failbackPending`，连接列表显示“待切回”标签；复制监控从库卡片显示“待切回”；日志记录“自动切回已提交 / 自动切回任务失败 / 自动切回状态变化”；任务报告头为“切回主库 / 原主库”。
- **不可用目标必须暴露原因**：存在 `FailbackPending=1` 的从库但不满足触发条件时，不能静默跳过——`PendingRejoin=1` 记“待切回节点 X 仍在自动回归，暂不切回”，`Enabled=0` 记“待切回节点 X 当前已停用，启用后才会自动切回”（状态文案变化才记录一次）。
- 关闭 `AutoFailback` 只停自动切回，不清除 `FailbackPending`：期间列表仍显示“待切回”，重新开启后接着切回；期间也可用手动故障转移人工切回（成功后标记清除）。

### 14.11 旧主库退役（一键收尾）

目标：服务器到期、换机迁移等**旧主库不会再回接**的场景下，一次性结束“待回归 / 待切回”的悬挂状态，避免回归巡检对该连接无限探活、切回巡检等待一个永远不回来的目标。

- 触发对象：`Role='slave'` 且（`PendingRejoin=1` 或 `FailbackPending=1`）的连接；当前主库（`Role='master'`）与普通从库走 10.6 常规删除，本接口返回 42200。
- 端点：`POST /api/projects/{projectId}/connections/{id}/retire`，无请求体；返回 `{ retired, warning }`。
- 预检（全部满足才执行）：
  1. 项目存在且连接属于该项目；
  2. 连接不是当前主库；
  3. 连接带待回归 / 待切回标记；
  4. 项目不处于切换中（`ProxyRuntimeState.IsSwitching`）→ 40902“项目正在执行故障转移，请稍后再退役旧主库”；切换中删除会与回归 / 切回 / 重指向互相踩踏。
- 执行：复用 10.6 的清理顺序（`RoutingWeights → FailoverCandidates → ReplicationLinks(SlaveConnId) → Connections`），单事务。此时该连接已是 `slave`，**不会**触碰 `ReplicationRelations` 与新主库 / 其他从库的链路。
- 运行时：`ConnectionEpoch++`、`ProjectEpoch++`、后端池失效、项目配置重载；**不调用** `TerminateProjectAsync`——退役节点早已停用，不应因此断开项目内无关客户端会话。
- 退役后效果：
  - `RejoinService` 不再探测该节点（只处理 `PendingRejoin=1` 的连接行），14.9 的“旧主库当前不可达”日志随之消失；
  - `FailbackService` 不再等待它切回，14.10 的“待切回节点当前已停用”日志随之消失；
  - 复制向导 Step 1 / Step 4 不再出现该连接，14.9 的禁选规则不再触发。
- 响应 `warning`：退役后项目仍有从库、但 `FailoverCandidates` 为空时返回（前端 `ElMessage.warning` 展示）：自动故障转移不会触发，需在故障转移配置中补充候选。
- 不可逆：退役即删除连接行（含连接串密文）。旧机器若事后恢复上线，只能重新添加连接并通过复制向导重建，不再有自动回归 / 自动切回。
- 前端入口：连接列表对带标记的行提供「退役」，`ElMessageBox.prompt` 要求输入连接名称确认；手动提升任务完成后，若项目恰好有一个待回归 / 待切回节点，弹出一次确认框引导退役，多个则提示去连接管理逐个处理。

---

## 15. 仪表盘、指标与审计

### 15.1 概览

`GET /api/projects/{projectId}/dashboard/overview`

```json
{
  "running": true,
  "version": "1.0.0",
  "port": 33060,
  "connections": 18,
  "maxConnections": 500,
  "uptimeSec": 259200,
  "slaveCount": 2,
  "topUsers": [
    { "username": "app_reader", "count": 1200 },
    { "username": "app_writer", "count": 640 }
  ]
}
```

- `running = listenerRunning && project.Enabled && project.ProxyEnabled`；
- 本接口为项目级，路径必须含 `{projectId}`；全局监听状态通过 `GET /health` 获取；
- `connections`：当前项目活跃代理会话数；
- `uptimeSec`：监听器启动至今秒数（进程级）；
- `topUsers`：当前项目 `Users` 中启用账号，按最近 5 分钟请求数排序取前 5；若 5 分钟内所有账号请求数均为 0，返回空数组 `[]`（前端显示“暂无代理连接账号”）；不按活跃连接数回退，避免与请求量语义混淆。

### 15.2 QPS

`GET /api/projects/{projectId}/dashboard/qps`

```json
{
  "points": [
    { "time": "02:00:00", "total": 210, "write": 34, "read": 176 }
  ]
}
```

- 180 个点，每 10 秒一个，覆盖近 30 分钟；
- `total = write + read`；只统计 `COM_QUERY` 与 `COM_STMT_EXECUTE`；
- 标签使用服务器本地时间 `HH:mm:ss`（前端直接展示）。

### 15.3 读写分布

`GET /api/projects/{projectId}/dashboard/traffic`

```json
{
  "writeToMaster": 819,
  "readToSlaves": [
    { "connectionId": 2, "name": "slave-1", "count": 2190 },
    { "connectionId": 3, "name": "slave-2", "count": 1200 }
  ]
}
```

- 统计窗口：最近 5 分钟；
- `readToSlaves` 包含当前项目所有启用从库（无请求则 count=0）；
- 读回退主库的请求计入 `read` 总量，但不计入 `readToSlaves`；饼图会体现主库读占比。

### 15.4 代理启停

`POST /api/projects/{projectId}/dashboard/proxy/start`、`POST /api/projects/{projectId}/dashboard/proxy/stop`

- 启停的是**当前项目的代理接入开关**（`Projects.ProxyEnabled`），不是全局监听器。
- 启动：
  - 置 `ProxyEnabled=1`，清空项目 `Epoch` 缓存；
  - 返回 `{ running: true }`，消息“代理已启动”。
- 停止：
  - 置 `ProxyEnabled=0`，递增 `ProjectEpoch`；
  - 向该项目所有活跃会话发送 `ERROR 2013` 并关闭；
  - 新连接按项目不可用返回 1049；
  - 返回 `{ running: false }`，消息“代理已停止，现有客户端连接将收到 ERROR 2013”。
- 项目 `Enabled=0` 时不允许单独启动代理，返回 `42200`“项目已停用，请先在项目管理中启用项目”。
- 全局重启（`/settings/restart`）与此不同：重启监听器并断开所有项目会话（见 16.2）。

### 15.5 指标采集

- `MetricsCollector` 按项目维护：
  - 1 秒桶：`total/write/read`，保留 1800 个（30 分钟）；
  - 5 分钟滚动计数：按用户、按目标连接，使用 300 个 1 秒桶或 60 个 5 秒桶（实现二选一，文档以“5 分钟窗口”表述，不约束内部桶粒度）；
  - 按用户维度的活跃连接数：不单独维护（项目级活跃会话总数见 15.1 的 `connections`）；`topUsers` 只按请求数排序，无请求返回空数组（见 15.1）。
  - 项目级活跃会话数（`Interlocked` 计数，供 15.1 的 `connections` 使用；与上方“按用户维度的活跃连接数”是两个不同维度，后者不单独维护）。
- 采集点在命令完成时，使用 `Stopwatch.GetTimestamp()`，避免每条 SQL 分配对象。
- 内存上限：每项目固定数组 + `Dictionary` 上限 1024 用户；超出 LRU 淘汰。
- 进程重启清零；不落库（QPS 历史不是审计数据）。

### 15.6 SQL 审计

`GET /logs/sql` 参数：

`page,size,timeFrom,timeTo,user,target,type,keyword,slowOnly`

响应：

```json
{
  "list": [
    {
      "id": 1001,
      "time": "2026-10-28T02:00:00.000Z",
      "user": "app_reader",
      "sourceIp": "10.0.0.21",
      "sql": "SELECT * FROM orders WHERE id = 1",
      "target": "slave-1",
      "type": "read",
      "durationMs": 3,
      "success": true,
      "error": "",
      "slow": false
    }
  ],
  "total": 1,
  "page": 1,
  "size": 20
}
```

- `target` 为连接名称（前端筛选也按名称）；
- `type`：`read`（SELECT/SHOW/EXPLAIN/DESC）或 `write`（其余）；
- `slow`：`durationMs >= SlowQueryMs`（默认 500）；
- 排序：`CreatedAt DESC`；
- 关键字匹配 `SqlText`（脱敏后），`LIKE` 参数化，长度 ≤ 128；
- 时间范围按服务器本地时区解析，转 UTC 查询。

审计管线：

1. 命令完成 → 构造 `SqlAuditRecord`；
2. **立即脱敏 + 截断**：
   - `IDENTIFIED BY '...'` / `IDENTIFIED WITH ... AS '...'`、`SET PASSWORD ... = '...'`、`PASSWORD('...')`、`(OLD_)PASSWORD('...')`、`MASTER_PASSWORD='...'`、`SOURCE_PASSWORD='...'`、`Pwd=...` → `******`；
   - 字面量同时支持单引号与双引号，并正确处理反斜杠转义（`'pa\'ss'`），避免闭合引号提前截断漏出后半段；
   - JWT/Bearer、连接串密码键；
   - `SqlText` 最多 16KB，`SqlSummary` 最多 512 字符，`ErrorMessage` 最多 1KB；
   - 顺序固定：先脱敏，再截断到 16KB；截断标注 `...[truncated]` 计入 16KB 上限，避免脱敏后超长。
3. 写入有界 `Channel<SqlAuditRecord>`（容量 10000）；
4. `SqlAuditWriter` 每 500ms 或 200 条批量插入；队列满丢弃并计数（累计每 1000 条记一次 warning，避免日志风暴）；
5. 保留天数 `AuditRetentionDays`，每日 03:00 分批删除（每批 1000 条）；
6. CSV 导出由前端基于已脱敏数据生成（上限 5000 条，超出提示分批），后端不提供原始 SQL 导出接口。

### 15.7 脱敏规则

| 模式 | 替换 |
| --- | --- |
| `IDENTIFIED BY '...'` / `IDENTIFIED WITH plugin AS '...'` | `... '******'` |
| `SET PASSWORD ... = '...'` | `SET PASSWORD ... = '******'` |
| `PASSWORD('...')` / `OLD_PASSWORD('...')` | `...(******)` |
| `MASTER_PASSWORD='...'` / `SOURCE_PASSWORD='...'` | `...='******'` |
| `Pwd=...` / `Password=...` | `...=******` |
| `Authorization: Bearer ...` | `Authorization: Bearer ******` |
| 超长字符串字面量（>256 字符） | 截断并标注 `...[truncated]`（保留结尾引号） |
| 整个 SQL 超长 | 截断到 16KB |

脱敏在**入队前**完成，确保落库、日志、异常响应都不会出现明文。

---

## 16. 系统设置

### 16.1 接口

`GET/PUT /api/settings`（全局，非项目级）

```json
{
  "proxy": { "port": 33060, "maxConnections": 500, "connectTimeoutSec": 10 },
  "storage": { "sqlitePath": "C:\\ProgramData\\SharpProxySQL\\config.db", "autoBackup": true },
  "logging": { "level": "Information", "auditRetentionDays": 30 },
  "about": { "version": "1.0.0", "latestVersion": "1.0.0" }
}
```

- `storage.sqlitePath` 只读（来自配置），PUT 忽略该字段。
- 实际值 = `GlobalSettings` 覆盖默认值；GET 合并后返回。
- PUT 校验：
  - `port ∈ [1,65535]`；
  - `maxConnections ∈ [1,10000]`；
  - `connectTimeoutSec ∈ [1,300]`；
  - `level ∈ {Verbose,Debug,Information,Warning,Error,Fatal}`（映射 Serilog）；
  - 接受 Serilog 全称；兼容传入 `Info`（映射为 `Information`）与 `Warn`（映射为 `Warning`），响应统一返回全称。
  - `auditRetentionDays ∈ [1,3650]`。
- 立即生效：日志级别（`LoggingLevelSwitch`）、审计保留天数（下次清理任务读取）、自动备份开关。
- 需重启代理：端口、最大连接数、连接超时；PUT 响应中返回 `restartRequired: true`（额外字段，前端可忽略）。

### 16.2 重启代理

`POST /api/settings/restart`

1. 全局互斥，避免并发重启；
2. 停止监听器；
3. 向所有代理会话发送 `ERROR 2013` 并关闭；
4. 等待最多 3s；
5. 用最新设置重新绑定端口；
6. 成功返回 `{restartedAt}`；失败返回 `42200`“端口被占用，代理未能启动”，API 保持可用，代理状态 `stopped`。

### 16.3 备份

- `autoBackup=true`（默认）时由 `AutoBackupService` 每小时检查一次，每个 UTC 日最多备份一份，使用 SQLite Online Backup API 输出到 `backups/config-YYYYMMDD-HHmmss.db`；
  - 服务启动后延迟 1 分钟做首次检查，避免与迁移/启动争抢；
  - 判重依据是备份目录中当天的 `config-*.db`，进程重启不会重复备份；
- 保留最近 7 份；清理时连同 `.db-wal` / `.db-shm` 一起删除，避免遗留 WAL 让恢复看到旧数据；
- 迁移前（非首次启动）强制备份一次，失败则中止迁移；首次启动跳过备份（见 4.2）；
- 备份文件权限限制为服务账号可读；备份失败只记录 Error 日志，不影响主进程。

---

## 17. 后台任务

当前共 6 个 `BackgroundService`（注册见 `Program.cs`）：

| 任务 | 周期 | 职责 |
| --- | --- | --- |
| `SqlAuditWriter` | 常驻；每 500ms 或攒满 `Audit:BatchSize`（appsettings 默认 200 条）落库 | 非阻塞审计入队与批量落库；队列满丢弃并计数；每小时最多执行一次按 `AuditRetentionDays` 清理过期审计（15.6） |
| `FailoverMonitorService` | 1s 轮询；每 5s 重载自动转移配置 | 主库探活（`SELECT 1` + 可写，失败后 1s 复探）、代理写失败信号汇聚、阈值与冷却判断、提交自动故障转移任务；顺带清理过期故障转移任务与测试票据 |
| `RejoinService` | 5s | 待回归旧主库 fencing、GTID 分歧校验、重建复制、追平后启用并补回候选（14.9）；失败按 30s / 5min 退避 |
| `FailbackService` | 5s；每 10s 重载配置 | 待切回旧主库追平且稳定 `FailbackDelaySec` 后交还主库角色，原主库降级并重建复制（14.10）；任务失败按冷却退避 |
| `ConnectionHealthService` | 15s（启动延迟 5s，并行度 8） | 探测已启用连接并回写 `Status/LastLatencyMs/LastTestedAt/ServerVersion`（10.2/10.4） |
| `AutoBackupService` | 每小时检查（启动延迟 1min） | `storage.autoBackup=true` 时每 UTC 日备份一次，保留最近 7 份（16.3） |

说明：

- 代理监听器不是托管服务：由 `Program.cs` 在启动末段显式 `StartAsync`，绑定失败不阻断 API（4.2 第 6 步）；
- 指标不单独聚合：`MetricsCollector` 在代理请求路径上写入 10s 内存桶，查询时按需读取并清理过期窗口；
- 复制关系状态与延迟由监控 API / 故障转移探活按需刷新，不再有独立的 5s 全量轮询任务。

约定：

- 每个任务内部捕获异常，单项目失败不影响其他项目；
- 所有后台连接使用短连接 + 超时；不持有事务；
- 任务不写代理会话状态以外的共享可变对象，必要时使用 `lock`/`Interlocked`；
- 日志带 `ProjectId`、`ConnectionId`，不打印密码/SQL 参数。

---

## 18. 安全设计

### 18.1 三套凭据隔离

| 凭据 | 表 | 算法 | 使用链路 | 失败语义 |
| --- | --- | --- | --- | --- |
| 控制台账号 | `AdminUsers`（全局） | bcrypt/argon2 | HTTP 登录 + JWT | HTTP 401 |
| 代理连接账号 | `Users`（按项目） | `MysqlAuthString`（native） | MySQL 握手 | MySQL 1045 |
| 真实 MySQL 凭据 | `Connections.ConnectionString` | AES-256-GCM 加密 | 后端连接 | 业务错误/后端错误 |

- 任一泄露不会同时危及数据面与控制面。
- `Users` 绝不参与控制台登录；`AdminUsers` 绝不参与代理握手。
- 代理账号按项目查询，禁止全局用户名查找。

### 18.2 密码与密钥

- 控制台密码只存 bcrypt 哈希；永不返回、永不写日志。
- 代理账号只存 `MysqlAuthString`；明文密码仅在创建/重置请求中出现。
- 复制账号密码只在向导请求与执行栈中使用；向导会将密文写入 `ReplicationRelations.SyncPasswordCipher`（AES-GCM，与连接串同一 master key）供旧主库自动回归（14.9）；不缓存、不写日志；SQL 预览/响应打星。
- 连接串整串加密；解密明文只在建立连接时短暂存在；异常消息脱敏。
- JWT 签名密钥、加密主密钥来自环境变量/密钥文件；仓库中只放空值。JWT 密钥缺失或长度不足时自动生成 `secrets/jwt.key`（0600）并复用，不再回退到内置默认值。
- 首个管理员随机密码写入 `secrets/initial-admin.txt`，首次成功登录后自动删除（5.6.2 / 7.1）。
- 内存中的密码字符串无法可靠清零；通过缩短生命周期、避免复制、禁止日志采集降低风险。

### 18.3 传输与边界

- 控制台 API 建议由 Nginx/Ingress 终止 TLS；直接暴露时启用 Kestrel HTTPS。
- 代理端口默认仅对业务网段开放；不对外网暴露。
- 控制台一期不做 IP 白名单/失败锁定；**内置登录限流默认开启**（每 IP 20 次/分钟），反向代理场景需透传真实客户端 IP，避免所有请求共用一个代理 IP 额度。
- CORS 仅开发环境允许 `http://localhost:5173`；生产同源，不开放跨域。
- 安全响应头由 API 中间件统一下发：`X-Content-Type-Options: nosniff`、`X-Frame-Options: DENY`、`Referrer-Policy: no-referrer`、`X-Permitted-Cross-Domain-Policies: none`，以及 CSP：`default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'`。前端为同源静态资源，无需额外 CSP 配置；如经反向代理改写资源域，需同步调整 `connect-src`。

### 18.4 注入与越权

- 控制面全部 EF 参数化；排序字段白名单；分页参数限幅。
- 复制/账号 SQL 的用户名、Host 使用正则白名单；密码使用 MySQL 字符串转义，且不记录 SQL。
- 代理按设计转发客户端 SQL，权限边界由真实 MySQL 账号决定；代理侧 `Users` 只做认证（用户名、密码、IP），不做任何 SQL 级授权，客户端能执行什么完全取决于 `Connections` 连接串中的 MySQL 账号权限。建议为每个项目配置最小权限账号，不使用 `root`。
- `USE/COM_INIT_DB` 只改变当前后端会话的默认库，**不切换项目**；跨库访问仍受真实 MySQL 账号权限与连接串约束，代理不额外做库级鉴权。
- 管理 API 无项目级 RBAC（单管理员模型）；JWT 泄露即全权限，必须配合 HTTPS 与短有效期。

### 18.5 危险操作

| 操作 | 前端确认 | 后端兜底 |
| --- | --- | --- |
| 创建复制账号 | 勾选“我确认在主库执行” | 校验项目/主库/参数 |
| 配置从库 | 二次确认 | server_id 比对、坐标校验 |
| 提升主库 | 输入连接名称 | 精确匹配、候选校验、追平校验、项目锁 |
| 删除连接 | 二次确认（主库红色警示） | 事务清理、外键 RESTRICT |
| 删除项目 | 二次确认 | 关联数据前置拒绝 |
| 停止代理 | 二次确认 | 发送 2013、关闭会话 |
| 重启代理 | 二次确认 | 全局互斥、端口失败回滚 |

---

## 19. 部署与运维

### 19.1 发布

```bash
dotnet publish src/SharpProxySQL.Api/SharpProxySQL.Api.csproj \
  -c Release -r win-x64 --self-contained false -o publish/win
```

Linux 将 `-r win-x64` 换成 `-r linux-x64`。

推荐使用仓库根目录的一键发布脚本（等价于“编译前端 + 选择平台 + `dotnet publish`”）：

```powershell
.\publish.ps1 -Rid linux-x64                 # 依赖目标机 .NET 10 运行时
.\publish.ps1 -Rid linux-x64 -SelfContained  # 自包含发布
.\publish.ps1 -Rid win-x64 -SkipFrontend -Zip
```

交互运行时（Windows 双击 `publish.cmd`）会提示选择平台与部署方式；参数说明见根 [README](../README.md)。

发布输出即**完整可部署包**：API 程序集、`Core/Data/MySql/Proxy` 依赖程序集、`appsettings.json`、以及 `wwwroot/` 中的控制台静态文件（由 `npm run build` 直接写入）全部包含在 `publish/` 内，无需额外复制 DLL 或单独部署前端。

容器部署：`src/SharpProxySQL.Api/Dockerfile` 为多阶段镜像（`node:22-alpine` 编译前端 → `sdk:10.0` 发布 → `aspnet:10.0` 运行），镜像内已包含 `wwwroot`。需同时映射控制面端口（默认 5080）与代理端口（默认 33060，Development 下 33061），并为 `data/`、`secrets/`、`logs/` 挂载持久化卷；`secrets/master.key` 必须随卷保留，否则已存连接密码无法解密。

运行后会在工作目录自动创建运行数据（无需预建）：

```text
/opt/sharpproxysql/
├─ SharpProxySQL.Api
├─ appsettings.json
├─ wwwroot/              # 前端静态文件（发布自带）
├─ data/config.db        # 首次启动自动创建
├─ data/backups/         # 迁移前备份
├─ secrets/master.key    # 首次启动自动生成
└─ logs/
```

目录权限：服务账号读写；`secrets/` 仅服务账号可读（Windows ACL / Linux 0600）。生产环境建议通过环境变量 `SPS_Jwt__SigningKey`（≥32 字节）注入 JWT 签名密钥；未配置时会回退到 `secrets/jwt.key`（首次启动自动生成，0600）并记录 Warning——单实例可用，多实例部署必须统一注入，否则各实例令牌互不认可。

### 19.2 Windows Service / systemd

Windows：

```powershell
sc.exe create SharpProxySQL binPath= "C:\Program Files\SharpProxySQL\SharpProxySQL.Api.exe" start= auto
sc.exe description SharpProxySQL "MySQL read/write split proxy and console"
```

Linux：

```ini
[Unit]
Description=SharpProxySQL
After=network.target

[Service]
WorkingDirectory=/opt/sharpproxysql
ExecStart=/opt/sharpproxysql/SharpProxySQL.Api
Restart=always
RestartSec=5
User=sharpproxy
LimitNOFILE=65535

[Install]
WantedBy=multi-user.target
```

### 19.3 反向代理

推荐单目录部署：由 API 自托管 `wwwroot`，网关只做 TLS 与转发。

```nginx
server {
  listen 443 ssl;
  server_name proxy.example.com;

  location / {
    proxy_pass http://127.0.0.1:5080;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
  }
}
```

若仍采用“静态文件独立托管”，把 `location /` 指向前端产物并回退 `index.html`，`/api/` 反代到 API：

```nginx
  location / {
    root /var/www/sharpproxysql;   # publish/wwwroot 或前端产物
    try_files $uri $uri/ /index.html;
  }

  location /api/ {
    proxy_pass http://127.0.0.1:5080;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
  }
```

- 前端与 API 同源，无需 CORS；API 对 `index.html` 返回 `no-cache`，带哈希的静态资源可长期缓存。
- 未匹配的 `/api/**` 返回 404 业务码，不会回退到 `index.html`。
- 登录接口建议在 Nginx 加 `limit_req`。

### 19.4 健康检查

- `GET /health`：进程存活，200；返回 `{ status: "ok", version, timezone, timezoneSource, uptimeSec }`。`timezone` 来自 `TZ`；`timezoneSource` 为 `"env"`（`TZ` 已设置）或 `"fallback"`（`TZ` 未设置，回退 UTC，且启动时已记录一次 `Warning`）。运维可通过 `timezoneSource` 区分“显式 UTC”与“回退 UTC”。
- `GET /health/ready`：SQLite 可读写 + 代理监听状态；未就绪 503，返回 `{db:true,proxy:false}`。
- 健康检查不需要 JWT，但仅绑定内网/回环地址。

### 19.5 升级与回滚

1. 停止服务；
2. 备份 `config.db` 与 `secrets/`；
3. 替换程序文件；
4. 启动，自动执行迁移；
5. 验证 `/health/ready`、登录、代理连接；
6. 回滚：恢复旧程序 + 旧 `config.db` 备份（迁移不可逆，必须先备份）。

### 19.6 监控建议

- 日志：`logs/sharpproxysql-*.log`，滚动 7 天；
- 指标：活跃连接、QPS、从库延迟、复制线程状态、审计队列丢弃数、SQLite busy 次数；
- 告警：主库健康失败、复制 IO/SQL 非 Yes、延迟超阈值、代理端口未监听、磁盘剩余 < 10%；
- 时间同步：NTP 必须开启，JWT 与审计时间依赖系统时钟。

---

## 20. 测试策略

> 现状：仓库暂未包含 `tests/` 测试项目，本章内容为验收标准与后续自动化测试的规划基线；当前通过构建、启动冒烟与真实 MySQL 主从演练覆盖关键路径。新增测试项目时按本章分层落地。

### 20.1 单元测试

- 项目名/用户名/连接名校验；
- `parseConnectionString` / 规范化 / 指纹；
- `MysqlNativePassword` 生成与校验（含错误密码、空密码、随机 scramble）；
- IP 通配匹配（`%`、IPv4、IPv6、localhost）；
- SQL 分类器（注释、大小写、`WITH`、`FOR UPDATE`、DDL、多语句）；
- 规则优先级与正则超时；
- GTID set 解析与包含判断；
- 熔断状态机、加权选择；
- 密码脱敏器（各类模式、截断）；
- 连接串加密/解密（篡改密文失败）；
- 删除顺序（内存仓储或 SQLite 临时库）。

### 20.2 集成测试

- `WebApplicationFactory` + 临时 SQLite：
  - 登录成功/失败 401；JWT 过期/无效；
  - 项目 CRUD、check-name、大小写唯一；
  - 连接测试票据强制；
  - 用户 CRUD、`MysqlAuthString` 不返回；
  - 管理员用户名不可改、最后管理员保护；
  - 项目/连接删除顺序与拒绝文案；
  - 设置持久化与重启接口（代理用假实现）。
- 审计：
  - 落库 SQL 已脱敏；
  - 超长截断；
  - 保留清理；
  - 查询过滤/分页。

### 20.3 代理协议测试

使用 Testcontainers 启动 MySQL 8.0 主从（或单机加两个实例）；另加一组 MySQL 5.7 容器测试覆盖：`CHANGE MASTER TO`（无 `REPLICATION SOURCE` 语法）、`SHOW SLAVE STATUS`（无 `REPLICA` 别名）、`mysql_native_password`（无 `caching_sha2_password`）、`GET_MASTER_PUBLIC_KEY` 不存在等版本分支。5.7 测试可标记为 `Trait("MySQL","5.7")`，CI 可选执行。

测试以 `MySqlConnector` 作为客户端打代理：

- 握手：正确账号成功；错误密码/未知用户/IP 不允许 → 1045；
- 项目：不存在/停用/空 Database → 1049；停用后旧连接 → 2013；
- 路由：`SELECT` → 从库；`INSERT` → 主库；事务内 SELECT → 主库；`FOR UPDATE` → 主库；
- 预处理语句：prepare/execute/close；读语句固定从库；故障后 re-prepare；
- 结果：大结果集、多结果、二进制、字符集；
- 审计：用户/IP/目标/耗时/成功失败正确；
- 连接池：并发 100 连接、断线重连、后端故障熔断；
- 不支持命令 → 1047；
- 超限 → 1040 / 1153 / 1461。

### 20.4 向导与故障转移测试

- FILE 模式全流程：体检 → 建账号 → 取坐标 → 配从库 → 验证 → 完成；
- GTID 模式全流程；
- `server_id` 冲突返回 `ok:false/reason`；
- 重复执行幂等（STOP 后重配）；
- 密码不出现在日志/响应/SQLite；
- 手动提升：名称不匹配、未追平、候选为空、成功切换、拓扑落库；
- 自动提升：健康检查失败 2 次触发（失败后 1s 复测）；冷却；无候选不切换；
- 其他从库重指向成功/失败报告。

### 20.5 安全测试

- 全量响应/日志扫描：无明文密码、无连接串明文、无 `MysqlAuthString`；
- 数据库文件检查：连接串为密文；
- 越权：`/users` 不能跨项目读写；`/admin-users` 不影响代理账号；
- 401 与 1045 分离；
- 初始化种子：仅 `Development` 写入 `admin/admin123`；生产使用随机密码；重复启动不重置管理员，且不预置任何业务数据；
- JWT 篡改/过期拒绝；
- 正则拒绝服务（超时）；
- 大包/慢握手/慢客户端资源限制。

### 20.6 性能与稳定性

- 500 并发连接、持续 30 分钟；P99 代理转发开销 < 2ms（不含后端 SQL）；
- 10k QPS 审计写入不阻塞代理（允许丢弃并计数）；
- 大结果集（100MB）内存稳定；
- 主库切换期间写请求失败可预期、读请求不中断；
- SQLite 备份/清理与业务写入并发无 `database is locked` 泄漏。

---

## 21. 实施里程碑

| 阶段 | 交付 | 验收 |
| --- | --- | --- |
| M0 骨架 | 解决方案、Options、SQLite 迁移、种子数据、统一响应、JWT、登录 | `admin/admin123` 登录；401/成功；种子重启不重复 |
| M1 配置面 | 项目、连接（加密/测试票据）、用户、管理员、设置 | 全部 CRUD 与删除顺序测试通过 |
| M2 数据面 | 监听、握手、native 鉴权、项目解析、COM_QUERY 转发、1045/1049/2013 | MySqlConnector 客户端连通；错误码正确 |
| M3 路由 | SQL 分类、规则、权重、事务粘主、预处理语句、连接池 | 读写分流与事务测试通过 |
| M4 复制 | 向导 5 步、FILE/GTID、建账号、配从库、验证 | Testcontainers 全流程通过 |
| M5 监控/故障转移 | 状态、阈值、重启/跳过、健康检查、手动提升、自动转移 | 提升演练通过；报告完整 |
| M6 可观测 | QPS/流量/TOP5、SQL 审计、脱敏、保留清理、备份 | 审计无明文；性能达标 |
| M7 加固/交付 | 限流、健康检查、部署脚本、压测、文档 | 安全扫描/压测/演练通过 |

---

## 22. 与前端契约核对与补全清单

### 22.1 前端已调用但第 5 节未列出的接口（后端必须实现）

| 方法 | 路径 | 来源页面 | 说明 |
| --- | --- | --- | --- |
| POST | `/api/projects/{projectId}/dashboard/proxy/start` | 4.2 | 启动项目代理接入 |
| POST | `/api/projects/{projectId}/dashboard/proxy/stop` | 4.2 | 停止并断开项目会话（2013） |
| POST | `/api/projects/{projectId}/replication/wizard/complete` | 4.4 Step 5 | 写 `Status='ok'` |
| POST | `/api/projects/{projectId}/replication/{connectionId}/skip-error` | 4.6 | 仅 FILE 模式 |
| GET | `/api/projects/{projectId}/replication/account` | 4.3/4.6/4.11 | 项目统一复制账号（不含密码） |
| POST | `/api/projects/{projectId}/replication/account/check` | 4.11 | 只读探测账号是否存在及全部 Host |
| POST | `/api/projects/{projectId}/replication/account/attach` | 4.11 | 已有账号接入：验证 → 补授权 → 复验 → 保存 |
| POST | `/api/projects/{projectId}/replication/account/create` | 4.11 | 新建账号并授权、验证、保存 |
| POST | `/api/projects/{projectId}/replication/account/test` | 4.3/4.6/4.11 | 验证已保存/本次输入密码并返回命中 Host 与复制权限 |
| POST | `/api/projects/{projectId}/replication/account/verify-nodes` | 4.6/4.11 | 全部节点验证统一凭据与复制权限 |
| POST | `/api/projects/{projectId}/users/{userId}/reset-password` | 4.8 | 重置代理账号密码 |
| PATCH | `/api/projects/{projectId}/users/{userId}/status` | 4.8 | 启用/停用代理账号 |
| POST | `/api/settings/restart` | 4.10 | 重启代理监听器 |
| GET | `/api/health`、`/api/health/ready` | 部署 | 健康检查（建议） |

### 22.2 前端文档 5.1 未覆盖的数据对象（本文档补全）

见 5.3。摘要：

1. `RoutingRules` 表（项目级内置覆盖 + 自定义规则；内置定义在代码中）；
2. `SqlLogs` 表（审计）；
3. `Connections` 展示与测试字段（Note/MaxConnections/ServerVersion/ServerPlatform/LastTestedAt/LatencyMs/ServerId/指纹）；
4. `Projects.ProxyEnabled`（项目级代理启停）；
5. `ReplicationRelations` 的 GTID 与阈值字段；
6. `RoutingConfigs` 的四个策略字段；
7. `FailoverConfigs` 的追平/冷却参数；
8. `GlobalSettings` 表；
9. 连接名唯一索引、复制链路唯一索引。

### 22.3 语义对齐确认

| 契约 | 后端实现 |
| --- | --- |
| 项目名大小写不敏感唯一 | `UNIQUE COLLATE NOCASE` + `lower()` 查重；冲突文案一致 |
| 每项目 1 主 N 从（N ≥ 0） | 部分唯一索引 `ux_conn_master` + 应用校验；零从库时读请求回退主库，不强制从库 |
| 新连接 1049 / 老连接 2013 / 认证失败 1045 / 控制台 401 | 8.4/8.9/7.1 严格分离 |
| `Users` 按项目隔离，禁止全局查用户名 | 8.4 固定 `WHERE ProjectId=? AND Username=?` |
| `AllowedIps` 空=不限制，`%` 通配 | 8.4；失败不暴露 IP 原因 |
| `MysqlAuthString` 不由前端写入、不回显 | 11.1；后端生成 |
| 测试成功后才能保存连接 | 10.5 指纹票据 |
| 角色不可改 | 10.6；故障转移系统路径例外 |
| 删除顺序/事务/RESTRICT | 5.4 |
| 项目统一复制凭据加密落库 | 12.3/12.7；AES-GCM，向导/重指向/自动回归复用，明文不落库/日志/响应 |
| 已有复制账号接入必须先验证、缺权限自动补齐 | 12.3 `account/attach`；验证失败不授权、不落库；补授权按实际命中 Host |
| 配置片段使用 `server_id` 并按平台给出 my.ini/my.cnf | 12.3；Windows/Linux 选项文件两种写法等价，SQL 只能 `@@server_id`；平台来自 `Connections.ServerPlatform`（10.4） |
| 跨平台主从 `lower_case_table_names` 一致性 | 12.2 展示 + 12.5 非阻断告警；Windows 默认 1、Linux 默认 0 |
| 重置复制账号按全部 Host 生效 | 12.3/14.9；修复 `repl@localhost` 覆盖导致的 1045 |
| 待回归旧主不作为故障转移候选 | 14.1/14.2/14.7；`PendingRejoin=1` 拒绝加入与提升；回归完成后自动补回候选末尾（14.9） |
| FILE/GTID 分支与追平判据 | 12.4/12.6/13.1 |
| 提升前置判据（SQL 必须 `Yes`；IO 非 `Yes` 且主库不可达时按当前位点提升并报数据丢失风险） | 14.3/14.7 |
| 提升完成后失败不恢复旧主可写 | 14.4/14.5 |
| 连接池容量耗尽不触发故障转移 | 8.11/14.7（`BackendCapacityException`） |
| `catching-up` 不写关系表 | 12.6；`Status` 只表建立完成 |
| 跳过中继错误仅 FILE | 13.5 |
| `FailoverConfigs.Mode` 唯一自动转移开关；`AutoFailback` 独立控制自动切回 | 14.1/14.10；`RoutingConfigs` 无该字段 |
| 手动提升输入连接名精确匹配 | 14.2 |
| 自动审计脱敏、CSV 不导出原始 SQL | 15.6/15.7；导出由前端基于脱敏数据 |
| 全局设置不随项目切换 | 16.1 |
| `AdminUsers` 与 `Users` 完全独立 | 7/11/18.1 |

### 22.4 已知差异与决策（需产品确认）

| 项 | 前端文档/页面 | 本文档实现 | 说明 |
| --- | --- | --- | --- |
| 项目级代理启停 | 4.2 在项目仪表盘启停 | 全局单监听 + `Projects.ProxyEnabled` 接入开关 | 一个端口服务所有项目；停止只影响该项目会话 |
| `transactionForceMaster` / `forUpdateForceMaster` 开关 | 4.7 展示为开关 | 一期始终开启，字段保留 | 关闭会破坏一致性，暂不开放 |
| 自动转移“提升后自动切换写路由”开关 | 4.6 文案默认开 | 无独立字段，始终切换 | 前端当前表单未提交该字段；后端按始终开启实现 |
| 最后一个管理员保护 | 4.10 未提 | 默认禁止停用/删除最后一个启用管理员 | 防止控制台锁死；可配置关闭 |
| 其他从库重指向 | 4.6 未展开 | best-effort，保留既有复制凭据 | 未重发密码；失败报告人工步骤（14.6）。旧主库由 14.9 用已存密文自动重建；切回后由 14.10 同样自动重建原主库复制 |
| 旧主库回归后是否交还主库角色 | 4.6 未展开 | `AutoFailback` 默认开启，稳定追平 `FailbackDelaySec` 后自动切回 | 手动模式同样生效；可关闭，仍可用手动故障转移人工切回（14.10） |
| 从库复制线程异常是否剔除读流量 | 4.6 仅展示 | 不自动剔除，仅告警 | 避免误判导致读全部压主库 |
| 登录失败响应 | 4.1 期望 401 提示 | HTTP 200 + `code:401` | 前端拦截器把 HTTP 401 统一当作会话过期；登录失败必须走业务码（7.1） |
| 初始化数据范围 | 未涉及 | 仅首个管理员与 `GlobalSettings` 默认值，不写任何业务数据 | 连接需真实 MySQL 且“先测试后保存”；伪造数据会触发错误的健康检查与提升流程（5.6.4） |

---

## 附录 A：核心 SQL / 命令速查

### A.1 主库体检

```sql
SHOW VARIABLES WHERE Variable_name IN
  ('log_bin','server_id','binlog_format','gtid_mode','version');
SELECT @@GLOBAL.gtid_executed;
```

### A.2 创建复制账号

```sql
-- 第一步：先查账号是否存在
SELECT COUNT(*) FROM mysql.user WHERE User='repl' AND Host='%';

-- 第二步：不存在时创建（按版本二选一，只执行其中一条）
-- MySQL 8.0+ 执行：
-- CREATE USER 'repl'@'%' IDENTIFIED WITH caching_sha2_password BY '<pwd>';
-- MySQL 5.7 执行：
-- CREATE USER 'repl'@'%' IDENTIFIED WITH mysql_native_password BY '<pwd>';

-- 第三步：授权（无论新建还是已存在，均执行；不执行 ALTER USER，避免重置密码导致已配置从库断开）
GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.* TO 'repl'@'%';

-- 不执行 FLUSH PRIVILEGES（CREATE USER/GRANT 不需要）
```

### A.3 配置从库（FILE）

```sql
STOP SLAVE;
RESET SLAVE ALL;   -- 清理旧主库配置与中继日志状态；GTID 模式下不清 gtid_executed，安全
CHANGE MASTER TO
  MASTER_HOST='<host>',
  MASTER_PORT=<port>,
  MASTER_USER='repl',
  MASTER_PASSWORD='<pwd>',
  MASTER_LOG_FILE='<file>',
  MASTER_LOG_POS=<pos>;
START SLAVE;
```

### A.4 配置从库（GTID）

```sql
STOP SLAVE;
RESET SLAVE ALL;   -- 清理旧主库配置与中继日志状态；GTID 模式下不清 gtid_executed，安全
CHANGE MASTER TO
  MASTER_HOST='<host>',
  MASTER_PORT=<port>,
  MASTER_USER='repl',
  MASTER_PASSWORD='<pwd>',
  MASTER_AUTO_POSITION=1;
START SLAVE;
```

### A.5 提升从库

```sql
STOP SLAVE;
RESET SLAVE ALL;
SET GLOBAL super_read_only=OFF;
SET GLOBAL read_only=OFF;
```

### A.6 旧主库降级

```sql
SET GLOBAL read_only=ON;
SET GLOBAL super_read_only=ON;
```

说明：该连接同时被置 `Enabled=0`、`PendingRejoin=1`；旧主恢复后由 14.9 自动回归，无需手工执行 `CHANGE REPLICATION SOURCE`。

### A.7 监控

```sql
SHOW SLAVE STATUS;
SHOW MASTER STATUS;
SELECT @@GLOBAL.read_only, @@GLOBAL.super_read_only;
```

---

## 附录 B：错误码与文案

| 场景 | code | 文案 |
| --- | --- | --- |
| 项目名重复 | 40900 | 项目名已存在（大小写不敏感） |
| 项目名格式 | 40001 | 项目名需以字母或下划线开头，仅包含字母、数字、下划线，且不超过 64 个字符 |
| 项目名不可改 | 42200 | 项目名创建后不可修改 |
| 项目删除被拒 | 40901 | 项目下存在连接、复制关系或代理账号，无法删除。请先清理该项目的数据库连接、复制关系与代理连接账号；代理账号可前往『用户管理』页面删除后重试 |
| 主库重复 | 40900 | 每个项目只允许一个主库 |
| 角色不可改 | 42200 | 角色不可修改，请删除后重建 |
| 必须先测试 | 42200 | 请先测试连接，测试成功后才能保存 |
| 连接名不匹配 | 42200 | 连接名称不匹配，请重新输入候选从库的连接名称 |
| server_id 冲突 | 0（`ok:false`） | 主从 server_id 必须不同 |
| GTID 跳过错误 | 42200 | GTID 模式下 sql_slave_skip_counter 无效，请使用 SET GTID_NEXT 等专用手段 |
| 内置规则删除 | 42200 | 内置规则只可停用，不可删除 |
| 内置规则编辑 | 42200 | 内置规则仅支持启用/停用 |
| 最后管理员 | 42200 | 不能停用/删除最后一个启用的管理员账号 |
| 故障转移进行中 | 40902 | 已有故障转移任务进行中 |
| 未追平 | 42200 | 从库尚未追平，已取消提升 |
| 端口占用 | 42200 | 端口被占用，代理未能启动 |
| 登录失败 | 401 | 用户名或密码错误 |
| 未认证 | 401 | 登录已过期，请重新登录 |

---

## 附录 C：术语与文件位置

| 项 | 位置 |
| --- | --- |
| 前端契约 | `docs/frontend-design.md` |
| 本文档 | `docs/backend-design.md` |
| 数据库 | `config.db`（默认 `C:\ProgramData\SharpProxySQL\config.db`） |
| 密钥 | `secrets/master.key`（DPAPI/0600 保护） |
| 日志 | `logs/`（Serilog 滚动） |
| 备份 | `backups/`（SQLite 在线备份） |
| 前端开发代理 | Vite `server.proxy` 将 `/api` 转发到 `http://127.0.0.1:5080` |

---

> 本文档与前端文档配套使用。若后续前端文档补充了 5.3/22.1 中的对象与接口，应同步删除本文档的“补全”标记，保持两份文档单一事实来源。
