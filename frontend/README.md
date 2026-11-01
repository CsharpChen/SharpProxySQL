# SharpProxySQL 控制台前端

SharpProxySQL 管理控制台的 Web 前端，基于 **Vue 3 + Element Plus + Pinia + Vue Router + Vite**。所有数据均来自真实后端 API（无 mock），开发期通过 Vite 代理 `/api` 到控制面服务。

- 后端与本项目整体说明见仓库根目录 [README](../README.md)
- 页面与交互规格见 [docs/frontend-design.md](../docs/frontend-design.md)
- 后端各模块说明见 [Api](../src/SharpProxySQL.Api/README.md)、[Core](../src/SharpProxySQL.Core/README.md)、[Data](../src/SharpProxySQL.Data/README.md)、[MySql](../src/SharpProxySQL.MySql/README.md)、[Proxy](../src/SharpProxySQL.Proxy/README.md)

---

## 技术栈

| 类别 | 选型 |
| --- | --- |
| 框架 | Vue 3.5（`<script setup>` 组合式 API） |
| UI | Element Plus 2.9（中文 locale、暗黑主题 CSS 变量） |
| 状态 | Pinia 2.3（options store + setup store） |
| 路由 | Vue Router 4.5（`createWebHistory`，含登录与项目守卫） |
| 请求 | Axios 1.7（统一响应拆包与错误提示） |
| 图表 | ECharts 5.5（按需注册，跟随明暗主题） |
| 构建 | Vite 5.4 + Sass |
| 代码风格 | 2 空格缩进、无分号、单引号，路径别名 `@` → `src` |

---

## 环境要求

- Node.js **18+**（建议 20 LTS 及以上）
- npm（使用仓库内 `package-lock.json`）
- 已启动的控制面 API（默认 `http://127.0.0.1:5080`）

---

## 快速开始

```bash
# 在 frontend/ 目录
npm install        # 或 npm ci
npm run dev
```

浏览器访问 `http://127.0.0.1:5173`。

开发服务器配置（[vite.config.js](vite.config.js)）：

- 监听 `127.0.0.1:5173`
- `/api` 代理到 `http://127.0.0.1:5080`
- 别名 `@` 指向 `src/`

后端未启动时页面可打开，但登录与所有业务请求会失败并提示网络 / 服务不可用。

### 可用脚本

| 命令 | 说明 |
| --- | --- |
| `npm run dev` | 启动开发服务器（HMR） |
| `npm run build` | 生产构建，产物直接写入 `../src/SharpProxySQL.Api/wwwroot` |
| `npm run preview` | 本地预览构建产物（不含 `/api` 代理） |

> `npm run preview` 不支持代理，预览联调请使用 Nginx 等按下文配置，或继续用 `dev`。

---

## 目录结构

```
frontend/
├─ index.html
├─ vite.config.js          # 端口、/api 代理、@ 别名、分包
├─ src/
│  ├─ main.js              # 应用入口：Pinia、Element Plus（zh-cn）、图标、主题、路由
│  ├─ App.vue
│  ├─ api/                 # 按领域拆分的接口封装 + request.js（axios 实例）
│  ├─ components/          # 通用组件：ProjectSwitcher、StatusTag、LagTag、MetricCard、ConfirmButton 等
│  ├─ composables/         # 组合式函数（ECharts 主题）
│  ├─ layouts/AdminLayout.vue
│  ├─ router/index.js      # 路由表、登录守卫、项目守卫、标题
│  ├─ stores/              # auth / project / theme / wizard
│  ├─ styles/              # 全局样式与变量（明暗主题）
│  ├─ utils/               # echarts 按需注册、格式化
│  └─ views/               # 按页面域分目录
└─ .gitignore
```

---

## 路由与菜单

| 路径 | 页面 | 需要项目 |
| --- | --- | --- |
| `/login` | 登录 | 否（公开） |
| `/dashboard` | 仪表盘 | 是 |
| `/projects` | 项目管理 | 否 |
| `/connections` | 数据库连接 | 是 |
| `/replication-setup` | 复制引导向导 | 是 |
| `/replication-accounts` | 复制账号 | 是 |
| `/replication` | 复制监控 | 是 |
| `/routing` | 读写分离规则 | 否（未选项目时只读展示通用内置规则） |
| `/users` | 用户管理 | 是 |
| `/logs` | SQL 审计 | 是 |
| `/settings` | 系统设置 | 否 |

- 路由守卫：未登录访问受保护路由 → `/login?redirect=...`；标记 `requiresProject` 且未选项目 →
  提示后跳 `/projects`。
- 菜单由路由 `meta.menu` 生成，顺序即上表顺序。
- `AdminLayout` 以 `路由路径 + 当前项目 ID` 作为视图 key，切换项目会重新挂载页面并重新拉取数据。

---

## 项目上下文

- 当前项目保存在 `localStorage`：`currentProjectId`、`currentProjectName`（见 `src/stores/project.js`）。
- 进入任一页面时若尚未加载项目列表，守卫会先调用 `GET /api/projects`；若已选项目已被删除，store 自动清空选择。
- 所有项目级请求都以 `projectId` 拼入路径，例如 `/api/projects/{projectId}/routing/config`。
- `/routing` 与 `/settings` 不要求项目；`/routing` 无项目时仅展示全局内置规则，其余区域为引导空态。

---

## 请求与错误处理

统一封装在 [src/api/request.js](src/api/request.js)：

- `baseURL = '/api'`，超时 20 秒；请求自动携带 `Authorization: Bearer <token>`（token 存于 `sps_token`）。
- 后端统一返回 `{ code, message, data }`：`code === 0` 时直接返回 `data`，页面拿到的就是业务数据。
- `code === 401` 或 HTTP 401：提示后清除本地登录态并跳转登录页（保留 `redirect`）。
- 其他错误：统一 `ElMessage.error(message)` 弹出；页面 `catch` 中不再重复提示。
- 新增接口请放在 `src/api/<domain>.js`，不要在视图中直接使用 axios。

登录态：

- `sps_token` / `sps_username`（`src/stores/auth.js`）；JWT 无服务端会话，登出不调用后端，但会同时清空内存与本地登录态。
- 登出还会清空当前项目（`project` store）与复制向导草稿（`wizard` store），避免换人登录后继承上一个账号的上下文。
- Development 环境后端首次初始化提供 `admin / admin123`，登录页有提示；生产环境不会使用该默认值。
- 登录接口按客户端 IP 限流（20 次/分钟），超限返回 HTTP 429，前端按统一错误提示展示。

其他本地存储键：`sps_theme`（`light` / `dark`）、`sps_wizard`（复制向导草稿）。

> 复制向导会持久化步骤、连接选择与检查结果，但**不会持久化复制账号明文密码**；恢复草稿时密码字段为空，需重新输入。
> 草稿带 `savedAt` 且有效期 24 小时，过期快照直接丢弃；`completed=true` 的会话不再恢复，再次进入向导从 Step 1 开始。

---

## 构建与部署

```bash
npm run build
```

产物直接写入 `../src/SharpProxySQL.Api/wwwroot`（`emptyOutDir` 会先清空旧产物）。API 已配置静态文件托管与 History 路由回退，发布 `SharpProxySQL.Api` 即为完整可部署包，无需单独部署前端。

如仍选择网关托管静态文件，可从发布目录复制 `wwwroot/`，并让服务端回退到 `index.html`、把 `/api` 反向代理到控制面。Nginx 示例：

```nginx
server {
    listen 80;
    server_name _;
    root /var/www/sharpproxysql;
    index index.html;

    location / {
        try_files $uri $uri/ /index.html;
    }

    location /api/ {
        proxy_pass http://127.0.0.1:5080;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
    }
}
```

也可以只保留一层反代，全部交给 API 自托管：

```nginx
location / {
    proxy_pass http://127.0.0.1:5080;
    proxy_set_header Host $host;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
}
```

---

## 开发约定

- 接口字段与后端保持 camelCase 一致，不做二次重命名。
- 时间字段后端以 UTC ISO 8601 返回，展示前用 `src/utils/format.js` 格式化。
- 危险操作（删除、重启代理、故障转移）使用 `ConfirmButton` 或 `ElMessageBox` 二次确认。
- 密码类字段只提交、不回显；表格与详情中一律掩码。
- 样式优先使用 `src/styles/variables.scss` 与 Element Plus 变量，保持明暗主题一致。
