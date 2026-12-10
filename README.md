# SharpProxySQL

基于 **.NET 10** 的 MySQL 主从复制管理与读写分离代理控制台。控制面提供 Web 控制台管理项目、主从连接、复制关系、故障转移、读写分离策略、代理账号与 SQL 审计；数据面内置 MySQL 协议代理，按项目路由读写流量。

- 控制台前端：Vue 3 + Element Plus + Pinia + Vite
- 控制面 API：ASP.NET Core Minimal API + EF Core + SQLite
- 代理数据面：自研 MySQL 协议代理（MySqlConnector 作为后端客户端）

版本 `1.0.0`。

---

- 安装教程 https://blog.cxywb.com/index.php/archives/3/

- 使用教程 https://blog.cxywb.com/index.php/archives/15/

## 功能特性

| 模块 | 说明 |
| --- | --- |
| 多项目 | 一个项目 = 一套主从 + 一份读写分离策略；项目名即客户端连接串中的 Database，也是代理路由键 |
| 数据库连接 | 主库 / 从库连接管理、连通性测试；真实密码 AES-256-GCM 加密存储，接口与日志永不回显 |
| 复制引导向导 | 检查主库参数（`log_bin`、`server_id`、`binlog_format`、GTID）→ 创建复制账号 → 配置从库 → 完成并建立关系 |
| 复制账号 | 项目统一复制凭据：已有账号接入 / 新建账号 / 验证，密码加密存储 |
| 复制监控 | 复制延迟、IO/SQL 线程状态、阈值告警、手动检查 / 重启复制 / 跳过错误 |
| 故障转移 | 手动提升从库 + 自动故障转移（`manual` / `auto`）、候选从库、追平校验、任务进度；旧主自动回归、追平后自动切回、一键退役 |
| 读写分离 | 轮询 / 权重随机、从库故障自动剔除、事务与 `SELECT ... FOR UPDATE` 强制主库 |
| SQL 路由规则 | 7 条通用内置规则（代码中定义、全局共享）+ 项目自定义规则（优先匹配）；内置规则可按项目停用 |
| 路由测试 | 输入 SQL，预览目标节点与命中规则（不执行 SQL） |
| 用户管理 | 项目级代理连接账号、允许 IP、启停、重置密码；与控制台管理员完全隔离 |
| SQL 审计 | 读写日志、慢查询标记、落库前脱敏、CSV 导出 |
| 系统设置 | 代理端口 / 最大连接数、日志级别、审计保留、管理员账号、重启代理 |
| 仪表盘 | QPS、读写流量分布、节点占比、TOP 用户 |

---

## 架构

```
┌─────────────────────┐   HTTP / JWT    ┌──────────────────────────────┐
│  Vue 3 控制台        │ ──────────────> │  SharpProxySQL.Api (5080)    │
│  (Vite 5173)        │ <────────────── │  控制面 REST API              │
└─────────────────────┘                 │  ├─ EF Core → SQLite         │
                                        │  ├─ 复制/故障转移服务         │
        MySQL 客户端                     │  └─ 内嵌 MySQL 代理 (33060+)  │
  mysql -h ... -P 33061 ──── MySQL ───> │        │ 路由决策             │
                                        └────────┼─────────────────────┘
                                                 ▼
                                     MySQL 主库 (写) + MySQL 从库 (读)
```

- **控制面**：所有配置存于本地 SQLite（默认 `src/SharpProxySQL.Api/data/config.db`），启动时自动迁移；已有库在迁移前先备份，备份失败则中止启动。
- **数据面**：代理随 API 进程启动，按客户端握手时的 Database 匹配项目，使用项目下的代理账号认证，再按读写规则转发到主库或从库。
- **单实例**：通过 SQLite 旁的 `.lock` 文件保证同一配置库只运行一个 API 进程。
- **自动备份**：启用 `storage.autoBackup`（默认开启）时，每个 UTC 日备份一次配置库，保留最近 7 份。

---

## 目录结构

```
SharpProxySQL/
├─ src/
│  ├─ SharpProxySQL.Api/       # 控制面 API + 代理宿主（启动项目，含 Dockerfile）
│  ├─ SharpProxySQL.Core/      # 实体、DTO、路由引擎、安全组件、运行期状态
│  ├─ SharpProxySQL.Data/      # EF Core DbContext、迁移、种子、内置路由规则
│  ├─ SharpProxySQL.MySql/     # MySQL 控制面操作（连接测试、复制管理）
│  └─ SharpProxySQL.Proxy/     # MySQL 协议代理数据面、后端连接池
├─ frontend/                   # Vue 3 控制台
├─ docs/
│  ├─ frontend-design.md       # 前端设计文档（权威）
│  └─ backend-design.md        # 后端设计文档（权威）
├─ publish.ps1 / publish.cmd   # 一键发布（前端编译 + 平台选择 + dotnet publish）
├─ SharpProxySQL.slnx          # 解决方案
├─ dotnet-tools.json           # dotnet-ef 工具清单
└─ .gitignore
```

各子项目说明：

| 项目 | README | 职责 |
| --- | --- | --- |
| SharpProxySQL.Api | [src/SharpProxySQL.Api/README.md](src/SharpProxySQL.Api/README.md) | 控制面 API、后台服务、代理宿主、静态前端托管 |
| SharpProxySQL.Core | [src/SharpProxySQL.Core/README.md](src/SharpProxySQL.Core/README.md) | 实体与契约、路由引擎、安全组件、运行期状态 |
| SharpProxySQL.Data | [src/SharpProxySQL.Data/README.md](src/SharpProxySQL.Data/README.md) | EF Core DbContext、迁移、种子、内置路由规则 |
| SharpProxySQL.MySql | [src/SharpProxySQL.MySql/README.md](src/SharpProxySQL.MySql/README.md) | 控制面 MySQL 操作（连接测试、复制、故障转移） |
| SharpProxySQL.Proxy | [src/SharpProxySQL.Proxy/README.md](src/SharpProxySQL.Proxy/README.md) | MySQL 协议代理数据面与后端连接池 |
| frontend | [frontend/README.md](frontend/README.md) | Vue 3 管理控制台 |

---

## 环境要求

- **.NET SDK 10.0**（解决方案目标框架 `net10.0`，使用 `.slnx`）
- **Node.js 18+**（建议 20 LTS 及以上）与 npm
- **MySQL 8.0+ 主从环境**（主库与从库需可被本机访问；主库开启 `log_bin`、`binlog_format=ROW`，从库配置唯一 `server_id`；GTID 可选）
- Windows / Linux / macOS

---

## 快速开始

### 1. 获取依赖

```bash
dotnet tool restore
dotnet restore SharpProxySQL.slnx
cd frontend && npm install && cd ..
```

### 2. 启动后端（API + 代理）

```bash
dotnet run --project src/SharpProxySQL.Api
```

- 默认读取 `launchSettings.json` 的 `http` 配置：**API 监听 `http://127.0.0.1:5080`**，环境为 `Development`。
- 代理监听 `appsettings.Development.json` 中的 **33061**；非 Development 默认 33060。
- 首次启动自动创建 SQLite 库、执行迁移、写入默认设置与首个管理员。

### 3. 启动前端

```bash
cd frontend
npm run dev
```

浏览器打开 `http://127.0.0.1:5173`，Vite 已将 `/api` 代理到 `http://127.0.0.1:5080`。前端目录、脚本、路由与部署细节见 [frontend/README.md](frontend/README.md)。

### 4. 登录控制台

Development 环境且库中没有管理员时，首次启动创建：

| 用户名 | 密码 |
| --- | --- |
| `admin` | `admin123` |

> 该默认账号**仅在 Development 且未设置 `SPS_ADMIN_PASSWORD` 时**生成；生产环境见下文配置说明。控制台账号不能用于连接代理。

### 5. 接入代理

1. 在控制台创建项目（项目名同时是代理连接串中的 Database）。
2. 在「数据库连接」中添加主库与从库，并通过连接测试。
3. 在「复制引导向导」建立主从复制（可选，只做读写分离也需至少配置主库）。
4. 在「用户管理」创建代理账号（项目级）。
5. 客户端经代理访问：

```bash
mysql -h 127.0.0.1 -P 33061 -u <代理用户名> -p -D <项目名>
```

注意：`-d` 不是 mysql 客户端选项，库名请用 `-D` / `--database` 或置于命令末尾。项目名匹配不区分大小写；若连接配置了 Database 覆盖（如 `ptest`），`SELECT DATABASE()` 显示的是后端连接库，而非项目名。

---

## 默认端口

| 组件 | 端口 | 配置位置 |
| --- | --- | --- |
| 控制面 API | 5080 | `appsettings.json` → `Urls` |
| MySQL 代理 | 33061（Development） / 33060（其他） | `Proxy:Port` / `proxy.port` 设置 |
| 前端开发服务器 | 5173 | `frontend/vite.config.js` |
| SQLite | 文件 | `Database:Path`，默认 `data/config.db` |

> 若 33060 与 MySQL X Plugin 冲突，可在「系统设置」中修改代理端口后重启代理。

---

## 配置说明

配置来源优先级：环境变量（`SPS_` 前缀）> `appsettings.{Environment}.json` > `appsettings.json`。环境变量用双下划线表示层级，例如 `SPS_Proxy__Port=33062`。

| 配置键 | 环境变量 | 说明 |
| --- | --- | --- |
| `Urls` | `SPS_Urls` | API 监听地址，默认 `http://*:5080`；开发配置（launchSettings）为 `http://127.0.0.1:5080` |
| `Database:Path` | `SPS_Database__Path` | SQLite 路径（相对内容根目录） |
| `Proxy:Port` | `SPS_Proxy__Port` | 代理默认监听端口 |
| `Proxy:MaxConnections` | `SPS_Proxy__MaxConnections` | 代理最大客户端连接数 |
| `Jwt:SigningKey` | `SPS_Jwt__SigningKey` | JWT HS256 签名密钥，**UTF-8 至少 32 字节** |
| `Jwt:ExpiresMinutes` | `SPS_Jwt__ExpiresMinutes` | 控制台令牌有效期（5–10080 分钟） |
| `Security:KeyStorePath` | `SPS_Security__KeyStorePath` | AES-256 主密钥文件，默认 `secrets/master.key` |
| `Cors:AllowedOrigins` | `SPS_Cors__AllowedOrigins__0` … | 允许的控制台来源 |

### 生产环境部署要点

1. **JWT 签名密钥**：建议通过 `SPS_Jwt__SigningKey` 显式注入（UTF-8 至少 32 字节）。未注入时会回退到 `secrets/jwt.key`（首次启动自动生成并持久化）并记录 Warning；单实例可用，多实例部署必须统一注入，否则各实例令牌互不认可。
2. **管理员账号**：设置 `SPS_ADMIN_USERNAME` / `SPS_ADMIN_PASSWORD` 后首次启动按此创建；未设置时随机生成 20 位密码并写入 `secrets/initial-admin.txt`（仅首次，首次登录成功后删除）。
3. **加密主密钥**：首次启动在 `Security:KeyStorePath` 生成 32 字节主密钥，用于 AES-256-GCM 加密连接密码。**请备份并妥善保管；密钥丢失后已存连接密码无法解密。**
4. **反向代理 / HTTPS**：`appsettings.json` 默认监听所有网卡（`http://*:5080`），生产环境必须置于可信网关/防火墙之后，或通过 `SPS_Urls` 收窄监听地址。

> `secrets/`、`data/`、`logs/` 均已在 `.gitignore` 中排除，切勿提交主密钥与配置库。

---

## 数据库与迁移

- 启动时自动执行 `MigrateAsync`；若已有数据库，会先备份到 `data/backups/`，备份失败则中止启动。
- 种子数据仅含全局设置默认值与首个管理员，不创建演示项目 / 连接 / 账号。
- 新增迁移：

```bash
dotnet tool restore
dotnet ef migrations add <MigrationName> \
  --project src/SharpProxySQL.Data \
  --startup-project src/SharpProxySQL.Api \
  --output-dir Migrations
```

- 设计时 DbContext 使用临时库文件（`SPS_Database__Path` 可覆盖），不会影响运行中的配置库。

---

## 构建与发布

### 一键发布（推荐）

Windows 下双击 `publish.cmd`，或在 PowerShell 中运行：

```powershell
.\publish.ps1
```

脚本依次完成：编译前端（输出到 `src/SharpProxySQL.Api/wwwroot`）→ 选择发布平台与部署方式 → `dotnet publish` 到 `publish/<rid>/`。支持 `win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64`。

非交互（CI）用法：

```powershell
.\publish.ps1 -Rid linux-x64                 # 依赖目标机 .NET 10 运行时
.\publish.ps1 -Rid linux-x64 -SelfContained  # 自包含，无需目标机安装运行时
.\publish.ps1 -Rid win-x64 -SkipFrontend -Zip
```

| 参数 | 说明 |
| --- | --- |
| `-Rid` | 目标平台；省略则交互选择 |
| `-SelfContained` | 自包含发布（体积大，目标机无需安装 .NET 运行时） |
| `-SkipFrontend` | 跳过前端编译，复用现有 `wwwroot` |
| `-Zip` | 额外生成 `publish/<rid>.zip` |
| `-Output` | 自定义输出目录（默认 `publish/<rid>`；非默认目录必须为空） |

### 手动构建（备用）

```bash
# 前端（产物直接写入 API 的 wwwroot，供 API 自托管）
cd frontend
npm install
npm run build        # 输出到 ../src/SharpProxySQL.Api/wwwroot
```

后端发布（发布输出即完整可部署包，含前端静态文件与全部依赖项目）：

```bash
dotnet publish src/SharpProxySQL.Api -c Release -o publish
```

运行 `publish/SharpProxySQL.Api`（或 `dotnet publish/SharpProxySQL.Api.dll`）即可同时提供控制台页面（`/`）与 API（`/api`）。首次启动会在发布目录下自动创建 `data/`、`secrets/`、`logs/`，请确保目录可写；生产环境建议通过 `SPS_Jwt__SigningKey` 注入 JWT 签名密钥（未注入时回退到 `secrets/jwt.key`）。

### Docker 部署

`src/SharpProxySQL.Api/Dockerfile` 为多阶段镜像：`node:22-alpine` 编译前端 → `sdk:10.0` 发布后端 → `aspnet:10.0` 运行，镜像内已包含 `wwwroot`。

```bash
# 在仓库根目录构建（Dockerfile 需要 frontend/ 与 src/ 上下文）
docker build -f src/SharpProxySQL.Api/Dockerfile -t sharpproxysql:1.0.0 .

docker run -d --name sharpproxysql \
  -p 5080:5080 \
  -p 33060:33060 \
  -e SPS_Jwt__SigningKey='<至少 32 字节的随机字符串>' \
  -e TZ=Asia/Shanghai \
  -v sps-data:/app/data \
  -v sps-secrets:/app/secrets \
  -v sps-logs:/app/logs \
  sharpproxysql:1.0.0
```

- 控制面 `5080` 与代理 `33060` 需分别映射；容器内代理端口由 `Proxy:Port` 决定，若改过设置需同步调整映射。
- `data/`、`secrets/`、`logs/` 必须挂载持久化卷；`secrets/master.key` 丢失后已存连接密码无法解密，`initial-admin.txt` 也只在首次生成。
- 容器内以非 root 用户运行，挂载宿主机目录时请确保该用户可写。
- 首次启动仍按上文规则初始化管理员；生产环境请显式设置 `SPS_ADMIN_USERNAME` / `SPS_ADMIN_PASSWORD`。

> 也可继续使用“前端独立托管”：把 `wwwroot`（或自行构建的前端产物）交给 Nginx，并将 `/api` 反向代理到 API。此时 API 自带的 `wwwroot` 不影响反向代理方案。

---

## 健康检查

| 路径 | 说明 |
| --- | --- |
| `GET /health` | 存活检查（版本、时区来源、运行时长） |
| `GET /health/ready` | 就绪检查（数据库 `SELECT 1` + 代理监听状态；任一失败返回 503） |

---

## 安全设计

- **三套凭据彼此隔离**：控制台管理员（`AdminUsers`，JWT）、项目代理账号（`Users`，仅代理认证）、真实 MySQL 账号（`Connections`，加密存储）。
- **加密与脱敏**：连接串 / 密码 AES-256-GCM 加密落库；接口响应与日志中的密码、连接串一律掩码，代理账号哈希永不返回。
- **复制密码不落库**：仅在向导请求与执行栈内使用，不持久化、不缓存、不记录。
- **认证语义**：代理认证失败统一返回 MySQL `1045`，不区分用户 / 密码 / IP；项目缺失或代理关闭时新连接 `1049`、既有会话 `2013`；控制台受保护接口返回 HTTP `401`。
- **项目级隔离**：代理账号始终按 `ProjectId` 查询，禁止跨项目全局匹配用户名。

---

## 设计文档

- [前端设计文档](docs/frontend-design.md)：页面结构、交互、API 契约草案与必改项。
- [后端设计文档](docs/backend-design.md)：数据模型、控制面 API、复制 / 故障转移 / 路由引擎、安全与错误码。

两份文档为项目权威规格；实现与文档不一致时，以文档为准并在新轮次中修订。
