# SharpProxySQL.Api

控制面 Web 宿主与代理宿主（启动项目）。提供 `/api` REST 接口、JWT 认证、后台任务编排、静态前端托管，并在同一进程内启动 MySQL 协议代理。

- 项目整体说明：[根 README](../../README.md)
- 权威规格：[后端设计文档](../../docs/backend-design.md)

---

## 职责

- **启动编排**：单实例文件锁 → 加载/生成加密主密钥 → 解析 JWT 密钥 → DI 与中间件 → 迁移前备份、EF Core 迁移、幂等种子 → 加载系统设置 → 启动代理监听。
- **控制面 API**：项目、连接、复制向导与监控、故障转移、路由规则、代理账号、SQL 审计、仪表盘、系统设置、管理员账号。
- **后台服务**：自动故障转移巡检、旧主回归、自动切回、连接健康探测、审计批量落库与清理、配置库自动备份。
- **静态前端**：托管 `wwwroot` 并对非 `/api` 路径回退 `index.html`；`/api/**` 未匹配时返回 404，不回退到前端。
- **代理宿主**：`ProxyServer` 随进程启动；绑定失败不阻断 API，可在系统设置修改端口后重启代理。

---

## 依赖

引用 `SharpProxySQL.Core`、`SharpProxySQL.Data`、`SharpProxySQL.MySql`、`SharpProxySQL.Proxy`。

| 包 | 用途 |
| --- | --- |
| `Microsoft.AspNetCore.Authentication.JwtBearer` | 控制台 JWT 认证 |
| `Microsoft.EntityFrameworkCore.Design` | 迁移工具（仅开发期） |
| `Serilog.AspNetCore` | 控制台 + 滚动文件日志（保留 7 天） |

---

## 目录

```
SharpProxySQL.Api/
├─ Program.cs                  # 组合根：配置、DI、JWT、静态站点、启动顺序
├─ Endpoints/                  # Minimal API 端点（按领域拆分）
├─ Services/                   # 业务编排与 BackgroundService
├─ Infrastructure/             # 响应包装、备份、DTO、入参校验、JWT、单实例锁
├─ Contracts/Requests.cs       # 控制面请求 DTO
├─ appsettings.json            # 默认配置（Urls=http://*:5080，代理 33060）
├─ appsettings.Development.json# 开发覆盖（代理 33061、Debug 日志）
├─ Properties/launchSettings.json
├─ Dockerfile                  # 多阶段镜像（前端 → SDK → ASP.NET 运行时）
└─ wwwroot/                    # 前端构建产物（npm run build 写入，不入库）
```

### 端点分组

| 前缀 | 说明 |
| --- | --- |
| `/api/auth` | 登录（按 IP 限流 20 次/分钟） |
| `/api/admin-users` | 控制台管理员账号与改密 |
| `/api/projects` | 项目 CRUD、名称检查、摘要 |
| `/api/projects/{projectId}/connections` | 主从连接管理、测试连接 |
| `/api/projects/{projectId}/replication` | 复制向导、复制账号、监控、阈值、重启/跳过错误 |
| `/api/projects/{projectId}/failover` | 故障转移配置、手动提升、任务进度、旧主退役 |
| `/api/projects/{projectId}/routing` | 读写分离配置、自定义规则、路由测试 |
| `/api/projects/{projectId}/users` | 项目级代理账号 |
| `/api/routing` | 全局内置规则展示与按项目停用 |
| `/api/projects/{projectId}/dashboard` | 仪表盘指标、代理启停 |
| `/api/settings` | 全局设置、重启代理 |
| `/health`、`/health/ready` | 存活与就绪检查（匿名） |

### 后台服务

| 服务 | 周期 | 职责 |
| --- | --- | --- |
| `SqlAuditWriter` | 500ms / 200 条 | 审计批量落库，每小时清理过期日志 |
| `FailoverMonitorService` | 1s（配置 5s 重载） | 主库探活、写失败信号、自动故障转移与冷却 |
| `RejoinService` | 5s | 旧主回归：fencing、GTID 校验、重建复制 |
| `FailbackService` | 5s（配置 10s 重载） | 旧主追平并稳定后自动切回 |
| `ConnectionHealthService` | 15s（并行度 8） | 回写连接状态、延迟、版本 |
| `AutoBackupService` | 每小时检查 | 每 UTC 日备份配置库，保留 7 份 |

详细语义见[后端设计文档 §17](../../docs/backend-design.md)。

---

## 构建与运行

```bash
# 仓库根目录
dotnet run --project src/SharpProxySQL.Api
```

- API：`http://127.0.0.1:5080`（Development，来自 launchSettings）；生产默认 `http://*:5080`。
- 代理：Development `33061`，其他环境 `33060`。
- 首次启动自动创建 `data/config.db`、`secrets/master.key`；Development 下默认管理员 `admin / admin123`。
- 启动前需要前端产物时，先在 `frontend/` 执行 `npm run build`（输出到 `wwwroot/`）。

发布与容器：

```bash
# 一键发布（含前端编译）
.\publish.ps1 -Rid linux-x64

# Docker（仓库根目录构建）
docker build -f src/SharpProxySQL.Api/Dockerfile -t sharpproxysql:1.0.0 .
```

镜像需映射 `5080`（控制面）与 `33060`（代理），并持久化 `/app/data`、`/app/secrets`、`/app/logs`。详见[根 README](../../README.md)。

---

## 配置要点

| 键 | 说明 |
| --- | --- |
| `Urls` | API 监听地址，默认 `http://*:5080` |
| `Database:Path` | SQLite 路径，相对内容根目录，默认 `data/config.db` |
| `Proxy:Port` / `Proxy:MaxConnections` | 代理默认端口与连接上限，可被系统设置覆盖 |
| `Jwt:SigningKey` | HS256 密钥，建议通过 `SPS_Jwt__SigningKey` 注入；缺失时回退 `secrets/jwt.key` |
| `Security:KeyStorePath` | AES-256 主密钥，默认 `secrets/master.key` |
| `Audit:*` | 队列容量、批量大小、刷新间隔 |
| `Cors:AllowedOrigins` | 允许的控制台来源（开发期 5173） |

环境变量统一 `SPS_` 前缀、`__` 表示层级。

---

## 安全与约束

- 连接密码与连接串 AES-256-GCM 加密落库；接口响应、日志、审计中的密码一律掩码。
- 复制账号密码只在请求与执行栈内使用，不写日志、不回显；持久化凭据由主密钥加密。
- 代理认证失败统一 `1045`；项目缺失/代理关闭新连接 `1049`、既有会话 `2013`。
- 控制台受保护接口要求 JWT；登录接口内置固定窗口限流，超限返回 429。
- 单实例锁 `config.db.lock` 防止多进程写同一配置库；迁移前备份失败会中止启动。
- 静态响应带 CSP 等安全头；`/api/**` 不回退到 `index.html`。

---

## 相关项目

[Core](../SharpProxySQL.Core/README.md) · [Data](../SharpProxySQL.Data/README.md) · [MySql](../SharpProxySQL.MySql/README.md) · [Proxy](../SharpProxySQL.Proxy/README.md) · [frontend](../../frontend/README.md)
