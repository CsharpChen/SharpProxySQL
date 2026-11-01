# SharpProxySQL 前端设计文档

> MySQL 主从复制 + 读写分离代理 · 管理控制台前端
> 后端：.NET 10（MySQL 协议代理 + 管理 API）· 配置存储：本地 SQLite

---

## 1. 技术栈

| 分类 | 选型 | 说明 |
| --- | --- | --- |
| 框架 | Vue 3（Composition API，`<script setup>`） | JavaScript，不使用 TypeScript |
| 构建 | Vite 5 | 开发热更新快，产物按路由分包 |
| UI | Element Plus | 表格/表单/弹窗/步骤条/通知齐全，中文文档 |
| 路由 | Vue Router 4 | history 模式，路由守卫做登录校验 |
| 状态 | Pinia | 按领域拆 store |
| HTTP | Axios | 统一拦截器：baseURL、token、错误提示 |
| 图表 | ECharts（按需引入） | 仪表盘 QPS 曲线、读写分布饼图 |
| 样式 | SCSS + Element Plus CSS 变量 | 支持亮/暗主题切换 |

Node 依赖：`vue` `vue-router` `pinia` `element-plus` `axios` `echarts` `@element-plus/icons-vue`
开发依赖：`vite` `@vitejs/plugin-vue` `sass`

## 2. 目录结构

```
frontend/
├─ index.html
├─ vite.config.js          # dev 服务器 127.0.0.1:5173，代理 /api → http://127.0.0.1:5080
├─ package.json / package-lock.json
└─ src/
   ├─ main.js              # 注册 ElementPlus（zh-cn）、Pinia、Router、图标、暗色主题
   ├─ App.vue
   ├─ router/index.js      # 路由表 + 登录守卫 + 项目守卫 + 标题
   ├─ api/
   │  ├─ request.js        # axios 实例、统一拆包与错误提示、401 处理
   │  ├─ auth.js  adminUser.js  project.js  connection.js
   │  ├─ replication.js  routing.js  user.js  log.js  dashboard.js  settings.js
   ├─ stores/
   │  ├─ auth.js           # token、当前用户
   │  ├─ project.js        # 当前项目（currentProjectId / currentProjectName）
   │  ├─ theme.js          # 亮/暗主题
   │  └─ wizard.js         # 复制向导草稿（含 24h 过期）
   ├─ composables/
   │  └─ useEChartsTheme.js # ECharts 明暗主题联动
   ├─ utils/
   │  ├─ echarts.js        # ECharts 按需注册
   │  └─ format.js         # UTC 时间、数字、字节格式化
   ├─ layouts/
   │  └─ AdminLayout.vue   # 左侧菜单 + 顶栏（面包屑/项目切换器/主题切换/退出）
   ├─ views/
   │  ├─ login/LoginView.vue
   │  ├─ project/ProjectListView.vue             # 项目管理（多项目列表/新增/启停）
   │  ├─ dashboard/DashboardView.vue
   │  ├─ connection/ConnectionListView.vue      # 数据库连接管理（按当前项目过滤）
   │  ├─ routing/RoutingRulesView.vue
   │  ├─ replication/ReplicationMonitorView.vue # 复制监控 + 故障转移
   │  ├─ replication/ReplicationSetupView.vue   # 主从复制引导向导（核心）
   │  ├─ replication/ReplicationAccountView.vue # 项目统一复制账号（独立一级菜单）
   │  ├─ user/UserListView.vue
   │  ├─ log/SqlLogView.vue
   │  └─ settings/SettingsView.vue
   ├─ components/
   │  ├─ StatusTag.vue        # 运行状态标签（绿/红/灰）
   │  ├─ LagTag.vue           # 主从延迟标签（正常/告警/断开）
   │  ├─ ConnStringInput.vue  # 连接字符串 ↔ 结构化表单 双向输入
   │  ├─ MetricCard.vue       # 高亮指标卡（Yes 绿 / No 红 / 数值）
   │  ├─ CodeBlock.vue        # SQL / ini 代码块 + 一键复制
   │  ├─ ProjectSwitcher.vue  # 顶栏项目切换下拉（全局作用域）
   │  └─ ConfirmButton.vue
   └─ styles/
      ├─ variables.scss
      └─ index.scss
```

构建产物：`npm run build` 直接写入 `../src/SharpProxySQL.Api/wwwroot`（`emptyOutDir` 先清空），由 API 自托管；`npm run preview` 不含 `/api` 代理，联调请用 `dev`。

## 3. 路由与菜单

| 路由 | 菜单名 | 页面职责 |
| --- | --- | --- |
| `/login` | — | 登录（不套后台布局） |
| `/projects` | 项目管理 | 多项目列表：新增/编辑/启停/删除 |
| `/dashboard` | 仪表盘 | 当前项目的总览、监控图表 |
| `/connections` | 数据库连接 | 主/从实例连接的增删改查、连接测试 |
| `/replication-setup` | 复制引导向导 | 分步引导：ini 配置→建账号→主库坐标→从库配置→验证 |
| `/replication-accounts` | 复制账号 | 项目统一复制凭据：已有账号接入 / 新建账号 / 验证 |
| `/replication` | 复制监控 | SHOW SLAVE STATUS 高亮监控 + 故障转移配置 |
| `/routing` | 读写分离规则 | 路由策略与特殊 SQL 规则 |
| `/users` | 用户管理 | 代理连接账号、允许 IP |
| `/logs` | SQL 审计 | 查询日志、慢查询 |
| `/settings` | 系统设置 | 代理端口、日志级别、通知 |

- 布局：`AdminLayout` 左侧固定菜单（可折叠）+ 顶栏（项目切换器、面包屑、主题切换、用户下拉）。
- 守卫：无 token 访问受保护路由 → 重定向 `/login`；登录后跳 `/dashboard`。
- **项目作用域**：业务页均在"当前项目"上下文中工作（`project` store 读取 `localStorage` 中
  `currentProjectId`）。进入业务页时若当前项目为空 → 跳 `/projects` 提示先选择项目；
  例外：`/routing` 可不选项目进入（只读展示通用内置规则，其余区域空态引导，见 4.7）；
  页面内所有列表请求自动携带当前 `projectId` 查询参数。切换项目后当前页自动重新加载数据。
- 菜单顺序：仪表盘 / 项目管理 / 数据库连接 / 复制引导向导 / 复制账号 / 复制监控 / 读写分离规则 / 用户管理 / SQL 审计 / 系统设置。

## 3.1 多项目模型（关键约束）

- **一个项目 = 一套主从**：该项目下恰好 **1 个主库 + N 个从库**（N ≥ 0），再从库可随时增删。
  "主库唯一"由**数据库层部分唯一索引兜底**（见 5.1 `ux_conn_master`），应用层校验只是提示。
- **读写分离策略按项目一份**：`routing config` 归属项目，项目内所有连接/客户端共享。
- 故障转移配置同样归属项目（每个项目一套），**是否自动转移统一以 `FailoverConfigs.Mode` 为准**，
  读写分离策略表不再单独存这类开关（见 5.1，已移除 `RoutingConfigs.AutoFailover`）。
  `FailoverConfigs.AutoFailback/FailbackDelaySec` 独立控制旧主库回归后的自动切回，与 `Mode` 无关。
- **项目名 = 客户端连接串中的 `Database` = 代理路由键**：项目名是该项目下连接的 `Database` 默认值，
  **允许在连接级手动覆盖**（跨库场景；见 4.3 的黄色提示）。
- 不同项目之间的连接、复制关系、项目自定义路由规则/停用覆盖、日志**完全隔离**；内置路由规则定义全局共享（见 4.7）。
- 删除项目需前置校验：项目下无连接、无复制关系。
- 项目名一经创建**不可修改**；确需改名等同"新建项目 + 客户端改连接串"。
- **项目名大小写不敏感唯一**：`Aproject` 与 `aproject` 视为同一项目，禁止并存
  （Windows 上 MySQL 库名大小写不敏感，若 SQLite 按大小写敏感存则会"创建成功但代理路由不到"）。
  存储层用 `UNIQUE COLLATE NOCASE`，应用层校验与查重统一 `lower(name)` 比对（见 4.5、5.1）。
- **账号体系与隔离（安全设计）**：
  - **管理控制台登录账号**（`AdminUsers` 表）为**全局**账号，仅用于登录 Web 控制台，与代理连接账号完全无关；管理员可跨项目切换，无需重复登录。
  - **代理连接账号**（`Users` 表）**按项目隔离**：每个项目维护自己的一套代理连接账号，客户端连代理时连接串中的 `Uid/Pwd` 只在**所连项目**内校验，一个项目的账号泄露不影响其他项目。
  - **真实 MySQL 凭据**（`Connections.ConnectionString`）归属项目，仅管理员可见，客户端不可见。
  - 三者密码哈希算法不同、存储表不同、认证链路不同；任一泄露不会同时危及数据面与控制面。

## 3.2 连接路由语义（代理核心）

**错误码语义（与第 6 节统一，不再二选一）：**

| 场景 | 返回 | 说明 |
| --- | --- | --- |
| 新连接命中**已停用或不存在**的项目 | `ERROR 1049 (42000): Unknown database 'Aproject'` | 查不到 / `Enabled=0` 一律按"不存在"处理，不额外暴露停用状态 |
| 新连接未指定 `Database`（空库名） | `ERROR 1049 (42000): Unknown database ''` | 统一用 1049，**不自造错误号**，避免客户端驱动展示成乱码 |
| **已有连接**在项目被停用/删除后下一条 SQL | `ERROR 2013 (HY000): Lost connection to MySQL server during query` | 定死为 2013 并**断开连接**，不返回 1049 |
| 代理连接账号认证失败（账号不存在 / 密码错误 / 来源 IP 不在白名单） | `ERROR 1045 (28000): Access denied for user 'xxx'@'yyy'` | 统一 1045，不暴露"账号存在但 IP 不允许"；与 4.1 控制台登录的 401 体系分离 |

> 为什么新连接 1049、老连接 2013：1049 是客户端驱动会规整成"未知数据库"异常的稳态错误，
> 2013 是连接已失效时驱动能正确触发重连逻辑的错误。写死这两种语义，实现与测试不再二选一。

**代理认证语义（Uid/Pwd）**
客户端连代理时，连接串中的 `Uid/Pwd` 是**代理连接账号**（存 `Users` 表，由 4.8 用户管理维护），**不是**管理控制台登录账号，也**不是**真实 MySQL 的账号。
- 三套凭据独立：
  - 管理控制台登录账号 → `AdminUsers` 表（4.1 登录页使用，见 4.1）；
  - 代理连接账号 → `Users` 表（按项目隔离，仅在所属项目内有效）；
  - 真实 MySQL 凭据 → `Connections.ConnectionString`（代理路由时使用，客户端不可见）。
- 握手顺序：`Database` → 查 `Projects.Name` 得到命中项目（路由键）；`Uid/Pwd` → 在**命中项目下**查 `Users` 表（`WHERE ProjectId = 命中项目 Id AND Username = ?`）校验账号、`MysqlAuthString`、来源 IP 白名单。两者都通过才建立连接。**代理连接账号按项目隔离，不得全局查用户名。**
- `Users.AllowedIps` 为空表示不限制来源 IP；非空时按 `%` 通配匹配，不匹配返回 1045（不暴露"账号存在但 IP 不允许"）。
- 认证失败统一返回 `ERROR 1045 (28000): Access denied for user 'xxx'@'yyy'`（账号不存在、密码错误、来源 IP 不在白名单，一律 1045，**不暴露"账号存在但 IP 不允许"**）。
- 项目停用/不存在返回 1049；代理账号认证失败返回 1045。两者错误码不同，便于客户端区分"连错项目"与"账号密码错"。
- 管理控制台登录失败走 HTTP 401，与代理握手 1045 **完全分离**，见 4.1 与 6 节。

客户端 C# 连接的是**代理监听端口**，不是 MySQL 本机端口：

```csharp
// 客户端连接串：Database=Aproject 即项目名；Uid/Pwd 是代理连接账号（Users 表），不是真实 MySQL 账号
new MySqlConnection(
  "Server=127.0.0.1;Port=33060;Database=Aproject;Uid=bizuser;Pwd=******;");
```

代理握手 → 取 `Database` 查 `Projects.Name`（项目校验），并用 `Uid/Pwd` 校验 `Users`（代理账号校验）：

```
客户端 ──握手(Database=Aproject, Uid=bizuser, Pwd=***)──▶ SharpProxySQL :33060
                                      │
                                      ▼
                    查 Projects.Name（路由键）+ 校验 Users(ProjectId=命中项目, Uid/Pwd/IP)
                                      │
                     ┌────────────────┼────────────────┐
                     ▼                ▼                ▼
              项目命中+认证通过    项目未命中/停用    代理账号认证失败
                     │                │                │
                     ▼                ▼                ▼
              取主从连接表      返回 1049         返回 1045
              连真实 MySQL      断开              断开
              按策略读写分离
```

约定：
- `Database` 是**项目标识符本身**，不引入别名映射字段（一期）。
- 客户端未指定 `Database`（或连空库）→ **拒绝连接**，返回 1049，并附中文提示
  "请指定项目名作为 Database"。**MySQL 返回的 1049 消息中库名为空串，部分客户端展示不直观；
  代理日志中补充中文提示"未指定 Database（项目名）"，便于排查。**
  MySQL 协议里空库名建连本身不常见，客户端通常连库后立即 `USE db;`。
- 客户端连上后执行 `USE Aproject;` / `COM_INIT_DB` → 代理拦截，按同一项目路由规则切换，
  不切换项目。
- 项目被**停用或删除** → 新连接返回 1049；**已有连接**下一条 SQL 返回 2013 并断开（见上表）。
- 若将来需要"多个项目复用同一物理库"或"项目名 ≠ MySQL 库名"，再在项目表加
  `DatabaseAlias` 字段做二级映射，一期不做。

### 建项目流程
```
项目管理 → 新建项目 (名称=Aproject, 显示名, 启用)
   → 顶栏切换器选中 Aproject
   → 数据库连接：添加 1 个主库 + N 个从库（角色必填，Database 自动=Aproject）
   → 复制引导向导：本项目的主库体检 → 建账号 → 坐标 → 配从库 → 验证
   → 读写分离规则：为本项目配置一份策略
   → 故障转移配置：可选
```

## 4. 页面设计

### 4.1 登录页 `/login`
- 居中卡片：产品名 + 用户名/密码 + 登录按钮。
- 校验必填；失败用 ElMessage 提示；成功存 token 进 `auth` store。
- 登录校验 `AdminUsers` 表中 `Enabled=1` 的账号与 `PasswordHash`（bcrypt / argon2）；**与代理连接账号（`Users`）完全无关**，代理账号不能登录控制台。
- 登录失败统一返回 HTTP `401`，提示"账号或密码错误"（不区分账号不存在/密码错误，防枚举）；无权限或已停用同样 401，不额外提示。
- 登录成功后签发 JWT（`Authorization: Bearer <token>`），后续管理 API 均校验该 token。
- **默认凭据只在开发环境展示**：仅 `import.meta.env.DEV` 构建预填 `admin/admin123` 并显示提示条；生产构建不预填、不提示（生产首个管理员密码由后端随机生成并写入 `secrets/initial-admin.txt`，首次登录后自动删除）。
- 后端登录接口默认按 IP 限流（20 次/分钟），超限返回 HTTP 429；前端由统一拦截器提示，无需特殊处理。
- 控制台登录一期不做 IP 白名单与失败锁定，依赖部署层网络隔离与反向代理限流；若后续需要，再在 `AdminUsers` 增加 `AllowedIps` / `FailedCount` / `LockedUntil` 字段。

### 4.2 仪表盘 `/dashboard`
```
┌ 代理运行状态 ┐ ┌ 版本信息 ┐ ┌ 监听端口 ┐ ┌ 连接数 ┐
├──────────── QPS 趋势（近 30 分钟，ECharts 折线）────────────┤
├ 读写请求分布(饼图) ├ 代理连接账号 TOP5(表格) ├ 主从延迟一览(表格) ┤
```
- 状态卡片：运行中/已停止（StatusTag），一键启动/停止代理（二次确认）。
  **停止代理时现有客户端连接会收到 `ERROR 2013 (Lost connection)`（与 3.2、4.10 错误码语义一致），
  二次确认文案需提示"停止期间客户端连接将断开"。**
- QPS 趋势：`Total / Write / Read` 三条线，10s 轮询刷新。
- 读写分布饼图：写请求 → 主库占比，读请求 → 各从库占比。
- 代理连接账号 TOP5 表格：数据来自 `overview.topUsers`（按当前项目 `Users` 统计请求量/连接数）；无数据时显示空态“暂无代理连接账号”。

### 4.3 数据库连接 `/connections`（当前项目作用域）
> 对应功能 1：添加相关数据库链接，如
> `Server=localhost;Port=3306;Database=Aproject;Uid=root;Pwd=123456;`
> 其中 `Database=Aproject` 即**项目名**，随当前项目自动带出。

- 页面顶部提示条：`当前项目：Aproject`（来自 `ProjectSwitcher`，未选项目时页面显示空态引导）。
- 本页所有连接均归属当前项目，切换项目后列表随之切换；每个项目恰好 1 个主库 + N 个从库（见 3.1）。
- 顶部工具栏：角色筛选（全部/主库/从库）、搜索、"添加连接"按钮。
- 表格列：名称、Server:Port、Database、Uid、角色 Tag（主库/从库）、
  连接状态（StatusTag，随 15 秒自动探测刷新）、MySQL 版本、**平台**、最近测试时间、操作。
  - 平台列由连接测试/健康探测读取 `@@version_compile_os` 归一化后回写（Windows/Linux/macOS），
    未测试过显示 `—`；悬浮提示"复制配置片段与检查项按此平台生成"。复制向导 Step 2 依据它
    生成 my.ini / my.cnf 与对应重启命令。
- **旧主库待回归**：故障转移降级后的旧主库在名称旁显示黄色 `待回归` Tag，悬浮展示
  `rejoinMessage`（自动回归进度/阻塞原因）。此时编辑弹窗的"连接启用"开关置灰并提示
  "旧主库回归中，追平后自动启用"；后端也会拒绝直接置 `enabled=true`（业务码 40900）。
  回归完成后 `待回归` Tag 消失、连接自动启用（见后端 14.9）。
- **旧主库待切回**：回归完成后若该连接仍为 `failbackPending=true`，名称旁显示绿色
  `待切回` Tag（与 `待回归` 互斥，`pendingRejoin` 优先），表示已追平、等待稳定窗口后
  自动交还主库角色（见后端 14.10）；切回成功后 Tag 消失。
- **一键退役旧主库**（服务器到期 / 换机迁移等不再回接的场景）：
  - 带 `待回归` / `待切回` 标记的行在操作列多出「退役」，点击后用 `ElMessageBox.prompt`
    要求**输入连接名称确认**（与手动提升同一高危确认方式），文案说明会删除连接、复制链路、
    读写权重与故障转移候选，且后台不再对它自动回归 / 自动切回。
  - 成功后 `ElMessage.success` 提示已退役；若后端返回 `warning`（退役后已无候选从库），
    追加 `ElMessage.warning` 提醒自动故障转移不会触发。
  - 退役**不可逆**；机器若恢复上线只能重新添加连接并重建复制（见后端 14.11）。
- **连接状态自动刷新**：页面每 15 秒静默重新拉取一次连接列表（页签隐藏、弹窗打开、
  首次加载中时跳过；不弹提示、不打断编辑），因此 MySQL 实例宕机或恢复后，
  `连接状态` / `最近测试` / `MySQL 版本` 会在一个探测周期内自动变化，无需手动点"测试"。
  周期与后端 `ConnectionHealthService` 的 15 秒探测对齐；手动"测试"仍会立即就地更新该行。
- 统计条：`主库 1/1　从库 3　连接正常 3`，并注明"连接状态每 15 秒自动检测"
  （主库仅允许一个，新增第二个主库时按钮禁用并提示）。
- 添加/编辑弹窗 —— **双模式输入（ConnStringInput 组件）**：
  - 模式一「结构化表单」：Server、Port（默认 3306）、
    **Database 输入框默认带出当前项目名**（可手动覆盖）、Uid、Pwd、
    字符集（默认 utf8mb4）；**实时在下方生成连接字符串预览**。
  - 模式二「连接字符串」：textarea 粘贴
    `Server=localhost;Port=3306;Database=Aproject;Uid=root;Pwd=123456;`
    **实时解析回填结构化字段**（键名不区分大小写，支持 SslMode/CharSet 等扩展键）。
    解析出的 `Database` 与当前项目不一致时给出黄色提示（**与 3.1 措辞一致**）：
    **"项目名是代理路由键；此连接的 Database 已覆盖为 Aproject，将与当前项目 Bproject
    不一致。仅跨库场景使用，请确认。"**，仍允许保存（跨库场景）。
  - 密码输入框带显示/隐藏切换。
  - **测试连接约束**：新建连接，或修改了连接串字段（Server/Port/Database/Uid/Pwd）后，
    必须**先测试连接成功**才能保存；仅修改名称/备注/权重/最大连接数等非连接字段时，
    可直接保存，无需重新测试。
- 测试连接：`POST /api/projects/{projectId}/connections/test` → 成功显示
  `延迟 xx ms · MySQL 8.0.xx · Windows/Linux`，失败显示具体错误（网络不通/账号密码错误/库不存在）。
- **测试票据与表单内容强绑定**：测试成功后，连接串任一字段变化（含弹窗失焦触发的 `@change`）都会作废票据；测试请求在途时修改字段，回包会比对“发起测试时的连接串”，不一致直接丢弃，避免把旧地址的“测试通过”当成新表单的通行证。关闭弹窗同样作废在途测试。
- 保存后写入本地 SQLite 并绑定 `projectId`，供复制向导和代理读写分离复用。
- **角色（`role`）**：新增时必选（主库/从库）。编辑时角色字段置灰不可改——需要互换角色，
  请删除后重建；若确需变更，二次确认弹窗提示"变更角色将清除该项目相关复制关系"，
  由后端**仅清理复制关系（按 `ReplicationLinks → ReplicationRelations` 顺序），
  保留 `RoutingWeights`、`FailoverCandidates`**（权重与候选可继续沿用），再调整角色
  （一期只做置灰 + 提示，不开放变更）。
- **删除连接（含删除主库）的清理顺序**：删除任一连接前，先清理 `RoutingWeights`、
  `FailoverCandidates` 中引用该连接的记录；若为从库，再清理 `ReplicationLinks` 中对应记录；
  若为主库，再按 `ReplicationLinks → ReplicationRelations` 顺序清理后，最后删除 `Connections`。
  全部清理在**事务**中完成，失败回滚并返回业务错误，**不允许静默级联**。
  删除主库时弹窗红色警示"删除主库将终止该项目所有从库复制"，二次确认后执行上述清理。

### 4.4 主从复制引导向导 `/replication-setup`（核心页面，按项目）
> 对应功能 2：引导主从复制全流程。使用 `el-steps`，5 步向导，每步可回退。
> 整个向导上下文 = **当前项目**，读写分离策略也归属该项目。

> **已有复制关系时新增从库**：向导同一时间只维护“当前项目的主库 + 从库集合”。
> 再次进入向导（项目已存在复制关系）时按**新一轮会话**处理，不恢复上一次已完成的状态：
> 页面顶部展示“当前项目已存在复制关系”提示（主库、模式、已有从库数），并自动选中关系中的主库；
> Step 4 的从库下拉对已关联从库追加「已配置」标注。重配已有从库或新增从库都在同一关系下 upsert
> `ReplicationLinks`，不影响其他从库（后端 12.5）。
> 复制账号已存在且无需改密时，Step 2 自动探测后可直接「使用已有账号，跳过创建」，不执行任何 SQL；
> 只有不知道原密码时才勾选「重置该账号密码（ALTER USER）」后再执行，
> 否则 Step 4 的 `CHANGE MASTER` 会因密码不匹配持续报 1045。

> **GTID 策略（方案 A，一期即支持）**：Step 1 体检检测 `gtid_mode`，
> 若 `ON` 则整条向导走 **GTID 分支**——Step 3 展示 `@@GLOBAL.gtid_executed` 首尾坐标，
> Step 4 的 `CHANGE MASTER TO` 用 `MASTER_AUTO_POSITION=1` 代替 File/Position；
> 若 `OFF` 走 file+position 分支。文档中标注 [GTID] / [FILE] 的条目按模式二选一展示。

**Step 1 选择主从并体检**
- 下拉列出**当前项目**下角色为主库的连接（或按钮跳转 `/connections` 新增）；若无主库连接，
  显示提示"请先在数据库连接中添加主库"。
- **同一屏选定目标从库**（`role=slave` 的连接），把"本次要配的主从配对"提前到第一步确定：
  - 待回归（`pendingRejoin`）/ 待切回（`failbackPending`）的原主库**禁选**，选项追加
    「待回归」「待切回」后缀，并以黄色提示说明这些节点由后台自动回归 / 自动切回接管；
    已有关联的从库追加「已配置」后缀（状态后缀优先于「已配置」）。
  - 无可用从库时给出黄色提示与「去添加从库」入口：全部从库都被接管时文案说明需先新增从库，
    一个从库都没有时提示向导必须明确目标从库。
  - 主从都选中后展示配对摘要（`主库名 → 从库名` 与两侧 `server_id`）。
  - **`server_id` 冲突在 Step 1 即标红并锁住「下一步」**，不必等到 Step 4 执行前才拦截。
  - 从库选择写入会话 `slaveConnectionId`（随快照持久化），Step 4 默认带出该从库，仍可更换；
    更换会清空 Step 4 的「已配置」标记与执行结果，要求重新执行。
  - 「下一步」放行条件：体检结果存在 **且** 主库、从库均已选 **且** 无 `server_id` 冲突。
- 点「开始检查」→ 后端执行 `SHOW VARIABLES`，返回检查清单卡片：
  - `log_bin = ON` ✓/✗（**强校验**：`OFF` 时 Step 2 标红并要求先开启）
  - `server_id` **已设置且非 0** ✓/✗（**单机检查无法判断全局唯一**，措辞如此，不写"唯一"）
  - `binlog_format = ROW` ✓/✗（**强校验**：非 `ROW` 标红，Step 2 强提示）
  - `gtid_mode = ON/OFF`（决定走 [GTID] 还是 [FILE] 分支；[GTID] 模式**记录当前
    `gtid_executed` 作为复制起点**，**不要求非空**——空库的 `gtid_executed` 本来就可能为空；
    仅当后续 Step 4 需要 `MASTER_AUTO_POSITION=1` 且起点为空时给出提示说明）
  - 版本 ≥ 5.7 ✓　连接可用 ✓
  - **平台**（来自 `@@version_compile_os`，Windows/Linux/macOS）与
    **`lower_case_table_names`**（Windows 默认 1、Linux 默认 0）：
    后者仅展示并提示"所有节点必须一致"，不一致的跨平台主从在 Step 4 告警（非阻断）。

**Step 2 修复主库配置 + 创建复制账号**
- 检查未通过项 → 展示需要追加的 **配置文件片段**（CodeBlock 组件，一键复制），
  **区分主库/从库**，并按连接平台显示文件名（Windows `my.ini`、Linux/macOS `my.cnf`
  与对应重启命令）。**两段片段都按"可被提升为新主库"的标准给全**：
  故障转移会把从库提升为主库，因此从库同样必须开 `log_bin`、`binlog_format=ROW`、
  `binlog_row_image=FULL` 并允许复制线程回放后的写入；
  `read_only` 只是运行期防误写，**不能写进配置文件当成永久设置**（提升后需要可写）。
  - 主库片段（Windows my.ini 示例）：
    ```ini
    [mysqld]
    server_id=1
    log_bin=mysql-bin
    binlog_format=ROW
    binlog_row_image=FULL
    log_replica_updates=ON
    relay_log=mysql-relay-bin
    relay_log_recovery=ON
    # MySQL 5.7 用 log_slave_updates=ON
    # GTID 项目追加:
    # gtid_mode=ON
    # enforce_gtid_consistency=ON
    # 跨平台注意：所有节点 lower_case_table_names 必须一致
    ```
  - 从库片段（`server_id` 需与主库及**其他从库**不同，建议从 2 开始递增）：
    结构与主库相同，`server_id=2`，末尾含 `read_only=ON`（防止误写），并附注释说明：
    **该从库被提升为新主库时，后端会在运行期执行
    `SET GLOBAL super_read_only=OFF; SET GLOBAL read_only=OFF`，但这些设置不持久化——
    请在被提升后把该行改为 `OFF` 或删除，否则 MySQL 重启后新主库会再次变为只读。**
    故障转移提升步骤会复核两层只读确为 0。
  - **为什么统一用下划线**：Windows 与 Linux 的选项文件都接受 `server_id` / `server-id`，
    但 SQL 中只能写 `@@server_id`；片段统一用下划线避免"Windows 必须用 server_id"的误解。
    平台差异只体现在文件名、安装路径与重启命令（Windows `net stop mysql && net start mysql`，
    Linux `systemctl restart mysqld`）。
  提示："修改后需重启 MySQL 服务，然后点『重新检查』"。
- **GTID / FILE 与平台联动片段**：`GET .../wizard/ini-snippet`，query 参数为
  `role`（`master` / `slave`）、`gtid`（`true` / `false`）与 `platform`
  （取连接测试回写的平台值，未知时后端返回通用片段）；
  Step 2 **固定提供「FILE 模式」与「GTID 模式（支持自动回归）」两个可切换的片段页签**，
  默认选中体检得到的模式（`gtid_mode=ON` → GTID，`OFF` → FILE），用户可手动切换查看另一套。
  - **FILE 页签**：不输出 `gtid_mode/enforce_gtid_consistency`，页面上以黄色提示明确
    **“FILE 模式不支持故障转移后的自动回归 / 自动切回”**，并说明如需自动化应改用 GTID 片段。
  - **GTID 页签**：输出 `gtid_mode=ON`、`enforce_gtid_consistency=ON`，页面上以绿色提示说明
    “这是旧主库自动回归、追平后自动切回的前提（需已保存项目统一复制凭据）”。
  避免 GTID 项目拿到不含 GTID 的片段、或 FILE 项目被写入 GTID 配置。
  响应为 `{ role, fileName, content }`，页面用 `fileName` 渲染标题（master my.ini / slave my.cnf）。
**服务端二次校验（Step 1 体检）**：一次 `SHOW VARIABLES` 后由后端判定，返回 `issues[]`：

| 变量 | 判定 | 提示要点 |
| --- | --- | --- |
| `log_bin` | 必须 `ON` | 必须修复 |
| `server_id` | 必须非 0 | 必须修复；单机无法判断全局唯一 |
| `binlog_format` | 必须 `ROW` | 必须修复，否则数据不一致 |
| `binlog_row_image` | 必须 `FULL` | 部分行变更无法完整复制 |
| `log_replica_updates`（5.7 `log_slave_updates`） | 必须 `ON` | 降级为从库后应用的事务不写 binlog，再次提升会断链 |
| `gtid_mode` | 建议 `ON` | `OFF` 时提示只能走 FILE 模式、故障转移后自动回归不可用 |
| `enforce_gtid_consistency` | `gtid_mode=ON` 时建议 `ON` | 两者必须同时开启 |
| `version` | ≥ 5.7 且非 MariaDB | 不满足直接提示 |

前端把这批 `issues` **统一以黄色警示列表展示**（不阻断进入 Step 2），
文案为"发现 N 项需要处理，请进入 Step 2 修复"；其中前三项属于必须修复项。
`relay_log_recovery` 只出现在 Step 2 片段中，**不做体检**（主库默认未配 relay log，检查会产生噪音）。
**Step 2 片段与诊断清单必须同源**，避免"片段说一套、体检说另一套"。
- 若 `binlog_format` 非 `ROW`，额外强提示（红色警示）：
  **"binlog_format 非 ROW 会导致复制数据不一致，请务必改为 ROW 后重启 MySQL。"**
- 检查通过 → 「复制账号」表单：账号（默认 repl）、密码、允许来源 Host（默认 `%`）。
  进入 Step 2（或修改账号/Host 后 300ms 防抖）先调用 `POST .../wizard/check-account` 只读探测：
  - **账号已存在** → 绿色提示"主库已存在该复制账号，无需重复创建"，并提供
    「使用已有账号，跳过创建」：**不执行任何 SQL**，直接标记该步完成；密码留到 Step 4
    使用已有账号的**原密码**。此时 SQL 预览只展示 `GRANT`（不再展示 `CREATE USER`），密码可留空。
  - **账号不存在** → 正常创建，密码必填。
  - **探测失败**（`checked=false`，如无 `mysql` 库读取权限，常见 MySQL 1142）→ 黄色提示原因，
    降级为手动创建：密码必填，后端用 `CREATE USER IF NOT EXISTS` + `GRANT` 幂等处理，
    账号已存在时只补授权、不改原密码；前端按钮与确认框使用“创建或补齐授权”文案。
  展示将执行的 SQL 预览（**密码打星**）→ 勾选"我确认在主库执行" → 执行 → 成功打勾进入下一步。
  账号已存在但需要补授权时按钮为「补齐授权」，密码可留空，后端只执行 `GRANT`。
- **「测试密码」按钮（新增，直接解决 1045）**：表单旁提供只读测试
  `POST .../replication/account/test`，body 为 `{ connectionId, user, host, password }`
  （Step 2 尚未落库，必须显式传主库连接与账号；密码留空则验证已保存密文）。
  后端用该账号**实际登录主库**，返回 `{ ok, matchedHost, error }`：
  - 成功 → 绿色提示"已用该账号实际登录主库，命中 Host：`xxx`"。
    **必须展示命中的 Host**——这是排查 `repl@localhost` 覆盖 `repl@%` 的关键证据；
  - 失败 → 红色提示原始错误，并引导"勾选『重置该账号密码』后重新执行"：
    有 `mysql.user` 读取权限时后端按用户名重置全部 Host（含 localhost）；
    无权限（1142）时只重置表单 Host，提示文案必须同步说明该限制。
  - 该按钮**不执行任何变更 SQL**，可反复点击；修改密码输入框会清空上一次结果。
- **统一复制账号（项目级，定死）**：一个项目只维护**一套**仅供复制使用的凭据
  （`ReplicationRelations.SyncAccount / SyncHost / SyncPasswordCipher`），
  Step 2 建号、Step 4 `CHANGE MASTER`、故障转移后重指向其他从库、旧主库自动回归
  **全部复用这一套**，不再为每个从库单独记密码。Step 2 进入时调用
  `GET .../replication/account` 读取已保存账号（只返回 `user/host/hasPassword`，
  **永不回显密码**）；已有密文时 Step 4 可留空自动复用。
- **密码重置（已有复制关系场景）**：表单下方提供「重置该账号密码（ALTER USER）」勾选项，
  默认不勾选。勾选后请求带 `resetPassword=true`，按钮文案变为「重置密码并补齐授权」。
  后端对已存在账号执行 `ALTER USER` 时**按用户名枚举 `mysql.user` 中该用户的全部 Host
  并逐个重置**（`%`、`localhost` 及任何历史 Host），而不是只改表单里的 Host——
  这正是 `Last_IO_Errno 1045 ... 'repl'@'localhost' (using password: YES)` 的根因：
  同用户名下 `localhost` 比 `%` 更具体，客户端从本机连主库时命中的是旧密码的 `localhost` 账号。
  若管理账号无权读取 `mysql.user`（1142），只能重置表单中的 Host；页面必须在重置提示与
  成功消息中明确该限制，不能宣称“已重置全部 Host”。
  页面必须同时警示：**使用该账号的已有从库在重连时会认证失败（1045），需同步更新其
  `CHANGE MASTER` 密码；不希望影响已有从库时应改用新的复制账号名**。未勾选且账号已存在时，
  密码不发生变更，前端提示"密码未变更"，Step 4 必须输入该账号的**现有密码**（或复用已保存密文）。
- **输入密码何时算“已保存”**：后端只在「显式重置」或「用该密码实际登录主库验证通过」时才加密落库；
  前端据此决定是否把输入值留在向导内存——仅补授权且未验证时立即清空内存密码，
  否则 Step 4 会拿一个未经证实的密码去 `CHANGE MASTER`，表现为持续 1045。
- **SQL 预览的认证插件**按 Step 1 体检到的版本切换：MySQL 8.0+ 展示 `caching_sha2_password`，
  5.7 展示 `mysql_native_password`，与后端实际执行保持一致（预览仍一律打星）。
- **账号探测竞态**：`check-account` 请求带序号，账号/Host/主库改动后旧回包直接丢弃，
  避免“已存在/不存在”的旧结论覆盖当前输入。
- **复制账号密码安全与生命周期（贯穿全向导，定死）**：
  - 复制账号密码**只存于前端内存的当前向导会话**，**禁止写入 `localStorage`**；
    向导 `wizard` store 持久化为快照时必须**显式排除密码字段**。
  - 后端审计日志、接口返回体、SQL 预览中密码一律打星 `******`，不落明文。
  - **唯一例外是项目级统一凭据的持久化**：执行成功后的密码用 AES-GCM 加密后写入
    `ReplicationRelations.SyncPasswordCipher`，**仅**用于故障转移后自动重指向从库与旧主库
    自动回归（设计 14.6/14.9）；接口只返回 `hasPassword: true/false`，密文不出网、不进日志、
    不写前端存储。
  - **密码生命周期**：Step 2 建账号成功后，密码**保留在向导内存会话中**；
    Step 4 **默认自动复用该密码，不重复输入**。刷新页面后内存密码丢失，
    Step 4 可**留空复用后端已保存的加密凭据**（`hasPassword=true` 时提示"留空则复用已保存的统一凭据"）；
    仅当项目尚无保存凭据时才要求**重新输入一次**。密码始终不回显、不写日志。

**Step 3 获取主库坐标（含"存量数据"分支）**
- 进入本步先做**分支选择**：「主库为空库」或「主库已有数据」（radio 卡）。
  **该选择写入向导 `wizard` store（非密码字段）**，刷新恢复时保持原分支，
  并提示："检测到您上次选择了存量数据迁移，请确认是否已完成全量同步。"（见 6 节）
- **分支 A：主库为空库** → 直接取坐标：
  - [FILE] 后端执行 `SHOW MASTER STATUS` → 两个**蓝色高亮指标卡**：
    `File` / `Position`，附带 `Binlog_Do_DB / Binlog_Ignore_DB`；每值带复制按钮。
  - [GTID] 展示 `@@GLOBAL.gtid_executed` 坐标，`File/Position` 卡替换为 GTID 起点卡。
- **分支 B：主库已有数据** → 展示引导卡片（**仅引导，不自动迁移**）：
  1. 备份（**推荐逻辑备份，无需全局读锁**；`--single-transaction` 已保证一致性快照）：
     - [FILE]
       ```bash
       mysqldump -u root -p --single-transaction --master-data=2 --all-databases > backup.sql
       ```
     - [GTID]（**必须带 `--set-gtid-purged=ON`**，否则从库 `MASTER_AUTO_POSITION=1`
       无法对齐 GTID set）
       ```bash
       mysqldump -u root -p --single-transaction --set-gtid-purged=ON --all-databases > backup.sql
       ```
     > 逻辑备份用 `--single-transaction` 即可，**不要额外加 `FLUSH TABLES WITH READ LOCK`**；
     > 仅 **xtrabackup 物理备份**场景才需要全局读锁（`FTWRL`），届时按 xtrabackup 文档执行。
  2. 执行 `SHOW MASTER STATUS` 记录坐标（[FILE]）或 `gtid_executed`（[GTID]）
  3. 在**从库**恢复备份：`mysql -u root -p < backup.sql`
  - 明确文案：**"本向导不自动执行存量数据迁移，请先用上述备份工具完成全量同步，
    再回到本步骤取坐标。"**
  - **主库无需停写**：`--single-transaction` 已保证一致性快照，从库恢复快照后，
    复制会从快照坐标开始追平，期间主库可正常读写。
  - 展示「我已按上述步骤完成全量同步」勾选 → 解锁"下一步"。

**Step 4 配置从库**
- **目标从库来自 Step 1**：本步下拉默认带出 Step 1 选定的从库，仍可在此更换；更换会清空
  「已配置」标记、配置动画与验证结果，必须重新执行 `CHANGE MASTER`。
- **待回归 / 待切回的原主库不可选**：故障转移降级后，旧主库由后台回归巡检（14.9）与切回巡检（14.10）接管。
  下拉中这类连接按 `pendingRejoin` / `failbackPending` 置灰（标签后缀「待回归」「待切回」），
  并在本步顶部展示 warning alert 说明原因；若当前项目只有这类从库，显示"当前没有可配置的从库"空态。
  后端 `wizard/configure-slave` 同样拒绝（业务码 40900），避免绕过前端破坏自动回归 / 切回的标记链路。
- 下拉选择**当前项目**下的从库连接；选定后**先校验从库 `server_id`**：
  后端读取从库 `server_id` 与主库比对，**相同则阻止进入下一步**并精准提示（响应结构见 API 草案，
  `reason: 'server_id_conflict'`），要求先在从库配置文件（my.ini / my.cnf）把 `server_id` 改为与主库不同
  （Step 2 从库片段建议从 2 递增）后重启。
- 绑定后在后端写入复制关系（`Project.Id` = 当前项目）。
- 后端生成脚本预览（坐标自动带入上一步结果）：
  - [FILE]
    ```sql
    STOP SLAVE;
    CHANGE MASTER TO
      MASTER_HOST='192.168.1.10',
      MASTER_PORT=3306,
      MASTER_USER='repl',
      MASTER_PASSWORD='******',
      MASTER_LOG_FILE='mysql-bin.000003',
      MASTER_LOG_POS=1234;
    START SLAVE;
    ```
  - [GTID]
    ```sql
    STOP SLAVE;
    CHANGE MASTER TO
      MASTER_HOST='192.168.1.10',
      MASTER_PORT=3306,
      MASTER_USER='repl',
      MASTER_PASSWORD='******',
      MASTER_AUTO_POSITION=1;
    START SLAVE;
    ```
  - **密码（三级回退，按顺序）**：
    1. 向导会话仍在 → 自动复用 Step 2 输入的密码，不重复输入；
    2. 页面已刷新、内存密码为空，但项目已有加密凭据（`savedAccountHasPassword=true`）→
       密码框留空即可，后端解密复用；输入框占位文案"留空则复用已保存的统一凭据"；
    3. 以上都没有 → 必须在此步输入一次密码。
    SQL 预览中密码一律打星。后端不回显、不写日志；执行成功后把密码 AES-GCM 加密写入
    `ReplicationRelations.SyncPasswordCipher`，供后续故障转移/自动回归复用（设计 14.6/14.9）。
  - **执行结果提示**：`POST .../wizard/configure-slave` 成功返回 `warnings[]` 时，
    页面按顺序以 `el-alert type="warning"` 展示，**不阻断**"下一步"，但必须展示，
    避免用户带着隐患继续。后端实际产生的 warning：
    从库 `log_bin=OFF`（提升后无法为其他从库提供 binlog）、从库 `log_replica_updates=OFF`
    （提升后无法级联复制）、主从 `lower_case_table_names` 不一致（Windows 默认 1、Linux 默认 0，
    跨平台复制可能因表名大小写解析不同而中断，需重新初始化实例才能统一）、
    以及"复制凭据从控制台主机验证失败：…"（控制台来源 Host 与从库不同时会误报，
    以从库 IO 线程错误为准）。`server_id` 相同属于**阻断错误**（`reason: 'server_id_conflict'`），
    从库 `gtid_mode` 与主库不一致也阻断（`reason: 'slave_gtid_off'`），都不在 `warnings` 中。
- 确认执行 → 进度步骤条（**STOP SLAVE（清除旧复制）→ CHANGE MASTER → START SLAVE → 完成**）。
- **幂等与重入**：Step 2 建账号、Step 4 配置从库等"会改变主/从状态"的动作，
  后端返回**幂等标记/执行记录**（如 `replAccountExists`、`slaveConfigured`）；
  前端恢复会话时按标记展示"该步已完成，可跳过 / 重新执行"；
  **Step 4/Step 5 重新执行前必须先 `STOP SLAVE`**，避免重复执行报错。

**Step 5 验证（自动查询 SHOW SLAVE STATUS 并高亮，追平判定）**
- 进入本步后**自动每 3 秒调用一次** `GET /api/projects/{projectId}/replication/wizard/slave-status?connectionId=`（最多 10 次，可手动刷新）。
  计数按**尝试次数**累加：从库持续不可达导致请求全部失败时也会在 10 次后停止轮询，不会无限请求；手动刷新会清零重新计数。
- 三个高亮指标卡（MetricCard，Yes→绿 / No→红 / 数值型按阈值变色）：
  | 指标 | 显示 | 颜色规则 |
  | --- | --- | --- |
  | Slave_IO_Running | Yes / No | Yes 绿，No 红 |
  | Slave_SQL_Running | Yes / No | Yes 绿，No 红 |
  | Seconds_Behind_Master | 延迟秒数 | [FILE] 0 绿，>阈值 黄，NULL 红；**[GTID] 模式不按此列判色，仅展示数值（判定以 GTID set 比对为准，见下方判定逻辑）** |
  | Retrieved_Gtid_Set | GTID 集合 | 仅 [GTID] 显示，与 Executed_Gtid_Set 比对 |
  | Executed_Gtid_Set | GTID 集合 | 仅 [GTID] 显示，与 Retrieved_Gtid_Set 比对 |

- **判定逻辑（线程 Yes 仅代表启动，不代表追平；区分 [FILE] / [GTID] 两种追平判据）**：
  - **两线程均 `Yes`** → 判"是否追平"：
    - **[FILE] 模式**：`Seconds_Behind_Master` 为 `0`（或 ≤ 阈值）→ 已追平；
      超阈值 → 未追平（正在追平）。
    - **[GTID] 模式**：**直接使用后端 `gtidAligned`**（与故障转移共用 `GtidSet.IsCaughtUp`，
      前端不再自行做字符串相等比对）：
      - `Retrieved_Gtid_Set` 为空：`Executed_Gtid_Set` 非空 → 已追平（当前无待应用事务）；
        两者都空 → 未追平（从库尚无数据，保守判定）；
      - `Retrieved_Gtid_Set` 非空：`Executed_Gtid_Set` 完整覆盖其全部区间 → 已追平，否则未追平。
      `Seconds_Behind_Master` 仅作辅助展示。GTID + 多线程复制（MTS）下
      `Seconds_Behind_Master` 可能为 `NULL` 或不准确——**`NULL` 不直接判红**，
      此时以 `gtidAligned` 判定追平。
  - 已追平（[FILE] `Seconds_Behind_Master=0/≤阈值`，或 [GTID] set 已对齐）→ 绿色
    `el-alert type="success"`：**「✓ 配置成功！主从已启动且追平」**，显示"完成"按钮
    （写入复制关系存 SQLite，`Status='ok'`）。
  - 两线程均 `Yes` **但未追平**（[FILE] 延迟超阈值，或 [GTID] set 未对齐）→ 黄色
    `el-alert type="warning"`：**「复制已启动，正在追平数据（[FILE] 延迟 xx s /
    [GTID] GTID set 尚未对齐）」**；仍允许点"完成"（写 `Status='ok'`），
    监控页持续用 LagTag 黄色展示"正在追平"直到追平。
  - 任一线程非 Yes → 红色错误信息区域：
    - 展示 `Last_IO_Errno / Last_IO_Error`、`Last_SQL_Errno / Last_SQL_Error` 原文；
    - 附常见修复建议映射表（server_id 冲突 / 防火墙未放通 3306 / 复制账号权限不足 /
      主库坐标失效 → 重新执行 Step 3）；
    - 提供「回到上一步」「重新验证」按钮。

> **说明**：`catching-up` 属于**运行时追平状态**，由监控接口/`LagTag` 实时表达，
> **不写入 `ReplicationRelations.Status`**——关系表 `Status` 只表达"关系是否建立完成"
> （pending/ok/error，见 5.1）。这样 Step 5 的"完成"即写 `Status='ok'`，
> 追平与否由监控页实时黄色/绿色高亮呈现（见 4.6）。**4.4 Step 5 与 4.6 的"正在追平"判定
> 均以实时接口驱动（`GET /replication/status` 返回的 `secondsBehindMaster` / GTID set 比对结果），
> 不依赖 `ReplicationRelations.Status`（后者 `Status='ok'` 仅表示关系已建立）。**

### 4.5 项目管理 `/projects`
- 卡片/表格展示所有项目：项目名（= 数据库名）、显示名、主库地址、从库数量、
  复制状态（正常/异常，由各从库 IO+SQL 综合得出）、读写分离状态（已配置/未配置）、
  启用开关、操作（进入 / 编辑 / 删除）。
- 「新建项目」弹窗：**项目名**（即客户端连接串里的 `Database`，必填，唯一），
  校验规则：
  - 符合 MySQL 库名标识符：≤64 字符、字母数字下划线。**"不以数字开头"是产品约束**（方便作为
    客户端 `Database` 值直接使用），MySQL 本身允许数字开头（需反引号），故特别注明此为产品约束。
  - **唯一性大小写不敏感**：项目名输入**防抖 300ms**，且**仅在本地格式校验通过后才请求**
    `POST /api/projects/check-name`（格式不合法直接本地拦截，不发请求）；
    后端按 `lower(name)` 查重，弹窗内实时显示校验提示
    **"项目名唯一且大小写不敏感（Aproject 与 aproject 视为重复）；创建后不可修改。"**
    > check-name 为**实时查重参考**，并发下不保证绝对唯一；**最终以保存时
    > `Projects.Name` 的 `UNIQUE COLLATE NOCASE` 约束为准**，冲突返回业务错误
    > "项目名已存在（大小写不敏感）"。
  - 字段：项目名、显示名、备注、启用开关。
  - 项目名创建后不可修改（编辑弹窗中置灰 + 提示"改名请新建项目并调整客户端连接串"）。
- 「进入」= 设为当前项目并跳 `/dashboard`（等效于顶栏切换器选择）。
- 删除需二次确认；项目下存在**连接、复制关系或代理账号**时拒绝并提示“请先清理该项目的数据库连接、复制关系与代理连接账号；代理账号可前往『用户管理』页面删除后重试”。
- 空态：首次使用引导"新建第一个项目 → 添加主从连接 → 运行复制向导"。

### 4.6 复制监控 `/replication`（当前项目，含故障转移配置 Tab）
- 页面顶部展示当前项目名 + 主库地址（来自该项目的复制关系）。
- Tab 一「实时监控」：
  - 顶部主库卡片：地址、当前 Binlog File/Position、**主库健康状态**。
    当 `FailoverConfigs.MasterHealthEnabled=0` 时，**不展示健康探活结果，仅展示 Binlog 位点**；
    `=1` 时才按 `MasterHealthIntervalSec` 轮询并展示"可执行 `SELECT 1` / `read_only` 是否 `OFF`"。
  - 从库卡片网格：IO 线程、SQL 线程（MetricCard 高亮 Yes/No）、
    `Seconds_Behind_Master`（LagTag：正常 <阈值 / 告警 / 断开）、
    **GTID set 是否对齐（[GTID] 项目）**，追平中→黄色 LagTag"正在追平"、最近检查时间。
    监控页"正在追平"黄色 LagTag 由 `GET /replication/status` 实时返回的
    `secondsBehindMaster` / GTID set 比对结果驱动，**不依赖 `ReplicationRelations.Status`**
    （后者 `Status='ok'` 仅表示关系已建立）。
  - 从库卡片操作：**「重启复制线程」**（`STOP SLAVE; START SLAVE;`，二次确认）——
    复用 Step 5 的错误码 → 修复建议映射表。**「重启复制线程」在 [FILE] 与 [GTID] 模式下均可使用。**
    可选**「跳过中继错误」**（`SET GLOBAL sql_slave_skip_counter=1; START SLAVE;`，
    二次确认并红色提示"会跳过快照一致性，仅临时绕过"）。**「跳过中继错误」仅在 [FILE] 模式可用；
    GTID 模式下 `sql_slave_skip_counter` 无效，请勿使用此按钮（需用 `SET GTID_NEXT` 等专用手段）。
    前端在 [GTID] 项目下禁用「跳过中继错误」按钮并提示原因，不影响「重启复制线程」。**
  - 告警阈值设置（默认 5s）+ 操作：手动刷新、单从库重新检查。
- Tab 二「故障转移配置」（对应功能 3）：
  - 转移模式（radio）：手动（推荐）/ 自动（**统一以本配置 `Mode` 为准**，见 5.1 已移除 `RoutingConfigs.AutoFailover`）。
  - 自动模式参数：健康检测间隔（秒，默认 3）、连续失败次数阈值（默认 2）、
    `Seconds_Behind_Master` 超限视为不可用（switch）。后端探测使用 2s 短超时，检查失败后 1s 即复测，
    因此前端看到的健康状态切换通常在数秒内完成。
  - **提升判据参数**（与后端 14.3/14.7 对齐）：允许的最大延迟 `promoteMaxLagSec`（默认 0，范围 0–86400）、
    追平等待上限 `promoteCatchUpTimeoutSec`（默认 10s，范围 1–600）、
    自动转移失败冷却 `autoFailoverCooldownSec`（默认 60s，范围 0–86400，0 表示不冷却）。
  - **配置加载失败保护**：`GET /failover/config` 失败时展示错误提示并禁用保存按钮，
    避免把表单默认值写回覆盖库中已有配置。
  - **阈值输入不被覆盖**：监控页每 10 秒刷新状态时，若用户正在编辑延迟阈值（`dirty` 标记），
    刷新只更新状态、不回写输入框；保存成功后清除 dirty 并以服务端值为准。
  - **提升结果区分成功/失败**：任务轮询以 `data.success` 为准——成功才提示成功并进入退役引导；
    失败展示后端 `message`，仍刷新状态与连接列表，绝不把失败任务当成“已完成”。
  - **自动切回**（`autoFailback`，默认开）+ **切回等待时间**（`failbackDelaySec`，默认 120，
    范围 0–86400，0 表示追平后立即切回）：旧主库回归追平并稳定该时长后，自动把主库角色
    交还旧主库、临时主库降级为从库（后端 14.10）。开关关闭时该输入框隐藏；该配置与
    转移模式无关，手动模式下同样生效，但要求 GTID 模式。
  - **主库健康检查**：开关 `MasterHealthEnabled` + 间隔 `MasterHealthIntervalSec`——
    能否执行 `SELECT 1`、`read_only` 状态检测（字段与 5.1 `FailoverConfigs` 表一一对应，
    见 API 草案 `/failover/config`）；
    主库不可写（磁盘满触发 `super_read_only`/`read_only=ON` 或探活失败）时按故障转移策略
    触发提升，并在主库卡片上红色高亮"主库不可写"。
  - 候选从库优先级：可拖拽排序列表（从库连接 + 优先级序号），
    **持久化到 `FailoverCandidates` 表**（见 5.1），切换写路由的目标顺序。
    自动转移在同一轮有效候选中按**最快**挑选（依次比较：复制数据是否可校验、`Seconds_Behind_Master`、
    连接探测延迟、优先级序号），并非简单取优先级第一；手动提升仍由用户指定候选。
    下拉不展示待回归旧主与已停用从库（后端同样拒绝）。
  - 保存反馈：`PUT /failover/config` 返回 `warning` 时（自动模式且无候选），保存成功后追加
    `ElMessage.warning` 展示；零从库项目提示"自动故障转移不会生效，建议改用手动模式"。
  - 提升动作：开启"提升后自动切换代理写路由到新主库"（默认开）。
  - **旧主库处置**：提升成功后旧主库降级为停用从库并标记"待回归"；重新上线后控制面自动
    fencing（强制只读）、校验 GTID 一致性并重建复制，追平后自动启用为从库（后端 14.9）。
    若旧主库存在新主库没有的事务（GTID 分歧）、缺少已存复制凭据或为 FILE 模式，则保持只读
    并展示阻塞原因，需人工处理后重试。
  - **提升完成后的退役引导**：任务结束（`done=true`）后刷新连接列表；若项目中恰好存在一个
    `待回归 / 待切回` 节点，弹出 `ElMessageBox.confirm`（"退役旧主库" / "保留并等待回归"），
    说明退役会删除连接与链路且不再自动回归 / 切回；确认后调用退役接口并按 `warning` 追加提示。
    存在多个待处理节点时只提示"可在连接管理中逐个退役"，不批量删除（后端 14.11）。
  - **自动切回**：旧主库回归追平并稳定 `failbackDelaySec` 后自动提交切换，原主库（临时主库）
    降级为可读从库并自动重建复制、重新加入候选（后端 14.10）。切换任务来源显示为
    "自动切回"，报告头为"切回主库 / 原主库"；失败按冷却时间重试，冷却期间不重复提交。
  - **待切回提示**：已回归、等待切回的旧主库在从库卡片显示 `待切回` 标签与
    "已追平，等待稳定窗口后自动切回"提示；连接列表对应行同样显示 `待切回` 标签。
  - **手动提升**：选择候选从库 → `ElMessageBox.prompt` 要求**输入该从库的连接名称
    （`Connections.Name`，唯一易输入）**确认；校验时 `trim` 后**精确匹配**，不匹配则阻止提交并提示
    （如需 IP 校验可并存，但允许带端口、允许 `localhost`、`trim` 后比对）→
    触发后展示切换进度步骤条：
    `停止旧主库写入 → 校验从库追平 → 提升为新主库 → 代理写路由切换 → 完成报告`。
- Tab 三「复制账号」（项目级统一复制凭据，对应 4.4 Step 2 的同一份数据）：
  - 仅作**概览**：账号 `user@host`、所在主库（`masterName` / `masterAddress`）、
    是否已保存加密密码（只显示 `已保存 / 未保存`，**永不回显密码**）、最近更新时间。
  - 提供「去复制账号管理」按钮跳转 `/replication-accounts`（4.11），**新增/替换账号、测试已存凭据、
    验证全部节点等管理动作统一在新页面完成**，本 Tab 不再放表单，避免两处维护同一份数据。

### 4.7 读写分离规则 `/routing`（按项目，一份）
> 每个项目只有一份读写分离策略，项目内所有连接/客户端共享。
> 本页**无需先选项目即可打开**：未选择项目时，「通用内置规则」以只读表格展示；「全局策略」「项目自定义规则」「路由测试」显示空态引导（选择项目后可配置 / 可查看添加 / 可测试），并提示前往项目管理。顶部不再强制跳转 `/projects`。
- 卡片一「全局策略」：负载均衡（轮询/权重随机）、从库故障自动剔除 + 探测间隔、
  事务内全部走主库（默认开）、`SELECT ... FOR UPDATE` 强制走主库（默认开）。
  > "是否自动故障转移"**不在此配置**，统一看故障转移配置页（`FailoverConfigs.Mode`，
  > 见 4.6 / 5.1，本表不存 `AutoFailover` 字段）。
- 卡片二「SQL 路由规则」：分两段展示。
  - 「通用内置规则」：`SELECT/SHOW/EXPLAIN` → 从库，`INSERT/UPDATE/DELETE/DDL` → 主库；
    所有项目共享同一份定义，只能对当前项目停用，不可编辑或删除。未选择项目时该段隐藏
    「当前项目启用」开关与「操作」列，数据来自全局只读接口 `GET /api/routing/builtin-rules`。
  - 「项目自定义规则」：仅当前项目生效，可添加/编辑/删除；后添加的规则优先匹配，
    且整体优先于内置规则。未选择项目时显示空态文案。
- 卡片三「路由测试」：输入 SQL → 显示"将路由到哪个节点 + 命中的规则"；未选择项目时隐藏输入与测试按钮。

### 4.8 用户管理 `/users`
本页维护的是**当前项目的代理连接账号**（`Users` 表，按项目隔离），即客户端连接代理时连接串中的 `Uid/Pwd`（见 3.2 代理认证语义）。**账号仅在当前项目内有效**，切换项目后列表随之切换；同一用户名可在不同项目下分别存在（密码可不同）。**与管理控制台登录账号（`AdminUsers`，全局）是两套独立体系**：本页账号不能登录控制台；控制台管理员账号在“系统设置 → 管理员账号”单独维护（见 4.10）。

- 页面顶部提示条：`当前项目：Aproject`（来自 `ProjectSwitcher`，未选项目时页面显示空态引导）。
- 表格：用户名、备注、允许 IP 列表（Tag 多个）、状态、创建时间、**最近修改时间**、操作。密码以 `MysqlAuthString`（MySQL 协议握手格式）存储，页面与接口一律不回显明文。前端只传明文密码；后端按 `mysql_native_password`（或项目配置的握手算法）计算 `MysqlAuthString` 存储，接口不返回该字段；切换握手算法需重置密码。
- 新增/编辑弹窗：用户名、密码（仅创建/重置时传入）、允许 IP（多行，支持 `%` 通配）、状态。
- 操作：重置密码、启用/停用、删除（二次确认）。

### 4.9 SQL 审计 `/logs`
- 筛选栏：时间范围、用户、节点（主/各从）、类型（读/写）、关键字、仅慢查询。
- 表格：时间、用户、来源 IP、SQL 摘要（超长省略，点抽屉看全文）、
  路由节点、耗时(ms)、结果（成功/失败）；慢查询行标红；支持导出 CSV。
  - 慢查询标红以服务端返回的 `slow` 字段为准（阈值可在后端调整），前端不写死毫秒数。
  - **过期响应保护**：筛选条件连续变化时按请求序号丢弃旧回包，避免先发后到的结果覆盖当前筛选。
- **脱敏**：日志可能含明文密码/敏感数据——后端**落库前**对 `IDENTIFIED BY '...'`、
  超长字符串做脱敏/截断；前端抽屉展示时对关键字高亮脱敏，并标注**"已脱敏展示"**。
- **导出 CSV**：沿用落库时的脱敏结果，**不导出原始 SQL**；导出文件在文件名或首行
  注明"已脱敏"。单次最多 5000 条（50 页 × 100 条），超出时明确提示
  "已导出前 N 条（共 M 条），请缩小时间范围分批导出"，不静默截断。

### 4.10 系统设置 `/settings`
- 分组表单（独立保存）：代理服务（监听端口默认 33060、最大连接数、连接超时）、
  数据存储（SQLite 路径只读展示、配置自动备份开关）、
  日志（级别、审计保留天数）、关于（版本）。
  - **按面板回写保存结果**：保存接口回传完整设置，但前端只把本次保存的面板写回表单，
    避免“保存代理面板”把日志/存储面板尚未保存的编辑内容冲掉。
  - 日志级别选项与后端白名单一致：`Verbose / Debug / Information / Warning / Error / Fatal`；
    默认回填 `Information`（不是 `Info`）。
  - 一期没有更新检查接口，**不提供“检查更新”按钮**，只展示当前版本，避免给出误导性结论。
- **需重启代理生效**：监听端口、最大连接数等运行期参数旁标注"需重启代理生效"；
  提供「重启代理」按钮（二次确认，提示"现有连接将断开"）。**重启期间现有客户端连接会收到
  `ERROR 2013 (Lost connection)`（与 3.2 错误码语义一致），建议在业务低峰期操作。**
- **管理员账号**：维护管理控制台登录账号（`AdminUsers` 表）。表格列：用户名、状态、创建时间、操作（重置密码 / 启停 / 删除，二次确认）。新增弹窗：用户名、密码（bcrypt / argon2 存储，不回显）、状态。**与 4.8 的代理连接账号完全独立**，此页账号不能连代理。编辑时用户名置灰不可改，改名请删除重建。
- 安全提示文案："管理员账号可登录控制台并修改全部配置；代理连接账号仅能连代理读写数据。两套账号独立，请分别妥善保管。"

### 4.11 复制账号 `/replication-accounts`（当前项目，独立一级菜单）
> 用途：集中管理**项目级统一复制账号**（`ReplicationRelations.SyncAccount/SyncHost/SyncPasswordCipher`）。
> 复制监控 4.6 的 Tab 三已改为概览 + 跳转本页；4.4 向导 Step 2 建号后同样在本页可见。
> 页面只对**当前项目**生效，顶部展示项目名；未选项目时显示空态并引导去项目管理。

- **区块一「当前账号概览」**（`GET /replication/account`）：
  - 账号 `user@host`、所在主库（`masterName` / `masterAddress`）、
    `已保存 / 未保存` 加密密码（**永不回显密码或密文**）、最近更新时间。
  - 「测试已保存凭据」→ `POST /replication/account/test`（**不带密码**，后端解密实际登录）；
    结果按绿色/红色展示，附带实际命中的 Host。
  - 「验证全部节点」→ `POST /replication/account/verify-nodes`：
    主库 + 各从库 + 待回归旧主逐节点登录验证，表格列
    `节点 / 角色 / 地址 / 登录验证 / 复制权限 / 命中 Host / 错误`；
    `复制权限` 按 `canReplicate` 显示（绿=具备、红=缺失），缺失时列出 `missingPrivileges`；
    该动作**只读**，不修改账号与复制配置。
- **区块二「添加 / 替换复制账号」**（主库取自当前项目 `role=master` 的连接）：
  - 模式二选一（radio）：
    - **已有账号**：输入账号、允许来源 Host（默认 `%`）、密码 → 点「检测账号」
      （`POST /replication/account/check`）确认存在与命中 Host，再点「验证并保存」：
      后端先**实际登录验证**；密码正确但缺权限时，按命中 Host **自动补授权**
      （`GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.*`）后再次验证，成功才加密落库；
      无法识别命中 Host 或补授权后仍失败 → 返回错误，**不覆盖已保存凭据**。
    - **新建账号**：输入账号、Host、密码 → 「创建并保存」：先建号 + 授权 + 实际登录验证，
      验证通过才加密落库；建号成功但登录失败时，明确提示"账号已创建但验证未通过"，
      不得只报成功。
  - 保存成功后：清空密码输入、刷新概览与连接列表，提示
    "从库重连后自动生效；若从库当前报 1045，可在复制监控点『重启复制线程』或等待自动回归重试"。
  - 密码只在前端输入框与请求体出现一次；后端**不写日志、不回显**，仅以 AES-GCM 密文落库。
- **与其他页面联动**：4.4 Step 2 的「检测/建号」结果与本页共用同一份凭据；
  4.6 Tab 三展示同一概览并提供跳转；数据库连接 4.3 的「平台」列决定 Step 2 片段按 `my.ini` / `my.cnf` 生成。

## 5. API 接口草案（与 .NET 后端对齐）

统一前缀 `/api`，响应包装 `{ code, message, data }`，`code === 0` 表示成功。
认证：登录后带 `Authorization: Bearer <token>`。

### 认证
| 方法 | 路径 | 说明 |
| --- | --- | --- |
| POST | `/api/auth/login` | `{ username, password }` → `{ token, username }`。校验 `AdminUsers` 表（`Enabled=1` + `PasswordHash`），**与代理连接账号 `Users` 无关**；失败统一 401（不区分原因）。 |

### 项目管理（功能 0：所有业务数据的根）
| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/projects` | 项目列表（含主库/从库数量、复制状态摘要） |
| POST | `/api/projects` | `{ name, displayName, note }` 新增（`name` 唯一，即数据库名；大小写不敏感唯一） |
| POST | `/api/projects/check-name` | `{ name }` → `{ available: true/false }`（`lower(name)` 查重，供前端实时校验）。**仅供参考，并发下不保证绝对唯一；最终以保存时 `Projects.Name` 的 `UNIQUE COLLATE NOCASE` 约束为准，创建冲突返回业务错误"项目名已存在（大小写不敏感）"** |
| GET | `/api/projects/{projectId}` | 项目详情（含复制关系、读写分离策略、故障转移配置） |
| PUT | `/api/projects/{projectId}` | 编辑显示名/备注（`name` 不可改） |
| PATCH | `/api/projects/{projectId}/status` | `{ enabled }` 启用/停用 |
| DELETE | `/api/projects/{projectId}` | 删除（有连接、复制关系或代理账号时返回业务错误，提示“请先清理该项目的数据库连接、复制关系与代理连接账号；代理账号可前往『用户管理』页面删除后重试”，见 4.5） |

> 以下业务接口均**以项目为作用域**：`/api/projects/{projectId}/...`
> **系统设置 `/api/settings` 为全局配置，不随项目切换。**

### 数据库连接（功能 1，项目内：1 主 N 从）
| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/projects/{projectId}/connections` | 该项目连接列表；除连接字段外含 `status / serverVersion / platform / latencyMs / lastTestedAt`（由后端每 15 秒探测回写，`platform` 为 `Windows / Linux / macOS`）与 `pendingRejoin / rejoinMessage / failbackPending` |
| POST | `/api/projects/{projectId}/connections` | 新增：`{ name, role, connectionString }`；`role=master` 且已有主库 → 拒绝（数据库层有 `ux_conn_master` 兜底）；`Database` 与项目名不一致 → 警告但允许（跨库场景） |
| PUT | `/api/projects/{projectId}/connections/{id}` | 编辑（`role` 不可改，改角色请删除重建） |
| DELETE | `/api/projects/{projectId}/connections/{id}` | 删除：按 4.3 清理顺序——先清 `RoutingWeights → FailoverCandidates`；从库再清 `ReplicationLinks`；主库再按 `ReplicationLinks → ReplicationRelations` 清理，最后删 `Connections`；全部在事务中，外键 `RESTRICT` 兜底，失败返回业务错误 |
| POST | `/api/projects/{projectId}/connections/{id}/retire` | 退役旧主库：仅允许 `pendingRejoin` / `failbackPending` 的从库（当前主库与普通从库 42200）；切换中 40902；返回 `{ retired, warning }`（候选为空时 `warning` 提示自动故障转移不会触发） |
| POST | `/api/projects/{projectId}/connections/test` | `{ connectionString }` → `{ ok, serverVersion, platform, latencyMs, error }`（`platform` 来自 `@@version_compile_os` 归一化） |
| POST | `/api/projects/{projectId}/connections/{id}/test` | 测试已保存连接；成功时同步回写 `serverVersion / platform / serverId / latencyMs` |

### 复制引导向导（功能 2，按项目）
| 方法 | 路径 | 说明 |
| --- | --- | --- |
| POST | `/api/projects/{projectId}/replication/wizard/check-master` | `{ connectionId }` → `{ logBin, serverId, binlogFormat, gtidMode, gtidExecuted?, version, issues[] }`（含 GTID 探测；`gtidExecuted` 仅在 [GTID] 模式返回） |
| GET | `/api/projects/{projectId}/replication/wizard/ini-snippet` | query `role=master\|slave` + `gtid=true\|false` + `platform=Windows\|Linux\|macOS`（可空）→ `{ role, fileName, content }`；`fileName` 按平台为 `my.ini`（Windows）/ `my.cnf`（Linux、macOS，未知平台返回 `my.ini / my.cnf`）；`gtid=true` 生成 GTID 片段（含 `gtid_mode`/`enforce_gtid_consistency`，注明自动回归/自动切回前提），`gtid=false` 生成 FILE 片段（注明不支持自动回归/自动切回）；其余含 `binlog-row-image`、`log-replica-updates`、`relay-log-recovery`；选项键统一下划线 `server_id`，与 `server-id` 等价；内容与 4.4 Step 2 一致 |
| POST | `/api/projects/{projectId}/replication/wizard/check-account` | `{ connectionId, user, host? }` → `{ checked, exists, error }` 只读探测账号是否存在；`checked=false` 时前端降级为手动创建（见 4.4 Step 2） |
| POST | `/api/projects/{projectId}/replication/wizard/create-account` | `{ connectionId, user, password, host, resetPassword? }` 在主库建复制账号；账号已存在且只补授权时 `password` 可空；`resetPassword=true` 时对已存在账号执行 `ALTER USER` 重置密码（影响已有从库重连，见 4.4）；返回幂等标记 `replAccountExists` 与 `passwordReset`；密码只在内存会话，不落库/日志/响应 |
| GET | `/api/projects/{projectId}/replication/wizard/master-status?connectionId=` | `[FILE] SHOW MASTER STATUS → { file, position, binlogDoDB }` / `[GTID] → { gtidExecuted }` |
| POST | `/api/projects/{projectId}/replication/wizard/configure-slave` | `{ slaveConnectionId, masterUser, masterPassword, file?, position?, autoPosition? }` 执行 `CHANGE MASTER + START SLAVE`；`masterPassword` 可由前端向导内存传入，**留空时后端解密复用已保存的统一凭据**（`SyncPasswordCipher`，见 4.4 Step 4 三级回退）；**先校验从库 `server_id ≠ 主库`**，冲突时返回结构示例 `{ ok: false, reason: 'server_id_conflict', masterServerId, slaveServerId, message: '主从 server_id 必须不同' }`；返回 `{ slaveConfigured, warnings[] }`，`warnings` 由前端以 warning alert 展示（不阻断下一步）；重入前先 `STOP SLAVE`；目标为 `PendingRejoin=1` / `FailbackPending=1` 的原主库时返回 40900（状态只由自动回归 / 自动切回维护） |
| GET | `/api/projects/{projectId}/replication/wizard/slave-status?connectionId=` | `SHOW SLAVE STATUS` → `{ slaveIoRunning, slaveSqlRunning, secondsBehindMaster, retrievedGtidSet?, executedGtidSet?, gtidAligned?, lastIoErrno, lastIoError, lastSqlErrno, lastSqlError }`；GTID 字段仅在 [GTID] 模式返回，`gtidAligned` 与故障转移共用 `GtidSet.IsCaughtUp`（12.6） |

### 项目级统一复制账号（Step 2、4.6 Tab 三与 4.11 共用）
| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/projects/{projectId}/replication/account` | `{ masterConnectionId, masterName, masterAddress, user, host, hasPassword, updatedAt }`；**不返回密码与密文** |
| POST | `/api/projects/{projectId}/replication/account/check` | `{ connectionId, user, host? }` → `{ checked, exists, error }`，只读探测账号是否存在（与 `/wizard/check-account` 同一实现，供 4.11 检测使用） |
| POST | `/api/projects/{projectId}/replication/account/attach` | **接入已有账号**：`{ connectionId, user, host?, password }` → `{ ok, saved, user, matchedHost, grantedPrivileges[], error }`；先实际登录验证，缺复制权限时按命中 Host 执行 `GRANT REPLICATION SLAVE, REPLICATION CLIENT ON *.*` 再复验，**仅验证通过才加密落库**；无法识别命中 Host 或复验失败 → `saved=false` 且不覆盖已存凭据 |
| POST | `/api/projects/{projectId}/replication/account/create` | **新建账号**：`{ connectionId, user, host?, password, resetPassword? }` → `{ replAccountExists, passwordReset, credentialsVerified, hasPassword, matchedHost? }`；建号 + 授权 + 登录验证，成功后加密写入 `SyncPasswordCipher`（与 `/wizard/create-account` 同一实现，供 4.11 新建使用） |
| POST | `/api/projects/{projectId}/replication/account/test` | `{ password? }`；带密码则直接登录，不带则解密已存密文登录；返回 `{ ok, user, matchedHost?, error?, source, canReplicate?, missingPrivileges[] }`，**只读**；`canReplicate=false` 时列出缺失的复制权限 |
| POST | `/api/projects/{projectId}/replication/account/verify-nodes` | 逐节点用统一凭据实际登录 → `[{ connectionId, name, role, address, ok, matchedHost?, error?, canReplicate?, missingPrivileges[] }]`，**只读**；4.11 表格据此展示登录验证与复制权限两列 |
| POST | `/api/projects/{projectId}/replication/wizard/create-account` | 向导 Step 2 专用：`{ connectionId, user, host, password?, resetPassword }`；`resetPassword=false` 幂等建号 + `GRANT` 不改已有密码；`resetPassword=true` 在有 `mysql.user` 读取权限时对该用户**全部 Host** 执行 `ALTER USER`（无权限时仅配置 Host），成功后 AES-GCM 加密写入 `SyncPasswordCipher`；返回 `{ replAccountExists, passwordReset, credentialsVerified, hasPassword }` |

### 复制监控 / 故障转移（功能 3，按项目）
| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/api/projects/{projectId}/replication/status` | 主库位点 + **主库健康状态** + 各从库 IO/SQL 线程、延迟；**每个从库条目同样返回 `retrievedGtidSet?` / `executedGtidSet?`（[GTID] 模式），供 4.6 展示 GTID 是否对齐**；另含 `failbackPending`（待自动切回，见 4.6 / 后端 14.10） |
| PUT | `/api/projects/{projectId}/replication/threshold` | 延迟告警阈值 |
| POST | `/api/projects/{projectId}/replication/{connectionId}/check` | 单从库重新检查 |
| POST | `/api/projects/{projectId}/replication/{connectionId}/restart` | `STOP SLAVE; START SLAVE;`（重启复制线程）。**`{connectionId}` 为从库连接 ID；主库不支持此操作** |
| GET/PUT | `/api/projects/{projectId}/failover/config` | `{ mode, checkIntervalSec, failureThreshold, masterHealthEnabled, masterHealthIntervalSec, promoteMaxLagSec, promoteCatchUpTimeoutSec, autoFailoverCooldownSec, autoFailback, failbackDelaySec, candidates[] }`；`candidates[]` 持久化到 `FailoverCandidates` 表；`masterHealth*`、`promote*`、`autoFailoverCooldownSec`、`autoFailback/failbackDelaySec` 与 5.1 `FailoverConfigs` 表字段一一对应；无配置行时返回默认值并带 `configured=false`；字段范围见后端 14.1 |
| POST | `/api/projects/{projectId}/failover/promote` | `{ connectionName }`（连接名称确认，trim 后精确匹配）→ `{ jobId }`；`GET /api/projects/{projectId}/failover/jobs/{jobId}` 轮询切换进度 |

### 仪表盘 / 读写分离 / 用户 / 日志 / 设置（按项目）
| GET | `/api/projects/{projectId}/dashboard/overview` | 代理状态、端口、连接数、版本；返回体含 `topUsers: [{ username, count }]`（代理连接账号 TOP5，按当前项目 `Users` 统计请求量/连接数，无数据时为空数组） |
| GET | `/api/projects/{projectId}/dashboard/qps` | 近 30 分钟 QPS（total/write/read） |
| GET | `/api/projects/{projectId}/dashboard/traffic` | 读写分布、各节点占比。返回体示例：`{ writeToMaster: number, readToSlaves: [{ connectionId, name, count }] }`，供 4.2 饼图直接使用。 |
| GET | `/api/projects/{projectId}/routing/config` | **本项目唯一的读写分离策略**（负载均衡方式、各从库权重） |
| PUT | `/api/projects/{projectId}/routing/config` | 保存策略 |
| GET/POST | `/api/projects/{projectId}/routing/rules` | SQL 规则列表 / 新增 |
| PUT/DELETE | `/api/projects/{projectId}/routing/rules/{ruleId}` | 编辑 / 删除单条 SQL 规则 |
| PUT | `/api/projects/{projectId}/routing/rules/builtin/{key}` | 按项目启用 / 停用内置规则，请求体仅允许 `{ enabled }` |
| GET | `/api/routing/builtin-rules` | 全局内置规则只读列表（**不依赖项目**，需登录）；返回 `key/name/matchType/pattern/target/sqlMode/description`，未选择项目时的 4.7 页使用 |
| POST | `/api/projects/{projectId}/routing/test` | `{ sql }` → `{ target, rule }` |
| GET/POST | `/api/projects/{projectId}/users` | 代理连接账号列表 / 新增（`Users` 表，**按项目隔离**，客户端连代理时 `Uid/Pwd` 使用，见 3.2）。字段：`username`、`note`（备注）、`password`（仅创建/重置时传入，返回不回显）、`allowedIps`、`enabled`。前端只传明文密码；后端按 `mysql_native_password`（或项目配置的握手算法）计算 `MysqlAuthString` 存储，接口不返回该字段；切换握手算法需重置密码。返回体含 `createdAt`、`updatedAt`（仅展示，不由前端写入）。查询/新增均限定当前 `projectId`，账号仅在所属项目内有效。 |
| PUT/DELETE | `/api/projects/{projectId}/users/{userId}` | 编辑 / 删除单条代理连接账号（`Users` 表）。同样限定当前 `projectId`；同一 `username` 在不同项目下可分别存在。 |
| GET | `/api/projects/{projectId}/logs/sql` | `page,size,timeFrom,timeTo,user,target,type,keyword,slowOnly` |
| GET/PUT | `/api/settings` | 全局系统设置（非项目级：监听端口、日志级别等） |

### 管理员账号（全局，非项目级）
| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET/POST | `/api/admin-users` | 管理控制台登录账号列表 / 新增（`AdminUsers` 表）。字段：`username`、`password`（仅创建/重置时传入，返回不回显）、`enabled`。**与 `/users` 代理连接账号完全独立**。 |
| PUT/DELETE | `/api/admin-users/{adminUserId}` | 编辑 / 删除单条控制台账号（`AdminUsers` 表）；编辑时 `username` 不可改（见 4.10）。 |

## 5.1 SQLite 数据模型

```sql
-- 项目（项目名即数据库名，大小写不敏感唯一）
CREATE TABLE Projects (
  Id          INTEGER PRIMARY KEY AUTOINCREMENT,
  Name        TEXT NOT NULL UNIQUE COLLATE NOCASE,  -- 大小写不敏感唯一（见 3.1/4.5）
  DisplayName TEXT,
  Note        TEXT,
  Enabled     INTEGER NOT NULL DEFAULT 1,
  CreatedAt   TEXT NOT NULL
);

-- 数据库连接（属于某个项目；角色 master/slave；主库每项目唯一）
CREATE TABLE Connections (
  Id               INTEGER PRIMARY KEY AUTOINCREMENT,
  ProjectId        INTEGER NOT NULL REFERENCES Projects(Id) ON DELETE RESTRICT,
  Name             TEXT NOT NULL,
  Role             TEXT NOT NULL,              -- master / slave
  ConnectionString TEXT NOT NULL,              -- 解析出的 Database 默认=项目名，可连接级覆盖；
                                               -- 含密码：落库前对密码字段加密存储（DPAPI 或本地密钥）；
                                               -- 接口返回与前端展示时密码打星；后端连接时内存解密，不写日志。
  IsDefault        INTEGER NOT NULL DEFAULT 0,
  Enabled          INTEGER NOT NULL DEFAULT 1,
  ServerPlatform   TEXT,                       -- 目标 MySQL 平台 Windows/Linux/macOS，来自 @@version_compile_os；
                                               -- 连接测试与健康探测回写，决定 my.ini/my.cnf 片段与重启提示（见 4.3/4.4）
  PendingRejoin    INTEGER NOT NULL DEFAULT 0, -- 故障转移降级的旧主：1=待自动回归，不可作候选/提升目标
  FailbackPending  INTEGER NOT NULL DEFAULT 0, -- 已回归追平、待自动切回：1=等待交还主库角色（后端 14.10）
  CreatedAt        TEXT NOT NULL
);

-- 数据库层兜底：每项目至多一条 master（应用层校验仅做友好提示）
CREATE UNIQUE INDEX ux_conn_master ON Connections(ProjectId) WHERE Role='master';

-- 管理控制台登录账号（仅用于登录 Web 控制台；与代理连接账号完全独立）
CREATE TABLE AdminUsers (
  Id           INTEGER PRIMARY KEY AUTOINCREMENT,
  Username     TEXT NOT NULL UNIQUE,
  PasswordHash TEXT NOT NULL,        -- bcrypt / argon2，Web 登录用；不存明文
  Enabled      INTEGER NOT NULL DEFAULT 1,
  CreatedAt    TEXT NOT NULL
);

-- 代理连接账号（按项目隔离；客户端连代理时连接串中的 Uid/Pwd 使用；与管理控制台账号完全独立）
CREATE TABLE Users (
  Id               INTEGER PRIMARY KEY AUTOINCREMENT,
  ProjectId        INTEGER NOT NULL REFERENCES Projects(Id) ON DELETE RESTRICT,
  Username         TEXT NOT NULL,
  Note             TEXT,             -- 备注，便于区分账号用途
  MysqlAuthString  TEXT NOT NULL,    -- MySQL 协议握手格式（mysql_native_password / caching_sha2_password）；不存明文
  AllowedIps       TEXT,             -- 逗号分隔或 JSON，支持 % 通配；为空表示不限制
  Enabled          INTEGER NOT NULL DEFAULT 1,
  CreatedAt        TEXT NOT NULL,
  UpdatedAt        TEXT,
  UNIQUE (ProjectId, Username)       -- 同一项目内用户名唯一；不同项目可同名
);

-- 主从复制关系（每项目一套：1 主 N 从）
CREATE TABLE ReplicationRelations (
  Id              INTEGER PRIMARY KEY AUTOINCREMENT,
  ProjectId       INTEGER NOT NULL UNIQUE REFERENCES Projects(Id) ON DELETE RESTRICT,
  MasterConnId    INTEGER NOT NULL REFERENCES Connections(Id) ON DELETE RESTRICT,
  SyncAccount     TEXT,            -- 项目统一复制账号（Step 2 / 4.6 Tab 三 / 4.11 共用）
  SyncHost        TEXT,            -- 账号来源 Host，默认 '%'
  SyncPasswordCipher TEXT,         -- AES-GCM 密文，仅供自动重指向/旧主回归，接口只返回 hasPassword
  BinlogFile      TEXT,
  BinlogPosition  INTEGER,
  -- Status 仅表示"复制关系是否建立完成"：pending/ok/error
  -- （catching-up 是运行时追平状态，由监控接口/LagTag 实时表达，不写入本表，见 4.4 Step 5 说明；
  --   各从库实时 IO/SQL 状态同样走监控接口，不写入关系表）
  Status          TEXT NOT NULL DEFAULT 'pending',
  UpdatedAt       TEXT
);

CREATE TABLE ReplicationLinks (
  Id          INTEGER PRIMARY KEY AUTOINCREMENT,
  RelationId  INTEGER NOT NULL REFERENCES ReplicationRelations(Id) ON DELETE RESTRICT,
  SlaveConnId INTEGER NOT NULL REFERENCES Connections(Id) ON DELETE RESTRICT,
  Enabled     INTEGER NOT NULL DEFAULT 1,
  CreatedAt   TEXT NOT NULL,
  UpdatedAt   TEXT NOT NULL
);

-- 读写分离策略（每项目一份）
-- 注：是否自动故障转移不在此表，统一以 FailoverConfigs.Mode 为准（已移除 AutoFailover 字段）
CREATE TABLE RoutingConfigs (
  ProjectId         INTEGER PRIMARY KEY REFERENCES Projects(Id) ON DELETE RESTRICT,
  Strategy          TEXT NOT NULL DEFAULT 'roundRobin', -- roundRobin / weighted
  UpdatedAt         TEXT
);

-- 从库权重（仅对 Role='slave' 的连接生效，主库无需权重）
CREATE TABLE RoutingWeights (
  ProjectId     INTEGER NOT NULL REFERENCES Projects(Id) ON DELETE RESTRICT,
  ConnectionId  INTEGER NOT NULL REFERENCES Connections(Id) ON DELETE RESTRICT,
  Weight        INTEGER NOT NULL DEFAULT 100,
  PRIMARY KEY (ProjectId, ConnectionId)
);

-- 故障转移配置（每项目一套）
CREATE TABLE FailoverConfigs (
  ProjectId                INTEGER PRIMARY KEY REFERENCES Projects(Id) ON DELETE RESTRICT,
  Mode                     TEXT NOT NULL DEFAULT 'manual',       -- manual / auto
  CheckIntervalSec         INTEGER NOT NULL DEFAULT 10,
  FailureThreshold         INTEGER NOT NULL DEFAULT 2,
  MasterHealthEnabled      INTEGER NOT NULL DEFAULT 0,
  MasterHealthIntervalSec  INTEGER NOT NULL DEFAULT 3,
  PromoteCatchUpTimeoutSec INTEGER NOT NULL DEFAULT 10,           -- 追平等待上限（后端 14.3）
  AutoFailoverCooldownSec  INTEGER NOT NULL DEFAULT 60,           -- 自动转移失败冷却（后端 14.7）
  AutoFailback             INTEGER NOT NULL DEFAULT 1,           -- 旧主回归追平稳定后自动切回（后端 14.10）
  FailbackDelaySec         INTEGER NOT NULL DEFAULT 120,         -- 切回稳定窗口，0 表示立即
  UpdatedAt                TEXT
);

-- 故障转移候选从库（优先级持久化，拖拽排序落盘）
CREATE TABLE FailoverCandidates (
  ProjectId    INTEGER NOT NULL REFERENCES Projects(Id) ON DELETE RESTRICT,
  ConnectionId INTEGER NOT NULL REFERENCES Connections(Id) ON DELETE RESTRICT,
  Priority     INTEGER NOT NULL DEFAULT 100,
  PRIMARY KEY (ProjectId, ConnectionId)
);
```

**外键与约束说明：**
- 全部外键统一 `ON DELETE RESTRICT`，**禁止静默级联**；删除由后端显式按依赖顺序清理
  （**删除连接**：`RoutingWeights`/`FailoverCandidates` → 从库再 `ReplicationLinks` / 主库再
  `ReplicationLinks → ReplicationRelations` → `Connections`；
  **删除项目**：`RoutingWeights`/`FailoverCandidates` → `RoutingConfigs`/`FailoverConfigs` →
  `ReplicationLinks` → `ReplicationRelations` → `Users` → `Connections` → `Projects`；详见 4.3），
  全部在事务中完成，清理失败返回友好业务错误。
- `FailoverConfigs.MasterHealthEnabled` / `MasterHealthIntervalSec` 与 4.6、API 草案
  `/failover/config` 的 `masterHealthEnabled` / `masterHealthIntervalSec` **一一对应**。
- `FailoverConfigs.AutoFailback` / `FailbackDelaySec` 与 4.6、API 草案的
  `autoFailback` / `failbackDelaySec` **一一对应**；`FailbackPending` 仅用于展示“待切回”，
  由后端自动切回流程维护，前端不写该字段（后端 14.10）。
- **主库唯一**：`ux_conn_master` 部分唯一索引在数据库层保证"每项目至多 1 条 `Role='master'`"，
  与 `ReplicationRelations.MasterConnId` 一起兜底单一主库。
- `Projects.Name` 用 `UNIQUE COLLATE NOCASE` 保证大小写不敏感唯一（Windows 库名大小写不敏感）。
- `Connections.ConnectionString` 含密码：落库前加密存储（DPAPI 或本地密钥），接口返回与前端展示
  密码打星，后端连接时内存解密、不写日志。
- `AdminUsers` 为全局表，仅用于控制台登录；不引用 `Projects`，不参与项目/连接级联清理。
- `Users` 按项目隔离（`ProjectId` 外键），与 `AdminUsers`（全局）完全独立；不参与项目级“静默级联”，删除项目前需前置校验该项目下无代理账号（见 4.5），由后端显式清理；密码以 `MysqlAuthString` 存储，接口返回与前端展示不回显明文。即：正常删除路径下，项目下若有代理账号会被拒绝（见 4.5）；若管理员已先清空账号再删项目，清理顺序按本节“删除项目”执行，`Users` 在 `Connections` 之前清理。两条路径都以“拒绝优先、显式清理兜底”为原则。

## 6. 状态与错误约定

- `auth` store：token + 用户名，持久化 `localStorage`；401 → 清 token 跳登录。
  **显式退出时同时清空当前项目与向导快照**（`project.clear()` + `wizard.resetAll()`），避免换人登录后继承上一个会话的项目与复制进度。
- `request.js` 响应拦截：`code !== 0` 统一 `ElMessage.error(message)` 并 reject。
- 列表页统一：loading 变量 + 分页（`page/size/total`）+ 搜索防抖 300ms。
  **分页默认 `size=20`，上限 `100`**。
- 危险操作（**建账号 / 配置从库 / 提升主库 / 删除连接 / 删除项目**）一律 `ElMessageBox.confirm` 二次确认，
  提升主库需手动输入**连接名称**确认（见 4.6）。
- 向导页步骤状态保存在 Pinia（`wizard` store），刷新页面可恢复到当前步骤；
  **密码字段显式排除持久化**；每个"会改变主/从状态"的步骤由后端返回幂等标记，
  恢复时按标记展示"该步已完成，可跳过 / 重新执行"（见 4.4）。
  **快照带 `savedAt` 且有效期 24 小时**：过期或缺失时间戳（旧版本快照）直接丢弃，
  避免沿用已经失效的主库坐标/GTID 起点；`completed=true` 的会话不再恢复：
  再次进入向导时清空会话快照并从 Step 1 开始，用于“已有复制关系时新增/重配从库”。
- **复制账号密码**只存前端内存会话，不落 `localStorage`；后端日志/响应/SQL 预览一律打星（见 4.4）。
- **两套认证错误码分离**：
  - 代理连接认证失败 → MySQL 协议 `ERROR 1045 (28000): Access denied`（`Users` 表，见 3.2）；
  - 管理控制台登录失败 → HTTP `401`（`AdminUsers` 表，见 4.1），提示"账号或密码错误"，不区分具体原因；
  - 项目停用/不存在 → 新连接 `1049`、老连接 `2013` 并断开（见 3.2）。
- 项目作用域：业务页请求一律带当前 `projectId`；未选择项目时业务页显示空态引导
  （"请先选择或创建项目"），而不是报错。**项目删除后当前页自动回退到 `/projects`；
  项目停用后留在当前页显示空态"项目已停用，可前往项目管理重新启用"，不强制跳转。**

### 6.1 安全设计原则（账号隔离）
- 三套凭据完全独立：控制台登录（`AdminUsers`）、代理连接（`Users`）、真实 MySQL（`Connections.ConnectionString`）。
- 代理连接账号（`Users`）按项目隔离，一个项目的账号泄露不影响其他项目；管理控制台账号（`AdminUsers`）全局，仅用于控制台登录，不参与代理握手。
- 密码哈希算法分离：控制台用 bcrypt/argon2；代理连接用 MySQL 协议握手格式（`mysql_native_password` / `caching_sha2_password`）。同一密码不共用字段。
- 任一账号泄露不会同时危及数据面（代理连接）与控制面（控制台登录）。
- 所有接口返回、前端展示、审计日志中密码一律打星，不落明文。
- 控制台登录一期不做 IP 白名单与失败锁定，依赖部署层网络隔离与反向代理限流；若后续需要，再在 `AdminUsers` 增加 `AllowedIps` / `FailedCount` / `LockedUntil` 字段。

## 7. 主题与视觉

- 亮/暗主题：`document.documentElement.classList.toggle('dark')`，选择持久化 `localStorage`，默认亮色。
- 主色：Element Plus 默认蓝 `--el-color-primary`，不做深度定制。
- 高亮指标配色约定：正常/Yes = 绿 `#67c23a`，异常/No = 红 `#f56c6c`，
  告警（延迟超阈值）= 黄 `#e6a23c`，待执行/坐标类 = 蓝 `#409eff`。
- **ECharts 随主题切换**：**优先用 `setOption` 更新 `textStyle/color/backgroundColor`
  等主题相关配置**；`dispose()` + `init()` **仅作为主题结构差异过大时的兜底方案**，
  避免频繁销毁重建带来性能问题。统一封装在 `useEChartsTheme` composable 中处理。

## 8. 实施步骤（建议顺序）

1. 初始化 Vite 项目 + Element Plus + Pinia + Router，搭 `AdminLayout`。
2. `api/request.js`：统一封装真实接口调用，**不引入 mock 插件**；开发期通过 Vite
   `server.proxy` 把 `/api` 转发到 .NET 后端（`http://127.0.0.1:5080`），联调与生产走同一套接口。
3. 登录页 + 路由守卫。
4. **项目管理页**（多项目 + 顶栏项目切换器，所有业务页的前置）。
5. **数据库连接页**（双模式连接字符串输入 + 测试连接，`Database` 默认带项目名）。
6. **主从复制引导向导**（核心流程：体检 → 建账号 → 取坐标 → 配从库 → 验证高亮；
   验证判定需覆盖 [FILE] 与 [GTID] 两种模式）。
7. 复制监控 + 故障转移配置（**含主库健康检查开关与候选优先级拖拽**）。
8. 读写分离规则页（按项目一份策略）+ 路由测试。
9. 仪表盘、用户管理、SQL 审计、系统设置。
10. 联调：Vite `server.proxy` 把 `/api` 转发到 .NET 后端端口。
